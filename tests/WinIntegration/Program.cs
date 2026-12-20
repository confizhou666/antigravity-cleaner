using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner;

internal static class WinIntegrationProgram
{
    internal sealed class TestReport
    {
        public int Passed { get; private set; }
        public int Failed { get; private set; }
        public int Skipped { get; private set; }
        public int KnownDefectsConfirmed { get; private set; }
        public List<string> Failures { get; } = [];
        public List<string> Findings { get; } = [];

        public void Pass(string id, string detail)
        {
            Passed++;
            Console.WriteLine($"[PASS] {id}: {detail}");
        }

        public void Skip(string id, string reason)
        {
            Skipped++;
            Console.WriteLine($"[SKIP] {id}: {reason}");
        }

        public void Fail(string id, string reason)
        {
            Failed++;
            string msg = $"[FAIL] {id}: {reason}";
            Failures.Add(msg);
            Console.WriteLine(msg);
        }

        public void Assert(bool condition, string id, string detailIfPass, string? detailIfFail = null)
        {
            if (condition) Pass(id, detailIfPass);
            else Fail(id, detailIfFail ?? detailIfPass);
        }

        public void ConfirmDefect(string id, string detail)
        {
            KnownDefectsConfirmed++;
            string msg = $"[KNOWN_DEFECT_CONFIRMED] {id}: {detail}";
            Findings.Add(msg);
            Console.WriteLine(msg);
        }

        public void Info(string id, string detail)
        {
            Console.WriteLine($"[INFO] {id}: {detail}");
        }
    }

    internal sealed record Options(
        HashSet<string> OnlySuites,
        bool RealRecycleBin,
        string? RealRecycleBinRoot,
        string? ScreensDir,
        string? WorkRoot,
        bool StrictKnownDefects);

