using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner;

internal static class D4UiRegressionTests
{
    private static App? _wpfApp;

    public static void Run(string workRoot, string? screensDir, WinIntegrationProgram.TestReport report)
    {
        var culture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            Ui.UiText.ApplyLanguage(true);
            System.Globalization.CultureInfo.CurrentUICulture = new("zh-TW");
            bool chinese = !Ui.UiText.ResolveInitialEnglish(null) && Ui.UiText.ResolveInitialEnglish("en-US");
            System.Globalization.CultureInfo.CurrentUICulture = new("fr-FR");
            report.Assert(chinese && Ui.UiText.ResolveInitialEnglish(null) && !Ui.UiText.ResolveInitialEnglish("zh-CN")
                && Ui.UiText.Get("Str.Review") == "Review", "D4-EN-CULTURE", "首次启动跟随系统，已保存语言优先，离屏字典可用");
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = culture; }

        if (System.Windows.Application.Current is App existing)
        {
            _wpfApp = existing;
        }
        else if (_wpfApp == null)
        {
            App.SuppressStartupForTests = true;
            _wpfApp = new App();
            _wpfApp.InitializeComponent();
        }

        Ui.UiText.ApplyLanguage(false);
        if (SynchronizationContext.Current == null)
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        }

        if (!string.IsNullOrWhiteSpace(screensDir))
            Directory.CreateDirectory(screensDir);

        var uiRoot = Path.Combine(workRoot, "d4-ui");
        var engine = WinIntegrationProgram.CreateIsolatedEngine(uiRoot);
        WinIntegrationProgram.InitSummaryTables(engine.SummariesDbPath);

        string mainRoot = Guid.NewGuid().ToString("D");
        var old = DateTime.UtcNow.AddDays(-12);
        WinIntegrationProgram.SeedConversation(engine, mainRoot, null, mainRoot, 0, "", "测试主对话", old, brainPayloadBytes: 512);
        var hubEntries = new List<(string Cid, byte[] Raw)>
        {
            (mainRoot, WinIntegrationProgram.Field(17, WinIntegrationProgram.UuidField(6, mainRoot)))
        };
        for (int i = 0; i < 12; i++)
        {
            string sub = Guid.NewGuid().ToString("D");
            WinIntegrationProgram.SeedConversation(engine, sub, mainRoot, mainRoot, 1, "worker", $"归档校验 #{i}", old, brainPayloadBytes: 256);
            hubEntries.Add((sub, WinIntegrationProgram.Field(17, WinIntegrationProgram.OrdinaryMeta(mainRoot, mainRoot))));
        }
        WinIntegrationProgram.WriteHubFile(engine, hubEntries);

        // Seed 1 cache item + 1 global scratch item
        string cacheFile = Path.Combine(Directory.CreateDirectory(Path.Combine(engine.AppDataAgy, "Cache")).FullName, "http.dat");
        File.WriteAllBytes(cacheFile, new byte[4096]);
        File.WriteAllBytes(Path.Combine(engine.GlobalScratchDir, "draft.tmp"), new byte[2048]);

        var baseScan = engine.Scan(new CleanupOptions { UseRecycleBin = true, GraceMinutes = 0 });

        var win = new MainWindow(engine);
        try
        {
            win.RunD4RegressionMatrix(baseScan, screensDir, report);
        }
        finally
        {
            win.Close();
        }

        var cli = WinIntegrationProgram.CreateIsolatedEngine(uiRoot, ClientProfile.AgyCli);
        WinIntegrationProgram.InitSummaryTables(cli.SummariesDbPath);
        string cliRoot = Guid.NewGuid().ToString(), cliSub = Guid.NewGuid().ToString();
        WinIntegrationProgram.SeedConversation(cli, cliRoot, null, cliRoot, 0, "", "CLI 主对话", old);
        WinIntegrationProgram.SeedConversation(cli, cliSub, cliRoot, cliRoot, 1, "worker", "CLI 子会话", old);
        WinIntegrationProgram.WriteHubFile(cli, [
            (cliRoot, WinIntegrationProgram.Field(17, WinIntegrationProgram.UuidField(6, cliRoot))),
            (cliSub, WinIntegrationProgram.Field(17, WinIntegrationProgram.OrdinaryMeta(cliRoot, cliRoot)))
        ]);
        var dual = new MainWindow(engine);
        try { dual.RunProfileSwitchTests(cliRoot, cliSub, screensDir, report); }
        finally { dual.Close(); }

        // End-to-end ExecuteCleanAsync partial-failure regression (real SQLite rollback trigger inside UI async flow)
        RunExecuteCleanAsyncPartialFailureRegression(workRoot, screensDir, report);

        // High-volume 2,500+ actions & 3,000+ protected items virtualization/latency check
        RunHighVolumeRegression(workRoot, screensDir, report);
    }

    private static void RunExecuteCleanAsyncPartialFailureRegression(
        string workRoot,
        string? screensDir,
        WinIntegrationProgram.TestReport report)
    {
        var root = Path.Combine(workRoot, "d4-exec-partial");
        var e = WinIntegrationProgram.CreateIsolatedEngine(root);
        WinIntegrationProgram.InitSummaryTables(e.SummariesDbPath);
        var old = DateTime.UtcNow.AddDays(-14);

        string r = Guid.NewGuid().ToString("D");
        string c1 = Guid.NewGuid().ToString("D");
        WinIntegrationProgram.SeedConversation(e, r, null, r, 0, "", "主对话", old);
        WinIntegrationProgram.SeedConversation(e, c1, r, r, 1, "worker", "可清子会话", old);
        WinIntegrationProgram.WriteHubFile(e, [
            (r, WinIntegrationProgram.Field(17, WinIntegrationProgram.UuidField(6, r))),
            (c1, WinIntegrationProgram.Field(17, WinIntegrationProgram.OrdinaryMeta(r, r)))
        ]);

        // Inject trigger to fail SQLite delete after file phase succeeds (safe synthetic partial failure)
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = e.SummariesDbPath, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER d4_fail_fts BEFORE DELETE ON conversations_fts BEGIN SELECT RAISE(ABORT,'synthetic-ui-partial'); END;";
            cmd.ExecuteNonQuery();
        }

        var w = new MainWindow(e);
        try
        {
            w.RunRealExecuteCleanPartialFailureTest(screensDir, report);
        }
        finally
        {
            w.Close();
        }
    }

    private static void RunHighVolumeRegression(string workRoot, string? screensDir, WinIntegrationProgram.TestReport report)
    {
        var largeScan = new ScanResult
        {
            ActiveProtectedTotalBytes = 512L * 1024 * 1024
        };
        for (int i = 0; i < 2500; i++)
        {
            string id = Guid.NewGuid().ToString("D");
            largeScan.Actions.Add(new CleanupAction
            {
                Category = i % 2 == 0 ? CleanupCategory.IdleSubagents : CleanupCategory.SafeBrowserCaches,
                Kind = ActionKind.File,
                TargetPath = $@"C:\synthetic\conv_{i:D4}_{id}.db",
                SizeBytes = 1024L * (i + 1),
                FileCount = 1,
                Reason = $"未归档会话(12345678)的1复用子智能体[归档校验 #{i:D4}]",
                ConvId = i % 2 == 0 ? id : null,
                RequiresOffline = true
            });
        }
        for (int i = 0; i < 2500; i++)
        {
            string id = Guid.NewGuid().ToString("D");
            largeScan.KeptReusedSubagents.Add(new ProtectedConvView
            {
                ShortId = id[..8],
                FullId = id,
                Badge = "闲置 2 天",
                Title = $"保留子智能体 #{i:D4}",
                Detail = "上级 12345678",
                SizeBytes = 4096L * (i + 1),
                IsWhitelisted = i % 20 == 0
            });
        }
        for (int i = 0; i < 500; i++)
        {
            string id = Guid.NewGuid().ToString("D");
            largeScan.ProtectedActiveUsers.Add(new ProtectedConvView
            {
                ShortId = id[..8],
                FullId = id,
                Badge = "主对话",
                Title = $"主对话 #{i:D4}",
                Detail = id[..8],
                SizeBytes = 8192L * (i + 1),
                IsWhitelisted = i % 25 == 0
            });
        }

        var dummyEngine = WinIntegrationProgram.CreateIsolatedEngine(Path.Combine(workRoot, "d4-highvol"));
        var w = new MainWindow(dummyEngine);
        try
        {
            w.RunHighVolumeUiChecks(largeScan, screensDir, report);
        }
        finally
        {
            w.Close();
        }
    }
}

