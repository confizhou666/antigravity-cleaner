using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using static AntigravityCleaner.FaultSuite.FaultHelpers;

namespace AntigravityCleaner.FaultSuite;

internal static class Rc2SafetyTests
{
    public static void RunAll(FaultRunner runner, string root)
    {
        // P0-1: In-index type-4 references & VerifyIds
        runner.RunCase(root, "RC2_P01_Indexed4_BlocksChild", P01_Indexed4_BlocksChild);
        runner.RunCase(root, "RC2_P01_Indexed4_BlocksMissingRootWorkflow", P01_Indexed4_BlocksMissingRootWorkflow);
        runner.RunCase(root, "RC2_P01_Indexed4_LateRef_Permanent", r => P01_Indexed4_LateRef(r, useRecycle: false));
        runner.RunCase(root, "RC2_P01_Indexed4_LateRef_SimRecycle", r => P01_Indexed4_LateRef(r, useRecycle: true));
        runner.RunCase(root, "RC2_P01_Indexed4_UnmergedWal_ConservativePause", P01_Indexed4_UnmergedWal_ConservativePause);
        runner.RunCase(root, "RC2_P01_Indexed4_CorruptAndUnknownBlob_ConservativePause", P01_Indexed4_CorruptAndUnknownBlob_ConservativePause);
        runner.RunCase(root, "RC2_P01_Indexed4_RefToLiveNormalRoot_NoFalsePause", P01_Indexed4_RefToLiveNormalRoot_NoFalsePause);
        runner.RunCase(root, "RC2_P01_VerifyIds_RemainingAndUnreadableRef", P01_VerifyIds_RemainingAndUnreadableRef);
        runner.RunCase(root, "RC2_P01_DetachedType22_StillBlocks", P01_DetachedType22_StillBlocks);

        // P0-2: Mid-execution ancestor protection chain drift
        runner.RunCase(root, "RC2_P02_LatePinRoot_Permanent", r => P02_LatePinRoot(r, useRecycle: false));
        runner.RunCase(root, "RC2_P02_LatePinRoot_SimRecycle", r => P02_LatePinRoot(r, useRecycle: true));
        runner.RunCase(root, "RC2_P02_LateArchiveMidParent_Permanent", r => P02_LateProtectMidParent(r, useRecycle: false, mode: "archive"));
        runner.RunCase(root, "RC2_P02_LateWhitelistMidParent_SimRecycle", r => P02_LateProtectMidParent(r, useRecycle: true, mode: "whitelist"));
        runner.RunCase(root, "RC2_P02_MissingRootReappears_Permanent", r => P02_MissingRootReappears(r, useRecycle: false));
        runner.RunCase(root, "RC2_P02_MissingRootReappears_SimRecycle", r => P02_MissingRootReappears(r, useRecycle: true));

        // P0-3: Target .db identity swap & handle-bound deletion
        runner.RunCase(root, "RC2_P03_CorruptReplaceMidExec_Permanent", r => P03_CorruptReplaceMidExec(r, useRecycle: false));
        runner.RunCase(root, "RC2_P03_CorruptReplaceMidExec_SimRecycle", r => P03_CorruptReplaceMidExec(r, useRecycle: true));
        runner.RunCase(root, "RC2_P03_ReadOnlyConvDb_HandleBoundDeletesCleanly", P03_ReadOnlyConvDb_HandleBoundDeletesCleanly);

        // P0-4: Foreign keys
        runner.RunCase(root, "RC2_P04_UnexpectedForeignKey_Blocked", P04_UnexpectedForeignKey_Blocked);

        // P0-5: Directory/Legacy manifest verification & AutoMode/Scheduler exclusion
        runner.RunCase(root, "RC2_P05_LegacyLateNewDeliverable_Permanent", r => P05_LegacyLateChange(r, useRecycle: false, kind: "newfile"));
        runner.RunCase(root, "RC2_P05_LegacyLateNewDeliverable_SimRecycle", r => P05_LegacyLateChange(r, useRecycle: true, kind: "newfile"));
        runner.RunCase(root, "RC2_P05_LegacyEmptySubdirAdded_SimRecycle", r => P05_LegacyLateChange(r, useRecycle: true, kind: "emptydir"));
        runner.RunCase(root, "RC2_P05_ActiveAndGlobalScratch_LateSwap_Blocked", P05_ActiveAndGlobalScratch_LateSwap_Blocked);
        runner.RunCase(root, "RC2_P05_UpdaterPendingAndCache_LateSwap_Blocked", P05_UpdaterPendingAndCache_LateSwap_Blocked);
        runner.RunCase(root, "RC2_P05_AutoModeAndRealScheduler_BlocksLegacyAndIndexed4", P05_AutoModeAndRealScheduler_BlocksLegacyAndIndexed4);

        // Scope parity with 3.5.0
        runner.RunCase(root, "RC2_Scope_OwnerChapterRecordBoth_ProtectsSubtree", Scope_OwnerChapterRecordBoth_ProtectsSubtree);
    }

