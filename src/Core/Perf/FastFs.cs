using System.IO;
using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.CompilerServices;

namespace AntigravityCleaner.Perf;

internal readonly struct FastEntry
{
    public readonly string FullPath;
    public readonly string Name;
    public readonly uint Attributes;
    public readonly long Size;
    public readonly long LastWriteFileTime;

    public FastEntry(string fullPath, string name, uint attributes, long size, long lastWriteFileTime)
    {
        FullPath = fullPath;
        Name = name;
        Attributes = attributes;
        Size = size;
        LastWriteFileTime = lastWriteFileTime;
    }

    public bool IsDirectory => (Attributes & FastFs.FILE_ATTRIBUTE_DIRECTORY) != 0;
    public bool IsReparsePoint => (Attributes & FastFs.FILE_ATTRIBUTE_REPARSE_POINT) != 0;
    public bool IsReadOnly => (Attributes & FastFs.FILE_ATTRIBUTE_READONLY) != 0;
    public long LastWriteUtcTicks => FastFs.FileTimeToUtcTicks(LastWriteFileTime);
    public DateTime LastWriteTimeUtc => FastFs.FileTimeToDateTimeUtc(LastWriteFileTime);
}

// Identity plus the approved observation, not a guess from a reusable path.
internal readonly record struct ResidualFileWitness(ulong Volume, ulong FileId, long CreationFileTime,
    long LastWriteFileTime, long Size);

internal readonly struct PathInfo
{
    public readonly bool Exists;
    public readonly uint Attributes;
    public readonly long Size;
    public readonly long LastWriteFileTime;

    public PathInfo(bool exists, uint attributes, long size, long lastWriteFileTime)
    {
        Exists = exists;
        Attributes = attributes;
        Size = size;
        LastWriteFileTime = lastWriteFileTime;
    }

    public bool IsDirectory => Exists && (Attributes & FastFs.FILE_ATTRIBUTE_DIRECTORY) != 0;
    public bool IsReparsePoint => Exists && (Attributes & FastFs.FILE_ATTRIBUTE_REPARSE_POINT) != 0;
    public bool IsReadOnly => Exists && (Attributes & FastFs.FILE_ATTRIBUTE_READONLY) != 0;
    public long LastWriteUtcTicks => FastFs.FileTimeToUtcTicks(LastWriteFileTime);
    public DateTime LastWriteTimeUtc => FastFs.FileTimeToDateTimeUtc(LastWriteFileTime);
}

internal readonly struct BrainDirStats
{
    public readonly long TotalBytes;
    public readonly int TotalFiles;
    public readonly DateTime NewestUtc;
    public readonly bool HasScratch;
    public readonly bool HasWorkFiles;
    public readonly long ScratchBytes;
    public readonly int ScratchFiles;
    public readonly bool HasErrorsOrReparse;

    public BrainDirStats(long totalBytes, int totalFiles, DateTime newestUtc, bool hasScratch, long scratchBytes, int scratchFiles, bool hasWorkFiles, bool hasErrorsOrReparse = false)
    {
        TotalBytes = totalBytes;
        TotalFiles = totalFiles;
        NewestUtc = newestUtc;
        HasScratch = hasScratch;
        HasWorkFiles = hasWorkFiles;
        ScratchBytes = scratchBytes;
        ScratchFiles = scratchFiles;
        HasErrorsOrReparse = hasErrorsOrReparse;
    }
}

