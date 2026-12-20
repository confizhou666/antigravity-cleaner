using System.Diagnostics;
using System.Reflection;
using System.Windows;

namespace AntigravityCleaner
{
    public partial class MainWindow
    {
        internal (double ApplyUiMs, double TabProtectedLayoutMs, double SearchFilterMs) RunPerfBenchUiPass(ScanResult scan)
        {
            var sw = Stopwatch.StartNew();
            _lastScan = scan;
            _liveProcesses.Clear();
            _wasAntigravityRunning = false;
            ApplyTaskStatusToUi(new ScheduledTaskStatus(), new SchedulerState(), false);
            TabTopFiles.IsChecked = true;
            ApplyScanToUi();
            WindowRootBorder.Measure(new Size(1100, 720));
            WindowRootBorder.Arrange(new Rect(0, 0, 1100, 720));
            WindowRootBorder.UpdateLayout();
            double applyUiMs = sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            TabProtected.IsChecked = true;
            WindowRootBorder.Measure(new Size(1100, 720));
            WindowRootBorder.Arrange(new Rect(0, 0, 1100, 720));
            WindowRootBorder.UpdateLayout();
            double tabProtectedMs = sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            TabTopFiles.IsChecked = true;
            SearchTextBox.Text = "Subagent";
            RefreshInspectorPendingList();
            WindowRootBorder.UpdateLayout();
            SearchTextBox.Text = "";
            RefreshInspectorPendingList();
            WindowRootBorder.UpdateLayout();
            double searchFilterMs = sw.Elapsed.TotalMilliseconds;

            return (applyUiMs, tabProtectedMs, searchFilterMs);
        }
    }
}

namespace AntigravityCleaner.PerfBench
{
    internal sealed record UiIterationSample(
        int Index,
        double ApplyUiMs,
        double TabProtectedLayoutMs,
        double SearchFilterMs,
        long TotalAllocatedBytes,
        long WorkingSetBytes,
        long PeakWorkingSetBytes,
        double CpuMs,
        ulong ReadTransferBytes,
        ulong ReadOperations);

    internal sealed record UiBenchResult(
        int Scale,
        int Repetitions,
        double MedianApplyUiMs,
        double P95ApplyUiMs,
        double MeanApplyUiMs,
        double MinApplyUiMs,
        double MaxApplyUiMs,
        double MedianTabProtectedLayoutMs,
        double P95TabProtectedLayoutMs,
        double MeanTabProtectedLayoutMs,
        double MinTabProtectedLayoutMs,
        double MaxTabProtectedLayoutMs,
        double MedianSearchFilterMs,
        double P95SearchFilterMs,
        double MeanSearchFilterMs,
        double MinSearchFilterMs,
        double MaxSearchFilterMs,
        long MedianTotalAllocBytes,
        long PeakWorkingSetBytes,
        int ProtectedVaultCount,
        int ActionCount,
        int TargetConvCount,
        int FailureCount,
        ScanOutputDigest OutputDigest,
        List<UiIterationSample> Samples);