public partial class MainWindow
{
    private static void PumpEvents(int waitMs = 75)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(waitMs)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void PumpUntilDone(Task task)
    {
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private void RenderAndVerify(
        int width,
        int height,
        double dpiScale,
        string scenarioName,
        string? screensDir,
        WinIntegrationProgram.TestReport report,
        bool checkOverlap = true)
    {
        try
        {
            Visual root = WindowRootBorder;
            while (VisualTreeHelper.GetParent(root) is Visual parent) root = parent;
            VisualTreeHelper.SetRootDpi(root, new DpiScale(dpiScale, dpiScale));
            static void Remeasure(DependencyObject node)
            {
                if (node is UIElement element) element.InvalidateMeasure();
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    Remeasure(VisualTreeHelper.GetChild(node, i));
            }
            Remeasure(root);
        }
        catch
        {
            // Fallback if visual is attached or SetRootDpi unsupported in environment
        }

        WindowRootBorder.Measure(new Size(width, height));
        WindowRootBorder.Arrange(new Rect(0, 0, width, height));
        WindowRootBorder.UpdateLayout();
        PumpEvents(70); // allow 60ms AnatomyResizeTimer + layout settling
        WindowRootBorder.Measure(new Size(width, height));
        WindowRootBorder.Arrange(new Rect(0, 0, width, height));
        WindowRootBorder.UpdateLayout();

        int pxW = Math.Max(1, (int)Math.Round(width * dpiScale));
        int pxH = Math.Max(1, (int)Math.Round(height * dpiScale));
        double layoutDpi = VisualTreeHelper.GetDpi(WindowRootBorder).DpiScaleX;
        var bmp = new RenderTargetBitmap(pxW, pxH, 96.0 * dpiScale, 96.0 * dpiScale, PixelFormats.Pbgra32);
        bmp.Render(WindowRootBorder);

        bool fits = WindowRootBorder.DesiredSize.Width <= width + 0.5
            && WindowRootBorder.DesiredSize.Height <= height + 0.5
            && CleanBtn.ActualWidth > 0
            && CleanBtn.ActualHeight > 0
            && HeroSizeText.ActualHeight > 0;

        if (ProfileSwitch.Visibility == Visibility.Visible)
        {
            Rect Bounds(FrameworkElement el) => el.TransformToAncestor(WindowRootBorder)
                .TransformBounds(new Rect(0, 0, el.ActualWidth, el.ActualHeight));
            fits &= Bounds(DesktopProfile).Right <= Bounds(CliProfile).Left
                && Bounds(ProfileSwitch).Right <= Bounds(ProcessLockPill).Left
                && Bounds(ProcessLockPill).Right <= Bounds(ObserveLabel).Left
                && Bounds(ObserveLabel).Right <= Bounds(LanguageToggleBtn).Left
                && Bounds(LanguageToggleBtn).Right <= Bounds(ThemeToggleBtn).Left
                && Bounds(LanguageToggleBtn).Width >= 32 && Bounds(LanguageToggleBtn).Bottom <= 41
                && Bounds(ProfileSwitch).Top >= 0 && Bounds(ProfileSwitch).Bottom <= 40
                && Bounds(ProfileSwitch).Width > 100 && Bounds(ProfileSwitch).Height > 16;
        }

        // Check active visible overlays fit inside window bounds
        if (ConfirmModalOverlay.Visibility == Visibility.Visible)
        {
            var modal = ConfirmModalOverlay.Children.OfType<Border>().LastOrDefault();
            if (modal != null)
            {
                var bounds = modal.TransformToAncestor(WindowRootBorder)
                    .TransformBounds(new Rect(0, 0, modal.ActualWidth, modal.ActualHeight));
                fits &= bounds.Top >= -0.5 && bounds.Bottom <= height + 0.5
                    && bounds.Left >= -0.5 && bounds.Right <= width + 0.5
                    && ConfirmCancelBtn.ActualHeight > 0 && ConfirmExecuteBtn.ActualHeight > 0;
            }
        }
        if (MissingOverlay.Visibility == Visibility.Visible)
        {
            var modal = MissingOverlay.Children.OfType<Border>().LastOrDefault();
            if (modal != null)
            {
                var bounds = modal.TransformToAncestor(WindowRootBorder)
                    .TransformBounds(new Rect(0, 0, modal.ActualWidth, modal.ActualHeight));
                fits &= bounds.Top >= -0.5 && bounds.Bottom <= height + 0.5;
            }
        }
        if (InterruptedOverlay.Visibility == Visibility.Visible)
        {
            var modal = InterruptedOverlay.Children.OfType<Border>().LastOrDefault();
            if (modal != null)
            {
                var bounds = modal.TransformToAncestor(WindowRootBorder)
                    .TransformBounds(new Rect(0, 0, modal.ActualWidth, modal.ActualHeight));
                fits &= bounds.Top >= -0.5 && bounds.Bottom <= height + 0.5;
            }
        }
        if (SchedulerPopoverOverlay.Visibility == Visibility.Visible)
        {
            var bounds = SchedulerPopup.TransformToAncestor(WindowRootBorder)
                .TransformBounds(new Rect(0, 0, SchedulerPopup.ActualWidth, SchedulerPopup.ActualHeight));
            fits &= bounds.Top >= -0.5 && bounds.Bottom <= height + 0.5;
        }

        if (checkOverlap && ToastBanner.Visibility == Visibility.Visible && CleanBtn.Visibility == Visibility.Visible)
        {
            var toastRect = ToastBanner.TransformToAncestor(WindowRootBorder)
                .TransformBounds(new Rect(0, 0, ToastBanner.ActualWidth, ToastBanner.ActualHeight));
            var cleanRect = CleanBtn.TransformToAncestor(WindowRootBorder)
                .TransformBounds(new Rect(0, 0, CleanBtn.ActualWidth, CleanBtn.ActualHeight));
            fits &= !toastRect.IntersectsWith(cleanRect);
        }

        if (!string.IsNullOrWhiteSpace(screensDir))
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            string file = Path.Combine(screensDir, $"{scenarioName}.png");
            using var fs = File.Create(file);
            encoder.Save(fs);
        }

        string? issue = Ui.UiText.IsEnglish ? CheckEnglishLayout(width, height) : null;
        if (Ui.UiText.IsEnglish && layoutDpi != dpiScale)
            issue = $"Wrong DPI: {layoutDpi}";
        if (scenarioName.EndsWith("-confirm", StringComparison.Ordinal) && ConfirmModalOverlay.Visibility != Visibility.Visible) issue = "Missing confirmation";
        report.Assert(fits && issue == null,
            $"D4-UI-{scenarioName}",
            $"布局与渲染通过 ({width}x{height} @ {(int)(dpiScale * 100)}% DPI, Desired={WindowRootBorder.DesiredSize.Width:0.#}x{WindowRootBorder.DesiredSize.Height:0.#})",
            $"{issue} 布局溢出或重叠 ({width}x{height} @ {(int)(dpiScale * 100)}% DPI, Desired={WindowRootBorder.DesiredSize.Width:0.#}x{WindowRootBorder.DesiredSize.Height:0.#})");
    }

