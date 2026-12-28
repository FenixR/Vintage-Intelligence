# Vintage Story Modding Toolkit (`VSModToolkit`) — Design Specification

**Date:** 2026-12-09 (updated 2026-12-24, `15` tools, `v0.2.0` / post-`#26`)  
**Status:** Approved by User (Dual Non-Commercial License, Approach A `.NET 10`, Option 2 Live Multi-Mod Verification, Native Inline Execution)

---

## 1. Purpose, Intent & Why
Build a **portable, free non-commercial toolkit** (`.NET 10` `Core` + `MCP` + `CLI` + 4 TDD-verified cross-harness skills + mod templates) that makes LLM-assisted **creating, maintaining, and porting** of Vintage Story mods predictable, engine-accurate, and verifiable in-game across **Vintage Story 1.22.7 (stable)** and **1.23.0 (preview)**—spanning from pure asset overrides and JSON patches up to custom C# DLLs (Harmony, Protobuf networking, Cairo GUIs/shaders) running alongside large multi-mod Simple VS Manager packs.

---

## 2. Goals, Non-Goals, Anti-Goals & Known Pitfalls

### Goals
- **Full 6-Tier Modding Spectrum:** Asset overrides & `compatibility/`, VS-extended `JsonPatch`, Content JSON (`variantgroups`, `*byType`, recipes, worldgen, `TagRegistry`, 1.23 `abilities` & `statetrees`), `.NET 10` C# `ModSystem` DLLs, Protobuf networking / Cairo GUI / shaders, and `0Harmony` patching.
- **Multi-Version Game Profiles (`1.21.x` + `1.22.7` + `1.23.0+`):** Register local game installations dynamically in user-local config (`%LOCALAPPDATA%\VSModToolkit\installs.json` or `VSMODTOOLKIT_HOME`), verified across `1.21.6` (`net8.0`), `1.22.7` (`net10.0`), and `1.23.0-pre.3` (`net10.0`).
- **Two-Stage Verification (Offline Hypothesis + Real Multi-Mod Launch):** Fast offline relaxed-JSON/patch/side-isolation validation plus real `VintagestoryServer.exe` (headless sandbox) and `Vintagestory.exe` (client test world) smoke runs with zero-copy `--addModPath` modpack layering and `modid`-attributed log analysis.
- **Public Non-Profit Distribution:** Dual licensed (**PolyForm Noncommercial 1.0.0** for code/scripts; **CC BY-NC-SA 4.0** for skills/docs/templates). Zero hardcoded personal paths and zero redistributed Vintage Story binaries or assets.

### Non-Goals
- Replacing Blockbench or VS Model Creator for 3D shape/texture authoring.
- Replacing Simple VS Manager for downloading or managing modlists.
- Modifying live player worlds or production `Data` folders.
- Hosting remote copies of copyrighted game files.

