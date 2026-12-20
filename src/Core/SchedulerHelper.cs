using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AntigravityCleaner;

public sealed class SchedulerState
{
    public double LastFullCleanTs { get; set; }
    public string LastFullCleanAt { get; set; } = "";
    public long LastFreedBytes { get; set; }
    public double LastPartialCleanTs { get; set; }
    public double LastRemindTs { get; set; }
    public double LastObserveTs { get; set; }
    public double LastErrorAlertTs { get; set; }
    public string LastRunStatus { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public bool StateUnreadable { get; init; }
}

public sealed class ScheduledTaskStatus
{
    public bool Installed { get; set; }
    public string State { get; set; } = "未注册";
    public string ExecutePath { get; set; } = "";
    public string Arguments { get; set; } = "";
    public bool PointsToCurrentExe { get; set; }
    public int IntervalDays { get; set; } = 7;
    public int IdleDays { get; set; } = 7;
    public bool UseRecycleBin { get; set; } = true;
}

public static partial class SchedulerHelper
{
    public const string TaskName = "AntigravityAutoCleaner";
    private static string StateFile(string selfDir) => Path.Combine(selfDir, "state.json");

    public static SchedulerState LoadState(string selfDir) => ReadState(selfDir) ?? new SchedulerState { StateUnreadable = true };

    private static SchedulerState? ReadState(string selfDir)
    {
        string path = StateFile(selfDir);
        try
        {
            SafeDeleter.CheckAncestors(path);
            if (!SafeDeleter.TryAttributes(path, out _)) return new SchedulerState();
            if (new FileInfo(path).Length > 65536) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (!doc.RootElement.TryGetProperty(nameof(SchedulerState.LastFullCleanTs), out _)) return null;
            var state = doc.Deserialize<SchedulerState>();
            return state is { LastFullCleanTs: >= 0, LastObserveTs: >= 0, LastPartialCleanTs: >= 0, LastErrorAlertTs: >= 0, LastRemindTs: >= 0 }
                && double.IsFinite(state.LastFullCleanTs) && double.IsFinite(state.LastObserveTs)
                && double.IsFinite(state.LastPartialCleanTs)
                && double.IsFinite(state.LastErrorAlertTs) && double.IsFinite(state.LastRemindTs) ? state : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return null; }
    }

    public static void SaveState(string selfDir, SchedulerState state)
    {
        try
        {
            var opts = new JsonSerializerOptions { WriteIndented = true };
            string file = StateFile(selfDir);
            SafeDeleter.CheckAncestors(file);
            string staged = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(staged, JsonSerializer.Serialize(state, opts), new UTF8Encoding(false));
                File.Move(staged, file, true);
            }
            finally { if (File.Exists(staged)) File.Delete(staged); }
        }
        catch { }
    }

    public static void RecordFullClean(string selfDir, long freedBytes, double? now = null)
    {
        var st = ReadState(selfDir);
        if (st == null) return;
        st.LastFullCleanTs = now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        st.LastFullCleanAt = DateTimeOffset.FromUnixTimeSeconds((long)st.LastFullCleanTs).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
        st.LastFreedBytes = freedBytes;
        st.LastRunStatus = "full_clean_ok";
        SaveState(selfDir, st);
    }

    public static void AppendSchedulerLog(string selfDir, string line)
    {
        try
        {
            string logDir = Path.Combine(selfDir, "logs");
            Directory.CreateDirectory(logDir);
            string p = Path.Combine(logDir, "auto_scheduler.log");
            var lines = File.Exists(p) ? File.ReadAllLines(p, Encoding.UTF8).ToList() : [];
            lines.Add($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}");
            if (lines.Count > 200) lines = lines.Skip(lines.Count - 200).ToList();
            File.WriteAllLines(p, lines, Encoding.UTF8);
        }
        catch { }
    }

    public static int RunAutoMode(CleanupOptions opts)
        => RunAutoMode(opts, engineOverride: null, nowOverride: null, notifyOverride: null);

