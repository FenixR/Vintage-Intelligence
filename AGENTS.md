# VintageStoryModding (`VSModToolkit`) — Agent Instructions

## Stack & Layout
- **Runtime:** `.NET 10.0` (`net10.0`, C#).
- **Solution:** `VSModToolkit.slnx`
  - `src/VSModToolkit.Core/` — All domain logic, SQLite caching, `System.Reflection.Metadata`, `ICSharpCode.Decompiler`, `Newtonsoft.Json` relaxed parser, and `[McpServerToolType]` / `[McpServerTool]` classes.
  - `src/VSModToolkit.MCP/` — Stdio MCP server (`ModelContextProtocol`). All console logging MUST route to `stderr` so `stdout` stays pure JSON-RPC.
  - `src/VSModToolkit.CLI/` — Reflection-driven CLI (`vsmod`) that auto-mirrors every `[McpServerTool]` in `Core`. Never add manual per-tool wiring in `CLI`.
  - `tests/VSModToolkit.Tests/` — `xUnit` + `FsCheck.Xunit` tests.
  - `scripts/` — `build.ps1`, `test.ps1`, `publish.ps1`, `setup.ps1`.
  - `docs/superpowers/` — Approved design specs (`specs/`) and milestone plans (`plans/`).

## Hard Project Rules
1. **Relaxed JSON only for Vintage Story assets:** Vanilla VS `.json` files contain unquoted property names, `//` comments, and trailing commas. Always parse VS JSON via `VSModToolkit.Core.Assets.RelaxedJsonParser` (`Newtonsoft.Json`), never `System.Text.Json`.
2. **Zero redistributed game files & zero hardcoded local paths:** Never commit `VintagestoryAPI.dll`, vanilla assets, `.db` caches, or user drive paths (`L:\`, `S:\`). All game installs live in `%LOCALAPPDATA%\VSModToolkit\installs.json` (overridable via `VSMODTOOLKIT_HOME` for tests).
3. **Dual Non-Commercial License:** Code/tests/scripts (`src/`, `tests/`, `scripts/`) = PolyForm Noncommercial 1.0.0; Docs/skills/templates (`docs/`, `skills/`, `templates/`) = CC BY-NC-SA 4.0.
4. **Gitflow:** `master` (releases) + `dev` (integration) + `feature/*` branches. Never commit directly to `master` or `dev`, and never merge/push without explicit user permission.
5. **CLI Parameter Binding:** `vsmod` binds JSON `--args` and `--flag` arguments to exact C# `camelCase` parameter names (case-insensitive, not `snake_case`).
