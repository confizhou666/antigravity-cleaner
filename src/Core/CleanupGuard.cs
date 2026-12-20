using System.IO;
using AntigravityCleaner.Perf;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner;

public sealed partial class CleanerEngine
{
    // All entry points share the same last-mile validation, including scheduled jobs.
    public ApplyResult Apply(ScanResult approved, CleanupOptions opts, bool unlockedOnly = false,
        Action<string>? onLog = null, Action<int, int, string>? onProgress = null)
    {
        ApplyResult Stop(string message)
        {
            var result = new ApplyResult { ExitCode = 2 };
            result.Lines.Add("[中止] " + message);
            onLog?.Invoke(result.Lines[0]);
            return result;
        }

        using var gate = new Mutex(false, @"Local\AntigravityCleaner-Apply");
        try
        {
            if (!gate.WaitOne(0)) return Stop("已有其他清理任务在运行。");
        }
        catch (AbandonedMutexException) { /* Re-scan before using the abandoned lock. */ }
        try
        {
            if (SafeDeleter.TryAttributes(MarkerPath, out _))
                return Stop("发现未完成清理，请运行 --inspect-interrupted 核对，再用 --ack-interrupted 归档。");
            if (!ExactScope(approved, opts) || (opts.OnlyIds.Count > 0 && unlockedOnly))
                return Stop("实际范围与指定 ID 不一致。");
            if (opts.AutoMode && opts.IncludeLegacy)
                return Stop("无人值守自动模式禁止清理旧版目录。");
            onProgress?.Invoke(0, 1, "正在重新核对清单与白名单…");
            if (!unlockedOnly && ClientStarted()) return Stop("客户端正在运行，未执行离线清理。");
            ScanResult current;
            try
            {
                current = ScanCore(opts, bypassParseCache: true, forExecution: !unlockedOnly);
            }
            catch (Exception ex) when (IsVerificationFailure(ex))
            {
                return Stop(ex.Message);
            }
            if (!ExactScope(current, opts) || !MatchesPreview(approved, current, opts, unlockedOnly))
                return Stop("清单、索引或白名单已变化，本次未删除。请检查刷新后的明细。");
            // Post-verification requires the companion index for modern schemas.
            // Fail before the first file action if it is already unavailable.
            if (!unlockedOnly && current.HasRawSummary && !current.Hub.Exists && current.TargetConvIdsForDb.Count > 0)
                return Stop("缺少客户端辅助索引，本次未删除任何文件。请打开反重力并等待同步完成，退出后重新扫描。");
            if (!unlockedOnly && current.Hub.Exists && current.TargetConvIdsForDb.Count > 0
                && current.TargetConvIdsForDb.Count >= current.Hub.Summaries.Count && current.Hub.Markers.Count == 0)
                return Stop("清单会清空客户端辅助索引，已保留全部目标。");
            if (!unlockedOnly && opts.IncludeVacuum && !current.DbLoadFailed)
            {
                try { EnsureIndexResourcesReady(current); }
                catch (Exception ex) when (IsVerificationFailure(ex))
                {
                    return Stop(ex.Message);
                }
            }
            return ApplyVerified(current, opts, unlockedOnly, onLog, onProgress);
        }
        catch
        {
            _lastSnapshot = null;
            throw;
        }
        finally
        {
            gate.ReleaseMutex();
        }
    }

