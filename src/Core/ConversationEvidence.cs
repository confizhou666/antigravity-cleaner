using System.Collections.Concurrent;
using System.IO;
using AntigravityCleaner.Perf;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace AntigravityCleaner;

public sealed partial class CleanerEngine
{
    // Merge only after reading both SQL sources. An explicit parent is a veto
    // against reinterpreting a row as a root-level workflow task.
    private static void LinkMetadata(SqliteLoadResult state)
    {
        foreach (var r in state.Records.Values)
        {
            if (r.Relation is not { } relation) continue;
            var cmp = StringComparer.OrdinalIgnoreCase;
            if (relation.WorkflowStep != null)
            {
                if (r.NestingDepth != 0 || string.IsNullOrWhiteSpace(r.AgentName)
                    || !string.IsNullOrEmpty(r.ParentId) || cmp.Equals(r.ConvId, relation.RootId))
                {
                    r.RelationError = "工作流归属冲突";
                    continue;
                }
                state.ParentLinks.Add(r.ConvId, relation.RootId);
            }
            else if (relation.ParentId != null)
            {
                if (!cmp.Equals(relation.ParentId, r.ParentId) || r.NestingDepth <= 0
                    || cmp.Equals(r.ConvId, relation.RootId)) r.RelationError = "父级记录冲突";
            }
            else if (!cmp.Equals(relation.RootId, r.ConvId) || !string.IsNullOrEmpty(r.ParentId)
                     || r.NestingDepth != 0)
                r.RelationError = "会话身份冲突";
        }
    }

    private (HashSet<string> IndexedReferences, bool HasUnverifiedIndexedRefs) VerifyRelations(
        SqliteLoadResult state, HashSet<string> diskIds,
        Dictionary<string, List<FileEntryRef>> convFilesByCid, ConcurrentBag<string> unsafeEntries,
        int scanGen, bool bypassParseCache)
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (state.DbLoadFailed) return (referenced, false);

        // Each conversation database must establish its own reference format.
        // A legacy summary schema is not evidence that external references are absent.
        var childChecks = new List<ConvRecord>();
        var rootRefChecks = new List<ConvRecord>();
        foreach (var r in state.Records.Values)
        {
            if (!diskIds.Contains(r.ConvId)) continue;
            if (r.RelationError == null && r.Relation is { } link && (link.WorkflowStep != null || link.ParentId != null))
                childChecks.Add(r);
            else if (r.InSummaries)
                rootRefChecks.Add(r);
        }

        if (childChecks.Count == 0 && rootRefChecks.Count == 0)
            return (referenced, false);

