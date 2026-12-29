# VSModToolkit -- Vintage Story Modding Toolkit (`1.21.x`, `1.22.7` & `1.23.0`)

> **Latest Release: `v0.3.0`** — Adds `vs_debug_session` persistent `worldName` reuse + `EnumExitMode.SoftExit` save-on-quit, game-driven `held_interact` mouse sync, `inspect:codes` runtime search, strict `vs_package_mod` root allowlist, `vs_decompile_type` exact short-name + fuzzy member hints, `set_block` client fail-fast guard, `set_block_entity_attr` numeric type preservation, `look_at` pitch fix, `read_gui` `GuiElementRichtext` extraction, and pie filling localization guidance.

`VSModToolkit` is a portable `.NET 10` stdio MCP server, reflection-parity CLI (`vsmod`), embedded Tier 1-6 mod scaffolder, and 4-skill cross-harness agent plugin for creating, maintaining, debugging, and porting **Vintage Story** mods across `1.21.x`, `1.22.7` (stable), and `1.23.0` (preview).

It replaces fragile guesswork and blind log-grepping with engine-accurate inspection (`Newtonsoft.Json` relaxed JSON, `System.Reflection.Metadata` `PEReader`, `ICSharpCode.Decompiler`, `Tavis.JsonPatch` simulation), offline 1.23 CIL side-isolation analysis, isolated headless server & GUI client smoke testing, 6-source `modid` log attribution, and binary/asset cross-version diffing.

---

## Table of Contents

