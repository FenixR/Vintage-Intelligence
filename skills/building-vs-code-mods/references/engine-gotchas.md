# Cross-Version (`1.22.8` ↔ `1.23.0`) & Engine Gotchas

## 1.23 Breaking Binary IO (`CS0619`)

- `FromBytes(BinaryReader, ...)` on `Entity`, `ItemStack`, and `TreeAttribute` is `[Obsolete(..., true)]` in Vintage Story 1.23.
- Replace with `FromBytes(ref BinarySpanReader reader, ...)` from `Vintagestory.API.Datastructures`.

## 1.23 Tag Registry Locking

- `CollectibleTagRegistry` and `EntityTagRegistry` lock before `AssetsFinalize(ICoreAPI)` runs.
- Register all custom collectible and entity tags inside `AssetsLoaded(ICoreAPI)` — registering in `AssetsFinalize` throws at startup.

## Atlas, Meshes & Colors

- **Cross-version map zoom:** Use `mapElem.ZoomLevel` (`ScaledZoomLevel` is `1.23`-only and breaks compilation or runtime on `1.22.8`).
- **RGBA byte order:** `LoadOrUpdateTextureFromRgba` expects `ColorUtil.ColorFromRgba(r, g, b, a)` — **not** `ColorUtil.ToRgba(a, r, g, b)`. Swapping the helper flips red/blue or alpha channels and produces discolored or invisible overlays.
- **Runtime atlas updates:** After `GetOrInsertTexture`, call `RegenMipMaps(texPos.atlasNumber)` and refresh cached meshes (`ShapeTesselatorManager`). Keep runtime-generated textures in `BlockTextureAtlas` — `BEHerbRack`, `inPieProperties`, `shelvable`, `GroundStorable`, `ContainerTextureSource`, and `FruitpressContentsRenderer`/`juiceTexPos` all read from `BlockTextureAtlas`.
- **`LoadedTexture` dimensions:** Set `Width` and `Height` on `LoadedTexture` before uploading pixel buffers to avoid zero-sized or clipped UI draws.

## Lang, UI & Harmony Hooks

- **Container & recipe naming:** Vanilla calls `Lang.Get("incontainer-...")` from multiple sites for bowls, buckets, barrels, and meals; postfix `BlockPie.GetHeldItemName` and `CookingRecipe.GetOutputName` when custom fillings/ingredients need dynamic display names.
- **Dialog properties & child bounds:** `GuiDialogBlockEntity.BlockEntityPosition` is a property (not a field). Compute child bounds inside `Composers["..."]` after `SingleComposer` is composed so bounds match the live container size.
- **Harmony overload ambiguity:** When patching overloaded methods such as `OnReceivedClientPacket`, query with `BindingFlags.DeclaredOnly` and pick the intended signature (typically longest parameter list) to avoid `AmbiguousMatchException`.

## Cloning & Recipe Registration

- **Shared clone state:** `CraftingRecipeIngredient.CloneTo()` copies a shared `deduplicationIndex` (reset to `-1` when cloning); `BlockDropItemStack.Clone()` shallow-copies `Quantity` (`NatFloat`). Always preserve `source.GetType()` when cloning specialized `CollectibleObject` subclasses.
- **Nested item/block codes:** Rewrite every nested output code on clones: `FruitPress`/`Squeezable.liquidItemCode`, `whenSpilled`, `SmeltedStack`, and `bakingProperties.resultCode`.
- **Recipe dedup & expansion:** Deduplicate cloned `GridRecipe` and `BarrelRecipe` entries and expand wildcards properly on `CookingRecipe`. Remember cooked pots switch class from `BlockCookingContainer` to `BlockCookedContainer`, and pie nutrition flattens across filling layers.

## Persistence, Physics & Worldgen

- **Save ordering on shutdown:** `ModSystem.Dispose()` runs **before** final chunk saving — never unpatch `ToTreeAttributes` inside `Dispose()` or custom block entity attributes will be silently dropped on exit. Mark modified chunks (`chunk.MarkModified()`) after direct block entity mutations (including `BlockEntityFirepit` slots/fuel).
- **Entity sync & combat ticks:** Call `WatchedAttributes.MarkPathDirty("itemstack")` after modifying `EntityItem.Itemstack` on the server. `EntityBehaviorPassivePhysics` sweeps at 60 Hz, and `EntityBehaviorHealth` applies a `500ms` `invulnerable` cooldown between DoT ticks.
- **Weather, fluids & vectors:** `WeatherSystemBase.GetPrecipitation()` returns `0.0–0.5`. Read liquids from `BlockLayersAccess.Fluid` (layer `2`). Match `"fire"` damage/block codes explicitly when checking ignition. `Vec3d.Add` mutates in place; derive hand-side offsets from `Yaw ± GameMath.PIHALF`.
- **Worldgen pass order:** `GenDeposits` (`EnumWorldGenPass.TerrainFeatures`) overwrites soil/rock layers previously placed by `GenBlockLayers` (`EnumWorldGenPass.Terrain`). When modifying terrain blocks or syncing custom surface layers, run your generator at `EnumWorldGenPass.Vegetation` with `ExecuteOrder = 0.3` (or after deposits complete).

## Offline Unit Testing & Coverage Setup

- Use a classic `.sln` (`dotnet new sln --format sln`) with `<ProjectReference>` to the mod `.csproj` and `coverlet.collector` `6.0.4`.
- For offline restores: `dotnet restore --source "$env:USERPROFILE\.nuget\packages"`.
- Keep core math, parsing, validation, and state transitions in pure C# classes decoupled from `ICoreAPI` so unit tests run headlessly in seconds.

## UI (`GuiDialog` / Cairo) Visual Rules

- **GUI scale & clipping:** Compute `ElementBounds` with relative anchoring and padding rather than hardcoded pixel positions that overlap or clip at different GUI scales or window resolutions.
- **Parchment contrast:** Check text colors and backgrounds against Vintage Story's dark parchment palette (`GuiStyle`) — light text on light panels or dark text on dark overlays becomes unreadable.
- **Tooltip honesty:** Ensure every dynamic tooltip or dialog label reads directly from live config/item stats so displayed numbers never drift from actual behavior.
- **HUD & dialog screenshots:** When capturing UI, HUD, chat, hotbar, tooltips, or open `GuiDialog`s via a render hook, capture at `EnumRenderStage.Done` — earlier stages (such as `AfterFinalComposition`) omit UI overlays completely.
