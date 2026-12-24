# Test Results — VSModToolkit

Last updated: `2026-12-23` (`dev` `1040ffa`)

| Suite / Check | Result | Notes |
| :--- | :--- | :--- |
| `dotnet test VSModToolkit.slnx --no-restore` (Debug, offline) | `141/141` passed (`0` failed, `0` skipped, `0` warnings) | Includes `SkillAndPluginPackagingTests` (skips binary images in `assets/` text scan), `ModPackagerTests` (`xUnit2029` cleared), and `ModPortingAuditorTests` (`FieldRef` mismatch, `required`-ctor suppression, `[Obsolete(null, true)]`, generic `!` placeholders). |
| `mutator` (`ModPortingAuditor.cs`, 8 changed sites) | **`8/8` killed (`100.0%`, `0` survived, `0` uncovered)** | `AuditDll` `3/3`, `IsRequiredMembersCtorObsolete` `5/5` (`1040ffa`). |
| `crapper` (`ModPortingAuditor.cs`) | `IsRequiredMembersCtorObsolete`: CC `4`, `100.0%` cov, CRAP `4.0` | Pre-existing `AuditDll` remains CC `76` (not refactored in handoff chore). |
| `dryer` (changed C# files) | Clean on changed lines | Only pre-existing 4-line test `Dispose` helper duplicate across `ModPackagerTests.cs:51-54` and `ModPortingAuditorTests.cs:32-35`. |
| `SkillMarkdown_MeetsFrontmatterAndWordBudgetRules` | `4/4` passed | `porting-and-debugging-vs-mods/SKILL.md` trimmed under 500-word budget after adding `PORT-123-TRANSITION-INATFLOAT` + runtime traps. |
| Secret & hygiene scan (all 75 commits + `HEAD`) | Clean (`0` secrets, `0` personal paths, `0` stray/temp files) | Author rewritten to `FNXR <17206779+FenixR@users.noreply.github.com>`. |
