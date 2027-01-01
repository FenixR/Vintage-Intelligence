# Vintage Story Modding Toolkit (`VSModToolkit`) — Design Specification

**Date:** 2026-12-31  
**Target Runtime:** `.NET 10.0` (`net10.0`; cross-TFM bridge/dumper support for `net8.0` / VS `1.21.x`)  
**Version / Tools:** `v0.4.0` (`16` MCP/CLI tools)  
**Status:** Active (`[Current]` contract)

---

## Purpose
Build a **portable, free non-commercial toolkit** (`.NET 10` `Core` + `MCP` + `CLI` + 4 cross-harness skills + mod templates) that makes LLM-assisted **creating, maintaining, and porting** of Vintage Story mods predictable, engine-accurate, and verifiable in-game across **Vintage Story 1.21.6 (`net8.0`), 1.22.8 (stable, `net10.0`), and 1.23.0 (preview, `net10.0`)**—from asset overrides and JSON patches up to custom C# DLLs (Harmony, Protobuf networking, Cairo GUIs/shaders) running alongside multi-mod packs.

---

## Non-Goals
- Replacing Blockbench or VS Model Creator for 3D shape/texture authoring.
- Replacing Simple VS Manager for downloading or managing modlists.
- Modifying live player worlds or production `Data` folders.
- Hosting or redistributing remote copies of copyrighted game files.

---

## Stack & Architecture

### Solution Layout (`VSModToolkit.slnx`)
- `src/VSModToolkit.Core` (`.NET 10` class library): domain logic, SQLite caching, `System.Reflection.Metadata`, `ICSharpCode.Decompiler`, `Newtonsoft.Json` relaxed parser, and `[McpServerToolType]` / `[McpServerTool]` tool classes.
- `src/VSModToolkit.MCP` (`.NET 10` stdio MCP host): `ModelContextProtocol` stdio server loading tools from `VSModToolkit.Core`; all logging routed strictly to `stderr`.
- `src/VSModToolkit.CLI` (`.NET 10` executable `vsmod`): reflection-driven CLI mirroring every `[McpServerTool]` in `VSModToolkit.Core` (`list-tools`, `<tool> --help`, `--args "{...}"` and `--param value` camelCase binding) with zero manual per-tool wiring.
- `tests/VSModToolkit.Tests`: `xUnit` + `FsCheck.Xunit` unit, integration, and property-based tests.
- `skills/`: 4 progressive cross-harness `SKILL.md` routers (`modding-vintage-story` `<200w`, `authoring-vs-json-assets` `<500w`, `building-vs-code-mods` `<500w`, `porting-and-debugging-vs-mods` `<500w`) + 7 `references/*.md` guides.
- `templates/`: embedded Tier 1–6 mod scaffolds (`theme`, `content`, `code`).

### 16-Tool Catalog `[Current]`
- **Install & Index:** `vs_list_installs`, `vs_register_install`, `vs_search_assets`, `vs_read_asset`, `vs_search_api`, `vs_decompile_type`
- **Author & Validate:** `vs_scaffold_mod`, `vs_validate_mod`, `vs_simulate_patches`
- **Runtime & Porting:** `vs_run_smoke_test`, `vs_analyze_logs`, `vs_diff_versions`
- **Export, Package & Debug:** `vs_export_merged_assets` (`server`/`client`/`static`/`diff`), `vs_package_mod` (root-allowlist atomic release `.zip`), `vs_debug_session` (loopback `VSModToolkitBridge`, persistent `worldName`, `screenshot`, optional `ffmpeg` `record`, camera/window controls, gameplay actions), `vs_audit_clone_parity` (client-side 5-category clone-parity audit with `LoadHeldItemModelMatrix` held-item transforms, `{bakeLevel}` `1..4`, and `BlockTextureAtlas` fallback)

