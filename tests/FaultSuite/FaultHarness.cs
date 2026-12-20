using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner.FaultSuite;

internal sealed class FaultRunner
{
    public int Passed { get; private set; }
    public int Failed { get; private set; }
    public int Skipped { get; private set; }
    public List<string> Failures { get; } = [];

    public void RunCase(string root, string name, Action<string> body)
    {
        string caseRoot = Path.Combine(root, name);
        Directory.CreateDirectory(caseRoot);
        try
        {
            body(caseRoot);
            Passed++;
            Console.WriteLine($"[FAULT_PASS] {name}");
        }
        catch (SkipFaultTestException skip)
        {
            Skipped++;
            Console.WriteLine($"[FAULT_SKIP] {name}: {skip.Message}");
        }
        catch (Exception ex)
        {
            Failed++;
            string detail = $"{name}: {ex.Message}";
            Failures.Add(detail);
            Console.WriteLine($"[FAULT_FAIL] {detail}");
        }
        finally
        {
            FaultHelpers.CleanupTreeBestEffort(caseRoot);
        }
    }

    public static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

internal sealed class SkipFaultTestException : Exception
{
    public SkipFaultTestException(string message) : base(message) { }
}

internal static class FaultHelpers
{
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    public static CleanerEngine CreateIsolatedEngine(string root, ClientProfile profile = ClientProfile.Desktop)
    {
        var engine = new CleanerEngine(
            Path.Combine(root, "self"),
            Path.Combine(root, "gemini"),
            Path.Combine(root, "appdata_agy"),
            Path.Combine(root, "appdata_gemini"),
            Path.Combine(root, "updater"), profile)
        {
            TestRunningProcesses = () => []
        };
        Directory.CreateDirectory(engine.SelfDir);
        Directory.CreateDirectory(engine.ConvDir);
        Directory.CreateDirectory(engine.BrainDir);
        Directory.CreateDirectory(engine.AnnotDir);
        Directory.CreateDirectory(engine.WorktreesDir);
        Directory.CreateDirectory(engine.DaemonDir);
        Directory.CreateDirectory(engine.PresenceDir);
        Directory.CreateDirectory(engine.CrashesDir);
        Directory.CreateDirectory(engine.GlobalScratchDir);
        Directory.CreateDirectory(engine.SidecarDir);
        Directory.CreateDirectory(engine.BrowserRecDir);
        Directory.CreateDirectory(engine.AppDataAgy);
        Directory.CreateDirectory(engine.AppDataGemini);
        Directory.CreateDirectory(engine.LocalUpdater);
        return engine;
    }

    public static string NewId() => Guid.NewGuid().ToString("D");

    public static SqliteConnection OpenDb(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        conn.Open();
        return conn;
    }

    public static long ExecSql(string dbPath, string sql, params (string Name, object Value)[] parameters)
    {
        using var conn = OpenDb(dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, val) in parameters)
            cmd.Parameters.AddWithValue(name, val);
        object? scalar = cmd.ExecuteScalar();
        return scalar == null || scalar is DBNull ? 0L : Convert.ToInt64(scalar);
    }

    public static void CreateModernSummariesSchema(string dbPath)
    {
        ExecSql(dbPath, """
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
                raw_summary BLOB
            );
            CREATE TABLE IF NOT EXISTS conversations_fts(
                conversation_id TEXT,
                archived INTEGER
            );
            CREATE TABLE IF NOT EXISTS conversation_parents(
                conversation_id TEXT,
                parent_id TEXT
            );
            """);
    }

    public static void CreateLegacySummariesSchema(string dbPath)
    {
        ExecSql(dbPath, """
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
                last_modified_time TEXT
            );
            CREATE TABLE IF NOT EXISTS conversations_fts(
                conversation_id TEXT,
                archived INTEGER
            );
            CREATE TABLE IF NOT EXISTS conversation_parents(
                conversation_id TEXT,
                parent_id TEXT
            );
            """);
    }