    private static void AttachSimulatedRecycleBin(CleanerEngine engine, string root)
    {
        string simBin = Path.Combine(root, "sim_recycle_bin");
        Directory.CreateDirectory(simBin);
        int seq = 0;
        engine.Deleter.TestRecycleInvoker = paths =>
        {
            foreach (string p in paths)
            {
                string dest = Path.Combine(simBin, $"{Interlocked.Increment(ref seq)}_{Path.GetFileName(p)}");
                if (Directory.Exists(p))
                    Directory.Move(p, dest);
                else if (File.Exists(p))
                    File.Move(p, dest);
            }
            return (0, false);
        };
    }

    private static void WriteHub(CleanerEngine e, IEnumerable<(string Id, byte[] InnerMeta, bool Archived)> entries)
    {
        var bytes = new List<byte>();
        foreach (var (id, meta, arch) in entries)
            bytes.AddRange(BuildHubSummaryEntry(id, WrapRawSummary(meta, arch)));
        File.WriteAllBytes(Path.Combine(e.AgyDir, "agyhub_summaries_proto.pb"), bytes.ToArray());
    }

    private static void InsertRef(CleanerEngine e, string sourceId, string targetId)
    {
        string db = Path.Combine(e.ConvDir, sourceId + ".db");
        ExecSql(db, "INSERT INTO parent_references VALUES (0, $d);", ("$d", BuildType22Ref(targetId)));
    }

    private static long CountSummaryRow(CleanerEngine e, string cid) =>
        ExecSql(e.SummariesDbPath, "SELECT COUNT(*) FROM conversation_summaries WHERE conversation_id = $c;", ("$c", cid));

    private static void P01_Indexed4_BlocksChild(string root)
    {
        var e = CreateIsolatedEngine(root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string owner = NewId(), ext = NewId(), child = NewId();
        byte[] mOwner = BuildRootMeta(owner), mExt = BuildRootMeta(ext), mChild = BuildChildMeta(owner, owner);
        SeedModernSession(e, owner, null, 0, "", mOwner, old);
        SeedModernSession(e, ext, null, 0, "", mExt, old);
        SeedModernSession(e, child, owner, 1, "worker", mChild, old);
        WriteHub(e, [(owner, mOwner, false), (ext, mExt, false), (child, mChild, false)]);
        InsertRef(e, ext, child);

        var scan = e.Scan(new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 });
        FaultRunner.Assert(!scan.DbLoadFailed && !scan.HasUnverifiedIndexedRefs, "Expected clean scan");
        FaultRunner.Assert(!scan.TargetConvIdsForDb.Contains(child), "Indexed type-4 reference must protect child");
        FaultRunner.Assert(scan.KeptReusedSubagents.Any(k => k.FullId == child), "Child should be reported in protected list");
    }

