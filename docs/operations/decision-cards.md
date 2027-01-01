# Decision cards

A decision card is a single question that blocks concrete work. It has kind
`decision` and stays in `1-preparation` while pending. The board and list show
its Decision badge and decider, the project header counts open decisions, and
the wiki inbox lists them beside Dossier decisions. A Dossier can contain many
questions and may produce cards; it keeps its own lifecycle. Both hosts use the
same decision record format. The [approved concept](decision-cards/index.html)
records the alternatives, evidence, and operator choices D1 to D5.

## Lifecycle and fields

Create a card with a question and two to four structured options. Each option
has a stable `id`, `label`, optional `consequences`, `effort`, and `risk`, and
may name implementation `requirements`. A recommendation pairs an option id
with a reason. `decider` is a client identity or `role:<name>`; it defaults to
`operator`. `dueDate` is optional. `dependants` names work blocked by the
choice; `appliesTo` names existing implementation cards that receive it.
Pending decisions cannot enter a runner lane. Cards with a `references.dependsOn`
edge to a pending decision show `blocked by` and cannot be claimed or moved to
Ready or Progress. The decider chooses one option and supplies a rationale.
The card records the choice, actor, UTC time and wiki record path, then enters
the decided state. Reopening requires a note, retains the choice and reopen
history, and blocks dependants again.

An operator may decide the default `operator` role. A card assigned to a named
client identity or role accepts only that client or role. The decision API
records the caller identity from `X-Client-Id` and checks it against the
assigned decider. The recommendation is advice, not an automatic choice.

## Applying the choice

If `appliesTo` names an implementation card, the apply step appends a decision
block with the question, chosen option, rationale and decision link to its
prompt, then moves it to `2-ready`. If no implementation card is linked, the
chosen option's `requirements` create coding cards through concept promotion.
The decision history records the updated or created keys and the apply outcome.
An apply failure leaves the decision recorded and can be retried with the same
choice. The accepted AGT-2792 example has two options, lock file or no lock
file, and recommends A based on the feasibility probe. Choosing A with a
rationale produces a Ready implementation card that references AGT-2792 and
contains the lock-file work and shared release requirements.

## Cards that a document option starts

A decision entry in a document (`openDecisions` or `decisions` in
`workbench.json`) may name the cards that each option starts:

```json
{
  "id": "D-1",
  "question": "Which export do we build?",
  "options": { "A": "Streaming export", "B": "Nightly file" },
  "optionCards": { "A": ["AGT-12", "AGT-13"], "B": ["AGT-14"] }
}
```

`optionCards` is optional. It maps an option id of the same entry to at most
20 card keys. An unknown option id, a malformed key or a longer list makes the
document invalid, and an option that starts cards cannot be edited away. The
document detail (`GET /api/projects/{project}/workbenches/{id}`) returns every
card as `key`, `title` and `lane`. Title and lane are absent when the project
of the document has no such card. The decision rail shows the cards as
"Starts:" under the option before the Owner confirms.

`POST /api/projects/{project}/workbenches/{id}/decisions/confirm` with the
outcome `record-only` saves the answers first and then handles the cards of
every answer whose option or comment changed:

- A named card in `0-backlog` or `1-preparation` moves to `2-ready` through
  the handler of `POST /api/tasks/{id}/move`. The checks and refusals of a move
  by hand apply. Cards in every other lane stay where they are.
- Before the move the card's brief gets a section "## Owner decision" with
  the question, chosen option, comment, name and time. A card has one section
  per decision. A changed answer replaces it, also in a named card that already
  waits in `2-ready`. The section stays when the move itself is refused.
- When the answer changes, a card that this decision moved to `2-ready` and
  that still waits there goes back to `1-preparation`. It stays when the new
  option or another answer of the document names it, or when it was moved to
  `2-ready` again later. A running or finished card is never stopped.
- An answer in the Owner's own words (`ownAnswer: true` with the text in
  `comment` and no `selectedOptionIds`) chooses no option, so it starts no
  card. Cards that an earlier option started go back by the rule above.
- The person needs `project.cards.write` in the project. Without it the answer
  is saved, no card moves and no brief changes.
- A repeat with the same `operationId` and the same answers changes nothing.
  It finishes a step that a server stop interrupted. The same `operationId`
  with other answers is refused with `operation-id-conflict`.

The response carries `cardStarts`: `movesAllowed`, `message` and, per changed
answer, `decisionId`, `title`, `optionIds` and `cards` with `key`, `title`,
`lane`, `status` and `reason`.

