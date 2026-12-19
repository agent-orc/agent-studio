# Change impact before saving

This page owns the "used by" index, the change preview API, the
`X-Change-Preview` header and the `consequencesShown` field of change records.
It builds on the [version sets](decision-record-versions.md) of AGT-4975 and
the [change records](decision-record-changes.md) of AGT-4976.

Owner decision E55 (AGT-4977): before a watched change is saved, its
consequences are always shown. Only violations of fixed limits block saving.
Measuring the effect after the change is AGT-4978.

## Used by

| Object kind | Users |
|---|---|
| `agent-role` | team members of that role (not retired) in every workspace, and the newest version of every saved team template that contains it |
| `prompt`, `skill`, `agent-doc`, `charter` | team members and pipeline steps whose runs read the object in the last 30 days |
| `goal`, `rule` | team members and pipeline steps whose runs read the object in the last 30 days |
| `team-member` | relations in the workspace team and its project teams where the member is either end, goals it owns, decision rights it holds |
| `owner-preference` | the team member the preferences belong to, and runs that read them in the last 30 days |
| `team` | the team's members and, for a workspace team, its project teams |

Run reads come from the version sets per run. Table `object_reads` in
`decision-versions.sqlite` holds one row per kind, id and run, written in the
same transaction as the run's set. Runs stored before the index existed are
indexed once per process on the first read. A run whose set names a team
member, or the assembled `team-member-occurrence:<instance>` prompt, is that
team member. Any other run is the pipeline step its run id names: `coding`,
`review`, `brief-check` or `engine`, with the project where the id has one.
Each user shows its number of runs and its last read.

## Preview API

`POST /api/changes/preview` declares `workspace.administer`; every save it
precedes needs that permission or the Owner. The body names the object by its
version set kind and id and the proposed change:

```json
{
  "kind": "team-member",
  "id": "prs_1f0c…",
  "workspaceId": "ws-default",
  "change": { "action": "settings", "modelCategory": "Frontier" }
}
```

| `kind` | `id` | `change` |
|---|---|---|
| `team-member` | instance ID; `workspaceId` is required | `action` `settings` (default) with `modelCategory` or `resetModelCategory`, `adopt`, or `retire` with optional `successor` and `relations` (AGT-4984) |
| `team` | `<workspace>` or `<workspace>:<project>` | `action` `publish` (default) with the draft `definition` and `templateDraft` for a draft loaded from a template, or `hire` with `shortlistId` and `candidate` |
| `agent-role` | role ID | none |
| `goal` | `<project>:<goal key>` | none |
| `prompt`, `skill`, `agent-doc`, `charter`, `rule` | the version set id | none |
| `owner-preference` | `<workspace>:<instance>` | none |

The answer is kept and returned:

| Field | Meaning |
|---|---|
| `id` | the preview id the save sends back |
| `kind`, `objectId`, `action`, `atUtc` | what was previewed and when |
| `usedBy` | `kind`, `id`, `label`, `detail` and, for run reads, `lastReadUtc` |
| `unheldRelations` | relations and decision rights left without a holder: `kind` (a relation kind or `decision-right`), `holder`, `subject` (the member that loses it, or the decision kind), `team` and a sentence in `text` |
| `openCards` | open cards of the member: `claimed` (promoted from its items or created by its sessions) or `waiting` (a pending Card steward brief hold); for a team publication, the cards of members it removes |
| `runningDecisions` | open decision records of the member, of removed members, or whose version set names the object; they finish on the version they started with (E33) |
| `weeklyCost` | `beforeUsd`, `afterUsd` and `basis`, or null where the change has no cost |
| `violations` | fixed-limit violations: `code`, `message`, `memberIds` |
| `blocked` | true when `violations` is not empty |
| `successors` | a retirement only: the serving members of the same Agent role in the member's team, as `usedBy` rows (AGT-4984) |

Each list holds at most 50 rows. A malformed request returns 400 with
`invalid-change-preview`; an unknown team member returns 404.

**Weekly cost.** A team member's weekly cost is the hire estimate of a hired
member, otherwise its measured spend of the last four weeks divided by four
(`measured`). Without spend, both figures are its weekly token allowance at the
list price of the model, input and output averaged (`allowance`). A model
category change scales the cost by the list price of the model the new
category routes to against the current one; a role adoption does the same for
the category and thinking level of the new descriptor. A hired member keeps
its hired model, so its cost stays. A model without a list price leaves the
cost unchanged (`price-unknown`). A retirement goes to zero. A team
publication sums the team before and after (`team`); a hire adds the
candidate's estimate (`candidate-estimate`).

**Fixed limits.** A team publication reports the errors of the editor check
(`POST /check`). A draft loaded from a template can list members the template
creates; its limits come from the template check (`POST /templates/check`),
which the editor passes before it offers publishing, so its preview reports
none and the publication checks again. A hire reports a candidate above the hire's weekly budget. A
retirement runs the existing team checks on every team its handover changes,
as the [handover](people-partner-review.md#retirement-with-handover) leaves
them: the member removed from the teams that list it, and each relation and
right it holds reassigned as chosen in `successor` and `relations` or dropped;
a relation in a team that does not list the member stays unless a holder is
chosen. A workspace team check includes its project teams. Errors
that were present before are not the retirement's. The retire routes refuse a
retirement with such a violation with 422 `change-fixed-limit`. A relation
left without a holder in a team that lists the member is shown and does not
block.

## Storing what was shown

A save sends the preview id in the `X-Change-Preview` header. The version
store attaches the preview to the change it queues when the preview is about
the same object kind and id and was shown at most an hour before the save, and
the change record step stores it as `consequencesShown`. A `team-change`
record of a publication, hire or retirement stores it the same way: a
publication or hire matches a preview of kind `team`, a retirement one of kind
`team-member`. A save without the header, with an unknown preview or with a
preview of another object stores nothing. Records written before AGT-4977 omit
the field. Previews older than a week are removed.

The workspace team member list
(`GET /api/workspaces/{id}/team-members`) adds `modelCategories`, the
categories a team member's settings can choose.

## Where it shows

The preview appears before saving in the team editor publication, the team
member settings (attributes and model category), retirement and Agent role
adoption, the hiring confirmation, goal draft decisions, prompt saves and
resets, and owner preference note edits and deletions. Saving stays possible
unless a fixed limit is violated. The Studio has no save for skills, rules
for agents or a single member's budget or thinking level; the API previews
skills and rules for any caller. The decision record page shows
"Consequences shown" for a change record that stored them.