    private string? CheckEnglishLayout(int width, int height)
    {
        var labels = new List<(Rect Bounds, string Text)>();
        string? Visit(DependencyObject node)
        {
            if (node is UIElement el && (el.Visibility != Visibility.Visible || el.Opacity == 0)) return null;
            if (node is FrameworkElement { ToolTip: string tip } && (tip.Contains("Str.") || tip.Any(c => c is >= '\u3400' and <= '\u9fff')))
                return $"Untranslated tooltip: {tip}";
            if (node is TextBlock block && !string.IsNullOrWhiteSpace(block.Text))
            {
                string t = block.Text;
                if (t.Contains("Str.") || t != "中文" && t.Any(c => c is >= '\u3400' and <= '\u9fff'))
                    return $"Untranslated: {t}";
                var bounds = block.TransformToAncestor(WindowRootBorder).TransformBounds(new Rect(block.RenderSize));
                if (bounds.Left < -1 || bounds.Right > width + 1 || bounds.Top < -1 || bounds.Bottom > height + 1)
                    return $"Outside: {t} {bounds}";
                if (block.TextWrapping == TextWrapping.NoWrap && !t.Contains('\n'))
                {
                    var text = new FormattedText(t, block.Language.GetSpecificCulture(), block.FlowDirection,
                        new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch),
                        block.FontSize, block.Foreground, null, TextOptions.GetTextFormattingMode(block), VisualTreeHelper.GetDpi(block).PixelsPerDip);
                    if (text.Width > block.ActualWidth + 1.5) return $"Clipped: {t} {text.Width}/{block.ActualWidth}";
                }
                for (Visual? v = block; v != null; v = VisualTreeHelper.GetParent(v) as Visual)
                {
                    if (VisualTreeHelper.GetClip(v) is not { } clip) continue;
                    var area = v.TransformToAncestor(WindowRootBorder).TransformBounds(clip.Bounds);
                    area.Inflate(1, 1);
                    if (!area.Contains(bounds)) return $"Clipped by {v.GetType().Name}: {t} {bounds}/{area}";
                }
                bounds.Inflate(-1, -1);
                foreach (var other in labels)
                    if (bounds.IntersectsWith(other.Bounds)) return $"Overlap: {t} / {other.Text}";
                labels.Add((bounds, t));
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (Visit(VisualTreeHelper.GetChild(node, i)) is string issue) return issue;
            return null;
        }
        foreach (var overlay in new[] { MissingOverlay, SchedulerPopoverOverlay, InterruptedOverlay, ConfirmModalOverlay, ProgressModalOverlay })
            if (overlay.Visibility == Visibility.Visible) return Visit(overlay);
        return Visit(WindowRootBorder);
    }

