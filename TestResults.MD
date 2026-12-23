# Test Results — VSModToolkit

Last updated: `2026-12-23` (post-history rewrite & `v0.1.0` release)

| Suite / Check | Result | Notes |
| :--- | :--- | :--- |
| `.\scripts\test.ps1` (Debug, offline) | `140/140` passed (`0` failed, `0` skipped, `10s`) | Includes `SkillAndPluginPackagingTests` with `moddb/` & `Specs.MD` paths |
| `dryer` (`tests/VSModToolkit.Tests/SkillAndPluginPackagingTests.cs`) | Clean (`No duplicate candidates found.`) | Ran during `/ub-mode` gate on `chore/repo-prep-fnxr-moddb` (`403420d`) |
| Secret & hygiene scan (all 75 commits + `HEAD`) | Clean (`0` secrets, `0` personal paths, `0` stray/temp files) | Author rewritten to `FNXR <17206779+FenixR@users.noreply.github.com>` |
| Pre-existing warning | `xUnit2029` on `ModPackagerTests.cs:226` | Minor non-blocking cleanup |
