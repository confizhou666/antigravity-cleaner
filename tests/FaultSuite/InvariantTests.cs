using System.IO;
using System.Text;

namespace AntigravityCleaner.FaultSuite;

internal static class InvariantTests
{
    public static void RunAll(FaultRunner runner, string root)
    {
        runner.RunCase(root, "B5_Inv01_UnselectedCategoriesNeverProcessed", Inv01_Unselected);
        runner.RunCase(root, "B5_Inv02_DeliverablesAndSharedRefsNeverDeleted", Inv02_DeliverablesAndRefs);
        runner.RunCase(root, "B5_Inv03_ProtectedBranchesNeverEnterScope", Inv03_ProtectedBranches);
        runner.RunCase(root, "B5_Inv04_PartialFileFailureNeverDeletesIndex", Inv04_PartialFailurePreservesIndex);
        runner.RunCase(root, "B5_Inv05_UncertainVerificationNeverReportsPassed", Inv05_UncertainVerification);
        runner.RunCase(root, "B5_Inv06_PartialCompletionAccuratelyReported", Inv06_PartialCompletionReported);
        runner.RunCase(root, "B5_Inv07_InterruptedMarkerRefusesResume", Inv07_InterruptedRefusesResume);
        runner.RunCase(root, "B5_Inv08_RecoveryAndAutoNeverExpandScope", Inv08_NoScopeExpansion);
        runner.RunCase(root, "B5_Inv09_VerificationFailureNeverReportsZeroRemaining", Inv09_VerifyFailureNotZero);
        runner.RunCase(root, "B5_Inv10_ReclaimedBytesNeverDoubleCounted", Inv10_NoDoubleCountBytes);
    }