    internal static bool MatchesPreview(ScanResult approved, ScanResult current, CleanupOptions opts, bool partial)
    {
        if (approved.Profile != current.Profile || approved.DbLoadFailed != current.DbLoadFailed ||
            approved.HasUnverifiedIndexedRefs != current.HasUnverifiedIndexedRefs ||
            !current.WhitelistedPrefixes.SetEquals(approved.WhitelistedPrefixes)) return false;

        bool Selected(CleanupAction a) => (!partial || !a.RequiresOffline) && a.Category switch
        {
            CleanupCategory.DeletedTrees => opts.IncludeDeletedTrees,
            CleanupCategory.IdleSubagents => opts.IncludeSubagents,
            CleanupCategory.OrphansAndLocks => opts.IncludeOrphans,
            CleanupCategory.UpdaterInstallers => opts.IncludeUpdater,
            CleanupCategory.LegacyGeminiAppData => !opts.AutoMode && opts.IncludeLegacy,
            CleanupCategory.SafeBrowserCaches => opts.IncludeCaches,
            CleanupCategory.OptInActiveScratch => !opts.AutoMode && opts.CleanActiveScratch,
            CleanupCategory.OptInGlobalScratch => !opts.AutoMode && opts.CleanGlobalScratch,
            _ => false
        };

        static (CleanupCategory, ActionKind, string?, string?, long, int, bool, string?, string?, long, ResidualFileWitness?) Key(CleanupAction a) =>
            (a.Category, a.Kind, a.TargetPath, a.ConvId, a.SizeBytes, a.FileCount, a.RequiresOffline,
                a.DirManifestHash, a.FileContentSha256, a.LastWriteFileTime, a.ApprovedResidual);
        var expected = approved.Actions.Where(Selected).Select(Key).ToHashSet();
        var actual = current.Actions.Where(a => a.Kind != ActionKind.DbRows && (!partial || !a.RequiresOffline));
        if (!expected.SetEquals(actual.Select(Key))) return false;
        if (partial || !opts.IncludeVacuum) return true;
        if (approved.MissingRoots.Any(g => g.ConfirmedThisScan) || current.MissingRoots.Any(g => g.ConfirmedThisScan))
        {
            var prior = approved.MissingRoots.ToDictionary(g => g.RootId, StringComparer.OrdinalIgnoreCase);
            foreach (var group in current.MissingRoots.Where(g => g.ConfirmedThisScan))
                if (!prior.TryGetValue(group.RootId, out var old) || !old.ConfirmedThisScan ||
                    !old.SameEvidence(group)) return false;
        }
        if (current.TargetConvIdsForDb.Count > 0 && approved.Hub.Digest != current.Hub.Digest) return false;
        var targets = approved.Actions.Where(Selected).Where(a => a.ConvId != null &&
            a.Category is CleanupCategory.DeletedTrees or CleanupCategory.IdleSubagents)
            .Select(a => a.ConvId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!targets.SetEquals(current.Evidence.Keys)
            || !current.TargetConvIdsForDb.SetEquals(targets.Where(approved.TargetConvIdsForDb.Contains))) return false;
        foreach (var id in targets)
            if (!approved.Evidence.TryGetValue(id, out var before)
                || !current.Evidence.TryGetValue(id, out var after) || before != after) return false;

        // A full UI preview includes unchecked categories. Only allow a subset of
        // the previously displayed index operations, never additional IDs.
        return current.TargetConvIdsForDb.IsSubsetOf(approved.TargetConvIdsForDb)
            && current.StaleDbRows.IsSubsetOf(approved.StaleDbRows)
            && (!current.Actions.Any(a => a.Kind == ActionKind.DbRows)
                || approved.Actions.Any(a => a.Kind == ActionKind.DbRows));
    }

    private static string[] ParseAncestors(TargetEvidence evidence)
    {
        if (evidence.ParentId.Length == 0) return []; // Standalone CLI brain directory.
        if (!string.IsNullOrEmpty(evidence.AncestorsKey))
            return evidence.AncestorsKey.Split('|', StringSplitOptions.RemoveEmptyEntries);
        if (string.Equals(evidence.ParentId, evidence.RootId, StringComparison.OrdinalIgnoreCase))
            return [evidence.RootId];
        return [evidence.ParentId, evidence.RootId];
    }

