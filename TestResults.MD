# Test Results — VSModToolkit

Last updated: `2026-12-23` (`feature/in-game-phase3-screenshots` `1033afa`, `#24` on top of `dev` `3d18cfc`)

| Suite / Check | Result | Notes |
| :--- | :--- | :--- |
| `scripts/build.ps1 -Configuration Debug` | Succeeded (`0` warnings, `0` errors) | Full solution build (`15` tools). |
| `scripts/test.ps1 -Configuration Debug` (offline, `#24`) | **`175/175` passed** (`0` failed, `0` skipped, `0` warnings) | Includes `+4` screenshot unit tests in `DebugBridgeTests` (total `17` tests), `McpAndCliParityTests` (`15` tools), and `SkillAndPluginPackagingTests`. |
| `scripts/publish.ps1` + `agy plugin validate --strict` (`#24`) | Succeeded (`findings: []`) | `mcpServers: 1`, `skills: 4`. |
| Live `pre123` (`1.23.0-pre.3`, `net10.0`) & `v121` (`1.21.6`, `net8.0`) bridge (`#24`) | **`PASS`** | Updated `VSModToolkitBridge` compiled cleanly (`System.Func` + `capi.Event.RegisterRenderer` fixes), booted, rejected `screenshot` on headless server, stopped (`0` crashes, `0` errors). Live GUI client PNG capture pending re-auth of `sandbox/client-data`. |
| `crapper` / `dryer` (`ub-mode-gate`, `#24`) | Clean | `CaptureScreenshotAsync` CRAP `7.9`, `ResolveAndValidateScreenshotPath` `100%` covered, `DebugSession` `100%` covered, `0` new duplicates (`.metrics/` and `target/` removed). |
| Live `v121` (`1.21.6`, `net8.0`) debug session (`#23`) | **`PASS`** (`16s` boot) | Bridge mod compiled first try; `status`/`exec`/`inspect`/`wait_ticks`/`logs`/`stop` OK, `0` crashes/errors; bad item code surfaced `InvalidOperationException` + stack trace without crashing session. |
| Live `pre123` (`1.23.0-pre.3`, `net10.0`) debug session (`#23`) | **`PASS`** (`26s` + `34s` mod runs) | Non-blocking `start`, `status`, `exec`, `inspect` (`world`, `weather`, `block`, `entities`), `probe_tooltip` (`game:pickaxe-copper`), `interact` (`set_block`, `spawn_item`), `wait_ticks`, `logs`, `stop` (`Loaded mods: 5` with scaffolded `dbglivemod`); `0` crashes/errors, `0` orphan processes. |
| Live `pre123` `mode="client"` auth check (`#23`) | Fast-fail (`<5s`) | Returned `Client sandbox session expired or requires sign-in.` cleanly with `0` crashes/artifacts (cached session expired). |
| `crapper` / `dryer` (`#23`) | Clean on duplicates | Eliminated `IsPidAlive` duplicate by reusing `SystemDebugProcessLauncher.IsProcessAliveById`. |
| `mutator` (`IDebugBridgeHttpClient.cs`, `#23`) | **`1/1` killed (`100.0%`, `0` survived)** | `ParseResponse` `100%`; `SendAsync` exercised live on `v121` & `pre123`. |
| `mutator` (`DebugBridgeTools.cs`, `--max-workers 2`, `#23`) | `1/9` killed (`8` equivalent `ConfigureAwait`) | Added `waitMs == 0` assertion to kill real `L105` survivor (`3` uncovered parameter defaults `L42,L46,L48`). **Follow-up:** run full `mutator` pass after `#24` completes in a fresh session. |
| Secret & hygiene scan (prior `dev`) | Clean (`0` secrets, `0` personal paths) | Author: `FNXR <17206779+FenixR@users.noreply.github.com>`. |
