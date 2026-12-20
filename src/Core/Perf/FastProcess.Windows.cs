using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AntigravityCleaner.Perf;

/// <summary>
/// Single-pass Win32 CreateToolhelp32Snapshot process detector (~0.6ms vs ~40-60ms for Process.GetProcesses).
/// Returns both Antigravity process matches (verifying language_server image path) and the full alive PID set.
/// </summary>
internal static partial class FastProcess
{
    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public UIntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        public fixed char szExeFile[260];
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = false, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool Process32FirstW(IntPtr hSnapshot, PROCESSENTRY32W* lppe);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = false, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool Process32NextW(IntPtr hSnapshot, PROCESSENTRY32W* lppe);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, char* lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = false, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static unsafe ProcessSnapshot SnapshotWindows(ClientProfile profile)
    {
        IntPtr hSnap = INVALID_HANDLE_VALUE;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            hSnap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (hSnap != INVALID_HANDLE_VALUE) break;
        }

        if (hSnap == INVALID_HANDLE_VALUE)
            return SnapshotFallback(profile);

        var found = new List<string>(8);
        var alivePids = new HashSet<int>(256);

        try
        {
            PROCESSENTRY32W pe;
            pe.dwSize = (uint)sizeof(PROCESSENTRY32W);

            if (Process32FirstW(hSnap, &pe))
            {
                do
                {
                    int pid = (int)pe.th32ProcessID;
                    alivePids.Add(pid);

                    int len = 0;
                    while (len < 260 && pe.szExeFile[len] != '\0')
                        len++;
                    if (len == 0) continue;

                    var exeSpan = new ReadOnlySpan<char>(pe.szExeFile, len);
                    var nameSpan = exeSpan.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? exeSpan[..^4]
                        : exeSpan;

                    if (MatchesClient(nameSpan, profile))
                    {
                        found.Add($"{nameSpan} (PID:{pid})");
                    }
                    else if (profile == ClientProfile.Desktop && nameSpan.Contains("language_server", StringComparison.OrdinalIgnoreCase))
                    {
                        if (IsAntigravityProcessImage(pe.th32ProcessID))
                            found.Add($"{nameSpan} (PID:{pid})");
                    }
                }
                while (Process32NextW(hSnap, &pe));
            }
        }
        finally
        {
            CloseHandle(hSnap);
        }

        return new ProcessSnapshot(found, alivePids);
    }

    private static bool IsDesktopImage(ReadOnlySpan<char> path) =>
        !path.Contains("antigravity-cli", PlatformPaths.PathComparison)
        && (path.Contains("antigravity", PlatformPaths.PathComparison) || path.Contains(".gemini", PlatformPaths.PathComparison));

    private static unsafe bool IsAntigravityProcessImage(uint pid)
    {
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return false;

        try
        {
            char* stackBuf = stackalloc char[1024];
            uint size = 1024;
            if (QueryFullProcessImageNameW(hProc, 0, stackBuf, ref size))
            {
                var pathSpan = new ReadOnlySpan<char>(stackBuf, (int)size);
                return IsDesktopImage(pathSpan);
            }

            if (Marshal.GetLastWin32Error() == ERROR_INSUFFICIENT_BUFFER)
            {
                char[] heapBuf = new char[4096];
                uint bigSize = (uint)heapBuf.Length;
                fixed (char* pHeap = heapBuf)
                {
                    if (QueryFullProcessImageNameW(hProc, 0, pHeap, ref bigSize))
                    {
                        var pathSpan = new ReadOnlySpan<char>(pHeap, (int)bigSize);
                        return IsDesktopImage(pathSpan);
                    }
                }
            }

            return false;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static ProcessSnapshot SnapshotFallback(ClientProfile profile)
    {
        var found = new List<string>();
        var alive = new HashSet<int>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                int pid = p.Id;
                alive.Add(pid);
                string name = p.ProcessName;
                if (MatchesClient(name, profile))
                {
                    found.Add($"{name} (PID:{pid})");
                }
                else if (profile == ClientProfile.Desktop && name.Contains("language_server", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsAntigravityProcessImage((uint)pid))
                        found.Add($"{name} (PID:{pid})");
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
        return new ProcessSnapshot(found, alive);
    }
}
