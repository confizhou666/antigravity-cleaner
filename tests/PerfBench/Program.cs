using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner.PerfBench;

internal static class Program
{
    private static readonly string[] DefaultScenarioOrder =
    [
        "cold",
        "repeat",
        "snapshot",
        "delta1",
        "delta5",
        "delta50",
        "online-wal",
        "offline"
    ];

    private static readonly string[] OptionalScenarios =
    [
        "ui",
        "apply-groups",
        "apply-groups-permanent",
        "apply-groups-recycle"
    ];

    private static int ApplyGroupsBatchSize
    {
        get
        {
            string? raw = Environment.GetEnvironmentVariable("AGC_BENCH_GROUP_SIZE");
            if (string.IsNullOrWhiteSpace(raw)) return 25;
            if (int.TryParse(raw, out int size) && size is >= 1 and <= 1000) return size;
            throw new ArgumentOutOfRangeException(nameof(ApplyGroupsBatchSize), "Expected 1 to 1000.");
        }
    }

    private static bool IsApplyGroupsScenario(string scenario)
        => scenario is "apply-groups" or "apply-groups-permanent" or "apply-groups-recycle";

    private static readonly int[] DefaultScales = [100, 1000, 10000, 50000];

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions CaseInsensitiveJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private sealed class CliConfig
    {
        public int[] Scales { get; set; } = DefaultScales;
        public int Runs { get; set; } = 10;
        public string[] Scenarios { get; set; } = DefaultScenarioOrder;
        public bool IncludeUi { get; set; }
        public bool InProcess { get; set; }
        public bool KeepData { get; set; }
        public string? DataDir { get; set; }
        public string? JsonOut { get; set; }
        public string? MdOut { get; set; }
        public string? CompareBaseline { get; set; }
        public string? CompareCandidate { get; set; }
        public string? DumpDecisionsOut { get; set; }
        public string? DiffDecisionsBaseline { get; set; }
        public string? DiffDecisionsCandidate { get; set; }
        public bool WorkerMode { get; set; }
        public string? WorkerScenario { get; set; }
        public string? WorkerOut { get; set; }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        if (!TryParseArgs(args, out var cfg, out string? error))
        {
            if (!string.IsNullOrEmpty(error))
                Console.Error.WriteLine("[参数错误] " + error);
            PrintHelp();
            return string.IsNullOrEmpty(error) ? 0 : 64;
        }

        string commandLine = SanitizeCommandLine(args);

        if (cfg.CompareBaseline != null && cfg.CompareCandidate != null)
            return RunCompare(cfg.CompareBaseline, cfg.CompareCandidate, cfg.MdOut);

        if (cfg.DiffDecisionsBaseline != null && cfg.DiffDecisionsCandidate != null)
            return RunDiffDecisions(cfg.DiffDecisionsBaseline, cfg.DiffDecisionsCandidate, cfg.MdOut, cfg.JsonOut);

        if (cfg.DumpDecisionsOut != null)
            return RunDumpDecisions(cfg, commandLine);

        if (cfg.WorkerMode)
            return RunWorker(cfg);

        return RunSuite(cfg, commandLine);
    }

    private static bool TryParseArgs(string[] args, out CliConfig cfg, out string? error)
    {
        cfg = new CliConfig();
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "--help":
                case "-h":
                    return false;
                case "--scales":
                    if (++i >= args.Length) { error = "--scales 缺少参数"; return false; }
                    var parsedScales = new List<int>();
                    foreach (string part in args[i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!int.TryParse(part, out int n) || n < 20)
                        {
                            error = $"无效规模: {part} (必须为 >= 20 的整数)";
                            return false;
                        }
                        parsedScales.Add(n);
                    }
                    if (parsedScales.Count == 0) { error = "--scales 不能为空"; return false; }
                    cfg.Scales = parsedScales.ToArray();
                    break;
                case "--runs":
                    if (++i >= args.Length || !int.TryParse(args[i], out int runs) || runs < 1)
                    {
                        error = "--runs 必须为 >= 1 的整数";
                        return false;
                    }
                    cfg.Runs = runs;
                    break;
                case "--scenarios":
                    if (++i >= args.Length) { error = "--scenarios 缺少参数"; return false; }
                    var list = args[i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(s => s.ToLowerInvariant()).ToArray();
                    if (list.Length == 0) { error = "--scenarios 不能为空"; return false; }
                    foreach (string s in list)
                    {
                        if (!DefaultScenarioOrder.Contains(s) && !OptionalScenarios.Contains(s))
                        {
                            error = $"未知场景: {s}";
                            return false;
                        }
                    }
                    cfg.Scenarios = list;
                    break;
                case "--include-ui":
                    cfg.IncludeUi = true;
                    break;
                case "--in-process":
                    cfg.InProcess = true;
                    break;
                case "--keep-data":
                    cfg.KeepData = true;
                    break;
                case "--data-dir":
                    if (++i >= args.Length) { error = "--data-dir 缺少参数"; return false; }
                    cfg.DataDir = args[i];
                    break;
                case "--json-out":
                    if (++i >= args.Length) { error = "--json-out 缺少参数"; return false; }
                    cfg.JsonOut = args[i];
                    break;
                case "--md-out":
                    if (++i >= args.Length) { error = "--md-out 缺少参数"; return false; }
                    cfg.MdOut = args[i];
                    break;
                case "--compare":
                    if (i + 2 >= args.Length) { error = "--compare 需要两个 JSON 文件路径"; return false; }
                    cfg.CompareBaseline = args[++i];
                    cfg.CompareCandidate = args[++i];
                    break;
                case "--dump-decisions":
                    if (++i >= args.Length) { error = "--dump-decisions 缺少输出路径参数"; return false; }
                    cfg.DumpDecisionsOut = args[i];
                    break;
                case "--diff-decisions":
                    if (i + 2 >= args.Length) { error = "--diff-decisions 需要两个决策转储 JSON 文件路径"; return false; }
                    cfg.DiffDecisionsBaseline = args[++i];
                    cfg.DiffDecisionsCandidate = args[++i];
                    break;
                case "--worker":
                    cfg.WorkerMode = true;
                    break;
                case "--worker-scenario":
                    if (++i >= args.Length) { error = "--worker-scenario 缺少参数"; return false; }
                    cfg.WorkerScenario = args[i].ToLowerInvariant();
                    break;
                case "--worker-out":
                    if (++i >= args.Length) { error = "--worker-out 缺少参数"; return false; }
                    cfg.WorkerOut = args[i];
                    break;
                default:
                    error = $"无法识别参数: {a}";
                    return false;
            }
        }