| `status` | Meaning |
|---|---|
| `started` | The answer moved the card to `2-ready`. |
| `already-ready` | The card already waited in `2-ready`. |
| `already-running` | The card is past `2-ready` or a run holds it. |
| `already-finished` | The card is in `6-completed` or `7-archive`. |
| `returned` | The changed answer sent the card back to `1-preparation`. |
| `refused` | The card did not move; `reason` says why. |

A refused card undoes neither the answer nor another card. Move it by hand
after you fix the reason, or save the answer again with a changed comment.

Every goal in `goals` of the document gets one
[journal](goals.md#journal) entry per changed answer with the decision and its
cards. The entry says "No card yet" when the chosen option names no card. The
saved answers are a decided decision record that names the goals, so the
responsible team lead gets the `goal.event` occurrence and plans the work.

Only this outcome starts cards. The outcomes `feature-spawn`, `rework` and
`archive` and the document register
(`POST /api/projects/{project}/dossiers/{id}/decisions`) do not.

### How far the cards of an answer are

The document detail (`GET /api/projects/{project}/workbenches/{id}`) carries
`progress` on every confirmed entry of `decisionEntries` (AGT-5557). It is
computed when the document is read and never stored:

```json
{
  "step": "in-work",
  "cards": [{ "key": "AGT-12", "title": "Export job", "lane": "5e-escalated", "live": false }],
  "heldBy": { "key": "AGT-12", "title": "Export job", "reason": "escalated", "sentence": "The backup disk is full." }
}
```

`cards` are the cards of the chosen option. The first row that applies gives
`step`:

| `step` | Meaning |
|---|---|
| `live` | Every card runs in every production environment of the project now, by the same projection as the card badges. A rollback takes the step back. |
| `checked` | Every card is in `6-completed`, or was archived from there. A project without a production environment ends here. |
| `in-work` | At least one card has started a run. |
| `decided` | No card has started, or the answer names no card, as an answer in own words does. |

- `live` of a card is `null` without a production environment, for a card that
  has not started, and while the delivery records cannot be read.
- `heldBy` is the first card that waits for a person, with one sentence:
  `escalated`, `waits-for-person` (Human Review, a parked card, a run that ended
  without a result or asks a question, an open decision card) or `brief-refused`
  (findings of the [brief check](../system/contracts/brief-check.md)). It is `null` when nothing is
  held.
- `plannedBy` is the responsible member of the document's goal. It is present
  only for an answer without cards.
- A key without a card has neither title nor lane. It keeps the answer below
  `checked`.
- A question that stands only in the page has no entry, so it cannot name cards
  and has no `progress`. The surfaces show it as decided without a card. While
  such a question has a confirmed answer, `workbench.plannedBy` of the document
  detail names the responsible member of the goal; it is absent otherwise, and
  when the goal has no such member.

The decision rail shows the four steps "Decided", "In work", "Checked" and
"Live" under the answer, the held card, and the cards to open below. An answer
without cards shows "No card yet." and who plans it. The
[goal page](goals.md) adds one line with the counts above the decisions, and
the phone page Decide shows the step of the answers of the last seven days
([brief list](operator-api.md#read-what-waits-for-you)).

## Reminders and API

An unanswered decision is due after three days by default if no due date was
set. The overdue sweep writes one reminder per pending cycle to the inbox and
activity feed and names the blocked cards. Reopening clears the reminder stamp
so a new cycle can be reminded.

| Action | API |
|---|---|
| Read cards and details | `GET /api/tasks/grouped` and `GET /api/tasks/{id}` |
| Create | `POST /api/tasks` with `kind: "decision"` and a `decision` object |
| Decide | `POST /api/tasks/{id}/decision` with `optionId`, `rationale` and optional [`readSources`](../system/contracts/decision-records.md#sources-and-citations) |
| Reopen | `POST /api/tasks/{id}/decision/reopen` with `note` |
| Migrate active prose | `POST /api/tasks/{id}/decision/migrate` with `expectedPromptSha256` and `decision` |

Mutations carry `X-Client-Id`. The migration endpoint accepts only an ordinary
task in Preparation or Escalated with a recognizable prose request, a matching
prompt digest, and valid decision content.

The one-off migration inventory on 2026-10-07 found AGT-2792 archived with
option A already recorded in prose. AGT-2736 through AGT-2738 had completed
with operator answers. No live card needed conversion. A pre-decision copy
of AGT-2792 is the migration acceptance fixture.
