using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner;

internal static class StorageAudit
{
    // This is an inventory, entirely separate from the action planner. Never
    // serialize paths, prompts, filenames, database keys or access exceptions.
    private sealed class Usage
    {
        public long Files { get; set; }
        public long Bytes { get; set; }
        public int SkippedLinks { get; set; }
        public int ReadErrors { get; set; }
    }

    private static bool AuditError(Exception e) => e is IOException or UnauthorizedAccessException
        or InvalidOperationException or InvalidDataException or SqliteException or ArgumentException;

    private static SortedDictionary<string,Usage> Measure(string path, bool profile)
    {
        var sizes = new SortedDictionary<string,Usage>();
        Usage Of(string category)
        {
            if (!sizes.TryGetValue(category, out var u)) sizes.Add(category, u = new());
            return u;
        }
        string Category(string name) => PlatformPaths.FoldCase(name) switch
        {
            "conversations" or "brain" or "chapter_titles" or "annotations" or "worktrees" or "presence"
                or "scratch" or "sidecar_data" or "plugin_data" or "persistent_terminals" or "crashes"
                or "daemon" or "browser_recordings" or "partitions" or "logs" => name.ToLowerInvariant(),
            "cache" => "pluginCache",
            "plugin_cli_shims" or "builtin" or "mcp" or "bin" or "lib"
                or "knowledge" or "implicit" or "context_state" => "pluginAssets",
            "antigravity_state.pbtxt" or "installation_id" => "clientState",
            "cookies" or "local storage" or "session storage" or "indexeddb" or "preferences"
                or "network" or "blob_storage" or "service worker" or "sharedstorage" => "browserAuthAndStorage",
            "code cache" or "gpucache" or "shadercache" or "grshadercache" or "dawnwebgpucache"
                or "dawngraphitecache" or "gpupersistentcache" or "shared dictionary" => "renderCaches",
            "conversation_summaries.db" or "conversation_summaries.db-wal" or "conversation_summaries.db-shm"
                or "agyhub_summaries_proto.pb" or "jetbox_summaries_proto.pb" => "indexes",
            _ => "other"
        };
        var stack = new Stack<(string Path,string? Bucket)>();
        try
        {
            SafeDeleter.CheckAncestors(path);
            if (!SafeDeleter.TryAttributes(path, out _)) return sizes;
            stack.Push((path, profile ? null : "all"));
        }
        catch (Exception e) when (AuditError(e)) { Of("other").ReadErrors++; }
        while (stack.TryPop(out var next))
        {
            try
            {
                foreach (var info in new DirectoryInfo(next.Path).EnumerateFileSystemInfos())
                {
                    string bucket = next.Bucket ?? Category(info.Name);
                    var usage = Of(bucket);
                    try
                    {
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0) { usage.SkippedLinks++; continue; }
                        if (info is DirectoryInfo directory) stack.Push((directory.FullName, bucket));
                        else if (info is FileInfo file) { usage.Bytes += file.Length; usage.Files++; }
                    }
                    catch (Exception e) when (AuditError(e)) { usage.ReadErrors++; }
                }
            }
            catch (Exception e) when (AuditError(e)) { Of(next.Bucket ?? "other").ReadErrors++; }
        }
        return sizes;
    }

    private static HashSet<string> AuditRows(string file, bool privateCopy = false)
    {
        SafeDeleter.CheckAncestors(file);
        if (!File.Exists(file)) throw new IOException();
        var info = new FileInfo(file);
        var stamp = (info.Length, info.LastWriteTimeUtc);
        void CheckStable()
        {
            if (privateCopy) return;
            foreach (var suffix in new[] { "-wal", "-journal" })
                if (SafeDeleter.TryAttributes(file + suffix, out var attrs) &&
                    ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0
                    || new FileInfo(file + suffix).Length > 0)) throw new IOException();
            info.Refresh();
            if (!info.Exists || stamp != (info.Length,info.LastWriteTimeUtc)) throw new IOException();
        }
        CheckStable();
        var rows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = privateCopy ? file : SafeDeleter.ToImmutableSqliteUri(file), Mode = SqliteOpenMode.ReadOnly,
            Pooling = false, DefaultTimeout = 2
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF;";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "PRAGMA quick_check(1)";
        if (cmd.ExecuteScalar() as string != "ok") throw new InvalidDataException();
        cmd.CommandText = "SELECT conversation_id FROM conversation_summaries";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string id = reader.GetString(0);
            if (!Guid.TryParseExact(id, "D", out var parsed) || parsed == Guid.Empty || !rows.Add(id))
                throw new InvalidDataException();
        }
        CheckStable();
        return rows;
    }

    internal static object Reconcile(string root, bool desktop, string? backups)
    {
        try
        {
            SafeDeleter.CheckAncestors(root);
            if (!Directory.Exists(root)) return new { status = "absent" };
            string dbFile = Path.Combine(root, "conversation_summaries.db");
            long walBytes = 0;
            bool walBusy = false;
            foreach (var suffix in new[] { "-wal", "-journal" })
            {
                if (SafeDeleter.TryAttributes(dbFile + suffix, out var attrs))
                {
                    if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) throw new IOException();
                    long len = new FileInfo(dbFile + suffix).Length;
                    if (len > 0) { walBusy = true; walBytes += len; }
                }
            }
            HashSet<string>? rows = walBusy ? null : AuditRows(dbFile);
            if (walBusy && desktop)
            {
                try
                {
                    using var copy = IndexSnapshot.Capture(dbFile);
                    rows = AuditRows(copy.Database, privateCopy: true);
                }
                catch (Exception e) when (AuditError(e)) { rows = null; }
            }
            HubIndex? hub = null;
            try { hub = HubIndex.Read(Path.Combine(root, desktop ? "agyhub_summaries_proto.pb" : "jetbox_summaries_proto.pb"), shared: true); }
            catch (Exception e) when (walBusy && AuditError(e)) { hub = null; rows = null; }
            var disk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var extras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int unknownFiles = 0;
            int unmerged = 0;
            int orphanSidecars = 0;
            long unmatchedBytes = 0;
            string dir = Path.Combine(root,"conversations");
            SafeDeleter.CheckAncestors(dir);
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles())
            {
                if (f.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
                string id = f.Name.Split('.',2)[0];
                if (!Guid.TryParseExact(id, "D", out _)) { unknownFiles++; continue; }
                switch (PlatformPaths.FoldCase(f.Name[id.Length..]))
                {
                    case ".db":
                        disk.Add(id);
                        if (rows != null && !rows.Contains(id)) unmatchedBytes += f.Length;
                        break;
                    case ".db-shm": case ".db-wal": case ".db-journal":
                        if (!File.Exists(Path.Combine(dir,id + ".db"))) orphanSidecars++;
                        if (!f.Name.EndsWith("-shm", PlatformPaths.PathComparison) && f.Length > 0) unmerged++;
                        break;
                    default: unknownFiles++; break;
                }
            }
            var old = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int snapshots = 0, skipped = 0;
            if (backups != null && Directory.Exists(backups))
            {
                SafeDeleter.CheckAncestors(backups);
                foreach (var file in Directory.EnumerateFiles(backups,"conversation_summaries_*.db"))
                {
                    try { old.UnionWith(AuditRows(file)); snapshots++; }
                    catch (Exception e) when (AuditError(e)) { skipped++; }
                }
            }
            // If WAL capture fails, the auxiliary map alone is provisional.
            // Do not turn mismatches into candidates or join ownership across profiles.
            object? differences = null;
            var comparison = rows ?? (hub?.Exists == true && hub.Summaries.Count > 0
                ? hub.Summaries.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase) : null);
            if (desktop && comparison != null)
            {
                var dbOnly = disk.Where(id => !comparison.Contains(id)).ToArray();
                var summaryOnly = comparison.Where(id => !disk.Contains(id)).ToArray();
                int withMarker = summaryOnly.Count(id => hub?.Markers.Contains(id) == true);
                int type22 = 0, referenceCount = 0, indexedReferences = 0;
                foreach (string id in dbOnly)
                {
                    if (ReferenceAudit.TryRead(dir, id) is not { Length: > 0 } references) continue;
                    type22++;
                    referenceCount += references.Length;
                    indexedReferences += references.Count(comparison.Contains);
                }
                differences = new
                {
                    basis = rows == null ? "hub_only_provisional" : walBusy ? "sqlite_snapshot" : "sqlite",
                    databaseOnly = dbOnly.Length, type22WithReferences = type22, referenceCount, indexedReferences,
                    unclassifiedDatabases = dbOnly.Length - type22, summaryOnly = summaryOnly.Length,
                    withMarker, withoutMarker = summaryOnly.Length - withMarker,
                    withoutMarkerInHistory = summaryOnly.Count(id => hub?.Markers.Contains(id) != true && old.Contains(id)),
                    disposition = "preserve"
                };
            }
            if (rows == null)
            {
                return new
                {
                    status = "index_busy_wal", differences,
                    walBytes,
                    diskDatabases = disk.Count,
                    orphanSidecars,
                    unmerged,
                    unknownFiles,
                    hubPresent = hub?.Exists ?? false,
                    hubRows = hub?.Summaries.Count,
                    hubMarkers = hub?.Markers.Count,
                    snapshots,
                    skipped
                };
            }
            var detached = new SortedDictionary<string,int>();
            foreach (var category in new[] { "brain", "chapter_titles", "worktrees", "presence", "annotations", "browser_recordings" })
            {
                string path = Path.Combine(root,category);
                SafeDeleter.CheckAncestors(path);
                if (!Directory.Exists(path)) continue;
                foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
                {
                    var id = item.Name.Split('.',2)[0];
                    if (!Guid.TryParseExact(id, "D", out _) || disk.Contains(id) || rows.Contains(id)) continue;
                    extras.Add(id);
                    detached[category] = detached.GetValueOrDefault(category) + 1;
                }
            }
            int type4WithParentRefs = 0;
            if (desktop)
            {
                foreach (string id in disk)
                {
                    if (!rows.Contains(id)) continue;
                    var t4Refs = ReferenceAudit.TryReadAnyParentReferences(dir, id);
                    if (t4Refs is { Length: > 0 }) type4WithParentRefs++;
                }
            }
            old.ExceptWith(rows);
            return new
            {
                status = walBusy ? "snapshot_checked" : "checked", differences, walBytes, summaryRows = rows.Count, diskDatabases = disk.Count,
                summaryWithoutDatabase = rows.Count(k => !disk.Contains(k)),
                databaseWithoutSummary = disk.Count(k => !rows.Contains(k)), unmatchedBytes,
                orphanSidecars, unmerged, unknownFiles, detached, detachedIds = extras.Count,
                type4WithParentReferences = type4WithParentRefs,
                hubPresent = hub!.Exists, hubRows = hub.Summaries.Count, hubMarkers = hub.Markers.Count,
                hubOnly = hub.Summaries.Keys.Count(k => !rows.Contains(k)),
                missingInHub = hub.Exists ? rows.Count(k => !hub.Summaries.ContainsKey(k)) : (int?)null,
                snapshots, skipped, historyOnly = old.Count, historyOnlyStillOnDisk = old.Count(disk.Contains)
            };
        }
        catch (Exception e) when (AuditError(e)) { return new { status = "unavailable" }; }
    }

    private static object TempProfiles(string local)
    {
        int profiles = 0, unreadable = 0;
        long indexBytes = 0, totalBytes = 0, rows = 0;
        string temp = Path.Combine(local, "Temp");
        try
        {
            SafeDeleter.CheckAncestors(temp);
            var dirs = Directory.EnumerateDirectories(temp, "cockpit-agy-*", SearchOption.TopDirectoryOnly)
                .Concat(Directory.EnumerateDirectories(temp, "agy-plugin-cli-*", SearchOption.TopDirectoryOnly));
            foreach (var folder in dirs)
            {
                try
                {
                    var (fb, _, _) = AntigravityCleaner.Perf.FastFs.GetStats(folder, allowParallelFanOut: false);
                    totalBytes += fb;
                }
                catch { }
                string file = Path.Combine(folder, ".gemini", "antigravity-cli", "conversation_summaries.db");
                try
                {
                    SafeDeleter.CheckAncestors(file);
                    if (!SafeDeleter.TryAttributes(file, out _)) continue;
                    profiles++;
                    indexBytes += new FileInfo(file).Length;
                    rows += AuditRows(file).Count;
                }
                catch (Exception ex) when (AuditError(ex)) { unreadable++; }
            }
        }
        catch (Exception ex) when (AuditError(ex)) { unreadable++; }
        return new { profiles, indexBytes, totalBytes, rows, unreadable };
    }

    internal static int RunAudit(string version)
    {
        var engine = new CleanerEngine();
        string cli = Path.Combine(engine.GeminiDir,"antigravity-cli");
        string backups = Path.Combine(engine.SelfDir,"backups");
        var folders = new Dictionary<string,string>
        {
            ["desktop"] = engine.AgyDir, ["cli"] = cli, ["roaming"] = engine.AppDataAgy,
            ["legacy"] = engine.AppDataGemini
        };
        string? local = Path.GetDirectoryName(engine.LocalUpdater);
        if (!string.IsNullOrEmpty(local))
        {
            // AppContainer can redirect LocalApplicationData into the package sandbox.
            string profileLocal = Path.Combine(Path.GetDirectoryName(engine.GeminiDir)!, "AppData", "Local");
            if (local.Contains("!sandbox.", PlatformPaths.PathComparison) && Directory.Exists(profileLocal))
                local = profileLocal;
            folders["updater"] = Path.Combine(local, "antigravity-updater");
            folders["local"] = Path.Combine(local, "antigravity");
            folders["pulse"] = Path.Combine(local, "AntigravityPulse");
        }
        folders["cleanerBackups"] = backups;
        var inventory = folders.ToDictionary(p => p.Key, p => Measure(p.Value, p.Key is "desktop" or "cli" or "roaming" or "legacy"));
        var payload = new
        {
            version, readOnly = true, inventory,
            desktop = Reconcile(engine.AgyDir, true, backups), cli = Reconcile(cli, false, null),
            temporaryCli = string.IsNullOrEmpty(local) ? null : TempProfiles(local)
        };
        Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions
            { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        return 0;
    }
}