    private static void P01_Indexed4_BlocksMissingRootWorkflow(string root)
    {
        var e = CreateIsolatedEngine(root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string goneRoot = NewId(), ext = NewId(), wf = NewId();
        byte[] mExt = BuildRootMeta(ext), mWf = BuildWorkflowMeta(goneRoot, 3);
        SeedModernSession(e, ext, null, 0, "", mExt, old);
        SeedModernSession(e, wf, null, 0, "worker", mWf, old);
        WriteHub(e, [(ext, mExt, false), (wf, mWf, false)]);
        InsertRef(e, ext, goneRoot);

        var opts = new CleanupOptions { UseRecycleBin = false, IncludeDeletedTrees = true, GraceMinutes = 0 };
        opts.ConfirmedDeletedRoots.Add(goneRoot);
        var scan = e.Scan(opts);
        FaultRunner.Assert(!scan.TargetConvIdsForDb.Contains(wf), "Indexed type-4 ref to missing root must protect workflow");
        FaultRunner.Assert(scan.MissingRoots.Count == 0, "Referenced missing root must not appear as cleanable missing root");
    }

    private static void P01_Indexed4_LateRef(string root, bool useRecycle)
    {
        var e = CreateIsolatedEngine(root);
        if (useRecycle) AttachSimulatedRecycleBin(e, root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string owner = NewId(), ext = NewId(), child = NewId();
        byte[] mOwner = BuildRootMeta(owner), mExt = BuildRootMeta(ext), mChild = BuildChildMeta(owner, owner);
        SeedModernSession(e, owner, null, 0, "", mOwner, old);
        SeedModernSession(e, ext, null, 0, "", mExt, old);
        SeedModernSession(e, child, owner, 1, "worker", mChild, old);
        WriteHub(e, [(owner, mOwner, false), (ext, mExt, false), (child, mChild, false)]);

        var opts = new CleanupOptions { UseRecycleBin = useRecycle, GraceMinutes = 0 };
        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.TargetConvIdsForDb.Contains(child), "Control child must be selected initially");

        bool injected = false;
        var res = e.Apply(scan, opts, onProgress: (_, _, label) =>
        {
            if (!injected && label.Contains("正在清理 SQLite"))
            {
                InsertRef(e, ext, child);
                injected = true;
            }
        });

        FaultRunner.Assert(injected, "Late reference hook must fire");
        FaultRunner.Assert(res.ExitCode != 0, "Late indexed type-4 ref must abort SQLite commit");
        FaultRunner.Assert(CountSummaryRow(e, child) == 1, "Child summary row must be preserved on late ref");
        FaultRunner.Assert(res.Verification is { Passed: false }, "Post-check must fail");
        FaultRunner.Assert(!e.VerifyIds([child]).Passed, "Independent VerifyIds must fail while ref remains");
    }

    private static void P01_Indexed4_UnmergedWal_ConservativePause(string root)
    {
        var e = CreateIsolatedEngine(root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string owner = NewId(), ext = NewId(), child = NewId(), goneRoot = NewId(), wf = NewId();
        byte[] mOwner = BuildRootMeta(owner), mExt = BuildRootMeta(ext), mChild = BuildChildMeta(owner, owner), mWf = BuildWorkflowMeta(goneRoot, 2);
        SeedModernSession(e, owner, null, 0, "", mOwner, old);
        SeedModernSession(e, ext, null, 0, "", mExt, old);
        SeedModernSession(e, child, owner, 1, "worker", mChild, old);
        SeedModernSession(e, wf, null, 0, "worker", mWf, DateTime.UtcNow.AddDays(-2));
        WriteHub(e, [(owner, mOwner, false), (ext, mExt, false), (child, mChild, false), (wf, mWf, false)]);

        // Create non-empty WAL on unrelated indexed DB ext
        File.WriteAllBytes(Path.Combine(e.ConvDir, ext + ".db-wal"), new byte[128]);

        var scan = e.Scan(new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 });
        FaultRunner.Assert(!scan.DbLoadFailed, "Summary DB itself is healthy");
        FaultRunner.Assert(scan.HasUnverifiedIndexedRefs, "Non-empty WAL on indexed DB must flag HasUnverifiedIndexedRefs");
        FaultRunner.Assert(scan.TargetConvIdsForDb.Count == 0, "Zero session deletions may be scheduled while indexed refs are unverified");
        FaultRunner.Assert(scan.MissingRoots.Count == 1 && scan.MissingRoots[0].RootId == goneRoot, "Read-only missing root observation must remain intact");
    }

    private static void P01_Indexed4_CorruptAndUnknownBlob_ConservativePause(string root)
    {
        foreach (string variant in new[] { "corrupt", "unknown_blob", "mismatch_id" })
        {
            var e = CreateIsolatedEngine(Path.Combine(root, variant));
            CreateModernSummariesSchema(e.SummariesDbPath);
            DateTime old = DateTime.UtcNow.AddDays(-20);
            string owner = NewId(), ext = NewId(), child = NewId();
            byte[] mOwner = BuildRootMeta(owner), mExt = BuildRootMeta(ext), mChild = BuildChildMeta(owner, owner);
            SeedModernSession(e, owner, null, 0, "", mOwner, old);
            SeedModernSession(e, ext, null, 0, "", mExt, old);
            SeedModernSession(e, child, owner, 1, "worker", mChild, old);
            WriteHub(e, [(owner, mOwner, false), (ext, mExt, false), (child, mChild, false)]);

            string extDb = Path.Combine(e.ConvDir, ext + ".db");
            if (variant == "corrupt")
                File.WriteAllBytes(extDb, Encoding.ASCII.GetBytes("NOT A SQLITE FILE"));
            else if (variant == "unknown_blob")
                ExecSql(extDb, "INSERT INTO parent_references VALUES (0, $d);", ("$d", new byte[] { 0xFF, 0xFF, 0xFF }));
            else
                ExecSql(extDb, "UPDATE trajectory_meta SET cascade_id = $x;", ("$x", NewId()));

            var scan = e.Scan(new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 });
            FaultRunner.Assert(scan.HasUnverifiedIndexedRefs, $"{variant}: must set HasUnverifiedIndexedRefs");
            FaultRunner.Assert(scan.TargetConvIdsForDb.Count == 0, $"{variant}: must pause all session deletions");
        }
    }

