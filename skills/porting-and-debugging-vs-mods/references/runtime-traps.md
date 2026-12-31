# Verified Runtime Traps & Engine Quirks

Check this list when a mod compiles cleanly and passes static validation yet behaves unexpectedly in-game.

## `EntityItem.Itemstack` Server Sync

- Assigning `entityItem.Itemstack` on the server calls `TreeAttribute.SetItemstack()`, which does **not** mark `SyncedTreeAttribute` dirty.
- Symptom: clients see an old/empty stack or wrong item state after server-side modification.
- Fix: call `entityItem.WatchedAttributes.MarkPathDirty("itemstack")` immediately after modifying the stack.

## `WeatherSystemBase.GetPrecipitation()` Range

- Returns **`0.0`–`0.5`** (`Math.Max(0f, GetRainCloudness(...) - 0.5f)`), **not** `0.0`–`1.0`.
- Symptom: rainfall thresholds like `> 0.6` never trigger or fill rates stay half of expected.
- Fix: normalize or compare against `0.0`–`0.5`.

## Fast Projectile & Raycast Tunneling

- Checking only the projectile's resting position misses thin blocks (such as a water surface, glass pane, or fence).
- Symptom: flaming projectiles extinguish only if they land underwater, never when skimming or passing through a surface.
- Fix: sweep the segment between previous and current tick positions (e.g., midpoint/ray check) instead of sampling only the endpoint.

## Unlit / Cold Block vs Lit State Checks

- Checking only the block class (e.g., `BlockFirepit`, `BlockForge`, `BlockTorch`) treats unlit, cold, or empty blocks as active heat/ignition sources.
- Fix: verify the block entity's actual lit, burning, temperature, or fuel state before triggering ignition or crafting behavior.

## Held Interactions (`held_interact`)

- Confirming the draw/use animation played or `PreventDefault` fired does **not** prove the action actually completed.
- Always test with `held_interact` (`holdDurationMs`) and assert real end-state:
  - Item/ammo consumption actually decreased stack count.
  - Tool durability decreased as expected.
  - Spawned entity/projectile exists with expected attributes.
  - Server and client agree on the resulting inventory state.

## Known Vanilla `1.23.0-rc.1` Background Noise

- `AiTaskButterflyRest.ShouldExecute()` `NullReferenceException` (`VSSurvivalMod\Entity\AITask\AiTaskButterflyRest.cs:119`) is vanilla background noise in `1.23.0-rc.1` (still unguarded `block.VertexFlags.WindMode` access in RC1) — do not attribute it to your target mod.

## Targeted Log Triage (`vs_analyze_logs` `pattern`)

- Before grepping large sandbox logs manually, call `vs_analyze_logs` with `targetModId` and `pattern` (regex or substring, e.g., `Unable to initialize TextureSource` or `NullReferenceException`) to extract deduplicated, mod-attributed matches.

## Player-Only Server Console Commands

- Player-scoped commands (`/gamemode`, `/entity spawn`, inventory/look commands) throw `NullReferenceException` when dispatched from the headless server console stdin (`byPlayer == null`).
- Use `vs_debug_session` in `client` or `multiplayer` mode (with a connected player context) to run player-scoped interactions and commands.

## Side Declaration & Mod Loading Traps

- **`"side": "Server"` in singleplayer:** Singleplayer runs an integrated client and server, so `"side": "Server"` logs an expected `SIDE-DISABLED` warning on the client side. Prefer `"side": "Universal"` with `ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Server` when you want clean singleplayer load logs.
- **Unpacked `src/*.cs` Roslyn loader:** Dropping raw `.cs` source files into a mod folder triggers Vintage Story's built-in Roslyn source loader, which omits `0Harmony.dll`. Always compile and ship a prebuilt `.dll` instead.
- **`--addModPath` directory level:** Pass the **parent directory** containing `<modid>/` folders or `.zip` archives, not the mod folder itself.
- **`set_block` `game:air` fluid & soil trap:** Replacing a block with `game:air` does **not** clear `BlockLayersAccess.Fluid` (layer `2`) and skips block lifecycle hooks such as `OnCreatedFromSoil`. Clear the fluid layer explicitly when resetting waterlogged test cells.
- **`set_block_entity_attr` reflection fallback:** Non-persisted keys fall back to setting matching instance fields or properties directly via reflection, which can bypass custom setter side effects if a block entity only exposes a backing field. Verify live behavior (or trigger the block entity's own API/interaction) after mutating non-persisted state.
