using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner;

// This executable is built separately. There is no fault-injection CLI in the product.
internal static class Pressure
{
    static void Require(bool value, string what)
    {
        if (!value) throw new InvalidOperationException(what);
        Console.WriteLine("PASS " + what);
    }

    static CleanerEngine Isolated(string root) => new(Path.Combine(root, "app"), Path.Combine(root, "profile"),
        Path.Combine(root, "roam"), Path.Combine(root, "legacy"), Path.Combine(root, "updater"))
    { TestRunningProcesses = () => [] };

    static SqliteConnection Open(string db)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = db, Pooling = false, DefaultTimeout = 2 }.ToString());
        conn.Open();
        return conn;
    }

    static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    static string Seed(CleanerEngine e, int count)
    {
        Directory.CreateDirectory(e.SelfDir);
        Directory.CreateDirectory(e.ConvDir);
        var owner = Guid.NewGuid().ToString("D");
        var old = DateTime.UtcNow.AddDays(-14);
        using var db = Open(e.SummariesDbPath);
        Exec(db, $"""
            CREATE TABLE conversation_summaries(conversation_id TEXT PRIMARY KEY, parent_conversation_id TEXT,
              nesting_depth INTEGER, agent_name TEXT, title TEXT, status TEXT, not_fully_idle INTEGER,
              killed INTEGER, source TEXT, last_modified_time TEXT);
            INSERT INTO conversation_summaries VALUES ('{owner}',NULL,0,'','项目整理','CASCADE_RUN_STATUS_IDLE',0,0,'','{old:O}');
            """);
        LegacyConversationFixture.Create(Path.Combine(e.ConvDir, owner + ".db"), owner);
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT INTO conversation_summaries VALUES ($id,'{owner}',1,'worker','归档校验','CASCADE_RUN_STATUS_IDLE',0,0,'','{old:O}')";
        var param = cmd.Parameters.Add("$id", SqliteType.Text);
        for (int i=0; i<count; i++)
        {
            string id = Guid.NewGuid().ToString("D");
            param.Value = id;
            cmd.ExecuteNonQuery();
            string file = Path.Combine(e.ConvDir, id + ".db");
            LegacyConversationFixture.Create(file, id);
            File.SetLastWriteTimeUtc(file, old);
        }
        tx.Commit();
        return owner;
    }

    static void LateChanges(string root)
    {
        var e = Isolated(Path.Combine(root, "late-file"));
        var opts = new CleanupOptions { UseRecycleBin = false };
        Seed(e, 1);
        string id = e.Scan(opts).TargetConvIdsForDb.Single();
        string dir = Directory.CreateDirectory(Path.Combine(e.BrainDir, id)).FullName;
        Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddDays(-12));
        string deliverable = Path.Combine(dir, "deliverable.md");
        var result = e.Apply(e.Scan(opts), opts, onLog: line =>
        {
            if (line.StartsWith("[OK:", StringComparison.Ordinal) && !File.Exists(deliverable))
                File.WriteAllText(deliverable, "keep");
        });
        Require(result.ExitCode == 1 && result.OkCount == 1 && File.ReadAllText(deliverable) == "keep"
            && File.Exists(e.MarkerPath) && result.Verification?.RemainingIds == 1,
            "late work file retained, partial action locked and index preserved");

        var f = Isolated(Path.Combine(root, "late-root"));
        var owner = Seed(f, 1);
        string rootFile = Path.Combine(f.ConvDir, owner + ".db");
        using (var db = Open(f.SummariesDbPath))
            Exec(db, $"DELETE FROM conversation_summaries WHERE conversation_id='{owner}'");
        File.Delete(rootFile);
        opts.ConfirmedDeletedRoots.Add(owner);
        var preview = f.Scan(opts);
        var late = f.Apply(preview, opts, onProgress: (_, _, label) =>
        {
            if (label.StartsWith("正在清理 SQLite", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(f.BrowserRecDir);
                Directory.CreateDirectory(Path.Combine(f.BrowserRecDir, owner));
            }
        });
        Require(preview.TargetConvIdsForDb.Count == 1 && late.ExitCode == 1 && File.Exists(f.MarkerPath)
            && late.Verification?.RemainingIds == 1 && Directory.Exists(Path.Combine(f.BrowserRecDir, owner)),
            "recreated owner recording vetoes index commit");

        var g = Isolated(Path.Combine(root, "active-root"));
        var live = Seed(g, 1);
        var changed = g.Apply(g.Scan(opts), opts, onProgress: (_, _, label) =>
        {
            if (!label.StartsWith("正在清理 SQLite", StringComparison.Ordinal)) return;
            using var db = Open(g.SummariesDbPath);
            Exec(db, $"UPDATE conversation_summaries SET not_fully_idle=1 WHERE conversation_id='{live}'");
        });
        Require(changed.ExitCode == 1 && File.Exists(g.MarkerPath) && changed.Verification?.RemainingIds == 1,
            "owner starts work during file phase, index preserved");
    }

    static void CrashCase(string root)
    {
        var child = new ProcessStartInfo(Environment.ProcessPath!)
        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath)!.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            child.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        child.Environment["TEMP"] = root;
        child.Environment["TMP"] = root;
        child.ArgumentList.Add("--crash-child");
        using var process = Process.Start(child)!;
        if (!process.WaitForExit(60000)) { process.Kill(); throw new TimeoutException(); }
        Require(process.ExitCode == 73, "forced exit after first file");
        var e = Isolated(Directory.GetDirectories(root, "fault-*").Single());
        var opts = new CleanupOptions { UseRecycleBin = false };
        var scan = e.Scan(opts);
        Require(scan.Interrupted && e.Apply(scan, opts).ExitCode == 2 &&
            Directory.GetFiles(e.ConvDir, "*.db").Length == 3, "restart refuses to resume, 3 remaining files");
        using var conn = Open(e.SummariesDbPath);
        using var check = conn.CreateCommand();
        check.CommandText = "SELECT count(*) FROM conversation_summaries";
        Require((long)check.ExecuteScalar()! == 4, "all 4 rows survive abrupt exit");
        e.InspectInterruption(true);
        Require(!File.Exists(e.MarkerPath) && Directory.GetFiles(e.ConvDir, "*.db").Length == 3,
            "acknowledgment only archives the interruption");
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--crash-child"])
        {
            var fault = Directory.CreateTempSubdirectory("fault-");
            var e = Isolated(fault.FullName);
            Seed(e, 3);
            var opts = new CleanupOptions { UseRecycleBin = false };
            e.Apply(e.Scan(opts), opts, onLog: line =>
            {
                if (line.StartsWith("[OK:", StringComparison.Ordinal)) Environment.Exit(73);
            });
            return 1;
        }
        var tmp = Directory.CreateTempSubdirectory("agc-pressure-");
        try
        {
            var engine = Isolated(tmp.FullName);
            var opts = new CleanupOptions { UseRecycleBin = false };
            var owner = Seed(engine, 10000);
            var sw = Stopwatch.StartNew();
            var cold = engine.Scan(opts);
            double first = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            var hot = engine.ReevaluateFromSnapshot(opts)!;
            double next = sw.Elapsed.TotalMilliseconds;
            Require(cold.TargetConvIdsForDb.Count == 10000 && !cold.TargetConvIdsForDb.Contains(owner)
                && cold.TargetConvIdsForDb.SetEquals(hot.TargetConvIdsForDb), "10000 eligible legacy children, 1 root retained");
            Console.WriteLine($"Cold {first:F1} ms, snapshot {next:F1} ms");
            var readOpts = new CleanupOptions { DryRunCli = true };
            using (var writer = Open(engine.SummariesDbPath))
            {
                Exec(writer, "PRAGMA journal_mode=WAL");
                Exec(writer, $"BEGIN IMMEDIATE; UPDATE conversation_summaries SET not_fully_idle=1 WHERE conversation_id='{owner}'");
                var during = Task.Run(() => engine.Scan(readOpts)).GetAwaiter().GetResult();
                Require(!during.DbLoadFailed && during.TargetConvIdsForDb.SetEquals(cold.TargetConvIdsForDb),
                    "concurrent reader sees committed snapshot");
                Exec(writer, "COMMIT");
                Require(engine.Apply(cold, opts).ExitCode == 2 && Directory.GetFiles(engine.ConvDir).Length == 10001,
                    "changed parent cancels all 10000 actions before deletion");
            }
            File.WriteAllText(engine.SummariesDbPath, "broken");
            var bad = engine.Scan(opts);
            Require(bad.DbLoadFailed && bad.TargetConvIdsForDb.Count == 0
                && Directory.GetFiles(engine.ConvDir).Length == 10001, "damaged index retains all 10001 files");
            CrashCase(tmp.FullName);
            LateChanges(tmp.FullName);
            var app = new App();
            app.InitializeComponent();
            Ui.UiText.ApplyLanguage(false);
            var ui = Isolated(Path.Combine(tmp.FullName, "ui"));
            Seed(ui, 260);
            var window = new MainWindow(ui);
            try { window.CheckLayout(ui.Scan(opts), args is ["--screens"]); }
            finally { window.Close(); }
            return 0;
        }
        finally
        {
            SafeDeleter.CheckAncestors(tmp.FullName);
            if (tmp.Parent!.FullName == new DirectoryInfo(Path.GetTempPath()).FullName.TrimEnd(Path.DirectorySeparatorChar)
                && tmp.Name.StartsWith("agc-pressure-", StringComparison.Ordinal)) tmp.Delete(true);
        }
    }
}