    internal static int RunAutoMode(
        CleanupOptions opts,
        CleanerEngine? engineOverride,
        double? nowOverride,
        Action<string, string>? notifyOverride,
        CleanerEngine? cliEngineOverride = null)
    {
        CleanupOptions AutoOptions(bool cli) => new()
        {
            IdleDays = opts.IdleDays,
            GraceMinutes = opts.GraceMinutes,
            UseRecycleBin = opts.UseRecycleBin,
            IncludeDeletedTrees = opts.IncludeDeletedTrees,
            IncludeSubagents = opts.IncludeSubagents,
            IncludeOrphans = opts.IncludeOrphans,
            IncludeUpdater = !cli && opts.IncludeUpdater,
            IncludeLegacy = false,
            IncludeCaches = !cli && opts.IncludeCaches,
            IncludeVacuum = opts.IncludeVacuum,
            CleanActiveScratch = false,
            CleanGlobalScratch = false,
            AutoMode = true,
            IntervalDays = opts.IntervalDays,
            Notify = opts.Notify,
            NotifyErrorsOnly = opts.NotifyErrorsOnly,
            DryRunCli = opts.DryRunCli
        };
        var engine = engineOverride ?? new CleanerEngine();
        var cli = cliEngineOverride ?? engine.CreateCliEngine();
        CleanerEngine[] clients = Directory.Exists(cli.AgyDir) ? [engine, cli] : [engine];
        double now = nowOverride ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var state = ReadState(engine.SelfDir);
        if (state == null)
        {
            AppendSchedulerLog(engine.SelfDir, "BLOCKED rc=2: 巡检状态不可读，未执行自动清理。");
            if (opts.Notify)
            {
                try
                {
                    string path = Path.Combine(engine.SelfDir, "logs", "state-error.notified");
                    SafeDeleter.CheckAncestors(path);
                    if (!File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) >= TimeSpan.FromDays(1))
                    {
                        File.WriteAllText(path, "");
                        (notifyOverride ?? ShowBalloon)("自动巡检暂停", "无法读取巡检记录。检查 state.json 后再试，未清理文件。");
                    }
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException) { }
            }
            return 2;
        }
        double intervalSec = opts.IntervalDays * 86400.0;
        double elapsedDays = state.LastFullCleanTs > 0 ? (now - state.LastFullCleanTs) / 86400.0 : 999.0;
        var notify = notifyOverride ?? ShowBalloon;
        bool allowSuccessNotify = opts.Notify && !opts.NotifyErrorsOnly;

        void AlertError(string title, string message)
        {
            if (!opts.Notify || (now - state.LastErrorAlertTs) < 86400.0) return;
            state.LastErrorAlertTs = now;
            SaveState(engine.SelfDir, state);
            notify(title, message);
        }