        return true;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            AntigravityCleaner PerfBench - 隔离合成数据集性能基准与脱敏决策对照工具
            用法:
              PerfBench [选项]

            选项:
              --scales 100,1000,10000,50000          测试规模列表 (默认 100,1000,10000,50000)
              --runs 10                              每个场景重复测量次数 (默认 10)
              --scenarios <list>                     场景子集: cold,repeat,snapshot,delta1,delta5,delta50,online-wal,offline[,ui,apply-groups]
              --include-ui                           追加 WPF UI 布局与列表绑定基准 (独立进程)
              --in-process                           在单进程内顺序跑全部场景 (默认每个场景独立子进程以隔离 PeakWorkingSet64)
              --data-dir <path>                      指定隔离合成数据集根路径 (默认自动创建临时目录并自动清理)
              --keep-data                            保留生成的合成数据集以便反复比对
              --json-out <path>                      输出结构化 JSON 报告路径
              --md-out <path>                        输出 Markdown 报告路径
              --compare <base.json> <new.json>       对比两份 PerfBench JSON 报告 (含核心场景与 WPF UI 对照)
              --dump-decisions <out.json>            对 --data-dir 指定的不可变合成数据集执行只读冷扫并导出脱敏决策 JSON
              --diff-decisions <base.json> <cand.json> [--md-out <path>] [--json-out <path>]
                                                     校验数据集指纹一致并输出逐 ID 脱敏决策差异
            """);
    }

    private static string GetProductVersion()
    {
        var asm = Assembly.GetExecutingAssembly();
        string? meta = asm.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "ProductVersion")?.Value;
        if (!string.IsNullOrWhiteSpace(meta))
            return meta;

        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }

        var v = asm.GetName().Version;
        return v != null ? $"{v.Major}.{v.Minor}.{v.Build}" : "unknown";
    }

    private static string GetEngineSourceSha256()
    {
        var asm = Assembly.GetExecutingAssembly();
        return asm.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "EngineSourceSha256")?.Value ?? "";
    }

    private static string GetTestAssemblySha256()
    {
        string? path = Assembly.GetExecutingAssembly().Location;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return "";

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static string SanitizeCommandLine(string[] args)
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var parts = new List<string>(args.Length + 1) { "PerfBench" };
        foreach (string raw in args)
        {
            string s = raw;
            if (!string.IsNullOrEmpty(userProfile))
                s = s.Replace(userProfile, "<USERPROFILE>", StringComparison.OrdinalIgnoreCase);
            if (s.IndexOfAny([' ', '\t', '"']) >= 0)
                s = "\"" + s.Replace("\"", "\\\"") + "\"";
            parts.Add(s);
        }
        return string.Join(' ', parts);
    }

    private static void WriteTextFile(string filePath, string content)
    {
        string full = Path.GetFullPath(filePath);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(full, content, new UTF8Encoding(false));
    }

    private static int RunCompare(string baselinePath, string candidatePath, string? mdOut)
    {
        var baseline = JsonSerializer.Deserialize<BenchmarkReport>(File.ReadAllText(baselinePath, Encoding.UTF8), CaseInsensitiveJsonOptions)
            ?? throw new InvalidDataException($"无法解析基线 JSON: {baselinePath}");
        var candidate = JsonSerializer.Deserialize<BenchmarkReport>(File.ReadAllText(candidatePath, Encoding.UTF8), CaseInsensitiveJsonOptions)
            ?? throw new InvalidDataException($"无法解析对照 JSON: {candidatePath}");

        string md = BenchmarkRunner.RenderComparisonMarkdown(baseline, candidate);
        Console.WriteLine(md);
        if (!string.IsNullOrWhiteSpace(mdOut))
            WriteTextFile(mdOut, md);
        return 0;
    }

    private static int RunDumpDecisions(CliConfig cfg, string commandLine)
    {
        if (string.IsNullOrWhiteSpace(cfg.DataDir))
        {
            Console.Error.WriteLine("[参数错误] --dump-decisions 必须配合 --data-dir <scaleRoot> 使用。");
            return 64;
        }

        string scaleRoot = cfg.DataDir;
        if (!File.Exists(Path.Combine(scaleRoot, "manifest.json")))
        {
            if (cfg.Scales.Length == 1)
            {
                string nested = Path.Combine(scaleRoot, $"scale-{cfg.Scales[0]}");
                if (File.Exists(Path.Combine(nested, "manifest.json")))
                    scaleRoot = nested;
            }
        }

        if (!File.Exists(Path.Combine(scaleRoot, "manifest.json")))
        {
            Console.Error.WriteLine($"[错误] 在指定目录未找到 manifest.json: {scaleRoot}");
            return 2;
        }

        var manifest = DatasetGenerator.LoadManifest(scaleRoot);
        var fpBefore = DatasetGenerator.ComputeDatasetFingerprint(scaleRoot, manifest);

        var opts = new CleanupOptions
        {
            UseRecycleBin = false,
            DryRunCli = true,
            GraceMinutes = 15,
            IncludeDeletedTrees = true,
            IncludeSubagents = true,
            IncludeOrphans = true,
            IncludeUpdater = true,
            IncludeCaches = true,
            IncludeVacuum = true
        };

        ScanResult scan;
        using (var guard = new DatasetFileSnapshotGuard())
        {
            guard.SnapshotDirectory(manifest.SelfDir);
            var engine = DatasetGenerator.CreateEngine(manifest, online: false);
            scan = engine.ScanColdForBenchmark(opts);
        }

        var fpAfter = DatasetGenerator.ComputeDatasetFingerprint(scaleRoot, manifest);
        if (!string.Equals(fpBefore.Sha256, fpAfter.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"[安全失败] --dump-decisions 执行前后数据集指纹发生变化: before={fpBefore.Sha256}, after={fpAfter.Sha256}");
            return 3;
        }

        var dump = BenchmarkRunner.BuildDecisionDump(
            scan: scan,
            fingerprint: fpBefore,
            productVersion: GetProductVersion(),
            engineSourceSha256: GetEngineSourceSha256(),
            testAssemblySha256: GetTestAssemblySha256(),
            commandLine: commandLine);

        WriteTextFile(cfg.DumpDecisionsOut!, JsonSerializer.Serialize(dump, IndentedJsonOptions));
        Console.WriteLine(
            $"[决策转储] Version={dump.ProductVersion} | Scale={fpBefore.Scale:N0} | DatasetSha256={fpBefore.Sha256[..16]} | Targets={dump.OutputDigest.TargetConvCount:N0} | Protected={dump.OutputDigest.ProtectedConvCount:N0} | MissingRoots={dump.OutputDigest.MissingRootCount:N0} | Actions={dump.OutputDigest.ActionCount:N0} | DbLoadFailed={dump.DbLoadFailed}");
        return 0;
    }

    private static int RunDiffDecisions(string baselinePath, string candidatePath, string? mdOut, string? jsonOut)
    {
        var baseline = JsonSerializer.Deserialize<DecisionDump>(File.ReadAllText(baselinePath, Encoding.UTF8), CaseInsensitiveJsonOptions)
            ?? throw new InvalidDataException($"无法解析基线决策转储 JSON: {baselinePath}");
        var candidate = JsonSerializer.Deserialize<DecisionDump>(File.ReadAllText(candidatePath, Encoding.UTF8), CaseInsensitiveJsonOptions)
            ?? throw new InvalidDataException($"无法解析候选决策转储 JSON: {candidatePath}");

        if (string.IsNullOrWhiteSpace(baseline.DatasetFingerprint.Sha256)
            || !string.Equals(baseline.DatasetFingerprint.Sha256, candidate.DatasetFingerprint.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine(
                $"[指纹不匹配] 两份决策转储并非来自同一不可变数据集: baseline={baseline.DatasetFingerprint.Sha256}, candidate={candidate.DatasetFingerprint.Sha256}");
            return 2;
        }

        var diff = BenchmarkRunner.CompareDecisionDumps(baseline, candidate);
        string md = BenchmarkRunner.RenderDecisionDiffMarkdown(diff);
        Console.WriteLine(md);

        if (!string.IsNullOrWhiteSpace(mdOut))
            WriteTextFile(mdOut, md);

        if (!string.IsNullOrWhiteSpace(jsonOut))
            WriteTextFile(jsonOut, JsonSerializer.Serialize(diff, IndentedJsonOptions));

        return 0;
    }

    private static int RunSuite(CliConfig cfg, string commandLine)
    {
        if (cfg.Runs < 10)
            Console.WriteLine($"[提示] 当前 --runs={cfg.Runs} 小于 10，正式验收请使用 --runs 10。");

        string rootBase = cfg.DataDir ?? Path.Combine(Path.GetTempPath(), $"agc-perfbench-{Guid.NewGuid():N}");
        bool autoCleanup = cfg.DataDir == null && !cfg.KeepData;
        Directory.CreateDirectory(rootBase);

        var scenariosToRun = cfg.Scenarios.ToList();
        if (cfg.IncludeUi && !scenariosToRun.Contains("ui"))
            scenariosToRun.Add("ui");

        var report = new BenchmarkReport
        {
            ProductVersion = GetProductVersion(),
            EngineSourceSha256 = GetEngineSourceSha256(),
            TestAssemblySha256 = GetTestAssemblySha256(),
            CommandLine = commandLine,
            RunsPerScenario = cfg.Runs
        };

        try
        {
            Console.WriteLine(
                $"AntigravityCleaner PerfBench | Product={report.ProductVersion} | SrcSha={(report.EngineSourceSha256.Length >= 12 ? report.EngineSourceSha256[..12] : report.EngineSourceSha256)} | Runs={cfg.Runs} | WorkerIsolation={!cfg.InProcess}");
            Console.WriteLine($"DataRoot: {rootBase}");
            Console.WriteLine();

            foreach (int scale in cfg.Scales)
            {
                string scaleRoot = Path.Combine(rootBase, $"scale-{scale}");
                if (Directory.Exists(scaleRoot) && File.Exists(Path.Combine(scaleRoot, "manifest.json")))
                {
                    Console.WriteLine($"[数据集] 复用已有合成数据集 scale={scale:N0}: {scaleRoot}");
                }
                else
                {
                    if (Directory.Exists(scaleRoot))
                        Directory.Delete(scaleRoot, recursive: true);
                    Directory.CreateDirectory(scaleRoot);
                    var genSw = Stopwatch.StartNew();
                    DatasetGenerator.Generate(scaleRoot, scale);
                    genSw.Stop();
                    Console.WriteLine($"[数据集] 已生成 scale={scale:N0} 隔离数据集 ({genSw.Elapsed.TotalSeconds:F2}s): {scaleRoot}");
                }

                var manifest = DatasetGenerator.LoadManifest(scaleRoot);
                var fingerprint = DatasetGenerator.ComputeDatasetFingerprint(scaleRoot, manifest);
                var treeBefore = DatasetGenerator.CaptureTreeMetadataSnapshot(scaleRoot);
                report.Datasets.Add(fingerprint);
                Console.WriteLine($"[数据集指纹] scale={scale:N0} | v{fingerprint.GeneratorVersion} | seed={fingerprint.Seed} | sha256={fingerprint.Sha256[..16]} | files={treeBefore.FileCount:N0} | bytes={treeBefore.TotalBytes:N0}");

                foreach (string scenario in scenariosToRun)
                {
                    if (scenario == "ui")
                    {
                        UiBenchResult uiRes = cfg.InProcess
                            ? ExecuteUiScenarioWithIsolation(manifest, cfg.Runs)
                            : RunWorkerProcess<UiBenchResult>(scaleRoot, "ui", cfg.Runs);
                        report.UiResults.Add(uiRes);
                        Console.WriteLine(
                            $"  [UI] scale={scale,5:N0} | ApplyUi={uiRes.MedianApplyUiMs,7:F2} ms (P95={uiRes.P95ApplyUiMs,7:F2}) | TabProtected={uiRes.MedianTabProtectedLayoutMs,8:F2} ms (P95={uiRes.P95TabProtectedLayoutMs,7:F2}) | Search={uiRes.MedianSearchFilterMs,6:F2} ms | PeakWS={Formatters.FormatSize(uiRes.PeakWorkingSetBytes)} | Fail={uiRes.FailureCount}");
                        continue;
                    }

                    if (IsApplyGroupsScenario(scenario))
                    {
                        List<ScenarioSummary> applySummaries = cfg.InProcess
                            ? ExecuteApplyGroupsInProcess(scaleRoot, manifest, scenario, cfg.Runs)
                            : RunWorkerProcess<List<ScenarioSummary>>(scaleRoot, scenario, cfg.Runs);
                        foreach (var summary in applySummaries)
                        {
                            report.Results.Add(summary);
                            Console.WriteLine(
                                $"  [{summary.Scenario,-22}] scale={scale,5:N0} | Targets={summary.OutputDigest.TargetConvCount,3:N0} | Median={summary.MedianMs,8:F2} ms | P95={summary.P95Ms,8:F2} ms | CPU={summary.MeanCpuMs,7:F2} ms | Alloc={Formatters.FormatSize(summary.MedianTotalAllocBytes),10} | DiskRead={Formatters.FormatSize(summary.MedianReadTransferBytes),10} ({summary.MedianReadOps:N0} ops) | PeakWS={Formatters.FormatSize(summary.PeakWorkingSetBytes),9} | Fail={summary.FailureCount}");
                        }
                        continue;
                    }

                    ScenarioSummary summaryItem = cfg.InProcess
                        ? ExecuteScenarioInProcess(manifest, scenario, cfg.Runs)
                        : RunWorkerProcess<ScenarioSummary>(scaleRoot, scenario, cfg.Runs);

                    report.Results.Add(summaryItem);
                    Console.WriteLine(
                        $"  [{scenario,-10}] scale={scale,5:N0} | Median={summaryItem.MedianMs,8:F2} ms | P95={summaryItem.P95Ms,8:F2} ms | CPU={summaryItem.MeanCpuMs,7:F2} ms | Alloc={Formatters.FormatSize(summaryItem.MedianTotalAllocBytes),10} | DiskRead={Formatters.FormatSize(summaryItem.MedianReadTransferBytes),10} | PeakWS={Formatters.FormatSize(summaryItem.PeakWorkingSetBytes),9} | DB={summaryItem.MedianScanDbMs,6:F1} FS={summaryItem.MedianScanFsMs,6:F1} Rel={summaryItem.MedianScanRelationMs,6:F1} | Fail={summaryItem.FailureCount}");
                }

                var fingerprintAfter = DatasetGenerator.ComputeDatasetFingerprint(scaleRoot, manifest);
                var treeAfter = DatasetGenerator.CaptureTreeMetadataSnapshot(scaleRoot);
                bool fpMatched = string.Equals(fingerprint.Sha256, fingerprintAfter.Sha256, StringComparison.OrdinalIgnoreCase);
                bool treeMatched = treeBefore.FileCount == treeAfter.FileCount
                    && treeBefore.TotalBytes == treeAfter.TotalBytes
                    && string.Equals(treeBefore.Sha256, treeAfter.Sha256, StringComparison.OrdinalIgnoreCase);
                if (!fpMatched || !treeMatched)
                {
                    Console.Error.WriteLine(
                        $"[数据集完整性失败] scale={scale:N0} 执行后基线目录发生漂移: fpBefore={fingerprint.Sha256} fpAfter={fingerprintAfter.Sha256} | treeBefore=({treeBefore.FileCount} files, {treeBefore.TotalBytes} B, {treeBefore.Sha256[..16]}) treeAfter=({treeAfter.FileCount} files, {treeAfter.TotalBytes} B, {treeAfter.Sha256[..16]})");
                    foreach (string line in DatasetGenerator.DescribeTreeMetadataDiff(treeBefore, treeAfter))
                        Console.Error.WriteLine("  " + line);
                    return 3;
                }
                Console.WriteLine(
                    $"[数据集完整性校验] scale={scale:N0} | DatasetFingerprint=MATCH ({fingerprintAfter.Sha256[..16]}) | TreeFiles={treeAfter.FileCount:N0} | TreeBytes={treeAfter.TotalBytes:N0} | MetadataSha256=MATCH ({treeAfter.Sha256[..16]})");

                Console.WriteLine();
            }

            report.TotalFailureCount = report.Results.Sum(r => r.FailureCount) + report.UiResults.Sum(u => u.FailureCount);

            string md = BenchmarkRunner.RenderMarkdownTable(report);
            Console.WriteLine(md);

            if (!string.IsNullOrWhiteSpace(cfg.JsonOut))
            {
                string fullJson = Path.GetFullPath(cfg.JsonOut);
                WriteTextFile(fullJson, JsonSerializer.Serialize(report, IndentedJsonOptions));
                Console.WriteLine($"JSON 报告已写入: {fullJson}");
            }

            if (!string.IsNullOrWhiteSpace(cfg.MdOut))
            {
                string fullMd = Path.GetFullPath(cfg.MdOut);
                WriteTextFile(fullMd, md);
                Console.WriteLine($"Markdown 报告已写入: {fullMd}");
            }

            return 0;
        }
        finally
        {
            if (autoCleanup && Directory.Exists(rootBase))
            {
                try { Directory.Delete(rootBase, recursive: true); } catch { }
            }
        }
    }

    private static T RunWorkerProcess<T>(string scaleRoot, string scenario, int runs)
    {
        string outFile = Path.Combine(Path.GetTempPath(), $"agc-worker-{scenario}-{Guid.NewGuid():N}.json");
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                WorkingDirectory = Path.GetTempPath()
            };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath)!
                .Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            }
            psi.ArgumentList.Add("--worker");
            psi.ArgumentList.Add("--data-dir");
            psi.ArgumentList.Add(scaleRoot);
            psi.ArgumentList.Add("--worker-scenario");
            psi.ArgumentList.Add(scenario);
            psi.ArgumentList.Add("--runs");
            psi.ArgumentList.Add(runs.ToString());
            psi.ArgumentList.Add("--worker-out");
            psi.ArgumentList.Add(outFile);

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"无法启动子进程执行场景 {scenario}");
            string stdOut = proc.StandardOutput.ReadToEnd();
            string stdErr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(600_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"场景 {scenario} 子进程超时");
            }
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"场景 {scenario} 子进程退出码 {proc.ExitCode}: {stdErr}\n{stdOut}");

            string json = File.ReadAllText(outFile, Encoding.UTF8);
            return JsonSerializer.Deserialize<T>(json, CaseInsensitiveJsonOptions)
                ?? throw new InvalidDataException($"场景 {scenario} 输出反序列化失败");
        }
        finally
        {
            try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }
        }
    }

    private static int RunWorker(CliConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.DataDir) || string.IsNullOrWhiteSpace(cfg.WorkerScenario) || string.IsNullOrWhiteSpace(cfg.WorkerOut))
            throw new ArgumentException("Worker 参数不完整");

        var manifest = DatasetGenerator.LoadManifest(cfg.DataDir);
        WarmupJitOnce(includeApply: IsApplyGroupsScenario(cfg.WorkerScenario));

        object payload = cfg.WorkerScenario == "ui"
            ? ExecuteUiScenarioWithIsolation(manifest, cfg.Runs)
            : IsApplyGroupsScenario(cfg.WorkerScenario)
                ? ExecuteApplyGroupsInProcess(cfg.DataDir, manifest, cfg.WorkerScenario, cfg.Runs)
                : ExecuteScenarioInProcess(manifest, cfg.WorkerScenario, cfg.Runs);

        WriteTextFile(cfg.WorkerOut, JsonSerializer.Serialize(payload));
        return 0;
    }

    private static UiBenchResult ExecuteUiScenarioWithIsolation(DatasetManifest m, int runs)
    {
        using var guard = new DatasetFileSnapshotGuard();
        guard.SnapshotDirectory(m.SelfDir);
        return UiBenchmarkRunner.Run(m, runs);
    }

    private static void WarmupJitOnce(bool includeApply = false)
    {
        string warmDir = Path.Combine(Path.GetTempPath(), $"agc-jit-{Guid.NewGuid():N}"[..16]);
        try
        {
            Directory.CreateDirectory(warmDir);
            var warmManifest = DatasetGenerator.Generate(warmDir, 20);
            var warmEngine = DatasetGenerator.CreateEngine(warmManifest, online: false);
            var opts = new CleanupOptions { UseRecycleBin = false, GraceMinutes = 15 };
            _ = warmEngine.ScanColdForBenchmark(opts);
            _ = warmEngine.Scan(opts);
            _ = warmEngine.ReevaluateFromSnapshot(opts);

            if (includeApply)
            {
                var applyOpts = new CleanupOptions
                {
                    UseRecycleBin = false,
                    GraceMinutes = 15,
                    IdleDays = 7,
                    IncludeDeletedTrees = false,
                    IncludeSubagents = true,
                    IncludeOrphans = false,
                    IncludeUpdater = false,
                    IncludeLegacy = false,
                    IncludeCaches = false,
                    IncludeVacuum = true
                };
                var scan = warmEngine.Scan(applyOpts);
                if (scan.TargetConvIdsForDb.Count > 0)
                    _ = warmEngine.Apply(scan, applyOpts);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(warmDir)) Directory.Delete(warmDir, recursive: true); } catch { }
        }
    }

    private static ScenarioSummary ExecuteScenarioInProcess(DatasetManifest m, string scenario, int runs)
    {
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

        switch (scenario)
        {
            case "cold":
            {
                using var guard = new DatasetFileSnapshotGuard();
                guard.SnapshotDirectory(m.SelfDir);
                DatasetGenerator.EnsureOfflineCheckpointed(m);
                var samples = BenchmarkRunner.Measure(
                    runs,
                    beforeIteration: _ =>
                    {
                        ClearAppCaches(m.SelfDir);
                    },
                    runIteration: _ =>
                    {
                        var eng = DatasetGenerator.CreateEngine(m, online: false);
                        return eng.ScanColdForBenchmark(opts);
                    });
                return BenchmarkRunner.Summarize(scenario, m.Scale, samples);
            }
            case "repeat":
            {
                using var guard = new DatasetFileSnapshotGuard();
                guard.SnapshotDirectory(m.SelfDir);
                DatasetGenerator.EnsureOfflineCheckpointed(m);
                var eng = DatasetGenerator.CreateEngine(m, online: false);
                _ = eng.Scan(opts); // Prime app-level cache cleanly once before repeated scans
                var samples = BenchmarkRunner.Measure(
                    runs,
                    beforeIteration: null,
                    runIteration: _ => eng.Scan(opts));
                return BenchmarkRunner.Summarize(scenario, m.Scale, samples);
            }
            case "snapshot":
            {
                using var guard = new DatasetFileSnapshotGuard();
                guard.SnapshotDirectory(m.SelfDir);
                DatasetGenerator.EnsureOfflineCheckpointed(m);
                var eng = DatasetGenerator.CreateEngine(m, online: false);
                _ = eng.Scan(opts);
                int[] thresholds = [1, 3, 7, 14, 30];
                var samples = BenchmarkRunner.Measure(
                    runs,
                    beforeIteration: null,
                    runIteration: rep =>
                    {
                        var reOpts = new CleanupOptions
                        {
                            UseRecycleBin = false,
                            GraceMinutes = 15,
                            IdleDays = thresholds[rep % thresholds.Length],
                            IncludeDeletedTrees = true,
                            IncludeSubagents = true,
                            IncludeOrphans = true,
                            IncludeUpdater = true,
                            IncludeCaches = true,
                            IncludeVacuum = true
                        };
                        var res = eng.ReevaluateFromSnapshot(reOpts)
                            ?? throw new InvalidOperationException("ReevaluateFromSnapshot returned null.");
                        if (!res.Timings.FromMemorySnapshot)
                            throw new InvalidOperationException("Expected FromMemorySnapshot=true.");
                        return res;
                    });
                return BenchmarkRunner.Summarize(scenario, m.Scale, samples);
            }
            case "delta1":
            case "delta5":
            case "delta50":
            {
                int deltaCount = scenario switch
                {
                    "delta1" => 1,
                    "delta5" => Math.Max(1, (int)Math.Round(m.Scale * 0.05)),
                    "delta50" => Math.Max(1, m.Scale / 2),
                    _ => 1
                };
                if (deltaCount > m.MutableIds.Count)
                    throw new InvalidOperationException($"Mutable pool too small ({m.MutableIds.Count}) for {scenario} ({deltaCount}).");

                var touchedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int rep = 0; rep < runs; rep++)
                {
                    int start = (rep * deltaCount) % m.MutableIds.Count;
                    for (int k = 0; k < deltaCount; k++)
                        touchedIds.Add(m.MutableIds[(start + k) % m.MutableIds.Count]);
                }

                string agyDir = Path.Combine(m.GeminiDir, "antigravity");
                string convDir = Path.Combine(agyDir, "conversations");
                string annotDir = Path.Combine(agyDir, "annotations");
                string brainDir = Path.Combine(agyDir, "brain");

                using var guard = new DatasetFileSnapshotGuard();
                guard.SnapshotDirectory(m.SelfDir);
                guard.SnapshotDirectoryTimestamp(agyDir);
                guard.SnapshotDirectoryTimestamp(convDir);
                guard.SnapshotDirectoryTimestamp(annotDir);
                guard.SnapshotSqliteWithSidecars(Path.Combine(agyDir, "conversation_summaries.db"));
                guard.SnapshotFiles([Path.Combine(agyDir, "trace.log")]);

                var filesToGuard = new List<string>(touchedIds.Count * 6);
                foreach (string id in touchedIds)
                {
                    string dbPath = Path.Combine(convDir, id + ".db");
                    filesToGuard.Add(dbPath);
                    filesToGuard.Add(dbPath + "-wal");
                    filesToGuard.Add(dbPath + "-shm");
                    filesToGuard.Add(dbPath + "-journal");
                    filesToGuard.Add(Path.Combine(annotDir, id + ".pbtxt"));
                    string traceLog = Path.Combine(brainDir, id, ".system_generated", "logs", "trace.log");
                    if (File.Exists(traceLog))
                        filesToGuard.Add(traceLog);
                }
                guard.SnapshotFiles(filesToGuard);

                DatasetGenerator.EnsureOfflineCheckpointed(m);
                var eng = DatasetGenerator.CreateEngine(m, online: false);
                _ = eng.Scan(opts);

                var samples = BenchmarkRunner.Measure(
                    runs,
                    beforeIteration: rep =>
                    {
                        string[] slice = new string[deltaCount];
                        int start = (rep * deltaCount) % m.MutableIds.Count;
                        for (int k = 0; k < deltaCount; k++)
                            slice[k] = m.MutableIds[(start + k) % m.MutableIds.Count];
                        DatasetGenerator.MutateSessions(m, slice, rep + 1);
                    },
                    runIteration: _ => eng.Scan(opts));
                return BenchmarkRunner.Summarize(scenario, m.Scale, samples);
            }
            case "online-wal":
            {
                string agyDir = Path.Combine(m.GeminiDir, "antigravity");
                using var guard = new DatasetFileSnapshotGuard();
                guard.SnapshotDirectory(m.SelfDir);
                guard.SnapshotDirectoryTimestamp(agyDir);
                guard.SnapshotSqliteWithSidecars(Path.Combine(agyDir, "conversation_summaries.db"));
                guard.SnapshotFiles([
                    Path.Combine(agyDir, "agyhub_summaries_proto.pb"),
                    Path.Combine(agyDir, "trace.log")
                ]);

                var eng = DatasetGenerator.CreateEngine(m, online: true);
                List<IterationSample> samples;
                using (var walWriter = DatasetGenerator.OpenWithCommittedWal(m))
                {
                    var prime = eng.Scan(opts);
                    if (!prime.UsedIndexSnapshot || prime.DbLoadFailed)
                        throw new InvalidOperationException($"online-wal 预热未触发有效 WAL 快照: UsedSnapshot={prime.UsedIndexSnapshot}, DbLoadFailed={prime.DbLoadFailed}, Err={prime.DbLoadError}");

                    samples = BenchmarkRunner.Measure(
                        runs,
                        beforeIteration: null,
                        runIteration: _ =>
                        {
                            var res = eng.Scan(opts);
                            if (!res.UsedIndexSnapshot || res.DbLoadFailed)
                                throw new InvalidOperationException($"online-wal 扫描失效: UsedSnapshot={res.UsedIndexSnapshot}, DbLoadFailed={res.DbLoadFailed}, Err={res.DbLoadError}");
                            return res;
                        });
                }
                return BenchmarkRunner.Summarize(scenario, m.Scale, samples);
            }
            case "offline":
            {
                using var guard = new DatasetFileSnapshotGuard();
                guard.SnapshotDirectory(m.SelfDir);
                DatasetGenerator.EnsureOfflineCheckpointed(m);
                var eng = DatasetGenerator.CreateEngine(m, online: false);
                var prime = eng.Scan(opts);
                if (prime.UsedIndexSnapshot || prime.DbLoadFailed || prime.IsAntigravityRunning)
                    throw new InvalidOperationException($"offline 预热状态异常: UsedSnapshot={prime.UsedIndexSnapshot}, Running={prime.IsAntigravityRunning}, DbLoadFailed={prime.DbLoadFailed}");

                var samples = BenchmarkRunner.Measure(
                    runs,
                    beforeIteration: null,
                    runIteration: _ =>
                    {
                        var res = eng.Scan(opts);
                        if (res.UsedIndexSnapshot || res.DbLoadFailed || res.IsAntigravityRunning)
                            throw new InvalidOperationException("offline 扫描状态异常");
                        return res;
                    });
                return BenchmarkRunner.Summarize(scenario, m.Scale, samples);
            }
            default:
                throw new ArgumentException($"未知场景: {scenario}", nameof(scenario));
        }
    }

    private static PropertyInfo? GetTestRecycleInvokerProperty()
        => typeof(SafeDeleter).GetProperty("TestRecycleInvoker", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static bool TryAttachSimulatedRecycleInvoker(SafeDeleter deleter, string simRecycleDir)
    {
        var prop = GetTestRecycleInvokerProperty();
        if (prop == null) return false;

        Directory.CreateDirectory(simRecycleDir);
        int moveSeq = 0;
        Func<IReadOnlyList<string>, (int Rc, bool Aborted)> invoker = batch =>
        {
            foreach (string p in batch)
            {
                if (Directory.Exists(p))
                {
                    string dst = Path.Combine(simRecycleDir, $"d{Interlocked.Increment(ref moveSeq)}");
                    try
                    {
                        Directory.Move(p, dst);
                    }
                    catch
                    {
                        Directory.Delete(p, recursive: true);
                    }
                }
                else if (File.Exists(p))
                {
                    string dst = Path.Combine(simRecycleDir, $"f{Interlocked.Increment(ref moveSeq)}");
                    try
                    {
                        File.Move(p, dst);
                    }
                    catch
                    {
                        File.Delete(p);
                    }
                }
            }
            return (0, false);
        };
        prop.SetValue(deleter, invoker);
        return true;
    }

    private static List<ScenarioSummary> ExecuteApplyGroupsInProcess(string sourceScaleRoot, DatasetManifest sourceManifest, string scenario, int runs)
    {
        bool wantPermanent = scenario is "apply-groups" or "apply-groups-permanent";
        bool wantRecycle = scenario is "apply-groups" or "apply-groups-recycle";
        bool hasRecycleHook = GetTestRecycleInvokerProperty() != null;

        if (wantRecycle && !hasRecycleHook)
        {
            Console.WriteLine("[提示] 当前引擎版本不支持 SafeDeleter.TestRecycleInvoker（3.5.0 基线），已跳过 simulated recycle 路径（严禁触发真实回收站）。");
            wantRecycle = false;
        }

        var results = new List<ScenarioSummary>(2);
        if (!wantPermanent && !wantRecycle)
            return results;

        // Keep temp path short so simulated Recycle Bin targets remain far below Windows 255-char limit.
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"agc-ag-{Guid.NewGuid():N}"[..15]);
        string cloneRoot = Path.Combine(tempWorkspace, "c");
        string snapRoot = Path.Combine(tempWorkspace, "s");
        string simRecycleRoot = Path.Combine(tempWorkspace, "r");

        try
        {
            Directory.CreateDirectory(tempWorkspace);
            DatasetManifest cloneManifest = DatasetGenerator.CloneDatasetToTemp(sourceScaleRoot, sourceManifest, cloneRoot);
            DatasetGenerator.EnsureOfflineCheckpointed(cloneManifest);

            CleanupOptions BuildApplyOptions(bool useRecycleBin) => new()
            {
                UseRecycleBin = useRecycleBin,
                GraceMinutes = 15,
                IdleDays = 7,
                IncludeDeletedTrees = false,
                IncludeSubagents = true,
                IncludeOrphans = false,
                IncludeUpdater = false,
                IncludeLegacy = false,
                IncludeCaches = false,
                IncludeVacuum = true
            };

            string cloneAgyDir = Path.Combine(cloneManifest.GeminiDir, "antigravity");
            string cloneSummariesDb = Path.Combine(cloneAgyDir, "conversation_summaries.db");

            // 1. Discover eligible leaf IdleSubagents deterministically on the clone.
            var probeEngine = DatasetGenerator.CreateEngine(cloneManifest, online: false);
            ScanResult probeScan = probeEngine.ScanColdForBenchmark(BuildApplyOptions(useRecycleBin: false));

            var allParentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
                   { DataSource = cloneSummariesDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT DISTINCT parent_conversation_id FROM conversation_summaries WHERE parent_conversation_id IS NOT NULL AND parent_conversation_id <> ''";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(0))
                        allParentIds.Add(reader.GetString(0));
                }
            }

            var allEligibleIdleIds = probeScan.Actions
                .Where(a => a.Category == CleanupCategory.IdleSubagents && !string.IsNullOrWhiteSpace(a.ConvId))
                .Select(a => a.ConvId!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();

            var leafEligibleIds = allEligibleIdleIds
                .Where(id => !allParentIds.Contains(id))
                .ToList();

            int targetBatchCount = Math.Min(ApplyGroupsBatchSize, leafEligibleIds.Count);
            if (targetBatchCount == 0)
                throw new InvalidOperationException($"apply-groups 找不到可清理的叶子闲置子会话 (scale={sourceManifest.Scale})。");

            var selectedIds = leafEligibleIds.Take(targetBatchCount).ToList();
            var selectedSet = new HashSet<string>(selectedIds, StringComparer.OrdinalIgnoreCase);
            var suppressIds = allEligibleIdleIds.Where(id => !selectedSet.Contains(id)).ToList();

            // 2. Keep the full scale DB & disk tree realistic, while marking non-selected idle subagents as recent
            // so Apply targets a bounded deterministic batch (25 conversations) without inflating keep_ids.txt.
            if (suppressIds.Count > 0)
            {
                string recentIso = DateTime.UtcNow.AddDays(-1).ToString("O");
                using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = cloneSummariesDb, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
                conn.Open();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE conversation_summaries SET last_modified_time = $recent WHERE conversation_id = $cid";
                var pRecent = cmd.Parameters.Add("$recent", SqliteType.Text);
                var pCid = cmd.Parameters.Add("$cid", SqliteType.Text);
                pRecent.Value = recentIso;
                foreach (string id in suppressIds)
                {
                    pCid.Value = id;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }

            // Clear self/cache written by probe scan and verify the bounded batch is exact.
            ClearDirectoryContents(Path.Combine(cloneManifest.SelfDir, "cache"));
            var verifyScan = DatasetGenerator.CreateEngine(cloneManifest, online: false)
                .ScanColdForBenchmark(BuildApplyOptions(useRecycleBin: false));
            if (verifyScan.TargetConvIdsForDb.Count != selectedSet.Count || !verifyScan.TargetConvIdsForDb.SetEquals(selectedSet))
            {
                throw new InvalidOperationException(
                    $"apply-groups 批次校验不一致: expected={selectedSet.Count}, actual={verifyScan.TargetConvIdsForDb.Count}");
            }
            ClearDirectoryContents(Path.Combine(cloneManifest.SelfDir, "cache"));

            // 3. Snapshot only the clone's mutable state (25 targets + index files + self/keep_ids.txt)
            // so each iteration resets in <20 ms even at scale=10000.
            SnapshotApplyMutableState(cloneManifest, selectedIds, snapRoot);

            void ResetCloneForNextApply()
            {
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(simRecycleRoot))
                    DatasetGenerator.RetryIo(() => Directory.Delete(simRecycleRoot, recursive: true));
                RestoreApplyMutableState(snapRoot, cloneManifest, selectedIds);
            }

            ScenarioSummary RunMode(string modeScenario, bool useRecycleBin)
            {
                var samples = BenchmarkRunner.MeasureApply(
                    runs,
                    beforeIteration: rep =>
                    {
                        ResetCloneForNextApply();
                        var eng = DatasetGenerator.CreateEngine(cloneManifest, online: false);
                        var iterOpts = BuildApplyOptions(useRecycleBin);
                        if (useRecycleBin)
                        {
                            string iterRecycleDir = Path.Combine(simRecycleRoot, $"it{rep}");
                            if (!TryAttachSimulatedRecycleInvoker(eng.Deleter, iterRecycleDir))
                                throw new InvalidOperationException("SafeDeleter.TestRecycleInvoker 不可用。");
                        }
                        ScanResult approved = eng.Scan(iterOpts);
                        if (approved.TargetConvIdsForDb.Count != selectedSet.Count)
                        {
                            throw new InvalidOperationException(
                                $"{modeScenario} iter={rep + 1} 预览目标数漂移: expected={selectedSet.Count}, actual={approved.TargetConvIdsForDb.Count}");
                        }
                        return (eng, approved, iterOpts);
                    },
                    afterIteration: _ => SqliteConnection.ClearAllPools());

                return BenchmarkRunner.Summarize(modeScenario, sourceManifest.Scale, samples);
            }

            if (wantPermanent)
                results.Add(RunMode("apply-groups-permanent", useRecycleBin: false));

            if (wantRecycle)
                results.Add(RunMode("apply-groups-recycle", useRecycleBin: true));

            return results;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(tempWorkspace))
                    Directory.Delete(tempWorkspace, recursive: true);
            }
            catch { }
        }
    }

    private static void SnapshotApplyMutableState(DatasetManifest m, IReadOnlyList<string> targetIds, string snapRoot)
    {
        Directory.CreateDirectory(snapRoot);
        string agyDir = Path.Combine(m.GeminiDir, "antigravity");
        string snapAgy = Path.Combine(snapRoot, "antigravity");
        Directory.CreateDirectory(snapAgy);

        DatasetGenerator.CopyFilePreservingTimestamps(
            Path.Combine(agyDir, "conversation_summaries.db"),
            Path.Combine(snapAgy, "conversation_summaries.db"));
        DatasetGenerator.CopyFilePreservingTimestamps(
            Path.Combine(agyDir, "agyhub_summaries_proto.pb"),
            Path.Combine(snapAgy, "agyhub_summaries_proto.pb"));
        DatasetGenerator.CopyFilePreservingTimestamps(
            Path.Combine(m.SelfDir, "keep_ids.txt"),
            Path.Combine(snapRoot, "keep_ids.txt"));

        foreach (string id in targetIds)
        {
            CopyIfExistsFile(Path.Combine(agyDir, "conversations", id + ".db"), Path.Combine(snapAgy, "conversations", id + ".db"));
            CopyIfExistsDir(Path.Combine(agyDir, "brain", id), Path.Combine(snapAgy, "brain", id));
            CopyIfExistsFile(Path.Combine(agyDir, "annotations", id + ".pbtxt"), Path.Combine(snapAgy, "annotations", id + ".pbtxt"));
            CopyIfExistsDir(Path.Combine(agyDir, "worktrees", id), Path.Combine(snapAgy, "worktrees", id));
            CopyIfExistsFile(Path.Combine(agyDir, "presence", id + ".lock"), Path.Combine(snapAgy, "presence", id + ".lock"));
            CopyIfExistsFile(Path.Combine(agyDir, "chapter_titles", id + ".pb"), Path.Combine(snapAgy, "chapter_titles", id + ".pb"));
            CopyIfExistsDir(Path.Combine(agyDir, "browser_recordings", id), Path.Combine(snapAgy, "browser_recordings", id));
        }
    }

    private static void RestoreApplyMutableState(string snapRoot, DatasetManifest m, IReadOnlyList<string> targetIds)
    {
        string agyDir = Path.Combine(m.GeminiDir, "antigravity");
        string snapAgy = Path.Combine(snapRoot, "antigravity");

        // Clean self/ (backups, logs, cache, state) and restore keep_ids.txt
        if (Directory.Exists(m.SelfDir))
            DatasetGenerator.RetryIo(() => Directory.Delete(m.SelfDir, recursive: true));
        Directory.CreateDirectory(m.SelfDir);
        DatasetGenerator.CopyFilePreservingTimestamps(
            Path.Combine(snapRoot, "keep_ids.txt"),
            Path.Combine(m.SelfDir, "keep_ids.txt"));

        // Restore shared indexes and remove any leftover SQLite sidecars
        string sumDb = Path.Combine(agyDir, "conversation_summaries.db");
        DeleteIfExistsFile(sumDb + "-wal");
        DeleteIfExistsFile(sumDb + "-shm");
        DeleteIfExistsFile(sumDb + "-journal");
        DatasetGenerator.CopyFilePreservingTimestamps(Path.Combine(snapAgy, "conversation_summaries.db"), sumDb);
        DatasetGenerator.CopyFilePreservingTimestamps(
            Path.Combine(snapAgy, "agyhub_summaries_proto.pb"),
            Path.Combine(agyDir, "agyhub_summaries_proto.pb"));

        foreach (string id in targetIds)
        {
            string convDb = Path.Combine(agyDir, "conversations", id + ".db");
            DeleteIfExistsFile(convDb + "-wal");
            DeleteIfExistsFile(convDb + "-shm");
            DeleteIfExistsFile(convDb + "-journal");
            CopyIfExistsFile(Path.Combine(snapAgy, "conversations", id + ".db"), convDb);

            string brainDir = Path.Combine(agyDir, "brain", id);
            DeleteIfExistsDir(brainDir);
            CopyIfExistsDir(Path.Combine(snapAgy, "brain", id), brainDir);

            string annot = Path.Combine(agyDir, "annotations", id + ".pbtxt");
            DeleteIfExistsFile(annot);
            CopyIfExistsFile(Path.Combine(snapAgy, "annotations", id + ".pbtxt"), annot);

            string wt = Path.Combine(agyDir, "worktrees", id);
            DeleteIfExistsDir(wt);
            CopyIfExistsDir(Path.Combine(snapAgy, "worktrees", id), wt);

            string pres = Path.Combine(agyDir, "presence", id + ".lock");
            DeleteIfExistsFile(pres);
            CopyIfExistsFile(Path.Combine(snapAgy, "presence", id + ".lock"), pres);

            string chap = Path.Combine(agyDir, "chapter_titles", id + ".pb");
            DeleteIfExistsFile(chap);
            CopyIfExistsFile(Path.Combine(snapAgy, "chapter_titles", id + ".pb"), chap);

            string rec = Path.Combine(agyDir, "browser_recordings", id);
            DeleteIfExistsDir(rec);
            CopyIfExistsDir(Path.Combine(snapAgy, "browser_recordings", id), rec);
        }
    }

    private static void CopyIfExistsFile(string src, string dst)
    {
        if (File.Exists(src))
            DatasetGenerator.CopyFilePreservingTimestamps(src, dst);
    }

    private static void CopyIfExistsDir(string src, string dst)
    {
        if (Directory.Exists(src))
            DatasetGenerator.CopyDirectoryPreservingTimestamps(src, dst);
    }

    private static void DeleteIfExistsFile(string path)
    {
        if (File.Exists(path))
            DatasetGenerator.RetryIo(() => File.Delete(path));
    }

    private static void DeleteIfExistsDir(string path)
    {
        if (Directory.Exists(path))
            DatasetGenerator.RetryIo(() => Directory.Delete(path, recursive: true));
    }

    private static void ClearDirectoryContents(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (string f in Directory.EnumerateFiles(dir))
            try { File.Delete(f); } catch { }
        foreach (string d in Directory.EnumerateDirectories(dir))
            try { Directory.Delete(d, recursive: true); } catch { }
    }

    private static void ClearAppCaches(string selfDir)
    {
        string cacheDir = Path.Combine(selfDir, "cache");
        if (!Directory.Exists(cacheDir)) return;
        foreach (string f in Directory.EnumerateFiles(cacheDir))
        {
            try { File.Delete(f); } catch { }
        }
    }
}
