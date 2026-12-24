# Test Results — VSModToolkit

Last updated: `2026-12-24` (`feature/client-gui-interact` merged `8a97627`)

| Suite / Check | Result | Notes |
| :--- | :--- | :--- |
| Live `pre123` (`1.23.0-pre.3`) hidden desktop + GUI `interact` (`#26`, `f4f92b6`) | **`PASS`** (`31s`, `1920 × 1080`) | Isolated `CreateDesktopW` desktop (no window on active desktop) + CoreAudio/OpenAL mute. `confirm_character` → `confirmed: true`; cold-open `open_gui handbook game:pickaxe-copper` → `pageFound: true` (`item-pickaxe-copper`, `12338` pages); screenshot **`1,453,858` bytes** (Copper pickaxe Handbook page visually verified); `Crashes: 0, Target errors: 0, Background errors: 0`. |
| `scripts/test.ps1` / `crapper` (`#26`) | **`186/186` passed** (`0` failed, `0` skipped, `22–24s`) | `+6` test cases in `DebugBridgeTests.cs` (5 routing `[Theory]` + handler/mute/normalization assertions). `BuildSourceCode` CRAP `1.0` (`100%` cov). |
| `dryer` (`#26`) | Clean (`0` new dupes) | 1 pre-existing `1.00` dupe in `DebugBridgeSessionService.cs` (`InspectAsync`/`InteractAsync`, untouched). |
| `mutator --max-workers 2 --reuse-coverage` (`#26`) | **`3/3` killed (`100.0%`, `0` survived)** | `DebugBridgeSessionService.cs:572,580,590` (`WaitForBridgeReadyAsync`): `3` killed, `0` survived, `1` uncovered. `DebugBridgeModTemplate.cs`: `0` changed sites. `.metrics/` and `target/` removed. |
| Live `pre123` (`1.23.0-pre.3`) GUI `screenshot` (`25cfe8b`) | **`PASS`** (`27s`, `1920 × 1080`) | `EnumRenderStage.Done` captured full GUI/HUD (`1,530,342` bytes: chat, minimap, hotbar, bars, Customize Skin dialog); `Crashes: 0, Target errors: 0, Background errors: 0, Loaded mods: 4`. |
| `ub-mode` (`DebugBridgeModTemplate.cs`, `25cfe8b`) | Clean (`100.0%`) | `crapper` max CRAP **`3.0`** (`100%` cov), `dryer` `0` duplicates, `mutator` **`2/2` (`100.0%`, `0` survived)**. `.metrics/` and `target/` removed. |
| :--- | :--- | :--- |
| `scripts/build.ps1 -Configuration Debug` (`#25`) | Succeeded (`0` warnings, `0` errors) | Full solution build (`15` tools). |
| `scripts/test.ps1 -Configuration Debug` (offline, `#25`) | **`180/180` passed** (`0` failed, `0` skipped, `22s`) | `+5` targeted boundary/behavior tests across `StorageHygieneTests.cs` (`+3`) and `DebugBridgeTests.cs` (`+2`). |
| `mutator --max-workers 2 --mutate-all` (`#25`, Run 1) | `72/142` killed (`50.7%`, `31` uncovered, `35m30s`) | No `--no-restore` override. `DebugBridgeModTemplate.cs`: `2/2` (`100%`). `IDebugProcessLauncher.cs`: `15` killed, `2` Windows-equivalent. `DebugBridgeTools.cs`: `2` killed, `8` equivalent `ConfigureAwait(false)`. |
| `mutator --max-workers 2 --since-last-run` (`#25`, Run 2) | **`80/113` killed (`70.8%`, `17` uncovered, `14m43s`)** | `DebugBridgeSessionService.cs` + `StorageHygieneService.cs`. `PruneDirectories`/`PruneFiles`/`GetDirectorySizeSafe`/`BuildProtectedSet`/`IsProtected`/`WaitTicksAsync`/`GetLogs`/`LoadLiveDescriptor`/`NormalizeDir`/`ResolveTargetPort`/`ToActionResult` all **`100%`**. |
| `mutator --max-workers 2 --lines 257,449,583,624` (`#25`, Run 3) | **`6/6` killed (`100.0%`, `0` survived, `6m21s`)** | Killed all 4 remaining testable survivors in `DebugBridgeSessionService.cs` (`257` mp rollback `ClientLogReport`, `449` companion `isClientWindow: true`, `583` `Ok && ready`, `624` `dll && modinfo`). `.metrics/` and `target/` removed. |

