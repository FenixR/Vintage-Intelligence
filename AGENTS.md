# VintageStoryModding (`VSModToolkit`) — Agent Instructions

Last update-context: 26-12-27 16:53

## Stack & Layout
- **Runtime:** `.NET 10.0` (`net10.0`, C#).
- **Solution:** `VSModToolkit.slnx`
  - `src/VSModToolkit.Core/` — Domain logic, SQLite caching, `System.Reflection.Metadata`, `ICSharpCode.Decompiler`, `Newtonsoft.Json` relaxed parser, `FuzzySuggester`, shared helpers (`Shared/ToolkitInternalHelpers.cs`), and `[McpServerToolType]` / `[McpServerTool]` classes.
  - `src/VSModToolkit.MCP/` — Stdio MCP server (`ModelContextProtocol`). All console logging MUST route to `stderr` so `stdout` stays pure JSON-RPC.
  - `src/VSModToolkit.CLI/` — Reflection-driven CLI (`vsmod`) that auto-mirrors every `[McpServerTool]` in `Core`. Never add manual per-tool wiring in `CLI`.
  - `tests/VSModToolkit.Tests/` — `xUnit` + `FsCheck.Xunit` tests (`scripts/test.ps1`). Set `$env:VINTAGE_STORY` to a local VS folder to include live integration tests.
  - `scripts/` — `build.ps1`, `test.ps1`, `publish.ps1`, `setup.ps1` (plus local gitignored `scripts/localpublish.ps1` & `.agents/skills/local-vs-dev-workflow/`).
  - `templates/` — Embedded Tier 1–6 mod scaffolds (`theme`, `content`, `code` targeting `net10.0`).
  - `skills/` — 4 TDD-verified cross-harness skills (`modding-vintage-story`, `authoring-vs-json-assets`, `building-vs-code-mods`, `porting-and-debugging-vs-mods`).
  - `plugin.json`, `.claude-plugin/plugin.json`, `mcp_config.json`, `.mcp.json.example`, `assets/logo.svg`, `assets/logo.png`, `README.md` — Cross-harness plugin, MCP manifests & full documentation.
  - `Specs.MD` — Approved design specification.
  - `moddb/` — Official Vintage Story ModDB (`External Tool`) front-page description (`ModDBDescription.html`) and submission metadata (`ModDBMeta.html`).

## Implemented MCP / CLI Tools (Milestones 1–4)

| Tool | Purpose |
| :--- | :--- |
| `vs_list_installs` | List registered local Vintage Story installs (`version`, `alias`, `tfm`, `api`, `modPaths`). |
| `vs_register_install` | Register/update a local VS folder (validates `VintagestoryAPI.dll`, detects TFM & version marker). |
| `vs_search_assets` | Search vanilla & modpack assets (SQLite FTS5, auto-upgrades cache when `includeModPaths=true`, fuzzy `Did you mean` hints on 0 matches). |
| `vs_read_asset` | Read vanilla or `.zip` mod asset by `domain:path` (`assetPath`, not `path`) with optional relaxed-JSON normalization, line slicing, and binary asset guard (`.png`/`.ogg`/etc.). |
| `vs_search_api` | Search `PEReader`-indexed C# types (including nested `Outer+Inner`), `VintagestoryAPI.xml` docs, and 1.23 `$type` definitions. |
| `vs_decompile_type` | Decompile any vanilla/mod C# type or member via `ICSharpCode.Decompiler` (supports short & case-insensitive type names). |
| `vs_scaffold_mod` | Scaffold Tier 1–6 mods (`theme`, `content`, `code` `.NET 10`, optional `0Harmony` & `includeNetworking` config/channel sync) with `ModInfo.IsValidModID` validation and `<Private>false</Private>` refs. |
| `vs_validate_mod` | Offline static & 1.23 CIL validator: `modinfo.json` (`MODINFO-REQUIRED-SIDE`), relaxed JSON (`BR-02`), `*byType` reachability (`BR-06`), variant explosion, 1.23 entity multiply & `$type`, missing asset refs, `lang/en.json` & creative tab checks (`LANG-EN-MISSING`/`LANG-TABNAME-MISSING`), `dotnet build`, 1.23 CIL side-isolation (`BR-05`, allowlisting shared `INetworkChannel`), and `NetworkContractScanner` (`NET-CHANNEL-SIDE`, `NET-PROTO-CLIENT-TYPE`, `NET-PROTO-NO-MEMBERS`, `NET-REQUIRED-ON-MISMATCH`). |
| `vs_simulate_patches` | Dry-run VS-extended `JsonPatch` (`add`, `addmerge`, `addeach`, `remove`, `replace`, `copy`, `move`, wildcard `file`, `dependsOn`, `condition`, `compatibility/` remapping) with modpack load-order collision attribution and diffs. |
| `vs_run_smoke_test` | Isolated `sandbox/` headless `VintagestoryServer.exe`, client `Vintagestory.exe`, and `multiplayer` (loopback server + connected client) smoke runner (`BR-07`), existence-only `clientsettings.json` pre-check (`client`/`multiplayer`), `serverCommands` + `commandWaitSeconds` stdin dispatch, bounded `keepOpen` (`<= 600s` graceful stop), zero-copy `--addModPath` layering, `.csproj` staging, `BR-08` Client-on-Server refusal, and paired server+client log analysis. |
| `vs_debug_session` | Persistent isolated sandbox debug session (`server` default, `client`, `multiplayer`) backed by on-demand TFM-matched `VSModToolkitBridge` (`127.0.0.1` loopback + CSPRNG bearer token, watchdog, `BR-05` side isolation, Windows `CreateProcessW` `bInheritHandles=false` detached launch; client defaults to isolated `CreateDesktopW` hidden desktop with opt-out `VSMOD_HIDDEN_DESKTOP=0` + CoreAudio/OpenAL mute). Actions: `start`, `status`, `exec`, `inspect` (incl. `recipes`, `block` render metadata, `codes`), `probe_tooltip`, `interact` (incl. `give_item` w/ `Did you mean:`, `break_block`, `insert_slot`, `set_active_slot`, `interact_block`, `held_interact`, `teleport`, `look_at`, `set_block_entity_attr` w/ typed `Int`/`Float` & dotted-path `persistedKeys`/`droppedKeys`, `list_guis`, `close_guis`, `read_gui` w/ `GuiElementRichtext`, `click_button`, `confirm_character`, `open_gui`, `trigger_hotkey`), `wait_ticks`, `screenshot`, `logs`, `stop`; descriptors persisted in `sandbox/debug-sessions/`. |
| `vs_analyze_logs` | Multi-mod log parser (`server-main/debug/crash`, `client-main/debug/crash`) with 6-source `modid` attribution separating target-mod errors from background modpack noise. |
| `vs_diff_versions` | Binary C# API signature (`MethodRef` + `FieldRef` mismatch), `[Obsolete]` diff (suppressing .NET 10 `required`-member `.ctor` false positives), vanilla relaxed-JSON path/schema diff, built-in `1.22.7 <-> 1.23.0` migration rules (`BR-09`), and mod folder/`.zip` porting auditor. |
| `vs_export_merged_assets` | Dump post-load merged assets + registry snapshots (rewritten per world in `<cwd>/merged-assets/<worldKey>` or custom `outputDir`, excluded from the 500 MB `cache/`+`sandbox/` hygiene cap). Default `server`/`client` runtime mode (`client` shares existence-only `clientsettings.json` pre-check) compiles & runs a zero-game-file dumper mod targeting the install's TFM (`1.21.x` `net8.0`, `1.22.7`/`1.23.0` `net10.0`) to capture C# `AssetsLoaded`/`AssetsFinalize`/`StartServerSide` mutations; `static` mode runs offline JSON patches only; `diff` mode compares `outputDir` vs `compareDir`. |
| `vs_package_mod` | Optional validate-first & Release `.csproj` build, dev-file and game-DLL exclusion, root `modinfo.json` verification, and atomic `<modId>-<version>.zip` output with SHA-256 and file counts. |

## Hard Project Rules
1. **Relaxed JSON only for Vintage Story assets:** Vanilla VS `.json` files contain unquoted property names, `//` comments, and trailing commas. Always parse VS JSON via `VSModToolkit.Core.Assets.RelaxedJsonParser` (`Newtonsoft.Json`), never `System.Text.Json`.
2. **Zero redistributed game files & zero hardcoded local paths:** Never commit `VintagestoryAPI.dll`, vanilla assets, `.db` caches, or user drive paths (`L:\`, `S:\`) in `src/`, `tests/`, or `scripts/`. Game installs live in `%LOCALAPPDATA%\VSModToolkit\installs.json` (overridable via `VSMODTOOLKIT_HOME` for tests).
3. **Dual Non-Commercial License:** Code/tests/scripts (`src/`, `tests/`, `scripts/`) = PolyForm Noncommercial 1.0.0; Docs/skills/templates/assets/manifests (`moddb/`, `Specs.MD`, `skills/`, `templates/`, `assets/`, `plugin.json`, `.claude-plugin/plugin.json`, `mcp_config.json`, `.mcp.json.example`, `AGENTS.md`, `README.md`) = CC BY-NC-SA 4.0, plus an explicit **Anego Studios SIA / ModDB Hosting Permission** clause in `LICENSE` for `mods.vintagestory.at/terms` compatibility.
4. **Gitflow:** `master` (releases, `v0.2.2` at `1533971`) + `dev` (integration, `v0.2.3` local ahead of `origin/dev`) + `feature/*`/`chore/*` branches; remote `origin` = `https://github.com/FenixR/Vintage-Intelligence` (private, local author `FNXR <17206779+FenixR@users.noreply.github.com>`). Never commit directly to `master` or `dev`, and never merge/push without explicit user permission.
5. **CLI Parameter Binding:** `vsmod` binds JSON `--args` and `--flag` arguments to exact C# `camelCase` parameter names (case-insensitive, not `snake_case`, e.g., `vs_decompile_type --fullTypeName`), preserves value-type defaults on JSON `null`, and exits `1` on `"ERROR:"` responses.
6. **Anego Studios ToS & ModDB Compliance (`External Tool`):**
   - Decompilation (`ICSharpCode.Decompiler`) is local-only for modding per `anegostudios/vsapi` "read and learn" terms; never publish raw decompiled Anego code, game binaries, or vanilla/mod assets in git, docs, skills, releases, or ModDB listings.
   - Keep `assets/logo.svg` and any artwork 100% original (no VS textures/logos) and retain the *"Unofficial community tool — not affiliated with Anego Studios"* disclaimer in `LICENSE`, `README.md`, and `moddb/*`.
   - Publish on `mods.vintagestory.at` strictly under **External Tool** (never as a game mod), with an English description, public source link, zero obfuscated/malicious code, zero telemetry/credential upload, and transparent framing as a local developer validation & agent toolkit (not an AI content generator).
   - Keep `moddb/ModDBDescription.html` and `moddb/ModDBMeta.html` synced whenever tool count, supported VS versions, license terms, or capabilities change.

## Verification & Sandbox Gotchas
- **`mutator` hygiene:** Always pass `--max-workers 2` (prevents CPU saturation and `MSB3026` file locks) and never combine `--no-restore` with `--test-command`. Skip `SystemSmokeProcessRunner.cs:85–88` (`UseShellExecute`/`RedirectStandard*` hang Windows shell handle in `mutator`). Delete `.metrics/` and `target/` artifacts before committing. Permanently equivalent/OS-coupled survivors (`ConfigureAwait(false)` → `true`, Windows PID `0`/`1` guards, `WindowsClientSilencer` CoreAudio COM P/Invoke) are documented in `TestResults.MD` — do not re-chase them.
- **Live client `vs_debug_session` under CLI harness:** Each `run_command` shell runs inside a Windows Job Object that kills detached `Vintagestory.exe` children on exit. Keep `start` → `screenshot`/interaction → `stop` in a **single** `run_command` (MCP hosts keep the session alive until `action='stop'` or `maxLifetimeSeconds`).
- **Client sandbox auth:** Only check existence of `%LOCALAPPDATA%\VSModToolkit\sandbox\client-data\clientsettings.json` — never read, print, copy, or log it. If auth expires (~10s fast-fail), ask the user to re-login with `& "<path-to-Vintagestory.exe>" --dataPath "$env:LOCALAPPDATA\VSModToolkit\sandbox\client-data"`.
- **GUI screenshots:** `DebugBridgeModTemplate` must hook `EnumRenderStage.Done` (not `AfterFinalComposition`, which captures world/map without HUD, chat, hotbar, tooltips, or dialogs). Do not occlude client windows with `HWND_BOTTOM` on the interactive desktop (yields black `6136`-byte PNGs); keep default hidden Win32 desktop (`CreateDesktopW`, see `global/windows/hidden_desktop_no_interrupt`).

## Serena Project Memories
- `project/architecture_overview` — 3-project reflection parity, caching, and design rules (`BR-01`–`BR-10`).
- `project/vs_engine_facts_123` — Live-verified Vintage Story 1.22.7 / 1.23.0 engine, JSON, CLI, and Harmony mechanics.
- `project/milestone_roadmap` — Completed M1–M5 (`#1`–`#17`), `#16` polish, ModDB compliance docs, Point 4 dogfooding, `vs_export_merged_assets` + 500 MB hygiene, Stages 1–4 (`#18`–`#20`), history rewrite (`FNXR` + noreply email, root `moddb/`/`Specs.MD`, gitignored `docs/`), **`v0.1.0` release (`92bb11d`)**, and private GitHub repo `FenixR/Vintage-Intelligence`.
- `project/AssetIndexService/game-domain-alias-and-full-read` — `game:` → `survival:`/`creative:` alias expansion, full-asset read in patch simulator, and 1.23 `pan.json` move.
- `project/SandboxSmokeRunnerService/vs-cli-stdin-and-modcontainer-staging` — M3 CLI `--addModPath`, `ServerConsole` stdin `/stop`, `ModContainer` staging, and `main`/`debug` log dedup rules.
- `project/Porting/pereader-signatures-obsolete-and-sqlite-diff` — M4 PEReader signature/obsolete accessor rules, duplicate-key/JArray JSON diffing, and SQLite snippet fast path.
