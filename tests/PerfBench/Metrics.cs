using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AntigravityCleaner.PerfBench;

internal static class NativeIo
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS lpIoCounters);

    internal static IO_COUNTERS ReadCurrent(Process proc)
    {
        if (!GetProcessIoCounters(proc.Handle, out var counters))
            return default;
        return counters;
    }
}

internal sealed record ScanOutputDigest(
    int TargetConvCount,
    string TargetConvIdsSha256,
    int ProtectedConvCount,
    string ProtectedConvIdsSha256,
    int MissingRootCount,
    string MissingRootIdsSha256,
    int ActionCount,
    long TotalReclaimableBytes);

internal sealed record IterationSample(
    int Index,
    double ElapsedMs,
    double CpuMs,
    long TotalAllocatedBytes,
    long CallingThreadAllocatedBytes,
    long ReadTransferBytes,
    long ReadOperations,
    long WriteTransferBytes,
    long OtherTransferBytes,
    long WorkingSetBytes,
    long PeakWorkingSetBytes,
    double ScanProcessMs,
    double ScanDbMs,
    double ScanFsMs,
    double ScanRelationMs,
    bool UsedIndexSnapshot,
    bool DbLoadFailed,
    int ActionCount,
    int ProtectedCount,
    int FailureCount,
    ScanOutputDigest OutputDigest);

internal sealed record ScenarioSummary(
    string Scenario,
    int Scale,
    int Repetitions,
    double MedianMs,
    double P95Ms,
    double MeanMs,
    double MinMs,
    double MaxMs,
    double MeanCpuMs,
    double TotalBatchCpuMs,
    long MedianTotalAllocBytes,
    long P95TotalAllocBytes,
    long MedianThreadAllocBytes,
    long MedianReadTransferBytes,
    long P95ReadTransferBytes,
    long TotalBatchReadTransferBytes,
    long MedianReadOps,
    long PeakWorkingSetBytes,
    long MaxWorkingSetBytes,
    double MedianScanDbMs,
    double MedianScanFsMs,
    double MedianScanRelationMs,
    bool UsedIndexSnapshot,
    int DbLoadFailedCount,
    int ActionCount,
    int ProtectedCount,
    int FailureCount,
    ScanOutputDigest OutputDigest,
    List<IterationSample> Samples);

internal sealed class BenchmarkReport
{
    [JsonPropertyName("tool")] public string Tool { get; set; } = "AntigravityCleaner.PerfBench";
    [JsonPropertyName("productVersion")] public string ProductVersion { get; set; } = "";
    [JsonPropertyName("engineSourceSha256")] public string EngineSourceSha256 { get; set; } = "";
    [JsonPropertyName("testAssemblySha256")] public string TestAssemblySha256 { get; set; } = "";
    [JsonPropertyName("commandLine")] public string CommandLine { get; set; } = "";
    [JsonPropertyName("timestampUtc")] public string TimestampUtc { get; set; } = DateTimeOffset.UtcNow.ToString("O");
    [JsonPropertyName("machine")] public MachineSpec Machine { get; set; } = new();
    [JsonPropertyName("runsPerScenario")] public int RunsPerScenario { get; set; }
    [JsonPropertyName("totalFailureCount")] public int TotalFailureCount { get; set; }
    [JsonPropertyName("datasets")] public List<DatasetFingerprint> Datasets { get; set; } = [];
    [JsonPropertyName("results")] public List<ScenarioSummary> Results { get; set; } = [];
    [JsonPropertyName("uiResults")] public List<UiBenchResult> UiResults { get; set; } = [];
}

internal sealed class MachineSpec
{
    [JsonPropertyName("os")] public string Os { get; set; } = RuntimeInformation.OSDescription;
    [JsonPropertyName("architecture")] public string Architecture { get; set; } = RuntimeInformation.ProcessArchitecture.ToString();
    [JsonPropertyName("dotnet")] public string DotNet { get; set; } = RuntimeInformation.FrameworkDescription;
    [JsonPropertyName("cpuCount")] public int CpuCount { get; set; } = Environment.ProcessorCount;
}

internal sealed record ConvDecisionEntry(
    string IdHash,
    string Decision,
    string Category,
    string SanitizedReason,
    int ActionCount,
    long SizeBytes);

internal sealed record MissingRootDecisionEntry(
    string RootIdHash,
    int Children,
    int WorkflowCount,
    long Bytes,
    string Observation,
    string ReviewState);

internal sealed class DecisionDump
{
    [JsonPropertyName("tool")] public string Tool { get; set; } = "AntigravityCleaner.PerfBench";
    [JsonPropertyName("productVersion")] public string ProductVersion { get; set; } = "";
    [JsonPropertyName("engineSourceSha256")] public string EngineSourceSha256 { get; set; } = "";
    [JsonPropertyName("testAssemblySha256")] public string TestAssemblySha256 { get; set; } = "";
    [JsonPropertyName("commandLine")] public string CommandLine { get; set; } = "";
    [JsonPropertyName("timestampUtc")] public string TimestampUtc { get; set; } = DateTimeOffset.UtcNow.ToString("O");
    [JsonPropertyName("dbLoadFailed")] public bool DbLoadFailed { get; set; }
    [JsonPropertyName("interrupted")] public bool Interrupted { get; set; }
    [JsonPropertyName("datasetFingerprint")] public DatasetFingerprint DatasetFingerprint { get; set; } = new(0, 0, 0, "", "");
    [JsonPropertyName("outputDigest")] public ScanOutputDigest OutputDigest { get; set; } = new(0, "", 0, "", 0, "", 0, 0);
    [JsonPropertyName("entries")] public List<ConvDecisionEntry> Entries { get; set; } = [];
    [JsonPropertyName("missingRoots")] public List<MissingRootDecisionEntry> MissingRoots { get; set; } = [];
    [JsonPropertyName("nonConvActionCounts")] public Dictionary<string, int> NonConvActionCounts { get; set; } = [];
}

internal sealed record ConvDecisionTransition(
    string IdHash,
    string? BaseDecision,
    string? BaseCategory,
    string? BaseReason,
    int BaseActionCount,
    long BaseSizeBytes,
    string? CandDecision,
    string? CandCategory,
    string? CandReason,
    int CandActionCount,
    long CandSizeBytes);

internal sealed record MissingRootDiffEntry(
    string RootIdHash,
    string Change,
    MissingRootDecisionEntry? Baseline,
    MissingRootDecisionEntry? Candidate);

internal sealed record NonConvActionDiffEntry(
    string Category,
    int BaselineCount,
    int CandidateCount,
    int Delta);