### Anti-Goals ("Do Not Implement")
1. **Never parse VS JSON with strict RFC 8259 `System.Text.Json`:** Live inspection of `assets/survival/patches/fallingblocks.json` confirmed vanilla assets use relaxed `Newtonsoft.Json` (unquoted keys such as `properties: { fallSound: "effect/rockslide" }`, comments, trailing commas). Always use `Newtonsoft.Json`.
2. **Never rely solely on `VintagestoryServer.exe` to verify `side: "Client"` mods:** Live `server-main.log` proved headless server boot disables client-only mods (`Mod hudclockpatch is disabled because it is not compatible with the current side (Server)`).
3. **Never commit hardcoded drive paths (`L:\`, `S:\`) or vanilla assets/DLLs to git.**
4. **Never author a `SKILL.md` without `superpowers:writing-skills` RED→GREEN→REFACTOR subagent verification.**

---

## 3. Verified 6-Tier Vintage Story Modding Ladder (`1.23.0-pre.3` Live Binary Audit)

| Tier | Category | Verified Engine Entry Points | LLM Failure Modes Toolkit Prevents |
| :--- | :--- | :--- | :--- |
| **1** | **Theme / Asset Overrides** | `Vintagestory.API.Common.ModInfo` (`Type: Theme`, `ModID` `[a-z0-9]+`), `assets/<domain>/<category>/`, `assets/<modid>/compatibility/<otherModId>/` (`ModSystemCompatibilityLoader`) | Invalid `ModID` casing/hyphens; wrong domain override path; broken texture/lang keys. |
| **2** | **JSON Patching** | `assets/<modid>/patches/*.json` → `VSEssentials` `Vintagestory.ServerMods.NoObf.ModJsonPatchLoader` (`JsonPatch`: `Op` in `add\|addeach\|remove\|replace\|copy\|move`, `File`, `FromPath`, `Path`, `DependsOn`: `[{modid, invert}]`, `Enabled`, `Side`, `Condition`: `{When, IsValue, useValue}`, `Value`) | Missing `file` property; patching expanded variants instead of raw source JSON; brittle array indices conflicting with modpack load order. |
| **3** | **Content JSON & 1.23 Data** | `variantgroups`, `*byType` (first-match wins), 7 recipe folders (`grid`, `smithing`, `clayforming`, `knapping`, `barrel`, `cooking`, `alloy`), `worldgen/`, `TagRegistry` (locked post-recipe load), 1.23 `AbilityAsset` (`assets/game/abilities`) & `StateTreeAsset` (`assets/survival/statetrees`) | Unreachable `*byType` wildcard placed after `"*"`; invalid polymorphic `$type` name; omitted domain in 1.23 entity multiply codes; combinatorial variant explosion. |
| **4** | **C# Code Mods (`.NET 10`)** | `ModSystem` (`ShouldLoad`, `ExecuteOrder`, `StartPre`, `Start`, `AssetsLoaded`, `AssetsFinalize`, `StartClientSide`, `StartServerSide`, `Dispose`), `Block`, `Item`, `BlockBehavior`, `CollectibleBehavior`, `BlockEntity`, `BlockEntityBehavior`, `EntityBehavior`, `ITreeAttribute`, `ModCompilationContext` (raw `.cs` or precompiled `net10.0` `.dll`) | Registering shared classes in `StartServerSide` instead of `Start`; omitting `<Private>false</Private>` on `VintagestoryAPI.dll`; leaking static state across singleplayer world reloads. |
| **5** | **Networking, GUI & Shaders** | `INetworkAPI.RegisterChannel` + `[ProtoContract]` (`protobuf-net.dll`), `GuiDialog`/`GuiComposer` (`cairo-sharp.dll`), `ITesselatorAPI`/`MeshData`, `IRenderer`/`IShaderProgram` | **1.23 strict side-loading crash** from referencing `ICoreClientAPI`/Cairo/OpenTK in server-loaded assemblies; 1.23 `BinarySpanReader`/`FromBytes` changes; `shade: false` shape rendering fix. |
| **6** | **Harmony & Modpack Interop** | `Lib/0Harmony.dll` (`v2.4.2.0`), `[HarmonyPatch]`, `Harmony.PatchAll`/`UnpatchAll` | Missing `harmony.UnpatchAll(Mod.Info.ModID)` in `Dispose()` causing duplicate patches on world reload; unguarded client patches crashing dedicated servers; modpack method collisions. |

---

## 4. Version Compatibility Matrix (`1.22.7` Stable ↔ `1.23.0` Preview)

| Dimension | VS `1.22.7` (Stable) | VS `1.23.0-pre.3` (Preview) | Toolkit Strategy |
| :--- | :--- | :--- | :--- |
| **Runtime & TFM** | `.NET 10` (`net10.0`) | `.NET 10` (`net10.0`) | Unified `net10.0` target; legacy `1.21.6` (`net8.0`) verified for cross-TFM bridge/dumper compile and diffing. |
| **Side Loading** | Lenient | **Strict side isolation** | Static IL/metadata reference scanner flags client-only namespaces reachable from server/universal entry points (`BR-05`). |
| **Armor & Wearables** | Pre-overhaul `ItemWearable` | Overhauled armor parts, custom plates & stitching recipes | Porting auditor flags `itemtypes/wearable/*` patches, armor grid recipes, and `ItemWearable` subclasses. |
| **Entity Multiply** | Implicit `game:` fallback | Defaults `requiresNearbyEntityCodes` / `spawnEntityCodes` to entity domain | Static JSON validator warns whenever entity multiply codes omit an explicit `<domain>:` prefix. |
| **1.23 Data Assets** | N/A | `AbilityAsset` & `StateTreeAsset` (`$type` polymorphism) | API indexer extracts all concrete `*Definition` subclasses directly from the active install's DLLs. |
| **Shapes & Binary IO** | Legacy `shade: false` / `BinaryReader` / `NatFloat` | Truly unshaded `shade: false`; `BinarySpanReader`; `INatFloat` (`TransitionableProperties`) | Porting engine highlights `shade: false`, `FromBytes` overrides, and `FieldRef` type mismatches (`PORT-123-TRANSITION-INATFLOAT`). |

---

## 5. System Architecture (`Approach A` — `.NET 10` Core / MCP / CLI + Skills)

- `src/VSModToolkit.Core` (`.NET 10` class library): All domain logic, SQLite indexing, `System.Reflection.Metadata` inspection, `ICSharpCode.Decompiler` decompilation, `Newtonsoft.Json` relaxed parser, and `[McpServerToolType]` / `[McpServerTool]` tool classes.
- `src/VSModToolkit.MCP` (`.NET 10` stdio MCP host): `ModelContextProtocol` stdio server loading tools from `VSModToolkit.Core` assembly, with all logging routed strictly to `stderr`.
- `src/VSModToolkit.CLI` (`.NET 10` executable `vsmod`): Reflection-driven CLI automatically mirroring every `[McpServerTool]` in `VSModToolkit.Core` (`list-tools`, `<tool> --help`, `--args "{...}"` and `--param value` camelCase binding).
- `tests/VSModToolkit.Tests`: `xUnit` + `FsCheck.Xunit` unit, integration, and property-based tests.
- `skills/` (Milestone 5): 4 progressive cross-harness `SKILL.md` skills (`modding-vintage-story` `<200w`, `authoring-vs-json-assets` `<500w`, `building-vs-code-mods` `<500w`, `porting-and-debugging-vs-mods` `<500w`).

### 15-Tool Catalog (Milestones 1–4 + Post-M5)
- **M1:** `vs_list_installs`, `vs_register_install`, `vs_search_assets`, `vs_read_asset`, `vs_search_api`, `vs_decompile_type`
- **M2:** `vs_scaffold_mod`, `vs_validate_mod`, `vs_simulate_patches`
- **M3:** `vs_run_smoke_test`, `vs_analyze_logs`
- **M4:** `vs_diff_versions`
- **Post-M5:** `vs_export_merged_assets` (`server`/`client`/`static`/`diff`), `vs_package_mod` (atomic release `.zip`), `vs_debug_session` (loopback `VSModToolkitBridge` + client `screenshot`)

### Key Guardrail Services
- `StorageHygieneService`: `500 MB` cap across `cache/` and `sandbox/` (evicts oldest `runs/*` → `dumper-cache/*` → `debug-bridge-cache/*` → `cache/*.db`; protects `installs.json`, `clientsettings.json`, and active debug sessions).
- `NetworkContractScanner`: Detects `NET-CHANNEL-SIDE`, `NET-PROTO-CLIENT-TYPE`, `NET-PROTO-NO-MEMBERS`, and `NET-REQUIRED-ON-MISMATCH`.
- `SystemDebugProcessLauncher`: Windows `CreateProcessW` with `bInheritHandles=false` so detached VS children never hang piped CLI/MCP stdio handles.
- `CrossProcessGuards` (`CrossProcessFileLock` + `ClientProfileQueue`): Serializes shared build caches (`debug-bridge-cache`, `dumper-cache`) and SQLite cache rebuilds (`<path>.lock`), and queues concurrent `client`/`multiplayer` runs against `sandbox/client-data/` via PID/expiry-backed FIFO leases (`sandbox/client-locks/`).

---

## 6. EARS Acceptance Criteria (`BR-01` – `BR-15`)
- **BR-01:** WHEN no install is configured, tools SHALL resolve `%LOCALAPPDATA%\VSModToolkit\installs.json` (overridable via `VSMODTOOLKIT_HOME`) and `VINTAGE_STORY` env var, emitting registration guidance with zero hardcoded paths.
- **BR-02:** WHEN parsing JSON with unquoted keys, `//` or `/* */` comments, or trailing commas, `RelaxedJsonParser` (`Newtonsoft.Json`) SHALL parse cleanly without false syntax errors.
- **BR-03:** WHEN any search returns `0` matches, the tool SHALL report searched scope and nearest fuzzy suggestions rather than empty output.
- **BR-04:** WHEN a `[McpServerTool]` method is added in `VSModToolkit.Core`, `VSModToolkit.CLI` SHALL automatically expose and invoke it via reflection with zero manual CLI wiring (`15` tools verified).
- **BR-05:** WHEN validating a `Universal` or `Server` C# mod `.dll`, IF server-reachable code references `Vintagestory.API.Client`, `Cairo`, or `OpenTK`, `vs_validate_mod` SHALL emit `1.23-SIDE-VIOLATION` (allowlisting shared `INetworkChannel`; isolate client-only code via `[MethodImpl(MethodImplOptions.NoInlining)]` or client-only `ModSystem`).
- **BR-06:** WHEN validating `*byType` objects, IF an earlier wildcard matches a superset of a later key, `vs_validate_mod` SHALL emit `UNREACHABLE-BYTYPE-BRANCH`.
- **BR-07:** WHEN executing smoke tests, debug sessions, or client exports, `SandboxSmokeRunner` / `DebugBridgeSessionService` / `MergedAssetExportService` SHALL enforce isolated `--dataPath` and `--logPath` under `sandbox/`, reject live production `Data` paths, and use an **existence-only** check on `clientsettings.json` (never read, print, copy, or log contents).
- **BR-08:** WHEN `vs_run_smoke_test` or `vs_debug_session` is invoked in `server` mode on a `"side": "Client"` mod, it SHALL refuse silent pass and direct to `mode: "client"` or `"multiplayer"`.
- **BR-09:** WHEN a target VS version is not registered locally, porting/validation tools SHALL apply built-in static `1.22.7 <-> 1.23.0` rules and clearly note live binary diff awaits `vs_register_install`.
- **BR-10:** WHEN authoring each skill in M5, the author SHALL complete RED→GREEN→REFACTOR subagent pressure testing and keep router `<200w` / specialist `<500w`.
- **BR-11:** WHEN running `vs_debug_session`, the bridge SHALL bind strictly to `127.0.0.1` with a CSPRNG bearer token, watchdog auto-stop, and detached `bInheritHandles=false` launch on Windows; `action: "screenshot"` SHALL refuse `mode: "server"`, validate `.png` + protected paths, route strictly to `ClientPort`, and return path/dimensions/bytes only (never base64-inline PNG bytes).
- **BR-12:** WHEN packaging with `vs_package_mod`, output SHALL exclude dev files and game DLLs, verify root `modinfo.json`, write atomically, and refuse protected VS/OS directories.
- **BR-13:** WHEN exporting with `vs_export_merged_assets`, output SHALL live outside the 500 MB `cache/`+`sandbox/` cap (default `<cwd>/merged-assets/<worldKey>/`), require `_manifest.json` before wiping non-empty directories, and support `mode: "diff"`.
- **BR-14 (`v0.2.0` / `#26`):** WHEN launching a Windows Vintage Story client via `vs_debug_session`, the launcher SHALL isolate the window on a `CreateDesktopW` hidden desktop by default (opt-out via `VSMOD_HIDDEN_DESKTOP=0`), mute spawned-PID audio via CoreAudio `ISimpleAudioVolume` plus in-mod OpenAL `MasterSoundLevel = 0f` (restored on `Dispose()`), and avoid `HWND_BOTTOM` occlusion during screenshot capture.
- **BR-15 (`v0.2.3+` / Multi-Session Guards):** WHEN multiple concurrent testing sessions target `sandbox/client-data/` (`client` or `multiplayer` smoke tests, debug sessions, or client exports), `ClientProfileQueue` SHALL serialize access via a cross-process FIFO lease queue under `sandbox/client-locks/` (`VSMOD_CLIENT_QUEUE_WAIT_SECONDS`, default `600s`), emit LLM-facing wait notices to `stderr` (keeping MCP `stdout` pure JSON-RPC), append wait duration notes to tool summaries via `InvariantCulture`, auto-recover dead-PID/expired leases, and transfer debug-session ownership to spawned VS PID(s) until `stop`/exit/expiry. Shared bridge/dumper builds and SQLite cache rebuilds SHALL serialize via `CrossProcessFileLock` (`<path>.lock`).

### `BR-11` Amendments (`v0.2.0` / `#26`)
- `action: "screenshot"` SHALL hook `EnumRenderStage.Done` (not `AfterFinalComposition`) so captured PNGs include full GUI/HUD overlays, chat, hotbar, tooltips, and dialogs.
- Client `action: "interact"` SHALL support `list_guis`, `close_guis`, `confirm_character`, `open_gui` (triggering lazy handbook registration, stripping `game:` prefixes to match `PageCodeForStack`, and awaiting async page loading), and `trigger_hotkey`.

### `BR-11` Amendments (`v0.2.2` / Debug Session Test Primitives)
- `action: "interact"` SHALL also support `break_block`, `insert_slot`, `set_active_slot`, `interact_block`, `held_interact` (`face`/`hitX/Y/Z`/`callStop`), `teleport`, `look_at`, `read_gui` (non-button texts + buttons), `click_button`, and `set_block_entity_attr` (recursive dotted-path `persistedKeys`/`droppedKeys`).
- `action: "inspect"` SHALL support `recipes` (`grid` with `resolvedIngredients` reflection fallback + `barrel` via `RecipeRegistrySystem.BarrelRecipes`), and `inspect:block` SHALL include `drawType`, `shape`, `climateColorMap`, `seasonColorMap`, `vertexFlags`, and client `tintColorHex` (`Block.GetColor`).
- Cross-version bridge compatibility SHALL use reflection for `GuiComposer` element dictionaries (`interactiveElements`/`staticElements`) so both `net8.0` (`1.21.6`) and `net10.0` (`1.22.7`/`1.23.0`) compile cleanly.

### `BR-11` Amendments (`v0.2.3` / Debug Bridge Type Safety, Pitch, Richtext & Code Search)
- `set_block_entity_attr` SHALL preserve existing `IAttribute` numeric types (`IntAttribute`/`LongAttribute`/`FloatAttribute`/`DoubleAttribute`) when merging, default new integers fitting `int` to `SetInt` and new floats to `SetFloat`, and validate actual persisted value equality (`TreeValueMatches`) when classifying `persistedKeys` vs `droppedKeys`.
- `look_at` SHALL follow VS camera convention (`pitch = Math.PI - Math.Atan2(dy, horiz)`, so `> π` looks down).
- `read_gui` SHALL extract `GuiElementRichtext` `Components` (`DisplayText`/`Text`) and scan both `interactiveElements` and `staticElements` (deduped by key).
- `action: "inspect"` SHALL support `codes` (`query`, `domain`, `kind`, `limit`) over live `_api.World.Items`/`Blocks`; `CreateItemStack` errors SHALL append up to 5 `Did you mean:` runtime code suggestions.

---

## 7. Delivery Roadmap (M1–M5 + Post-M5)
1. **M1 — Foundation, Registry & API/Asset Indexer (`#1`–`#5`):** Repo, `.NET 10` `Core`/`MCP`/`CLI`/`Tests`, `scripts/*.ps1`, install registry, relaxed JSON SQLite asset indexer, PEReader API + XML doc indexer, ILSpy decompiler, MCP+CLI reflection parity.
2. **M2 — Scaffolder, Static Validator & Patch Simulator (`#6`–`#8`):** Mod templates (Tier 1–6), `vs_scaffold_mod`, `vs_validate_mod` (`BR-02`, `BR-05`, `BR-06`), `vs_simulate_patches` with modpack load order.
3. **M3 — Sandbox Smoke Runner & Multi-Mod Log Analyzer (`#9`–`#10`):** `vs_run_smoke_test` (Headless `VintagestoryServer.exe` + Client `Vintagestory.exe` with `--addModPath` layering) + `vs_analyze_logs`.
4. **M4 — Cross-Version Diff & Porting Engine (`#11`–`#12`):** `vs_diff_versions` (binary C# + JSON schema diff + built-in `1.22.7 <-> 1.23.0` migration rules).
5. **M5 — TDD Skill Suite & Plugin Packaging (`#13`–`#15`):** RED→GREEN→REFACTOR skills + `plugin.json` / `.mcp.json` cross-harness packaging.
6. **Post-M5 (`#16`–`#26`):** `StorageHygieneService` (500 MB cap), `vs_export_merged_assets` (`server`/`client`/`static`/`diff`), `NetworkContractScanner` + `includeNetworking`, `mode: "multiplayer"`, `vs_package_mod`, `v0.1.0` release, ModDB HTML compliance, `PORT-123-TRANSITION-INATFLOAT`, `#21` existence-only login pre-check, `#22` `serverCommands` + bounded `keepOpen`, `#23` `vs_debug_session` loopback bridge, `#24` client `screenshot` capture, `#25` full `mutator --max-workers 2` pass (`39` proven equivalent survivors documented in `TestResults.MD`), `#26` client GUI `interact` + `EnumRenderStage.Done` full HUD screenshots + `CreateDesktopW` hidden desktop & CoreAudio/OpenAL mute (`v0.2.0` released at `e800f7f`), `v0.2.1` skill lessons (`e7cce2b`), and `v0.2.2` debug session test primitives (`break_block`, `insert_slot`, `set_active_slot`, `interact_block`, `teleport`, `look_at`, `read_gui`, `click_button`, recursive `set_block_entity_attr`, `inspect:recipes`, `inspect:block` render metadata; `196/196` tests), and `v0.2.3` debug bridge fixes (`TreeAttribute` type preservation + value verification, `look_at` pitch fix, `GuiElementRichtext` text extraction, `inspect:codes` + `Did you mean:` hints; live verified on `1.21.6`/`1.22.7`/`1.23.0-pre.3`), `#31` transcript improvements (8 fixes, `232/232` tests), and multi-session guards (`CrossProcessGuards.cs`, `BR-15`, `245/245` tests, `mutator 47/12/2 = 79.7%`), and transcript hardening (`feature/transcript-hardening`, `945098f`: `600`-char `First error:` + stack frame, fail-fast explicit `side='server'` guard on client-only `interact`, `multiplayer` default `autoOpClient: true` + `/entity spawn` NRE hint, scaled `wait_ticks` timeout + `ticksElapsed`, async `holdDurationMs` on `held_interact`, `MOD-STRAY-SCRIPT` warning + script-extension packager exclusion, `254/254` tests, live `pre123` `multiplayer` PASS).
