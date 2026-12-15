# VSModToolkit — Vintage Story Modding Toolkit (`1.22.7` & `1.23.0`)

Portable `.NET 10` MCP server, reflection-parity CLI (`vsmod`), embedded Tier 1–6 mod scaffolds, and 4 TDD-verified cross-harness agent skills for creating, maintaining, and porting Vintage Story mods (from pure asset overrides and `JsonPatch` packs up to `.NET 10` C# `ModSystem` / `0Harmony` DLLs tested alongside large multi-mod packs).

---

## Prerequisites

- [.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- A legally obtained local **Vintage Story** installation (`1.22.7`, `1.23.0-pre`, or `1.21.x` baseline). Zero game binaries or assets are redistributed in this repository.

---

## Quickstart

```powershell
# 1. Verify .NET 10 SDK, build, publish MCP/CLI + plugin bundle, and register your local VS install
.\scripts\setup.ps1 -GamePaths "C:\Path\To\Vintagestory"

# 2. List all 12 tools via the reflection-parity CLI
dotnet .\publish\cli\vsmod.dll list-tools

# 3. Inspect registered installs
dotnet .\publish\cli\vsmod.dll vs_list_installs

# 4. Run offline unit & packaging tests (set $env:VINTAGE_STORY to include live integration tests)
.\scripts\test.ps1
```

Install profiles, SQLite caches, and isolated smoke-test sandboxes live in `%LOCALAPPDATA%\VSModToolkit` (overridable via `VSMODTOOLKIT_HOME`).

---

## Cross-Harness Plugin & MCP Setup

Run `.\scripts\publish.ps1` to produce portable binaries (`publish/mcp/`, `publish/cli/`) and a clean standalone plugin bundle at `publish/plugin/vsmodtoolkit/`.

| Harness | Installation / Registration |
| :--- | :--- |
| **Antigravity (`agy`)** | Point `plugins.json` or `agy plugin install` at `publish/plugin/vsmodtoolkit` (validated with `agy plugin validate publish/plugin/vsmodtoolkit --strict`). Uses `plugin.json`, `mcp_config.json`, `assets/logo.svg`, and `skills/`. |
| **Claude Code** | Register `.claude-plugin/plugin.json` for skills and copy `.mcp.json.example` to `.mcp.json` (gitignored) to wire the stdio MCP server. |
| **Cursor / VS Code / Gemini CLI / Codex** | Copy `.mcp.json.example` into your MCP server config and mount `skills/*/SKILL.md` (e.g. `.agents/skills/` or `~/.agents/skills/`), or invoke `dotnet publish/cli/vsmod.dll <tool> --args '{...}'` directly. |

---

## 12-Tool MCP / CLI Catalog

All tools are exposed identically over stdio MCP (`VSModToolkit.MCP.dll`) and CLI (`vsmod.dll` with `camelCase` flags or `--args '{...}'`).

| Tool | Purpose |
| :--- | :--- |
| `vs_list_installs` | List registered local Vintage Story installations (`version`, `alias`, `tfm`, `api`, `modPaths`). |
| `vs_register_install` | Register or update a local VS folder (validates `VintagestoryAPI.dll`, detects TFM & version). |
| `vs_search_assets` | Full-text search across vanilla and modpack assets (`SQLite FTS5` + fuzzy suggestions on 0 matches). |
| `vs_read_asset` | Read vanilla or `.zip` mod assets by `domain:path` with relaxed-JSON normalization and line slicing. |
| `vs_search_api` | Search `PEReader`-indexed C# types (including nested `Outer+Inner`), XML docs, and 1.23 `$type` definitions. |
| `vs_decompile_type` | Decompile any vanilla or mod C# type/member via `ICSharpCode.Decompiler`. |
| `vs_scaffold_mod` | Scaffold Tier 1–6 mods (`theme`, `content`, `code` `.NET 10`, optional `0Harmony`) with `<Private>false</Private>` refs. |
| `vs_validate_mod` | Offline validator: `modinfo.json`, relaxed JSON, `*byType` reachability, variant explosion, 1.23 `multiply`/`$type`, `dotnet build`, and 1.23 CIL side-isolation. |
| `vs_simulate_patches` | Dry-run VS-extended `JsonPatch` (`add`, `addmerge`, `addeach`, `remove`, `replace`, `copy`, `move`, `dependsOn`, `condition`, `compatibility/`) with modpack load-order collision attribution. |
| `vs_run_smoke_test` | Isolated `sandbox/runs/` headless server (`VintagestoryServer.exe`) and client (`Vintagestory.exe`) smoke runner with zero-copy `--addModPath` layering and Client-on-Server guard. |
| `vs_analyze_logs` | Multi-mod log parser (`server/client` `main`/`debug`/`crash`) with 6-source `modid` attribution isolating target-mod errors from background modpack noise. |
| `vs_diff_versions` | Binary C# API signature & `[Obsolete]` diff, vanilla relaxed-JSON schema diff, built-in `1.22.7 <-> 1.23.0` migration rules, and mod folder/`.zip` porting auditor. |

---

## 4 TDD-Verified Agent Skills (`skills/`)

Every skill is verified via `superpowers:writing-skills` RED→GREEN→REFACTOR subagent pressure testing.

| Skill | Scope | Word Budget |
| :--- | :--- | :--- |
| `modding-vintage-story` | 6-tier decision ladder, anti-guessing discipline, and specialist skill router. | `< 200` words |
| `authoring-vs-json-assets` | Tiers 1–3: `ModID`, relaxed JSON, `*byType` ordering, VS `JsonPatch`, 1.23 `Wearable`+`ArmorBitStats`, `multiply` domains, `$type` assets. | `< 500` words |
| `building-vs-code-mods` | Tiers 4–6: `.NET 10` `.csproj`, `ModSystem` lifecycle, `AssetsLoaded` tag registration, 1.23 strict side-isolation, `BinarySpanReader`, `0Harmony` cleanup. | `< 500` words |
| `porting-and-debugging-vs-mods` | `1.22.7 <-> 1.23.0` porting (`PORT-123-*`), modpack patch collisions, isolated sandbox smoke runs, and 6-source log attribution. | `< 500` words |

---

## License & Non-Commercial Release Notice

This repository is dual-licensed for free, non-commercial use (see [LICENSE](LICENSE)):

- **Code, MCP Server, CLI, Tests, and Scripts** (`src/`, `tests/`, `scripts/`, solution/project files): **PolyForm Noncommercial License 1.0.0**
- **Skills, Documentation, Vector Assets, and Mod Templates** (`skills/`, `docs/`, `templates/`, `assets/`, `AGENTS.md`, `README.md`): **Creative Commons Attribution-NonCommercial-ShareAlike 4.0 International (CC BY-NC-SA 4.0)**

Vintage Story is a trademark and copyrighted work of Anego Studios. This project contains zero Vintage Story binaries, vanilla assets, or third-party mods.