### Guardrail Services `[Current]`
- `StorageHygieneService`: `500 MB` cap across `cache/` and `sandbox/` (evicts oldest `runs/*` → `dumper-cache/*` → `debug-bridge-cache/*` → `cache/*.db`; protects `installs.json`, `clientsettings.json`, and active debug sessions).
- `NetworkContractScanner`: detects `NET-CHANNEL-SIDE`, `NET-PROTO-CLIENT-TYPE`, `NET-PROTO-NO-MEMBERS`, and `NET-REQUIRED-ON-MISMATCH`.
- `SystemDebugProcessLauncher`: Windows `CreateProcessW` with `bInheritHandles=false` so detached VS children never hang piped CLI/MCP stdio handles.
- `CrossProcessGuards` (`CrossProcessFileLock` + `ClientProfileQueue`): serializes shared build caches (`debug-bridge-cache`, `dumper-cache`) and SQLite cache rebuilds (`<path>.lock`), and queues concurrent `client`/`multiplayer` runs against `sandbox/client-data/` via PID/expiry-backed FIFO leases (`sandbox/client-locks/`).

### 6-Tier Vintage Story Modding Ladder (`1.23.0-rc.1` Binary Audit)

| Tier | Category | Verified Engine Entry Points | Failure Modes Toolkit Prevents |
| :--- | :--- | :--- | :--- |
| **1** | **Theme / Asset Overrides** | `Vintagestory.API.Common.ModInfo` (`Type: Theme`, `ModID` `[a-z0-9]+`), `assets/<domain>/<category>/`, `assets/<modid>/compatibility/<otherModId>/` (`ModSystemCompatibilityLoader`) | Invalid `ModID` casing/hyphens; wrong domain override path; broken texture/lang keys. |
| **2** | **JSON Patching** | `assets/<modid>/patches/*.json` → `VSEssentials` `Vintagestory.ServerMods.NoObf.ModJsonPatchLoader` (`JsonPatch`: `Op` in `add\|addeach\|remove\|replace\|copy\|move`, `File`, `FromPath`, `Path`, `DependsOn`: `[{modid, invert}]`, `Enabled`, `Side`, `Condition`: `{When, IsValue, useValue}`, `Value`) | Missing `file` property; patching expanded variants instead of raw source JSON; brittle array indices conflicting with modpack load order. |
| **3** | **Content JSON & 1.23 Data** | `variantgroups`, `*byType` (first-match wins), 7 recipe folders (`grid`, `smithing`, `clayforming`, `knapping`, `barrel`, `cooking`, `alloy`), `worldgen/`, `TagRegistry` (locked post-recipe load), 1.23 `AbilityAsset` (`assets/game/abilities`) & `StateTreeAsset` (`assets/survival/statetrees`) | Unreachable `*byType` wildcard placed after `"*"`; invalid polymorphic `$type` name; omitted domain in 1.23 entity multiply codes; combinatorial variant explosion. |
| **4** | **C# Code Mods (`.NET 10`)** | `ModSystem` (`ShouldLoad`, `ExecuteOrder`, `StartPre`, `Start`, `AssetsLoaded`, `AssetsFinalize`, `StartClientSide`, `StartServerSide`, `Dispose`), `Block`, `Item`, `BlockBehavior`, `CollectibleBehavior`, `BlockEntity`, `BlockEntityBehavior`, `EntityBehavior`, `ITreeAttribute`, `ModCompilationContext` (raw `.cs` or precompiled `net10.0` `.dll`) | Registering shared classes in `StartServerSide` instead of `Start`; omitting `<Private>false</Private>` on `VintagestoryAPI.dll`; leaking static state across singleplayer world reloads. |
| **5** | **Networking, GUI & Shaders** | `INetworkAPI.RegisterChannel` + `[ProtoContract]` (`protobuf-net.dll`), `GuiDialog`/`GuiComposer` (`cairo-sharp.dll`), `ITesselatorAPI`/`MeshData`, `IRenderer`/`IShaderProgram` | **1.23 strict side-loading crash** from referencing `ICoreClientAPI`/Cairo/OpenTK in server-loaded assemblies; 1.23 `BinarySpanReader`/`FromBytes` changes; `shade: false` shape rendering fix. |
| **6** | **Harmony & Modpack Interop** | `Lib/0Harmony.dll` (`v2.4.2.0`), `[HarmonyPatch]`, `Harmony.PatchAll`/`UnpatchAll` | Missing `harmony.UnpatchAll(Mod.Info.ModID)` in `Dispose()` causing duplicate patches on world reload; unguarded client patches crashing dedicated servers; modpack method collisions. |

