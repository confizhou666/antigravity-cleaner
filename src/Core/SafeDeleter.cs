using System.IO;
using System.Text.RegularExpressions;
using AntigravityCleaner.Perf;

namespace AntigravityCleaner;

/// <summary>
/// Centralized hard path fence: blocks symlinks/NTFS junctions, self-directory, protected roots,
/// and anything outside exact Antigravity allowlisted paths.
/// </summary>
public sealed partial class SafeDeleter
{
    private static readonly Regex AllowedTmpProjectsRegex = new(
        @"^projects\.json\.[0-9a-fA-F-]+\.tmp$",
        PlatformPaths.RegexCase | RegexOptions.Compiled);

    private static readonly HashSet<string> AllowedPartitionCacheSubdirs = new(PlatformPaths.PathComparer)
    {
        "Cache",
        "Code Cache",
        "GPUCache",
        "GrShaderCache",
        "ShaderCache",
        "DawnWebGPUCache",
        "DawnGraphiteCache",
        "GPUPersistentCache",
        "Shared Dictionary"
    };

    private readonly List<string> _descendantRoots;
    private readonly List<string> _exactRoots;
    private readonly List<string> _protectedPaths;
    private readonly List<string> _partitionRoots;
    private readonly string? _allowedTmpDir;

    public SafeDeleter(
        IEnumerable<string> allowedDescendantRoots,
        IEnumerable<string> allowedExactRoots,
        IEnumerable<string> protectedPaths,
        string? allowedTmpDir,
        IEnumerable<string>? allowedPartitionRoots = null)
    {
        _descendantRoots = allowedDescendantRoots.Select(Normalize).ToList();
        _exactRoots = allowedExactRoots.Select(Normalize).ToList();
        _protectedPaths = protectedPaths.Select(Normalize).ToList();
        _partitionRoots = allowedPartitionRoots?.Select(Normalize).ToList() ?? [];
        _allowedTmpDir = allowedTmpDir == null ? null : Normalize(allowedTmpDir);
    }