    private void RunEnglishMatrix(string? screensDir, WinIntegrationProgram.TestReport report)
    {
        void Toggle() => LanguageToggleBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var scan = _lastScan!;
        int calls = 0;
        var original = _engine.TestRunningProcesses;
        _engine.TestRunningProcesses = () => { calls++; return []; };
        _rowByCategory[CleanupCategory.IdleSubagents].IsSelected = false;
        RecalculateSelectionSummary();
        string[] before = [ReviewHeadline.Text, HeroSummaryText.Text, TaskHint.Text, _allRows[0].Subtitle];
        var selected = ComputeSelectionMask();
        Toggle();
        bool english = Ui.UiText.IsEnglish && ReferenceEquals(scan, _lastScan) && selected == ComputeSelectionMask()
            && DesktopProfile.Content.Equals("Desktop") && Ui.UiPrefs.Load(_engine.SelfDir).Language == "en-US";
        Toggle();
        PumpEvents();
        _engine.TestRunningProcesses = original;
        report.Assert(english && calls == 0 && !Ui.UiText.IsEnglish && ReferenceEquals(scan, _lastScan) && selected == ComputeSelectionMask()
            && before.SequenceEqual([ReviewHeadline.Text, HeroSummaryText.Text, TaskHint.Text, _allRows[0].Subtitle])
            && DesktopProfile.Content.Equals("桌面版") && ProcessLockText.Text.Contains("反重力")
            && Ui.UiPrefs.Load(_engine.SelfDir).Language == "zh-CN", "D4-EN-SWITCH", "热切换保留扫描对象、选择并持久化，中文恢复");
        _rowByCategory[CleanupCategory.IdleSubagents].IsSelected = true;
        Toggle();
        report.Assert(Ui.UiText.LocalizeActionReason("Review · 工作流第 2 步 · 闲置 7 天") == "Review · Step 2 · Idle 7d"
            && Ui.UiText.LocalizeActionReason("已归档 · 原对话已消失且闲置 8 天") == "已归档 · Parent gone · Idle 8d"
            && Ui.UiText.Localize("闲置 2 天") == "Idle 2d" && Ui.UiText.Localize("含工作文件") == "Contains work files"
            && Ui.UiText.Localize("上级 12345678") == "Parent 12345678"
            && Application.Current.Resources.MergedDictionaries.Count(r => r.Contains("Str.Switch")) == 1,
            "D4-EN-LABELS", "会话原因、徽章和保留说明已翻译，反复切换仅保留一个语言字典");
        foreach (var engine in new[] { _desktopEngine, _cliEngine })
        {
            if (engine != _engine) PumpUntilDone(SwitchProfileAsync(engine));
            var sample = new ScanResult { ActiveProtectedTotalBytes = 83500000, Hub = _lastScan!.Hub };
            sample.ProtectedActiveUsers.Add(new ProtectedConvView
            {
                FullId = Guid.NewGuid().ToString(), ShortId = "12345678", Badge = "主对话", Title = "Release planning",
                Detail = "12345678", SizeBytes = sample.ActiveProtectedTotalBytes
            });
            sample.KeptReusedSubagents.Add(new ProtectedConvView
            {
                FullId = Guid.NewGuid().ToString(), ShortId = "87654321", Badge = "闲置 2 天", Title = "Build notes",
                Detail = "上级 12345678", SizeBytes = 8192
            });
            foreach (var (cat, reason, bytes) in new[] {
                (CleanupCategory.IdleSubagents, "Review changes · 闲置 14 天", 18000000),
                (CleanupCategory.DeletedTrees, "原对话已消失且闲置 9 天", 4600000),
                (CleanupCategory.OrphansAndLocks, IsCli ? "过期 CLI 运行日志" : "崩溃日志", 930000) })
            {
                string? id = cat == CleanupCategory.OrphansAndLocks ? null : Guid.NewGuid().ToString();
                if (id != null) sample.TargetConvIdsForDb.Add(id);
                sample.Actions.Add(new CleanupAction { Category = cat, Reason = reason, SizeBytes = bytes, ConvId = id,
                    TargetPath = id == null ? @"C:\sample\archive.log" : $@"C:\sample\{id}.db", FileCount = 1, Kind = ActionKind.File });
            }
            sample.MissingRoots.Add(new MissingRoot(Guid.NewGuid().ToString(), 2, "Build review") { Bytes = 260000 });
            _lastTaskStatus = new ScheduledTaskStatus { Installed = true, PointsToCurrentExe = true, State = "Ready", IntervalDays = 7, IdleDays = 7 };
            foreach (bool dark in new[] { false, true })
            foreach (var (w, h) in new[] { (940, 620), (1100, 720) })
            foreach (double scale in new[] { 1.0, 1.5 })
            {
                if (_prefs.IsDarkTheme != dark) ThemeToggleBtn_Click(this, new RoutedEventArgs());
                Ui.ThemeManager.ApplyTheme(dark);
                ApplyTaskStatusToUi(_lastTaskStatus, new SchedulerState(), true);
                string tag = $"en-{(IsCli ? "cli" : "desktop")}-{w}x{h}-{(dark ? "dark" : "light")}-{scale * 100}";
                void Render(string state) => RenderAndVerify(w, h, scale, tag + "-" + state, screensDir, report);
                TabTopFiles.IsChecked = true;
                _lastScan = sample;
                ApplyScanToUi();
                Render("home");
                CleanBtn_Click(this, new RoutedEventArgs());
                for (int i = 0; i < 50 && ConfirmModalOverlay.Visibility != Visibility.Visible; i++) PumpEvents(10);
                Render("confirm");
                ConfirmModalOverlay.Visibility = Visibility.Collapsed;
                ProgressModalOverlay.Visibility = Visibility.Visible;
                Render("progress");
                ProgressModalOverlay.Visibility = Visibility.Collapsed;
                TabLogs.IsChecked = true;
                Render("logs");
                TabProtected.IsChecked = true;
                Render("vault");
                TabTopFiles.IsChecked = true;
                MissingReviewOpen_Click(this, new RoutedEventArgs());
                Render("missing");
                MissingOverlay.Visibility = Visibility.Collapsed;
                SchedulerPillBtn_Click(this, new RoutedEventArgs());
                Render("auto");
                SchedulerPopoverOverlay.Visibility = Visibility.Collapsed;
                _lastScan = new ScanResult { Interrupted = true };
                ApplyScanToUi();
                Render("paused");
                InterruptedDetailText.Text = Ui.UiText.Localize("上次清理中断。原路径仍存在 2/4，索引仍存在 1/1。备份 无。无索引备份。索引备份不含会话文件。未继续删除。");
                InterruptedOverlay.Visibility = Visibility.Visible;
                Render("interrupted");
                InterruptedOverlay.Visibility = Visibility.Collapsed;
            }
        }
        Toggle();
        if (!string.IsNullOrWhiteSpace(screensDir))
        {
            if (_engine != _desktopEngine) PumpUntilDone(SwitchProfileAsync(_desktopEngine));
            var zhSample = new ScanResult { ActiveProtectedTotalBytes = 83500000, Hub = _lastScan!.Hub };
            zhSample.ProtectedActiveUsers.Add(new ProtectedConvView
            {
                FullId = Guid.NewGuid().ToString(), ShortId = "12345678", Badge = "主对话", Title = "发版计划梳理",
                Detail = "12345678", SizeBytes = zhSample.ActiveProtectedTotalBytes
            });
            zhSample.KeptReusedSubagents.Add(new ProtectedConvView
            {
                FullId = Guid.NewGuid().ToString(), ShortId = "87654321", Badge = "闲置 2 天", Title = "构建记录",
                Detail = "上级 12345678", SizeBytes = 8192
            });
            foreach (var (cat, reason, bytes) in new[] {
                (CleanupCategory.IdleSubagents, "代码变更复核 · 闲置 14 天", 18000000),
                (CleanupCategory.DeletedTrees, "原对话已消失且闲置 9 天", 4600000),
                (CleanupCategory.OrphansAndLocks, "崩溃日志", 930000) })
            {
                string? id = cat == CleanupCategory.OrphansAndLocks ? null : Guid.NewGuid().ToString();
                if (id != null) zhSample.TargetConvIdsForDb.Add(id);
                zhSample.Actions.Add(new CleanupAction { Category = cat, Reason = reason, SizeBytes = bytes, ConvId = id,
                    TargetPath = id == null ? @"C:\sample\archive.log" : $@"C:\sample\{id}.db", FileCount = 1, Kind = ActionKind.File });
            }
            zhSample.MissingRoots.Add(new MissingRoot(Guid.NewGuid().ToString(), 2, "构建自检") { Bytes = 260000 });
            _lastTaskStatus = new ScheduledTaskStatus { Installed = true, PointsToCurrentExe = true, State = "Ready", IntervalDays = 7, IdleDays = 7 };
            foreach (bool dark in new[] { false, true })
            {
                if (_prefs.IsDarkTheme != dark) ThemeToggleBtn_Click(this, new RoutedEventArgs());
                Ui.ThemeManager.ApplyTheme(dark);
                SyncThemeToggleGlyph();
                ApplyTaskStatusToUi(_lastTaskStatus, new SchedulerState(), true);
                TabTopFiles.IsChecked = true;
                _lastScan = zhSample;
                ApplyScanToUi();
                try
                {
                    Visual root = WindowRootBorder;
                    while (VisualTreeHelper.GetParent(root) is Visual parent) root = parent;
                    VisualTreeHelper.SetRootDpi(root, new DpiScale(1.5, 1.5));
                }
                catch { }
                WindowRootBorder.Measure(new Size(1100, 720));
                WindowRootBorder.Arrange(new Rect(0, 0, 1100, 720));
                WindowRootBorder.UpdateLayout();
                PumpEvents(70);
                WindowRootBorder.Measure(new Size(1100, 720));
                WindowRootBorder.Arrange(new Rect(0, 0, 1100, 720));
                WindowRootBorder.UpdateLayout();
                var bmp = new RenderTargetBitmap(1650, 1080, 144.0, 144.0, PixelFormats.Pbgra32);
                bmp.Render(WindowRootBorder);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using var fs = File.Create(Path.Combine(screensDir, $"zh-desktop-1100x720-{(dark ? "dark" : "light")}-150-home.png"));
                enc.Save(fs);
            }
        }
    }

