# Changelog

All notable changes to **VSModToolkit** are documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project uses [Semantic Versioning](https://semver.org/).

## [0.4.0] - 2026-12-31

### Added
- **Clean UI-Hidden & Cropped Screenshots (`vs_debug_session` `action='screenshot'`):** Added `hideGui: true` (captures pre-HUD at `EnumRenderStage.AfterFinalComposition` without hotbar, chat, crosshair, or dialogs) and optional `outputWidth`/`outputHeight` center-crop/scale via existing `ffmpeg` helpers (`64..2160`, single value creates square, atomic temp replace, fast-fail if `ffmpeg` is missing).
- **Eager `vs_analyze_logs` Routing:** Marked `vs_analyze_logs` as `eager: true` in `mcp_config.json` and tightened `LogTools.cs` / skill guidance so log triage calls `vs_analyze_logs` before manual reads or grep.
- **Skill Reference Updates (`gameplay-and-visual-testing.md`):** Documented `hideGui`/`outputWidth`/`outputHeight` screenshots and the opt-in `[Trait("Category", "InGame")]` (`VSMOD_RUN_INGAME_TESTS=1`) xUnit fixture pattern driving `vsmod vs_debug_session`.

## [0.3.3] - 2026-12-31

### Fixed
- **Clone-Parity Audit False Positives (`vs_audit_clone_parity`):** Expanded `inPieProperties.texture` `{bakeLevel}` to `1..4` (was `raw`/`partbaked`/`perfect`/`charred`), added `BlockTextureAtlas` fallback in `CheckTexLoc` for runtime container/liquid textures, and matched `EntityShapeRenderer.LoadHeldItemModelMatrix` order (`O * S * (a + T) * RotateByXYZ(aRot + r) * -O`, neutral `apRotY = -180°`) for held-item transforms (`FpHandTransform`, `TpHandTransform`, `TpOffHandTransform`).
- **Debug Bridge Reliability (`vs_debug_session`):** Exposed non-`Button` interactive controls (`Toggle`/`Switch`/`Tab`/`Checkbox`/`Slider`/`DropDown`/`Input` with `on`/`enabled`) in `read_gui`; reused `ApplyJsonToTree` for `FloatAttribute` coercion in `CreateItemStack`; allowed `insert_slot` `stackSize <= 0` to clear slots; added `chunk.MarkModified()` and optional non-persisted field/property reflection fallback in `set_block_entity_attr`; added `.ToList()` snapshots, per-dialog `try/catch`, and `_guiGate` serialization against `open_gui`/`read_gui` races.
- **Singleplayer Smoke Mode (`vs_run_smoke_test`):** Allowed expected `SIDE-DISABLED` warnings for `"side": "Server"` mods in `mode: "client"` singleplayer smoke runs.

### Added
- **Pie Validation Checks (`vs_validate_mod`):** Added `PIE-TEXTURE-OBJECT` (warns when `inPieProperties.texture` is a JSON object instead of a plain string) and `LANG-PIE-MISSING` (checks `assets/game/lang/en.json` for `pie-single-*` keys when a mod defines `inPieProperties`).
- **Public Skill Reference Upgrades:** Expanded 5 existing `skills/*/references/*.md` guides with deduplicated engine, schema, 1.23 porting, and runtime trap lessons (including reflection-fallback and neutral held-item attachment-offset notes).

## [0.3.2] - 2026-12-30

### Changed
- **Vintage Story `1.22.8` & `1.23.0-rc.1` Baseline:** Updated active defaults, tool descriptions, skills, docs, and ModDB metadata from `1.22.7` / `1.23.0-pre` to `1.22.8` and `1.23.0-rc.1`.

### Added
- **Client-Side Clone-Parity Audit (`vs_audit_clone_parity`, `15`→`16` MCP/CLI tools):** Generic 5-category runtime audit via `VSModToolkitBridge` (`/audit_clone_parity`) covering textures/atlases, translation strings (`GetHeldItemName`, `GetPlacedBlockName`, `GetContentInfo`, `BlockPie`, `CookingRecipe`, `GetHeldItemInfo`), property parity & unrewritten target codes (`whenSpilled.stack.code`, `pressedStack`, `liquidStack`, `TransitionedStack`, `GroundStack`, `SmeltedStack`), recipe parity (`GridRecipe`/`BarrelRecipe`/`CookingRecipe`), and hand/GUI/ground transform centering drift, writing a YAML+Markdown report.
- **Static Clone Target Check (`CLONE-TARGET-STATIC`):** Pre-flight warning in `vs_validate_mod` when cloned JSON items still point `waterTightContainerProps.whenSpilled.stack.code` or `juiceableProperties.{pressedStack,liquidStack}.code` to their base code.
- **3 New `PORT-123-*` Migration Rules:** Added `PORT-123-NETWORK-OBSOLETE`, `PORT-123-GUI-RANGE-OBSOLETE`, and `PORT-123-REMOVED-TYPES` derived from the live `1.22.8 -> 1.23.0-rc.1` diff.
- **Install Integrity Guard (`vs_diff_versions`):** Added `EnsureInstallIntact` fail-fast check when a registered install lacks `VintagestoryAPI.dll`.

### Fixed
- **`VINTAGE_STORY` Env Var Propagation (`vs_validate_mod` / `vs_package_mod`):** `ModValidatorService.TryBuildCsproj` now sets `psi.Environment["VINTAGE_STORY"] = gamePath` so `.csproj` files referencing `$(VINTAGE_STORY)` build cleanly even when the caller's environment variable is unset.

## [0.3.1] - 2026-12-30

### Added
- **Video Capture (`vs_debug_session` `action='record'`):** Optional `ffmpeg`-backed `.mp4`/`.webm` capture on `EnumRenderStage.Done` (default `fps: 8`, `min(<maxWidth>,iw)` even scaling, partial-output cleanup, `VSMOD_FFMPEG_PATH` override, and optional `-InstallFfmpeg` prompt in `scripts/setup.ps1`).
- **3rd-Person Camera Controls (`interact:set_camera_mode`):** Switch `mode` (`first`, `third`, `overhead`), adjust 3rd-person `distance`/`zoom` (`Tppcameradistance` + `targetCameraDistance`), `fovDegrees` (`1.23+`), `yaw`/`pitch` orbit (`mouseYaw`/`mousePitch`), and `offsetX`/`Y`/`Z` framing.
- **Window Resizing (`interact:set_window_size`):** Cross-version client window resize (`ClientMain.Platform` → `ScreenManager` fallback) for faster 720p recording and compact preview captures (subject to VS `600x400` min).
- **Gameplay Expansion Actions:** Added `inspect:container`, `interact:craft_grid`, `interact:move_slot`, `interact:interact_entity`, `interact:attack_entity`, and upgraded `insert_slot` for `IBlockEntityContainer` blocks.
- **Progressive Skill References:** Split public skills into lean routers + 7 `references/*.md` guides including `record`, `set_camera_mode`, and `set_window_size` usage.

## [0.3.0] - 2026-12-28

### Added
- **Runtime Code Search:** Added `inspect:codes` (`query`, `domain`, `kind`, `limit`) to query live item/block codes, plus `Did you mean:` suggestions on unresolved `give_item`/`spawn_item` codes.
- **Persistent Debug Worlds & Save-on-Quit:** Added optional `worldName` reuse for `vs_debug_session` and singleplayer `EnumExitMode.SoftExit` save-on-quit handling to catch persistence bugs across `stop` and `start`.
- **Root-Allowlist Packaging:** Switched `vs_package_mod` from a denylist to a strict root allowlist (`modinfo.json`, `modicon.png`, `assets/`, root `*.dll`, optional `*.pdb`, `LICENSE*`/`README*`) while still excluding scripts and game DLLs.
- **Fuzzy Member Hints (`vs_decompile_type`):** Added `FuzzySuggester` `Did you mean:` hints across `typeDef` and inherited base-type members when `memberName` is not found.

### Fixed
- **Debug Bridge Fixes:** `set_block_entity_attr` preserves existing `TreeAttribute` numeric types (`Int`/`Long`/`Float`/`Double`) and verifies persisted values instead of key existence only; `look_at` fixes inverted pitch sign (`>π` looks down); `read_gui` extracts `GuiElementRichtext` body text from both interactive and static composer elements.
- **Held Interaction Mouse Sync:** Updated `held_interact` to drive `InWorldMouseButton.Right` and `UsingBeginMS` for game-driven server sync across `1.21.6`–`1.23.0`.
- **Type Lookup & Client Guards:** `vs_decompile_type` prioritizes exact short-name matches across core assemblies before fuzzy fallback; `vs_debug_session` fails fast on `interact:set_block` in `mode="client"` with a persistence hint.
- **Parameter Clarity & Skill Guidance:** Clarified `vs_read_asset` expects `assetPath` (not `path`); added pie filling localization key guidance (`pie-single-*` / `recipeingredient-*`) in `authoring-vs-json-assets`.

## [0.2.2] - 2026-12

### Added
- **Automated In-Game Test Primitives:** `vs_debug_session --action interact` adds `break_block`, `insert_slot`, `set_active_slot`, `interact_block`, enhanced `held_interact` (`face`, `hitX/Y/Z`, `callStop`), `teleport`, `look_at`, `read_gui`, `click_button`, and recursive `set_block_entity_attr` with dotted-path `persistedKeys`/`droppedKeys` reporting.
- **Recipe & Block Render Inspection:** `inspect:recipes` queries registered grid and barrel recipes (cross-version reflection across `1.21.6`, `1.22.7`, and `1.23.0`); `inspect:block` reports `drawType`, `shape`, color maps, `vertexFlags`, and client `tintColorHex`.

## [0.2.0] - 2026-12

### Added
- **Zero-Interruption Hidden Desktop & Audio Mute (Windows):** Client `vs_debug_session` launches run on an isolated `CreateDesktopW` hidden desktop by default (opt-out with `VSMOD_HIDDEN_DESKTOP=0`) with CoreAudio per-PID `ISimpleAudioVolume` mute and in-mod OpenAL `MasterSoundLevel = 0f` mute/restore.
- **Full GUI & HUD Screenshots (`EnumRenderStage.Done`):** Capture full GUI/HUD screenshots including hotbar, chat, tooltips, dialogs, and handbook pages (returned as file path, dimensions, and byte size).
- **In-Game Client GUI Interaction:** `vs_debug_session --action interact` drives `list_guis`, `close_guis`, `confirm_character`, `open_gui` (with lazy handbook loading, `game:` prefix normalization, and async page wait), and `trigger_hotkey`.
