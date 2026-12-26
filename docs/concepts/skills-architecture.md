# Portable skills architecture

Studio delivers versioned instructions to managed runs. Start with the
[role skills contract](../system/contracts/role-skills.md) for the current API
and the [skills library](../../.agents/skills/README.md#how-agents-find-this)
for direct CLI lookup. Platform rules, permissions and task state transitions
stay under Studio's control.

## What a run receives

1. **Find applicable packages.** Studio combines product packages with the
   project's workspace catalogue. The Developer role declares eligible ids
   and version ranges. The package must allow the role and match both the
   mode and a case-sensitive path glob against forecast or brief paths.
   Team member sessions use their own role declarations. A role with no
   declarations receives no automatic selection.
2. **Fit complete instructions.** Required packages (`area-best-practice` and
   `role-knowledge`) come before optional packages (`task-procedure` and
   `project-knowledge`). Within each class, smaller estimates come first,
   then skill id.
   Dependencies are required. Initial selection and extensions share **6,000
   estimated tokens**. Optional packages over 5,000 record `omitted-size`.
   Packages exceeding the remaining budget record `omitted-budget`. Required
   overflow blocks launch or delivery with `skill-context-overflow`.
3. **Deliver and check.** Local and remote runners receive the complete
   selected text between the platform rules and the task. Before review,
   changed paths can trigger one extra turn in the original session. Open
   **Skills delivered** on the card to compare the initial receipt with any
   revision. Code quality review receives the delivered
   versions, and visual review receives only `studio/design`. Missing retained
   text or a review prompt limit produces an explicit omission. The
   [Skill library](../system/contracts/role-skills.md#skill-library) on the
   Team page shows usage, findings and outcomes. Receipts show delivery. Use review findings
   and comparisons to evaluate whether the agent followed the instructions.

The [review map](../portable-skill-library/review-map.md) records the planning
baseline. The [SL-Q1 to SL-Q4 recommendations](../portable-skill-library/review-map.md#open-questions)
keep the 6,000-token allowance, keep `studio/angular`, `studio/dotnet` and
`studio/design` active during evaluation, constrain project pins to the role
range and retain the shipped ids.

## Create and share a skill

1. Write a nonempty `SKILL.md` and a [skill.json sidecar](../system/contracts/role-skills.md#package-sidecar).
   Choose a unique qualified id such as `acme/headers`, a semantic version,
   kind, owner, roles and mode/path triggers. List every additional instruction
   in `deliveryFiles`. Declare dependencies in `requires`. To customize a
   product skill, use a separate workspace id with `replaces` pointing to
   the product id. Publish edits as new versions.
2. With `workspace.administer`, send a JSON `files` map of relative paths
   to UTF-8 text to `POST /api/workspaces/{workspaceId}/skills`. Include only
   the sidecar, entrypoint and declared files. Check the returned `skill`
   and `digest`. The [workspace contract](../system/contracts/workspace-skill-packages.md)
   covers validation and the 256 KB limit. New versions start as `candidate`.
   Check the role declaration for the id or replacement target and release
   the version before expecting ordinary selection.
3. With `workspace.read`, download the installed version and its dependencies
   via `GET /api/workspaces/{workspaceId}/skills/{namespace}/{name}/export?version=<version>`.
   Share the ZIP. Inspect its instructions and provenance before trusting
   the publisher. Hashes verify file integrity.
4. As destination workspace administrator, send the ZIP as `application/zip`
   to `POST /api/workspaces/{workspaceId}/skills/import`. The default preview
   checks paths, hashes, dependencies and conflicts offline. Resolve blocking
   conflicts, including reserved product ids. Verify `archiveSha256` and
   send the same bytes with `?dryRun=false&trust=local` to install candidates.
   Check `changeRecordId` and release dependencies first. The
   [import limits](../system/contracts/role-skills.md#skill-import) include
   200 files and 2 MiB each for compressed and expanded content. Import
   executes no package code and grants no tools.

## Operator rollback

Use the card receipt to identify the affected skill and last known good
`version` and `contentDigest`. Split the id at the slash, for example
`studio/angular` gives namespace `studio` and name `angular`.

1. **Pin one project.** Read the existing pin with
   `GET /api/projects/{projectId}/skill-pins/{namespace}/{name}` and keep it
   for restoration. A 404 `no-skill-pin` means the project follows workspace
   releases. With `project.settings.write`, send
   `PUT /api/projects/{projectId}/skill-pins/{namespace}/{name}` with
   `{"version":"1.0.0","digest":"<contentDigest>"}`, using the actual receipt
   values. Verify the returned version and digest. The text must be retained
   and the version inside the Developer role range. A rejected pin leaves
   the previous setting in effect. If retained text later goes missing,
   `skill-pin-missing` blocks required delivery. Optional skills are omitted.
   [Pins](../system/contracts/role-skills.md#pins)
   take precedence over release status for Developer card runs only.
2. **Pause the affected workspace version.** As workspace administrator or
   authorized owning role, send
   `PUT /api/workspaces/{workspaceId}/skills/{namespace}/{name}/versions/{version}/status`
   with `{"status":"paused","reason":"Regression in header checks"}`.
   Verify the returned `status`. New unpinned selections use the highest
   remaining release. With no release they omit the skill and record `paused`.
   Check existing pins separately and verify a fresh card's receipt.
3. **Release the correction.** Compare the candidate and send
   `PUT /api/workspaces/{workspaceId}/skills/{namespace}/{name}/versions/{version}/status`
   for the corrected version with
   `{"status":"released","reason":"Header regression fixed and compared"}`.
   A 409 `skill-comparison-required` leaves the release pending. Supply
   20 distinct scored coding pairs with wins at least equal to losses on
   each of correctness and completeness. A signed-in human Owner can
   override the gate by adding `"override":true` with a reason.
   Confirm `released` in the response and inspect the
   [decision history](../system/contracts/role-skills.md#workspace-release-status).
4. **Restore project policy.** Restore the previous pin with the same PUT or
   remove the temporary pin with
   `DELETE /api/projects/{projectId}/skill-pins/{namespace}/{name}` (204).
   Confirm the version and digest on the next fresh selection.

In-flight cards keep the text, versions and digests frozen for their mode.
Retries and review fixes reuse them. A mode change gets its own selection.
Rollback preserves historical receipts.

## Legacy skill migration

Sizes below use this checkout's `SKILL.md` character count divided by four,
rounded up as in [IntakeRunner](../../backend/Features/Runner/IntakeRunner.cs).
The [original inventory](../portable-skill-library/evidence.md) predates the
operator split. A sidecar makes a package visible in the catalogue. Automatic
delivery also needs an eligible role and enough space for the full text.

| Older skill | Sidecar | Characters | Estimated tokens | Disposition |
|---|---|---:|---:|---|
| [operator](../../.agents/skills/operator/SKILL.md) | `studio/operator` 2.0.0 | 7,122 | 1,781 | Split into a core and six procedures requiring the core. Each procedure is 980 to 2,164 tokens. Listed for direct use, no role declares it. |
| [task-api](../../.agents/skills/task-api/SKILL.md) | `studio/task-api` 1.0.0 | 18,546 | 4,637 | Listed for direct use, no role declares it. The three delivery files bring the bundle to 11,506 tokens, above the optional limit. |
| [regenerate-readme](../../.agents/skills/regenerate-readme/SKILL.md) | Absent | 5,200 | 1,300 | Direct CLI procedure for README updates. |
| [runtime-log-analysis](../../.agents/skills/runtime-log-analysis/SKILL.md) | Absent | 12,746 | 3,187 | Direct CLI procedure for incident reports. |
| [visual-design](../../.agents/skills/visual-design/SKILL.md) | Absent | 17,386 | 4,347 | Direct CLI visual review workflow. Managed Studio design uses `studio/design`. |

### Guide summaries still delivered

For coding cards with role skills enabled,
[IntakeRunner.BuildEnrichmentManifest](../../backend/Features/Runner/IntakeRunner.cs)
skips `angular-components`, `frontend-styling` and `dotnet-backend`. The
Studio catalogue also drops `frontend-design-tokens-components`. The remaining
built-in summary, [header-zones](../quality/header-zones.md), still enters the
optional intake budget for matching Angular header work. It covers slot
ownership, relevance and responsive checks that a dedicated skill has yet to
cover. Other matching repository guides also remain eligible. With role
skills disabled all applicable summaries remain eligible. Removal is deferred to the planned
follow-up “Retire the remaining guide summaries once skills cover them”.

## AGT-3465 disposition

On 26 December 2026, `GET /api/tasks/AGT-3465?project=PROJ-002` returned
HTTP 401 `authentication-required`. The live lane and any later steering remain
unverified. The [Dossier review record](../style-rule-delivery/workbench.json)
quotes the decision of 6 December 2026 by AGT-4757 as “Archived on 6 December
2026 (AGT-4757). AGT-W3470 is the umbrella for rule and skill delivery and
reconciles the AGT-3465 criteria (SL-D2).” The Dossier records
`archived` and verdict `superseded`.
The [review map](../portable-skill-library/review-map.md#agt-3465-continuity)
preserves the original mapping and measurements. The portable library absorbs
the overlapping work under SL-D2.

| Original slice | Successor | Disposition |
|---|---|---|
| SR-S1 catalogue | SL-1, SL-2 | Use versioned sidecars, applicability and declared delivery files. Keep stable rule ids in policy content. |
| SR-S2 header pilot | SL-1, SL-10 | Keep the header guide and checks. AGT-3464 pilot approval remains unverified. Carry approved Access/one-look changes through a new version. |
| SR-S3 selection | SL-3 | Use mode and path matches, token budgets and receipt reasons. The old character ceiling and pointer tiers are superseded. |
| SR-S4 transport | SL-4, SL-7 | Deliver full instructions locally and remotely and expose receipts on the card. Native discovery supplements direct lookup. |
| SR-S5 review | SL-5, SL-11 | Review against delivered versions and link findings to skills. Advisory rules retain their authority level. A skill digest alone cannot prove a rule citation. |
| SR-S6 migration | SL-1, SL-2, SL-8 to SL-10, SL-13 | Keep guide aliases and hard rules. Use the migration table and retain uncovered summaries. |
| SR-S7 revision | SL-6, SL-11 | Record versioned delivery events and propose owner revision cards from findings. Compare before release. |
| SR-S8 measurement | SL-6, SL-7, SL-11 | Use reach, outcomes and denominators alongside the original precision and miss measurements. Use replay comparisons to assess changes. |
| SR-S9 workspace packs | SL-2, SL-12, SL-13 | Use workspace replacements, project pins and ZIP exchange. Project control covers retained versions within the role range. |

## Historical SkillReadiness flow

The early [readiness parser](../../backend/Features/Runtime/SkillReadinessService.cs)
checked README and agent-instruction headings and phrases. The old
[readiness endpoints](../../backend/Features/Runtime/SkillReadinessEndpoints.cs)
supported a fix-card preview. Agent Docs and Project Hub no longer mount that
check. A project can still point direct CLI users to its wiki or skill index.
Managed delivery follows the [role skills contract](../system/contracts/role-skills.md).
