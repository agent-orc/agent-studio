# Isolated worktree test stack (dynamic ports)

> Bring up a task worktree's **own** backend (and optionally frontend) on
> **dynamic free ports**, run real integration / E2E tests against it, then tear
> it down. Companion to [concepts/parallel-task-execution.md](../../concepts/parallel-task-execution.md)
> and the run-outcome / test-quality-gate contract in
> [contracts/run-outcome.md](../../system/contracts/run-outcome.md).

## Why

The long-lived stacks own fixed ports: stable on backend `:5031` / frontend
`:4011`, dev on `:5030` / `:4010`. A task running inside a `git worktree`
therefore cannot bind those ports to stand up its own backend for tests, and two
parallel worktree runs would fight over them. That blocks a real test gate (a
suite against a living backend) for worktree runs.

The worktree test stack solves this by:

- allocating **free ephemeral ports** (no fixed `:5031`/`:4011` conflict),
- booting the backend against an **isolated temp workspace** so it can never
  become a second pickup driver on the shared workspace,
- handing the ports to tests via well-known env vars (`BACKEND_PORT`,
  `FRONTEND_PORT`, `PW_BASE_URL`, `PW_BACKEND_URL`),
- tearing everything down cleanly afterwards.

Because each worktree allocates its own ports and its own temp workspace,
**parallel worktree runs do not collide.**

## Usage

### Quick frontend check

From the repository root with frontend dependencies and Playwright Chromium installed,
set `QUICK_OUTPUT_DIR` to an existing empty directory. Use a fresh directory for each run.

```sh
export QUICK_OUTPUT_DIR="$(mktemp -d)"
bash scripts/quick-check.sh
```

The command runs the Studio build (`build`), template lint (`templates`) and a
mocked Chromium check (`pages`) in order. It serves the build on loopback,
uses intercepted API responses and deploys nothing. Each page must show its
main content, fit the window horizontally and load without console errors,
uncaught exceptions or failed scripts or stylesheets.

On success (exit 0), the directory contains three outputs.

- `site/` contains the browser build served during the check.
- `pages/` contains six viewport screenshots named `<page>-<width>.png`.
  The task board (`board`), task detail (`card`) and project Deploy view
  (`project`) each run at 1440 x 900 and 390 x 844.
