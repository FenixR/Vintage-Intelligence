---
name: building-vs-code-mods
description: Use when writing, compiling, or refactoring Vintage Story C# code mods, csproj files, ModSystem classes, custom Blocks/Items/Behaviors/BlockEntities, right-click interactions, worldgen, map overlays, Universal/side isolation, config sync, Protobuf network packets, Cairo GuiDialogs, or 0Harmony patches
---

# Building Vintage Story C# Code Mods (Tiers 4–6, `.NET 10`)

Scaffold C# mods via `vs_scaffold_mod` (`template: "code"`). Always run `vs_search_api` before `vs_decompile_type` (never guess types/members) and `vs_search_assets`/`vs_read_asset` (never guess disk paths).

## `.csproj` Rules

- Target `<TargetFramework>net10.0</TargetFramework>`; set `<Private>false</Private>` on every game/Lib `<Reference>` (`VintagestoryAPI`, `VSSurvivalMod`, `VSEssentials`, `0Harmony`, `protobuf-net`, `cairo-sharp`).
- Add explicit `using System;` and zip Release builds (`<ZipDirectory>`) for `vs_run_smoke_test(buildCode: false)` — Roslyn source loader lacks `0Harmony.dll` and `<ImplicitUsings>`.

## `ModSystem` Lifecycle Contract

| Hook | Required Responsibility |
| :--- | :--- |
| **`Start(ICoreAPI)`** | Register shared `Block`, `Item`, `BlockEntity`, `*Behavior`, and `INetworkAPI.RegisterChannel` (`[ProtoContract]` packets). |
| **`AssetsLoaded(ICoreAPI)`** | Register `CollectibleTagRegistry` / `EntityTagRegistry` tags HERE. **NEVER in `AssetsFinalize`** — 1.23 locks them and throws. |
| **`StartServerSide` / `StartClientSide`** | Side-specific events, commands, hotkeys, UI hooks. |
| **`Dispose()`** | Call `harmony?.UnpatchAll(Mod.Info.ModID)` (never parameterless `UnpatchAll()`) and clear static caches/handlers. |

## 1.23 Strict Server Side Isolation (`BR-05`)

`Universal`/`Server` classes MUST NOT declare fields, parameters, or server-reachable CIL referencing `Vintagestory.API.Client`, `Cairo`, or `OpenTK`. Split client GUI, rendering, hotkeys, and client Harmony patches into a client-only `ModSystem` (or `[MethodImpl(MethodImplOptions.NoInlining)]` helper):

```csharp
public sealed class QuickHudClientModSystem : ModSystem
{
    public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Client;
    public override void StartClientSide(ICoreClientAPI api) { /* client fields, GuiDialog, hotkeys */ }
}
```

For server-side logic without singleplayer `SIDE-DISABLED` warnings, set `"side": "Universal"` in `modinfo.json` and isolate server/client `ModSystem`s via `ShouldLoad`.

## 1.23 Breaking Binary IO (`CS0619`)

`FromBytes(BinaryReader, ...)` on `Entity`/`ItemStack`/`TreeAttribute` is `[Obsolete(..., true)]`. Use `FromBytes(ref BinarySpanReader reader, ...)` (`Vintagestory.API.Datastructures`).

## Client-Server Config Sync & Networking

| Area | Contract |
| :--- | :--- |
| **Config Split** | `LoadModConfig<T>`/`StoreModConfig<T>` (mod); `api.World.Config` (synced world). |
| **Authoritative Sync** | Load on `StartServerSide`; push DTO on `PlayerNowPlaying` via `IServerNetworkChannel.SendPacket`. |
| **Channel Symmetry** | `RegisterChannel` + `RegisterMessageType<T>()` in shared `Start(ICoreAPI)`, same order both sides. |
| **Protobuf DTOs** | `[ProtoContract]`, stable `[ProtoMember(n)]`, parameterless ctor, zero `Client`/`Cairo`/`OpenTK` fields. |
| **State vs Packets** | `WatchedAttributes`/`TreeAttribute` (persistent); Protobuf (one-shot/config). |
| **Side Flags** | Match `requiredOnClient`/`requiredOnServer` to channels (`Universal`+channels = both `true`). |

## Cross-Version (`1.22.7` ↔ `1.23.0`) & Engine Gotchas

- **Map zoom:** Use `mapElem.ZoomLevel` (`ScaledZoomLevel` is `1.23`-only).
- **Map RGBA:** `LoadOrUpdateTextureFromRgba` expects `ColorUtil.ColorFromRgba(r,g,b,a)` (not `ToRgba(a,r,g,b)`).
- **Worldgen:** `GenDeposits` (`TerrainFeatures`) overwrites `GenBlockLayers` (`Terrain`) soil. Sync at `EnumWorldGenPass.Vegetation`, `ExecuteOrder = 0.3`.

## Offline Testing & Coverage

- Classic `.sln` (`dotnet new sln --format sln`), `<ProjectReference>` to mod `.csproj`, `coverlet.collector` `6.0.4`.
- Offline restore: `dotnet restore --source "$env:USERPROFILE\.nuget\packages"`.
- **Logic vs glue:** Keep parsing, math, validation, and state transitions in pure C# helpers for headless unit tests; keep `ModSystem`, `BlockEntity`, and `[HarmonyPatch]` hooks thin (tested via `vs_debug_session`).

## Mandatory Verification Gate

1. Decompile Harmony/override targets (`vs_decompile_type`).
2. Run `vs_validate_mod` (`dotnet build` + `1.23-SIDE-VIOLATION`).
3. Run `vs_run_smoke_test` (`mode: "client"` for `"side": "Client"`, `BR-08`).