    private static string Normalize(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static string ToImmutableSqliteUri(string path)
    {
        if (OperatingSystem.IsLinux()) return "file://" + EncodePosixPath(Path.GetFullPath(path)) + "?immutable=1";
        string clean = path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)
            ? @"\\" + path[8..]
            : path.StartsWith(@"\\?\", StringComparison.Ordinal)
                ? path[4..]
                : path;
        string full = Path.GetFullPath(clean).Replace('\\', '/');
        string encoded = full
            .Replace("%", "%25", StringComparison.Ordinal)
            .Replace("#", "%23", StringComparison.Ordinal)
            .Replace("?", "%3F", StringComparison.Ordinal);
        string uriPrefix = encoded.StartsWith("//", StringComparison.Ordinal)
            ? "file:" + encoded
            : "file:///" + encoded.TrimStart('/');
        return uriPrefix + "?immutable=1";
    }

    public static bool IsReparsePoint(string path) => FastFs.IsReparsePoint(path);

    /// <summary>
    /// Recursively checks whether a directory or any descendant entry is a symlink/NTFS junction
    /// without ever recursing into a reparse point. Returns true conservatively on inspection error.
    /// </summary>
    public static bool ContainsReparsePoint(string dir) => FastFs.ContainsReparsePoint(dir);

    private static bool IsSameOrChild(string candidate, string root)
        => candidate.Equals(root, PlatformPaths.PathComparison)
           || IsStrictChild(candidate, root);

    private static bool IsStrictChild(string candidate, string root)
        => candidate.Length > root.Length && candidate.StartsWith(
            Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, PlatformPaths.PathComparison);

    // A junction higher up the path can redirect even an ordinary-looking file.
    internal static void CheckAncestors(string fullPath)
    {
        for (string? p = fullPath; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
        {
            try
            {
                if (TryAttributes(p, out var attrs) && (attrs & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException($"路径包含链接或联接点，已保留 {p}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"无法核验路径 {p}", e);
            }
        }
    }

    public void ValidateTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
            throw new InvalidOperationException("安全阻断：空目标路径");

        string norm = Normalize(target);
        CheckAncestors(norm);

        foreach (var prot in _protectedPaths)
        {
            if (IsSameOrChild(norm, prot) || IsSameOrChild(prot, norm))
                throw new InvalidOperationException($"安全阻断：目标 {target} 与受保护路径 {prot} 重叠");
        }

        // Special case: ~/.gemini/projects.json.<uuid>.tmp
        string? parent = Path.GetDirectoryName(norm);
        if (parent != null
            && Normalize(parent).Equals(_allowedTmpDir, PlatformPaths.PathComparison)
            && AllowedTmpProjectsRegex.IsMatch(Path.GetFileName(norm)))
        {
            return;
        }

        foreach (var root in _descendantRoots)
        {
            if (IsStrictChild(norm, root))
                return;
        }

        foreach (var root in _exactRoots)
        {
            if (IsSameOrChild(norm, root))
                return;
        }

        foreach (var partRoot in _partitionRoots)
        {
            if (!IsStrictChild(norm, partRoot)) continue;
            string rel = norm[(partRoot.Length + 1)..];
            int firstSep = rel.IndexOf(Path.DirectorySeparatorChar);
            if (firstSep <= 0 || firstSep + 1 >= rel.Length) continue;
            string rest = rel[(firstSep + 1)..];
            int secondSep = rest.IndexOf(Path.DirectorySeparatorChar);
            string cacheSub = secondSep < 0 ? rest : rest[..secondSep];
            if (AllowedPartitionCacheSubdirs.Contains(cacheSub))
                return;
        }

        throw new InvalidOperationException($"安全阻断：目标 {target} 超出反重力允许清理白名单范围");
    }

    private const string UnsafeTree = "目录含链接或无法完整检查，已保留原目录";

    internal (bool Ok, string Message) DeleteVerifiedFile(string target, long size, long lastWriteFileTime)
    {
        try
        {
            ValidateTarget(target);
            var path = Normalize(target);
            if (!TryAttributes(path, out var attrs)) return (true, "already_missing");
            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return (false, $"{UnsafeTree} {path}");
            var (ok, msg) = FastFs.DeleteFileHandleBound(path, size: size, lastWriteFileTime: lastWriteFileTime);
            if (!ok) return (false, msg);
            if (msg == "already_missing") return (true, "already_missing");
            return TryAttributes(path, out _) ? (false, "目标仍存在") : (true, "deleted");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    internal (bool Ok, string Message) DeleteApprovedResidual(string target, ResidualFileWitness approved)
    {
        try
        {
            ValidateTarget(target);
            string path = Normalize(target);
            var (ok, msg) = FastFs.DeleteResidualFile(path, approved);
            if (!ok || msg != "deleted") return (ok, msg);
            return TryAttributes(path, out _) ? (false, "原路径仍存在，无法确认清理") : (true, "deleted");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public (bool Ok, string Message) DeletePath(string target, bool useRecycleBin = true)
    {
        if (useRecycleBin) return DeletePathsRecycleBinBatch([target])[0];
        try
        {
            ValidateTarget(target);
            var path = Normalize(target);
            if (!TryAttributes(path, out var attrs)) return (true, "already_missing");
            if (FastFs.ContainsUnsafeTree(path, int.MaxValue))
                return (false, $"{UnsafeTree} {path}");
            bool removed = (attrs & FileAttributes.Directory) != 0
                ? FastFs.DeleteDirectorySafe(path) : FastFs.DeleteFileSafe(path);
            return TryAttributes(path, out _) ? (false, "目标仍存在") : (true, removed ? "deleted" : "already_missing");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    // Distinguish a missing path from denied access. Only a confirmed absence counts.
    internal static bool TryAttributes(string path, out FileAttributes attrs)
    {
        // Missing sidecars are common. Use the strict native probe so these do not
        // throw, without conflating a denied or malformed path with absence.
        string full = Path.GetFullPath(path);
        if (OperatingSystem.IsLinux() || (full.Length < 260 && full[^1] is not (' ' or '.')))
        {
            bool present = FastFs.TryGetNativePathInfoStrict(full, out var info);
            attrs = (FileAttributes)info.Attributes;
            return present;
        }
        // Keep the framework's handling of long paths and special trailing characters.
        try { attrs = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        attrs = default;
        return false;
    }

    internal static void ValidateRecycleTarget(string path, FileAttributes attrs, Func<string, bool> unsafeTree)
    {
        if (OperatingSystem.IsLinux())
        {
            if ((attrs & FileAttributes.Directory) != 0 ? unsafeTree(path) : FastFs.ContainsUnsafeTree(path))
                throw new IOException($"{UnsafeTree} {path}");
            PrepareTrash(path);
            return;
        }
        if (path.Length >= 255 || path.StartsWith(@"\\", StringComparison.Ordinal)
            || new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
            throw new IOException($"路径过长或不在本地固定磁盘，已保留 {path}");
        if (((attrs & FileAttributes.Directory) != 0 && unsafeTree(path))
            || FastFs.ContainsUnsafeTree(path, maxChildPathLen: 255))
            throw new IOException($"{UnsafeTree} {path}");
    }

    internal Func<IReadOnlyList<string>, (int Rc, bool Aborted)>? TestRecycleInvoker { get; set; }

    public (bool Ok, string Message)[] DeletePathsRecycleBinBatch(IReadOnlyList<string> targets)
        => DeletePathsRecycleBinBatch(targets, requireWholeBatch: false);

    internal (bool Ok, string Message)[] DeletePathsRecycleBinBatch(IReadOnlyList<string> targets, bool requireWholeBatch,
        Func<string, bool>? matchesApproved = null)
        => OperatingSystem.IsLinux()
            ? RecycleBatch(targets, ContainsReparsePoint, TestRecycleInvoker ?? RecycleLinux, requireWholeBatch, matchesApproved)
            : OperatingSystem.IsWindows()
            ? RecycleBatch(targets, ContainsReparsePoint, TestRecycleInvoker ?? ExecuteShellRecycleBatch, requireWholeBatch, matchesApproved)
            : Enumerable.Repeat((false, "当前平台尚未实现回收站，已保留原文件。"), targets.Count).ToArray();

    internal (bool Ok, string Message)[] RecycleBatch(IReadOnlyList<string> targets,
        Func<string, bool> unsafeTree, Func<IReadOnlyList<string>, (int Rc, bool Aborted)> recycle,
        bool requireWholeBatch = false, Func<string, bool>? matchesApproved = null)
    {
        var results = new (bool Ok, string Message)[targets.Count];
        var paths = new string?[targets.Count];
        void Check(int i)
        {
            try
            {
                ValidateTarget(targets[i]);
                string path = Normalize(targets[i]);
                if (!TryAttributes(path, out var attrs))
                    results[i] = (true, "already_missing");
                else
                {
                    ValidateRecycleTarget(path, attrs, unsafeTree);
                    if (matchesApproved != null && !matchesApproved(path))
                        results[i] = (false, "残留文件无法核对或已变化，已保留");
                    else paths[i] = path;
                }
            }
            catch (Exception ex) { results[i] = (false, ex.Message); }
        }
        if (targets.Count >= 8)
            Parallel.For(0, targets.Count, new ParallelOptions { MaxDegreeOfParallelism = FastFs.OptimalConcurrency }, Check);
        else
            for (int i = 0; i < targets.Count; i++) Check(i);

        var batch = paths.OfType<string>().ToList();
        // A rejected or vanished member must not split a conversation before
        // the Shell even starts. Independent cache entries remain per-item.
        if (requireWholeBatch && batch.Count != targets.Count)
        {
            for (int i = 0; i < paths.Length; i++)
                if (paths[i] != null) results[i] = (false, "同组有项目缺失或未通过检查，整组未提交回收");
            return results;
        }
        if (batch.Count == 0) return results;
        // A shell cancellation can leave a partially moved batch. Never retry it or
        // switch to permanent deletion. Preserve the SQLite index on uncertain results.
        string? failure = null;
        try
        {
            var (rc, aborted) = recycle(batch);
            if (aborted) failure = "回收操作已取消，部分文件可能已移入回收站";
            else if (rc != 0) failure = $"批量回收未完成 (0x{rc:X})，请核对回收站";
        }
        catch (Exception ex) { failure = ex.Message; }
        for (int i = 0; i < paths.Length; i++)
        {
            if (paths[i] is not string path) continue;
            try
            {
                bool stillPresent = TryAttributes(path, out _);
                results[i] = failure != null
                    ? (stillPresent ? (false, failure) : (true, "recycled_partial"))
                    : (stillPresent ? (false, "回收未完成，目标仍存在") : (true, "recycled"));
            }
            catch (Exception ex) { results[i] = (false, ex.Message); }
        }
        return results;
    }
}