- `result.json` contains a `steps` array in execution order. Each entry has
  `name`, `result` (`passed` or `failed`) and `durationMs` (elapsed milliseconds).
  `buildMode` is `normal`, or `warm` when `QUICK_WARM_DIR` named a ready
  [warm copy](../remote-hosts.md#warm-copy-of-the-interface-for-quick-checks-agt-5573).

An invalid or missing directory exits 2 before the build. The first failed
step stops the check with exit 1 and prints `quick-check failed: <step>`.
The report includes attempted steps through the failure. Any PNGs already
captured stay in `pages/`.

### Routine task verification

From the worktree root, pass the spec path relative to `frontend/`.

```sh
scripts/agent-check.sh frontend-e2e e2e/system/base-product-start.spec.ts
```

The check calls `npm run e2e` with that path. Its prebuilt runner allocates
fresh ports and an isolated workspace, then sets `PW_BASE_URL` to its frontend
for browser navigation and `PW_BACKEND_URL` to its backend for REST calls.
It replaces any previously exported URLs. With no spec or other arguments,
`npm run e2e` runs the full profile matrix by default.

The test server works on a copy without a remote.
`scripts/serve-prebuilt-backend.sh` clones the worktree with `git clone --shared`
into `PW_E2E_CHECKOUT`, checks out the same commit, removes `origin` and keeps
the local branches `develop` and `main`. The server therefore never fetches from
GitHub and never writes into the repository of the host. A spec that needs
published refs calls `addCheckoutOrigin` from
`frontend/e2e/helpers/checkout-origin.ts`, which adds a bare repository inside
`PW_E2E_WORKSPACE` as `origin`. Never point the copy at a real remote.

### Test a manually prepared stack

To inspect a specific workspace in the browser, start the manual stack with
a frontend from the worktree root.

```sh
bash scripts/worktree-test-stack.sh up --with-frontend
```

Once the stack is ready, load its exported URLs and run `e2e:external`.
This package script calls Playwright directly.

```sh
(
  . .worktree-test-stack/stack.env &&
    npm --prefix frontend run e2e:external -- e2e/system/probe-mainpage-health.spec.ts
)
```

The browser uses `PW_BASE_URL=http://127.0.0.1:$FRONTEND_PORT` and the REST
helper uses `PW_BACKEND_URL=http://127.0.0.1:$BACKEND_PORT`. For REST-only
work, omit `--with-frontend` at startup. The stack then exports the backend
URL for both targets.

Stop the stack when you finish inspecting it.

```sh
bash scripts/worktree-test-stack.sh down
```

## What the env file exports

| Var | Meaning | Consumed by |
|---|---|---|
| `BACKEND_PORT` | dynamic backend port | `frontend/proxy.dynamic.cjs` |
| `FRONTEND_PORT` | dynamic frontend port (only with `--with-frontend`) | your runner |
| `BACKEND_URL` / `PW_BACKEND_URL` | `http://127.0.0.1:$BACKEND_PORT` | `frontend/e2e/helpers/api.ts` |
| `PW_BASE_URL` | frontend URL if served, else the backend URL | `frontend/playwright.config.ts` |
| `TaskRepository` | isolated temp workspace the backend runs against | the backend |

## How the pieces fit

- **`scripts/find-free-port.mjs`** - robust OS-assigned free-port allocator
  (binds to port `0`, reserves N distinct ports at once). `--self-test` asserts
  it works.
- **`frontend/proxy.dynamic.cjs`** - Angular dev-server proxy that reads
  `BACKEND_PORT` from the environment instead of hard-coding `:5030`/`:5031`.
- **`api.sh` worktree mode** - `ATP_WORKTREE_TEST_BACKEND=1` lets a non-stable
  checkout boot a backend on a dynamic port, but **only** when `TaskRepository`
  points at an isolated workspace. This keeps the ADR-0044 dev-backend boot gate
  intact: the dev/worktree checkout still cannot silently start a second pickup
  driver on the shared workspace.
- **`scripts/worktree-test-stack.sh`** - the lifecycle orchestrator that wires
  all of the above together (`up` / `down` / `env` / `status`).

## Safety invariants

- The backend always runs against a **unique temp `TaskRepository`** (empty =>
  no projects => inert pickup loop). The shared workspace is never touched.
- `api.sh` **refuses** `ATP_WORKTREE_TEST_BACKEND=1` without an isolated
  `TaskRepository`, mirroring the in-process xunit isolation guard in
  `backend/Program.cs`.
- `api.sh` stores PID and log files under `.api.<port>.*`. Starting or stopping
  one port leaves another stack's control files and log rotations intact.
- If the worktree carries a `backend/appsettings.Local.json` (whose `WatchPaths`
  could pull in shared projects), `up` refuses unless
  `ATP_WORKTREE_TEST_ALLOW_LOCAL_CONFIG=1` is set as an explicit acknowledgement.
- `down` only removes a workspace path that matches `*atp-worktree-test-*`.
- Quota probes are off (AGT-3593). With `ATP_WORKTREE_TEST_BACKEND=1`, the
  `public-demo-readonly` profile, or `Quota:Mode=demo`, `QuotaService` never
  spawns the host's CLIs and never reads a quota cache file. It serves the
  pinned demo snapshot from `DemoQuotaSnapshots`, so captures show the footer
  quota without exposing the runner host's real subscription usage. Each
  window resets on a fixed schedule seeded by `Quota:DemoAnchorUtc` (default
  `2026-01-05T00:00:00Z`); its used percentage climbs linearly from zero after
  each reset, read on a 5-minute probe tick. The backend backfills seven days
  of hourly readings into the quota history on start and appends one reading
  per tick, so quota history, Card analysis quota windows and burn forecasts
  work in the demo, owner-day and worktree test stacks (AGT-3794-F15). The
  `fixture-empty` mode serves no windows and writes no history.

## Verifying

```sh
bash scripts/worktree-test-stack.test.sh   # port allocator, proxy, api.sh guards
bash scripts/api-port-files.test.sh        # independent PID and log files per port
bash scripts/serve-prebuilt-backend.test.sh # private checkout copy without a remote
```

The script exercises the parts that don't require a .NET build. The full
boot/teardown round-trip is exercised by running `up` then `down` directly.

## Not yet wired

This is the **capability** (scripts + dynamic proxy + isolated backend). Auto-
invoking it from the run pipeline so every worktree task run gets a live test
backend by default is a follow-up slice on
[concepts/parallel-task-execution.md](../../concepts/parallel-task-execution.md);
it is intentionally out of scope here.
