using System.IO;
using System.Text;

namespace AntigravityCleaner.FaultSuite;

internal static class ConcurrencyFaultTests
{
    public static void RunAll(FaultRunner runner, string root)
    {
        runner.RunCase(root, "B3_01_DualInstanceApplyMutex_BlocksConcurrentApply", B3_01_DualApplyMutex);
        runner.RunCase(root, "B3_02_ManualVsAuto_MutexAndNoScopeExpansion", B3_02_ManualVsAuto);
        runner.RunCase(root, "B3_03_MissingRootReappearsBeforeApply_Aborts", B3_03_RootReappearsBeforeApply);
        runner.RunCase(root, "B3_04_ClientStartsDuringFilePhase_BothModesAbort", B3_04_ClientStartsMidFilePhase);
        runner.RunCase(root, "B3_05_RootBecomesActiveMidApply_PreservesIndex", B3_05_RootBecomesActiveMidApply);
        runner.RunCase(root, "B3_06_NewChildInfiltratesBranchMidApply_PreservesIndex", B3_06_NewChildInfiltratesBranch);
        runner.RunCase(root, "B3_07_WhitelistMutatesMidExecution_And_LockedKeepFile", B3_07_WhitelistMutatesMidExecution);
        runner.RunCase(root, "B3_08_LateDeliverableAndLateSidecar_MidExecution", B3_08_LateDeliverableAndSidecar);
        runner.RunCase(root, "B3_09_CrashAtAllFiveStages_RefusesResume", B3_09_CrashAllStages);
        runner.RunCase(root, "B3_10_CorruptMarker_And_StalePreviewReplay", B3_10_CorruptMarkerAndStalePreview);
        runner.RunCase(root, "B3_11_SchedulerStateCorrupt_And_ScanExceptionHandling", B3_11_SchedulerStateAndException);
    }

    private static (CleanerEngine Engine, string Owner, string[] Children) SeedMany(string root, int count)
    {
        var engine = FaultHelpers.CreateIsolatedEngine(root);
        FaultHelpers.CreateModernSummariesSchema(engine.SummariesDbPath);
        string owner = FaultHelpers.NewId();
        var old = DateTime.UtcNow.AddDays(-10);
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, old);