    private static bool IsVerificationFailure(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException
            or SqliteException or OverflowException or InvalidCastException or ArgumentException;

    // All member directories are direct children of AgyDir. Walk the shared
    // prefix once per pass, then probe each child strictly before enumerating it.
    // No directory or absence result survives this call.
    private bool HasUnknownMember(string id, bool requireAbsent = false)
    {
        if (!ParseCache.IsUuid(id.AsSpan())) return true;
        SafeDeleter.CheckAncestors(AgyDir);
        foreach (var dir in new[] { ConvDir, AnnotDir, ChapterTitlesDir, PresenceDir, BrainDir, WorktreesDir })
        {
            if (!FastFs.TryGetPathInfoStrict(dir, out var info)) continue;
            if (!info.IsDirectory || info.IsReparsePoint) return true;
            foreach (var member in FastFs.ListDirectory(dir, requireComplete: true, conversationStem: id))
            {
                string name = member.Name;
                if (!name.StartsWith(id, StringComparison.OrdinalIgnoreCase)
                    || (name.Length > id.Length && name[id.Length] != '.')) continue;
                if (requireAbsent || !KnownSessionEntry(dir, PlatformPaths.PathComparer.Equals(dir, BrainDir)
                    || PlatformPaths.PathComparer.Equals(dir, WorktreesDir), name[id.Length..],
                        member.IsDirectory, member.IsReparsePoint)) return true;
            }
        }
        return requireAbsent && !NoConversationFiles(id);
    }

    private bool HasProtectedAncestorFiles(string id)
    {
        if (!ParseCache.IsUuid(id.AsSpan())) return true;
        SafeDeleter.CheckAncestors(AgyDir);
        var annotations = AnnotDir;
        if (FastFs.TryGetPathInfoStrict(annotations, out var dir) && (!dir.IsDirectory || dir.IsReparsePoint))
            return true;
        string annotation = Path.Combine(annotations, id + ".pbtxt");
        if (FastFs.TryGetPathInfoStrict(annotation, out var file))
        {
            if (file.IsDirectory || file.IsReparsePoint) return true;
            var flags = _parseCache.ParseAndCachePbtxt(annotation, file.Size, file.LastWriteUtcTicks, 0, true);
            if (flags.PinnedTrue || flags.ArchivedTrue || flags.StarredTrue) return true;
        }
        var chapters = ChapterTitlesDir;
        return FastFs.TryGetPathInfoStrict(chapters, out dir) && (!dir.IsDirectory || dir.IsReparsePoint)
            || FastFs.TryGetPathInfoStrict(Path.Combine(chapters, id + ".pb"), out _)
            || FastFs.HasEntryOrExtensionMatch(BrowserRecDir, id);
    }

    // Read-only readiness check, not a reservation or an authorization. Keep
    // the schema checks, content checks and commit-time checks independent.
    internal void EnsureIndexResourcesReady(ScanResult scan)
    {
        if (scan.TargetConvIdsForDb.Count == 0 && scan.StaleDbRows.Count == 0) return;
        EnsureIndexFileReady(SummariesDbPath, "汇总库");
        if (scan.TargetConvIdsForDb.Count != 0 && scan.Hub.Exists)
            EnsureIndexFileReady(HubPath, "辅助索引");
    }

    internal static void EnsureIndexFileReady(string path, string label)
    {
        try
        {
            SafeDeleter.CheckAncestors(path);
            if (!FastFs.TryGetPathInfoStrict(path, out var info) || info.IsDirectory || info.IsReparsePoint)
                throw new IOException("路径不可用。");
            if (info.IsReadOnly)
                throw new IOException("文件为只读。");

            // Open an existing file for reading only. Do not create a test file,
            // change attributes, or hold a handle across callbacks or mutations.
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (RandomAccess.GetLength(file) == 0) throw new IOException("文件为空。");
        }
        catch (Exception ex) when (IsVerificationFailure(ex) || ex is NotSupportedException or System.Security.SecurityException)
        {
            throw new IOException($"{label}未就绪，已停止处理。请检查文件是否可用、只读或被占用。", ex);
        }
    }

    private void PrecheckIndexWritableSchema()
    {
        SafeDeleter.CheckAncestors(SummariesDbPath);
        if (!FastFs.TryGetPathInfoStrict(SummariesDbPath, out var info) || info.IsDirectory || info.IsReparsePoint)
            throw new IOException("汇总库不存在或路径异常。");
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = SummariesDbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 2
        };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using var tx = conn.BeginTransaction();
        if (!HasTable(conn, tx, "conversation_summaries"))
            throw new IOException("汇总库缺少 conversation_summaries 表。");
        CheckIndexForeignKeys(conn, tx);
    }

