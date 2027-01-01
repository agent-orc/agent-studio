# Review map

Canonical Dossier: [Portable skill library](index.html). Source cards: AGT-4032 (concept,
accepted 27 November 2026) and AGT-5233 (re-baseline, 21 December 2026). This map records the
status of SL-1 to SL-13 against develop at 5c36457fe9, the delivered cards, the open
entries that replace the original slices, and the open questions. It does not record
sight review, decision acceptance or operator approval.

## Required sections

| Contract marker | Section |
| --- | --- |
| `data-concept-section="alternatives"` | [Alternatives](index.html#alternatives): three ways to cut the remaining work, and the four concept options. |
| `data-concept-section="recommendation"` | [Recommendation](index.html#recommendation): promote 20 card-sized entries in order; concept recommendation kept. |
| `data-concept-section="evidence"` | [Evidence](index.html#evidence): source and contract observations of 21 December 2026, and the concept evidence. |
| `data-concept-section="open-decisions"` | [Open decisions](index.html#open-decisions): SL-Q1 to SL-Q4 with recommendations; SL-D1 to SL-D10 decided. |

## Slice status

Status per slice against develop. Delivered: the outcome exists in code and contract.
Partly: some acceptance items exist. Open: none exist.

| Slice | Title | Status | Cards | Evidence | Remaining | Open entries |
| --- | --- | --- | --- | --- | --- | --- |
| SL-1 | Skill and receipt contracts | Partly | AGT-5049, AGT-5051 | Sidecar `skill.json` contract and C# validator that rejects unknown fields and unsafe paths and globs; receipt schema `-r1`/`-r2` with id, version, digest, tokens and reason. Evidence: docs/system/contracts/role-skills.md#package-sidecar; backend/Features/TeamMembers/SkillSidecarValidator.cs; contracts/TaskServer.Contracts/RunSkillSelection.cs | No schema file, no dependency or conflict fields, no duplicate-id or cycle check, no migration table for the five older skills, AGT-3465 not reconciled. | sidecar-relations, operator-skill-split, skills-documentation |
| SL-2 | Immutable registry and pins | Open | None | Nothing beyond the per-card frozen selection (`intake/developer-skill-selection-<mode>.json`). Evidence: backend/Features/Runner/RunSkillSelector.cs (`Sources`); backend/OrchestratorApi.csproj (`RoleSkills.*` embedded resources) | Hard-coded list of three packages, embedded one by one; no workspace or project scope, no digest pins, no replaces, no API to add a package. | skill-catalogue, skill-pins, workspace-skill-scope |
| SL-3 | Typed selection and budgets | Partly | AGT-5051 | Selection by forecast and brief paths and mode, case-sensitive globs, 6,000 estimated-token allowance, all candidates with reasons, frozen per card and mode; the three guide summaries covered by skills are dropped. Evidence: orchestration-decisions/RunSkillPolicy.cs (`DefaultBudget = 6000`); docs/system/contracts/role-skills.md#run-selection-and-receipts; backend/Features/Runner/IntakeRunner.cs (`roleSkillsEnabled`) | Only the Developer role is read; every omission fails admission, so optional procedures cannot be skipped; ranking follows list order. | skill-budget-priority, role-skill-sessions |
| SL-4 | Prompt and resource transport | Delivered | AGT-5051 | Full `SKILL.md` plus declared `deliveryFiles` enter the prompt after the platform rules and before the authored task, locally and remotely through `RunSpec.SkillSelection`; the same text reaches every CLI. Evidence: contracts/TaskServer.Contracts/RunSkillSelection.cs (`Preface`); contracts/TaskServer.Contracts/RunLeaseWireModels.cs (`SkillSelection`, `SkillPlatformRules`) | Files shipped as run resources are unused because no delivered package has scripts; the per-CLI extension check moves to SL-13. | None |
| SL-5 | Review and continuation context | Partly | AGT-5051, AGT-5149 | Retries and fix rounds reuse the frozen selection; the delivery check adds missing skills in one resumed turn; AGT-5149 resumes the Codex session from the durable worker log; concept runs receive studio/design. Evidence: backend/Features/Runner/ProjectRunner.Skills.cs; runner/RemoteTaskRunner.Skills.cs | Review aspects and team member sessions receive no skills. | review-skill-context, role-skill-sessions |
| SL-6 | Skill ledger and projections | Partly | AGT-4975, AGT-5052, AGT-5076 | Each coding run's version set records every delivered skill by digest with its semantic version; the Skill library reads the cards that used a skill from it. Evidence: docs/system/contracts/decision-record-versions.md; backend/Features/DecisionRecords/StudioVersionCapture.cs; backend/Features/TeamMembers/SkillLibrary/SkillLibraryService.cs | No event for omissions, failures or extensions, no join to acceptance, rework or findings, no denominators. | skill-delivery-ledger, skill-outcomes |
| SL-7 | Card and library visibility | Partly | AGT-5076 | Skill library view on the Team page: installed packages, sidecar errors as rows, and the cards whose runs used each skill. Evidence: docs/system/contracts/role-skills.md#skill-library; frontend/src/app/features/team-member-team/skill-library/ | No card-side view of receipts, card rows do not link, no reach or outcome figures. | card-skill-receipts, library-outcome-figures |
| SL-8 | Frontend best-practice artefact | Delivered | AGT-5050 | studio/angular 1.0.0, about 979 estimated tokens, coding mode, `frontend/**`. Evidence: .agents/skills/studio-angular/skill.json | Blinded evaluation before broad activation (open question SL-Q2). | None |
| SL-9 | Backend best-practice artefact | Delivered | AGT-5050 | studio/dotnet 1.0.0, about 813 estimated tokens, coding mode. Evidence: .agents/skills/studio-dotnet/skill.json | Blinded evaluation before broad activation (open question SL-Q2). | None |
| SL-10 | UX and visual-standard artefact | Delivered | AGT-5050, AGT-5176 | studio/design 1.0.0, about 1,402 estimated tokens, generated from the Studio design rules; design/editorial and design/playful as design-lead variants. Evidence: .agents/skills/studio-design/skill.json; .agents/skills/design-editorial/skill.json; .agents/skills/design-playful/skill.json | design/editorial and design/playful are not delivered by selection (no role declares them, not in the package list); covered by skill-catalogue and sidecar-relations. | None |
| SL-11 | Skill quality loop | Partly | AGT-4976, AGT-4978, AGT-4979 | Change record for every new skill version; before and after figures over 14 days and 20 runs; blinded comparison of old and new version on replayed team member and engine runs. Evidence: backend/Features/TeamMembers/ChangeEffects/ChangeEffectService.cs; backend/Features/TeamMembers/ChangeComparisons/ChangeComparisonService.cs; backend/Features/TeamMembers/ChangeComparisons/ChangeComparisonCases.cs | Coding runs cannot be replayed, so no Developer skill can be compared; at most 20 cases, wins against losses only; no candidate, released or paused status; no finding-to-skill route. | skill-release-status, coding-run-inputs, coding-skill-comparison, skill-feedback-revision |
| SL-12 | Portable releases and plugins | Open | None | Nothing. Evidence: No export, import, archive, signature or plugin code for skills in backend, contracts, runner or cli-hosting (search of 21 December 2026). | Export, import, trust and bounds. Plugins stay deferred until a package needs a tool grant. | skill-export, skill-import |
| SL-13 | Compatibility rollout and documentation | Partly | AGT-5049, AGT-5051, AGT-5076 | Contract for declarations, sidecar, selection, receipts and the Skill library; three guide summaries and one design rule replaced by skills for covered areas. Evidence: docs/system/contracts/role-skills.md; docs/start/README.md (rows for role skills and Skill library) | No per-CLI probe of the extension turn, `skills-architecture.md` stale, no customer guide, AGT-3465 disposition not recorded. | skill-extension-cli-matrix, skills-documentation |

Totals: 4 delivered, 7 partly, 2 open.

## Delivered cards

| Card | Delivered | Slices |
| --- | --- | --- |
| AGT-5042 | Concept: roles load skills by task | Concept |
| AGT-5049 | Role skill declarations and the skill.json sidecar | SL-1, SL-13 |
| AGT-5050 | studio/angular, studio/dotnet, studio/design 1.0.0 | SL-8, SL-9, SL-10 |
| AGT-5051 | Selection by paths and mode, receipts -r1, delivery check -r2, 6,000-token allowance | SL-1, SL-3, SL-4, SL-5, SL-13 |
| AGT-5149 | Extension resumes the Codex session | SL-5 |
| AGT-4975 | Version set | SL-6 |
| AGT-5052 | Delivered skills in the version set | SL-6 |
| AGT-5076 | Skill library view and route | SL-6, SL-7, SL-13 |
| AGT-4976 | Change record for new versions | SL-11 |
| AGT-4978 | Figures before and after a change | SL-11 |
| AGT-4979 | Comparison run of old and new version | SL-11 |
| AGT-5176 | design/editorial and design/playful | SL-10 |

## Open entries

The authoritative source is `implementationTasks` in [workbench.json](workbench.json).
Each entry is one coding run; `dependsOn` names only earlier entries. Areas: registry
4, selection and delivery 4, ledger and visibility 4, quality loop 4, releases 2, rollout 2.

Not repeated here: card to be created "Instructions view lists the installed skill packages
with their skill.json version, also without a source checkout", and card to be created
"operator and task-api skills carry a skill.json with version, owner role and triggers and
appear in the Skill library". No plugin entry: no installed package needs a tool or connector
grant. No project package entry: project pins give each project exact control.

| # | Id | Area | Slices | Depends on |
| --- | --- | --- | --- | --- |
| 1 | [skill-catalogue](index.html#entry-skill-catalogue) | Registry | SL-2 | none |
| 2 | [skill-budget-priority](index.html#entry-skill-budget-priority) | Selection and delivery | SL-3 | none |
| 3 | [sidecar-relations](index.html#entry-sidecar-relations) | Registry | SL-1, SL-2 | skill-catalogue, skill-budget-priority |
| 4 | [operator-skill-split](index.html#entry-operator-skill-split) | Selection and delivery | SL-1 | skill-budget-priority, sidecar-relations |
| 5 | [role-skill-sessions](index.html#entry-role-skill-sessions) | Selection and delivery | SL-5, SL-3 | skill-catalogue |
| 6 | [review-skill-context](index.html#entry-review-skill-context) | Selection and delivery | SL-5 | none |
| 7 | [skill-pins](index.html#entry-skill-pins) | Registry | SL-2 | skill-catalogue |
| 8 | [workspace-skill-scope](index.html#entry-workspace-skill-scope) | Registry | SL-2 | skill-catalogue, sidecar-relations |
| 9 | [skill-delivery-ledger](index.html#entry-skill-delivery-ledger) | Ledger and visibility | SL-6 | none |
| 10 | [skill-outcomes](index.html#entry-skill-outcomes) | Ledger and visibility | SL-6 | skill-delivery-ledger |
| 11 | [card-skill-receipts](index.html#entry-card-skill-receipts) | Ledger and visibility | SL-7 | none |
| 12 | [library-outcome-figures](index.html#entry-library-outcome-figures) | Ledger and visibility | SL-7 | skill-outcomes |
| 13 | [skill-release-status](index.html#entry-skill-release-status) | Quality loop | SL-11 | skill-pins |
| 14 | [coding-run-inputs](index.html#entry-coding-run-inputs) | Quality loop | SL-11 | none |
| 15 | [coding-skill-comparison](index.html#entry-coding-skill-comparison) | Quality loop | SL-11 | coding-run-inputs, skill-release-status |
| 16 | [skill-feedback-revision](index.html#entry-skill-feedback-revision) | Quality loop | SL-11 | review-skill-context |
| 17 | [skill-export](index.html#entry-skill-export) | Releases | SL-12 | sidecar-relations |
| 18 | [skill-import](index.html#entry-skill-import) | Releases | SL-12 | skill-export, workspace-skill-scope, skill-release-status |
| 19 | [skill-extension-cli-matrix](index.html#entry-skill-extension-cli-matrix) | Rollout and documentation | SL-13 | none |
| 20 | [skills-documentation](index.html#entry-skills-documentation) | Rollout and documentation | SL-13, SL-1 | skill-import, skill-release-status |

### skill-catalogue

Run selection and the Skill library read every installed package that has a skill.json, without a hard-coded list.

Acceptance:

- A test adds a fixture package folder with a valid `skill.json` and finds it in the catalogue and in the Skill library rows without a code change.
- Two fixture packages that declare the same id both answer an error row with `duplicate-skill-id`, and run selection includes neither.
- `GET /api/workspaces/{workspaceId}/skills` lists design/editorial and design/playful as valid rows, while a Developer coding receipt still lists only the skills the Developer role declares.
- Existing selection and receipt tests stay green, and the content digests of studio/angular, studio/dotnet and studio/design are unchanged for unchanged text.
- `RunSkillSelector.Sources` no longer exists in the source tree.

### skill-budget-priority

Procedure skills that do not fit the 6,000-token allowance are omitted with a reason, while best-practice skills stay required.

Acceptance:

- A `RunSkillPolicy` test includes three required skills of 979, 813 and 1,402 estimated tokens together.
- A test with required skills of 979 and 1,402 tokens plus an optional skill of 4,638 tokens admits the run and records the optional skill as `omitted-budget`.
- A required set above 6,000 estimated tokens still fails with `skill-context-overflow`.
- An optional skill of 5,001 estimated tokens records `omitted-size` and is never included.
- Two calls with identical inputs return the same order and reasons, and a delivery-check test records an optional extension above the remaining allowance without a skill delivery failure.
- TransitionDecisionBoundaryTests and MonolithDecisionBoundaryTests stay green.

### sidecar-relations

skill.json declares required and conflicting skills, and a JSON schema validates every package.

Acceptance:

- Validator and schema tests reject a dependency cycle, a missing required id, an out-of-range version and an unknown field, each with its named error.
- Every existing `.agents/skills/*/skill.json` validates against the schema file and the C# validator.
- A selection test includes a required dependency with reason `required-by` and counts its tokens against the allowance.
- A selection test where two conflicting skills match fails admission with `skill-conflict`.
- design/editorial and design/playful declare each other in `conflictsWith` at version 1.1.0.

### operator-skill-split

The operator skill is split into a core skill and runbook skills that each fit the procedure size class.

Acceptance:

- A size report in the task results shows the core at or below 1,800 and each runbook package at or below 5,000 estimated tokens.
- The check in the task results maps every `studio-op` command line and every heading of the old file to a new package, with none missing.
- All new sidecars validate, and the Skill library lists the core and each runbook package.

### role-skill-sessions

Team member sessions receive the skills their role declares, with a receipt and version-set entries.

Acceptance:

- A test of a Design lead design-walk session finds the studio/design text in the prompt and a `skill` entry with its digest in the run's version set.
- A session whose role declares no skills produces the same prompt as before (snapshot test).
- Existing Developer selection and receipt tests stay green, and no grant or budget value changes.

### review-skill-context

Review aspects receive the exact skill versions the implementation run received.

Acceptance:

- A test changes a package text after the coding run and finds the old text and digest in the review prompt, for a local and a remote plan.
- The review run's version set contains a `skill` entry for each delivered skill.
- Aspects without a matching area produce the same prompt as before (snapshot test).

### skill-pins

A project can pin a skill to an exact version and digest, and new runs deliver the pinned text after a product upgrade.

Acceptance:

- An integration test pins the digest of a 1.0.0 text, changes the package text, and finds the pinned digest in the next receipt of the pinned project and the new digest in an unpinned project.
- A frozen card selection created before the pin is unaffected.
- After `DELETE`, the next run delivers the current text.
- `PUT` with an unknown digest answers 400 `unknown-skill-digest`; a caller without project write permission is refused.

### workspace-skill-scope

A workspace can install its own skill packages, which run selection and the Skill library use next to the product packages.

Acceptance:

- Tests create a workspace package, list it with `scope: workspace`, and reject a second upload of the same id and version with different bytes with 409.
- A package with `replaces: studio/design` is delivered instead of the product package in that workspace's runs, and the receipt shows its digest.
- A project in another workspace never sees the package in selection or in the Skill library.
- Path traversal, absolute paths and a body above 256 KB answer 400 with typed errors, and no package file is executed.

### skill-delivery-ledger

Every skill selection, delivery, extension and failure is stored as one durable event that the Skill library can count.

Acceptance:

- Writing the same receipt twice and retrying a remote launch each leave one event.
- `omitted` and `failed` events never count in `delivered`.
- A caller without read access to a project receives no events of that project.
- The one-time import turns fixture r1 and r2 receipts into events marked `imported`.

### skill-outcomes

Skill usage reports, per version, how many cards reached acceptance, needed fix rounds or drew review findings, with denominators.

Acceptance:

- Fixture tests compute each figure for a version with accepted, rejected and open cards; open cards are excluded from the acceptance denominator and reported.
- The sum of per-project rows equals the total for every figure.
- A missing review source yields null, not zero.

### card-skill-receipts

Card detail shows which skills each attempt received, with version, digest, tokens and reason.

Acceptance:

- A Playwright test opens a card with r1 and r2 receipts, sees both revisions with the extension marked and an omitted skill with its reason, and follows a skill to the library and back to the card.
- A card without receipts shows "No skills delivered".
- Light and dark captures at desktop and phone width of the panel are in the task results.

### library-outcome-figures

The Skill library detail shows reach and outcome figures per skill version.

Acceptance:

- A Playwright test with fixture data checks that each total equals the sum of its visible project rows and that unknown values show "Unknown".
- A project filter changes rows and totals consistently.
- Light and dark captures at desktop and phone width are in the task results.

### skill-release-status

A skill version is a candidate, released or paused, and run selection delivers only released versions.

Acceptance:

- Tests show a new version as `candidate` with runs keeping the previous digest, a release switching new runs to the new digest, and a pause switching them back.
- Each transition writes a change record that the version history route returns.
- A paused skill without a previous release is recorded as `paused` in the receipt and the run is admitted.

### coding-run-inputs

Coding runs keep their launch inputs so a comparison run can replay them.

Acceptance:

- After a fixture coding run, the version API returns its input record with base commit and skill digests.
- `ChangeComparisonCases` lists that run as a `coding` case, and runs without a record still report the existing reason.
- The record of one run stays below 16 KB.

### coding-skill-comparison

A skill change is compared on replayed coding cards with a blinded judge, and release requires no loss on correctness or content.

Acceptance:

- A fixture candidate that improves style but drops a required instruction loses on completeness and cannot be released without an override.
- Failed and missing cases appear in the report and are not counted as ties.
- Each report line shows the case count, the skill versions, the judge model and the interval.
- Replay worktrees are removed after the comparison.

### skill-feedback-revision

A review finding or owner note about a skill opens a revision card for the skill's owner role.

Acceptance:

- A fixture finding with `skillId` appears under that skill version in the library detail.
- Propose revision creates a card through the task API whose brief names the skill, version, owner role and findings; no package file changes.
- Findings without `skillId` behave as before.

### skill-export

A skill package and the skills it requires export as a deterministic archive with hashes and provenance.

Acceptance:

- Two exports of the same version return identical bytes.
- The manifest hashes match the files, and the closure contains every required skill.
- A test asserts that no receipt, card text or credential-shaped value is in the archive.

### skill-import

A workspace imports a skill archive after a dry-run preview, with hash, trust and size checks, and nothing in it runs.

Acceptance:

- A round trip of an exported archive into an isolated workspace, without network, keeps every instruction and file hash.
- Malformed, oversized, path-traversing and hash-mismatched archives answer typed 400 errors and store nothing.
- An import without `trust: "local"` stores nothing; an accepted import creates `candidate` versions and a change record.

### skill-extension-cli-matrix

An opt-in probe proves the skill prompt and the delivery-check extension for each installed CLI.

Acceptance:

- The probe report lists all four CLIs with a status each.
- The probe ran on at least one installed CLI in this card's run, and its report is in the task results.
- No permission flag or CLI configuration file changes.

### skills-documentation

Skill documentation states what ships, how a workspace adds and shares skills, and how AGT-3465 and the legacy skills were resolved.

Acceptance:

- `docs/start/README.md` links the updated pages, and its Dossier row no longer says thirteen sequential cards.
- The migration table lists all five older skills with a disposition each.
- The AGT-3465 section quotes the card state read through the API with its date.
- The rollback section names the API routes for pin, pause and release.

## Open questions

| Id | Question | Relates to | Recommended |
| --- | --- | --- | --- |
| SL-Q1 | Budget tier | SL-D6; AGT-5051 | keep-decision: Keep SL-D6 unchanged. Entry skill-budget-priority adds the optional class within 6,000; the 8,000 tier is not built until a measured required set exceeds 6,000. |
| SL-Q2 | Activation before evaluation | SL-D8, SL-D10; AGT-5050, AGT-5051, AGT-4979 | keep-and-evaluate: Keep the three skills active. Their next versions go through entries skill-release-status and coding-skill-comparison; the 1.0.0 versions are compared against no skill once replay exists. |
| SL-Q3 | Pin layer | SL-D4; AGT-5049, AGT-5051 | project-pin-in-range: The role range stays the authority on allowed versions; a project pin selects one digest inside that range (entry skill-pins). |
| SL-Q4 | Initial skill ids | SL-D10; AGT-5050 | accept-ids: Treat the delivered packages as the SL-D10 skills under their delivered ids; no rename. |

SL-D1 to SL-D10 stay decided; none of the questions reopens a decision.

## AGT-3465 continuity

Sources: [AGT-3465 Dossier](../style-rule-delivery/index.html) and its
[workbench source](../style-rule-delivery/workbench.json), dated 3 November 2026.
The latter identifies `sourceTaskKeys: ["AGT-3465"]`, status `decision-pending`,
and nine implementation entries. Those are repository observations. Human
Review is the state reported by this task brief; no fresh live-card state is
claimed. The prior API read failed. The live card may contain later steering.

Recommendation: merge the overlapping work into one implementation programme
under this Dossier, retaining both source histories and stable rule ids. Do not
close, promote or change either card in this concept delivery. SL-1 reconciles
the mapping below with the live card before duplicate work is retired.

| Existing slice | Takeover or change | Successor slices |
| --- | --- | --- |
| SR-S1, format/catalogue | Preserve portable SKILL.md, applicability and stable rule ids. Generalize rule packs to versioned skill packages with explicit instruction closure. | SL-1, SL-2 |
| SR-S2, header-zone pilot | Preserve concrete header rules and checks as project policy content. Reconcile its external AGT-3464 dependency; do not invent pilot approval. Adopt the approved Access/one-look revision through a new package version. | SL-1, SL-10 |
| SR-S3, selector/budget | Preserve deterministic path routing and omission reasons. Replace the 6,000-character ceiling, two optional blocks and pointer tiers with complete closures, token budgets and a bounded ambiguity classifier. | SL-3 |
| SR-S4, Docs/remote/native roots | Preserve card Docs and exact remote payloads. Full prompt transport becomes authoritative; native CLI roots become supplementary. Resource transfer uses the explicit run-context contract. | SL-4, SL-7 |
| SR-S5, rule-fit review | Preserve exact delivered rule ids, citations and selection-miss findings. Broaden review to pinned skill criteria without promoting advisory style to hard policy. | SL-5, SL-11 |
| SR-S6, guide migration | Preserve existing guide aliases and hard-rule identities. Import existing skills and migrate content through reviewed packages; keep legacy readers during rollout. | SL-1, SL-2, SL-8 to SL-10, SL-13 |
| SR-S7, ledger/revision proposals | Preserve criterion-linked findings and ordinary proposal cards. Add invocation/version provenance, owner feedback and harm comparisons before releasing a revision. | SL-6, SL-11 |
| SR-S8, measurement | Preserve precision, misses and delivered-token measurements. Add unique cards, invocations, rework and acceptance denominators; distinguish association from causal comparison. | SL-6, SL-7, SL-11 |
| SR-S9, workspace packs | Preserve cross-project defaults and explicit project settings. Add immutable product/workspace/project identities, adoption locks, forks and portable exports. Mandatory scoped policy remains binding. | SL-2, SL-12, SL-13 |

## Original slices

The thirteen slices of AGT-4032 with their original acceptance items. Their status is in
[Slice status](#slice-status); they are no longer `implementationTasks`.

### SL-1: Skill and receipt contracts

Original acceptance (AGT-4032):

- Schemas validate minimal and full packages and reject conflicting ids, unsafe paths, dependency cycles and missing instructional closure files.
- A reviewed migration table covers all five legacy skills, guide blocks, AGT-3465 criteria and the old concept, with any unavailable source explicitly identified.
- Documented authority and retention rules preserve core permissions, mandatory policy, historical receipts and direct-session lookup.

### SL-2: Immutable registry and pins

Original acceptance (AGT-4032):

- Same id/version with different bytes is rejected; exact retained pins replay after product upgrade or local fork.
- Two projects share one workspace package while one extends it, with distinct provenance and no cross-project knowledge leak.
- Archive and path-containment cases, invalid manifests, conflicting replacements and missing dependencies have bounded typed errors.

### SL-3: Typed selection and budgets

Original acceptance (AGT-4032):

- A backend task containing card, token and design prose does not spuriously select frontend implementation guidance.
- Three relevant small skills can fit; required overflow or mandatory conflict produces an explicit preparation failure; no truncation or silent required omission.
- Identical inputs/locks give identical selection and order; missing forecast and invalid classifier produce conservative declared outcomes.
- Legacy enrichment report readers remain compatible and selector input/output usage is charged once.

### SL-4: Prompt and resource transport

Original acceptance (AGT-4032):

- Fake transports verify byte-identical full closures for all supported adapters, including multiline text, resource bindings and platform newline behavior.
- Remote corruption, path traversal, missing file, excessive archive size or receipt persistence failure prevents launch with a named reason.
- Prompt-equivalence tests preserve task priority, core guardrails and permission settings; opt-in live probes for available CLIs report unsupported ones explicitly.
- Diff inventory proves generated context cannot enter the task result commit.

### SL-5: Review and continuation context

Original acceptance (AGT-4032):

- Review cannot retroactively fail a task against a skill version released after implementation.
- Fix, resumed and newly spawned attempts preserve or explicitly supersede pins without double-counting a resume as a new delivery.
- Concept and role cases have correct required sets and no new execution permissions.
- Criterion-specific findings distinguish requirements, advice and not-applicable scope.

### SL-6: Skill ledger and projections

Original acceptance (AGT-4032):

- Replayed events and transport retries do not inflate delivery counts; prepared-only and failed events do not count as loads.
- Fixtures demonstrate correct unique-card reach, terminal acceptance denominator, pending/censored counts, applicable review findings and rework per card.
- Scoped library sums reconcile to child projections and do not reveal another project beyond caller access.
- Null cache/cost data remains unknown; imported legacy summaries never become full delivery evidence.

### SL-7: Card and library visibility

Original acceptance (AGT-4032):

- Relevant Playwright cases cover both card-to-skill and skill-to-card navigation, filters, permission scope, omitted-budget and unknown-data states.
- Light and dark desktop/phone screenshots prove the touched surfaces; keyboard focus and panel scrolling work.
- Visible totals match filtered children, including pagination semantics; no colored left accent bars or local status primitives.
- No claim of native delivery is inferred from a catalogue listing or sentinel echo.

### SL-8: Frontend best-practice artefact

Original acceptance (AGT-4032):

- Backend prose mentioning UI, card or token does not route to this skill; actual Angular component work does.
- Closure contains all requirements and remains within the release budget without summary truncation.
- Behavioral evidence covers row identity/focus, stale async response and changed user journey, with no content loss.
- The package has an independent release identity and retrievable source provenance.

### SL-9: Backend best-practice artefact

Original acceptance (AGT-4032):

- Declared stack/path triggers and exclusions pass representative positive and negative cases.
- Duplicate-request, authorization and cancellation scenarios are behaviorally assessed, and boundary guard tests remain green where touched.
- Source mappings, complete closure count, licence, owner and immutable release evidence are present.
- Skill instructions do not prescribe a second scheduler or direct workspace mutation.

### SL-10: UX and visual-standard artefact

Original acceptance (AGT-4032):

- A content-heavy concept is not forced into implementation or decorative-layout instructions and retains every required acceptance item.
- UI behavior, relevant states, keyboard use, content coverage and both themes are included in evaluation evidence.
- Approved versus candidate visual standards are visibly distinct in package provenance and selection.
- No unseen owner comparison data is presented as a replicated measurement.

### SL-11: Skill quality loop

Original acceptance (AGT-4032):

- A deliberately harmful candidate that improves visual compliance but drops required content fails promotion.
- No mandatory policy is withheld; arm leakage, missing outputs and evaluator disagreements remain visible.
- Every reported outcome has a cohort, denominator, version, evaluator and uncertainty; usage alone cannot trigger release.
- Feedback creates a reviewed draft/revision path and cannot edit a published package in place.

### SL-12: Portable releases and plugins

Original acceptance (AGT-4032):

- Round-trip export/import into an isolated installation preserves instruction and resource hashes offline.
- Malformed, unsigned-unadopted, incompatible, oversized and path-traversing packages do not activate or execute.
- Customer overrides survive product upgrade and produce distinct receipt lineage.
- No credentials, private card content, usage history or enabled connector grants leak through default export.

### SL-13: Compatibility rollout and documentation

Original acceptance (AGT-4032):

- Every supported matrix cell has a full transport receipt and correct pinned skills, or a named unsupported state without an unenriched success claim.
- Controlled pilot shows no missing mandatory guidance, unexplained omissions or billing double count.
- Rollback restores a prior lock for new runs and leaves in-flight and historical receipts intact.
- Documentation clearly states shipped capability, remaining limits, AGT-3465 disposition and how customers create and share skills.

## Collection

Recreate the collected review packet in the card's results folder:

```sh
python3 -B docs/portable-skill-library/prepare-review.py --results-dir "$JOB_RESULTS_DIR"
```

The helper validates the Dossier, writes only to the supplied absolute results folder, and
produces the byte-identical HTML report, a readable report, the four required section
extracts, one file per open entry with its `dependsOn` array, `deliverables.md`,
`status.md` and a file manifest.

## Verification

Run from the repository root:

```sh
python3 docs/portable-skill-library/verify.py
python3 -B docs/portable-skill-library/verify.py --results-dir "$JOB_RESULTS_DIR"
```

The verifier checks metadata, the four required sections, the v3 template blocks, local
links and anchors, the status of all thirteen slices in JSON, HTML and this map, the open
entries (ids, outcome titles, summaries, five brief sections, ordered `dependsOn`, HTML and
JSON parity, acceptance items in this map), that registry, ledger, quality loop and
releases each have an entry, that no entry targets only delivered slices, the open
questions against their HTML blocks, and the three cost scenarios.
