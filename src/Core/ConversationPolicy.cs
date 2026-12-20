using System.IO;
using AntigravityCleaner.Perf;

namespace AntigravityCleaner;

public sealed partial class CleanerEngine
{
    // NTFS and the index can advance independently. A recent signal can veto expiry,
    // but an old file alone cannot establish the time of the last conversation turn.
    private static DateTime? LastActivity(ScanSnapshot s, ConvRecord r)
    {
        string id = r.ConvId;
        if (!s.ParsedLastModifiedUtc.TryGetValue(id, out var stamp) || stamp == null) return null;
        DateTime latest = stamp.Value.UtcDateTime;
        void Observe(DateTime t) { if (t > latest) latest = t; }
        // AGY writes a zero instant when this agent never received direct input.
        if (!string.IsNullOrWhiteSpace(r.LastInput)
            && r.LastInput.Trim() is not ("0001-01-01 00:00:00+00:00" or "0001-01-01T00:00:00Z"))
        {
            var input = TryParseIsoTimestamp(r.LastInput);
            if (input == null) return null;
            Observe(input.Value.UtcDateTime);
        }
        if (s.ConvFilesByCid.TryGetValue(id, out var files))
            foreach (var f in files)
            {
                // Starting the client touches shared memory and creates empty WALs
                // without a turn. Only discount them after verifying both databases.
                if (r.Relation.HasValue && r.RelationError == null
                    && (f.SortOrder == 2 || f.SortOrder == 1 && f.Size == 0)) continue;
                Observe(DateTime.FromFileTimeUtc(f.LastWriteFileTime));
            }
        if (s.BrainStatsByCid.TryGetValue(id, out var brain)) Observe(brain.NewestUtc);
        if (s.AnnotFilesByCid.TryGetValue(id, out var annotations))
            foreach (var f in annotations) Observe(DateTime.FromFileTimeUtc(f.LastWriteFileTime));
        if (s.ChapterFilesByCid.TryGetValue(id, out var chapters))
            foreach (var f in chapters) Observe(DateTime.FromFileTimeUtc(f.LastWriteFileTime));
        if (s.PresenceLockByCid.TryGetValue(id, out var presence))
            Observe(DateTime.FromFileTimeUtc(presence.LastWriteFileTime));
        return latest;
    }