### Version Compatibility Matrix (`1.22.8` Stable ↔ `1.23.0` Preview)

| Dimension | VS `1.22.8` (Stable) | VS `1.23.0-rc.1` (Preview) | Toolkit Strategy |
| :--- | :--- | :--- | :--- |
| **Runtime & TFM** | `.NET 10` (`net10.0`) | `.NET 10` (`net10.0`) | Unified `net10.0` target; legacy `1.21.6` (`net8.0`) verified for cross-TFM bridge/dumper compile and diffing. |
| **Side Loading** | Lenient | **Strict side isolation** | Static IL/metadata reference scanner flags client-only namespaces reachable from server/universal entry points (`BR-05`). |
| **Armor & Wearables** | Pre-overhaul `ItemWearable` | Overhauled armor parts, custom plates & stitching recipes | Porting auditor flags `itemtypes/wearable/*` patches, armor grid recipes, and `ItemWearable` subclasses. |
| **Entity Multiply** | Implicit `game:` fallback | Defaults `requiresNearbyEntityCodes` / `spawnEntityCodes` to entity domain | Static JSON validator warns whenever entity multiply codes omit an explicit `<domain>:` prefix. |
| **1.23 Data Assets** | N/A | `AbilityAsset` & `StateTreeAsset` (`$type` polymorphism) | API indexer extracts all concrete `*Definition` subclasses directly from the active install's DLLs. |
| **Shapes & Binary IO** | Legacy `shade: false` / `BinaryReader` / `NatFloat` | Truly unshaded `shade: false`; `BinarySpanReader`; `INatFloat` (`TransitionableProperties`) | Porting engine highlights `shade: false`, `FromBytes` overrides, and `FieldRef` type mismatches (`PORT-123-TRANSITION-INATFLOAT`). |

---

## Constraints
- **Dual Non-Commercial License:** Code/tests/scripts = PolyForm Noncommercial 1.0.0; docs/skills/templates/assets/manifests = CC BY-NC-SA 4.0, plus an explicit Anego Studios SIA / ModDB Hosting Permission clause in `LICENSE`.
- **Zero Redistributed Game Files & Zero Hardcoded Local Paths:** Never commit `VintagestoryAPI.dll`, vanilla assets, `.db` caches, or hardcoded local drive paths. Game installs live in `%LOCALAPPDATA%\VSModToolkit\installs.json` (overridable via `VSMODTOOLKIT_HOME`).
- **Pure MCP `stdout`:** All diagnostics and queue-wait notices MUST route to `stderr` so `stdout` stays pure JSON-RPC.
- **Secret Hygiene:** `clientsettings.json` is existence-checked only — never read, print, copy, or log contents.
- **Public Plugin Hygiene:** Published `skills/`, `moddb/`, `README.md`, and `plugin.json` contain zero personal tool names or local paths; `skills/` stay within word caps (`<200w` router, `<500w` specialist).

---

