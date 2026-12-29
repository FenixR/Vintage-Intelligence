---
name: authoring-vs-json-assets
description: Use when authoring or editing Vintage Story JSON mods, theme overrides, compatibility folders, JsonPatch files, variantgroups, byType blocks/items, recipes (cooking, pot, pie, bread, quern, barrel, stew), handbook guides, creative tabs, lang translations, textures/tints, seeds/crops, entities, wearables/armor, or 1.23 abilities and statetrees
---

# Authoring Vintage Story JSON Assets & Patches (Tiers 1–3)

Inspect live vanilla or mod assets with `vs_search_assets` and `vs_read_asset` before writing JSON. Never guess 1.23 schemas, domains (`game:` vs `survival:` vs `creative:`), or array indices.

## Core Rules

| Area | Required Contract |
| :--- | :--- |
| **`modinfo.json`** | `modid` MUST match `^[a-z][a-z0-9]*$` (lowercase alphanumeric only; no `-` or `_`). Match `assets/<modid>/` to `modid`. |
| **Relaxed JSON (`BR-02`)** | Vintage Story parses `.json` via `Newtonsoft.Json` (unquoted keys, `//` comments, trailing commas are valid). Never reject target files with strict RFC 8259 parsers. |
| **`*byType` Ordering (`BR-06`)** | First-match wins top-to-bottom. Specific patterns (`"*-meteoriciron"`) MUST precede catch-all `"*"`. |
| **Variant Explosion** | Cap multi-group `variantgroups` combinations using `allowedVariants` or `skipVariants`. |
| **1.23 Armor & Wearables** | `ItemWearable` is `[Obsolete]`. Omit `"class": "ItemWearable"`; attach `behaviors`: `Wearable` + `ArmorBitStats` (`protectionModifiers` -> `protectionTiersByType` using `BluntAttack`, `SlashingAttack`, `Tearing`, `PiercingAttack`). Read `survival:itemtypes/wearable/seraph/armor.json` via `vs_read_asset` for exact keys. |
| **1.23 Entity `multiply`** | Prefix every entry in `requiresNearbyEntityCodes`, `spawnEntityCodes`, and `spawnEntityCode` with an explicit `<domain>:` (e.g. `"game:wolf-male"`). 1.23 defaults omitted domains to the entity's own mod domain, not `game:`. |
| **1.23 `$type` Assets** | For `abilities/*.json` and `statetrees/*.json`, verify concrete `*Definition` `$type` names with `vs_search_api`. |
| **Localization (`lang/en.json`)** | Add English keys for items/blocks, creative tabs (`tabname-<modid>`), meal ingredients (`meal-ingredient-*`), and pie fillings (`pie-single-*` / `recipeingredient-*`). |
| **Creative Tab & Handbook** | Put mod items in a localized `creativeinventory` tab (`tabname-<modid>`). Add handbook guides for multi-step recipes and verify tooltip claims match real stats. |
| **Vanilla Parity** | When copying/varianting vanilla items, check every touchpoint: interactions (right-click plant/fill), on-hand animations, colors/tints, and recipes (pot/pie/flour/bread/quern/barrel/juice). |

## VS-Extended `JsonPatch` (`assets/<modid>/patches/*.json`)

Root is a JSON array of patch objects targeting raw, unexpanded source files (`"file": "<domain>:<path>.json"`):

```json
[
  {
    "op": "addmerge",
    "path": "/ingredients",
    "value": { "S": { "type": "item", "code": "game:salt" } },
    "file": "expandedfoods:recipes/kneading/bread.json",
    "dependsOn": [{ "modid": "expandedfoods" }]
  }
]
```

- **Ops:** `add`, `addmerge`, `addeach`, `remove`, `replace`, `copy`, `move` (with `fromPath`).
- **Gating:** Use `"dependsOn": [{ "modid": "<id>" }]` (optional `"invert": true`), `"side"` (omit on shared stats like `miningSpeedByType`), or `"condition": { "when": "<worldConfig>", "isValue": "<val>" }`.
- **Full-file compat overrides:** Place overrides under `assets/<modid>/compatibility/<otherModId>/...` (loaded only when `<otherModId>` is active).

## Mandatory Verification Gate

Before finishing any Tier 1–3 change:
1. Run `vs_validate_mod` (`BR-02` relaxed JSON, `BR-06` `*byType` reachability, variant explosion, 1.23 `multiply` & `$type` checks).
2. Run `vs_simulate_patches` (pass `includeInstalledModpack: true` when targeting a modpack) to verify exact diffs and zero load-order collisions.
