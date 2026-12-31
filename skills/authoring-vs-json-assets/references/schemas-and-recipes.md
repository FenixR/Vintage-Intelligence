# Schemas, Localization & Downstream Recipe Parity

Read live vanilla/mod examples with `vs_search_assets` and `vs_read_asset` before authoring. This reference covers the schemas and touchpoints that most commonly break across Vintage Story versions.

## 1.23 Armor & Wearables

- `ItemWearable` is `[Obsolete]` in 1.23. Omit `"class": "ItemWearable"`.
- Attach `behaviors`: `Wearable` (`CollectibleBehaviorWearable`) + `ArmorBitStats`.
- Replace legacy `protectionModifiers` with `protectionTiersByType` using keys `BluntAttack`, `SlashingAttack`, `Tearing`, and `PiercingAttack`.
- Wearables moved from `game:` to `survival:`: inspect `survival:itemtypes/wearable/seraph/armor.json` via `vs_read_asset` for exact property names and patch targets.

## 1.23 Entity `multiply`

- Prefix every entry in `requiresNearbyEntityCodes`, `spawnEntityCodes`, and `spawnEntityCode` with an explicit `<domain>:` (e.g., `"game:wolf-male"`).
- 1.23 resolves omitted domains against the entity's own mod domain instead of `game:`, silently breaking spawning or mate detection.

## 1.23 `$type` Data Assets

- For `abilities/*.json` and `statetrees/*.json`, never guess polymorphic `$type` class names.
- Verify concrete `*Definition` type names and assembly-qualified strings using `vs_search_api`.

## Localization (`assets/<modid>/lang/en.json`)

Provide human-readable English strings for every player-facing key:

| Key Pattern | Purpose |
| :--- | :--- |
| `item-<code>` / `block-<code>` | Base item and block display names (use `*-*` wildcards or explicit variants). |
| `tabname-<modid>` | Creative inventory tab label (missing keys display raw slug). |
| `meal-ingredient-*` | Cooking pot / stew ingredient names (`meal-ingredient-stew-primary-*`, `-secondary-*`, etc.). |
| `pie-single-*` / `recipeingredient-*` | Pie fillings, flour/dough, and handbook ingredient labels. Note: `pie-single-<modid>:<item>-<state>` must live in **`assets/game/lang/en.json`** (the `game` domain). |
| `<modid>:itemdesc-*` / `blockdesc-*` | Handbook and tooltip descriptions. |

## Creative Tab & Handbook Discovery

- Place every craftable/usable mod item and block in a localized `creativeinventory` tab (`"creativeinventory": { "general": [...], "<modid>": [...] }`).
- Add handbook guides for multi-step mechanics, curing/brining/cooking chains, or non-obvious placement rules (`config/handbook/*.json` with `pageCode`, `title`, and VTML `text`).
- Verify every tooltip claim (nutrition, satiety, spoilage, protection, light level, range) matches the actual JSON/code stat.

## Vanilla Soil, Farmland, Pie & Arrow Schemas

- **Pie `mixingCodes` matrix:** Custom pie fillings integrate with vanilla `InPieProperties` (`partType`, `texture` as plain string with `{bakeLevel}` `1..4`, `allowMixing`, and `mixingCodes` matching compatible filling categories).
- **Soil fertility codes & worldgen layers:** Vanilla soil blocks scale across `soil-verylow` (`100`), `soil-low` (`150`), `soil-medium` (`200`), `soil-compost` (`250`), and `soil-high` (`300`).
- **Farmland fertilizer attributes:** Use `attributes.fertilizerProps` (not `nutrientProps`) and `fertilizerTextureCode` suffixes `-low`, `-med`, and `-high`.
- **Moisture & barrel sizing:** Vanilla soil nutrition moisture falls off by distance (`75%` / `50%` / `25%` / `0%`). Standard wooden barrels hold `50 L` with `itemsPerLitre: 100`.
- **1.23 arrow tags:** Custom arrows should include `"tags": ["arrow"]` so bows and quivers recognize them consistently.

## Downstream Recipe Parity Checklist

When adding a new food, crop, material, or vanilla variant, check every vanilla and modpack touchpoint — missing one makes the item feel half-integrated:

| Touchpoint | What to Verify |
| :--- | :--- |
| **Raw item / drop** | Harvest drops, seeds, growth stages, `transitionableProps` (spoilage/rot). |
| **Storage / crate / vessel** | `storageFlags`, `maxstacksize`, barrel/crate/shelf/rack placement attributes. |
| **Brine / barrel / curing** | Pickling, soaking, sealing duration, output code, container behavior. |
| **Cooking pot / stew / soup** | `nutritionProps`, `inContainerTexture`, `meal-ingredient-*` lang keys, `cooking/recipe` rules. |
| **Pie** | `pieProperties` / `pie-single-*` lang keys, baking stage texture & nutrition. |
| **Bread / quern / mill** | Grinding recipe, flour/dough/baked variants, baking temperature & time. |
| **Juice / pressing** | `juiceableProperties` (liquid output, liters per item, pressed mash output). |

## Modpack Compatibility Gating

- Gate optional modpack patches with `"dependsOn": [{ "modid": "<id>" }]` (add `"invert": true` for fallback patches when that mod is absent).
- Use `"condition": { "when": "<worldConfig>", "isValue": "<val>" }` for world-config toggles.
- Omit `"side"` on shared gameplay stats (`miningSpeedByType`, `durability`, `nutritionProps`) so server and client stay synchronized.
- Use `assets/<modid>/compatibility/<otherModId>/...` for clean full-file overrides that load only when `<otherModId>` is active.