## Acceptance Criteria
- **BR-01** `[Current]`: WHEN no install is configured, tools SHALL resolve `%LOCALAPPDATA%\VSModToolkit\installs.json` (overridable via `VSMODTOOLKIT_HOME`) and `VINTAGE_STORY` env var, emitting registration guidance with zero hardcoded paths.
- **BR-02** `[Current]`: WHEN parsing JSON with unquoted keys, `//` or `/* */` comments, or trailing commas, `RelaxedJsonParser` (`Newtonsoft.Json`) SHALL parse cleanly without false syntax errors.
- **BR-03** `[Current]`: WHEN any search returns `0` matches, the tool SHALL report searched scope and nearest fuzzy suggestions rather than empty output.
- **BR-04** `[Current]`: WHEN a `[McpServerTool]` method is added in `VSModToolkit.Core`, `VSModToolkit.CLI` SHALL automatically expose and invoke it via reflection with zero manual CLI wiring (`16` tools verified).
- **BR-05** `[Current]`: WHEN validating a `Universal` or `Server` C# mod `.dll`, IF server-reachable code references `Vintagestory.API.Client`, `Cairo`, or `OpenTK`, `vs_validate_mod` SHALL emit `1.23-SIDE-VIOLATION` (allowlisting shared `INetworkChannel`; isolate client-only code via `[MethodImpl(MethodImplOptions.NoInlining)]` or client-only `ModSystem`).
- **BR-06** `[Current]`: WHEN validating `*byType` objects, IF an earlier wildcard matches a superset of a later key, `vs_validate_mod` SHALL emit `UNREACHABLE-BYTYPE-BRANCH`.
- **BR-07** `[Current]`: WHEN executing smoke tests, debug sessions, or client exports, `SandboxSmokeRunner` / `DebugBridgeSessionService` / `MergedAssetExportService` SHALL enforce isolated `--dataPath` and `--logPath` under `sandbox/`, reject live production `Data` paths, and use an **existence-only** check on `clientsettings.json` (never read, print, copy, or log contents).
- **BR-08** `[Current]`: WHEN `vs_run_smoke_test` or `vs_debug_session` is invoked in `server` mode on a `"side": "Client"` mod, it SHALL refuse silent pass and direct to `mode: "client"` or `"multiplayer"`.
- **BR-09** `[Current]`: WHEN a target VS version is not registered locally, porting/validation tools SHALL apply built-in static `1.22.8 <-> 1.23.0` rules and clearly note live binary diff awaits `vs_register_install`.
- **BR-10** `[Current]`: WHEN publishing bundled skills in `skills/`, the router skill SHALL stay `<200` words and each specialist skill SHALL stay `<500` words with zero personal tool names or hardcoded local paths.
- **BR-11** `[Current]`: WHEN running `vs_debug_session`, the bridge SHALL bind strictly to `127.0.0.1` with a CSPRNG bearer token, watchdog auto-stop, optional persistent `worldName` reuse with singleplayer `EnumExitMode.SoftExit` save-on-quit, and detached `bInheritHandles=false` launch on Windows; `action: "screenshot"` and `action: "record"` SHALL refuse `mode: "server"`, validate `.png` / `.mp4` / `.webm` + protected paths, route strictly to `ClientPort`, and return path/dimensions/bytes only (never base64-inline media).
  - `EARS-11.1`: `action: "screenshot"` and `action: "record"` SHALL hook `EnumRenderStage.Done` (not `AfterFinalComposition`) so captures include full GUI/HUD overlays, chat, hotbar, tooltips, and dialogs. `action: "record"` SHALL require optional `ffmpeg` (`PATH` or `VSMOD_FFMPEG_PATH`), fail fast if missing, scale output via `scale=trunc(min(<maxWidth>\,iw)/2)*2:trunc(ow/a/2)*2` (default `fps: 8`, `maxWidth: 1280`), and delete partial outputs on encode failure.
  - `EARS-11.2`: Client `action: "interact"` SHALL support `list_guis`, `close_guis`, `confirm_character`, `open_gui` (triggering lazy handbook registration, stripping `game:` prefixes to match `PageCodeForStack`, and awaiting async page loading), `trigger_hotkey`, `set_camera_mode` (`mode`/`distance`/`zoom` via `Tppcameradistance`+`targetCameraDistance`, `fovDegrees` on `1.23+`, `yaw`/`pitch` via `mouseYaw`/`mousePitch`, `offsetX/Y/Z` via `CameraOffset`), `set_window_size` (`ClientMain.Platform` → `ScreenManager` fallback, clamped `256..3840` × `240..2160`, subject to VS `600x400` min), `break_block`, `insert_slot` (`IBlockEntityContainer` + reflection `Inventory` fallback), `move_slot`, `craft_grid` (`InventoryGeneric` sink slot), `interact_entity`, `attack_entity`, `set_active_slot`, `interact_block`, `held_interact` (`face`/`hitX/Y/Z`/`callStop`), `teleport`, `look_at`, `read_gui` (non-button texts + buttons), `click_button`, and `set_block_entity_attr` (recursive dotted-path `persistedKeys`/`droppedKeys`). `interact:set_block` SHALL fail fast in `mode: "client"` with a persistence hint.
  - `EARS-11.3`: `action: "inspect"` SHALL support `container` (slots + attributes), `recipes` (`grid` with `resolvedIngredients` reflection fallback + `barrel` via `RecipeRegistrySystem.BarrelRecipes`), `block` render metadata (`drawType`, `shape`, `climateColorMap`, `seasonColorMap`, `vertexFlags`, client `tintColorHex` via `Block.GetColor`), and `codes` (`query`, `domain`, `kind`, `limit`) over live `_api.World.Items`/`Blocks`; `CreateItemStack` errors SHALL append up to 5 `Did you mean:` runtime code suggestions.
  - `EARS-11.4`: Cross-version bridge compatibility SHALL use reflection for `GuiComposer` element dictionaries (`interactiveElements`/`staticElements`) so both `net8.0` (`1.21.6`) and `net10.0` (`1.22.8`/`1.23.0`) compile cleanly.
  - `EARS-11.5`: `set_block_entity_attr` SHALL preserve existing `IAttribute` numeric types (`IntAttribute`/`LongAttribute`/`FloatAttribute`/`DoubleAttribute`) when merging, default new integers fitting `int` to `SetInt` and new floats to `SetFloat`, and validate actual persisted value equality (`TreeValueMatches`) when classifying `persistedKeys` vs `droppedKeys`.
  - `EARS-11.6`: `look_at` SHALL follow VS camera convention (`pitch = Math.PI - Math.Atan2(dy, horiz)`, so `> π` looks down); `read_gui` SHALL extract `GuiElementRichtext` `Components` (`DisplayText`/`Text`) and scan both `interactiveElements` and `staticElements` (deduped by key).
