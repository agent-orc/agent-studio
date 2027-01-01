# Team definition

A team describes the owner’s choice of members, hierarchy, communication and decision rights for a project or workspace. The Studio server owns reads from the [installation data repository](studio-data-repository.md). A project has its own team file and a workspace team is optional. The owner is the final escalation destination. The server exposes two resolution queries and the data repository accepts validated hand edits on `main`.

## File format

Save a UTF-8 JSON object at `workspaces/<workspaceId>/projects/<projectId>/team.json` or `workspaces/<workspaceId>/team.json`. Use stable registry IDs in the path. Set `schemaVersion` to `1`. All three arrays are required. Empty arrays are valid. The optional `memberSettings` object is described under [Member chat model](#member-chat-model), and the optional `presentationStyle` under [Look and voice](#look-and-voice).

- `members` lists distinct, stable team member instance IDs from the workspace. Use the instance ID from the team member record.
- Each entry in `relations` has `kind`, `from` and `to`. Both ends use instance IDs. `reports-to` points from the member to the person they report to. `escalates-to` points from the member to the next escalation destination. `second-opinion-for` and `decides-disputes-of` point from the giver or decider to the member they serve. `hands-off-to` points from sender to recipient. `informs` also provides `what` (`report`, `handoff` or `alarm`) and `when` (nonblank text).
- A project `escalates-to` relation can add `"targetTeam": "workspace"`. Its destination must appear in that workspace’s team file. All other relations connect members in the current file. A workspace can define its own escalation links among its members.
- Each entry in `rights` specifies `decisionKind`, `right`, `holder` and `team`. The kind is a lowercase operation identifier such as `card.requeue`. The right is `alone`, `with-second-opinion`, `upward-only` or `owner-only`. The holder is `owner` or the team member’s `@handle`. A handle retained by the Studio after a rename still identifies the same member. The team object names the file’s scope with `workspaceId` and, for a project, `projectId`. There is one entry per holder and decision kind. The `owner` holder can declare an `owner-only` right.

Example project team for `ws-default` and `PROJ-001`. The example assumes that the installation has the three named instance IDs and the first member has the handle `@cost-alpha`.

```json
{
  "schemaVersion": 1,
  "members": [
    "prs_11111111111111111111111111111111",
    "prs_22222222222222222222222222222222",
    "prs_33333333333333333333333333333333"
  ],
  "relations": [
    {
      "kind": "reports-to",
      "from": "prs_11111111111111111111111111111111",
      "to": "prs_22222222222222222222222222222222"
    },
    {
      "kind": "escalates-to",
      "from": "prs_11111111111111111111111111111111",
      "to": "prs_22222222222222222222222222222222"
    },
    {
      "kind": "second-opinion-for",
      "from": "prs_33333333333333333333333333333333",
      "to": "prs_11111111111111111111111111111111"
    },
    {
      "kind": "decides-disputes-of",
      "from": "prs_22222222222222222222222222222222",
      "to": "prs_11111111111111111111111111111111"
    },
    {
      "kind": "informs",
      "from": "prs_11111111111111111111111111111111",
      "to": "prs_22222222222222222222222222222222",
      "what": "report",
      "when": "After the weekly cost review"
    },
    {
      "kind": "hands-off-to",
      "from": "prs_11111111111111111111111111111111",
      "to": "prs_33333333333333333333333333333333"
    }
  ],
  "rights": [
    {
      "decisionKind": "team-member.report.publish",
      "right": "with-second-opinion",
      "holder": "@cost-alpha",
      "team": { "workspaceId": "ws-default", "projectId": "PROJ-001" }
    },
    {
      "decisionKind": "team.hire",
      "right": "owner-only",
      "holder": "owner",
      "team": { "workspaceId": "ws-default", "projectId": "PROJ-001" }
    }
  ]
}
```

## Project card planning (`card.plan`)

The project Product manager, or Developer in a one-member team, may hold the
`card.plan` right `alone` at autonomy A1. Studio requires an active team
member, a live operation grant and the published project right when it applies
planning output. The benchmark planner starts active when the team is placed.

The occurrence receives `cardPlanning` grounds with the project name, brief,
member IDs and their configured routes, existing card titles, or a refusal
reason. For benchmark projects the brief comes from `kit/<version>/brief.md`
at the resolved kit commit. Phased benchmark runs include the verified content
specification and P1 deployment instructions in the initial planning grounds.
Other projects may provide `brief.md` in their
`workspaces/<workspaceId>/projects/<projectId>/` data directory. The maximum
brief length is 24,000 characters. The benchmark start schedules an initial
occurrence through the normal team-member admission and allowance checks.
Planning requires a runner advertising `executor:card-planning` and sending
`cardPlanningSupported: true` when claiming an occurrence. Such leases carry
`cardPlanning: true` and a base allowance of up to 48,000 input and 8,000
output tokens. The input limit also covers the delivered
[session skill preface](role-skills.md#session-kind-skills) through the
optional `sessionSkillInputTokens` allowance. Older runners continue to
receive ordinary occurrences.

The team member returns optional `cardPlan`, an ordered array of zero to 20
objects with `title` (120 characters maximum), `summary` (1,000 maximum),
`prompt` (4,000 maximum), `memberId` (a member in the grounds), and `dependsOn`
(an array of distinct one-based positions of preceding cards). Titles must be
unique within the plan. Studio rejects invalid plans before creating cards.
Studio uses each assigned member's resolved CLI, model and thinking level,
including hard-pinned benchmark settings, and creates the cards in Backlog
with stable task dependency references. It then promotes the cards into Ready
through the ordinary [brief check](brief-check.md) entry hook. Pending checks
hold pickup, and findings return cards to Preparation. Replaying a completed
occurrence reuses its created cards.

An optional `teamPlanning` value in the project's `project.json` data file
allows `"on"` (also the default when absent) or `"off"`. An invalid value
refuses planning. The Owner can change this file to stop new planning effects.
A benchmark run must be running, with pickup enabled and neither a pending
nor reached budget or time limit. Studio checks the limits again after
charging occurrence usage and before card creation and promotion. A stopped
run or disabled setting produces no new cards. The member's `card.plan` log
event records created card keys in `outputIds` and a refusal or no-work reason
in `reason` when applicable. An interrupted publication resumes its durable
prefix, subject to the live grant and the same stop checks.

## Member chat model

An optional `memberSettings` object holds settings per listed member, keyed by
instance ID (AGT-5166, owner decision E2 of 19 December 2026). Its `chat`
object sets the model a chat with that member runs on: `cli` (`claude`,
`codex`, or `agy` for the `gemini` CLI type) and `model` are required,
`effort` is optional. A missing effort takes the list default's effort when
the CLI matches, otherwise the CLI's first listed effort; agy models carry
their effort in the model id. Settings of an instance ID the file does not
list are ignored. A file without `memberSettings` is valid, and its members
use the [chat model allow-list](../domains/runner.md) default
(`claude` / `claude-opus-5-6` / `low` without configuration; Opus 5.5 until
21 December 2026).

```json
"memberSettings": {
  "prs_11111111111111111111111111111111": {
    "chat": { "cli": "claude", "model": "claude-sonnet-5-5", "effort": "medium" }
  }
}
```

A chat with a member takes the project team file's value, else the workspace
team file's. The person can switch the model of one conversation in the
composer; that switch is stored with the conversation and wins over the
member's value, and the next conversation starts on the member's value again.

The validator rejects a `chat` without `cli` or `model`, unknown fields, and,
in a commit that sets or changes a member's chat model, a value the configured
allow-list (`Orchestrator:ChatModelAllowList`) does not include. The allow-list
is configuration and may shrink later: a published value it no longer
includes stays valid in the file, does not block other edits of the team, and
the chat then runs on the default. Studio releases before AGT-5166 reject the
`memberSettings` field, so write it only after every host runs a release that
reads it.

## Look and voice

A team has one drawing style, and each member can have a line, a tone, a habit,
a picture and a spoken voice of its own (AGT-5549, Owner decision of
28 December 2026). They change pictures and wording only. Facts, rights, tools
and marks never depend on them. All fields are optional, and a file without
them reads and shows as before.

```json
"presentationStyle": {
  "set": "people",
  "people": { "family": "Round heads", "palette": "Harbour", "background": "Paper",
    "stroke": 40, "round": 70, "colour": 55, "contrast": 60, "detail": 30, "rough": 10 }
},
"memberSettings": {
  "prs_11111111111111111111111111111111": {
    "presentation": {
      "line": "Objects when a proof is missing.",
      "tone": { "warmth": 40, "directness": 80, "scepticism": 75, "humour": 10, "length": 25, "formality": 50 },
      "habit": "Names the source of every number.",
      "voice": "Short, calm sentences. Says first what is missing.",
      "answerLength": { "chat": 2, "alert": 1, "round": 1, "report": 4 },
      "portrait": "<SHA-256 of the stored picture>",
      "recipe": { "seed": 7 },
      "speech": { "voice": "Gacrux", "rate": 1.0, "pitch": 1.0 }
    }
  }
}
```

| Field | Content | Limit |
|---|---|---|
| `presentationStyle.set` | The drawing style of the team; required in `presentationStyle` | `flowers`, `birds`, `animals`, `toys`, `patterns` or `people` |
| `presentationStyle.people.family`, `.palette`, `.background` | Names of the drawn people | 1 to 40 characters each |
| `presentationStyle.people.stroke`, `.round`, `.colour`, `.contrast`, `.detail`, `.rough` | Sliders of the drawn people | 0 to 100 each |
| `presentation.line` | Sentence under the name | 1 to 90 characters |
| `presentation.tone` | Sliders `warmth`, `directness`, `scepticism`, `humour`, `length`, `formality` | 0 to 100 each |
| `presentation.habit` | What one recognises the member by | 1 to 160 characters |
| `presentation.voice` | The style text made from tone and habit; the only one of these texts the model gets | 1 to 240 characters |
| `presentation.answerLength` | `chat`, `alert`, `round` and `report`; `chat` and `alert` are required in it. Without `round` the morning round decides, without `report` a report has length 4 | 1 (one line) to 4 (full) |
| `presentation.portrait` | Name of the [stored picture](studio-data-repository.md#member-portraits) | Lowercase SHA-256 of the file |
| `presentation.recipe` | Values from which the picture was drawn | JSON object of at most 2048 bytes |
| `presentation.speech` | `voice` (name of at most 100 characters) and `rate` for the [spoken round](filesystem.md#speech-agt-5606); a name Studio does not have leaves the voice of the role. `pitch` is stored and not used | 0.5 to 2 for `rate` and `pitch` |

Every text is one line without control characters. Sliders are whole numbers.

**Unknown fields.** A field this version does not know inside
`presentationStyle` or `presentation`, also in their nested objects, is kept on
a round trip and reported by the check as the warning
`presentation-unknown-field`. Everything else in the file stays strict.

**Check.** The [editor check](#team-editor-api), a publish and a hand commit
apply the same limits, with the error `presentation-style` or
`member-presentation`. A portrait that is not stored in the workspace is the
error `portrait-not-stored`. A stored picture cannot be deleted while a team of
the workspace names it.

**Who and how.** Only the Owner changes these fields, through `POST /publish`
with its version check and [change record](decision-records.md#team-changes). A
team top with `team.edit` gets HTTP 403 `team-presentation-owner-only`; its
other edits keep the look of every member that stays in the team. A member can
propose a change of its own line, tone, habit and answer length in the chat;
it applies when the Owner approves it
([own look and voice](../../concepts/orchestrator-chat.md#own-look-and-voice-of-a-member-agt-5580)).

**Installation setting.** Studio writes these fields only while
`TeamPresentation:Write` is `true`. It is off by default, because a Studio
version that does not know the fields refuses a team file that has them, and an
installation must be able to go back to its former version. The operator turns
it on when the live version and the one before it both read the fields (both
contain AGT-5549): in a networked Compose install set
`STUDIO_TEAM_PRESENTATION_WRITE=true` in the stack's `.env` and recreate the
API service. The sets `birds` and `animals`, and pictures with
`shape-rendering`, need AGT-5550 in both versions, because an earlier one
refuses them. While it is off:

- A draft that sets or changes one of the fields has the error
  `presentation-off`, so `/publish` returns HTTP 422 and commits nothing.
- A draft that leaves the fields as the active file has them, or removes them,
  can be published. Turning the setting off therefore blocks no other edit.
- Undoing a team change that would bring the fields back returns HTTP 409
  `presentation-off`.
- Reading, storing pictures and hand commits are not affected. A hand commit
  that sets the fields earlier has the same risk on a way back.

- `POST /load` answers `savesPresentation: false`, and the page
  [Look and voice](../domains/frontend.md#look-and-voice-agt-5550) says so.

**Style text.** Studio makes `voice` from tone and habit as
`Tone: <words>. Habit: <habit>.` A slider from 0 to 34 gives the word of its
low end, one from 66 to 100 the word of its high end, and the middle none. The
rule is `presentationStyleText` on the page and
`TeamPresentationProposal.StyleText` for the proposals of members; both pass the
cases in `testdata/presentation-style-text.json`.

**Where Studio shows them.** The lookup is the one of the chat model: the
project team file, else the workspace team file, each only for the members it
lists. The first file with a `presentation` for the member counts as a whole.

| Place | Shows | Without a value |
|---|---|---|
| Morning round | `line` and picture | Line and drawing of the role |
| Team page (Work, People) | Picture | Monogram |
| Chat (answers, recipient, mentions, second opinions) | Picture | Monogram |

**Style note.** The instructions of a member in the chat and in every session of
the [morning round](filesystem.md#runs-of-the-morning-round-agt-5544) get one line from
`TeamMemberStyleNote.For`: the `voice`, the answer length of the place, and
"This note is about wording only. It changes no fact, number, right or mark."
A member with neither value gets no line. The rest of the instructions, the
rights and the tools are the same with and without it. In the round the line
also says that the language, the format, the fields and the limits come first.

**Try a tone (AGT-5579).** `POST
/api/workspaces/{id}/team-members/{memberId}/presentation/samples` asks a member
three fixed questions with fixed example facts, each once in the stored and once
in a draft tone. Only the Owner may call it. It writes neither the team file nor
a chat.

- Request: `{ "voice": "<style text>", "projectId": "PROJ-001" }`. An empty or
  missing `voice` is a member without a style text. `projectId` names the project
  whose team file counts, without it the project the member is placed in. The
  stored answer length of the chat applies to all answers.
- Answer: `tokens`, the sum of all calls that reported their usage in time, and three
  `samples`. Each has `question`, `facts`, `current` and `draft` with `text` or
  `error` (`time-limit`, `no-quota`, `no-host`, `model-failed`), and `comparison`
  with `sameFacts`, `missingInCurrent` and `missingInDraft`. `comparison` is null
  when one of the two answers is missing.
- The comparison (`SampleFacts`) is a pure function. Every number, time and state
  word (red, green, blocked, nothing to do) of the facts must be in both answers.
  It knows other forms, such as `2:20 pm` or "three", but not the meaning of a
  sentence. It is a hint and blocks no save.
- The answers come from the chat model of the member, as one-shot calls in an
  empty folder. Claude gets no tools. Codex has no switch for that: it keeps the
  read-only sandbox of the chat, and the instructions forbid tools.
- Limits: six answers, 60 seconds for all of them together, one try at a time per
  person. At 60 seconds the route answers with what is there and marks each missing
  answer with `time-limit`, also when a call takes longer to stop; the next try can
  start at once. Such a call can still end later and use tokens that `tokens` does
  not count, and the page says so next to the number. The usage of the workspace
  has the calls that reported their usage under the source `tone-sample`.
- Refusals: 400 `invalid-voice`; 404 `workspace-not-found`, `project-not-found` or
  `team-member-instance-not-found`; 409 `team-member-retired`, `samples-running`
  or `sample-model-unsupported`, when the chat model cannot answer without a chat.

## Naming strategy

An optional `namingStrategy` selects how Studio names new team members placed
at this team. A missing or null value uses the
[installation default](studio-data-repository.md#installation-settings).
Project and workspace placements each read their own team file. The
installation team uses the installation default.

| Value | Selection rule |
|---|---|
| `"V1"` | Short Agent role and place, such as `Quality · AGT`, then `Quality 2 · AGT` and onward. |
| `"V2"` | Neutral international given names, starting with Quinn. |
| `"V3"` | Neutral given names beginning with the Agent role's initial. |
| `{"kind":"V4","theme":"stars"}` | One of `stars`, `rivers` or `minerals`. |
| `{"kind":"V5","names":["Cypress","Kestrel"],"order":"in-order"}` | The team's list. Omit `order` for list order, or use `"random"` to select among unused entries. |

V1 through V3 also accept an object with a `kind` field. V5 names must each
have 1 to 200 characters and be distinct without regard to case. V3, V4 and V5
fall back to V2 after their preferred pool is exhausted. An invalid value is
reported by the editor check as the `naming-strategy` error. The team editor
(AGT-4985) offers the installation default and V1 to V5; choosing the
installation default removes the field. A changed strategy applies to members
added afterwards; existing members keep their names. Once every V2 name
has been used, Studio looks for the first available name with a numeric suffix
starting at 2. Current and old names of retired members stay reserved. The
[instance routes](../domains/tasks.md#team-member-catalogue-and-workspace-activation-pt-1)
describe rename, alias and search behavior.

## Validation and versions

The repository checks the shape, each of the two hierarchy graphs for cycles, and each member for at most one reports-to destination. A dispute decider must differ from the member whose dispute they decide and from anyone giving a second opinion for that member. The repository checks a workspace team update or deletion against the project links that depend on it. Error messages name the affected members.

An `alone` or `with-second-opinion` right must name an operation in the member’s Agent role at its effective autonomy. `upward-only` can refer a delegable operation beyond that member’s role. Operations outside the existing team member operation surface require `owner-only`. A `with-second-opinion` right without a giver produces a warning and can be published.

The Owner can publish or revoke two additional rights, `team.hire` and `team.edit`, as `alone` entries for the team's top. The top is the only listed member without an outgoing `reports-to` relation. A team with several reporting roots needs a single root before the Owner can grant either right. The grants apply only to the named team. A member must be Active to exercise them. The optional `weeklyBudgetUsd` is a nonnegative amount set by the Owner. An unset budget routes delegated hires to Owner approval. Existing files can omit the budget and both grants.

Hand edits and Studio changes use the same validator. Incoming errors keep the last validated snapshot active and produce an Activity item. Studio writes are held while the branch tip is invalid. The resolution query rechecks the relevant files against current member settings so a later role change can make a previously published right unavailable. A file’s version is the full commit SHA of its latest path change in the validated snapshot. An unrelated commit advances the snapshot SHA and preserves the file version.

## Held-card acceptance right

The Owner may grant the project team decision kind `card.acceptance` to a
member whose role and effective autonomy permit `team-member.decision.request`.
Use the `with-second-opinion` right and a distinct `second-opinion-for`
relation. No shipped template assigns this right automatically. The Owner
may instead reserve it with `owner-only`. More than one holder leaves the
decision with the Owner. The right has two optional fields.

- `mode` is `shadow` (the default when omitted) or `act`.
- `ownerKeptCardKinds` is an array of card kind, execution mode or structural
  task type names matched case-insensitively. Omission or an empty array
  reserves no additional kinds.

For example, the following right is initially advisory and reserves research
and decision cards.

```json
{
  "decisionKind": "card.acceptance",
  "right": "with-second-opinion",
  "holder": "@reviewer",
  "team": { "workspaceId": "WS-001", "projectId": "PROJ-001" },
  "mode": "shadow",
  "ownerKeptCardKinds": ["research", "decision"]
}
```

The acceptance rail raises this decision for held Human Review cards when the
right has two available members. Act requires both members to be Active.
Failed build/test or batch gates, missing integration of a code delivery,
and owner-kept kinds exclude the card. The same conditions are checked
again before an effect, together with the delivery revision and current
published delegation. Both verdicts are required, even if a member rates
the decision as routine. A split stays with the Owner, irrespective of the
team's ordinary dispute relations, and nobody is asked again.

A missing verdict keeps the decision open. The next pass of the acceptance
rail asks only for the missing verdict. A verdict already given stays and
is not shown to the other member. A refusal for capacity or quota does not
count as an attempt. A failed call, a timeout or an invalid answer counts.
After three of them for one member the decision goes to the Owner with the
last reason. The card timeline and the decision record name the member,
the reason and the time, for example "Jordan: no verdict yet, no Claude
account with a current usage reading". Passes with the same reason update
the time on the record entry and add no card timeline row. A new delivery
revision closes the open decision and starts a new one. Decisions already
closed for a missing verdict before this rule stay with the Owner.

In Act, agreement on accept applies the existing completion admission with
a written reason and actor `team-member:<instanceId>`. Agreement on reject
queues a continuation with both reasons. The ordinary Owner-confirmed
override remains available on the card. In Shadow, both reviews are
advisory and a later human acceptance or follow-up is compared against
both verdicts. The card's decision record and timeline expose the reasons.
One record is keyed to the Human Review delivery revision. Changing the mode
takes effect for new decision revisions. No project configuration is added.

The Owner sets both fields in the team editor. For the `card.acceptance`
decision kind with the `with-second-opinion` right it offers **Advise only**
(`shadow`, also shown when `mode` is absent) and **Accept or send back when
both agree** (`act`). **Always leave to me** writes `ownerKeptCardKinds` from
the execution modes `coding`, `planning`, `research` and `concept`, the card
kind `decision` and the types `bug`, `feature` and `chore`. Other names in the
file are shown as well and stay until the Owner clears them. The last cleared
name removes the field. Choosing another decision right removes both fields.
The editor states the effect with both member names. It says when a missing
second opinion, a second holder, an unavailable member or a workspace team
leaves every card with the Owner, and can add the missing
`second-opinion-for` relation. Publishing a draft that newly sets `act`
names the change of authority above the consequences.

## Design decision rights

The Design lead descriptor includes both operations starting at revision
`2026.12.7`. A member can hold either right as `alone` or
`with-second-opinion` when their adopted descriptor lists the operation and
their effective autonomy is A1 or higher. Existing activations can adopt the
new role revision before a team grants either right.

| Decision kind | Paths or trigger | Allowed outcomes |
|---|---|---|
| `design.rule.change` | Changes to files matching `docs/quality/design/**`, including nested files | `accept`, `changes-required` |
| `design.review.ui` | A visual-review verdict of `concerns` citing a DR id | `accept`, `changes-required`, `waive`. A waiver requires the rule id and a reason. |

Example entries in the `rights` array for a project team whose Design lead
member has the handle `@design-agt`.

```json
[
  {
    "decisionKind": "design.rule.change",
    "right": "alone",
    "holder": "@design-agt",
    "team": { "workspaceId": "ws-default", "projectId": "PROJ-001" }
  },
  {
    "decisionKind": "design.review.ui",
    "right": "alone",
    "holder": "@design-agt",
    "team": { "workspaceId": "ws-default", "projectId": "PROJ-001" }
  }
]
```

## Resolution API

| Method and route | Permission |
|---|---|
| `POST /api/projects/{projectName}/team/resolve` | `project.read` on the addressed project |
| `POST /api/workspaces/{workspaceId}/team/resolve` | A workspace-wide `workspace.read` binding |

The project route accepts a project registry ID, display name or short code. The workspace route takes a workspace registry ID. The JSON body requires `memberId` and `decisionKind`. The kind uses lowercase letters, digits, dots and hyphens, starts with a letter, and has at most 100 characters. Browser POST requests use the Studio's same-origin checks. The query observes the configured origin and validates the Git snapshot as part of the resolution. Publishing a team uses a separate operation.

HTTP 200 returns the requested `memberId`, `teamVersion` and `snapshotVersion`. `workspaceTeamVersion` is the workspace file’s SHA when a project path enters that team. `reportsTo`, `secondOpinionGiver` and `disputeDecider` contain instance IDs or null. `escalationPath` starts with the first configured `escalates-to` destination and follows the first such relation at each step. Each step has `id` and `team`. The last step has `id` set to `owner` and a null `team`. The first matching second-opinion or dispute relation supplies the corresponding ID. The returned `right` uses the file entry shape. A missing member-specific right resolves to `owner-only` with `holder` set to `owner`. `warnings` lists validation issues with `severity`, `code` and `message`.

HTTP 400 covers missing or malformed lookup fields. HTTP 404 covers an unknown scope or member or a team whose file is absent. HTTP 409 with `team-definition-invalid` reports a published definition that fails against current member settings. HTTP 503 reports a data repository read failure. The project and workspace queries share the Studio server’s resolution service. In-process runtime callers can resolve against the locally observed branch with the same versioned result.

The in-process `TeamDefinitionReader.ResolvePathOwner` query takes a team scope
and a repository-relative file path with forward slashes. It uses the locally
observed snapshot by default and revalidates the team against current member
settings. It matches paths case-sensitively against the operation catalogue
and returns the stable instance ID of the member with an `alone` or
`with-second-opinion` right in that team. The query accepts current and
previous handles from the team file. No matching grant returns null. Multiple
distinct holders produce `team-path-owner-ambiguous` (409). A malformed path
produces `invalid-repository-path` (400). Missing or invalid team definitions
use the same errors as member resolution.

## Decision flow

The team decision coordinator (AGT-4982) applies these rights when a team member
decides. A caller passes the decision ID, the team, the deciding member, the
decision kind, the target and its revision, the allowed outcomes and the
grounds. The coordinator resolves the member's right for the kind once, as
described under [Resolution API](#resolution-api), and stores the result on the
first step. The decision uses that team version's rights and relations until
it ends. A newer team version applies only to decisions that start after it.

| Right | Flow |
|---|---|
| `alone` | The member decides. A second opinion runs if the member rates the decision `sensitive` and the team names a `second-opinion-for` giver. Without a giver the record says "No second opinion in the team." |
| `with-second-opinion` | The member and the giver start together, and the second opinion always runs. |
| `upward-only` | The member records a proposal. Its `reports-to` member decides with the proposal. Without one, the first member on the `escalates-to` path decides, and an unavailable member passes it to the next one. Without either relation the owner receives an open decision. |
| `owner-only` | The owner receives an open decision. No member verdict is recorded. |

The giver starts as soon as the member reports its rating, before its verdict
exists. The giver's input contains the grounds and not the first verdict. The
verdicts are compared once both exist. If they agree, the first verdict stands.
If they differ, the member named by `decides-disputes-of` decides with both
verdicts and their reasons. If no dispute decider is named, or it is one of
the two, the decision follows the member's `escalates-to` path. The first
member on that path who is neither of the two decides, and a path that reaches
the owner leaves an open owner decision.

The coordinator imposes no time limit. A model or transport error, or a
verdict outside the allowed outcomes, makes a check unavailable. A second
opinion or dispute check that is unavailable is recorded, and the decision
continues without it: the first verdict stands, or the split goes to the
next member on the path. If the deciding member is unavailable, the owner
receives the open decision. Denials and hard limits still apply.

Every step is stored in the [decision record](decision-records.md#team-decisions).
Before an effect, the coordinator checks only the target revision again. A
changed revision is refused and nothing is applied. The final step and the
effect are written in one decision-database transaction. A replay reuses
recorded verdicts and returns the existing result without running the effect
again. An effect that touches another store should also be idempotent for the
decision ID. A Shadow decision applies no effect. Its steps are advisory and
leave the record's status and choice unchanged.

### Chat proposal intake

The coordinator takes the member, team, operation, validated typed proposal,
chat context and run ID. The same grant lookup supplies the prompt's reachable
operations. A missing member grant refuses chat intake, while an explicit
`owner-only` grant opens an Owner decision. A workspace member outside the
project team uses its workspace team. Upward routing uses the reports-to lead,
then the escalation path. When there is no lead, it opens an Owner decision.

For each accepted intake the coordinator creates one open record keyed to the
turn's run and proposal. The proposal step pins the resolved right and
relations and contributes the run's stored version set. The stored chat
proposal includes its context, proposal ID, kind, arguments, mode and lead
handle when present. Human choices append to that record through the
[chat action and decision routes](../../concepts/orchestrator-chat.md#team-member-proposal-decisions-agt-5100).

### Second opinions in the chat

A person can ask for a second opinion on any member answer (AGT-5103). This
needs no entry in `rights`, because the answer applies no effect. The
coordinator reads the member's `second-opinion-for` giver and
`decides-disputes-of` decider from the same team, runs the
[decision flow](#decision-flow) as `with-second-opinion` with the decision kind
`chat.answer`, and asks the decider once when the verdicts differ. Without a
decider the split goes to the owner. An accepted proposal with the
`with-second-opinion` right continues its own record the same way; its effect
still waits for a person's approval. The
[chat contract](../../concepts/orchestrator-chat.md#second-opinions-agt-5103)
defines the routes and what each member sees.

## Team editor API

In **Team**, the Owner opens **Manage** and selects **Edit** beside the
workspace team, or chooses a project and selects **Edit** there. Desktop
shows the hierarchy, communication and decision layers and a member panel.
Below 600 px the indented outline takes the place of the canvas. Adding an
existing team member changes the draft. Activating a new team member uses
`POST /api/workspaces/{id}/team-members/instances` and its normal Owner
second-factor check. Activation creates the instance before a team version
is published. Removing a member from the draft clears their local relations
and rights. The underlying instance retains its activation state.

To grant Design ownership, open **Team**, then **Manage**, edit the workspace
or project team, and select **Check**. The check returns a `design-rights-missing` warning
with the Design lead's instance ID in `memberIds` when the team has a
`design-lead` member and neither design decision kind appears in its rights.
Issue messages name members ("Alex (design lead) has no rights for design
decisions yet."); instance IDs appear in `memberIds`, and in a message only for
an ID that matches no member of the workspace.
Select **Add design rights** on the warning to add both rights as `alone`
for that member in the draft. The action requires the member's adopted role
revision to include both operations and their autonomy to be A1 or higher.
The draft also gains a `second-opinion-for` relation from the team's Quality
lead when available. The editor keeps an existing matching relation and skips
a Quality lead who already decides disputes for the same Design lead.
Select **Check** again, then **Publish** and confirm the version.

Each editor path starts with `/api/projects/{projectName}/team` or
`/api/workspaces/{workspaceId}/team`, with the same scope lookup as resolution.
The editor uses a human Owner session with `workspace.administer`. Browser requests use the Studio's same-origin and CSRF checks. Loading explicitly
observes and validates the data repository, using the same refresh behavior
as resolution.

| Method and suffix | Request | Successful response |
|---|---|---|
| `POST /load` | No body | `scope`, the `owner` display name, `definition`, the active file `version`, and the workspace's `members`, Agent `roles`, decision `operations` and `workspaceMembers` eligible as cross-team escalation targets. An unpublished scope returns an empty schema-1 definition and null version. `members` includes stable IDs, current and previous handles, role revisions, and grantable operations. `roles` includes available activation slots at the requested place. `operations` marks the decisions reserved for the Owner. `installationNamingStrategy` is the installation default strategy as `{kind, theme, names, order}`, which the editor shows as the preselected value. `savesPresentation` says whether this installation writes [look and voice](#look-and-voice). |
| `POST /presentation/versions` | No body | `versions`: the last ten changes of [look and voice](#look-and-voice) in the history of the team file, newest first, each with `version`, `atUtc`, `person`, `style` and `members` (the `presentation` per member). Commits that change something else are left out. Studio reads at most 200 commits of the file; when there are more, the oldest change in this window is left out, because the state before it is not known. Owner only. |
| `POST /check` | The draft definition in file format | `issues` from the fixed limits. Every issue has `severity`, `code`, `message` and `memberIds` with the affected instance IDs when available. Resolution warnings also include `memberIds`. A workspace check includes errors in dependent project teams. |
| `POST /publish` | `definition` plus `baseVersion` copied from the read, including null for a first publication, and optional `reason` | `version` and `issues`. The server checks again and commits under the caller's name through the data repository. An identical active definition returns its existing version, including on retry after an interrupted response. Use the returned `version` as the base for the next edit. |
| `POST /members/{memberId}/retire` | Stable instance ID and optional body with `reason`, `successor` and `relations` | The retired member, with its identity and history retained. The handover removes it from the team files, reassigns or empties the relations and rights it holds, and moves its notes and goals ([retirement with handover](people-partner-review.md#retirement-with-handover)). An unknown member in this team returns 404; repeating the retirement of a member the handover already removed returns it. A retirement that would violate a fixed limit of the team checks, as the handover leaves the teams, returns 422 `change-fixed-limit` ([change impact](change-impact.md)). |

`/publish` and `/members/{memberId}/retire` also accept the current top's occurrence-bound team member session with `team.edit`. The top must preserve its position, its rights, Owner entries, both team grants and the weekly team budget. It can assign an actionable decision right only if it holds that right itself and the recipient's Agent role permits it. Only the Owner can retire the top. An unauthorized edit or retirement returns 403. Accepted edits, grant updates and retirements produce [team change decisions](decision-records.md#team-changes).

A check that finds errors still returns HTTP 200. Publishing with errors
returns HTTP 422 with the current `version` and the issues. Warnings allow
publishing. A version conflict returns HTTP 409 with `team-version-changed`
and preserves the active team. An unrelated repository commit preserves the
file version. A concurrent unrelated write can return HTTP 409 with
`team-data-changed`. The same draft can be checked and retried.
Malformed draft JSON returns HTTP 400, an unknown scope returns HTTP 404,
and a repository failure returns HTTP 503. The data repository retains the
last validated version and manages remote publication through its existing
push queue.

## Duration of team rights

The Owner chooses once per workspace how long the standing grants of its team
members last (AGT-5466): `7-days` (the default), `30-days`, `90-days` or
`until-ended`. Activation, reactivation, a change of attributes and **Renew**
in **Team**, **Manage** use this duration. Operations, rate and session length
of a member do not depend on it. The report-only grant of a member on probation
lasts at least 30 days.

`PUT /api/workspaces/{id}/team-members/grant-duration` with
`{"duration": "until-ended"}` saves the choice and renews the grants of all
serving members in the same step. It needs a human Owner session with
`workspace.administer` and one fresh step-up, and answers `duration`, the
renewed `grants` and `skipped`, the members without an active access identity.
The choice is saved even when every member is skipped. An unknown value returns 400 `invalid-grant-duration` and
leaves the step-up unused. A missing step-up returns 403 `step-up-required`,
one given for another request or duration `step-up-other-action`.
Service accounts and member sessions get 403.

A grant with `until-ended` pauses when its member completed no run for 30 days,
counted from the last completed run, the last renewal or the issue of the grant,
whichever is latest. A paused grant admits nothing. `POST .../renew-grants`
with one step-up continues it; choosing a duration does the same. A run counts as
completed as follows:

| Member | Evidence of a completed run |
|---|---|
| Members with sessions | A completed occurrence in the scheduling ledger |
| Steering | A decision in its case record |
| Chronicler | A milestone it proposed |
| Organisation department, People partner | A published report or monthly review; it counts until the end of its calendar month, because the next one can be due 31 days later |

A member that records none of these pauses 30 days after the last renewal.

Three days before a dated grant ends, **Needs you** shows one item per workspace,
"Team rights end on <date>", with a link to **Manage**. A renewal removes it.
In the last 24 hours the item [Team stands still](../domains/tasks.md#team-stands-still-agt-5391)
takes its place and offers the renewal itself.
Grants with `until-ended` raise no item. The header of the team page shows until
when the rights last, or which members paused. The Owner continues them there on **People**, or in the
permission row of **Manage**.
Stopping a member or the whole team revokes its grants at once, whatever the
duration.

`GET /api/workspaces/{id}/team-members` returns the state in
`permissionDuration`, `permissionEndsAtUtc`, `permissionUntilEnded` and
`pausedPermissions` ([operator API contract](operator-api.md)). The
installation team keeps seven days and has no such setting.

## Team catalog

**Templates** in the Manage tab of the Team page opens a catalog for the selected workspace. Template versions are
installation-wide. Each row shows its Agent roles and the active teams in that
workspace associated with the version. An archived project is omitted. Changes
made in the team editor keep the team's association until a different template
draft is published there.

### Shipped starter teams

Studio ships five read-only starter teams alongside Owner templates. Each
version has a purpose, role slots, reporting relations, and scoped decision
rights. Versions live in `backend/Policies/team-templates/<id>.v<version>.json`
and are embedded in the release. The `shipped-` ID prefix keeps these versions
distinct from saved templates, including a saved copy with the same name.
Publish changes as a new integer version and retain earlier files so existing
placement origins and comparisons can still resolve them.

| Version 1 | Purpose and roles |
|---|---|
| Software product team (`shipped-software-product`) | Build a product from roadmap through release with Product manager, Developer, Design lead, Review, Quality lead, Deployment and hosting, and Card steward. |
| Website team (`shipped-website`) | Build and publish a website with Product manager, Developer, Design lead, Documentation editor, and Deployment and hosting. |
| Operations and hosting team (`shipped-operations-hosting`) | Keep services healthy and recoverable with Deployment and hosting, Operations warden, Reliability engineer, Fleet operator, and Security officer. |
| Research and concept team (`shipped-research-concept`) | Turn research findings into briefs and decisions with Surveyor, Improvement scout, Product manager, and Documentation editor. |
| Solo developer (`shipped-solo-developer`) | Plan and build a software product with one Developer with the `card.plan` right and a planning session allowance. |

Version 2 of the three teams with Deployment and hosting adds the Release
manager (AGT-5140), placed before Deployment and hosting, with the decision
right `team-member.decision.request` (alone) to request deploy approvals. Its
right to start deploy runs comes from its role grant, not from a team decision
right, because `stage.deploy` is not delegable. It reports to the Product manager
in the software product and website teams and to the Operations warden in
the operations and hosting team. Version 1 files remain for existing
placements and comparisons; the catalog lists both versions.

Version 3 of the software product team grants the Product manager `card.plan`
with right `alone`. Earlier template versions retain their published rights.

The implementation teams use one `developer` role. Its existing skill IDs are
`studio/angular`, `studio/dotnet`, and `studio/design` at `^1.0.0`.
Website work uses the web skills applicable to the card. Task-based skill
selection belongs to the role-skill follow-ups. The non-solo Developer has no scheduled team-member session allowance, since
coding cards have their own execution and budgets.

Place a shipped version in a project or workspace through the catalog, or load
it as an editable draft. Saving from that draft or from a placed team creates
an ordinary Owner template, with the source purpose and a version number in
the Owner's name sequence. Project placements pin every role to the destination.
Deployment and hosting declares `projectPlacementScope: "destination"` to
support that pin while keeping its `scope.projects` for installation and
workspace placements.

The Owner's project creation dialog offers the catalog's versions and defaults
to **None**. The project creation request and response keep their existing
shape. With a selection, the dialog uses the returned project ID as
`projectId` for a separate catalog `/place` request. It prompts for Owner
verification when needed and keeps the same `placementId` on retry. If
placement needs attention, the created project remains available and the Owner
can retry placement or continue to the project. Standalone Task Server
registration has no team catalog and uses its existing registration flow.

### Owner-saved versions

Save a version to `installation/team-templates/<id>/<version>.json`. A new
name starts at version 1. Saving again under the same name, case-insensitively,
adds the next integer version. The 24-character ID is the lowercase hexadecimal
prefix of the SHA-256 of the invariant-uppercase name. Published version files
are immutable. Each schema-1 file has `schemaVersion`, `id`, `version`,
`name`, `saveId` and `shape`. An optional `purpose` carries the description
from the source template. Earlier saved files load with no purpose.
The shape contains `members`, `relations` and
`rights`. Members use template-local `id` slots with `roleId`, `role`,
activation `settings` and `ownerPreferences`. Relations use slot IDs. Rights
use a slot or the literal `owner` as `holder`, plus `decisionKind` and `right`.
An Owner template can carry `design.rule.change` and `design.review.ui` for
a Design lead slot. Placement resolves the slot to the new member's handle
and validates the rights against the member's role and effective autonomy.
The copy keeps preference text, areas and dates. It excludes operational notes,
source citations, activation history and decisions. Implicit project bindings
are recreated at the destination. An explicitly project-filtered workspace
member requires the owner to resolve those filters before template save.

A workspace escalation in a template addresses a workspace member by role and
ordinal. Project placement resolves that role and ordinal in the destination
workspace team. Workspace placement resolves it among the template's slots and
uses a local relation. A missing target must be corrected in the editor before
publication. Roles that require a separate activation preview, such as Steering,
require that flow and cannot be created by catalog placement.

Placement creates new instances using the role's current revision and the
normal activation settings, allowances, hard limits and the destination’s
[effective naming strategy](#naming-strategy). The
destination must have no published team. One fresh Owner activation step-up
authorizes the batch. The Studio writes the first team file, its origin and
copied preferences in one data commit. The resulting team version uses the
existing commit SHA contract. The adjacent `team-template.json` holds
`template` (ID and version), `members` (template slot to instance ID) and
`placementId` (UUID for a placement or null for a template draft publication).
Project preferences enter the new member's notes file. Workspace preferences
live at `workspaces/<workspaceId>/members/<instanceId>/owner-preferences.md`
and are supplied to that member's grounds. They use the existing note format
with owner-preference entries only.

### Catalog API

All operations require a human Owner with `workspace.administer`. Browser
requests use the Studio's same-origin checks. A template reference is
`{ "id": "...", "version": 1 }`. Requests and responses use JSON unless noted.

| Method and route under `/api/workspaces/{workspaceId}/team-templates` | Request | HTTP 200 response |
|---|---|---|
| `POST /list` | No body | `templates` lists `template`, `name`, `roles`, `runs`, `figures`, `shipped` and nullable `purpose`. `shipped` is true for embedded versions and false for Owner versions. `figures` holds the stored [team figures](#team-evaluation-and-archive) of the current versions of the runs, one `figure`, nullable `value` and `basis` per fixed figure, each value weighted by the decisions it rests on and department status as the worst. `places` lists current workspace destinations. Each run or place has a nullable `projectId`, `name` and nullable active file `version`. Null project ID means the workspace and null version means no published team. |
| `POST /place` | `template`, nullable `projectId` and a client-generated UUID `placementId` | `version` and `issues` from publication. Retrying a completed placement with the same ID and template returns its original version. |
| `POST /compare` | `before` plus either `after` (a template reference) or `place` (a team scope in this workspace) | Array of `category` (Member, Relation, Right), `change` (Added, Removed, Changed), `subject` and nullable `before` and `after` descriptions. Relations match by type and endpoints, rights by holder and decision kind, and members by slot. |

A place outside the workspace, a missing team or an unknown template returns
HTTP 404. Bad JSON or an ambiguous comparison returns HTTP 400. Placement at an
occupied destination or a preference path already in use returns HTTP 409.
Policy check errors return HTTP 422 with
the publication issues. A missing step-up returns HTTP 403 with
`step-up-required`, one given for another request or draft `step-up-other-action`. Repository failures return HTTP 503 and can be retried
using the same placement ID.

### Template drafts in the editor

The following operations extend the project and workspace editor routes. Loading
a template creates an unsaved draft and previews its role instances without
activating them. The owner can edit the structure before checking or publishing.
Publishing uses the same fixed checks and version guard as ordinary editor
publication and requires a fresh step-up if it will activate members.

| Method and suffix under the editor route | Request | HTTP 200 response |
|---|---|---|
| `POST /templates/save` | `name` (1 to 100 characters), UUID `saveId`, and `definition`. For a loaded template draft also pass `source` (the template reference) and its `planToken`. | The saved template reference. Retrying the same save ID with the same name returns the same version. |
| `POST /templates/load` | Template reference | Draft `definition`, preview `members` in the editor member format, and a `planToken`. |
| `POST /templates/check` | `template`, `definition`, `baseVersion` from editor load, and `planToken` | `issues` including activation limits for the selected preview members. |
| `POST /templates/publish` | The same request as check | Successful publication `version` and `issues`. Reload the editor for committed team member state. |

A missing template returns HTTP 404. A version conflict returns HTTP 409 with
`team-version-changed`. A concurrent write can return HTTP 409 with
`team-data-changed`. A preview whose member identities or role revisions
changed returns HTTP 409 with `team-template-draft-changed`. Reload the template
to generate a new plan. Check returns errors in its HTTP 200 body. Saving or
publishing an invalid draft returns HTTP 422. Malformed JSON returns HTTP 400,
missing step-up returns HTTP 403 when required and data repository failures
return HTTP 503.

## Release manager and deploy knowledge

The Release manager must document every deploy, also failed and rolled back
ones, within 30 minutes after it ends. The role grants the routine operation
`deploy.record` for its project. See the [deploy record contract](../../operations/deploy-records.md).


Owner decisions of 16 December 2026 (E1, E4, E5) split deploying from
operating. Each project has one Release manager
(`backend/Policies/team-members/release-manager.team-member.json`, rights in
`release-manager.grants.v1.json`). It prepares the release, checks the
evidence, requests the approval the project's class requires, starts the
deploy run through Studio and writes the report. It is the only role that may
hold a deploy-start operation: the descriptor validator refuses `stage.deploy`
and `production.promote` for every other role. At autonomy A1 its grant
includes `stage.deploy`; at A0 it only observes. It proposes changes to its
project's environment folder as `team-member.proposal.draft` items applied
through Studio. It has no shell, no cluster-admin and no database access.
Placed in a project it serves that project; placed at the workspace it serves
the projects of its scope that have no project Release manager.

The Release manager may hold the decision-only project right
`deploy.promote-prod` at A1 or higher. Studio checks the published team
holder and uses the team decision coordinator for a qualified exact DEV
release and PROD plan. The Owner can override the resulting decision record
and can hold the environment independently. The right grants no shell or
deployment token. Other team roles cannot hold it. See the
[PROD promotion contract](../../operations/agt-prod/promotion-and-rollback.md).

The project right `deploy.release-beta` follows the same rules for every other
project: only the Release manager may hold it, at A1 or higher, and only through a
grant of the Owner. Its outcomes are `release` and `wait`. It counts while the
deploy settings of the project say `betaReleaseBy: release-manager`. See
[Release from Beta to Master](../../concepts/deployment-first-class.md#release-from-beta-to-master-agt-5572).

Deployment and hosting operates: application health, application backups, application certificates
and repair cards. Its descriptor and grants hold no deploy-start operation.

The Release manager's deploy knowledge lives in the application repository at
`.agents/deploy/RELEASE.md`, a Markdown file of at most 64 KB with these
level-two sections:

```markdown
# Release

## How to deploy

## What to watch for

## How to verify

## How to roll back
```

A missing section is reported as `missingSections`, not refused. For each
project in its scope that has the file, the Release manager's grounds carry a
source `deploy-knowledge:<projectId>` (kind `deploy-knowledge`, area
`deploy.knowledge`, `documentPath` `.agents/deploy/RELEASE.md`) and a
`deployKnowledge` entry with the file text (cut at 12,000 characters, with
`truncated`), its digest and missing sections. The source ref is in the run
receipt's read list like any other source. A project without the file adds
nothing and no error.

The Release manager's page shows the rendered file with an edit action, or
the hint "No deploy knowledge yet" with a create action, and below it the
project's deploy runs that name this member as responsible. Reads and writes
use `GET` and `PUT /api/projects/{project}/deploy/release-knowledge`; see the
[deployment contract](../../concepts/deployment-first-class.md#responsible-team-member-and-deploy-knowledge-agt-5140).

## Quota steward

The Quota steward (`quota-steward`, AGT-5247, QD-D7 option A) is a
workspace-place role in the Operations aspect at autonomy A1. Its triggers are
`quota.reset-headroom` and `quota.near-limit`, and it reports once a day
(template `quota-steward-v1`, sources `distribution-round:<id>` in area
`quota.distribution`). `quota-steward.grants.v1.json` lists
`routing.distribution.apply` (T1, only moves allowed by the current round,
same tier, no metered spend) and `routing.distribution.escalate` (T2, the
Owner decides). From A1 on the activation holds `routing.distribution.apply`.
The member applies it only through the team decision coordinator, never
through a standing grant. It never holds the escalation; it refers such moves
to the Owner as decision requests. In `team` mode it chooses and orders a
round's allowed moves with a one-sentence reason each; see
[Quota steward in team mode](model-selection-api.md#quota-steward-in-team-mode-agt-5247).

## Performance engineer

The Performance engineer (`performance-engineer`, AGT-5640) watches the speed
of the Studio pages. It is a role in the Quality aspect at autonomy A1 for a
workspace or project place, and reports every Tuesday and Friday with the
template `department-v1`. It has the operations of the Design lead without
those that begin with `design`. It never edits code and never changes a limit.

`deploy.completed` and `deploy.rolled-back` are its triggers and its alarms, so
a finished deploy starts a session. Both come from the
[deploy records](../../operations/deploy-records.md) of Studio itself (no
`project`); deploys of other apps leave its pages as they are. After a
successful deploy the session waits until the pages are measured, for at most
30 minutes. After a rollback it starts at once. Only the last finished deploy of
the past seven days counts.

The grounds hold the last ten measured deploys of
[page speed](../../operations/page-speed.md) in area `frontend.speed`:

| Source | Content |
|---|---|
| `page-speed:deploys` | The deploys, the limits and the meaning of the columns. |
| `page-speed:<page>` | One page over these deploys with its values and largest answers. |
| `page-speed-card:<item>` | One of the last five cards it drafted, with the value before the change, the value to reach and the lane of the card. |

The platform writes the status, the first line and the figures. The first line
is the short version: how many pages are within their limits and which one is
slowest. The status is `good` when every page is within its limits, else
`watch`. Without measurements the first line says so and no speed is named. The
same holds when the project of Studio is outside the place of the member.

The member drafts at most three cards a week. A card cites the source of a
measured page (`page-speed-evidence-required`), and its brief has the lines
"Measured before:" and "Value to reach:" (`page-speed-values-required`). An
answer that misses one is refused. After delivery the member compares the new
measurement with the value to reach.

## Team evaluation and archive

Owner decision E32 measures a team by fixed figures per team version and a
monthly assessment by an Organisation department (AGT-4965). The figures come
from the decision records whose `versions` list names the team with an entry of
kind `team` ([version sets](decision-record-versions.md)). A decision whose
runs used several versions of the team counts for each of them. Decisions
without a team entry, mostly written before AGT-4975, stay out of the figures;
the evaluation reports their number. Change records (`change`,
`team-change`) and decisions whose first step only the owner decided carry a
team version too but are not team decisions and are left out.

| ID | Figure | Value |
|---|---|---|
| `q1-effect-p50`, `q1-effect-p90` | Q1 time from the first step to the first decided or overridden step | Hours, p50 and p90 |
| `q2-overrides` | Q2 decisions with an `owner-override` step | Per 100 decisions |
| `q3-disagreement` | Q3 the first verdict of a second non-owner decider differs from the first | Per 100 decisions with a second opinion |
| `q4-escalated-upward` | Q4 a later step is decided by a non-owner who did not decide the first step | Per 100 decisions |
| `q4-escalated-to-owner` | Q4 the first step had no owner and a later step, not an override, is decided by the owner | Per 100 decisions |
| `q5-cost` | Q5 list price of the calls that made the decision, from the [decision cost](decision-records.md) ledger | USD per decision |
| `q6-follow-up-cost` | Q6 list price of the consequences: triggered cards, rounds and deployments | USD per decision |
| `q7-later-errors` | Q7 the override plus each card with `triggeredBy` the decision that is a bug card, was revoked after acceptance or caused a gate regression ([bug signals](project-bugs.md)); each counts once | Per 100 decisions |
| `q8-skipped-checks` | Q8 `brief-check-shadow-unavailable` steps and `brief_check_unavailable` events on the decision's and its triggered cards | Per 100 decisions |
| `q9-department-status` | Q9 worst status of the team's department reports in the period, without the Organisation department | 0 bad, 1 watch, 2 good |

A live app incident names no card, so it cannot be attributed to a decision
and does not enter Q7. A figure without a basis is null. The week of a
decision is the UTC week (Monday) of its first step.

The team archive is `.metadata/team-archive.sqlite` in the installation task
repository. Each computation replaces the team's weekly series points
(`figure`, `team`, `version`, `week`, `value`, `basis`) and its totals per
version. Monthly assessments are written once per team and month. Decision
records, team versions and the archive have no expiry (E37).

### Evaluation API

| Method and suffix under the editor route | Request | HTTP 200 response |
|---|---|---|
| `POST /evaluation` | No body | `teamId`, `workspaceId`, nullable `projectId`, `name`, nullable `templateName` and `templateVersion`, `definitions` (`id`, `code`, `label`, `unit`, `lowerIsBetter`), `versions`, `decisionsWithoutTeamVersion`, `sameTemplate`, `series`, `assessments`, `ledgerAvailable` and `computedAtUtc`. |

Each entry of `versions` has `version` (the team file commit), nullable kept
`number` and `keptAtUtc`, `current`, `decisions` and `figures` with `figure`,
`value`, `basis`, `previousValue` and `direction` (`better`, `worse`, `same` or
null) against the previous measured version. `sameTemplate` lists the teams of
the workspace placed from the same template, any version, with the figures of
their current version; stored figures younger than one hour are reused.
`series` holds the stored weekly points. The request computes the figures and
stores them before it answers. It requires a human Owner with
`workspace.administer`. An unknown scope returns HTTP 404 and a data or archive
read failure HTTP 503. Without a ledger client `ledgerAvailable` is false and
Q5 and Q6 are null.

### Organisation department

The Agent role `organisation` (department report `department-v1`, one per
workspace or project place) is added to a team like any other member. It works
on no card and calls no model, and the team member scheduler never launches
it. `OrganisationWorker` checks every hour. For each team whose published
definition lists an active or shadow Organisation member, it writes the
assessment of the last closed calendar month (UTC) once, when the member was
active before that month ended. The assessment has `status` (good, watch or
bad), a one-sentence `statusReason`, three to five `figures` with
`previousValue` and `direction` against the previous month (the number of
team decisions first), one `recommendation` such as "Save version 4 as
template.", the current team `version` and `versionNumber`. The same content
is published as the member's department report with occurrence key
`organisation:<team>:<month>`, so the Departments view and the figure history
show it.

## Platform

The Owner may place one Platform member in the workspace team. If the
workspace has no team file, the Owner creates it in the team editor when
placing the member. Platform publishes a weekly Owner report on k3s versions,
Flux, operating system updates, cluster certificates, capacity, etcd
snapshots and unowned workloads. Snapshot copies are limited to Google Drive
and OneDrive. Platform drafts cluster and host repair cards through the
existing Dossier proposal flow, using published infrastructure evidence and
Owner acceptance. Deployment and hosting owns application
health, backups, certificates and repairs.

The Platform occurrence completion accepts an optional `environmentPaths`
array on a proposal or approval request. The array lists every changed file
relative to the workspace environment repository. A proposal may target
`clusters/<env>/infrastructure/<file>`. Any target under
`clusters/<env>/apps/<application>/<file>` or `clusters/<env>/studio/<file>`
requires prior Owner approval, regardless of deployment class. This covers K2
and K3 without relying on a class asserted by a member. Other paths and
traversal are refused. The member has no deploy, shell, exec or cluster-admin
grant and its runner lease carries evidence only.

The Owner uses `POST /api/workspaces/{id}/team-members/items/{itemId}/decision`
with `outcome: "accepted"` on the approval request. A later proposal is
admitted only if its title, body, project and complete path set match that
member's accepted request. An accepted commit proposal records the Owner's
decision in Studio. Repository writes remain with the operator workflow.
`GET /api/workspaces/{id}/team-members/items` returns the path array for
these items so the member page can show it in the feed and proposal list.
Existing Dossier proposals retain their current format and promotion behavior.

On any `decision-request` the same route takes `chosenOption`, the exact text
of one of the item's `options`. It implies `outcome: "accepted"`, which may be
left out. Another kind, another outcome or a text that is no option returns
`400 invalid-team-member-item-decision` and stores nothing. The stored
`decisionOutcome` returns `chosenOption`, and so does the decision history in
the member's next grounds. A decision without it works as before. On an approval
request of the Platform member only the option that approves the change counts as
approval; an accepted request with another chosen option admits no proposal.

A decision request may carry `optionNotes`: one consequence of at most 300
characters per option, in the order of `options`. An occurrence whose notes are
blank, too long, of another count or on another kind is refused with
`decision-option-notes-invalid`. Items without notes stay valid.

A proposal with a draft card also accepts the optional object `improvement`; its
fields and refusals are in [improvements](../../operations/improvements.md#the-improvement-scout).
The item then returns it as `improvement`. The improvement scout also sends
`lesson` on a proposal and `modelCard` on a draft card (AGT-5598); the item
returns `lesson`.
