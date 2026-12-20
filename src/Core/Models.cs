using System.IO;

namespace AntigravityCleaner;

public enum ClientProfile { Desktop, AgyCli }

public enum CleanupCategory
{
    DeletedTrees = 1,
    IdleSubagents = 2,
    OrphansAndLocks = 3,
    UpdaterInstallers = 4,
    LegacyGeminiAppData = 5,
    SafeBrowserCaches = 6,
    SqliteVacuum = 7,
    OptInActiveScratch = 8,
    OptInGlobalScratch = 9
}

public enum ActionKind
{
    Directory,
    File,
    DbRows
}

public sealed class CleanupOptions
{
    public bool IncludeDeletedTrees { get; set; } = true;
    public bool IncludeSubagents { get; set; } = true;
    public bool IncludeOrphans { get; set; } = true;
    public bool IncludeUpdater { get; set; } = true;
    public bool IncludeLegacy { get; set; }
    public bool IncludeCaches { get; set; } = true;
    public bool IncludeVacuum { get; set; } = true;

    public bool CleanActiveScratch { get; set; } = false;
    public bool CleanGlobalScratch { get; set; } = false;
    public bool IncludePinned { get; set; } = false;

    public int MinReuseKeep { get; set; } = 1;
    public int IdleDays { get; set; } = 7;
    public HashSet<string> OnlyIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ConfirmedDeletedRoots { get; } = new(StringComparer.OrdinalIgnoreCase);
    public double LegacyDays { get; set; } = 5.0;
    public double GraceMinutes { get; set; } = 15.0;
    public double IntervalDays { get; set; } = 7.0;
    public bool Notify { get; set; } = true;
    public bool NotifyErrorsOnly { get; set; } = false;
    public bool AutoMode { get; set; } = false;
    public bool DryRunCli { get; set; } = false;
    public bool ApplyCli { get; set; } = false;
    public bool YesCli { get; set; } = false;
    public bool UseRecycleBin { get; set; } = true;
}

public sealed class ConvRecord
{
    public required string ConvId { get; init; }
    public string ParentId { get; set; } = "";
    public int NestingDepth { get; set; }
    public string AgentName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Status { get; set; } = "";
    public bool NotFullyIdle { get; set; }
    public bool Killed { get; set; }
    public string Source { get; set; } = "";
    public string LastInput { get; set; } = "";
    public string LastModified { get; set; } = "";
    internal ConversationRelation? Relation { get; set; }
    internal string? RelationError { get; set; }
    internal string? SummaryHash { get; set; }
    internal int? WorkflowStep => Relation?.WorkflowStep;
    public bool InSummaries { get; set; }
    public bool Archived { get; set; }
    public bool Pinned { get; set; }
    public bool Starred { get; set; }
}

public sealed class CleanupAction
{
    public required CleanupCategory Category { get; init; }
    public required ActionKind Kind { get; init; }
    public string? TargetPath { get; init; }
    public long SizeBytes { get; init; }
    public int FileCount { get; init; }
    public required string Reason { get; init; }
    public string? ConvId { get; init; }
    public bool RequiresOffline { get; init; }
    internal string? DirManifestHash { get; init; }
    internal string? FileContentSha256 { get; init; }
    internal long LastWriteFileTime { get; init; }
    internal Perf.ResidualFileWitness? ApprovedResidual { get; init; }

    public string FormattedSize => Formatters.FormatSize(SizeBytes);
    public string DisplayPath
    {
        get
        {
            if (string.IsNullOrEmpty(TargetPath)) return "(SQLite 索引库)";
            if (TargetPath.Length <= 46) return TargetPath;
            string fileName = Path.GetFileName(TargetPath);
            return fileName.Length > 42 ? fileName[..18] + "…" + fileName[^22..]
                : "…" + TargetPath[^44..];
        }
    }
}

public sealed class ProtectedConvView
{
    public required string ShortId { get; init; }
    public required string FullId { get; init; }
    public required string Badge { get; init; }
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public long SizeBytes { get; init; }
    public bool IsWhitelisted { get; set; }
    public string FormattedSize => SizeBytes > 0 ? Formatters.FormatSize(SizeBytes) : "";
}

public sealed class ScanTimings
{
    public double ProcessMs { get; set; }
    public double DbMs { get; set; }
    public double FsMs { get; set; }
    public double RelationMs { get; set; }
    public double ReuseMs { get; set; }
    public double TotalMs { get; set; }
    public bool FromMemorySnapshot { get; set; }
}