    public static byte[] VarUInt(uint value)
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

    public static byte[] PbField(uint field, byte[] value) =>
        [.. VarUInt((field << 3) | 2), .. VarUInt((uint)value.Length), .. value];

    public static byte[] PbUuid(uint field, string uuid) =>
        PbField(field, Encoding.ASCII.GetBytes(uuid));

    public static byte[] BuildRootMeta(string rootId) => PbUuid(6, rootId);

    public static byte[] BuildChildMeta(string parentId, string rootId) =>
        [.. PbUuid(5, parentId), .. PbUuid(6, rootId)];

    public static byte[] BuildWorkflowMeta(string rootId, uint step, string? repeat = null) =>
        [.. PbUuid(6, rootId), .. PbField(12, [.. PbField(1, [.. PbUuid(1, repeat ?? rootId), 16, .. VarUInt(step)]), 24, 1])];

    public static byte[] WrapRawSummary(byte[] innerMeta, bool archived = false)
    {
        byte[] summary = PbField(17, innerMeta);
        return archived ? [.. PbField(15, [32, 1]), .. summary] : summary;
    }

    public static byte[] BuildHubSummaryEntry(string cid, byte[] rawSummary) =>
        PbField(1, [.. PbUuid(1, cid), .. PbField(2, rawSummary)]);

    public static byte[] BuildHubMarkerEntry(string cid, ulong markerTs = 1700000000) =>
        PbField(2, [.. PbUuid(1, cid), 16, .. VarUInt((uint)markerTs)]);

    public static byte[] BuildType22Ref(string targetRootId) =>
        [.. PbUuid(1, NewId()), 16, 1, .. PbUuid(6, targetRootId)];

    public static void SeedModernSession(
        CleanerEngine engine,
        string cid,
        string? parentId,
        int depth,
        string agentName,
        byte[] innerMeta,
        DateTime mtimeUtc,
        bool notFullyIdle = false,
        string status = "CASCADE_RUN_STATUS_IDLE",
        bool archivedFts = false,
        bool archivedRaw = false,
        bool addBrain = true,
        string? title = null)
    {
        byte[] raw = WrapRawSummary(innerMeta, archivedRaw);
        const string zeroInput = "0001-01-01 00:00:00+00:00";
        ExecSql(
            engine.SummariesDbPath,
            """
            INSERT INTO conversation_summaries(
                conversation_id, parent_conversation_id, nesting_depth, agent_name, title,
                status, not_fully_idle, killed, source, last_modified_time, last_user_input_time, raw_summary)
            VALUES ($c, $p, $d, $a, $t, $s, $nfi, 0, '', $lm, $li, $raw);
            INSERT INTO conversations_fts(conversation_id, archived) VALUES ($c, $arch);
            """,
            ("$c", cid),
            ("$p", parentId ?? ""),
            ("$d", depth),
            ("$a", agentName),
            ("$t", title ?? $"sess-{cid[..6]}"),
            ("$s", status),
            ("$nfi", notFullyIdle ? 1 : 0),
            ("$lm", mtimeUtc.ToString("O")),
            ("$li", zeroInput),
            ("$raw", raw),
            ("$arch", archivedFts ? 1 : 0));

        if (!string.IsNullOrEmpty(parentId))
        {
            ExecSql(engine.SummariesDbPath,
                "INSERT INTO conversation_parents(conversation_id, parent_id) VALUES ($c, $p);",
                ("$c", cid), ("$p", parentId));
        }

        string convDb = Path.Combine(engine.ConvDir, cid + ".db");
        ExecSql(convDb,
            """
            CREATE TABLE trajectory_meta(cascade_id TEXT, trajectory_type INTEGER);
            INSERT INTO trajectory_meta VALUES ($c, 4);
            CREATE TABLE parent_references(idx INTEGER, data BLOB);
            CREATE TABLE trajectory_metadata_blob(data BLOB);
            INSERT INTO trajectory_metadata_blob VALUES ($m);
            """,
            ("$c", cid),
            ("$m", innerMeta));
        File.SetLastWriteTimeUtc(convDb, mtimeUtc);

        if (addBrain)
        {
            string sysDir = Path.Combine(engine.BrainDir, cid, ".system_generated");
            Directory.CreateDirectory(sysDir);
            string logFile = Path.Combine(sysDir, "trace.log");
            File.WriteAllText(logFile, "trace", Encoding.UTF8);
            File.SetLastWriteTimeUtc(logFile, mtimeUtc);
            Directory.SetLastWriteTimeUtc(sysDir, mtimeUtc);
            Directory.SetLastWriteTimeUtc(Path.Combine(engine.BrainDir, cid), mtimeUtc);
        }
    }

