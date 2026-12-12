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
- `GET /api/decision-records?place=dossier&key=docs%2Frelease%2Findex.html`
  lists records for the exact repository-relative Dossier entry path.
  An optional `entryId` selects the exact existing decision ID or gate
  operation ID. An optional `project` narrows the lookup by project ID,
  display name, or short code. Both filters apply before access filtering.
  A blank filter or a Dossier filter on another place returns 400.
  `places.dossierEntries` identifies the match with `path`, `entryId`,
  and `kind` (`decision` or `gate`).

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

- Dossier entry choices from `POST /api/projects/{project}/dossiers/{id}/decisions`
  and card-based assumptions use the descriptor's existing decision ID.
  Confirming an assumed choice or reopening a recorded choice appends to
  its record. `POST /api/projects/{project}/workbenches/{id}/decisions/confirm`
  records the confirmation under the existing `operationId`. Both writers link through
  the Dossier path and entry ID in the store. The repository descriptor keeps
  its existing fields. The Dossier viewer and document decision register use
  the Dossier list API and render the short form when a record matches.
- Orchestrator receipts and their summaries expose `decisionId`. The
  timeline's `orchestratorEvidence` carries the frozen grounds digest and
  facts, model call, and other billed calls available when the receipt was
  written. Replaying a receipt returns its stored ID.
- An event in Decisions needed that requests a choice carries `decisionId`
  in `GET /api/operator/decisions`. The current row exposes it in
  `GET /api/operator/attention` once the event is published.
  It opens a record and settles it when the source reports that the request
  cleared or an operator dismisses it. Decision card events share the card
  decision identity and settle when the card's choice is saved. Dismissing a
  decision card feed item hides that item.
- A Decision Desk command records a `decisionId` at application admission.
  Its receipt and applied operator journal entry link to that record.
  `sourceDecisionIds` lists related shared IDs known at admission. The
  receipt's optional `sourceRunIds` preserves run IDs for operation recovery.
  `POST /api/operator/log` also records a free-form entry of kind `decided`
  and returns its `decisionId`. Forwarding to the Task Server carries the
  same ID. Other journal kinds retain their existing fields.
- New review decision log rows and orchestrator journal rows of kind
  `Decision` carry `decisionId`. When a journal row projects an already
  recorded decision, it uses that decision's ID.
- Project proposals store `decisionId` in proposal frontmatter and return it
  with the proposal. Watcher proposals return it in `proposal.decision`.
  Tag maintenance decisions store and return it on the decision. An
  older-brief delivery offer keeps the ID through its move and the card
  timeline carries the same ID when the choice is settled.
- A [Magazine article](../domains/magazine.md) cites a shared ID with
  `{ "kind": "decision", "ref": "DEC-AGT-17" }`. The viewer fetches the ID
  through the read API and displays the short form for visible records.
  A missing or inaccessible record leaves the citation text visible.

Existing entries can lack `decisionId`. Historical entries are retained
without a migration.

## Sources and citations

Each new automated decider can carry a `readSources` array with the source
`kind`, exact prompt `ref`, `revision` (source version or SHA-256 of the supplied
value), and `tokenCount` when attribution is available. The optional `project`
and `key` identify the underlying source for lookup when the prompt used an
alias. For example, a dossier recommendation may receive a title and dossier
reference. Its revision hashes the supplied summary, and its key identifies the
document page. A file named in a brief or an available checkout is not itself
recorded as a supplied source.

A decider's `citations` attach to its timeline reasons. Team member item output
takes `citations` on each recommendation. Manager actions, engine model
responses and both brief checks accept the array on the response or action.
Each entry has `ref`, `weight` (`cited` or `decisive`) and `quote` (a short
excerpt, up to 500 characters). Stored citations add `missingFromReadList`.
A well-formed unknown reference is retained for inspection and does not add a
reverse reference. Older output can omit the array. Existing decisions can
omit both fields, and source lists remain optional for owner decisions.
`POST /api/tasks/{id}/decision` accepts optional `readSources` entries of kind
`document`, `rule`, `note` or `other` with `ref`, `revision` and optional
nonnegative `tokenCount`. An invalid entry returns 400. Retrying a saved choice
preserves the original sources.

A new team member recommendation opens a shared record keyed to the item.
Later runs append their own decider entries. Settling the recommendation
appends to the same ID. The record's `sourceInfluence` projects the strongest
observed weight for each recorded source revision. A source with no matched
citation is `read`.

`GET /api/decision-records/citations?kind=document&key=docs%2Fplan.md&project=AGT`
returns visible `{ id, question }` entries newest first, once per decision.
Use `document` or `rule` with a repository-relative path and project ID,
display name or short code. For `note`, the team member notes API supplies
`citationKey` (instance ID and note ID separated by a slash) and
`citationProject`. Unsupported kinds, blank keys or missing project for
a document or rule return 400. An inaccessible project returns 404. The
index follows the decision timeline in the same database transaction. A
source read without a citation does not increase the count. Wiki and Dossier
pages, rule displays and team member memory link to `#/decisions/{id}`.
