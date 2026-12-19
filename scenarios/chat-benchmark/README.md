# Chat benchmark

Run this kit on every chat or runner library release and monthly. The Stage
installation will use a dedicated benchmark project. Claude Code on the
owner's laptop is the reference. The initial local demo run establishes
the baseline; X2, X3 and scheduled Stage execution are follow-up cards.

## Fixture and scripts

X1 contains a README and an empty `site/` directory. The tracked
`site/.gitkeep` exists to preserve the directory in Git. Remove it when
materializing X1. Verify the source fixture with:

```sh
(cd scenarios/chat-benchmark/fixtures/X1 && sha256sum -c ../X1.sha256)
```

`scripts.json` is the shared conversation and check definition.

| Script | Interaction | Correctness |
| --- | --- | --- |
| CB1 | One-sentence Pomodoro prompt | HTML answer or artifact, start and pause buttons, 25-minute default |
| CB2 | Repeat CB1, request dark blue after five seconds | Delivery mode, final background, total time |
| CB3 | Alt+click Start on CB1, comment | New version, only Start changes, twice the size |
| CB4 | Request file report | HTML table with README.md and size |
| CB1s | Repeat CB1, press Stop after three seconds | Stopped status, no further output |

CB3 runs immediately after CB1. Current Studio Orchestrator chat has no
versioned artifact or click-comment surface, so it records CB3 and artifact
timing as `not supported`. Claude Code print mode also has no click-comment
surface. The Studio composer disables sends while running. CB2 records the
five-second follow-up request and sends when the composer becomes available.
The current Studio UI and Claude Code print mode therefore report
`after the end`; queue and steer interfaces can be added to the adapter when
available. If the turn ends before the Stop deadline, Stop is not measured.

The HTML checks use an offline browser with scripts disabled. They check
visible controls, the initial 25-minute label, computed background color,
and the report table. They are structural checks rather than a timer
functionality test.

## Run

Install the repository frontend dependencies and Playwright Chromium as usual.
Run from the checkout root. The local demo uses the pinned ADR-0056 seed,
registers a fresh X1 project via the application API, serves the prebuilt
frontend on an isolated port, and cleans up the stack and fixture.

```sh
scripts/agent-check.sh frontend-build
bash scenarios/chat-benchmark/local-demo.sh
```

For an existing installation, register a fresh dedicated X1 playground
workspace/project pointing at a copy of the fixture. The project must be
safe for generated pages and have an accessible chat execution route.
For authenticated Stage, export the path to an authenticated Playwright
storage-state file from that installation. Keep it outside the checkout.
Choose the same project and model settings for repeated runs.

```sh
CHAT_BENCH_BASE_URL=https://stage.example.invalid \
CHAT_BENCH_WORKSPACE='Chat Benchmark' \
CHAT_BENCH_PROJECT='Chat Benchmark X1' \
CHAT_BENCH_STORAGE_STATE=/path/to/storage-state.json \
CHAT_BENCH_VARIANT=stage-gpt \
node scenarios/chat-benchmark/studio.mjs
```

The workspace defaults to All workspaces. The project and URL are required.
The current adapter drives the Orchestrator chat side sheet. This uses the
actual composer and stop button. It polls the accepted turn's events route
and reads the reply metadata from chat history. Use a fresh project for each
Studio run so prior transcripts do not contaminate the baseline.

On the laptop, sign in to Claude Code and use the same code and fixture.
Each scenario starts in a disposable copy of X1. CB2 resumes the first
turn's Claude session.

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
target (< 1 s), correctness, CB2 delivery, and CB1 input/output tokens.
Each row links to its full receipt. Keep the run JSON and board in Git.
Screenshots and traces are local review evidence. View a trace using:

```sh
frontend/node_modules/.bin/playwright show-trace scenarios/chat-benchmark/runs/<run>/trace-CB1.zip
```

The local baseline on 19 December 2026 encountered expired provider OAuth
and subsequent quota-circuit rejection. The captured run records the failed
turns, without claiming successful response or stop latency.
