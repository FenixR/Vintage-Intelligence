# Visual Assets Guide (Textures, Shapes, Transforms & Colors)

JSON syntax checks cannot catch broken visuals. Always verify visual assets with live client screenshots after checking the rules below.

## Textures & `TextureSource` Crashes

- **Match every key:** Every `#key` face reference inside a shape file must exist in the block/item `textures` or `texturesByType` map (or be a composite/overlay key resolved by the variant). Missing keys log `TextureSource` errors and render purple/black `?` placeholders.
- **Explicit `<domain>:` prefixes:** Prefix cross-domain textures (`"game:block/wood/oak/planks"`). Relative paths resolve inside your own mod domain `assets/<modid>/textures/`.
- **Exact variant patterns:** Verify `texturesByType` covers every generated variant combination, including crop growth stages (`-1`, `-2`, ...). Use `vs_validate_mod` and inspect `client-main.log` via `vs_analyze_logs` for any `TextureSource` warnings.
- **Clean alpha cutouts:** Keep cutout foliage/crop PNGs crisp (no stray semi-transparent halos that sort incorrectly behind water or clouds).
- **Power-of-two / `32x32` norms:** Match vanilla pixel density (`32x32` standard block face, power-of-two dimensions) unless intentionally authoring a different resolution.

## Meshes & Shapes

- **1.23 true unshaded `"shade": false`:** In Vintage Story 1.23, `"shade": false` actually disables shading and looks flat/glowing in dark caves or daylight. Remove unintentional `"shade": false` flags unless creating emissive/fullbright accents.
- **Z-fighting:** Avoid coplanar overlapping faces (distance `< 0.01`). Offset overlay planes slightly (e.g., `0.005`–`0.02` units) or use a dedicated overlay texture layer.
- **Winding & normals:** Verify hollow boxes, slopes, and flat planes do not vanish from expected viewing angles due to inverted face culling or missing backside faces.
- **Pivots & bounds:** Set `rotationOrigin` at the real hinge/handle/center point before animating or rotating. Keep `from`/`to` within intended block bounds (`0`–`16`) unless the asset intentionally protrudes and has matching `collisionBox`/`selectionBox`.

## Display & Hand Transforms

Check all four transform blocks whenever adding a custom shape or tall/wide item:

| Transform | Common Visual Bugs to Catch |
| :--- | :--- |
| **`guiTransform`** | Item tiny in slot, cropped at slot edge, rotated flat/edge-on, or floating off-center. |
| **`fpHandTransform`** | Blocks the center reticle, clips into the camera/chest, or points backwards. |
| **`tpHandTransform`** | Floats beside the hand, intersects the seraph's arm/shoulder, or points wrong axis. |
| **`groundTransform`** | Sinks below ground surface, hovers in mid-air, or tumbles sideways unnaturally. |

Take in-game screenshots showing the item in an inventory slot, held in first-person, dropped on the ground, and placed in-world (for blocks).

## Cloned-Variant Downstream Assets

When cloning items/blocks (e.g., tier or compat variants) in JSON or C#, every nested visual reference must be rewritten or verified — missing overrides fall back to broken textures or the base item:

| Nested Field | Common Clone Regression |
| :--- | :--- |
| **`waterTightContainerProps.texture.base`** | Missing/purple liquid texture in buckets, bowls, and barrels. |
| **`inPieProperties.texture`** (`{bakeLevel}`) | Missing texture on one or more bake levels (`raw`, `partbaked`, `perfect`, `charred`). |
| **`inContainerTexture.base`** | Blank/placeholder texture inside storage vessels or troughs. |
| **`juiceableProperties.pressedStack` / `liquidStack`** | Missing mash or juice texture after juicing/pressing. |
| **Hand & GUI transforms** | Cloned shape bounds differ from base item, causing `fpHandTransform`/`tpHandTransform`/`guiTransform` center drift. |

## Colors, Tints & Lighting

- **Biome & seasonal tints:** Set `climateColorMap` and `seasonColorMap` intentionally. Greyscale source textures rely on tint maps; pre-colored textures combined with a tint map double-multiply and look overly dark or muddy.
- **`lightHsv` range trap:** Vintage Story `lightHsv` uses `[H, S, V]` where **`H` is `0–63`, `S` is `0–7`, and `V` is `0–31`** — **NOT** `0–255`. Out-of-range values produce blown-out white glare or wrong hue.
- **Lighting verification:** Inspect blocks and held items under both **daylight** and **dusk/night** lighting, not just raw hex values in JSON.
- **Textures with overlays:** Check cutout/overlay alignment at close range and from a few blocks away (mipmapping can bleed edge pixels if transparent border pixels carry wrong RGB colors).
