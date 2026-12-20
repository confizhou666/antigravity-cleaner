<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/banner-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="docs/assets/banner-light.svg">
    <img alt="Antigravity Cleaner — Local storage cleanup for Google Antigravity Desktop and AGY CLI" src="docs/assets/banner-dark.svg" width="100%">
  </picture>
</p>

<p align="center">
  <a href="https://github.com/confizhou666/antigravity-cleaner/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/confizhou666/antigravity-cleaner/ci.yml?branch=main&style=flat-square&label=CI&color=FF5A1F&labelColor=1A1A1A" alt="CI Status"></a>
  <a href="https://github.com/confizhou666/antigravity-cleaner/releases/latest"><img src="https://img.shields.io/github/v/release/confizhou666/antigravity-cleaner?style=flat-square&label=Release&color=1A1A1A&labelColor=1A1A1A" alt="Latest Release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-1A1A1A?style=flat-square&labelColor=1A1A1A" alt="MIT License"></a>
  <img src="https://img.shields.io/badge/Platforms-Windows%20x64%20%C2%B7%20Linux%20x64%2Farm64-1A1A1A?style=flat-square&labelColor=1A1A1A" alt="Platforms">
</p>

<p align="center">
  <strong>English</strong> · <a href="README.zh-CN.md">简体中文</a>
  &nbsp;&nbsp;|&nbsp;&nbsp;
  <a href="#download--quick-start">Download</a> · <a href="#what-gets-cleaned-vs-protected">Safety Rules</a> · <a href="#cli-reference">CLI</a> · <a href="#architecture--verification">Architecture</a> · <a href="#build-from-source">Build</a>
</p>

<br>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/home-en-dark.png">
    <source media="(prefers-color-scheme: light)" srcset="docs/screenshots/home-en-light.png">
    <img alt="Antigravity Cleaner Windows Interface" src="docs/screenshots/home-en-dark.png" width="880">
  </picture>
</p>

<p align="center">
  <sub>Windows WPF interface — adapts automatically to GitHub Light / Dark mode · Live <code>EN</code> / <code>中文</code> switching without rescanning</sub>
</p>

<details>
<summary>Preview alternate theme and Chinese interface</summary>
<br>
<table>
  <tr>
    <td><img src="docs/screenshots/home-en-light.png" alt="English Light Theme"></td>
    <td><img src="docs/screenshots/home-zh-dark.png" alt="Chinese Dark Theme"></td>
  </tr>
</table>
</details>

---

## Why This Exists

Heavy use of **Google Antigravity Desktop** (`~/.gemini/antigravity`) and **AGY CLI** (`~/.gemini/antigravity-cli`) leaves behind finished subagent chats, orphaned branches whose parent thread was deleted, Chromium/Electron caches, old updater installers, and stale CLI logs — easily reaching several gigabytes.

Deleting directories manually can desynchronize `conversation_summaries.db` and protobuf caches (`agyhub_summaries_proto.pb` / `jetbox_summaries_proto.pb`), wipe active git `worktrees` or uploads, or break sessions shared with the other client.

**Antigravity Cleaner** inspects the real SQLite + protobuf indexes, enforces offline checks and symlink/hardlink fences, backs up indexes before edits, and moves removed items to your OS **Recycle Bin** or **FreeDesktop Trash** by default.

---

## What Gets Cleaned vs. Protected

