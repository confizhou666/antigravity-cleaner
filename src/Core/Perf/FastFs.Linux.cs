using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace AntigravityCleaner.Perf;

internal static partial class FastFs
{
    // Linux UAPI statx layout is shared by x64 and arm64.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public long Size;
        [FieldOffset(80)] public long BirthSeconds;
        [FieldOffset(88)] public uint BirthNanos;
        [FieldOffset(112)] public long WriteSeconds;
        [FieldOffset(120)] public uint WriteNanos;
        [FieldOffset(136)] public uint Major;
        [FieldOffset(140)] public uint Minor;

        public readonly ulong Device => ((ulong)Major << 32) | Minor;
        public readonly bool Directory => (Mode & 0xf000) == 0x4000;
        public readonly bool SingleFile => (Mode & 0xf000) == 0x8000 && Links == 1;
        // Reuse the engine's link veto for multi-linked files and non-regular nodes too.
        public readonly uint Attributes => (Directory ? FILE_ATTRIBUTE_DIRECTORY : SingleFile ? 0 : FILE_ATTRIBUTE_REPARSE_POINT)
            | ((Mode & 0x92) == 0 ? FILE_ATTRIBUTE_READONLY : 0);
        private static long FileTime(long seconds, uint nanos)
        {
            const long minUnixSeconds = -11644473600L; // 1601-01-01T00:00:00Z
            const long maxUnixSeconds = 253402300799L; // 9999-12-31T23:59:59Z
            if (seconds < minUnixSeconds) return 0;
            if (seconds > maxUnixSeconds) return DateTime.MaxValue.Ticks - FileTimeEpochTicks;
            long clampedNanos = nanos > 999_999_999u ? 999_999_999u : nanos;
            return DateTime.UnixEpoch.ToFileTimeUtc() + seconds * TimeSpan.TicksPerSecond + clampedNanos / 100;
        }
        public readonly long Written => FileTime(WriteSeconds, WriteNanos);
        public readonly ResidualFileWitness Witness => new(Device, Inode,
            (Mask & 0x800) != 0 ? FileTime(BirthSeconds, BirthNanos) : 0, Written, Size);
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatAt(int fd, string path, int flags, uint mask, out Statx stat);