- **BR-12** `[Current]`: WHEN packaging with `vs_package_mod`, output SHALL apply a strict root allowlist (`modinfo.json`, `modicon.png`, `assets/`, root `*.dll`, optional `*.pdb`, `LICENSE*`/`README*`) while excluding dev files, stray scripts, and game DLLs, verify root `modinfo.json`, write atomically, and refuse protected VS/OS directories.
- **BR-13** `[Current]`: WHEN exporting with `vs_export_merged_assets`, output SHALL live outside the 500 MB `cache/`+`sandbox/` cap (default `<cwd>/merged-assets/<worldKey>/`), require `_manifest.json` before wiping non-empty directories, and support `mode: "diff"`.
- **BR-14** `[Current]`: WHEN launching a Windows Vintage Story client via `vs_debug_session`, the launcher SHALL isolate the window on a `CreateDesktopW` hidden desktop by default (opt-out via `VSMOD_HIDDEN_DESKTOP=0`), mute spawned-PID audio via CoreAudio `ISimpleAudioVolume` plus in-mod OpenAL `MasterSoundLevel = 0f` (restored on `Dispose()`), and avoid `HWND_BOTTOM` occlusion during screenshot capture.
- **BR-15** `[Current]`: WHEN multiple concurrent testing sessions target `sandbox/client-data/` (`client` or `multiplayer` smoke tests, debug sessions, or client exports), `ClientProfileQueue` SHALL serialize access via a cross-process FIFO lease queue under `sandbox/client-locks/` (`VSMOD_CLIENT_QUEUE_WAIT_SECONDS`, default `600s`), emit LLM-facing wait notices to `stderr` (keeping MCP `stdout` pure JSON-RPC), append wait duration notes to tool summaries via `InvariantCulture`, auto-recover dead-PID/expired leases, and transfer debug-session ownership to spawned VS PID(s) until `stop`/exit/expiry. Shared bridge/dumper builds and SQLite cache rebuilds SHALL serialize via `CrossProcessFileLock` (`<path>.lock`).
- **BR-16** `[Current]`: WHEN `vs_debug_session` executes `held_interact`, `wait_ticks`, `exec`, or `start`:
  - `EARS-16.1`: `held_interact` with `holdDurationMs > 0` SHALL run asynchronously via tick listener, drive `InWorldMouseButton.Right` + `UsingBeginMS` so the client loop steps and sends `StopHeldItemUse` itself (`gameDriven: true`, `serverSynced: true`), use `const int` constants for `1.21.6` `EnumHandInteractNw` compatibility, clear empty slots (`StackSize <= 0`), and restore mouse state on stop/error/timeout.
  - `EARS-16.2`: `multiplayer` sessions SHALL auto-op the connected client by default (`autoOpClient: true`); explicit `side: "server"` on client-only `interact` kinds SHALL fail fast with an actionable hint.
  - `EARS-16.3`: `exec` on server console SHALL guard player-only commands (`/gamemode`, `/entity spawn`) against console `NullReferenceException`; `wait_ticks` SHALL auto-scale timeout (`15s–120s`, `timeoutMs` override) and include `ticksElapsed` on timeout; `start` early-exit summaries SHALL include up to `600` chars of `First error:` plus the first `at ` stack frame.