    internal static class UiBenchmarkRunner
    {
        internal static UiBenchResult Run(DatasetManifest m, int repetitions)
        {
            if (repetitions < 1)
                throw new ArgumentOutOfRangeException(nameof(repetitions), "Repetitions must be >= 1.");

            if (System.Windows.Application.Current == null)
            {
                // Use reflection so the exact same PerfBench builds cleanly on 3.5.0 (which lacks SuppressStartupForTests)
                // as well as 3.6.0+ without modifying 3.5.0 source code.
                typeof(App)
                    .GetProperty("SuppressStartupForTests", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    ?.SetValue(null, true);
                var app = new App
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown
                };
                app.InitializeComponent();
            }

            var engine = DatasetGenerator.CreateEngine(m, online: false);
            var opts = new CleanupOptions
            {
                UseRecycleBin = false,
                GraceMinutes = 15,
                IncludeDeletedTrees = true,
                IncludeSubagents = true,
                IncludeOrphans = true,
                IncludeUpdater = true,
                IncludeCaches = true,
                IncludeVacuum = true
            };
            ScanResult scan = engine.Scan(opts);
            ScanOutputDigest outputDigest = BenchmarkRunner.ComputeOutputDigest(scan);
            int failureCount = (scan.DbLoadFailed || scan.Interrupted) ? 1 : 0;

            var proc = Process.GetCurrentProcess();
            var window = new MainWindow(engine);
            try
            {
                var samples = new List<UiIterationSample>(repetitions);
                var applySamples = new double[repetitions];
                var protSamples = new double[repetitions];
                var searchSamples = new double[repetitions];
                var allocSamples = new long[repetitions];

                for (int i = 0; i < repetitions; i++)
                {
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
                    GC.WaitForPendingFinalizers();
                    proc.Refresh();
                    var cpuBefore = proc.TotalProcessorTime;
                    var ioBefore = NativeIo.ReadCurrent(proc);
                    long allocBefore = GC.GetTotalAllocatedBytes(precise: true);

                    var (a, p, s) = window.RunPerfBenchUiPass(scan);

                    long totalAlloc = Math.Max(0, GC.GetTotalAllocatedBytes(precise: true) - allocBefore);
                    var ioAfter = NativeIo.ReadCurrent(proc);
                    proc.Refresh();

                    double applyRounded = Math.Round(a, 3);
                    double protRounded = Math.Round(p, 3);
                    double searchRounded = Math.Round(s, 3);

                    applySamples[i] = applyRounded;
                    protSamples[i] = protRounded;
                    searchSamples[i] = searchRounded;
                    allocSamples[i] = totalAlloc;

                    samples.Add(new UiIterationSample(
                        Index: i + 1,
                        ApplyUiMs: applyRounded,
                        TabProtectedLayoutMs: protRounded,
                        SearchFilterMs: searchRounded,
                        TotalAllocatedBytes: totalAlloc,
                        WorkingSetBytes: proc.WorkingSet64,
                        PeakWorkingSetBytes: proc.PeakWorkingSet64,
                        CpuMs: (proc.TotalProcessorTime - cpuBefore).TotalMilliseconds,
                        ReadTransferBytes: ioAfter.ReadTransferCount - ioBefore.ReadTransferCount,
                        ReadOperations: ioAfter.ReadOperationCount - ioBefore.ReadOperationCount));
                }

                Array.Sort(applySamples);
                Array.Sort(protSamples);
                Array.Sort(searchSamples);
                Array.Sort(allocSamples);

                return new UiBenchResult(
                    Scale: m.Scale,
                    Repetitions: repetitions,
                    MedianApplyUiMs: Math.Round(BenchmarkRunner.Percentile(applySamples, 0.50), 3),
                    P95ApplyUiMs: Math.Round(BenchmarkRunner.Percentile(applySamples, 0.95), 3),
                    MeanApplyUiMs: Math.Round(applySamples.Average(), 3),
                    MinApplyUiMs: applySamples[0],
                    MaxApplyUiMs: applySamples[^1],
                    MedianTabProtectedLayoutMs: Math.Round(BenchmarkRunner.Percentile(protSamples, 0.50), 3),
                    P95TabProtectedLayoutMs: Math.Round(BenchmarkRunner.Percentile(protSamples, 0.95), 3),
                    MeanTabProtectedLayoutMs: Math.Round(protSamples.Average(), 3),
                    MinTabProtectedLayoutMs: protSamples[0],
                    MaxTabProtectedLayoutMs: protSamples[^1],
                    MedianSearchFilterMs: Math.Round(BenchmarkRunner.Percentile(searchSamples, 0.50), 3),
                    P95SearchFilterMs: Math.Round(BenchmarkRunner.Percentile(searchSamples, 0.95), 3),
                    MeanSearchFilterMs: Math.Round(searchSamples.Average(), 3),
                    MinSearchFilterMs: searchSamples[0],
                    MaxSearchFilterMs: searchSamples[^1],
                    MedianTotalAllocBytes: (long)Math.Round(BenchmarkRunner.Percentile(allocSamples, 0.50)),
                    PeakWorkingSetBytes: samples.Max(s => s.PeakWorkingSetBytes),
                    ProtectedVaultCount: outputDigest.ProtectedConvCount,
                    ActionCount: outputDigest.ActionCount,
                    TargetConvCount: outputDigest.TargetConvCount,
                    FailureCount: failureCount,
                    OutputDigest: outputDigest,
                    Samples: samples);
            }
            finally
            {
                window.Close();
            }
        }
    }
}
