using System.Diagnostics;
using System.IO;

namespace AntigravityCleaner;

public static partial class SchedulerHelper
{
    internal static string? TestSystemdUserDirOverride { get; set; }
    private const string Unit = "antigravity-auto-cleaner";
    private static string UnitDir => TestSystemdUserDirOverride ??
        Path.Combine(PlatformPaths.Xdg("XDG_CONFIG_HOME", ".config"), "systemd", "user");

    private static bool RunLinuxTool(string name, params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(name)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            if (process == null) return false;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (process.WaitForExit(5000)) return process.ExitCode == 0;
            process.Kill();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { }
        return false;
    }

    private static void NotifyLinux(string title, string message)
    {
        try { RunLinuxTool("notify-send", "--", title, message); }
        catch { /* Notifications are optional on headless systems. */ }
    }

    private static ScheduledTaskStatus QueryLinuxTask()
    {
        var status = new ScheduledTaskStatus();
        try
        {
            string service = Path.Combine(UnitDir, Unit + ".service");
            string timer = Path.Combine(UnitDir, Unit + ".timer");
            SafeDeleter.CheckAncestors(service);
            SafeDeleter.CheckAncestors(timer);
            if (!File.Exists(service) || !File.Exists(timer)) return status;
            string? line = File.ReadLines(service).Select(s => s.Trim()).FirstOrDefault(s => s.StartsWith("ExecStart=", StringComparison.Ordinal));
            if (line == null || !File.ReadLines(timer).Any(s => s.Trim() == "[Timer]")) return status;
            int split = line.LastIndexOf(" --auto", StringComparison.Ordinal);
            if (split < 10) return status;
            status.ExecutePath = line[10..split].Trim().Trim('"').Replace("%%", "%").Replace("$$", "$")
                .Replace("\\\"", "\"").Replace("\\\\", "\\");
            status.Arguments = line[(split + 1)..];
            ParseTaskArguments(status.Arguments, status);
            status.PointsToCurrentExe = CheckPointsToCurrentExe(status.ExecutePath);
            status.Installed = true;
            status.State = "已注册";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { status.State = "无法读取用户定时器"; }
        return status;
    }

    internal static string LinuxService(int interval, int idle, bool recycle, bool notify)
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位程序");
        if (exe.Contains('\n') || exe.Contains('\r')) throw new InvalidOperationException("程序路径含换行符");
        exe = exe.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%").Replace("$", "$$");
        string args = $"--auto --interval-days {Math.Max(1, interval)} --idle-days {Math.Clamp(idle, 1, 365)}"
            + (notify ? " --notify-errors-only" : " --no-notify") + (recycle ? " --recycle-bin" : " --permanent");
        return $"[Unit]\nDescription=Antigravity Cleaner\n[Service]\nType=oneshot\nExecStart=\"{exe}\" {args}\n";
    }

    internal const string LinuxTimer = """
        [Unit]
        Description=Antigravity Cleaner
        [Timer]
        OnStartupSec=30s
        OnCalendar=*-*-* 04:00:00
        Persistent=true
        [Install]
        WantedBy=timers.target
        """;

    private static (bool, string) UpdateLinuxTask(bool install, int interval = 7, int idle = 7, bool recycle = true, bool notify = true)
    {
        if (!RunLinuxTool("systemctl", "--user", "show", "--property=Version"))
            return (false, "用户级 systemd 不可用，请先启用用户会话总线。");
        try
        {
            string service = Path.Combine(UnitDir, Unit + ".service");
            string timer = Path.Combine(UnitDir, Unit + ".timer");
            SafeDeleter.CheckAncestors(service);
            SafeDeleter.CheckAncestors(timer);
            if (install)
            {
                Directory.CreateDirectory(UnitDir);
                File.WriteAllText(service, LinuxService(interval, idle, recycle, notify));
                File.WriteAllText(timer, LinuxTimer);
            }
            else
            {
                if (File.Exists(timer) && !RunLinuxTool("systemctl", "--user", "disable", "--now", Unit + ".timer"))
                    return (false, "无法停用用户定时器");
                File.Delete(timer);
                File.Delete(service);
            }
            if (!RunLinuxTool("systemctl", "--user", "daemon-reload")) return (false, "无法重新加载用户定时器");
            if (install && !RunLinuxTool("systemctl", "--user", "enable", "--now", Unit + ".timer"))
                return (false, "无法启用用户定时器");
            return (true, install ? "已注册用户定时器" : "已卸载用户定时器");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { return (false, $"用户定时器更新失败：{ex.Message}"); }
    }
}