internal static partial class FastFs
{
    internal const uint FILE_ATTRIBUTE_READONLY = 0x00000001;
    internal const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    internal const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
    private static readonly long FileTimeEpochTicks = new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    // Empirically tuned for Windows NTFS + Filter Manager: 8-10 threads saturate NVMe metadata reads
    // without triggering NTFS VCB / fltmgr kernel spinlock contention on high-core-count CPUs.
    internal static int OptimalConcurrency => Math.Clamp(Environment.ProcessorCount, 4, 10);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long FileTimeToUtcTicks(long fileTime)
    {
        if (fileTime <= 0) return 0;
        long max = DateTime.MaxValue.Ticks - FileTimeEpochTicks;
        return fileTime > max ? DateTime.MaxValue.Ticks : fileTime + FileTimeEpochTicks;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static DateTime FileTimeToDateTimeUtc(long fileTime)
    {
        long ticks = FileTimeToUtcTicks(fileTime);
        return ticks <= 0 ? DateTime.MinValue : new DateTime(ticks, DateTimeKind.Utc);
    }

    internal static string ToExtendedPath(string path) =>
        OperatingSystem.IsWindows() ? ToExtendedPathWindows(path)
            : OperatingSystem.IsLinux() ? Path.GetFullPath(path) : throw new PlatformNotSupportedException();

    internal static bool TryGetNativePathInfoStrict(string path, out PathInfo info) =>
        OperatingSystem.IsWindows() ? TryGetNativePathInfoStrictWindows(path, out info)
            : OperatingSystem.IsLinux() ? LinuxPathInfo(path, out info) : throw new PlatformNotSupportedException();

    public static (long Bytes, int Files, DateTime NewestUtc)[] FastDirStatsParallel(IReadOnlyList<string> paths)
    {
        int count = paths.Count;
        var results = new (long Bytes, int Files, DateTime NewestUtc)[count];
        if (count == 0) return results;

        if (count == 1)
        {
            results[0] = GetStats(paths[0], allowParallelFanOut: true);
            return results;
        }

        bool allowInnerFanOut = count < 4;
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = OptimalConcurrency }, i =>
        {
            results[i] = GetStats(paths[i], allowParallelFanOut: allowInnerFanOut);
        });
        return results;
    }

    /// <summary>
    /// Fail-closed variant of <see cref="GetPathInfo"/>: returns false ONLY on FILE_NOT_FOUND / PATH_NOT_FOUND,
    /// throwing <see cref="IOException"/> on access denied, sharing violation, or any other failure.
    /// </summary>
    public static bool TryGetPathInfoStrict(string path, out PathInfo info)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            info = default;
            return false;
        }
        return TryGetNativePathInfoStrict(ToExtendedPath(path), out info);
    }

    public static PathInfo GetPathInfo(string path) =>
        OperatingSystem.IsLinux() ? (TryGetPathInfoStrict(path, out var info) ? info : default)
            : GetPathInfoWindows(path);

    public static bool PathExists(string path) =>
        OperatingSystem.IsLinux() ? TryGetPathInfoStrict(path, out _)
            : PathExistsWindows(path);

    public static bool IsReparsePoint(string path) =>
        OperatingSystem.IsLinux() ? TryGetPathInfoStrict(path, out var info) && info.IsReparsePoint
            : IsReparsePointWindows(path);

    internal static bool HasEntryOrExtensionMatch(string dir, string id) =>
        OperatingSystem.IsLinux() ? LinuxHasEntry(dir, id)
            : HasEntryOrExtensionMatchWindows(dir, id);

    public static List<FastEntry> ListDirectory(
        string dirPath,
        bool includeFiles = true,
        bool includeDirs = true,
        bool skipReparsePoints = false,
        bool requireComplete = false,
        string? conversationStem = null,
        bool includeFullPath = true) =>
        OperatingSystem.IsLinux() ? LinuxList(dirPath, includeFiles, includeDirs, skipReparsePoints, requireComplete, conversationStem, includeFullPath)
            : ListDirectoryWindows(dirPath, includeFiles, includeDirs, skipReparsePoints, requireComplete, conversationStem, includeFullPath);

    public static (long Bytes, int Files, DateTime NewestUtc) GetStats(string path, bool allowParallelFanOut = true) =>
        OperatingSystem.IsLinux() ? LinuxStats(path)
            : GetStatsWindows(path, allowParallelFanOut);

    public static (long Bytes, int Files, DateTime NewestUtc) GetStatsFromEntry(in FastEntry entry, bool allowParallelFanOut = false) =>
        OperatingSystem.IsLinux() ? LinuxStats(entry.FullPath)
            : GetStatsFromEntryWindows(entry, allowParallelFanOut);

    public static BrainDirStats GetBrainDirStatsFromEntry(in FastEntry entry, bool allowParallelFanOut = false) =>
        OperatingSystem.IsLinux() ? LinuxBrainStats(entry.FullPath)
            : GetBrainDirStatsFromEntryWindows(entry, allowParallelFanOut);

    public static BrainDirStats GetBrainDirStats(string brainDir, bool allowParallelFanOut = false) =>
        OperatingSystem.IsLinux() ? LinuxBrainStats(brainDir)
            : GetBrainDirStatsWindows(brainDir, allowParallelFanOut);

    internal static bool VerifiedEmpty(string path) =>
        OperatingSystem.IsLinux() ? LinuxEmpty(path)
            : VerifiedEmptyWindows(path);

    public static bool ContainsReparsePoint(string dir) =>
        OperatingSystem.IsLinux() ? LinuxUnsafeTree(dir, int.MaxValue)
            : ContainsReparsePointWindows(dir);

    public static bool ContainsUnsafeTree(string path, int maxChildPathLen = int.MaxValue) =>
        OperatingSystem.IsLinux() ? LinuxUnsafeTree(path, maxChildPathLen)
            : ContainsUnsafeTreeWindows(path, maxChildPathLen);

    internal static string? ComputeFileSha256(string path) =>
        OperatingSystem.IsLinux() ? LinuxHash(path)
            : ComputeFileSha256Windows(path);

    internal static bool CaptureDirManifest(
        string path,
        bool includeFileContentHash,
        out string? manifestHash,
        out long totalBytes,
        out int totalFiles,
        out DateTime newestUtc,
        out bool hasUnsafe,
        long maxContentHashBytes = long.MaxValue,
        bool checkHardLinks = true) =>
        OperatingSystem.IsLinux() ? LinuxManifest(path, includeFileContentHash, out manifestHash, out totalBytes, out totalFiles, out newestUtc, out hasUnsafe, maxContentHashBytes)
            : CaptureDirManifestWindows(path, includeFileContentHash, out manifestHash, out totalBytes, out totalFiles, out newestUtc, out hasUnsafe, maxContentHashBytes, checkHardLinks);

    internal static (bool Ok, string Message) DeleteFileHandleBound(string path,
        string? expectedDigest = null, long size = 0, long lastWriteFileTime = 0) =>
        OperatingSystem.IsLinux() ? LinuxUnlink(path, expectedDigest, size, lastWriteFileTime, null)
            : DeleteFileHandleBoundWindows(path, expectedDigest, size, lastWriteFileTime);

    internal static bool TryCaptureResidualWitness(string path, out ResidualFileWitness witness) =>
        OperatingSystem.IsLinux() ? LinuxWitness(path, out witness)
            : TryCaptureResidualWitnessWindows(path, out witness);

    internal static (bool Ok, string Message) DeleteResidualFile(string path, ResidualFileWitness approved) =>
        OperatingSystem.IsLinux() ? LinuxUnlink(path, null, approved.Size, approved.LastWriteFileTime, approved)
            : DeleteResidualFileWindows(path, approved);

    public static bool DeleteFileSafe(string path) =>
        OperatingSystem.IsLinux() ? LinuxDelete(path, false)
            : DeleteFileSafeWindows(path);

    public static bool DeleteDirectorySafe(string rootDir) =>
        OperatingSystem.IsLinux() ? LinuxDelete(rootDir, true)
            : DeleteDirectorySafeWindows(rootDir);

    private static bool HashManifest(List<(string RelPath, bool IsDir, string ExtPath, long Size, long MtimeFt)> entries,
        bool includeFileContentHash, long totalBytes, long maxContentHashBytes, long newestFt,
        out string? manifestHash, out DateTime newestUtc, out bool hasUnsafe)
    {
        manifestHash = null;
        newestUtc = DateTime.MinValue;
        hasUnsafe = false;
        entries.Sort(static (a, b) =>
        {
            int c = PlatformPaths.PathComparer.Compare(a.RelPath, b.RelPath);
            return c != 0 ? c : a.IsDir.CompareTo(b.IsDir);
        });

        bool hashContents = includeFileContentHash && totalBytes <= maxContentHashBytes;
        using var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[]? ioBuf = hashContents ? ArrayPool<byte>.Shared.Rent(65536) : null;
        Span<byte> fileSha = stackalloc byte[32];
        try
        {
            foreach (var e in entries)
            {
                string line;
                if (e.IsDir)
                {
                    line = $"D|{PlatformPaths.FoldCase(e.RelPath)}\n";
                }
                else if (hashContents)
                {
                    try
                    {
                        using var fs = new FileStream(e.ExtPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
                        using var fHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        int n;
                        while ((n = fs.Read(ioBuf!, 0, ioBuf!.Length)) > 0)
                            fHash.AppendData(ioBuf.AsSpan(0, n));
                        fHash.GetHashAndReset(fileSha);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        hasUnsafe = true;
                        return false;
                    }
                    line = $"F|{PlatformPaths.FoldCase(e.RelPath)}|{e.Size}|{e.MtimeFt}|{Convert.ToHexString(fileSha)}\n";
                }
                else
                {
                    line = $"F|{PlatformPaths.FoldCase(e.RelPath)}|{e.Size}|{e.MtimeFt}\n";
                }
                inc.AppendData(Encoding.UTF8.GetBytes(line));
            }
            Span<byte> digest = stackalloc byte[32];
            inc.GetHashAndReset(digest);
            manifestHash = Convert.ToHexString(digest);
            newestUtc = FileTimeToDateTimeUtc(newestFt);
            return true;
        }
        finally
        {
            if (ioBuf != null) ArrayPool<byte>.Shared.Return(ioBuf);
        }
    }
}
