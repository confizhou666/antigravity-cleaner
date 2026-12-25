# Changelog

> Language: **English** · [简体中文](CHANGELOG.zh-CN.md)

## 1.0.0

First stable public release (consolidating and renumbering the pre-1.0 internal `3.6.2–3.9.0` series into a clean SemVer `1.0.0` baseline).

- **Windows per-user Setup installer (`AntigravityCleaner-1.0.0-Setup.exe`)**: One-click Inno Setup installer with bundled .NET 10 runtime (~60 MB), automatic Windows UI language detection (`zh-CN` / `en-US`), writable-directory validation, `AppMutex` protection against interrupting active cleanups, crisp 256px v3 wizard artwork, Start Menu integration, and clean uninstall that preserves `keep_ids.txt`, settings, logs, and index backups while removing only its own scheduled task.
- **Compressed standalone single-file portable build (~63 MB)**: Enabled single-file bundle compression (`EnableCompressionInSingleFile=true`), complete Windows PE file metadata (`Copyright`, `Company`, `Product`), bilingual root `README.md` + `docs/QUICKSTART*.md`, and accurate self-contained runtime disclosures in `THIRD_PARTY_NOTICES.md`.
- **Bilingual CLI (`--lang en|zh`) & GUI version polish**: CLI `--help`, usage errors, confirmation prompts, and scan summaries now follow the OS language automatically (overridable via `--lang en|zh`). Added a subtle dynamic `v1.0.0` version indicator to the WPF title bar and a non-blocking startup warning if launched from a read-only folder.
- **Refined brand & Slate-Sapphire landing site**: Shipped the silky v3 Antigravity spectrum dissolve logo (7-layer `app.ico` including `128×128`), Slate-Obsidian + Antigravity Sapphire interactive GitHub Pages site with one-click installer/portable download cards, and unified bilingual documentation.

## 3.9.0 (pre-1.0)

- **Dual-Ink surface craft & precision Desktop / AGY CLI rail switcher**: Kept the cardless Dual-Ink layout while replacing the old title-bar switch with a recessed rail, elevated thumb, 5px signal-orange active dot, and `Monitor` / `Terminal` vector icons. Upgraded the dark surface to an anodized obsidian aluminum sheen and the light surface to a warm architectural paper tone, refined the recessed proportional storage bar, added a 2px signal-orange left rail for recently removed groups, subtle row dividers, and a `Ctrl+F` search keycap.
- **Open-source landing site & visual refresh**: Launched the interactive GitHub Pages website (featuring live `EN / 中文`, Dark / Light toggles, and an in-browser in-place particle dissolve playground), bespoke vector logo, studio dark + light showcase graphics, and bilingual documentation.

## 3.8.0

- **Native Linux CLI (`linux-x64` / `linux-arm64`)**: Extracted `src/Core` into a pure `net10.0` library with zero UI dependencies and added the standalone `antigravity-cleaner` Linux CLI featuring POSIX `statx` symlink/hardlink guards, case-sensitive path fences, `/proc` process detection, FreeDesktop Trash 1.0 atomic moves (with cross-device refusal), XDG directory support, and rootless `systemd --user` timers.
- **Live `EN / 中文` WPF UI switching**: Automatically follows the Windows display language on first launch and switches instantly from the title bar without restarting or rescanning, backed by 147 bilingual/DPI layout regression checks.
- **Faster scans & instant profile switching**: Single-pass browser cache scanning, 8 MB content-hash cap, concurrent peer active-ID checks, per-profile parse caches, and background CLI pre-warming cut cold Desktop scans by over 2x and enable zero-flicker `Desktop ↔ AGY CLI` switching.
- **Open-source compliance & CI**: Released under MIT with native Windows typography (zero bundled third-party fonts) and automated Windows + Linux CI & Release workflows.

## 3.7.0

- Unified Desktop and AGY CLI in one window with title-bar profile switching and per-profile manifests and Keep lists.
- Unified 7-day default idle rule (configurable) for both finished subchats and orphaned branches whose parent chat is gone, with opt-in early cleanup for recently removed groups.
- Added `--profile cli` covering expired `cli-*.log` / crash logs and system-only orphaned `brain/<uuid>` folders while preserving `conversations_precompact` and peer-active sessions.
- Single scheduled task covers both profiles in Recycle Bin mode, defers quietly while either client is running, and pauses automatically if either profile hits an interruption lock.

## 3.6.2

- **Automatic completion on verified batches**: Clean runs no longer require manual acknowledgement when targets, paths, and indexes all verify cleanly; unrelated unreadable data no longer freezes the whole run, while true partial failures and locks keep full recovery protection.
- **In-place particle dissolve**: Verified cleaned rows shatter into rising zero-gravity pixels right at their screen coordinates while the storage bar contracts smoothly to remaining protected bytes (honoring Windows *Reduce Motion*).
- **Clean consecutive runs**: Starting a new cleanup clears the previous completion banner automatically.
