---
name: building-vs-code-mods
description: Use when writing, compiling, or refactoring Vintage Story C# code mods, ModSystem classes, custom Blocks/Items/Behaviors/BlockEntities, Protobuf network packets, Cairo GuiDialogs, or 0Harmony patches
---

# Building Vintage Story C# Code Mods (Tiers 4–6, `.NET 10`)

Scaffold new C# mods via `vs_scaffold_mod` (`template: "code"`). Always inspect target vanilla classes via `vs_search_api` and `vs_decompile_type` before overriding methods or writing `[HarmonyPatch]`.

## `.csproj` Rules

- Target `<TargetFramework>net10.0</TargetFramework>`.
- Every game/Lib `<Reference>` (`VintagestoryAPI`, `VSSurvivalMod`, `VSEssentials`, `0Harmony`, `protobuf-net`, `cairo-sharp`) MUST set `<Private>false</Private>` so game DLLs are never bundled into the mod output.

## `ModSystem` Lifecycle Contract

| Hook | Required Responsibility |
| :--- | :--- |
| **`Start(ICoreAPI)`** | Register shared `Block`, `Item`, `BlockEntity`, `*Behavior`, and `INetworkAPI.RegisterChannel` (`[ProtoContract]` packets). Never register shared classes only on one side. |
| **`AssetsLoaded(ICoreAPI)`** | Register custom tags on `CollectibleTagRegistry` / `EntityTagRegistry` HERE. **NEVER mutate tag registries in `AssetsFinalize`** — 1.23 locks tag registries immediately after recipe loading and throws at runtime. |
| **`StartServerSide` / `StartClientSide`** | Side-specific events, commands, hotkeys, and UI hooks. |
| **`Dispose()`** | Call `harmony?.UnpatchAll(Mod.Info.ModID)` (NEVER parameterless `UnpatchAll()`, which wipes other mods' patches) and clear static caches/event handlers so singleplayer reloads never double-patch or leak state. |

## 1.23 Strict Server Side Isolation (`BR-05`)

Dedicated servers enforce strict side isolation. A `Universal` or `Server` class MUST NOT declare fields, parameters, or server-reachable CIL referencing `Vintagestory.API.Client`, `Cairo`, or `OpenTK` — even if "only instantiated in `StartClientSide`".

**Fix:** Split client GUI, rendering, hotkeys, and client Harmony patches into a dedicated client-only `ModSystem`:

```csharp
public sealed class QuickHudClientModSystem : ModSystem
{
    public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Client;
    public override void StartClientSide(ICoreClientAPI api) { /* client fields, GuiDialog, hotkeys */ }
}
```

Or isolate client calls behind `[MethodImpl(MethodImplOptions.NoInlining)]` helper methods in a separate client-only class never referenced by fields/signatures on the universal class.

## 1.23 Breaking Binary IO (`CS0619`)

`FromBytes(BinaryReader, ...)` on `Entity`, `ItemStack`, and `TreeAttribute` is `[Obsolete(..., true)]` (hard compile error in 1.23). Override or call `FromBytes(ref BinarySpanReader reader, ...)` (`Vintagestory.API.Datastructures`).

## Client-Server Config Sync & Networking

| Area | Contract |
| :--- | :--- |
| **Config Split** | `LoadModConfig<T>`/`StoreModConfig<T>` for mod settings; `api.World.Config` for engine-synced world settings. |
| **Authoritative Sync** | Load/validate on `StartServerSide`; push DTO on `PlayerNowPlaying` via `IServerNetworkChannel.SendPacket`. Client keeps read-only copy. |
| **Channel Symmetry** | Call `RegisterChannel` + `RegisterMessageType<T>()` in shared `Start(ICoreAPI)` in identical order on both sides. |
| **Protobuf DTOs** | `[ProtoContract]`, stable `[ProtoMember(n)]` tags, parameterless ctor, zero `Client`/`Cairo`/`OpenTK` fields. |
| **State vs Packets** | `WatchedAttributes`/`TreeAttribute` for persistent state; Protobuf packets for one-shot actions/config pushes. |
| **Side Flags** | Match `modinfo.json` `requiredOnClient`/`requiredOnServer` to channels (`Universal`+channels = both `true`). |

## Mandatory Verification Gate

1. Decompile every Harmony/override target first (`vs_decompile_type`).
2. Run `vs_validate_mod` (verifies `dotnet build` and `1.23-SIDE-VIOLATION` CIL isolation).
3. Run `vs_run_smoke_test` (`mode: "client"` for `"side": "Client"` mods per `BR-08`).
