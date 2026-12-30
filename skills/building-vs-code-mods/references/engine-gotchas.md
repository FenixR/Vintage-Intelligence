# Cross-Version (`1.22.8` ↔ `1.23.0`) & Engine Gotchas

## 1.23 Breaking Binary IO (`CS0619`)

- `FromBytes(BinaryReader, ...)` on `Entity`, `ItemStack`, and `TreeAttribute` is `[Obsolete(..., true)]` in Vintage Story 1.23.
- Replace with `FromBytes(ref BinarySpanReader reader, ...)` from `Vintagestory.API.Datastructures`.

## 1.23 Tag Registry Locking

- `CollectibleTagRegistry` and `EntityTagRegistry` lock before `AssetsFinalize(ICoreAPI)` runs.
- Register all custom collectible and entity tags inside `AssetsLoaded(ICoreAPI)` — registering in `AssetsFinalize` throws at startup.

## Map Zoom & Texture RGBA Byte Order

- **Cross-version map zoom:** Use `mapElem.ZoomLevel` (`ScaledZoomLevel` is `1.23`-only and breaks compilation or runtime on `1.22.8`).
- **RGBA byte order:** `LoadOrUpdateTextureFromRgba` expects `ColorUtil.ColorFromRgba(r, g, b, a)` — **not** `ColorUtil.ToRgba(a, r, g, b)`. Swapping the helper flips red/blue or alpha channels and produces discolored or invisible overlays.

## Worldgen Layer Overwrite

- `GenDeposits` (`EnumWorldGenPass.TerrainFeatures`) overwrites soil/rock layers previously placed by `GenBlockLayers` (`EnumWorldGenPass.Terrain`).
- When modifying terrain blocks or syncing custom surface layers, run your generator at `EnumWorldGenPass.Vegetation` with `ExecuteOrder = 0.3` (or after deposits complete).

## Offline Unit Testing & Coverage Setup

- Use a classic `.sln` (`dotnet new sln --format sln`) with `<ProjectReference>` to the mod `.csproj` and `coverlet.collector` `6.0.4`.
- For offline restores: `dotnet restore --source "$env:USERPROFILE\.nuget\packages"`.
- Keep core math, parsing, validation, and state transitions in pure C# classes decoupled from `ICoreAPI` so unit tests run headlessly in seconds.

## UI (`GuiDialog` / Cairo) Visual Rules

- **GUI scale & clipping:** Compute `ElementBounds` with relative anchoring and padding rather than hardcoded pixel positions that overlap or clip at different GUI scales or window resolutions.
- **Parchment contrast:** Check text colors and backgrounds against Vintage Story's dark parchment palette (`GuiStyle`) — light text on light panels or dark text on dark overlays becomes unreadable.
- **Tooltip honesty:** Ensure every dynamic tooltip or dialog label reads directly from live config/item stats so displayed numbers never drift from actual behavior.
- **HUD & dialog screenshots:** When capturing UI, HUD, chat, hotbar, tooltips, or open `GuiDialog`s via a render hook, capture at `EnumRenderStage.Done` — earlier stages (such as `AfterFinalComposition`) omit UI overlays completely.
