using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using AntigravityCleaner.Perf;
using Microsoft.Data.Sqlite;

namespace AntigravityCleaner;

internal static partial class SelfTest
{
    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string existing, string path);

    private static void RunLinuxRegressions(string tmpRoot)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        string root = Directory.CreateDirectory(Path.Combine(tmpRoot, "posix")).FullName;
        string allowed = Directory.CreateDirectory(Path.Combine(root, "Cache")).FullName;
        var deleter = new SafeDeleter([allowed], [], [], null);
        string lower = Directory.CreateDirectory(Path.Combine(root, "cache")).FullName;
        string outside = Path.Combine(lower, "keep");
        File.WriteAllText(outside, "keep");
        SafeDeleter.CheckAncestors("/");
        Check(FastFs.GetPathInfo("/").IsDirectory && !deleter.DeletePath(outside, false).Ok
            && !PlatformPaths.PathComparer.Equals(allowed, lower), "Linux · 根目录与大小写敏感路径围栏");

        string tree = Directory.CreateDirectory(Path.Combine(allowed, "nested")).FullName;
        string item = Path.Combine(tree, "item");
        File.CreateSymbolicLink(item, outside);
        Check(!deleter.DeletePath(item).Ok && !deleter.DeletePath(tree, false).Ok
            && FastFs.ComputeFileSha256(item) == null && File.ReadAllText(outside) == "keep",
            "Linux · POSIX 直接与嵌套符号链接均阻断");
        File.Delete(item);
        var mode = File.GetUnixFileMode(outside);
        Check(Link(outside, item) == 0 && !deleter.DeletePath(item, false).Ok && !deleter.DeletePath(tree).Ok
            && !FastFs.TryCaptureResidualWitness(item, out _) && File.GetUnixFileMode(outside) == mode
            && File.ReadAllText(item) == "keep", "Linux · link(2) 硬链接保留，外部权限不变");
        File.Delete(item);

        string db = Path.Combine(allowed, "a # % ? 中文.db");
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version=37";
            cmd.ExecuteNonQuery();
        }
        string uri = SafeDeleter.ToImmutableSqliteUri(db);
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = uri, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version";
            Check(uri.StartsWith("file:///", StringComparison.Ordinal) && uri.Contains("%20%23%20%25%20%3F")
                && (long)cmd.ExecuteScalar()! == 37, "Linux · SQLite immutable URI 实读含空格、#/%/? 的路径");
        }

        string trash = SafeDeleter.TestTrashDirOverride!;
        string info = Path.Combine(trash, "info");
        var moved = deleter.DeletePath(db);
        Check(moved.Ok && !File.Exists(db), "Linux · FreeDesktop Trash 同设备原子移入");
        string record = Directory.GetFiles(info, "*.trashinfo").Single();
        string[] lines = File.ReadAllLines(record);
        Check(lines.Length == 3 && lines[0] == "[Trash Info]" && lines[1].StartsWith("Path=/", StringComparison.Ordinal)
            && lines[1].Contains("%20%23%20%25%20%3F") && Uri.UnescapeDataString(lines[1][5..]) == db
            && DateTime.TryParseExact(lines[2], "'DeletionDate='yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _) && File.Exists(Path.Combine(trash, "files", Path.GetFileNameWithoutExtension(record))),
            "Linux · .trashinfo 路径、时间和原文件一一对应");

        File.WriteAllText(item, "retain");
        bool crossDevice = Directory.Exists("/dev/shm") && FastFs.LinuxDevice("/dev/shm") != FastFs.LinuxDevice(tree);
        string other = crossDevice ? Path.Combine("/dev/shm", "agc-" + Guid.NewGuid().ToString("N")) : Path.Combine(root, "redirect");
        if (!crossDevice) Directory.CreateSymbolicLink(other, lower);
        SafeDeleter.TestTrashDirOverride = other;
        try
        {
            var refused = deleter.DeletePath(item);
            Check(!refused.Ok && File.ReadAllText(item) == "retain" && (!crossDevice || refused.Message.Contains("跨文件系统")),
                crossDevice ? "Linux · 跨设备回收拒绝，原文件保留" : "Linux · 回收站符号链接拒绝，原文件保留");
        }
        finally
        {
            SafeDeleter.TestTrashDirOverride = trash;
            if (Directory.Exists(other)) Directory.Delete(other, crossDevice);
        }

        var snapshot = FastProcess.Snapshot();
        int pid = Environment.ProcessId;
        Check(snapshot.AlivePids.Contains(pid) && !snapshot.AntigravityProcesses.Any(s => s.EndsWith($"(PID:{pid})", StringComparison.Ordinal))
            && FastProcess.MatchesLinuxClient(ClientProfile.AgyCli, "agy", "", "")
            && FastProcess.MatchesLinuxClient(ClientProfile.Desktop, "antigravity", "", "")
            && !FastProcess.MatchesLinuxClient(ClientProfile.Desktop, "antigravity-cli", "", "")
            && FastProcess.MatchesLinuxClient(ClientProfile.AgyCli, "language_server", "/bin/language_server_linux_x64", "x\0antigravity-cli")
            && !FastProcess.MatchesLinuxClient(ClientProfile.Desktop, "language_server", "/bin/language_server_linux_x64", "x\0.gemini/antigravity-cli")
            && FastProcess.MatchesLinuxClient(ClientProfile.Desktop, "language_server", "", "language_server_linux_arm64\0.gemini"),
            "Linux · /proc 存活 PID、双端进程分类与清理器自身排除");

        string units = Directory.CreateDirectory(Path.Combine(root, "units")).FullName;
        SchedulerHelper.TestSystemdUserDirOverride = units;
        try
        {
            string unit = Path.Combine(units, "antigravity-auto-cleaner");
            File.WriteAllText(unit + ".service", SchedulerHelper.LinuxService(12, 14, false, true));
            File.WriteAllText(unit + ".timer", SchedulerHelper.LinuxTimer);
            Check(SchedulerHelper.QueryTaskStatus() is { Installed: true, PointsToCurrentExe: true, IntervalDays: 12,
                IdleDays: 14, UseRecycleBin: false }, "Linux · systemd --user service/timer 解析");
        }
        finally { SchedulerHelper.TestSystemdUserDirOverride = null; }

        var cli = new CleanerEngine(Path.Combine(root, "self"), Path.Combine(root, ".gemini"),
            Path.Combine(root, "app"), Path.Combine(root, "legacy"), profile: ClientProfile.AgyCli)
            { TestRunningProcesses = () => [] };
        string log = Path.Combine(Directory.CreateDirectory(Path.Combine(cli.AgyDir, "log")).FullName, "cli-old.log");
        File.WriteAllText(log, "log");
        File.SetLastWriteTimeUtc(log, DateTime.UtcNow.AddDays(-10));
        var opts = new CleanupOptions();
        var scan = cli.Scan(opts);
        Check(cli.LocalUpdater == "" && scan.Actions.Single().TargetPath == log
            && cli.Apply(scan, opts).ExitCode == 0 && !File.Exists(log) && File.Exists(outside),
            "Linux · --profile cli 隔离扫描与过期日志回收");
    }
}
