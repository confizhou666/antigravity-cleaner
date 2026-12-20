## Summary

<!-- Briefly describe what this PR changes and why. -->

## Verification

- [ ] Built with `-p:TreatWarningsAsErrors=true` (0 warnings, 0 errors)
- [ ] Ran relevant isolated test suites (`--self-test` / `Pressure` / `FaultSuite` / `WinIntegration` / Linux `--self-test`)
- [ ] Ran `python tools/package.py --check-only` (updated `tools/package.py` if files under `src/` changed)
- [ ] Verified diff contains no personal paths, real session UUIDs, logs, backups, or third-party font binaries
- [ ] Did not run destructive tests against real `~/.gemini/` data or real OS scheduled tasks