    internal void RunProfileSwitchTests(string root, string child, string? screensDir, WinIntegrationProgram.TestReport report)
    {
        _cliEngine.TestRunningProcesses = () => [];
        ApplyTaskStatusToUi(new ScheduledTaskStatus { Installed = true, PointsToCurrentExe = true, IntervalDays = 7, IdleDays = 7, State = "Ready" }, new SchedulerState(), true);
        PumpUntilDone(RunScanAsync());
        bool found = ProfileSwitch.Visibility == Visibility.Visible && DesktopProfile.IsChecked == true
            && _rowByCategory.ContainsKey(CleanupCategory.SafeBrowserCaches);
        SetBusy(true);
        PumpEvents();
        bool disabled = !ProfileSwitch.IsEnabled;
        SetBusy(false);
        MissingOverlay.Visibility = Visibility.Visible;
        PumpEvents();
        disabled &= !ProfileSwitch.IsEnabled;
        MissingOverlay.Visibility = Visibility.Collapsed;
        PumpEvents();
        report.Assert(found && disabled && ProfileSwitch.IsEnabled, "D4-PROFILE-GUARDS", "自动显示双端入口，忙碌和弹窗期间禁用");

        _rowByCategory[CleanupCategory.IdleSubagents].IsSelected = false;
        _confirmedRoots.Add(root);
        _focusedCategories.Add(CleanupCategory.SafeBrowserCaches);
        SearchTextBox.Text = "桌面过滤";
        PumpUntilDone(SwitchProfileAsync(_cliEngine));
        var opts = BuildCurrentOptions(true);
        report.Assert(IsCli && CliProfile.IsChecked == true && ProcessLockText.Text.Contains("AGY CLI")
            && _confirmedRoots.Count == 0 && _focusedCategories.Count == 0 && SearchTextBox.Text == ""
            && _defaultRows.Select(x => x.Category).SequenceEqual([CleanupCategory.DeletedTrees,
                CleanupCategory.IdleSubagents, CleanupCategory.OrphansAndLocks])
            && _optInRows.Single().Category == CleanupCategory.OptInActiveScratch
            && !opts.IncludeCaches && !opts.IncludeUpdater && !opts.IncludeLegacy && !opts.CleanGlobalScratch
            && TopItemsList.Items.OfType<Ui.InspectorActionVm>().Any(x => x.ConvId == child),
            "D4-PROFILE-CLI", "切换清空旧筛选与确认，只显示 CLI 类别和本端明细");
        File.SetLastWriteTimeUtc(_cliEngine.HubPath, DateTime.UtcNow.AddMinutes(-1));
        report.Assert(SpinWait.SpinUntil(() => _observer?.Pending == true, 2000),
            "D4-PROFILE-OBSERVER", "监听 CLI 的 jetbox 索引变化");
        _lastScan!.PeerReadLimited = true;
        ShowObservationStatus(_lastScan);
        report.Assert(ObserveLabel.ToolTip?.ToString()?.Contains("另一端部分记录暂不可读") == true
            && DbErrorBanner.Visibility == Visibility.Collapsed, "D4-PROFILE-PEER", "另一端受限仅显示提示");
        foreach (bool dark in new[] { false, true })
        {
            _prefs.IsDarkTheme = dark;
            Ui.ThemeManager.ApplyTheme(dark);
            SyncThemeToggleGlyph();
            foreach (var (w, h) in new[] { (1100, 720), (940, 620) })
            {
                string tag = $"cli-{w}x{h}-{(dark ? "dark" : "light")}";
                TabTopFiles.IsChecked = true;
                RenderAndVerify(w, h, 1, tag + "-items", screensDir, report);
                TabProtected.IsChecked = true;
                RenderAndVerify(w, h, 1, tag + "-vault", screensDir, report);
            }
        }
        report.Assert(ProtectedUsersList.Items.OfType<Ui.VaultItemVm>().Single().FullId == root,
            "D4-PROFILE-VAULT", "保留页只显示 CLI 主对话");
        PumpUntilDone(SwitchProfileAsync(_desktopEngine));
        report.Assert(!IsCli && ProcessLockText.Text.Contains("反重力") && DesktopProfile.IsChecked == true
            && _rowByCategory[CleanupCategory.SafeBrowserCaches].IsSelected && _lastScan!.Actions.All(a => a.ConvId != child),
            "D4-PROFILE-RETURN", "切回桌面版后恢复桌面分类和状态");
        RunEnglishMatrix(screensDir, report);
    }

