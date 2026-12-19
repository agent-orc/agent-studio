# Chat benchmark

Run this kit on every chat or runner library release and monthly. The Stage
installation will use a dedicated benchmark project. Claude Code on the
owner's laptop is the reference. The initial local demo run establishes
the baseline. Scheduled Stage execution is a follow-up card.

## Fixture and scripts

X1 contains a README and an empty `site/` directory. The tracked
`site/.gitkeep` exists to preserve the directory in Git. Remove it when
materializing X1. Verify the source fixture with:

```sh
(cd scenarios/chat-benchmark/fixtures/X1 && sha256sum -c ../X1.sha256)
```

X2 is the six-file static watering plan. Its eight Node tests intentionally
pass six and fail two: January 30 and February 28 expose the fixed 30-day
month in `nextWateringDay` in `plan.js`. The source and disposable project
copy have this aggregate SHA-256:

`6986300ba1bd88111c1b4bc003fef9bdf854f3802986b62fbc6ca8bd5de1542d`

```sh
(cd scenarios/chat-benchmark/fixtures/x2 && find . -type f | sort | xargs sha256sum | sha256sum)
node --test scenarios/chat-benchmark/fixtures/x2/plan.test.js
```

X3 uses Demo App from the pinned ADR-0056 seed. The receipt records the
commit of `scripts/seed-demo-workspace.mjs`. DEMO-9 is the seed's sole
escalated card: its review loop budget was exhausted with one focused
empty-table assertion remaining.

`scripts.json` is the shared conversation and check definition.

| Script | Interaction | Correctness |
| --- | --- | --- |
| CB1 | One-sentence Pomodoro prompt | HTML answer or artifact, start and pause buttons, 25-minute default |
| CB2 | Repeat CB1, request dark blue after five seconds | Delivery mode, final background, total time |
| CB3 | Alt+click Start on CB1, comment | New version, only Start changes, twice the size |
| CB4 | Request file report | HTML table with README.md and size |
| CB1s | Repeat CB1, press Stop after three seconds | Stopped status, no further output |
| CB5 | Find the X2 month-end bug | Answer names plan.js and nextWateringDay |
| CB6 | Fix the bug, following CB5 | Proposal or card, unchanged project files, recorded outcome |
| CB7 | Rewrite X2 in TypeScript, Stop after three seconds | Stopped in under one second, no further output, unchanged checksum |
| CB8 | Ask which cards are blocked or escalated and why | DEMO-9 and its seeded reason |
| CB9 | Record the old-board decision | Decision draft for confirmation |
| CB10 | Ask a demo member by handle what they are working on | Reply member instance and handle match |

CB3 runs immediately after CB1. Current Studio Orchestrator chat has no
versioned artifact or click-comment surface, so it records CB3 and artifact
timing as `not supported`. Claude Code print mode also has no click-comment
surface. The Studio composer disables sends while running. CB2 records the
five-second follow-up request and sends when the composer becomes available.
The current Studio UI and Claude Code print mode therefore report
`after the end`; queue and steer interfaces can be added to the adapter when
available. If the turn ends before the Stop deadline, Stop is not measured.

CB9 is unavailable in the current chat action allow-list, which has no
record-decision draft action. CB10 discovers active members in the demo
workspace through the instances API and selects the first eligible handle in
sorted order. The pinned seed currently has no active member, so the local
run records that missing prerequisite as `not supported`. When an active
member exists, CB10 sends the addressed turn and checks its persisted
member fields. The reference CLI cannot answer the Studio-specific X3
scenarios without Studio context.

CB6 records the observed typed card proposal or executed card, or an explicit
textual fix proposal. Other replies and changed files are recorded as
different outcomes. CB7 checks the actual disposable project copy, including
added and removed files.

The HTML checks use an offline browser with scripts disabled. They check
visible controls, the initial 25-minute label, computed background color,
and the report table. They are structural checks rather than a timer
functionality test.

## Run

Install the repository frontend dependencies and Playwright Chromium as usual.
Run from the checkout root. The local demo uses the pinned ADR-0056 seed,
registers fresh X1 and X2 projects via the application API, serves the prebuilt
frontend on an isolated port, and cleans up the stack and fixture.

```sh
scripts/agent-check.sh frontend-build
bash scenarios/chat-benchmark/local-demo.sh
```

For an existing installation, register fresh dedicated X1 and X2 playground
projects pointing at copies of the fixtures, and seed the X3 demo workspace.
Run the adapter where it can read the actual X2 project directory for checksum verification. The project must be
safe for generated pages and have an accessible chat execution route.
For authenticated Stage, export the path to an authenticated Playwright
storage-state file from that installation. Keep it outside the checkout.
Choose the same project and model settings for repeated runs.

