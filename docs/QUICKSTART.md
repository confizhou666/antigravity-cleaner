# Antigravity Cleaner 1.0.0

> Language: **English** · [简体中文](QUICKSTART.zh-CN.md)

**Quick Start & Recovery Guide for Windows x64 (GUI + CLI) and Linux x64 / arm64 (CLI)**

Safe local storage cleanup for **Google Antigravity Desktop** and **AGY CLI**. Independent community open-source project (MIT License), not affiliated with Google. The Windows UI supports instant **English / 中文** switching (automatically follows your Windows display language on first launch).

## 1. First Launch (Read-Only by Default)

Install via `AntigravityCleaner-1.0.0-Setup.exe` (recommended — installs per-user into `%LOCALAPPDATA%\Programs\Antigravity Cleaner`, no .NET install needed), or unzip the release archive to any writable folder (do not extract into `Program Files`) and launch `AntigravityCleaner.exe`. The first scan is **strictly read-only**: it deletes nothing and installs no scheduled task.

- **Migrating from an older portable copy**: Copy your previous `keep_ids.txt` into the new folder to preserve manual keep rules; if Auto-Clean was enabled before, click **Auto-Clean → Use this copy** to update the task path.

- **Desktop / AGY CLI switcher**: When both clients are detected locally, the title bar shows a `Desktop / AGY CLI` rail switcher. Manual cleanup always operates only on the active client profile.
- **Selected size**: Shows the estimated volume currently checked for cleanup — not already freed disk space. Left-side checkboxes define the cleanup scope; right-side search and category filters only filter the display (hidden checked items remain in scope).
- **Keep tab**: Lists every protected main chat, kept subchat, and manual allowlist rule along with the exact reason it is protected (running client, pinned/starred/archived, work files or uploads, `keep_ids.txt`, or active on the peer client).

## 2. Unified 7-Day Grace Period (Configurable)

- **Parent chat still exists**: Finished subagent chats with no work files and no protection flags that have been idle for at least `IdleDays` (default 7 days) are selected automatically.
- **Parent chat removed (orphaned branches)**: Measured by the group's latest activity timestamp. Whole groups idle for at least `IdleDays` with no work files or protection flags are selected automatically (and covered by scheduled cleanup in Recycle Bin mode). If any member in the group is protected, the entire group is kept.
- **Recently removed chats (under `IdleDays`)**: Unchecked by default. Click **Review now** to inspect them grouped by removed parent chat:
  - Check a group if you know you just deleted it and want to clean it early;
  - Click **Skip for now** to hide it for the current session;
  - Click **Always keep** to add a persistent rule to `keep_ids.txt` (reversible anytime under **Keep → Manual rules**).
- **AGY CLI targets**: Also covers expired `cli-*.log` / crash logs and due orphaned `brain/<uuid>` directories containing only `.system_generated` (no user files or uploads), while always preserving `conversations_precompact`.

## 3. Running Cleanup & Restoring Files

1. Review the checked categories and click **Review**. Optional categories that may contain personal work (such as legacy directories or `scratch`) are unchecked by default.
2. Quit the target Antigravity client before cleaning conversations — Antigravity Cleaner never force-kills a running client.
3. **Recycle Bin / FreeDesktop Trash is the default**: Cleaned items can be restored until you empty the bin (note that items in the bin still occupy disk space). Permanent deletion only happens if you explicitly switch the mode.
4. Before editing indexes, Antigravity Cleaner backs up `conversation_summaries.db` and the corresponding `.pb` cache, then runs a read-only post-cleanup verification pass on the batch targets.

| Notice | Recommended Action |
| --- | --- |
| Target client is running | Save your work, quit the client cleanly, then click **Rescan**. |
| Index unreadable / limited scan | Related conversations are automatically protected; quit the client and rescan, or inspect the log. |
| "Last cleanup did not finish" | Click **View last cleanup** to inspect remaining items, then click **Acknowledge & resume** (archives the record and rescans; never resumes old deletions). |

> **How to restore**: Disable scheduled cleanup first, quit Antigravity, and restore files directly from the Windows Recycle Bin (or Linux Trash). Index backups cover only summary index files — not chat payloads, uploads, or worktrees — so do not overwrite a newer index blindly.

## 4. Optional Scheduled Cleanup (Off by Default)

Click **Auto-Clean** in the UI to toggle the native Windows Scheduled Task (`AntigravityAutoCleaner`), or use `--install-task` on Linux (`systemd --user` timer):

- A single scheduled task quietly checks both **Desktop** and **AGY CLI** on your chosen interval (default every 7 days).
- Uses Recycle Bin / Trash mode by default and only cleans due idle subchats, due work-free orphaned branches, safe caches, and expired logs.
- Never force-closes a running client, uses zero resident tray RAM, and only notifies on real errors or interruption locks.

## 5. CLI Quick Reference

> In Windows PowerShell, pipe GUI-subsystem CLI commands to `| Out-Host` (or `| Out-String`) so PowerShell waits synchronously for completion and sets `$LASTEXITCODE`. Pass `--lang en` or `--lang zh` to override the automatic OS language detection.

```powershell
# Read-only JSON preview (Desktop default, or AGY CLI)
.\AntigravityCleaner.exe --dry-run --json | Out-Host
.\AntigravityCleaner.exe --profile cli --dry-run --json | Out-Host

# Execute cleanup (Recycle Bin by default)
.\AntigravityCleaner.exe --profile cli --apply | Out-Host

# Read-only integrity audit, interruption check, help, or version
.\AntigravityCleaner.exe --audit | Out-Host
.\AntigravityCleaner.exe --inspect-interrupted | Out-Host
.\AntigravityCleaner.exe --help --lang en | Out-Host
.\AntigravityCleaner.exe --version | Out-Host
```

```bash
# Linux CLI (x64 / arm64) supports the same commands plus systemd --user scheduling
./antigravity-cleaner --profile cli --dry-run --json
./antigravity-cleaner --profile cli --apply
./antigravity-cleaner --install-task --interval-days 7 --idle-days 7 --recycle-bin
./antigravity-cleaner --self-test
```

> Never attach local `logs/`, `backups/`, `keep_ids.txt`, `state.json`, or unredacted previews to public GitHub issues.

## 6. Build from Source

See [BUILD.md](BUILD.md) and [TEST_VERIFICATION_RUNBOOK.md](TEST_VERIFICATION_RUNBOOK.md). The Windows app uses the native Windows font stack with zero bundled third-party font files. Licensed under the [MIT License](../LICENSE); third-party attributions are in [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md).
