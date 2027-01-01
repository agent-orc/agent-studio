# Change watch by the Organisation department

This page owns what the Organisation department of a team does with the
team's change records: the expected effect after a change, the verdict after
its window, the revert proposal on the outcome "worse", the revert route and
the monthly section "Changes this month" (owner decisions E58 and E59,
AGT-4980). It builds on the [change records](decision-record-changes.md) of
AGT-4976, the [change effects](change-effects.md) of AGT-4978 and the
Organisation department of AGT-4965.

## Events and runs

- A new `change` or `team-change` record queues the event `change` in the
  transaction that writes the record (table `change_watch_events` in
  `.metadata/decision-records.sqlite`).
- A window that closes queues the event `window-closed` in the transaction
  that keeps the closed effect.
- Events wait for the department's next run (E23). The department runs with
  `OrganisationWorker`, once an hour; each run handles the team's pending
  events before the monthly assessment. A team without an active or shadow
  Organisation member keeps its events queued.
- Each team marks an event done in the transaction that writes its step
  (table `change_watch_done`), so a repeated run writes nothing new.
- A change belongs to the team when the area of its measured effect names the
  team or one of the members of its current definition. A change without a
  measurement yet waits; a change outside the area, or made before the
  department joined the team, is marked done without a step. Events older
  than 400 days are left alone.

## Expected effect

The department's run appends a step of kind `expected-effect`, status
`decided`, with the department member as decider and the field
`expectedEffect`:

| Field | Meaning |
|---|---|
| `team` | the team the department belongs to |
| `author` | the Organisation member instance |
| `figures` | `figure`, `label`, `direction` (`better`, `worse` or `unchanged`) and `reason` for each figure the effect measures |
| `reason` | one sentence with the changed fields and the expected directions |
| `writtenAtUtc` | when the run wrote it |
| `writtenAfterChange` | true when the change was saved more than one day before the run; the reason then ends with "Expectation written after the change." |

The department calls no model. A team change expects cost to follow its
weekly cost change, a hire better overrides and time to effect, a team edit
fewer overrides and escalations to the owner. Other changes expect better
acceptance and fewer overrides; team member settings that change the model or
thinking level expect a higher cost per run, a changed budget a lower one.

## Verdict

When the window closed, the next run appends a step of kind
`change-verdict`, status `decided`, choice the recommendation, with the field
`verdict`: `team`, `author`, `outcome`, `comparison` (`figure`, `label`,
`expected`, `movement`, `result` of `met`, `missed` or `unknown`),
`alsoChanged` (the overlaps of the effect: other changes, deploys, new
models), `recommendation` (`keep`, `watch-longer` or `revert`), `reason`,
`writtenAtUtc` and, with a proposal, `revertProposalId`. The outcome `worse`
recommends `revert`, `not-attributable` or a comparison without a single
measurable figure `watch-longer`, every other outcome `keep`.

Both steps describe the change; they do not change the status, choice or
override history of the record. Records without them load unchanged; the
fields are omitted when absent.

## Revert proposal

On the outcome `worse` the run also writes one decision record with status
`open`, source `revert-proposal:["<change decision>"]`, the project of the
change (else the team's project), question `Revert: <change question>`,
options `revert` and `keep`, and a first step of kind `revert-proposal` with
the field `revertProposal`:

| Field | Meaning |
|---|---|
| `changeDecisionId` | the change record |
| `objectKind`, `objectId` | the changed object |
| `action` | `undo-team-change` for a `team-change` record, `restore-version` otherwise |
| `restoreVersion` | the version before the change |
| `addresseeKind`, `addressee` | `team-member` and `team-member:<instance>` when the team top that made the change still holds `team.edit`; `owner` and the Owner's identity otherwise |
| `team`, `outcome`, `figures` | the team, the outcome and the measured figures with a movement |

A change without a version before it gets the verdict without a proposal. The
department holds no right to revert or to change a watched object.

`POST /api/decision-records/{id}/revert` takes `choice` (`revert` or `keep`)
and an optional `reason` of up to 1,600 characters. It declares
`workspace.administer` with the `team.edit` delegation, so a team top's
session reaches the handler. The Owner may decide every proposal; a team
member session only the one addressed to it while it is the team top holding
`team.edit`. Anyone else, the Organisation department included, gets 403
`revert-not-addressee`. Other answers:

- 404 for an unknown or inaccessible record or a record that is no proposal.
- 400 `invalid-revert-decision` for another choice or a long reason.
- 409 `revert-decided` once the proposal is decided.
- `revert` with `undo-team-change` runs the undo of AGT-4971 and appends a
  step of kind `revert`, status `overridden`, choice `undo`, to the change
  record before it decides the proposal; 409 `decision-changed` when the
  change record changed meanwhile.
- `revert` with `restore-version` needs the earlier version current again,
  made through the object's own save, which writes its own change record;
  otherwise 409 `revert-restore-first`.

Success appends a step of kind `revert-decision` with the answer and returns
the record. A department run decides an open proposal as `revert` by the
engine when its change record was undone or its earlier version is current
again. `POST /api/decision-records/{id}/override` refuses a proposal with 400
`revert-proposal-route`.

## Where it shows

- The change record page shows the expected effect and the verdict in the
  decision flow; the proposal page has the section "Revert proposal" with
  "Revert the change" and "Keep the change" for the Owner.
- `GET /api/decision-records/team-changes` lists proposals with kind
  `revert-proposal`, `status` and `addresseeKind`; an open proposal is pinned
  in the Decision Desk until it is decided.
- The magazine section "Changes and effects" carries `verdict`
  (`recommendation`, `reason`, `revertProposalId`) on each entry with a
  verdict, and the line "Organisation verdict: keep.", "... watch longer." or
  "... revert proposed.".
- The monthly assessment has `changes`, the section "Changes this month":
  `total`, `kinds` and `outcomes` (`id`, `label`, `count`) of the changes the
  department wrote an expectation for in the month, `openReverts`
  (`decisionId`, `question`, `changeDecisionId`, `addresseeKind`,
  `addressee`), and `notes`, the notes the team's members wrote in the month
  as a whole (`available`, `written`, `members`, `kinds`, `summary`). Each
  open proposal is also a report item `revert-proposal:<decision>`.
  Assessments written before AGT-4980 omit `changes`.
