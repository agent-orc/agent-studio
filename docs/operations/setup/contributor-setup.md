# Contributor setup

This is the source-build workflow for contributors who need to edit, test, or
debug Agent Studio itself. It is not a product installation path. Product users
follow the recommended path for their situation in the
[setup guide](./README.md#choose-your-path).

The commands are POSIX `sh`/bash. They run in a normal shell on Linux and in
Git Bash on Windows, never in PowerShell. `api.sh` has Linux and Windows
branches; Linux runner hosts drive it through `scripts/worktree-test-stack.sh`
and the Playwright stack. This page was last reconciled with the UI and
scripts of `develop` on 2026-11-09.

## 1. Prerequisites

| Requirement | Check | Notes |
|---|---|---|
| Linux or Windows | - | Linux (x64) or Windows. No Docker and no root are needed for this seat. |
| bash | `bash --version` | Any bash on Linux. On Windows use Git Bash, which ships with [Git for Windows](https://git-scm.com/download/win). Agents and the repo's own scripts never use PowerShell for these tasks - see [AGENTS.md](../../../AGENTS.md) "Agent shell policy". `api.ps1` exists for manual, human, interactive use only. |
| .NET SDK 10 | `dotnet --version` -> `10.x` | Backend is `backend/OrchestratorApi.csproj`. |
| Node.js 22 | `node --version` -> `v22.x` | Pinned in CI ([.github/workflows/release.yml](../../../.github/workflows/release.yml)). A newer LTS will often work but isn't the tested baseline. |
| Corepack | `corepack --version` | Runs the npm version declared by `frontend/package.json`. |
| Claude Code CLI | `claude --version` | `npm install -g @anthropic-ai/claude-code`. See "Claude Code login" below - this step has a real gotcha. |
| Codex / Copilot / Gemini CLI (optional) | - | Only needed if you plan to run tasks through that CLI. Full install + quirks per CLI: [onboard-an-agent-cli.md](./onboard-an-agent-cli.md) (includes the load-bearing **Codex-on-Windows sandbox** setting). |

### Claude Code login and onboarding (read this before your first run)

```sh
claude
```

Run `claude` once, interactively, in any folder. Log in when prompted, and then **click all the way through the first-run screens** (folder-trust prompt, theme picker, any "try the new renderer" upsell) until you reach the normal `? for shortcuts` prompt. Don't just Ctrl-C out once you're logged in.

Why this matters: the backend's quota probe drives `claude` headlessly and sends `/usage` to read your plan and quota. If the CLI is still sitting on the onboarding wizard the first time the probe runs, `/usage` never reaches the ready prompt and the probe comes back empty. The backend log will say:

```
Claude /usage probe returned 0 windows because the CLI is stuck on a first-run onboarding /
feature-upsell wizard (theme picker or a "Try the new ..." dialog) ...
```

Fix: finish the onboarding wizard once by running `claude` interactively yourself, exactly as above. See [ClaudeQuotaProbe.cs](../../../backend/Features/Cli/Quota/ClaudeQuotaProbe.cs) for the detection logic if you want the details.

## 2. Build and start the development checkout

### 2.1 Clone this repository

```sh
git clone https://github.com/agent-orc/agent-studio.git agent-orchestrator
```

The frontend resolves `coding-agent-chat` from the npm registry. A neighbouring
chat repository is not part of the normal contributor setup.

### 2.2 Backend config

```sh
cd agent-orchestrator/backend
cp appsettings.Local.json.example appsettings.Local.json
```

Edit `appsettings.Local.json` (gitignored, per-checkout) and set at least:

- **`TaskRepository`** - the workspace root where job folders and the project/workspace registry live (`<TaskRepository>/projects/...`, `<TaskRepository>/.metadata/{workspaces,projects}.json`). Point it at an empty folder you own, e.g. `/home/<you>/agent-orchestrator-workspace` or `C:\\Projects\\agent-orchestrator-workspace`.
- **`WatchPaths`** - leave it `[]`. It's a bootstrap-only discovery list (ADR-0042); you add your first real project after boot with the in-app dialog, not by hand-editing this file (see step 3).
- **`Environment.IsDev`** - set it to `false` (or delete the whole `Environment` block). This both turns off the orange "DEV" UI markers and matters functionally: the runner's pickup role infers from this flag when `Runner.Role` isn't set explicitly (`true` -> `test-subject`, which *disables* auto-pickup; anything else -> `orchestrator`, which runs it). You want `orchestrator` for a normal instance.
- Delete the `Runner`, `DevTools`, and `//TaskRepository.dev-vs-stable` blocks entirely. Those exist for the maintainers' own **dev + stable** side-by-side setup (see "Reference: dev + stable" below) and aren't needed for a single instance.

### 2.3 Frontend install

```sh
cd ../frontend   # agent-orchestrator/frontend
corepack npm ci
```

Use `corepack npm ci` so the source checkout matches the committed lock file
with npm 11.21.1. Generate `frontend/package-lock.json` with
`corepack npm install` from `frontend/`. Repository automation uses
`scripts/npm-frontend.sh` to select this version even when the host's default
`npm` is older.

### 2.4 Start the backend

```sh
cd ../         # agent-orchestrator/
ATP_ALLOW_DEV_BACKEND=1 ./api.sh start
```

The `ATP_ALLOW_DEV_BACKEND=1` flag is required. `api.sh` refuses to boot a checkout whose folder name doesn't end in `-stable` unless you pass it, or unless a Playwright fixture set `ATP_DEV_BACKEND_FROM_FIXTURE=1` (ADR-0044 - this gate exists to stop the maintainers' own `-dev` checkout from becoming a second, competing auto-pickup driver next to their always-on `-stable` seat). For a single, standalone instance this gate has nothing to protect you from; it's just a one-time acknowledgement.

```sh
./api.sh status     # confirm "running and healthy"
```

Other commands: `./api.sh stop`, `./api.sh restart`. Backend listens on `http://127.0.0.1:5030` by default (IPv4 loopback only; spell API URLs `127.0.0.1`, see [localhost-ipv6-connect-delay](../common-problems/localhost-ipv6-connect-delay/README.md)) (`PORT` env var overrides it; `api.sh` pins the default to 5031 automatically if your folder name ends in `-stable`, and refuses a mismatched inherited `PORT` unless you set `API_PORT_OVERRIDE=1`).

Each of those commands verifies its own outcome rather than reporting one, because a health check on its own cannot tell a new backend from an old one that never died (AGT-2678):

- `stop` terminates the port listener **and** every `OrchestratorApi` process belonging to that checkout, including an orphan that outlived its launcher, then proves the port is free. If anything survives, it names the PID and exits non-zero instead of printing "API stopped".
- `start` refuses to run when the port is owned by a process it did not launch, and only claims success once the process answering `/healthz` is provably the one it just started. `dotnet run` hands the port to a child, so the launcher PID and the listener PID differ by design; both are tracked.
- `restart` asserts that the PID *and* the process start time changed. A restart that leaves the previous process serving fails.

The sweep is scoped to one checkout and one port: a sibling checkout's backend, and a `dotnet test` run from your own checkout, are never touched. `bash tools/api-restart-selfcheck.sh` proves all of this in about a minute without needing a .NET build; add `--live <checkout>` to prove it against a running backend instead.


### Start a remotely built backend without a local build

A machine reserved for orchestration can run a published backend with the same
process ownership and restart checks:

```sh
API_REQUIRE_PREBUILT=1 \
API_PREBUILT_DIR=backend/bin/remote-publish/<commit> ./api.sh restart
```

The deployer installs the complete published directory beneath this checkout's
`backend/bin/`, verifies its transport checksum, and supplies a `RELEASE-SHA`
file containing the full source commit. Required nonempty runtime files are
`OrchestratorApi.dll`, `OrchestratorApi.deps.json`, and
`OrchestratorApi.runtimeconfig.json`. The launcher resolves symlinks, rejects
paths outside that location, and requires `RELEASE-SHA` to equal checkout `HEAD`.
An included `build-manifest.json` must identify the same commit. Explicit
`Release__BuildManifestPath` or `ATP_BUILD_MANIFEST` overrides are validated too;
a missing override or a different commit refuses startup.

This mode runs `dotnet OrchestratorApi.dll` with the checkout's `backend/`
working directory and content root, preserving local configuration and relative
paths. It never falls back to restore or build. `API_REQUIRE_PREBUILT=1` also
refuses an unset `API_PREBUILT_DIR`, so an omitted artifact cannot silently
reactivate source builds. Failures are named `api-prebuilt-required`,
`api-prebuilt-invalid`, or `api-prebuilt-sha-mismatch`. Restart validates the
replacement before stopping the current process. Node.js validates the metadata;
the backend itself needs the matching .NET runtime.

Run build, publish, and the [shell contract tests](../../../scripts/api-prebuilt-start.test.sh)
on the remote build host. The source-build mode remains available only when
neither prebuilt variable requires an artifact. Outer launchers must persist
`API_REQUIRE_PREBUILT=1` and pass the tested artifact on every start. An older
updater that invokes `npm install`, `ng serve`, or an unconditional `dotnet run`
does not satisfy a remote-only build policy.

### 2.5 Start the frontend

```sh
npm start --prefix frontend
```

(or the VS Code task "Frontend: Start"). Serves on `http://localhost:4010`, proxying `/api` and `/hubs` to the backend on `:5030` (`frontend/proxy.conf.json`). Open it in a browser - you should see the board, empty, with no projects yet.

Startup skips lint. Run `npm --prefix frontend run lint` to check the frontend.
For a build, template lint and six browser captures, use the
[quick frontend check](./worktree-test-stack.md#quick-frontend-check).

### 2.6 Optional: the self-update service

Only needed if you want the in-app Update Center to work. `./update-service.sh start` runs a small standalone process on loopback port 5039 that survives backend restarts during an update. Set `window.__AGENT_STUDIO_UPDATE_SERVICE_URL__` to its reachable URL in the frontend configuration to enable polling; without this setting, the frontend makes no update-service requests. Its first start writes the trigger token to `update-service/.update-token`; the backend hands it to the Update Center. Token, allowed origins and settings: [update-service.md](./update-service.md).

## 3. Onboard your first project

Recommended: the in-app **Create a project** dialog, not hand-editing config files.

1. Open **Workspace settings > Workspaces** and choose **Add project** on the
   workspace row. Create a workspace first with **+ New workspace** if there is
   none. The first-run checklist's **Create project** button opens the same
   dialog.
2. Under **Identity**, enter the display name (the short code is derived and
   editable). Under **Code location**, set **Repository checkout path** to the
   target project's Git checkout and, if the CLI should start elsewhere,
   **Working directory**. Under **Default coding agent**, pick the CLI and
   model.
3. Under **Execution location**, choose the **Execution runner**. The
   checkout tells the agent where the source is; it does not provide a coding
   executor. When local coding is disabled, the orchestrator is listed as
   **Local (board and orchestration only)** and the dialog requires a runner
   for a project with a checkout. If no host is listed, start one next to the
   source checkout in **Workspace Settings > Execution Hosts > Set up agent
   host** ([host walkthrough](./linux-runner-host.md#product-onboarding-from-execution-hosts),
   or [workstation-runner-host.md](./workstation-runner-host.md)), give it
   access to the project's Git origin and the Task Server, then select it.
4. Choose **Create project**. This calls `POST /api/projects` and provisions
   the project's task store immediately - **no backend restart needed.**

This is the current, working path (`RegistryEndpoints.cs`, ADR-0042/ADR-0046). Note on scope: the persistent **Orchestrator Chat** side panel (the chat window docked to a project) is great for asking the orchestrator questions about a project once it's onboarded, but it cannot create a project registration for you today - that capability is still on the roadmap (see [orchestrator-chat.md](../../concepts/orchestrator-chat.md)). Use the dialog above for the actual creation step.

Two cases the dialog doesn't cover, still documented in [onboard-a-project.md](./onboard-a-project.md):

- **Legacy `WatchPaths` bootstrap** (kept for reference / scripted setups) - editing `appsettings.Local.json` directly and restarting.
- **Repo root differs from the CLI working directory** (monorepo, app nested under a parent repo) - set `RepositoryPath` via `PUT /api/projects/{id}` after creating the project, so Git status/diff/commits resolve from the right folder.

That's the whole onboarding step: **register the project, and (if you want the project wiki) enable a wiki-writing pipeline step.** There is no separate "bootstrap the wiki" action and no "not-onboarded" state to clear. Each wiki-writing step (`post-wiki-maintenance`, `post-wiki-learnings`, `post-agents-wiki-sync`) *self-provisions* its own home under the project's `docs/` (`common-problems/`, `learnings/`, `concepts/designated-topics/`) the first time it runs, idempotently and without overwriting existing content. Details: [onboard-a-project.md](./onboard-a-project.md).

### Onboarding checklist: registry + working directory + build profile belong together

Three things describe one project and should be decided in the same sitting. Skipping the third is the trap that broke a real onboarding (a fresh repo escalated its review because the gate ran a Studio-specific build command that did not exist there - AGT-1919 / TE-2):

1. **Registry entry** - the project registration itself (`POST /api/projects`). Without it there is no board column.
2. **Working directory** (`rootPath`, and `RepositoryPath` when the repo root differs from the CLI working dir) - where the source is and where Git status/diff resolve. A coding runner needs its own checkout or access to the Git origin.
3. **Build profile / verify gate** - *how this project is verified*. You usually get this for free: the deterministic build/test gate (`post-build-test-gate`) **derives** its verify commands from the repo layout, so there is nothing to configure for a conventional stack:
   - a `.sln`, `.slnx`, or `.csproj` at the **repo root** -> bare `dotnet build` + `dotnet test` (auto-discovery, no hardcoded project path);
   - a `package.json` (repo root or one level down, e.g. `frontend/`) -> `npm run build` / `npm test` / `npm run lint`, but only for the scripts that manifest actually declares;
   - a repo with both -> both.

   Gates run in disposable workspaces and prepare dependencies before the
   derived commands: root .NET entry points receive `dotnet restore`, and each
   selected Node package directory receives `npm ci` with a shared cache outside
   the workspace. An explicit profile `installCmd` replaces that automatic
   preparation. Profile install, build, and test commands all run through
   `bash -lc`, matching profile validation on Windows and Unix hosts. A failed
   command's durable gate reason includes a bounded stderr/stdout excerpt; the
   complete streams remain in its gate log.

   If nothing is derivable (no `.agent-studio/project.yml`, no build profile,
   no root solution/project, no usable npm scripts), the gate records
   `NotApplicable` with reason `no verify commands derivable`; the board, task
   detail, and timeline render the neutral `No build/test defined` state. This
   is distinct from `Skipped`, which means a required gate did not reach a
   verdict and remains an attention state.

   AGT-3428 rule: a delivery merges only when a check verified it, or when the
   repository declares on purpose that it has none. A valid
   `.agent-studio/project.yml` whose `build`, `test` and `lint` lists are empty
   is that declaration (gate reason `the project definition declares no verify
   commands`) and merges. Without any definition, the merge is refused with the
   typed code `verify-definition-missing`, never `build-gate-failed`, so the
   gate failure router does not classify it. The message names the missing
   file and shows a minimal example for the detected stack. The same message
   appears in Project Settings, as a mandatory prompt-enrichment block
   (`verify-definition-missing`) at the start of a coding run, and in the
   Remote Review plan (`verifyDefinitionMissing`, skipped `build-tests`
   aspect), which sends the card to Human Review instead of integrating it.
   Docs-only deliveries keep their light gate, and a develop merge that no
   gate applies to stays ungated as before; the pre-main gate refuses it at
   promotion. When your
   project needs a non-conventional command (a `make` target, a monorepo build,
   a nested solution), declare an explicit **build profile** with `PUT
   /api/projects/{project}/build-profile` (`buildCmds` / `testCmds`); those
   commands are the override and take precedence over the derivation. See
   [onboard-a-project.md](./onboard-a-project.md) for the build-profile fields.
   Project Settings can also detect the checkout stack and preview a schema 2
   `.agent-studio/project.yml`, its prepare script, and the build, test, and lint
   commands before creating a proposal card to add the files to the repository.

### Declare repository checks

When discovery cannot derive checks, commit `.agent-studio/project.yml` and
the executable `.agent-studio/prepare` script. This is the minimal custom
definition; create the named test script and make it run real checks:

```yaml
schemaVersion: 1
stack: [custom]
commands:
  prepare: .agent-studio/prepare
  test:
    - ./scripts/test.sh
```

The prepare script starts with `#!/bin/sh` and `set -eu`. For a different
stack, use the same YAML and substitute the stack and test command below:

| Stack | `stack` | Test list entry | Prepare script setup |
|---|---|---|---|
| .NET | `[dotnet]` | `dotnet test App.sln --no-build` | `dotnet restore App.sln`; add `commands.build: [dotnet build App.sln]` |
| Node built-in runner | `[node]` | `node --test` | `npm ci` |
| Jest or Vitest | `[node]` | `npm test` | `npm ci` |
| Python | `[python]` | `python -m pytest` | `python -m pip install -e .` |
| Go | `[go]` | `go test ./...` | `go mod download` |
| Make | `[make]` | `make test` | Install what the Makefile requires, if anything. |

Review accepts a successful test command exit as evidence even without a
parsed summary. See [accepted test output and stack examples](./onboard-a-project.md#test-command-output-in-review)
for the recognized .NET, TAP, Jest, and Vitest summaries and successful
exit-status evidence for pytest, Go, Make, and custom scripts.

## 4. Run your first task

Full walkthrough, with screenshots of the current UI: [your-first-task.md](./your-first-task.md). Short version:

1. Commit `.agent-studio/project.yml` and its executable `.agent-studio/prepare` to the target repository. Without a definition or derivable build commands, Project Settings shows "No verify commands defined" and Studio refuses to merge the delivery.
2. In Project Settings, on the **Execution location** card, select a connected runner host with a checkout of the source and set **Pickup mode** to **Auto** ("Ready tasks are offered automatically."). **Manual** admits only explicit starts; **Paused** holds pickup and keeps the location. Execution location and pickup mode are separate settings; a local path on the orchestrator alone cannot run coding tasks when local coding is disabled.
3. Choose **Add task**, write a small read-then-write prompt (the "Project overview" pattern in that doc), and queue it in **Ready**.
4. Watch the card move **Ready -> In Progress -> Post Processing -> Human review**. The Activity Log streams the CLI's tool calls live; the detail panel shows a live `git diff` once the agent starts writing.
5. Open the card in **Human review**, read the **Result** tab, and choose **Accept**. The card moves to **Accepted**.

Logs and evidence live in the job folder: `logs/cli-output.log` (raw CLI stdout/stderr) and `results/` (screenshots and other evidence the run produced).

Scripting task creation instead of clicking through the dialog: the Task API skill ([.agents/skills/task-api/SKILL.md](../../../.agents/skills/task-api/SKILL.md)) is the canonical, agent-neutral reference - read it before writing any script that creates or moves tasks; it covers the `watchPath` vs `rootPath` mixup that trips up everyone once.

## 5. Troubleshooting quick list

| Symptom | Cause | Fix |
|---|---|---|
| `./api.sh start` refuses with "refusing to start the dev backend" | ADR-0044 policy gate (see step 2.4) | `ATP_ALLOW_DEV_BACKEND=1 ./api.sh start` |
| Claude quota panel is empty / plan shows unknown | Claude CLI never finished its first-run onboarding wizard | Run `claude` interactively once and click through to the ready prompt; see step 1. Full detail: [troubleshooting.md](./troubleshooting.md#claude-quota-panel-is-empty--plan-shows-unknown). |
| `npm ci` fails while resolving `coding-agent-chat` | The npm registry is unavailable or the lock file and manifest have drifted | Restore registry access and verify `frontend/package.json` and `frontend/package-lock.json` agree. Do not add a relative `file:` dependency as a workaround. |
| `claude` / `gemini` command is missing or broken on Windows after an interrupted npm update | Half-completed npm install left orphan shim files or a stub binary | `bash tools/check-cli-shims.sh` - self-heals and re-verifies with `claude --version`. |
| Port 5030 / 4010 (or 5031 / 4011) already in use | A previous `dotnet run` or `ng serve` is still listening | `./api.sh stop` (sweeps the port owner and this checkout's backend processes, not just the tracked PID); for the frontend, stop the other `ng serve` or pass `--port <n>`. |
| A pickup mode change returns `409` "has no RootPath configured" or `404` "Unknown project" | The project has no working directory, so no local runner exists, or the name is wrong | Set **Working directory** in Project Settings, or use the exact project name. Full detail: [troubleshooting.md](./troubleshooting.md#a-pickup-mode-change-is-refused). |
| Ready tasks wait and the Execution location card says "Local coding is disabled on this orchestrator" | The project runs on **Local (board and orchestration only)**; the orchestrator does not run coding tasks itself | Select an execution host in Project Settings > Execution location. |

For anything not on this short list, the full FAQ is [troubleshooting.md](./troubleshooting.md), and CLI-specific quirks (Codex's Windows sandbox setting, Copilot's auth, Gemini's stdout buffering) are in [onboard-an-agent-cli.md](./onboard-an-agent-cli.md).

---

## Reference: dev + stable side-by-side (optional, advanced)

Everything above gives you **one** working instance. The maintainers additionally run two checkouts side by side on the same machine - `-dev` for active development (backend `:5030` / frontend `:4010`) and `-stable` for the always-on orchestrator seat that actually manages projects (backend `:5031` / frontend `:4011`) - with small outer wrapper scripts (`start-dev.sh`, `start-stable.sh`, `stop-dev.sh`, `stop-stable.sh`) that live **one level above both checkouts**, not inside this repository. The Stable updater is versioned at [`scripts/update-stable.sh`](../../../scripts/update-stable.sh); invoke it there or copy it unchanged to the outer devspace root for compatibility with an existing caller. That pattern is only worth replicating if you are also developing agent-orchestrator itself against a live reference instance; it is not required to use the product. If you do want it, the shape is: two checkouts named so one ends in `-stable`, a shared workspace-root scripts folder that sets `PORT`/`--port` per checkout before delegating to each checkout's own `api.sh`, and the ADR-0044 gate described in step 2.4 left in place (the `-stable` checkout is exempt from it; the `-dev` one is not).

The outer wrappers must **delegate** their process control to `api.sh` rather than reimplement it. `stop-stable.sh` in particular has to propagate `api.sh stop`'s exit code, because [`scripts/update-stable.sh`](../../../scripts/update-stable.sh) fast-forwards the checkout and reinstalls frontend dependencies immediately after calling it. A stop that returns 0 while the old backend is still running is how a rollout serves stale code and a rebuild fails to copy into `backend/bin` (AGT-2678). An outer wrapper that kills a bare PID, or that ends in `|| true`, throws away exactly the verification this depends on. After changing a wrapper, prove the seat still restarts honestly:

```sh
bash tools/api-restart-selfcheck.sh --live ../agent-taskboard-stable
```

The repository's development start path (`npm start`, which delegates to
`ng serve`) does not install dependencies and does not run the postinstall
patches. It therefore does not invalidate `frontend/.angular/cache`. Keep an
outer `start.sh` or `start-dev.sh` start-only as well. If a local wrapper is
changed to run `npm install`, it must remove `frontend/.angular/cache` after the
install and before starting the frontend, for the same in-place dependency
patch reason as the Stable updater.

The frontend must be supervised, not started once and left. An unsupervised
`ng serve` that dies (uncaught exception, OOM, a harness sweep) previously
left the Stable UI answering `000` with no notice until an operator happened
to notice and restart it by hand. `start.sh` / `start-stable.sh` must launch
the frontend through
[`scripts/frontend-watchdog.sh`](../../../scripts/frontend-watchdog.sh)
instead of invoking `npm start` / `ng serve` directly, for example:

```sh
scripts/frontend-watchdog.sh --cwd frontend --log-dir frontend \
  -- npm start -- --port "$FRONTEND_PORT"
```

The watchdog restarts a crashed frontend with exponential backoff, logs each
restart with the child's exit code and the last lines of its own log
(`frontend.log` in `--log-dir`), and gives up loudly (non-zero exit, a
`giving up after N consecutive fast crashes` message) after repeated fast
crashes instead of looping forever. It only supervises the frontend; backend
start is unaffected and still goes through `api.sh`.

Wire it in per the existing `DETACH` convention (`scripts/update-stable.sh`
already sets `DETACH=1` when it calls `$start_script`):

- Under `DETACH=1`, background the watchdog itself (a plain `&` plus
  `disown` is enough; the watchdog does its own child process-group
  management) so the wrapper can return as soon as the watchdog has taken
  over, while `scripts/update-stable.sh`'s separate frontend boot probe
  confirms the port actually comes up.
- Without `DETACH`, `exec` the watchdog as the wrapper's last statement
  rather than calling it as a plain foreground command. `exec` replaces the
  wrapper's own process with the watchdog, so a single interactive stop
  signal (Ctrl+C / SIGTERM) sent to the wrapper's PID reaches the watchdog
  directly. A plain (non-`exec`) foreground call leaves the watchdog as a
  child that is not signalled when the wrapper dies, which orphans the
  frontend instead of stopping it.

Either way, `stop-stable.sh` / `stop-dev.sh` must stop the frontend by
signalling the watchdog's own PID (`<log-dir>/.frontend-watchdog.pid`), not
by searching for `ng serve` directly, so a stop cannot race a pending
restart. Proof, including the exec-vs-plain-call distinction above:
[`scripts/test-frontend-watchdog.sh`](../../../scripts/test-frontend-watchdog.sh).

`start.sh` / `start-stable.sh` must not run under a bare `set -e` against
`api.sh start`'s exit code (AGT-2830). A cold `dotnet run` compile can take a
couple of minutes, and on Windows Git Bash the launcher PID `api.sh` tracks is
not the process that ends up owning the port, so `api.sh start` distinguishes
three outcomes instead of a plain success/failure:

- exit `0`: healthy, the process answering `/healthz` is provably the one this
  invocation launched.
- exit `1`: confirmed failure - neither the port nor any process building or
  running this checkout's backend exists any more.
- exit `2`: inconclusive - the bounded wait (`API_START_TIMEOUT_SECS`, default
  180s) ran out, but a build or run process for this checkout is still active.
  Not a crash; the wrapper should still start the frontend and report the
  backend state at the end (e.g. by polling `api.sh status`) instead of
  aborting the whole start.

Only exit `1` is a reason to stop the wrapper early. Test coverage for the
launcher-exit shape: [`scripts/api-start-windows-launcher.test.sh`](../../../scripts/api-start-windows-launcher.test.sh).

## Reference: configuration knobs

### Dev vs. stable checkout markers

The frontend visually marks a checkout as "dev" (orange "DEV" stripe, orange PWA icon, `(DEV)` window title) whenever the backend serves `/api/environment` with `{ isDev: true }`, which happens iff `Environment.IsDev` is `true` in `appsettings.Local.json`. Leave it `false` (or omit the block) for a plain single-instance setup.

### Keep the system awake during runs

```json
// backend/appsettings.json (or appsettings.Local.json)
{
  "KeepAwakeDuringRuns": true
}
```

Default `true`. Holds a Windows power request (`PowerRequestSystemRequired`, visible via `powercfg /requests`) for as long as at least one agent run is active, so the host doesn't idle-sleep mid-run; the display can still sleep. The runner is also sleep-aware: on wake it resets each active run's silence clock instead of the watchdog mistaking a nap for agent silence.

### Orchestrator + supervisor toggles

The flags that gate the auto-review orchestrator, the orchestrator-prep lane, the Layer-2 supervisor passes, the Layer-2.5 meta-cycle, and the auto-intervention policy are reachable from the header `⋮` menu -> "Orchestrator config" (`GET`/`PUT /api/admin/config/orchestrator`). Changes land in `appsettings.Local.json` and need a backend restart.

### Job organization through the API

Agents and scripts must organize jobs through the application API, not by directly creating, moving, deleting, or reordering folders under `<TaskRepository>/projects/<projectKey>/`. See the Task API skill for the full endpoint list; the load-bearing ones are `GET /api/watch-paths`, `POST /api/tasks` (prefer the `project` field over the deprecated `watchPath`), `POST /api/tasks/{jobId}/move`, `POST /api/tasks/reorder`, `DELETE /api/tasks/{jobId}`.

### Supported CLIs

Claude Code, Codex, GitHub Copilot, Gemini. The cross-CLI contract (process lifecycle, session model, model selection, quota probing, logging, cancellation) is in [supported-clis.md](../../system/cli/supported-clis.md).

### Keeping target projects in sync

When the agent task contract or folder schema changes, run the `/sync-target-instructions` prompt against each watched project.
