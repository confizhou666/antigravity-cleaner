using System.Runtime.InteropServices;

namespace AntigravityCleaner;

public sealed partial class SafeDeleter
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT64
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT32
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation64(ref SHFILEOPSTRUCT64 fileOp);

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation32(ref SHFILEOPSTRUCT32 fileOp);

    private static (int Rc, bool Aborted) ExecuteShellRecycleBatch(IReadOnlyList<string> fullPaths)
    {
        int totalChars = 1; // final trailing '\0'
        for (int i = 0; i < fullPaths.Count; i++)
            totalChars += fullPaths[i].Length + 1;

        char[] buf = new char[totalChars];
        int pos = 0;
        for (int i = 0; i < fullPaths.Count; i++)
        {
            string p = fullPaths[i];
            p.CopyTo(0, buf, pos, p.Length);
            pos += p.Length;
            buf[pos++] = '\0';
        }
        buf[pos] = '\0';

        ushort flags = FOF_ALLOWUNDO | FOF_WANTNUKEWARNING | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI;
        IntPtr pFrom = Marshal.AllocHGlobal(totalChars * sizeof(char));
        try
        {
            Marshal.Copy(buf, 0, pFrom, totalChars);
            if (IntPtr.Size == 8)
            {
                var op = new SHFILEOPSTRUCT64
                {
                    hwnd = IntPtr.Zero,
                    wFunc = FO_DELETE,
                    pFrom = pFrom,
                    pTo = IntPtr.Zero,
                    fFlags = flags,
                    fAnyOperationsAborted = false,
                    hNameMappings = IntPtr.Zero,
                    lpszProgressTitle = IntPtr.Zero
                };
                int rc = SHFileOperation64(ref op);
                return (rc, op.fAnyOperationsAborted);
            }
            else
            {
                var op = new SHFILEOPSTRUCT32
                {
                    hwnd = IntPtr.Zero,
                    wFunc = FO_DELETE,
                    pFrom = pFrom,
                    pTo = IntPtr.Zero,
                    fFlags = flags,
                    fAnyOperationsAborted = false,
                    hNameMappings = IntPtr.Zero,
                    lpszProgressTitle = IntPtr.Zero
                };
                int rc = SHFileOperation32(ref op);
                return (rc, op.fAnyOperationsAborted);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(pFrom);
        }
    }
}
