using System.IO;
using System.Text.Json;
using AntigravityCleaner.Perf;
using AntigravityCleaner.Recovery;

namespace AntigravityCleaner;

public sealed partial class CleanerEngine
{
    internal Func<bool>? TestClientStarted { get; set; }
    internal Func<List<string>>? TestRunningProcesses { get; set; }
    private List<string> DetectedProcesses() => TestRunningProcesses?.Invoke() ?? DetectRunningAntigravity(Profile);
    private bool ClientLocked()
    {
        string path = Path.Combine(IsCli ? AgyDir : AppDataAgy, "lockfile");
        try
        {
            SafeDeleter.CheckAncestors(path);
            if (!SafeDeleter.TryAttributes(path, out _)) return false;
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Restricted process snapshots can miss a live client. A busy or
            // unreadable client lock is sufficient reason to defer offline work.
            return true;
        }
    }

    private bool ClientStarted() => DetectedProcesses().Count != 0 || ClientLocked() || TestClientStarted?.Invoke() == true;
    public List<string> LiveClients()
    {
        var detected = new List<string>(DetectedProcesses());
        if (detected.Count == 0 && ClientLocked()) detected.Add("客户端占用或无法核实");
        return detected;
    }
    internal string MarkerPath => Path.Combine(SelfDir, "logs", "incomplete-" + NormalizedAgyKey + ".json");

    private sealed record PendingBatch(DateTimeOffset Started, string? Backup, string[] Paths, string[] Ids,
        string? BackupSha256 = null, string? HubSha256 = null);

    private sealed class IndexBackupHandles : IDisposable
    {
        private readonly List<Microsoft.Win32.SafeHandles.SafeFileHandle> _files = [];
        internal void Protect(string path)
        {
            SafeDeleter.CheckAncestors(path);
            _files.Add(File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        }
        public void Dispose()
        {
            foreach (var file in _files) file.Dispose();
        }
    }

    private static string? BackupDigest(string path)
    {
        SafeDeleter.CheckAncestors(path);
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return FastFs.ComputeFileSha256(path);
    }