        var hubBytes = new List<byte>();
        hubBytes.AddRange(FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)));
        var children = new string[count];
        for (int i = 0; i < count; i++)
        {
            string cid = FaultHelpers.NewId();
            children[i] = cid;
            byte[] cMeta = FaultHelpers.BuildChildMeta(owner, owner);
            FaultHelpers.SeedModernSession(engine, cid, owner, 1, $"worker-{i}", cMeta, old);
            hubBytes.AddRange(FaultHelpers.BuildHubSummaryEntry(cid, FaultHelpers.WrapRawSummary(cMeta)));
        }
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"), [.. hubBytes]);
        Array.Sort(children, StringComparer.OrdinalIgnoreCase);
        return (engine, owner, children);
    }

    private static void B3_01_DualApplyMutex(string root)
    {
        var (engine, _, children) = SeedMany(root, 1);
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var preview = engine.Scan(opts);

        using var acquired = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        Exception? threadEx = null;
        var holder = new Thread(() =>
        {
            try
            {
                using var mutex = new Mutex(false, @"Local\AntigravityCleaner-Apply");
                bool ok = false;
                try { ok = mutex.WaitOne(2000); }
                catch (AbandonedMutexException) { ok = true; }
                if (!ok) throw new InvalidOperationException("测试线程未能获取 Apply 互斥锁");
                acquired.Set();
                release.Wait(10000);
                mutex.ReleaseMutex();
            }
            catch (Exception ex) { threadEx = ex; acquired.Set(); }
        });
        holder.Start();
        FaultRunner.Assert(acquired.Wait(5000) && threadEx == null, "互斥锁持有线程启动失败");
        try
        {
            var res = engine.Apply(preview, opts);
            FaultRunner.Assert(res.ExitCode == 2 && File.Exists(Path.Combine(engine.ConvDir, children[0] + ".db")),
                $"双实例并发 Apply 必须返回 ExitCode=2 阻塞，实际 {res.ExitCode}");
        }
        finally
        {
            release.Set();
            holder.Join(5000);
        }
    }

    private static void B3_02_ManualVsAuto(string root)
    {
        var (engine, owner, children) = SeedMany(root, 1);
        // Remove owner -> missing root
        FaultHelpers.ExecSql(engine.SummariesDbPath,
            $"DELETE FROM conversation_summaries WHERE conversation_id='{owner}'; DELETE FROM conversations_fts WHERE conversation_id='{owner}'; DELETE FROM conversation_parents WHERE conversation_id='{owner}';");
        File.Delete(Path.Combine(engine.ConvDir, owner + ".db"));
        Directory.Delete(Path.Combine(engine.BrainDir, owner), true);
        byte[] cMeta = FaultHelpers.BuildChildMeta(owner, owner);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
            FaultHelpers.BuildHubSummaryEntry(children[0], FaultHelpers.WrapRawSummary(cMeta)));

        // AutoMode must NEVER inherit manual ConfirmedDeletedRoots
        var autoOpts = new CleanupOptions { AutoMode = true, IdleDays = 14, UseRecycleBin = false, GraceMinutes = 0 };
        autoOpts.ConfirmedDeletedRoots.Add(owner);
        var autoScan = engine.Scan(autoOpts);
        FaultRunner.Assert(autoScan.TargetConvIdsForDb.Count == 0,
            "AutoMode 绝对不得继承手动删除确认");

        // RunAutoMode respects Apply mutex contention
        SchedulerHelper.SaveState(engine.SelfDir, new SchedulerState { LastFullCleanTs = 100 });
        using var acquired = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            using var mutex = new Mutex(false, @"Local\AntigravityCleaner-Apply");
            try { _ = mutex.WaitOne(2000); } catch (AbandonedMutexException) { }
            acquired.Set();
            release.Wait(10000);
            try { mutex.ReleaseMutex(); } catch { }
        });
        holder.Start();
        acquired.Wait(5000);
        try
        {
            int rc = SchedulerHelper.RunAutoMode(
                new CleanupOptions { AutoMode = true, UseRecycleBin = false, Notify = false, GraceMinutes = 0 },
                engine, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), (_, _) => { });
            FaultRunner.Assert(rc == 2, $"互斥锁被手动实例占用时，计划任务必须阻塞返回 2，实际 {rc}");
        }
        finally
        {
            release.Set();
            holder.Join(5000);
        }
    }

    private static void B3_03_RootReappearsBeforeApply(string root)
    {
        var (engine, owner, children) = SeedMany(root, 1);
        // Make owner missing
        FaultHelpers.ExecSql(engine.SummariesDbPath,
            $"DELETE FROM conversation_summaries WHERE conversation_id='{owner}'; DELETE FROM conversations_fts WHERE conversation_id='{owner}';");
        File.Delete(Path.Combine(engine.ConvDir, owner + ".db"));
        Directory.Delete(Path.Combine(engine.BrainDir, owner), true);
        byte[] cMeta = FaultHelpers.BuildChildMeta(owner, owner);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
            FaultHelpers.BuildHubSummaryEntry(children[0], FaultHelpers.WrapRawSummary(cMeta)));

        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        opts.ConfirmedDeletedRoots.Add(owner);
        var preview = engine.Scan(opts);
        FaultRunner.Assert(preview.TargetConvIdsForDb.SetEquals(children), "预览应包含已确认缺失主对话的子会话");

        // Root reappears before Apply!
        byte[] oMeta = FaultHelpers.BuildRootMeta(owner);
        FaultHelpers.SeedModernSession(engine, owner, null, 0, "", oMeta, DateTime.UtcNow);
        File.WriteAllBytes(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb"),
        [
            .. FaultHelpers.BuildHubSummaryEntry(owner, FaultHelpers.WrapRawSummary(oMeta)),
            .. FaultHelpers.BuildHubSummaryEntry(children[0], FaultHelpers.WrapRawSummary(cMeta))
        ]);

        var res = engine.Apply(preview, opts);
        FaultRunner.Assert(res.ExitCode == 2 && File.Exists(Path.Combine(engine.ConvDir, children[0] + ".db")),
            $"扫描后主对话重现必须中止 Apply，实际 ExitCode={res.ExitCode}");
    }

    private static void B3_04_ClientStartsMidFilePhase(string root)
    {
        // (a) Permanent delete mid-file phase
        var (e1, _, c1) = SeedMany(Path.Combine(root, "perm"), 3);
        var opts1 = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var p1 = e1.Scan(opts1);
        bool clientStarted1 = false;
        e1.TestClientStarted = () => clientStarted1;
        var res1 = e1.Apply(p1, opts1, onLog: line =>
        {
            if (line.StartsWith("[OK:", StringComparison.Ordinal)) clientStarted1 = true;
        });
        e1.TestClientStarted = null;
        FaultRunner.Assert(res1.ExitCode == 1 && res1.SkippedCount > 0
            && FaultHelpers.ExecSql(e1.SummariesDbPath, "SELECT count(*) FROM conversation_summaries") == 4
            && File.Exists(e1.MarkerPath),
            $"永久删除中途客户端启动应中止剩余删除、保留索引与中断锁 (Exit={res1.ExitCode}, Skipped={res1.SkippedCount})");

        // (b) Recycle batch check without touching real Recycle Bin: verify RecycleBatch + Apply stop logic via 9 items
        var (e2, _, c2) = SeedMany(Path.Combine(root, "rb"), 5); // 5*2 = 10 file actions -> 2 batches of 8 + 2
        var opts2 = new CleanupOptions { UseRecycleBin = true, GraceMinutes = 0 };
        var p2 = e2.Scan(opts2);
        bool clientStarted2 = false;
        e2.TestClientStarted = () => clientStarted2;
        var res2 = e2.Apply(p2, opts2, onProgress: (_, _, label) =>
        {
            // Trigger client started right at the start of batch 1 BEFORE DeletePathsRecycleBinBatch runs (zero real Recycle Bin writes!)
            if (label.StartsWith("正在批量移入回收站", StringComparison.Ordinal))
                clientStarted2 = true;
        });
        e2.TestClientStarted = null;
        FaultRunner.Assert(res2.ExitCode == 1 && res2.OkCount == 0 && res2.SkippedCount >= 10
            && c2.All(id => File.Exists(Path.Combine(e2.ConvDir, id + ".db")))
            && FaultHelpers.ExecSql(e2.SummariesDbPath, "SELECT count(*) FROM conversation_summaries") == 6,
            $"批量回收前客户端启动应阻止首批次并保留全部文件与索引 (Exit={res2.ExitCode}, Ok={res2.OkCount})");
    }

    private static void B3_05_RootBecomesActiveMidApply(string root)
    {
        var (engine, owner, children) = SeedMany(root, 1);
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var preview = engine.Scan(opts);

        var res = engine.Apply(preview, opts, onProgress: (_, _, label) =>
        {
            if (label.StartsWith("正在清理 SQLite", StringComparison.Ordinal))
                FaultHelpers.ExecSql(engine.SummariesDbPath, $"UPDATE conversation_summaries SET status='CASCADE_RUN_STATUS_RUNNING', not_fully_idle=1 WHERE conversation_id='{owner}';");
        });
        FaultRunner.Assert(res.ExitCode == 1 && FaultHelpers.ExecSql(engine.SummariesDbPath, "SELECT count(*) FROM conversation_summaries") == 2
            && File.Exists(engine.MarkerPath),
            $"执行中主对话重入运行态必须中止 SQLite 提交并保留中断锁，ExitCode={res.ExitCode}");
    }

    private static void B3_06_NewChildInfiltratesBranch(string root)
    {
        var (engine, owner, children) = SeedMany(root, 1);
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var preview = engine.Scan(opts);

        string newChild = FaultHelpers.NewId();
        var res = engine.Apply(preview, opts, onProgress: (_, _, label) =>
        {
            if (label.StartsWith("正在清理 SQLite", StringComparison.Ordinal))
            {
                byte[] ncMeta = FaultHelpers.BuildChildMeta(children[0], owner);
                FaultHelpers.SeedModernSession(engine, newChild, children[0], 2, "late-sub", ncMeta, DateTime.UtcNow);
            }
        });
        FaultRunner.Assert(res.ExitCode == 1
            && FaultHelpers.ExecSql(engine.SummariesDbPath, "SELECT count(*) FROM conversation_summaries") == 3
            && File.Exists(engine.MarkerPath),
            $"分支突入新子会话时必须保留索引并锁定，ExitCode={res.ExitCode}");
    }

    private static void B3_07_WhitelistMutatesMidExecution(string root)
    {
        var (engine, _, children) = SeedMany(root, 2);
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var preview = engine.Scan(opts);

        // Mutate keep_ids.txt after item 0 completes
        bool added = false;
        var res = engine.Apply(preview, opts, onLog: line =>
        {
            if (!added && line.StartsWith("[OK:", StringComparison.Ordinal))
            {
                added = true;
                engine.AddToKeepList(children[1], "mid-exec");
            }
        });
        FaultRunner.Assert(added && res.ExitCode == 1 && File.Exists(Path.Combine(engine.ConvDir, children[1] + ".db"))
            && FaultHelpers.ExecSql(engine.SummariesDbPath, "SELECT count(*) FROM conversation_summaries") == 3,
            "执行中白名单新增第 2 个会话时必须立刻停止并保留该会话及索引");

        engine.InspectInterruption(true);
        // Exclusive lock on keep_ids.txt during Apply backup-recheck phase must return ExitCode=2 cleanly, not crash
        var preview2 = engine.Scan(opts);
        using (var lockKeep = new FileStream(engine.KeepFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            ApplyResult? lockedRes = null;
            Exception? applyEx = null;
            try { lockedRes = engine.Apply(preview2, opts); }
            catch (Exception ex) { applyEx = ex; }
            FaultRunner.Assert(applyEx == null && lockedRes?.ExitCode == 2,
                $"keep_ids.txt 在执行期被锁定时 Apply 应安全返回 ExitCode=2 而非抛出未捕获异常 (ex={applyEx?.Message}, Exit={lockedRes?.ExitCode})");
        }
    }

    private static void B3_08_LateDeliverableAndSidecar(string root)
    {
        // (a) Late deliverable in brain/<id>
        var (e1, _, c1) = SeedMany(Path.Combine(root, "brain-deliverable"), 1);
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        string deliverable = Path.Combine(e1.BrainDir, c1[0], "deliverable.md");
        var r1 = e1.Apply(e1.Scan(opts), opts, onLog: line =>
        {
            if (line.StartsWith("[OK:", StringComparison.Ordinal) && !File.Exists(deliverable))
                File.WriteAllText(deliverable, "KEEP", Encoding.UTF8);
        });
        FaultRunner.Assert(r1.ExitCode == 1 && File.ReadAllText(deliverable) == "KEEP" && File.Exists(e1.MarkerPath),
            "执行中脑区新增工作成果应被保留并锁定索引");

        // (b) BUG-01: Late pinned annotation / worktree / non-empty WAL for item 2 created AFTER backup
        var (e2, _, c2) = SeedMany(Path.Combine(root, "late-sidecar"), 2);
        string lateTarget = c2[1];
        string latePinnedAnnot = Path.Combine(e2.AnnotDir, lateTarget + ".pbtxt");
        string lateWorktree = Path.Combine(e2.WorktreesDir, lateTarget, "work.cs");
        string lateWal = Path.Combine(e2.ConvDir, lateTarget + ".db-wal");
        bool injected = false;
        var r2 = e2.Apply(e2.Scan(opts), opts, onLog: line =>
        {
            if (!injected && line.StartsWith("[OK:", StringComparison.Ordinal))
            {
                injected = true;
                File.WriteAllText(latePinnedAnnot, "pinned: true\n", Encoding.UTF8);
                Directory.CreateDirectory(Path.GetDirectoryName(lateWorktree)!);
                File.WriteAllText(lateWorktree, "// important", Encoding.UTF8);
                File.WriteAllBytes(lateWal, [1, 2, 3, 4]);
            }
        });
        FaultRunner.Assert(injected, "应触发首项完成后注入新附属文件");
        FaultRunner.Assert(File.Exists(Path.Combine(e2.ConvDir, lateTarget + ".db")) && Directory.Exists(Path.Combine(e2.BrainDir, lateTarget)),
            "BUG-01: 执行期为后续会话新增 pinned 标注 / worktree / 非空 WAL 时，MembersUnchanged 必须检测全套附属路径并立即停止删除该会话");
    }

    private static void B3_09_CrashAllStages(string root)
    {
        string[] stages =
        [
            "before-first-file",
            "mid-file-phase",
            "before-sql",
            "after-sql-before-hub",
            "after-hub-before-marker"
        ];
        foreach (string stage in stages)
        {
            string stageRoot = Path.Combine(root, stage);
            Directory.CreateDirectory(stageRoot);
            using var proc = FaultHelpers.StartSelfChild("--crash-child", stage, stageRoot);
            if (!proc.WaitForExit(60000))
            {
                try { proc.Kill(); } catch { }
                throw new TimeoutException($"强退子进程超时 ({stage})");
            }
            FaultRunner.Assert(proc.ExitCode == 73, $"子进程阶段 {stage} 预期退出码 73，实际 {proc.ExitCode}");

            var engine = FaultHelpers.CreateIsolatedEngine(stageRoot);
            var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
            var scan = engine.Scan(opts);
            FaultRunner.Assert(scan.Interrupted, $"阶段 {stage} 强退后 Interrupted 必须为 true");
            FaultRunner.Assert(engine.Apply(scan, opts).ExitCode == 2,
                $"阶段 {stage} 重启后 Apply 必须拒绝续删并返回 ExitCode=2");

            int dbFilesBeforeAck = Directory.GetFiles(engine.ConvDir, "*.db").Length;
            long sqlRowsBeforeAck = FaultHelpers.ExecSql(engine.SummariesDbPath, "SELECT count(*) FROM conversation_summaries");
            string summary = engine.InspectInterruption(acknowledge: false);
            FaultRunner.Assert(summary.Contains("上次清理中断") && File.Exists(engine.MarkerPath),
                $"阶段 {stage} 只读核对不得清除中断锁");

            string ackSummary = engine.InspectInterruption(acknowledge: true);
            FaultRunner.Assert(ackSummary.Contains("已归档中断记录") && !File.Exists(engine.MarkerPath)
                && Directory.GetFiles(engine.ConvDir, "*.db").Length == dbFilesBeforeAck
                && FaultHelpers.ExecSql(engine.SummariesDbPath, "SELECT count(*) FROM conversation_summaries") == sqlRowsBeforeAck,
                $"阶段 {stage} 解锁只能归档标记，绝不能继续删除文件或索引");

            // Check stage-specific state expectations
            switch (stage)
            {
                case "before-first-file":
                    FaultRunner.Assert(dbFilesBeforeAck == 4 && sqlRowsBeforeAck == 4, "文件前强退应保留全部 4 库与 4 行");
                    break;
                case "mid-file-phase":
                    FaultRunner.Assert(dbFilesBeforeAck == 3 && sqlRowsBeforeAck == 4, "文件中途强退应保留剩余文件与全部 4 行");
                    break;
                case "before-sql":
                    FaultRunner.Assert(dbFilesBeforeAck == 1 && sqlRowsBeforeAck == 4, "SQL 前强退应保留全部 4 行索引");
                    break;
                case "after-sql-before-hub":
                    FaultRunner.Assert(dbFilesBeforeAck == 1 && sqlRowsBeforeAck == 1 && HubIndex.Read(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb")).Summaries.Count == 4,
                        "SQL 后 Hub 前强退应保留未更新的 Hub 辅助索引");
                    break;
                case "after-hub-before-marker":
                    FaultRunner.Assert(dbFilesBeforeAck == 1 && sqlRowsBeforeAck == 1
                        && HubIndex.Read(Path.Combine(engine.AgyDir, "agyhub_summaries_proto.pb")).Summaries.Count == 1,
                        "Hub 后标记删除前强退在解锁后应处于一致的 1 条状态");
                    break;
            }
        }
    }

    public static int RunCrashChild(string stage, string root)
    {
        var (engine, _, _) = SeedMany(root, 3);

        if (stage == "before-first-file")
        {
            var opts = new CleanupOptions { UseRecycleBin = true, GraceMinutes = 0 };
            engine.Apply(engine.Scan(opts), opts, onProgress: (_, _, label) =>
            {
                if (label.StartsWith("正在批量移入回收站", StringComparison.Ordinal))
                    Environment.Exit(73);
            });
            return 1;
        }

        var permOpts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        if (stage == "after-sql-before-hub")
            engine.TestAfterSummaryCommit = () => Environment.Exit(73);

        engine.Apply(engine.Scan(permOpts), permOpts,
            onLog: line =>
            {
                if (stage == "mid-file-phase" && line.StartsWith("[OK:", StringComparison.Ordinal))
                    Environment.Exit(73);
            },
            onProgress: (_, _, label) =>
            {
                if (stage == "before-sql" && label.StartsWith("正在清理 SQLite", StringComparison.Ordinal))
                    Environment.Exit(73);
                if (stage == "after-hub-before-marker"
                    && label.StartsWith("正在复扫并核对", StringComparison.Ordinal))
                    Environment.Exit(73);
            });
        return 1;
    }

    private static void B3_10_CorruptMarkerAndStalePreview(string root)
    {
        var (engine, _, children) = SeedMany(root, 1);
        var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 0 };
        var stalePreview = engine.Scan(opts);

        // Corrupt interruption marker
        Directory.CreateDirectory(Path.GetDirectoryName(engine.MarkerPath)!);
        File.WriteAllText(engine.MarkerPath, "{corrupt-marker", Encoding.UTF8);
        var scan = engine.Scan(opts);
        FaultRunner.Assert(scan.Interrupted && engine.Apply(scan, opts).ExitCode == 2,
            "损坏的中断记录仍必须阻止清理");

        bool inspectThrew = false;
        try { _ = engine.InspectInterruption(true); }
        catch { inspectThrew = true; }
        FaultRunner.Assert(inspectThrew && File.Exists(engine.MarkerPath),
            "损坏中断记录不得被自动解除");

        File.Delete(engine.MarkerPath);
        // Replay stale preview after disk mtime changed
        File.SetLastWriteTimeUtc(Path.Combine(engine.ConvDir, children[0] + ".db"), DateTime.UtcNow);
        FaultRunner.Assert(engine.Apply(stalePreview, opts).ExitCode == 2,
            "磁盘已变化时重放旧预览必须中止");
    }

    private static void B3_11_SchedulerStateAndException(string root)
    {
        var (engine, _, children) = SeedMany(root, 1);
        double t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        SchedulerHelper.SaveState(engine.SelfDir, new SchedulerState { LastFullCleanTs = t0 - 10 * 86400 });

        // (a) Corrupt state.json mid-RunAutoMode (during Apply): must NOT overwrite corrupted state.json with zeroed state!
        string statePath = Path.Combine(engine.SelfDir, "state.json");
        var autoOpts = new CleanupOptions { AutoMode = true, UseRecycleBin = false, Notify = true, NotifyErrorsOnly = true, GraceMinutes = 0 };
        int clientChecks = 0;
        engine.TestClientStarted = () =>
        {
            if (Interlocked.Increment(ref clientChecks) == 2)
                File.WriteAllText(statePath, "{corrupt-mid-apply", Encoding.UTF8);
            return false;
        };
        _ = SchedulerHelper.RunAutoMode(autoOpts, engine, t0, (_, _) => { });
        engine.TestClientStarted = null;
        FaultRunner.Assert(File.ReadAllText(statePath) == "{corrupt-mid-apply",
            "BUG-07: Apply 后若 state.json 已损坏，RunAutoMode 不得调用 LoadState 并用全零状态覆盖损坏的 state.json");

        // (b) keep_ids.txt unreadable during RunAutoMode Scan must catch and return rc=2
        var (e2, _, c2) = SeedMany(Path.Combine(root, "locked-keep"), 1);
        SchedulerHelper.SaveState(e2.SelfDir, new SchedulerState { LastFullCleanTs = t0 - 10 * 86400 });
        File.WriteAllText(e2.KeepFilePath, c2[0] + "\n", Encoding.UTF8);
        using (var lockKeep = new FileStream(e2.KeepFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            int rc = 0;
            bool crashed = false;
            try { rc = SchedulerHelper.RunAutoMode(autoOpts, e2, t0, (_, _) => { }); }
            catch { crashed = true; }
            FaultRunner.Assert(!crashed && rc == 2,
                $"BUG-07: keep_ids.txt 不可读导致 Scan 抛异常时，RunAutoMode 应捕获并返回 2 而非未处理崩溃 (crashed={crashed}, rc={rc})");
        }

        // (c) ReadState rejects negative LastErrorAlertTs
        File.WriteAllText(statePath, "{\"LastFullCleanTs\": 100, \"LastObserveTs\": 100, \"LastPartialCleanTs\": 0, \"LastErrorAlertTs\": -999}", Encoding.UTF8);
        FaultRunner.Assert(SchedulerHelper.LoadState(engine.SelfDir).StateUnreadable,
            "BUG-07: state.json 含负数 LastErrorAlertTs 应被视为损坏状态");
    }
}
