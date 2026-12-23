# Vintage Story Modding Toolkit (`VSModToolkit`) — Design Specification

**Date:** 2026-12-09  
**Status:** Approved by User (Dual Non-Commercial License, Approach A `.NET 10`, Option 2 Live Multi-Mod Verification, Native Inline Execution)

---

## 1. Purpose, Intent & Why
Build a **portable, free non-commercial toolkit** (`.NET 10` `Core` + `MCP` + `CLI` + 4 TDD-verified cross-harness skills + mod templates) that makes LLM-assisted **creating, maintaining, and porting** of Vintage Story mods predictable, engine-accurate, and verifiable in-game across **Vintage Story 1.22.7 (stable)** and **1.23.0 (preview)**—spanning from pure asset overrides and JSON patches up to custom C# DLLs (Harmony, Protobuf networking, Cairo GUIs/shaders) running alongside large multi-mod Simple VS Manager packs.

---

## 2. Goals, Non-Goals, Anti-Goals & Known Pitfalls

### Goals
- **Full 6-Tier Modding Spectrum:** Asset overrides & `compatibility/`, VS-extended `JsonPatch`, Content JSON (`variantgroups`, `*byType`, recipes, worldgen, `TagRegistry`, 1.23 `abilities` & `statetrees`), `.NET 10` C# `ModSystem` DLLs, Protobuf networking / Cairo GUI / shaders, and `0Harmony` patching.
- **Multi-Version Game Profiles (`1.22.7` + `1.23.0+`):** Register local game installations dynamically in user-local config (`%LOCALAPPDATA%\VSModToolkit\installs.json` or `VSMODTOOLKIT_HOME`), supporting `1.23.0-pre.3` and `1.21.6` today and `1.22.7` whenever added.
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
| **Runtime & TFM** | `.NET 10` (`net10.0`) | `.NET 10` (`net10.0`) | Unified `net10.0` target (legacy `1.21.6` uses `net8.0` and serves as a read-only cross-version diff baseline until `1.22.7` is installed). |
| **Side Loading** | Lenient | **Strict side isolation** | Static IL/metadata reference scanner flags client-only namespaces reachable from server/universal entry points (`BR-05`). |
| **Armor & Wearables** | Pre-overhaul `ItemWearable` | Overhauled armor parts, custom plates & stitching recipes | Porting auditor flags `itemtypes/wearable/*` patches, armor grid recipes, and `ItemWearable` subclasses. |
| **Entity Multiply** | Implicit `game:` fallback | Defaults `requiresNearbyEntityCodes` / `spawnEntityCodes` to entity domain | Static JSON validator warns whenever entity multiply codes omit an explicit `<domain>:` prefix. |
| **1.23 Data Assets** | N/A | `AbilityAsset` & `StateTreeAsset` (`$type` polymorphism) | API indexer extracts all concrete `*Definition` subclasses directly from the active install's DLLs. |
| **Shapes & Binary IO** | Legacy `shade: false` / `BinaryReader` | Truly unshaded `shade: false`; `BinarySpanReader` updates | Porting engine highlights `shade: false` elements and `FromBytes` overrides. |

---

## 5. System Architecture (`Approach A` — `.NET 10` Core / MCP / CLI + Skills)

- `src/VSModToolkit.Core` (`.NET 10` class library): All domain logic, SQLite indexing, `System.Reflection.Metadata` inspection, `ICSharpCode.Decompiler` decompilation, `Newtonsoft.Json` relaxed parser, and `[McpServerToolType]` / `[McpServerTool]` tool classes.
- `src/VSModToolkit.MCP` (`.NET 10` stdio MCP host): `ModelContextProtocol` stdio server loading tools from `VSModToolkit.Core` assembly, with all logging routed strictly to `stderr`.
- `src/VSModToolkit.CLI` (`.NET 10` executable `vsmod`): Reflection-driven CLI automatically mirroring every `[McpServerTool]` in `VSModToolkit.Core` (`list-tools`, `<tool> --help`, `--args "{...}"` and `--param value` camelCase binding).
- `tests/VSModToolkit.Tests`: `xUnit` + `FsCheck.Xunit` unit, integration, and property-based tests.
- `skills/` (Milestone 5): 4 progressive cross-harness `SKILL.md` skills (`modding-vintage-story` `<200w`, `authoring-vs-json-assets` `<500w`, `building-vs-code-mods` `<500w`, `porting-and-debugging-vs-mods` `<500w`).

