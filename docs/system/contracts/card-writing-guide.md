# Card-writing guide

Card text comes from several authors: the operator, team members, concept and
planning runs, concept promotion, the task spawner and the platform's own
system cards. The card-writing guide (AGT-4726) keeps the format and the
rules for a good card in one versioned rule block. Every author receives the
same text, and the [brief check before Ready](brief-check.md) reads its
checklist from the same block.

## Format

A card has an optional short version, a summary and an agent brief:

- **Short version** (`shortVersion`, optional, for readers only). Use up to
  three short sentences and 280 characters of plain text in the installation's
  reader language. Say what will change for people and why. After delivery say
  what changed. When someone must act, end with what they need to do. Use
  everyday words. Leave out card keys, file names, class names and unfamiliar
  abbreviations. Keep this text out of the brief and its checks.
- A **summary** for people: three to five sentences on what is delivered,
  why, which boundary applies and what follows. It is stored in the card's
  `summary` field ([card summary](../domains/tasks.md#card-summary)).
- An **agent brief** in `prompt.md` with the sections `## Goal`, `## Why`,
  `## Do`, `## Not in this card` and `## Acceptance`, in this order.

The guide also lists the rules a brief has to follow and ends with a
`#### Checklist` section that restates the rules as questions for the brief
check.

## Two sources

| Source | Path | Owner |
|---|---|---|
| Platform default | [`backend/Policies/prompt-rules/card-writing-guide.md`](../../../backend/Policies/prompt-rules/card-writing-guide.md), embedded in the backend assembly | Studio releases |
| Project addition (optional) | `workspaces/<workspace>/projects/<project>/rules/card-writing-guide.md` in the [Studio data repository](studio-data-repository.md#goals-and-rules-for-agents); before the project's migration, `.agent-studio/prompt-rules/card-writing-guide.md` in the configured project repository | The Owner |

The platform default is a [mandatory prompt rule](../domains/pipeline.md#mandatory-prompt-rules)
with `"projectAddition": true`. A project file with the same id is therefore
not rejected as `duplicate-id`. It is appended after the default body under
the platform heading. Without a project file the default applies alone.

A project addition uses the rule file format with a reduced metadata object:
`schemaVersion` `1`, the `id` `card-writing-guide` and a `MAJOR.MINOR.PATCH`
`version`. It must not declare `heading`, `legacyHeading`, `appliesTo` or
`projectAddition`; the default's heading and selectors apply. A malformed
addition is skipped with `invalid-project-rule` and a typed warning, and the
default applies alone. An addition that does not fit the remaining rule
allowance is skipped with `rule-character-limit` and a warning; the default
still applies.

```markdown
---
{"schemaVersion":1,"id":"card-writing-guide","version":"1.0.0"}
---
#### Project rules

- Name the Studio area of every slice.
```

The effective version is the platform version alone, or
`<platform>+project.<addition>` (for example `1.0.0+project.1.2.0`). The hash
is the SHA-256 of the rendered block that authors receive, so it changes with
any text change in either source.

## Delivery to authors

| Author | How it receives the guide |
|---|---|
| Concept and planning task runs (they write Dossier slices and proposed task prompts) | Rule selection at launch: `appliesTo.mode` is `["planning","concept"]` for every CLI. Coding and research runs do not receive it. |
| Team member runs that may propose cards (`TeamMemberOccurrenceService.Claim`) | Appended before the grounds JSON through the `card-author` role. The addition applies when the team member's scope has exactly one project. The input cap grows by the guide's size, so the grounds budget is unchanged. Fleet-diagnosis runs do not propose cards and do not receive it. |
| Task spawner (`post-task-spawner`) | Appended after the rendered `task-spawner-relevance.md` template through the `card-author` role, with the target project's addition. The reply carries an optional `### SPAWN_SUMMARY` section that becomes the card summary. |
| Concept promotion (`ConceptPromotionService`) and team member proposal acceptance | No model call. Promotion carries the slice `summary` into the card's `summary` and the slice `promptMarkdown`, written by the guide, into the brief. |
| System cards with a fixed `CreationSource` | The shared builder `CardBrief` (`backend/Features/Tasks/CardBrief.cs`) sets `summary` and the five sections. |
| Global orchestrator chat (creates cards through `POST /api/tasks`) | Its boot prompt asks for `summary` and `promptMarkdown` by the guide and names the read endpoint. |
| Operator scripts and the create dialog | `GET /api/projects/{projectName}/card-writing-guide` (below). The create dialog shows it as collapsible help ("How to write a card"). |

A rule file may declare `appliesTo.role` with the value `card-author`. Task
launches ignore the role and match by CLI and mode; prompts outside a task
launch select by role only (`PromptRuleCatalogue.SelectRole`). The launch
report lists the guide under `ruleBlocks`: one receipt for the platform block
(version shows the effective version) and, with an addition, one receipt with
source `project` and reason `project-addition`.

`PlanningPromotion.ExtractProposedTaskPrompt` keeps the guide's level-2
sections (`Summary`, `Goal`, `Why`, `Do`, `Not in this card`, `Acceptance`)
inside the `## Proposed task prompt` section of a planning report.

## Read endpoint

`GET /api/projects/{projectName}/card-writing-guide` returns the effective
guide for a project with a resolvable repository. It needs the project read
permission like other `/api/projects/**` reads. An unknown project, or a
project without a repository, returns 404 with `error`.

| Field | Meaning |
|---|---|
| `id` | `card-writing-guide` |
| `heading` | `Writing a card` |
| `version` | Effective version, see above |
| `hash` | SHA-256 of the rendered block, lowercase hex |
| `markdown` | Default body, followed by the addition body when present |
| `checklistMarkdown` | The `#### Checklist` sections of `markdown`, for the brief check |
| `platformVersion` | Version of the platform default |
| `projectVersion`, `projectSourcePath` | The addition's version and path, or null |
| `projectFileVersion` | The addition's data-repository file version; absent for the platform default alone or a legacy project file |
| `warnings` | Typed warnings for a skipped addition (`code`, `sourcePath`, `message`) |

Operator scripts that write cards outside the platform read this endpoint
instead of keeping their own copy of the rules.

## System card builder

Creators with a fixed `CreationSource` build their text through `CardBrief`:
`environment-health` (incident and certificate cards), `deployment`,
`tag-maintenance`, `break-glass`, `managed-database`, `decision-desk-gap`,
`post-merge-attribution` (red develop, red test, red review comparison and
line-guardian draft repairs), `review-plan-skew-repair`, `review-concern-follow-up` and
`review-budget-follow-up` (both through `ReviewFollowUpCards`). The builder
keeps each creator's content and changes only the form: the summary is
limited to the 1,000-character field limit, and a blank data-driven section
renders as `None recorded.` instead of failing the create. Section bodies use
`###` or deeper headings. Continuation notes that add evidence to an existing
card keep their previous form.

## Changing the project addition

The project addition is project data in the Studio data repository (AGT-4983).
The Owner changes it:

1. `PUT /api/projects/{projectName}/prompt-rules/card-writing-guide` with the
   complete new addition text as `markdown` and the version read from
   `GET /api/projects/{projectName}/prompt-rules` as `expectedVersion` (null
   for a new addition). Bump the metadata `version` (patch for
   clarifications, minor for added rules, major for a changed required
   format). Studio commits the file under the Owner's name. A hand commit in
   the data repository works the same way after validation.
2. The next authoring launch and the endpoint return the new version, hash
   and file version. Earlier launch reports keep the versions they used.

A team member proposes such a change like any other decision for the Owner; a
run no longer edits the project repository file.