    // Treat paths in a persisted marker as untrusted. Never open a backup
    // outside the managed directory. Old markers lack byte-level evidence.
    private string DescribeBackup(PendingBatch batch)
    {
        if (batch.Backup == null) return "无索引备份。";
        const string unknown = "索引备份未核实。";
        if (batch.BackupSha256 == null) return unknown;
        string name = Path.GetFileName(batch.Backup);
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"\A" + BackupPrefix + @"[0-9]{8}_[0-9]{6}_[0-9]{7}\.db\z",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant)) return unknown;
        string local = Path.Combine(SelfDir, "backups", name);
        if (!PlatformPaths.PathComparer.Equals(local, batch.Backup)) return unknown;
        var record = CheckBackupCopies(local, batch.BackupSha256, batch.HubSha256);
        int count = record.VerifiedBackupItems ?? 0;
        return record.Status switch
        {
            RecoveryStatus.Available => $"索引备份摘要一致 {count}/{record.PlannedItems}。",
            RecoveryStatus.Partial => $"索引备份仅部分一致 {count}/{record.PlannedItems}。",
            _ => unknown
        };
    }

    private static RecoveryRecord CheckBackupCopies(string local, string backupHash, string? hubHash)
    {
        bool Matches(string path, string expected)
        {
            try { return expected.Length == 64 && BackupDigest(path) == expected; }
            catch (Exception ex) when (IsVerificationFailure(ex)) { return false; }
        }
        int count = Matches(local, backupHash) ? 1 : 0;
        if (hubHash != null && Matches(local + ".hub.pb", hubHash)) count++;
        return RecoveryRecord.Prepare(hubHash == null ? 1 : 2).RecordBackupVerification(count);
    }

    private readonly record struct PendingMarker(string Digest, byte[] Bytes);

    private PendingMarker MarkStart(List<CleanupAction> files, ScanResult scan, string? backup, bool index,
        string? backupHash, string? hubHash)
    {
        var marker = JsonSerializer.SerializeToUtf8Bytes(new PendingBatch(DateTimeOffset.UtcNow, backup,
            files.Select(a => a.TargetPath!).ToArray(),
            index ? scan.TargetConvIdsForDb.Union(scan.StaleDbRows, StringComparer.OrdinalIgnoreCase).ToArray() : [],
            backupHash, backup == null ? null : hubHash));
        SavePrivateBytes(MarkerPath, marker, replace: false);
        return new PendingMarker(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(marker)), marker);
    }

    internal string InspectInterruption(bool acknowledge) => ReviewInterruption(acknowledge, null, out _);

    internal string ReviewInterruption(bool acknowledge, string? expectedDigest, out string? digest)
    {
        digest = null;
        using var gate = new Mutex(false, @"Local\AntigravityCleaner-Apply");
        try
        {
            if (!gate.WaitOne(0)) throw new IOException("清理正在运行。");
        }
        catch (AbandonedMutexException) { }
        try
        {
            SafeDeleter.CheckAncestors(MarkerPath);
            if (!SafeDeleter.TryAttributes(MarkerPath, out _))
            {
                if (expectedDigest != null) throw new IOException("中断记录已消失，请重新扫描。");
                return "没有未完成的清理。";
            }
            byte[] bytes;
            using (var file = new FileStream(MarkerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (file.Length > 16 * 1024 * 1024) throw new IOException("记录过大，请检查 logs。");
                bytes = new byte[file.Length];
                file.ReadExactly(bytes);
            }
            digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            if (expectedDigest != null && expectedDigest != digest)
                throw new IOException("中断记录已变化，请重新核对。");
            var batch = JsonSerializer.Deserialize<PendingBatch>(bytes)
                ?? throw new InvalidDataException("未完成记录无法读取。");
            var ids = new HashSet<string>(batch.Ids, StringComparer.OrdinalIgnoreCase);
            if (ids.Any(id => !Guid.TryParseExact(id, "D", out _))) throw new InvalidDataException("记录含有无效 ID。");
            int present = 0;
            foreach (string path in batch.Paths)
            {
                Deleter.ValidateTarget(path);
                if (SafeDeleter.TryAttributes(path, out _)) present++;
            }
            bool unknown = false;
            int found = 0;
            if (ids.Count > 0)
            {
                found = FindRemainingIndexIds(ids, null,
                    out bool hubUnknown, out bool refUnknown).Count;
                unknown = hubUnknown || refUnknown;
            }
            string rows = unknown ? "未核实" : found.ToString();
            string summary = $"上次清理中断。原路径仍存在 {present}/{batch.Paths.Length}，索引仍存在 {rows}/{ids.Count}。"
                + $"备份 {batch.Backup ?? "无"}。{DescribeBackup(batch)}索引备份不含会话文件。未继续删除。";
            if (!acknowledge) return summary;
            // Archive exactly the reviewed bytes first. A crash or an intervening
            // replacement leaves the original lock in force, never resumes work.
            SavePrivateBytes(MarkerPath + "." + Guid.NewGuid().ToString("N") + ".reviewed", bytes, replace: false);
            SafeDeleter.CheckAncestors(MarkerPath);
            var removed = FastFs.DeleteFileHandleBound(MarkerPath, digest);
            if (!removed.Ok || removed.Message != "deleted" || SafeDeleter.TryAttributes(MarkerPath, out _))
                throw new IOException("中断记录已变化或无法归档，请重新核对。");
            return summary + "已归档中断记录，下次清理将重新扫描。";
        }
        finally { gate.ReleaseMutex(); }
    }

    // Probe every selected session member before unlinking the first database.
    // A busy transcript or attached file must not split an otherwise healthy batch.
    private static void RequireIdleFiles(IEnumerable<CleanupAction> actions)
    {
        foreach (var action in actions.Where(x => x.ConvId != null))
        {
            var pending = new Stack<string>();
            pending.Push(action.TargetPath!);
            while (pending.TryPop(out var path))
            {
                var flags = File.GetAttributes(path);
                if ((flags & FileAttributes.ReparsePoint) != 0) throw new IOException("目标包含链接");
                if ((flags & FileAttributes.Directory) != 0)
                {
                    foreach (string entry in Directory.EnumerateFileSystemEntries(path)) pending.Push(entry);
                }
                else
                {
                    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                }
            }
        }
    }

    internal static bool ExactScope(ScanResult scan, CleanupOptions opts)
    {
        if (opts.OnlyIds.Count == 0) return true;
        return !opts.AutoMode && !scan.DbLoadFailed && opts.ConfirmedDeletedRoots.Count == 1
            && scan.TargetConvIdsForDb.SetEquals(opts.OnlyIds) && scan.StaleDbRows.Count == 0
            && scan.Evidence.Count == opts.OnlyIds.Count
            && scan.Evidence.All(p => opts.OnlyIds.Contains(p.Key) && opts.ConfirmedDeletedRoots.Contains(p.Value.RootId))
            && scan.Actions.All(a => (a.Kind == ActionKind.DbRows && a.Category == CleanupCategory.SqliteVacuum)
                || (a.ConvId != null && opts.OnlyIds.Contains(a.ConvId) && a.Category == CleanupCategory.DeletedTrees));
    }
}