    [STAThread]
    public static int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }

        if (!TryParseArgs(args, out var opts, out string? error))
        {
            Console.Error.WriteLine($"[ARGS_ERROR] {error}");
            PrintHelp();
            return 64;
        }

        var report = new TestReport();
        string? workRoot = null;
        var createdTempDirs = new List<string>();

        try
        {
            workRoot = CreateIsolatedWorkRoot(opts.WorkRoot, out bool fellBack);
            createdTempDirs.Add(workRoot);
            if (fellBack)
                report.Info("ENV", $"系统临时目录重命名受限，隔离测试根目录已回退至：{workRoot}");
            else
                report.Info("ENV", $"隔离测试根目录：{workRoot}");

            bool RunSuite(string key) => opts.OnlySuites.Count == 0 || opts.OnlySuites.Contains(key);

            if (RunSuite("d1"))
            {
                Console.WriteLine("\n=== [D1] NTFS 联接点与回收站隔离集成测试 ===");
                D1RecycleAndNtfsTests.Run(workRoot, opts, report, createdTempDirs);
            }

            if (RunSuite("d2"))
            {
                Console.WriteLine("\n=== [D2] SchedulerHelper 计划任务模拟时钟与策略矩阵 ===");
                D2SchedulerTests.Run(workRoot, report, opts.RealRecycleBin);
            }

            if (RunSuite("d4"))
            {
                Console.WriteLine("\n=== [D4] WPF 离屏渲染与 11 类交互状态回归 ===");
                D4UiRegressionTests.Run(workRoot, opts.ScreensDir, report);
            }
        }
        catch (Exception ex)
        {
            report.Fail("HARNESS_FATAL", $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
        }
        finally
        {
            foreach (var dir in createdTempDirs)
            {
                TryDeleteIsolatedTree(dir);
            }
        }

        Console.WriteLine("\n============================================================");
        Console.WriteLine($"WinIntegration Summary: PASS={report.Passed}, FAIL={report.Failed}, SKIP={report.Skipped}, KNOWN_DEFECTS={report.KnownDefectsConfirmed}");
        if (report.Findings.Count > 0)
        {
            Console.WriteLine("--- Confirmed Source Audit Findings ---");
            foreach (var f in report.Findings) Console.WriteLine("  " + f);
        }
        if (report.Failures.Count > 0)
        {
            Console.WriteLine("--- Failures ---");
            foreach (var f in report.Failures) Console.WriteLine("  " + f);
        }
        Console.WriteLine("============================================================");

        if (report.Failed > 0 || (opts.StrictKnownDefects && report.KnownDefectsConfirmed > 0)) return 1;
        if (report.Skipped > 0) return 4;
        return 0;
    }

    private static bool TryParseArgs(string[] args, out Options opts, out string? error)
    {
        var only = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool realRb = false;
        string? realRbRoot = null;
        string? screens = null;
        string? workRoot = null;
        bool strict = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help":
                case "-h":
                    PrintHelp();
                    Environment.Exit(0);
                    break;
                case "--only":
                    if (++i >= args.Length) { opts = null!; error = "--only 缺少参数 (d1/d2/d4)"; return false; }
                    foreach (var p in args[i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        string k = p.ToLowerInvariant();
                        if (k is not ("d1" or "d2" or "d4"))
                        {
                            opts = null!;
                            error = $"不支持的测试套件 '{p}'，仅允许 d1, d2, d4";
                            return false;
                        }
                        only.Add(k);
                    }
                    break;
                case "--real-recycle-bin":
                    realRb = true;
                    break;
                case "--real-recycle-bin-root":
                    if (++i >= args.Length) { opts = null!; error = "--real-recycle-bin-root 缺少路径"; return false; }
                    realRb = true;
                    realRbRoot = args[i];
                    break;
                case "--screens":
                    if (++i >= args.Length) { opts = null!; error = "--screens 缺少输出目录"; return false; }
                    screens = args[i];
                    break;
                case "--work-root":
                    if (++i >= args.Length) { opts = null!; error = "--work-root 缺少路径"; return false; }
                    workRoot = args[i];
                    break;
                case "--strict-known-defects":
                    strict = true;
                    break;
                default:
                    opts = null!;
                    error = $"未知参数：{args[i]}";
                    return false;
            }
        }

        opts = new Options(only, realRb, realRbRoot, screens, workRoot, strict);
        error = null;
        return true;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            WinIntegration — Antigravity Cleaner 3.6.0 原生 Windows 集成与 UI 回归测试

            用法:
              dotnet run --project tests/WinIntegration/WinIntegration.csproj -c Release -- [选项]

            选项:
              --only d1,d2,d4               仅运行指定测试模块
              --real-recycle-bin            在唯一隔离合成目录中执行一次真实系统回收站验证（绝不清空回收站）
              --real-recycle-bin-root <dir> 指定真实回收站测试的隔离父目录（将校验安全围栏）
              --screens <dir>               导出 D4 离屏渲染截图 PNG 到指定目录
              --work-root <dir>             指定临时合成夹根目录
              --strict-known-defects        若复现已知源码缺陷则返回退出码 1

            退出码:
              0                             全部用例通过且无跳过项 (FAIL=0, SKIP=0)
              1                             存在失败用例，或启用 --strict-known-defects 时复现已知源码缺陷
              4                             无失败用例，但存在跳过项 (SKIP>0)
              64                            命令行参数错误
            """);
    }

    internal static string CreateIsolatedWorkRoot(string? preferredParent, out bool fellBack)
    {
        fellBack = false;
        string baseDir;
        if (!string.IsNullOrWhiteSpace(preferredParent))
        {
            baseDir = Path.GetFullPath(preferredParent);
            EnsureSafeSyntheticParent(baseDir);
            Directory.CreateDirectory(baseDir);
        }
        else
        {
            baseDir = Path.GetTempPath();
        }

        string candidate = Path.Combine(baseDir, $"agc-winint-{Guid.NewGuid():N}");
        Directory.CreateDirectory(candidate);
        if (CanAtomicRenameIn(candidate)) return candidate;

        TryDeleteIsolatedTree(candidate);
        fellBack = true;
        string repoCache = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "cache"));
        string fallbackBase = Directory.Exists(Path.GetDirectoryName(repoCache)!)
            ? repoCache
            : AppContext.BaseDirectory;
        Directory.CreateDirectory(fallbackBase);
        string fallback = Path.Combine(fallbackBase, $"agc-winint-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fallback);
        if (!CanAtomicRenameIn(fallback))
            throw new IOException($"无法在隔离目录执行原子重命名：{fallback}");
        return fallback;
    }

    internal static void EnsureSafeSyntheticParent(string parentPath)
    {
        string fullPath = Path.GetFullPath(parentPath);
        string norm = NormalizePath(fullPath);
        SafeDeleter.CheckAncestors(norm.EndsWith(':') ? fullPath : norm);

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string? usersDir = string.IsNullOrWhiteSpace(userProfile) ? null : Path.GetDirectoryName(NormalizePath(userProfile));
        string? appDataRoot = string.IsNullOrWhiteSpace(appData) ? null : Path.GetDirectoryName(NormalizePath(appData));

        // Exact-match block on drive root, user profile root, and AppData containers so synthetic
        // temp directories under %TEMP% (e.g. %USERPROFILE%\AppData\Local\Temp\...) are permitted.
        string?[] exactOnlyForbidden =
        [
            Path.GetPathRoot(fullPath),
            usersDir,
            userProfile,
            appDataRoot,
            appData,
            localAppData
        ];

        foreach (var bad in exactOnlyForbidden)
        {
            if (string.IsNullOrWhiteSpace(bad)) continue;
            string b = NormalizePath(bad);
            if (norm.Equals(b, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"安全拒绝：测试根目录不能直接使用受保护目录 {b} ({norm})");
            }
        }

        // Always subtree-blocked: real Antigravity / Gemini state and updater locations.
        string?[] alwaysBlockedSubtrees =
        [
            CombineIfRoot(userProfile, ".gemini"),
            CombineIfRoot(appData, "Antigravity"),
            CombineIfRoot(appData, "gemini"),
            CombineIfRoot(localAppData, "antigravity-updater")
        ];

        foreach (var bad in alwaysBlockedSubtrees)
        {
            if (string.IsNullOrWhiteSpace(bad)) continue;
            string b = NormalizePath(bad);
            if (IsSameOrSubtree(norm, b))
            {
                throw new InvalidOperationException($"安全拒绝：测试根目录不能落在受保护路径 {b} 内 ({norm})");
            }
        }

        // Subtree-block personal user folders, except a verified <repo>\cache path (if the repo
        // itself lives inside Downloads/Documents/Desktop). %TEMP% naturally sits outside these folders.
        string? repoCache = TryFindRepoCache();
        bool inVerifiedRepoCache = !string.IsNullOrWhiteSpace(repoCache) && IsSameOrSubtree(norm, repoCache);
        if (!inVerifiedRepoCache)
        {
            string?[] protectedUserSubtrees =
            [
                CombineIfRoot(userProfile, "Desktop"),
                CombineIfRoot(userProfile, "Documents"),
                CombineIfRoot(userProfile, "Downloads"),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            ];

            foreach (var bad in protectedUserSubtrees)
            {
                if (string.IsNullOrWhiteSpace(bad)) continue;
                string b = NormalizePath(bad);
                if (IsSameOrSubtree(norm, b))
                {
                    throw new InvalidOperationException($"安全拒绝：测试根目录不能落在受保护路径 {b} 内 ({norm})");
                }
            }
        }
    }

    private static string NormalizePath(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string? CombineIfRoot(string root, string child)
        => string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, child);

    private static bool IsSameOrSubtree(string candidate, string root)
        => candidate.Equals(root, StringComparison.OrdinalIgnoreCase)
           || candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string? TryFindRepoCache()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            string? dir = NormalizePath(start);
            while (!string.IsNullOrEmpty(dir))
            {
                if (dir.Length <= 2 && dir.EndsWith(':')) break;
                if (File.Exists(Path.Combine(dir, "src", "AntigravityCleaner.csproj"))
                    && File.Exists(Path.Combine(dir, "AGENTS.md")))
                {
                    return NormalizePath(Path.Combine(dir, "cache"));
                }
                dir = Path.GetDirectoryName(dir);
            }
        }
        return null;
    }

    private static bool CanAtomicRenameIn(string dir)
    {
        string src = Path.Combine(dir, ".probe_" + Guid.NewGuid().ToString("N"));
        string dst = src + ".moved";
        try
        {
            File.WriteAllText(src, "probe");
            File.Move(src, dst, overwrite: true);
            File.Delete(dst);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { if (File.Exists(src)) File.Delete(src); } catch { }
            try { if (File.Exists(dst)) File.Delete(dst); } catch { }
            return false;
        }
    }

    internal static void TryDeleteIsolatedTree(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        string name = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!name.StartsWith("agc-winint-", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            // Unlink any test junctions first without following into targets
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                        Directory.Delete(dir, false);
                }
                catch { }
            }
            Directory.Delete(root, true);
        }
        catch { }
    }

    internal static CleanerEngine CreateIsolatedEngine(string root, ClientProfile profile = ClientProfile.Desktop)
    {
        var e = new CleanerEngine(
            Path.Combine(root, "self"),
            Path.Combine(root, "gemini"),
            Path.Combine(root, "appdata_agy"),
            Path.Combine(root, "appdata_gemini"),
            Path.Combine(root, "updater"), profile)
        {
            TestRunningProcesses = () => []
        };
        foreach (var d in new[]
                 {
                     e.SelfDir, e.ConvDir, e.BrainDir, e.AnnotDir,
                     e.WorktreesDir, e.DaemonDir, e.PresenceDir, e.CrashesDir,
                     e.GlobalScratchDir, e.AppDataAgy, e.LocalUpdater
                 })
        {
            Directory.CreateDirectory(d);
        }
        return e;
    }

    internal static byte[] VarUInt(uint value)
    {
        var bytes = new List<byte>();
        do
        {
            byte b = (byte)(value & 127);
            value >>= 7;
            bytes.Add(value > 0 ? (byte)(b | 128) : b);
        } while (value > 0);
        return bytes.ToArray();
    }

    internal static byte[] Field(uint field, byte[] value)
        => [.. VarUInt((field << 3) | 2), .. VarUInt((uint)value.Length), .. value];

    internal static byte[] UuidField(uint field, string value)
        => Field(field, Encoding.ASCII.GetBytes(value));

    internal static byte[] WorkflowMeta(string rootId, uint step)
        => [.. UuidField(6, rootId), .. Field(12, [.. Field(1, [.. UuidField(1, rootId), 16, .. VarUInt(step)]), 24, 1])];

    internal static byte[] OrdinaryMeta(string parentId, string rootId)
        => [.. UuidField(5, parentId), .. UuidField(6, rootId)];

    internal static byte[] HubEntry(string cid, byte[] rawSummary)
        => Field(1, [.. UuidField(1, cid), .. Field(2, rawSummary)]);

    internal static void InitSummaryTables(string dbPath)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS conversation_summaries(
                conversation_id TEXT PRIMARY KEY,
                parent_conversation_id TEXT,
                nesting_depth INTEGER,
                agent_name TEXT,
                title TEXT,
                status TEXT,
                not_fully_idle INTEGER,
                killed INTEGER,
                source TEXT,
                last_modified_time TEXT,
                last_user_input_time TEXT,
                raw_summary BLOB);
            CREATE TABLE IF NOT EXISTS conversations_fts(conversation_id TEXT, archived INTEGER);
            CREATE TABLE IF NOT EXISTS conversation_parents(conversation_id TEXT, parent_id TEXT);
            """;
        cmd.ExecuteNonQuery();
    }

    internal static void SeedConversation(
        CleanerEngine engine,
        string cid,
        string? parentId,
        string rootId,
        int nestingDepth,
        string agentName,
        string title,
        DateTime activityUtc,
        uint? workflowStep = null,
        bool addFts = true,
        bool createBrainDir = true,
        int brainPayloadBytes = 256)
    {
        byte[] meta = workflowStep.HasValue
            ? WorkflowMeta(rootId, workflowStep.Value)
            : string.IsNullOrEmpty(parentId)
                ? UuidField(6, rootId)
                : OrdinaryMeta(parentId, rootId);
        byte[] raw = Field(17, meta);

        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = engine.SummariesDbPath, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO conversation_summaries
                (conversation_id, parent_conversation_id, nesting_depth, agent_name, title, status, not_fully_idle, killed, source, last_modified_time, last_user_input_time, raw_summary)
                VALUES ($c, $p, $d, $a, $t, 'CASCADE_RUN_STATUS_IDLE', 0, 0, '', $m, '0001-01-01 00:00:00+00:00', $r);
                """;
            cmd.Parameters.AddWithValue("$c", cid);
            cmd.Parameters.AddWithValue("$p", parentId ?? "");
            cmd.Parameters.AddWithValue("$d", nestingDepth);
            cmd.Parameters.AddWithValue("$a", agentName);
            cmd.Parameters.AddWithValue("$t", title);
            cmd.Parameters.AddWithValue("$m", activityUtc.ToString("O"));
            cmd.Parameters.Add("$r", SqliteType.Blob).Value = raw;
            cmd.ExecuteNonQuery();

            if (addFts)
            {
                using var fts = conn.CreateCommand();
                fts.CommandText = "INSERT INTO conversations_fts VALUES ($c, 0)";
                fts.Parameters.AddWithValue("$c", cid);
                fts.ExecuteNonQuery();
            }

            if (!string.IsNullOrEmpty(parentId) && !workflowStep.HasValue)
            {
                using var par = conn.CreateCommand();
                par.CommandText = "INSERT INTO conversation_parents VALUES ($c, $p)";
                par.Parameters.AddWithValue("$c", cid);
                par.Parameters.AddWithValue("$p", parentId);
                par.ExecuteNonQuery();
            }
        }

        string dbFile = Path.Combine(engine.ConvDir, cid + ".db");
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbFile, Pooling = false }.ToString()))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE trajectory_meta(cascade_id TEXT, trajectory_type INTEGER);
                INSERT INTO trajectory_meta VALUES ($c, 4);
                CREATE TABLE parent_references(idx INTEGER, data BLOB);
                CREATE TABLE trajectory_metadata_blob(data BLOB);
                INSERT INTO trajectory_metadata_blob VALUES ($m);
                """;
            cmd.Parameters.AddWithValue("$c", cid);
            cmd.Parameters.Add("$m", SqliteType.Blob).Value = meta;
            cmd.ExecuteNonQuery();
        }
        File.SetLastWriteTimeUtc(dbFile, activityUtc);

        if (createBrainDir)
        {
            string sysLogs = Path.Combine(engine.BrainDir, cid, ".system_generated", "logs");
            Directory.CreateDirectory(sysLogs);
            string logFile = Path.Combine(sysLogs, "transcript.jsonl");
            File.WriteAllText(logFile, new string('x', Math.Max(8, brainPayloadBytes)), Encoding.UTF8);
            File.SetLastWriteTimeUtc(logFile, activityUtc);
            Directory.SetLastWriteTimeUtc(sysLogs, activityUtc);
            Directory.SetLastWriteTimeUtc(Path.Combine(engine.BrainDir, cid, ".system_generated"), activityUtc);
            Directory.SetLastWriteTimeUtc(Path.Combine(engine.BrainDir, cid), activityUtc);
        }
    }

    internal static void WriteHubFile(CleanerEngine engine, IEnumerable<(string Cid, byte[] Raw)> entries)
    {
        string hubPath = engine.HubPath;
        var bytes = new List<byte>();
        foreach (var (cid, raw) in entries)
            bytes.AddRange(HubEntry(cid, raw));
        File.WriteAllBytes(hubPath, bytes.ToArray());
    }

    internal static long ScalarLong(string dbPath, string sql)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0);
    }

    internal static bool TryCreateNtfsJunction(string linkPath, string targetPath)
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
