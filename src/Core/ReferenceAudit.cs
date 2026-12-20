using System.IO;
using AntigravityCleaner.Perf;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace AntigravityCleaner;

// Only path strings are shared within a single read. Every database and
// sidecar probe issues a fresh strict Win32 query.
internal readonly struct ConversationDbPaths
{
    private readonly string _database;
    private readonly string _wal;
    private readonly string _journal;

    internal ConversationDbPaths(string path)
    {
        _database = FastFs.ToExtendedPath(path);
        _wal = _database + "-wal";
        _journal = _database + "-journal";
    }

    internal bool TryGetDatabase(out PathInfo info)
        => FastFs.TryGetNativePathInfoStrict(_database, out info) && !info.IsDirectory && !info.IsReparsePoint;

    internal bool SidecarsStable()
    {
        if (FastFs.TryGetNativePathInfoStrict(_wal, out var wal)
            && (wal.IsDirectory || wal.IsReparsePoint || wal.Size != 0)) return false;
        return !FastFs.TryGetNativePathInfoStrict(_journal, out _);
    }
}

internal static class ReferenceAudit
{
    // Include the terminator in the span, as SQLitePCL's string overload does.
    private static ReadOnlySpan<byte> QueryMetaSql => "SELECT cascade_id, trajectory_type FROM main.trajectory_meta LIMIT 2\0"u8;
    private static ReadOnlySpan<byte> QueryRefsSql =>
        "SELECT CASE WHEN typeof(data)='blob' AND length(data) BETWEEN 1 AND 65536 THEN data END FROM main.parent_references LIMIT 65\0"u8;

    static ReferenceAudit()
    {
        Batteries_V2.Init();
    }

    // Only inspect detached type-22 databases with a stable identity. Never read step payloads.
    internal static string[]? TryRead(string directory, string id)
        => TryReadCore(directory, id, allowType4: false, checkDirAncestors: true, out _, out _);

    // Both older and newer summary schemas consume the same read contract for the conversation database.
    // null means unverified, including a missing table or unknown format. An empty array means the
    // supported reference query completed and confirmed no rows. Only verified references are returned.
    // Type 22 (detached) and type 4 (indexed) use the same parsing; the detached-only entry keeps its scope.
    internal static string[]? TryReadAnyParentReferences(string directory, string id)
        => TryReadCore(directory, id, allowType4: true, checkDirAncestors: true, out _, out _);

    internal static string[]? TryReadAnyParentReferencesPreChecked(
        string directory, string id, out long verifiedLen, out long verifiedMtimeTicks)
        => TryReadCore(directory, id, allowType4: true, checkDirAncestors: false, out verifiedLen, out verifiedMtimeTicks);

    private static string[]? TryReadCore(
        string directory, string id, bool allowType4, bool checkDirAncestors,
        out long verifiedLen, out long verifiedMtimeTicks)
    {
        verifiedLen = -1;
        verifiedMtimeTicks = 0;
        if (!Guid.TryParseExact(id, "D", out var guid) || guid == Guid.Empty) return null;
        try
        {
            string path = Path.Combine(directory, id + ".db");
            if (checkDirAncestors)
                SafeDeleter.CheckAncestors(path);
            var paths = new ConversationDbPaths(path);
            if (!paths.TryGetDatabase(out var info)) return null;
            var stamp = (info.Size, info.LastWriteUtcTicks);
            bool Stable() => paths.TryGetDatabase(out var cur)
                && stamp == (cur.Size, cur.LastWriteUtcTicks) && paths.SidecarsStable();
            if (!Stable()) return null;

            string uri = SafeDeleter.ToImmutableSqliteUri(path);
            int openRc = raw.sqlite3_open_v2(
                uri,
                out var db,
                raw.SQLITE_OPEN_READONLY | raw.SQLITE_OPEN_URI | raw.SQLITE_OPEN_NOMUTEX,
                null);
            List<string>? result = null;
            try
            {
                if (openRc != raw.SQLITE_OK || db == null) return null;
                if (raw.sqlite3_exec(db, "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;") != raw.SQLITE_OK)
                    return null;

                if (raw.sqlite3_prepare_v2(db, QueryMetaSql, out var metaStmt) != raw.SQLITE_OK)
                    return null;
                using (metaStmt)
                {
                    if (raw.sqlite3_step(metaStmt) != raw.SQLITE_ROW) return null;
                    if (raw.sqlite3_column_type(metaStmt, 0) != raw.SQLITE_TEXT
                        || raw.sqlite3_column_type(metaStmt, 1) != raw.SQLITE_INTEGER)
                        return null;
                    string cascadeId = raw.sqlite3_column_text(metaStmt, 0).utf8_to_string();
                    if (!id.Equals(cascadeId, StringComparison.OrdinalIgnoreCase)) return null;
                    long ttype = raw.sqlite3_column_int64(metaStmt, 1);
                    if (ttype != 22 && !(allowType4 && ttype == 4)) return null;
                    if (raw.sqlite3_step(metaStmt) != raw.SQLITE_DONE) return null;
                }

                if (raw.sqlite3_prepare_v2(db, QueryRefsSql, out var refsStmt) != raw.SQLITE_OK)
                    return null;
                using (refsStmt)
                {
                    while (true)
                    {
                        int step = raw.sqlite3_step(refsStmt);
                        if (step == raw.SQLITE_DONE) break;
                        if (step != raw.SQLITE_ROW) return null;
                        if (result?.Count == 64 || raw.sqlite3_column_type(refsStmt, 0) != raw.SQLITE_BLOB)
                            return null;
                        ReadOnlySpan<byte> blob = raw.sqlite3_column_blob(refsStmt, 0);
                        if (!ConversationMetadata.TryReadReference(blob, out string target))
                            return null;
                        (result ??= []).Add(target);
                    }
                }
            }
            finally
            {
                db?.Dispose();
            }

            if (!Stable()) return null;
            verifiedLen = stamp.Size;
            verifiedMtimeTicks = stamp.LastWriteUtcTicks;
            return result?.ToArray() ?? [];
        }
        catch (Exception e) when (e is IOException or SqliteException or UnauthorizedAccessException
            or InvalidOperationException or OverflowException or InvalidCastException or ArgumentException)
        { return null; }
    }
}
