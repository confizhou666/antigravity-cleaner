# Build & Run Guide (Windows & Linux)

> Language: **English** · [简体中文](BUILD.zh-CN.md)

## Windows x64 (WPF GUI + CLI)

Running the compact framework-dependent build requires the x64 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (GitHub Releases also provide a self-contained `-standalone.zip` that needs no runtime install). Building requires Windows and the .NET 10 SDK.

```powershell
dotnet restore .\src\AntigravityCleaner.csproj -r win-x64
dotnet publish .\src\AntigravityCleaner.csproj -c Release -r win-x64 --self-contained false --no-restore -p:TreatWarningsAsErrors=true -o .\publish\win-x64
.\publish\win-x64\AntigravityCleaner.exe --version | Out-String
```

To build the compressed self-contained single-file executable (~63 MB, no .NET install required):

```powershell
dotnet publish .\src\AntigravityCleaner.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:TreatWarningsAsErrors=true -o .\publish\win-x64-standalone
```

To build the Windows Setup installer (`AntigravityCleaner-1.0.0-Setup.exe`, requires Inno Setup 6/7):

```powershell
pwsh -NoProfile -File .\src\Installer\build.ps1 -AlsoPortableZip
```

## Linux x64 / arm64 (Single-File CLI: `antigravity-cleaner`)

Can be built on Linux or cross-published from Windows using the .NET 10 SDK:

```bash
dotnet publish src/Cli/AntigravityCleaner.Cli.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:TreatWarningsAsErrors=true -o ./publish/linux-x64
./publish/linux-x64/antigravity-cleaner --version
```

For ARM64, replace `-r linux-x64` with `-r linux-arm64`.

## Notes

- Expected version output: `AntigravityCleaner 1.0.0`.
- Launching the app or running CLI commands directly scans the current user's real `~/.gemini/` data. Never run destructive tests against real user data — use the isolated synthetic suites documented in [TEST_VERIFICATION_RUNBOOK.md](TEST_VERIFICATION_RUNBOOK.md).
- The Windows UI uses the native Windows font stack (`Segoe UI Variable` / `Segoe UI` / `Microsoft YaHei UI`) with zero bundled third-party font binaries. Licensed under the [MIT License](../LICENSE); third-party notices are in [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md).
