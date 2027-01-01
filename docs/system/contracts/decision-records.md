# Installation decision records

The Studio assigns a decision one stable `DEC-<project short code>-<number>`
ID, or `DEC-INST-<number>` for an installation decision. The database is
`<TaskRepository>/.metadata/decision-records.sqlite`, alongside installation
event data. The store retains records without an expiry. Allocation and
source deduplication share a database transaction. A record's timeline is
append-only. Its current status, choice and reasons come from the last
effective step. A brief-check Shadow result remains in the timeline and
decider list without replacing that step.

## Sub-app reviews

The `sub_app_reviews` table in the same installation database holds one
answer per app id and scheduled review day. The occurrence is its primary key.
The JSON body stores the choice, optional comment, actor and UTC time. An
extension saves the next review day in that row. A card choice reserves the
source project and saves the published card id once creation succeeds.
An interrupted publication resumes with the same choice and exact card id.
Earlier installations start with an empty table and use the shared registry
dates. See [sub-app experiments](../../operations/operator-api.md#sub-app-experiments).

## Read API

Read routes declare `project.read`. The handler checks that permission
on each record's project. Installation records require workspace-wide
`workspace.read`. Collection responses include only visible records.

- `GET /api/decision-records/{id}` returns the record or 404 for an unknown
  or inaccessible ID. Studio opens the detail page at `#/decisions/{id}`.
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
and `shadow`. A model-backed decider can also carry `model` and
`thinkingLevel` from its run. Human, deterministic and older entries may
omit both fields. Each version is `{ kind, id, version }`; see
[Version sets](decision-record-versions.md). Records written before
AGT-4975 keep an empty array. A decider that a run made can also carry `runId`.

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
  skip has its own ID. In AGT, the hold step includes `briefHold` with a
  revision hash and finding fingerprints. The Card steward's review runs
  as a Shadow [team decision](#team-decisions): each verdict step has a
  `shadow: true` decider, sensitivity and `sensitivityReason`, and
  `requiredChange` for a conditional release. Holds reviewed before
  AGT-4982 keep one `brief-check-shadow` step. A review that cannot start
  writes `brief-check-shadow-unavailable`. These steps are advisory. A promotion of edited text settles the old hold with
  `edited` and the recheck receives a fresh ID. See
  [AGT hold review in Shadow](brief-check.md#agt-hold-review-in-shadow).

- Dossier entry choices from `POST /api/projects/{project}/dossiers/{id}/decisions`
  and card-based assumptions use the descriptor's existing decision ID.
  Confirming an assumed choice or reopening a recorded choice appends to
  its record. `POST /api/projects/{project}/workbenches/{id}/decisions/confirm`
  records the confirmation under the existing `operationId`; saved answers also
  [start the cards their options name](../../operations/decision-cards.md#cards-that-a-document-option-starts). Both writers link through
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

- A quota distribution round writes one installation record per recorded
  round with steps `distribution-round`, in `team` mode
  `distribution-plan-rejected`, `distribution-member-shadow-plan`,
  `distribution-member-plan` or `distribution-member-timeout` (AGT-5247),
  `distribution-round-applied` and,
  after an undo, `owner-override` or `distribution-round-undone`. Every step
  except the rejected and shadow member steps carries `distributionRound`
  with the rule-only plan next to the member's choice in `team` mode, and with
  the readings, window states, allowed,
  chosen and refused moves, mode and rule revision. Every move the round
  applies stores the record ID as its `decisionRecordId`. See
  [Distribution rounds](model-selection-api.md#distribution-rounds-and-the-mode-switch-agt-5246).

- A fit table proposal (AGT-5249, QD-D5 option B) is an installation record
  with source `provider-fit-proposal`, the rule id, month and table revision.
  Its `provider-fit-proposal` step is `open` and carries `fitProposal` with
  the rule, current and proposed fit and the measured stats of both
  providers. The Owner's answer appends `provider-fit-proposal-accepted`,
  which links the card that edits the table, or
  `provider-fit-proposal-declined`. See
  [Fit outcomes](model-selection-api.md#fit-outcomes-and-fit-table-proposals-agt-5249).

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

## Cost API

`GET /api/decision-records/{id}/cost` accepts the same ID and permissions as
the record read. It returns 404 for an unknown or inaccessible decision.
The response has `decisionId`, `ledgerAvailable`, and three sections.

- `making` returns `total` and `byDecider` using the Model Calls ledger's
  totals, including calls, known tokens, list-price USD and unpriced usage.
  Each group has a `key` and `totals`. The match uses the call trigger's
  exact decision ID, case-insensitively. A call without that ID is excluded.
  Review triggers without a decider key are grouped under `review`.
- `waiting` returns `affectedCards`, `totalMilliseconds` and `cards`.
  Each card has its key, link, elapsed milliseconds and `held` flag. For a
  brief check, findings start the hold. Release, pass, skip or an unavailable
  verdict for the same ID closes it. For AGT Shadow holds the wait comes from
  the decision timeline and ends at the effective step, including `edited`.
  Repeated findings during an open hold
  leave the start unchanged. Open holds accrue time through the request.
- `consequences` returns `total` and `items`. Each item has `kind`
  (`card`, `round` or `deploy`), `id`, `link` and its own `usage`.
  A card link opens the card, a round link opens its card timeline, and a
  deploy link opens the deployment resource. Only directly marked records
  in projects the caller can read are included. A call that matches two
  linked items contributes once to the total. An item without observed
  model usage remains in the list.

If the installation has no ledger configured, `ledgerAvailable` is false
and the waiting and consequence links are still returned, with empty
usage. A configured ledger that fails to answer returns 503. Ledger
totals use retained call-level evidence and follow ledger erasure. Older
calls without a recorded decision ID, old timeline rows without a decision
ID, and existing records without a trigger are not inferred.

### Decision-triggered work

The Studio accepts an optional `triggeredBy` decision ID on
`POST /api/tasks` (and each card in its batch create),
`POST /api/tasks/{id}/continue`, and
`POST /api/projects/{project}/deploy/releases/{releaseId}/deployments`.
The deploy environment’s `redeploy` and `rollback` requests accept the same field. The Decision Desk also records the command's decision ID on a
send-back round or a newly created gap card.
An unknown or inaccessible decision returns 404 with `decision-not-found`.
The server stores the canonical ID with the card, continue round or
deployment. Omission retains the existing command behavior. Runner and
deployment host payloads carry their usual task, intent, or job identifiers.
They do not receive the triggering decision field. The cost endpoint uses
those identifiers to join direct consequences to observed usage.

### Ledger correlation

Studio allocates the ID before launching the brief check, engine decision
job or team member run. The same brief-check ID covers guide and Card
steward calls and rechecks of an open hold. Engine fallback jobs share
their occurrence's ID. A team member run owns the cost of making its
recommendations as a group. Each recommendation retains its own record
for the subsequent item choice. The versions of each run join its records
as described in [Version sets](decision-record-versions.md).

The Studio model invocation envelope carries optional `decisionId` and
`decider` fields in its context. Older producers can omit them. The ledger
stores the decision trigger with observed responses. The service-only
`POST /api/v1/model-calls/decision-cost` reads that trigger and existing
review provenance. It accepts a decision ID and direct cost targets in the
body, and a project or workspace query parameter for scope. Omitting both
queries the installation's unscoped calls. The route requires a Studio
service credential with `tasks:read` and rejects browser and delegated
sessions. The Studio public handler applies record and target access
checks before asking the ledger for the corresponding scopes.

## Decision detail and Owner overrides

Studio opens the same detail page at `#/decisions/{id}` from the card timeline,
Magazine citations, the document decision register and team member decisions.
The Decision Desk links to that page from its queue, receipts and journal.

- `GET /api/decision-records/{id}/context` uses the record read permissions
  and returns 404 for an unknown or inaccessible decision. It supplies
  `canOverride` (active human Owner session), the decision project's
  `workspace` ID if known, and `articles` with `scope`, `slug` and `title`
  for visible Magazine articles whose current revision cites the record.
- The cost response also returns `aftermath`. Each row includes the
  affected `card`, its `link`, the latest `reviewOutcome` and `reviewedAt`
  (both nullable, shown for reviews received during or after the decision
  trail), and `linkedBugs` from explicit card relationships.
  Affected cards are the recorded card places, cards with recorded waits,
  and cards directly triggered by the decision or carrying a triggered
  round. Card and bug rows are filtered by project read access.
- `POST /api/decision-records/{id}/override` requires `workspace.administer`,
  an active human Owner session and read access to the record. It takes
  `expectedSteps` from the length of the displayed `timeline`, `choice`
  (a recorded option ID, or a label of up to 300 characters for a record
  without options), and a required `reason` of up to 1,600 characters.
  Text is trimmed. Control characters in the choice, NUL in the reason and
  Markdown note headings in the reason are refused with 400
  `invalid-decision-override`, as are other invalid fields. A caller without
  Owner authority is refused. An unknown or inaccessible record returns 404.
  The server returns 409 `decision-changed` for stale history and 409
  `decision-override-unavailable` for an open decision or unchanged choice.
  Success returns the record with an appended `owner-override` step and
  `overridden` status. Earlier choices and reasons stay in the timeline.
  Retrying the same Owner, expected step count, choice and reason returns
  the current record without writing another step or lesson.
  A revert proposal of the Organisation department is refused with 400
  `revert-proposal-route`; its addressee answers it through
  `POST /api/decision-records/{id}/revert` ([change watch](change-watch.md)).
- Owner-only team-member chat proposals use
  `POST /api/decision-records/{id}/resolve-chat-proposal` with `choice` from
  the open record's options. The handler requires record read access,
  `workspace.administer` and an active human Owner session. It records
  the choice once and returns the current record on a retry of the same
  choice. For `member.presentation.set` only `reject` is available here.
  If approval is running, rejection returns 409 `decision-changed` with a
  message that approval is running. A completed rejection prevents a later
  approval from publishing the team file. The
  [chat proposal contract](../../concepts/orchestrator-chat.md#team-member-proposal-decisions-agt-5100)
  defines the chat projection and refusal responses.
- `GET /api/decision-records/{id}/chat-proposal` returns the chat proposal of
  a `member.presentation.set` decision, with the request for its change
  preview. It needs `workspace.administer`. A record without such a proposal
  returns 404. The
  [look and voice of a member](../../concepts/orchestrator-chat.md#own-look-and-voice-of-a-member-agt-5580)
  describes how it is decided.
- A second opinion asked in the chat opens one record with a
  `team-chat-opinion` step, the question, its listed options (or `yes`, `no`
  and `conditional`) and the addressed member. Its idempotency key is the chat
  context and the question's turn, plus an attempt number that rises only
  after the giver gave no verdict. The team steps follow on that record. The
  Owner overrides it through
  `POST /api/runner/{contextKey}/orchestrator-chat/opinions/{decisionId}/override`,
  which appends the same `owner-override` step and lessons as below and also
  accepts an open split. See
  [second opinions](../../concepts/orchestrator-chat.md#second-opinions-agt-5103).
- The override and its lesson recipients commit in a single transaction in
  the installation decision database. Each distinct deciding team member
  receives one Lesson note per override. Shadow verdicts do not get a lesson.
  `GET /api/workspaces/{workspace}/team-members/instances/{member}/decision-lessons`
  and `GET /api/team-members/installation/instances/{member}/decision-lessons`
  return the existing note view shape for these read-only notes. They require
  the same Owner authority as team member decisions and filter by decision read
  access. The reason comes from the override step and the note source is the
  decision ID. A recipient's `place=team-member` view also includes the
  overridden decision. No card transition or follow-up work is triggered by
  saving the override.

## Team decisions

A [team decision](team-definition.md#decision-flow) appends its steps to the
decision's existing record. Each step has kind `team-<role>` and a
`teamDecision` object with `flow` (the target revision), `role`,
`decisionKind`, `right`, `teamVersion` (null without a published team),
`target`, `targetRevision` and `shadow`. The `team-start` step also has
`plan`, with the member, right, `secondOpinionGiver`, `disputeDecider`,
`reportsTo`, `escalationPath` ending in `owner`, the allowed `outcomes`
and the workspace team version when used. Each step's role is used once
per flow.

| Role | Step |
|---|---|
| `first`, `second-opinion`, `proposal` | The member's verdict as `choice`, its reasons and `sensitivity`, plus one decider with read list and citations. `teamDecision.memberId` names the member. |
| `no-second-opinion` | "No second opinion in the team." |
| `comparison` | `teamDecision.comparison` is `agree` or `split`. |
| `dispute`, `upward` | The deciding member's verdict. Later members on the escalation path use `dispute:1`, `upward:1` and so on. |
| `unavailable:<role>` | `teamDecision.unavailableRole` and `memberId` name the check that failed with the error in `reasons`. In a held-card acceptance the step also has `teamDecision.missing`, see [below](#held-card-acceptance). |
| `outcome` | The team's result: `choice` and the deciding member, or no choice for an open owner decision. |
| `stale-revision` | The target changed before the effect, so nothing was applied. |

Except for `outcome`, every step has status `open`. A member decision with
effect ends with an `outcome` step of status `decided`. A decision for the
owner ends with an `outcome` step of status `open`. Shadow steps are
advisory. The Owner override above applies to a decided team decision. Each
distinct non-Shadow team member decider receives one lesson for each
override, including the first member, the second-opinion giver and the dispute
decider. A retry writes no second lesson. Older records have no team decision
steps.

### Held-card acceptance

A `card.acceptance` record starts with `acceptance-grounds`, which binds
the Human Review generation, the team plan and mode, and the same evidence
for both blind reviewers. Its team plan requires agreement and awaits
application. The `team-outcome` step is open while the card effect is
pending, or while the Owner decides a split. The card receives both verdicts
and reasons under `acceptance_rail_acted` with action `team-verdicts` and
the linked decision ID.

While a verdict is missing there is no `team-outcome` step. The
`unavailable:<role>` step has `teamDecision.missing` with `reason`,
`sinceUtc` (the first pass with this reason) and `failedAttempts` (refusals
for capacity or quota are not counted). It is the one step that later passes
update in place: `atUtc` is the time of the latest question. It stays as
history once the verdict arrives. The card receives the same text under
action `team-verdict-missing`, with one row per new member and reason.
Until both verdicts are recorded, an Act record's `choice` stays null and
its `reasons` name the missing verdict. The
[retry rule](team-definition.md#held-card-acceptance-right) defines when the
decision goes to the Owner.

In Act, `acceptance-applied` settles the decision only after the correlated
completion or follow-up is recorded. In Shadow or an open Owner decision,
`acceptance-human-outcome` records the later actual acceptance or follow-up
and compares each available team verdict with it. An unrelated departure
from Human Review settles the observation as `acceptance-superseded`. The
Owner answers on the linked card using the existing accept or continue
operation. The generic decision-record override route refuses these
records with `acceptance-card-decision` because changing the record alone
cannot settle the delivery. Existing records omit `acceptanceGrounds`.

## Team changes

The installation decision store writes one `team-change` record for each completed hire, retirement or team publication. The first timeline step holds `teamChange` with the workspace, project, operation, before and after evidence, weekly cost change in USD, and relevant member or team versions. The timeline step also carries the reason and the identity of the Owner or team top. Older records omit the team fields.

`GET /api/decision-records/team-changes` returns the visible Decision Desk rows with `id`, `question`, `kind`, `atUtc`, `pinned`, `weeklyCostChangeUsd` and optional hiring `approval`. The Owner sees unacknowledged team-top changes, open hiring approvals and open proposals of a member for its own look and voice (`team-chat-proposal`, for the Owner only) pinned above other rows. Opening a team-top change as Owner sends `POST /api/decision-records/{id}/seen`; it returns 204 and records the acknowledgement for the installation. For the Owner, `GET /api/runner/orchestrator-feed` returns `teamEntries` with one decision row per recent team-top change, including the `decisionId` used by the detail link.

An open `team-hire-approval` step includes `teamHireApproval` with the team, shortlist, candidate, estimated weekly cost, current weekly cost and team budget. `POST /api/decision-records/{id}/approve-team-hire` uses that record ID, needs a human Owner with activation step-up, takes an optional body `{ "reason": "..." }` with a comment of up to 4,000 characters that is stored with the approval, and returns the settled decision after activation and onboarding. A repeated approval returns the settled record.

An open `people-partner-proposal` step includes `memberProposal` with the member, its team, the proposal kind and change and who decides it (`addressedTo`). The team editor's `/proposals/{id}/accept` and `/decline` routes settle it ([People partner review](people-partner-review.md#proposals)); a retirement closes the member's open proposals with `choice: "withdrawn"`.

The Owner sends `choice: "undo"` with the current `expectedSteps` and a reason to the existing override endpoint. Undo retires a hire, restores a retirement with its instance identity and notes, or restores the previous team version. Undoing a retirement also restores the team files its handover rewrote (`before.handover`) where they are unchanged since; moved goals and copied notes stay with their new holders. A later team version or incompatible member lifecycle change returns 409. Retrying the same override returns the existing override record.

### Design decision records

The initial `design-review-grounds` step includes `designGrounds` with
`decisionKind`, `resultSha` and `shadow`. A `design.review.ui` record
supplies `verdict`, `rules` (ID and statement), `screenshots` (paths
relative to the card's results directory), and `references` (matching
repository images and the screenshots each covers). A `design.rule.change`
record supplies the repository-relative design-directory patch as `diff`.
Older records omit this optional object.

A waiver records `ruleId` and the reason on the deciding step and outcome.
The Owner can answer an open active design decision after its team outcome
has referred it to the owner using `POST /api/decision-records/{id}/override`.
Use the current timeline count as `expectedSteps` and send `choice` and
`reason` as for a settled decision. For `waive`, also send `ruleId` from
the record's cited rules. An invalid rule yields HTTP 400
`invalid-design-waiver`. A successful reply returns the updated Decision
Record. Acceptance reads that record for the same delivery.

An active design decision can wait in Human Review after a passing review
and successful publication. The move into Human Review records the blocking
IDs in `lane_changed.details.designDecisionIds` (comma-separated) and the
questions in `designDecisionReason`. Earlier events omit both details.
The Owner sees an open referral pinned on the Decision Desk only while it
blocks acceptance of the card's current delivery. A replacement delivery,
completion or archival removes the old referral from the desk. The card's
decision history keeps the original record and its outcome, if any.
The desk reads these referrals through
`GET /api/decision-records/team-changes` with kind `design-review-grounds`,
`status: "open"` and `addresseeKind: "owner"`. The question links to
`#/decisions/{id}`, where the record supplies the options. A saved outcome
removes the open row. Shadow decisions stay advisory.