### Unfixable / Equivalent Mutator Survivors (`#25` Proof Ledger — 39 Total)

| File | Line(s) | Mutation | Proof Why Unkillable / Equivalent |
| :--- | :--- | :--- | :--- |
| `DebugBridgeTools.cs` | `93, 97, 110, 114, 122, 127, 132, 140` (`8`) | `ConfigureAwait(false)` → `true` | xUnit/CLI/MCP run with `SynchronizationContext.Current == null`; both produce identical scheduling and return values. |
| `DebugBridgeSessionService.cs` | `193×2, 204×2, 212, 277, 350, 439, 533, 582, 588` (`11`) | `ConfigureAwait(false)` → `true` | Same: no `SynchronizationContext` in unit tests or headless stdio MCP host; mutation has zero observable effect. |
| `DebugBridgeSessionService.cs` | `59` (`1`) | `bool isZip = false` → `true` | Unconditionally overwritten inside `if (!string.IsNullOrWhiteSpace(request.ModPath))` before any read; dead initial value. |
| `DebugBridgeSessionService.cs` | `120` (`1`) | `bridgeError is not null \|\| bridgeDir is null` → `&&` | `EnsureBridgeModBuilt` always sets both `error != null` and returns `null` on failure, and both `error == null` and non-null path on success. |
| `DebugBridgeSessionService.cs` | `251` (`1`) | `if (mainPid > 0)` → `> 1` | `mainPid` is either `0` (not yet started) or a real OS / fake PID (`>= 1000`); `mainPid == 1` is unreachable in tests and invalid for VS on Windows. |
| `DebugBridgeSessionService.cs` | `394, 396` (`2`) | `Length: > 0` → `> 1` | Valid `GamePath` and `%APPDATA%` roots are always multi-character absolute paths (e.g. `C:\...`); length `1` cannot occur. |
| `DebugBridgeSessionService.cs` | `452×2` (`2`) | `if (desc.Pid > 0)` (`> -> >=`, `0 -> 1`) | Calling `TryCloseAndKill(0, ...)` is a safe no-op returning `true`, and `desc.Pid` is never `1` in tests or real Windows VS processes. |
| `DebugBridgeSessionService.cs` | `570×2` (`2`) | `UtcNow < deadline && !IsCancellationRequested` | Wait loop polls every `500ms` via `DateTime.UtcNow` clock; hitting exact tick equality (`<` vs `<=`) or relying on cancellation when `deadline` passes is non-deterministic in unit tests. |
| `DebugBridgeSessionService.cs` | `661, 662` (`2`) | `UseShellExecute = false` / `CreateNoWindow = true` | Passed to `FakeProcessLauncher` (never spawned on OS in unit tests) and ignored by Windows `CreateProcessW` P/Invoke (which sets `CREATE_NO_WINDOW` directly). |
| `DebugBridgeSessionService.cs` | `720` (`1`) | `File.Move(tmp, path, overwrite: true)` → `false` | `sessionId` embeds `yyyyMMdd_HHmmss` + 6-hex GUID suffix, so descriptor filenames are unique on creation; `overwrite: true` is defensive for retries. |
| `DebugBridgeSessionService.cs` | `759` (`1`) | `includeWarnings: true` → `false` | `AnalyzeLogsSafe` only feeds `DebugBridgeTools.FormatResult`, which prints crashes/errors/loaded mods and does not render warnings. |
| `StorageHygieneService.cs` | `31, 41, 55` (`3`) | `<= maxBytes` → `<` | Redundant outer early-returns: `PruneDirectories` / `PruneFiles` immediately re-check `if (currentBytes <= maxBytes) break;` before deleting anything, so observable result is identical. |
| `StorageHygieneService.cs` | `168, 169` (`2`) | `pid ?? 0` / `companionPid ?? 0` → `1` | On Windows, PID `1` does not exist so `IsProcessAliveById(1)` returns `false` (same as `0`). Kept `0` for Linux safety (`PID 1` = `init`). |
| `IDebugProcessLauncher.cs` | `40` (`1`) | `if (pid <= 0)` → `<` | On Windows, `Process.GetProcessById(0)` opens System Idle Process whose `.HasExited` throws and is caught → returns `false` (same as early return). |
| `IDebugProcessLauncher.cs` | `200` (`1`) | `if (pid <= 0)` (`0 -> 1`) | On Windows, PID `1` does not exist so `Process.GetProcessById(1)` throws `ArgumentException` → returns `true` (same as early return). |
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
