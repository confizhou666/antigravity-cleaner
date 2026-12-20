using System.Buffers;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AntigravityCleaner.Perf;

/// <summary>
/// Zero-allocation native Win32 FindFirstFileExW (FindExInfoBasic + FIND_FIRST_EX_LARGE_FETCH)
/// parallel directory walker, single-pass enumerator, and reparse-safe deleter.
/// </summary>
internal static partial class FastFs
{
    internal const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    internal const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;

    private const int FindExInfoStandard = 0;
    private const int FindExInfoBasic = 1;
    private const int FindExSearchNameMatch = 0;
    private const uint FIND_FIRST_EX_LARGE_FETCH = 0x00000002;
    private const int GetFileExInfoStandard = 0;

    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_PATH_NOT_FOUND = 3;
    private const int ERROR_NO_MORE_FILES = 18;
    private const int ERROR_INVALID_PARAMETER = 87;

    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);
    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly long ToInt64() => ((long)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32_FILE_ATTRIBUTE_DATA
    {
        public uint dwFileAttributes;
        public FILETIME ftCreationTime;
        public FILETIME ftLastAccessTime;
        public FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct WIN32_FIND_DATAW
    {
        public uint dwFileAttributes;
        public FILETIME ftCreationTime;
        public FILETIME ftLastAccessTime;
        public FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        public fixed char cFileName[260];
        public fixed char cAlternateFileName[14];
    }

    [DllImport("kernel32.dll", EntryPoint = "FindFirstFileExW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern unsafe IntPtr FindFirstFileExW(
        string lpFileName,
        int fInfoLevelId,
        WIN32_FIND_DATAW* lpFindFileData,
        int fSearchOp,
        IntPtr lpSearchFilter,
        uint dwAdditionalFlags);

    [DllImport("kernel32.dll", EntryPoint = "FindNextFileW", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool FindNextFileW(
        IntPtr hFindFile,
        WIN32_FIND_DATAW* lpFindFileData);

    [DllImport("kernel32.dll", EntryPoint = "FindClose", SetLastError = false, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr hFindFile);

    [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesExW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileAttributesExW(
        string lpFileName,
        int fInfoLevelId,
        out WIN32_FILE_ATTRIBUTE_DATA lpFileInformation);

    [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFileAttributesW(string lpFileName);

    [DllImport("kernel32.dll", EntryPoint = "SetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = false, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileAttributesW(string lpFileName, uint dwFileAttributes);

    [DllImport("kernel32.dll", EntryPoint = "DeleteFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteFileW(string lpFileName);

    [DllImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveDirectoryW(string lpPathName);

    private const uint GENERIC_READ_ACCESS = 0x80000000;
    private const uint FILE_READ_ATTRIBUTES = 0x0080;
    private const uint FILE_WRITE_ATTRIBUTES = 0x0100;
    private const uint DELETE_ACCESS = 0x00010000;
    private const uint SYNCHRONIZE_ACCESS = 0x00100000;
    private const uint FILE_SHARE_READ_ONLY = 0x00000001;
    private const uint FILE_SHARE_ALL = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;
    private const int FileBasicInfoClass = 0;
    private const int FileDispositionInfoClass = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_BASIC_INFO
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_DISPOSITION_INFO
    {
        public byte DeleteFile;
    }

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        IntPtr hFile,
        int fileInformationClass,
        ref FILE_DISPOSITION_INFO lpFileInformation,
        uint dwBufferSize);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandleBasic(
        IntPtr hFile,
        int fileInformationClass,
        ref FILE_BASIC_INFO lpFileInformation,
        uint dwBufferSize);

    [DllImport("kernel32.dll", EntryPoint = "ReadFile", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool ReadFile(
        IntPtr hFile,
        byte* lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(IntPtr hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = false, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static string ToExtendedPathWindows(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return TrimTrailingSepPreservingRoot(path);

        string full;
        try { full = Path.GetFullPath(path); }
        catch { full = path; }

        full = TrimTrailingSepPreservingRoot(full);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + full[2..];

        return @"\\?\" + full;
    }

    private static string TrimTrailingSepPreservingRoot(string p)
    {
        if (p.Length <= 3) return p;
        string trimmed = p.TrimEnd('\\', '/');
        if (trimmed.Length == 2 && trimmed[1] == ':')
            return trimmed + "\\";
        if (trimmed.Length == 6 && trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) && trimmed[5] == ':')
            return trimmed + "\\";
        return trimmed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string AppendChild(string parent, ReadOnlySpan<char> childName)
    {
        if (parent.Length > 0 && parent[^1] == '\\')
            return string.Concat(parent, childName);
        return string.Concat(parent, "\\", childName);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string MakeSearchPattern(string extDir)
    {
        if (extDir.Length > 0 && extDir[^1] == '\\')
            return extDir + "*";
        return extDir + @"\*";
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool IsDotOrDotDot(char* name)
    {
        if (name[0] != '.') return false;
        return name[1] == '\0' || (name[1] == '.' && name[2] == '\0');
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe int GetNameLength(char* name)
    {
        int len = 0;
        while (len < 260 && name[len] != '\0')
            len++;
        return len;
    }

    private static unsafe IntPtr OpenFindHandle(string pattern, WIN32_FIND_DATAW* data, out int lastError)
    {
        IntPtr h = FindFirstFileExW(pattern, FindExInfoBasic, data, FindExSearchNameMatch, IntPtr.Zero, FIND_FIRST_EX_LARGE_FETCH);
        if (h != INVALID_HANDLE_VALUE)
        {
            lastError = 0;
            return h;
        }
        lastError = Marshal.GetLastWin32Error();
        if (lastError == ERROR_INVALID_PARAMETER)
        {
            h = FindFirstFileExW(pattern, FindExInfoStandard, data, FindExSearchNameMatch, IntPtr.Zero, 0);
            lastError = h != INVALID_HANDLE_VALUE ? 0 : Marshal.GetLastWin32Error();
        }
        return h;
    }

    private static PathInfo GetPathInfoWindows(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return default;
        string ext = ToExtendedPath(path);
        if (!GetFileAttributesExW(ext, GetFileExInfoStandard, out var fad))
            return default;
        long size = ((long)fad.nFileSizeHigh << 32) | fad.nFileSizeLow;
        return new PathInfo(true, fad.dwFileAttributes, size, fad.ftLastWriteTime.ToInt64());
    }

    // A caller that has already normalized a short Win32 path need not build an
    // extended-path string for every ancestor of every absent sidecar.
    private static bool TryGetNativePathInfoStrictWindows(string path, out PathInfo info)
    {
        if (GetFileAttributesExW(path, GetFileExInfoStandard, out var fad))
        {
            long size = ((long)fad.nFileSizeHigh << 32) | fad.nFileSizeLow;
            info = new PathInfo(true, fad.dwFileAttributes, size, fad.ftLastWriteTime.ToInt64());
            return true;
        }
        int err = Marshal.GetLastWin32Error();
        if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND)
        {
            info = default;
            return false;
        }
        throw new IOException($"无法核验路径属性 (Win32={err}): {path}");
    }

    /// <summary>
    /// Fail-closed check for exact <c>dir\id</c> or any <c>dir\id.*</c> entry.
    /// Returns true if any matching entry exists or cannot be safely verified.
    /// </summary>
    private static unsafe bool HasEntryOrExtensionMatchWindows(string dir, string id)
    {
        try
        {
            if (!TryGetPathInfoStrict(dir, out var dirInfo))
                return false;
            if (!dirInfo.IsDirectory || dirInfo.IsReparsePoint)
                return true;
            if (TryGetPathInfoStrict(Path.Combine(dir, id), out _))
                return true;
            string pattern = ToExtendedPath(Path.Combine(dir, id + ".*"));
            WIN32_FIND_DATAW data;
            IntPtr hFind = OpenFindHandle(pattern, &data, out int err);
            if (hFind != INVALID_HANDLE_VALUE)
            {
                FindClose(hFind);
                return true;
            }
            return err != ERROR_FILE_NOT_FOUND && err != ERROR_PATH_NOT_FOUND && err != ERROR_NO_MORE_FILES;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return true;
        }
    }

    private static bool PathExistsWindows(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return GetFileAttributesW(ToExtendedPath(path)) != INVALID_FILE_ATTRIBUTES;
    }

    private static bool IsReparsePointWindows(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        uint attrs = GetFileAttributesW(ToExtendedPath(path));
        return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
    }

    /// <summary>
    /// Single-pass FindFirstFileExW directory listing returning full paths, sizes, attributes, and mtimes.
    /// </summary>
    private static unsafe List<FastEntry> ListDirectoryWindows(
        string dirPath,
        bool includeFiles = true,
        bool includeDirs = true,
        bool skipReparsePoints = false,
        bool requireComplete = false,
        string? conversationStem = null,
        bool includeFullPath = true)
    {
        var list = new List<FastEntry>();
        if (string.IsNullOrWhiteSpace(dirPath)) return list;

        string cleanDir = dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (cleanDir.Length == 2 && cleanDir[1] == ':')
            cleanDir += Path.DirectorySeparatorChar;

        string extDir = ToExtendedPath(cleanDir);
        if (conversationStem != null && !ParseCache.IsUuid(conversationStem.AsSpan()))
            throw new ArgumentException("Invalid conversation ID.", nameof(conversationStem));
        string pattern = conversationStem == null
            ? MakeSearchPattern(extDir) : AppendChild(extDir, conversationStem.AsSpan()) + "*";

        WIN32_FIND_DATAW data;
        IntPtr hFind = OpenFindHandle(pattern, &data, out int error);
        if (hFind == INVALID_HANDLE_VALUE)
        {
            if (requireComplete && error is not (ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND or ERROR_NO_MORE_FILES))
                throw new IOException($"无法列出目录，错误码 {error}");
            return list;
        }

        try
        {
            do
            {
                if (IsDotOrDotDot(data.cFileName))
                    continue;

                uint attrs = data.dwFileAttributes;
                if (skipReparsePoints && (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                    continue;

                bool isDir = (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
                if (isDir ? !includeDirs : !includeFiles)
                    continue;

                int nameLen = GetNameLength(data.cFileName);
                string name = new string(data.cFileName, 0, nameLen);
                string full = includeFullPath ? AppendChild(cleanDir, name.AsSpan()) : string.Empty;
                long size = isDir ? 0 : (((long)data.nFileSizeHigh << 32) | data.nFileSizeLow);
                list.Add(new FastEntry(full, name, attrs, size, data.ftLastWriteTime.ToInt64()));
            }
            while (FindNextFileW(hFind, &data));
            if (requireComplete && Marshal.GetLastWin32Error() != ERROR_NO_MORE_FILES)
                throw new IOException("目录读取中断");
        }
        finally
        {
            FindClose(hFind);
        }

        return list;
    }

    /// <summary>
    /// Zero-per-file-allocation Win32 directory stats with optional multi-core parallel fan-out for wide/deep trees.
    /// Never follows reparse points/junctions.
    /// </summary>
    private static (long Bytes, int Files, DateTime NewestUtc) GetStatsWindows(string path, bool allowParallelFanOut = true)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (0, 0, DateTime.MinValue);

        string extRoot = ToExtendedPath(path);
        if (!GetFileAttributesExW(extRoot, GetFileExInfoStandard, out var fad))
            return (0, 0, DateTime.MinValue);

        if ((fad.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            return (0, 0, DateTime.MinValue);

        if ((fad.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
        {
            long fSize = ((long)fad.nFileSizeHigh << 32) | fad.nFileSizeLow;
            return (fSize, 1, FileTimeToDateTimeUtc(fad.ftLastWriteTime.ToInt64()));
        }

        long newestFt = fad.ftLastWriteTime.ToInt64();
        var (bytes, files, walkNewest, _) = allowParallelFanOut
            ? WalkRootWithOptionalFanOut(extRoot, newestFt)
            : WalkSubtreeSequential(extRoot, newestFt);

        return (bytes, files, FileTimeToDateTimeUtc(walkNewest));
    }

    /// <summary>
    /// Computes stats directly from a pre-enumerated FastEntry without a redundant GetFileAttributesExW syscall.
    /// </summary>
    private static (long Bytes, int Files, DateTime NewestUtc) GetStatsFromEntryWindows(in FastEntry entry, bool allowParallelFanOut = false)
    {
        if (entry.IsReparsePoint)
            return (0, 0, DateTime.MinValue);

        if (!entry.IsDirectory)
            return (entry.Size, 1, entry.LastWriteTimeUtc);

        string extRoot = ToExtendedPath(entry.FullPath);
        var (bytes, files, walkNewest, _) = allowParallelFanOut
            ? WalkRootWithOptionalFanOut(extRoot, entry.LastWriteFileTime)
            : WalkSubtreeSequential(extRoot, entry.LastWriteFileTime);

        return (bytes, files, FileTimeToDateTimeUtc(walkNewest));
    }

    /// <summary>
    /// Walks a brain/&lt;cid&gt; directory ONCE to compute BOTH total stats AND direct child scratch/ stats.
    /// Uses pre-enumerated FastEntry metadata to avoid a redundant GetFileAttributesExW syscall.
    /// </summary>
    private static BrainDirStats GetBrainDirStatsFromEntryWindows(in FastEntry entry, bool allowParallelFanOut = false)
    {
        if (!entry.IsDirectory)
            return entry.IsReparsePoint ? new BrainDirStats(0, 0, DateTime.MinValue, false, 0, 0, true, hasErrorsOrReparse: true) : default;
        if (entry.IsReparsePoint)
            return new BrainDirStats(0, 0, DateTime.MinValue, false, 0, 0, true, hasErrorsOrReparse: true);

        return GetBrainDirStatsCore(ToExtendedPath(entry.FullPath), entry.LastWriteFileTime, allowParallelFanOut);
    }

    private static BrainDirStats GetBrainDirStatsWindows(string brainDir, bool allowParallelFanOut = false)
    {
        if (string.IsNullOrWhiteSpace(brainDir))
            return default;

        string extRoot = ToExtendedPath(brainDir);
        if (!GetFileAttributesExW(extRoot, GetFileExInfoStandard, out var fad))
            return default;

        if ((fad.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            return new BrainDirStats(0, 0, DateTime.MinValue, false, 0, 0, true, hasErrorsOrReparse: true);

        if ((fad.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
            return default;

        return GetBrainDirStatsCore(extRoot, fad.ftLastWriteTime.ToInt64(), allowParallelFanOut);
    }

    private static unsafe bool VerifiedEmptyWindows(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string extPath = ToExtendedPath(path);
        uint attrs = GetFileAttributesW(extPath);
        if (attrs == INVALID_FILE_ATTRIBUTES
            || (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0
            || (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            return false;

        return VerifiedEmptyExtDir(extPath);
    }

    private static unsafe bool VerifiedEmptyExtDir(string extPath)
    {
        WIN32_FIND_DATAW data;
        IntPtr hFind = OpenFindHandle(MakeSearchPattern(extPath), &data, out int err);
        if (hFind == INVALID_HANDLE_VALUE)
            return err == ERROR_NO_MORE_FILES;
        try
        {
            do
            {
                if (!IsDotOrDotDot(data.cFileName))
                    return false;
            }
            while (FindNextFileW(hFind, &data));
            return Marshal.GetLastWin32Error() == ERROR_NO_MORE_FILES;
        }
        finally
        {
            FindClose(hFind);
        }
    }

    private static unsafe BrainDirStats GetBrainDirStatsCore(string extRoot, long initialNewestFt, bool allowParallelFanOut)
    {
        long totalBytes = 0;
        int totalFiles = 0;
        long newestFt = initialNewestFt;
        bool hasScratch = false;
        bool hasWorkFiles = false;
        long scratchBytes = 0;
        int scratchFiles = 0;
        string? scratchExtPath = null;
        long scratchInitialFt = 0;

        bool hasErrorsOrReparse = false;

        var subdirs = new List<string>();
        WIN32_FIND_DATAW data;
        IntPtr hFind = OpenFindHandle(MakeSearchPattern(extRoot), &data, out int err);
        if (hFind != INVALID_HANDLE_VALUE)
        {
            try
            {
                do
                {
                    if (IsDotOrDotDot(data.cFileName)) continue;
                    uint attrs = data.dwFileAttributes;
                    if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                    {
                        hasWorkFiles = true;
                        hasErrorsOrReparse = true;
                        continue;
                    }

                    long ft = data.ftLastWriteTime.ToInt64();
                    if (ft > newestFt) newestFt = ft;

                    if ((attrs & FILE_ATTRIBUTE_DIRECTORY) != 0)
                    {
                        int nameLen = GetNameLength(data.cFileName);
                        var nameSpan = new ReadOnlySpan<char>(data.cFileName, nameLen);
                        string childExt = AppendChild(extRoot, nameSpan);
                        if (nameSpan.Equals("scratch", PlatformPaths.PathComparison))
                        {
                            hasScratch = true;
                            scratchExtPath = childExt;
                            scratchInitialFt = ft;
                        }
                        else
                        {
                            if (!nameSpan.Equals(".system_generated", PlatformPaths.PathComparison)
                                && !(nameSpan.Equals(".user_uploaded", PlatformPaths.PathComparison)
                                    && VerifiedEmptyExtDir(childExt))) hasWorkFiles = true;
                            subdirs.Add(childExt);
                        }
                    }
                    else
                    {
                        hasWorkFiles = true;
                        totalBytes += ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
                        totalFiles++;
                    }
                }
                while (FindNextFileW(hFind, &data));
                if (Marshal.GetLastWin32Error() != ERROR_NO_MORE_FILES)
                {
                    hasWorkFiles = true;
                    hasErrorsOrReparse = true;
                }
            }
            finally
            {
                FindClose(hFind);
            }
        }
        else if (err != ERROR_FILE_NOT_FOUND && err != ERROR_NO_MORE_FILES)
        {
            hasWorkFiles = true;
            hasErrorsOrReparse = true;
        }

        if (hasScratch && scratchExtPath != null)
        {
            var (sb, sf, sft, sUnsafe) = allowParallelFanOut
                ? WalkRootWithOptionalFanOut(scratchExtPath, scratchInitialFt)
                : WalkSubtreeSequential(scratchExtPath, scratchInitialFt);
            if (sUnsafe || (sf == 0 && !VerifiedEmptyExtDir(scratchExtPath)))
            {
                hasWorkFiles = true;
                if (sUnsafe) hasErrorsOrReparse = true;
            }
            scratchBytes = sb;
            scratchFiles = sf;
            totalBytes += sb;
            totalFiles += sf;
            if (sft > newestFt) newestFt = sft;
        }

        if (subdirs.Count > 0)
        {
            if (allowParallelFanOut && subdirs.Count >= 4)
            {
                var (b, f, ft, u) = WalkSubdirsParallel(subdirs);
                totalBytes += b;
                totalFiles += f;
                if (ft > newestFt) newestFt = ft;
                if (u)
                {
                    hasWorkFiles = true;
                    hasErrorsOrReparse = true;
                }
            }
            else
            {
                foreach (var sub in subdirs)
                {
                    var (b, f, ft, u) = WalkSubtreeSequential(sub, 0);
                    totalBytes += b;
                    totalFiles += f;
                    if (ft > newestFt) newestFt = ft;
                    if (u)
                    {
                        hasWorkFiles = true;
                        hasErrorsOrReparse = true;
                    }
                }
            }
        }

        return new BrainDirStats(totalBytes, totalFiles, FileTimeToDateTimeUtc(newestFt), hasScratch, scratchBytes, scratchFiles, hasWorkFiles, hasErrorsOrReparse);
    }

    private static (long Bytes, int Files, long NewestFt, bool HasUnsafe) WalkRootWithOptionalFanOut(string extRoot, long initialNewestFt)
    {
        var (b1, f1, ft1, subdirs1, u1) = ScanSingleDirectory(extRoot, initialNewestFt);
        if (subdirs1.Count == 0)
            return (b1, f1, ft1, u1);

        if (subdirs1.Count >= 4)
        {
            var (bp, fp, ftp, up) = WalkSubdirsParallel(subdirs1);
            return (b1 + bp, f1 + fp, Math.Max(ft1, ftp), u1 || up);
        }

        // Expand one more level (handles e.g. Cache/Cache_Data/<many> or brain/<id>/.system_generated/<many>)
        long totalBytes = b1;
        int totalFiles = f1;
        long newestFt = ft1;
        bool hasUnsafe = u1;
        var subdirs2 = new List<string>();

        foreach (var d1 in subdirs1)
        {
            var (b2, f2, ft2, kids, u2) = ScanSingleDirectory(d1, 0);
            totalBytes += b2;
            totalFiles += f2;
            if (ft2 > newestFt) newestFt = ft2;
            hasUnsafe |= u2;
            if (kids.Count > 0) subdirs2.AddRange(kids);
        }

        if (subdirs2.Count >= 4)
        {
            var (bp, fp, ftp, up) = WalkSubdirsParallel(subdirs2);
            return (totalBytes + bp, totalFiles + fp, Math.Max(newestFt, ftp), hasUnsafe || up);
        }

        foreach (var d2 in subdirs2)
        {
            var (bs, fs, fts, us) = WalkSubtreeSequential(d2, 0);
            totalBytes += bs;
            totalFiles += fs;
            if (fts > newestFt) newestFt = fts;
            hasUnsafe |= us;
        }

        return (totalBytes, totalFiles, newestFt, hasUnsafe);
    }

    private static (long Bytes, int Files, long NewestFt, bool HasUnsafe) WalkSubdirsParallel(List<string> subdirs)
    {
        long totalBytes = 0;
        int totalFiles = 0;
        long maxFt = 0;
        bool hasUnsafe = false;
        object mergeLock = new();

        Parallel.ForEach(
            subdirs,
            new ParallelOptions { MaxDegreeOfParallelism = OptimalConcurrency },
            () => (Bytes: 0L, Files: 0, NewestFt: 0L, HasUnsafe: false),
            (dir, _, local) =>
            {
                var (b, f, ft, u) = WalkSubtreeSequential(dir, local.NewestFt);
                return (local.Bytes + b, local.Files + f, ft, local.HasUnsafe || u);
            },
            local =>
            {
                lock (mergeLock)
                {
                    totalBytes += local.Bytes;
                    totalFiles += local.Files;
                    if (local.NewestFt > maxFt) maxFt = local.NewestFt;
                    hasUnsafe |= local.HasUnsafe;
                }
            });

        return (totalBytes, totalFiles, maxFt, hasUnsafe);
    }

    private static unsafe (long Bytes, int Files, long NewestFt, List<string> Subdirs, bool HasUnsafe) ScanSingleDirectory(string extDir, long initialNewestFt)
    {
        long bytes = 0;
        int files = 0;
        long newestFt = initialNewestFt;
        bool hasUnsafe = false;
        var subdirs = new List<string>();

        WIN32_FIND_DATAW data;
        IntPtr hFind = OpenFindHandle(MakeSearchPattern(extDir), &data, out int err);
        if (hFind == INVALID_HANDLE_VALUE)
            return (0, 0, newestFt, subdirs, err != ERROR_FILE_NOT_FOUND && err != ERROR_NO_MORE_FILES);

        try
        {
            do
            {
                if (IsDotOrDotDot(data.cFileName)) continue;
                uint attrs = data.dwFileAttributes;
                if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                {
                    hasUnsafe = true;
                    continue;
                }

                long ft = data.ftLastWriteTime.ToInt64();
                if (ft > newestFt) newestFt = ft;

                if ((attrs & FILE_ATTRIBUTE_DIRECTORY) != 0)
                {
                    int nameLen = GetNameLength(data.cFileName);
                    subdirs.Add(AppendChild(extDir, new ReadOnlySpan<char>(data.cFileName, nameLen)));
                }
                else
                {
                    bytes += ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
                    files++;
                }
            }
            while (FindNextFileW(hFind, &data));
            if (Marshal.GetLastWin32Error() != ERROR_NO_MORE_FILES) hasUnsafe = true;
        }
        finally
        {
            FindClose(hFind);
        }

        return (bytes, files, newestFt, subdirs, hasUnsafe);
    }

    private static unsafe (long Bytes, int Files, long NewestFt, bool HasUnsafe) WalkSubtreeSequential(string extRoot, long initialNewestFt)
    {
        long totalBytes = 0;
        int totalFiles = 0;
        long newestFt = initialNewestFt;
        bool hasUnsafe = false;

        var stack = new Stack<string>(16);
        stack.Push(extRoot);
        WIN32_FIND_DATAW data;

        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            IntPtr hFind = OpenFindHandle(MakeSearchPattern(cur), &data, out int err);
            if (hFind == INVALID_HANDLE_VALUE)
            {
                if (err != ERROR_FILE_NOT_FOUND && err != ERROR_NO_MORE_FILES) hasUnsafe = true;
                continue;
            }

            try
            {
                do
                {
                    if (IsDotOrDotDot(data.cFileName)) continue;
                    uint attrs = data.dwFileAttributes;
                    if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                    {
                        hasUnsafe = true;
                        continue;
                    }

                    long ft = data.ftLastWriteTime.ToInt64();
                    if (ft > newestFt) newestFt = ft;

                    if ((attrs & FILE_ATTRIBUTE_DIRECTORY) != 0)
                    {
                        int nameLen = GetNameLength(data.cFileName);
                        stack.Push(AppendChild(cur, new ReadOnlySpan<char>(data.cFileName, nameLen)));
                    }
                    else
                    {
                        totalBytes += ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
                        totalFiles++;
                    }
                }
                while (FindNextFileW(hFind, &data));
                if (Marshal.GetLastWin32Error() != ERROR_NO_MORE_FILES) hasUnsafe = true;
            }
            finally
            {
                FindClose(hFind);
            }
        }

        return (totalBytes, totalFiles, newestFt, hasUnsafe);
    }

    /// <summary>
    /// Fast Win32 FindFirstFileExW check for any reparse point (symlink / NTFS junction) inside a directory tree.
    /// Never recurses into reparse points; conservatively returns true on unexpected access/enumeration errors.
    /// </summary>
    private static unsafe bool ContainsReparsePointWindows(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        string extRoot = ToExtendedPath(dir);
        uint rootAttrs = GetFileAttributesW(extRoot);
        if (rootAttrs == INVALID_FILE_ATTRIBUTES) return true;
        if ((rootAttrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0) return true;
        if ((rootAttrs & FILE_ATTRIBUTE_DIRECTORY) == 0) return false;

        var stack = new Stack<string>(16);
        stack.Push(extRoot);
        WIN32_FIND_DATAW data;

        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            IntPtr hFind = OpenFindHandle(MakeSearchPattern(cur), &data, out int err);
            if (hFind == INVALID_HANDLE_VALUE)
            {
                if (err == ERROR_FILE_NOT_FOUND || err == ERROR_NO_MORE_FILES)
                    continue;
                return true;
            }

            try
            {
                do
                {
                    if (IsDotOrDotDot(data.cFileName)) continue;
                    uint attrs = data.dwFileAttributes;
                    if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                        return true;

                    if ((attrs & FILE_ATTRIBUTE_DIRECTORY) != 0)
                    {
                        int nameLen = GetNameLength(data.cFileName);
                        stack.Push(AppendChild(cur, new ReadOnlySpan<char>(data.cFileName, nameLen)));
                    }
                }
                while (FindNextFileW(hFind, &data));
                if (Marshal.GetLastWin32Error() != ERROR_NO_MORE_FILES) return true;
            }
            finally
            {
                FindClose(hFind);
            }
        }

        return false;
    }

    private static uint GetHardLinkCount(string extFilePath)
    {
        IntPtr h = CreateFileW(extFilePath, FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        if (h == INVALID_HANDLE_VALUE) return uint.MaxValue;
        try
        {
            return GetFileInformationByHandle(h, out var info) ? info.NumberOfLinks : uint.MaxValue;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>
    /// Checks for reparse points, inspection errors, hardlinked files (nNumberOfLinks > 1),
    /// or nested child paths meeting/exceeding <paramref name="maxChildPathLen"/>.
    /// </summary>
    private static unsafe bool ContainsUnsafeTreeWindows(string path, int maxChildPathLen = int.MaxValue)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string clean = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (clean.Length >= maxChildPathLen) return true;
        string extRoot = ToExtendedPath(clean);
        uint rootAttrs = GetFileAttributesW(extRoot);
        if (rootAttrs == INVALID_FILE_ATTRIBUTES)
        {
            int err = Marshal.GetLastWin32Error();
            return err != ERROR_FILE_NOT_FOUND && err != ERROR_PATH_NOT_FOUND;
        }
        if ((rootAttrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0) return true;
        if ((rootAttrs & FILE_ATTRIBUTE_DIRECTORY) == 0)
            return GetHardLinkCount(extRoot) > 1;

        var stack = new Stack<(string ExtDir, int OrigLen)>(16);
        stack.Push((extRoot, clean.Length));
        WIN32_FIND_DATAW data;

        while (stack.Count > 0)
        {
            var (curExt, curLen) = stack.Pop();
            IntPtr hFind = OpenFindHandle(MakeSearchPattern(curExt), &data, out int err);
            if (hFind == INVALID_HANDLE_VALUE)
            {
                if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND || err == ERROR_NO_MORE_FILES)
                    continue;
                return true;
            }

            try
            {
                do
                {
                    if (IsDotOrDotDot(data.cFileName)) continue;
                    uint attrs = data.dwFileAttributes;
                    if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                        return true;

                    int nameLen = GetNameLength(data.cFileName);
                    int childOrigLen = curLen + 1 + nameLen;
                    if (childOrigLen >= maxChildPathLen)
                        return true;

                    string childExt = AppendChild(curExt, new ReadOnlySpan<char>(data.cFileName, nameLen));
                    if ((attrs & FILE_ATTRIBUTE_DIRECTORY) != 0)
                    {
                        stack.Push((childExt, childOrigLen));
                    }
                    else if (GetHardLinkCount(childExt) > 1)
                    {
                        return true;
                    }
                }
                while (FindNextFileW(hFind, &data));
                if (Marshal.GetLastWin32Error() != ERROR_NO_MORE_FILES) return true;
            }
            finally
            {
                FindClose(hFind);
            }
        }

        return false;
    }

    /// <summary>
    /// Computes a deterministic SHA-256 content hash for a single non-reparse, single-link file
    /// directly from a Win32 handle opened with FILE_FLAG_OPEN_REPARSE_POINT (fails closed on links/dirs/errors).
    /// </summary>
    private static unsafe string? ComputeFileSha256Windows(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string ext = ToExtendedPath(path);
        IntPtr h = CreateFileW(
            ext,
            GENERIC_READ_ACCESS | FILE_READ_ATTRIBUTES,
            FILE_SHARE_ALL,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_SEQUENTIAL_SCAN,
            IntPtr.Zero);
        if (h == INVALID_HANDLE_VALUE) return null;
        try
        {
            if (!GetFileInformationByHandle(h, out var info)) return null;
            if ((info.FileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) != 0) return null;
            if (info.NumberOfLinks > 1) return null;
            Span<byte> hash = stackalloc byte[32];
            if (!TryHashHandle(h, hash, out _)) return null;
            return Convert.ToHexString(hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>
    /// Deterministically captures a directory tree manifest (all subdirectories including empty ones,
    /// all file relative paths, sizes, timestamps, and optional SHA-256 content hashes).
    /// Fails closed (hasUnsafe = true) on any reparse point, hardlinked file, or enumeration error.
    /// </summary>
    private static unsafe bool CaptureDirManifestWindows(
        string path,
        bool includeFileContentHash,
        out string? manifestHash,
        out long totalBytes,
        out int totalFiles,
        out DateTime newestUtc,
        out bool hasUnsafe,
        long maxContentHashBytes = long.MaxValue,
        bool checkHardLinks = true)
    {
        manifestHash = null;
        totalBytes = 0;
        totalFiles = 0;
        newestUtc = DateTime.MinValue;
        hasUnsafe = false;

        if (string.IsNullOrWhiteSpace(path)) return false;
        string clean = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!TryGetPathInfoStrict(clean, out var rootInfo))
            return false;
        if (!rootInfo.IsDirectory || rootInfo.IsReparsePoint)
        {
            hasUnsafe = true;
            return false;
        }

        string extRoot = ToExtendedPath(clean);
        long newestFt = rootInfo.LastWriteFileTime;
        var entries = new List<(string RelPath, bool IsDir, string ExtPath, long Size, long MtimeFt)>();
        var stack = new Stack<(string ExtDir, string RelPrefix)>(16);
        stack.Push((extRoot, ""));
        WIN32_FIND_DATAW data;

        while (stack.Count > 0)
        {
            var (curExt, relPrefix) = stack.Pop();
            IntPtr hFind = OpenFindHandle(MakeSearchPattern(curExt), &data, out int err);
            if (hFind == INVALID_HANDLE_VALUE)
            {
                if (err != ERROR_FILE_NOT_FOUND && err != ERROR_NO_MORE_FILES)
                {
                    hasUnsafe = true;
                    return false;
                }
                continue;
            }

            try
            {
                do
                {
                    if (IsDotOrDotDot(data.cFileName)) continue;
                    uint attrs = data.dwFileAttributes;
                    if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                    {
                        hasUnsafe = true;
                        return false;
                    }

                    long ft = data.ftLastWriteTime.ToInt64();
                    if (ft > newestFt) newestFt = ft;

                    int nameLen = GetNameLength(data.cFileName);
                    string name = new string(data.cFileName, 0, nameLen);
                    string rel = relPrefix.Length == 0 ? name : relPrefix + "/" + name;
                    string childExt = AppendChild(curExt, name.AsSpan());

                    if ((attrs & FILE_ATTRIBUTE_DIRECTORY) != 0)
                    {
                        entries.Add((rel, true, childExt, 0, ft));
                        stack.Push((childExt, rel));
                    }
                    else
                    {
                        if (checkHardLinks && GetHardLinkCount(childExt) > 1)
                        {
                            hasUnsafe = true;
                            return false;
                        }
                        long sz = ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
                        totalBytes += sz;
                        totalFiles++;
                        entries.Add((rel, false, childExt, sz, ft));
                    }
                }
                while (FindNextFileW(hFind, &data));
                if (Marshal.GetLastWin32Error() != ERROR_NO_MORE_FILES)
                {
                    hasUnsafe = true;
                    return false;
                }
            }
            finally
            {
                FindClose(hFind);
            }
        }

        return HashManifest(entries, includeFileContentHash, totalBytes, maxContentHashBytes, newestFt,
            out manifestHash, out newestUtc, out hasUnsafe);
    }

    // Only callers holding a read-only share lock may supply a frozen length.
    // For mutable files we always stream through EOF, regardless of their initial size.
    private static unsafe bool TryHashHandle(IntPtr hFile, Span<byte> sha256, out long totalBytes, long frozenLength = -1)
    {
        totalBytes = 0;
        byte[] buf = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            if (frozenLength is >= 0 and <= 65536)
            {
                fixed (byte* ptr = buf)
                {
                    if (!ReadFile(hFile, ptr, 65536, out uint n, IntPtr.Zero) || n != frozenLength)
                        return false;
                    SHA256.HashData(buf.AsSpan(0, (int)n), sha256);
                    totalBytes = n;
                    return true;
                }
            }
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            fixed (byte* ptr = buf)
            {
                while (true)
                {
                    if (!ReadFile(hFile, ptr, 65536, out uint read, IntPtr.Zero))
                        return false;
                    if (read == 0) break;
                    hasher.AppendData(buf, 0, (int)read);
                    totalBytes += read;
                }
            }
            hasher.GetHashAndReset(sha256);
            return frozenLength < 0 || totalBytes == frozenLength;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static (bool Ok, string Message) DeleteFileHandleBoundWindows(string path,
        string? expectedDigest = null, long size = 0, long lastWriteFileTime = 0)
    {
        string ext = ToExtendedPath(path);
        IntPtr hDel = CreateFileW(
            ext,
            GENERIC_READ_ACCESS | FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES | DELETE_ACCESS | SYNCHRONIZE_ACCESS,
            FILE_SHARE_READ_ONLY,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_SEQUENTIAL_SCAN,
            IntPtr.Zero);

        if (hDel == INVALID_HANDLE_VALUE)
        {
            int openErr = Marshal.GetLastWin32Error();
            if (openErr == ERROR_FILE_NOT_FOUND || openErr == ERROR_PATH_NOT_FOUND)
                return (true, "already_missing");
            return (false, $"无法锁定目标文件进行核验删除 (Win32={openErr})");
        }

        try
        {
            if (!GetFileInformationByHandle(hDel, out var dInfo))
                return (false, $"无法读取目标文件句柄信息 (Win32={Marshal.GetLastWin32Error()})");
            if ((dInfo.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                return (false, "目标为符号链接或重解析点，已保留");
            if ((dInfo.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                return (false, "目标类型为目录，与预期不符，已保留");
            if (dInfo.NumberOfLinks > 1)
                return (false, $"目标存在 {dInfo.NumberOfLinks} 个硬链接，已保留");

            long handleSize = ((long)dInfo.FileSizeHigh << 32) | dInfo.FileSizeLow;
            if (expectedDigest == null)
            {
                if (handleSize != size || dInfo.LastWriteTime.ToInt64() != lastWriteFileTime)
                    return (false, "目标文件大小或修改时间已变化，已保留");
            }
            else
            {
                Span<byte> digest = stackalloc byte[32];
                if (!TryHashHandle(hDel, digest, out _, handleSize)
                    || !StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(digest), expectedDigest))
                    return (false, "目标文件内容已变化，已保留");
            }

            if ((dInfo.FileAttributes & FILE_ATTRIBUTE_READONLY) != 0)
            {
                uint cleared = dInfo.FileAttributes & ~FILE_ATTRIBUTE_READONLY;
                var basic = new FILE_BASIC_INFO { FileAttributes = cleared == 0 ? FILE_ATTRIBUTE_NORMAL : cleared };
                if (!SetFileInformationByHandleBasic(hDel, FileBasicInfoClass, ref basic, (uint)Marshal.SizeOf<FILE_BASIC_INFO>()))
                    return (false, $"按句柄清除只读属性失败 (Win32={Marshal.GetLastWin32Error()})");
            }

            var disp = new FILE_DISPOSITION_INFO { DeleteFile = 1 };
            if (!SetFileInformationByHandle(hDel, FileDispositionInfoClass, ref disp, (uint)Marshal.SizeOf<FILE_DISPOSITION_INFO>()))
                return (false, $"按句柄标记删除失败 (Win32={Marshal.GetLastWin32Error()})");

            return (true, "deleted");
        }
        finally
        {
            CloseHandle(hDel);
        }
    }

    private static bool TryReadResidualWitness(IntPtr handle, out ResidualFileWitness witness,
        out uint attrs)
    {
        witness = default;
        attrs = 0;
        if (!GetFileInformationByHandle(handle, out var info)) return false;
        attrs = info.FileAttributes;
        if ((attrs & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) != 0 || info.NumberOfLinks != 1)
            return false;
        ulong fileId = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        long written = info.LastWriteTime.ToInt64();
        if (fileId == 0 || written <= 0) return false;
        witness = new(info.VolumeSerialNumber, fileId, info.CreationTime.ToInt64(), written,
            ((long)info.FileSizeHigh << 32) | info.FileSizeLow);
        return true;
    }

    private static bool TryCaptureResidualWitnessWindows(string path, out ResidualFileWitness witness)
    {
        witness = default;
        IntPtr h = CreateFileW(ToExtendedPath(path), FILE_READ_ATTRIBUTES, FILE_SHARE_ALL,
            IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        if (h == INVALID_HANDLE_VALUE) return false;
        try { return TryReadResidualWitness(h, out witness, out _); }
        finally { CloseHandle(h); }
    }

    private static (bool Ok, string Message) DeleteResidualFileWindows(string path, ResidualFileWitness approved)
    {
        IntPtr h = CreateFileW(ToExtendedPath(path), FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES |
            DELETE_ACCESS | SYNCHRONIZE_ACCESS, FILE_SHARE_READ_ONLY, IntPtr.Zero, OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        if (h == INVALID_HANDLE_VALUE)
        {
            int err = Marshal.GetLastWin32Error();
            return err is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND ? (true, "already_missing")
                : (false, $"无法锁定残留文件 (Win32={err})");
        }
        try
        {
            if (!TryReadResidualWitness(h, out var current, out uint attrs) || current != approved)
                return (false, "残留文件身份、时间或大小已变化，已保留");
            if ((attrs & FILE_ATTRIBUTE_READONLY) != 0)
            {
                uint cleared = attrs & ~FILE_ATTRIBUTE_READONLY;
                var basic = new FILE_BASIC_INFO { FileAttributes = cleared == 0 ? FILE_ATTRIBUTE_NORMAL : cleared };
                if (!SetFileInformationByHandleBasic(h, FileBasicInfoClass, ref basic, (uint)Marshal.SizeOf<FILE_BASIC_INFO>()))
                    return (false, $"无法清除只读属性 (Win32={Marshal.GetLastWin32Error()})");
            }
            var disp = new FILE_DISPOSITION_INFO { DeleteFile = 1 };
            return SetFileInformationByHandle(h, FileDispositionInfoClass, ref disp, (uint)Marshal.SizeOf<FILE_DISPOSITION_INFO>())
                ? (true, "deleted") : (false, $"按句柄删除失败 (Win32={Marshal.GetLastWin32Error()})");
        }
        finally { CloseHandle(h); }
    }

    // True only if Windows accepted our delete request for this file.
    private static bool DeleteFileSafeWindows(string path)
    {
        string ext = ToExtendedPath(path);
        uint attrs = GetFileAttributesW(ext);
        if (attrs == INVALID_FILE_ATTRIBUTES)
        {
            int err = Marshal.GetLastWin32Error();
            if (err is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND) return false;
            throw new Win32Exception(err);
        }

        if ((attrs & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) != 0)
            throw new IOException($"路径为链接或不再是文件，已保留 {path}");
        if (GetHardLinkCount(ext) > 1)
            throw new IOException($"文件存在硬链接，已保留 {path}");

        if ((attrs & FILE_ATTRIBUTE_READONLY) != 0)
        {
            uint cleared = attrs & ~FILE_ATTRIBUTE_READONLY;
            if (!SetFileAttributesW(ext, cleared == 0 ? FILE_ATTRIBUTE_NORMAL : cleared))
            {
                int err = Marshal.GetLastWin32Error();
                if (err is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND) return false;
                throw new Win32Exception(err);
            }
        }

        if (DeleteFileW(ext)) return true;
        int deleteError = Marshal.GetLastWin32Error();
        if (deleteError is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND) return false;
        throw new Win32Exception(deleteError);
    }

    /// <summary>
    /// Recursively deletes a directory tree using FindFirstFileExW (FindExInfoBasic + LARGE_FETCH).
    /// Reads ReadOnly directly from WIN32_FIND_DATAW (zero redundant GetFileAttributes syscalls) and
    /// NEVER follows or mutates targets of symlinks/NTFS junctions or NTFS hardlinks.
    /// </summary>
    private static unsafe bool DeleteDirectorySafeWindows(string rootDir)
    {
        string extRoot = ToExtendedPath(rootDir);
        uint rootAttrs = GetFileAttributesW(extRoot);
        if (rootAttrs == INVALID_FILE_ATTRIBUTES)
        {
            int err = Marshal.GetLastWin32Error();
            if (err is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND) return false;
            throw new Win32Exception(err);
        }
        if ((rootAttrs & FILE_ATTRIBUTE_DIRECTORY) == 0
            || (rootAttrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 || ContainsUnsafeTree(rootDir, int.MaxValue))
            throw new IOException($"目录含链接、硬链接或无法完整检查，已保留 {rootDir}");

        var dirs = new Stack<(string ExtPath, bool IsReadOnly)>(16);
        var postOrder = new Stack<(string ExtPath, bool IsReadOnly)>(16);
        dirs.Push((extRoot, (rootAttrs & FILE_ATTRIBUTE_READONLY) != 0));

        WIN32_FIND_DATAW data;

        while (dirs.Count > 0)
        {
            var cur = dirs.Pop();
            postOrder.Push(cur);

            IntPtr hFind = OpenFindHandle(MakeSearchPattern(cur.ExtPath), &data, out int err);
            if (hFind == INVALID_HANDLE_VALUE)
            {
                if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND || err == ERROR_NO_MORE_FILES)
                    continue;
                throw new Win32Exception(err);
            }

            try
            {
                do
                {
                    if (IsDotOrDotDot(data.cFileName)) continue;

                    uint attrs = data.dwFileAttributes;
                    bool isReparse = (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
                    bool isDir = (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
                    bool isReadOnly = (attrs & FILE_ATTRIBUTE_READONLY) != 0;

                    int nameLen = GetNameLength(data.cFileName);
                    string childExt = AppendChild(cur.ExtPath, new ReadOnlySpan<char>(data.cFileName, nameLen));

                    if (isDir)
                    {
                        if (isReparse)
                        {
                            // Unlink junction/dir-symlink itself without recursing into or mutating its target
                            if (!RemoveDirectoryW(childExt))
                            {
                                int rmErr = Marshal.GetLastWin32Error();
                                if (rmErr != ERROR_FILE_NOT_FOUND && rmErr != ERROR_PATH_NOT_FOUND)
                                    throw new Win32Exception(rmErr);
                            }
                        }
                        else
                        {
                            dirs.Push((childExt, isReadOnly));
                        }
                    }
                    else
                    {
                        if (!isReparse && isReadOnly)
                            SetFileAttributesW(childExt, attrs & ~FILE_ATTRIBUTE_READONLY);

                        if (!DeleteFileW(childExt))
                        {
                            int delErr = Marshal.GetLastWin32Error();
                            if (delErr != ERROR_FILE_NOT_FOUND && delErr != ERROR_PATH_NOT_FOUND)
                                throw new Win32Exception(delErr);
                        }
                    }
                }
                while (FindNextFileW(hFind, &data));
            }
            finally
            {
                FindClose(hFind);
            }
        }

        bool removedRoot = false;
        while (postOrder.Count > 0)
        {
            var (extPath, isReadOnly) = postOrder.Pop();
            if (isReadOnly)
                SetFileAttributesW(extPath, FILE_ATTRIBUTE_NORMAL);

            if (!RemoveDirectoryW(extPath))
            {
                int rmErr = Marshal.GetLastWin32Error();
                if (rmErr != ERROR_FILE_NOT_FOUND && rmErr != ERROR_PATH_NOT_FOUND)
                    throw new Win32Exception(rmErr);
            }
            else if (PlatformPaths.PathComparer.Equals(extPath, extRoot))
                removedRoot = true;
        }
        return removedRoot;
    }
}
