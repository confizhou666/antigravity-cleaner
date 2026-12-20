using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using AntigravityCleaner.Perf;

namespace AntigravityCleaner;

public sealed partial class SafeDeleter
{
    internal static string? TestTrashDirOverride { get; set; }

    private static string EncodePosixPath(string path) =>
        string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private static string PrepareTrash(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        string root = Normalize(TestTrashDirOverride ?? Path.Combine(PlatformPaths.Xdg("XDG_DATA_HOME", ".local/share"), "Trash"));
        string files = Path.Combine(root, "files");
        if (IsSameOrChild(root, path) || IsSameOrChild(path, root))
            throw new IOException("目标与回收站重叠，已保留");
        foreach (var dir in new[] { files, Path.Combine(root, "info") })
        {
            CheckAncestors(dir);
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            CheckAncestors(dir);
        }
        if (FastFs.LinuxDevice(Path.GetDirectoryName(path)!) != FastFs.LinuxDevice(files))
            throw new IOException("回收站与目标跨文件系统，已保留原文件");
        return root;
    }

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt(int sourceDir, string source, int destDir, string dest, uint flags);

    private static (int, bool) RecycleLinux(IReadOnlyList<string> paths)
    {
        foreach (string path in paths)
        {
            CheckAncestors(path);
            string root = PrepareTrash(path);
            string name = Guid.NewGuid().ToString("N");
            string info = Path.Combine(root, "info", name + ".trashinfo");
            string dest = Path.Combine(root, "files", name);
            string date = DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            string entry = $"[Trash Info]\nPath={EncodePosixPath(path)}\nDeletionDate={date}\n";
            var file = new FileStream(info, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (file)
                using (var writer = new StreamWriter(file)) writer.Write(entry);
                // AT_FDCWD, RENAME_NOREPLACE. Even on EXDEV never fall back to copy/delete.
                if (RenameAt(-100, path, -100, dest, 1) != 0)
                    throw new IOException($"移入回收站失败，已保留原文件 (errno={Marshal.GetLastPInvokeError()})");
            }
            catch { try { File.Delete(info); } catch { } throw; }
        }
        return (0, false);
    }
}
