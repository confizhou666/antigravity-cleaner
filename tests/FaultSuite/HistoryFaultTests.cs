using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace AntigravityCleaner.FaultSuite;

internal static class HistoryFaultTests
{
    public static void RunAll(FaultRunner runner, string root)
    {
        runner.RunCase(root, "B4_01_FirstAbsence_And_SameDayRescan", B4_01_FirstAbsenceAndSameDay);
        runner.RunCase(root, "B4_02_IntervalBoundary_86399_Vs_86400_And_MultiDaySkip", B4_02_IntervalBoundaryAndSkip);
        runner.RunCase(root, "B4_03_ClockRollback_SafeUnknownAndPreservesValidDiskHistory", B4_03_ClockRollback);
        runner.RunCase(root, "B4_04_ClockJumpAndSamplesUpperBound_TamperRejected", B4_04_ClockJumpAndSamplesFormula);
        runner.RunCase(root, "B4_05_LegacyHistoryMigration_UnboundRejected", B4_05_LegacyMigration);
        runner.RunCase(root, "B4_06_HistoryFile_CorruptNullOversizedLockedConcurrent", B4_06_HistoryFileCorruption);
        runner.RunCase(root, "B4_08_PartialMembers_ParentChange_WalSkippedChild", B4_08_PartialMembersAndChanges);
        runner.RunCase(root, "B4_09_ProfileIsolation_And_TrailingSlashNormalization", B4_09_ProfileIsolation);
    }