internal sealed class DecisionDiffReport
{
    [JsonPropertyName("baselineVersion")] public string BaselineVersion { get; set; } = "";
    [JsonPropertyName("candidateVersion")] public string CandidateVersion { get; set; } = "";
    [JsonPropertyName("baselineEngineSourceSha256")] public string BaselineEngineSourceSha256 { get; set; } = "";
    [JsonPropertyName("candidateEngineSourceSha256")] public string CandidateEngineSourceSha256 { get; set; } = "";
    [JsonPropertyName("baselineTestAssemblySha256")] public string BaselineTestAssemblySha256 { get; set; } = "";
    [JsonPropertyName("candidateTestAssemblySha256")] public string CandidateTestAssemblySha256 { get; set; } = "";
    [JsonPropertyName("datasetScale")] public int DatasetScale { get; set; }
    [JsonPropertyName("datasetFingerprintSha256")] public string DatasetFingerprintSha256 { get; set; } = "";
    [JsonPropertyName("datasetFingerprintMatched")] public bool DatasetFingerprintMatched { get; set; }
    [JsonPropertyName("outputDigestEqual")] public bool OutputDigestEqual { get; set; }
    [JsonPropertyName("baselineDigest")] public ScanOutputDigest BaselineDigest { get; set; } = new(0, "", 0, "", 0, "", 0, 0);
    [JsonPropertyName("candidateDigest")] public ScanOutputDigest CandidateDigest { get; set; } = new(0, "", 0, "", 0, "", 0, 0);
    [JsonPropertyName("addedTargets")] public List<ConvDecisionTransition> AddedTargets { get; set; } = [];
    [JsonPropertyName("removedTargets")] public List<ConvDecisionTransition> RemovedTargets { get; set; } = [];
    [JsonPropertyName("changedReasons")] public List<ConvDecisionTransition> ChangedReasons { get; set; } = [];
    [JsonPropertyName("missingRootDiffs")] public List<MissingRootDiffEntry> MissingRootDiffs { get; set; } = [];
    [JsonPropertyName("nonConvActionDiffs")] public List<NonConvActionDiffEntry> NonConvActionDiffs { get; set; } = [];
}

internal static class BenchmarkRunner
{
    private static readonly Regex UuidRegex = new(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.Compiled);

    private static readonly Regex ShortHexIdRegex = new(
        @"(?<![0-9a-fA-F])[0-9a-fA-F]{8}(?![0-9a-fA-F])",
        RegexOptions.Compiled);

    private static readonly Regex WinPathRegex = new(
        @"(?:[A-Za-z]:\\|\\\\)[^\s""'()]+",
        RegexOptions.Compiled);

    private static readonly string[] ActionArtifactSuffixes =
    [
        " (brain工作区)",
        " (worktree)",
        " (annotation)",
        " (章节标题)",
        " (presence锁)"
    ];

    internal static string HashId16(string id)
    {
        string normalized = id.Trim().ToLowerInvariant();
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(digest).ToLowerInvariant()[..16];
    }

    internal static ScanOutputDigest ComputeOutputDigest(ScanResult scan)
    {
        var targetIds = new List<string>(scan.TargetConvIdsForDb.Count + 8);
        foreach (string id in scan.TargetConvIdsForDb)
            targetIds.Add(id);
        foreach (var action in scan.Actions)
        {
            if (!string.IsNullOrWhiteSpace(action.ConvId))
                targetIds.Add(action.ConvId);
        }

        var (targetCount, targetSha) = HashSortedIds(targetIds);

        var protectedIds = new List<string>(scan.ProtectedActiveUsers.Count + scan.KeptReusedSubagents.Count);
        foreach (var p in scan.ProtectedActiveUsers)
            protectedIds.Add(p.FullId);
        foreach (var p in scan.KeptReusedSubagents)
            protectedIds.Add(p.FullId);
        var (protectedCount, protectedSha) = HashSortedIds(protectedIds);

        var missingRootIds = scan.MissingRoots.Select(r => r.RootId);
        var (missingCount, missingSha) = HashSortedIds(missingRootIds);

        return new ScanOutputDigest(
            TargetConvCount: targetCount,
            TargetConvIdsSha256: targetSha,
            ProtectedConvCount: protectedCount,
            ProtectedConvIdsSha256: protectedSha,
            MissingRootCount: missingCount,
            MissingRootIdsSha256: missingSha,
            ActionCount: scan.Actions.Count,
            TotalReclaimableBytes: scan.TotalReclaimableBytes);
    }

    private static (int Count, string Sha256) HashSortedIds(IEnumerable<string> ids)
    {
        var sorted = ids
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToList();

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        ReadOnlySpan<byte> nl = [(byte)'\n'];
        foreach (string id in sorted)
        {
            hasher.AppendData(Encoding.UTF8.GetBytes(id));
            hasher.AppendData(nl);
        }
        string hex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        return (sorted.Count, hex);
    }

    internal static string SanitizeReason(string? rawReason, bool stripTitlePrefix)
    {
        if (string.IsNullOrWhiteSpace(rawReason))
            return "";

        string s = rawReason.Trim();
        if (stripTitlePrefix)
        {
            foreach (string suffix in ActionArtifactSuffixes)
            {
                if (s.EndsWith(suffix, StringComparison.Ordinal))
                {
                    s = s[..^suffix.Length].TrimEnd();
                    break;
                }
            }

            int sepIdx = s.IndexOf(" · ", StringComparison.Ordinal);
            if (sepIdx >= 0 && sepIdx + 3 < s.Length)
                s = s[(sepIdx + 3)..].Trim();
        }

        s = UuidRegex.Replace(s, "<uuid>");
        s = WinPathRegex.Replace(s, "<path>");
        s = ShortHexIdRegex.Replace(s, "<id>");
        return s;
    }

    internal static DecisionDump BuildDecisionDump(
        ScanResult scan,
        DatasetFingerprint fingerprint,
        string productVersion,
        string engineSourceSha256,
        string testAssemblySha256,
        string commandLine)
    {
        var digest = ComputeOutputDigest(scan);
        var entriesByHash = new Dictionary<string, ConvDecisionEntry>(StringComparer.Ordinal);

        var actionsByConv = new Dictionary<string, List<CleanupAction>>(StringComparer.OrdinalIgnoreCase);
        var nonConvCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);

        foreach (var action in scan.Actions)
        {
            if (string.IsNullOrWhiteSpace(action.ConvId))
            {
                string catKey = action.Category.ToString();
                nonConvCounts[catKey] = nonConvCounts.GetValueOrDefault(catKey) + 1;
                continue;
            }

            if (!actionsByConv.TryGetValue(action.ConvId, out var list))
            {
                list = [];
                actionsByConv[action.ConvId] = list;
            }
            list.Add(action);
        }

        var targetConvIds = new HashSet<string>(scan.TargetConvIdsForDb, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in actionsByConv)
        {
            if (kv.Value.Any(a => a.Category != CleanupCategory.OptInActiveScratch))
                targetConvIds.Add(kv.Key);
        }

        foreach (string cid in targetConvIds)
        {
            string idHash = HashId16(cid);
            actionsByConv.TryGetValue(cid, out var list);
            list ??= [];
            CleanupCategory primaryCat = list.Count > 0 ? list[0].Category : CleanupCategory.IdleSubagents;
            string reason = list.Count > 0
                ? SanitizeReason(list[0].Reason, stripTitlePrefix: true)
                : "TargetConvIdsForDb";
            long totalSize = list.Sum(a => a.SizeBytes);

            entriesByHash[idHash] = new ConvDecisionEntry(
                IdHash: idHash,
                Decision: "Target",
                Category: primaryCat.ToString(),
                SanitizedReason: reason,
                ActionCount: list.Count,
                SizeBytes: totalSize);
        }

        foreach (var p in scan.ProtectedActiveUsers)
        {
            string idHash = HashId16(p.FullId);
            if (entriesByHash.ContainsKey(idHash)) continue;
            entriesByHash[idHash] = new ConvDecisionEntry(
                IdHash: idHash,
                Decision: "ProtectedActiveUser",
                Category: "Protected",
                SanitizedReason: SanitizeReason(p.Badge, stripTitlePrefix: false),
                ActionCount: 0,
                SizeBytes: p.SizeBytes);
        }