        try
        {
            SafeDeleter.CheckAncestors(ConvDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            foreach (var r in childChecks)
                r.RelationError = "会话库无法核实";
            return (referenced, true);
        }

        HashSet<string>? unsafeSet = !bypassParseCache && !unsafeEntries.IsEmpty
            ? unsafeEntries.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var extraRefs = new ConcurrentBag<string>();
        int unverifiedIndexedRefs = 0;

        bool TryExtractDbStamp(string convId, out long dbLen, out long dbMtimeTicks)
        {
            dbLen = -1;
            dbMtimeTicks = 0;
            if ((unsafeSet != null && unsafeSet.Contains(convId))
                || !convFilesByCid.TryGetValue(convId, out var cfiles))
                return false;
            for (int i = 0; i < cfiles.Count; i++)
            {
                var f = cfiles[i];
                if (f.SortOrder == 0)
                {
                    dbLen = f.Size;
                    dbMtimeTicks = FastFs.FileTimeToUtcTicks(f.LastWriteFileTime);
                }
                else if (f.SortOrder == 1 && f.Size != 0)
                {
                    return false;
                }
            }
            return dbLen >= 0;
        }

        if (childChecks.Count > 0)
        {
            Parallel.ForEach(childChecks, new ParallelOptions { MaxDegreeOfParallelism = FastFs.OptimalConcurrency }, r =>
            {
                try
                {
                    string path = Path.Combine(ConvDir, r.ConvId + ".db");
                    if (!bypassParseCache && r.SummaryHash != null
                        && TryExtractDbStamp(r.ConvId, out long dbLen, out long dbMtimeTicks)
                        && _parseCache.TryGetRelationOk(path, dbLen, dbMtimeTicks, r.SummaryHash, scanGen))
                    {
                        return;
                    }

                    if (!MatchConversationFile(path, r.ConvId, r.Relation!.Value, out long verifiedLen, out long verifiedMtimeTicks))
                    {
                        r.RelationError = "会话库与摘要不一致";
                        // Still audit parent_references on mismatched child/workflow DBs so any trusted reference protects its target,
                        // and any unreadable/WAL/identity-broken DB conservatively pauses session cleanup.
                        var refs = ReferenceAudit.TryReadAnyParentReferencesPreChecked(ConvDir, r.ConvId, out _, out _);
                        if (refs == null)
                            Interlocked.Exchange(ref unverifiedIndexedRefs, 1);
                        else
                            foreach (var target in refs) extraRefs.Add(target);
                    }
                    else if (!bypassParseCache && r.SummaryHash != null)
                    {
                        _parseCache.SetRelationOk(path, verifiedLen, verifiedMtimeTicks, r.SummaryHash, scanGen);
                    }
                }
                catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException
                    or InvalidOperationException or ArgumentException or InvalidCastException or OverflowException)
                {
                    r.RelationError = "会话库无法核实";
                    Interlocked.Exchange(ref unverifiedIndexedRefs, 1);
                }
            });
        }

        if (rootRefChecks.Count > 0)
        {
            Parallel.ForEach(rootRefChecks, new ParallelOptions { MaxDegreeOfParallelism = FastFs.OptimalConcurrency }, r =>
            {
                string? path = !bypassParseCache && r.SummaryHash != null ? Path.Combine(ConvDir, r.ConvId + ".db") : null;
                if (path != null && r.SummaryHash != null
                    && TryExtractDbStamp(r.ConvId, out long dbLen, out long dbMtimeTicks)
                    && _parseCache.TryGetVerifiedRefs(path, dbLen, dbMtimeTicks, r.SummaryHash, scanGen, out var cachedRefs))
                {
                    foreach (var target in cachedRefs) extraRefs.Add(target);
                    return;
                }

                var refs = ReferenceAudit.TryReadAnyParentReferencesPreChecked(ConvDir, r.ConvId, out long vLen, out long vMtime);
                if (refs == null)
                {
                    Interlocked.Exchange(ref unverifiedIndexedRefs, 1);
                    return;
                }
                foreach (var target in refs) extraRefs.Add(target);
                if (path != null && r.SummaryHash != null)
                    _parseCache.SetVerifiedRefs(path, vLen, vMtime, r.SummaryHash, refs, scanGen);
            });
        }