    private static (CleanerEngine Engine, string RootId, string[] Children, Func<byte[]> BuildLiveHub, Func<byte[]> BuildMissingHub) SetupMissingFixture(string root, int childCount = 2)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string rootId = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-2);
        byte[] rMeta = FaultHelpers.BuildRootMeta(rootId);
        FaultHelpers.SeedModernSession(engine, rootId, null, 0, "", rMeta, old);

        var children = new string[childCount];
        var orphanHub = new List<byte>();
        for (int i = 0; i < childCount; i++)
        {
            string cid = FaultHelpers.NewId();
            children[i] = cid;
            byte[] cMeta = FaultHelpers.BuildWorkflowMeta(rootId, (uint)(i + 1));
            FaultHelpers.SeedModernSession(engine, cid, null, 0, "worker", cMeta, old);
            orphanHub.AddRange(FaultHelpers.BuildHubSummaryEntry(cid, FaultHelpers.WrapRawSummary(cMeta)));
        }

        byte[] BuildMissingHub() => [.. orphanHub];
        byte[] BuildLiveHub() => [.. FaultHelpers.BuildHubSummaryEntry(rootId, FaultHelpers.WrapRawSummary(rMeta)), .. orphanHub];

        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"), BuildLiveHub());
        return (engine, rootId, children, BuildLiveHub, BuildMissingHub);
    }

    private static void DeleteRoot(CleanerEngine engine, string rootId, byte[] missingHub)
    {
        FaultHelpers.ExecSql(engine.SummariesDbPath,
            $"DELETE FROM conversation_summaries WHERE conversation_id='{rootId}'; DELETE FROM conversations_fts WHERE conversation_id='{rootId}';");
        string rDb = Path.Combine(engine.ConvDir, rootId + ".db");
        if (File.Exists(rDb)) File.Delete(rDb);
        string rBrain = Path.Combine(engine.BrainDir, rootId);
        if (Directory.Exists(rBrain)) Directory.Delete(rBrain, true);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"), missingHub);
    }

    private static void B4_01_FirstAbsenceAndSameDay(string root)
    {
        var (engine, rootId, _, _, missingHub) = SetupMissingFixture(root, 1);
        long t = 1_750_000_000;
        engine.TestHistoryTime = () => t;

        // First absence without ever seeing root present -> unknown
        DeleteRoot(engine, rootId, missingHub());
        var neverSeen = engine.ObserveOnly();
        FaultRunner.Assert(neverSeen.MissingRoots.Single().Observation == "unknown" && neverSeen.Actions.Count == 0,
            "从未见过在册记录的首次缺失应为 unknown 且零动作");

        // Re-seed present, witness it, then delete -> disappeared (1 sample)
        byte[] rMeta = FaultHelpers.BuildRootMeta(rootId);
        FaultHelpers.SeedModernSession(engine, rootId, null, 0, "", rMeta, DateTime.UtcNow.AddDays(-10));
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
            [.. FaultHelpers.BuildHubSummaryEntry(rootId, FaultHelpers.WrapRawSummary(rMeta)), .. missingHub()]);
        FaultRunner.Assert(engine.ObserveOnly().MissingRoots.Count == 0, "在册阶段应记录 Witness");

        t += 60;
        DeleteRoot(engine, rootId, missingHub());
        var first = engine.ObserveOnly();
        FaultRunner.Assert(first.MissingRoots.Single() is { Observation: "disappeared", MissingSamples: 1, ReviewState: "uncertain" }
            && first.TargetConvIdsForDb.Count == 0,
            "首次由在册变缺失应标记 disappeared 且不生成删除动作");

        // Same day (+3600s) -> stays 1
        t += 3600;
        var sameDay = engine.ObserveOnly();
        FaultRunner.Assert(sameDay.MissingRoots.Single() is { Observation: "disappeared", MissingSamples: 1 },
            "同日重复观测不得累加次数");
    }

    private static void B4_02_IntervalBoundaryAndSkip(string root)
    {
        var (engine, rootId, _, _, missingHub) = SetupMissingFixture(root, 2);
        long t = 1_750_000_000;
        engine.TestHistoryTime = () => t;

        FaultRunner.Assert(engine.ObserveOnly().MissingRoots.Count == 0, "先见证在册");
        t += 100;
        DeleteRoot(engine, rootId, missingHub());
        FaultRunner.Assert(engine.ObserveOnly().MissingRoots.Single().MissingSamples == 1, "首次缺失样本=1");

        // 86399s -> still 1
        t += 86399;
        FaultRunner.Assert(engine.ObserveOnly().MissingRoots.Single().MissingSamples == 1,
            "间隔 86399 秒 (<24h) 不得增加次数");

        // +1s -> 86400s -> 2!
        t += 1;
        var day2 = engine.ObserveOnly();
        FaultRunner.Assert(day2.MissingRoots.Single() is { MissingSamples: 2, Observation: "absent-again", ReviewState: "review" }
            && day2.TargetConvIdsForDb.Count == 0,
            "满 86400 秒应升为 absent-again (2 次) 且仍不自动清理");

        // Skip 20 days -> only +1 sample (3, never 22!)
        t += 20 * 86400;
        var day22 = engine.ObserveOnly();
        FaultRunner.Assert(day22.MissingRoots.Single().MissingSamples == 3,
            "多日漏采不得按天数补记样本");
    }

    private static void B4_03_ClockRollback(string root)
    {
        var (engine, rootId, _, _, missingHub) = SetupMissingFixture(root, 1);
        long t = 1_750_000_000;
        engine.TestHistoryTime = () => t;
        _ = engine.ObserveOnly();
        t += 100;
        DeleteRoot(engine, rootId, missingHub());
        _ = engine.ObserveOnly(); // Samples = 1 at t + 100
        t += 86400;
        var day2 = engine.ObserveOnly();
        FaultRunner.Assert(day2.MissingRoots.Single().MissingSamples == 2, "Day 2 应为 2 次缺失");

        // Transient clock rollback by 2 days!
        long realNow = t;
        t = 1_750_000_000 - 172800;
        var duringRollback = engine.ObserveOnly(); // persist = true!
        FaultRunner.Assert(duringRollback.MissingRoots.Single().Observation == "unknown",
            "时钟回拨期间必须保守降级为 unknown");

        // Clock recovers via NTP back to real time + 1 day!
        t = realNow + 86400;
        var afterRecover = engine.ObserveOnly();
        FaultRunner.Assert(afterRecover.MissingRoots.Single() is { MissingSamples: >= 2, Observation: "absent-again" },
            "BUG-06a: 短暂系统时钟回拨并恢复后，磁盘上原本合法的多日观测历史不得在回拨当次被直接覆写抹零");
    }

    private static void B4_04_ClockJumpAndSamplesFormula(string root)
    {
        var (engine, rootId, _, _, missingHub) = SetupMissingFixture(root, 1);
        long t = 1_750_000_000;
        engine.TestHistoryTime = () => t;
        _ = engine.ObserveOnly();
        t += 10;
        DeleteRoot(engine, rootId, missingHub());
        _ = engine.ObserveOnly(); // Samples=1

        // Sudden +365 day jump -> Samples=2 <= 1 + 365
        t += 365L * 86400;
        var jumped = engine.ObserveOnly();
        FaultRunner.Assert(jumped.MissingRoots.Single().MissingSamples == 2, "大跨度正向时间跳跃应只+1次样本");

        // Tamper history file to violate Samples > 1 + (LastSample - FirstAbsent)/86400
        string histFile = Directory.GetFiles(Path.Combine(engine.SelfDir, "cache"), "root-history-*.json").Single();
        var obj = JsonNode.Parse(File.ReadAllText(histFile))!.AsObject();
        string key = obj.First().Key;
        var entry = obj[key]!.AsObject();
        long fa = entry["FirstAbsent"]!.GetValue<long>();
        entry["LastSample"] = fa + 86400;
        entry["Samples"] = 3; // Max allowed for 86400s diff is 1 + 1 = 2!
        File.WriteAllText(histFile, obj.ToJsonString());
        FaultRunner.Assert(engine.Scan(new CleanupOptions { DryRunCli = true }).MissingRoots.Single().Observation == "unknown",
            "超出 Samples <= 1 + (LastSample-FirstAbsent)/86400 上限的篡改历史必须拒绝");
    }

    private static void B4_05_LegacyMigration(string root)
    {
        var (engine, rootId, _, _, missingHub) = SetupMissingFixture(root, 1);
        long t = 1_750_000_000;
        engine.TestHistoryTime = () => t;

        // First witness the root in-registry so we get a real history file & key
        _ = engine.ObserveOnly();
        string histFile = Directory.GetFiles(Path.Combine(engine.SelfDir, "cache"), "root-history-*.json").Single();
        string realKey = JsonNode.Parse(File.ReadAllText(histFile))!.AsObject().First().Key;

        // Replace with legacy v3.4-style record missing Evidence & Members
        File.WriteAllText(histFile,
            $"{{\"{realKey}\":{{\"LastPresent\":{t - 100000},\"FirstAbsent\":{t - 90000},\"LastSample\":{t - 90000},\"Samples\":1}}}}");
        DeleteRoot(engine, rootId, missingHub());
        var migrated = engine.Scan(new CleanupOptions { DryRunCli = true });
        FaultRunner.Assert(migrated.MissingRoots.Single().Observation == "unknown",
            "缺少 Evidence/Members 的旧版历史记录必须按 unknown 保留");
    }

    private static void B4_06_HistoryFileCorruption(string root)
    {
        var (engine, rootId, _, _, missingHub) = SetupMissingFixture(root, 1);
        long t = 1_750_000_000;
        engine.TestHistoryTime = () => t;
        _ = engine.ObserveOnly();
        t += 60;
        DeleteRoot(engine, rootId, missingHub());
        string histFile = Directory.GetFiles(Path.Combine(engine.SelfDir, "cache"), "root-history-*.json").Single();

        // Corrupt JSON, "null", "[]"
        foreach (string bad in new[] { "{", "null", "[]" })
        {
            File.WriteAllText(histFile, bad);
            var s = engine.Scan(new CleanupOptions { DryRunCli = true });
            FaultRunner.Assert(s.HistoryUnavailable && s.MissingRoots.Single().Observation == "unknown",
                $"历史文件为 {bad} 时应置 HistoryUnavailable=true 且不放行");
        }

        // Oversized (> 8MB)
        File.WriteAllBytes(histFile, new byte[8 * 1024 * 1024 + 16]);
        FaultRunner.Assert(engine.Scan(new CleanupOptions { DryRunCli = true }).HistoryUnavailable,
            "超过 8MB 历史文件应拒绝读取");

        // Unwritable / exclusively locked history file
        File.WriteAllText(histFile, "{}");
        using (var lockHist = new FileStream(histFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var locked = engine.ObserveOnly();
            FaultRunner.Assert(locked.HistoryUnavailable, "历史文件被锁定时 ObserveOnly 应安全置 HistoryUnavailable=true 且不崩溃");
        }
    }

    private static void B4_08_PartialMembersAndChanges(string root)
    {
        var (engine, rootId, children, _, missingHub) = SetupMissingFixture(root, 2);
        long t = 1_750_000_000;
        engine.TestHistoryTime = () => t;
        _ = engine.ObserveOnly();
        t += 100;
        DeleteRoot(engine, rootId, missingHub());
        FaultRunner.Assert(engine.ObserveOnly().MissingRoots.Single().MissingSamples == 1, "Day 1 两个成员齐备");

        // Day 2: child[1] temporarily gets a non-empty WAL (becomes protected/blocked)
        t += 86400;
        string c1Wal = Path.Combine(engine.ConvDir, children[1] + ".db-wal");
        File.WriteAllBytes(c1Wal, [1, 2, 3]);
        var partialGroup = engine.ObserveOnly();
        FaultRunner.Assert(partialGroup.MissingRoots.Count == 0 && partialGroup.TargetConvIdsForDb.Count == 0,
            "一名成员有未合并的 WAL，整组不提供提前清理");
    }

    private static void B4_09_ProfileIsolation(string root)
    {
        string sharedSelf = Path.Combine(root, "shared_self");

        var (eA, _, _, _, _) = SetupMissingFixture(Path.Combine(root, "wrapA"), 1);
        var engA = new CleanerEngine(sharedSelf, eA.GeminiDir, eA.AppDataAgy, eA.AppDataGemini, eA.LocalUpdater)
        { TestRunningProcesses = () => [], TestHistoryTime = () => 1_750_000_000 };
        var (eB, _, _, _, _) = SetupMissingFixture(Path.Combine(root, "wrapB"), 1);
        var engB = new CleanerEngine(sharedSelf, eB.GeminiDir, eB.AppDataAgy, eB.AppDataGemini, eB.LocalUpdater)
        { TestRunningProcesses = () => [], TestHistoryTime = () => 1_750_000_000 };

        _ = engA.ObserveOnly();
        _ = engB.ObserveOnly();
        string[] histFiles = Directory.GetFiles(Path.Combine(sharedSelf, "cache"), "root-history-*.json");
        FaultRunner.Assert(histFiles.Length == 2, $"两个独立用户目录共享 SelfDir 时必须隔离历史文件，实际 {histFiles.Length}");

        // Equivalent AgyDir path containing "/./" vs canonical path must normalize to the SAME Key(AgyDir)
        string nonCanonGemini = Path.Combine(Path.GetDirectoryName(eA.GeminiDir)!, ".", Path.GetFileName(eA.GeminiDir));
        var engATrailing = new CleanerEngine(sharedSelf, nonCanonGemini, eA.AppDataAgy, eA.AppDataGemini, eA.LocalUpdater)
        { TestRunningProcesses = () => [], TestHistoryTime = () => 1_750_000_000 };
        _ = engATrailing.ObserveOnly();
        int afterTrailingCount = Directory.GetFiles(Path.Combine(sharedSelf, "cache"), "root-history-*.json").Length;
        FaultRunner.Assert(afterTrailingCount == 2,
            $"BUG-06c: 等价 AgyDir 路径应通过 Path.GetFullPath 归一化为同一个历史键与互斥锁，实际产生了 {afterTrailingCount} 个文件");
    }
}
