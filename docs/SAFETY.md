# Cleanup Scope, Safety Boundaries & Limitations

> Language: **English** · [简体中文](SAFETY.zh-CN.md)

| Area | How Antigravity Cleaner Handles It |
| --- | --- |
| **Main chats & related subchats** | Never assumes a file is removable just because its name looks similar, and protects any object still referenced by an active chat. While the parent chat exists, only finished subchats idle for at least `IdleDays` (default 7 days) are eligible. When the parent chat is gone, eligibility is based on the whole group's latest activity; groups under `IdleDays` stay opt-in via the manual review dialog. |
| **Activity, idle limits, pins & allowlist** | Default grace period is 7 days (configurable), evaluated from real activity evidence. Being idle alone is never enough: running, unknown-state, pinned, starred, archived, work-bearing, or `keep_ids.txt`-matched conversations are always protected. |
| **Desktop & AGY CLI mutual protection** | One unified engine scans and cleans each profile in isolation while reading the peer client's active conversation IDs (ignoring cross-client placeholder mirror rows) so cleaning one client never harms the other. An unrelated WAL file on the peer client does not freeze the entire batch. |
| **Caches, legacy folders & temporary scratch** | Only explicitly recognized cache types are cleaned (logins and cookies stay intact). Higher-risk optional categories (`legacy` folders, active/global `scratch`) are unchecked by default and excluded from automatic scheduled cleanup. |
| **Unknown identity, symlinks, junctions & hardlinks** | Any target whose identity, ownership, or root boundary cannot be verified is skipped or stops the batch. Symlinks, NTFS junctions, and multi-hardlink files (`nlink > 1`) are blocked; on Linux, cross-device trash moves are refused rather than falling back to `rm -rf`. |
| **Concurrent changes during cleanup** | Re-verifies batch scope before executing; file moves and index updates are checked separately. Partial failures never report full success and retain an interruption record + review flow when needed. A zero remaining counter is never treated as proof of deletion on its own. |
| **Scheduled cleanup (Auto-Clean)** | Off by default. When enabled, one native task (`AntigravityAutoCleaner` or `systemd --user` timer) quietly checks Desktop and AGY CLI in Recycle Bin / Trash mode, applying every safety guard. It never inherits manual early-delete confirmations, never force-kills a running client, and only alerts on real errors or interruption locks. |
| **Opening after an interrupted run** | Use **View last cleanup** to inspect what actually happened via read-only verification. Never manually delete protection markers to unlock buttons; acknowledging an interruption archives the record and rescans without resuming old deletions or restoring moved files. |

## Important Limitations

- Items moved to the Recycle Bin / Trash still occupy disk space until you empty the bin; permanent deletion cannot be restored from the bin.
- SQLite / Protobuf index backups cover summary metadata only — they are **not** backups of chat histories, uploads, or workspaces. File moves, SQLite updates, and auxiliary `.pb` updates are not a single cross-component atomic rollback transaction.
- Before restoring files manually, disable scheduled cleanup, quit the relevant Antigravity client, and back up your current state. Do not overwrite a newer index with an older backup. Rolling back to an older version of Antigravity Cleaner only reverts the binary, not cleaned data.
- "Selected" shows the estimated volume currently checked and eligible — not guaranteed freed space. Showing `0 B` does not mean unchecked or protected data was touched. Partial batches without per-item proof never play the success dissolve animation.
- Antigravity Cleaner is not a backup or cross-machine migration tool. Never attach local `logs/`, `backups/`, databases, `state.json`, or `keep_ids.txt` to public issues.