1. [Capabilities & 6-Tier Modding Ladder](#capabilities--6-tier-modding-ladder)
2. [Architecture & Local Storage Layout](#architecture--local-storage-layout)
3. [Prerequisites & Quickstart](#prerequisites--quickstart)
4. [Scripts Reference (`scripts/`)](#scripts-reference-scripts)
5. [Cross-Harness Plugin, MCP & CLI Integration](#cross-harness-plugin-mcp--cli-integration)
6. [Complete 15-Tool Reference](#complete-15-tool-reference)
   - [A. Multi-Version Install Registry](#a-multi-version-install-registry)
   - [B. Relaxed-JSON Assets & C# API Inspection](#b-relaxed-json-assets--c-api-inspection)
   - [C. Scaffolding, Static/1.23 CIL Validation & JsonPatch Simulation](#c-scaffolding-static123-cil-validation--jsonpatch-simulation)
   - [D. Isolated Sandbox Smoke Runner & Multi-Mod Log Attribution](#d-isolated-sandbox-smoke-runner--multi-mod-log-attribution)
   - [E. Cross-Version Diffing & `1.22.7 <-> 1.23.0` Porting Auditor](#e-cross-version-diffing--1227---1230-porting-auditor)
   - [F. Post-Load Merged Asset & Registry Exporter](#f-post-load-merged-asset--registry-exporter)
   - [G. Release Packaging](#g-release-packaging)
7. [End-to-End Workflows](#end-to-end-workflows)
8. [4 TDD-Verified Agent Skills (`skills/`)](#4-tdd-verified-agent-skills-skills)
9. [License & Non-Commercial Release Notice](#license--non-commercial-release-notice)

---

## Capabilities & 6-Tier Modding Ladder

`VSModToolkit` supports the full Vintage Story modding spectrum, from pure asset overrides to Harmony-patched `.NET 10` C# mods tested alongside large multi-mod packs:

| Tier | Mod Type | Typical Scope | Primary Toolkit Tools & Skills |
| :--- | :--- | :--- | :--- |
| **1** | Theme / Asset Override | Textures, sounds, shapes, `lang/*.json` overrides | `vs_search_assets`, `vs_read_asset`, `vs_scaffold_mod` (`theme`), `vs_validate_mod` + `authoring-vs-json-assets` |
| **2** | `JsonPatch` & Compat Pack | Modifying vanilla/mod JSON (`add`, `addmerge`, `addeach`, `dependsOn`, `condition`, `compatibility/<modid>/`) | `vs_search_assets`, `vs_read_asset`, `vs_scaffold_mod` (`content`), `vs_simulate_patches`, `vs_validate_mod` + `authoring-vs-json-assets` |
| **3** | JSON Content Mod | New blocks, items, entities, recipes, `variantgroups`, `*byType`, 1.23 `abilities/` & `statetrees/` (`$type`) | `vs_search_assets`, `vs_search_api`, `vs_validate_mod`, `vs_run_smoke_test` + `authoring-vs-json-assets` |
| **4** | C# Code Mod (`.NET 10`) | `ModSystem` lifecycle, custom `Block`/`Item`/`BlockEntity`/behaviors, `TagRegistry` in `AssetsLoaded` | `vs_scaffold_mod` (`code`), `vs_search_api`, `vs_decompile_type`, `vs_validate_mod` (CIL side-isolation), `vs_run_smoke_test` + `building-vs-code-mods` |
| **5** | Advanced C# Systems | Protobuf network channels, `BinarySpanReader`, `TreeAttribute`, Cairo GUI, OpenTK shaders (client-isolated) | `vs_decompile_type`, `vs_validate_mod` (`BR-05`), `vs_run_smoke_test` (`mode: "client"` / `"server"`), `vs_analyze_logs` + `building-vs-code-mods` |
| **6** | `0Harmony` IL / Method Patch | Prefix/Postfix/Transpiler patches with world-reload-safe `UnpatchAll(Mod.Info.ModID)` in `Dispose()` | `vs_scaffold_mod` (`code`, `includeHarmony: true`), `vs_decompile_type`, `vs_run_smoke_test`, `vs_analyze_logs` + `building-vs-code-mods` |
| **Any** | Porting & Modpack Triage | `1.21` / `1.22.7` <-> `1.23.0` migration, 200+ modpack patch collisions, crash/log isolation | `vs_diff_versions`, `vs_simulate_patches`, `vs_run_smoke_test`, `vs_analyze_logs` + `porting-and-debugging-vs-mods` |

---

## Architecture & Local Storage Layout

The repository (`VSModToolkit.slnx`) is organized into 4 `.NET 10.0` projects plus embedded templates, skills, and cross-harness manifests:

| Path | Role |
| :--- | :--- |
| `src/VSModToolkit.Core/` | Domain services: multi-version registry, 500 MB storage hygiene pruner, SQLite FTS5 asset & API indexers, `Newtonsoft.Json` relaxed JSON parser, `ICSharpCode.Decompiler`, embedded Tier 1-6 scaffolder, static & 1.23 CIL validator, clean `.zip` mod packager, `Tavis.JsonPatch` load-order simulator, post-load merged asset & runtime registry exporter (`diff` included), isolated sandbox smoke runner, 6-source log analyzer, `PEReader` version diff & porting auditor, and all 15 `[McpServerTool]` definitions. |
| `src/VSModToolkit.MCP/` | Stdio MCP server (`ModelContextProtocol`). All logs route strictly to `stderr` so `stdout` remains pure JSON-RPC. |
| `src/VSModToolkit.CLI/` | Reflection-driven CLI (`vsmod`) that automatically mirrors every `[McpServerTool]` in `Core` with exact `camelCase` parameter binding and non-zero exit codes on `"ERROR:"` responses. |
| `tests/VSModToolkit.Tests/` | `186` `xUnit` + `FsCheck.Xunit` unit, property, packaging, storage hygiene, export, debug bridge, and optional live-install integration tests. |
| `templates/` | Embedded `theme`, `content`, and `code` (`.NET 10`, `<Private>false</Private>`) mod scaffolds. |
| `skills/` | 4 TDD-verified cross-harness `SKILL.md` agent skills (`modding-vintage-story`, `authoring-vs-json-assets`, `building-vs-code-mods`, `porting-and-debugging-vs-mods`). |
| `plugin.json`, `.claude-plugin/plugin.json`, `mcp_config.json`, `.mcp.json.example`, `assets/logo.svg` | Cross-harness plugin and MCP packaging manifests. |

### Local Runtime Directory (`%LOCALAPPDATA%\VSModToolkit`)

Zero game binaries, vanilla assets, or credentials are stored in this repository. All local state lives under `%LOCALAPPDATA%\VSModToolkit` (overridable via the `VSMODTOOLKIT_HOME` environment variable):

```text
%LOCALAPPDATA%\VSModToolkit\
  installs.json               # Registered local VS installs, aliases, TFM, modPaths
  cache\
    assets-<version>.db       # SQLite FTS5 vanilla + modpack asset index
    api-<version>.db          # SQLite FTS5 PEReader C# API + XML doc index
  sandbox\
    runs\                     # Per-run isolated headless server data/logs (auto-cleaned)
    dumper-cache\             # Cached compiled runtime dumper mods per VS version/TFM (rebuildable)
    debug-sessions\           # Active loopback debug bridge session descriptors (auto-cleaned on stop)
    debug-bridge-cache\       # Cached compiled VSModToolkitBridge mods per VS version/TFM (rebuildable)
    client-data\              # Persistent isolated client sandbox for GUI smoke runs
      clientsettings.json     # LOCAL ONLY -- contains VS session credentials; NEVER share or commit
```

`StorageHygieneService` enforces a **500 MB max cap** across `cache/` and `sandbox/` (evicting oldest `sandbox/runs/*` -> `sandbox/dumper-cache/*` -> `sandbox/debug-bridge-cache/*` -> unused `cache/*.db`, while protecting `installs.json`, active debug sessions, and `clientsettings.json`). Post-load merged asset dumps live outside this cap (default `<cwd>/merged-assets/<worldKey>/`) and are wiped/rewritten per run.

---

## Prerequisites & Quickstart

- **[.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)**
- One or more legally obtained local **Vintage Story** installations (`1.22.7`, `1.23.0-pre`, and/or `1.21.x`), each containing `VintagestoryAPI.dll`.

```powershell
# 1. Verify .NET 10 SDK, build Release, publish MCP/CLI + standalone plugin bundle, and register installs
.\scripts\setup.ps1 -GamePaths "C:\Games\Vintagestory1.22", "C:\Games\VintagestoryPre1.23"

# 2. List all 15 tools via the reflection-parity CLI
dotnet .\publish\cli\vsmod.dll list-tools

# 3. Inspect registered installs (or set a default alias)
dotnet .\publish\cli\vsmod.dll vs_register_install --gamePath "C:\Games\VintagestoryPre1.23" --alias pre123 --setAsDefault true
dotnet .\publish\cli\vsmod.dll vs_register_install --gamePath "C:\Games\Vintagestory1.22" --alias stable122 --setAsDefault false
dotnet .\publish\cli\vsmod.dll vs_list_installs

# 4. Run offline unit & packaging tests (186 tests)
.\scripts\test.ps1

# 5. Optional: run tests including live game integration tests against a local install
$env:VINTAGE_STORY = "C:\Games\VintagestoryPre1.23"
.\scripts\test.ps1
```

---

## Scripts Reference (`scripts/`)

| Script | Parameters | Purpose |
| :--- | :--- | :--- |
| `scripts/setup.ps1` | `-GamePaths <string[]>` (optional) | Verifies `.NET 10` SDK, runs `build.ps1 -Configuration Release`, runs `publish.ps1`, and registers each supplied Vintage Story folder via `vs_register_install`. |
| `scripts/build.ps1` | `-Configuration Debug\|Release` (default `Debug`) | Builds `VSModToolkit.slnx` cleanly with `--nologo`. |
| `scripts/test.ps1` | `-Configuration Debug\|Release`, `-Filter <string>` | Runs `dotnet test` across `VSModToolkit.Tests`. Runs offline when `VINTAGE_STORY` is unset; includes live indexing, decompilation, build, diff, and headless server smoke tests when `$env:VINTAGE_STORY` points to a local VS folder. |
| `scripts/publish.ps1` | `-Runtime <rid>`, `-SingleFile`, `-OutputRoot <dir>` | Publishes portable `publish/mcp/` and `publish/cli/` binaries plus a standalone, strict-validated plugin bundle at `publish/plugin/vsmodtoolkit/` (with rewritten `bin/mcp/` paths in `mcp_config.json` and `.mcp.json.example`). Use `-Runtime win-x64 -SingleFile` for single-file self-contained-framework binaries. |

---

## Cross-Harness Plugin, MCP & CLI Integration

Run `.\scripts\publish.ps1` first to generate `publish/mcp/`, `publish/cli/`, and `publish/plugin/vsmodtoolkit/`.

| Harness / Client | Setup |
| :--- | :--- |
| **Antigravity (`agy`)** | Install or point `plugins.json` at `publish/plugin/vsmodtoolkit` (verified with `agy plugin validate "publish/plugin/vsmodtoolkit" --strict`). Bundles `plugin.json`, `mcp_config.json`, `assets/logo.svg`, `bin/mcp/`, `bin/cli/`, and all 4 `skills/`. |
| **Claude Code** | Point Claude Code at `.claude-plugin/plugin.json` for skills and copy `.mcp.json.example` to `.mcp.json` (gitignored) to register the stdio MCP server. |
| **Cursor / VS Code / Gemini CLI / Codex** | Copy the `mcpServers.vsmodtoolkit` entry from `.mcp.json.example` into your client's MCP config (updating the path to `VSModToolkit.MCP.dll`), and mount `skills/*/SKILL.md` into your agent skills directory. |
| **Standalone CLI (`vsmod`)** | Invoke `dotnet .\publish\cli\vsmod.dll <tool_name> ...` (or `.\publish\cli\vsmod.exe`). Pass parameters either as `--camelCaseName value` flags or `--args '{"camelCaseName":"value"}'` JSON. Run `vsmod <tool_name> --help` for full parameter docs. Exits `1` on any `"ERROR:"` output. |

---

## Complete 15-Tool Reference

All 15 tools share identical `camelCase` parameter names across MCP and `vsmod` CLI.

### A. Multi-Version Install Registry

#### `vs_list_installs`
Lists all registered Vintage Story installations (`Default`, `Version`, `Alias`, `TFM`, `API`, `Game Path`, `Mod Paths`) and surfaces any active `VINTAGE_STORY` environment fallback. Recovers safely from malformed `installs.json` (backing up to `installs.json.corrupt`).

```powershell
dotnet .\publish\cli\vsmod.dll vs_list_installs
```

#### `vs_register_install`
Validates `VintagestoryAPI.dll`, detects `assets/version-*.txt`, `.NET` TFM (`Vintagestory.runtimeconfig.json`), sibling `Data/Mods`, and persists atomically to `installs.json`. Automatically updates `DefaultVersionId` if an existing default install is upgraded in-place.

- **Parameters:** `gamePath` (required), `alias?`, `defaultDataPath?`, `modPathsCsv?` (`;`-separated), `setAsDefault?` (bool, default `false`).

```powershell
dotnet .\publish\cli\vsmod.dll vs_register_install --gamePath "C:\Games\Vintagestory1.22" --alias stable122 --modPathsCsv "%APPDATA%\VintagestoryData\Mods"
```

---

### B. Relaxed-JSON Assets & C# API Inspection

#### `vs_search_assets`
Searches vanilla assets (`assets/{game,survival,creative}/`) and optionally installed `.zip`/unpacked modpack assets via SQLite FTS5 (multi-word `AND` matching, wildcard/path/literal `$type` `LIKE` routing, and automatic `Did you mean` fuzzy suggestions on 0 matches).

- **Parameters:** `query?`, `domain?`, `category?`, `sourceModId?`, `version?`, `limit?` (`1-200`, default `25`), `countOnly?`, `reindex?`, `includeModPaths?`.

```powershell
dotnet .\publish\cli\vsmod.dll vs_search_assets --query "wearable armor" --category itemtypes --version pre123
dotnet .\publish\cli\vsmod.dll vs_search_assets --query '$type' --category abilities --version pre123
```

#### `vs_read_asset`
Reads a vanilla or `.zip` mod asset by `<domain>:<path>` with optional line slicing and relaxed-JSON-to-strict-JSON normalization (`Newtonsoft.Json`). Blocks binary files (`.png`, `.ogg`, `.wav`, `.dll`, `.zip`, `.vcdbs`, etc.) with a clear error instead of dumping binary garbage.

- **Parameters:** `assetPath` (required), `version?`, `sourceModId?`, `startLine?` (default `1`), `endLine?` (default `250`), `normalizeJson?` (default `false`).

```powershell
dotnet .\publish\cli\vsmod.dll vs_read_asset --assetPath "survival:itemtypes/wearable/seraph/armor.json" --startLine 1 --endLine 80 --normalizeJson true
```

#### `vs_search_api`
Searches `PEReader`-indexed public/protected types across core VS assemblies (`VintagestoryAPI`, `VintagestoryLib`, `VSEssentials`, `VSSurvivalMod`, `VSCreativeMod`, `0Harmony`, `protobuf-net`) plus merged `.xml` summaries. Uses `api_fts` multi-word FTS5 with automatic CamelCase suffix fallback and supports nested `Namespace.Outer+Inner` types.

- **Parameters:** `query?`, `assemblyName?`, `baseType?`, `kind?` (`class|interface|struct|enum`), `version?`, `limit?` (`1-200`, default `25`), `countOnly?`, `reindex?`.

```powershell
dotnet .\publish\cli\vsmod.dll vs_search_api --query "ambient fog" --version stable122
dotnet .\publish\cli\vsmod.dll vs_search_api --query "Definition" --baseType "Ability" --version pre123
```

#### `vs_decompile_type`
Decompiles any vanilla or mod C# type or single member using `ICSharpCode.Decompiler` with line slicing. Accepts short or case-insensitive type names and resolves them to canonical full names automatically.

- **Parameters:** `fullTypeName` (required), `memberName?`, `version?`, `startLine?` (default `1`), `endLine?` (default `300`).

```powershell
dotnet .\publish\cli\vsmod.dll vs_decompile_type --fullTypeName "Vintagestory.ServerMods.NoObf.ModJsonPatchLoader" --memberName "ApplyPatch"
```

---

### C. Scaffolding, Static/1.23 CIL Validation & JsonPatch Simulation

#### `vs_scaffold_mod`
Scaffolds Tier 1-6 mod projects from embedded `theme`, `content`, or `code` (`.NET 10`) templates. Enforces exact `ModInfo.IsValidModID` (`^[a-z][a-z0-9]*$`), `<Private>false</Private>` on all VS/Harmony DLL references, `$(VintageStoryPath)` / `$(VINTAGE_STORY)` build portability, side-isolated `Server`/`Client`/`Universal` `ModSystem` skeletons, optional `0Harmony` `Dispose()` unpatching, and single-pass placeholder rendering.

- **Parameters:** `outputDirectory` (required), `modId` (required), `modName?`, `templateType?` (`theme|content|code`, default `content`), `side?` (`Universal|Client|Server`, default `Universal`), `modVersion?` (`1.0.0`), `author?`, `description?`, `includeHarmony?` (`false`), `includeNetworking?` (`false`), `overwrite?` (`false`).

```powershell
dotnet .\publish\cli\vsmod.dll vs_scaffold_mod --outputDirectory "C:\Mods\MyMod" --modId mymod --modName "My Mod" --templateType code --side Universal --includeHarmony true
```

#### `vs_validate_mod`
Offline static and 1.23 CIL validator for unpacked mod folders and `.zip` archives:
- Validates `modinfo.json` (`ModID`, SemVer, `type`, `side`, dependencies).
- Parses all JSON with `RelaxedJsonParser` (unquoted keys, `//` comments, trailing commas allowed; syntax errors pinpointed by line/col).
- Checks `*byType` wildcard reachability (`BR-06` `UNREACHABLE-BYTYPE-BRANCH`).
- Detects `variantgroups` cartesian explosion (`VARIANT-EXPLOSION`), resolving `loadFromProperties` / `loadFromPropertiesCombine` from mod & vanilla `worldproperties/*.json`.
- Checks 1.23 entity `multiply` explicit `<domain>:` prefixes, 1.23 `abilities/` & `statetrees/` `$type` class names (including custom mod-defined DLL types), missing texture/sound/shape references, and accidentally bundled game DLLs (`PACKAGED-GAME-DLL`).
- Optionally runs `dotnet build` (`buildCode: true`) and scans compiled DLLs with `CilSideIsolationScanner` (`BR-05` `1.23-SIDE-VIOLATION`, including transitive `StartServerSide` calls, helper-class fields, and compiler-generated `async`/iterator `MoveNext()` state machines).

- **Parameters:** `modPath` (required), `version?`, `buildCode?` (default `true`).

```powershell
dotnet .\publish\cli\vsmod.dll vs_validate_mod --modPath "C:\Mods\MyMod" --version pre123 --buildCode true
```

#### `vs_simulate_patches`
Dry-runs Vintage Story `JsonPatch` arrays (`add`, `addmerge`, `addeach`, `remove`, `replace`, `copy`, `move`) against indexed vanilla assets and optional modpacks in dependency load order:
- Supports wildcard `"file"` targets, `"enabled"`, `"side"` (and obsolete `"sideType"`), `"dependsOn"` (including `"invert": true`), `"condition"` (`when`, `isValue`, `useValue`), and `assets/<domain>/compatibility/<otherModId>/...` remapping.
- Attributes failing JSON Pointers to earlier mods in load order that removed/shifted parent nodes, and emits unified LCS hunk diffs (`@@ ... @@`).

- **Parameters:** `modPath` (required), `version?`, `side?` (`Universal|Server|Client`), `includeInstalledModpack?`, `extraModPathsCsv?` (`;`, POSIX `:`, or JSON array `["path1","path2"]`), `enabledModIdsCsv?`, `worldConfigJson?`, `targetFilter?`, `showDiffs?` (default `true`).

```powershell
dotnet .\publish\cli\vsmod.dll vs_simulate_patches --modPath "C:\Mods\MyPatchMod" --version pre123 --includeInstalledModpack true --worldConfigJson '{"hideRocks":true}'
```

---

### D. Isolated Sandbox Smoke Runner & Multi-Mod Log Attribution

#### `vs_run_smoke_test`
Launches a real Vintage Story server (`VintagestoryServer.exe`) or client (`Vintagestory.exe`) inside `%LOCALAPPDATA%\VSModToolkit\sandbox\` (`BR-07` never touches live `VintagestoryData/Mods` or saves):
- Layers modpacks zero-copy via `--addModPath`.
- Cleanly stages `.csproj` builds and filters out `bin/`/`obj/` to avoid `ModContainer` staging conflicts.
- Refuses `"side": "Client"` mods in `mode: "server"` (`BR-08` `RefusedSideMismatch`).
- Sends `/stop` on stdin for clean headless server shutdown, or opens an isolated creative superflat test world (`--openWorld`) for `mode: "client"` and deletes the throwaway save afterwards.
- Runs `vs_analyze_logs` automatically on all captured logs and reports `PASS` / `FAIL`.

> **One-time GUI client login (`mode: "client"` / `"multiplayer"`):** `Vintagestory.exe` requires a cached Vintage Story account session inside `%LOCALAPPDATA%\VSModToolkit\sandbox\client-data` (`BR-07` strict isolation; never touches your live `VintagestoryData`). Before spawning `Vintagestory.exe`, `vs_run_smoke_test` checks only whether `clientsettings.json` *exists* (never reads, prints, or copies its contents) and fails fast with `ClientAuthRequired` without flashing a window if missing.
>
> **Shared dev `--dataPath` workflow across VS installs:** Because Vintage Story rotates a single active session token per account, signing in separately across multiple game installs/sandboxes triggers repeated re-logins. Reuse `%LOCALAPPDATA%\VSModToolkit\sandbox\client-data` as your single dev `--dataPath` when testing manually across `1.21.x`, `1.22.7`, and `1.23.0-pre` (`& "<vs-install>\Vintagestory.exe" --dataPath "$env:LOCALAPPDATA\VSModToolkit\sandbox\client-data" --addModPath "<mod-dir>"`). Credentials stay strictly local and gitignored.

- **Parameters:** `modPath` (required), `version?`, `mode?` (`server|client|multiplayer`, default `server`), `includeInstalledModpack?`, `extraModPathsCsv?`, `timeoutSeconds?` (`120`), `buildCode?` (`true`), `keepLogs?` (`true`), `failOnBackgroundErrors?` (`false`), `serverCommands?` (`;`- or newline-separated slash commands for headless `ServerConsole` stdin), `commandWaitSeconds?` (`0-30`, default `2`), `keepOpen?` (`false`, keeps sandbox open after readiness until closed or `timeoutSeconds` up to `600s`).

```powershell
# Headless server smoke test (Universal or Server mod)
dotnet .\publish\cli\vsmod.dll vs_run_smoke_test --modPath "C:\Mods\MyMod" --version stable122 --mode server --timeoutSeconds 90

# Headless server smoke test with ServerConsole commands and bounded keepOpen
dotnet .\publish\cli\vsmod.dll vs_run_smoke_test --modPath "C:\Mods\MyMod" --version pre123 --mode server --serverCommands "/time set day; /weather setpattern rain" --commandWaitSeconds 3 --keepOpen true --timeoutSeconds 120

# GUI client smoke test (Client-only mod)
dotnet .\publish\cli\vsmod.dll vs_run_smoke_test --modPath "C:\Mods\MyClientMod" --version pre123 --mode client --timeoutSeconds 120 --keepLogs false
```

#### `vs_debug_session`
Launches a persistent isolated sandbox session (`server` default, `client`, or `multiplayer`) with an on-demand TFM-matched companion mod (`VSModToolkitBridge`) bound strictly to `127.0.0.1:<ephemeral-port>` with a CSPRNG bearer token (`BR-07` + `BR-08` enforced; `client`/`multiplayer` reuse the existence-only `clientsettings.json` pre-check). Session descriptors persist in `sandbox/debug-sessions/` so both MCP and short-lived `vsmod` CLI invocations share active sessions.

- **Parameters:** `action` (`start|status|exec|inspect|probe_tooltip|interact|wait_ticks|screenshot|logs|stop`), `sessionId?`, `modPath?`, `version?`, `mode?` (`server`), `side?` (`auto|server|client`), `command?`, `target?`, `payloadJson?`, `includeInstalledModpack?`, `extraModPathsCsv?`, `buildCode?` (`true`), `keepLogs?` (`false`), `timeoutSeconds?` (`120`), `maxLifetimeSeconds?` (`600`).

- **Hidden Win32 desktop & audio mute (`BR-14`, Windows default):** Client launches run on an isolated `CreateDesktopW` desktop (opt-out with `VSMOD_HIDDEN_DESKTOP=0`) with CoreAudio per-PID `ISimpleAudioVolume` mute and in-mod OpenAL `MasterSoundLevel = 0f` mute/restore on `Dispose()` — no window stealing focus and no startup audio blast.
- **Client GUI & test `interact` kinds:** `list_guis`, `close_guis`, `read_gui` (buttons + non-button texts), `click_button` (by `key` or `label`), `confirm_character` (`OnNext` + `OnConfirm`), `open_gui` (triggers lazy handbook registration, strips `game:` prefix to match `PageCodeForStack`, and waits up to 5s for async page loading), `trigger_hotkey`, `break_block`, `insert_slot`, `set_active_slot`, `interact_block`, `held_interact` (optional `face`, `hitX/Y/Z`, `callStop`), `teleport`, `look_at`, and `set_block_entity_attr` (returns recursive dotted-path `persistedKeys`/`droppedKeys`).
- **Additional `inspect` data:** `inspect:recipes` (filters `grid` with `resolvedIngredients` reflection fallback and `barrel` via `RecipeRegistrySystem.BarrelRecipes`), and `inspect:block` render metadata (`drawType`, `shape`, `climateColorMap`, `seasonColorMap`, `vertexFlags`, and client `tintColorHex`).
- **`action: "screenshot"`** (client/multiplayer only; refused on headless `server`) captures a one-shot full GUI/HUD framebuffer PNG via `EnumRenderStage.Done` with cross-version `GrabScreenshot` reflection (`1.22.7+` `IRenderAPI`, `1.21.x` `ScreenManager.Platform`), saves to `<cwd>/temp/vs-screenshots/` by default (or validated custom `.png` path), and returns path, dimensions, and byte size (never base64-inlined). Avoid occluding the client window with `HWND_BOTTOM` on the interactive desktop (yields black `6136`-byte PNGs).

```powershell
dotnet .\publish\cli\vsmod.dll vs_debug_session --action start --version pre123 --mode server
dotnet .\publish\cli\vsmod.dll vs_debug_session --action inspect --sessionId dbg_xxx --target world
dotnet .\publish\cli\vsmod.dll vs_debug_session --action probe_tooltip --sessionId dbg_xxx --payloadJson '{"itemCode":"game:pickaxe-copper","withDebugInfo":true}'
dotnet .\publish\cli\vsmod.dll vs_debug_session --action interact --sessionId dbg_xxx --payloadJson '{"kind":"open_gui","gui":"handbook","page":"game:pickaxe-copper"}'
dotnet .\publish\cli\vsmod.dll vs_debug_session --action screenshot --sessionId dbg_xxx
dotnet .\publish\cli\vsmod.dll vs_debug_session --action stop --sessionId dbg_xxx
```

#### `vs_analyze_logs`
Parses single log files or entire log directories (`server-main/debug/crash`, `client-main/debug/crash`, skipping `Archive/`) via streaming with `FileShare.ReadWrite`. Coalesces multi-line stack traces and uses a 6-source `modid` attribution cascade to separate your target mod's errors/warnings from background modpack noise.

- **Parameters:** `logPath` (required), `targetModId?`, `includeWarnings?` (`false`), `onlyTargetMod?` (`false`), `maxFindings?` (`50`).

```powershell
dotnet .\publish\cli\vsmod.dll vs_analyze_logs --logPath "C:\Path\To\Logs" --targetModId mymod --includeWarnings true
```

---

### E. Cross-Version Diffing & `1.22.7 <-> 1.23.0` Porting Auditor

#### `vs_diff_versions`
Performs three tasks in one tool:
1. **Binary C# API Diff (`scope: "api"` or `"all"`):** Compares `PEReader` snapshots between two registered installs -- detecting added/removed/changed types & members, `ref BinarySpanReader` signature shifts, `virtual` / property getter-setter removals, `[Obsolete]` (`error: true` breaking), `[TypeForwardedTo]` forwarders, and unforwarded cross-assembly moves.
2. **Vanilla Relaxed-JSON Asset Diff (`scope: "assets"` or `"all"`):** Diffs vanilla asset paths and relaxed-JSON top-level schemas (`class`, `behaviors`, `variantgroups`, `$type`, array-rooted recipes).
3. **Mod Porting Auditor (`modPath` folder or `.zip`):** Audits `.csproj`, `.cs`, `.dll`, JSON assets (including `compatibility/<modid>/...`), and `JsonPatch` files against all 8 built-in `PORT-123-*` migration rules (automatically gated when targeting pre-1.23 installs like `1.22.7` or `1.21.6`) plus live target-install `TypeRef`/`MemberRef`/virtual-override/unforwarded-move and patched vanilla asset verification. Works even when `fromVersion` is unregistered locally (`BR-09` fallback).

- **Parameters:** `fromVersion?`, `toVersion?`, `modPath?`, `scope?` (`all|api|assets|rules`, default `all`), `query?`, `assemblyName?`, `domain?`, `category?`, `breakingOnly?`, `buildCode?`, `limit?` (`1-200`, default `40`).

```powershell
# Live two-install API + vanilla asset diff (1.22.7 -> 1.23.0-pre)
dotnet .\publish\cli\vsmod.dll vs_diff_versions --fromVersion stable122 --toVersion pre123 --scope all --limit 25

# Audit an existing mod folder or .zip for 1.23 breaking changes
dotnet .\publish\cli\vsmod.dll vs_diff_versions --fromVersion stable122 --toVersion pre123 --modPath "C:\Mods\OldMod.zip"

# Print built-in 1.22.7 <-> 1.23.0 migration rules offline
dotnet .\publish\cli\vsmod.dll vs_diff_versions --scope rules
```

---

### F. Post-Load Merged Asset & Registry Exporter

#### `vs_export_merged_assets`
Dumps post-load merged assets to `<cwd>/merged-assets/<worldKey>/` (or custom `outputDir`), wiped and rewritten per world and excluded from the 500 MB `cache/`+`sandbox/` cap:
- **`mode: "server"` / `"client"` (default `"server"`):** Compiles and runs a zero-game-file runtime dumper mod targeting the install's TFM (`net8.0` for `1.21.x`, `net10.0` for `1.22.7`/`1.23.0`) at `ExecuteOrder() = double.MaxValue`. Captures C# `AssetsLoaded`, `AssetsFinalize`, and `StartServerSide` mutations into `assets/` plus `registry/{blocks,items,entities,grid-recipes}.json` and `_manifest.json`.
- **`mode: "static"`:** Fast offline JSON-patch-only export reusing `vs_simulate_patches`.
- **`mode: "diff"`:** Compares `outputDir` vs `compareDir` to surface server-vs-client or version-to-version asset/registry drift.
- **Safety guard:** Refuses drive roots, game install paths, `%APPDATA%`/`%LOCALAPPDATA%`, and non-empty directories without `_manifest.json`.

- **Parameters:** `modPath?`, `version?`, `mode?` (`server|client|static|diff`, default `server`), `worldKey?` (default `"default"`), `outputDir?`, `compareDir?`, `includeUntouchedVanilla?` (`false`), `includeInstalledModpack?` (`false`), `extraModPathsCsv?`, `enabledModIdsCsv?`, `worldConfigJson?`, `timeoutSeconds?` (`180`).

```powershell
# Runtime server export capturing C# AssetsLoaded/AssetsFinalize/StartServerSide (1.21.6 / 1.22.7 / 1.23.0)
dotnet .\publish\cli\vsmod.dll vs_export_merged_assets --version v121 --worldKey myworld --includeInstalledModpack true

# Fast offline JSON-patch-only export
dotnet .\publish\cli\vsmod.dll vs_export_merged_assets --modPath "C:\Mods\MyMod" --version pre123 --mode static --worldKey myworld
```

---

### G. Release Packaging

#### `vs_package_mod`
Builds an atomic release archive `<modId>-<version>.zip` with optional validate-first and Release `.csproj` compilation, dev-file and game-DLL exclusion, root `modinfo.json` verification, and SHA-256 summary.

- **Parameters:** `modPath` (required), `outputDir?`, `version?`, `validateFirst?` (`true`), `buildRelease?` (`true`), `includeSource?` (`false`).

```powershell
dotnet .\publish\cli\vsmod.dll vs_package_mod --modPath "C:\Mods\MyMod" --version pre123 --outputDir "C:\Releases"
```

---

## End-to-End Workflows

### 1. Create, Validate & Smoke-Test a New `.NET 10` Code Mod
```powershell
dotnet .\publish\cli\vsmod.dll vs_scaffold_mod --outputDirectory "C:\Mods\MyMod" --modId mymod --templateType code --side Universal
dotnet .\publish\cli\vsmod.dll vs_validate_mod --modPath "C:\Mods\MyMod" --version pre123 --buildCode true
dotnet .\publish\cli\vsmod.dll vs_run_smoke_test --modPath "C:\Mods\MyMod" --version pre123 --mode server --timeoutSeconds 90
```

### 2. Develop & Test a Modpack Compatibility `JsonPatch` Mod
```powershell
dotnet .\publish\cli\vsmod.dll vs_search_assets --query "bread" --includeModPaths true --version pre123
dotnet .\publish\cli\vsmod.dll vs_read_asset --assetPath "survival:itemtypes/food/bread.json" --version pre123
dotnet .\publish\cli\vsmod.dll vs_validate_mod --modPath "C:\Mods\MyCompatPack" --version pre123
dotnet .\publish\cli\vsmod.dll vs_simulate_patches --modPath "C:\Mods\MyCompatPack" --version pre123 --includeInstalledModpack true
dotnet .\publish\cli\vsmod.dll vs_run_smoke_test --modPath "C:\Mods\MyCompatPack" --version pre123 --mode server --includeInstalledModpack true
```

### 3. Port a `1.22.7` Mod to `1.23.0`
```powershell
dotnet .\publish\cli\vsmod.dll vs_diff_versions --fromVersion stable122 --toVersion pre123 --modPath "C:\Mods\LegacyMod"
dotnet .\publish\cli\vsmod.dll vs_diff_versions --fromVersion stable122 --toVersion pre123 --scope api --query "FromBytes"
dotnet .\publish\cli\vsmod.dll vs_validate_mod --modPath "C:\Mods\LegacyMod" --version pre123 --buildCode true
dotnet .\publish\cli\vsmod.dll vs_simulate_patches --modPath "C:\Mods\LegacyMod" --version pre123 --includeInstalledModpack true
dotnet .\publish\cli\vsmod.dll vs_run_smoke_test --modPath "C:\Mods\LegacyMod" --version pre123 --mode server --timeoutSeconds 90
```

---

## 4 TDD-Verified Agent Skills (`skills/`)

Every skill under `skills/` was authored and pressure-tested via `superpowers:writing-skills` (`RED -> GREEN -> REFACTOR`) so LLM coding agents use `VSModToolkit` tools instead of guessing schemas or grepping raw modpack logs. The three specialist skills use progressive disclosure — lean `SKILL.md` routers linking `7` on-demand `references/*.md` guides so deep engine rules, runtime traps, and visual/gameplay checklists stay out of context until needed:

| Skill | Trigger & Scope | References (`references/*.md`) | Word Budget |
| :--- | :--- | :--- | :--- |
| `modding-vintage-story` | Entry router: 6-tier decision ladder, anti-guessing discipline, routes to specialist skills. | — | `< 200` words |
| `authoring-vs-json-assets` | Tiers 1-3: `ModID`, relaxed JSON (`BR-02`), `*byType` ordering (`BR-06`), `variantgroups`, VS `JsonPatch` (`dependsOn`, `condition`, `compatibility/`), and verification gate. | `schemas-and-recipes.md`, `visual-assets-guide.md` | `< 500` words |
| `building-vs-code-mods` | Tiers 4-6: `.NET 10` `.csproj` + `<Private>false</Private>`, `ModSystem` lifecycle, 1.23 strict server side-isolation (`BR-05`), offline testing boundary, and verification gate. | `networking-and-config.md`, `engine-gotchas.md` | `< 500` words |
| `porting-and-debugging-vs-mods` | 6-step pipeline: `vs_diff_versions` (`BR-09`), modpack `vs_simulate_patches`, isolated `vs_run_smoke_test` (`BR-07`/`BR-08`), `vs_debug_session` (screenshots + persistent `worldName`), and 6-source `vs_analyze_logs`. | `port-123-rules.md`, `runtime-traps.md`, `gameplay-and-visual-testing.md` | `< 500` words |

---

## License & Non-Commercial Release Notice

This repository is dual-licensed for free, non-commercial use (see [LICENSE](LICENSE)):

- **Code, MCP Server, CLI, Tests, and Scripts** (`src/`, `tests/`, `scripts/`, solution/project files): **PolyForm Noncommercial License 1.0.0**
- **Skills, Documentation, Vector Assets, Manifests, and Mod Templates** (`skills/`, `moddb/`, `Specs.MD`, `templates/`, `assets/`, `plugin.json`, `.claude-plugin/plugin.json`, `mcp_config.json`, `.mcp.json.example`, `AGENTS.md`, `README.md`): **Creative Commons Attribution-NonCommercial-ShareAlike 4.0 International (CC BY-NC-SA 4.0)**
- **ModDB Hosting Permission:** `LICENSE` explicitly grants Anego Studios SIA free hosting and distribution rights on `mods.vintagestory.at` in compliance with the ModDB Terms of Use.

Vintage Story is a trademark and copyrighted work of Anego Studios. This is an unofficial community tool and is not affiliated with Anego Studios. This project redistributes zero Vintage Story binaries, vanilla assets, or third-party mods. It is a deterministic `.NET 10` verification and inspection toolkit — not an AI content generator.
