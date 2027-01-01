# VintageStoryModding (`VSModToolkit`) — Agent Instructions

Last update-context: 26-12-31 22:12

## Stack & Layout
- **Runtime:** `.NET 10.0` (`net10.0`, C#).
- **Solution:** `VSModToolkit.slnx`
  - `src/VSModToolkit.Core/` — Domain logic, SQLite caching, `System.Reflection.Metadata`, `ICSharpCode.Decompiler`, `Newtonsoft.Json` relaxed parser, `FuzzySuggester`, shared helpers (`Shared/ToolkitInternalHelpers.cs`), and `[McpServerToolType]` / `[McpServerTool]` classes.
  - `src/VSModToolkit.MCP/` — Stdio MCP server (`ModelContextProtocol`). All console logging MUST route to `stderr` so `stdout` stays pure JSON-RPC.
  - `src/VSModToolkit.CLI/` — Reflection-driven CLI (`vsmod`) that auto-mirrors every `[McpServerTool]` in `Core`. Never add manual per-tool wiring in `CLI`.
  - `tests/VSModToolkit.Tests/` — `xUnit` + `FsCheck.Xunit` tests (`scripts/test.ps1`). Set `$env:VINTAGE_STORY` to a local VS folder to include live integration tests.
  - `scripts/` — `build.ps1`, `test.ps1`, `publish.ps1` (prunes portable `runtimes/` to desktop RIDs: `win-x64`, `linux-x64`, `osx-x64`, `osx-arm64`), `setup.ps1` (plus local gitignored `scripts/localpublish.ps1` & `.agents/skills/local-vs-dev-workflow/`, `.agents/skills/local-audit-vsmodtoolkit/`, `.agents/skills/local-vs-plan-feature/`, `.agents/skills/local-vs-goal/`, `.agents/skills/local-vs-release-docs/`, `.agents/skills/update-localcontext/`).
  - `templates/` — Embedded Tier 1–6 mod scaffolds (`theme`, `content`, `code` targeting `net10.0`).
  - `skills/` — 4 TDD-verified cross-harness skills (`modding-vintage-story`, `authoring-vs-json-assets`, `building-vs-code-mods`, `porting-and-debugging-vs-mods`) + 7 progressive `references/*.md` guides.
  - `plugin.json`, `.claude-plugin/plugin.json`, `mcp_config.json`, `.mcp.json.example`, `assets/logo.svg`, `assets/logo.png`, `README.md` — Cross-harness plugin, MCP manifests & full documentation.
  - `Specs.MD` — Approved design specification.
  - `moddb/` — Official Vintage Story ModDB (`External Tool`) front-page description (`ModDBDescription.html`) and submission metadata (`ModDBMeta.html`).

## Implemented MCP / CLI Tools (`16`)

| Tool | Purpose |
| :--- | :--- |
| `vs_list_installs` | List registered VS installs (`version`, `alias`, `tfm`, `api`, `modPaths`). |
| `vs_register_install` | Register/update a local VS folder (validates `VintagestoryAPI.dll`, TFM & version marker). |
| `vs_search_assets` | Search vanilla & modpack assets (SQLite FTS5, fuzzy hints on 0 matches). |
| `vs_read_asset` | Read vanilla/mod `.zip` asset (`assetPath`, relaxed-JSON norm, line slicing, binary guard). |
| `vs_search_api` | Search `PEReader`-indexed C# types, `VintagestoryAPI.xml` docs, and 1.23 `$type` defs. |
| `vs_decompile_type` | Decompile type/member via `ICSharpCode.Decompiler` (exact short-name & fuzzy hints). |
| `vs_scaffold_mod` | Scaffold Tier 1–6 mods (`theme`, `content`, `code` `net10.0`, optional `0Harmony`/net sync). |
| `vs_validate_mod` | Static/CIL validator: `modinfo`, relaxed JSON, `*byType`, `CLONE-TARGET-STATIC`, `PIE-TEXTURE-OBJECT`, `LANG-*`, `MOD-STRAY-SCRIPT`, `dotnet build` (`VINTAGE_STORY` set), 1.23 side isolation (`BR-05`), `NetworkContractScanner`. |
| `vs_simulate_patches` | Dry-run VS-extended `JsonPatch` w/ `dependsOn`, `condition`, `compatibility/`, collision diffs. |
| `vs_run_smoke_test` | Isolated `sandbox/` `server`/`client`/`multiplayer` smoke runner (`BR-07`/`BR-08`), allows `Server`-only `SIDE-DISABLED` in singleplayer `client`, paired log analysis. |
| `vs_debug_session` | Persistent loopback `VSModToolkitBridge` (`server`/`client`/`multiplayer`, `worldName` + `SoftExit`, `CreateDesktopW` + mute): `start`, `status`, `exec`, `inspect`, `probe_tooltip`, `interact` (GUI `controls`/snapshots/`_guiGate`, `FloatAttribute` coercion, `insert_slot` `<=0` clear, `set_block_entity_attr` `chunk.MarkModified()` + reflection fallback, `held_interact`, camera, window resize), `wait_ticks`, `screenshot`, `record` (`ffmpeg`), `logs`, `stop`. |
| `vs_audit_clone_parity` | Client-side 5-category clone-parity audit (`/audit_clone_parity`): textures/atlases (`{bakeLevel}` `1..4`, `BlockTextureAtlas`), translations, properties/codes, recipes, transforms (`LoadHeldItemModelMatrix`). |
| `vs_analyze_logs` | Multi-mod log parser w/ 6-source `modid` attribution & optional `pattern` grep (marked `eager` in `mcp_config.json`; call before raw log reads/greps). |
| `vs_diff_versions` | Binary C# API/`[Obsolete]` diff, vanilla JSON diff, `1.22.8 <-> 1.23.0` rules (`BR-09`), porting audit. |
| `vs_export_merged_assets` | Dump post-load merged assets + registry snapshots (`server`/`client`/`static`/`diff`, outside 500 MB cap). |
| `vs_package_mod` | Root-allowlist Release `.zip` packager (excludes stray scripts & game DLLs, SHA-256). |

## Hard Project Rules
1. **Relaxed JSON only for Vintage Story assets:** Vanilla VS `.json` files contain unquoted property names, `//` comments, and trailing commas. Always parse VS JSON via `VSModToolkit.Core.Assets.RelaxedJsonParser` (`Newtonsoft.Json`), never `System.Text.Json`.
2. **Zero redistributed game files & zero hardcoded local paths:** Never commit `VintagestoryAPI.dll`, vanilla assets, `.db` caches, or user drive paths (`L:\`, `S:\`) in `src/`, `tests/`, or `scripts/`. Game installs live in `%LOCALAPPDATA%\VSModToolkit\installs.json` (overridable via `VSMODTOOLKIT_HOME` for tests).
3. **Dual Non-Commercial License:** Code/tests/scripts (`src/`, `tests/`, `scripts/`) = PolyForm Noncommercial 1.0.0; Docs/skills/templates/assets/manifests (`moddb/`, `Specs.MD`, `skills/`, `templates/`, `assets/`, `plugin.json`, `.claude-plugin/plugin.json`, `mcp_config.json`, `.mcp.json.example`, `AGENTS.md`, `README.md`) = CC BY-NC-SA 4.0, plus an explicit **Anego Studios SIA / ModDB Hosting Permission** clause in `LICENSE` for `mods.vintagestory.at/terms` compatibility.
4. **Gitflow:** `master` (releases: `v0.3.0` tagged at `e7114be`; `0.4.0` merged locally, untagged/unpushed) + `dev` (integration) + `release/0.4.0` / `feature/*` / `chore/*`; remote `origin` = `https://github.com/FenixR/Vintage-Intelligence` (**public**, `SECURITY.md`, `.github/dependabot.yml`, `.github/workflows/ci.yml`, full security settings enabled, local author `FNXR <17206779+FenixR@users.noreply.github.com>`). Local ModDB archives live in gitignored `releases/`. Never commit directly to `master` or `dev`, and never merge/push without explicit user permission.
5. **CLI & MCP Parameter Binding:** `vsmod` binds JSON `--args` and `--flag` arguments to exact C# `camelCase` parameter names (case-insensitive, not `snake_case`, e.g., `vs_decompile_type --fullTypeName`), preserves value-type defaults on JSON `null`, and exits `1` on `"ERROR:"` responses. Primary MCP params `fullTypeName`/`assetPath`/`modPath` are nullable with explicit `ArgumentException` guards so misnamed calls (`typeName`, `path`) return actionable hints instead of opaque SDK errors.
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
- **Multi-session guards (`CrossProcessGuards.cs`):** Headless `server` runs are fully isolated. `client`/`multiplayer` runs share `sandbox/client-data/` via a cross-process FIFO lease queue (`sandbox/client-locks/`, `VSMOD_CLIENT_QUEUE_WAIT_SECONDS`, default `600s`; wait notices go to `stderr` so MCP `stdout` stays pure JSON-RPC; persistent debug sessions transfer lease ownership to spawned VS PID(s) and release on `stop`/expiry/dead PID). Shared bridge/dumper builds and SQLite cache rebuilds use `CrossProcessFileLock` (`<path>.lock`).
- **Known vanilla `1.23.0-rc.1` log noise:** `AiTaskButterflyRest.ShouldExecute()` `NullReferenceException` (`VSSurvivalMod\Entity\AITask\AiTaskButterflyRest.cs:119`, unguarded `block.VertexFlags.WindMode`) is vanilla background noise, not a target-mod error.

## Serena Project Memories
- `project/architecture_overview` — 3-project reflection parity, caching, and design rules (`BR-01`–`BR-10`).
- `project/vs_engine_facts_123` — Live-verified Vintage Story 1.22.8 / 1.23.0 engine, JSON, CLI, and Harmony mechanics.
- `project/milestone_roadmap` — Completed M1–M5 (`#1`–`#17`), `#16` polish, ModDB compliance docs, Point 4 dogfooding, `vs_export_merged_assets` + 500 MB hygiene, Stages 1–4 (`#18`–`#20`), history rewrite (`FNXR` + noreply email, root `moddb/`/`Specs.MD`, gitignored `docs/`), **`v0.1.0` release (`92bb11d`)**, and private GitHub repo `FenixR/Vintage-Intelligence`.
- `project/AssetIndexService/game-domain-alias-and-full-read` — `game:` → `survival:`/`creative:` alias expansion, full-asset read in patch simulator, and 1.23 `pan.json` move.
- `project/SandboxSmokeRunnerService/vs-cli-stdin-and-modcontainer-staging` — M3 CLI `--addModPath`, `ServerConsole` stdin `/stop`, `ModContainer` staging, and `main`/`debug` log dedup rules.
- `project/Porting/pereader-signatures-obsolete-and-sqlite-diff` — M4 PEReader signature/obsolete accessor rules, duplicate-key/JArray JSON diffing, and SQLite snippet fast path.
