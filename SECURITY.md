# Security Policy

## Supported Versions

| Version | Supported |
| --- | --- |
| `1.0.x` | Yes |
| `3.8.x–3.9.x` (pre-1.0) | Superseded by `1.0.0` |
| `< 3.8.0` | No |

## Scope

Because Antigravity Cleaner deletes local files and updates local SQLite/Protobuf indexes, we treat the following as high-priority security and data-safety issues:

- Path allowlist or root fence bypasses
- Symlink, NTFS junction, or multi-hardlink (`nlink > 1`) traversal or escape
- Unintended deletion of protected user artifacts (`worktrees`, `.user_uploaded`, unknown `brain/` files, `keep_ids.txt`, active or cross-client sessions)
- Index corruption or broken rollback behavior in `conversation_summaries.db` or `.pb` caches
- Command/argument injection in OS scheduler registration (`Windows Task Scheduler` or Linux `systemd --user`)

## Reporting a Vulnerability

Please report vulnerabilities privately using **GitHub Private Vulnerability Reporting**:

- https://github.com/confizhou666/antigravity-cleaner/security/advisories/new

Please include:

1. Target platform and version (`AntigravityCleaner --version` or `antigravity-cleaner --version`).
2. Minimal reproduction steps using **synthetic/isolated** directories only.
3. Expected vs. actual behavior.

> **Privacy reminder**: Never attach your real `~/.gemini/` files, `logs/`, `backups/`, `keep_ids.txt`, session UUIDs, chat titles, or personal filesystem paths to any public issue or pull request.