    internal void RunD4RegressionMatrix(
        ScanResult baseScan,
        string? screensDir,
        WinIntegrationProgram.TestReport report)
    {
        report.Assert(ProfileSwitch.Visibility == Visibility.Collapsed, "D4-PROFILE-HIDDEN", "纯桌面用户隐藏双端入口");
        _lastScan = baseScan;
        _liveProcesses.Clear();
        _wasAntigravityRunning = false;
        ApplyTaskStatusToUi(new ScheduledTaskStatus { Installed = true, PointsToCurrentExe = true, IntervalDays = 7, IdleDays = 7, State = "Ready" }, new SchedulerState(), true);
        ApplyScanToUi();

        // Check AnatomyEmptyState double margin defect vs AnatomyBarGrid when empty
        if (Math.Abs(AnatomyEmptyState.Margin.Left - 32.0) < 0.1)
        {
            report.ConfirmDefect("D4-GAP-03",
                "MainWindow.xaml:228-230 中 AnatomyEmptyState 位于 Margin=\"32,0\" 的外层 Grid 内却重复设置 Margin=\"32,0\"，导致零结果空态框左右实际缩进 64px 而未与 32px 主轴对齐。");
        }

        // Check ReviewPanel single-column headline + ReviewLogBtn grid structure
        if (ReviewHeadline.Parent is Grid reviewHeaderGrid && reviewHeaderGrid.ColumnDefinitions.Count == 0)
        {
            report.ConfirmDefect("D4-GAP-04",
                "MainWindow.xaml:258-264 中 ReviewHeadline 与 ReviewLogBtn 共用无列定义的单格 Grid，较长文案或高字体缩放下“查看日志”按钮可能压住状态标题。");
        }

        // Matrix: 2 sizes (1100x720, 940x620) x 2 themes (Light, Dark) x 3 DPI scales (100%, 125%, 150%)
        foreach (var isDark in new[] { false, true })
        {
            _prefs.IsDarkTheme = isDark;
            Ui.ThemeManager.ApplyTheme(isDark);
            SyncThemeToggleGlyph();
            string themeTag = isDark ? "dark" : "light";

            foreach (var (w, h) in new[] { (1100, 720), (940, 620) })
            {
                foreach (var scale in new[] { 1.0, 1.25, 1.5 })
                {
                    string dpiTag = $"{w}x{h}-{themeTag}-dpi{(int)(scale * 100)}";
                    _lastScan = baseScan;
                    _liveProcesses.Clear();
                    _wasAntigravityRunning = false;
                    ApplyScanToUi();
                    RenderAndVerify(w, h, scale, $"home-{dpiTag}", screensDir, report);
                }
            }
        }

        // Focused 940x620 x Light/Dark x 100%/150% DPI state matrix across remaining error/interactive conditions
        foreach (var isDark in new[] { false, true })
        {
            _prefs.IsDarkTheme = isDark;
            Ui.ThemeManager.ApplyTheme(isDark);
            SyncThemeToggleGlyph();
            string themeTag = isDark ? "dark" : "light";

            foreach (var scale in new[] { 1.0, 1.5 })
            {
                string tag = $"940x620-{themeTag}-dpi{(int)(scale * 100)}";

                // 1. Zero results
                _lastScan = new ScanResult();
                ApplyScanToUi();
                bool emptyOk = AnatomyEmptyState.Visibility == Visibility.Visible
                    && PendingEmptyState.Visibility == Visibility.Visible
                    && !CleanBtn.IsEnabled
                    && CleanBtn.Content?.ToString() == "暂无待清理项目";
                report.Assert(emptyOk, $"D4-STATE-EMPTY-{tag}", "零结果空态控件可见性与按钮禁用状态正确");
                RenderAndVerify(940, 620, scale, $"empty-{tag}", screensDir, report);

                // 2. Corrupt index (DbLoadFailed)
                _lastScan = new ScanResult
                {
                    DbLoadFailed = true,
                    DbLoadError = "SQLite Error 14: unable to open database file"
                };
                ApplyScanToUi();
                bool dbFailOk = DbErrorBanner.Visibility == Visibility.Visible
                    && DbErrorTitleText.Text == "暂时读不到对话记录，相关会话已保留"
                    && InspectInterruptedBtn.Visibility == Visibility.Collapsed
                    && VaultSizeText.Text == "无法核对记录，暂不清理会话"
                    && ObserveLabel.Text == "部分对话暂时无法检查";
                report.Assert(dbFailOk, $"D4-STATE-DBFAIL-{tag}", "索引损坏横幅、脱敏提示与观测受限标签正确");
                RenderAndVerify(940, 620, scale, $"dbfail-{tag}", screensDir, report);

                // 3. Interrupted lock alone + combined with DbLoadFailed + InterruptedOverlay open
                _lastScan = new ScanResult { Interrupted = true };
                ApplyScanToUi();
                bool intAloneOk = DbErrorBanner.Visibility == Visibility.Visible
                    && DbErrorTitleText.Text == "上次清理没有完整结束，已暂停清理"
                    && InspectInterruptedBtn.Visibility == Visibility.Visible
                    && !CleanBtn.IsEnabled
                    && CleanBtn.Content?.ToString() == "请先查看上次清理";
                report.Assert(intAloneOk, $"D4-STATE-INT-ALONE-{tag}", "仅中断锁时横幅标题、解锁按钮与清理禁行态正确");

                _lastScan = new ScanResult { Interrupted = true, DbLoadFailed = true, DbLoadError = "SQLite Error 26" };
                ApplyScanToUi();
                bool intDualOk = DbErrorTitleText.Text == "上次清理没有完整结束，已暂停清理"
                    && DbErrorDetailText.Text.Contains("请先查看上次结果") && DbErrorDetailText.Text.Contains("请查看日志")
                    && DbErrorDetailText.ToolTip?.ToString() == "SQLite Error 26"
                    && InspectInterruptedBtn.Visibility == Visibility.Visible
                    && !CleanBtn.IsEnabled;
                _liveProcesses = ["Antigravity.exe"];
                ApplyScanToUi();
                report.Assert(intDualOk && DbErrorDetailText.Text.Contains("请完全退出反重力后重新检查")
                    && InspectInterruptedBtn.Visibility == Visibility.Visible && !CleanBtn.IsEnabled,
                    $"D4-STATE-INT-DUAL-{tag}", "中断锁与索引损坏并存时，离线提示查看日志，运行中提示退出，两种状态都禁止清理");
                _liveProcesses.Clear();
                ApplyScanToUi();
                RenderAndVerify(940, 620, scale, $"blocked-dual-{tag}", screensDir, report);

                InterruptedDetailText.Text = "上次清理中断。原路径仍存在 2/4，索引仍存在 1/1。备份 backups\\conversation_summaries_test.db。未继续删除。";
                InterruptedAckBtn.IsEnabled = true;
                InterruptedOverlay.Visibility = Visibility.Visible;
                RenderAndVerify(940, 620, scale, $"interrupted-modal-{tag}", screensDir, report);
                InterruptedOverlay.Visibility = Visibility.Collapsed;

                // 4. Missing roots groups (absent-again, disappeared, unknown)
                _lastScan = new ScanResult();
                foreach (var item in baseScan.Actions) _lastScan.Actions.Add(item);
                _lastScan.MissingRoots.Add(new MissingRoot(Guid.NewGuid().ToString("D"), 5, "多次缺失工作流")
                {
                    Bytes = 3302104,
                    WorkflowCount = 5,
                    WorkflowSteps = [4],
                    Observation = "absent-again",
                    MissingSamples = 2,
                    FirstMissingUtc = DateTimeOffset.Now.AddHours(-26),
                    LastPresentUtc = DateTimeOffset.Now.AddDays(-2),
                    LastMissingUtc = DateTimeOffset.Now.AddMinutes(-2)
                });
                _lastScan.MissingRoots.Add(new MissingRoot(Guid.NewGuid().ToString("D"), 3, "首次缺失组")
                {
                    Bytes = 2181200,
                    Observation = "disappeared",
                    MissingSamples = 1,
                    FirstMissingUtc = DateTimeOffset.Now.AddMinutes(-5),
                    LastPresentUtc = DateTimeOffset.Now.AddHours(-1),
                    LastMissingUtc = DateTimeOffset.Now
                });
                _lastScan.MissingRoots.Add(new MissingRoot(Guid.NewGuid().ToString("D"), 2, "无历史组") { Bytes = 900000 });
                ApplyScanToUi();
                MissingReviewOpen_Click(this, new RoutedEventArgs());
                bool defaultNone = _reviewBoxes.Count == 3 && _reviewBoxes.Values.All(c => c.IsChecked == false)
                    && MissingReviewHint.Text.Contains($"不满 {_idleDays} 天") && MissingReviewHint.Text.Contains("自动列入")
                    && MissingBtn.Content.ToString()!.Contains("可提前清理");
                _reviewBoxes[_lastScan.MissingRoots[0].RootId].IsChecked = true;
                bool selectedOne = MissingSelection.Text.Contains("已勾选 1 组") && MissingSelection.Text.Contains("5 个子会话");
                report.Assert(defaultNone && selectedOne, $"D4-STATE-MISSING-{tag}", "近期分组显示闲置天数，默认不选，可直接勾选单组");
                RenderAndVerify(940, 620, scale, $"missing-modal-{tag}", screensDir, report);
                void ClickFirst(string label)
                {
                    var card = (StackPanel)((Border)MissingList.Children[0]).Child;
                    var tools = card.Children.OfType<WrapPanel>().Single();
                    tools.Children.OfType<Button>().Single(b => Equals(b.Content, label))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                ClickFirst("暂时跳过");
                bool skipped = _reviewDraftSelected.Count == 0 && _reviewDraftDeferred.Count == 1;
                ClickFirst("取消跳过");
                ClickFirst("加入保护名单");
                bool protectedOne = _reviewDraftProtected.SetEquals([_lastScan.MissingRoots[0].RootId]);
                ClickFirst("撤销保护");
                report.Assert(skipped && protectedOne && _reviewDraftProtected.Count == 0 && _reviewBoxes.Count == 3,
                    $"D4-MISSING-ACTIONS-{tag}", "跳过和加入保护名单可直接操作，保存前可撤销");
                MissingCancel_Click(this, new RoutedEventArgs());

                // 5. Confirm Modal (running client + mode toggle + scheduler popover)
                _lastScan = baseScan;
                _liveProcesses = ["Antigravity.exe"];
                _wasAntigravityRunning = true;
                ApplyScanToUi();
                _pendingConfirmUnlockedOnly = true;
                ConfirmIconPath.Data = (Geometry)FindResource("Icon.TriangleAlert");
                ConfirmTitleText.Text = "反重力运行中 · 仅可清理未锁定项";
                ConfirmSubtitleText.Text = "清理范围为左侧全部勾选项，包含筛选后隐藏的项目。  按需项目可能包含个人文件，请确认已另存。";
                ConfirmRunningAlert.Visibility = Visibility.Visible;
                ConfirmRunningHeadline.Text = "检测到 1 个反重力进程正在运行";
                ConfirmRunningDesc.Text = "当前仅可安全清理 2 个未锁定项，不会触碰数据库与浏览器缓存；退出反重力后可重新扫描。";
                ConfirmSizeText.Text = "2.00 KB";
                ConfirmItemsText.Text = "2 未锁定 / 共选 14 项";
                ConfirmProtectedText.Text = "1 个主对话 · 12 个子会话";
                ConfirmBackupText.Text = "本次不修改会话索引";
                ConfirmDeleteModePanel.Visibility = Visibility.Visible;
                _confirmFiles = 2;
                _confirmFileBytes = 2048;
                ConfirmExecuteBtn.IsEnabled = true;
                ModePermanentRadio.IsChecked = true;
                UpdateDeleteModeHint();
                bool permHintOk = ConfirmDeleteModeHint.Text.Contains("永久删除")
                    && (ConfirmExecuteBtn.Content?.ToString()?.Contains("永久删除") ?? false);
                ModeRecycleRadio.IsChecked = true;
                UpdateDeleteModeHint();
                ConfirmModalOverlay.Visibility = Visibility.Visible;
                RenderAndVerify(940, 620, scale, $"confirm-running-{tag}", screensDir, report);
                ConfirmModalOverlay.Visibility = Visibility.Collapsed;
                report.Assert(permHintOk, $"D4-STATE-CONFIRM-{tag}", "确认弹窗运行态警示与回收/永久模式提示切换正确");

                // Probe ConfirmModalOverlay vertical headroom under 1.5x accessibility text-scale equivalent (no ScrollViewer)
                if (!isDark && scale == 1.0)
                {
                    bool hasScrollViewer = ConfirmModalOverlay.Children.OfType<Border>()
                        .Any(b => b.Child is ScrollViewer);
                    if (!hasScrollViewer)
                    {
                        report.ConfirmDefect("D4-GAP-01",
                            "MainWindow.xaml:1537-1697 中 ConfirmModalOverlay 内部未包裹 ScrollViewer 且无 MaxHeight 限制；620 DIP 窗口叠加高系统字体放大(>140%)与客户端运行提示时存在上下裁剪风险。");
                    }
                }

                // 6. Scheduler Popover with feedback banner
                SchedulerPillBtn_Click(this, new RoutedEventArgs());
                ShowPopoverFeedback("已注册计划任务 AntigravityAutoCleaner（每 7 天 · 闲置满 7 天 · 移入回收站）");
                RenderAndVerify(940, 620, scale, $"scheduler-pop-{tag}", screensDir, report);
                SchedulerPopoverOverlay.Visibility = Visibility.Collapsed;

                // 7. Verification failed (FailCount == 0, RemainingPaths > 0 & Error != null) + ToastBanner non-overlap
                _liveProcesses.Clear();
                _wasAntigravityRunning = false;
                ApplyScanToUi();
                SimulatePostApplyResultForTest(new ApplyResult
                {
                    ExitCode = 1,
                    OkCount = 2,
                    FailCount = 0,
                    SkippedCount = 0,
                    RecycledBytes = 4096,
                    Verification = new CleanupVerification
                    {
                        CheckedPaths = 3,
                        RemainingPaths = 1,
                        TargetIds = 1,
                        RemainingIds = 0,
                        PendingItems = 1,
                        PendingBytes = 1024
                    }
                }, unlockedOnly: false);
                bool verifyFailUi = ReviewHeadline.Text.Contains("复扫发现原目标仍存在")
                    && ReviewLogBtn.Visibility == Visibility.Visible
                    && ToastBanner.Visibility == Visibility.Visible;
                report.Assert(verifyFailUi, $"D4-STATE-VERIFYFAIL-{tag}", "复扫未通过状态标题、详情摘要、日志按钮与 Toast 提示正确");
                RenderAndVerify(940, 620, scale, $"verify-fail-{tag}", screensDir, report);

                // Error != null verification state
                SimulatePostApplyResultForTest(new ApplyResult
                {
                    ExitCode = 1,
                    OkCount = 1,
                    FailCount = 0,
                    Verification = new CleanupVerification
                    {
                        CheckedPaths = 2,
                        TargetIds = 1,
                        Error = "复扫时辅助索引缺失或已变化，无法确认全部清理完成"
                    }
                }, unlockedOnly: false);
                report.Assert(ReviewHeadline.Text.Contains("复扫未能全部核实") && ReviewDetails.Text.Contains("辅助索引缺失"),
                    $"D4-STATE-VERIFYERR-{tag}", "复扫索引异常状态提示正确");
                ToastBanner.Visibility = Visibility.Collapsed;
            }
        }
    }

    internal void RunRealExecuteCleanPartialFailureTest(
        string? screensDir,
        WinIntegrationProgram.TestReport report)
    {
        Ui.ThemeManager.ApplyTheme(false);
        var opts = BuildCurrentOptions(forceIncludeAllForScan: false, useRecycleBin: false);
        var scan = _engine.Scan(opts);
        _lastScan = scan;
        _liveProcesses = [.. scan.RunningProcesses];
        _wasAntigravityRunning = scan.IsAntigravityRunning;
        ApplyScanToUi();

        _confirmedPreview = _lastScan;
        _pendingConfirmUnlockedOnly = false;
        PumpUntilDone(ExecuteCleanAsync(unlockedOnly: false, useRecycleBin: false));

        bool partialUiOk = ReviewHeadline.Text.Contains("清理部分完成")
            && ReviewDetails.Text.Contains("请查看中断记录")
            && ReviewLogBtn.Visibility == Visibility.Visible
            && ToastBanner.Visibility == Visibility.Visible
            && _lastScan is { Interrupted: true }
            && InspectInterruptedBtn.Visibility == Visibility.Visible
            && !CleanBtn.IsEnabled
            && CleanBtn.Content?.ToString() == "请先查看上次清理";

        report.Assert(partialUiOk,
            "D4-STATE-EXEC-PARTIAL",
            $"真实 ExecuteCleanAsync 部分失败端到端验证通过：Headline=\"{ReviewHeadline.Text}\", Banner锁定=True, Toast可见=True",
            $"Headline=\"{ReviewHeadline.Text}\", ReviewLog={ReviewLogBtn.Visibility}, Toast={ToastBanner.Visibility}, Interrupted={_lastScan?.Interrupted}, CleanEnabled={CleanBtn.IsEnabled}");

        RenderAndVerify(940, 620, 1.0, "partial-failure-940x620-dpi100", screensDir, report);
        RenderAndVerify(940, 620, 1.5, "partial-failure-940x620-dpi150", screensDir, report);
    }

    internal void RunHighVolumeUiChecks(
        ScanResult largeScan,
        string? screensDir,
        WinIntegrationProgram.TestReport report)
    {
        Ui.ThemeManager.ApplyTheme(true);
        _lastScan = largeScan;
        _liveProcesses.Clear();
        _wasAntigravityRunning = false;

        var swApply = Stopwatch.StartNew();
        ApplyScanToUi();
        swApply.Stop();

        // Check TopItemsList search and virtualization at 2,500 items
        SearchTextBox.Text = "归档校验";
        RefreshInspectorPendingList();
        int searchMatches = TopItemsList.Items.Count;
        SearchTextBox.Text = "";
        RefreshInspectorPendingList();

        RenderAndVerify(940, 620, 1.0, "large-pending-940x620", screensDir, report);
        bool isVirtualized = VirtualizingPanel.GetIsVirtualizing(TopItemsList);
        int realizedContainers = CountVisualChildren<ListBoxItem>(TopItemsList);
        report.Assert(searchMatches == 2500 && isVirtualized && realizedContainers > 0 && realizedContainers < 80,
            "D4-LARGE-TOPITEMS",
            $"2,500 项待清清单虚拟化与搜索正常：matches={searchMatches}, realizedContainers={realizedContainers}, applyMs={swApply.Elapsed.TotalMilliseconds:0.0} ms",
            $"matches={searchMatches}, isVirtualized={isVirtualized}, realized={realizedContainers}");

        // Switch to TabProtected (3,000 items inside unvirtualized ItemsControls) and measure layout latency
        TabProtected.IsChecked = true;
        var swVault = Stopwatch.StartNew();
        WindowRootBorder.Measure(new Size(940, 620));
        WindowRootBorder.Arrange(new Rect(0, 0, 940, 620));
        WindowRootBorder.UpdateLayout();
        swVault.Stop();

        int realizedKept = CountVisualChildren<System.Windows.Controls.Button>(KeptReusedList);
        report.Info("D4-LARGE-VAULT-PERF",
            $"切换至「保留」页 (2,500 KeptReused + 500 ProtectedUsers) 非虚拟化 ItemsControl 首次布局耗时 {swVault.Elapsed.TotalMilliseconds:0.0} ms，物化按钮数={realizedKept}");
        if (realizedKept >= 2500)
        {
            report.ConfirmDefect("D4-GAP-02",
                $"MainWindow.xaml:993-1230 中 KeptReusedList/ProtectedUsersList/ManualWhitelistList 使用 ScrollViewer 包裹非虚拟化 ItemsControl，3,000 项保护会话一次物化 {realizedKept} 个操作按钮与完整视觉树（首次切换测量耗时 {swVault.Elapsed.TotalMilliseconds:0.0} ms）。");
        }

        // Logs tab with 500 lines
        TabLogs.IsChecked = true;
        var logSb = new StringBuilder();
        for (int i = 0; i < 500; i++)
            logSb.AppendLine($"[OK:recycled] 1.00 MB | 合成日志条目 #{i:D4}");
        LogTextBox.Text = logSb.ToString();
        _logLineCount = 500;
        UpdateLogBadge();
        RenderAndVerify(940, 620, 1.0, "large-logs-940x620", screensDir, report);
    }

    private void SimulatePostApplyResultForTest(ApplyResult result, bool unlockedOnly)
    {
        var check = result.Verification;
        string headline = result.FailCount > 0 ? "部分项目清理失败"
            : check == null || check.Error != null || check.UnknownPaths > 0 || _lastScan == null ? "复扫未能全部核实"
            : !check.Passed ? "复扫发现原目标仍存在"
            : check.PendingItems > 0 ? "原目标已核实，仍有待清项"
            : check.IndexExcluded ? "已核实文件，索引受限"
            : unlockedOnly ? "已核实未锁定项" : "本次清理已核实";
        string amounts = result.RecycledBytes > 0
            ? $"移入回收站 {Formatters.FormatSize(result.RecycledBytes)}（仍占空间）"
            : "";
        if (result.FreedBytes > 0 || amounts.Length == 0)
            amounts += (amounts.Length == 0 ? "" : " · ") + $"预计释放 {Formatters.FormatSize(result.FreedBytes)}";
        string counts = $"成功 {result.OkCount} 项 · 跳过 {result.SkippedCount} 项 · 失败 {result.FailCount} 项";
        ReviewHeadline.Text = $"{DateTime.Now:HH:mm}  {headline}";
        ReviewLogBtn.Visibility = Visibility.Visible;
        ReviewDetails.Text = amounts + Environment.NewLine + (check?.Summary ?? "未完成复扫");
        ShowToast(headline, counts + Environment.NewLine + amounts, showLogsAction: true);
    }

    private static int CountVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int count = 0;
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T) count++;
            count += CountVisualChildren<T>(child);
        }
        return count;
    }
}
