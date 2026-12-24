# Test Results — VSModToolkit

Last updated: `2026-12-23` (`dev` post-`#21` merge, `2663bcf` + `082f465`)

| Suite / Check | Result | Notes |
| :--- | :--- | :--- |
| `scripts/build.ps1` (Debug) | Succeeded (`0` warnings, `0` errors) | Full solution build. |
| `dotnet test VSModToolkit.slnx --no-restore` (Debug, offline) | **`145/145` passed** (`0` failed, `0` skipped, `0` warnings) | Includes `#21` `clientsettings.json` existence-only pre-check tests in `SandboxSmokeRunnerTests` (`[Theory]` `client`/`multiplayer`) and `MergedAssetExportTests` (`missing` + `present`). |
| `mutator` (`SandboxSmokeRunnerService.cs`, lines `46,47,139-156`) | **`5/5` killed (`100.0%`, `0` survived, `0` uncovered)** | `BuildClientAuthRequiredMessage` `1/1`, `RunSmokeTest` pre-check `4/4` (`2663bcf`). |
| `mutator` (`MergedAssetExportService.cs`, lines `364-385`) | **`9/9` killed (`100.0%`, `0` survived, `0` uncovered)** | `ExportRuntime` pre-check `9/9` after killing 3 initial survivors (`082f465`). |
| `crapper` (`SandboxSmokeRunnerService.cs` + `MergedAssetExportService.cs`) | New helpers `CC=1`, `CRAP=1.0`; `ExportRuntime` `CC=4`, `CRAP=6.0` | All changed/added methods under CRAP `10`. |
| `dryer` (changed C# files) | Clean on changed lines | Collapsed `score=1.00` missing-session test dup into `[Theory]`; remaining hits pre-existing. |
| `SkillMarkdown_MeetsFrontmatterAndWordBudgetRules` | `4/4` passed | Prior `b72390b` run (unchanged in `#21`). |
| Secret & hygiene scan (all 75 commits + `HEAD`) | Clean (`0` secrets, `0` personal paths, `0` stray/temp files) | Author rewritten to `FNXR <17206779+FenixR@users.noreply.github.com>`. |
