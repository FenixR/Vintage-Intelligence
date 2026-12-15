---
name: porting-and-debugging-vs-mods
description: Use when upgrading or porting Vintage Story mods between 1.21, 1.22.7, and 1.23.0, diagnosing server or client crashes, resolving JsonPatch failures, or troubleshooting mod conflicts in multi-mod packs
---

# Porting & Debugging Vintage Story Mods (`1.22.7` ↔ `1.23.0` & Modpacks)

Never raw-grep multi-thousand-line modpack logs, never edit live `VintagestoryData/Mods` (`BR-07`), and never verify `"side": "Client"` mods on `VintagestoryServer.exe` (`BR-08`).

## 5-Step Porting & Triage Pipeline

1. **Audit First (`vs_diff_versions`):** Run `vs_diff_versions` with `fromVersion`, `toVersion`, and `modPath` (folder or `.zip`). **Do NOT skip when `fromVersion` (e.g. `1.22.7`) is unregistered locally** — `BR-09` still runs all built-in `PORT-123-*` rules plus live `toVersion` binary `TypeRef`/`MemberRef`/virtual-override and `JsonPatch` target verification.
2. **Apply `1.22.7 -> 1.23.0` Migration Fixes (`PORT-123-*`):**

| Rule | Breaking 1.23 Change & Exact Fix |
| :--- | :--- |
| **`PORT-123-TFM-NET10`** | Target `net10.0`; set `<Private>false</Private>` on all VS/Lib DLL refs. |
| **`PORT-123-SIDE-ISOLATION`** | Runtime `if (api.Side == Client)` checks do NOT satisfy `BR-05` — remove `Vintagestory.API.Client`/`Cairo`/`OpenTK` fields & direct CIL from server-loaded types (split into a client-only `ModSystem` or `[MethodImpl(MethodImplOptions.NoInlining)]` helper). |
| **`PORT-123-ARMOR-OVERHAUL`** | `ItemWearable` is `[Obsolete]` — migrate to `Wearable` + `ArmorBitStats` behaviors (`CollectibleBehaviorWearable`). Update `game:itemtypes/wearable/...` patches to `survival:itemtypes/wearable/...` (verify via `vs_search_assets`). |
| **`PORT-123-FROMBYTES-SPANREADER`** | Replace `FromBytes(BinaryReader, ...)` (`CS0619` error) with `FromBytes(ref BinarySpanReader, ...)`. |
| **`PORT-123-TAGREGISTRY-LOCK`** | `CollectibleTagRegistry`/`EntityTagRegistry` lock before `AssetsFinalize` — move tag registration to `AssetsLoaded`. |
| **`PORT-123-ENTITY-MULTIPLY-DOMAIN`** | Add explicit `<domain>:` prefixes to `multiply` `requiresNearbyEntityCodes` / `spawnEntityCodes`. |
| **`PORT-123-SHAPE-SHADE-FALSE`** | `"shade": false` is valid but now **truly unshaded** in 1.23 — remove unintentional `"shade": false` causing glowing/full-bright geometry. |
| **`PORT-123-DATA-ASSETS-DOLLAR-TYPE`** | Validate 1.23 `$type` `*Definition` classes in `abilities/` and `statetrees/` via `vs_search_api`. |

3. **Simulate Modpack Patches (`vs_simulate_patches`):** After `vs_validate_mod`, run `vs_simulate_patches` with `includeInstalledModpack: true` (or `extraModPathsCsv`) to catch 270-mod load-order collisions and shifted array indices.
4. **Isolated Sandbox Smoke Test (`vs_run_smoke_test`):** Layer modpacks zero-copy via `extraModPathsCsv` inside `sandbox/runs/` (`BR-07`). Run `mode: "server"` for server/universal mods and `mode: "client"` for `"side": "Client"` mods (`BR-08`).
5. **Attributed Log Analysis (`vs_analyze_logs`):** Pass `targetModId` across `server-main/crash` and `client-main/crash` logs so 6-source attribution isolates your mod's faults from background modpack noise.
