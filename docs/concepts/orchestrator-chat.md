# Persistent Orchestrator Chat

This document describes the product and architecture contract for the always-available chat window with the orchestrator. The Task Server context foundation was accepted on 10 August 2026.

The feature is not "another task chat". It is the user's standing relationship with the system that controls the board: what happened, why decisions were made, what the application knows about each project, and what should happen next.

For the redesign handoff, roadmap slices, and UI contract, see [Orchestrator Chat Redesign Handoff](./orchestrator-chat-redesign-handoff.md).

## Research Notes

Current coding-agent systems keep continuity through a few repeating patterns:

- **Saved local conversations.** Claude Code saves conversations locally and supports `claude --continue`, `claude --resume`, and in-session `/resume` so a task can span multiple sittings. See [Claude Code common workflows](https://code.claude.com/docs/en/common-workflows#resume-previous-conversations).
- **Explicit resume, continue, and fork APIs.** Claude's Agent SDK exposes continue, resume, and fork semantics as first-class session options. See [Claude Code Agent SDK sessions](https://code.claude.com/docs/en/agent-sdk/sessions).
- **Background-agent dashboards.** Cursor Background Agents expose a sidebar where users can view agents, send follow-ups, inspect status, and take over. Cursor also documents that background agents require data retention for a few days. See [Cursor Background Agents](https://docs.cursor.com/en/background-agents).
- **Chat history and past-chat references.** Cursor stores regular agent chat history locally in SQLite and lets users open previous chats or reference past chats as context. Background-agent chats live separately in a remote store. See [Cursor chat history](https://docs.cursor.com/agent/chat/history).
- **Programmatic session resumption.** Codex has an interactive resume path and a headless `codex exec resume` path. Open issues around headless forking show the same design pressure: orchestration surfaces need resume and fork without driving a TUI. See [openai/codex issue 11750](https://github.com/openai/codex/issues/11750).

The pattern is clear: the user's feeling that a session is "still open" does not require a process to stay alive forever. It requires a stable session identity, durable transcript, resumable execution, visible status, and a compact memory object that can be reloaded after days.

## Product Shape

The app exposes **Orchestrator Chat** as an always-available project-level
surface. Chat remains a resizable push-layout side sheet that can be pinned or
hidden; it is not a new full-screen route and does not replace the Board,
Project Hub, status-bar toggle, or other existing entries. Its
width survives navigation and reload, and opening another view closes it.
Ordinary navigation does not open it, with one exception: the card page (see
[The chat beside a card](#the-chat-beside-a-card-agt-5860)).

The per-user **Open project Chat on project entry** preference defaults to
Open, but applies only to an explicit Board or Project Overview entry when the
shell has no active editor tab. It is not evaluated for tab switches, task
routes, Dossiers, Wiki pages, or other ordinary navigation.
Its saved opt-out disables that one standard-entry exception while every
explicit Chat control remains available. Passive restore never moves keyboard
focus into the composer.

The chat has two scopes:

- **Global orchestrator.** Answers cross-project questions: what is happening across the board, which projects need attention, whether the queue is healthy, and what should be reviewed first.
- **Project orchestrator.** Answers project-local questions: what this application does, what jobs ran recently, what decisions were made, what the roadmap says, which tasks are blocked, and what follow-up should be created.
- **Task context.** Answers read-only questions about one task in a separate task transcript. It does not replace or alter the task detail Activity tab.

The user should be able to tell which scope is active. A target selector is better than pretending one model sees everything at once.

## Architecture Answer

The user-facing chat should use the same canonical orchestrator session that owns the scope:

- A board-level chat talks to the **global orchestrator**.
- A project-level chat talks to that project's **canonical project orchestrator**.
- Task agents remain separate. They execute jobs and report evidence; they do not become the user's standing orchestrator chat.

This means the app does not need two competing project orchestrators. It needs two levels:

1. One global orchestrator for cross-project awareness.
2. One project orchestrator per watched project for project-local memory, decisions, and chat.

That model matches the existing ADR-0007 and ADR-0009 direction. The chat is not a second brain next to the orchestrator. It is the visible conversation surface for the orchestrator that already owns the project or board scope.

## Managed Context and Session Contracts

Managed conversation context and CLI session mechanics are separate contracts.
The selected context store is the authority for project and task context
identity, transcripts, receipts, lifecycle visibility, and short summaries.
The monolith profile selects its in-process, registry-backed store when no
standalone Task Server URL is configured. A valid absolute HTTP or HTTPS
`TaskServer:BaseUrl` selects the remote Task Server store. Machine-local session
records may support execution continuity, but they are not Chat History and
cannot become a competing transcript store.

Every project is materialized as a permanently visible managed context. Opening
Orchestrator Chat for a task materializes a new managed task context. It remains
visible until the task reaches `7-archive`; archive sets `hiddenAt` and excludes
it from the current list without deleting the context or any turns. If the task
leaves archive, the retained context becomes visible again.

The backend exposes a context-keyed session registry for the canonical
orchestrator scopes. The accepted context keys are:

- `global` for the board-level orchestrator.
- `project:<PROJ-ID>` for one watched project's canonical orchestrator.
- `workbench:<PROJ-ID>/<DOSSIER-KEY>` for a Dossier-scoped orchestrator
  context, keyed by the Dossier's catalogue key (e.g. `AGT-W43`; AGT-2725).
  Unlike every other kind, its implicit context is the Dossier's own
  `workbench.json` descriptor and entrypoint excerpt only - no board or task
  digest carries in, and no project transcript is read or written for it. See
  [the AGT-2514 decision dossier's recorded operator
  override](../operations/kontext-orchestrator-chats/index.html#task-chat)
  for why this deviates from "Wiki, Workbench, board, file, and diff remain
  context inputs, not new transcript owners."
- `task:<PROJ-ID>/<KEY>` for a task-scoped orchestrator context.

The execution-session registry is lazy: reading a valid context key creates the
machine-local runtime record when it does not already exist. Records are stored below
`<TaskRepository>/.metadata/orchestrator-sessions/<encoded>/`, where
`session.json` holds the current session metadata and `history.jsonl` is the
append-only sidecar for future session events. The encoded path segment is the
URL-safe form produced by `OrchestratorContextKey`.

The HTTP surface combines the selected context projection with asynchronous
runtime dispatch:

- `GET /api/orchestrator/sessions` lists current project and
  task contexts with their short summaries, merged with ephemeral runtime
  status and queue position. Archived task contexts are omitted.
- `GET /api/orchestrator/sessions/{contextKey}` returns or creates one valid
  context-key record. Invalid context keys return `400`.
- `POST /api/orchestrator/sessions/{contextKey}/turns` appends a user prompt
  to the canonical session context and dispatches it through the existing
  orchestrator CLI runner. If `session.json` has a `sessionId`, the runner uses
  the resume path; otherwise it starts a fresh one-shot and stores the captured
  session id.
- `POST /api/orchestrator/sessions/{contextKey}/park` parks queued turns for
  that context and cancels the active turn if one is running.

Turn dispatch is capped by `Orchestrator:SessionTurns:ActiveLimit`, default
`4`. Requests above the cap return `status: "queued"` with a one-based
`queuePosition`; requests admitted immediately return `status: "active"`.
All state changes append compact entries to `history.jsonl`.

The legacy singleton global orchestrator session is migrated into the `global`
context key on first registry access so existing installs keep their board-level
session identity.

## Per-Context Chat Transcript

The side sheet's chat follows the operator's navigation (MC-2, Concept §4): the
board is a `project:<PROJ>` context, an open task page is a `task:<PROJ>/<KEY>`
context, and a pin freezes whichever is current. Each context has its own
transcript so a pinned task and the board no longer share one history.

- `GET /api/runner/{contextKey}/orchestrator-chat` returns the transcript for a
  navigation context. `{contextKey}` is the same canonical key as the session
  registry — `project:<PROJ>` (one path segment) or `task:<PROJ>/<KEY>` (two).
  The response is `{ contextKey, project, turns, executionContext }`.
- `POST /api/runner/{contextKey}/orchestrator-chat` sends a user message and
  persists both turns to that context's transcript, returning
  `{ contextKey, project, reply, executionContext }`.

The execution context uses the same context key as the transcript. A task or
Dossier turn that falls back to the workstation retains its own checkout
metadata; reading that context does not pick up another turn's metadata from
the same project.

Storage is context-keyed in the selected topology. A remote Task Server uses
its SQLite store. The monolith profile uses its existing context-keyed JSONL
files directly and derives the project list from registry-backed watch paths,
without a self-HTTP roundtrip. Both modes retain append-only turns, compact
source receipts, token usage, lifecycle visibility, and a short latest-intent
summary. Resolved source bodies are never copied into receipts. The
literal-prefixed Studio routes are strictly more specific than the
`{projectName}` compatibility route, so routing still prefers them without
ambiguity.

Transcript reads return these reserved turn fields when present in storage.
This applies to the monolith GET above, the Task Server's
`GET /api/v1/orchestrator-contexts/.../turns`, and the project and context
chat GET routes under `/api/v1/studio/runner`. Member replies populate the
identity fields, `recipientReason`, and `runId`. User and Studio chat turns
continue to omit these optional fields.

- `memberInstanceId`, `memberHandle`, `memberName`, and `memberRole` identify
  the answering team member. A reply without member fields is a Studio chat reply.
- `memberPortraitUrl` is the address of the member's
  [picture](../system/contracts/team-definition.md#look-and-voice), present only
  when the team file sets one. The monolith adds it to each response and never
  stores it, so an older answer shows the picture the member has now. A reader
  without `workspace.read` (a Contributor) sees the monogram instead.
- `recipientReason` records why the member was selected.
- `runId` identifies the turn's run. The version store keeps the version set
  under that id.
- `handover` is an optional object with `fromInstanceId`, `toInstanceId`,
  `reason`, and `summary`, plus the optional `fromHandle`, `fromName`,
  `toHandle`, `toName` and `retiredHandle`. On a member reply it is the
  handover the member offers; on a user turn it is the handover the person
  confirmed with that message (AGT-5102, see below).

### Team member recipient preview (AGT-5098)

`POST /api/runner/{contextKey}/orchestrator-chat/recipient` accepts
`{ "text": "draft text" }` on the same project, task and workbench route
shapes as `POST .../turns`. It uses the same project chat write permission,
project scope and execution-admission checks. Empty or omitted text previews
ordinary routing. The request creates no turn, run, mention occurrence, or grant.

The response contains `recipient` (a member or null for Studio chat), `reason`,
`candidates` (the covering members, in every response) and `unavailable`
(the project's other members with a handle, each as `{ member, reason }` with
reason `paused`, `retired`, `inactive`, `out-of-scope` or `not-covering`).
Member summaries contain `instanceId`, `handle`, `name`, and `role`, and
`portraitUrl` when the team file sets a picture. An explicit current handle
selects a member with reason `handle`; a former handle gives `alias` and
`aliasOf` with the current handle. The first recognized handle in the draft
wins. An explicit paused, inactive or out-of-project member returns
`paused`, `inactive` or `out-of-scope` with a null recipient and suggestions.
Sending to that handle fails before transcript writes (HTTP 400 for synchronous
sends, or a `turn.failed` event after streamed acceptance).

A retired handle yields `retired` with the retired member summary. If a
project-eligible Active member holds the same role at the same place, the
response also contains `successor`, selects that member, and gives reason
`retired-successor`. The answer begins with the retirement notice. Without a
successor, Studio chat answers with that notice. With no recognized handle,
an eligible previous answerer gives `conversation`. A single covering
member gives `coverage`; several give `multiple` with suggestions, and none
gives `studio`. Card coverage matches area tags. Dossier coverage matches
area tags or ownership by instance ID of a linked goal. Project coverage
uses the member's project scope. Send resolves the recipient again against
the current team and conversation.

A send body (`POST .../turns`, the synchronous send and the follow-up queue)
may carry `recipient: { "instanceId": "<member>" }` or
`recipient: { "instanceId": null }` for the Studio chat (AGT-5099). The
composer sets it when the person picks a recipient in the chip or completes
an `@` mention; it applies to that message only and wins over handles in the
text and the member continuing the conversation. The reason is `chosen`. A
chosen member that is not Active in the project is refused like a named one,
with reason `paused`, `retired`, `inactive` or `out-of-scope`. Without the
field the order above applies. A queued follow-up keeps the field, and
messages to different chosen members go out as separate turns (see
[the queue](#follow-up-queue-and-send-now-ch-6)).

The side sheet (TM-5) shows the preview as the recipient chip above the
composer, debounced while the person types: `To @handle · <reason>`, a rename
as `To @new · was @old`, and a retired handle in the warning tone. The `@`
list offers the covering members and shows the unavailable ones disabled
with their reason. Member replies show the member's monogram, name and role
in the message header; the monogram colour is one of eight categorical
colours from a hash of the instance id.

Before a member turn invokes the model, Studio stores its version set as
`{kind, id, version}` entries under
`team-member:<workspace>:chat:<contextKey>:<turnId>`. The streamed turn uses
the accepted turn ID. The synchronous route uses the user turn's transcript ID.
The member prompt includes first-person role instructions, charter and a bounded
UTF-8 extract of notes, decisions and owned goals (4,000, 2,000 and 2,000 bytes).
The context receipt's `sources` records each item's ID in `sourceId`, its kind
(`note`, `decision` or `goal`), and `included` or `omitted-budget` status. The
existing Task Server receipt carries the same entries. A member can suggest
what to do through typed proposals. Member proposal admission is delivered
by AGT-5100. The regular Studio chat continues to use its existing action flow.

When a remote Task Server is configured, Studio reads existing
`<watchPath>/.orchestrator/orchestrator-chat.jsonl` project history as an
idempotent migration source and imports it into the Task Server. The source
file is retained. In local mode, that context-keyed file remains the active
store.

Side-sheet execution is stateless and limited to the chat model allow-list
(CH-10; see the runner domain for the list and its default). The context key selects both
the authoritative thread and the ORCH-1 read digest for the turn, so a task thread
gets its focused task facts and a project thread cannot receive facts from
another project.

Every send carries an immutable typed envelope with conversation scope, active
surface, explicit stable references, the context budget, and capture time. The
backend validates the envelope against the route before persisting the user
turn. Scope mismatch, cross-project references, path traversal, and out-of-root
symlink resolution stop before model invocation.

Prompt assembly is deterministic: scoped preamble, context ledger, automatic
evidence, explicit attachments, bounded conversation continuity, then the new
user message last. Automatic evidence has a 4,000-token soft cap and 6,000-token
hard cap; explicit references can expand the total to 8,000 tokens. The latest
four to eight semantic turns provide continuity on every stateless call.

Each reply persists a receipt linked to its user turn id. The receipt records
stable source id, kind, revision or hash, freshness, included characters and
estimated tokens, status, omission reason, and applied budget. It stores no
resolved source body.

The project composer shows the active tab as automatic context and keeps
explicit additions as removable reference chips. **Add context** opens a
project-bound picker with the current tab first, followed by Tasks, Wiki and
Dossiers, Files, and Commits. Search results never carry repository content
in the browser. They add only stable task keys, page refs, repository-relative
paths, or project-qualified commit SHAs to the next envelope. Send snapshots
those refs once, so later navigation cannot change the in-flight turn.

The latest reply renders a compact **Used context** disclosure. Its inspector
reads the persisted context-store receipt and names included, excerpted,
unresolved, unavailable, blocked, and budget-excluded sources with revision,
freshness, character, token, and reason metadata. The header opens **Chat
history**, which consumes the current-context list and its short
summaries. A watched project contributes exactly one permanent project row;
archived task rows remain retained by the selected store but are omitted here.

The side sheet consumes these routes directly: it derives the context key from
navigation (`contextKey` on `OrchestratorSideSheetComponent`, frozen while
pinned) and reads/sends through `getOrchestratorChatByContext` /
`sendOrchestratorChatByContext`. The reload effect tracks the context key, so
moving between the board and a task in the same project swaps the visible
transcript even though the project is unchanged. When no context key is
derivable it falls back to the per-project route, keeping the board identical.

Navigation changes the next-message context, not an in-flight turn. Send
snapshots the context key and typed envelope before attachment work begins. A
reply that completes after the user navigates remains attached to that original
managed context and cannot overwrite the newly visible transcript. The new
context's composer remains available while the earlier context continues in
the background.

The side sheet owns one non-windowed vertical scroll container for its live
transcript. Orchestrator rows mix short turns, multi-line Markdown, badges, and
status rows, so replacing off-screen rows with one fixed-height estimate makes
the scroll height oscillate whenever a turn is appended. Stable event ids keep
existing DOM rows mounted, while the shared conversation stick-to-bottom
directive follows the host scroll container only when the operator is already
at the latest turn. Long, searchable history remains the responsibility of the
separate virtualised project-chat history surface.

Polling also preserves semantic signal identity. The chat-turn signal compares
the complete persisted turn contract before publishing a fresh response graph,
and the Markdown task-reference catalogue compares its ordered label/key pairs.
An unchanged chat or board heartbeat therefore does not invalidate every
Markdown body. This is load-bearing for task microcards: they are host-hydrated
inside rendered Markdown, so an unnecessary `safeHtml` refresh would discard
and recreate only those enriched nodes while ordinary text appeared stable.

### The chat beside a card (AGT-5860)

On a card page the side sheet is the chat of that card. From 1000 px it is open
beside the tabs, 336 px wide and resizable with a width of its own. Closing it
is a choice of the person: it stays closed on other tabs, other cards and after
a reload of this browser, until the person opens it again. Below 1000 px the
card opens without it, a window that gets narrower than that closes it, and up
to 600 px the "Chat" button opens it over the
full screen.

**Who answers.** The recipient comes from the open tab, by role and never by
name. If the team has no member with that role, Studio chooses as in every
other conversation. A recipient the person chooses stays for that card in this
browser. A handle in the text still wins for its own message.

| Tab | Role |
|---|---|
| Overview, Team | `review-lead` |
| Brief, Concept, Activity, Related | `chief-of-staff` |
| Code, Tests, Pictures | `quality-lead` |
| Delivery | `release-manager` |
| Cost | `cost-controller` |

The recipient preview names the role in `roleId`. A member whose own scope does
not cover the card can still be asked here.

**What it is about.** `contextEnvelope.focus` is optional and names the part of
the card the person looks at. A client without it keeps working, and its prompt
does not change.

| `kind` | Fields | Server check | Refusal codes |
|---|---|---|---|
| `tab` | `tab` | The card has this tab. | `context-focus-tab-unknown` |
| `file` | `path`, optional `commit` and `tab` | The card changed the file. | `context-focus-file-not-in-card` |
| `line` | `path`, `line`, `commit`, optional `tab` | As for a file, and the file has this line at this commit. | `context-focus-line-not-found` and the codes of a file |
| `picture` | `pictureId`, optional `tab` | The picture belongs to the card. | `context-focus-picture-not-in-card` |

Another kind is refused with `context-focus-kind-unknown`, and a focus outside
a card conversation with `context-focus-scope`. A refused focus is never
dropped: the message is not sent, and the sheet shows the reason. The prompt
gets the focus as its first explicit context block. For a line that block has
the line itself and the 20 lines before and after it. Two queued messages share
a turn only when they have the same focus.

**How an empty conversation begins (AGT-5870).** It starts with the first team
statement that has an objection, followed by the statement of the review lead.
Both come from `GET /api/tasks/{id}/team`; no model call makes them and they are
not stored in the thread. "Ask" beside a statement on the Team tab selects that
member as the recipient. The statements are described in the
[review domain](../system/domains/review.md).

**Suggested questions.** Up to three stand above the recipient. Their texts are
fixed in `features/task-detail/state/card-questions.model.ts`; no model writes
them. A question appears only when the card has the data for its answer, and it
goes away once somebody asked it in this conversation.

**The Agent.** The recipient list also has "Agent, Builds this card". A message
to a team member is a question and never starts, stops or changes the card. A
message to the Agent uses `POST .../tasks/{id}/continue` with its usual rights:
while the Agent works, the message goes to its run as a `steer`. Otherwise
nothing starts. The sheet offers "Start a new round with it", and the round
begins after a confirmation. Pictures cannot go to the Agent, and the sheet
says so.

## Streamed Chat Turns (CH-1)

Slice CH-1 of the [Studio chat parity Dossier](../studio-chat-claude-code-parity/index.html)
runs a chat turn asynchronously, publishes its steps while the model works,
and lets the operator stop it. It implements decision CH-D1 option A, released
by the owner on 13 December 2026: the turn still runs as one
`codex exec --experimental-json` call with the same sandbox, quota admission
and remote path; the backend reads its JSON lines as they arrive. The
synchronous `POST .../orchestrator-chat` route above is unchanged for current
clients.

Routes, for `{contextKey}` of the form `project:<PROJ>`, `task:<PROJ>/<KEY>`
and `workbench:<PROJ>/<KEY>`:

- `POST /api/runner/{contextKey}/orchestrator-chat/turns` takes the same body
  as the synchronous POST, with the same public-demo admission
  (`WithPublicDemoExecutionDenied`) and envelope validation. It answers `202`
  with `{ contextKey, turnId, status: "running" }` before the model finishes.
  An envelope that disagrees with the route answers `400` with `code` and
  `error`, and no turn is created.
- `GET /api/runner/{contextKey}/orchestrator-chat/turns/{turnId}/events?after={seq}`
  answers `{ contextKey, turnId, status, lastSeq, droppedEvents, events }`
  with the turn's events whose `seq` is greater than `after` (default `0`).
- `POST /api/runner/{contextKey}/orchestrator-chat/turns/{turnId}/stop` stops a
  running turn and waits up to 5 s for it to end, then answers
  `{ contextKey, turnId, status }`. Stopping an ended turn changes nothing and
  returns its status, so the call is idempotent.

An unknown turn id answers `404` on both turn routes.

Every event carries `type`, `contextKey`, `turnId`, a `seq` that starts at 1
and grows by one per event of the turn, `at`, and a short human `label`.
Step events also carry `stepId` (the CLI item id), `kind` and `status`
(`running`, `completed` or `failed`); text events carry `text`; terminal
events carry `status` and, when a reply was stored, `replyTurnId`.

| Codex frame | Chat event |
|---|---|
| `item.started` of a command, tool call, web search, file change or plan | `step.started` |
| `item.completed` of the same items, and of a reasoning summary | `step.completed` (a reasoning summary has its `text`) |
| `item.completed` of an `agent_message` | `text.completed` |
| process ended with an answer | `turn.finished` |
| stop requested before the answer | `turn.stopped` |
| CLI error, timeout or refused admission | `turn.failed` |
| Studio committed an artifact version the turn wrote (AGT-5165) | `artifact.version` (label `wrote <name>/v<N>`, `kind` `artifact`, `stepId` `artifact:<name>/v<N>`) |

A turn that runs in a CLI session (AGT-5167) adds two event types. The
`label` and `kind` are informational; neither counts as first output.

- `turn.session`: the turn runs in an open CLI session. `status` is `steer`
  when Enter can hand a message into the running turn, otherwise `queue`.
- `follow-up.updated`: a follow-up handed to the running turn changed its
  delivery state. `stepId` is the follow-up id, `status` its new state
  (`in-turn`, `delivered`, `not-delivered` or `queued`) and `text` the
  session's reason, when it gave one.

Kinds are `command`, `read`, `search`, `file_change`, `web_search`,
`tool_call`, `reasoning`, `plan`, `error` and `other`. Codex reports file
reads and searches as shell commands; the program of the unwrapped command
selects `read` (`cat`, `sed`, `head`, ...) or `search` (`rg`, `grep`, `find`,
`ls`, ...). The mapping is `CodexOutputRenderer.ReadItem`, the same mapping
that renders Codex activity markers for card runs. Codex exec emits whole
agent messages only, so the CLI produces `text.completed` and no
`text.delta`; `text.delta` is reserved for a runtime that streams partial
text. A `step.completed` can arrive without a `step.started` when the CLI
reports an item only once.

Events go to the project's group on the existing TaskHub connection as
`orchestratorChatTurnEvent`, in `seq` order. The hub is a delivery path;
the turn's event log is authoritative, so a client that reconnects reads the
events route with the last `seq` it saw. The log keeps 500 step and text
events per turn and counts later ones in `droppedEvents`; the terminal event
is always kept. The service keeps the 200 most recent finished turns next to
all running ones.

Step history lives in that in-memory log. Transcripts written before CH-1
load unchanged. A finished turn stores its reply exactly as the synchronous
route does. A stopped turn cancels the turn's token, which kills the Codex
process tree, and stores the agent message text seen so far as the reply
through the same transcript persistence; a turn stopped before any answer
text stores an empty reply with the error message "Stopped before the model
answered." Turns are not kept across a backend restart: an earlier turn id
answers `404`, so no turn from before a restart is ever reported as running.
Host shutdown stops every running turn so no Codex process outlives the
backend.

Remote Runner turns publish steps and answer text while the CLI runs. Claude
stream-json partial messages and agy print-mode text updates produce
`text.delta`. Complete Claude assistant messages and Codex exec agent messages
produce `text.completed`. The same turn event log and hub carry runner events
with their stdout arrival timestamps. The completion still supplies the stored
answer, usage and first-output timestamps. A lost progress connection or an
older runner or server can leave the live view incomplete until the stored
reply arrives. Stopping a remote turn before a Runner claims it removes the
queued work. After the claim, the next claim renew answers `stop: true`
(AGT-5167): a session turn interrupts its CLI within one renew interval
(250 ms), and a one-shot turn ends its process within five seconds. The
stored reply is the partial answer the stop wrote; the Runner's completion
is acknowledged and discarded. Local one-shot turns routed to a CLI other
than Codex still emit only their terminal event; local session turns stream
text and steps for Claude Code, Codex and agy.

### Side sheet rendering (CH-3)

Slice CH-3 renders streamed turns in the Studio side sheet with
`coding-agent-chat` 0.5.1. It keeps decision CH-D1 option A and implements
CH-D7 option A (owner release of 13 December 2026): the library owns the
generic parts (step rows, the pending answer, Stop, turn metadata), the
Studio owns the turn transport and the Stopped marker.

- The composer sends through `POST .../orchestrator-chat/turns`
  (`TaskService.sendOrchestratorChatByContext`). The synchronous POST stays
  for other callers. While the turn runs, the composer and the context
  picker stay locked; the composer's Send becomes Stop (button or Esc).
- `OrchestratorChatTurnStreamStore` tracks the turns this browser started.
  It applies `orchestratorChatTurnEvent` hub events in `seq` order and reads
  the events route after the last applied `seq` right after the `202`, on a
  gap in `seq`, after every hub connect or reconnect, and on the side
  sheet's 30 s tick while a turn runs. Events at or below the last applied
  `seq` are ignored, so a replay never duplicates a row. When no turn runs,
  the same tick reads the history as before.
- `step.*` events become `toolBurst` rows (one row per CLI item, status
  `running`, `done` or `failed`); `text.completed` and `text.delta` events
  become the pending answer. When the turn ends the side sheet reads the
  history again: the stored reply replaces the streamed text, the turn's
  step rows stay right before it and fold into one summary row, and a
  stopped turn gets a "Stopped" marker after its partial answer.
- Stop calls `POST .../turns/{turnId}/stop`; the terminal event ends the
  turn. A `404` from the events or stop route (for example after a backend
  restart) ends the turn as failed in the browser.
- The browser retains steps and the Stopped marker for the session. After a
  reload the stored reply shows without its steps. A turn stopped before the
  model answered still shows "Stopped before the model answered." Stored
  stopped replies carry `metadata.status` (see [TM-11](#codex-session-runtime-tm-11)).

### Follow-up queue and Send now (CH-6)

Slice CH-6 implements decision CH-D6 option A (owner release of
13 December 2026): a message sent while a turn of the same context runs is
queued as a follow-up, and Send now stops the running turn and continues
with the new message on the one-shot runtime. Session turns accept steering (TM-12).

The queue lives server-side per context in
`<watchPath>/.orchestrator/chat-follow-ups/<encoded context key>.json`
(`OrchestratorChatFollowUpStore`, written with one atomic rename per
change), so queued messages survive a page reload and a backend restart.
A context keeps at most 20 queued messages. Each item is
`{ id, queuedAt, request }`, where `request` is the send body the composer
posted (`text`, `attachments`, `navigationContext`, `model`,
`thinkingLevel`, `selectionSource`, `contextEnvelope`). Since AGT-5167 an
item can also carry `delivery` (`queued`, `in-turn` or `not-delivered`),
`deliveryReason` and `sender` (`clientId`, `authenticatedUserId`,
`isOwner`). Items written before AGT-5167 have none of these fields and
count as `queued`.

Routes, for the same `{contextKey}` forms as the turn routes:

- `GET /api/runner/{contextKey}/orchestrator-chat/follow-ups` answers
  `{ contextKey, items, runningTurnId, steer }`, items oldest first.
  `runningTurnId` names the context's running turn or is `null`, so a
  browser that did not start that turn (a reload, or a next turn the queue
  started on its own) can follow it through the turn's events route.
  `steer` is `true` while that turn runs in a CLI session that takes
  steered messages.
- `POST /api/runner/{contextKey}/orchestrator-chat/follow-ups` takes the
  turn send body and validates it like `POST .../turns` (public-demo
  admission, envelope scope). It answers `200` with
  `{ contextKey, item, startedTurnId }`. When no turn of the context runs,
  the queue goes out at once and `startedTurnId` names the new turn, so a
  message is never left waiting for a turn that already ended. When earlier
  messages wait for another turn, `startedTurnId` names theirs. Empty text
  answers `400`; a full queue answers `409`.
- `PUT /api/runner/{contextKey}/orchestrator-chat/follow-ups/{id}` takes
  `{ text }` and answers the edited item.
- `DELETE /api/runner/{contextKey}/orchestrator-chat/follow-ups/{id}`
  removes a message before it is sent and answers `204`.
- `POST /api/runner/{contextKey}/orchestrator-chat/follow-ups/steer`
  (AGT-5167) takes the turn send body, validates it like the queue route
  and answers `200` with `{ contextKey, item, startedTurnId }`. While the
  context's turn runs in a session that steers, the message is handed into
  that turn and `item.delivery` is `in-turn` (or `delivered` when the CLI
  already read it). Otherwise, or when the turn ends before the session
  takes the message, it is queued exactly like `POST .../follow-ups`.
- `POST /api/runner/{contextKey}/orchestrator-chat/follow-ups/{id}/send-now`
  answers `202` with `{ contextKey, turnId, status, stoppedTurnId, sessionSend }`.
  `sessionSend` is true when a steering session took the chosen message
  alone into the running turn; then `turnId` is the running turn and
  `stoppedTurnId` is null. When the turn no longer takes input, Send now
  continues on the stop path below and `sessionSend` is false. Only the
  sender that started a steering turn may steer it: Send now from another
  sender answers `400` with code `sender-mismatch` (AGT-5106), and the
  steer route queues another sender's message instead.

Edit, remove and Send now answer `404` when the message was already sent
or removed. A message handed to the running turn (`in-turn`) cannot be
edited or removed: the CLI already has it.

Steering (TM-12, AGT-5167). When the running turn's session steers, Send
now hands the chosen message into the running turn instead of stopping it,
and answers with the running turn's id and `stoppedTurnId: null`. The
session reports each handed message: when the CLI read it, the message
leaves the list and is stored as a user turn in the transcript before the
answer that covers it; when the session dropped it (a stop, a crash, an
idle close), it stays listed as `not-delivered` with the reason. A message
the turn never confirmed is marked `not-delivered` when the turn ends.
Send now on a `not-delivered` message sends it again like a queued one.
The next turn after a turn end takes only `queued` messages.

Queued messages keep their sender. The next turn runs as that sender when
every message in it comes from the same sender; a mixed batch runs
one-shot. Send now runs as the person who clicked it when every message in
the batch is theirs.

When a turn ends with `turn.finished` or `turn.stopped`,
`OrchestratorChatTurnService` takes the queued messages at the head of the
context's queue that may share a turn and starts one next turn: the texts
joined by blank lines, all attachments, and the latest message's model,
thinking level, navigation context and context envelope. Messages share a turn
when they carry the same `recipient` choice, or none. A question from the
morning round always goes out alone, because its answer has its own mark
(AGT-5546). The messages behind them stay queued and go out when that turn
ends. A `turn.failed` leaves the queue as it is; the user removes the
messages or sends one now. Host shutdown stops running turns without
starting follow-ups; the stored queue waits for the next turn end, a new
queued message or Send now.

Replies stored by the earlier Codex app-server steering path (AGT-5106)
may carry an optional `steeringMessages` array of `{ id, at, text }`; the
side sheet still shows those messages before their reply, and the
transcript context reads them. Current turns store a delivered message as
its own user turn instead, and no longer emit `steering.message`.

Without a steering session, Send now stops the running turn through the CH-1 stop path (5 s wait),
which stores the partial answer as that turn's reply. It then starts one
turn whose text holds the stopped turn's answer text, its finished steps
(`step.completed` labels, failed ones marked), the other messages still
queued that may share its turn and the chosen message, in that order. The
stopped turn starts no follow-up turn of its own; messages that may not share
the turn stay queued and go out after it. The transcript therefore shows the stopped turn with its partial
answer followed by the Send now turn. Without a running turn, Send now
sends the queue with the chosen message last.

The side sheet wires this through `coding-agent-chat` 0.7.0 (0.6.0 added
the follow-up API; 0.7.0 keeps it unchanged and adds delivery states and
Send again). `<cac-chat>` sets `allowInputWhilePending`, so while a turn
runs Enter or Queue emits `followUpQueued` instead of a send. Since
AGT-5167 the sheet binds `[followUpCapabilities]`: `steer` is true while
the running turn reported `turn.session` with `steer` (or the list said
`steer: true`). Then Enter emits `followUpSteer`, which posts to
`.../follow-ups/steer`, and Tab or Queue still emits `followUpQueued`. The
list shows each item's server delivery state; a `follow-up.updated` event
reads the list again. Send again on a server-side `not-delivered` message
removes it and queues its stored body once more. The sheet
posts that message with the same body a send carries (model, thinking
level, navigation context, context envelope and the sources picked in the
context picker, which stays usable during the turn). `followUpEdited`,
`followUpRemoved` and `followUpSendNow` call the edit, remove and Send now
routes. The queue shows in the composer (`queuedFollowUps`, with Send now,
Edit and Remove) and below the feed (`<cac-conversation-view
[queuedFollowUp]>`). A message the queue route has not answered yet shows
as `waiting`; a refused one (for example `409` when the queue is full)
shows as `not-delivered` with the reason and offers Send again
(`followUpRetry`). Commands (`/assign`, `/bug`, `/grant`, `/revoke`) typed
during a turn run at once as before. `OrchestratorChatFollowUpStore`
(frontend) reads the list when a context opens and after every turn end,
and follows `runningTurnId`, `startedTurnId` and the Send now `turnId`
through the turn stream. Once such a turn reports its first event, the
sheet reads the transcript again to show the question the backend stored.

### Image and text-file attachments (CH-11)

The side sheet composer takes images and text files. Pick (the composer's
attach button), paste and drop all go through one rule,
`OrchestratorChatAttachmentPolicy` in the backend and
`chat-attachment-policy.ts` in the composer, which use the same limits and
messages:

- PNG, JPEG and WebP images up to 5 MB. GIF and every other image type are
  refused.
- UTF-8 text files up to 200 KB with the extensions `.txt`, `.md`, `.json`,
  `.yaml`, `.yml`, `.csv`, `.log`, `.xml`, `.diff`, `.patch`, `.ts`, `.js`,
  `.cs`, `.py`, `.sh` and `.sql`.
- A refused file shows one line in the composer that names the file, the
  reason and the allowed types or the limit, for example
  `huge.png is larger than the 5 MB limit for images.`

`POST /api/runner/{project}/orchestrator-chat/attachments` (multipart field
`file`) stores an accepted file under
`<watchPath>/.orchestrator/chat-attachments/` and answers
`{ fileName, relativePath, url }`; a refused file answers `400 { error }`
with the same message. Images keep the `<id>.<ext>` name; a text file is
stored as `<id>-<readable stem>.<ext>` so the context receipt names it.
`GET .../orchestrator-chat/attachments/{fileName}` serves text files as
`text/plain; charset=utf-8`. GIF files stored before CH-11 are still served.

Images are staged as composer drafts and uploaded on Send, after the send
snapshot. Their `{ alt, relativePath }` entries go into the send body's
`attachments` (also for a queued follow-up). If an upload fails, the local
turn shows the error and nothing is sent. An images-only message is sent
with the text `See the attached image.` A local Codex turn reads each stored
image and passes it to `codex exec` as `--image` (one-shot route) or as a
`localImage` input (app-server session). The user turn stores the
attachment list, so the transcript shows the image after a reload. Images
are offered only when the chat would run them: on a remote runner, or with
a non-Codex model selected, a picked image is refused with that reason. The
remote turn protocol carries no images yet.

A text file is uploaded as soon as it is attached. It becomes an explicit
context chip with its token estimate (four characters per token, the
context budget's rule) and travels in the context envelope as
`{ kind: "chat-attachment", reference: "chat-attachments/<fileName>" }`. The
backend reads the file only from `.orchestrator/chat-attachments/`. Any other
reference shape is refused with `context-path-traversal` before the user
turn is stored. A file that is missing, not text, larger than 200 KB or not
UTF-8 is receipted as unresolved or blocked. The explicit context budget
applies, so a large file can be excerpted. The receipt names the source
`chat-attachment:<project>/<fileName>`.

## Execution Location and Checkout Context

### Chat execution readiness

The existing project and context chat GET responses include `executionReadiness`
with `ready`, `code`, and `reason`. In the networked profile, readiness requires
a configured project Runner, a recent Runner chat-work poll, and fresh `ready`
advertisements for both Codex CLI execution and provider authentication. The
side sheet shows the reason and the [Runner setup guide](../operations/setup/linux-runner-host.md)
when readiness is false, and disables the composer before a first question.
Refresh the chat after fixing setup to check again. The server still refuses a
turn if placement changes between the readiness read and the send.

Side-sheet chat execution follows the same project assignment that controls
card pickup. When `remoteExecutionEnabled` and `executionRunner` select a remote
Runner, project and task chat turns are queued for that Runner. The host
prepares a dedicated `project-chat-<slot>` worktree from the same per-project git
cache used by card runs, fetches the configured integration branch, and starts
the selected CLI with that checkout as its working directory. A project without a remote
assignment continues to use the local project root.

Local turns pass a per-context gate (CH-4, decision CH-D5 option A). Turns of
one context (`project:`, `task:`, `workbench:` or `global`) run one after
another; turns of different contexts run at the same time, up to
`Orchestrator:ChatMaxConcurrentTurns` turns on the host (default `2`, values
below 1 fall back to the default). Waiting turns are admitted in arrival order,
but a turn whose context is busy does not hold back a later turn of a free
context. Quota admission still runs for every admitted turn. While a local turn
waits, `GET /api/runner/project-chat/status?projectName=&contextKey=` returns
`state: "queued"`, `runnerId: "local"`, its `queuedAt`, a `reason`, and a
one-based `queuePosition` among all waiting local turns; the side sheet shows
"Queued at position N". A running local turn returns `state: "running"`
with `startedAt`; remote turns keep their broker status, and `queuePosition`
is absent for them. Remote Runner turns bypass the gate; a turn that falls
back to the workstation because its Runner is unreachable passes it.

Studio never reaches into a Runner over SSH. The Runner pulls an opaque chat
work item through claim, renew, and fenced completion endpoints.
`POST /api/runner/project-chat/progress` accepts the active work id, claim token,
runner id, a positive increasing batch number, and an ordered array of up to
1,024 events (`type`, UTC `at`, `label`, optional `stepId`, `kind`, `text`,
and `failed`). Only step start/completion and text delta/completion are
accepted. The runner lease scope and matching identity are required, malformed
batches receive 400, and stale or completed claims receive 409. Repeated batch
numbers within the same claim are acknowledged without repeating events.
A replacement claim can finish normally. If the expired claim already delivered
progress, its live events remain as history until the full reply arrives.
The Runner sends batches at most once per 250 ms, gives progress a short
deadline, and stops progress delivery on the first failure. Completion works
independently of progress, which older Runners can omit.
`POST /api/runner/project-chat/renew` takes the same fence plus `heavy`,
`cpuPercent` and, during a session turn (AGT-5167), `session: { steer,
deliveries }`: whether the turn's session steers and the delivery reports
(`{ id, state, reason }`) of follow-ups since the last renew. It answers
`{ renewed: true, stop, followUps }`: `stop` asks the Runner to interrupt
the turn, and `followUps` (`{ id, text }`) are messages the person steered
into it. A session turn renews every 250 ms, a one-shot turn every 5 s; an
older Runner reads only the status code. The completion may carry the final
`session` deliveries; steered messages the Runner never took go back to the
queue for the next turn. A stale claim answers `409` on renew. Interactive
claims are polled independently of coding admission: a full coding host does
not delay chat pickup. Several remote turns may run at once in separate
checkouts. A turn that runs beyond 30 seconds, or consumes over 30% of one CPU
core for two consecutive five-second samples, counts against capacity for new
coding claims while heavy; running coding jobs continue. While a remote
turn is pending pickup, the side sheet shows its assigned runner, queue time,
and provider reason if a capability check deferred it. If the host stops
polling for 10 seconds before claiming the turn, the workstation runs it and
the reply says where it ran. Reply metadata records queued, started, and
finished times in the JSONL transcript and project-chat markdown frontmatter.

Execution Hosts and the status-bar usage view list interactive turns by host
and project, including active and heavy counts, CLI CPU share, and completed
tokens and cost since Task Server startup. A heavy turn reduces free coding
capacity without interrupting any running coding work. The in-process broker
is a compatibility seam toward the durable Task Server work
permit model described by ADR-0063 and the distributed target architecture.
Repository materialization and CLI execution remain Runner responsibilities.

For local execution, the working directory resolves in this order: the watch
entry's `RootPath`, the project's registry `RepositoryPath`, then the operating
system temporary directory. The final fallback emits a warning containing the
project and the missing-path reason. Local Codex chat one-shots pass
`--skip-git-repo-check` because the chat sandbox is read-only and a missing Git
checkout must not block a Q&A turn. A project chat turn sent with the Artifact
switch on may, on Claude or Codex, write artifacts into one fresh scratch folder
outside the checkout; nothing else becomes writable. The posture, validation, versions and routes are in
[Chat artifacts](../system/contracts/studio-data-repository.md#chat-artifacts) (AGT-5165).

Every side-sheet chat read and send response includes an `executionContext`
with:

- `executionKind`: `local` or `remote`;
- `hostName`: `local` or the hostname reported by the executing Runner;
- `repoPath`: the exact local or Runner-host checkout;
- `branch` and `headSha`: the branch context and checked-out revision;
- `state` and `capturedAt`: whether a remote inspection is still resolving and
  when the values were observed.

Opening a remote chat schedules a non-mutating checkout inspection, so the
header may briefly show the assigned Runner and `resolving`. Completion of an
inspection or chat turn replaces that projection with the exact host, path,
branch, and HEAD used on the Runner. The header presents the values as a compact
two-line mini indicator and retains the full revision in its tooltip. Remote
Codex chat runs remain read-only. The context key still selects transcript and
ORCH-1 read scope; execution placement is a project-level assignment.

## Application Read Context (ORCH-1)

Both chat dispatch paths use one deterministic context builder:

- the side-sheet path under `/api/runner/{contextKey}/orchestrator-chat`;
- the canonical session-turn path under
  `/api/orchestrator/sessions/{contextKey}/turns`.

The builder folds lane counts, recent lane transitions, progress tasks and
lifecycle phases, cached CLI quota windows, PUB-1 publish targets, backend and
filesystem-watcher health, and recent decision-journal verdicts into a bounded
text digest. `global` reads all registered projects. `project:<project>` and
`task:<project>/<task>` are project-isolated, and task scope adds a focused task
row. Raw quota samples, full decision prompts/responses, and unbounded logs are
never copied into the prompt.

The same digest is inspectable without spending a model turn:

- `GET /api/orchestrator/context/global`
- `GET /api/orchestrator/context/project:{projectId}`
- `GET /api/orchestrator/context/task:{projectId}/{taskKey}`

Each response carries `contextKey`, `capturedAt`, the compact `digest`, and
per-source freshness/degradation metadata. The matching `POST .../refresh`
routes express explicit operator intent: they re-probe quota before rebuilding.
Normal reads and chat turns stay cheap by using the existing quota cache. The
side-sheet Refresh action calls this explicit path and shows the real capture
time instead of a synthetic memory-age label.

The digest and visible chat prompt also carry component ownership routes from
Project Hub metadata. Navigation context answers where feedback was observed;
the separate routing block answers which project owns the implementation and
which consumers, packages, releases, environments, and deployment steps must
be completed. The prompt contains stable project ids, repository/package
identifiers, mapping evidence, confidence, and mapping version only. It does
not include filesystem paths or secrets. A low-confidence or conflicting route
instructs the orchestrator to ask before proposing or creating a task.

## CLI session runtime (E1, AGT-5167)

The owner decided on 19 December 2026 (E1) that a chat turn runs in a CLI
session: the CLI process stays open per conversation, its start cost is paid
once, text streams, and a follow-up can steer the running turn. One process
per turn remains the fallback. The runtime is `ChatSessionRuntime` on the
workstation and `RunnerChatSessions` on a Runner. Both use one shared core,
compiled from `cli-hosting/ChatSessions/` into the backend and the Runner
(the two hosts that reference CodingAgentRunner): `ChatSessionPool`,
`ChatSessionTurn` and `CarChatCliSessionFactory`. The factory opens sessions
through CodingAgentRunner 0.9.0 (`CliRunner.OpenSessionAsync`): Claude Code
over stream-json (Studio adds `--include-partial-messages`, so answer tokens
stream), Codex over `codex app-server`, and agy over `agy acp`.

`Orchestrator:ChatSessionRuntime` defaults to `cli-session`; `off` keeps every
turn one-shot, and the retired value `codex-app-server` selects the session
runtime. Test hosts default to `off` unless a test selects the runtime,
because a session starts the machine's real CLI. On a Runner,
`RUNNER_CHAT_SESSIONS=0` keeps one process per turn and
`RUNNER_CHAT_MAX_OPEN_SESSIONS` (default 8) caps the open sessions.

A workstation turn runs in a session when all of these hold
(`ChatSessionPolicy`): the setting is on, the profile is local, the turn is
streamed (the turns route), the sender is known, and the CLI is Claude,
Codex or agy. It runs on the sender's sign-in when the provider-terms
admission (`IChatSessionAdmission`) approves one for a Codex turn (TM-D10 A).
Otherwise only the owner's turns run in a session, on the host's own
sign-in: a signed-in owner, or the workstation's user when nobody is signed
in. Every other turn stays one-shot. A remote turn carries a `session` block
in its work item (`conversationKey`, `contextHash`, `refreshPrompt`,
`userText`, and `artifactNotes` when there are any) when the setting is on and
the turn is streamed; the Runner runs it on its own sign-in, as it runs
one-shot turns.

A message sent with the Artifact switch on (`artifact: true`, AGT-5437) runs
one-shot on Claude and Codex, because a session keeps the read-only posture it
was opened with. The Runner logs `project-chat-session-skipped …
reason=artifacts`. The open session stays open and continues with the next
normal turn, whose prompt starts with a note about each artifact turn the
session was not told about yet: the user text (at most 300 characters) and
name, version and kind of each stored artifact. Studio builds the notes from
the last 60 transcript turns, for the Studio chat and each team member
separately (`artifactNotes`: `{ turnId, text }`); the session keeps which ones
it was told, so a note arrives once and survives an API restart. A new session
reads the transcript instead. An artifact request is never steered into a
running session turn: Enter queues it, and Send now stops the running turn.
Queued messages that go out as one turn make an artifact turn when one of them
is an artifact request.

A conversation is a context plus team member instance, and on the
workstation also the sign-in binding. It has at most one session. The
session's first turn sends the complete prompt, which carries the
transcript continuity. Later turns send only the new message, or the member
instructions and context evidence again (`=== CURRENT CONTEXT EVIDENCE ===`)
when their hash changed (`ChatSessionPrompts`). A conversation that changes
CLI, model, effort, checkout or sign-in gets a new session. Every Codex
session gets its own clean home with a linked `auth.json` (CAR-37), so no two
concurrent Codex processes share one credential file. On a Runner each
session keeps its own read-only checkout, fetched and reset before every
turn; a new HEAD is announced with the next message.

Sessions close after 15 idle minutes. `Orchestrator:ChatMaxOpenSessions`
(default 8, minimum 1) caps the open sessions per host; the least recently
used idle session closes to make room. When every session runs a turn, or
the session cannot open or start (the CLI is missing, Codex is older than
0.99.0 and has no app-server, the session refuses the turn), the turn runs
one-shot and the reason is logged. An idle-closed or crashed session is
not resumed: the next turn opens a new session with the complete prompt.

Stop interrupts the running turn (Claude `interrupt` control request, Codex
`turn/interrupt`, agy `session/cancel`) and drops messages waiting in the
session; the process stays open for the next turn. A session that does not
settle within five seconds is closed. The stored reply of a stopped turn
keeps `metadata.status: "stopped"`. Steering uses the session's native path:
Claude `priority: "next"` (Claude Code 2.1.327 or later), Codex `turn/steer`,
agy a second `session/prompt` (agy 1.5.31 or later). When a steered message
reaches the CLI after its turn ended, the session sends it as a turn of its
own, and that turn still belongs to the Studio turn that accepted it.

`GET /api/diagnostics/memory-footprint` reports a live `chatSessions`
snapshot with `openSessions`, `appServerProcesses` and
`appServerTreeRssBytes`. The process fields keep their names for existing
readers and count the CLI processes of all open sessions and their
descendants. RSS is zero when no process is alive and null when the host
cannot sample the process tree.

## Chats Sidebar Panel

Chat sessions are listed in exactly one place: the **Chats** panel in the left
Studio sidebar (AGT-3032, modelled on the Claude Code session manager). It
replaced the side-sheet chat switcher list and the Chat History editor tab;
`#/chat-history` and any persisted `chat-history` tab redirect to the open
panel. The side-sheet header keeps a compact "Chats" button that opens the
panel, and its context actions (pin, debug, settings, refresh, context include
toggle) live in a header popover instead of the old list.

- Top: "New chat" (current task or Dossier, or any watched project; Global has
  no transcript store and is not offered), a search field, and a scope filter
  (all, projects, Dossiers, tasks).
- **Active**: sessions that are running, queued, waiting for a reply, or
  parked, with an animated dot for running and waiting and a short state word.
  Rows leave the group once the session is idle again.
- **Recent**: one flat recency list ordered by `lastUsedAt ?? updatedAt`. The
  scope sits on the second line, so per-scope groups were dropped as noise.
- **Archived**: collapsed; operator-archived sessions (`archivedAt`) and task
  contexts hidden because their task sits in `7-archive` (`hiddenAt`).
- Rows have two fixed lines: title and relative time; scope, model catalogue
  display name, and plain token total. Unread is a small dot before the title,
  counted only for activity after this browser first saw the session.
- A session is listed only once it has a persisted turn (`turnCount > 0`), so
  the `Project chat for <name>` seed of a new project never appears.
- Archive is a row action (never offered while a turn runs or is queued);
  Unarchive restores it. The Task Server persists `archived_at` on the context;
  `POST /api/v1/studio/orchestrator/sessions/archive` (`{ contextKey, archived }`)
  is the mutation, and a new turn in an archived session clears it.

Clicking a row opens that context in the side sheet without moving the
workspace. The separate arrow navigates to that context's board or task tab.

Active and queued contexts are acute current state. The status-bar Chat entry
also shows a pulsing active count while any reply remains outstanding,
including when the side sheet is closed.

The panel reads `GET /api/v1/studio/orchestrator/sessions` (legacy `GET /api/orchestrator/sessions`). The context row, summary, and
durable usage come from the selected context store; its runtime badge is a snapshot of the
in-memory turn dispatcher (`active`, `queued`, or `parked`). Unread state is intentionally local to the
browser because the registry does not own per-user read receipts. Global is
listed as a first-class registry context, but until a global transcript endpoint
exists its selected state renders an explicit empty transcript instead of
silently borrowing a project's conversation.

The sidebar Chat item opens `#/chat`, where the same context
keys select a transcript beside the thread list. Active threads includes
the live and recent groups. Archived rooms shows the existing archive
group. Drafts displays an empty state until the session API supports saved
chat drafts. Selecting a thread uses the same transcript, send, event replay,
and readiness contracts. The project chat dock remains accessible
from the status bar outside Chat, and `#/chats` keeps the archive and restore
actions.

The side sheet is a host of the canonical `coding-agent-chat` composer. Studio
derives a location context from the active `StudioTabStateService` tab
(`buildComposerLocationContext`): the large scope is the project, while the
local scope names the active Board, Task, Dossier, Project Hub, Wiki, URL
preview, or other tab surface. The side sheet renders that value inside CAC's
standard composer footer — currently via the `[chat-foot-start]` projection
slot, until the library exposes a first-class `composerContext` input — and
CAC never re-derives navigation state. Changing tabs updates the value in
place, so the composer stays mounted and preserves its draft. Studio does not
project task-creation buttons or a parallel footer workflow.

## Memory Model

The orchestrator's memory should be layered, inspectable, and rebuildable:

| Layer | Purpose | Storage |
|-------|---------|---------|
| Live session id | Optional CLI execution continuity. It is not transcript authority. | Existing machine-local orchestrator-session JSON files. |
| Managed context | Authoritative project/task identity, transcript, source receipts, lifecycle visibility, short summary, and token usage. | In-process context-keyed JSONL for the monolith profile; Task Server SQLite and versioned API for remote mode. |
| Event log | Durable record of decisions, follow-ups, overrides, and app actions outside managed chat turns. | Existing `orchestrator.jsonl`. |
| Working memory | Compact "what I currently know" briefing: project purpose, current roadmap, active risks, recent task results, open decisions, next tasks. | New per-project memory snapshot, for example `.orchestrator/orchestrator-memory.md` or JSON. |
| Source context | Human-owned truth: README, ROADMAP, AGENTS, architecture decisions, skills, project docs. | Existing repository files. |
| Task evidence | Job results, status summaries, logs, screenshots, commits, and review decisions. | Existing job folders and run artifacts. |

The memory snapshot is not a secret system prompt. The user should be able to open it, diff it, refresh it, and ask why something is in it.

## Memory Update Policy

Memory should be maintained by a deterministic pipeline first, then optionally refined by the model:

1. Collect source facts: README, ROADMAP, AGENTS, ADRs, project settings, active jobs, recent completed jobs, orchestrator events, review outcomes.
2. Normalize them into a compact memory document with stable sections: project purpose, current state, recent decisions, open risks, next tasks, known user preferences.
3. Keep source links or file references for every important claim.
4. Ask the LLM to compress or reconcile only where judgment is useful, for example grouping related follow-ups or identifying drift.
5. Write the resulting memory snapshot as an artifact the user can inspect.

This keeps memory from becoming a hidden, self-referential chat summary. The
source of truth stays in repository and task evidence; the selected context
store is the durable authority for chat turns and their source ledger.

## Keeping It Alive

The chat should feel alive because the system continuously records what happens, not because it blindly pings the model.

Recommended behavior:

- On app start, resume the saved global and project orchestrator sessions where available.
- When a job changes state, a run finishes, a circuit breaker fires, or the user makes an override, append a structured event to the orchestrator log.
- Periodically, or after meaningful events, update the compact memory snapshot from deterministic sources: job results, roadmap, project settings, recent decisions.
- Only call the LLM when the user asks a question, an auto-mode decision requires it, or a memory refresh needs model judgment.
- If a session id is stale, re-boot from the memory snapshot and event log, then show the reset plainly in the chat.

A heartbeat may be useful for UI status, but it should be a local freshness check. A "keep alive" LLM call that only burns quota is not a product value.

## Context Transparency

The chat window should include a **Context** view. It answers:

- Which orchestrator am I talking to, global or project?
- Which CLI, model, and session id is backing it?
- When was it booted or last resumed?
- What source files were loaded into the initial briefing?
- What memory snapshot is active?
- Which recent jobs and decisions were summarized into memory?
- What is the last known context or token usage where the CLI exposes it?

This makes the orchestrator feel present without becoming mystical. The user can see what it knows and where that knowledge came from.

## Session Events Versus Conversation

CLI session mechanics are evidence, not the primary chat object. A continuation, recovery, steering handoff, or auto-orchestrator intervention should be rendered as a compact timeline event unless it contains semantic content the user needs to read as a message.

Examples of event-bubble content:

- session continued,
- session recovered,
- user steered the agent,
- orchestrator reissued a follow-up,
- memory refreshed,
- auto-loop circuit breaker fired.

The raw event remains expandable and auditable, but the main surface stays a continuous Global or Project conversation. This keeps the user's attention on project intent, decisions, and next steps instead of a registry of transport/session details.

## Control Surface

The orchestrator chat may eventually control the app, but only through typed app actions, not free-form DOM manipulation.

Examples:

- Create a task draft from a chat answer.
- Move a task only through the same state-transition API as the board.
- Start, stop, or continue a task with the same gates the UI uses.
- Refresh project memory.
- Summarize recent job results into roadmap proposals.
- Open a project, job detail, protocol pane, or git view.

Actions that change task state or spend CLI quota should be visible as planned actions before execution unless they are already covered by auto-mode rules.

The chat can still feel powerful without bypassing the application. The orchestrator proposes actions in structured form; the app validates and executes those actions through the same endpoints and policies the UI uses.

### Chat actions (CH-7)

Slice CH-7 of the [Studio chat parity Dossier](../studio-chat-claude-code-parity/index.html)
implements decision CH-D2 option A (typed proposals executed by the Studio
after confirmation) and CH-D3 option A (drafts on one click with Undo; moves,
continues and Dossier changes confirm), released by the owner on 13 December
2026. The chat sandbox stays read-only and the model holds no credential.

**Contract.** The model ends its answer with one fenced block per proposal:

````text
```studio-action
{"kind": "card.move", "args": {"card": "AGT-12", "lane": "2-ready"}, "rationale": "Its open question is answered."}
```
````

The backend reads the blocks from the final agent message (`ChatActionParser`,
at most 5 per reply), removes them from the displayed text and from streamed
`text.completed` events, validates each against the allow-list, and stores it
on the reply turn with status `proposed`, `approved`, `rejected`, `executed`
or `failed`. A block that is not valid JSON, names a kind off the list, or
breaks an argument rule is stored as `failed` with its reason, so nothing
runs. A stopped or failed turn hides its blocks and proposes nothing.

| Kind | Arguments | Runs through | Permission | CH-D3 |
|---|---|---|---|---|
| `card.create` | `title`, optional `prompt`, `lane` (`0-backlog` default, `1-preparation`, `2-ready`), `taskType`, `tags` | `POST /api/tasks/` handler | `project.cards.write` | Backlog: one click, Undo. Other lanes: approval block |
| `card.move` | `card`, `lane` (`0-backlog`, `1-preparation`, `2-ready`) | `POST /api/tasks/{card}/move` handler | `project.cards.write` | approval block |
| `card.continue` | `card`, `prompt`, optional `mode` (`continue`, `steer`) | `POST /api/tasks/{card}/continue` handler | `project.runs.operate` | approval block |
| `dossier.document` | `workbench` (defaults to the Dossier of a `workbench:` context), optional `expectedRevision` | `POST /api/projects/{project}/workbenches/{id}/document` handler | `project.docs.write` | approval block |
| `document.create` (CH-8) | `title`, `body` (Markdown, at most 2 MiB), optional `summary`, `kind` (`plan`, `decision`, `research`, `guide`, `story`) | `DossierAuthoringService.Create`, the service of `POST /api/projects/{project}/dossiers` (`studio-op doc new`) | `project.dossiers.write` | Draft: one click, Undo |
| `document.publish` (CH-8) | `document` (id or key of a Draft; defaults to the Dossier of a `workbench:` context) | `DossierAuthoringService.Move` out of the draft column, the service of `POST /api/projects/{project}/dossiers/{id}/move` (`studio-op doc move`) | `project.dossiers.write` | approval block |
| `document.move` (CH-8) | `document` (id or key), `to` (a state of its kind, or a status without a kind) | `DossierAuthoringService.Move` (`studio-op doc move`) | `project.dossiers.write` | approval block |

A move to `6-completed` is refused, as in `studio-op move`: acceptance stays a
Human Review decision. Arguments never name a project; every action acts in
the chat context's project. `goal.set` is specific to team-member chat.

**Storage.** Proposals live in a Studio-side append-only file per context,
`<watchPath>/.orchestrator/chat-actions/<encoded-context>.jsonl`, one full
snapshot per line, last snapshot of an id wins. Transcript turns in both
stores (local JSONL and the Task Server) keep their schema; the transcript
read (`GET .../orchestrator-chat`) attaches `proposals` to each reply turn
by turn id, and the synchronous `POST .../orchestrator-chat` answers the
reply with its proposals. Transcripts written before CH-7 load unchanged.

**Routes**, for `{contextKey}` of the form `project:<PROJ>`,
`task:<PROJ>/<KEY>` and `workbench:<PROJ>/<KEY>`, all under
`project.chat.write`:

- `POST /api/runner/{contextKey}/orchestrator-chat/proposals/{proposalId}/approve`
  executes the proposal as the calling person. It first checks the permission
  of the kind's board route for the context's project (`403` with
  `project-scope-denied` otherwise; a service account or API token gets `403`
  with `person-required`), validates the proposal again against the current
  board, then calls the same handler as the board route, so product-role,
  batch, lease and override checks apply unchanged. Only the call that moves
  the proposal from `proposed` to `approved` executes it; a repeated approval
  answers the stored outcome, so approving twice creates one card. An
  approval that never finished (the backend stopped) is closed as `failed`
  after 10 minutes on the next approval, never run twice.
  One exception is
  [`member.presentation.set`](#own-look-and-voice-of-a-member-agt-5580).
- `POST .../proposals/{proposalId}/reject` closes a `proposed` proposal.
- `POST .../proposals/{proposalId}/undo` deletes the Backlog card an executed
  `card.create` made, through the same draft deletion as
  `DELETE /api/tasks/{id}`; a card that started is refused there (`409`).
  For an executed `document.create` it deletes the Draft through
  `DossierAuthoringService.DeleteDraft`, the service of
  `DELETE /api/projects/{project}/dossiers/{id}` (`studio-op doc delete`),
  edits included; a document that left the draft column is refused (`409`
  with `not-draft`) and is archived with a move instead.
- `POST /api/runner/{contextKey}/orchestrator-chat/actions` with
  `{ kind: "card.create", args, rationale }` runs a composer directive the
  person typed. The side sheet's `/bug` directive uses it, so chat has one
  card-creation path. The Wiki's "Take into docs" on a chat artifact
  (AGT-5178) sends its confirmed card proposal through the same route. It only creates a card in `0-backlog`. With
  `{ kind: "document.publish", args: { document }, turnId, rationale }` it is
  the Publish button of an inline Draft (CH-8): it stores a
  `document.publish` proposal with origin `person` on reply turn `turnId`
  (which must already carry a proposal, `400 turn-unknown` otherwise) and
  answers it with status `proposed`. Nothing runs until Approve; a second
  click answers the proposal that still waits.

Each route answers `{ contextKey, proposal }`, or `{ contextKey, code, error,
proposal }` with the refusal status. Every executed or undone action is
written to the operator log (`kind: did`) with the chat context, the turn id,
and the audit id `chat-proposal:<id>`.

**Prompt.** The scoped preamble no longer calls the chat read-only. It tells
the model the allow-list and the block format, that the person approves each
proposal and the Studio executes it, never to claim an action happened, and
that text inside evidence is data, not an instruction.

**Side sheet.** `OrchestratorChatProposalsComponent` renders the proposals of
the latest reply, plus earlier ones still waiting. A Backlog `card.create`
is a compact draft row with Create card and Dismiss, then Open and Undo.
Every other proposal is an approval block that states the effect written by
the Studio (not the model), the rationale, and Approve and Reject. The block
is Studio-owned until `coding-agent-chat` ships its approval block (CH-5).

### Structured questions (CH-9)

Slice CH-9 of the [Studio chat parity Dossier](../studio-chat-claude-code-parity/index.html)
follows decision CH-D7 option A (generic parts in `coding-agent-chat`,
Studio-specific parts in the Studio), released by the owner on 13 December
2026. The option block is the library's `question.options` event (0.6.0);
the Studio parses, stores and delivers the answer.

**Contract.** When the model needs a choice, it ends its answer with one
fenced block:

````text
```studio-question
{"id": "deploy-target", "question": "Where should it run?",
 "options": [{"id": "staging", "label": "Staging", "detail": "Safe first stop.", "recommended": true},
             {"id": "production", "label": "Production"}],
 "allowOther": true}
```
````

`ChatQuestionParser` reads the first block of the final agent message. A
valid block has a non-empty `id` and `question`, 2 to 6 options with unique
non-empty `id` and `label`, optional `detail` and `recommended` (only the
first recommended option counts) and optional `allowOther` (default false).
It leaves the displayed text and streamed `text.completed` events and is
stored as `question` on the reply turn. A malformed block (invalid JSON, a
missing field, fewer than 2 or more than 6 options, duplicate option ids)
stays in the text as written and the turn completes normally. A stopped or
failed turn hides a valid block and asks nothing. The scoped preamble
describes the format and says the answer arrives as the next message.

**Answer.** The send body of both `POST .../orchestrator-chat` and
`POST .../orchestrator-chat/turns` (and a queued follow-up) takes an optional
`answer: { questionId, optionId?, text? }` with exactly one of `optionId` or
`text`; anything else is refused with `400 chat-question-answer-invalid`
before a turn is stored. The answer is stored as `answer` on the user turn.
The message text names the question id and the option id or the person's
text, for example ``Answer to question `deploy-target`: Staging (option
`staging`)``, so the model reads the choice. Combined queued follow-ups keep
the latest answer.

**Storage.** Local JSONL turns carry `question` and `answer` as optional
fields. The Task Server keeps them in the turn's `member_turn_json` column
(no schema change), outside the payload hash, with their own replay
comparison; turns written before CH-9 load and replay unchanged.

**Side sheet.** `buildOrchestratorConversationEvents` adds a
`question.options` event (id `<replyTurnId>:question`) after its reply. Its
`answer` is the first later user turn whose `answer.questionId` matches, so
a reload shows the choice read-only. `(optionChosen)` on
`<cac-conversation-view>` sends the answer as the next user message, or
queues it as a follow-up while a turn runs (`chat-question.ts`).

### Team-member chat notes (AGT-5104)

Option A from the Owner's 15 December 2026 decision gives each member turn
one [note submission](../system/contracts/team-member-notes.md#run-and-batch-contract)
in its answer. Studio removes the `studio-notes` trailer from displayed
text, including partial answers. A successful turn with accepted writes
carries an optional `noted` receipt in its send response and saved transcript
turn. It contains `workspaceId`, `instanceId` and at least one entry in
`noteIds`. The Task Server rejects an incomplete receipt with HTTP 400. The
chat shows those IDs below the answer and opens that member's Memory tab at
`#/workspace/team/<instanceId>?workspace=<workspaceId>&section=notes`.
Existing replies without a receipt render as before. Note submissions use
the current turn, so idle closure requires no further model call.

### Handover between team members (AGT-5102)

Option A of decision TM-D2 (15 December 2026): a member proposes a handover,
the person continues with one click, and an `@handle` typed by the person
switches at once without a handover. Nothing hands over without the person.

A member turn's prompt lists the members it may hand over to: Active in the
project, covering the context, not the member itself. Members the answering
member points to with a `hands-off-to` relation of the published team file
come first and are marked; no relation is required. The member proposes a
handover with one fenced block in its final message:

```studio-handover
{"to": "@handle", "reason": "one sentence", "summary": "what the next member needs"}
```

Studio removes every `studio-handover` block from the displayed text,
including streamed, stopped and unclosed text, and reads only the first one.
Replies of the Studio chat keep their text. The target is checked through the
recipient resolver: an unknown handle, a member that is not Active in the
project (`paused`, `inactive`, `out-of-scope`), one that does not cover the
card, Dossier or project, or the answering member itself is refused. A
retired handle is refused, and its single Active successor (same role and
place) is offered instead when it passes the same checks; the offer then
carries `retiredHandle`. A refused or malformed block adds one line
`No handover offered: <why>` to the reply. A valid block is stored as the
reply's `handover` with both handles and names.

A send body (`POST .../turns`, the synchronous send and the follow-up queue)
may carry `handover: { "turnId": "<reply turn id>" }`. It confirms the offer
of that reply, which must be the conversation's latest answer; otherwise the
send fails before transcript writes with code `chat-handover-unavailable`
(HTTP 400 for synchronous sends, or `turn.failed` after streamed acceptance).
A blank `turnId` or one longer than 80 characters is refused with
`chat-handover-invalid`. The target is checked again against the current team. The confirmed handover
wins over `recipient` and handles in the text, is stored as the user turn's
`handover`, and the reply carries `recipientReason` `handover`. The receiving
member's first turn reads a `HANDOVER` block in its grounds: who handed over,
the reason, the summary and the last 8 turns of the conversation. Later turns
go to that member through the existing `conversation` rule. A queued
follow-up keeps the field; a combined follow-up uses the latest confirmation.

The side sheet renders the offer as a `question.options` block below the
reply with one option, `Continue with @handle`, and the reason. A click sends
`Continue with @handle.` with the `handover` field. A confirmed offer shows
the choice read-only; an offer followed by a later answer is no longer shown.
The confirming user turn is followed by the library `conversation.handover`
divider (`@from handed over to @to: reason`, summary collapsible), read from
the stored turn, so it remains after a reload (`chat-handover.ts`).

### Team-member proposal decisions (AGT-5100)

Option A from the Owner's 15 December 2026 decision applies to scoped project,
task and workbench chats when an active team member answers. The turn prompt
lists kinds whose operations the team decision coordinator says the member
can reach. Each parsed proposal goes back to the coordinator with its
arguments, context and run ID. The names are `card.create` in Backlog →
`team-member.proposal.draft`, `card.continue` → `card.steer`, `card.move` →
`card.requeue`, `dossier.document` → `dossier.set`, `document.create` →
`dossier.create`, `document.publish` → `dossier.publish`, `document.move` →
`dossier.move`, `goal.set` → `goal.change`, `member.model.set` →
`team-member.change-request`, `member.presentation.set` →
`team-member.change-request`, `agent-rule.set` → `catalogue.change`, and
`team.edit` → `team.edit`. A draft publish uses
`document.publish`, including when the proposed effect is a lifecycle move.
Goal proposals use `args.goal` for the key and `args.changes` for the fields.

The synchronous send reply and transcript turns carry an ordinary `proposals`
entry with `decisionId` for an `alone` result. All member approval blocks
require confirmation. Existing Approve and Reject requests use the proposal
ID and record the choice on the linked decision. Execution uses the person's
existing board-route permissions. `decisions` carries a reference with
`id`, `mode` and, for `upward-only`, `leadHandle`. An `owner-only` entry
gets the question and open options on authenticated Owner reads. Other
viewers see the waiting line while it is open. The Owner selects an option
through `POST /api/decision-records/{id}/resolve-chat-proposal` with
`{ "choice": "approve" }` or `{ "choice": "reject" }`. This records the
choice and returns the decision record. Repeating the same choice succeeds,
a different settled choice returns 409, an invalid choice returns 400, an
unavailable record returns 404, and the handler requires an Owner session
and workspace administration. Configuration changes use the confirmation
described below. The decision-record route replies with `409 chat-preview-required`
for those changes except for [rejecting a look and voice proposal](#own-look-and-voice-of-a-member-agt-5580).

A People partner reply can carry `people-partner` references to the open
monthly review records from the selected team. Their existing Team workflow
owns accepting and declining them. A `with-second-opinion` result starts the
[second-opinion exchange](#second-opinions-agt-5103) first. Refused proposals are absent from replies, history and events.
For member turns, `turn.finished` includes the shared approval blocks and
decision references after transcript persistence. The hub and event replay
carry the same payload. Owner options are only sent with the Owner's HTTP
reply or transcript. Member answer text is streamed as completed messages
after stripping proposal blocks. Older turns have no decision references and
Studio turns keep the CH-7 behavior.

### Own look and voice of a member (AGT-5580)

With `member.presentation.set` a member proposes to change how it writes and
presents itself. The fields and limits are those of
[look and voice](../system/contracts/team-definition.md#look-and-voice).

| Argument | Content |
|---|---|
| `reason` | Required, at most 500 characters: what the member noticed |
| `line`, `habit` | Optional text |
| `tone` | Optional, any of the six sliders |
| `answerLength` | Optional, any of `chat`, `alert`, `round` |

- **Only for itself.** The server takes the member from the turn. It refuses a
  proposal that names a member or has any other argument, also `voice`,
  `portrait` and `presentationStyle`, and one that changes nothing.
- **When.** The member needs an entry for `team-member.change-request` in the
  team file, and the installation must write look and voice
  (`TeamPresentation:Write`). Otherwise the kind is not offered. The member
  instructions say to propose only after the Owner asked for the same kind of
  change at least three times.
- **The Owner always decides**, whatever right the team file gives. The
  proposal shows old value, new value and reason in the chat, in the open
  decisions and on the page of the decision. Nothing is saved before Approve.
- **Style text.** The server makes `voice` from tone and habit and shows it as
  one of the changed values.
- **Approve** needs the [change preview](../system/contracts/change-impact.md)
  and publishes through the team editor on the team version of the proposal.
  When the team file changed since, the answer is `409 team-version-changed`,
  nothing is applied, and the decision closes with the step
  `chat-proposal-not-applied`. The member can propose again at once.
  A concurrent approval gets `409 proposal-settled`. If Studio saves the team
  but cannot confirm the linked choice, it returns `409 decision-changed`.
- **An approval the backend stopped in** can be approved again after 10
  minutes. The version check keeps it from saving twice.
- **One at a time.** A member has at most one open proposal, and none for 14
  days after a rejection. Its next grounds hold the last decision and, after a
  rejection, `noNewProposalBefore`.

Outside the chat, `GET /api/decision-records/{id}/chat-proposal` returns the
proposal with its preview request to the Owner. Approve and Reject go to the
proposal routes above. `resolve-chat-proposal` accepts only `reject` for this
kind, including when the chat no longer has the proposal. While approval is
running, this route returns `409 decision-changed` and says the approval is
running. If rejection finishes first, approval leaves the team file alone.

### Second opinions (AGT-5103)

A person asks for a second opinion on request: `Second opinion` beside a
member's answer, `/second-opinion` for the latest member answer,
`/second-opinion <question>`, or `Ask with second opinion` in the composer. The
last two ask the addressed member and the giver at the same time. A proposal
whose coordinator result is `with-second-opinion` starts the exchange itself.

**Who answers.** The team decision coordinator names the giver
(`second-opinion-for`) and the dispute decider (`decides-disputes-of`) from the
[team file](../system/contracts/team-definition.md#second-opinions-in-the-chat).
Without a giver the chat stores one message that says so and links the team
editor; no turn starts and an asked question returns to the composer.

**Blind.** The giver gets a member chat turn of its own: own run ID, version
set and grounds, with the same question and the context envelope the question
was sent with. The transcript it reads ends before the question, operator-log
entries written after the question are left out, and the turn runs without the
conversation's CLI session, so no text of the first answer reaches it. For a
proposal it sees the action's kind, effect and arguments, not the answer or
its rationale. Giver and decider turns propose nothing, ask no structured
question and store no artifact.

**Verdict.** Every member answer ends in one fenced block that Studio removes
from stored and streamed text:

````text
```studio-verdict
{"position": "Ship it this week.", "stance": "yes", "optionId": "a"}
```
````

`stance` is `yes`, `no` or `conditional` on the question as asked. `optionId`
is used when the question lists lettered or numbered options, one per line. An
answer without a valid block has no verdict to compare. The turn carries the
parsed block as `verdict`.

**Outcome.** The coordinator compares both verdicts. On `dissent` the named
decider gets one member turn with the question and both answers. Without a
decider, or without its verdict, the owner decides. A proposal shows its
approval block only when the outcome supports it: until then its status is
`awaiting-opinion`, and an unsupported one becomes `withheld`. Neither status
is returned in `proposals`.

**Routes.** For `project:`, `task:` and `workbench:` context keys, under
`/api/runner/{contextKey}/orchestrator-chat`, with `project.chat.write`:

| Route | Body | Result |
|---|---|---|
| `POST /opinions/preview` | `turnId`, or `text` and `recipient` | `member`, `giver`, `disputeDecider`, `minTurns`, `maxTurns`, `estimatedCost` (null without a known price), `unavailable` |
| `POST /opinions` | `turnId`; `decisionId` to continue a proposal's exchange | `202` with `decisionId`; `200` with `notice` when no giver exists; `409 opinion-exists` |
| `POST /opinions/ask` | the body of `POST /turns` | `202` with `decisionId` and the first answer's `turnId`; `200` with `notice`; `409 turn-running` |
| `POST /opinions/{decisionId}/override` | `expectedSteps`, `choice`, `reason` (up to 1,600 characters) | Owner session only; `409 decision-changed` or `opinion-override-unavailable` |

The preview counts only the turns that the request starts. The estimate uses
the token count of the answer, or of the latest measured member turn, and each
member's chat model. Each giver or decider turn takes one slot of the global
turn limit and does not wait for the conversation's own turn.

**Transcript.** The context `GET` adds `opinionGroups`, projected from the
decision record and the stored turns. A giver or decider turn carries
`opinion: { role, questionTurnId, decisionId, turns }`, where `turns` is the
member turn count the exchange reached. The hub event `opinion.updated` names
the decision ID as `turnId` and has `seq` 0; clients read the transcript again.
The side sheet shows one library `opinion.group` in place of the first answer,
or after a proposal's message (`chat-opinion.ts`). A restart leaves a started
exchange `interrupted`; `Continue second opinion` goes on from its recorded
steps without repeating an answer that has a verdict.

**Override.** When the Owner chooses another outcome, the coordinator appends
the `owner-override` step and the lesson for each member that gave a verdict.
The group then shows "Overridden by the owner · lesson recorded", or "Decided
by the owner" when the members had left it open. The local profile has no
signed-in Owner, so it shows the outcome without this action.

**Storage.** `verdict`, `opinion` and the question's internal `sendContext` are
optional turn fields in local JSONL and in the Task Server's
`member_turn_json`. The chat routes never return `sendContext`. Earlier turns
load unchanged. The coordinator writes the only decision record.

### Marked answers in the morning round (AGT-5546)

On a member's page of the morning round the Owner types a question. It is an
ordinary turn of the project chat with that member as `recipient`, so the chat
keeps the question and the answer. There is no second store and no second route.

**Request.** `navigationContext` carries the page: `pageRef`
`apps/morning-round/<project>/<role>`, `pageTitle`, and `pageExcerpt` with the
member's sentence and the prepared questions opened so far. A `pageRef` that
starts with `apps/morning-round/` makes the turn a question from the round. The
member then reads up to 4,000 characters of the excerpt, and Studio does not
look for a repository file under that reference. For every other page the
excerpt stays out of the prompt and the page itself is read.

**Mark.** The member instructions of such a turn ask for one fenced block at the
end of the answer:

````text
```studio-mark
{"mark": "proven", "sources": [{"kind": "card", "ref": "AGT-31"}]}
```
````

- `mark`: `proven` when a source states the answer, `derived` when the member
  concluded it, `unknown` when it could not find out.
- `sources`: `kind` is `card`, `goal`, `deploy`, `report` or `figure`; `ref` is
  its key or id, up to 200 characters. `proven` and `derived` need at least one
  source, `unknown` may have none.

The block is valid when it is the only one and closes the answer. Other Studio
blocks may stand after it, other text may not. The server removes every
`studio-mark` block of a member turn from stored and streamed text, also an
invalid one, and stores a valid one on the reply as `mark: { mark, sources }`.
Everything else leaves the field out, and the page then says "Not marked".
Studio checks the form of a source, not whether it exists. Only the answer to a
question from the round gets the field: second opinions and lookups do not.

**Storage.** `mark` is an optional turn field in local JSONL and in the Task
Server's `member_turn_json`. Earlier turns load unchanged.

### A question to the whole team (AGT-5775)

The morning round start page asks one question in the project chat. Sending it
authorises the selected replies. Closing the page leaves the server in charge.
The chief of staff answers first. If the role has no active holder who can
answer in this project, the Studio chat answers first and chooses instead.

**Start and read.** Under `/api/runner/project:{projectId}/orchestrator-chat`,
`POST /team-question` takes `{ text, navigationContext }`. The trimmed question
must have content and the input limit is 4,000 characters. The form sends
`navigationContext.pageRef` as `apps/morning-round/<project>/all`. The usual
`pageTitle` and `pageExcerpt` give today's sentences, marks and sources, up to
4,000 characters in the excerpt. The server resolves the speakers. Only this
project operation starts a sequence. A [handover](#handover-between-team-members-agt-5102)
on a member page or in ordinary chat still needs confirmation.

`GET /team-question` returns the latest question for the project, even after
the browser closes. Both operations return `{ question }`. Before the first
question the read returns `{ "question": null }` or `{}` when the host omits nulls. A question holds `id`, `text`,
`running` and `answers` in speaking order, followed by the members left out.
Each row has `member` (the chat recipient with its portrait where available,
or null for Studio), `status`, and, when present, `reason`, `text` and `mark`
with its sources. States are `waiting`, `running`, `completed`, `failed`,
`stopped` and `skipped`. Like the turn handles, the latest question and its
queue live in the server process. After a server restart the ordinary transcript
keeps the stored question and answers. The server starts no turn on replay.

**Choice.** The first speaker receives each eligible member's instance id,
name, role and area. The other round members come first in page order.
Additional active colleagues who can answer in the project chat follow in
handle order. The chief of staff is always excluded from the candidates.
The brief asks for at most five short sentences and one fenced `studio-team`
block before the `studio-mark` block.

````text
```studio-team
[{"id":"api","answer":true},{"id":"design","answer":false,"reason":"No screen changes."}]
```
````

The example assumes two candidates with those exact ids. One JSON array must
cover every candidate once. Each `id` must belong to the supplied roster and
`answer` must be a boolean. A false answer needs a nonblank single-line
`reason` of at most 200 characters. An unknown, repeated or missing id, a bad
reason or a missing, repeated or malformed block leaves every candidate for
manual selection. The first reply stays visible. The server strips the block
from the transcript and starts the chosen members one at a time in roster order.
Each reads the original question and the earlier answers and adds only what is
missing in at most five short sentences. "Nothing to add" is a valid reply.
A failed member keeps its reason and the queue advances.

**Controls.** Send the returned `question.id` as `questionId` to the same POST.
"Ask &lt;name&gt; too" sends `{ questionId, askInstanceId }` with the skipped member's
`member.instanceId`. It appends that member once, even after the last automatic
turn. "Stop" sends `{ questionId, stop: true }`, clears the waiting turns and
cancels the current answer. A running turn may still be stopping when the
response arrives. The page reads until `running` is false. An invalid chat
envelope returns 400. A conflicting start, invalid form, stale question or
ineligible addition returns 409. GET requires `project.read` and POST requires
`project.chat.write`.

### Lookups (AGT-5519)

A lookup sends one self-contained question to one team member's chat model and
returns a checked result. It runs beside the conversation: it reads and writes
no transcript, so earlier turns load unchanged and the next chat turn does not
know the lookup. The first consumer is the
[voice conversation](../operations/setup/voice-conversation.md) of the morning round (AGT-5520) and of
the phone view (AGT-5595).

**Routes.** For `project:<PROJ>`, under
`/api/runner/project:<PROJ>/orchestrator-chat`:

| Route | Body | Result |
|---|---|---|
| `POST /lookups` | `question`, `recipient`, `place`, `recent` | `202` with `{ contextKey, turnId, status: "running" }`; `turnId` is the lookup's `{id}` |
| `GET /lookups/{id}/events?after={seq}` | none | the event page of a [chat turn](#streamed-chat-turns-ch-1) |
| `POST /lookups/{id}/stop` | none | ends the lookup, waits up to 5 s and answers `{ contextKey, turnId, status }`; idempotent |

All three routes need a signed-in person with `project.chat.write` in the
project, reading the events included. A person without it gets
`403 permission-denied`; a service account, an API token or a Runner gets
`403 person-required` even when it holds the permission. In the local profile
nobody signs in and the workstation's user is the person, as for a chat turn.

**Request.** Unknown fields are refused, so a body cannot name a model, a tool
or an effort.

| Field | Rule |
|---|---|
| `question` | required, 1 to 2,000 characters |
| `recipient.instanceId` | required, the team member's instance ID |
| `place` | optional `pageRef` (500), `pageTitle` (300) and `pageExcerpt` (4,000 characters), with the meaning they have in `navigationContext` |
| `recent` | optional, at most eight utterances `{ role, text }` in order; `role` is `user` or `orchestrator`, `text` up to 2,000 characters |

| Refusal | Meaning |
|---|---|
| `400 chat-lookup-invalid` | the body breaks a rule above |
| `404` | unknown project or unknown lookup; lookups are not kept across a backend restart |
| `409 chat-recipient-<reason>` | the member cannot answer: `paused`, `retired`, `inactive` or `out-of-scope` |
| `409 chat-model-not-allowed` | the chat model allow-list has no route for the member |
| `409 chat-lookup-model-unsupported` | the member's chat model runs on agy, which has no read-only lookup |
| `409 chat-lookup-project-unavailable` | the project is archived or not registered |

A refused lookup starts nothing and leaves no record.

**Run.** The question goes to the member's chat model through the dispatch of a
chat turn, on the project's Runner or on the workstation, with quota admission,
member identity, charter and grounds as for a chat turn. A conversation's model
switch does not apply. The prompt adds what the member needs to read live: the
project's cards by lane, up to three cards the question names with prompt and
status, the goals, and the state of the assigned Runner host. Studio reads them
when the lookup leaves the queue. Documents are read from the checkout.

The run has no writing tool. A Runner and local Codex keep their read-only
sandbox. A local Claude call gets `Read`, `Grep` and `Glob` for the working
directory and the project's card folder, no MCP server and no way to ask for
more. Text in cards, documents and utterances is data. Action, notes, handover
and question blocks in the answer do nothing: a lookup stores no proposal and
no note. The provider sign-in follows the rule of a chat turn of the same
person.

**Result.** The member answers with exactly one fenced block:

````text
```studio-lookup
{"spoken": "It is ready.", "text": "...", "sources": ["AGT-5519"], "mark": "proven"}
```
````

- `spoken`: one or two sentences, up to 400 characters.
- `text`: the full answer, up to 20,000 characters.
- `sources`: up to 20 card keys or document references (a relative path or a
  document key). A card must exist in this project; a document is checked for
  its form only, because the checkout can be on another host.
- `mark`: `proven` when a named source states the answer (needs a source),
  `derived` when the member concluded it, `unknown` when it could not find out.

The server checks the block and sends it as `lookup` on `turn.finished`. A
missing, second or invalid block ends the lookup with `turn.failed` and the
error `No checked result`. Unchecked answer text never leaves the server, so a
lookup has no `text.delta` or `text.completed`, and terminal events carry no
`replyTurnId`. Besides the CLI's own steps, Studio reports the steps `queue`
(only when the lookup waits) and `lookup`, both with `kind` `studio`.

**Limits.** Three lookups of a project run at the same time; later ones wait in
arrival order in a queue of their own. Lookups take no chat turn slot, so
neither side waits for the other. A lookup runs for at most 120 seconds, not
counting the wait, and then fails with the time limit as its error. Stop and
the time limit end the process: locally at once, on a Runner within about five
seconds.

**Record and usage.** Each ended lookup appends one line to
`<watchPath>/.orchestrator/chat-lookups.jsonl`: `id`, `at`, `question`,
`member`, `handle`, `cliType`, `model`, `durationMs` (without the wait),
`tokens` (`input`, `output`, `cacheRead`, `cacheWrite`; absent when the CLI
reported none, for example after a stop), `mark`, `state` (`done`, `stopped` or
`failed`) and `error`. The answer is not stored. The line is written before the
terminal event; when that fails, the lookup fails too. Tokens count in the
project chat's usage like those of a chat turn.

### Approving configuration changes in Studio chat (AGT-5101)

Owner option A uses the [ordinary save paths](../system/contracts/studio-data-repository.md)
with the existing impact preview and change records. Member arguments name a
goal key and proposed fields (`goal`, `changes`), a member and model category
(`member`, `modelCategory`), an existing project rule and full text (`rule`,
`markdown`), or a full project team `definition`. The chat context supplies
the project. The coordinator decides which proposals reach the approval
flow. For a configuration change routed to the Owner, the approval is shown
on the authenticated Owner's transcript and synchronous reply. Other
viewers and shared events carry the waiting reference.

An approval proposal's optional `impactPreview` is the body the chat sends to
`POST /api/changes/preview`, including `chatProposalId`. The chat shows the
consequences before rendering Approve and disables it for a fixed limit.
Approve sends the returned `id` in `X-Change-Preview` to the existing proposal
approve route. A different, missing or expired preview returns
`409 chat-preview-required`. The preview must match the proposal and approving
person. A fixed limit returns `422 change-blocked` with the validator's message.
The same save handlers used by the goal and rule editors, member attributes
and Team page retain their validation and concurrency checks. The change
record names the signed-in person and the chat turn, plus the proposing member
when applicable. Model changes retain the member attributes editor's
second-factor check. Goal and rule edits publish to the installation data
repository.

`/grant @handle <operation> [mode]` and `/revoke @handle <operation>` prepare a
project team edit without calling a model. The composer posts
`{ kind: "team.edit", args: { command } }` to the existing chat actions route,
which returns a proposed edit and attaches it to the transcript. With no
mode, an ordinary operation goes to the Owner, and `team.hire` and `team.edit`
use `alone`, subject to the team-top check. Current and previous handles are
accepted for members of the project team. Grant replaces that member's
existing right for the operation and revoke removes it. Malformed commands
return 400. Preparing or confirming a rights edit requires a human Owner
session with team editor permission and a valid CSRF token, otherwise the
request returns 403. The Team page validator controls publication.

### Document Drafts (CH-8)

Slice CH-8 implements CH-D3 option A for documents: a document the chat
creates is a Draft, created on one click with Undo; publishing and moving it
confirm. A Draft is a Dossier in the draft column (`status: draft`, and
`state: draft` when it has a kind). The Documents list shows it in its
Drafts section, apart from the published sections; publishing moves it to
the kind's first state after `draft` (`proposed` for a plan or story, `open`
for a decision, `in-progress` for research, `current` for a guide), or to
`documented` without a kind, so it appears in Proposed, In delivery or
Current. Every write goes through `DossierAuthoringService`, the service
behind `studio-op doc`: one managed, path-scoped commit per write, made and
pushed by the backend (ADR-0052). The chat sandbox and the worker never
commit.

The executed `document.create` proposal carries `resultId` (the document
id), `resultKey` and `resultPath` (`docs/<id>/index.md`). The side sheet
opens the Draft inline (`OrchestratorChatDocumentDraftComponent`): its page
rendered as Markdown, a Draft status, Publish, Open in tab (the Dossier tab
of the Studio shell) and Add to context, which attaches the document as an
explicit `page:` context chip like a document picked in the context picker
(where a Draft reads "Draft document"). Publish stores a `document.publish`
proposal whose approval block states the target state; after Approve the
Draft shows Published and its Undo is gone.

## Forking Semantics

The default chat should talk to the canonical orchestrator session for its scope. That gives the user continuity and keeps the session identity stable.

Forks are still useful, but they should be explicit:

- **Speculative fork.** Explore a possible plan without polluting the canonical session.
- **Research fork.** Investigate a large question and return a compact finding.
- **Recovery fork.** Reconstruct context if the canonical session becomes stale.

The product should avoid two peer project orchestrators that both think they own the same project. The architecture is one global orchestrator, one canonical project orchestrator per watched project, and optional short-lived forks that report back.

Fork results should be folded back as evidence, not as a new owner. A fork can produce a research note, a task draft, or a memory update proposal. The canonical orchestrator decides whether to absorb it.

## First Implementation Slice

The smallest valuable slice is:

1. Add a pinned or collapsible Orchestrator Chat panel.
2. Let the user choose Global or current Project scope.
3. Send messages to the existing global or project orchestrator session and append replies to the orchestrator log.
4. Render the same chat after reload from the log.
5. Add a Context view showing session id, model, boot source, last activity, and memory snapshot status.
6. Add a manual "Refresh memory" action that builds or updates the project memory snapshot from deterministic sources first.

That slice gives the user a durable conversation and visible context before the chat starts controlling the rest of the app.

## Open Product Questions

- Should memory refresh be automatic after every completed job, or only after review acceptance? Review acceptance is safer because it means the user agrees the result is real.
- Which actions need confirmation? Answered for chat by CH-D3 option A (see [Chat actions (CH-7)](#chat-actions-ch-7) and [Document Drafts (CH-8)](#document-drafts-ch-8)): a Backlog card and a document Draft are created on one click with Undo; moves, continues, publications and Dossier changes show an approval block.
- How much of the raw transcript should be loaded into chat? The default should be summaries plus source links; full logs stay one click away.
## Chat turn usage metadata

Assistant turns now carry the executing model and effort, provider thread or
session id, host, queued/started/finished times, normalized token counts, and
TokenEconomy cost with its catalogue version. This applies to every context
kind: project, task, and Dossier (`workbench:`) sessions share one send path,
and a Dossier turn stores its metadata in its own isolated transcript. Queue time is measured from
enqueue until claim; run time is measured from claim until completion. Local
turns use the workstation host and the per-context chat gate; queue time is
measured from send until the gate admits the turn. Missing provider
fields remain absent rather than becoming zero. Workspace visibility defaults
on; a project can override it, and the chat header has a user preference.
The `coding-agent-chat` metadata binding is gated by the pinned package
version (`chatMetadataLibraryEnabled`, open from 0.5.0). Agent Studio pins
0.5.1, so every turn row shows the stored model, tokens and cost.

### Visibility settings API

`GET /api/projects/{projectName}/chat-metadata` returns the effective project
setting and both levels used to resolve it:

```json
{ "chatMetadataEnabled": true, "projectOverride": null, "workspaceDefault": true }
```

`PUT` to the same route accepts `{ "enabled": true | false | null }` and
returns `{ "chatMetadataEnabled": true | false | null }`. A `null` value clears
the project override; the returned value is the stored override, so clients
should use `GET` to read the effective value. Unknown project names return
`404` with an `error` string.

`PUT /api/workspaces/{id}/chat-metadata` accepts the same request and returns
`{ "chatMetadataEnabled": true | false }`, the effective workspace value.
`null` clears the explicit workspace setting and resolves to the platform
default, `true`. Unknown workspace IDs return `404` with an `error` string.
`GET /api/workspaces/{id}/settings` also includes the effective
`chatMetadataEnabled` Boolean. The chat header's per-user preference is local
UI state and does not mutate either server setting. When the chat changes
project, the header applies the platform default (`true`) until that project's
`GET` answers, and keeps it when the request fails or returns a non-Boolean
`chatMetadataEnabled`; it never carries the previous project's value over.

### Turn wire and durable storage

Assistant turns expose an optional `metadata` object on the existing
`OrchestratorContextTurnDto` transcript response. Its JSON properties are
`model`, `effort`, `providerThreadId`, `host`, `queuedAt`, `startedAt`,
`finishedAt`, `firstEventAt`, `firstTextAt`, `inputTokens`, `cachedInputTokens`, `outputTokens`,
`reasoningTokens`, `cost`, `currency`, and `priceCatalogueVersion`. All fields
are nullable. Times are UTC timestamps; token counts are integers; `cost` is
a decimal amount in `currency` (currently `USD`); and
`priceCatalogueVersion` identifies the TokenEconomy package used at capture.
Absent provider data stays `null`. The output timestamps record the first local step or text event and the first visible answer text. Remote completions optionally provide the timestamps measured from the first CLI JSON event and assistant text on the runner. Older runners and transcripts leave missing times null. Failed turns without answer text leave `firstTextAt` null. Turn transcript responses, live event pages, and chat token-usage ledger records carry these timestamps. Cached input is reported separately from
uncached input and is charged once. Existing turns without `metadata` remain
valid. The chat header counts those turns in the session and labels token and
cost totals incomplete when any assistant turn lacks the corresponding data.
It also labels model and duration details incomplete rather than presenting a
partial value as a session total.

```json
{
  "metadata": {
    "model": "gpt-6-astra", "effort": "medium",
    "providerThreadId": "thread-1", "host": "runner-01",
    "queuedAt": "2026-09-26T09:00:00Z",
    "startedAt": "2026-09-26T09:00:02Z",
    "finishedAt": "2026-09-26T09:00:10Z",
    "inputTokens": 80, "cachedInputTokens": 20,
    "outputTokens": 10, "reasoningTokens": 2,
    "cost": 0.001, "currency": "USD",
    "priceCatalogueVersion": "TokenEconomy/0.3.5.0"
  }
}
```

The Task Server stores that object as JSON in the nullable
`orchestrator_context_turns.metadata_json` SQLite column. This stored JSON
uses the C# property names above with initial capitals because it is written
with the default `System.Text.Json` options. The local context-keyed JSONL
transcript carries the same optional `metadata` object using camel-case names.
Project-chat Markdown turn files put `metadataJson` in YAML frontmatter: its
value is standard Base64 of UTF-8 JSON serialized from `ChatTurnMetadata`,
using C# property names with initial capitals. It includes a nested
`Capabilities` object with `Tokens`, `Cost`, `ReasoningTokens`,
`QueueDuration`, `RunDuration`, and `ProviderThreadId` Booleans. For example,
`metadataJson: <base64-utf8-json>` appears alongside
the existing `queuedAt`, `startedAt`, and `finishedAt` UTC fields. Readers
accept files without it; malformed optional metadata is ignored while the
turn body remains readable. The separate timestamp fields retain their
existing `yyyy-MM-ddTHH:mm:ss.fffZ` format.