public partial class MainWindow
{
    internal void CheckLayout(ScanResult scan, bool screens)
    {
        _lastScan = scan;
        _liveProcesses.Clear();
        _wasAntigravityRunning = false;
        ApplyTaskStatusToUi(new ScheduledTaskStatus(), new SchedulerState(), false);
        ApplyScanToUi();
        SearchTextBox.Text = "归档校验";
        RefreshInspectorPendingList();
        if (TopItemsList.Items.Count != 260) throw new InvalidOperationException("260 item search");
        SearchTextBox.Text = "";
        RefreshInspectorPendingList();
        void Render(int w, int h, string name)
        {
            WindowRootBorder.Measure(new Size(w, h));
            WindowRootBorder.Arrange(new Rect(0,0,w,h));
            WindowRootBorder.UpdateLayout();
            var bitmap = new RenderTargetBitmap(w,h,96,96,PixelFormats.Pbgra32);
            bitmap.Render(WindowRootBorder);
            if (CleanBtn.ActualWidth <= 0 || HeroSizeText.ActualHeight <= 0 ||
                WindowRootBorder.DesiredSize.Height > h || WindowRootBorder.DesiredSize.Width > w)
                throw new InvalidOperationException("invalid layout " + name);
            if (screens)
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(AppContext.BaseDirectory, name + ".png"));
                encoder.Save(stream);
            }
            Console.WriteLine("PASS layout " + name);
        }
        foreach (var (dark, w, h) in new[] { (false,1100,720), (true,940,620) })
        {
            Ui.ThemeManager.ApplyTheme(dark);
            Render(w,h,"home-" + w);
            var group = new MissingRoot(Guid.NewGuid().ToString("D"), 5, "测试会话")
            {
                Bytes = 3302104, WorkflowCount = 5, WorkflowSteps = [4], Observation = "absent-again",
                FirstMissingUtc = DateTimeOffset.Now.AddHours(-26), MissingSamples = 2,
                LastPresentUtc = DateTimeOffset.Now.AddDays(-2), LastMissingUtc = DateTimeOffset.Now.AddMinutes(-3)
            };
            scan.MissingRoots.Add(new MissingRoot(Guid.NewGuid().ToString("D"), 2, "旧会话") { Bytes = 8000000 });
            scan.MissingRoots.Add(new MissingRoot(Guid.NewGuid().ToString("D"), 3, "首次缺失")
            {
                Bytes = 2181200, Observation = "disappeared", MissingSamples = 1, FirstMissingUtc = DateTimeOffset.Now,
                LastPresentUtc = DateTimeOffset.Now.AddHours(-1), LastMissingUtc = DateTimeOffset.Now
            });
            MissingReviewOpen_Click(this, new RoutedEventArgs());
            if (_reviewBoxes.Count != 2 || _reviewBoxes.Values.Any(c => c.IsChecked == true))
                throw new InvalidOperationException("recent groups should start unchecked");
            MissingCancel_Click(this, new RoutedEventArgs());
            scan.MissingRoots.Add(group);
            MissingReviewOpen_Click(this, new RoutedEventArgs());
            if (!MissingSelection.Text.Contains("未勾选提前清理")) throw new InvalidOperationException("unexpected default selection");
            _reviewBoxes[group.RootId].IsChecked = true;
            if (!MissingSelection.Text.Contains("已勾选 1 组") || !MissingSelection.Text.Contains("5 个子会话"))
                throw new InvalidOperationException("selection scope");
            Render(w,h,"missing-" + w);
            MissingCancel_Click(this,new RoutedEventArgs());
            scan.MissingRoots.Clear();
            var normal = _lastScan;
            _lastScan = new ScanResult { DbLoadFailed = true, Interrupted = true, DbLoadError = "SQLite Error 14" };
            ApplyScanToUi();
            if (CleanBtn.IsEnabled || InspectInterruptedBtn.Visibility != Visibility.Visible)
                throw new InvalidOperationException("lock and index failure");
            Render(w,h,"blocked-" + w);
            _lastScan = new ScanResult();
            ApplyScanToUi();
            if (CleanBtn.IsEnabled) throw new InvalidOperationException("empty list");
            Render(w,h,"empty-" + w);
            _lastScan = normal;
            ApplyScanToUi();
        }
    }
}
