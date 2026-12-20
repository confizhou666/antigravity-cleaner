using AntigravityCleaner;

try { return CliRunner.Run(args, TryCreatePosixSymlink); }
catch (Exception ex)
{
    Console.Error.WriteLine($"[失败] {ex.GetBaseException().Message}");
    return 1;
}

static bool TryCreatePosixSymlink(string path, string target)
{
    Directory.CreateSymbolicLink(path, target);
    return Directory.Exists(path);
}
