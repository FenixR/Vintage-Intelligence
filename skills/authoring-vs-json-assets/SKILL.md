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

## VS-Extended `JsonPatch` (`assets/<modid>/patches/*.json`)

Root is a JSON array targeting raw, unexpanded source files (`"file": "<domain>:<path>.json"`):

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
- **Gating:** `"dependsOn": [{ "modid": "<id>" }]` (optional `"invert": true`), `"side"` (omit on shared stats), or `"condition": { "when": "<worldConfig>", "isValue": "<val>" }`.
- **Compat overrides:** Place full-file overrides under `assets/<modid>/compatibility/<otherModId>/...`.

## References (Load on Demand)

- [references/schemas-and-recipes.md](references/schemas-and-recipes.md) — 1.23 armor/wearables, entity `multiply`, `$type` data assets, `lang/en.json`, creative tabs, handbook, and downstream recipe parity.
- [references/visual-assets-guide.md](references/visual-assets-guide.md) — `TextureSource` crashes, shapes/Z-fighting/unshaded flags, hand/GUI/ground transforms, colors, tints, and `lightHsv`.

## Mandatory Verification Gate

1. Run `vs_validate_mod` (`BR-02`, `BR-06`, variant explosion, 1.23 `multiply` & `$type`, lang/tab checks).
2. Run `vs_simulate_patches` (`includeInstalledModpack: true` for modpacks) to verify diffs and zero load-order collisions.
3. Run a live client visual/gameplay check (`vs_debug_session` screenshot) before claiming visual assets look right.
