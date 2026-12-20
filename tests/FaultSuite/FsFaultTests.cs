using System.IO;
using System.Security.AccessControl;
using System.Text;

namespace AntigravityCleaner.FaultSuite;

internal static class FsFaultTests
{
    public static void RunAll(FaultRunner runner, string root)
    {
        runner.RunCase(root, "B1_01_ExclusiveFileLock_PreservesBatchAndIndex", B1_01_ExclusiveFileLock);
        runner.RunCase(root, "B1_02_AccessDenied_SubdirInSystemGenerated_Protected", B1_02_AccessDeniedSubdir);
        runner.RunCase(root, "B1_03_ReadOnlyFilesAndDirs_DeletedSafely", B1_03_ReadOnlyFilesAndDirs);
        runner.RunCase(root, "B1_04_RenamedOrVanishedAfterScan_AbortsSafely", B1_04_RenamedOrVanishedAfterScan);
        runner.RunCase(root, "B1_05_LateDeliverable_OptInScratchAndPendingUpdater_Blocked", B1_05_LateDeliverableNonConvTargets);
        runner.RunCase(root, "B1_06_PathReplacedWithJunction_TOCTOU_Blocked", B1_06_PathReplacedWithJunction);
        runner.RunCase(root, "B1_07_HardLink_PreservesExternalTargetAttributes", B1_07_HardLinkAttributes);
        runner.RunCase(root, "B1_08_NestedReparsePoint_InSystemGenerated_Protected", B1_08_NestedReparsePoint);
        runner.RunCase(root, "B1_09_LongPath_RecycleBin_Vs_PermanentDelete", B1_09_LongPathRecycleVsPermanent);
        runner.RunCase(root, "B1_10_ChineseSpacesSpecialChars_Paths", B1_10_SpecialCharacters);
        runner.RunCase(root, "B1_11_BackupFailure_And_UnwritableLogsDir", B1_11_BackupAndLogFailures);
        runner.RunCase(root, "B1_12_SafeDeleterFence_SidecarDir_RelativeAncestors_ZeroMtime", B1_12_FenceAndBoundaryChecks);
        runner.RunCase(root, "B1_13_KeepIds_Locked_And_ReadOnly", B1_13_KeepIdsFailures);
        runner.RunCase(root, "B1_14_LockedPbtxtDuringScan_ProtectsWithoutCrash", B1_14_LockedPbtxtDuringScan);
    }