- **BR-17** `[Current]`: WHEN validating, porting, or packaging mods:
  - `EARS-17.1`: `vs_validate_mod` SHALL emit `MOD-STRAY-SCRIPT` (Warning) for `.py`/`.pyc`/`.ps1`/`.sh`/`.bat`/`.cmd` files, and `vs_package_mod` SHALL exclude those extensions from release `.zip` archives.
  - `EARS-17.2`: `TryBuildCsproj` in both `ModValidatorService` and `ModPortingAuditor` SHALL pass `-o` with a trailing `/` (`Path.TrimEndingDirectorySeparator(buildOutDir) + "/"`) so custom MSBuild targets concatenating `$(OutputPath)$(AssemblyName).dll` do not fail with `MSB3030`; `ModValidatorService.TryBuildCsproj` (shared with `vs_package_mod`) SHALL also set `psi.Environment["VINTAGE_STORY"] = gamePath` so `.csproj` files referencing `$(VINTAGE_STORY)` build when the caller's environment variable is unset.
  - `EARS-17.3`: `vs_decompile_type` SHALL prioritize exact short-name matches across core assemblies before fuzzy fallback and emit fuzzy `Did you mean:` hints across `typeDef` and inherited base-type members when `memberName` is not found.
- **BR-18** `[Current]`: WHEN primary MCP parameters (`fullTypeName`, `assetPath`, `modPath`) are omitted or misnamed, tool methods SHALL accept nullable inputs and throw explicit `ArgumentException` messages with actionable parameter hints instead of opaque SDK invocation errors.

---

## Known Pitfalls
1. **Do not parse VS JSON with strict RFC 8259 `System.Text.Json`:** Vanilla assets use relaxed `Newtonsoft.Json` (unquoted keys, comments, trailing commas).
2. **Do not rely solely on `VintagestoryServer.exe` to verify `side: "Client"` mods:** Server boot disables client-only mods silently.
3. **Do not use `EnumRenderStage.AfterFinalComposition` for GUI screenshots:** It omits HUD, chat, hotbar, tooltips, and dialogs; use `EnumRenderStage.Done`.
4. **Do not pass raw trailing `\"` to `-o` in Windows `ProcessStartInfo`:** It escapes the closing quote; use `/` instead.
5. **Do not occlude client windows with `HWND_BOTTOM` on the interactive desktop:** Yields black PNGs; keep the `CreateDesktopW` hidden desktop default.
6. **Do not expect `GrabScreenshot` to honor requested `width`/`height` or Windows to shrink below `600x400`:** VS returns full framebuffer PNGs regardless of `scaleScreenshot` (resize via `set_window_size` for faster FPS or scale in `ffmpeg`), and enforces a `600x400` minimum window size (crop/downscale `480x480`/`480x320` post-capture).
7. **Do not pass `new DummySlot(null)` to `ItemSlotOutput.ActivateSlot`:** `ItemSlot.CanHold` throws `NullReferenceException` on `inventory.CanContain(...)`; use `new InventoryGeneric(1, "vsmod-craft-sink", _api)[0]`. `InventoryCraftingGrid` lives in `Vintagestory.Common`.
8. **Do not hardcode `Vintagestory.Client.NoObf.ScreenManager` on `1.23+`:** It moved to `Vintagestory.Client.ScreenManager`; check `ClientMain.Platform` first, then both namespaces.

---

