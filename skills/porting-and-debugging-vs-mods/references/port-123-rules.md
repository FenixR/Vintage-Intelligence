# `1.22.8` → `1.23.0` Porting Rules (`PORT-123-*`)

Run `vs_diff_versions` first — even when `fromVersion` is not registered locally, `BR-09` evaluates every rule below alongside live `toVersion` `TypeRef`/`MemberRef`/`FieldRef`, override, and `JsonPatch` checks.

| Rule | Breaking 1.23 Change & Exact Fix |
| :--- | :--- |
| **`PORT-123-TFM-NET10`** | Target `<TargetFramework>net10.0</TargetFramework>`; set `<Private>false</Private>` on every VS/Lib reference. |
| **`PORT-123-SIDE-ISOLATION`** | Runtime `api.Side == Client` does **NOT** satisfy `BR-05`. Remove `Vintagestory.API.Client`, `Cairo`, and `OpenTK` fields and direct CIL from server-loaded types (split into a client-only `ModSystem` or `[MethodImpl(MethodImplOptions.NoInlining)]` helper). |
| **`PORT-123-ARMOR-OVERHAUL`** | `ItemWearable` is `[Obsolete]` — use `Wearable` + `ArmorBitStats` (`CollectibleBehaviorWearable`) and `protectionTiersByType`. Update `game:itemtypes/wearable/...` → `survival:itemtypes/wearable/...`. |
| **`PORT-123-FROMBYTES-SPANREADER`** | `FromBytes(BinaryReader, ...)` (`CS0619`) → `FromBytes(ref BinarySpanReader, ...)` (`Vintagestory.API.Datastructures`). |
| **`PORT-123-TAGREGISTRY-LOCK`** | `CollectibleTagRegistry` and `EntityTagRegistry` lock before `AssetsFinalize` — register tags in `AssetsLoaded`. |
| **`PORT-123-ENTITY-MULTIPLY-DOMAIN`** | Prefix every `multiply` `requiresNearbyEntityCodes`, `spawnEntityCodes`, and `spawnEntityCode` entry with `<domain>:`. |
| **`PORT-123-SHAPE-SHADE-FALSE`** | `"shade": false` is truly unshaded in 1.23 — remove unintentional flags unless designing emissive/fullbright accents. |
| **`PORT-123-DATA-ASSETS-DOLLAR-TYPE`** | Validate 1.23 `$type` `*Definition` classes in `abilities/` and `statetrees/` via `vs_search_api`. |
| **`PORT-123-TRANSITION-INATFLOAT`** | `TransitionableProperties.FreshHours` / `TransitionHours` changed from `NatFloat` to `INatFloat` (throws `MissingFieldException` on `1.23` when compiled against `1.22.8`). For a single universal DLL, assign via cached `FieldInfo.SetValue`. |
| **`PORT-123-MAP-ZOOM`** | `MapLayer.ScaledZoomLevel` is `1.23`-only; use `ZoomLevel` if targeting `1.22.8` as well. |
| **`PORT-123-MODINFO-GAME-DEP`** | `1.23.0-rc.1` drops external origins/patches when `modinfo.json` omits `"dependencies": { "game": "" }` or across a second world switch without restarting the client. |
| **`PORT-123-BLOCKACCESSOR-OBSOLETE`** | `blockAccessor.GetBlock(x, y - 1, z, 1)` emits `CS0618` obsolete — migrate to the non-obsolete overload or `BlockLayersAccess` constant. |
| **`PORT-123-INVALID-CODES`** | Verify legacy vanilla codes such as `planks-oak` and `pig-wild-female` via `vs_search_assets` before hardcoding them in patches or recipes. |
| **`PORT-123-NETWORK-OBSOLETE`** | `IServerNetworkAPI.BroadcastBlockEntityPacket`, `IInventoryNetworkUtil.HandleClientPacket`, and `BlockEntityContainedBagWorkspace.OnReceivedClientPacket` are `[Obsolete(..., true)]` (`CS0619`) — switch to typed channel/packet overloads. |
| **`PORT-123-GUI-RANGE-OBSOLETE`** | `GuiDialog.IsInRangeOf(Vec3d)` and `GuiDialogGeneric.IsInRangeOfBlock(BlockPos)` are `[Obsolete(..., true)]` → use `player.IsInInteractionRangeOf(...)`; `NetUtil.OpenUrlInBrowser` → `IXPlatformInterface.OpenWithDefaultBrowser`. |
| **`PORT-123-REMOVED-TYPES`** | Removed legacy types in `1.23.0-rc.1`: `GuiElementSliderOld`, `GuiElementSwitchOld`, `GuiDialogHandbook`, `GuiHandbookGroupedItemstackPage`, `TrySpawnGroupDelegate`, `FastSerializerDelegate`, `BlockReinforcementOld`, `EntityElevatorSeat`, `EnumStructurePlacement`, `SpawnOppurtunity`, `WorldGenAreaProvider`. |

## Known False Positives

- **`JsonItemStack..ctor()` `PORT-API-OBSOLETE` on `.NET 10`:** Suppresses `.NET 10` `required`-member initializer warnings; safe to ignore when `vs_diff_versions` flags only the synthetic constructor marker.