// Derived solely from metadata already held by this scan. Never store these display hints on disk.
internal sealed record MissingReviewMember(string Id, string? Title, string? AgentName, int? Step, DateTime LastActivityUtc);

public sealed record MissingRoot(string RootId, int Children, string Example)
{
    internal string MembersHash { get; init; } = "";
    internal string[] MemberIds { get; init; } = [];
    internal MissingReviewMember[] ReviewMembers { get; init; } = [];
    internal long LastPresentRevision { get; set; }
    internal bool SameEvidence(MissingRoot other) => MembersHash == other.MembersHash;

    // A root-level confirmation never extends to newly discovered members after a refresh.
    internal static bool SameConfirmedGroups(ScanResult before, ScanResult after, HashSet<string> roots)
    {
        if (after.DbLoadFailed || after.Interrupted) return false;
        var expected = before.MissingRoots.Where(x => roots.Contains(x.RootId)).ToDictionary(x => x.RootId,
            StringComparer.OrdinalIgnoreCase);
        var current = after.MissingRoots.Where(x => roots.Contains(x.RootId)).ToArray();
        return current.Length == roots.Count && current.All(g => expected.TryGetValue(g.RootId, out var old)
            && old.SameEvidence(g));
    }

    public int MissingSamples { get; internal set; }
    public DateTimeOffset? LastPresentUtc { get; internal set; }
    public DateTimeOffset? LastMissingUtc { get; internal set; }
    public bool ConfirmedThisScan { get; internal set; }
    public string ReviewState => ConfirmedThisScan ? "confirmed" :
        Observation == "absent-again" ? "review" : "uncertain";
    public long Bytes { get; init; }
    public string Observation { get; internal set; } = "unknown";
    public DateTimeOffset? FirstMissingUtc { get; internal set; }
    public int WorkflowCount { get; init; }
    public int[] WorkflowSteps { get; init; } = [];
}

public sealed class WorkflowSummary
{
    public int Verified { get; internal set; }
    public int Unverified { get; internal set; }
    public int PendingConfirmation { get; internal set; }
    public int Selected { get; internal set; }
    public long PendingBytes { get; internal set; }
}

internal sealed record TargetEvidence(string ParentId, string RootId, int? Step, DateTime Activity,
    string? SummaryHash, string LastModified, string LastInput, string AncestorsKey = "");