    private static bool LinuxStat(string path, out Statx stat, int fd = -100)
    {
        // AT_FDCWD + AT_SYMLINK_NOFOLLOW, or AT_EMPTY_PATH for an open descriptor.
        if (StatAt(fd, path, fd == -100 ? 0x100 : 0x1000, 0xfff, out stat) != 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == 2) return false;
            if (error == 38) throw new PlatformNotSupportedException("内核不支持 statx，已停止清理");
            throw new IOException($"无法核验文件属性 (statx errno={error})");
        }
        const uint required = 0x347; // type, mode, nlink, mtime, ino, size
        if ((stat.Mask & required) != required) throw new IOException("statx 文件属性不完整，已保留");
        return true;
    }

    internal static ulong LinuxDevice(string path) => LinuxStat(path, out var st) && st.Directory
        ? st.Device : throw new IOException("无法确认目录所在设备");

    private static bool LinuxPathInfo(string path, out PathInfo info)
    {
        bool found = LinuxStat(Path.TrimEndingDirectorySeparator(path), out var st);
        info = found ? new PathInfo(true, st.Attributes, st.Directory ? 0 : st.Size, st.Written) : default;
        return found;
    }

    private static List<FastEntry> LinuxList(string dir, bool files, bool dirs, bool skipLinks, bool strict,
        string? stem, bool fullPath)
    {
        var list = new List<FastEntry>();
        if (string.IsNullOrWhiteSpace(dir)) return list;
        if (stem != null && !ParseCache.IsUuid(stem)) throw new ArgumentException("Invalid conversation ID.");
        try
        {
            SafeDeleter.CheckAncestors(dir);
            if (!LinuxStat(dir, out var root)) return list;
            if (!root.Directory) throw new IOException("路径不是目录");
            foreach (string child in Directory.EnumerateFileSystemEntries(dir))
            {
                string name = Path.GetFileName(child);
                if (stem != null && !name.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) continue;
                if (!LinuxStat(child, out var st)) throw new IOException("枚举期间目录已变化");
                if (st.Directory ? !dirs : !files || (skipLinks && !st.SingleFile)) continue;
                list.Add(new FastEntry(fullPath ? child : "", name, st.Attributes, st.Directory ? 0 : st.Size, st.Written));
            }
        }
        catch (Exception ex) when (!strict && ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { list.Clear(); }
        return list;
    }

    private static bool LinuxHasEntry(string dir, string id)
    {
        try
        {
            return ListDirectory(dir, requireComplete: true, conversationStem: id).Any(e =>
                e.Name.Length == id.Length || e.Name[id.Length] == '.');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return true; }
    }

    private static bool LinuxEmpty(string path)
    {
        try
        {
            SafeDeleter.CheckAncestors(path);
            return LinuxStat(path, out var st) && st.Directory && !Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    private static IEnumerable<FastEntry> LinuxTree(string root, ulong device, bool statsOnly = false)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var dir))
        {
            if (LinuxDevice(dir) != device) throw new IOException("目录跨设备，已保留");
            foreach (string path in Directory.EnumerateFileSystemEntries(dir))
            {
                if (!LinuxStat(path, out var st) || st.Device != device || (!st.Directory && !st.SingleFile))
                {
                    // Count ordinary siblings for preview. Manifest and deletion still veto the entire tree.
                    if (statsOnly) continue;
                    throw new IOException("目录含链接或无法完整检查，已保留");
                }
                if (st.Directory) pending.Push(path);
                yield return new FastEntry(path, Path.GetFileName(path), st.Attributes, st.Directory ? 0 : st.Size, st.Written);
            }
        }
    }

    private static bool LinuxUnsafeTree(string path, int limit)
    {
        try
        {
            SafeDeleter.CheckAncestors(path);
            if (!LinuxStat(path, out var st)) return false;
            return path.Length >= limit || (!st.Directory ? !st.SingleFile :
                LinuxTree(path, st.Device).Any(e => e.FullPath.Length >= limit));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return true; }
    }

    private static (long, int, DateTime) LinuxStats(string path)
    {
        try
        {
            SafeDeleter.CheckAncestors(path);
            if (!LinuxStat(path, out var st)) return default;
            if (!st.Directory) return st.SingleFile ? (st.Size, 1, FileTimeToDateTimeUtc(st.Written)) : default;
            long bytes = 0, newest = st.Written;
            int files = 0;
            foreach (var e in LinuxTree(path, st.Device, statsOnly: true))
            {
                newest = Math.Max(newest, e.LastWriteFileTime);
                if (!e.IsDirectory) { bytes += e.Size; files++; }
            }
            return (bytes, files, FileTimeToDateTimeUtc(newest));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return default; }
    }

    private static BrainDirStats LinuxBrainStats(string root)
    {
        long bytes = 0, scratchBytes = 0, newest = 0;
        int files = 0, scratchFiles = 0;
        bool scratch = false, work = false, nestedScratch = false, unsafeTree = false;
        try
        {
            SafeDeleter.CheckAncestors(root);
            if (!LinuxStat(root, out var st)) return default;
            if (!st.Directory) throw new IOException();
            newest = st.Written;
            foreach (var e in LinuxTree(root, st.Device))
            {
                newest = Math.Max(newest, e.LastWriteFileTime);
                if (!e.IsDirectory) { bytes += e.Size; files++; }
                string rel = Path.GetRelativePath(root, e.FullPath);
                if (rel.StartsWith("scratch/", PlatformPaths.PathComparison))
                {
                    nestedScratch = true;
                    if (!e.IsDirectory) { scratchBytes += e.Size; scratchFiles++; }
                }
                else if (rel == "scratch" && e.IsDirectory) scratch = true;
                else if (!(e.IsDirectory && rel is ".system_generated" or ".user_uploaded")
                    && !rel.StartsWith(".system_generated/", PlatformPaths.PathComparison)) work = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { work = unsafeTree = true; }
        return new BrainDirStats(bytes, files, FileTimeToDateTimeUtc(newest), scratch, scratchBytes, scratchFiles,
            work || (nestedScratch && scratchFiles == 0), unsafeTree);
    }

    private static bool LinuxManifest(string path, bool hash, out string? digest, out long bytes, out int files,
        out DateTime newest, out bool unsafeTree, long maxBytes)
    {
        digest = null; bytes = files = 0; newest = default; unsafeTree = false;
        try
        {
            SafeDeleter.CheckAncestors(path);
            if (!LinuxStat(path, out var st)) return false;
            if (!st.Directory) throw new IOException();
            var entries = new List<(string, bool, string, long, long)>();
            long stamp = st.Written;
            foreach (var e in LinuxTree(path, st.Device))
            {
                stamp = Math.Max(stamp, e.LastWriteFileTime);
                if (!e.IsDirectory) { bytes += e.Size; files++; }
                string rel = Path.GetRelativePath(path, e.FullPath);
                entries.Add((rel, e.IsDirectory, e.FullPath, e.Size, e.LastWriteFileTime));
            }
            return HashManifest(entries, hash, bytes, maxBytes, stamp, out digest, out newest, out unsafeTree);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { unsafeTree = true; return false; }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenLinux(string path, int flags);
    [DllImport("libc", EntryPoint = "unlink", SetLastError = true)]
    private static extern int Unlink(string path);

    private static int LinuxOpenNoFollowFlag => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => 0x20000,   // asm-generic/fcntl.h: 0400000
        Architecture.Arm64 => 0x8000,  // arch/arm64/include/uapi/asm/fcntl.h: 0100000
        _ => throw new PlatformNotSupportedException($"当前 Linux 架构尚未核验 O_NOFOLLOW 常量: {RuntimeInformation.ProcessArchitecture}")
    };

    private static FileStream OpenLinuxFile(string path, out ResidualFileWitness observed)
    {
        SafeDeleter.CheckAncestors(path);
        int fd = OpenLinux(path, 0x80000 | LinuxOpenNoFollowFlag | 0x800); // O_RDONLY | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK
        if (fd < 0) throw new IOException($"无法打开文件 (errno={Marshal.GetLastPInvokeError()})");
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            if (!LinuxStat("", out var st, fd) || !st.SingleFile) throw new IOException("文件含链接，已保留");
            observed = st.Witness;
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    private static string? LinuxHash(string path)
    {
        try
        {
            using var file = OpenLinuxFile(path, out _);
            return Convert.ToHexString(SHA256.HashData(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    private static bool LinuxWitness(string path, out ResidualFileWitness witness)
    {
        witness = default;
        if (!LinuxStat(path, out var st) || !st.SingleFile || st.Inode == 0) return false;
        witness = st.Witness;
        return true;
    }

    private static (bool, string) LinuxUnlink(string path, string? digest, long size, long time, ResidualFileWitness? approved)
    {
        try
        {
            if (!LinuxStat(path, out _)) return (true, "already_missing");
            using var file = OpenLinuxFile(path, out var seen);
            if (approved.HasValue && approved != seen || (digest == null
                ? seen.Size != size || seen.LastWriteFileTime != time
                : !StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(SHA256.HashData(file)), digest)))
                return (false, "文件已变化，已保留");
            if (!LinuxWitness(path, out var current) || current != seen) return (false, "文件已替换，已保留");
            return Unlink(path) == 0 ? (true, "deleted") : (false, $"删除失败 (errno={Marshal.GetLastPInvokeError()})");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { return (false, ex.Message); }
    }

    private static bool LinuxDelete(string path, bool directory)
    {
        SafeDeleter.CheckAncestors(path);
        if (!LinuxStat(path, out var st)) return false;
        if (st.Directory != directory) throw new IOException("目标类型已变化");
        if (!directory)
        {
            var (ok, msg) = LinuxUnlink(path, null, st.Size, st.Written, st.Witness);
            if (!ok) throw new IOException(msg);
            return msg == "deleted";
        }
        // Collect before removal. A new entry prevents rmdir instead of being swept up.
        foreach (var e in LinuxTree(path, st.Device).Reverse())
        {
            if (e.IsDirectory) Directory.Delete(e.FullPath);
            else File.Delete(e.FullPath);
        }
        Directory.Delete(path);
        return true;
    }
}
