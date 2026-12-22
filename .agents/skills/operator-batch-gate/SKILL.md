---
name: operator-batch-gate
description: Operator runbooks 2 to 5 - base-verdict quarantine, stuck batch flight, lost pending push and unreadable batch record.
trigger: user
mutates_code: false
mutates_queue: true
---

# Skill: Operator runbooks: batch gate

Operator runbooks 2 to 5: base-verdict quarantine, stuck batch flight, lost pending push and unreadable batch record. Read the [operator core](../operator/SKILL.md) first; it holds when to invoke, the package overview and the watch loop.

## Runbooks

Each runbook starts with a read, acts with the smallest operation, and ends
with a log entry. Use `--json` when you parse the output: stdout is then
exactly one JSON document, on success and on failure, and notes go to stderr.
Send a large `put` or `post` body with `--body-file FILE` or `-` (stdin), not
as an argument. In Git Bash, write API paths without the leading slash
(`studio-op get api/clients`).

### 2. Base-verdict quarantine

The integration branch itself is red, so the batch gate holds batches.

1. `studio-op triage --json`. A flight paused with `phaseReason`
   `integration-branch-red`, or members whose `nextOperation.reason` is
   `integration-branch-red`, means the durable base verdict for that base SHA
   is red. The members are not at fault.
2. Do not send rounds to the members and do not eject them to get around the
   pause: the base stays red for every gate.
3. When the base verdict is provisional (a collided or loaded run), Studio runs
   the base again on its own. Wait one planning cycle and read triage again.
4. When it stays red, create one repair card for the base with the failing
   test names from the batch report:
   `studio-op create --ready --project <project> --title "Repair red integration branch: <test>" --prompt-file <file>`.
   When the failing test is a known flaky test, the card quarantines it: it
   adds an entry with the test name, the owning card and an `expiresOn` date to
   the project's `.agent-studio/test-quarantine.json`. The gate then ignores
   that test's failures until the expiry and still names them in its report.
   Otherwise the card fixes the base. Either way the change is a card; you never
   edit the repository or the quarantine file yourself.
5. The held batches reconstruct once the base SHA moves. Read triage again
   after the repair card integrates.
6. `studio-op log append --kind decided --project <project> --text "Base <sha> red; batches held; repair card <key>." --card <key>`

### 3. Stuck batch flight

A batch flight does not move, or a red batch isolates for a long time.

1. `studio-op triage --json`. For each member read `nextOperation`:
   `eject` (isolation active), `wait` with its `reason`, or `close-now`
   (the planner waits for size or deadline).
2. During isolation, eject is the only member action:
   `studio-op eject <card> --project <project>`. Eject a member only when its
   own delivery is the reason it cannot finish (for example a card the Owner
   withdrew), not to hurry the batch.
3. A member proven red returns to its agent with the gate evidence on its own;
   do not continue it while isolation still holds it (exit 11).
4. `studio-op` has no close-now command: a forming batch closes on its own
   size or deadline. When triage proposes `close-now` and waiting costs more
   than it saves, log the proposal for the Owner.
5. `studio-op log append --kind did --project <project> --text "Ejected <card> from flight <batch>: <reason>." --card <card>`

### 4. Lost pending push

A gated merge waits to reach origin, and nothing else integrates meanwhile.

1. `studio-op triage --json`. `pendingPushes[]` lists `jobId`, `approvedSha`,
   `ageMinutes` and `overdue` (older than `BatchGate:PendingPushAlertMinutes`).
2. Do not restart or deploy while a push is pending:
   `studio-op preflight restart` names it as `pending-push`.
3. The pending marker is a durable recovery job: Studio re-drives the push on
   each planning tick and at start, and clears markers already on origin,
   superseded or rolled back. Wait one more tick and read triage again.
4. When it stays overdue, log what you see and hand it to the Owner; a push to
   origin is a platform-owned Git step, never yours.
5. `studio-op log append --kind handoff --project <project> --text "Push of <job> (<sha>) pending <n> min; restart blocked." --card <job>`

### 5. Unreadable batch record

The batch store could not read one manifest, state or run record, for example
one an older or newer binary wrote. Studio quarantines that record; every other
batch keeps recovering, planning and publishing.

1. Read the event reason, or `quarantined[]` of
   `GET /api/projects/<project>/batch-gate/state`: batch id, project, `kind`,
   `file`, `error` and `nextStep`.
2. Do not edit, move or delete the file yourself: the batch store is
   installation state. A manifest or state record keeps that batch out of
   recovery and the batch panel; a run record hides only that run.
3. Hand the record to the Owner with its `nextStep`. Once the file reads again
   or is gone, the next pilot tick clears the event.
4. `studio-op log append --kind handoff --project <project> --text "Batch <id> <kind> record unreadable: <file>: <error>."`
