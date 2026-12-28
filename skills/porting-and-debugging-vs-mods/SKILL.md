---
name: porting-and-debugging-vs-mods
description: Use when upgrading or porting Vintage Story mods between 1.21, 1.22.7, and 1.23.0, diagnosing crashes/errors/non-working or non-connecting features, resolving JsonPatch failures, troubleshooting modpack conflicts, or running smoke tests, in-game/interactive playtests, clean datapath checks, and feature screenshots
---

# Porting & Debugging Vintage Story Mods (`1.22.7` ↔ `1.23.0` & Modpacks)

Never raw-grep large modpack logs, edit live `VintagestoryData/Mods` (`BR-07`), or test `"side": "Client"` mods on `VintagestoryServer.exe` (`BR-08`).

## 6-Step Porting & Triage Pipeline

1. **Audit (`vs_diff_versions`):** Pass `fromVersion`, `toVersion`, `modPath` (folder or `.zip`). **Run even if `fromVersion` is unregistered locally** — `BR-09` runs all `PORT-123-*` rules plus live `toVersion` `TypeRef`/`MemberRef`/`FieldRef`/override and `JsonPatch` checks.
2. **Apply `1.22.7 -> 1.23.0` Fixes (`PORT-123-*`):**

| Rule | Breaking 1.23 Change & Exact Fix |
| :--- | :--- |
| **`PORT-123-TFM-NET10`** | Target `net10.0`; `<Private>false</Private>` on VS/Lib refs. |
| **`PORT-123-SIDE-ISOLATION`** | Runtime `api.Side == Client` does NOT satisfy `BR-05` — remove `Vintagestory.API.Client`/`Cairo`/`OpenTK` fields & direct CIL from server-loaded types (client-only `ModSystem` or `[MethodImpl(MethodImplOptions.NoInlining)]`). |
| **`PORT-123-ARMOR-OVERHAUL`** | `ItemWearable` is `[Obsolete]` — use `Wearable` + `ArmorBitStats` (`CollectibleBehaviorWearable`). Update `game:itemtypes/wearable/...` → `survival:itemtypes/wearable/...`. |
| **`PORT-123-FROMBYTES-SPANREADER`** | `FromBytes(BinaryReader, ...)` (`CS0619`) → `FromBytes(ref BinarySpanReader, ...)`. |
| **`PORT-123-TAGREGISTRY-LOCK`** | `CollectibleTagRegistry`/`EntityTagRegistry` lock before `AssetsFinalize` — register in `AssetsLoaded`. |
| **`PORT-123-ENTITY-MULTIPLY-DOMAIN`** | Prefix `multiply` `requiresNearbyEntityCodes`/`spawnEntityCodes` with `<domain>:`. |
| **`PORT-123-SHAPE-SHADE-FALSE`** | `"shade": false` is truly unshaded in 1.23 — remove unintentional flags. |
| **`PORT-123-DATA-ASSETS-DOLLAR-TYPE`** | Validate 1.23 `$type` `*Definition` classes in `abilities/` and `statetrees/` via `vs_search_api`. |
| **`PORT-123-TRANSITION-INATFLOAT`** | `TransitionableProperties.FreshHours`/`TransitionHours`: `NatFloat` → `INatFloat` (`MissingFieldException` on `1.23` from `1.22.7` DLL). For single universal DLL, assign via cached `FieldInfo.SetValue`. Ignore `JsonItemStack..ctor()` `PORT-API-OBSOLETE` on .NET 10 (`required` member initializer). |

3. **Simulate Patches (`vs_simulate_patches`):** Use `includeInstalledModpack: true` (or `extraModPathsCsv`) to catch modpack load-order collisions and shifted indices.
4. **Smoke Test (`vs_run_smoke_test`):** Layer modpacks via `extraModPathsCsv` in `sandbox/runs/` (`BR-07`). `mode: "server"` for server/universal; `mode: "client"` for `"side": "Client"` (`BR-08`). For live desktop playtests, use isolated `--dataPath="<temp>/clean_data"` with only the `.zip` in `Mods/` so `%appdata%\VintagestoryData\Mods` won't pollute logs.
5. **Interactive Debug (`vs_debug_session`):** Loopback session (`127.0.0.1` + token); client uses muted hidden desktop (`VSMOD_HIDDEN_DESKTOP=0`); `screenshot` hooks `EnumRenderStage.Done`. `multiplayer` auto-ops client. Pass `worldName` (e.g. `<mod>-repro`) to reuse a persistent sandbox world across `stop` → `start` for save/quit/reload bugs. Client-only `interact` fails fast on `side='server'`. `held_interact` takes `holdDurationMs`; `wait_ticks` auto-scales timeout. Test real interactions, not only commands; always `stop`.
6. **Analyze Logs (`vs_analyze_logs`):** Pass `targetModId` to isolate mod errors. Use `vs_search_assets`/`vs_read_asset`, never guessed disk `assets/` paths.

## Runtime Traps & Manual Client Playtests

- **`EntityItem.Itemstack` Sync:** Server assignment calls `TreeAttribute.SetItemstack()`, which does **not** mark `SyncedTreeAttribute` dirty. Call `entityItem.WatchedAttributes.MarkPathDirty("itemstack")`.
- **`WeatherSystemBase.GetPrecipitation()`:** Range is **`0.0`–`0.5`** (`Math.Max(0f, GetRainCloudness(...) - 0.5f)`), not `0.0`–`1.0`.
- **Manual Playtest Handoff:** Before asking the user to playtest, prepare a concise checklist covering all features and previously raised issues. On Windows, non-interactive CLI shell sessions can kill child GUIs on exit; stage to `temp/` and give the user a PowerShell command with existing `--dataPath` + `--addModPath` (warn on duplicate mod IDs).
