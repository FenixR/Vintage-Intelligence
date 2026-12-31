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