    private static (CleanerEngine Engine, string Owner, string Child) SeedPair(string root, int ageDays = 10)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        string child = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-ageDays);
        byte[] ownerMeta = FaultHelpers.BuildRootMeta(owner);
        byte[] childMeta = FaultHelpers.BuildChildMeta(owner, owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", ownerMeta, old);
        FaultHelpers.SeedModernSession(engine, child, owner, 1, "worker", childMeta, old);
        byte[] hub =
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(ownerMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(child, FaultHelpers.WrapRawSummary(childMeta))
        ];
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"), hub);
        return (engine, owner, child);
    }

    private static void B1_01_ExclusiveFileLock(string root)
    {
        var (engine, _, child) = SeedPair(root);
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var preview = engine.Scan(opts);
        FaultRunner.Assert(preview.TargetConvIdsForDb.SetEquals([child]), "应识别过期子会话");

        string trace = Path.Combine(engine.BrainDir, child, ".system_generated", "trace.log");
        using (var lockStream = new FileStream(trace, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var res = engine.Apply(preview, opts);
            FaultRunner.Assert(res.ExitCode == 2 && res.OkCount == 0,
                $"独占锁应中止清理，实际 ExitCode={res.ExitCode}, Ok={res.OkCount}");
        }
        FaultRunner.Assert(File.Exists(Path.Combine(engine.ConvDir, child + ".db")), "会话库应保留");
        FaultRunner.Assert(FaultHelpers.ExecSql(engine.SummariesDbPath, "SELECT count(*) FROM conversation_summaries") == 2,
            "SQLite 索引应完整保留");
    }

    private static void B1_02_AccessDeniedSubdir(string root)
    {
        var (engine, _, child) = SeedPair(root);
        string lockedDir = Path.Combine(engine.BrainDir, child, ".system_generated", "locked_sub");
        Directory.CreateDirectory(lockedDir);
        string precious = Path.Combine(lockedDir, "precious.txt");
        File.WriteAllText(precious, "keep", Encoding.UTF8);

        FileSystemAccessRule rule;
        try
        {
            rule = FaultHelpers.DenyCurrentUserListRule();
            FaultHelpers.AddDenyRule(lockedDir, rule);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PrivilegeNotHeldException or PlatformNotSupportedException)
        {
            throw new SkipFaultTestException("当前环境不允许修改目录 ACL: " + ex.Message);
        }

        try
        {
            var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
            var scan = engine.Scan(opts);
            FaultRunner.Assert(!scan.TargetConvIdsForDb.Contains(child),
                "BUG-09: .system_generated 内含无权读取子目录时，Scan 阶段即应保护该会话而非纳入待清");
        }
        finally
        {
            FaultHelpers.RemoveDenyRuleBestEffort(lockedDir, rule);
        }
    }

    private static void B1_03_ReadOnlyFilesAndDirs(string root)
    {
        var (engine, _, child) = SeedPair(root);
        string sys = Path.Combine(engine.BrainDir, child, ".system_generated");
        string sub = Path.Combine(sys, "ro_sub");
        Directory.CreateDirectory(sub);
        string roFile = Path.Combine(sub, "ro.log");
        File.WriteAllText(roFile, "readonly", Encoding.UTF8);
        var past = DateTime.UtcNow.AddDays(-10);
        File.SetLastWriteTimeUtc(roFile, past);
        Directory.SetLastWriteTimeUtc(sub, past);
        Directory.SetLastWriteTimeUtc(sys, past);
        Directory.SetLastWriteTimeUtc(Path.Combine(engine.BrainDir, child), past);
        File.SetAttributes(roFile, FileAttributes.ReadOnly);
        File.SetAttributes(sub, FileAttributes.ReadOnly);

        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var res = engine.Apply(engine.Scan(opts), opts);
        FaultRunner.Assert(res.ExitCode == 0 && res.Verification is { Passed: true, RemainingPaths: 0, RemainingIds: 0 },
            $"只读文件与目录应安全删除并复扫通过，ExitCode={res.ExitCode}");
    }

    private static void B1_04_RenamedOrVanishedAfterScan(string root)
    {
        var (engine, _, child) = SeedPair(root);
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var preview = engine.Scan(opts);

        string dbPath = Path.Combine(engine.ConvDir, child + ".db");
        string renamedPath = Path.Combine(engine.ConvDir, child + ".db.bak");
        File.Move(dbPath, renamedPath);

        var res = engine.Apply(preview, opts);
        FaultRunner.Assert(res.ExitCode == 2 && res.OkCount == 0 && File.Exists(renamedPath),
            $"扫描后改名应中止执行，实际 ExitCode={res.ExitCode}");
        File.Move(renamedPath, dbPath);

        // Vanish item 1 mid-Apply right after item 0 succeeds
        var preview2 = engine.Scan(opts);
        string brainDir = Path.Combine(engine.BrainDir, child);
        bool vanished = false;
        var mid = engine.Apply(preview2, opts, onLog: line =>
        {
            if (!vanished && line.StartsWith("[OK:", StringComparison.Ordinal) && Directory.Exists(brainDir))
            {
                vanished = true;
                Directory.Delete(brainDir, true);
            }
        });
        FaultRunner.Assert(vanished && mid.ExitCode != 0 && File.Exists(engine.MarkerPath)
            && FaultHelpers.ExecSql(engine.SummariesDbPath, "SELECT count(*) FROM conversation_summaries") == 2,
            "执行中途消失目标应中止后续/索引提交并保留中断记录");
    }

    private static void B1_05_LateDeliverableNonConvTargets(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string activeOwner = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] meta = FaultHelpers.BuildRootMeta(activeOwner);
        FaultHelpers.SeedModernSession(engine, activeOwner, null, 0, "", meta, old);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
            FaultHelpers.BuildHubSummaryEntry(activeOwner, FaultHelpers.WrapRawSummary(meta)));

        string activeScratch = Path.Combine(engine.BrainDir, activeOwner, "scratch");
        Directory.CreateDirectory(activeScratch);
        File.WriteAllText(Path.Combine(activeScratch, "old_scratch.txt"), "old", Encoding.UTF8);

        string crashJunk = Path.Combine(engine.CrashesDir, "00_first_crash.dmp");
        File.WriteAllText(crashJunk, "dump", Encoding.UTF8);
        File.SetLastWriteTimeUtc(crashJunk, old);

        string globalJunkDir = Path.Combine(engine.GlobalScratchDir, "work_dir");
        Directory.CreateDirectory(globalJunkDir);
        File.WriteAllText(Path.Combine(globalJunkDir, "old.tmp"), "junk", Encoding.UTF8);

        string fakeClient = Path.Combine(root, "client", "Antigravity.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(fakeClient)!);
        File.WriteAllText(fakeClient, "client", Encoding.UTF8);
        engine.InstalledClientExeOverride = fakeClient;
        engine.TestVersionReader = p => p == fakeClient ? new Version(2, 41, 1, 0)
            : p.Contains("2.42") ? new Version(2, 42, 0, 0) : new Version(2, 41, 1, 0);

        string pendingDir = Path.Combine(engine.LocalUpdater, "pending");
        Directory.CreateDirectory(pendingDir);
        string oldPkg = Path.Combine(pendingDir, "Antigravity-2.41.1.exe");
        File.WriteAllText(oldPkg, "pkg", Encoding.UTF8);
        File.SetLastWriteTimeUtc(oldPkg, old);

        var opts = new CleanupOptions
        {
            UseRecycleBin = false,
            IncludeDeletedTrees = false,
            IncludeSubagents = false,
            IncludeOrphans = true,
            IncludeCaches = false,
            IncludeVacuum = false,
            IncludeUpdater = true,
            CleanActiveScratch = true,
            CleanGlobalScratch = true,
            GraceMinutes = 0
        };
        var scan = engine.Scan(opts);
        string lateDeliverable = Path.Combine(activeScratch, "late_deliverable.md");
        string lateGlobalWork = Path.Combine(globalJunkDir, "late_script.py");
        string lateNewInstaller = Path.Combine(pendingDir, "Antigravity-2.42.0.exe");
        bool injected = false;
        var res = engine.Apply(scan, opts, onLog: line =>
        {
            if (!injected && line.StartsWith("[OK:", StringComparison.Ordinal))
            {
                injected = true;
                File.WriteAllText(lateDeliverable, "IMPORTANT_WORK", Encoding.UTF8);
                File.WriteAllText(lateGlobalWork, "print('keep')", Encoding.UTF8);
                File.WriteAllText(lateNewInstaller, "NEW_VERSION_242", Encoding.UTF8);
            }
        });
        FaultRunner.Assert(injected, "应先触发首项完成回调注入晚到文件");
        FaultRunner.Assert(File.Exists(lateDeliverable) && File.ReadAllText(lateDeliverable) == "IMPORTANT_WORK",
            "BUG-01: OptInActiveScratch 在执行期新增工作成果时，MembersUnchanged 必须拦截并保留");
        FaultRunner.Assert(File.Exists(lateGlobalWork) && File.ReadAllText(lateGlobalWork) == "print('keep')",
            "BUG-01: OptInGlobalScratch 在执行期新增工作成果时，MembersUnchanged 必须拦截并保留");
        FaultRunner.Assert(File.Exists(lateNewInstaller) && res.ExitCode != 0,
            "BUG-01: UpdaterInstallers\\pending 在执行期落入新版本安装包时，必须拦截并保留");
    }

    private static void B1_06_PathReplacedWithJunction(string root)
    {
        var (engine, _, child) = SeedPair(root);
        string outsideDir = Path.Combine(root, "outside");
        Directory.CreateDirectory(outsideDir);
        string precious = Path.Combine(outsideDir, "precious.txt");
        File.WriteAllText(precious, "SENTINEL", Encoding.UTF8);

        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var preview = engine.Scan(opts);

        string brainDir = Path.Combine(engine.BrainDir, child);
        Directory.Delete(brainDir, true);
        if (!FaultHelpers.TryCreateJunction(brainDir, outsideDir))
            throw new SkipFaultTestException("当前环境不允许创建 NTFS 联接点");

        var res = engine.Apply(preview, opts);
        FaultRunner.Assert(res.ExitCode == 2 && File.ReadAllText(precious) == "SENTINEL",
            $"扫描后目录被替换为联接点应中止并保护外部目标，ExitCode={res.ExitCode}");
    }

    private static void B1_07_HardLinkAttributes(string root)
    {
        var (engine, _, child) = SeedPair(root);
        string outsideDir = Path.Combine(root, "outside");
        Directory.CreateDirectory(outsideDir);
        string precious = Path.Combine(outsideDir, "precious_ro.txt");
        File.WriteAllText(precious, "HARDLINK_TARGET", Encoding.UTF8);
        File.SetAttributes(precious, FileAttributes.ReadOnly);

        string linked = Path.Combine(engine.BrainDir, child, ".system_generated", "linked.dat");
        if (!FaultHelpers.TryCreateHardLink(linked, precious))
            throw new SkipFaultTestException("当前文件系统/权限不允许创建 NTFS 硬链接");
        File.SetLastWriteTimeUtc(linked, DateTime.UtcNow.AddDays(-10));

        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var scan = engine.Scan(opts);
        _ = engine.Apply(scan, opts);
        var attrs = File.GetAttributes(precious);
        FaultRunner.Assert(attrs.HasFlag(FileAttributes.ReadOnly),
            "BUG-04a: 清理含 NTFS 硬链接目录时不得清除外部目标原文件的 ReadOnly 属性（应将硬链接视为 Unsafe 阻断）");
    }

    private static void B1_08_NestedReparsePoint(string root)
    {
        var (engine, _, child) = SeedPair(root);
        string outsideDir = Path.Combine(root, "outside");
        Directory.CreateDirectory(outsideDir);
        string precious = Path.Combine(outsideDir, "secret.txt");
        File.WriteAllText(precious, "KEEP", Encoding.UTF8);

        string sub = Path.Combine(engine.BrainDir, child, ".system_generated", "nested");
        Directory.CreateDirectory(sub);
        string junc = Path.Combine(sub, "escape");
        if (!FaultHelpers.TryCreateJunction(junc, outsideDir))
            throw new SkipFaultTestException("当前环境不允许创建 NTFS 联接点");

        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var scan = engine.Scan(opts);
        var res = engine.Apply(scan, opts);
        FaultRunner.Assert(!res.Lines.Any(l => l.Contains(child)) && File.ReadAllText(precious) == "KEEP",
            "外部联接点目标必须完好");
        FaultRunner.Assert(!scan.TargetConvIdsForDb.Contains(child),
            "BUG-09: .system_generated 内部嵌套联接点应在 Scan 阶段即标记保护");
    }

    private static void B1_09_LongPathRecycleVsPermanent(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);

        // (a) Direct target >= 255 chars
        string deepDir = Path.Combine(engine.GlobalScratchDir, new string('a', 90), new string('b', 90), new string('c', 60));
        Directory.CreateDirectory(@"\\?\" + deepDir);
        string deepFile = Path.Combine(deepDir, "long.dat");
        File.WriteAllText(@"\\?\" + deepFile, "long", Encoding.UTF8);
        FaultRunner.Assert(deepFile.Length >= 255, "测试前置路径应 >= 255");

        bool recycleInvoked = false;
        var directBatch = engine.Deleter.RecycleBatch([deepFile], SafeDeleter.ContainsReparsePoint, _ =>
        {
            recycleInvoked = true;
            return (0, false);
        });
        FaultRunner.Assert(!recycleInvoked && !directBatch[0].Ok,
            "顶层路径 >= 255 时 RecycleBatch 应拒绝且不调用外壳回收");

        // (b) Short parent directory (< 255) containing a nested >= 260 char child
        string shortContainer = Path.Combine(engine.GlobalScratchDir, "short_dir");
        string longLeafDir = Path.Combine(shortContainer, new string('d', 80), new string('e', 80), new string('f', 80));
        Directory.CreateDirectory(@"\\?\" + longLeafDir);
        string nestedLongFile = Path.Combine(longLeafDir, "deep_child.dat");
        File.WriteAllText(@"\\?\" + nestedLongFile, "deep", Encoding.UTF8);
        FaultRunner.Assert(shortContainer.Length < 255 && nestedLongFile.Length >= 260,
            "容器目录应 < 255 且内部子文件路径应 >= 260");

        bool shellCalledForNestedLong = false;
        var nestedBatch = engine.Deleter.RecycleBatch([shortContainer], SafeDeleter.ContainsReparsePoint, _ =>
        {
            shellCalledForNestedLong = true;
            return (0, false);
        });
        FaultRunner.Assert(!shellCalledForNestedLong && !nestedBatch[0].Ok,
            "BUG-04b: 目录虽 < 255 但内部嵌套子路径 >= 260 时，ValidateRecycleTarget 应在调用 SHFileOperationW 前阻断");

        // Permanent delete (UseRecycleBin = false) should handle >= 260 paths cleanly via \\?\
        var permRes = engine.Deleter.DeletePath(shortContainer, useRecycleBin: false);
        FaultRunner.Assert(permRes.Ok && !Directory.Exists(@"\\?\" + shortContainer),
            $"永久删除应通过扩展路径安全移除超长嵌套树: {permRes.Message}");
    }

    private static void B1_10_SpecialCharacters(string root)
    {
        string specialRoot = Path.Combine(root, "测试 目录 #1 %20 & (副本)'");
        var (engine, _, child) = SeedPair(specialRoot);
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var res = engine.Apply(engine.Scan(opts), opts);
        FaultRunner.Assert(res.ExitCode == 0 && res.Verification is { Passed: true, RemainingPaths: 0, RemainingIds: 0 },
            $"含中文/空格/#/&/%/括号路径应完整清理并复扫通过: ExitCode={res.ExitCode}");
        FaultRunner.Assert(!File.Exists(Path.Combine(engine.ConvDir, child + ".db")), "目标文件应已删除");
    }

    private static void B1_11_BackupAndLogFailures(string root)
    {
        var (engine, _, child) = SeedPair(root);
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var scan = engine.Scan(opts);

        // (a) Backup root blocked by a file
        string backups = Path.Combine(engine.SelfDir, "backups");
        File.WriteAllText(backups, "not-a-dir", Encoding.UTF8);
        var noBackup = engine.Apply(scan, opts);
        FaultRunner.Assert(noBackup.ExitCode == 3 && File.Exists(Path.Combine(engine.ConvDir, child + ".db")),
            $"备份失败应返回 ExitCode=3 并保留全部文件，实际 {noBackup.ExitCode}");
        File.Delete(backups);

        // (b) Logs dir blocked by a file during pre-check abort
        string logs = Path.Combine(engine.SelfDir, "logs");
        if (Directory.Exists(logs)) Directory.Delete(logs, true);
        File.WriteAllText(logs, "not-a-dir", Encoding.UTF8);
        File.Delete(Path.Combine(engine.ConvDir, child + ".db")); // force pre-check mismatch (target vanished)
        ApplyResult? aborted = null;
        Exception? applyEx = null;
        try { aborted = engine.Apply(scan, opts); }
        catch (Exception ex) { applyEx = ex; }
        FaultRunner.Assert(applyEx == null && aborted?.ExitCode == 2,
            $"BUG-10b: logs 目录不可写时中止清理不应抛出未捕获异常 (ex={applyEx?.GetType().Name}: {applyEx?.Message}, ExitCode={aborted?.ExitCode})");
    }

    private static void B1_12_FenceAndBoundaryChecks(string root)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);

        // (a) SidecarDir MUST be protected by SafeDeleter
        string sidecarTarget = Path.Combine(engine.SidecarDir, "antigravity-pulse", "metrics.json");
        bool sidecarBlocked = false;
        try
        {
            engine.Deleter.ValidateTarget(sidecarTarget);
        }
        catch (InvalidOperationException)
        {
            sidecarBlocked = true;
        }
        FaultRunner.Assert(sidecarBlocked,
            "BUG-10c: SafeDeleter 应阻断 sidecar_data 路径，不能列入可删除 descendantRoots");

        // (b) CheckAncestors on relative single-segment path must not throw ArgumentException
        bool relativeCheckOk = true;
        try
        {
            SafeDeleter.CheckAncestors("single_segment_rel");
        }
        catch (ArgumentException)
        {
            relativeCheckOk = false;
        }
        FaultRunner.Assert(relativeCheckOk,
            "BUG-10d: CheckAncestors 处理相对路径空目录段时不应抛出 ArgumentException");

        // (c) AppDataGemini with epoch-zero / corrupted pre-2000 timestamp must not be treated as 9999 days old
        string legacyFile = Path.Combine(engine.AppDataGemini, "old.json");
        File.WriteAllText(legacyFile, "{}", Encoding.UTF8);
        File.SetLastWriteTimeUtc(legacyFile, new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Directory.SetLastWriteTimeUtc(engine.AppDataGemini, new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var legacyScan = engine.Scan(new CleanupOptions
        {
            IncludeLegacy = true,
            IncludeDeletedTrees = false,
            IncludeSubagents = false,
            IncludeOrphans = false,
            IncludeUpdater = false,
            IncludeCaches = false,
            IncludeVacuum = false,
            LegacyDays = 5
        });
        FaultRunner.Assert(!legacyScan.Actions.Any(a => a.Category == CleanupCategory.LegacyGeminiAppData),
            "BUG-10a: 旧版目录出现未知零时间戳 (DateTime.MinValue) 时不得视为 9999 天超期清理");
    }

    private static void B1_13_KeepIdsFailures(string root)
    {
        var (engine, _, child) = SeedPair(root);
        File.WriteAllText(engine.KeepFilePath, child + Environment.NewLine, Encoding.UTF8);

        using (var lockKeep = new FileStream(engine.KeepFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            bool threw = false;
            try { _ = engine.GetKeepPrefixes(); }
            catch (IOException) { threw = true; }
            FaultRunner.Assert(threw, "keep_ids.txt 被独占锁定时 GetKeepPrefixes 必须抛出 IOException");

            bool scanThrew = false;
            try { _ = engine.Scan(new CleanupOptions()); }
            catch (IOException) { scanThrew = true; }
            FaultRunner.Assert(scanThrew, "keep_ids.txt 不可读时 Scan 必须阻断而非清空名单");
        }

        File.SetAttributes(engine.KeepFilePath, FileAttributes.ReadOnly);
        string anotherId = FaultHelpers.NewId();
        FaultRunner.Assert(!engine.AddToKeepList(anotherId, "test")
            && File.ReadAllText(engine.KeepFilePath).Contains(child),
            "keep_ids.txt 只读时 AddToKeepList 应返回 false 且不破坏原白名单");
    }

    private static void B1_14_LockedPbtxtDuringScan(string root)
    {
        var (engine, _, child) = SeedPair(root);
        string pbtxt = Path.Combine(engine.AnnotDir, child + ".pbtxt");
        File.WriteAllText(pbtxt, "title: \"locked\"\n", Encoding.UTF8);
        File.SetLastWriteTimeUtc(pbtxt, DateTime.UtcNow.AddDays(-10));

        using var lockAnnot = new FileStream(pbtxt, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        ScanResult? scan = null;
        Exception? scanEx = null;
        try
        {
            scan = engine.Scan(new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 });
        }
        catch (Exception ex)
        {
            scanEx = ex;
        }
        FaultRunner.Assert(scanEx == null && scan != null && !scan.TargetConvIdsForDb.Contains(child),
            $"BUG-08: annotations/<id>.pbtxt 被独占锁定时 Scan 不得崩溃且必须保守保留该会话 (ex={scanEx?.Message})");
    }
}