        // Always enforce interrupted-batch lock BEFORE the SKIP window check so manual
        // interruptions are surfaced promptly with rc=2 regardless of observation recency.
        try
        {
            foreach (var client in clients)
            {
                SafeDeleter.CheckAncestors(client.MarkerPath);
                if (!SafeDeleter.TryAttributes(client.MarkerPath, out _)) continue;
                string name = client == cli ? "[CLI] " : "";
                AppendSchedulerLog(engine.SelfDir, $"{name}BLOCKED rc=2: 上次清理中断，已暂停自动清理。");
                AlertError("自动巡检暂停", $"{name}上次清理中断，请打开清理器核对并解除锁定。");
                return 2;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppendSchedulerLog(engine.SelfDir, $"BLOCKED rc=2: 无法核验中断锁状态（{ex.Message}），已暂停自动清理。");
            AlertError("自动巡检暂停", $"无法核验中断锁状态（{ex.Message}），未清理任何文件。");
            return 2;
        }

        if (state.LastFullCleanTs > 0 && (now - state.LastFullCleanTs) < intervalSec)
        {
            if ((now - state.LastObserveTs) >= 86400.0)
            {
                ScanResult obs;
                try
                {
                    obs = engine.ObserveOnly();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    AppendSchedulerLog(engine.SelfDir, $"BLOCKED rc=2: 每日只读观测失败（{ex.Message}），已跳过。");
                    AlertError("归属观测暂停", $"无法完成每日只读观测（{ex.Message}），未清理任何文件。");
                    return 2;
                }
                bool incomplete = obs.ObservationLimited;
                if (!incomplete) state.LastObserveTs = now;
                SaveState(engine.SelfDir, state);
                int observedGone = obs.MissingRoots.Count(g => g.Observation is "disappeared" or "absent-again");
                AppendSchedulerLog(engine.SelfDir,
                    $"OBSERVE: 距上次全量清理仅 {elapsedDays:0.00} 天（周期 {opts.IntervalDays:0.#} 天），{(incomplete ? "观测未完成" : "已刷新归属观测")}（missing={obs.MissingRoots.Count} observed_gone={observedGone} db_failed={obs.DbLoadFailed} interrupted={obs.Interrupted}）。");
                if (obs.Interrupted)
                {
                    AlertError("反重力清理器已安全锁定", "发现未完成的上次清理记录，自动巡检已暂停。请打开清理器核对并解除锁定。");
                    return 2;
                }
                if (incomplete && !obs.IsAntigravityRunning)
                    AlertError("归属观测未完成", "索引或观测记录不可用，已保留全部会话。下次巡检会重试。");
            }
            else
            {
                AppendSchedulerLog(engine.SelfDir, $"SKIP: 距上次全量清理仅 {elapsedDays:0.00} 天（周期 {opts.IntervalDays:0.#} 天），跳过。");
            }
            return 0;
        }

        long freed = 0, recycled = 0;
        bool deferred = false;
        int rc = 0;
        foreach (var client in clients)
        {
            bool isCli = client == cli;
            var options = AutoOptions(isCli);
            string tag = isCli ? "[CLI] " : "";
            void Log(string line) => AppendSchedulerLog(engine.SelfDir, tag + line);
            try
            {
                if (isCli && client.LiveClients().Count > 0)
                {
                    deferred = true;
                    Log("DEFERRED: AGY CLI 运行中，下次巡检再试。");
                    continue;
                }
                var scan = client.ScanUncached(options, persistHistory: true);
                if (scan.Interrupted)
                {
                    Log("BLOCKED rc=2: 上次清理中断。");
                    AlertError("自动巡检暂停", $"{tag}请打开清理器核对上次清理。");
                    return 2;
                }
                if (!isCli && !scan.ObservationLimited)
                {
                    state.LastObserveTs = now;
                    SaveState(engine.SelfDir, state);
                }
                bool running = scan.IsAntigravityRunning;
                deferred |= running;
                if (running && (isCli || now - state.LastPartialCleanTs < 86400))
                {
                    Log("DEFERRED: 客户端运行中，下次巡检再试。");
                    continue;
                }

                var res = client.Apply(scan, options, unlockedOnly: running);
                if (running)
                {
                    state.LastPartialCleanTs = now;
                    state.LastRunStatus = "deferred_app_running";
                    SaveState(engine.SelfDir, state);
                }
                int resultCode = res.ExitCode;
                if (resultCode == 0 && !running && (scan.DbLoadFailed || scan.HasUnverifiedIndexedRefs
                    || res.Completion != CleanupCompletion.Complete)) resultCode = 1;
                string mode = opts.UseRecycleBin ? "recycle_bin" : "permanent";
                string kind = running ? "DEFERRED_PARTIAL" : "FULL_CLEAN";
                Log($"{kind} workflow_verified={scan.Workflows.Verified} workflow_pending={scan.Workflows.PendingConfirmation} "
                    + $"rc={resultCode} mode={mode} db_failed={scan.DbLoadFailed} unverified_refs={scan.HasUnverifiedIndexedRefs} "
                    + $"ok={res.OkCount} recycled={Formatters.FormatSize(res.RecycledBytes)} freed={Formatters.FormatSize(res.FreedBytes)} "
                    + $"verify={res.Verification?.Summary ?? "未执行"} kept_reused={scan.KeptReusedSubagents.Count}");
                if (SafeDeleter.TryAttributes(client.MarkerPath, out _))
                {
                    Log("BLOCKED rc=2: 本轮清理中断。");
                    AlertError("自动巡检暂停", $"{tag}清理中断，请打开清理器核对。");
                    return 2;
                }
                if (resultCode != 0)
                {
                    rc = resultCode;
                    if (res.ExitCode != 0 || res.Completion != CleanupCompletion.CompleteWithUnrelatedLimitations)
                        AlertError("自动清理需检查", $"{tag}清理或复查未完成，请查看日志。");
                    continue;
                }
                freed += res.FreedBytes;
                recycled += res.RecycledBytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Log($"BLOCKED rc=2: 巡检失败（{ex.Message}）。");
                AlertError("自动巡检暂停", $"{tag}巡检失败，请查看日志。");
                return 2;
            }
        }
        if (rc != 0 || deferred) return rc;

        RecordFullClean(engine.SelfDir, freed, now);
        if (allowSuccessNotify && recycled + freed >= 1024 * 1024)
            notify($"反重力 {opts.IntervalDays:0.#} 天自动清理完成", recycled > 0
                ? $"已移入回收站 {Formatters.FormatSize(recycled)}，预计释放 {Formatters.FormatSize(freed)}。"
                : $"已永久清理并释放 {Formatters.FormatSize(freed)}。");
        return 0;
    }

