# Installation decision records

The Studio assigns a decision one stable `DEC-<project short code>-<number>`
ID, or `DEC-INST-<number>` for an installation decision. The database is
`<TaskRepository>/.metadata/decision-records.sqlite`, alongside installation
event data. The store retains records without an expiry. Allocation and
source deduplication share a database transaction. A record's timeline is
append-only, and its current status, choice and reasons come from its last
step.

## Read API

Both GET routes declare `project.read`. The handler checks that permission
on each record's project. Installation records require workspace-wide
`workspace.read`. Collection responses include only visible records.

- `GET /api/decision-records/{id}` returns the record or 404 for an unknown
  or inaccessible ID. Studio opens the read-only view at `#/decisions/{id}`.
- `GET /api/decision-records?place=card&key=AGT-100` returns records newest
  by last timeline entry. `place=team-member` takes the instance ID and
  `place=document` takes the document path. The response is an array.
  An unsupported place or blank key returns 400. Card keys are matched
  case-insensitively. Team member IDs and document paths match exactly.

A record has `id`, `project` (nullable), `question`, `options` (entries with
`id`, `label` and optional `description`), `choice` (option ID where
applicable), `reasons`, `status` (`open`, `decided` or `overridden`),
optional sensitivity and override reference, `deciders`, `timeline`,
`places` (card keys, team member IDs, Dossier paths, document paths and
magazine slugs) and `versions`. A decider has `kind` (`owner`,
`team-member`, `engine` or `operator`), `identity`, `verdict`, `atUtc`
and `shadow`. Each version is `{ kind, id, version }`. Team versions use
kind `team` when available. Current writers emit an empty array.

## Writer references

- A card choice returns `decision.decisionId` and stores it on the card's
  history entry and in the timeline detail. The project wiki page is a link to
  the installation record. Reopening and choosing again append to the same ID.
  If a choice is saved but the wiki link or lane move fails, retry the same
  choice to finish the transition.
- Accepting or rejecting a team member item adds `decisionId` to the item
  and to the instance's `GET .../decisions` projection. Manager receipts
  carry `decisionId` as well. A manager receipt for accepting an item reuses
  the item's ID. An owner undo appends to the receipt's existing record.
- A brief-check verdict stores `briefCheck.decisionId`. Findings open the
  record. Run anyway, disagree, skip, or a revision that clears the hold
  settles it using the same ID and appends the decider and step. A standalone
  skip has its own ID.

Existing entries can lack `decisionId`. Historical entries are retained
without a migration.
