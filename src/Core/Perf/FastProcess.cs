namespace AntigravityCleaner.Perf;

internal readonly struct ProcessSnapshot
{
    public readonly List<string> AntigravityProcesses;
    public readonly HashSet<int> AlivePids;

    public ProcessSnapshot(List<string> antigravityProcesses, HashSet<int> alivePids)
    {
        AntigravityProcesses = antigravityProcesses;
        AlivePids = alivePids;
    }
}

internal static partial class FastProcess
{
    internal static bool MatchesClient(ReadOnlySpan<char> name, ClientProfile profile) =>
        profile == ClientProfile.AgyCli
            ? name.Equals("agy", StringComparison.OrdinalIgnoreCase) || name.Equals("antigravity-cli", StringComparison.OrdinalIgnoreCase)
            : name.Equals("Antigravity", StringComparison.OrdinalIgnoreCase);

    public static ProcessSnapshot Snapshot(ClientProfile profile = ClientProfile.Desktop) =>
        OperatingSystem.IsWindows() ? SnapshotWindows(profile)
            : OperatingSystem.IsLinux() ? SnapshotLinux(profile)
            : throw new PlatformNotSupportedException("当前平台尚未实现进程检测。");
}
