# Contributing to Antigravity Cleaner

Thank you for your interest in contributing. This project values **pragmatic safety, fast execution, and lean, readable code** over heavy abstractions.

## Design Principles

Before making non-trivial changes, please skim [AGENTS.md](AGENTS.md). In short:

1. **Single shared core**: All cleanup policy, index sync, and CLI dispatch live in `src/Core` (`net10.0`, zero UI dependencies). Do not duplicate engine logic per client or per OS.
2. **Real safety, zero bloat**: Protect user work (`worktrees`, `.user_uploaded`, pinned/active/cross-client sessions, symlinks/hardlinks, index backups) without introducing fragile heuristics, background daemons, or unnecessary dependencies.
3. **Production parity**: Test paths and real user paths must use the same decision logic — no hidden test-only bypasses.
4. **Keep it lean**: Prefer deleting dead code over layering wrappers. All projects must compile cleanly under `-p:TreatWarningsAsErrors=true`.

## Development & Isolated Testing

**Never run `--apply` or destructive tests against your real `~/.gemini/` data or real Windows Scheduled Tasks.** All built-in suites run exclusively inside disposable isolated temporary directories.

### Windows (`.NET 10 SDK`)

```powershell
# Build Core and publish Windows app
dotnet build src/Core/AntigravityCleaner.Core.csproj -c Release -p:TreatWarningsAsErrors=true
dotnet publish src/AntigravityCleaner.csproj -c Release -r win-x64 --self-contained false -p:TreatWarningsAsErrors=true -o out/app

# Run isolated suites serially (they share the inter-process apply mutex)
.\out\app\AntigravityCleaner.exe --self-test
dotnet run --project tests/Pressure.csproj -c Release
dotnet run --project tests/FaultSuite/FaultSuite.csproj -c Release
dotnet run --project tests/WinIntegration/WinIntegration.csproj -c Release -- --only d1,d2,d4 --real-recycle-bin --strict-known-defects

# Validate packaging manifest and privacy gate
python tools/package.py --check-only
```

### Linux (`x64` / `arm64`)

```bash
dotnet publish src/Cli/AntigravityCleaner.Cli.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:TreatWarningsAsErrors=true -o out/linux-x64
WORK=$(mktemp -d /tmp/agc-dev-XXXXXX)
mkdir -p "$WORK/home" "$WORK/cfg" "$WORK/data"
HOME="$WORK/home" XDG_CONFIG_HOME="$WORK/cfg" XDG_DATA_HOME="$WORK/data" ./out/linux-x64/antigravity-cleaner --self-test
rm -rf "$WORK"
```

## Contributing a macOS CLI Backend

`src/Core` is pure `net10.0` with isolated platform seams. If you use macOS and want to add official macOS CLI support (`osx-arm64` / `osx-x64`), implement the four platform partial files alongside the Linux backends:

- `src/Core/Perf/FastFs.Mac.cs` (`lstat` / `O_NOFOLLOW` / hardlink `st_nlink > 1` checks)
- `src/Core/Perf/FastProcess.Mac.cs` (process discovery & Antigravity Desktop / AGY CLI detection)
- `src/Core/SafeDeleter.Mac.cs` (macOS `~/.Trash` safe move with same-volume checks)
- `src/Core/SchedulerHelper.Mac.cs` (`launchd` `~/Library/LaunchAgents` plist registration)
- `src/Core/SelfTest.Mac.cs` + a `macos-latest` job in `.github/workflows/ci.yml`

## Packaging Manifest Note

If you add or rename files under `src/`, update the explicit `CODE` manifest in `tools/package.py` and confirm `python tools/package.py --check-only` exits `0`.

## Privacy Checklist

Before pushing any commit or opening a PR, verify that your diff contains **zero**:
- Local user paths, machine names, or real session UUIDs
- Generated files (`logs/`, `backups/`, `keep_ids.txt`, `state.json`, `*.db`, `*.exe`, `release/`)