### 12-Tool Catalog (Milestones 1–4)
- **M1:** `vs_list_installs`, `vs_register_install`, `vs_search_assets`, `vs_read_asset`, `vs_search_api`, `vs_decompile_type`
- **M2:** `vs_scaffold_mod`, `vs_validate_mod`, `vs_simulate_patches`
- **M3:** `vs_run_smoke_test`, `vs_analyze_logs`
- **M4:** `vs_diff_versions`

---

## 6. EARS Acceptance Criteria (`BR-01` – `BR-10`)
- **BR-01:** WHEN no install is configured, tools SHALL resolve `%LOCALAPPDATA%\VSModToolkit\installs.json` (overridable via `VSMODTOOLKIT_HOME`) and `VINTAGE_STORY` env var, emitting registration guidance with zero hardcoded paths.
- **BR-02:** WHEN parsing JSON with unquoted keys, `//` or `/* */` comments, or trailing commas, `RelaxedJsonParser` (`Newtonsoft.Json`) SHALL parse cleanly without false syntax errors.
- **BR-03:** WHEN any search returns `0` matches, the tool SHALL report searched scope and nearest fuzzy suggestions rather than empty output.
- **BR-04:** WHEN a `[McpServerTool]` method is added in `VSModToolkit.Core`, `VSModToolkit.CLI` SHALL automatically expose and invoke it via reflection with zero manual CLI wiring.
- **BR-05:** WHEN validating a `Universal` or `Server` C# mod `.dll`, IF server-reachable code references `Vintagestory.API.Client`, `Cairo`, or `OpenTK`, `vs_validate_mod` SHALL emit `1.23-SIDE-VIOLATION`.
- **BR-06:** WHEN validating `*byType` objects, IF an earlier wildcard matches a superset of a later key, `vs_validate_mod` SHALL emit `UNREACHABLE-BYTYPE-BRANCH`.
- **BR-07:** WHEN executing smoke tests, `SandboxSmokeRunner` SHALL enforce an isolated `--dataPath` and `--logPath` under `sandbox/runs/` and SHALL reject live production `Data` paths.
- **BR-08:** WHEN `vs_run_smoke_test` is invoked in `server` mode on a `"side": "Client"` mod, it SHALL refuse silent pass and direct to `client` smoke mode.
- **BR-09:** WHEN a target VS version (e.g. `1.22.7`) is not registered locally, porting/validation tools SHALL apply built-in static `1.22.7 <-> 1.23.0` rules and clearly note live binary diff awaits `vs_register_install`.
- **BR-10:** WHEN authoring each skill in M5, the author SHALL complete RED→GREEN→REFACTOR subagent pressure testing and keep router `<200w` / specialist `<500w`.

---

## 7. 5-Milestone Delivery Roadmap
1. **M1 — Foundation, Registry & API/Asset Indexer (`#1`–`#5`):** Repo, `.NET 10` `Core`/`MCP`/`CLI`/`Tests`, `scripts/*.ps1`, install registry, relaxed JSON SQLite asset indexer, PEReader API + XML doc indexer, ILSpy decompiler, MCP+CLI reflection parity.
2. **M2 — Scaffolder, Static Validator & Patch Simulator (`#6`–`#8`):** Mod templates (Tier 1–6), `vs_scaffold_mod`, `vs_validate_mod` (`BR-02`, `BR-05`, `BR-06`), `vs_simulate_patches` with modpack load order.
3. **M3 — Sandbox Smoke Runner & Multi-Mod Log Analyzer (`#9`–`#10`):** `vs_run_smoke_test` (Headless `VintagestoryServer.exe` + Client `Vintagestory.exe` with `--addModPath` layering) + `vs_analyze_logs`.
4. **M4 — Cross-Version Diff & Porting Engine (`#11`–`#12`):** `vs_diff_versions` (binary C# + JSON schema diff + built-in `1.22.7 <-> 1.23.0` migration rules).
5. **M5 — TDD Skill Suite & Plugin Packaging (`#13`–`#15`):** RED→GREEN→REFACTOR skills + `plugin.json` / `.mcp.json` cross-harness packaging.