    private static void P01_Indexed4_RefToLiveNormalRoot_NoFalsePause(string root)
    {
        var e = CreateIsolatedEngine(root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string owner1 = NewId(), owner2 = NewId(), ext = NewId(), child2 = NewId();
        byte[] m1 = BuildRootMeta(owner1), m2 = BuildRootMeta(owner2), mExt = BuildRootMeta(ext), mC2 = BuildChildMeta(owner2, owner2);
        SeedModernSession(e, owner1, null, 0, "", m1, old);
        SeedModernSession(e, owner2, null, 0, "", m2, old);
        SeedModernSession(e, ext, null, 0, "", mExt, old);
        SeedModernSession(e, child2, owner2, 1, "worker", mC2, old);
        WriteHub(e, [(owner1, m1, false), (owner2, m2, false), (ext, mExt, false), (child2, mC2, false)]);

        // ext references live normal root owner1 (NOT owner2/child2)
        InsertRef(e, ext, owner1);

        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var scan = e.Scan(opts);
        FaultRunner.Assert(!scan.HasUnverifiedIndexedRefs, "Valid ref to live normal root must NOT trigger unverified-ref pause");
        FaultRunner.Assert(scan.TargetConvIdsForDb.SetEquals([child2]), "Unrelated idle child2 must still be cleanable");
        var res = e.Apply(scan, opts);
        FaultRunner.Assert(res.ExitCode == 0 && !File.Exists(Path.Combine(e.ConvDir, child2 + ".db")) && CountSummaryRow(e, child2) == 0,
            "Unrelated idle child2 must delete cleanly");
    }

    private static void P01_VerifyIds_RemainingAndUnreadableRef(string root)
    {
        var e = CreateIsolatedEngine(root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string ext = NewId(), deletedChild = NewId();
        byte[] mExt = BuildRootMeta(ext);
        SeedModernSession(e, ext, null, 0, "", mExt, old);
        WriteHub(e, [(ext, mExt, false)]);

        // Clean baseline: deletedChild is truly gone everywhere
        FaultRunner.Assert(e.VerifyIds([deletedChild]).Passed, "Absent ID with clean DBs must pass VerifyIds");

        // Add indexed type-4 ref to deletedChild -> VerifyIds MUST fail
        InsertRef(e, ext, deletedChild);
        var r1 = e.VerifyIds([deletedChild]);
        FaultRunner.Assert(!r1.Passed && r1.RemainingIds > 0, "Remaining type-4 reference must fail VerifyIds");

        // Remove ref, then put non-empty WAL on ext -> VerifyIds MUST fail (unreadable ref)
        ExecSql(Path.Combine(e.ConvDir, ext + ".db"), "DELETE FROM parent_references;");
        File.WriteAllBytes(Path.Combine(e.ConvDir, ext + ".db-wal"), new byte[64]);
        var r2 = e.VerifyIds([deletedChild]);
        FaultRunner.Assert(!r2.Passed && !string.IsNullOrEmpty(r2.Error), "Unreadable ref DB must fail VerifyIds");
    }

    private static void P01_DetachedType22_StillBlocks(string root)
    {
        var e = CreateIsolatedEngine(root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string owner = NewId(), child = NewId();
        byte[] mOwner = BuildRootMeta(owner), mChild = BuildChildMeta(owner, owner);
        SeedModernSession(e, owner, null, 0, "", mOwner, old);
        SeedModernSession(e, child, owner, 1, "worker", mChild, old);
        WriteHub(e, [(owner, mOwner, false), (child, mChild, false)]);
        SeedType22Database(e, NewId(), child);

        var scan = e.Scan(new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 });
        FaultRunner.Assert(!scan.TargetConvIdsForDb.Contains(child), "Detached type-22 ref must continue protecting child");
    }

    private static void P02_LatePinRoot(string root, bool useRecycle)
    {
        var e = CreateIsolatedEngine(root);
        if (useRecycle) AttachSimulatedRecycleBin(e, root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string owner = NewId();
        string c1 = "11111111-1111-4111-8111-111111111111";
        string c2 = "21111111-1111-4111-8111-111111111111";
        byte[] mOwner = BuildRootMeta(owner), mC = BuildChildMeta(owner, owner);
        SeedModernSession(e, owner, null, 0, "", mOwner, old);
        SeedModernSession(e, c1, owner, 1, "w1", mC, old);
        SeedModernSession(e, c2, owner, 1, "w2", mC, old);
        WriteHub(e, [(owner, mOwner, false), (c1, mC, false), (c2, mC, false)]);

        var opts = new CleanupOptions { UseRecycleBin = useRecycle, GraceMinutes = 0 };
        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.TargetConvIdsForDb.SetEquals([c1, c2]), "Both children should be selected");

        bool injected = false;
        var res = e.Apply(scan, opts, onProgress: (_, _, _) =>
        {
            if (!injected && !File.Exists(Path.Combine(e.ConvDir, c1 + ".db")) && File.Exists(Path.Combine(e.ConvDir, c2 + ".db")))
            {
                File.WriteAllText(Path.Combine(e.AnnotDir, owner + ".pbtxt"), "pinned: true\n");
                injected = true;
            }
        });

        FaultRunner.Assert(injected, "Late pin hook must fire after c1");
        FaultRunner.Assert(File.Exists(Path.Combine(e.ConvDir, c2 + ".db")), "c2 must NOT be deleted after root pinned");
        FaultRunner.Assert(CountSummaryRow(e, c2) == 1, "c2 summary row must remain");
        FaultRunner.Assert(res.ExitCode != 0 && File.Exists(e.MarkerPath), "Partial completion must leave usable MarkerPath");
    }

    private static void P02_LateProtectMidParent(string root, bool useRecycle, string mode)
    {
        var e = CreateIsolatedEngine(root);
        if (useRecycle) AttachSimulatedRecycleBin(e, root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string owner = NewId(), mid = NewId();
        string l1 = "11111111-1111-4111-8111-111111111111";
        string l2 = "21111111-1111-4111-8111-111111111111";
        byte[] mOwner = BuildRootMeta(owner), mMid = BuildChildMeta(owner, owner), mLeaf = BuildChildMeta(mid, owner);
        // Make mid recent (1 day old) so mid itself is kept while l1/l2 (20 days old) are eligible
        SeedModernSession(e, owner, null, 0, "", mOwner, old);
        SeedModernSession(e, mid, owner, 1, "mid", mMid, DateTime.UtcNow.AddDays(-1));
        SeedModernSession(e, l1, mid, 2, "leaf1", mLeaf, old);
        SeedModernSession(e, l2, mid, 2, "leaf2", mLeaf, old);
        WriteHub(e, [(owner, mOwner, false), (mid, mMid, false), (l1, mLeaf, false), (l2, mLeaf, false)]);

        var opts = new CleanupOptions { UseRecycleBin = useRecycle, GraceMinutes = 0 };
        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.TargetConvIdsForDb.SetEquals([l1, l2]), "Both leaves should be selected");

        bool injected = false;
        var res = e.Apply(scan, opts, onProgress: (_, _, _) =>
        {
            if (!injected && !File.Exists(Path.Combine(e.ConvDir, l1 + ".db")) && File.Exists(Path.Combine(e.ConvDir, l2 + ".db")))
            {
                if (mode == "archive")
                    File.WriteAllText(Path.Combine(e.AnnotDir, mid + ".pbtxt"), "archived: true\n");
                else
                    File.WriteAllText(e.KeepFilePath, mid + "\n");
                injected = true;
            }
        });

        FaultRunner.Assert(injected, "Mid-parent late protection hook must fire");
        FaultRunner.Assert(File.Exists(Path.Combine(e.ConvDir, l2 + ".db")), $"l2 must be preserved when mid gets {mode}");
        FaultRunner.Assert(CountSummaryRow(e, l2) == 1 && res.ExitCode != 0, "Index must be preserved on partial abort");
    }

    private static void P02_MissingRootReappears(string root, bool useRecycle)
    {
        var e = CreateIsolatedEngine(root);
        if (useRecycle) AttachSimulatedRecycleBin(e, root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string goneRoot = NewId();
        string w1 = "11111111-1111-4111-8111-111111111111";
        string w2 = "21111111-1111-4111-8111-111111111111";
        string other = NewId();
        byte[] mOther = BuildRootMeta(other), mW1 = BuildWorkflowMeta(goneRoot, 1), mW2 = BuildWorkflowMeta(goneRoot, 2);
        SeedModernSession(e, other, null, 0, "", mOther, old);
        SeedModernSession(e, w1, null, 0, "wf1", mW1, old);
        SeedModernSession(e, w2, null, 0, "wf2", mW2, old);
        WriteHub(e, [(other, mOther, false), (w1, mW1, false), (w2, mW2, false)]);

        var opts = new CleanupOptions { UseRecycleBin = useRecycle, IncludeDeletedTrees = true, GraceMinutes = 0 };
        opts.ConfirmedDeletedRoots.Add(goneRoot);
        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.TargetConvIdsForDb.SetEquals([w1, w2]), "Both workflows should be selected");

        bool injected = false;
        var res = e.Apply(scan, opts, onProgress: (_, _, _) =>
        {
            if (!injected && !File.Exists(Path.Combine(e.ConvDir, w1 + ".db")) && File.Exists(Path.Combine(e.ConvDir, w2 + ".db")))
            {
                // Root suddenly reappears on disk!
                File.WriteAllText(Path.Combine(e.ConvDir, goneRoot + ".db"), "restored");
                injected = true;
            }
        });

        FaultRunner.Assert(injected, "Missing-root reappear hook must fire");
        FaultRunner.Assert(File.Exists(Path.Combine(e.ConvDir, w2 + ".db")), "w2 must be preserved once missing root reappears");
        FaultRunner.Assert(CountSummaryRow(e, w2) == 1 && res.ExitCode != 0, "SQLite commit must abort");
    }

    private static void P03_CorruptReplaceMidExec(string root, bool useRecycle)
    {
        var e = CreateIsolatedEngine(root);
        if (useRecycle) AttachSimulatedRecycleBin(e, root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string owner = NewId();
        string c1 = "11111111-1111-4111-8111-111111111111";
        string c2 = "21111111-1111-4111-8111-111111111111";
        byte[] mOwner = BuildRootMeta(owner), mC = BuildChildMeta(owner, owner);
        SeedModernSession(e, owner, null, 0, "", mOwner, old);
        SeedModernSession(e, c1, owner, 1, "w1", mC, old);
        SeedModernSession(e, c2, owner, 1, "w2", mC, old);
        WriteHub(e, [(owner, mOwner, false), (c1, mC, false), (c2, mC, false)]);

        var opts = new CleanupOptions { UseRecycleBin = useRecycle, GraceMinutes = 0 };
        var scan = e.Scan(opts);

        bool injected = false;
        var res = e.Apply(scan, opts, onProgress: (_, _, _) =>
        {
            string c2Db = Path.Combine(e.ConvDir, c2 + ".db");
            if (!injected && !File.Exists(Path.Combine(e.ConvDir, c1 + ".db")) && File.Exists(c2Db))
            {
                long lenBefore = new FileInfo(c2Db).Length;
                byte[] replacement = new byte[lenBefore];
                Array.Fill(replacement, (byte)'Z');
                File.WriteAllBytes(c2Db, replacement);
                File.SetLastWriteTimeUtc(c2Db, old.AddMinutes(1));
                injected = true;
            }
        });

        FaultRunner.Assert(injected, "Corrupt replace hook must fire");
        FaultRunner.Assert(File.Exists(Path.Combine(e.ConvDir, c2 + ".db")), "Replaced c2.db must be preserved");
        FaultRunner.Assert(CountSummaryRow(e, c2) == 1 && res.ExitCode != 0, "Index must be preserved");
    }

    private static void P03_ReadOnlyConvDb_HandleBoundDeletesCleanly(string root)
    {
        var e = CreateIsolatedEngine(root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string owner = NewId(), child = NewId();
        byte[] mOwner = BuildRootMeta(owner), mChild = BuildChildMeta(owner, owner);
        SeedModernSession(e, owner, null, 0, "", mOwner, old);
        SeedModernSession(e, child, owner, 1, "w1", mChild, old);
        WriteHub(e, [(owner, mOwner, false), (child, mChild, false)]);

        string childDb = Path.Combine(e.ConvDir, child + ".db");
        File.SetAttributes(childDb, FileAttributes.ReadOnly);

        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var scan = e.Scan(opts);
        var res = e.Apply(scan, opts);
        FaultRunner.Assert(res.ExitCode == 0 && !File.Exists(childDb) && CountSummaryRow(e, child) == 0,
            $"Legitimate ReadOnly child .db should delete cleanly via handle-bound FileBasicInfo+FileDispositionInfo (rc={res.ExitCode})");
    }

    private static void P04_UnexpectedForeignKey_Blocked(string root)
    {
        var e = CreateIsolatedEngine(root);
        // Create summaries table with an unexpected FK on conversation_parents
        ExecSql(e.SummariesDbPath, """
            CREATE TABLE conversation_summaries(
                conversation_id TEXT PRIMARY KEY, parent_conversation_id TEXT, nesting_depth INTEGER,
                agent_name TEXT, title TEXT, status TEXT, not_fully_idle INTEGER, killed INTEGER,
                source TEXT, last_modified_time TEXT, last_user_input_time TEXT, raw_summary BLOB
            );
            CREATE TABLE conversations_fts(conversation_id TEXT, archived INTEGER);
            CREATE TABLE conversation_parents(
                conversation_id TEXT, parent_id TEXT,
                FOREIGN KEY(conversation_id) REFERENCES conversation_summaries(conversation_id) ON DELETE CASCADE
            );
            """);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string owner = NewId(), child = NewId();
        byte[] mOwner = BuildRootMeta(owner), mChild = BuildChildMeta(owner, owner);
        SeedModernSession(e, owner, null, 0, "", mOwner, old);
        SeedModernSession(e, child, owner, 1, "w1", mChild, old);
        WriteHub(e, [(owner, mOwner, false), (child, mChild, false)]);

        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var res = e.Apply(e.Scan(opts), opts);
        FaultRunner.Assert(res.ExitCode != 0 && CountSummaryRow(e, child) == 1,
            "Unexpected foreign key constraint on index tables must block SQLite commit");
    }

    private static void P05_LegacyLateChange(string root, bool useRecycle, string kind)
    {
        var e = CreateIsolatedEngine(root);
        if (useRecycle) AttachSimulatedRecycleBin(e, root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string existing = Path.Combine(e.AppDataGemini, "old.tmp");
        File.WriteAllText(existing, "12345");
        File.SetLastWriteTimeUtc(existing, old);
        Directory.SetLastWriteTimeUtc(e.AppDataGemini, old);

        var opts = new CleanupOptions
        {
            UseRecycleBin = useRecycle,
            AutoMode = false,
            IncludeLegacy = true,
            IncludeSubagents = false,
            IncludeVacuum = false,
            GraceMinutes = 0
        };
        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.Actions.Any(a => a.Category == CleanupCategory.LegacyGeminiAppData && a.DirManifestHash != null),
            "Legacy directory action must carry DirManifestHash");

        bool injected = false;
        string marker = Path.Combine(e.AppDataGemini, "deliverable.txt");
        string emptyDir = Path.Combine(e.AppDataGemini, "new-empty-dir");
        var res = e.Apply(scan, opts, onProgress: (_, _, label) =>
        {
            if (!injected && label.Contains("准备执行安全清理"))
            {
                if (kind == "newfile")
                    File.WriteAllText(marker, "important output");
                else
                    Directory.CreateDirectory(emptyDir);
                injected = true;
            }
        });

        FaultRunner.Assert(injected, $"Hook must fire for {kind}");
        FaultRunner.Assert(res.ExitCode != 0 && Directory.Exists(e.AppDataGemini), $"Legacy dir must be preserved on {kind}");
        if (kind == "newfile") FaultRunner.Assert(File.Exists(marker), "New deliverable must exist");
        if (kind == "emptydir") FaultRunner.Assert(Directory.Exists(emptyDir), "New empty subdir must exist");
    }

    private static void P05_ActiveAndGlobalScratch_LateSwap_Blocked(string root)
    {
        var e = CreateIsolatedEngine(root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string owner = NewId();
        byte[] mOwner = BuildRootMeta(owner);
        SeedModernSession(e, owner, null, 0, "", mOwner, old);
        WriteHub(e, [(owner, mOwner, false)]);

        string activeScratch = Path.Combine(e.BrainDir, owner, "scratch");
        Directory.CreateDirectory(activeScratch);
        string aFile = Path.Combine(activeScratch, "tmp.txt");
        File.WriteAllText(aFile, "aaaa");
        File.SetLastWriteTimeUtc(aFile, old);

        string gSub = Path.Combine(e.GlobalScratchDir, "gdir");
        Directory.CreateDirectory(gSub);
        string gFile = Path.Combine(gSub, "note.txt");
        File.WriteAllText(gFile, "bbbb");
        File.SetLastWriteTimeUtc(gFile, old);

        var opts = new CleanupOptions
        {
            UseRecycleBin = false,
            IncludeSubagents = false,
            IncludeVacuum = false,
            CleanActiveScratch = true,
            CleanGlobalScratch = true,
            GraceMinutes = 0
        };
        var scan = e.Scan(opts);
        // Active top-level conversation scratch stays conservatively protected (3.5.0 parity: protectedIds includes activeUsers),
        // Global scratch must preserve late deliverables.
        FaultRunner.Assert(!scan.Actions.Any(a => a.Category == CleanupCategory.OptInActiveScratch),
            "Active conversation scratch must stay conservatively excluded (3.5.0 parity)");
        FaultRunner.Assert(scan.Actions.Any(a => a.Category == CleanupCategory.OptInGlobalScratch && a.DirManifestHash != null),
            "Global scratch must carry DirManifestHash");

        bool injected = false;
        var res = e.Apply(scan, opts, onProgress: (_, _, label) =>
        {
            if (!injected && label.Contains("准备执行安全清理"))
            {
                File.WriteAllText(gFile, "XXXX");
                File.WriteAllText(Path.Combine(gSub, "new_work.md"), "user work");
                injected = true;
            }
        });

        FaultRunner.Assert(injected && res.ExitCode != 0, "Late global scratch mutation must abort");
        FaultRunner.Assert(File.Exists(aFile) && File.ReadAllText(aFile) == "aaaa", "Active scratch must remain untouched");
        FaultRunner.Assert(File.Exists(gFile) && File.ReadAllText(gFile) == "XXXX", "Global scratch modified file must be preserved");
        FaultRunner.Assert(File.Exists(Path.Combine(gSub, "new_work.md")), "Global scratch new deliverable must be preserved");
    }

    private static void P05_UpdaterPendingAndCache_LateSwap_Blocked(string root)
    {
        var e = CreateIsolatedEngine(root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);

        string fakeClient = Path.Combine(root, "client", "Antigravity.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(fakeClient)!);
        File.WriteAllText(fakeClient, "client");
        e.InstalledClientExeOverride = fakeClient;
        e.TestVersionReader = p => p == fakeClient ? new Version(2, 41, 1, 0) : new Version(2, 41, 0, 0);

        string pendingDir = Path.Combine(e.LocalUpdater, "pending");
        Directory.CreateDirectory(pendingDir);
        string pFile = Path.Combine(pendingDir, "Antigravity-2.41.0.exe");
        File.WriteAllText(pFile, "oldbin");
        File.SetLastWriteTimeUtc(pFile, old);
        Directory.SetLastWriteTimeUtc(pendingDir, old);

        string cacheDir = Path.Combine(e.AppDataAgy, "Cache");
        Directory.CreateDirectory(cacheDir);
        string cFile = Path.Combine(cacheDir, "c1.dat");
        File.WriteAllText(cFile, "1111");
        File.SetLastWriteTimeUtc(cFile, old);

        var opts = new CleanupOptions
        {
            UseRecycleBin = false,
            IncludeSubagents = false,
            IncludeVacuum = false,
            IncludeUpdater = true,
            IncludeCaches = true,
            GraceMinutes = 0
        };
        var scan = e.Scan(opts);
        FaultRunner.Assert(scan.Actions.Any(a => a.Category == CleanupCategory.UpdaterInstallers && a.DirManifestHash != null), "Updater pending dir must have manifest hash");
        FaultRunner.Assert(scan.Actions.Any(a => a.Category == CleanupCategory.SafeBrowserCaches && a.DirManifestHash != null), "Cache dir must have manifest hash");

        bool injected = false;
        var res = e.Apply(scan, opts, onProgress: (_, _, label) =>
        {
            if (!injected && label.Contains("准备执行安全清理"))
            {
                File.WriteAllText(Path.Combine(pendingDir, "fresh.exe"), "new");
                File.WriteAllText(cFile, "2222");
                File.SetLastWriteTimeUtc(cFile, old);
                injected = true;
            }
        });

        FaultRunner.Assert(injected && res.ExitCode != 0, "Late updater/cache mutation must abort");
        FaultRunner.Assert(File.Exists(Path.Combine(pendingDir, "fresh.exe")), "Updater pending dir must be preserved");
        FaultRunner.Assert(File.Exists(cFile) && File.ReadAllText(cFile) == "2222", "Cache dir must be preserved");
    }

    private static void P05_AutoModeAndRealScheduler_BlocksLegacyAndIndexed4(string root)
    {
        var e = CreateIsolatedEngine(root);
        CreateModernSummariesSchema(e.SummariesDbPath);
        DateTime old = DateTime.UtcNow.AddDays(-20);
        string owner = NewId(), ext = NewId(), refChild = NewId(), freeChild = NewId();
        byte[] mOwner = BuildRootMeta(owner), mExt = BuildRootMeta(ext), mC = BuildChildMeta(owner, owner);
        SeedModernSession(e, owner, null, 0, "", mOwner, old);
        SeedModernSession(e, ext, null, 0, "", mExt, old);
        SeedModernSession(e, refChild, owner, 1, "ref_worker", mC, old);
        SeedModernSession(e, freeChild, owner, 1, "free_worker", mC, old);
        WriteHub(e, [(owner, mOwner, false), (ext, mExt, false), (refChild, mC, false), (freeChild, mC, false)]);
        InsertRef(e, ext, refChild);

        string legacyFile = Path.Combine(e.AppDataGemini, "legacy.txt");
        File.WriteAllText(legacyFile, "keep-legacy");
        File.SetLastWriteTimeUtc(legacyFile, old);
        Directory.SetLastWriteTimeUtc(e.AppDataGemini, old);

        // 1) Direct Apply(AutoMode=true, IncludeLegacy=true) MUST be rejected with ExitCode=2
        var directBadOpts = new CleanupOptions { AutoMode = true, IncludeLegacy = true, UseRecycleBin = false, GraceMinutes = 0 };
        var directScan = e.Scan(directBadOpts);
        FaultRunner.Assert(!directScan.Actions.Any(a => a.Category == CleanupCategory.LegacyGeminiAppData), "AutoMode Scan must exclude legacy");
        var directRes = e.Apply(directScan, directBadOpts);
        FaultRunner.Assert(directRes.ExitCode == 2 && File.Exists(legacyFile) && File.Exists(Path.Combine(e.ConvDir, freeChild + ".db")),
            "Direct Apply with AutoMode && IncludeLegacy must abort with rc=2 before touching anything");

        // 2) Real SchedulerHelper.RunAutoMode sanitizes options, preserves legacy & indexed4-referenced child, and deletes freeChild cleanly!
        var schedOpts = new CleanupOptions
        {
            IncludeLegacy = true,
            IncludeSubagents = true,
            IncludeVacuum = true,
            UseRecycleBin = false,
            GraceMinutes = 0,
            Notify = false
        };
        int rc = SchedulerHelper.RunAutoMode(schedOpts, e, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), (_, _) => { });
        FaultRunner.Assert(rc == 0, $"Real SchedulerHelper.RunAutoMode should succeed with rc=0 (got {rc})");
        FaultRunner.Assert(File.Exists(legacyFile), "Real RunAutoMode must preserve LegacyGeminiAppData");
        FaultRunner.Assert(File.Exists(Path.Combine(e.ConvDir, refChild + ".db")) && CountSummaryRow(e, refChild) == 1,
            "Real RunAutoMode must preserve indexed type-4 referenced child");
        FaultRunner.Assert(!File.Exists(Path.Combine(e.ConvDir, freeChild + ".db")) && CountSummaryRow(e, freeChild) == 0,
            "Real RunAutoMode must cleanly delete unreferenced idle child");
    }

    private static void Scope_OwnerChapterRecordBoth_ProtectsSubtree(string root)
    {
        foreach (string mode in new[] { "owner-chapter", "owner-record", "owner-both" })
        {
            var e = CreateIsolatedEngine(Path.Combine(root, mode));
            CreateModernSummariesSchema(e.SummariesDbPath);
            DateTime old = DateTime.UtcNow.AddDays(-20);
            string owner = NewId(), child = NewId(), grand = NewId();
            byte[] mOwner = BuildRootMeta(owner), mChild = BuildChildMeta(owner, owner), mGrand = BuildChildMeta(child, owner);
            SeedModernSession(e, owner, null, 0, "", mOwner, old);
            SeedModernSession(e, child, owner, 1, "w1", mChild, old);
            SeedModernSession(e, grand, child, 2, "w2", mGrand, old);
            WriteHub(e, [(owner, mOwner, false), (child, mChild, false), (grand, mGrand, false)]);

            if (mode is "owner-chapter" or "owner-both")
            {
                string chapDir = Path.Combine(e.AgyDir, "chapter_titles");
                Directory.CreateDirectory(chapDir);
                File.WriteAllBytes(Path.Combine(chapDir, owner + ".pb"), [1, 2, 3]);
            }
            if (mode is "owner-record" or "owner-both")
                Directory.CreateDirectory(Path.Combine(e.BrowserRecDir, owner));

            var scan = e.Scan(new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 });
            FaultRunner.Assert(!scan.TargetConvIdsForDb.Contains(owner), $"{mode}: owner must not be selected");
            FaultRunner.Assert(!scan.TargetConvIdsForDb.Contains(child), $"{mode}: child must not be selected (3.5.0 parity)");
            FaultRunner.Assert(!scan.TargetConvIdsForDb.Contains(grand), $"{mode}: grandchild must not be selected (3.5.0 parity)");
        }
    }
}