    private static bool CheckPointsToCurrentExe(string executePath)
    {
        try
        {
            string curExe = Path.GetFullPath(Environment.ProcessPath ?? "");
            string taskExe = executePath.Trim().Trim('"');
            return !string.IsNullOrEmpty(taskExe)
                   && !string.IsNullOrEmpty(curExe)
                   && Path.GetFullPath(taskExe).Equals(curExe, PlatformPaths.PathComparison);
        }
        catch
        {
            return false;
        }
    }

    public static void ShowBalloon(string title, string message)
    {
        if (OperatingSystem.IsLinux()) NotifyLinux(title, message);
        else ShowBalloonWindows(title, message);
    }

    public static ScheduledTaskStatus QueryTaskStatus() =>
        OperatingSystem.IsLinux() ? QueryLinuxTask() : QueryTaskStatusWindows();

    public static (bool Ok, string Message) InstallOrUpdateTask(int intervalDays, int idleDays, bool useRecycleBin = true, bool notify = true) =>
        OperatingSystem.IsLinux() ? UpdateLinuxTask(true, intervalDays, idleDays, useRecycleBin, notify)
            : InstallOrUpdateTaskWindows(intervalDays, idleDays, useRecycleBin, notify);

    public static (bool Ok, string Message) UninstallTask() =>
        OperatingSystem.IsLinux() ? UpdateLinuxTask(false) : UninstallTaskWindows();

    public static void ParseTaskArguments(string arguments, ScheduledTaskStatus status)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return;
        var tokens = arguments.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            string tok = tokens[i];
            if (tok.Equals("--interval-days", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Length)
            {
                if (double.TryParse(tokens[++i], CultureInfo.InvariantCulture, out double d))
                    status.IntervalDays = Math.Max(1, (int)Math.Round(d));
            }
            else if (tok.StartsWith("--interval-days=", StringComparison.OrdinalIgnoreCase))
            {
                if (double.TryParse(tok["--interval-days=".Length..], CultureInfo.InvariantCulture, out double d))
                    status.IntervalDays = Math.Max(1, (int)Math.Round(d));
            }
            else if ((tok.Equals("--idle-days", StringComparison.OrdinalIgnoreCase)
                || tok.Equals("--reuse-expire-days", StringComparison.OrdinalIgnoreCase)) && i + 1 < tokens.Length)
            {
                if (int.TryParse(tokens[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m))
                    status.IdleDays = Math.Clamp(m, 1, 365);
            }
            else if (tok.StartsWith("--idle-days=", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(tok["--idle-days=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m))
                    status.IdleDays = Math.Clamp(m, 1, 365);
            }
            else if (tok.StartsWith("--reuse-expire-days=", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(tok["--reuse-expire-days=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m))
                    status.IdleDays = Math.Clamp(m, 1, 365);
            }
            else if (tok.Equals("--permanent", StringComparison.OrdinalIgnoreCase))
            {
                status.UseRecycleBin = false;
            }
            else if (tok.Equals("--recycle-bin", StringComparison.OrdinalIgnoreCase))
            {
                status.UseRecycleBin = true;
            }
        }
    }
}