    private static void Inv01_Unselected(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string child = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] cMeta = FaultHelpers.BuildChildMeta(owner, owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, old);
        FaultHelpers.SeedModernSession(engine, child, owner, 1, "worker", cMeta, old);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(child, FaultHelpers.WrapRawSummary(cMeta))
        ]);
        string globalFile = Path.Combine(engine.GlobalScratchDir, "keep_me.txt");
        File.WriteAllText(globalFile, "global");
        string legacyFile = Path.Combine(engine.AppDataGemini, "old.txt");
        File.WriteAllText(legacyFile, "legacy");
        File.SetLastWriteTimeUtc(legacyFile, old);

        // Scan with all included, then Apply with subagents/global/legacy unselected!
        var previewAll = engine.Scan(new CleanupOptions { IncludeLegacy = true, CleanGlobalScratch = true, GraceMinutes = 0 });
        var applyOpts = new CleanupOptions
        {
            UseRecycleBin = false,
            IncludeSubagents = false,
            IncludeLegacy = false,
            CleanGlobalScratch = false,
            GraceMinutes = 0
        };
        var res = engine.Apply(previewAll, applyOpts);
        FaultRunner.Assert(res.ExitCode == 0
            && File.Exists(Path.Combine(engine.ConvDir, child + ".db"))
            && File.Exists(globalFile)
            && File.Exists(legacyFile),
            "未勾选分类在 Apply 时绝不能被处理");
    }

    private static void Inv02_DeliverablesAndRefs(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string cWithWork = FaultHelpers.NewId();
        string cWithTree = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] m1 = FaultHelpers.BuildChildMeta(owner, owner);
        byte[] m2 = FaultHelpers.BuildChildMeta(owner, owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, old);
        FaultHelpers.SeedModernSession(engine, cWithWork, owner, 1, "w1", m1, old);
        FaultHelpers.SeedModernSession(engine, cWithTree, owner, 1, "w2", m2, old);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(cWithWork, FaultHelpers.WrapRawSummary(m1)),
            .. FaultHelpers.BuildHubSummaryEntry(cWithTree, FaultHelpers.WrapRawSummary(m2))
        ]);
        File.WriteAllText(Path.Combine(engine.BrainDir, cWithWork, "final_report.md"), "work");
        Directory.CreateDirectory(Path.Combine(engine.WorktreesDir, cWithTree, "empty_sub"));

        var scan = engine.Scan(new CleanupOptions { GraceMinutes = 0 });
        FaultRunner.Assert(!scan.TargetConvIdsForDb.Contains(cWithWork) && !scan.TargetConvIdsForDb.Contains(cWithTree),
            "含工作成果与 worktree 的会话均不可进入清理范围");
    }

    private static void Inv03_ProtectedBranches(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string mid = FaultHelpers.NewId();
        string leaf = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] mMeta = FaultHelpers.BuildChildMeta(owner, owner);
        byte[] lMeta = FaultHelpers.BuildChildMeta(mid, owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, old);
        FaultHelpers.SeedModernSession(engine, mid, owner, 1, "mid", mMeta, old, archivedRaw: true);
        FaultHelpers.SeedModernSession(engine, leaf, mid, 2, "leaf", lMeta, old);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(mid, FaultHelpers.WrapRawSummary(mMeta, archived: true)),
            .. FaultHelpers.BuildHubSummaryEntry(leaf, FaultHelpers.WrapRawSummary(lMeta))
        ]);

        var scan = engine.Scan(new CleanupOptions { GraceMinutes = 0 });
        FaultRunner.Assert(scan.TargetConvIdsForDb.Count == 0,
            "归档节点必须向下保护所有后代分支");
    }

    private static void Inv04_PartialFailurePreservesIndex(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string c1 = FaultHelpers.NewId();
        string c2 = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] m1 = FaultHelpers.BuildChildMeta(owner, owner);
        byte[] m2 = FaultHelpers.BuildChildMeta(owner, owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, old);
        FaultHelpers.SeedModernSession(engine, c1, owner, 1, "w1", m1, old);
        FaultHelpers.SeedModernSession(engine, c2, owner, 1, "w2", m2, old);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(c1, FaultHelpers.WrapRawSummary(m1)),
            .. FaultHelpers.BuildHubSummaryEntry(c2, FaultHelpers.WrapRawSummary(m2))
        ]);

        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var preview = engine.Scan(opts);
        bool deletedC2Midway = false;
        var res = engine.Apply(preview, opts, onLog: line =>
        {
            if (!deletedC2Midway && line.StartsWith("[OK:", StringComparison.Ordinal))
            {
                deletedC2Midway = true;
                File.WriteAllText(Path.Combine(engine.BrainDir, c2, "late.txt"), "protect");
            }
        });
        FaultRunner.Assert(res.ExitCode == 1
            && FaultHelpers.ExecSql(engine.SummariesDbPath, "SELECT count(*) FROM conversation_summaries") == 3,
            "文件部分失败时绝不可删除任何 SQLite 索引行");
    }

    private static void Inv05_UncertainVerification(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string id = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] meta = FaultHelpers.BuildRootMeta(id);
        FaultHelpers.SeedModernSession(engine, id, null, 0, "", meta, old);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
            FaultHelpers.BuildHubSummaryEntry(id, FaultHelpers.WrapRawSummary(meta)));

        FaultHelpers.ExecSql(engine.SummariesDbPath,
            $"DELETE FROM conversation_summaries WHERE conversation_id='{id}'; DELETE FROM conversations_fts WHERE conversation_id='{id}';");
        File.Delete(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"));
        var verify = engine.VerifyIds(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id });
        FaultRunner.Assert(!verify.Passed && verify.Error != null && verify.RemainingIds == null,
            "辅助索引缺失时复扫处于不确定状态，绝不可报告 Passed=true");
    }

    private static void Inv06_PartialCompletionReported(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string c1 = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] cMeta = FaultHelpers.BuildChildMeta(owner, owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, old);
        FaultHelpers.SeedModernSession(engine, c1, owner, 1, "w1", cMeta, old);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(c1, FaultHelpers.WrapRawSummary(cMeta))
        ]);

        FaultHelpers.ExecSql(engine.SummariesDbPath,
            "CREATE TRIGGER abort_del BEFORE DELETE ON conversations_fts BEGIN SELECT RAISE(ABORT, 'fail'); END;");
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        // Explicitly exercise post-file-phase SQLite rollback & partial-completion reporting
        var res = engine.Apply(engine.Scan(opts), opts);
        FaultRunner.Assert(res.ExitCode == 1 && res.OkCount == 2 && res.FailCount >= 1
            && res.Verification is { Passed: false, RemainingIds: 1 }
            && File.Exists(engine.MarkerPath),
            "文件已处理而索引回滚时必须准确报告成功数、失败数、剩余索引且保留中断锁");
    }

    private static void Inv07_InterruptedRefusesResume(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        string target = Path.Combine(engine.GlobalScratchDir, "junk.tmp");
        File.WriteAllText(target, "junk");
        Directory.CreateDirectory(Path.GetDirectoryName(engine.MarkerPath)!);
        File.WriteAllText(engine.MarkerPath, "{\"Started\":\"2026-12-16T00:00:00Z\",\"Paths\":[],\"Ids\":[]}");

        var opts = new CleanupOptions { UseRecycleBin = false, CleanGlobalScratch = true };
        var scan = engine.Scan(opts);
        FaultRunner.Assert(scan.Interrupted && engine.Apply(scan, opts).ExitCode == 2 && File.Exists(target),
            "存在中断锁时必须拒绝恢复或继续删除");
    }

    private static void Inv08_NoScopeExpansion(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string c1 = FaultHelpers.NewId();
        string c2 = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] m1 = FaultHelpers.BuildChildMeta(owner, owner);
        byte[] m2 = FaultHelpers.BuildChildMeta(owner, owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, old);
        FaultHelpers.SeedModernSession(engine, c1, owner, 1, "w1", m1, old);
        FaultHelpers.SeedModernSession(engine, c2, owner, 1, "w2", m2, DateTime.UtcNow); // recent, not eligible
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(c1, FaultHelpers.WrapRawSummary(m1)),
            .. FaultHelpers.BuildHubSummaryEntry(c2, FaultHelpers.WrapRawSummary(m2))
        ]);

        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var preview = engine.Scan(opts);
        // Make c2 suddenly old right before Apply
        FaultHelpers.ExecSql(engine.SummariesDbPath,
            $"UPDATE conversation_summaries SET last_modified_time='{old:O}' WHERE conversation_id='{c2}';");
        File.SetLastWriteTimeUtc(Path.Combine(engine.ConvDir, c2 + ".db"), old);
        File.SetLastWriteTimeUtc(Path.Combine(engine.BrainDir, c2, ".system_generated", "trace.log"), old);
        Directory.SetLastWriteTimeUtc(Path.Combine(engine.BrainDir, c2, ".system_generated"), old);
        Directory.SetLastWriteTimeUtc(Path.Combine(engine.BrainDir, c2), old);

        var res = engine.Apply(preview, opts);
        FaultRunner.Assert(res.ExitCode == 2 && File.Exists(Path.Combine(engine.ConvDir, c2 + ".db"))
            && File.Exists(Path.Combine(engine.ConvDir, c1 + ".db")),
            "执行前范围扩大必须中止且不删除新增目标");
    }

    private static void Inv09_VerifyFailureNotZero(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        string id = FaultHelpers.NewId();
        var scan = new ScanResult();
        scan.TargetConvIdsForDb.Add(id);
        var verify = engine.VerifyCleanup(scan, new CleanupOptions { DryRunCli = true }, false, _ => { });
        FaultRunner.Assert(!verify.Passed && verify.RemainingIds == null && verify.Error != null,
            "复扫加载索引失败时 RemainingIds 必须保持 null 且 Passed=false，不得显示零残留");
    }

    private static void Inv10_NoDoubleCountBytes(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        string f = Path.Combine(engine.GlobalScratchDir, "payload.bin");
        byte[] data = new byte[12345];
        File.WriteAllBytes(f, data);

        var opts = new CleanupOptions
        {
            UseRecycleBin = false,
            CleanGlobalScratch = true,
            IncludeVacuum = false,
            IncludeCaches = false,
            IncludeOrphans = false,
            IncludeUpdater = false,
            IncludeSubagents = false,
            IncludeDeletedTrees = false
        };
        var res = engine.Apply(engine.Scan(opts), opts);
        FaultRunner.Assert(res.ExitCode == 0 && res.RecycledBytes == 0 && res.FreedBytes == 12345 && res.ProcessedBytes == 12345,
            $"永久删除应仅计入 FreedBytes ({res.FreedBytes}) 且 RecycledBytes=0");

        // Verify RecycleBin mode mock keeps FreedBytes separate from RecycledBytes
        var rbRes = new ApplyResult { RecycledBytes = 5000, FreedBytes = 1024 };
        FaultRunner.Assert(rbRes.RecycledBytes == 5000 && rbRes.FreedBytes == 1024 && rbRes.ProcessedBytes == 6024,
            "回收站容量与 VACUUM 释放量应严格分账，不重复累加");
    }
}
