# Antigravity Cleaner 3.9.0 Test & Verification Runbook

> Language: **English** · [简体中文](TEST_VERIFICATION_RUNBOOK.zh-CN.md)

This runbook documents how to reproduce all 791 automated security, concurrency, fault-injection, native OS integration, bilingual WPF UI, Linux POSIX, and performance verification checks in **fully isolated temporary directories**.

> **Safety boundary**: Every suite runs exclusively inside disposable synthetic directories. Never point destructive tests at your real `~/.gemini/`, `AppData`, `LocalAppData`, or real OS scheduled tasks.

## 1. Prerequisites

- Windows 10 / 11 (x64, NTFS) for Windows suites; Linux (`ext4`) for native POSIX self-test
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Optional: local offline NuGet cache via `--source "$env:USERPROFILE\.nuget\packages"`

## 2. Exit Code Contract

| Exit Code | Meaning |
| ---: | :--- |
| `0` | All cases passed with zero failures and zero skips (`WinIntegration` under `--strict-known-defects` with no known defects) |
| `1` | One or more tests failed (or a known defect was hit under `--strict-known-defects`) |
| `4` | Skipped checks (`SKIP > 0`, e.g., `--real-recycle-bin` omitted or NTFS junction creation unavailable); CI must never treat exit `4` as pass |

## 3. Running Verification Suites

> Multiple suites share the inter-process cleanup mutex — run them **serially**.

### 3.1 Release Publish & Built-In Self-Test (`--self-test`, 162 tests)

```powershell
dotnet publish src/AntigravityCleaner.csproj -c Release -r win-x64 --self-contained false -p:TreatWarningsAsErrors=true -p:UseSharedCompilation=false -o out/app
.\out\app\AntigravityCleaner.exe --version
.\out\app\AntigravityCleaner.exe --self-test
```

### 3.2 Concurrency & 10k-Session Pressure Suite (`Pressure`, 19 tests)

```powershell
dotnet build tests/Pressure.csproj -c Release -p:TreatWarningsAsErrors=true -o out/pressure
.\out\pressure\Pressure.exe
```

### 3.3 Fault Injection & Dual-Client Safety Suite (`FaultSuite`, 165 tests)

Covers hardlink/junction/filesystem failures, SQLite rollback & `.pb` sync, concurrency & interruption locks, Desktop/AGY CLI mutual protection, CLI orphaned `brain/` boundaries, unified 7-day idle/missing rules, and 10 safety invariants:

```powershell
dotnet build tests/FaultSuite/FaultSuite.csproj -c Release -p:TreatWarningsAsErrors=true -o out/fault
.\out\fault\FaultSuite.exe
```

### 3.4 Windows Native Integration, Scheduler & Bilingual UI Matrix (`WinIntegration`, 274 tests)

```powershell
dotnet build tests/WinIntegration/WinIntegration.csproj -c Release -p:TreatWarningsAsErrors=true -o out/winint
# Full strict run (moves only unique synthetic test files to the Recycle Bin; never empties your bin):
.\out\winint\WinIntegration.exe --only d1,d2,d4 --real-recycle-bin --strict-known-defects
# Verify omitting --real-recycle-bin exits with code 4:
.\out\winint\WinIntegration.exe --only d1
```

### 3.5 Packaging Manifest & Privacy Gate (`tools/package.py`)

```powershell
python tools/package.py --check-only
```

### 3.6 Native Linux CLI Self-Test (`antigravity-cleaner --self-test`, 171 tests)

```bash
dotnet publish src/Cli/AntigravityCleaner.Cli.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:TreatWarningsAsErrors=true -o out/linux-x64
mkdir -p /tmp/agc-test/home /tmp/agc-test/cfg /tmp/agc-test/data
HOME=/tmp/agc-test/home XDG_CONFIG_HOME=/tmp/agc-test/cfg XDG_DATA_HOME=/tmp/agc-test/data ./out/linux-x64/antigravity-cleaner --self-test
```

### 3.7 Optional: Paired Performance Benchmark (`PerfBench`)

```powershell
dotnet build tests/PerfBench/PerfBench.csproj -c Release -p:TreatWarningsAsErrors=true -o out/perf
.\out\perf\PerfBench.exe --scales 10000 --runs 5 --include-ui --data-dir "<abs_temp_dir>"
```

## 4. Privacy & Security Reminder

- This repository and its test suites contain zero local databases, real conversation UUIDs, personal paths, allowlists, logs, or backups.
- Never attach local `logs/`, `backups/`, `keep_ids.txt`, or `state.json` to public issues or pull requests.