| Category | Default Handling | Notes |
|---|---|---|
| **Idle subagent chats** | Clean after **7 days** idle (configurable) | Only finished subagents with zero work files and zero protection flags. |
| **Orphaned branches** | Clean after **7 days** idle (configurable) | Evaluated by whole-group activity; if any sibling is protected, the whole group stays. Recently removed groups (< 7 days) remain opt-in. |
| **App & browser caches** | Clean safely | Keeps logins, cookies, and site data intact. |
| **Logs, crash dumps & old updaters** | Clean expired | Covers Desktop stale locks/installers and AGY CLI `cli-*.log` / crash logs. |
| **Orphaned CLI `brain/<uuid>`** | Clean when due & system-only | Only directories containing solely `.system_generated` (plus empty `.user_uploaded`/`scratch`) with zero cross-client references. |
| **Active / pinned / starred / archived chats** | **Always protected** | Never touched automatically; visible under the **Keep** tab with exact reason. |
| **User work artifacts** | **Always protected** | Non-empty `worktrees`, `.user_uploaded`, `scratch` (opt-in only), unknown user files in `brain/`, `sidecar_data`, `plugin_data`, `browser_recordings`, `chapter_titles`, `conversations_precompact`. |
| **Cross-client sessions & `keep_ids.txt`** | **Always protected** | Desktop and AGY CLI inspect each other's active IDs so cleaning one never breaks the other; unrelated WAL files never freeze cleanup. |

---

## Download & Quick Start