    // An ordinary edge consumes one depth level. A workflow may make exactly
    // one final depth-zero hop to its owner, never to another task.
    private static bool TryResolveRoot(Dictionary<string, ConvRecord> records,
        Dictionary<string, string> parents, ConvRecord rec, out string root,
        Dictionary<string, string>? resolved = null)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        root = rec.ConvId;
        string? declaredRoot = null;
        int depth = rec.NestingDepth;
        if (depth < 0 || depth > records.Count) return false;
        while (parents.TryGetValue(root, out var up))
        {
            if (!records.TryGetValue(root, out var link) || link.RelationError != null
                || link.NestingDepth != depth) return false;
            // Only a validated suffix from this evaluation is reusable. Check
            // the joining depth above and the child's declared owner below.
            if (resolved != null && resolved.TryGetValue(root, out var owner))
            {
                root = owner;
                depth = 0;
                break;
            }
            if (!Guid.TryParseExact(up, "D", out var guid) || guid == Guid.Empty) return false;
            if (link.Relation is { } evidence)
            {
                declaredRoot ??= evidence.RootId;
                if (!cmp.Equals(evidence.RootId, declaredRoot)) return false;
            }
            if (link.WorkflowStep.HasValue)
            {
                if (depth != 0 || parents.ContainsKey(up) || !cmp.Equals(up, declaredRoot)) return false;
            }
            else if (depth-- <= 0 || !cmp.Equals(link.ParentId, up)) return false;
            root = up;
        }
        if (depth != 0 || declaredRoot != null && !cmp.Equals(root, declaredRoot)
            || records.TryGetValue(root, out var top)
                && (top.NestingDepth != 0 || !string.IsNullOrWhiteSpace(top.AgentName))) return false;
        // Populate only after the complete chain passes, including the terminal
        // owner. No result is carried across scans, live reads, or transactions.
        if (resolved != null)
        {
            string cursor = rec.ConvId;
            while (!cmp.Equals(cursor, root) && resolved.TryAdd(cursor, root))
                cursor = parents[cursor];
        }
        return true;
    }

    private IEnumerable<string> ConversationPaths(string id)
    {
        foreach (string suffix in new[] { ".db", ".db-wal", ".db-shm", ".db-journal" })
            yield return Path.Combine(ConvDir, id + suffix);
        yield return Path.Combine(BrainDir, id);
        yield return Path.Combine(WorktreesDir, id);
        yield return Path.Combine(AnnotDir, id + ".pbtxt");
        yield return Path.Combine(PresenceDir, id + ".lock");
        yield return Path.Combine(AgyDir, "chapter_titles", id + ".pb");
        yield return Path.Combine(BrowserRecDir, id);
    }

    private bool NoConversationFiles(string id)
    {
        try
        {
            if (!ParseCache.IsUuid(id.AsSpan())) return false;
            // The ten paths share AgyDir. Check that prefix once here, then
            // check each distinct direct parent and each leaf, including the
            // journal. Do not retain observations across actions or transactions.
            SafeDeleter.CheckAncestors(AgyDir);
            string? lastParent = null;
            foreach (var path in ConversationPaths(id))
            {
                string? parent = Path.GetDirectoryName(path);
                if (parent == null || !PlatformPaths.PathComparer.Equals(Path.GetDirectoryName(parent), AgyDir))
                    return false;
                if (!PlatformPaths.PathComparer.Equals(parent, lastParent) && FastFs.TryGetPathInfoStrict(parent, out var dir)
                    && (!dir.IsDirectory || dir.IsReparsePoint)) return false;
                lastParent = parent;
                if (SafeDeleter.TryAttributes(path, out _)) return false;
            }
            if (FastFs.HasEntryOrExtensionMatch(BrowserRecDir, id))
                return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    // A veto on any ancestor also vetoes its descendants, both at scan and at commit.
    private static string? ProtectionReason(string id, ConvRecord? row, bool locked,
        bool unsafeEntry, bool hasDb, bool unmerged)
        => !ParseCache.IsUuid(id.AsSpan()) || id == "00000000-0000-0000-0000-000000000000" ? "标识异常"
            : locked ? "手动保护"
            : unsafeEntry ? "未知文件或链接"
            : row == null || !row.InSummaries ? "索引不完整"
            : unmerged ? "会话库还有未合并的写入"
            : row.RelationError != null ? row.RelationError
            : row.Pinned || row.Starred ? "置顶或星标"
            : row.Archived ? "已归档"
            : row.NotFullyIdle || row.Status != "CASCADE_RUN_STATUS_IDLE" ? "运行中或状态不明"
            : !hasDb ? "会话文件缺失"
            : null;

    // Keep the filename grammar in one place. An additional or mis-typed
    // entry with a known conversation stem protects that entire branch.
    private bool KnownSessionEntry(string directory, bool directories, string suffix, bool isDirectory, bool link)
    {
        if (link || isDirectory != directories) return false;
        if (directories) return suffix.Length == 0;
        suffix = PlatformPaths.FoldCase(suffix);
        return PlatformPaths.PathComparer.Equals(directory, ConvDir) ? suffix is ".db" or ".db-wal" or ".db-shm"
            : PlatformPaths.PathComparer.Equals(directory, AnnotDir) ? suffix == ".pbtxt"
            : PlatformPaths.PathComparer.Equals(directory, ChapterTitlesDir) ? suffix == ".pb" : suffix == ".lock";
    }

    private void EvaluateConversations(ScanSnapshot s, CleanupOptions opts, ScanResult result,
        List<string> keep, HashSet<string> protectedIds, HashSet<string> scheduled,
        HashSet<string> activeUsers, DateTime now)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        var rules = new Dictionary<string,string>(cmp);
        var blocked = new HashSet<string>(cmp);
        var eligible = new Dictionary<string,(CleanupCategory Kind, string Reason, DateTime Activity)>(cmp);
        var roots = new Dictionary<string,string>(s.ParentLinks.Count, cmp);
        var absent = new Dictionary<string,bool>(cmp);
        var parents = s.ParentLinks;
        var matcher = new WhitelistMatcher(keep);
        bool Locked(string id) => matcher.IsMatch(id) || cmp.Equals(id, _currentConvId);
        bool RootAbsent(string id, bool exceptBrain = false) => !s.Hub.Contains(id) && !s.Records.ContainsKey(id) && !s.FtsUuids.Contains(id)
            && !s.ConvFilesByCid.ContainsKey(id) && (exceptBrain || !s.DiskBrainUuids.Contains(id))
            && !s.WorktreeByCid.ContainsKey(id) && !s.AnnotFilesByCid.ContainsKey(id)
            && !s.ChapterFilesByCid.ContainsKey(id) && !s.BrowserRecIds.Contains(id)
            && !s.PresenceLockByCid.ContainsKey(id)
            && !s.UnsafeIds.Contains(id);
        foreach (var id in s.AllKnownSorted)
        {
            s.Records.TryGetValue(id, out var r);
            if (r?.WorkflowStep != null)
            {
                if (!s.DbLoadFailed && r.RelationError == null && s.DiskDbUuids.Contains(id)) result.Workflows.Verified++;
                else result.Workflows.Unverified++;
            }
            string? why = s.PeerActiveIds.Contains(id) ? "另一端仍在使用" : s.DbLoadFailed ? "索引不可用" :
                ProtectionReason(id, r, Locked(id), s.UnsafeIds.Contains(id), s.DiskDbUuids.Contains(id),
                    s.ConvFilesByCid.TryGetValue(id, out var files) && files.Any(f => f.SortOrder == 1 && f.Size > 0));
            if (IsCli && r == null && !s.DbLoadFailed && !s.PeerActiveIds.Contains(id) && !Locked(id)
                && id != Guid.Empty.ToString("D") && RootAbsent(id, exceptBrain: true)
                && !s.ChildrenOf.ContainsKey(id) && s.BrainStatsByCid.TryGetValue(id, out var brain))
            {
                double days = (now - brain.NewestUtc).TotalDays;
                bool due = opts.IdleDays >= 1 && days >= opts.IdleDays;
                if (brain.HasErrorsOrReparse || brain.HasWorkFiles || brain.ScratchFiles != 0 || brain.ScratchBytes != 0)
                    why = "含工作文件";
                else if (s.HasUnverifiedIndexedRefs) why = "外部引用未核实";
                else if (brain.NewestUtc <= new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc) || brain.NewestUtc > now)
                    why = "活动时间不明";
                else if (s.RunningProcesses.Count > 0 && days * 1440 < opts.GraceMinutes)
                    why = "近期活动";
                else if (opts.IncludeDeletedTrees && opts.OnlyIds.Count == 0 &&
                    (due || !opts.AutoMode && opts.ConfirmedDeletedRoots.Contains(id)))
                {
                    string reason = due ? $"原对话已消失且闲置 {(int)days} 天" : "已确认提前清理";
                    AddConvDeletionActions(result, s, id, CleanupCategory.DeletedTrees, reason);
                    result.Evidence[id] = new("", id, null, brain.NewestUtc, null, "", "");
                    scheduled.Add(id);
                    continue;
                }
                else why = $"闲置 {(int)days} 天";
            }
            if (why != null)
            {
                rules[id] = why;
                blocked.Add(id);
                protectedIds.Add(id);
            }
        }

        // Protect descendants even if their parent is a whitelist-only, absent ID.
        var queue = new Queue<string>(blocked);
        foreach (var parent in s.ChildrenOf.Keys)
            if ((Locked(parent) || s.PeerActiveIds.Contains(parent)) && blocked.Add(parent)) queue.Enqueue(parent);
        while (queue.TryDequeue(out var next))
            if (s.ChildrenOf.TryGetValue(next, out var children))
                foreach (var child in children)
                    if (blocked.Add(child))
                    {
                        rules[child] = s.PeerActiveIds.Contains(next) ? "另一端仍在使用" : "上级受保护";
                        queue.Enqueue(child);
                    }

        foreach (var id in s.AllKnownSorted)
        {
            if (blocked.Contains(id) || scheduled.Contains(id)) continue;
            var rec = s.Records[id];
            if (!parents.ContainsKey(id))
            {
                if (rec.NestingDepth == 0 && string.IsNullOrWhiteSpace(rec.AgentName))
                    activeUsers.Add(id);
                else rules[id] = "父级证据不足";
                continue;
            }
            if (!TryResolveRoot(s.Records, parents, rec, out string root, roots))
            { rules[id] = "父子关系不明"; continue; }

            if (s.WorktreeByCid.TryGetValue(id, out var tree) && !tree.Empty
                || s.BrainStatsByCid.TryGetValue(id, out var bs) && (bs.HasWorkFiles || bs.ScratchFiles > 0 || bs.ScratchBytes > 0))
            { rules[id] = "含工作文件"; continue; }
            var activity = LastActivity(s, rec);
            if (activity == null || activity > now)
            { rules[id] = "活动时间不明"; continue; }
            double days = (now - activity.Value).TotalDays;
            string name = !string.IsNullOrWhiteSpace(rec.Title) ? rec.Title :
                !string.IsNullOrWhiteSpace(rec.AgentName) ? rec.AgentName : Short8(id);
            if (rec.WorkflowStep is int step) name += $" · 工作流第 {step} 步";
            if (s.RunningProcesses.Count > 0 && days * 1440 < opts.GraceMinutes)
            { rules[id] = "近期活动"; continue; }
            if (!s.Records.ContainsKey(root))
            {
                if (!absent.TryGetValue(root, out bool gone)) absent[root] = gone = RootAbsent(root);
                if (!gone) { rules[id] = "父级数据仍在"; continue; }
                eligible[id] = (CleanupCategory.DeletedTrees, name, activity.Value);
            }
            else if (opts.OnlyIds.Count == 0 && opts.IncludeSubagents && opts.IdleDays >= 1 && days >= opts.IdleDays)
                eligible[id] = (CleanupCategory.IdleSubagents, $"{name} · 闲置 {(int)days} 天", activity.Value);
            else rules[id] = $"闲置 {(int)days} 天";
        }

        // Retaining any descendant must not sever its chain. A recent parent may
        // still keep working while its independent, older child expires.
        foreach (var id in s.AllKnownSorted)
        {
            if (eligible.ContainsKey(id)) continue;
            string cursor = id;
            while (parents.TryGetValue(cursor, out var parent) && eligible.Remove(parent))
            {
                rules[parent] = "下级仍在保留";
                cursor = parent;
            }
        }

        var missing = eligible.Keys.Where(id => eligible[id].Kind == CleanupCategory.DeletedTrees)
            .ToLookup(id => roots[id], cmp);
        foreach (var group in missing)
        {
            string root = group.Key;
            // A protected sibling or descendant keeps the entire missing-root group intact.
            bool complete = group.Prepend(root).All(parent => !s.ChildrenOf.TryGetValue(parent, out var children)
                || children.All(eligible.ContainsKey));
            double groupIdleDays = (now - group.Max(id => eligible[id].Activity)).TotalDays;
            bool due = opts.IdleDays >= 1 && groupIdleDays >= opts.IdleDays;
            bool confirmed = !opts.AutoMode && opts.ConfirmedDeletedRoots.Contains(root);
            bool selected = complete && opts.IncludeDeletedTrees && opts.IncludeVacuum && !s.HasUnverifiedIndexedRefs
                && (confirmed || due && opts.OnlyIds.Count == 0);
            if (complete && !due)
            {
                var example = s.Records[group.First()];
                var workflows = group.Where(id => s.Records[id].WorkflowStep.HasValue).ToArray();
                result.MissingRoots.Add(new(root, group.Count(),
                    string.IsNullOrWhiteSpace(example.Title) ? example.AgentName : example.Title)
                {
                    MemberIds = group.ToArray(), ConfirmedThisScan = selected,
                    ReviewMembers = group.Select(id => new MissingReviewMember(id, s.Records[id].Title, s.Records[id].AgentName, s.Records[id].WorkflowStep, eligible[id].Activity)).ToArray(),
                    MembersHash = Key(string.Join("|", group.Order(StringComparer.OrdinalIgnoreCase)
                        .Select(id => id + "/" + parents[id] + "/" + s.Records[id].SummaryHash
                            + "/" + eligible[id].Activity.Ticks))),
                    Bytes = group.Sum(id => ConvDiskSize(id, s)),
                    WorkflowCount = workflows.Length,
                    WorkflowSteps = workflows.Select(id => s.Records[id].WorkflowStep!.Value).Distinct().Order().ToArray()
                });
                if (!selected)
                {
                    result.Workflows.PendingConfirmation += workflows.Length;
                    result.Workflows.PendingBytes += workflows.Sum(id => ConvDiskSize(id, s));
                }
            }
            foreach (var id in group)
            {
                if (selected)
                {
                    var plan = eligible[id];
                    string reason = due ? $"原对话已消失且闲置 {(int)groupIdleDays} 天" : "已勾选提前清理";
                    eligible[id] = (plan.Kind, $"{plan.Reason} · {reason}", plan.Activity);
                }
                else
                {
                    rules[id] = !complete ? "同组有受保护的会话" : due ? "未选中" : $"同组闲置 {(int)groupIdleDays} 天";
                    eligible.Remove(id);
                }
            }
        }
        // TryResolveRoot already proved the path acyclic. Retain each complete
        // ordered path for execution, reusing the parent's evidence when present.
        var path = new List<string>();
        var pendingChains = new Dictionary<string, string>(cmp);
        string AncestorsKey(string id, string parent, string root)
        {
            if (cmp.Equals(parent, root)) return parent;
            if (pendingChains.Remove(id, out var ready)) return ready;
            if (result.Evidence.TryGetValue(parent, out var prior))
                return string.Concat(parent, "|", prior.AncestorsKey);
            if (pendingChains.TryGetValue(parent, out var tail))
                return string.Concat(parent, "|", tail);
            path.Clear();
            path.Add(parent);
            while (parents.TryGetValue(parent, out var next))
            {
                if (path.Count >= parents.Count) throw new InvalidDataException("父子关系出现循环");
                path.Add(next);
                parent = next;
            }
            if (!cmp.Equals(parent, root)) throw new InvalidDataException("父子关系已变化");
            string chain = string.Join('|', path);
            // UUID sort order may visit a child first. Materialize only suffixes
            // already needed by selected ancestors, keeping result order intact.
            int offset = 0;
            for (int i = 0; i < path.Count - 2; i++)
            {
                string ancestor = path[i];
                if (!eligible.ContainsKey(ancestor) || result.Evidence.ContainsKey(ancestor)
                    || pendingChains.ContainsKey(ancestor)) break;
                offset += ancestor.Length + 1;
                pendingChains.Add(ancestor, chain[offset..]);
            }
            return chain;
        }
        foreach (var id in s.AllKnownSorted)
        {
            if (scheduled.Contains(id)) continue;
            if (eligible.TryGetValue(id, out var plan) && opts.IncludeVacuum && !s.HasUnverifiedIndexedRefs)
            {
                AddConvDeletionActions(result, s, id, plan.Kind, plan.Reason);
                result.TargetParents[id] = parents[id];
                var rec = s.Records[id];
                result.Evidence[id] = new(parents[id], roots[id], rec.WorkflowStep, plan.Activity,
                    rec.SummaryHash, rec.LastModified, rec.LastInput, AncestorsKey(id, parents[id], roots[id]));
                if (rec.WorkflowStep != null) result.Workflows.Selected++;
                scheduled.Add(id);
                continue;
            }
            if (eligible.ContainsKey(id) && s.HasUnverifiedIndexedRefs)
                rules[id] = "外部引用未核实，暂停清理";
            protectedIds.Add(id);
            long bytes = ConvDiskSize(id, s);
            if (activeUsers.Contains(id) && opts.CleanActiveScratch && !opts.AutoMode
                && s.BrainStatsByCid.TryGetValue(id, out var brain)) bytes = Math.Max(0, bytes - brain.ScratchBytes);
            result.ActiveProtectedTotalBytes += bytes;
            s.Records.TryGetValue(id, out var r);
            bool sub = parents.ContainsKey(id) || r?.NestingDepth > 0 || !string.IsNullOrWhiteSpace(r?.AgentName);
            string badge = rules.GetValueOrDefault(id) ?? (sub ? "已保留" : "主对话");
            string title = !string.IsNullOrWhiteSpace(r?.Title) ? r.Title :
                !string.IsNullOrWhiteSpace(r?.AgentName) ? r.AgentName : $"本地会话 {Short8(id)}";
            var item = new ProtectedConvView
            {
                ShortId = Short8(id), FullId = id, SizeBytes = bytes, Badge = badge, Title = title,
                Detail = r?.WorkflowStep is int step ? $"工作流第 {step} 步 · 主对话 {Short8(r.Relation!.Value.RootId)}"
                    : parents.TryGetValue(id, out var pid) ? $"上级 {Short8(pid)}" : Short8(id),
                IsWhitelisted = matcher.IsMatch(id)
            };
            (sub ? result.KeptReusedSubagents : result.ProtectedActiveUsers).Add(item);
        }
    }
}
