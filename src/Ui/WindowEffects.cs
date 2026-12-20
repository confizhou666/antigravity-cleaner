using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AntigravityCleaner.Ui;

public static class WindowEffects
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpRound = 2;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void Apply(Window window, bool isDark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int round = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));

            int darkFlag = isDark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkFlag, sizeof(int)) != 0)
            {
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref darkFlag, sizeof(int));
            }

            // Win11 crisp outer 1px DWM border matching Hairline (COLORREF = 0x00BBGGRR)
            // Derived directly from the active theme's Hairline brush so zero color literals are duplicated.
            var hairline = ThemeManager.GetThemeColor("Hairline", isDark);
            int borderColorRef = (hairline.B << 16) | (hairline.G << 8) | hairline.R;
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColorRef, sizeof(int));
        }
        catch
        {
            // Gracefully degrade on older Windows 10 builds
        }
    }
}
