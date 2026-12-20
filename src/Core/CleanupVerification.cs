using System.IO;
using AntigravityCleaner.Perf;

namespace AntigravityCleaner;

public sealed partial class CleanerEngine
{
    internal CleanupVerification VerifyIds(HashSet<string> ids)
    {
        if (ids.Count == 0 || ids.Any(id => !Guid.TryParseExact(id, "D", out var guid) || guid == Guid.Empty))
            throw new ArgumentException("复验 ID 无效");
        var prior = new ScanResult();
        prior.TargetConvIdsForDb.UnionWith(ids);
        var opts = new CleanupOptions
        {
            IncludeDeletedTrees = false, IncludeSubagents = false, IncludeOrphans = false,
            IncludeUpdater = false, IncludeCaches = false, DryRunCli = true
        };
        return VerifyCleanup(prior, opts, false, _ => { }, independent: true);
    }

    // Keep the apply mutex until verification finishes. The second scan never deletes.
    internal CleanupVerification VerifyCleanup(ScanResult before, CleanupOptions opts,
        bool partial, Action<string> log, bool independent = false, bool indexIndependentBatch = false)
    {
        bool InScope(CleanupAction a) => !partial || (!a.RequiresOffline && a.Kind != ActionKind.DbRows);
        var paths = before.Actions.Where(a => InScope(a) && a.Kind != ActionKind.DbRows)
            .Select(a => a.TargetPath!).ToHashSet(PlatformPaths.PathComparer);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!partial && opts.IncludeVacuum && !before.DbLoadFailed)
        {
            ids.UnionWith(before.TargetConvIdsForDb);
            ids.UnionWith(before.StaleDbRows);
            // Include sidecars and directories absent at preview time but recreated since.
            foreach (var id in ids)
                paths.UnionWith(ConversationPaths(id));
        }

        var report = new CleanupVerification
        {
            CheckedPaths = paths.Count, TargetIds = ids.Count,
            DeferredItems = before.Actions.Count(a => !InScope(a))
        };
        // A path can become ineligible (e.g. newly protected) without disappearing.
        foreach (var path in paths)
        {
            try
            {
                SafeDeleter.CheckAncestors(path);
                if (!SafeDeleter.TryAttributes(path, out _))
                {
                    report.VerifiedAbsentPaths.Add(path);
                    continue;
                }
                report.RemainingPaths++;
                log($"[复扫·仍存在] {path}");
            }
            catch (FileNotFoundException) { report.VerifiedAbsentPaths.Add(path); }
            catch (DirectoryNotFoundException) { report.VerifiedAbsentPaths.Add(path); }
            catch (Exception ex)
            {
                report.UnknownPaths++;
                log($"[复扫·无法核实] {path} · {ex.Message}");
            }
        }

