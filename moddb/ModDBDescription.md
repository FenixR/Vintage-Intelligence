# VSModToolkit -- Vintage Story Modding & Validation Toolkit (`1.22.7` & `1.23.0`)

`VSModToolkit` is a free, open-source `.NET 10` developer CLI (`vsmod`), stdio MCP server, mod scaffolder, static/CIL validator, `JsonPatch` simulator, isolated server/client smoke runner, and `1.22.7 <-> 1.23.0` porting auditor for **Vintage Story** modders (`1.21.x`, `1.22.7`, and `1.23.0-pre`).

> **Important -- External Developer Tool (Not an In-Game Mod):**
> Do **NOT** drop this archive into your Vintage Story `Mods/` folder. `VSModToolkit` is an **External Tool** that runs locally via `.NET 10` CLI or MCP alongside your own legally owned Vintage Story installation.

---

## Transparency: What This Tool Is (and Is Not)

- **Built to prevent broken mods, not generate spam:** `VSModToolkit` does **not** generate AI art/textures or mass-upload mods. It is a deterministic verification and inspection toolkit (usable directly from the command line by human modders, CI pipelines, or coding agents via MCP + 4 optional workflow skills).
- **Real engine checks over guesswork:** Every validator, patch simulator, and diff check runs offline against your own local game install's assemblies and JSON assets, followed by optional isolated server/client launch verification and per-`modid` log attribution.

---

## Capabilities Overview (14 Tools)

| Category | Tools | What They Do |
| :--- | :--- | :--- |
| **Multi-Version Registry** | `vs_list_installs`, `vs_register_install` | Register multiple local Vintage Story installs (`1.21.x`, `1.22.7`, `1.23.0-pre`) with aliases, TFM detection, and modpack paths. |
| **Asset & C# API Inspection** | `vs_search_assets`, `vs_read_asset`, `vs_search_api`, `vs_decompile_type` | SQLite FTS5 search across vanilla + `.zip` mod assets (relaxed JSON normalized), `PEReader` C# API + XML doc search, and local-only `ICSharpCode.Decompiler` inspection. |
| **Scaffolding & Validation** | `vs_scaffold_mod`, `vs_validate_mod` | Scaffold Tier 1-6 mods (`theme`, `content`, `.NET 10` `code`, optional `0Harmony`); offline relaxed JSON, `*byType` reachability, variant explosion, 1.23 `$type`/`multiply`, and 1.23 CIL side-isolation checks. |
| **Modpack Patch Simulation** | `vs_simulate_patches` | Dry-run VS-extended `JsonPatch` (`add`, `addmerge`, `addeach`, `dependsOn`, `condition`, `compatibility/`) across a full modpack in load order with collision diffs. |
| **Isolated Smoke & Log Triage** | `vs_run_smoke_test`, `vs_analyze_logs` | Zero-copy `--addModPath` headless `VintagestoryServer.exe` & client `Vintagestory.exe` smoke runs (`BR-08` side-mismatch guard) + 6-source `modid` error attribution. |
| **Porting & Version Diff** | `vs_diff_versions` | Binary C# API signature/`[Obsolete]` diff, vanilla JSON schema diff, built-in `1.22.7 <-> 1.23.0` migration rules, and mod folder/`.zip` porting audit. |
| **Merged Asset Export & Diff** | `vs_export_merged_assets` | Export post-load merged assets & C# `AssetsLoaded`/`AssetsFinalize`/`StartServerSide` registry snapshots (rewritten per world, excluded from 500 MB `cache/`+`sandbox/` cap) across `1.21.x`, `1.22.7`, and `1.23.0-pre`, plus `mode='diff'` server-vs-client drift comparison. |
| **Release Packaging** | `vs_package_mod` | Optional validate-first & Release `.csproj` build, dev-file and game-DLL exclusion, root `modinfo.json` check, and atomic `<modId>-<version>.zip` output with SHA-256 summary. |

Includes **4 optional agent skills** (`skills/`): `modding-vintage-story`, `authoring-vs-json-assets`, `building-vs-code-mods`, and `porting-and-debugging-vs-mods`.

---

## Requirements & Quick Start

- **[.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)**
- One or more legally obtained local **Vintage Story** installations containing `VintagestoryAPI.dll`.

```powershell
# 1. Register your local Vintage Story install
dotnet .\publish\cli\vsmod.dll vs_register_install --gamePath "C:\Games\Vintagestory" --alias stable122

# 2. Validate a mod offline (JSON, *byType reachability, 1.23 CIL side-isolation, dotnet build)
dotnet .\publish\cli\vsmod.dll vs_validate_mod --modPath "C:\Mods\MyMod" --version stable122 --buildCode true

# 3. Dry-run patches against your modpack in load order
dotnet .\publish\cli\vsmod.dll vs_simulate_patches --modPath "C:\Mods\MyMod" --version stable122 --includeInstalledModpack true

# 4. Run an isolated headless server smoke test & inspect attributed logs
dotnet .\publish\cli\vsmod.dll vs_run_smoke_test --modPath "C:\Mods\MyMod" --version stable122 --mode server
```

For full MCP setup (Antigravity, Claude Code, stdio JSON-RPC), CLI parameters, and workflow examples, see the **GitHub `README.md`**.

---

## Privacy, Security & Anego Studios Compliance

- **100% local & open-source:** Zero telemetry, zero remote servers, zero obfuscated binaries.
- **Zero redistributed game files:** Ships no `Vintagestory*.dll`, vanilla assets, or third-party mods. Local decompilation (`ICSharpCode.Decompiler`) operates strictly read-only on your own local game copy for modding study, per Anego Studios' `vsapi` terms.
- **Credential safety:** Local sandbox client data (`%LOCALAPPDATA%\VSModToolkit\sandbox\client-data\clientsettings.json`) stays strictly on your machine and is never read, printed, or uploaded by the toolkit.

---

## License & Disclaimer

Dual-licensed for free, non-commercial use:
- **Code, MCP Server, CLI, Tests & Scripts:** **PolyForm Noncommercial License 1.0.0**
- **Docs, Skills, Templates, Assets & Manifests:** **Creative Commons Attribution-NonCommercial-ShareAlike 4.0 (CC BY-NC-SA 4.0)**
- **ModDB Hosting Permission:** `LICENSE` explicitly grants Anego Studios SIA permission to host and distribute this project free of charge via `mods.vintagestory.at` under the Vintage Story ModDB Terms of Use.

Vintage Story is a trademark and copyrighted work of Anego Studios. **This is an unofficial community project and is not affiliated with, endorsed by, or sponsored by Anego Studios.**
