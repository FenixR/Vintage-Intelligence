# Visual Assets Guide (Textures, Shapes, Transforms & Colors)

JSON syntax checks cannot catch broken visuals. Always verify visual assets with live client screenshots after checking the rules below.

## Textures & `TextureSource` Crashes

- **Match every key:** Every `#key` face reference inside a shape file must exist in the block/item `textures` or `texturesByType` map (or be a composite/overlay key resolved by the variant). Missing keys log `TextureSource` errors and render purple/black `?` placeholders.
- **Explicit `<domain>:` prefixes:** Prefix cross-domain textures (`"game:block/wood/oak/planks"`). Relative paths resolve inside your own mod domain `assets/<modid>/textures/`.
- **Exact variant patterns & key order:** Verify `texturesByType` covers every generated variant combination, including crop growth stages (`-1`, `-2`, ...). Place specific patterns before broad wildcards (`"*"`) because VS matches `texturesByType` keys in order — a broad `"*"` entry placed too early leaks textures across stages. Use `vs_validate_mod` and inspect `client-main.log` via `vs_analyze_logs` for any `TextureSource` warnings.
- **No `#` prefix in `ShapeElementFace.Texture`:** When editing or generating shape JSON/meshes in C#, `ShapeElementFace.Texture` stores the texture key name without a leading `#` (the `#` prefix is only used inside shape JSON references).
- **Clean alpha cutouts:** Keep cutout foliage/crop PNGs crisp (no stray semi-transparent halos that sort incorrectly behind water or clouds).
- **Power-of-two / `32x32` norms:** Match vanilla pixel density (`32x32` standard block face, power-of-two dimensions) unless intentionally authoring a different resolution.

## Meshes & Shapes

- **1.23 true unshaded `"shade": false`:** In Vintage Story 1.23, `"shade": false` actually disables shading and looks flat/glowing in dark caves or daylight. Remove unintentional `"shade": false` flags unless creating emissive/fullbright accents.
- **Z-fighting:** Avoid coplanar overlapping faces (distance `< 0.01`). Offset overlay planes slightly (e.g., `0.005`–`0.02` units) or use a dedicated overlay texture layer.
- **Winding & normals:** Verify hollow boxes, slopes, and flat planes do not vanish from expected viewing angles due to inverted face culling or missing backside faces.
- **Pivots & bounds:** Set `rotationOrigin` at the real hinge/handle/center point before animating or rotating. Keep `from`/`to` within intended block bounds (`0`–`16`) unless the asset intentionally protrudes and has matching `collisionBox`/`selectionBox`.
- **Solid barrel tops:** Liquid/open-top containers that receive placed barrels or block attachments need `sidesolid.up: true` (or explicit `sidesolid` faces matching the visible surface) so placement checks succeed.

## Display & Hand Transforms

Check all four transform blocks whenever adding a custom shape or tall/wide item:

| Transform | Common Visual Bugs to Catch |
| :--- | :--- |
| **`guiTransform`** | Item tiny in slot, cropped at slot edge, rotated flat/edge-on, or floating off-center. |
| **`fpHandTransform`** | Blocks the center reticle, clips into the camera/chest, or points backwards. |
| **`tpHandTransform`** | Floats beside the hand, intersects the seraph's arm/shoulder, or points wrong axis. |
| **`groundTransform`** | Sinks below ground surface, hovers in mid-air, or tumbles sideways unnaturally. |

Take in-game screenshots showing the item in an inventory slot, held in first-person, dropped on the ground, and placed in-world (for blocks).

- **Transform matrix order split:** `guiTransform` and `groundTransform` apply `ModelTransform.AsMatrix` (`T * O * Rx * Ry * Rz * S * -O`), whereas held-item transforms (`fpHandTransform`, `tpHandTransform`, `tpOffHandTransform`) apply `O * S * (a + T) * RotateByXYZ(aRot + r) * -O` (default attachment `apRotY = -180°`). Always call `EnsureDefaultValues()` and compute centers from actual tesselated `MeshData` bounds when re-centering scaled clones. Because neutral attachment offsets `(0,0,0)` omit per-pose skeletal animation offsets, always confirm held-item alignment visually in-game when tuning transforms.

## Cloned-Variant Downstream Assets

When cloning items/blocks (e.g., tier or compat variants) in JSON or C#, every nested visual reference must be rewritten or verified — missing overrides fall back to broken textures or the base item:

| Nested Field | Common Clone Regression |
| :--- | :--- |
| **`waterTightContainerProps.texture.base`** | Missing/purple liquid texture in buckets, bowls, and barrels. |
| **`inPieProperties.texture`** (`{bakeLevel}`) | Must be a **plain string** (not `{"base": ...}`); `{bakeLevel}` expands to **`1`, `2`, `3`, `4`** (not `raw`/`partbaked`/`perfect`/`charred`). Missing a level renders purple/black on that bake state. |
| **`pie-single-*` & `incontainer-*` lang keys** | Pie filling names (`pie-single-<modid>:<item>-<state>`) resolve from **`assets/game/lang/en.json`**, not your mod domain. Nested liquids/items also require `incontainer-*` lang keys. |
| **`inContainerTexture.base`** | Blank/placeholder texture inside storage vessels or troughs. |
| **`juiceableProperties.pressedStack` / `liquidStack`** | Missing mash or juice texture after juicing/pressing. |
| **Hand & GUI transforms** | Cloned shape bounds differ from base item, causing `fpHandTransform`/`tpHandTransform`/`guiTransform` center drift. |

## Colors, Tints & Lighting

- **Biome & seasonal tints:** Set `climateColorMap` and `seasonColorMap` intentionally. Greyscale source textures rely on tint maps; pre-colored textures combined with a tint map double-multiply and look overly dark or muddy.
- **Liquid tints & flow UVs:** Custom water/fluid blocks using `climateWaterTint` or `waterFlags` follow liquid shader expectations (`ux`/`uy` UV layout and `flowVec` flow directions) — verify surface tinting and animated flow direction visually in-world.
- **`lightHsv` range trap:** Vintage Story `lightHsv` uses `[H, S, V]` where **`H` is `0–63`, `S` is `0–7`, and `V` is `0–31`** — **NOT** `0–255`. Out-of-range values produce blown-out white glare or wrong hue.
- **Lighting verification:** Inspect blocks and held items under both **daylight** and **dusk/night** lighting, not just raw hex values in JSON.
- **Textures with overlays:** Check cutout/overlay alignment at close range and from a few blocks away (mipmapping can bleed edge pixels if transparent border pixels carry wrong RGB colors).
