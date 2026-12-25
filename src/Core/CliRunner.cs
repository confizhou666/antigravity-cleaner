using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace AntigravityCleaner;

internal static class CliRunner
{
    internal static string AppVersion
    {
        get
        {
            var v = Assembly.GetEntryAssembly()?.GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.0.0";
        }
    }

    internal static int Run(string[] args, Func<string, string, bool> tryCreateLink, CleanerEngine? engine = null,
        Action? attachConsole = null, Action<CleanerEngine>? checkUi = null)
    {
        var opts = new CleanupOptions();
        ClientProfile? requestedProfile = null;
        bool? langOverride = null;
        bool installTask = false;
        bool uninstallTask = false;
        bool selfTest = false;
        int observeMinutes = 0;
        bool inspect = false, acknowledge = false, audit = false;
        var verifyIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool benchmark = false;
        bool jsonOutput = false;
        bool showHelp = false;
        bool showVersion = false;
        bool recycle = false, permanent = false, noNotify = false;
        bool IsEnglish() => langOverride ?? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "zh";
        int UsageError(string zh, string en)
        {
            if (!Console.IsErrorRedirected) attachConsole?.Invoke();
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            Console.Error.WriteLine(IsEnglish()
                ? $"[Invalid argument] {en}. Run with --help to see usage."
                : $"[参数错误] {zh}。请使用 --help 查看用法。");
            return 64;
        }

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "--lang":
                    if (langOverride != null || ++i >= args.Length)
                        return UsageError("请指定一次 --lang en 或 zh", "Specify --lang en or zh once");
                    langOverride = args[i].ToLowerInvariant() switch
                    {
                        "en" or "en-us" => true,
                        "zh" or "zh-cn" => false,
                        _ => null
                    };
                    if (langOverride == null)
                        return UsageError("--lang 仅支持 en 或 zh", "--lang only supports en or zh");
                    break;
                case "--profile":
                    if (requestedProfile != null || ++i >= args.Length)
                        return UsageError("请指定一次 --profile desktop 或 cli", "Specify --profile desktop or cli once");
                    requestedProfile = args[i].ToLowerInvariant() switch
                    {
                        "desktop" => ClientProfile.Desktop,
                        "cli" => ClientProfile.AgyCli,
                        _ => null
                    };
                    if (requestedProfile == null)
                        return UsageError("--profile 仅支持 desktop 或 cli", "--profile only supports desktop or cli");
                    break;
                case "--help":
                case "-h": showHelp = true; break;
                case "--version":
                case "-v": showVersion = true; break;
                case "--json": jsonOutput = true; break;
                case "--benchmark": benchmark = true; break;
                case "--recycle-bin": recycle = true; break;
                case "--permanent": permanent = true; break;
                case "--auto": opts.AutoMode = true; break;
                case "--dry-run": opts.DryRunCli = true; break;
                case "--apply": opts.ApplyCli = true; break;
                case "--yes":
                case "-y": opts.YesCli = true; break;
                case "--no-archived": opts.IncludeDeletedTrees = false; break;
                case "--no-subagents": opts.IncludeSubagents = false; break;
                case "--no-orphans": opts.IncludeOrphans = false; break;
                case "--no-updater": opts.IncludeUpdater = false; break;
                case "--no-legacy": opts.IncludeLegacy = false; break;
                case "--no-caches": opts.IncludeCaches = false; break;
                case "--no-vacuum": opts.IncludeVacuum = false; break;
                case "--no-notify": noNotify = true; opts.Notify = false; break;
                case "--notify-errors-only": opts.NotifyErrorsOnly = true; opts.Notify = true; break;
                case "--clean-active-scratch": opts.CleanActiveScratch = true; break;
                case "--clean-global-scratch": opts.CleanGlobalScratch = true; break;
                case "--include-pinned": return UsageError("置顶和星标始终受保护", "Pinned and starred chats are always protected");
                case "--include-legacy": opts.IncludeLegacy = true; break;
                case "--inspect-interrupted": inspect = true; break;
                case "--ack-interrupted": acknowledge = true; break;
                case "--audit": audit = true; break;
                case "--observe-minutes":
                    if (observeMinutes != 0 || ++i >= args.Length || !int.TryParse(args[i], out observeMinutes)
                        || observeMinutes is < 1 or > 1440)
                        return UsageError("观测时长为 1 至 1440 分钟", "--observe-minutes must be between 1 and 1440");
                    break;
                case "--verify-id":
                    if (++i >= args.Length || !Guid.TryParseExact(args[i], "D", out var verifyId)
                        || verifyId == Guid.Empty || !verifyIds.Add(verifyId.ToString("D")))
                        return UsageError("复验需要不重复的完整会话 UUID", "--verify-id requires a unique full conversation UUID");
                    break;
                case "--only-id":
                    if (++i >= args.Length || !Guid.TryParseExact(args[i], "D", out var only) || only == Guid.Empty
                        || !opts.OnlyIds.Add(only.ToString("D")))
                        return UsageError("仅允许不重复的完整子会话 UUID", "--only-id requires unique full subchat UUIDs");
                    break;
                case "--deleted-root":
                    if (++i >= args.Length || !Guid.TryParseExact(args[i], "D", out var root) || root == Guid.Empty)
                        return UsageError("请提供已确认删除的主对话完整 UUID", "--deleted-root requires the full UUID of a removed main chat");
                    opts.ConfirmedDeletedRoots.Add(root.ToString("D"));
                    break;
                case "--idle-days":
                    if (++i >= args.Length || !int.TryParse(args[i], out int idle) || idle is < 1 or > 365)
                        return UsageError("闲置天数必须是 1 至 365 的整数", "--idle-days must be an integer from 1 to 365");
                    opts.IdleDays = idle;
                    break;
                case "--install-task": installTask = true; break;
                case "--uninstall-task": uninstallTask = true; break;
                case "--self-test": selfTest = true; break;
                case "--min-reuse-keep":
                    if (++i >= args.Length || !int.TryParse(args[i], out int m) || m < 0)
                        return UsageError("复用次数需为非负整数", "--min-reuse-keep must be a non-negative integer");
                    opts.MinReuseKeep = m;
                    break;
                case "--reuse-expire-days":
                case "--interval-days":
                case "--legacy-days":
                case "--grace-minutes":
                    if (++i >= args.Length || !double.TryParse(args[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                        || !double.IsFinite(d) || d < 0 || (a == "--interval-days" && (d < 1 || d > int.MaxValue)))
                        return UsageError($"{a} 数值无效", $"Invalid value for {a}");
                    if (a == "--interval-days") opts.IntervalDays = d;
                    else if (a == "--reuse-expire-days")
                    {
                        if (d == 0) opts.IncludeSubagents = false;
                        else if (d > 365 || d < 1 || d != Math.Floor(d))
                            return UsageError("请使用 --idle-days 1 到 365", "Use --idle-days from 1 to 365");
                        else opts.IdleDays = (int)d;
                    }
                    else if (a == "--legacy-days") opts.LegacyDays = d;
                    else opts.GraceMinutes = d;
                    break;
                default: return UsageError($"无法识别 {a}", $"Unknown option {a}");
            }
        }

        bool en = IsEnglish();
        int langArgs = langOverride != null ? 2 : 0;
        if (observeMinutes > 0 && args.Length != 2 + langArgs)
            return UsageError("只读观测必须单独使用", "--observe-minutes must be used alone");
        var modes = new[] { opts.DryRunCli, opts.ApplyCli, opts.AutoMode, installTask, uninstallTask,
                            selfTest, benchmark, showVersion, showHelp, inspect, acknowledge, audit, verifyIds.Count > 0 };
        if (modes.Count(v => v) > 1) return UsageError("操作模式相互冲突", "Conflicting operation modes");
        if (recycle && permanent) return UsageError("不能同时指定回收站和永久删除", "Cannot combine --recycle-bin and --permanent");
        if (noNotify && opts.NotifyErrorsOnly) return UsageError("不能同时指定 --no-notify 和 --notify-errors-only", "Cannot combine --no-notify and --notify-errors-only");
        if (opts.YesCli && !opts.ApplyCli) return UsageError("--yes 仅适用于 --apply", "--yes can only be used with --apply");
        if (opts.ApplyCli && jsonOutput && !opts.YesCli) return UsageError("交互确认请移除 --json", "Remove --json for interactive confirmation or pass --yes");
        if ((opts.AutoMode || installTask) && (opts.ConfirmedDeletedRoots.Count > 0 || opts.IncludeLegacy
            || opts.CleanActiveScratch || opts.CleanGlobalScratch))
            return UsageError("主对话确认、旧版目录和 Scratch 仅限手动操作", "Deleted-root confirmations, legacy folders, and scratch cleanup are manual-only");
        if (opts.OnlyIds.Count > 0)
        {
            if (!(opts.DryRunCli || opts.ApplyCli) || opts.ConfirmedDeletedRoots.Count != 1
                || !opts.IncludeDeletedTrees || !opts.IncludeVacuum || opts.CleanActiveScratch
                || opts.CleanGlobalScratch || opts.IncludeLegacy)
                return UsageError("--only-id 需配合 --dry-run 或 --apply 及唯一一个 --deleted-root，不允许其他清理分类",
                    "--only-id requires --dry-run or --apply with a single --deleted-root and no other categories");
            opts.IncludeSubagents = opts.IncludeCaches = opts.IncludeOrphans = opts.IncludeUpdater = false;
        }
        opts.UseRecycleBin = !permanent;

        var profile = requestedProfile ?? ClientProfile.Desktop;
        if (profile == ClientProfile.AgyCli)
        {
            if (opts.AutoMode || installTask || uninstallTask || benchmark || audit || selfTest || observeMinutes > 0)
                return UsageError("--profile cli 支持预览、清理、复验和中断记录操作",
                    "--profile cli supports preview, apply, verify-id, and interruption inspection/ack");
            opts.IncludeCaches = opts.IncludeUpdater = opts.IncludeLegacy = opts.CleanGlobalScratch = false;
        }
        if (engine?.Profile != profile)
            engine = new CleanerEngine(engine?.SelfDir, engine?.GeminiDir, engine?.AppDataAgy,
                engine?.AppDataGemini, engine?.LocalUpdater, profile);

        // Silent background periodic mode (no console needed)
        if (opts.AutoMode)
            return SchedulerHelper.RunAutoMode(opts, engine, null, null);

        // Interactive / scriptable CLI modes: attach to parent console only if stdout isn't redirected
        if (!Console.IsOutputRedirected)
            attachConsole?.Invoke();
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        if (showHelp)
        {
            Console.WriteLine(BuildHelpText(en));
            return 0;
        }

        if (showVersion)
        {
            Console.WriteLine($"AntigravityCleaner {AppVersion}");
            return 0;
        }

        if (inspect || acknowledge)
        {
            Console.WriteLine(engine.InspectInterruption(acknowledge));
            return 0;
        }
        if (audit) return StorageAudit.RunAudit(AppVersion);
        if (observeMinutes > 0) return IndexObserver.Observe(engine, TimeSpan.FromMinutes(observeMinutes));
        if (verifyIds.Count > 0)
        {
            var check = engine.VerifyIds(verifyIds);
            Console.WriteLine(JsonSerializer.Serialize(check, new JsonSerializerOptions
                { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return check.Passed ? 0 : 1;
        }
        if (selfTest)
            return SelfTest.Run(tryCreateLink, checkUi);

        if (benchmark)
            return RunBenchmarkCli(opts, jsonOutput);

        if (installTask)
        {
            var (ok, msg) = SchedulerHelper.InstallOrUpdateTask(
                (int)Math.Round(opts.IntervalDays),
                opts.IdleDays,
                opts.UseRecycleBin,
                notify: opts.Notify);
            Console.WriteLine(ok ? $"[OK] {msg}" : $"[FAIL] {msg}");
            return ok ? 0 : 1;
        }

        if (uninstallTask)
        {
            var (ok, msg) = SchedulerHelper.UninstallTask();
            Console.WriteLine(ok ? $"[OK] {msg}" : $"[FAIL] {msg}");
            return ok ? 0 : 1;
        }

        var scan = engine.Scan(opts);

        if (!CleanerEngine.ExactScope(scan, opts))
            return UsageError("指定目标与当前安全清单不完全一致，已中止", "Target set does not exactly match the current safe manifest; aborted");
        if (opts.ApplyCli)
        {
            if (!opts.YesCli)
            {
                if (!jsonOutput) PrintCliReport(scan, opts, en);
                Console.Write(en ? "\nProceed with cleanup? Type yes to continue: " : "\n确认执行以上清理？输入 yes 继续: ");
                string? ans = Console.ReadLine()?.Trim().ToLowerInvariant();
                if (ans != "yes")
                {
                    Console.WriteLine(en ? "Cancelled. No files were deleted." : "已取消，未删除任何文件。");
                    return 0;
                }
            }
            else if (!jsonOutput)
            {
                PrintCliReport(scan, opts, en);
            }

            var res = engine.Apply(
                scan,
                opts,
                unlockedOnly: false,
                onLog: jsonOutput ? null : Console.WriteLine);

            if (jsonOutput)
                PrintCliJson(scan, opts, res);
            return res.ExitCode;
        }

        if (jsonOutput)
            PrintCliJson(scan, opts, null);
        else
            PrintCliReport(scan, opts, en);

        return 0;
    }

    private static int RunBenchmarkCli(CleanupOptions opts, bool jsonOutput)
    {
        var engine = new CleanerEngine();

        // 1. Cold scan (bypass parse cache read, full fresh disk walk + cold SIMD UTF-8 + SQLite)
        var cold = engine.ScanColdForBenchmark(opts);

        // 2. 3x Warm scans (genuine fresh disk walk + fresh SQLite + individual-file parse cache)
        var warmRuns = new List<ScanResult>(3);
        for (int i = 0; i < 3; i++)
            warmRuns.Add(engine.Scan(opts));

        // 3. 5x In-memory ReevaluateFromSnapshot passes across varying idle thresholds
        int[] thresholds = [1, 3, 7, 14, 30];
        var snapRuns = new List<(int Threshold, ScanResult Result)>(5);
        foreach (int th in thresholds)
        {
            var reOpts = new CleanupOptions
            {
                IncludeDeletedTrees = opts.IncludeDeletedTrees,
                IncludeSubagents = opts.IncludeSubagents,
                IncludeOrphans = opts.IncludeOrphans,
                IncludeUpdater = opts.IncludeUpdater,
                IncludeLegacy = opts.IncludeLegacy,
                IncludeCaches = opts.IncludeCaches,
                IncludeVacuum = opts.IncludeVacuum,
                CleanActiveScratch = opts.CleanActiveScratch,
                CleanGlobalScratch = opts.CleanGlobalScratch,
                IncludePinned = opts.IncludePinned,
                IdleDays = Math.Max(1, th),
                LegacyDays = opts.LegacyDays,
                GraceMinutes = opts.GraceMinutes
            };
            var snapRes = engine.ReevaluateFromSnapshot(reOpts)
                          ?? throw new InvalidOperationException("ReevaluateFromSnapshot returned null after Scan.");
            snapRuns.Add((th, snapRes));
        }

        // 4. Process snapshot and scheduler query
        var procSw = Stopwatch.StartNew();
        for (int i = 0; i < 3; i++)
            CleanerEngine.DetectRunningAntigravity();
        procSw.Stop();
        double procAvgMs = procSw.Elapsed.TotalMilliseconds / 3.0;

        var schedSw = Stopwatch.StartNew();
        for (int i = 0; i < 3; i++)
            SchedulerHelper.QueryTaskStatus();
        schedSw.Stop();
        double schedAvgMs = schedSw.Elapsed.TotalMilliseconds / 3.0;

        double warmAvgTotal = warmRuns.Average(r => r.Timings.TotalMs);
        double warmAvgProc = warmRuns.Average(r => r.Timings.ProcessMs);
        double warmAvgDb = warmRuns.Average(r => r.Timings.DbMs);
        double warmAvgFs = warmRuns.Average(r => r.Timings.FsMs);
        double warmAvgReuse = warmRuns.Average(r => r.Timings.ReuseMs);
        double snapAvgTotal = snapRuns.Average(x => x.Result.Timings.TotalMs);

        if (jsonOutput)
        {
            var payload = new
            {
                version = AppVersion,
                readOnly = true,
                dataset = new
                {
                    actions = cold.Actions.Count,
                    files = cold.TotalFiles,
                    reclaimableBytes = cold.TotalReclaimableBytes,
                    reclaimableFormatted = Formatters.FormatSize(cold.TotalReclaimableBytes)
                },
                coldScan = FormatTimingsJson(cold.Timings),
                warmScans = warmRuns.Select(r => FormatTimingsJson(r.Timings)).ToList(),
                warmAvg = new
                {
                    processMs = Math.Round(warmAvgProc, 3),
                    dbMs = Math.Round(warmAvgDb, 3),
                    fsMs = Math.Round(warmAvgFs, 3),
                    relationMs = Math.Round(warmRuns.Average(r => r.Timings.RelationMs), 3),
                    reuseMs = Math.Round(warmAvgReuse, 3),
                    totalMs = Math.Round(warmAvgTotal, 3)
                },
                snapshotReevalRuns = snapRuns.Select(x => new
                {
                    idleDays = x.Threshold,
                    actions = x.Result.Actions.Count,
                    totalMs = Math.Round(x.Result.Timings.TotalMs, 3),
                    fromMemorySnapshot = x.Result.Timings.FromMemorySnapshot
                }).ToList(),
                snapshotAvgMs = Math.Round(snapAvgTotal, 3),
                micro = new
                {
                    processDetectAvgMs = Math.Round(procAvgMs, 3),
                    queryTaskStatusAvgMs = Math.Round(schedAvgMs, 3)
                },
                speedups = new
                {
                    coldToWarm = warmAvgTotal > 0 ? Math.Round(cold.Timings.TotalMs / warmAvgTotal, 2) : 0,
                    warmToSnapshot = snapAvgTotal > 0 ? Math.Round(warmAvgTotal / snapAvgTotal, 1) : 0,
                    coldToSnapshot = snapAvgTotal > 0 ? Math.Round(cold.Timings.TotalMs / snapAvgTotal, 1) : 0
                }
            };
            var jsonOpts = new JsonSerializerOptions
            {
                WriteIndented = true
            };
            Console.WriteLine(JsonSerializer.Serialize(payload, jsonOpts));
            return 0;
        }

        Console.WriteLine(new string('=', 80));
        Console.WriteLine($"  AntigravityCleaner {AppVersion} 性能基准测试 (--benchmark, 纯只读不删文件)");
        Console.WriteLine($"  目标规模: {cold.Actions.Count} 项 / {cold.TotalFiles:N0} 文件 / {Formatters.FormatSize(cold.TotalReclaimableBytes)} 可释放");
        Console.WriteLine(new string('=', 80));
        Console.WriteLine($"  [Cold 1] 首次全盘冷扫  Total={cold.Timings.TotalMs,7:0.00} ms | Proc={cold.Timings.ProcessMs,5:0.00} | DB={cold.Timings.DbMs,5:0.00} | FS={cold.Timings.FsMs,6:0.00} | Relations={cold.Timings.RelationMs,5:0.00}");
        for (int i = 0; i < warmRuns.Count; i++)
        {
            var t = warmRuns[i].Timings;
            Console.WriteLine($"  [Warm {i + 1}] 全盘新鲜热扫  Total={t.TotalMs,7:0.00} ms | Proc={t.ProcessMs,5:0.00} | DB={t.DbMs,5:0.00} | FS={t.FsMs,6:0.00} | Relations={t.RelationMs,5:0.00}");
        }
        Console.WriteLine($"  [Warm 平均]            Total={warmAvgTotal,7:0.00} ms | Proc={warmAvgProc,5:0.00} | DB={warmAvgDb,5:0.00} | FS={warmAvgFs,6:0.00} | Reuse={warmAvgReuse,5:0.00}");
        Console.WriteLine(new string('-', 80));
        for (int i = 0; i < snapRuns.Count; i++)
        {
            var (th, sr) = snapRuns[i];
            Console.WriteLine($"  [Snap {i + 1}] 内存快照重算 (IdleDays={th}) Total={sr.Timings.TotalMs,6:0.000} ms | Actions={sr.Actions.Count} | FromMemory={sr.Timings.FromMemorySnapshot}");
        }
        Console.WriteLine($"  [Snap 平均]            Total={snapAvgTotal,6:0.000} ms");
        Console.WriteLine(new string('-', 80));
        Console.WriteLine($"  [微基准] FastProcess 进程探测平均: {procAvgMs:0.00} ms | {(OperatingSystem.IsLinux() ? "systemd --user" : "Task Scheduler COM")} 状态查询平均: {schedAvgMs:0.00} ms");
        double warmToSnap = snapAvgTotal > 0 ? warmAvgTotal / snapAvgTotal : 0;
        double coldToSnap = snapAvgTotal > 0 ? cold.Timings.TotalMs / snapAvgTotal : 0;
        Console.WriteLine($"  [加速比] Cold->Warm: {(warmAvgTotal > 0 ? cold.Timings.TotalMs / warmAvgTotal : 0):0.0}x | Warm->Snapshot: {warmToSnap:0.0}x | Cold->Snapshot: {coldToSnap:0.0}x");
        Console.WriteLine(new string('=', 80));
        return 0;
    }

    private static object FormatTimingsJson(ScanTimings t) => new
    {
        processMs = Math.Round(t.ProcessMs, 3),
        dbMs = Math.Round(t.DbMs, 3),
        fsMs = Math.Round(t.FsMs, 3),
        relationMs = Math.Round(t.RelationMs, 3),
        reuseMs = Math.Round(t.ReuseMs, 3),
        totalMs = Math.Round(t.TotalMs, 3),
        fromMemorySnapshot = t.FromMemorySnapshot
    };

    internal static string BuildHelpText(bool en)
    {
        bool linux = OperatingSystem.IsLinux();
        if (en)
        {
            string usageEn = linux ? "antigravity-cleaner [options]" :
                "AntigravityCleaner.exe                    Launch desktop GUI (WPF)" + Environment.NewLine +
                "  AntigravityCleaner.exe [options]          Run in CLI mode";
            return $"""
                AntigravityCleaner {AppVersion} — Safe local storage cleaner for Google Antigravity Desktop & AGY CLI

                Usage:
                  {usageEn}

                Common options:
                  --dry-run                   Read-only scan and preview report (default safe mode)
                  --json                      Machine-readable JSON summary (includes stage timings)
                  --benchmark                 Read-only benchmark (1 cold + 3 warm + 5 snapshot passes)
                  --apply                     Execute cleanup (interactive confirmation or --yes)
                  -y, --yes                   Skip interactive confirmation with --apply
                  --recycle-bin               Move to {(linux ? "FreeDesktop Trash" : "Windows Recycle Bin")} (default)
                  --permanent                 Explicitly delete permanently (cannot be restored)
                  --self-test                 Run isolated path fence, link, index, and delete self-tests
                  --auto                      Silent scheduled check mode ({(linux ? "systemd --user" : "Windows Task Scheduler")})
                  --install-task              Register or update scheduled auto-clean task
                  --uninstall-task            Remove scheduled auto-clean task
                  --lang en|zh                Override CLI output language (default: system UI language)
                  -h, --help                  Show this help message
                  -v, --version               Print version number

                Scope & threshold options:
                  --profile desktop|cli       Select Antigravity Desktop or AGY CLI (default: desktop)
                  --idle-days <N>             Idle days for finished subchats (1 to 365, default: 7)
                  --observe-minutes <N>       Foreground read-only index observation (1 to 1440 min)
                  --audit                     Read-only storage & index audit (redacted JSON)
                  --inspect-interrupted       Inspect interrupted paths & indexes without deleting
                  --ack-interrupted           Archive interruption record & unlock without resuming
                  --verify-id <UUID>          Read-only verification for specific chat UUID (repeatable)
                  --only-id <UUID>            Restrict to exact subchat UUID set for one --deleted-root
                  --deleted-root <UUID>       Confirm removed parent chat UUID for early cleanup
                  --include-legacy            Include stale legacy gemini AppData directory
                  --interval-days <D>         Auto-clean interval in days (default: 7)
                  --legacy-days <D>           Legacy directory inactivity threshold in days (default: 5)
                  --grace-minutes <M>         Active grace window when client runs (default: 15)
                  --no-archived               Skip orphaned deleted-root branches (archived stays kept)
                  --no-subagents              Skip idle subagents under active chats
                  --no-orphans                Skip runtime leftovers, locks, and crash logs
                  --no-updater                Skip stale updater installers
                  --no-legacy                 Skip legacy AppData directory
                  --no-caches                 Skip browser/Electron caches
                  --no-vacuum                 Skip all chats & SQLite index updates
                  --no-notify                 Silence all desktop notifications
                  --notify-errors-only        Notify only on interruption locks or real errors
                  --clean-active-scratch      [Opt-in] Clean brain/<id>/scratch for active main chats
                  --clean-global-scratch      [Opt-in] Clean top-level {(linux ? ".gemini/antigravity/scratch" : @".gemini\antigravity\scratch")}
                """;
        }
        string usage = linux ? "antigravity-cleaner [选项]" :
            "AntigravityCleaner.exe                    启动图形界面 (WPF)" + Environment.NewLine +
            "  AntigravityCleaner.exe [选项]             以命令行模式运行";
        return $"""
            AntigravityCleaner {AppVersion} — Antigravity (反重力) 原生安全垃圾清理工具

            用法:
              {usage}

            常用选项:
              --dry-run                   仅扫描并输出预计清理报告（默认安全模式，不删除文件）
              --json                      以机器可读 JSON 格式输出扫描摘要（含 timings 分阶段耗时）
              --benchmark                 运行只读性能基准测试（1次冷扫 + 3次热扫 + 5次内存快照重算）
              --apply                     执行清理（需配合交互确认或 --yes）
              -y, --yes                   配合 --apply 跳过交互确认
              --recycle-bin               移入 {(linux ? "FreeDesktop" : "Windows")} 回收站（默认，清空后才释放空间）
              --permanent                 明确选择永久删除，无法撤销
              --self-test                 运行路径围栏、索引保护、联接点、快照、删除及复扫自检
              --auto                      后台定时巡检模式（供 {(linux ? "systemd --user" : "Windows 计划任务")} 调用）
              --install-task              注册/更新自动清理计划任务
              --uninstall-task            卸载自动清理计划任务
              --lang en|zh                指定命令行输出语言（默认跟随系统语言）
              -h, --help                  显示此帮助信息
              -v, --version               显示版本号

            范围与阈值选项:
              --profile desktop|cli       选择桌面端或 AGY CLI（默认 desktop）
              --idle-days <N>             已结束子会话连续闲置天数（1 至 365，默认 7）
              --observe-minutes <N>       前台限时观测索引变化（1 至 1440 分钟），只更新观测记录
              --audit                     只读盘点应用目录及索引差异，输出脱敏 JSON
              --inspect-interrupted       核对上次中断的路径与索引，不继续删除
              --ack-interrupted           归档中断记录，解除清理锁，不继续删除
              --verify-id <UUID>          只读复核指定会话的文件、SQLite 和辅助索引，可重复指定
              --only-id <UUID>            仅限单个已确认主对话，重复指定全部子 ID，集合不同即停止
              --deleted-root <UUID>       确认原对话已删除，允许提前清理该组，可重复指定
              --include-legacy            手动纳入停用的旧版目录
              --interval-days <D>         自动清理周期天数（默认 7）
              --legacy-days <D>           旧版 gemini 目录停更判定天数（默认 5）
              --grace-minutes <M>         客户端运行时的活跃宽限分钟数（默认 15）
              --no-archived               兼容旧参数，归档始终保护，跳过已删除分支
              --no-subagents              跳过未归档会话的空闲子智能体
              --no-orphans                跳过孤儿文件与死锁清理
              --no-updater                跳过更新器安装包
              --no-legacy                 跳过旧版目录
              --no-caches                 跳过浏览器纯缓存
              --no-vacuum                 保留所有会话与索引，仅处理其他选中范围
              --no-notify                 完全静默，关闭所有系统通知
              --notify-errors-only        静默成功提示，仅在中断锁/索引异常/失败时发出系统提醒
              --clean-active-scratch      [可选] 清理未归档主会话的 brain/<id>/scratch
              --clean-global-scratch      [可选] 清理顶层 {(linux ? ".gemini/antigravity/scratch" : @".gemini\antigravity\scratch")}
            """;
    }

    private static void PrintCliJson(ScanResult scan, CleanupOptions opts, ApplyResult? applyRes)
    {
        var categorySummaries = Enum.GetValues<CleanupCategory>()
            .Select(cat =>
            {
                var acts = scan.Actions.Where(a => a.Category == cat).ToList();
                return new
                {
                    category = cat.ToString(),
                    sizeBytes = acts.Sum(a => a.SizeBytes),
                    formattedSize = Formatters.FormatSize(acts.Sum(a => a.SizeBytes)),
                    itemCount = acts.Count,
                    fileCount = acts.Sum(a => a.FileCount),
                    convCount = acts.Where(a => !string.IsNullOrEmpty(a.ConvId))
                                    .Select(a => a.ConvId!)
                                    .Distinct(StringComparer.OrdinalIgnoreCase)
                                    .Count()
                };
            })
            .Where(c => c.itemCount > 0 || c.sizeBytes > 0)
            .ToList();

        var payload = new
        {
            version = AppVersion,
            scanDurationMs = Math.Round(scan.ScanDurationMs, 2),
            profile = scan.Profile == ClientProfile.AgyCli ? "cli" : "desktop",
            peerReadLimited = scan.PeerReadLimited,
            timings = FormatTimingsJson(scan.Timings),
            isAntigravityRunning = scan.IsAntigravityRunning,
            runningProcesses = scan.RunningProcesses,
            dbLoadFailed = scan.DbLoadFailed,
            dbLoadError = scan.DbLoadError,
            hasUnverifiedIndexedRefs = scan.HasUnverifiedIndexedRefs,
            unverifiedIndexedRefsError = scan.UnverifiedIndexedRefsError,
            options = new
            {
                idleDays = opts.IdleDays,
                useRecycleBin = opts.UseRecycleBin,
                includeDeletedTrees = opts.IncludeDeletedTrees,
                includeSubagents = opts.IncludeSubagents,
                includeOrphans = opts.IncludeOrphans,
                includeUpdater = opts.IncludeUpdater,
                includeLegacy = opts.IncludeLegacy,
                includeCaches = opts.IncludeCaches,
                includeVacuum = opts.IncludeVacuum,
                cleanActiveScratch = opts.CleanActiveScratch,
                cleanGlobalScratch = opts.CleanGlobalScratch
            },
            summary = new
            {
                totalReclaimableBytes = scan.TotalReclaimableBytes,
                totalReclaimableFormatted = Formatters.FormatSize(scan.TotalReclaimableBytes),
                totalActions = scan.Actions.Count,
                totalFiles = scan.TotalFiles,
                protectedActiveUsers = scan.ProtectedActiveUsers.Count,
                keptReusedSubagents = scan.KeptReusedSubagents.Count,
                whitelistedPrefixes = scan.WhitelistedPrefixes.Count,
                activeProtectedTotalBytes = scan.ActiveProtectedTotalBytes,
                dbFreelistBytes = scan.DbFreelistBytes
            },
            categories = categorySummaries,
            interrupted = scan.Interrupted,
            historyUnavailable = scan.HistoryUnavailable,
            usedIndexSnapshot = scan.UsedIndexSnapshot,
            workflows = scan.Workflows,
            missingRoots = scan.MissingRoots,
            actions = scan.Actions.Select(a => new
            {
                category = a.Category.ToString(),
                kind = a.Kind.ToString(),
                targetPath = a.TargetPath,
                sizeBytes = a.SizeBytes,
                fileCount = a.FileCount,
                reason = a.Reason,
                convId = a.ConvId,
                requiresOffline = a.RequiresOffline
            }),
            protectedActiveUsers = scan.ProtectedActiveUsers.Select(p => new
            {
                shortId = p.ShortId,
                fullId = p.FullId,
                badge = p.Badge,
                title = p.Title,
                detail = p.Detail,
                sizeBytes = p.SizeBytes,
                isWhitelisted = p.IsWhitelisted
            }),
            keptReusedSubagents = scan.KeptReusedSubagents.Select(p => new
            {
                shortId = p.ShortId,
                fullId = p.FullId,
                badge = p.Badge,
                title = p.Title,
                detail = p.Detail,
                sizeBytes = p.SizeBytes,
                isWhitelisted = p.IsWhitelisted
            }),
            applyResult = applyRes == null ? null : new
            {
                exitCode = applyRes.ExitCode,
                verification = applyRes.Verification,
                okCount = applyRes.OkCount,
                skippedCount = applyRes.SkippedCount,
                failCount = applyRes.FailCount,
                recycledBytes = applyRes.RecycledBytes,
                freedBytes = applyRes.FreedBytes,
                freedFormatted = Formatters.FormatSize(applyRes.FreedBytes),
                backupPath = applyRes.BackupPath,
                indexBackup = new
                {
                    status = applyRes.IndexBackup.Status.ToString(),
                    plannedFiles = applyRes.IndexBackup.PlannedItems,
                    verifiedFiles = applyRes.IndexBackup.VerifiedBackupItems
                },
                logPath = applyRes.LogPath
            }
        };

        var jsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };
        Console.WriteLine(JsonSerializer.Serialize(payload, jsonOpts));
    }

    private static void PrintCliReport(ScanResult scan, CleanupOptions opts, bool en = false)
    {
        string delMode = en ? (opts.UseRecycleBin ? "Recycle Bin/Trash" : "Permanent") : (opts.UseRecycleBin ? "回收站" : "永久删除");
        string timeLabel = scan.ScanDurationMs < 10.0 ? $"{scan.ScanDurationMs:0.00} ms" : $"{scan.ScanDurationMs:0.0} ms";
        Console.WriteLine(new string('=', 76));
        if (en)
        {
            Console.WriteLine($"  AntigravityCleaner {AppVersion} | Scan {timeLabel} | Idle >= {opts.IdleDays}d | Mode: {delMode}");
            Console.WriteLine($"  Timings: Process {scan.Timings.ProcessMs:0.0} ms · DB {scan.Timings.DbMs:0.0} ms · Disk {scan.Timings.FsMs:0.0} ms");
        }
        else
        {
            Console.WriteLine($"  AntigravityCleaner {AppVersion} (.NET 原生版) | 扫描 {timeLabel} | 闲置满 {opts.IdleDays} 天 | 模式:{delMode}");
            Console.WriteLine($"  耗时分布: 进程 {scan.Timings.ProcessMs:0.0} ms · 索引库 {scan.Timings.DbMs:0.0} ms · 磁盘 {scan.Timings.FsMs:0.0} ms");
        }
        Console.WriteLine(new string('=', 76));
        if (scan.DbLoadFailed)
            Console.WriteLine(en ? $"[Safety lock] Index load failed ({scan.DbLoadError}); chats and SQLite kept."
                : $"[安全锁定] 汇总库读取失败（{scan.DbLoadError}），已保留会话、工作区与 SQLite 索引。");
        if (scan.HasUnverifiedIndexedRefs)
            Console.WriteLine(en ? $"[Safety lock] Unverified chat references ({scan.UnverifiedIndexedRefsError}); chat cleanup paused."
                : $"[安全锁定] 存在未核实引用的会话库（{scan.UnverifiedIndexedRefsError}），已暂停会话清理。");
        if (scan.IsAntigravityRunning)
            Console.WriteLine(en ? $"[Client running] Detected {scan.RunningProcesses.Count} active process(es). Quit client before applying."
                : $"[运行态] 检测到反重力运行中（{scan.RunningProcesses.Count} 进程），正式清理请先关闭客户端。");
        else
            Console.WriteLine(en ? "[Client closed] Ready for full offline cleanup & SQLite VACUUM."
                : "[运行态] 反重力已关闭，可执行完整离线清理与 SQLite VACUUM。");

        Console.WriteLine(new string('-', 76));
        if (scan.Interrupted)
            Console.WriteLine(en ? "[Safety lock] Last cleanup interrupted. Run --inspect-interrupted first."
                : "[安全锁定] 上次清理中断，请使用 --inspect-interrupted");
        var wf = scan.Workflows;
        Console.WriteLine(en
            ? $"[Workflows] Verified {wf.Verified} · Unverified {wf.Unverified} · Pending confirmation {wf.PendingConfirmation} · Selected {wf.Selected}"
            : $"[工作流] 已核实归属 {wf.Verified} · 未核实归属 {wf.Unverified} · 待确认删除 {wf.PendingConfirmation} · 已列入清单 {wf.Selected}");
        if (scan.PeerReadLimited)
            Console.WriteLine(en ? "Some records on the peer client are unreadable; known sessions are protected."
                : "另一端的部分记录无法读取，已保护能识别的会话。");
        foreach (var group in scan.MissingRoots)
        {
            var hint = group.WorkflowCount == 0 ? ""
                : (en ? $" · {group.WorkflowCount} workflows (steps {string.Join(", ", group.WorkflowSteps)})"
                    : $" · 工作流 {group.WorkflowCount} 个（步骤 {string.Join("、", group.WorkflowSteps)}）");
            var status = en
                ? (group.ConfirmedThisScan ? "selected for early cleanup" : $"under {opts.IdleDays}d idle, opt-in early cleanup")
                : (group.ConfirmedThisScan ? "已选提前清理" : $"闲置不满 {opts.IdleDays} 天，可提前清理");
            Console.WriteLine(en
                ? $"[Removed parent] {group.RootId} · {group.Children} subchats · {Formatters.FormatSize(group.Bytes)}{hint} · {status}"
                : $"[缺失主对话] {group.RootId} · {group.Children} 个子会话 · {Formatters.FormatSize(group.Bytes)}{hint} · {status}");
        }
        var names = en
            ? new Dictionary<CleanupCategory, string>
            {
                [CleanupCategory.DeletedTrees] = "1. Orphaned subchats (parent gone)",
                [CleanupCategory.IdleSubagents] = "2. Finished idle subagents",
                [CleanupCategory.OrphansAndLocks] = "3. Runtime leftovers & crash logs",
                [CleanupCategory.UpdaterInstallers] = "4. Stale updater installers",
                [CleanupCategory.LegacyGeminiAppData] = "5. Legacy AppData\\Roaming\\gemini",
                [CleanupCategory.SafeBrowserCaches] = "6. Electron & browser caches (keeps logins)",
                [CleanupCategory.SqliteVacuum] = "7. SQLite index cleanup & VACUUM",
                [CleanupCategory.OptInActiveScratch] = "8. [Opt-in] Active chat scratch",
                [CleanupCategory.OptInGlobalScratch] = "9. [Opt-in] Global scratch"
            }
            : new Dictionary<CleanupCategory, string>
            {
                [CleanupCategory.DeletedTrees] = "1. 原对话已消失的子会话",
                [CleanupCategory.IdleSubagents] = "2. 已结束的闲置子智能体",
                [CleanupCategory.OrphansAndLocks] = "3. 运行残留和崩溃日志",
                [CleanupCategory.UpdaterInstallers] = "4. 自动更新器残留安装包",
                [CleanupCategory.LegacyGeminiAppData] = "5. 停更旧版目录 (AppData\\Roaming\\gemini)",
                [CleanupCategory.SafeBrowserCaches] = "6. Electron & 内置浏览器纯缓存（留登录态）",
                [CleanupCategory.SqliteVacuum] = "7. 汇总库索引清理与 VACUUM 压缩",
                [CleanupCategory.OptInActiveScratch] = "8. [可选] 未归档主会话 scratch",
                [CleanupCategory.OptInGlobalScratch] = "9. [可选] 顶层默认 scratch"
            };

        foreach (var kv in names)
        {
            var acts = scan.Actions.Where(a => a.Category == kv.Key).ToList();
            if (acts.Count == 0) continue;
            long sz = acts.Sum(a => a.SizeBytes);
            int fc = acts.Sum(a => a.FileCount);
            int cc = acts.Where(a => !string.IsNullOrEmpty(a.ConvId)).Select(a => a.ConvId!).Distinct().Count();
            string cNote = cc > 0 ? (en ? $", {cc} chats" : $"，{cc} 会话") : "";
            Console.WriteLine(en
                ? $"  {kv.Value,-44} {Formatters.FormatSize(sz),10}  ({acts.Count} items / {fc:N0} files{cNote})"
                : $"  {kv.Value,-40} {Formatters.FormatSize(sz),10}  ({acts.Count} 项 / {fc:N0} 文件{cNote})");
        }

        Console.WriteLine(new string('-', 76));
        Console.WriteLine(en
            ? $"  Selected total: {Formatters.FormatSize(scan.TotalReclaimableBytes)} ({scan.Actions.Count} items / {scan.TotalFiles:N0} files)"
            : $"  本次选中总计：{Formatters.FormatSize(scan.TotalReclaimableBytes)} （{scan.Actions.Count} 项 / {scan.TotalFiles:N0} 文件）");
        Console.WriteLine(en
            ? $"  Protected main chats: {scan.ProtectedActiveUsers.Count} | Kept subagents: {scan.KeptReusedSubagents.Count}"
            : $"  受保护主对话：{scan.ProtectedActiveUsers.Count} 个 | 保留子智能体：{scan.KeptReusedSubagents.Count} 个");
        foreach (var k in scan.KeptReusedSubagents.OrderByDescending(x => x.SizeBytes))
            Console.WriteLine(en
                ? $"    [Kept] {k.ShortId} {k.FormattedSize,9} | {k.Badge} | {k.Title} ({k.Detail})"
                : $"    [保留] {k.ShortId} {k.FormattedSize,9} | {k.Badge} | {k.Title} ({k.Detail})");
        Console.WriteLine(new string('=', 76));
    }
}