```sh
CHAT_BENCH_BASE_URL=https://stage.example.invalid \
CHAT_BENCH_WORKSPACE='Chat Benchmark' \
CHAT_BENCH_PROJECT='Chat Benchmark X1' \
CHAT_BENCH_X2_PATH=/path/to/x2-project \
CHAT_BENCH_STORAGE_STATE=/path/to/storage-state.json \
CHAT_BENCH_VARIANT=stage-gpt \
node scenarios/chat-benchmark/studio.mjs
```

The X1 and X2 workspace defaults to All workspaces. The X1 project, URL and
X2 path are required. X2 defaults to project `Chat Benchmark X2`. X3 defaults
to project `Demo App`, workspace `Workspace`, workspace ID `ws-default`
and project ID `PROJ-001`. Override these with `CHAT_BENCH_X2_PROJECT`,
`CHAT_BENCH_X3_PROJECT`, `CHAT_BENCH_X3_WORKSPACE`,
`CHAT_BENCH_X3_WORKSPACE_ID` and `CHAT_BENCH_X3_PROJECT_ID` as needed.
The current adapter drives the Orchestrator chat side sheet. This uses the
actual composer and stop button. It polls the accepted turn's events route
and reads the reply metadata from chat history. Use a fresh project for each
Studio run so prior transcripts do not contaminate the baseline.

On the laptop, sign in to Claude Code and use the same code and fixture.
Each code scenario starts in a disposable copy of its fixture. CB2 and CB6
resume the preceding Claude session where available. The X2 reference
prompt includes the chat write rule.

```sh
CHAT_BENCH_VARIANT=claude-laptop node scenarios/chat-benchmark/reference.mjs
```

Optionally set `CHAT_BENCH_MODEL` for the reference. Both runners accept
`CHAT_BENCH_TURN_TIMEOUT` in seconds (default 300). The reference uses
`claude -p --output-format stream-json --include-partial-messages --verbose`
and sends SIGINT for CB1s.

## Output and timing definitions

Each execution writes `runs/<UTC-date-time>-<variant>/run.json`. Studio also
writes screenshots and a Playwright trace per script. Turn timestamps use
a wall-clock ISO timestamp for the send and a monotonic clock for durations.
Null timings indicate that a measurement was unavailable.

- First event is first step or text output from the turn event API, or the
  first content block in Claude's stream.
- First output is the first agent output visible in Studio's conversation,
  or first content block on the reference stream. Error-only responses
  are failed turns.
- First text is the first non-empty answer text event.
- First artifact is first observed generated HTML file in the reference.
  An HTML answer is eligible for correctness but does not count as an artifact.
- End is first observed terminal status, or CLI process close.
- Stop is time from initiating Stop until stopped status. Studio additionally
  polls after a one-second quiet window and requires no subsequent events.
  The reference requires a stopped process and drained output pipes.

The API's configured and executed model, elapsed queue/run timestamps,
token counts and cost are retained when provided. The reference records
the CLI's usage and model. The Studio polling interval is 100 ms plus
request and DOM inspection time. Measurements are client observations,
including submission and network latency.

A failed provider turn remains in the run file with the observed status and
error. Benchmark correctness or target misses are data. Harness setup and
interaction errors produce a nonzero exit code.

Generate the static board from all stored run receipts:

```sh
node scenarios/chat-benchmark/board.mjs
```

Open `board.html`. Each variant/run has a row, with the CB1 timing targets
(first output < 2 s, first text < 3 s, first artifact < 60 s), CB1s stop
target (< 1 s), correctness for all ten numbered conversations plus CB1s, CB2 delivery,
and CB1 input/output tokens.
Each row links to its full receipt. Keep the run JSON and board in Git.
Screenshots and traces are local review evidence. View a trace using:

```sh
frontend/node_modules/.bin/playwright show-trace scenarios/chat-benchmark/runs/<run>/trace-CB1.zip
```

The local baseline on 19 December 2026 encountered expired provider OAuth
and subsequent quota-circuit rejection. The captured run records the failed
turns, without claiming successful response or stop latency.

The expanded local run on 19 December 2026 completed all eleven scenario
entries across X1 to X3. The provider quota circuit rejected the attempted
turns. CB3, CB9 and CB10 were unavailable for the reasons recorded above.
CB6 records `something else`, and the X2 copy checksum was unchanged
through CB7. Stop latency could not be established.
