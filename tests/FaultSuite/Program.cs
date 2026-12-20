using System.IO;
using System.Text;

namespace AntigravityCleaner.FaultSuite;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        if (args.Length >= 3 && args[0] == "--crash-child")
        {
            return ConcurrencyFaultTests.RunCrashChild(args[1], args[2]);
        }

        string suite = "all";
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--suite" && i + 1 < args.Length)
                suite = args[++i].Trim().ToLowerInvariant();
        }

        string tempRoot = CreateIsolatedWorkspace();
        var runner = new FaultRunner();
        try
        {
            Console.WriteLine($"AntigravityCleaner FaultSuite (root={tempRoot}, suite={suite})");
            if (suite is "all" or "b1") FsFaultTests.RunAll(runner, Path.Combine(tempRoot, "b1"));
            if (suite is "all" or "b2") DbFaultTests.RunAll(runner, Path.Combine(tempRoot, "b2"));
            if (suite is "all" or "b3") ConcurrencyFaultTests.RunAll(runner, Path.Combine(tempRoot, "b3"));
            if (suite is "all" or "b4") HistoryFaultTests.RunAll(runner, Path.Combine(tempRoot, "b4"));
            if (suite is "all" or "b5") InvariantTests.RunAll(runner, Path.Combine(tempRoot, "b5"));
            if (suite is "all" or "rc2") Rc2SafetyTests.RunAll(runner, Path.Combine(tempRoot, "rc2"));
            if (suite is "all" or "rc3") Rc3SafetyTests.RunAll(runner, Path.Combine(tempRoot, "rc3"));
            if (suite is "all" or "rc4") Rc4SafetyTests.RunAll(runner, Path.Combine(tempRoot, "rc4"));
            if (suite == "rc4scale") Rc4SafetyTests.RunScale(runner, Path.Combine(tempRoot, "rc4scale"));

            Console.WriteLine(new string('-', 72));
            Console.WriteLine($"FaultSuite Summary: {runner.Passed} PASS, {runner.Failed} FAIL, {runner.Skipped} SKIP");
            if (runner.Failed > 0)
            {
                Console.WriteLine("Failed cases:");
                foreach (var fail in runner.Failures)
                    Console.WriteLine("  - " + fail);
                return 1;
            }
            return runner.Skipped > 0 ? 4 : 0;
        }
        finally
        {
            FaultHelpers.CleanupTreeBestEffort(tempRoot);
        }
    }

    private static string CreateIsolatedWorkspace()
    {
        var dir = Directory.CreateTempSubdirectory("agc-fault-");
        string src = Path.Combine(dir.FullName, "probe");
        string dst = src + ".moved";
        try
        {
            File.WriteAllText(src, "probe");
            File.Move(src, dst);
            File.Delete(dst);
            return dir.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { if (File.Exists(src)) File.Delete(src); } catch { }
            try { if (File.Exists(dst)) File.Delete(dst); } catch { }
            try { dir.Delete(false); } catch { }
            string selfCache = Path.Combine(AppContext.BaseDirectory, $"fault-{Guid.NewGuid():N}");
            Directory.CreateDirectory(selfCache);
            return selfCache;
        }
    }
}
