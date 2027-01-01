---
name: porting-and-debugging-vs-mods
description: Use when upgrading or porting Vintage Story mods between 1.21, 1.22.8, and 1.23.0, diagnosing crashes/errors/non-working or non-connecting features, resolving JsonPatch failures, troubleshooting modpack conflicts, or running smoke tests, in-game/interactive playtests, clean datapath checks, and feature screenshots
---

# Porting & Debugging Vintage Story Mods (`1.22.8` ↔ `1.23.0` & Modpacks)

Never raw-grep or manually read `server-*.log`, `client-*.log`, or `*-crash.txt` before calling `vs_analyze_logs`. Never edit live `VintagestoryData/Mods` (`BR-07`) or test `"side": "Client"` mods on `VintagestoryServer.exe` (`BR-08`).

## 6-Step Porting & Triage Pipeline

1. **Audit (`vs_diff_versions`):** Pass `fromVersion`, `toVersion`, `modPath` (folder or `.zip`). **Run even if `fromVersion` is unregistered locally** — `BR-09` runs all `PORT-123-*` rules plus live `toVersion` `TypeRef`/`MemberRef`/`FieldRef`/override and `JsonPatch` checks.
2. **Apply Version Fixes:** Follow [references/port-123-rules.md](references/port-123-rules.md) for all `PORT-123-*` rules and known false positives.
3. **Simulate Patches (`vs_simulate_patches`):** Use `includeInstalledModpack: true` (or `extraModPathsCsv`) to catch modpack load-order collisions and shifted indices.
4. **Smoke Test (`vs_run_smoke_test`):** Layer modpacks via `extraModPathsCsv` in `sandbox/runs/` (`BR-07`). Run `mode: "server"` for server/universal and `mode: "client"` for client/visual verification (`BR-08`). Use `mode: "multiplayer"` when networking is involved.
5. **Interactive Debug (`vs_debug_session`):** Loopback session (`127.0.0.1` + token); reuse a persistent `worldName` across `stop` → `start` for save/quit/reload checks. Test real player interactions and capture screenshots — never stop at build or commands. Always `stop`.
6. **Analyze Logs (`vs_analyze_logs`):** Call this **first** on any `server-*.log`, `client-*.log`, or `*-crash.txt` — before manual reads or shell grep. Pass `targetModId` to isolate mod errors and `pattern` (regex/substring) for crash signatures. Use `vs_search_assets`/`vs_read_asset`, never guessed disk `assets/` paths.

## References (Load on Demand)

- [references/port-123-rules.md](references/port-123-rules.md) — full `PORT-123-*` migration table and `.NET 10` false-positive notes.
- [references/runtime-traps.md](references/runtime-traps.md) — `EntityItem` sync, precipitation range, projectile tunneling, lit checks, held interactions, vanilla background noise, and console command limits.
- [references/gameplay-and-visual-testing.md](references/gameplay-and-visual-testing.md) — mandatory server+client testing, persistent world checks, visual screenshot checklist, and Windows manual playtest handoff.
