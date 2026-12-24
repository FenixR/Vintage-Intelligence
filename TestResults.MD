# Test Results — VSModToolkit

Last updated: `2026-12-23` (`dev` post-`#22` merge, `c2b4c62`)

| Suite / Check | Result | Notes |
| :--- | :--- | :--- |
| `scripts/build.ps1 -Configuration Debug` | Succeeded (`0` warnings, `0` errors) | Full solution build. |
| `scripts/test.ps1 -Configuration Debug` (offline) | **`158/158` passed** (`0` failed, `0` skipped, `0` warnings) | Includes 9 new `#22` tests in `SandboxSmokeRunnerTests` (`ParseServerCommands`, client rejection, single/multi-command dispatch & dwell, bounded output truncation, `keepOpen` server/client/multiplayer/not-ready, `SmokeTools` formatting, `SystemSmokeProcessRunner` stdin + graceful/hard timeout). |
| Live `pre123` (`1.23.0-pre.3`) server smoke test (`#22`) | **`PASS` (`44.07s`, exit `0`)** | Scaffolded `task22live` content mod; `--serverCommands "/time set day; /stats" --commandWaitSeconds 2` executed both commands and captured output (`0` target errors, `0` crashes). |
| `crapper` (`src/VSModToolkit.Core/Smoke`, `SmokeTools.cs`) | All new helpers CRAP `< 10` | `ParseServerCommands`, `ShouldDwellForCommands`, `AppendBoundedCommandOutput`, `GetFileLengthSafe`, `TrySendAtomicStdinLine`, `TrySendAtomicServerStop`. |
| `dryer` (`src/VSModToolkit.Core/Smoke`, `SmokeTools.cs`) | Clean on changed code | Caught `ReadFileFromOffsetSafe` vs `ReadIncrementalLogChunkSafe` (`1.00`); deduplicated by reusing `SystemSmokeProcessRunner.ReadIncrementalLogChunkSafe`. |
| `mutator` (`SystemSmokeProcessRunner.cs`, changed lines) | **`4/4` killed (`100.0%`, `0` survived)** | `Run` (`2/2`), `TrySendAtomicStdinLine` (`2/2`). |
| `mutator` (`SmokeTools.cs`, changed lines) | **`2/3` killed** | Removed redundant ternary (`Count > 0 ? ... : null` → `parsedCommands`), eliminating the equivalent `> -> >=` mutant. |
| `mutator` (`SandboxSmokeRunnerService.cs`, changed lines) | `36/49` killed prior to final 3 boundary tests | Added tests killing real survivors (`ShouldDwellForCommands`, `AppendBoundedCommandOutput` 1-char prefix, multiplayer `KeepOpen && !milestoneReady`); 5 remaining mutants from prior run are equivalent (`Count > 0` empty list, overwritten `serverLogOffset = 0`, `waitSeconds > 0` non-negative elapsed, `trimmed.Length <= remaining` span slice, `remaining <= 0` when `sepLen == 2`). |
| Secret & hygiene scan (prior `dev`) | Clean (`0` secrets, `0` personal paths) | Author: `FNXR <17206779+FenixR@users.noreply.github.com>`. |