    public static void SeedType22Database(CleanerEngine engine, string detachedId, string referencedRootId)
    {
        string convDb = Path.Combine(engine.ConvDir, detachedId + ".db");
        ExecSql(convDb,
            """
            CREATE TABLE trajectory_meta(cascade_id TEXT, trajectory_type INTEGER);
            INSERT INTO trajectory_meta VALUES ($c, 22);
            CREATE TABLE parent_references(idx INTEGER, data BLOB);
            INSERT INTO parent_references VALUES (0, $d);
            """,
            ("$c", detachedId),
            ("$d", BuildType22Ref(referencedRootId)));
    }

    public static bool TryCreateJunction(string linkPath, string targetPath)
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

    public static bool TryCreateHardLink(string newLinkPath, string existingFilePath)
    {
        try
        {
            return CreateHardLinkW(newLinkPath, existingFilePath, IntPtr.Zero);
        }
        catch
        {
            return false;
        }
    }

    public static FileSystemAccessRule DenyCurrentUserListRule()
    {
        var sid = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("无法获取当前用户 SID");
        return new FileSystemAccessRule(
            sid,
            FileSystemRights.ListDirectory | FileSystemRights.ReadData,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Deny);
    }

    public static void AddDenyRule(string dirPath, FileSystemAccessRule rule)
    {
        var info = new DirectoryInfo(dirPath);
        var sec = info.GetAccessControl();
        sec.AddAccessRule(rule);
        info.SetAccessControl(sec);
    }

    public static void RemoveDenyRuleBestEffort(string dirPath, FileSystemAccessRule rule)
    {
        try
        {
            if (!Directory.Exists(dirPath)) return;
            var info = new DirectoryInfo(dirPath);
            var sec = info.GetAccessControl();
            sec.RemoveAccessRule(rule);
            info.SetAccessControl(sec);
        }
        catch { }
    }

    public static Process StartSelfChild(params string[] args)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath)!
            .Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        }
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        return Process.Start(psi) ?? throw new InvalidOperationException("无法启动测试子进程");
    }

    public static void CleanupTreeBestEffort(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            var stack = new Stack<string>();
            stack.Push(path);
            while (stack.Count > 0)
            {
                string cur = stack.Pop();
                var di = new DirectoryInfo(cur);
                if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    try { di.Delete(false); } catch { }
                    continue;
                }
                if ((di.Attributes & FileAttributes.ReadOnly) != 0)
                {
                    try { di.Attributes &= ~FileAttributes.ReadOnly; } catch { }
                }
                try
                {
                    foreach (var sub in di.EnumerateDirectories())
                    {
                        if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            try { sub.Delete(false); } catch { }
                        }
                        else
                        {
                            stack.Push(sub.FullName);
                        }
                    }
                    foreach (var file in di.EnumerateFiles())
                    {
                        if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                        {
                            try { file.Attributes &= ~FileAttributes.ReadOnly; } catch { }
                        }
                    }
                }
                catch { }
            }
            Directory.Delete(path, true);
        }
        catch { }
    }
}