        foreach (var target in extraRefs)
            referenced.Add(target);
        return (referenced, Volatile.Read(ref unverifiedIndexedRefs) != 0);
    }

    // Include the terminator in the span, as SQLitePCL's string overload does.
    private static ReadOnlySpan<byte> QueryMetaSql => "SELECT cascade_id, trajectory_type FROM trajectory_meta LIMIT 2\0"u8;
    private static ReadOnlySpan<byte> QueryParentRefsSql => "SELECT EXISTS(SELECT 1 FROM parent_references)\0"u8;
    private static readonly byte[] QueryBlobSql = System.Text.Encoding.UTF8.GetBytes(
        $"SELECT CASE WHEN typeof(data)='blob' AND length(data) BETWEEN 1 AND {ConversationMetadata.MaxBytes} THEN data END FROM trajectory_metadata_blob LIMIT 2\0");

    // immutable prevents SQLite creating or modifying sidecars just to inspect
    // a conversation. Never trust this view if uncheckpointed data may exist.
    internal static bool MatchConversationFile(string path, string id, ConversationRelation expected,
        out long verifiedLen, out long verifiedMtimeTicks)
    {
        verifiedLen = -1;
        verifiedMtimeTicks = 0;

        var paths = new ConversationDbPaths(path);
        if (!paths.TryGetDatabase(out var before) || !paths.SidecarsStable()) return false;
        var stamp = (before.Size, before.LastWriteUtcTicks);

        string uri = SafeDeleter.ToImmutableSqliteUri(path);
        int openRc = raw.sqlite3_open_v2(
            uri,
            out var db,
            raw.SQLITE_OPEN_READONLY | raw.SQLITE_OPEN_URI | raw.SQLITE_OPEN_NOMUTEX,
            null);
        try
        {
            if (openRc != raw.SQLITE_OK || db == null)
                throw new IOException($"sqlite3_open_v2 failed ({openRc})");

            if (raw.sqlite3_exec(db, "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;") != raw.SQLITE_OK)
                throw new IOException("PRAGMA setup failed");

            if (raw.sqlite3_prepare_v2(db, QueryMetaSql, out var metaStmt) != raw.SQLITE_OK)
                throw new IOException("trajectory_meta prepare failed");
            using (metaStmt)
            {
                int step1 = raw.sqlite3_step(metaStmt);
                if (step1 != raw.SQLITE_ROW)
                {
                    if (step1 != raw.SQLITE_DONE) throw new IOException($"trajectory_meta step error ({step1})");
                    return false;
                }
                if (raw.sqlite3_column_type(metaStmt, 0) != raw.SQLITE_TEXT
                    || raw.sqlite3_column_type(metaStmt, 1) != raw.SQLITE_INTEGER)
                    return false;
                string cascadeId = raw.sqlite3_column_text(metaStmt, 0).utf8_to_string();
                if (!string.Equals(cascadeId, id, StringComparison.OrdinalIgnoreCase)
                    || raw.sqlite3_column_int64(metaStmt, 1) != 4)
                    return false;
                int step2 = raw.sqlite3_step(metaStmt);
                if (step2 != raw.SQLITE_DONE)
                    return false;
            }

            if (raw.sqlite3_prepare_v2(db, QueryParentRefsSql, out var refsStmt) != raw.SQLITE_OK)
                throw new IOException("parent_references prepare failed");
            using (refsStmt)
            {
                int step = raw.sqlite3_step(refsStmt);
                if (step != raw.SQLITE_ROW)
                    throw new IOException($"parent_references step error ({step})");
                if (raw.sqlite3_column_int64(refsStmt, 0) != 0)
                    return false;
            }

            if (raw.sqlite3_prepare_v2(db, QueryBlobSql, out var blobStmt) != raw.SQLITE_OK)
                throw new IOException("trajectory_metadata_blob prepare failed");
            using (blobStmt)
            {
                int step1 = raw.sqlite3_step(blobStmt);
                if (step1 != raw.SQLITE_ROW)
                {
                    if (step1 != raw.SQLITE_DONE) throw new IOException($"trajectory_metadata_blob step error ({step1})");
                    return false;
                }
                if (raw.sqlite3_column_type(blobStmt, 0) != raw.SQLITE_BLOB)
                    return false;
                ReadOnlySpan<byte> blob = raw.sqlite3_column_blob(blobStmt, 0);
                if (!ConversationMetadata.TryRead(blob, false, out var actual) || expected != actual)
                    return false;
                int step2 = raw.sqlite3_step(blobStmt);
                if (step2 != raw.SQLITE_DONE)
                    return false;
            }
        }
        finally
        {
            db?.Dispose();
        }

        if (!paths.TryGetDatabase(out var after)
            || stamp != (after.Size, after.LastWriteUtcTicks) || !paths.SidecarsStable())
            return false;

        verifiedLen = after.Size;
        verifiedMtimeTicks = after.LastWriteUtcTicks;
        return true;
    }
}
