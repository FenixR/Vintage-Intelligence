# VintageStoryModding (`VSModToolkit`) — Agent Instructions

## Stack & Layout
- **Runtime:** `.NET 10.0` (`net10.0`, C#).
- **Solution:** `VSModToolkit.slnx`
  - `src/VSModToolkit.Core/` — Domain logic, SQLite caching, `System.Reflection.Metadata`, `ICSharpCode.Decompiler`, `Newtonsoft.Json` relaxed parser, `FuzzySuggester`, and `[McpServerToolType]` / `[McpServerTool]` classes.
  - `src/VSModToolkit.MCP/` — Stdio MCP server (`ModelContextProtocol`). All console logging MUST route to `stderr` so `stdout` stays pure JSON-RPC.
  - `src/VSModToolkit.CLI/` — Reflection-driven CLI (`vsmod`) that auto-mirrors every `[McpServerTool]` in `Core`. Never add manual per-tool wiring in `CLI`.
  - `tests/VSModToolkit.Tests/` — `xUnit` + `FsCheck.Xunit` tests (`scripts/test.ps1`). Set `$env:VINTAGE_STORY` to a local VS folder to include live integration tests.
  - `scripts/` — `build.ps1`, `test.ps1`, `publish.ps1`, `setup.ps1`.
  - `docs/superpowers/` — Approved design specs (`specs/`) and milestone plans (`plans/`).

## Implemented MCP / CLI Tools (Milestone 1)

| Tool | Purpose |
| :--- | :--- |
| `vs_list_installs` | List registered local Vintage Story installs (`version`, `alias`, `tfm`, `api`, `modPaths`). |
| `vs_register_install` | Register/update a local VS folder (validates `VintagestoryAPI.dll`, detects TFM & version marker). |
| `vs_search_assets` | Search vanilla & modpack assets (SQLite FTS5, auto-upgrades cache when `includeModPaths=true`, fuzzy `Did you mean` hints on 0 matches). |
| `vs_read_asset` | Read vanilla or `.zip` mod asset by `domain:path` with optional relaxed-JSON normalization and line slicing. |
| `vs_search_api` | Search `PEReader`-indexed C# types (including nested `Outer+Inner`), `VintagestoryAPI.xml` docs, and 1.23 `$type` definitions. |
| `vs_decompile_type` | Decompile any vanilla/mod C# type or member via `ICSharpCode.Decompiler` (supports short & case-insensitive type names). |

## Hard Project Rules
1. **Relaxed JSON only for Vintage Story assets:** Vanilla VS `.json` files contain unquoted property names, `//` comments, and trailing commas. Always parse VS JSON via `VSModToolkit.Core.Assets.RelaxedJsonParser` (`Newtonsoft.Json`), never `System.Text.Json`.
2. **Zero redistributed game files & zero hardcoded local paths:** Never commit `VintagestoryAPI.dll`, vanilla assets, `.db` caches, or user drive paths (`L:\`, `S:\`) in `src/`, `tests/`, or `scripts/`. Game installs live in `%LOCALAPPDATA%\VSModToolkit\installs.json` (overridable via `VSMODTOOLKIT_HOME` for tests).
3. **Dual Non-Commercial License:** Code/tests/scripts (`src/`, `tests/`, `scripts/`) = PolyForm Noncommercial 1.0.0; Docs/skills/templates (`docs/`, `skills/`, `templates/`) = CC BY-NC-SA 4.0.
4. **Gitflow:** `master` (releases) + `dev` (integration) + `feature/*` branches. Never commit directly to `master` or `dev`, and never merge/push without explicit user permission.
5. **CLI Parameter Binding:** `vsmod` binds JSON `--args` and `--flag` arguments to exact C# `camelCase` parameter names (case-insensitive, not `snake_case`), preserves value-type defaults on JSON `null`, and exits `1` on `"ERROR:"` responses.

## Serena Project Memories
- `project/architecture_overview` — 3-project reflection parity, caching, and design rules (`BR-01`–`BR-10`).
- `project/vs_engine_facts_123` — Live-verified Vintage Story 1.22.7 / 1.23.0 engine, JSON, CLI, and Harmony mechanics.
- `project/milestone_roadmap` — Remaining Milestones 2–5 (`#6`–`#15`) and deferred polish backlog.
