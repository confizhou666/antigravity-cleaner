using System.IO;
using System.Reflection;
using System.Text;

namespace AntigravityCleaner;

internal static class D2SchedulerTests
{
    public static void Run(string workRoot, WinIntegrationProgram.TestReport report, bool realRecycleBin)
    {
        TestD2_01_AutoModeScopeAndCliGuards(workRoot, report);
        TestD2_02_ParseTaskArgumentsAndDefaults(report);
        TestD2_03_PointsToCurrentExe(report);
        TestD2_04_IntervalAndFullCleanAndPermanentNotify(workRoot, report);
        TestD2_05_SkipWindowObserveAndSameDaySkip(workRoot, report);
        TestD2_06_ClientRunningDeferredPartial(workRoot, report);
        TestD2_07_ErrorRateLimitAndNotifyPolicies(workRoot, report);
        TestD2_08_StateCorruptionAndDbFailureGuards(workRoot, report);
        TestD2_09_GuiUncheckedDecouplingAndIdleDays14(workRoot, report);
        TestDualProfile(workRoot, report, realRecycleBin);
    }

    private static void TestDualProfile(string workRoot, WinIntegrationProgram.TestReport report, bool realRecycleBin)
    {
        var old = DateTime.UtcNow.AddDays(-10);
        double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (string scenario in new[] { "offline", "running", "locked", "failure" })
        {
            string dir = Path.Combine(workRoot, "d2-dual-" + scenario);
            var desktop = WinIntegrationProgram.CreateIsolatedEngine(dir);
            var cli = WinIntegrationProgram.CreateIsolatedEngine(dir, ClientProfile.AgyCli);
            bool real = realRecycleBin && scenario == "offline";
            string[] Seed(CleanerEngine engine)
            {
                WinIntegrationProgram.InitSummaryTables(engine.SummariesDbPath);
                string root = Guid.NewGuid().ToString(), child = Guid.NewGuid().ToString();
                string gone = Guid.NewGuid().ToString(), orphan = Guid.NewGuid().ToString();
                WinIntegrationProgram.SeedConversation(engine, root, null, root, 0, "", "主对话", old);
                WinIntegrationProgram.SeedConversation(engine, child, root, root, 1, "worker", "闲置", old);
                WinIntegrationProgram.SeedConversation(engine, orphan, null, gone, 0, "workflow", "到期残留", old, workflowStep: 4);
                WinIntegrationProgram.WriteHubFile(engine, [
                    (root, WinIntegrationProgram.Field(17, WinIntegrationProgram.UuidField(6, root))),
                    (child, WinIntegrationProgram.Field(17, WinIntegrationProgram.OrdinaryMeta(root, root))),
                    (orphan, WinIntegrationProgram.Field(17, WinIntegrationProgram.WorkflowMeta(gone, 4)))
                ]);
                if (!real) engine.Deleter.TestRecycleInvoker = paths =>
                {
                    foreach (string path in paths)
                    {
                        string dest = Path.Combine(dir, Guid.NewGuid().ToString());
                        if (Directory.Exists(path)) Directory.Move(path, dest);
                        else File.Move(path, dest);
                    }
                    return (0, false);
                };
                return [child, orphan];
            }

            string[] deskIds = Seed(desktop), cliIds = Seed(cli);
            string log = Path.Combine(Directory.CreateDirectory(Path.Combine(cli.AgyDir, "log")).FullName, "cli-old.log");
            File.WriteAllText(log, "old");
            File.SetLastWriteTimeUtc(log, old);
            if (scenario == "running") cli.TestRunningProcesses = () => ["agy"];
            if (scenario == "failure") cli.Deleter.TestRecycleInvoker = _ => (5, true);
            if (scenario == "locked")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cli.MarkerPath)!);
                File.WriteAllText(cli.MarkerPath, "{}");
                SchedulerHelper.SaveState(desktop.SelfDir, new SchedulerState { LastFullCleanTs = now - 60, LastObserveTs = now });
            }

            int alerts = 0;
            int Run(double t) => SchedulerHelper.RunAutoMode(new CleanupOptions { NotifyErrorsOnly = true },
                desktop, t, (_, _) => alerts++, cli);
            int rc = Run(now);
            var state = SchedulerHelper.LoadState(desktop.SelfDir);
            string text = File.ReadAllText(Path.Combine(desktop.SelfDir, "logs", "auto_scheduler.log"));
            bool Kept(CleanerEngine e, string[] ids) => ids.All(id => File.Exists(Path.Combine(e.ConvDir, id + ".db")));
            bool Cleaned(CleanerEngine e, string[] ids) => e.VerifyIds([.. ids]).Passed
                && WinIntegrationProgram.ScalarLong(e.SummariesDbPath, "SELECT count(*) FROM conversation_summaries") == 1;
            bool ok = scenario switch
            {
                "offline" => rc == 0 && alerts == 0 && state.LastFullCleanTs == now
                    && Cleaned(desktop, deskIds) && Cleaned(cli, cliIds) && !File.Exists(log)
                    && text.Split("mode=recycle_bin").Length == 3 && text.Contains("[CLI] FULL_CLEAN"),
                "running" => rc == 0 && alerts == 0 && state.LastFullCleanTs == 0 && Cleaned(desktop, deskIds) && Kept(cli, cliIds)
                    && cli.LiveClients().Count == 1 && text.Contains("[CLI] DEFERRED"),
                "locked" => rc == 2 && Run(now + 60) == 2 && alerts == 1 && state.LastFullCleanTs == now - 60
                    && Kept(desktop, deskIds) && Kept(cli, cliIds) && File.Exists(log),
                _ => rc != 0 && alerts == 1 && state.LastFullCleanTs == 0 && Cleaned(desktop, deskIds)
                    && File.Exists(log) && text.Contains("[CLI]")
            };
            report.Assert(ok, "D2-DUAL-" + scenario, $"双端巡检 {scenario}（真实回收站={real}）",
                $"rc={rc} alerts={alerts} last={state.LastFullCleanTs} {text}");
        }
    }

    private static int InvokeRunCliExpectRejected(CleanerEngine engine, params string[] args)
    {
        var origErr = Console.Error;
        using var sw = new StringWriter();
        Console.SetError(sw);
        try
        {
            return App.RunCli(args, engine);
        }
        finally
        {
            Console.SetError(origErr);
        }
    }

    private static bool InvokeCheckPointsToCurrentExe(string executePath)
    {
        var method = typeof(SchedulerHelper).GetMethod("CheckPointsToCurrentExe", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(SchedulerHelper), "CheckPointsToCurrentExe");
        return (bool)(method.Invoke(null, [executePath]) ?? false);
    }

    private static void TestD2_01_AutoModeScopeAndCliGuards(string workRoot, WinIntegrationProgram.TestReport report)
    {
        string gid = Guid.NewGuid().ToString("D");
        string[][] forbiddenCliCombos =
        [
            ["--auto", "--deleted-root", gid],
            ["--auto", "--include-legacy"],
            ["--auto", "--clean-active-scratch"],
            ["--auto", "--clean-global-scratch"],
            ["--install-task", "--include-legacy"],
            ["--auto", "--no-notify", "--notify-errors-only"],
            ["--auto", "--recycle-bin", "--permanent"],
            ["--auto", "--idle-days", "0"],
            ["--auto", "--idle-days", "366"],
            ["--auto", "--interval-days", "0"],
            ["--auto", "--include-pinned"],
            ["--dry-run", "--yes"], ["--apply", "--yes", "--only-id", gid]
        ];


        // Even if CleanupOptions has dangerous flags programmatically set before RunAutoMode, AutoMode must block them.
        var e = WinIntegrationProgram.CreateIsolatedEngine(Path.Combine(workRoot, "d2-01"));
        bool allRejected64 = forbiddenCliCombos.All(combo => InvokeRunCliExpectRejected(e, combo) == 64);
        WinIntegrationProgram.InitSummaryTables(e.SummariesDbPath);
        var old = DateTime.UtcNow.AddDays(-14);

        string activeRoot = Guid.NewGuid().ToString("D");
        string goneRoot = Guid.NewGuid().ToString("D");
        string goneChild = Guid.NewGuid().ToString("D");
        string eligibleIdleChild = Guid.NewGuid().ToString("D");

        WinIntegrationProgram.SeedConversation(e, activeRoot, null, activeRoot, 0, "", "主对话", old);
        WinIntegrationProgram.SeedConversation(e, eligibleIdleChild, activeRoot, activeRoot, 1, "worker", "闲置子", old);
        WinIntegrationProgram.SeedConversation(e, goneChild, null, goneRoot, 0, "workflow", "缺失根子", DateTime.UtcNow.AddDays(-2), workflowStep: 4);
        WinIntegrationProgram.WriteHubFile(e, [
            (activeRoot, WinIntegrationProgram.Field(17, WinIntegrationProgram.UuidField(6, activeRoot))),
            (eligibleIdleChild, WinIntegrationProgram.Field(17, WinIntegrationProgram.OrdinaryMeta(activeRoot, activeRoot))),
            (goneChild, WinIntegrationProgram.Field(17, WinIntegrationProgram.WorkflowMeta(goneRoot, 4)))
        ]);

        string activeScratchFile = Path.Combine(e.BrainDir, activeRoot, "scratch", "keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(activeScratchFile)!);
        File.WriteAllText(activeScratchFile, "active-scratch", Encoding.UTF8);
        File.SetLastWriteTimeUtc(activeScratchFile, old);

        string globalScratchFile = Path.Combine(e.GlobalScratchDir, "keep_global.txt");
        File.WriteAllText(globalScratchFile, "global-scratch", Encoding.UTF8);
        File.SetLastWriteTimeUtc(globalScratchFile, old);

        string legacyFile = Path.Combine(e.AppDataGemini, "old.dat");
        Directory.CreateDirectory(e.AppDataGemini);
        File.WriteAllText(legacyFile, "legacy-data", Encoding.UTF8);
        File.SetLastWriteTimeUtc(legacyFile, old);
        Directory.SetLastWriteTimeUtc(e.AppDataGemini, old);

        var dirtyOpts = new CleanupOptions
        {
            IncludeDeletedTrees = true,
            IncludeLegacy = true,
            CleanActiveScratch = true,
            CleanGlobalScratch = true,
            UseRecycleBin = false,
            GraceMinutes = 0,
            Notify = false
        };
        dirtyOpts.ConfirmedDeletedRoots.Add(goneRoot);

        double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int rc = SchedulerHelper.RunAutoMode(dirtyOpts, e, now, (_, _) => { });

        bool protectedKept = File.Exists(Path.Combine(e.ConvDir, goneChild + ".db"))
            && File.Exists(activeScratchFile)
            && File.Exists(globalScratchFile)
            && File.Exists(legacyFile)
            && !File.Exists(Path.Combine(e.ConvDir, eligibleIdleChild + ".db"));

        report.Assert(allRejected64 && rc == 0 && protectedKept,
            "D2-01-AUTO-SCOPE",
            "CLI 参数校验全部拦截非法 --auto 组合(rc=64)，RunAutoMode 保留近期分组、旧版目录和所有 Scratch",
            $"allRejected64={allRejected64}, rc={rc}, goneExists={File.Exists(Path.Combine(e.ConvDir, goneChild + ".db"))}, legacy={File.Exists(legacyFile)}, activeScr={File.Exists(activeScratchFile)}, globalScr={File.Exists(globalScratchFile)}");

        string oldRoot = Guid.NewGuid().ToString("D"), oldChild = Guid.NewGuid().ToString("D");
        WinIntegrationProgram.SeedConversation(e, oldChild, oldRoot, oldRoot, 1, "worker", "已到期", old);
        WinIntegrationProgram.WriteHubFile(e, [
            (activeRoot, WinIntegrationProgram.Field(17, WinIntegrationProgram.UuidField(6, activeRoot))),
            (goneChild, WinIntegrationProgram.Field(17, WinIntegrationProgram.WorkflowMeta(goneRoot, 4))),
            (oldChild, WinIntegrationProgram.Field(17, WinIntegrationProgram.OrdinaryMeta(oldRoot, oldRoot)))
        ]);
        var preview = e.Scan(new CleanupOptions());
        dirtyOpts.IncludeDeletedTrees = false;
        int optedOut = SchedulerHelper.RunAutoMode(dirtyOpts, e, now + 8 * 86400, (_, _) => { });
        report.Assert(optedOut == 0 && File.Exists(Path.Combine(e.ConvDir, oldChild + ".db")),
            "D2-AUTO-OPT-OUT", "关闭缺失分组清理后，自动巡检保留已到期的分组");
        bool scoped = preview.TargetConvIdsForDb.SetEquals([oldChild]) && preview.MissingRoots.Single().RootId == goneRoot
            && InvokeRunCliExpectRejected(e, "--apply", "--yes", "--deleted-root", goneRoot, "--only-id", oldChild) == 64;
        int cliRc = App.RunCli(["--apply", "--yes", "--permanent", "--deleted-root", goneRoot, "--only-id", goneChild], e);
        report.Assert(scoped && cliRc == 0 && e.VerifyIds([goneChild]).Passed
            && e.Scan(new CleanupOptions()).TargetConvIdsForDb.SetEquals([oldChild]),
            "D2-CLI-EXACT", "提前清理精确匹配根和子 ID，--yes 跳过交互并保留无关到期组");
    }

    private static void TestD2_02_ParseTaskArgumentsAndDefaults(WinIntegrationProgram.TestReport report)
    {
        var defStatus = new ScheduledTaskStatus();
        var defOpts = new CleanupOptions();
        bool defaultsAligned = defStatus.IntervalDays == (int)defOpts.IntervalDays
            && defStatus.IdleDays == defOpts.IdleDays
            && defStatus.UseRecycleBin == defOpts.UseRecycleBin
            && defStatus.IdleDays == 7
            && defStatus.UseRecycleBin;

        var legacyTask = new ScheduledTaskStatus();
        SchedulerHelper.ParseTaskArguments("--auto --interval-days 7", legacyTask);
        bool legacyAligned = legacyTask.IntervalDays == 7 && legacyTask.IdleDays == 7 && legacyTask.UseRecycleBin;

        var fullTask = new ScheduledTaskStatus();
        SchedulerHelper.ParseTaskArguments("--auto --interval-days 14 --idle-days 30 --notify-errors-only --permanent", fullTask);
        bool fullParsed = fullTask.IntervalDays == 14 && fullTask.IdleDays == 30 && !fullTask.UseRecycleBin;

        var eqTask = new ScheduledTaskStatus();
        SchedulerHelper.ParseTaskArguments("--auto --interval-days=3 --idle-days=1 --permanent --recycle-bin", eqTask);
        bool eqParsed = eqTask.IntervalDays == 3 && eqTask.IdleDays == 1 && eqTask.UseRecycleBin;

        var clampTask = new ScheduledTaskStatus();
        SchedulerHelper.ParseTaskArguments("--interval-days 0 --idle-days 999", clampTask);
        bool clamped = clampTask.IntervalDays == 1 && clampTask.IdleDays == 365;

        report.Assert(defaultsAligned && legacyAligned && fullParsed && eqParsed && clamped,
            "D2-02-PARSE-ARGS",
            "ParseTaskArguments 全格式解析（空格/=、旧任务缺省 --idle-days、--permanent/--recycle-bin、边界钳制）与 CleanupOptions 默认值 100% 对齐");
    }

    private static void TestD2_03_PointsToCurrentExe(WinIntegrationProgram.TestReport report)
    {
        string cur = Path.GetFullPath(Environment.ProcessPath ?? "");
        string curDir = Path.GetDirectoryName(cur)!;
        string fileName = Path.GetFileName(cur);
        string altCase = cur.ToUpperInvariant();
        string quoted = $"  \"{cur.ToLowerInvariant()}\"  ";
        string relativeSeg = Path.Combine(curDir, ".", fileName);
        string otherExe = Path.Combine(curDir, "OtherCleaner.exe");

        bool ok = !string.IsNullOrEmpty(cur)
            && InvokeCheckPointsToCurrentExe(cur)
            && InvokeCheckPointsToCurrentExe(altCase)
            && InvokeCheckPointsToCurrentExe(quoted)
            && InvokeCheckPointsToCurrentExe(relativeSeg)
            && !InvokeCheckPointsToCurrentExe(otherExe)
            && !InvokeCheckPointsToCurrentExe("");

        report.Assert(ok,
            "D2-03-EXE-MATCH",
            "CheckPointsToCurrentExe 大小写不敏感、首尾引号/空白及规范路径比对正确，且能拒绝不同 EXE 与空路径");
    }

    private static void TestD2_04_IntervalAndFullCleanAndPermanentNotify(string workRoot, WinIntegrationProgram.TestReport report)
    {
        var e = WinIntegrationProgram.CreateIsolatedEngine(Path.Combine(workRoot, "d2-04"));
        WinIntegrationProgram.InitSummaryTables(e.SummariesDbPath);
        var old = DateTime.UtcNow.AddDays(-10);
        // Seed >1MB unlocked/offline cache so ProcessedBytes >= 1MB triggers success balloon
        string cacheDir = Directory.CreateDirectory(Path.Combine(e.AppDataAgy, "Cache")).FullName;
        string payload = Path.Combine(cacheDir, "big_cache.bin");
        File.WriteAllBytes(payload, new byte[1200 * 1024]);
        File.SetLastWriteTimeUtc(payload, old);

        var alerts = new List<(string Title, string Body)>();
        var opts = new CleanupOptions
        {
            AutoMode = true,
            IntervalDays = 7,
            UseRecycleBin = false,
            Notify = true,
            NotifyErrorsOnly = false,
            IncludeVacuum = false,
            GraceMinutes = 0
        };

        double t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int rc = SchedulerHelper.RunAutoMode(opts, e, t0, (t, b) => alerts.Add((t, b)));
        var state = SchedulerHelper.LoadState(e.SelfDir);
        string logText = File.ReadAllText(Path.Combine(e.SelfDir, "logs", "auto_scheduler.log"), Encoding.UTF8);

        bool ok = rc == 0
            && !File.Exists(payload)
            && !state.StateUnreadable
            && state.LastRunStatus == "full_clean_ok"
            && state.LastFullCleanTs > 0
            && alerts.Count == 1
            && logText.Contains("FULL_CLEAN", StringComparison.Ordinal)
            && logText.Contains("mode=permanent", StringComparison.Ordinal);

        report.Assert(ok,
            "D2-04-FULL-CLEAN",
            $"首次运行(LastFullCleanTs=0)立即执行离线全量清理，写入 state.json 与 FULL_CLEAN 日志 (alerts={alerts.Count})",
            $"rc={rc}, status={state.LastRunStatus}, alerts={alerts.Count}, payloadExists={File.Exists(payload)}, log={logText.ReplaceLineEndings(" | ")}");

        if (alerts.Count == 1 && alerts[0].Body.Contains("已移入回收站 0 B", StringComparison.Ordinal))
        {
            report.ConfirmDefect("D2-GAP-03",
                $"SchedulerHelper.RunAutoMode (src/SchedulerHelper.cs:225-227) 在 --permanent 模式下仍发送固定文案 \"{alerts[0].Body}\"，错误报告\"已移入回收站 0 B\"。");
        }
    }

    private static void TestD2_05_SkipWindowObserveAndSameDaySkip(string workRoot, WinIntegrationProgram.TestReport report)
    {
        var e = WinIntegrationProgram.CreateIsolatedEngine(Path.Combine(workRoot, "d2-05"));
        WinIntegrationProgram.InitSummaryTables(e.SummariesDbPath);
        var old = DateTime.UtcNow.AddDays(-2);

        string rootId = Guid.NewGuid().ToString("D");
        string childId = Guid.NewGuid().ToString("D");
        WinIntegrationProgram.SeedConversation(e, rootId, null, rootId, 0, "", "在册主对话", old);
        WinIntegrationProgram.SeedConversation(e, childId, null, rootId, 0, "worker", "工作流子", old, workflowStep: 4);
        WinIntegrationProgram.WriteHubFile(e, [
            (rootId, WinIntegrationProgram.Field(17, WinIntegrationProgram.UuidField(6, rootId))),
            (childId, WinIntegrationProgram.Field(17, WinIntegrationProgram.WorkflowMeta(rootId, 4)))
        ]);

        long fakeClock = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        e.TestHistoryTime = () => fakeClock;

        SchedulerHelper.SaveState(e.SelfDir, new SchedulerState
        {
            LastFullCleanTs = fakeClock - 3600,
            LastRunStatus = "full_clean_ok"
        });

        var alerts = new List<string>();
        var opts = new CleanupOptions
        {
            AutoMode = true,
            IntervalDays = 7,
            IdleDays = 7,
            Notify = true,
            NotifyErrorsOnly = true,
            UseRecycleBin = false,
            GraceMinutes = 0
        };

        int rc1 = SchedulerHelper.RunAutoMode(opts, e, fakeClock, (t, _) => alerts.Add(t));
        var st1 = SchedulerHelper.LoadState(e.SelfDir);

        fakeClock += 3600; // same day (< 86400s) -> SKIP
        int rc2 = SchedulerHelper.RunAutoMode(opts, e, fakeClock, (t, _) => alerts.Add(t));
        var st2 = SchedulerHelper.LoadState(e.SelfDir);

        // Delete root, advance to next day (+90000s total) -> OBSERVE must catch disappeared without deleting
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(
                   new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = e.SummariesDbPath, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM conversation_summaries WHERE conversation_id='{rootId}'; DELETE FROM conversations_fts WHERE conversation_id='{rootId}';";
            cmd.ExecuteNonQuery();
        }
        File.Delete(Path.Combine(e.ConvDir, rootId + ".db"));
        File.Delete(Path.Combine(e.BrainDir, rootId, ".system_generated", "logs", "transcript.jsonl"));
        Directory.Delete(Path.Combine(e.BrainDir, rootId), true);
        WinIntegrationProgram.WriteHubFile(e, [
            (childId, WinIntegrationProgram.Field(17, WinIntegrationProgram.WorkflowMeta(rootId, 4)))
        ]);

        fakeClock += 90000;
        int rc3 = SchedulerHelper.RunAutoMode(opts, e, fakeClock, (t, _) => alerts.Add(t));
        var scanAfter = e.Scan(new CleanupOptions { DryRunCli = true, GraceMinutes = 0 });
        string logText = File.ReadAllText(Path.Combine(e.SelfDir, "logs", "auto_scheduler.log"), Encoding.UTF8);

        bool ok = rc1 == 0 && rc2 == 0 && rc3 == 0
            && alerts.Count == 0
            && st1.LastObserveTs == st2.LastObserveTs
            && File.Exists(Path.Combine(e.ConvDir, childId + ".db"))
            && scanAfter.MissingRoots.Count == 1
            && scanAfter.MissingRoots[0].Observation == "disappeared"
            && logText.Contains("OBSERVE:", StringComparison.Ordinal)
            && logText.Contains("SKIP:", StringComparison.Ordinal)
            && logText.Contains("observed_gone=1", StringComparison.Ordinal);

        report.Assert(ok,
            "D2-05-OBSERVE-SKIP",
            "周期内每日只读 OBSERVE 正常刷新 RootHistory、同日重复触发走 SKIP 且跨日准确捕获主对话消失而不越权删除",
            $"rc=({rc1},{rc2},{rc3}), alerts={alerts.Count}, missing={scanAfter.MissingRoots.Count}");
    }

    private static void TestD2_06_ClientRunningDeferredPartial(string workRoot, WinIntegrationProgram.TestReport report)
    {
        var e = WinIntegrationProgram.CreateIsolatedEngine(Path.Combine(workRoot, "d2-06"));
        WinIntegrationProgram.InitSummaryTables(e.SummariesDbPath);
        e.TestRunningProcesses = () => ["Antigravity.exe"];
        var old = DateTime.UtcNow.AddDays(-12);

        // Unlocked item: crashes/*.dmp > 30m (RequiresOffline=false)
        string crashFile = Path.Combine(e.CrashesDir, "old.dmp");
        File.WriteAllText(crashFile, "dump-data", Encoding.UTF8);
        File.SetLastWriteTimeUtc(crashFile, old);

        // Offline-required item: Cache/*.bin (RequiresOffline=true)
        string cacheFile = Path.Combine(Directory.CreateDirectory(Path.Combine(e.AppDataAgy, "Cache")).FullName, "stay.bin");
        File.WriteAllText(cacheFile, "cache-stay", Encoding.UTF8);
        File.SetLastWriteTimeUtc(cacheFile, old);

        double t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        SchedulerHelper.SaveState(e.SelfDir, new SchedulerState
        {
            LastFullCleanTs = t0 - 11 * 86400.0, // overdue by 4 days (>= 7 + 3)
            LastRunStatus = "full_clean_ok"
        });

        var notifyList = new List<(string Title, string Body)>();
        var errOnlyOpts = new CleanupOptions
        {
            AutoMode = true,
            IntervalDays = 7,
            UseRecycleBin = false,
            Notify = true,
            NotifyErrorsOnly = true,
            IncludeVacuum = false,
            GraceMinutes = 0
        };

        int rc1 = SchedulerHelper.RunAutoMode(errOnlyOpts, e, t0, (t, b) => notifyList.Add((t, b)));
        var st1 = SchedulerHelper.LoadState(e.SelfDir);

        // Trigger again 1 hour later -> should log DEFERRED without running another partial clean
        int rc2 = SchedulerHelper.RunAutoMode(errOnlyOpts, e, t0 + 3600, (t, b) => notifyList.Add((t, b)));

        // Overdue reminder under allowSuccessNotify (NotifyErrorsOnly=false) after >= 3 days
        var normalNotifyOpts = new CleanupOptions
        {
            AutoMode = true,
            IntervalDays = 7,
            UseRecycleBin = false,
            Notify = true,
            NotifyErrorsOnly = false,
            IncludeVacuum = false,
            GraceMinutes = 0
        };
        int rc3 = SchedulerHelper.RunAutoMode(normalNotifyOpts, e, t0 + 4 * 86400, (t, b) => notifyList.Add((t, b)));

        string log = File.ReadAllText(Path.Combine(e.SelfDir, "logs", "auto_scheduler.log"), Encoding.UTF8);
        bool ok = rc1 == 0 && rc2 == 0 && rc3 == 0
            && !File.Exists(crashFile)
            && File.Exists(cacheFile)
            && st1.LastRunStatus == "deferred_app_running"
            && st1.LastPartialCleanTs == t0
            && log.Contains("DEFERRED_PARTIAL", StringComparison.Ordinal)
            && log.Contains("DEFERRED:", StringComparison.Ordinal)
            && notifyList.Count == 0;

        report.Assert(ok,
            "D2-06-DEFERRED-PARTIAL",
            "客户端运行中安全不强退：DEFERRED_PARTIAL 仅清理未锁定崩溃文件、保留离线缓存、24h 防重且运行中静默延后",
            $"rc=({rc1},{rc2},{rc3}), crashExists={File.Exists(crashFile)}, cacheExists={File.Exists(cacheFile)}, notifyCount={notifyList.Count}, titles=[{string.Join(",", notifyList.Select(x => x.Title))}], log={log.ReplaceLineEndings(" | ")}");
    }

    private static void TestD2_07_ErrorRateLimitAndNotifyPolicies(string workRoot, WinIntegrationProgram.TestReport report)
    {
        var e = WinIntegrationProgram.CreateIsolatedEngine(Path.Combine(workRoot, "d2-07"));
        double t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        SchedulerHelper.SaveState(e.SelfDir, new SchedulerState
        {
            LastFullCleanTs = t0 - 10 * 86400,
            LastObserveTs = t0 - 10 * 86400
        });
        Directory.CreateDirectory(Path.GetDirectoryName(e.MarkerPath)!);
        File.WriteAllText(e.MarkerPath, "{}", Encoding.UTF8);

        var alerts = new List<string>();
        var errOnlyOpts = new CleanupOptions { AutoMode = true, IntervalDays = 7, Notify = true, NotifyErrorsOnly = true };

        int rc1 = SchedulerHelper.RunAutoMode(errOnlyOpts, e, t0, (t, _) => alerts.Add(t));
        int rc2 = SchedulerHelper.RunAutoMode(errOnlyOpts, e, t0 + 3600, (t, _) => alerts.Add(t));
        int rc3 = SchedulerHelper.RunAutoMode(errOnlyOpts, e, t0 + 90000, (t, _) => alerts.Add(t));

        var silentOpts = new CleanupOptions { AutoMode = true, IntervalDays = 7, Notify = false, NotifyErrorsOnly = false };
        int rcSilent = SchedulerHelper.RunAutoMode(silentOpts, e, t0 + 180000, (t, _) => alerts.Add(t));

        report.Assert(rc1 == 2 && rc2 == 2 && rc3 == 2 && rcSilent == 2 && alerts.Count == 2,
            "D2-07A-ERR-RATELIMIT",
            $"到期周期遇到中断锁返回 rc=2，--notify-errors-only 24h 限流精确触发 2 次，--no-notify 保持静默",
            $"rc=({rc1},{rc2},{rc3},{rcSilent}), alerts={alerts.Count}");

        // Probe SKIP-window inconsistency with interrupted lock
        var eSkip = WinIntegrationProgram.CreateIsolatedEngine(Path.Combine(workRoot, "d2-07-skip"));
        SchedulerHelper.SaveState(eSkip.SelfDir, new SchedulerState
        {
            LastFullCleanTs = t0 - 3600,
            LastObserveTs = t0 - 90000
        });
        Directory.CreateDirectory(Path.GetDirectoryName(eSkip.MarkerPath)!);
        File.WriteAllText(eSkip.MarkerPath, "{}", Encoding.UTF8);
        var skipAlerts = new List<string>();
        int rcSkipObs = SchedulerHelper.RunAutoMode(errOnlyOpts, eSkip, t0, (t, _) => skipAlerts.Add(t));
        int rcSkipWithinDay = SchedulerHelper.RunAutoMode(errOnlyOpts, eSkip, t0 + 100, (t, _) => skipAlerts.Add(t));

        if (rcSkipObs == 0 && skipAlerts.Count == 1)
        {
            report.ConfirmDefect("D2-GAP-01",
                $"SchedulerHelper.RunAutoMode (src/SchedulerHelper.cs:191-200) 在 SKIP 周期观测阶段发现中断锁(obs.Interrupted=true)时发出错误提醒却返回 rc={rcSkipObs}（而非 rc=2），与到期周期 rc=2 矛盾。");
        }
        if (rcSkipWithinDay == 0 && skipAlerts.Count == 1)
        {
            // Expected rate-limit or missed check when LastObserveTs < 24h: test fresh LastObserveTs=t0 case!
            var eFresh = WinIntegrationProgram.CreateIsolatedEngine(Path.Combine(workRoot, "d2-07-freshobs"));
            SchedulerHelper.SaveState(eFresh.SelfDir, new SchedulerState
            {
                LastFullCleanTs = t0 - 3600,
                LastObserveTs = t0 - 60 // observed 1 minute ago before manual crash
            });
            Directory.CreateDirectory(Path.GetDirectoryName(eFresh.MarkerPath)!);
            File.WriteAllText(eFresh.MarkerPath, "{}", Encoding.UTF8);
            var freshAlerts = new List<string>();
            int rcMissed = SchedulerHelper.RunAutoMode(errOnlyOpts, eFresh, t0, (t, _) => freshAlerts.Add(t));
            if (rcMissed == 0 && freshAlerts.Count == 0)
            {
                report.ConfirmDefect("D2-GAP-02",
                    "当距上次观测不足 24h 但期间手工清理留下中断锁 MarkerPath 时，SKIP 窗口直接走日志 SKIP 并跳过 MarkerPath 校验，既不返回 rc=2 也不立即发出锁警报（src/SchedulerHelper.cs:180-200）。");
            }
        }
    }

    private static void TestD2_08_StateCorruptionAndDbFailureGuards(string workRoot, WinIntegrationProgram.TestReport report)
    {
        var e = WinIntegrationProgram.CreateIsolatedEngine(Path.Combine(workRoot, "d2-08"));
        string statePath = Path.Combine(e.SelfDir, "state.json");
        File.WriteAllText(statePath, "{corrupt", Encoding.UTF8);

        int alerts = 0;
        double t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var opts = new CleanupOptions { AutoMode = true, Notify = true, NotifyErrorsOnly = true };
        int rc1 = SchedulerHelper.RunAutoMode(opts, e, t0, (_, _) => alerts++);
        int rc2 = SchedulerHelper.RunAutoMode(opts, e, t0 + 10, (_, _) => alerts++);

        bool corruptSafe = rc1 == 2 && rc2 == 2 && alerts == 1
            && File.ReadAllText(statePath, Encoding.UTF8) == "{corrupt"
            && SchedulerHelper.LoadState(e.SelfDir).StateUnreadable;

        report.Assert(corruptSafe,
            "D2-08A-CORRUPT-STATE",
            "损坏 state.json 时返回 rc=2、不覆盖损坏文件、仅提醒 1 次且 LoadState.StateUnreadable=true");

        // Probe ReadState negative/Infinity LastErrorAlertTs acceptance
        var eBadTs = WinIntegrationProgram.CreateIsolatedEngine(Path.Combine(workRoot, "d2-08-badts"));
        File.WriteAllText(Path.Combine(eBadTs.SelfDir, "state.json"),
            """{"LastFullCleanTs":100,"LastErrorAlertTs":-1,"LastObserveTs":0,"LastPartialCleanTs":0}""",
            Encoding.UTF8);
        if (!SchedulerHelper.LoadState(eBadTs.SelfDir).StateUnreadable)
        {
            report.ConfirmDefect("D2-GAP-04",
                "SchedulerHelper.ReadState (src/SchedulerHelper.cs:58-60) 仅校验 LastFullCleanTs/LastObserveTs/LastPartialCleanTs 非负有限，未校验 LastErrorAlertTs 与 LastRemindTs。");
        }

        // Probe DbLoadFailed in due cycle returning rc=1 & alerting once
        var eDbFail = WinIntegrationProgram.CreateIsolatedEngine(Path.Combine(workRoot, "d2-08-dbfail"));
        File.WriteAllText(eDbFail.SummariesDbPath, "BROKEN_HEADER", Encoding.UTF8);
        SchedulerHelper.SaveState(eDbFail.SelfDir, new SchedulerState { LastFullCleanTs = t0 - 10 * 86400 });
        int dbAlerts = 0;
        int rcDb = SchedulerHelper.RunAutoMode(new CleanupOptions
        {
            AutoMode = true,
            IntervalDays = 7,
            UseRecycleBin = false,
            Notify = true,
            NotifyErrorsOnly = true
        }, eDbFail, t0, (_, _) => dbAlerts++);

        report.Assert(rcDb == 1 && dbAlerts == 1,
            "D2-08B-DB-FAILED-AUTO",
            $"到期周期汇总库损坏时返回 rc={rcDb} 并发出异常提醒 (alerts={dbAlerts})");
    }

    private static void TestD2_09_GuiUncheckedDecouplingAndIdleDays14(string workRoot, WinIntegrationProgram.TestReport report)
    {
        var e = WinIntegrationProgram.CreateIsolatedEngine(Path.Combine(workRoot, "d2-09"));
        WinIntegrationProgram.InitSummaryTables(e.SummariesDbPath);

        string root = Guid.NewGuid().ToString("D");
        string child10d = Guid.NewGuid().ToString("D");
        string child16d = Guid.NewGuid().ToString("D");
        string goneRoot = Guid.NewGuid().ToString("D");
        string goneChild = Guid.NewGuid().ToString("D");

        WinIntegrationProgram.SeedConversation(e, root, null, root, 0, "", "主", DateTime.UtcNow.AddDays(-20));
        WinIntegrationProgram.SeedConversation(e, child10d, root, root, 1, "w", "10天子", DateTime.UtcNow.AddDays(-10));
        WinIntegrationProgram.SeedConversation(e, child16d, root, root, 1, "w", "16天子", DateTime.UtcNow.AddDays(-16));
        WinIntegrationProgram.SeedConversation(e, goneChild, null, goneRoot, 0, "wf", "缺失根子", DateTime.UtcNow.AddDays(-20), workflowStep: 4);

        WinIntegrationProgram.WriteHubFile(e, [
            (root, WinIntegrationProgram.Field(17, WinIntegrationProgram.UuidField(6, root))),
            (child10d, WinIntegrationProgram.Field(17, WinIntegrationProgram.OrdinaryMeta(root, root))),
            (child16d, WinIntegrationProgram.Field(17, WinIntegrationProgram.OrdinaryMeta(root, root))),
            (goneChild, WinIntegrationProgram.Field(17, WinIntegrationProgram.WorkflowMeta(goneRoot, 4)))
        ]);

        string cacheFile = Path.Combine(Directory.CreateDirectory(Path.Combine(e.AppDataAgy, "Cache")).FullName, "auto_cache.bin");
        File.WriteAllText(cacheFile, "cache", Encoding.UTF8);
        string activeScratch = Path.Combine(e.BrainDir, root, "scratch", "note.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(activeScratch)!);
        File.WriteAllText(activeScratch, "keep", Encoding.UTF8);
        File.SetLastWriteTimeUtc(activeScratch, DateTime.UtcNow.AddDays(-20));

        // Simulate ui_prefs existing with IdleDays=7 while scheduled task passes --idle-days 14
        new Ui.UiPrefs { IdleDays = 7, IsDarkTheme = true }.Save(e.SelfDir);

        double t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var auto14Opts = new CleanupOptions
        {
            AutoMode = true,
            IntervalDays = 7,
            IdleDays = 14,
            UseRecycleBin = false,
            Notify = false,
            GraceMinutes = 0
        };
        int rc = SchedulerHelper.RunAutoMode(auto14Opts, e, t0, (_, _) => { });

        bool ok = rc == 0
            && File.Exists(Path.Combine(e.ConvDir, child10d + ".db"))   // 10d kept under --idle-days 14
            && !File.Exists(Path.Combine(e.ConvDir, child16d + ".db"))  // 16d cleaned under --idle-days 14
            && !File.Exists(Path.Combine(e.ConvDir, goneChild + ".db")) // whole group idle for 20 days
            && File.Exists(activeScratch)                               // opt-in scratch kept
            && !File.Exists(cacheFile);                                 // standard default cache cleaned

        report.Assert(ok,
            "D2-09-IDLE14-DECOUPLED",
            "计划任务 --idle-days 14 精确保留 10 天子会话、清理 16 天子会话、20 天缺失组和标准缓存，保留 Scratch（并与 GUI 临时勾选项独立）");
    }
}
