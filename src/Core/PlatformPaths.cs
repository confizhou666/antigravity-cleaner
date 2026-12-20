using System.IO;
using System.Text.RegularExpressions;

namespace AntigravityCleaner;

internal static class PlatformPaths
{
    internal static string Home
    {
        get
        {
            var path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
            return Path.IsPathFullyQualified(path) ? path : throw new IOException("无法确定用户主目录");
        }
    }

    internal static string Xdg(string variable, string fallback)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        return value != null && Path.IsPathFullyQualified(value) ? Path.GetFullPath(value) : Path.Combine(Home, fallback);
    }

    internal static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    internal static RegexOptions RegexCase => OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None;
    internal static string FoldCase(string name) => OperatingSystem.IsWindows() ? name.ToLowerInvariant() : name;
}