    private bool MembersUnchanged(List<CleanupAction> actions, ScanResult scan, int firstRemaining = 0)
    {
        try
        {
            if (!scan.WhitelistedPrefixes.SetEquals(GetKeepPrefixes())) return false;
            if (actions[0].ConvId is { } id)
            {
                if (!scan.Evidence.TryGetValue(id, out var evidence) || HasUnknownMember(id)
                    || HasProtectedAncestorFiles(id)) return false;
                foreach (var anc in ParseAncestors(evidence))
                {
                    bool missing = actions[0].Category == CleanupCategory.DeletedTrees
                        && StringComparer.OrdinalIgnoreCase.Equals(anc, evidence.RootId);
                    if (HasUnknownMember(anc, requireAbsent: missing) || HasProtectedAncestorFiles(anc)) return false;
                    if (missing) continue;
                    string db = Path.Combine(ConvDir, anc + ".db");
                    if (!FastFs.TryGetPathInfoStrict(db, out var info) || info.IsDirectory || info.IsReparsePoint
                        || FastFs.TryGetPathInfoStrict(db + "-journal", out _)
                        || FastFs.TryGetPathInfoStrict(db + "-wal", out var wal) && wal.Size != 0) return false;
                }
                // A new workspace, attachment or sidecar must stop the whole group.
                var remaining = actions.Skip(firstRemaining).Select(a => a.TargetPath).ToHashSet(PlatformPaths.PathComparer);
                foreach (string member in ConversationPaths(id))
                    if (!remaining.Contains(member) && SafeDeleter.TryAttributes(member, out _)) return false;
            }

            foreach (var action in actions.Skip(firstRemaining))
            {
                string path = action.TargetPath!;
                SafeDeleter.CheckAncestors(path);

                if (action.ApprovedResidual is { } approved)
                {
                    if (!FastFs.TryCaptureResidualWitness(path, out var live) || live != approved) return false;
                    continue;
                }

                if (!FastFs.TryGetPathInfoStrict(path, out var file) || file.IsReparsePoint
                    || file.IsDirectory != (action.Kind == ActionKind.Directory)) return false;
                if (!file.IsDirectory)
                {
                    if (file.Size != action.SizeBytes) return false;
                    if ((action.ConvId != null || action.LastWriteFileTime != 0) && file.LastWriteFileTime != action.LastWriteFileTime) return false;
                    if (action.FileContentSha256 != null && FastFs.ComputeFileSha256(path) != action.FileContentSha256)
                        return false;
                    if (action.Category == CleanupCategory.OptInGlobalScratch && file.LastWriteTimeUtc > scan.ScanTimestampUtc)
                        return false;
                    continue;
                }
                if (action.Category == CleanupCategory.UpdaterInstallers)
                {
                    var entry = new FastEntry(path, Path.GetFileName(path), file.Attributes, 0, file.LastWriteFileTime);
                    if (!IsStalePendingUpdaterDir(entry, DateTime.UtcNow, out long pb, out int pf)
                        || pb != action.SizeBytes || pf != action.FileCount) return false;
                }
                if (action.ConvId == null)
                {
                    bool cache = action.Category == CleanupCategory.SafeBrowserCaches;
                    if (cache && action.DirManifestHash == null) continue;
                    if (!FastFs.CaptureDirManifest(path, true,
                        out var hash, out long bytes, out int files, out var newest, out bool hasUnsafe, MaxManifestContentHashBytes)
                        || hasUnsafe || hash != action.DirManifestHash || bytes != action.SizeBytes || files != action.FileCount
                        || (!cache && action.Category != CleanupCategory.UpdaterInstallers && newest > scan.ScanTimestampUtc))
                        return false;
                    continue;
                }

                if (path.Equals(Path.Combine(WorktreesDir, action.ConvId), PlatformPaths.PathComparison))
                {
                    if (!FastFs.VerifiedEmpty(path)) return false;
                    continue;
                }
                var brain = FastFs.GetBrainDirStats(path);
                if (brain.HasErrorsOrReparse || brain.HasWorkFiles || brain.ScratchFiles != 0
                    || brain.TotalBytes != action.SizeBytes || brain.TotalFiles != action.FileCount
                    || brain.NewestUtc > scan.Evidence[action.ConvId].Activity) return false;
            }
            return true;
        }
        catch (Exception e) when (IsVerificationFailure(e))
        { return false; }
    }