        try
        {
            // Only the approved paths count. Newly eligible items belong to the next preview.
            report.PendingItems = report.RemainingPaths;
            if (report.RemainingPaths == 0 && report.UnknownPaths == 0) report.PendingBytes = 0;
            if (ids.Count > 0)
            {
                var remaining = FindRemainingIndexIds(ids, independent ? null : before.Hub.Exists,
                    out bool hubUnknown, out bool refUnknown);
                if (hubUnknown)
                {
                    report.RetryTargetChecks = true;
                    report.Error = "复扫时辅助索引缺失或已变化，无法确认全部清理完成";
                    log("[复扫·索引受限] " + report.Error);
                }
                else if (refUnknown)
                {
                    report.RetryTargetChecks = true;
                    report.Error = "复扫时部分会话库的外部引用无法核实，无法确认全部清理完成";
                    log("[复扫·引用受限] " + report.Error);
                }
                if ((!hubUnknown && !refUnknown) || remaining.Count > 0) report.RemainingIds = remaining.Count;
                foreach (var id in remaining) log($"[复扫·索引、关联引用或异常条目仍存在] {id}");
            }
            else if (before.DbLoadFailed || before.HasUnverifiedIndexedRefs)
            {
                report.IndexExcluded = true;
                report.UnrelatedChecksLimited = indexIndependentBatch;
                string reason = before.DbLoadFailed ? "索引不可读，本轮保留会话" : "部分引用无法核实，本轮保留会话";
                if (!indexIndependentBatch) report.Error = reason;
                log("[复扫·索引受限] " + reason);
            }

            // Verification inside Apply still holds its own intent marker.
            // For a stand-alone check a pre-existing marker is an unresolved operation.
            if (report.Error == null && independent && SafeDeleter.TryAttributes(MarkerPath, out _))
            {
                report.Error = "仍有未完成清理记录，独立复扫不能确认全部完成";
                log("[复扫·待核实] " + report.Error);
            }
        }
        catch (Exception ex)
        {
            _lastSnapshot = null;
            report.UnrelatedChecksLimited = false;
            report.RetryTargetChecks = true;
            report.Error = "复扫未完成，请重新扫描并查看日志";
            log($"[复扫·异常] {ex.Message}");
        }
        return report;
    }

    private HashSet<string> FindRemainingIndexIds(HashSet<string> targets, bool? expectedHub,
        out bool hubUnknown, out bool refUnknown)
    {
        refUnknown = false;
        var state = LoadSqliteStateOnly();
        if (state.DbLoadFailed) throw new IOException(state.DbLoadError);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Use the freshly read tables directly. Avoid building an array of
        // IDs for every row when the verification set contains few targets.
        foreach (var id in targets)
            if (state.Records.ContainsKey(id) || state.ParentRowIds.Contains(id) || state.FtsUuids.Contains(id))
                found.Add(id);
        foreach (var parent in state.ParentLinks.Values)
            if (targets.TryGetValue(parent, out var target)) found.Add(target);
        foreach (var record in state.Records.Values)
        {
            if (record.Relation is not { } relation) continue;
            if (targets.TryGetValue(relation.RootId, out var root)) found.Add(root);
            if (relation.ParentId != null && targets.TryGetValue(relation.ParentId, out var direct))
                found.Add(direct);
        }
        var hub = HubIndex.Read(HubPath, shared: true);
        hubUnknown = (expectedHub == true || state.HasRawSummary)
            && (!hub.Exists || (hub.Summaries.Count == 0 && hub.Markers.Count == 0));
        found.UnionWith(targets.Where(hub.Contains));
        if (expectedHub.HasValue) return found;

        // Standalone VerifyIds has no preflight, so it must also audit external references.
        SafeDeleter.CheckAncestors(ConvDir);
        if (!FastFs.TryGetPathInfoStrict(ConvDir, out var convDirInfo)) return found;
        if (!convDirInfo.IsDirectory || convDirInfo.IsReparsePoint)
        {
            refUnknown = true;
            return found;
        }

        var files = FastFs.ListDirectory(ConvDir, requireComplete: true);
        int unknown = 0;
        void Inspect(FastEntry entry)
        {
            if (!entry.Name.EndsWith(".db", PlatformPaths.PathComparison)) return;
            string dbId = entry.Name[..^3];
            if (!ParseCache.IsUuid(dbId.AsSpan())) return;
            var refs = entry.IsDirectory || entry.IsReparsePoint ? null
                : ReferenceAudit.TryReadAnyParentReferencesPreChecked(ConvDir, dbId, out _, out _);
            if (refs == null)
            {
                Interlocked.Exchange(ref unknown, 1);
                return;
            }
            foreach (var reference in refs)
                if (targets.Contains(reference))
                    lock (found) found.Add(reference);
        }
        if (files.Count < 32)
            foreach (var entry in files) Inspect(entry);
        else
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = FastFs.OptimalConcurrency }, Inspect);
        refUnknown = unknown != 0;
        return found;
    }
}
