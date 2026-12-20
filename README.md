<div align="center">

<a href="https://confizhou666.github.io/antigravity-cleaner/">
  <img src="docs/assets/logo.svg" width="116" height="116" alt="Antigravity Cleaner Logo">
</a>

<h1>Antigravity Cleaner</h1>

<p><strong>Safe, fast local storage cleanup for Google Antigravity Desktop &amp; AGY CLI.</strong><br>
Recycle Bin &amp; FreeDesktop Trash by default · Live <code>EN</code> / <code>中文</code> UI · Zero resident daemon.</p>

<p>
  <a href="https://confizhou666.github.io/antigravity-cleaner/">
    <img src="https://img.shields.io/badge/Official_Website-Visit_Now-FF5A1F?style=for-the-badge&logo=googlechrome&logoColor=white&labelColor=111114" alt="Official Website">
  </a>
  <a href="https://github.com/confizhou666/antigravity-cleaner/releases/latest">
    <img src="https://img.shields.io/github/v/release/confizhou666/antigravity-cleaner?style=for-the-badge&logo=github&color=22C55E&labelColor=111114" alt="Latest Release">
  </a>
  <a href="https://github.com/confizhou666/antigravity-cleaner/actions/workflows/ci.yml">
    <img src="https://img.shields.io/github/actions/workflow/status/confizhou666/antigravity-cleaner/ci.yml?branch=main&style=for-the-badge&logo=githubactions&logoColor=white&label=CI%20791%20Tests&labelColor=111114" alt="CI Status">
  </a>
  <a href="https://github.com/confizhou666/antigravity-cleaner/releases">
    <img src="https://img.shields.io/github/downloads/confizhou666/antigravity-cleaner/total?style=for-the-badge&logo=github&color=0EA5E9&labelColor=111114" alt="Downloads">
  </a>
  <a href="LICENSE">
    <img src="https://img.shields.io/badge/License-MIT-F59E0B?style=for-the-badge&logo=opensourceinitiative&logoColor=white&labelColor=111114" alt="MIT License">
  </a>
</p>

<p>
  <strong>English</strong> · <a href="README.zh-CN.md">简体中文</a>
</p>

<br>

<a href="https://confizhou666.github.io/antigravity-cleaner/">
  <img src="docs/assets/hero-showcase-en.png" width="900" alt="Antigravity Cleaner v3.9 Dual-Ink Dark and Light Interface">
</a>

<br><br>

<table>
  <tr>
    <td align="center" width="20%"><a href="#why-antigravity-cleaner"><b>01 · The Problem</b></a></td>
    <td align="center" width="20%"><a href="#in-place-particle-dissolve"><b>02 · Live Effect</b></a></td>
    <td align="center" width="20%"><a href="#built-for-real-safety"><b>03 · Capabilities</b></a></td>
    <td align="center" width="20%"><a href="#download--quick-start"><b>04 · Download</b></a></td>
    <td align="center" width="20%"><a href="#architecture--verification"><b>05 · Architecture</b></a></td>
  </tr>
</table>

</div>

---

## Why Antigravity Cleaner?

<table>
<tr>
<td width="56%">

Heavy use of **Google Antigravity Desktop** (`~/.gemini/antigravity`) and **AGY CLI** (`~/.gemini/antigravity-cli`) quietly piles up gigabytes of finished subagent chats, orphaned branches from deleted chats, Chromium caches, stale updater installers, and expired CLI logs.

Deleting folders manually breaks `conversation_summaries.db`, leaves protobuf caches (`agyhub_summaries_proto.pb` / `jetbox_summaries_proto.pb`) out of sync, or wipes active `worktrees` and cross-client sessions.

**Antigravity Cleaner** reads the real SQLite + protobuf indexes, enforces offline checks and symlink/hardlink fences, backs up indexes before edits, and sends removed files to your OS **Recycle Bin** or **FreeDesktop Trash** by default.

</td>
<td width="44%">

```mermaid
flowchart TB
    subgraph manual["Manual rm -rf ~/.gemini"]
        direction TB
        m1["Delete folders blindly"] --> m2["SQLite & .pb desync"]
        m2 --> m3["Risk losing worktrees / CLI chats"]
    end
    subgraph cleaner["Antigravity Cleaner"]
        direction TB
        c1["Offline & cross-client fence"] --> c2["Index backup + Trash move"]
        c2 --> c3["Atomic SQLite sync & audit"]
    end
```

</td>
</tr>
</table>

---

## In-Place Particle Dissolve

Verified cleaned rows dissolve right at their screen coordinates into zero-gravity pixels while the proportional storage bar contracts smoothly to the exact remaining protected bytes (and honors Windows **Reduce Motion** automatically).

<div align="center">
  <img src="docs/assets/demo-dissolve.svg" width="880" alt="In-place particle dissolve cleanup preview">
</div>

<p align="center">
  <sub>Interactive playground available on the <a href="https://confizhou666.github.io/antigravity-cleaner/#playground">official website</a>.</sub>
</p>

---

## Built for Real Safety

<table>
  <tr>
    <td width="33%" valign="top">
      <h3>Unified Desktop + AGY CLI</h3>
      One pure <code>.NET 10</code> core handles both <code>~/.gemini/antigravity</code> and <code>~/.gemini/antigravity-cli</code>. Instant precision rail switching in the title bar, plus cross-client active ID protection so cleaning one never breaks the other.
    </td>
    <td width="33%" valign="top">
      <h3>Predictable 7-Day Rule</h3>
      Finished subagents and whole-group orphaned branches idle for ≥ 7 days (configurable) are cleaned automatically. Recently removed groups (&lt; 7d) stay opt-in via a left-rail review prompt.
    </td>
    <td width="33%" valign="top">
      <h3>Trash-First &amp; Link Fences</h3>
      Moves targets to Windows Recycle Bin or FreeDesktop Trash 1.0 by default. Blocks symlinks, NTFS junctions, and multi-hardlink (<code>nlink &gt; 1</code>) targets; refuses cross-device Linux trash instead of falling back to <code>rm -rf</code>.
    </td>
  </tr>
  <tr>
    <td width="33%" valign="top">
      <h3>Hard-Protected User Work</h3>
      Never auto-deletes running clients, pinned/starred/archived chats, non-empty <code>worktrees</code>, <code>.user_uploaded</code>, <code>scratch</code> (opt-in), unknown files in <code>brain/</code>, <code>conversations_precompact</code>, or <code>keep_ids.txt</code>.
    </td>
    <td width="33%" valign="top">
      <h3>Dual-Ink UI · Live EN / 中文</h3>
      Anodized dark &amp; warm-paper light themes using native Windows typography (zero third-party font blobs). Hot-swap English / Simplified Chinese in the title bar without restarting or rescanning.
    </td>
    <td width="33%" valign="top">
      <h3>Zero Resident Daemon</h3>
      Optional auto-clean uses native OS schedulers — Windows Task Scheduler (<code>AntigravityAutoCleaner</code>) or Linux <code>systemd --user</code> timer. Zero tray RAM, zero popups on success, error-only throttled alerts.
    </td>
  </tr>
</table>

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
2. Switch between **Desktop** and **AGY CLI** in the title bar rail when both clients are installed.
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
├── AntigravityCleaner.csproj Windows x64 WPF + CLI (Dual-Ink UI, live EN/中文)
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
