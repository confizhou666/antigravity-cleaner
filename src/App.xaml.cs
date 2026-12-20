using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace AntigravityCleaner;

public partial class App : System.Windows.Application
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    internal static bool SuppressStartupForTests { get; set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (SuppressStartupForTests) return;
        base.OnStartup(e);

        if (e.Args.Length > 0)
        {
            int rc;
            try { rc = RunCli(e.Args); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[失败] {ex.GetBaseException().Message}");
                rc = 1;
            }
            try { Console.Out.Flush(); Console.Error.Flush(); } catch { }
            Shutdown(rc);
            return;
        }

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        var win = new MainWindow();
        MainWindow = win;
        win.Show();
    }

    internal static int RunCli(string[] args, CleanerEngine? engine = null) =>
        CliRunner.Run(args, TryCreateNtfsJunction, engine, () => AttachConsole(-1), CheckUi);

    private static void CheckUi(CleanerEngine engine)
    {
        // Load the real XAML without showing a window or starting its Loaded scan.
        Ui.UiText.ApplyLanguage(false);
        var window = new MainWindow(engine);
        try
        {
            bool defaults = window.ModeRecycleRadio.IsChecked == true && window.PopModeRecycle.IsChecked == true;
            window.ModePermanentRadio.IsChecked = true;
            bool warns = window.ConfirmDeleteModeHint.Text.Contains("永久删除");
            window.ModeRecycleRadio.IsChecked = true;
            bool reviewHidden = window.MissingOverlay.Visibility == System.Windows.Visibility.Collapsed;
            bool interruptedUiReady = window.InspectInterruptedBtn.Visibility == System.Windows.Visibility.Collapsed
                && window.InterruptedOverlay.Visibility == System.Windows.Visibility.Collapsed;
            Ui.ThemeManager.ApplyTheme(true);
            Ui.ThemeManager.ApplyTheme(false);
            SelfTest.Check(defaults && warns && reviewHidden && interruptedUiReady && window.ConfirmDeleteModeHint.Text.Contains("仍占磁盘空间"),
                "WPF 双主题加载及回收、永久删除两种提示切换");
        }
        finally { window.Close(); }
    }

    private static bool TryCreateNtfsJunction(string linkPath, string targetPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(5000);
            return p.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }
}