## Change Log
| Date | IDs | Change | Reason | Approved By |
| :--- | :--- | :--- | :--- | :--- |
| 2026-12-09 | `BR-01`–`BR-10` | Initial specification (M1–M5) | Define 6-tier VS modding toolkit architecture and acceptance criteria | User + LLM |
| 2026-12-20 | `BR-11`–`BR-13` | Added debug session, packaging, and merged-asset export | Cover post-M5 tools (`15` total) | User + LLM |
| 2026-12-24 | `BR-11`, `BR-14` | Hidden desktop, audio mute, `EnumRenderStage.Done`, test primitives | Enable non-intrusive GUI screenshots and in-game verification | User + LLM |
| 2026-12-27 | `BR-10`, `BR-15`–`BR-18` | Multi-session guards, `held_interact` server sync, stray-script hygiene, `TryBuildCsproj` trailing `/`, nullable MCP guards; stripped non-product workflow text and reordered to canonical contract (`BR-10` edited in place once) | Align `Specs.MD` with canonical product-only contract and shipped `v0.2.3+` behavior | User + LLM |
| 2026-12-28 | `BR-11`, `BR-12`, `BR-16`, `BR-17` | Persistent `worldName` + `EnumExitMode.SoftExit`, `set_block` client guard, root-allowlist packaging, game-driven `held_interact` mouse sync, `vs_decompile_type` exact short-name + fuzzy member hints | Document shipped `v0.3.0` behavior | User + LLM |
| 2026-12-30 | `BR-11`, Stack, Pitfalls | Optional `ffmpeg` `record` (`min(<maxWidth>,iw)` even scaling), `set_camera_mode` orbit/zoom/offset, `set_window_size` (`600x400` min), gameplay actions (`container`, `craft_grid`, `move_slot`, `interact_entity`, `attack_entity`), 7 progressive `references/*.md` guides, pitfalls #6–#8 | Sync `Specs.MD` across all sections with `v0.3.1` | User + LLM |
| 2026-12-30 | `BR-09`, `EARS-17.2`, Matrix | Upgraded active baselines/rules to `1.22.8` & `1.23.0-rc.1`; added `PORT-123-NETWORK-OBSOLETE`, `PORT-123-GUI-RANGE-OBSOLETE`, `PORT-123-REMOVED-TYPES`; added `EnsureInstallIntact` guard in `vs_diff_versions`; set `VINTAGE_STORY` env var in `ModValidatorService.TryBuildCsproj` | Sync `Specs.MD` with shipped `v0.3.2` behavior | User + LLM |
| 2026-12-30 | `BR-11`, Tools | Added client-side 5-category `vs_audit_clone_parity` (`15`→`16` MCP/CLI tools) and static `CLONE-TARGET-STATIC` pre-flight check in `ModValidatorService`; updated skill guides for `vs_analyze_logs(pattern=...)` and cloned-variant checks | Sync `Specs.MD` with merged `feature/clone-parity-audit` on `release/0.3.2` | User + LLM |
| 2026-12-31 | `BR-04`, `BR-11`, Tools | Updated tool catalog heading `15`→`16`; recorded `v0.3.3` fixes (`{bakeLevel}` `1..4`, `BlockTextureAtlas` fallback, `LoadHeldItemModelMatrix`, GUI `controls`/snapshots/`_guiGate`, `FloatAttribute` coercion, `insert_slot` `stackSize<=0` clear, `chunk.MarkModified()` + reflection fallback, `PIE-TEXTURE-OBJECT`/`LANG-PIE-MISSING`, `mode: "client"` `SIDE-DISABLED`, and 5 public skill reference upgrades) | Sync `Specs.MD` with merged `bugfix/audit-2w-fixes` on `release/0.3.3` | User + LLM |
| 2026-12-31 | `BR-11`, MCP, Skills | Bumped minor `0.3.3`→`0.4.0`: added `hideGui: true` (`AfterFinalComposition`) and optional `ffmpeg` `outputWidth`/`outputHeight` center crop to `vs_debug_session` `action='screenshot'`; marked `vs_analyze_logs` `eager: true` in `mcp_config.json`; documented opt-in `[Trait("Category", "InGame")]` xUnit fixture and screenshot flags in `gameplay-and-visual-testing.md` | Sync `Specs.MD` with merged `feature/pendings-p1-p5` on `release/0.4.0` | User + LLM |
