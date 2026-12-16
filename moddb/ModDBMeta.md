# ModDB Submission Metadata (`mods.vintagestory.at`)

Reference sheet for publishing and maintaining `VSModToolkit` on the official **Vintage Story Mod Database** (`mods.vintagestory.at`). Use [ModDBDescription.md](ModDBDescription.md) for the front-page **Description** tab, while [README.md](../../README.md) remains the canonical GitHub documentation.

---

## 1. ModDB Form Fields

| Field | Value / Setting | Notes |
| :--- | :--- | :--- |
| **Asset / Submission Type** | `External Tool` | **Required.** Never submit as a normal Game Mod; `VSModToolkit` is a standalone `.NET 10` CLI/MCP tool, not a `Mods/` zip. |
| **Title** | `VSModToolkit - Modding, Validator & Porting Toolkit` | Clear, searchable, English title. |
| **Short Summary (`< 200` chars)** | `Offline .NET 10 CLI & MCP toolkit for VS 1.22.7/1.23.0: relaxed-JSON/CIL validator, JsonPatch simulator, isolated server/client smoke runner, and version diff.` | `160` chars; fits browse cards cleanly. |
| **Side** | `Universal` / `N/A` (if optional on External Tool) | Runs externally alongside client/server installs; does not load inside VS. |
| **Primary Tags / Categories** | `External Tool`, `Utility` (+ `Server` / `Modding` if offered by live form) | Select only tool/utility tags; avoid gameplay, survival, or worldgen tags. |
| **Supported Game Versions** | `1.22.7`, `1.23.0-pre` (plus `1.21.x` diff baseline) | Update whenever a new VS stable/preview release is verified. |
| **Source Code URL** | `<GITHUB_REPO_URL>` | **Strongly recommended:** public source link avoids closed-binary suspicion on ModDB. |
| **Issue Tracker URL** | `<GITHUB_REPO_URL>/issues` | Standard GitHub Issues URL. |
| **Homepage / Docs URL** | `<GITHUB_REPO_URL>#readme` | Points to GitHub `README.md` for full MCP/CLI reference. |
| **Logo / Thumbnail** | `assets/logo.svg` (or PNG export if ModDB rejects SVG) | 100% original vector anvil + code brackets; zero Anego/VS textures or logos. |

---

## 2. Release Archive & Upload Rules

- **Preferred release flow:** Host tagged source + `scripts/publish.ps1` standalone bundles on GitHub Releases, or upload a clean `publish/plugin/vsmodtoolkit/` archive (without a fake `modinfo.json` root).
- **Pre-upload hygiene check (MANDATORY):** Confirm the uploaded archive contains **zero** `Vintagestory*.dll` files, **zero** vanilla/mod `.json`/`.png`/`.ogg` assets, **zero** `*.db` FTS5 caches, **zero** `installs.json`, and **zero** `clientsettings.json` or credential files.
- **License file included:** `publish.ps1` copies root `LICENSE` (which includes Section 4 ModDB Hosting Permission for Anego Studios SIA) into `publish/plugin/vsmodtoolkit/LICENSE`.

---

## 3. Additional Disclaimers (Copy-Paste Ready)

### Unofficial Affiliation Disclaimer
> Vintage Story is a trademark and copyrighted work of Anego Studios. VSModToolkit is an unofficial community tool and is not affiliated with, endorsed by, or sponsored by Anego Studios.

### AI / LLM Transparency Note (ModDB Filter & Community Alignment)
> VSModToolkit is a deterministic `.NET 10` validation, patch-simulation, isolated smoke-testing, and version-diffing toolkit. It does not generate AI art or auto-publish mods. Its optional MCP server and agent skills exist to enforce real Vintage Story engine rules (`modinfo.json`, relaxed JSON, `*byType` order, 1.23 CIL side isolation, and `JsonPatch` compatibility) so fewer broken mods ever reach players.

### Local Decompilation & Third-Party Mod Copyright Notice
> Built-in C# inspection (`vs_decompile_type`) and modpack checks (`vs_search_assets`, `vs_simulate_patches`) run strictly locally and read-only against assemblies and mods already on your machine. Respect third-party mod licenses and Anego Studios' `vsapi` terms: never redistribute unmodified game files or reupload another author's mod without permission.

---

## 4. Pre-Publish Checklist

- [ ] `LICENSE` includes Section 4 (`Vintage Story ModDB Hosting Permission` for Anego Studios SIA).
- [ ] `ModDBDescription.md` is pure English, accurate to current tool count (`12` tools, `4` skills), and free of local drive paths.
- [ ] `scripts/test.ps1` passes (`102/102`, `0` warnings) and `agy plugin validate "publish/plugin/vsmodtoolkit" --strict --json` exits `0`.
- [ ] Release archive contains zero game binaries, zero vanilla/mod assets, and zero personal paths/credentials.
- [ ] Source Code URL (`<GITHUB_REPO_URL>`) is public before publishing on `mods.vintagestory.at`.
