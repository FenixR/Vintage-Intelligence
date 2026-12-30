namespace VSModToolkit.Core.Porting;

public static class BuiltInMigrationRules
{
    public static IReadOnlyList<StaticMigrationRule> All122To123Rules { get; } =
    [
        new(
            "PORT-123-TFM-NET10",
            ".NET 10.0 Target Framework",
            "Both Vintage Story 1.22.8 and 1.23.0 run on .NET 10.0 (`net10.0`), replacing `net7.0`/`net8.0` used in 1.20/1.21.",
            "Set `<TargetFramework>net10.0</TargetFramework>` in `.csproj` and verify `<Private>false</Private>` on game assembly references."),
        new(
            "PORT-123-SIDE-ISOLATION",
            "Strict 1.23 Server Side Isolation (BR-05)",
            "VS 1.23 only loads client assemblies (`OpenTK.*`, `Cairo`) on the client; server JIT resolves referenced method-body types on method entry.",
            "Isolate `Vintagestory.API.Client`, `Vintagestory.Client`, `Cairo`, and `OpenTK` inside `StartClientSide` or `[MethodImpl(MethodImplOptions.NoInlining)]` client-only helpers."),
        new(
            "PORT-123-ARMOR-OVERHAUL",
            "1.23 Armor & Wearable Overhaul (`ItemWearable` -> `CollectibleBehaviorWearable` / `ArmorBitStats`)",
            "`ItemWearable` is `[Obsolete]` in 1.23; vanilla `armor.json` removed `class: \"ItemWearable\"` and moved protection to `behaviors: [{ name: \"Wearable\" }, { name: \"ArmorBitStats\" }]` with modular armor parts.",
            "Migrate wearable items to `Wearable` + `ArmorBitStats` behaviors, update patches targeting `itemtypes/wearable/*` or `recipes/grid/armor*`, and replace `ItemWearable` C# usage with `CollectibleBehaviorWearable` / `IWearableStatsSupplier`."),
        new(
            "PORT-123-ENTITY-MULTIPLY-DOMAIN",
            "1.23 Entity `multiply` Behavior Domain Default",
            "In 1.23, `requiresNearbyEntityCodes`, `spawnEntityCodes`, and `spawnEntityCode` default unprefixed codes to the entity's own domain instead of `game:`.",
            "Explicitly prefix vanilla entity codes with `game:` (or `<modid>:`) in entity JSONs and entity patches."),
        new(
            "PORT-123-FROMBYTES-SPANREADER",
            "1.23 `FromBytes(BinaryReader)` -> `FromBytes(ref BinarySpanReader)` (`CS0619`)",
            "`Entity.FromBytes`, `ItemStack.FromBytes`, `TreeAttribute.FromBytes`, and related `BinaryReader` overloads are `[Obsolete(..., true)]` in 1.23.",
            "Update C# overrides and calls from `FromBytes(BinaryReader reader, ...)` to `FromBytes(ref BinarySpanReader reader, ...)`."),
        new(
            "PORT-123-SHAPE-SHADE-FALSE",
            "1.23 Shape `\"shade\": false` True Unshaded Rendering",
            "VS 1.23 fixed `\"shade\": false` on shape elements/faces to render truly unshaded, changing visual brightness compared to 1.22.",
            "Review elements/faces with `\"shade\": false` in `shapes/**/*.json` and remove or rebalance lighting/textures as needed."),
        new(
            "PORT-123-TAGREGISTRY-LOCK",
            "1.23 `TagRegistry` Locked Post-Recipe Load",
            "VS 1.23 locks `TagRegistry` after recipe loading (`AssetsLoaded`); late tag registrations in `AssetsFinalize` or runtime hooks fail.",
            "Register custom tags during `Start` or `AssetsLoaded` (before `AssetsFinalize`)."),
        new(
            "PORT-123-DATA-ASSETS-DOLLAR-TYPE",
            "1.23 Polymorphic `$type` Assets (`abilities/` & `statetrees/`)",
            "VS 1.23 introduces `AbilityAsset` (`assets/*/abilities/`) and `StateTreeAsset` (`assets/*/statetrees/`) requiring concrete `*Definition` `$type` names.",
            "Validate `$type` names with `vs_search_api` and `vs_validate_mod` against the target 1.23 install."),
        new(
            "PORT-123-NETWORK-OBSOLETE",
            "1.23 Obsolete Packet Helpers (`CS0619`)",
            "`IServerNetworkAPI.BroadcastBlockEntityPacket`, `IInventoryNetworkUtil.HandleClientPacket`, and `BlockEntityContainedBagWorkspace.OnReceivedClientPacket` are `[Obsolete(..., true)]` in `1.23.0-rc.1`.",
            "Use the current typed channel/packet overloads (`vs_decompile_type` on `IServerNetworkAPI` / `IInventoryNetworkUtil`) and avoid calling removed legacy packet helpers."),
        new(
            "PORT-123-GUI-RANGE-OBSOLETE",
            "1.23 GUI Range & Browser Helper Replacements (`CS0619`)",
            "`GuiDialog.IsInRangeOf(Vec3d)` and `GuiDialogGeneric.IsInRangeOfBlock(BlockPos)` are `[Obsolete(..., true)]` in `1.23.0-rc.1`; `NetUtil.OpenUrlInBrowser` is also replaced.",
            "Replace GUI range checks with `player.IsInInteractionRangeOf(...)` and browser launches with `IXPlatformInterface.OpenWithDefaultBrowser`."),
        new(
            "PORT-123-REMOVED-TYPES",
            "1.23 Removed Legacy Types",
            "Common legacy types removed in `1.23.0-rc.1`: `GuiElementSliderOld`, `GuiElementSwitchOld`, `GuiDialogHandbook`, `GuiHandbookGroupedItemstackPage`, `TrySpawnGroupDelegate`, `FastSerializerDelegate`, `BlockReinforcementOld`, `EntityElevatorSeat`, `EnumStructurePlacement`, `SpawnOppurtunity`, and `WorldGenAreaProvider`.",
            "Replace with modern equivalents (e.g. `GuiElementSlider`, `GuiElementSwitch`, `GuiDialogSurvivalHandbook`) or inspect alternatives via `vs_diff_versions --breakingOnly true`.")
    ];
}
