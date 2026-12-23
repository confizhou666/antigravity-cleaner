<div align="center">

<img src="docs/assets/logo.svg" width="96" height="96" alt="Antigravity Cleaner logo">

<h1>Antigravity Cleaner</h1>

<p><strong>Get back the disk space Google Antigravity quietly eats &mdash; without breaking your chat history.</strong></p>

<p>Free &amp; open source · Desktop + AGY CLI · Windows GUI / Linux CLI · Everything goes to the Recycle Bin first</p>

<p>
  <a href="https://github.com/confizhou666/antigravity-cleaner/releases/latest"><img src="https://img.shields.io/github/v/release/confizhou666/antigravity-cleaner?style=flat-square&color=22C55E" alt="Latest release"></a>
  <a href="https://github.com/confizhou666/antigravity-cleaner/releases"><img src="https://img.shields.io/github/downloads/confizhou666/antigravity-cleaner/total?style=flat-square&color=0EA5E9" alt="Downloads"></a>
  <a href="https://github.com/confizhou666/antigravity-cleaner/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/confizhou666/antigravity-cleaner/ci.yml?branch=main&style=flat-square&label=CI" alt="CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-F59E0B?style=flat-square" alt="MIT"></a>
</p>

<p>
  <a href="#try-it-in-30-seconds"><b>Try it (read-only)</b></a> ·
  <a href="#is-it-safe"><b>Is it safe?</b></a> ·
  <a href="https://confizhou666.github.io/antigravity-cleaner/">Website</a> ·
  <a href="README.zh-CN.md">简体中文</a>
</p>

<img src="docs/assets/hero-showcase-en.png" width="860" alt="Antigravity Cleaner main window showing reclaimable space by category, in dark and light themes">

</div>

---

## The problem

If you use Google Antigravity Desktop or the AGY CLI every day, `~/.gemini/` keeps growing:

- finished **subagent** conversations you will never open again
- **orphaned branches** left behind after you delete a chat
- Chromium / Electron **caches** and old **updater installers**
- expired **CLI logs** and free pages inside SQLite databases

You *could* delete folders by hand &mdash; but Antigravity tracks your chats in `conversation_summaries.db` plus protobuf caches. Delete the wrong folder and the index goes out of sync, chats break, or a `worktree` you were still using is gone.

**Antigravity Cleaner reads those same indexes, works out what is really safe to remove, and moves it to the Recycle Bin.** Nothing is permanently deleted unless you empty the bin yourself.

## Try it in 30 seconds

