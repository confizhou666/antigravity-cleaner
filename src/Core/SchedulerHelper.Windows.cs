using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;

namespace AntigravityCleaner;

public static partial class SchedulerHelper
{
    private static readonly Lazy<Type?> ScheduleServiceComType = new(() =>
        OperatingSystem.IsWindows() ? Type.GetTypeFromProgID("Schedule.Service") : null);

    private static void ShowBalloonWindows(string title, string message)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("当前平台尚未实现系统提醒。");
        try
        {
            string titleXml = (SecurityElement.Escape(title ?? "") ?? "").Replace("'", "''");
            string msgXml = (SecurityElement.Escape(message ?? "") ?? "").Replace("'", "''");
            string script = $$"""
                try {
                    [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] | Out-Null
                    [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime] | Out-Null
                    $xml = New-Object Windows.Data.Xml.Dom.XmlDocument
                    $xml.LoadXml('<toast><visual><binding template="ToastText02"><text id="1">{{titleXml}}</text><text id="2">{{msgXml}}</text></binding></visual></toast>')
                    $toast = New-Object Windows.UI.Notifications.ToastNotification $xml
                    $appId = '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe'
                    [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId).Show($toast)
                } catch { }
                """;
            RunHiddenPowerShell(script, timeoutMs: 6000);
        }
        catch
        {
            // Graceful no-op fallback if WinRT Toast is unavailable
        }
    }

    private static ScheduledTaskStatus QueryTaskStatusWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("当前平台尚未实现计划任务。");
        var st = new ScheduledTaskStatus();
        if (TryQueryTaskStatusCom(st))
            return st;

        // Graceful fallback to PowerShell only if Windows Task Scheduler COM is unavailable
        return QueryTaskStatusPowerShellFallback();
    }

    private static bool TryQueryTaskStatusCom(ScheduledTaskStatus st)
    {
        object? svc = null;
        object? folder = null;
        object? task = null;
        object? def = null;
        object? actions = null;
        object? act1 = null;

        try
        {
            Type? svcType = ScheduleServiceComType.Value;
            if (svcType == null) return false;

            svc = Activator.CreateInstance(svcType);
            if (svc == null) return false;

            svcType.InvokeMember("Connect", BindingFlags.InvokeMethod, null, svc, null);
            folder = svcType.InvokeMember("GetFolder", BindingFlags.InvokeMethod, null, svc, ["\\"]);
            if (folder == null) return false;

            try
            {
                task = folder.GetType().InvokeMember("GetTask", BindingFlags.InvokeMethod, null, folder, [TaskName]);
            }
            catch (TargetInvocationException tie) when (IsComTaskNotFound(tie.InnerException))
            {
                return true;
            }
            catch (FileNotFoundException)
            {
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }

            if (task == null) return true;

            int stateCode = Convert.ToInt32(GetComProperty(task, "State") ?? 0);
            st.Installed = true;
            st.State = stateCode switch
            {
                1 => "Disabled",
                2 => "Queued",
                3 => "Ready",
                4 => "Running",
                _ => "Unknown"
            };

            def = GetComProperty(task, "Definition");
            actions = def != null ? GetComProperty(def, "Actions") : null;
            int count = actions != null ? Convert.ToInt32(GetComProperty(actions, "Count") ?? 0) : 0;
            if (actions != null && count >= 1)
            {
                act1 = actions.GetType().InvokeMember("Item", BindingFlags.GetProperty, null, actions, [1]);
                if (act1 != null)
                {
                    int actType = Convert.ToInt32(GetComProperty(act1, "Type") ?? -1);
                    if (actType == 0) // TASK_ACTION_EXEC
                    {
                        st.ExecutePath = GetComProperty(act1, "Path")?.ToString() ?? "";
                        st.Arguments = GetComProperty(act1, "Arguments")?.ToString() ?? "";
                    }
                }
            }

            ParseTaskArguments(st.Arguments, st);
            st.PointsToCurrentExe = CheckPointsToCurrentExe(st.ExecutePath);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseComObjectSafe(act1);
            ReleaseComObjectSafe(actions);
            ReleaseComObjectSafe(def);
            ReleaseComObjectSafe(task);
            ReleaseComObjectSafe(folder);
            ReleaseComObjectSafe(svc);
        }
    }

    private static object? GetComProperty(object target, string propertyName)
        => target.GetType().InvokeMember(propertyName, BindingFlags.GetProperty, null, target, null);

    private static bool IsComTaskNotFound(Exception? ex)
    {
        if (ex == null) return false;
        if (ex is FileNotFoundException or DirectoryNotFoundException) return true;
        int hr = ex.HResult;
        return hr == unchecked((int)0x80070002) || hr == unchecked((int)0x80070003);
    }

    private static void ReleaseComObjectSafe(object? obj)
    {
        if (OperatingSystem.IsWindows() && obj != null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }

    private static ScheduledTaskStatus QueryTaskStatusPowerShellFallback()
    {
        var st = new ScheduledTaskStatus();
        string script = $$"""
            $t = Get-ScheduledTask -TaskName '{{TaskName}}' -ErrorAction SilentlyContinue
            if ($t) {
                [PSCustomObject]@{
                    State = $t.State.ToString()
                    Execute = $t.Actions[0].Execute
                    Args = $t.Actions[0].Arguments
                } | ConvertTo-Json -Compress
            }
            """;
        var (ok, stdout, _) = RunHiddenPowerShell(script);
        if (!ok || string.IsNullOrWhiteSpace(stdout)) return st;

        try
        {
            using var doc = JsonDocument.Parse(stdout.Trim());
            st.Installed = true;
            st.State = doc.RootElement.GetProperty("State").GetString() ?? "Ready";
            st.ExecutePath = doc.RootElement.GetProperty("Execute").GetString() ?? "";
            st.Arguments = doc.RootElement.GetProperty("Args").GetString() ?? "";
            ParseTaskArguments(st.Arguments, st);
            st.PointsToCurrentExe = CheckPointsToCurrentExe(st.ExecutePath);
        }
        catch { }
        return st;
    }

    private static (bool Ok, string Message) InstallOrUpdateTaskWindows(int intervalDays, int idleDays, bool useRecycleBin = true, bool notify = true)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("当前平台尚未实现计划任务。");
        intervalDays = Math.Max(1, intervalDays);
        idleDays = Math.Clamp(idleDays, 1, 365);

        string exePath = Path.GetFullPath(Environment.ProcessPath ?? throw new InvalidOperationException("无法定位当前 EXE 路径"));
        string workDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
        string exeEsc = exePath.Replace("'", "''");
        string dirEsc = workDir.Replace("'", "''");
        string notifyFlag = notify ? "--notify-errors-only" : "--no-notify";
        string args = $"--auto --interval-days {intervalDays} --idle-days {idleDays} {notifyFlag}"
                      + (useRecycleBin ? " --recycle-bin" : " --permanent");
        string delModeLabel = useRecycleBin ? "移入回收站" : "永久删除";

        string script = $$"""
            $ErrorActionPreference = 'Stop'
            $Action = New-ScheduledTaskAction -Execute '{{exeEsc}}' -Argument '{{args}}' -WorkingDirectory '{{dirEsc}}'
            $T1 = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
            $T1.Delay = 'PT30S'
            $T2 = New-ScheduledTaskTrigger -Daily -At '04:00'
            $Settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 30) -MultipleInstances IgnoreNew
            $Principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Limited
            Register-ScheduledTask -TaskName '{{TaskName}}' -Action $Action -Trigger @($T1, $T2) -Settings $Settings -Principal $Principal -Description '每 {{intervalDays}} 天自动静默清理 Antigravity 已结束且闲置满 {{idleDays}} 天的子智能体、运行残留及缓存（{{delModeLabel}}）。' -Force | Out-Null
            Write-Output 'OK'
            """;

        var (ok, stdout, stderr) = RunHiddenPowerShell(script);
        return ok && stdout.Contains("OK")
            ? (true, $"已注册计划任务 {TaskName}（每 {intervalDays} 天 · 闲置满 {idleDays} 天 · {delModeLabel}）")
            : (false, string.IsNullOrWhiteSpace(stderr) ? "注册失败" : stderr.Trim());
    }

    private static (bool Ok, string Message) UninstallTaskWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("当前平台尚未实现计划任务。");
        string script = $$"""
            $t = Get-ScheduledTask -TaskName '{{TaskName}}' -ErrorAction SilentlyContinue
            if ($t) { Unregister-ScheduledTask -TaskName '{{TaskName}}' -Confirm:$false }
            Write-Output 'OK'
            """;
        var (ok, stdout, stderr) = RunHiddenPowerShell(script);
        return ok && stdout.Contains("OK")
            ? (true, $"已卸载计划任务 {TaskName}")
            : (false, string.IsNullOrWhiteSpace(stderr) ? "卸载失败" : stderr.Trim());
    }

    private static (bool Ok, string Stdout, string Stderr) RunHiddenPowerShell(string script, int timeoutMs = 15000)
    {
        try
        {
            string b64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {b64}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (false, "", "无法启动 PowerShell");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(timeoutMs);
            return (proc.ExitCode == 0, stdout, stderr);
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }
}
