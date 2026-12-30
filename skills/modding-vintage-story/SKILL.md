---
name: modding-vintage-story
description: Use when creating, modifying, planning, patching, porting, or debugging any Vintage Story mod, feature, asset, JSON patch, or C# ModSystem, or choosing between JSON overrides, patches, and C# DLLs
---

# Modding Vintage Story (1.22.8 & 1.23.0)

**Lowest sufficient tier wins. Never guess vanilla paths, domains (`game:`/`survival:`), JSON keys, or C# signatures.** Query `vs_search_assets`, `vs_read_asset`, `vs_search_api`, or `vs_decompile_type` first.

## 6-Tier Routing Ladder

| Tier | Goal | Required Sub-Skill |
|---|---|---|
| 1–3 | Overrides, `JsonPatch`, JSON blocks/items/entities, 1.23 `abilities`/`statetrees` | `authoring-vs-json-assets` |
| 4–6 | C# `ModSystem`, behaviors, Protobuf, Cairo GUI, `0Harmony` | `building-vs-code-mods` |
| Any | Porting (`1.21`/`1.22.8`↔`1.23.0`), conflicts, crash/log triage | `porting-and-debugging-vs-mods` |

## Before Editing

Use any available planning, grilling, or design skill to resolve mechanics, tier, and parity before coding. Summarize in chat; detail the plan.

## Red Flags — STOP

- Using C#/`0Harmony` for tweaks solvable via Tier 2 `JsonPatch`.
- Guessing domains, patch paths, or `"side": "Server"` without reading live assets.
- Unapproved shortcuts (e.g. tag hacks instead of requested items/recipes) — ask first.
- Claiming work passes without tool/live proof, or skipping the required sub-skill.

- **Packaging (`vs_package_mod`):** Never repackage others' mods without permission.