    // Re-read the actual rows under SQLite's write lock. Nothing from the file
    // phase authorizes deleting a changed row or severing a newly added edge.
    private void ValidateIndexBeforeDelete(SqliteConnection db, SqliteTransaction tx, ScanResult scan)
    {
        var state = new SqliteLoadResult();
        ReadIndex(db, tx, state);
        var targets = scan.TargetConvIdsForDb;
        foreach (var (child, parent) in state.ParentLinks)
            if (targets.Contains(parent) && !targets.Contains(child))
                throw new IOException("发现新的下级会话，保留索引。");
        foreach (var row in state.Records.Values)
            if (!targets.Contains(row.ConvId) && row.Relation is { } link
                && (targets.Contains(link.RootId) || link.ParentId != null && targets.Contains(link.ParentId)))
                throw new IOException("发现新的归属关系，保留索引。");

        var deleted = scan.Actions.Where(a => a.Category == CleanupCategory.DeletedTrees && a.ConvId != null)
            .Select(a => a.ConvId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Only the immutable SQL snapshot may share validated chain suffixes.
        // Disk state, including shared ancestors, is read afresh for every ID.
        var resolvedRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in targets)
        {
            if (!scan.Evidence.TryGetValue(id, out var evidence)
                || !state.Records.TryGetValue(id, out var row) || !row.InSummaries
                || row.RelationError != null || row.Archived || state.FtsArchived.Contains(id)
                || row.NotFullyIdle || row.Status != "CASCADE_RUN_STATUS_IDLE"
                || row.LastModified != evidence.LastModified || row.LastInput != evidence.LastInput
                || row.SummaryHash != evidence.SummaryHash || row.WorkflowStep != evidence.Step
                || state.ParentLinks.GetValueOrDefault(id) != evidence.ParentId
                || HasUnknownMember(id, requireAbsent: true)
                || !TryResolveRoot(state.Records, state.ParentLinks, row, out var resolved, resolvedRoots)
                || !StringComparer.OrdinalIgnoreCase.Equals(resolved, evidence.RootId))
                throw new IOException("会话已变化，保留索引。");
            string root = evidence.RootId;
            string cursor = id;
            foreach (var anc in ParseAncestors(evidence))
            {
                if (!StringComparer.OrdinalIgnoreCase.Equals(state.ParentLinks.GetValueOrDefault(cursor), anc))
                    throw new IOException("上级归属已变化，保留索引。");
                cursor = anc;
                bool absentRoot = deleted.Contains(id) && StringComparer.OrdinalIgnoreCase.Equals(anc, root);
                bool removed = targets.Contains(anc);
                if (HasUnknownMember(anc, requireAbsent: absentRoot || removed) || (!absentRoot && !removed
                    && (!FastFs.TryGetPathInfoStrict(Path.Combine(ConvDir, anc + ".db"), out var ancDb)
                        || ancDb.IsDirectory || ancDb.IsReparsePoint)))
                    throw new IOException("上级文件状态已变化，保留索引。");
                if (!absentRoot && !removed && HasProtectedAncestorFiles(anc))
                    throw new IOException("上级出现受保护附属文件，保留索引。");
                if (!deleted.Contains(id) && !string.Equals(anc, root, StringComparison.OrdinalIgnoreCase))
                {
                    if (!state.Records.TryGetValue(anc, out var mid) || !mid.InSummaries || mid.RelationError != null
                        || mid.NotFullyIdle || mid.Status != "CASCADE_RUN_STATUS_IDLE" || mid.Archived || state.FtsArchived.Contains(anc))
                        throw new IOException("中间上级状态已变化，保留索引。");
                }
            }
            if (!StringComparer.OrdinalIgnoreCase.Equals(cursor, root))
                throw new IOException("上级归属已变化，保留索引。");
            if (deleted.Contains(id)
                ? (state.HasRawSummary && (!scan.Hub.Exists || (scan.Hub.Summaries.Count == 0 && scan.Hub.Markers.Count == 0)))
                    || state.Records.ContainsKey(root) || state.ParentRowIds.Contains(root)
                    || state.FtsUuids.Contains(root)
                : !state.Records.TryGetValue(root, out var top) || !top.InSummaries || top.RelationError != null
                    || top.NestingDepth != 0 || !string.IsNullOrEmpty(top.AgentName) || state.ParentLinks.ContainsKey(root)
                    || top.NotFullyIdle || top.Status != "CASCADE_RUN_STATUS_IDLE" || top.Archived || state.FtsArchived.Contains(root)
                    || (scan.Hub.Exists && top.SummaryHash != scan.Hub.Summaries.GetValueOrDefault(root)))
                throw new IOException("主对话状态已变化，保留索引。");
        }
        if (!scan.WhitelistedPrefixes.SetEquals(GetKeepPrefixes()))
            throw new IOException("白名单已变化，保留索引。");
    }

    private static void CheckIndexForeignKeys(SqliteConnection db, SqliteTransaction tx)
    {
        // An incoming FK belongs to the referencing table, even when it
        // lives outside the three tables that the cleaner knows how to edit.
        using var fk = db.CreateCommand();
        fk.Transaction = tx;
        fk.CommandText = """
            SELECT 1
            FROM main.sqlite_schema AS s
            JOIN pragma_foreign_key_list(s.name, 'main') AS f
            WHERE s.type = 'table'
              AND (lower(s.name) IN ('conversation_summaries','conversation_parents','conversations_fts')
                   OR lower(f."table") IN ('conversation_summaries','conversation_parents','conversations_fts'))
            LIMIT 1
            """;
        if (fk.ExecuteScalar() != null)
            throw new IOException("存在关联汇总索引的外键约束，已保留文件和索引。");
    }
}
