---
name: modding-vintage-story
description: Use when creating, modifying, patching, porting, or debugging any Vintage Story mod, asset, JSON patch, or C# ModSystem, or when choosing between JSON overrides, patches, and C# DLLs
---

# Modding Vintage Story (1.22.7 & 1.23.0)

**Lowest sufficient tier wins. Never guess vanilla paths, domains (`game:` vs `survival:`), JSON keys, or C# signatures from memory.** Query `vs_search_assets`, `vs_read_asset`, `vs_search_api`, or `vs_decompile_type` (`vsmod` CLI) first. Violating the letter is violating the spirit.

## 6-Tier Routing Ladder

| Tier | Goal | Required Sub-Skill |
|---|---|---|
| 1–3 | Overrides, `JsonPatch` (drops/stats/recipes), JSON blocks/items/entities, 1.23 `abilities`/`statetrees` | **REQUIRED SUB-SKILL:** `authoring-vs-json-assets` |
| 4–6 | C# `ModSystem`, behaviors, Protobuf networking, Cairo GUI/shaders, `0Harmony` (only when JSON cannot express logic) | **REQUIRED SUB-SKILL:** `building-vs-code-mods` |
| Any | Porting (`1.21`/`1.22.7` ↔ `1.23.0`), modpack collisions, crash/log triage | **REQUIRED SUB-SKILL:** `porting-and-debugging-vs-mods` |

## Red Flags — STOP

- Using C#/`0Harmony` for stat, drop, or recipe tweaks solvable at Tier 2 `JsonPatch`.
- Guessing `domain: "game"`, patch paths, or `"side": "Server"` on shared stats before reading live assets.
- Acting without loading the required sub-skill.

- **Packaging (`vs_package_mod`):** Non-blocking reminder: never repackage/redistribute other authors' mods without permission.
