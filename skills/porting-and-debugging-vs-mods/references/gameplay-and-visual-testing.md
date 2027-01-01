# Gameplay & Visual Testing Checklist

Static validation and `dotnet build` prove only that a mod compiles and has valid JSON. Use this reference to prove a mod actually plays, persists, and renders properly.

## 1. Test Both Sides (`server` + `client`)

- Run `vs_run_smoke_test` on **both** `mode: "server"` and `mode: "client"` for universal/content mods (`mode: "client"` for `"side": "Client"`, `BR-08`).
- Run `mode: "multiplayer"` whenever the mod registers custom `INetworkChannel` packets, config sync, or client-to-server interactions.
- Use isolated `sandbox/runs/` (`BR-07`) with `--addModPath` layering; for clean desktop playtests use `--dataPath="<temp>/clean_data"` with only the target `.zip` in `Mods/` so existing user mods cannot pollute logs.

## 2. Persistent World Save-Quit-Reload

- Pass a consistent `worldName` (e.g., `<mod>-repro`) to `vs_debug_session` so the same world is reused across runs.
- Create/modify mod state (place block entities, set attributes, fill containers, store data).
- Run `action='stop'` (clean soft exit so world saves to disk).
- Restart `vs_debug_session` with the **same** `worldName` and assert every persisted attribute, block state, and inventory item survived reload.

## 3. End-to-End Gameplay Chains

**Prove every assumption:** never assume save-reload persistence, recipes, side isolation, or rendering work without running the check and attaching concrete evidence (tool output, attribute diff, log check, or inspected screenshot).

Never stop at "item spawns via command" or "block exists in registry". Verify the real player flow:
- Acquisition (crafting via `interact:craft_grid`, harvesting, cooking, worldgen, or creative tab discovery).
- Inventory & containers (`interact:move_slot` across `hotbar`/`backpack`/`craftinggrid`/container, `interact:insert_slot` on `IBlockEntityContainer` blocks, and `inspect:container` to read slots and attributes).
- Primary interaction (right-click, `held_interact` with `holdDurationMs`, `interact:interact_entity`, `interact:attack_entity`, break/drop, container insert/extract).
- Side effects (stack consumption, durability loss, spawned entities, sounds/particles, downstream recipes such as pot/pie/barrel/quern/juice).
- Edge cases (unlit vs lit sources, empty vs full containers, claim safety, multiplayer desync).

## 4. Mandatory Visual Check (`action='screenshot'`)

For mods that clone/derive variants (e.g., wild/superb or compat tiers), also run **`vs_audit_clone_parity`** (`modDomain`, optional `cloneMapPath`, `extraModPathsCsv`) on a live client session to catch missing atlas/nested textures, untranslated `GetContentInfo`/`BlockPie`/`CookingRecipe` keys, unrewritten target codes (`whenSpilled.stack.code`, `pressedStack`, `TransitionedStack`, `GroundStack`, `SmeltedStack`), recipe parity gaps, and hand-transform center drift.

Inspect captured PNGs directly — never infer visuals from JSON definitions or clean logs alone:

| Visual Area | What to Inspect in Screenshots |
| :--- | :--- |
| **Textures** | Zero `?` missing/purple/black placeholders, clean cutout alpha, aligned overlays, zero `TextureSource` errors in `client-main.log`. |
| **Meshes & Transforms** | In-world placement alignment, no Z-fighting, proper `guiTransform` in inventory slot, `fpHandTransform` / `tpHandTransform` orientation, `groundTransform` height. |
| **Colors & Lighting** | Check under **daylight** and **dusk/night** lighting; verify `lightHsv` brightness (`H 0–63`, `S 0–7`, `V 0–31`) and map/HUD RGBA channel order. |
| **UI & Text** | Handbook page renders, creative tab populated, `lang/en.json` resolved with zero raw slugs, `GuiDialog` bounds non-overlapping, parchment contrast readable. |

## 5. Clean Screenshot, Video & Camera Rules

- Hook `EnumRenderStage.Done` (default, `hideGui: false`) when capturing HUD, chat, hotbar, tooltips, or open `GuiDialog`s.
- **Clean UI-hidden & cropped screenshots (`action='screenshot'`):** Pass `hideGui: true` to capture pre-HUD at `EnumRenderStage.AfterFinalComposition` (no hotbar, chat, crosshair, or dialogs). Pass optional `outputWidth`/`outputHeight` (clamped `64..2160`; supplying one creates a square) to center-crop/scale via `ffmpeg` (e.g. `480x480` release cards; requires `ffmpeg` on `PATH` or `VSMOD_FFMPEG_PATH`).
- Keep the default hidden Win32 desktop (`VSMOD_HIDDEN_DESKTOP=1`); do not occlude client windows with `HWND_BOTTOM` on an interactive desktop (produces black PNGs).
- **Video capture (`action='record'`):** Requires optional `ffmpeg` on `PATH` or `VSMOD_FFMPEG_PATH` (output `.mp4` / `.webm`, default `fps: 8`, scaled to max width `1280` with even dimensions; audio is muted on the hidden desktop).
- **Camera framing (`interact:set_camera_mode`):** Switch `mode` (`first`, `third`, `overhead`), zoom (`distance` / `zoom`, clamped to engine min/max), adjust `fovDegrees` (`10..120`, `1.23+`), orbit (`yaw` / `pitch` radians), and shift `offsetX` / `offsetY` / `offsetZ` to inspect held items or animations up close.
- **Window resizing (`interact:set_window_size`):** Resize the sandbox client window before capture (e.g., `1280x720` for faster `action='record'` frame rates); Vintage Story enforces a `600x400` minimum, so smaller card/preview targets (`480x480`, `480x320`) need a final crop/downscale after capture.
- Flag subjective aesthetics (exact hue balance, animation feel, particle timing) in the manual playtest checklist for human sign-off.

## 6. Windows Manual Playtest Handoff

- On Windows, non-interactive CLI shell sessions can terminate detached child GUIs on exit. Keep `start` → interactions/screenshots → `stop` inside one shell invocation when automating via CLI.
- Before asking the user to playtest, provide:
  1. A concise checklist covering every changed feature and previously reported bug.
  2. A staged PowerShell launch command pointing to an isolated `--dataPath` and `--addModPath` (warn on duplicate mod IDs in existing `Mods/` folders).

## 7. Opt-In In-Game xUnit Tests (`Category=InGame`)

Keep headless `dotnet test` fast and separate live Vintage Story tests behind an opt-in environment variable:

- Tag live test methods with `[Trait("Category", "InGame")]` and a custom `[InGameFact]` that skips unless `VSMOD_RUN_INGAME_TESTS=1`.
- Drive `vsmod vs_debug_session` from an `IAsyncLifetime` fixture with a deterministic `worldName`, `try/finally` `action='stop'`, and `vs_analyze_logs` check against `targetModId`.
- Default headless runs: `dotnet test --filter "Category!=InGame"`.
- Opt-in live runs: `$env:VSMOD_RUN_INGAME_TESTS='1'; dotnet test --filter "Category=InGame"`.