public sealed class ScanResult
{
    public ClientProfile Profile { get; internal set; }
    public bool PeerReadLimited { get; internal set; }
    internal HubIndex Hub { get; set; } = new();
    internal List<Perf.FastEntry> ConversationFiles { get; set; } = [];
    public bool HistoryUnavailable { get; internal set; }
    public bool UsedIndexSnapshot { get; internal set; }
    internal bool ObservationLimited => DbLoadFailed || HistoryUnavailable || Interrupted
        || !Hub.Exists || Hub.Summaries.Count == 0;
    public bool Interrupted { get; internal set; }
    public List<MissingRoot> MissingRoots { get; } = [];
    public WorkflowSummary Workflows { get; } = new();
    internal Dictionary<string,TargetEvidence> Evidence { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string,string> TargetParents { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> RunningProcesses { get; } = [];
    public bool IsAntigravityRunning => RunningProcesses.Count > 0;
    public bool DbLoadFailed { get; set; }
    public string DbLoadError { get; set; } = "";
    public bool HasUnverifiedIndexedRefs { get; internal set; }
    public string UnverifiedIndexedRefsError { get; internal set; } = "";
    internal bool HasRawSummary { get; set; }
    public HashSet<string> WhitelistedPrefixes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<CleanupAction> Actions { get; } = [];
    public List<ProtectedConvView> ProtectedActiveUsers { get; } = [];
    public List<ProtectedConvView> KeptReusedSubagents { get; } = [];
    public HashSet<string> TargetConvIdsForDb { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> StaleDbRows { get; } = new(StringComparer.OrdinalIgnoreCase);
    public long ActiveProtectedTotalBytes { get; set; }
    public long OptInActiveScratchBytes { get; set; }
    public int OptInActiveScratchFiles { get; set; }
    public long OptInGlobalScratchBytes { get; set; }
    public int OptInGlobalScratchFiles { get; set; }
    public long DbFreelistBytes { get; set; }
    public DateTime ScanTimestampUtc { get; init; } = DateTime.UtcNow;
    public double ScanDurationMs { get; set; }
    public ScanTimings Timings { get; } = new();

    public long TotalReclaimableBytes => Actions.Sum(a => a.SizeBytes);
    public int TotalFiles => Actions.Where(a => a.Kind != ActionKind.DbRows).Sum(a => a.FileCount);
}

internal readonly record struct CleanupActionKey(CleanupCategory Category, ActionKind Kind, string Path, string ConvId)
{
    internal static CleanupActionKey From(CleanupAction action) =>
        new(action.Category, action.Kind, action.TargetPath is { Length: > 0 } target
            ? System.IO.Path.GetFullPath(target) : "", action.ConvId ?? "");

    public bool Equals(CleanupActionKey other) =>
        Category == other.Category && Kind == other.Kind
        && PlatformPaths.PathComparer.Equals(Path, other.Path)
        && StringComparer.OrdinalIgnoreCase.Equals(ConvId, other.ConvId);

    public override int GetHashCode() =>
        HashCode.Combine(Category, Kind, PlatformPaths.PathComparer.GetHashCode(Path ?? ""),
            StringComparer.OrdinalIgnoreCase.GetHashCode(ConvId ?? ""));
}

internal enum CleanupCompletion { Unconfirmed, Complete, CompleteWithUnrelatedLimitations, Partial }

public sealed class ApplyResult
{
    internal CleanupCompletion Completion { get; set; }
    internal HashSet<CleanupActionKey> VerifiedVisualActions { get; } = [];
    public CleanupVerification? Verification { get; internal set; }
    public int ExitCode { get; set; }
    public int OkCount { get; set; }
    public int SkippedCount { get; set; }
    public int FailCount { get; set; }
    public long RecycledBytes { get; set; }
    public long ProcessedBytes => FreedBytes + RecycledBytes;
    public long FreedBytes { get; set; }
    public string? BackupPath { get; set; }
    internal Recovery.RecoveryRecord IndexBackup { get; set; }
    public string? LogPath { get; set; }
    public List<string> Lines { get; } = [];
}

public sealed class CleanupVerification
{
    // Global scan diagnostics stay visible to CLI and scheduler; they need not
    // invalidate proof of an explicitly index-independent batch.
    internal bool UnrelatedChecksLimited { get; set; }
    internal bool RetryTargetChecks { get; set; }
    internal HashSet<string> VerifiedAbsentPaths { get; } = new(PlatformPaths.PathComparer);
    internal bool TargetsVerified => (Error == null || UnrelatedChecksLimited)
        && UnknownPaths == 0 && RemainingPaths == 0
        && (TargetIds == 0 || RemainingIds == 0) && PendingItems.HasValue;
    public int CheckedPaths { get; internal set; }
    public int RemainingPaths { get; internal set; }
    public int UnknownPaths { get; internal set; }
    public int TargetIds { get; internal set; }
    public int? RemainingIds { get; internal set; }
    public int DeferredItems { get; internal set; }
    public bool IndexExcluded { get; internal set; }
    public int? NewPaths { get; internal set; }
    public long? PendingBytes { get; internal set; }
    public int? PendingItems { get; internal set; }
    public string? Error { get; internal set; }
    public bool Passed => Error == null && UnknownPaths == 0 && RemainingPaths == 0
        && (TargetIds == 0 || RemainingIds == 0) && PendingItems.HasValue;

    public string Summary
    {
        get
        {
            string text = $"路径残留 {RemainingPaths}/{CheckedPaths}";
            if (UnknownPaths > 0) text += $" · 无法核实 {UnknownPaths}";
            if (TargetIds > 0) text += $" · 索引残留 {RemainingIds?.ToString() ?? "未知"}/{TargetIds}";
            if (IndexExcluded) text += " · 索引受限，未纳入核验";
            if (DeferredItems > 0) text += $" · 延后 {DeferredItems} 项";
            if (NewPaths > 0) text += $" · 新出现 {NewPaths} 项";
            if (PendingBytes is long bytes) text += PendingItems == 0 ? " · 范围内待清 0 项"
                : $" · 范围内待清 {PendingItems} 项（{Formatters.FormatSize(bytes)}）";
            if (Error != null) text += $" · {Error}";
            return text;
        }
    }
}

public static class Formatters
{
    public static string FormatSize(long bytes)
    {
        if (bytes < 0) bytes = 0;
        double val = bytes;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int idx = 0;
        while (val >= 1024.0 && idx < units.Length - 1)
        {
            val /= 1024.0;
            idx++;
        }
        return idx == 0 ? $"{bytes} B" : $"{val:0.00} {units[idx]}";
    }

    public static string FormatCompactCount(int count)
    {
        if (count < 0) count = 0;
        if (count >= 1_000_000) return $"{count / 1_000_000.0:0.0}M";
        if (count >= 1_000) return $"{count / 1_000.0:0.0}k";
        return count.ToString();
    }
}