Prebuilt binaries with verified `SHA256SUMS.txt` are published automatically on [**GitHub Releases**](https://github.com/confizhou666/antigravity-cleaner/releases/latest).

| Platform | Package | Runtime Needed |
|---|---|---|
| **Windows x64 (Standalone)** | `AntigravityCleaner-<ver>-win-x64-standalone.zip` | None (self-contained GUI + CLI) |
| **Windows x64 (Compact, ~1.6 MB)** | `AntigravityCleaner-<ver>-win-x64.zip` | [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) |
| **Linux x64 (CLI)** | `antigravity-cleaner-<ver>-linux-x64.tar.gz` | None (self-contained single file) |
| **Linux arm64 (CLI)** | `antigravity-cleaner-<ver>-linux-arm64.tar.gz` | None (self-contained single file) |

### Windows

1. Unzip into any writable folder and run `AntigravityCleaner.exe`. The first scan is strictly read-only — nothing is deleted and no scheduled task is created.
2. Switch between **Desktop** and **AGY CLI** in the title bar when both clients are present (instant snapshot switching, zero rescan flicker).
3. Close the target Antigravity client, review selected categories, click **Review**, and confirm.

### Linux (`x64` / `arm64`)

```bash
tar -xzf antigravity-cleaner-*-linux-x64.tar.gz
chmod +x ./antigravity-cleaner

# Read-only preview (Desktop by default, or AGY CLI)
./antigravity-cleaner --dry-run --json
./antigravity-cleaner --profile cli --dry-run --json

# Apply cleanup (moves to FreeDesktop Trash 1.0 by default)
./antigravity-cleaner --profile cli --apply

# Optional: register a quiet systemd --user timer (every 7 days, Trash mode)
./antigravity-cleaner --install-task --interval-days 7 --idle-days 7 --recycle-bin
```

<details>
<summary>Verify download checksums (SHA-256)</summary>

```powershell
# Windows (PowerShell)
Get-FileHash .\AntigravityCleaner-*-win-x64*.zip -Algorithm SHA256
```

```bash
# Linux
sha256sum -c SHA256SUMS.txt --ignore-missing
```

</details>

---

## CLI Reference

Both Windows (`AntigravityCleaner.exe`) and Linux (`antigravity-cleaner`) share the same command runner (`src/Core/CliRunner.cs`):

```text
--profile desktop|cli       Select target client (default: desktop)
--dry-run [--json]          Read-only scan and JSON/text preview
--apply [--yes]             Execute cleanup (Recycle Bin / FreeDesktop Trash by default)
--idle-days <N>             Override idle threshold in days (default: 7)
--audit                     Read-only SQLite + disk storage integrity audit
--inspect-interrupted       Inspect any paused interruption record without modifying files
--install-task              Register native scheduler (Windows Task Scheduler / systemd --user)
--uninstall-task            Remove native scheduler entry
--self-test                 Run isolated security & OS boundary self-test suite
--version                   Print version string
```

---

## Safety Guarantees

| Layer | Mechanism |
|---|---|
| **Offline enforcement** | Probes running processes via Win32 Toolhelp (`Windows`) or `/proc` (`Linux`) plus client lockfiles before touching sessions or databases. Never force-kills a running client. |
| **Path & link fences** | Strict allowlist of Antigravity subdirectories only; blocks symlinks, NTFS junctions, and multi-hardlink (`nlink > 1`) targets via Win32 native handles (`Windows`) and `statx` + architecture-accurate `O_NOFOLLOW` (`Linux`). |
| **Trash-first semantics** | Defaults to OS Recycle Bin / FreeDesktop Trash 1.0 (`.trashinfo` + atomic same-device move). On Linux, cross-device trash moves are rejected safely instead of silently falling back to permanent deletion. |
| **Index backup & rollback** | Backs up `conversation_summaries.db` and `.pb` summary files before edits, updates SQLite inside a single transaction, and performs post-run verification limited to the current batch. |
| **Zero background bloat** | Optional auto-clean uses native OS schedulers (`AntigravityAutoCleaner` on Windows, `systemd --user` on Linux) — zero tray process, zero popups on success, error-only throttled alerts. |

See [docs/SAFETY.md](docs/SAFETY.md) for full safety boundaries and recovery steps.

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
├── AntigravityCleaner.csproj Windows x64 WPF + CLI (native Windows fonts, live EN/中文)
└── Cli/                      Linux x64 / arm64 standalone single-file CLI
```

Every commit to `main` and every release tag is verified on GitHub Actions (`windows-latest` + `ubuntu-latest`) with `-p:TreatWarningsAsErrors=true`:

- **Windows (620 tests)**: `--self-test` (162) · `Pressure` 10k-session stress suite (19) · `FaultSuite` crash/rollback/dual-client suite (165) · `WinIntegration` real Recycle Bin, NTFS junctions, Task Scheduler & bilingual 100%–150% DPI UI matrix (274)
- **Linux (171 tests)**: native `ext4` `--self-test` covering POSIX symlinks, `link(2)` hardlinks, `statx`, FreeDesktop Trash + `.trashinfo` + cross-device refusal, `/proc` classification, and `systemd --user` unit parsing

> **Platform scope**: Windows (`x64`) and Linux (`x64` / `arm64`) are actively tested and supported. Because `src/Core` is pure `net10.0`, macOS CLI contributions from Mac maintainers are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md).

---

## Build from Source

Requires [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Zero third-party font binaries or proprietary blobs are required.

```powershell
# Windows WPF + CLI (framework-dependent)
dotnet publish src/AntigravityCleaner.csproj -c Release -r win-x64 --self-contained false -p:TreatWarningsAsErrors=true -o publish/win-x64

# Linux x64 single-file CLI (can be cross-published from Windows or Linux)
dotnet publish src/Cli/AntigravityCleaner.Cli.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:TreatWarningsAsErrors=true -o publish/linux-x64
```

Full build and isolated verification instructions: [docs/BUILD.md](docs/BUILD.md) · [docs/TEST_VERIFICATION_RUNBOOK.md](docs/TEST_VERIFICATION_RUNBOOK.md).

---

## Documentation & License

- [简体中文文档 (README.zh-CN.md)](README.zh-CN.md) · [Quick Start & Recovery](docs/QUICKSTART.md)
- [Safety Boundaries](docs/SAFETY.md) · [Changelog](CHANGELOG.md)
- [Contributing](CONTRIBUTING.md) · [Security Policy](SECURITY.md)
- [MIT License](LICENSE) · [Third-Party Notices](THIRD_PARTY_NOTICES.md)

<sub>Independent community open-source project; not affiliated with Google. Never attach local <code>logs/</code>, <code>backups/</code>, <code>keep_ids.txt</code>, or unredacted previews to public issues.</sub>
