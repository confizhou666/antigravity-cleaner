using System.IO;

namespace AntigravityCleaner.Perf;

internal static partial class FastProcess
{
    internal static bool MatchesLinuxClient(ClientProfile profile, string comm, string exe, string cmd)
    {
        string arg0 = Path.GetFileName(cmd.Split('\0', 2)[0]);
        string image = Path.GetFileName(exe);
        if (image == "antigravity-cleaner" || arg0 == "antigravity-cleaner") return false;
        bool IsClient(string name) => profile == ClientProfile.AgyCli
            ? name is "agy" or "antigravity-cli" : name is "antigravity" or "Antigravity";
        if (IsClient(comm) || IsClient(image) || IsClient(arg0)) return true;
        if (!image.StartsWith("language_server_linux", StringComparison.Ordinal)
            && !arg0.StartsWith("language_server_linux", StringComparison.Ordinal)
            && !comm.StartsWith("language_server_linux", StringComparison.Ordinal)) return false;
        bool cli = exe.Contains("antigravity-cli") || cmd.Contains("antigravity-cli");
        return profile == ClientProfile.AgyCli ? cli
            : !cli && (exe.Contains("antigravity") || cmd.Contains("antigravity") || exe.Contains(".gemini") || cmd.Contains(".gemini"));
    }

    private static ProcessSnapshot SnapshotLinux(ClientProfile profile)
    {
        var found = new List<string>();
        var alive = new HashSet<int>();
        foreach (string dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out int pid)) continue;
            alive.Add(pid);
            if (pid == Environment.ProcessId) continue;
            try
            {
                string comm = File.ReadAllText(dir + "/comm").TrimEnd('\n');
                string cmd = File.ReadAllText(dir + "/cmdline");
                string exe = "";
                try { exe = File.ResolveLinkTarget(dir + "/exe", false)?.FullName ?? ""; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                if (MatchesLinuxClient(profile, comm, exe, cmd)) found.Add($"{comm} (PID:{pid})");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return new ProcessSnapshot(found, alive);
    }
}