        foreach (var p in scan.KeptReusedSubagents)
        {
            string idHash = HashId16(p.FullId);
            if (entriesByHash.ContainsKey(idHash)) continue;
            entriesByHash[idHash] = new ConvDecisionEntry(
                IdHash: idHash,
                Decision: "ProtectedSubagent",
                Category: "Protected",
                SanitizedReason: SanitizeReason(p.Badge, stripTitlePrefix: false),
                ActionCount: 0,
                SizeBytes: p.SizeBytes);
        }

        var missingRoots = scan.MissingRoots
            .Select(r => new MissingRootDecisionEntry(
                RootIdHash: HashId16(r.RootId),
                Children: r.Children,
                WorkflowCount: r.WorkflowCount,
                Bytes: r.Bytes,
                Observation: r.Observation ?? "",
                ReviewState: r.ReviewState ?? ""))
            .OrderBy(r => r.RootIdHash, StringComparer.Ordinal)
            .ToList();

        return new DecisionDump
        {
            ProductVersion = productVersion,
            EngineSourceSha256 = engineSourceSha256,
            TestAssemblySha256 = testAssemblySha256,
            CommandLine = commandLine,
            DbLoadFailed = scan.DbLoadFailed,
            Interrupted = scan.Interrupted,
            DatasetFingerprint = fingerprint,
            OutputDigest = digest,
            Entries = entriesByHash.Values.OrderBy(e => e.IdHash, StringComparer.Ordinal).ToList(),
            MissingRoots = missingRoots,
            NonConvActionCounts = new Dictionary<string, int>(nonConvCounts, StringComparer.Ordinal)
        };
    }

    internal static DecisionDiffReport CompareDecisionDumps(DecisionDump baseline, DecisionDump candidate)
    {
        bool fpMatch = !string.IsNullOrWhiteSpace(baseline.DatasetFingerprint.Sha256)
            && string.Equals(baseline.DatasetFingerprint.Sha256, candidate.DatasetFingerprint.Sha256, StringComparison.OrdinalIgnoreCase);

        var diff = new DecisionDiffReport
        {
            BaselineVersion = baseline.ProductVersion,
            CandidateVersion = candidate.ProductVersion,
            BaselineEngineSourceSha256 = baseline.EngineSourceSha256,
            CandidateEngineSourceSha256 = candidate.EngineSourceSha256,
            BaselineTestAssemblySha256 = baseline.TestAssemblySha256,
            CandidateTestAssemblySha256 = candidate.TestAssemblySha256,
            DatasetScale = candidate.DatasetFingerprint.Scale != 0 ? candidate.DatasetFingerprint.Scale : baseline.DatasetFingerprint.Scale,
            DatasetFingerprintSha256 = baseline.DatasetFingerprint.Sha256,
            DatasetFingerprintMatched = fpMatch,
            OutputDigestEqual = baseline.OutputDigest == candidate.OutputDigest,
            BaselineDigest = baseline.OutputDigest,
            CandidateDigest = candidate.OutputDigest
        };

        var baseMap = baseline.Entries.ToDictionary(e => e.IdHash, StringComparer.Ordinal);
        var candMap = candidate.Entries.ToDictionary(e => e.IdHash, StringComparer.Ordinal);
        var allHashes = baseMap.Keys.Union(candMap.Keys, StringComparer.Ordinal)
            .OrderBy(h => h, StringComparer.Ordinal);

        foreach (string hash in allHashes)
        {
            baseMap.TryGetValue(hash, out var b);
            candMap.TryGetValue(hash, out var c);

            bool baseTarget = b?.Decision == "Target";
            bool candTarget = c?.Decision == "Target";

            var transition = new ConvDecisionTransition(
                IdHash: hash,
                BaseDecision: b?.Decision,
                BaseCategory: b?.Category,
                BaseReason: b?.SanitizedReason,
                BaseActionCount: b?.ActionCount ?? 0,
                BaseSizeBytes: b?.SizeBytes ?? 0,
                CandDecision: c?.Decision,
                CandCategory: c?.Category,
                CandReason: c?.SanitizedReason,
                CandActionCount: c?.ActionCount ?? 0,
                CandSizeBytes: c?.SizeBytes ?? 0);

            if (!baseTarget && candTarget)
            {
                diff.AddedTargets.Add(transition);
            }
            else if (baseTarget && !candTarget)
            {
                diff.RemovedTargets.Add(transition);
            }
            else if (b == null || c == null
                || !string.Equals(b.Decision, c.Decision, StringComparison.Ordinal)
                || !string.Equals(b.Category, c.Category, StringComparison.Ordinal)
                || !string.Equals(b.SanitizedReason, c.SanitizedReason, StringComparison.Ordinal)
                || b.ActionCount != c.ActionCount)
            {
                diff.ChangedReasons.Add(transition);
            }
        }

        var baseMrMap = baseline.MissingRoots.ToDictionary(r => r.RootIdHash, StringComparer.Ordinal);
        var candMrMap = candidate.MissingRoots.ToDictionary(r => r.RootIdHash, StringComparer.Ordinal);
        foreach (string rootHash in baseMrMap.Keys.Union(candMrMap.Keys, StringComparer.Ordinal).OrderBy(h => h, StringComparer.Ordinal))
        {
            baseMrMap.TryGetValue(rootHash, out var b);
            candMrMap.TryGetValue(rootHash, out var c);
            if (b == null && c != null)
                diff.MissingRootDiffs.Add(new MissingRootDiffEntry(rootHash, "Added", null, c));
            else if (b != null && c == null)
                diff.MissingRootDiffs.Add(new MissingRootDiffEntry(rootHash, "Removed", b, null));
            else if (b != null && c != null && b != c)
                diff.MissingRootDiffs.Add(new MissingRootDiffEntry(rootHash, "Changed", b, c));
        }

        var allCats = baseline.NonConvActionCounts.Keys
            .Union(candidate.NonConvActionCounts.Keys, StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal);
        foreach (string cat in allCats)
        {
            int bc = baseline.NonConvActionCounts.GetValueOrDefault(cat);
            int cc = candidate.NonConvActionCounts.GetValueOrDefault(cat);
            if (bc != cc)
                diff.NonConvActionDiffs.Add(new NonConvActionDiffEntry(cat, bc, cc, cc - bc));
        }

        return diff;
    }

    internal static string RenderDecisionDiffMarkdown(DecisionDiffReport diff)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 不可变数据集决策差异报告: {diff.BaselineVersion} vs {diff.CandidateVersion}");
        sb.AppendLine();
        sb.AppendLine($"- 数据集规模: `{diff.DatasetScale:N0}`");
        sb.AppendLine($"- 数据集指纹 SHA256: `{diff.DatasetFingerprintSha256}` ({(diff.DatasetFingerprintMatched ? "MATCH" : "MISMATCH")})");
        sb.AppendLine($"- 基线源码 SHA256: `{diff.BaselineEngineSourceSha256}` | 测试程序集 SHA256: `{diff.BaselineTestAssemblySha256}`");
        sb.AppendLine($"- 候选源码 SHA256: `{diff.CandidateEngineSourceSha256}` | 测试程序集 SHA256: `{diff.CandidateTestAssemblySha256}`");
        sb.AppendLine($"- 输出摘要完全一致: **{(diff.OutputDigestEqual ? "YES" : "NO")}**");
        sb.AppendLine();
        sb.AppendLine("| 指标 | 基线 | 候选 | 差值 |");
        sb.AppendLine("| :--- | ---: | ---: | ---: |");
        sb.AppendLine($"| 目标会话数 | {diff.BaselineDigest.TargetConvCount:N0} | {diff.CandidateDigest.TargetConvCount:N0} | {diff.CandidateDigest.TargetConvCount - diff.BaselineDigest.TargetConvCount:+#,##0;-#,##0;0} |");
        sb.AppendLine($"| 保护会话数 | {diff.BaselineDigest.ProtectedConvCount:N0} | {diff.CandidateDigest.ProtectedConvCount:N0} | {diff.CandidateDigest.ProtectedConvCount - diff.BaselineDigest.ProtectedConvCount:+#,##0;-#,##0;0} |");
        sb.AppendLine($"| 缺失根数 | {diff.BaselineDigest.MissingRootCount:N0} | {diff.CandidateDigest.MissingRootCount:N0} | {diff.CandidateDigest.MissingRootCount - diff.BaselineDigest.MissingRootCount:+#,##0;-#,##0;0} |");
        sb.AppendLine($"| 总动作数 | {diff.BaselineDigest.ActionCount:N0} | {diff.CandidateDigest.ActionCount:N0} | {diff.CandidateDigest.ActionCount - diff.BaselineDigest.ActionCount:+#,##0;-#,##0;0} |");
        sb.AppendLine($"| 可清理字节 | {Formatters.FormatSize(diff.BaselineDigest.TotalReclaimableBytes)} | {Formatters.FormatSize(diff.CandidateDigest.TotalReclaimableBytes)} | {diff.CandidateDigest.TotalReclaimableBytes - diff.BaselineDigest.TotalReclaimableBytes:+#,##0;-#,##0;0} B |");
        sb.AppendLine();
        sb.AppendLine($"- 新增目标 (AddedTargets): **{diff.AddedTargets.Count}**");
        sb.AppendLine($"- 减少目标 (RemovedTargets): **{diff.RemovedTargets.Count}**");
        sb.AppendLine($"- 原因/状态变更 (ChangedReasons): **{diff.ChangedReasons.Count}**");
        sb.AppendLine($"- 缺失根差异 (MissingRootDiffs): **{diff.MissingRootDiffs.Count}**");
        sb.AppendLine($"- 非会话动作差异 (NonConvActionDiffs): **{diff.NonConvActionDiffs.Count}**");

        if (diff.AddedTargets.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 新增目标 (AddedTargets)");
            sb.AppendLine();
            sb.AppendLine("| IdHash | 基线决策 | 基线原因 | 候选分类 | 候选原因 | 动作数 | 体积 |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | ---: | ---: |");
            foreach (var t in diff.AddedTargets)
                sb.AppendLine($"| `{t.IdHash}` | {t.BaseDecision ?? "(none)"} | {EscapePipe(t.BaseReason)} | {t.CandCategory} | {EscapePipe(t.CandReason)} | {t.CandActionCount} | {Formatters.FormatSize(t.CandSizeBytes)} |");
        }

        if (diff.RemovedTargets.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 减少目标 (RemovedTargets)");
            sb.AppendLine();
            sb.AppendLine("| IdHash | 基线分类 | 基线原因 | 候选决策 | 候选原因 | 基线动作数 | 基线体积 |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | ---: | ---: |");
            foreach (var t in diff.RemovedTargets)
                sb.AppendLine($"| `{t.IdHash}` | {t.BaseCategory} | {EscapePipe(t.BaseReason)} | {t.CandDecision ?? "(none)"} | {EscapePipe(t.CandReason)} | {t.BaseActionCount} | {Formatters.FormatSize(t.BaseSizeBytes)} |");
        }

        if (diff.ChangedReasons.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 原因/状态变更 (ChangedReasons)");
            sb.AppendLine();
            sb.AppendLine("| IdHash | 基线决策/原因 | 候选决策/原因 | 动作数 (基->候) |");
            sb.AppendLine("| :--- | :--- | :--- | ---: |");
            foreach (var t in diff.ChangedReasons)
                sb.AppendLine($"| `{t.IdHash}` | {t.BaseDecision ?? "(none)"} / {EscapePipe(t.BaseReason)} | {t.CandDecision ?? "(none)"} / {EscapePipe(t.CandReason)} | {t.BaseActionCount} -> {t.CandActionCount} |");
        }

        if (diff.MissingRootDiffs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 缺失根差异 (MissingRootDiffs)");
            sb.AppendLine();
            sb.AppendLine("| RootIdHash | 变化 | 基线 (子数/工作流/状态) | 候选 (子数/工作流/状态) |");
            sb.AppendLine("| :--- | :--- | :--- | :--- |");
            foreach (var m in diff.MissingRootDiffs)
            {
                string bStr = m.Baseline == null ? "(none)" : $"{m.Baseline.Children} / wf={m.Baseline.WorkflowCount} / {m.Baseline.ReviewState}";
                string cStr = m.Candidate == null ? "(none)" : $"{m.Candidate.Children} / wf={m.Candidate.WorkflowCount} / {m.Candidate.ReviewState}";
                sb.AppendLine($"| `{m.RootIdHash}` | {m.Change} | {bStr} | {cStr} |");
            }
        }

        if (diff.NonConvActionDiffs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 非会话动作计数差异 (NonConvActionDiffs)");
            sb.AppendLine();
            sb.AppendLine("| 分类 | 基线动作数 | 候选动作数 | 差值 |");
            sb.AppendLine("| :--- | ---: | ---: | ---: |");
            foreach (var n in diff.NonConvActionDiffs)
                sb.AppendLine($"| `{n.Category}` | {n.BaselineCount:N0} | {n.CandidateCount:N0} | {n.Delta:+#,##0;-#,##0;0} |");
        }

        return sb.ToString();
    }

    internal static List<IterationSample> Measure(
        int repetitions,
        Action<int>? beforeIteration,
        Func<int, ScanResult> runIteration)
    {
        var proc = Process.GetCurrentProcess();
        var samples = new List<IterationSample>(repetitions);

        for (int i = 0; i < repetitions; i++)
        {
            beforeIteration?.Invoke(i);

            // Stabilize minor GC noise before each timed sample without falsely pre-warming disk/app caches.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
            GC.WaitForPendingFinalizers();

            proc.Refresh();
            var cpuBefore = proc.TotalProcessorTime;
            var ioBefore = NativeIo.ReadCurrent(proc);
            long totalAllocBefore = GC.GetTotalAllocatedBytes(precise: true);
            long threadAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            long tsStart = Stopwatch.GetTimestamp();

            ScanResult res = runIteration(i);

            double elapsedMs = Stopwatch.GetElapsedTime(tsStart).TotalMilliseconds;
            long threadAlloc = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - threadAllocBefore);
            long totalAlloc = Math.Max(0, GC.GetTotalAllocatedBytes(precise: true) - totalAllocBefore);
            var ioAfter = NativeIo.ReadCurrent(proc);
            proc.Refresh();
            double cpuMs = Math.Max(0.0, (proc.TotalProcessorTime - cpuBefore).TotalMilliseconds);

            long readBytes = ioAfter.ReadTransferCount >= ioBefore.ReadTransferCount
                ? unchecked((long)(ioAfter.ReadTransferCount - ioBefore.ReadTransferCount)) : 0;
            long readOps = ioAfter.ReadOperationCount >= ioBefore.ReadOperationCount
                ? unchecked((long)(ioAfter.ReadOperationCount - ioBefore.ReadOperationCount)) : 0;
            long writeBytes = ioAfter.WriteTransferCount >= ioBefore.WriteTransferCount
                ? unchecked((long)(ioAfter.WriteTransferCount - ioBefore.WriteTransferCount)) : 0;
            long otherBytes = ioAfter.OtherTransferCount >= ioBefore.OtherTransferCount
                ? unchecked((long)(ioAfter.OtherTransferCount - ioBefore.OtherTransferCount)) : 0;

            // Compute sanitized output digest & failure count strictly AFTER stopping timers/GC/IO counters.
            ScanOutputDigest digest = ComputeOutputDigest(res);
            int failureCount = (res.DbLoadFailed || res.Interrupted) ? 1 : 0;

            samples.Add(new IterationSample(
                Index: i + 1,
                ElapsedMs: Math.Round(elapsedMs, 3),
                CpuMs: Math.Round(cpuMs, 3),
                TotalAllocatedBytes: totalAlloc,
                CallingThreadAllocatedBytes: threadAlloc,
                ReadTransferBytes: readBytes,
                ReadOperations: readOps,
                WriteTransferBytes: writeBytes,
                OtherTransferBytes: otherBytes,
                WorkingSetBytes: proc.WorkingSet64,
                PeakWorkingSetBytes: proc.PeakWorkingSet64,
                ScanProcessMs: Math.Round(res.Timings.ProcessMs, 3),
                ScanDbMs: Math.Round(res.Timings.DbMs, 3),
                ScanFsMs: Math.Round(res.Timings.FsMs, 3),
                ScanRelationMs: Math.Round(res.Timings.RelationMs, 3),
                UsedIndexSnapshot: res.UsedIndexSnapshot,
                DbLoadFailed: res.DbLoadFailed,
                ActionCount: res.Actions.Count,
                ProtectedCount: digest.ProtectedConvCount,
                FailureCount: failureCount,
                OutputDigest: digest));
        }

        return samples;
    }

    internal static List<IterationSample> MeasureApply(
        int repetitions,
        Func<int, (CleanerEngine Engine, ScanResult ApprovedScan, CleanupOptions Options)> beforeIteration,
        Action<int>? afterIteration = null)
    {
        var proc = Process.GetCurrentProcess();
        var samples = new List<IterationSample>(repetitions);

        for (int i = 0; i < repetitions; i++)
        {
            var (engine, approvedScan, opts) = beforeIteration(i);

            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
            GC.WaitForPendingFinalizers();

            proc.Refresh();
            var cpuBefore = proc.TotalProcessorTime;
            var ioBefore = NativeIo.ReadCurrent(proc);
            long totalAllocBefore = GC.GetTotalAllocatedBytes(precise: true);
            long threadAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            long tsStart = Stopwatch.GetTimestamp();

            ApplyResult applyRes = engine.Apply(approvedScan, opts);

            double elapsedMs = Stopwatch.GetElapsedTime(tsStart).TotalMilliseconds;
            long threadAlloc = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - threadAllocBefore);
            long totalAlloc = Math.Max(0, GC.GetTotalAllocatedBytes(precise: true) - totalAllocBefore);
            var ioAfter = NativeIo.ReadCurrent(proc);
            proc.Refresh();
            double cpuMs = Math.Max(0.0, (proc.TotalProcessorTime - cpuBefore).TotalMilliseconds);

            long readBytes = ioAfter.ReadTransferCount >= ioBefore.ReadTransferCount
                ? unchecked((long)(ioAfter.ReadTransferCount - ioBefore.ReadTransferCount)) : 0;
            long readOps = ioAfter.ReadOperationCount >= ioBefore.ReadOperationCount
                ? unchecked((long)(ioAfter.ReadOperationCount - ioBefore.ReadOperationCount)) : 0;
            long writeBytes = ioAfter.WriteTransferCount >= ioBefore.WriteTransferCount
                ? unchecked((long)(ioAfter.WriteTransferCount - ioBefore.WriteTransferCount)) : 0;
            long otherBytes = ioAfter.OtherTransferCount >= ioBefore.OtherTransferCount
                ? unchecked((long)(ioAfter.OtherTransferCount - ioBefore.OtherTransferCount)) : 0;

            ScanOutputDigest digest = ComputeOutputDigest(approvedScan);
            bool verifyOk = applyRes.Verification == null || applyRes.Verification.Passed;
            bool applyOk = applyRes.ExitCode == 0 && applyRes.FailCount == 0 && applyRes.SkippedCount == 0 && applyRes.OkCount > 0 && verifyOk;
            int failureCount = applyOk ? 0 : 1;
            if (!applyOk)
            {
                string tail = applyRes.Lines.Count > 0 ? string.Join(" | ", applyRes.Lines.TakeLast(3)) : "(no log)";
                Console.Error.WriteLine(
                    $"[apply-groups 失败] iter={i + 1} ExitCode={applyRes.ExitCode} Ok={applyRes.OkCount} Fail={applyRes.FailCount} Skip={applyRes.SkippedCount} Verify={applyRes.Verification?.Summary ?? "null"} | {tail}");
            }

            afterIteration?.Invoke(i);

            samples.Add(new IterationSample(
                Index: i + 1,
                ElapsedMs: Math.Round(elapsedMs, 3),
                CpuMs: Math.Round(cpuMs, 3),
                TotalAllocatedBytes: totalAlloc,
                CallingThreadAllocatedBytes: threadAlloc,
                ReadTransferBytes: readBytes,
                ReadOperations: readOps,
                WriteTransferBytes: writeBytes,
                OtherTransferBytes: otherBytes,
                WorkingSetBytes: proc.WorkingSet64,
                PeakWorkingSetBytes: proc.PeakWorkingSet64,
                ScanProcessMs: 0,
                ScanDbMs: 0,
                ScanFsMs: 0,
                ScanRelationMs: 0,
                UsedIndexSnapshot: false,
                DbLoadFailed: approvedScan.DbLoadFailed,
                ActionCount: approvedScan.Actions.Count,
                ProtectedCount: digest.ProtectedConvCount,
                FailureCount: failureCount,
                OutputDigest: digest));
        }

        return samples;
    }

    internal static ScenarioSummary Summarize(string scenario, int scale, List<IterationSample> samples)
    {
        if (samples.Count == 0)
            throw new ArgumentException("At least one sample is required.", nameof(samples));

        double[] times = samples.Select(s => s.ElapsedMs).Order().ToArray();
        double[] dbTimes = samples.Select(s => s.ScanDbMs).Order().ToArray();
        double[] fsTimes = samples.Select(s => s.ScanFsMs).Order().ToArray();
        double[] relTimes = samples.Select(s => s.ScanRelationMs).Order().ToArray();
        long[] totalAllocs = samples.Select(s => s.TotalAllocatedBytes).Order().ToArray();
        long[] threadAllocs = samples.Select(s => s.CallingThreadAllocatedBytes).Order().ToArray();
        long[] readBytes = samples.Select(s => s.ReadTransferBytes).Order().ToArray();
        long[] readOps = samples.Select(s => s.ReadOperations).Order().ToArray();

        double totalCpu = samples.Sum(s => s.CpuMs);
        long totalRead = samples.Sum(s => s.ReadTransferBytes);

        return new ScenarioSummary(
            Scenario: scenario,
            Scale: scale,
            Repetitions: samples.Count,
            MedianMs: Math.Round(Percentile(times, 0.50), 3),
            P95Ms: Math.Round(Percentile(times, 0.95), 3),
            MeanMs: Math.Round(times.Average(), 3),
            MinMs: times[0],
            MaxMs: times[^1],
            MeanCpuMs: Math.Round(totalCpu / samples.Count, 3),
            TotalBatchCpuMs: Math.Round(totalCpu, 3),
            MedianTotalAllocBytes: (long)Math.Round(Percentile(totalAllocs, 0.50)),
            P95TotalAllocBytes: (long)Math.Round(Percentile(totalAllocs, 0.95)),
            MedianThreadAllocBytes: (long)Math.Round(Percentile(threadAllocs, 0.50)),
            MedianReadTransferBytes: (long)Math.Round(Percentile(readBytes, 0.50)),
            P95ReadTransferBytes: (long)Math.Round(Percentile(readBytes, 0.95)),
            TotalBatchReadTransferBytes: totalRead,
            MedianReadOps: (long)Math.Round(Percentile(readOps, 0.50)),
            PeakWorkingSetBytes: samples.Max(s => s.PeakWorkingSetBytes),
            MaxWorkingSetBytes: samples.Max(s => s.WorkingSetBytes),
            MedianScanDbMs: Math.Round(Percentile(dbTimes, 0.50), 3),
            MedianScanFsMs: Math.Round(Percentile(fsTimes, 0.50), 3),
            MedianScanRelationMs: Math.Round(Percentile(relTimes, 0.50), 3),
            UsedIndexSnapshot: samples.All(s => s.UsedIndexSnapshot),
            DbLoadFailedCount: samples.Count(s => s.DbLoadFailed),
            ActionCount: samples[^1].ActionCount,
            ProtectedCount: samples[^1].ProtectedCount,
            FailureCount: samples.Sum(s => s.FailureCount),
            OutputDigest: samples[^1].OutputDigest,
            Samples: samples);
    }

    // Linear interpolation percentile (R-7 / Excel PERCENTILE.INC)
    internal static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 1) return sorted[0];
        double rank = p * (sorted.Length - 1);
        int lo = (int)Math.Floor(rank);
        int hi = (int)Math.Ceiling(rank);
        if (lo == hi) return sorted[lo];
        return sorted[lo] + (rank - lo) * (sorted[hi] - sorted[lo]);
    }

    internal static double Percentile(long[] sorted, double p)
    {
        if (sorted.Length == 1) return sorted[0];
        double rank = p * (sorted.Length - 1);
        int lo = (int)Math.Floor(rank);
        int hi = (int)Math.Ceiling(rank);
        if (lo == hi) return sorted[lo];
        return sorted[lo] + (rank - lo) * (sorted[hi] - sorted[lo]);
    }

    internal static string RenderMarkdownTable(BenchmarkReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# PerfBench 实测报告 ({report.ProductVersion})");
        sb.AppendLine();
        sb.AppendLine($"- 生成时间 (UTC): {report.TimestampUtc}");
        sb.AppendLine($"- 产品版本: `{report.ProductVersion}`");
        sb.AppendLine($"- 引擎源码 SHA256: `{ValueOrNa(report.EngineSourceSha256)}`");
        sb.AppendLine($"- 测试程序集 SHA256: `{ValueOrNa(report.TestAssemblySha256)}`");
        sb.AppendLine($"- 运行命令: `{ValueOrNa(report.CommandLine)}`");
        sb.AppendLine($"- 环境: {report.Machine.Os} | {report.Machine.DotNet} | {report.Machine.CpuCount} 逻辑核");
        sb.AppendLine($"- 每项重复次数: {report.RunsPerScenario} | 总失败数: **{report.TotalFailureCount}**");

        if (report.Datasets.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 数据集指纹");
            sb.AppendLine();
            sb.AppendLine("| 规模 | 生成器版本 | Seed | 创建时间 (UTC) | 数据集指纹 SHA256 |");
            sb.AppendLine("| ---: | ---: | ---: | :--- | :--- |");
            foreach (var ds in report.Datasets)
                sb.AppendLine($"| {ds.Scale:N0} | v{ds.GeneratorVersion} | {ds.Seed} | {ValueOrNa(ds.CreatedUtc)} | `{ds.Sha256}` |");
        }

        var scanResults = report.Results.Where(r => !IsApplyScenario(r.Scenario)).ToList();
        if (scanResults.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 核心扫描基准");
            sb.AppendLine();
            sb.AppendLine("| 规模 | 场景 | Median (ms) | P95 (ms) | Mean CPU (ms) | Median 总 GC 分配 | Median 主线程 GC | Median 磁盘读取 (ReadTransferCount) | 峰值工作集 (PeakWS) | DB / FS / Rel Median (ms) | WAL快照 | 失败数 | 目标/保护/动作 | 目标集摘要 |");
            sb.AppendLine("| ---: | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- | :---: | ---: | :--- | :--- |");

            foreach (var r in scanResults)
            {
                string digestCounts = r.OutputDigest != null
                    ? $"{r.OutputDigest.TargetConvCount:N0} / {r.OutputDigest.ProtectedConvCount:N0} / {r.OutputDigest.ActionCount:N0}"
                    : $"- / {r.ProtectedCount:N0} / {r.ActionCount:N0}";
                string digestHash = r.OutputDigest != null ? ShortHash(r.OutputDigest.TargetConvIdsSha256) : "N/A";
                sb.AppendLine(
                    $"| {r.Scale:N0} | `{r.Scenario}` | {r.MedianMs:F2} | {r.P95Ms:F2} | {r.MeanCpuMs:F2} | {Formatters.FormatSize(r.MedianTotalAllocBytes)} | {Formatters.FormatSize(r.MedianThreadAllocBytes)} | {Formatters.FormatSize(r.MedianReadTransferBytes)} ({r.MedianReadOps:N0} ops) | {Formatters.FormatSize(r.PeakWorkingSetBytes)} | {r.MedianScanDbMs:F1} / {r.MedianScanFsMs:F1} / {r.MedianScanRelationMs:F1} | {(r.UsedIndexSnapshot ? "Y" : "N")} | {r.FailureCount} | {digestCounts} | `{digestHash}` |");
            }
        }

        var applyResults = report.Results.Where(r => IsApplyScenario(r.Scenario)).ToList();
        if (applyResults.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 多目标 Apply 执行与整组复验基准");
            sb.AppendLine();
            sb.AppendLine("| 规模 | 场景 | 目标会话 | 动作数 | Median (ms) | P95 (ms) | Mean CPU (ms) | Median 总 GC 分配 | Median 磁盘读取 (ReadTransferCount) | 峰值工作集 (PeakWS) | 失败数 | 目标集摘要 |");
            sb.AppendLine("| ---: | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- |");
            foreach (var r in applyResults)
            {
                int targets = r.OutputDigest?.TargetConvCount ?? 0;
                int actions = r.OutputDigest?.ActionCount ?? r.ActionCount;
                string digestHash = r.OutputDigest != null ? ShortHash(r.OutputDigest.TargetConvIdsSha256) : "N/A";
                sb.AppendLine(
                    $"| {r.Scale:N0} | `{r.Scenario}` | {targets:N0} | {actions:N0} | {r.MedianMs:F2} | {r.P95Ms:F2} | {r.MeanCpuMs:F2} | {Formatters.FormatSize(r.MedianTotalAllocBytes)} | {Formatters.FormatSize(r.MedianReadTransferBytes)} ({r.MedianReadOps:N0} ops) | {Formatters.FormatSize(r.PeakWorkingSetBytes)} | {r.FailureCount} | `{digestHash}` |");
            }
        }

        if (report.UiResults.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## WPF UI 响应基准");
            sb.AppendLine();
            sb.AppendLine("| 规模 | 重复 | ApplyScanToUi Med / P95 (ms) | TabProtected Med / P95 (ms) | SearchFilter Med / P95 (ms) | Median GC 分配 | PeakWS | 保留库 / 动作 / 目标 | 失败数 | 目标集摘要 |");
            sb.AppendLine("| ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- | ---: | :--- |");
            foreach (var u in report.UiResults)
            {
                string digestHash = u.OutputDigest != null ? ShortHash(u.OutputDigest.TargetConvIdsSha256) : "N/A";
                sb.AppendLine(
                    $"| {u.Scale:N0} | {u.Repetitions} | {u.MedianApplyUiMs:F2} / {u.P95ApplyUiMs:F2} | {u.MedianTabProtectedLayoutMs:F2} / {u.P95TabProtectedLayoutMs:F2} | {u.MedianSearchFilterMs:F2} / {u.P95SearchFilterMs:F2} | {Formatters.FormatSize(u.MedianTotalAllocBytes)} | {Formatters.FormatSize(u.PeakWorkingSetBytes)} | {u.ProtectedVaultCount:N0} / {u.ActionCount:N0} / {u.TargetConvCount:N0} | {u.FailureCount} | `{digestHash}` |");
            }
        }

        return sb.ToString();
    }

    internal static string RenderComparisonMarkdown(BenchmarkReport baseline, BenchmarkReport candidate)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 同机对照报告: {baseline.ProductVersion} vs {candidate.ProductVersion}");
        sb.AppendLine();
        sb.AppendLine("## 溯源与运行条件");
        sb.AppendLine();
        sb.AppendLine($"| 维度 | 基线 ({baseline.ProductVersion}) | 候选 ({candidate.ProductVersion}) |");
        sb.AppendLine("| :--- | :--- | :--- |");
        sb.AppendLine($"| 产品版本 | `{baseline.ProductVersion}` | `{candidate.ProductVersion}` |");
        sb.AppendLine($"| 引擎源码 SHA256 | `{ValueOrNa(baseline.EngineSourceSha256)}` | `{ValueOrNa(candidate.EngineSourceSha256)}` |");
        sb.AppendLine($"| 测试程序集 SHA256 | `{ValueOrNa(baseline.TestAssemblySha256)}` | `{ValueOrNa(candidate.TestAssemblySha256)}` |");
        sb.AppendLine($"| 生成时间 (UTC) | {baseline.TimestampUtc} | {candidate.TimestampUtc} |");
        sb.AppendLine($"| 重复次数 | {baseline.RunsPerScenario} | {candidate.RunsPerScenario} |");
        sb.AppendLine($"| 总失败数 | {baseline.TotalFailureCount} | {candidate.TotalFailureCount} |");
        sb.AppendLine($"| 运行命令 | `{EscapePipe(ValueOrNa(baseline.CommandLine))}` | `{EscapePipe(ValueOrNa(candidate.CommandLine))}` |");

        var baseDatasets = baseline.Datasets.GroupBy(d => d.Scale).ToDictionary(g => g.Key, g => g.Last());
        var candDatasets = candidate.Datasets.GroupBy(d => d.Scale).ToDictionary(g => g.Key, g => g.Last());
        var allScales = baseDatasets.Keys.Union(candDatasets.Keys).Order().ToList();
        if (allScales.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 数据集指纹校验");
            sb.AppendLine();
            sb.AppendLine("| 规模 | 基线数据集 SHA256 | 候选数据集 SHA256 | 一致性 |");
            sb.AppendLine("| ---: | :--- | :--- | :---: |");
            foreach (int scale in allScales)
            {
                baseDatasets.TryGetValue(scale, out var bd);
                candDatasets.TryGetValue(scale, out var cd);
                string status = bd != null && cd != null
                    ? (string.Equals(bd.Sha256, cd.Sha256, StringComparison.OrdinalIgnoreCase) ? "MATCH" : "**MISMATCH**")
                    : "N/A";
                sb.AppendLine($"| {scale:N0} | `{ShortHash(bd?.Sha256)}` | `{ShortHash(cd?.Sha256)}` | {status} |");
            }
        }

        var baseMap = baseline.Results.GroupBy(r => (r.Scale, r.Scenario)).ToDictionary(g => g.Key, g => g.Last());
        var candMap = candidate.Results.GroupBy(r => (r.Scale, r.Scenario)).ToDictionary(g => g.Key, g => g.Last());
        var matchedCore = baseline.Results
            .Where(b => !IsApplyScenario(b.Scenario) && candMap.ContainsKey((b.Scale, b.Scenario)))
            .ToList();
        if (matchedCore.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 核心扫描对照");
            sb.AppendLine();
            sb.AppendLine("| 规模 | 场景 | 基线 Median | 候选 Median | 加速比 | 基线 P95 | 候选 P95 | GC 分配变化 | 磁盘读取变化 | PeakWS 变化 | 失败数 (基/候) | 输出摘要一致性 |");
            sb.AppendLine("| ---: | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :---: | :--- |");

            foreach (var b in matchedCore)
            {
                var c = candMap[(b.Scale, b.Scenario)];
                double speedup = c.MedianMs > 0 ? b.MedianMs / c.MedianMs : 0;
                string allocDelta = FormatPercentDelta(b.MedianTotalAllocBytes, c.MedianTotalAllocBytes);
                string readDelta = FormatPercentDelta(b.MedianReadTransferBytes, c.MedianReadTransferBytes);
                string wsDelta = FormatPercentDelta(b.PeakWorkingSetBytes, c.PeakWorkingSetBytes);
                string parity = FormatDigestParity(b.OutputDigest, c.OutputDigest);

                sb.AppendLine(
                    $"| {b.Scale:N0} | `{b.Scenario}` | {b.MedianMs:F2} ms | {c.MedianMs:F2} ms | **{speedup:F2}x** | {b.P95Ms:F2} ms | {c.P95Ms:F2} ms | {allocDelta} | {readDelta} | {wsDelta} | {b.FailureCount}/{c.FailureCount} | {parity} |");
            }
        }

        var applyKeys = baseMap.Keys.Union(candMap.Keys)
            .Where(k => IsApplyScenario(k.Scenario))
            .OrderBy(k => k.Scale)
            .ThenBy(k => k.Scenario, StringComparer.Ordinal)
            .ToList();
        if (applyKeys.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 多目标 Apply 执行与整组复验对照");
            sb.AppendLine();
            sb.AppendLine("| 规模 | 场景 | 目标数 | 基线 Median / P95 | 候选 Median / P95 | 倍率 | 磁盘读取 (基 -> 候 / 变化) | ReadOps (基 -> 候) | GC 分配变化 | 失败数 (基/候) | 目标集一致性 |");
            sb.AppendLine("| ---: | :--- | ---: | ---: | ---: | ---: | :--- | ---: | ---: | :---: | :--- |");
            foreach (var key in applyKeys)
            {
                baseMap.TryGetValue(key, out var b);
                candMap.TryGetValue(key, out var c);
                int targets = c?.OutputDigest?.TargetConvCount ?? b?.OutputDigest?.TargetConvCount ?? 0;
                string baseTime = b != null ? $"{b.MedianMs:F2} / {b.P95Ms:F2} ms" : "N/A";
                string candTime = c != null ? $"{c.MedianMs:F2} / {c.P95Ms:F2} ms" : "N/A";
                string ratio = (b != null && c != null && c.MedianMs > 0) ? $"**{b.MedianMs / c.MedianMs:F2}x**" : "N/A";
                string readCell = (b != null && c != null)
                    ? $"{Formatters.FormatSize(b.MedianReadTransferBytes)} -> {Formatters.FormatSize(c.MedianReadTransferBytes)} ({FormatPercentDelta(b.MedianReadTransferBytes, c.MedianReadTransferBytes)})"
                    : (c != null ? Formatters.FormatSize(c.MedianReadTransferBytes) : Formatters.FormatSize(b!.MedianReadTransferBytes));
                string opsCell = (b != null && c != null)
                    ? $"{b.MedianReadOps:N0} -> {c.MedianReadOps:N0}"
                    : (c != null ? $"{c.MedianReadOps:N0}" : $"{b!.MedianReadOps:N0}");
                string allocDelta = (b != null && c != null) ? FormatPercentDelta(b.MedianTotalAllocBytes, c.MedianTotalAllocBytes) : "N/A";
                string failCell = $"{(b != null ? b.FailureCount.ToString() : "-")}/{(c != null ? c.FailureCount.ToString() : "-")}";
                string parity = (b != null && c != null)
                    ? FormatDigestParity(b.OutputDigest, c.OutputDigest)
                    : (c != null ? $"CAND-ONLY (`{ShortHash(c.OutputDigest?.TargetConvIdsSha256)}`)" : $"BASE-ONLY (`{ShortHash(b!.OutputDigest?.TargetConvIdsSha256)}`)");

                sb.AppendLine(
                    $"| {key.Scale:N0} | `{key.Scenario}` | {targets:N0} | {baseTime} | {candTime} | {ratio} | {readCell} | {opsCell} | {allocDelta} | {failCell} | {parity} |");
            }
        }

        var candUiMap = candidate.UiResults.GroupBy(u => u.Scale).ToDictionary(g => g.Key, g => g.Last());
        var matchedUi = baseline.UiResults.Where(b => candUiMap.ContainsKey(b.Scale)).ToList();
        if (matchedUi.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## WPF UI 响应对照");
            sb.AppendLine();
            sb.AppendLine("| 规模 | ApplyUi Med (基 / 候 / 倍率) | TabProtected Med (基 / 候 / 倍率) | SearchFilter Med (基 / 候 / 倍率) | PeakWS (基 / 候 / 变化) | 保留库/动作/目标 (基 -> 候) | 失败数 (基/候) | 输出摘要一致性 |");
            sb.AppendLine("| ---: | :--- | :--- | :--- | :--- | :--- | :---: | :--- |");

            foreach (var b in matchedUi)
            {
                var c = candUiMap[b.Scale];
                string applyCell = $"{b.MedianApplyUiMs:F2} / {c.MedianApplyUiMs:F2} ms (**{SafeRatio(b.MedianApplyUiMs, c.MedianApplyUiMs):F2}x**)";
                string protCell = $"{b.MedianTabProtectedLayoutMs:F2} / {c.MedianTabProtectedLayoutMs:F2} ms (**{SafeRatio(b.MedianTabProtectedLayoutMs, c.MedianTabProtectedLayoutMs):F2}x**)";
                string searchCell = $"{b.MedianSearchFilterMs:F2} / {c.MedianSearchFilterMs:F2} ms (**{SafeRatio(b.MedianSearchFilterMs, c.MedianSearchFilterMs):F2}x**)";
                string wsCell = $"{Formatters.FormatSize(b.PeakWorkingSetBytes)} / {Formatters.FormatSize(c.PeakWorkingSetBytes)} ({FormatPercentDelta(b.PeakWorkingSetBytes, c.PeakWorkingSetBytes)})";
                string countsCell = $"{b.ProtectedVaultCount:N0}/{b.ActionCount:N0}/{b.TargetConvCount:N0} -> {c.ProtectedVaultCount:N0}/{c.ActionCount:N0}/{c.TargetConvCount:N0}";
                string parity = FormatDigestParity(b.OutputDigest, c.OutputDigest);

                sb.AppendLine(
                    $"| {b.Scale:N0} | {applyCell} | {protCell} | {searchCell} | {wsCell} | {countsCell} | {b.FailureCount}/{c.FailureCount} | {parity} |");
            }

            sb.AppendLine();
            sb.AppendLine("### WPF UI P95 与 GC 分配对照");
            sb.AppendLine();
            sb.AppendLine("| 规模 | ApplyUi P95 (基 / 候) | TabProtected P95 (基 / 候) | SearchFilter P95 (基 / 候) | Median GC 分配 (基 / 候 / 变化) |");
            sb.AppendLine("| ---: | :--- | :--- | :--- | :--- |");
            foreach (var b in matchedUi)
            {
                var c = candUiMap[b.Scale];
                sb.AppendLine(
                    $"| {b.Scale:N0} | {b.P95ApplyUiMs:F2} / {c.P95ApplyUiMs:F2} ms | {b.P95TabProtectedLayoutMs:F2} / {c.P95TabProtectedLayoutMs:F2} ms | {b.P95SearchFilterMs:F2} / {c.P95SearchFilterMs:F2} ms | {Formatters.FormatSize(b.MedianTotalAllocBytes)} / {Formatters.FormatSize(c.MedianTotalAllocBytes)} ({FormatPercentDelta(b.MedianTotalAllocBytes, c.MedianTotalAllocBytes)}) |");
            }
        }

        return sb.ToString();
    }

    private static bool IsApplyScenario(string? scenario)
        => !string.IsNullOrEmpty(scenario) && scenario.StartsWith("apply-groups", StringComparison.OrdinalIgnoreCase);

    private static double SafeRatio(double baseline, double candidate)
        => candidate > 0 ? baseline / candidate : 0;

    private static string FormatPercentDelta(long baseline, long candidate)
        => baseline > 0 ? $"{(candidate - baseline) * 100.0 / baseline:+0.0;-0.0;0.0}%" : "N/A";

    private static string FormatDigestParity(ScanOutputDigest? b, ScanOutputDigest? c)
    {
        if (b == null || c == null) return "N/A";
        if (b == c)
            return $"MATCH (T={c.TargetConvCount:N0}, P={c.ProtectedConvCount:N0}, A={c.ActionCount:N0})";
        return $"**DIFF** (T:{b.TargetConvCount:N0}->{c.TargetConvCount:N0}, P:{b.ProtectedConvCount:N0}->{c.ProtectedConvCount:N0}, A:{b.ActionCount:N0}->{c.ActionCount:N0})";
    }

    private static string ShortHash(string? sha)
    {
        if (string.IsNullOrWhiteSpace(sha)) return "N/A";
        return sha.Length <= 16 ? sha : sha[..16];
    }

    private static string ValueOrNa(string? s)
        => string.IsNullOrWhiteSpace(s) ? "N/A" : s;

    private static string EscapePipe(string? s)
        => string.IsNullOrEmpty(s) ? "" : s.Replace("|", "\\|");
}