1. Download `AntigravityCleaner-<ver>-win-x64-standalone.zip` from [**Releases**](https://github.com/confizhou666/antigravity-cleaner/releases/latest) &mdash; no .NET install needed.
2. Unzip and run `AntigravityCleaner.exe`. **The first scan is read-only**: it deletes nothing and installs nothing, it just shows how much space each category takes.
3. Want to clean? Quit Antigravity, click **Review**, confirm. Files go to the Recycle Bin.

Prefer a terminal? `AntigravityCleaner.exe --dry-run --json` prints the same read-only preview. On Linux, see [the CLI section](#linux-x64--arm64-cli).

> [!NOTE]
> The exe is not code-signed yet, so Windows SmartScreen may show "Windows protected your PC". Click **More info &rarr; Run anyway**, check the zip against `SHA256SUMS.txt`, or [build it from source](#build-from-source).

## Is it safe?

| Guarantee | What it means |
| --- | --- |
| **Read-only first** | Scans and previews never modify anything. |
| **Recycle Bin by default** | Cleaned files go to the Windows Recycle Bin or Linux Trash, so you can restore them. SQLite indexes are backed up before any edit. |
| **Your work is off-limits** | Running clients, pinned / starred / archived chats, non-empty `worktrees`, uploaded files, `scratch` and unknown files in `brain/` are always protected. |
| **7-day grace period** | Only finished subagents and orphaned branches idle for 7+ days (configurable) are cleaned automatically. Newer ones need your explicit OK. |
| **No dangerous shortcuts** | Refuses symlinks, junctions and hard-linked files, and never falls back to `rm -rf`. |
| **Verifiable builds** | Release binaries are built from this public source by GitHub Actions and shipped with `SHA256SUMS.txt`. 791 automated tests run on every release. |

Details: [Safety boundaries](docs/SAFETY.md) · [How to restore files](docs/QUICKSTART.md)

## Features

- **Desktop + AGY CLI in one tool** &mdash; switch in the title bar; cleaning one never breaks sessions the other is using.
- **Windows and Linux** &mdash; Windows x64 GUI + CLI, Linux x64 / arm64 single-file CLI.
- **English / 中文** &mdash; switch the UI language instantly, no restart.
- **Optional scheduled cleanup** &mdash; uses Windows Task Scheduler or a `systemd --user` timer. No tray icon, no background process, no popups unless something goes wrong.
- **Dark and light themes**, respects Windows *Reduce Motion*.

---

## Download & Quick Start

All release binaries are built cleanly from public source on GitHub Actions (`windows-latest` & `ubuntu-latest`) and published with unified `SHA256SUMS.txt` on [**GitHub Releases**](https://github.com/confizhou666/antigravity-cleaner/releases/latest).

| Platform | Release Archive | Runtime Needed |
| --- | --- | --- |
| **Windows x64 (Standalone)** | `AntigravityCleaner-<ver>-win-x64-standalone.zip` | None (self-contained GUI + CLI) |
| **Windows x64 (Compact, ~1.6 MB)** | `AntigravityCleaner-<ver>-win-x64.zip` | [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) |
| **Linux x64 (Single-File CLI)** | `antigravity-cleaner-<ver>-linux-x64.tar.gz` | None (self-contained binary) |
| **Linux arm64 (Single-File CLI)** | `antigravity-cleaner-<ver>-linux-arm64.tar.gz` | None (self-contained binary) |

### Windows (GUI + CLI)

1. Unzip to any writable folder and launch `AntigravityCleaner.exe` (first scan is strictly read-only — no files deleted, no scheduled task installed).
2. If both are installed, switch between **Desktop** and **AGY CLI** in the title bar.
3. Quit the target client, review selected categories, click **Review**, and confirm.

```powershell
# Read-only JSON preview (Desktop or AGY CLI)
.\AntigravityCleaner.exe --dry-run --json
.\AntigravityCleaner.exe --profile cli --dry-run --json

# Execute cleanup (Recycle Bin by default)
.\AntigravityCleaner.exe --profile cli --apply

# Read-only integrity audit & built-in isolated self-test
.\AntigravityCleaner.exe --audit
.\AntigravityCleaner.exe --self-test
```

### Linux (`x64` / `arm64` CLI)

```bash
tar -xzf antigravity-cleaner-*-linux-x64.tar.gz
chmod +x ./antigravity-cleaner

# Read-only preview & Trash-first cleanup
./antigravity-cleaner --profile cli --dry-run --json
./antigravity-cleaner --profile cli --apply

# Optional: register quiet systemd --user timer (every 7 days, Trash mode)
./antigravity-cleaner --install-task --interval-days 7 --idle-days 7 --recycle-bin
```

<details>
<summary>Verify SHA-256 checksums</summary>

```powershell
# Windows
Get-FileHash .\AntigravityCleaner-*-win-x64*.zip -Algorithm SHA256
```

```bash
# Linux
sha256sum -c SHA256SUMS.txt --ignore-missing
```

</details>

---

## Architecture & Verification

```text
src/
├── Core/                     Pure net10.0 engine (0 UI dependencies)
│   ├── CleanerEngine.cs      Unified scan, policy, index sync & verification
│   ├── CliRunner.cs          Shared Windows / Linux CLI command router
│   ├── Perf/                 Win32 native handles & Linux statx / /proc backends
│   ├── SafeDeleter.*.cs      Windows Recycle Bin & Linux FreeDesktop Trash 1.0
│   └── SchedulerHelper.*.cs  Windows Task Scheduler & Linux systemd --user
├── AntigravityCleaner.csproj Windows x64 WPF + CLI (dark/light UI, live EN/中文)
└── Cli/                      Linux x64 / arm64 standalone single-file CLI
```

Every commit and release tag passes **791 automated tests** with `-p:TreatWarningsAsErrors=true`:

- **Windows (620 PASS)**: `--self-test` (162) · `Pressure` 10k-session stress suite (19) · `FaultSuite` crash/rollback/dual-client suite (165) · `WinIntegration` real Recycle Bin, NTFS junctions, Task Scheduler & bilingual 100%–150% DPI UI matrix (274)
- **Linux (171 PASS)**: native `ext4` `--self-test` covering POSIX symlinks, `link(2)` hardlinks, `statx`, FreeDesktop Trash + `.trashinfo` + cross-device refusal, `/proc` classification & `systemd --user` parser

### Build from Source

Requires [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0):

```powershell
dotnet publish src/AntigravityCleaner.csproj -c Release -r win-x64 --self-contained false -p:TreatWarningsAsErrors=true -o publish/win-x64
dotnet publish src/Cli/AntigravityCleaner.Cli.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:TreatWarningsAsErrors=true -o publish/linux-x64
```

> **Platform scope**: Windows (`x64`) and Linux (`x64` / `arm64`) are natively tested and supported. Because `src/Core` is pure `net10.0`, macOS CLI PRs from Mac users are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md).

---

## Documentation & Community

- [Official Website](https://confizhou666.github.io/antigravity-cleaner/) · [简体中文 README](README.zh-CN.md)
- [Quick Start & Recovery](docs/QUICKSTART.md) · [Safety Boundaries](docs/SAFETY.md)
- [Build Guide](docs/BUILD.md) · [Test & Verification Runbook](docs/TEST_VERIFICATION_RUNBOOK.md)
- [Changelog](CHANGELOG.md) · [Contributing](CONTRIBUTING.md) · [Security Policy](SECURITY.md)
- [MIT License](LICENSE) · [Third-Party Notices](THIRD_PARTY_NOTICES.md)

<div align="center">
  <br>
  <sub>Independent community open-source project; not affiliated with Google. Never attach local <code>logs/</code>, <code>backups/</code>, <code>keep_ids.txt</code>, or unredacted previews to public issues.</sub>
</div>
