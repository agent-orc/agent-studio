# Onboard a project

Project onboarding is a product workflow. It registers identity, creates the central task store, activates discovery, and optionally assigns execution. It does not put Agent Studio jobs in the product repository and it does not require a backend restart.

Project onboarding and [remote runner host onboarding](./linux-runner-host.md) are the two independent onboarding axes:

- Onboard a project to define what work exists, where its repository is, and where its tasks are stored.
- Onboard a host to define where work can execute. Then select that host as the project's execution location.

## Before you start

A normal project needs four inputs:

- A display name, such as `Quality Studio`.
- A unique 2 to 6 character short code, such as `QS`. Task keys use this
  prefix. Studio suggests one from the name.
- The workspace that should contain the project.
- The repository. Leave it empty for a board without code.

Every other value has a default that works and can be changed later. Studio
chooses the folder of every copy it makes, so nobody enters a checkout path.
Start a runner first through **Workspace Settings > Execution Hosts > Set up
agent host** ([host walkthrough](./linux-runner-host.md#product-onboarding-from-execution-hosts))
if none is listed yet. The runner needs access to the Git origin and Task
Server.

## UI workflow

1. Open Agent Studio and go to **Workspace settings > Workspaces**.
2. On the target workspace row, choose **Add project**. That workspace is
   already selected.
3. Enter the name. Check the suggested short code.
4. Choose the repository:
   - **Existing**: search the repositories that the connected
     [GitHub App](github-app.md) reaches, or paste an HTTP(S) URL. A repository
     that already has a project is marked. Without a connected App this is a
     plain URL field.
   - **Create new**: Studio creates a GitHub repository from a template.
   - **Use a folder on this computer**: work in an existing Git checkout. Only
     the local profile offers this choice, and it is the only place where a
     path is entered.
5. Choose **Create project**.

**More options** shows its current values in its closed line, for example
`main, runner agent-runner-01, Claude Code`:

| Option | Default |
|---|---|
| Integration branch | Default branch of the repository |
| Runner | The runner this installation already uses for coding |
| Default agent | The installation's default CLI and its default model |
| Project color | The first color of the palette |
| Subfolder in the repository | Empty: the CLI starts in the repository folder |
| Starter team | None. Shown to people who may place a team |

The section opens by itself when a value in it is missing or wrong, for example
when no runner can code, and moves the focus to that field.

After **Create project** the dialog shows three steps with their state:
project created, repository copied, runner ready. A failed step names its cause
and offers one action. When all steps are done, **Create the first card** opens
the card form for this project. **Open project settings** is available at any
time; the copy continues when you leave the dialog.

There is no project-source selection or Project Sources administration step.
Local project onboarding is the available product workflow.

On the networked profile, the Owner needs only the repository URL. Studio
clones it while it creates the project. A private GitHub repository works when
the connected [GitHub App](github-app.md) covers it. If the clone fails, no
project is created, the dialog keeps your entries, and the message names the
cause and the next action. See
[Project checkouts](networked-task-server.md#project-checkouts).

The Projects page portfolio and the Workspaces list show the new project
immediately, and its project page reaches **Settings** from the rail. No
settings file edit or backend restart is needed.

**Project settings > Overview** lists the basics directly below **Finish
project setup**, which shows the step that is still missing and its action. The
group stays at the top of every settings topic until nothing is missing, and a
saved message names that next step as well. Creating a repository change for
the detected build and test commands still requires **Create proposal card**.

On the local profile Studio clones the repository URL on the Studio host right
after the project exists. The clone uses the project's verified first-run
credential when one exists, then a token of the connected GitHub App for this
repository, and the host's own Git access otherwise.

On either profile the copy lands in `repository-checkouts/<project id>` next to
the task store. When something else already uses that folder, Studio takes the
next free one, `<project id>-2`, and leaves the other folder untouched. The
copy becomes the project's repository path. **Project settings > Repository**
shows the path as text with a **Copy** button under **Server checkout**.

When you add or change the repository URL in the settings and the project has
no server checkout, saving starts the copy on either profile. A project that
already has a checkout keeps its path.

A URL project that still has no server checkout, for example after a failure,
shows one notice with **Create server checkout** or **Try again** at the top of
its settings, above the board, and on its Ready cards in the full card view,
before its first card can run into `server-checkout-missing`. The same action is available for
any project from the first-run checklist, whose project selector also verifies
repository access for a project other than the first one.

Above the board, one notice lists only the projects the board shows: the
project of a project board, otherwise the chosen project filter, otherwise
the chosen workspace. Each project has its own line with its name, state and
button. With more than three projects, the others open on demand.

Stack detection and verify-command discovery run only after the repository can
be read.

The first-run checklist can register the new project's credential-free clone
URL and integration branch with the Task Server. The repository proof still
comes from a runner that actually fetches and pushes the registered origin;
registration alone does not prove GitHub access. Never include a username,
token, query, or fragment in the clone URL. Studio's local project registry
rejects these URL forms before saving them.
On a local install, the checklist's GitHub verification clones a registered
repository when the project has no checkout and stores the managed checkout
path and CLI working directory on the project. A generated deploy key is
configured in that checkout's Git settings, so later task fetches and pushes
use the same key after restart.

## Test command output in Review

Put `.agent-studio/project.yml` in the repository root when discovery cannot
find the checks you intend to run. This is a minimal valid definition for a
custom shell test script:

```yaml
schemaVersion: 1
stack: [custom]
commands:
  prepare: .agent-studio/prepare
  test:
    - ./scripts/test.sh
```

Create `.agent-studio/prepare` as an executable shell script containing
`#!/bin/sh` and `set -eu`, then add the dependency installation your stack
needs. Create `scripts/test.sh` as an executable script that runs real checks
and returns their exit status. Review accepts a successful exit even when it
cannot parse a test summary; the exit code is recorded as command evidence.
A parsed test summary lets Review compare failure names as well as exit
status. A failed command without a parsed result cannot supply that
comparison and receives a report retry.

Use the same YAML shape with the following `stack`, `commands.test`, and
prepare script body for other stacks. Replace paths with your repository's
actual paths. A Node example needs a `package-lock.json` and a `test` script
in `package.json`.

| Stack | `stack` | `commands.test` | Add to `.agent-studio/prepare` |
|---|---|---|---|
| .NET | `[dotnet]` | `dotnet test App.sln --no-build` | `dotnet restore App.sln` |
| Node built-in runner | `[node]` | `node --test` | `npm ci` |
| Jest or Vitest | `[node]` | `npm test` | `npm ci` |
| Python | `[python]` | `python -m pytest` | `python -m pip install -e .` |
| Go | `[go]` | `go test ./...` | `go mod download` |
| Make | `[make]` | `make test` | Add the setup required by the Makefile, if any. |

For `.NET`, add `commands.build: [dotnet build App.sln]` before the test step
when `--no-build` is used. Each row above is the `test` list entry in the YAML
example; the prepare script starts with the two shell lines shown above.
Review recognizes completed summaries from `dotnet test`, `node --test` TAP,
Jest, and Vitest for named-test comparison. Successful `pytest`, `go test`,
`make test`, and other scripts use exit-status evidence. A failed baseline
without parsed failure names cannot support a named-test comparison. A runner
that explicitly reports a missing test report, or an Angular bundle that
finishes without a Vitest result, still gets a report retry and an
infrastructure finding.

## API workflow

Send `POST /api/projects`. `X-Client-Id` must identify a registered operator or automation client and is included in mutation telemetry. The bootstrap identity is `local-default`.

```sh
curl -i http://localhost:5030/api/projects \
  -H 'Content-Type: application/json' \
  -H 'X-Client-Id: local-default' \
  --data '{
    "displayName": "Quality Studio",
    "shortCode": "QS",
    "workspaceId": "ws-default",
    "repositoryUrl": "https://github.com/example/quality-studio",
    "integrationBranch": "main",
    "repositorySubfolder": "apps/web",
    "cliDefault": "codex",
    "color": "#569cd6",
    "executionRunner": "agent-runner-01"
  }'
```

Only `displayName`, `shortCode` and `workspaceId` are required. `repositoryUrl`
must be an absolute HTTP(S) URL. For a board-only project, omit repository and
runner fields.

| Optional field | Meaning |
|---|---|
| `repositoryPath`, `rootPath` | Absolute path of an existing Git checkout and CLI working directory on the backend host. Scripts and `studio-op` can still send them; the dialog sends `repositoryPath` only for **Use a folder on this computer**. |
| `repositorySubfolder` | Folder inside the repository where the CLI starts, for example `apps/web`. Send either this or `rootPath`. When Studio has not made its copy yet, it keeps the value and applies it as soon as the repository folder is set. A folder that the repository does not have is refused with `400`; the copy made in the background fails and names it. |
| `integrationBranch` | Integration branch. Omit it to follow the default branch. A branch that the remote does not have starts at the default branch. |

An invalid branch name returns `400` with `code: integration-branch-invalid`.
When Studio clones during the request (networked profile) and the repository has
no such folder, the answer is `400` with `code: repository-subfolder-missing`.
Neither leaves a project or a copy behind. The local folder workflow is implicit; clients do not need to send a
source type.

A successful request returns `201 Created` and the new `PROJ-NNN` record. A
display-name or short-code collision returns `409 Conflict`; malformed values
return `400 Bad Request`; an unknown workspace returns `404 Not Found`.
Retrying a request after a `201` cannot create a second project with the same
identity: the retry receives `409`.

## Validation contract

Both onboarding and later edits use the same rules:

- Workspace, display name, and short code are required.
- Short codes are uppercased, contain 2 to 6 characters, start with `A-Z`, and
  use only `A-Z` or `0-9` after that.
- Display names and short codes are unique across the registry.
- A subfolder is relative to the repository. Absolute paths, `..` and `.git` are
  rejected, and the folder must exist once the project has a checkout.
- A repository checkout sent through the API or chosen with **Use a folder on
  this computer** is an absolute local path to an existing Git checkout.
  UNC paths, filesystem roots, missing folders, and folders without `.git` are
  rejected.
- A working directory sent as `rootPath` is an absolute existing local directory. It may be a
  subdirectory and does not need its own `.git` entry.
- A repository URL is either empty or an absolute HTTP(S) URL.
- Optional fields may be left empty during onboarding and set later. An error
  keeps the form open and preserves the entered values so the operator can
  correct only the invalid field.

## What happens automatically

The server performs these steps in one onboarding workflow:

1. Allocates a monotonic registry id such as `PROJ-023` and initializes `NextTaskKeySeq` to `1`.
2. Persists the project in `<TaskRepository>/.metadata/projects.json` and assigns it to the requested workspace.
3. Creates `<TaskRepository>/projects/PROJ-023/tasks/` as the only task-store root for the new project. Lane and task directories are created on demand.
4. Stores the local checkout separately as `RepositoryPath`. It never uses `<repository>/.orchestrator/jobs` for a newly onboarded project.
5. Stores the CLI working directory separately as `RootPath`, falling back to
   the repository checkout when no distinct working directory was supplied.
6. Stores the repository URL as the well-known project URL with id `repo`.
7. Persists the project colour and default coding CLI/model.
8. Adds the project to the scanner and filesystem watcher from the registry,
   without adding a `WatchPaths` setting.
9. Persists the selected runner assignment. A local working directory alone
   does not enable coding on the orchestrator.

The board refresh after creation reads the same registry-backed source, so the new empty project is visible immediately.

## Edit project basics later

Creation is not the only chance to enter these values. Open the project and
choose **Settings**. The overview shows name, short code, workspace,
repository, integration branch and runner; each row opens its field:

| Topic | Editable values |
|---|---|
| General | Workspace, display name, short code, colour |
| Repository | Repository URL, integration branch; under **More options**, the subfolder in the repository |
| Agents and models | Default coding CLI/model |
| Execution and quota | Local execution or a registered remote runner, saved by the dedicated execution card |

The checkout path is read-only text. To point a project at another existing
checkout, send `repositoryPath` through the API.

The UI saves the Project basics section through one canonical registry request:

```sh
curl -i -X PUT http://localhost:5030/api/projects/PROJ-023 \
  -H 'Content-Type: application/json' \
  -H 'X-Client-Id: local-default' \
  --data '{
    "displayName": "Quality Studio",
    "shortCode": "QS",
    "workspaceId": "ws-default",
    "repositorySubfolder": "src",
    "repositoryUrl": "https://github.com/example/quality-studio",
    "cliDefault": "codex",
    "modelDefault": "<model id from the Codex catalogue>",
    "color": "#569cd6"
  }'
```

`PUT /api/projects/{PROJ-NNN}` has optional patch semantics. Omitted values stay
unchanged. To remove an optional value, send its explicit flag, for example
`{"clearRepositoryUrl": true}`, `{"clearRepositorySubfolder": true}` or
`{"clearModelDefault": true}`. The settings never send `repositoryPath` or
`rootPath`, so a project keeps the folders it has; the endpoint still accepts
both. `rootPath` and `repositorySubfolder` in one request return `400`. Project
reads carry `repositorySubfolder`, which is null for the repository folder
itself and for a working directory outside it. API clients
may also set `executionRunner` or `clearExecutionRunner` on this endpoint; that
value is delegated to the existing project-settings owner rather than stored in
the registry. The product UI deliberately keeps the runner in its dedicated
execution card and `PUT /api/projects/{projectName}/execution-runner` contract.
Clearing it restores local execution.

The stable project id, central storage location, creation time, and task-key
counter are not editable. Changing the short code does not rewrite existing
task keys; newly created tasks use the new prefix and continue from the
preserved counter. A successful update returns `200 OK`; the same `400`, `404`,
and `409` validation outcomes used during creation apply. Repository/wiki reads
see updated registry paths on subsequent requests. An already instantiated
local runner does not hot-swap its captured project name, repository checkout,
or working directory. Restart the backend after changing any of those three
values and before enabling local auto-pickup. A runner assignment change is
persisted immediately.

## Validate and edit the build profile

`POST /api/projects/{project}/build-profile/validate` runs install and build
commands in the registered `RepositoryPath`, falling back to `RootPath` only
when no repository checkout is available. It never runs in the task-store
`Path`. If neither source workspace exists on the Task Server, the endpoint
returns a conflict instead of recording a misleading product validation
failure. A green remote Review also validates the profile when its immutable
Review plan carries the exact fingerprint of the current profile.

The first profile declaration remains blocked until one of those validations
is green. Editing a profile that was already validated does not silently close
pickup. It preserves the last validated status with `revalidationPending=true`
and admits at most three new coding runs. Each successful claim consumes one
grace run. A matching green local validation or remote Review clears the flag;
if all three runs are consumed first, the build-profile gate blocks further
pickup and surfaces that reason on Ready cards and the workspace banner.

### Declare gate-stage resources

In `.agent-studio/project.yml`, the optional top-level `stages` list binds
stable stage IDs to verification commands. The existing `commands` lists
continue to determine what runs and in what order. Preparation is outside
this schema.

| Field | Contract |
|---|---|
| `id` | Required and unique. Use 1 to 63 lowercase ASCII letters, digits or hyphens, beginning with a letter or digit. |
| `kind`, `command` | Required. Use `build`, `test` or `lint` and the matching command text from that list. Each kind and command pair must appear exactly once in the command list and can bind to one stage. |
| `memory` | Startup reservation in whole `MiB` or `GiB`, from 1 MiB to 1024 GiB inclusive. Required when a cap or measurement field is set. Remote review carries it, with the measurement fields, into the stage's review command: the review executor admits the command once the reservation fits beside the other running commands of the attempt, inside the worker's memory envelope (a reservation above the envelope waits for the whole envelope). The review host keeps no peak records, so it reserves the startup value. Commands without a declaration keep the worker envelope alone. |
| `maxPerHost` | Optional integer from 1 to 64. Limits simultaneous instances of this project and stage across gate workers on the same host. |
| `measuredFloor`, `peakMarginPercent` | Optional pair. The floor uses the same units as `memory` and ranges from 1 MiB to the startup reservation. The margin is an integer from 0 to 100. A warm reservation uses the greater of the floor and the recorded peak plus the margin, rounded up to a byte and then charged in host lease units. If this estimate exceeds the merge-gate host's admission cap, the request clamps to the cap and takes every host memory lease unit exclusively. The stage receipt records source `measured-clamped`, and the worker logs the stage, sample and cap once on admission. |
| `measurementGroup` | Optional ID in the same format as `id`. Requires the measurement pair. Compatible stages sharing the group share peak evidence, including suite and shard invocations. |
| `parallelGroup` | Optional ID in the same format as `id`. Adjacent commands of the same kind that share this ID may run concurrently on a single gate host: builds, lint and tests at level `full`, and builds only at the levels `compile-only` and `build-only`. The project must ensure they can safely share a workspace. Other commands form barriers, and all other levels and narrow runs keep their original ordering. |
| `timeoutSeconds` | Optional integer from 1 to 43,200. Limits execution within the remaining gate-run budget, which also includes time waiting for admission. Remote review carries the value into the stage's review command, clamped to its 7,200-second ceiling; commands without a declaration, and preparation, keep 7,200 seconds. |
| `environment` | Optional indented mapping of non-secret scalar strings. Names have 1 to 64 ASCII letters, digits or underscores and start with a letter or underscore. Names are unique regardless of case, and values are at most 4,096 characters with no control characters. Credential names, executor-owned variables and loader injection variables are reserved. Remote review starts the stage's review command, and its baseline and repeat runs, with these variables over the top-level `environment`; runner-owned variables such as ports and temp paths keep their values. |

A valid repository definition takes precedence over the central build
profile. If the repository definition is absent, a central build profile can
supply build and test commands with typed stage declarations. Stage
environment overrides project environment, and the executor still applies its
sanitized environment and cache bindings. A malformed declaration reports
`stage-invalid` before commands launch. A declared `memory` value
that exceeds the selected merge-gate host's admissible capacity returns
`stage-capacity` with the requested bytes and capacity.

On Linux, the stage's process-tree peak sums proportional set size (PSS)
from each tracked process's `/proc/<pid>/smaps_rollup`. Shared resident pages
are counted proportionally. An unavailable PSS reading uses that process's
resident working set (RSS). Receipts keep the existing
`PeakProcessTreeRssBytes` resource field and `PeakRssBytes` stage field.
`PeakMemoryMeasure` describes the sample that set the peak with `pss`,
`rss`, or `pss+rss` for a mixture. Older receipts may omit this field.

The platform holds no memory value or command rule for any toolchain. Every
reservation and environment value comes from the stage declarations; the
Studio declares its own in `.agent-studio/project.yml` (AGT-4721). A command
without its own binding uses the stage of the plan command with the same kind,
directory and text. A narrowed invocation of a declared command, such as a
class-filtered test run, a guard step, a scanner step or a targeted re-run,
keeps that stage's reservation. Shards share the peak of their stage, and any
other narrowed invocation records its own peak. Preparation, lint and any
command without a declared source take the 1 GiB shared default, which clamps
to host capacity. In a plan that opts into stage declarations, a build or test
that the project lists without a reservation takes exclusive host-memory
admission (GP-D7 B). A project without declarations runs every stage on the
shared default.

A single-host full gate that declares parallel groups acquires free eligible gate slots at each phase
boundary. A `compile-only` or `build-only` check does the same for its build
phases and returns the borrowed slots when the phase ends (AGT-5442); its lint
and test commands run one after another without borrowed slots. The processor partition includes the dedicated integration lane:
the host's cores split into one share per gate slot plus one for the lane.
At each phase boundary the gate takes every processor that no other admitted
check holds (AGT-5342): its own share, the borrowed slots, free slots it may
not borrow, and the remainder of the division. It locks only the borrowed
slots, so a check that starts later is still admitted with its own share and
counts as held at the next phase boundary. The phase runs at least three
lanes once that share gives each lane three processors. Each lane gets at
least one slot share where the processors allow it, and longer suites receive
the remaining processors. A suite's expected duration is the median of its
last ten green full-gate runs on the host once it has three of them, otherwise
its declared `expectedDurationSeconds`. The gate output names the plan of
each phase (`# full-check plan:` with cores, slot share, borrowed slots,
shares held by other checks, processors, lanes and the modelled duration) and
one `# full-check suite:` line per command with its lane, processors,
estimate and source, start, end and result. Each command still needs its own
memory admission: a command whose reservation does not fit beside the running
ones starts when enough memory is free again. Stage durations are reported per
command, so in a parallel phase their sum exceeds the wall time of the phase.
Recorded suite durations, the omitted guard-only invocation and the missing
contention extension apply only to the full level. A short check keeps its one
contention extension, and CPU used by a sibling build counts as external load
in that measurement. A full,
explicitly grouped test command includes the tests its narrower guard-only
invocation would select, so the redundant guard-only invocation is omitted. Full gates with no group declaration keep command ordering.

Both `GET /api/projects/{project}/build-profile` and
`POST /api/projects/{project}/build-profile/validate` accept an optional
`revision` query parameter containing the gate's full commit SHA. Preview
reports the resolved stage plan and any capacity issues for the local host.
Pinned validation runs install and build in an isolated checkout of that
commit and leaves the current onboarding status in place. Without the
parameter, validation uses the registered checkout and resolves the plan
from its HEAD. Gates resolve the tested commit on the selected gate host,
whose capacity can differ from the preview host.

## Configure staged test execution

The build profile declares the complete test inventory. The separate staged
test policy decides how much of that inventory runs for a task lane. Configure
it with `PUT /api/projects/{project}/test-execution`; delete the resource to
restore the default `work-package` level.

```sh
curl -i -X PUT http://localhost:5030/api/projects/Quality%20Studio/test-execution \
  -H 'Content-Type: application/json' \
  --data '{
    "laneLevels": {
      "2-ready": "continuous",
      "4-auto-review": "work-package"
    },
    "continuousCommands": [
      "dotnet test backend.Tests --filter FullyQualifiedName~Smoke"
    ],
    "impactRules": [
      {
        "pathPrefixes": ["frontend/src/app/features/settings"],
        "testCommands": ["npm test -- --include settings"],
        "reason": "settings component ownership"
      }
    ],
    "testHubHistoryPath": ".test-hub/history.jsonl",
    "llmSelectionEnabled": true,
    "llmCliType": "codex",
    "llmModel": "<model id from the Codex catalogue>",
    "llmThinkingLevel": "high"
  }'
```

The stable levels are:

- `continuous`: only the fixed fast baseline;
- `work-package`: the baseline plus impacted test projects, packages,
  configured component rules, and safe Test Hub matches;
- `full`: the baseline plus every test command from the build profile or
  repository discovery.

The release boundary always forces `full` and hard-fail mode. It does not honor
a narrower lane setting. If changed-file evidence is unavailable for an
ordinary work-package run, the planner also falls back to `full` rather than
claiming partial coverage.

Test Hub history is JSONL. A row has `testId`, `command`, optional
`workingSubdir`, `relatedPaths`, `failedAtUtc`, and optional `failure`. History
can select only commands already in the deterministic test inventory, so the
history file is not an executable-command injection surface. The optional LLM
has the same restriction: it may add candidate ids, but it cannot remove the
diff/history selection or supply shell text.

Every card's build/test pipeline reason states the effective level and whether
the full suite ran; the passed status icon exposes this reason on hover.
Detailed reproducibility evidence is stored under the task
as `post-steps/build-test-gate-*.log`: diff input, history input, candidates,
chosen ids and commands, model, and rationale. A failing baseline command that
is outside the selected work package produces
`post-steps/test-findings-*.json` and a visible `warn`; it does not block the
card. A selected work-package failure and every pre-main full-suite failure
remain blocking.

## Store convention

New project task data always lives below the task-server workspace:

```text
<TaskRepository>/
  .metadata/projects.json
  projects/
    PROJ-023/
      tasks/
        lane and task data created by the task API
```

Never create or copy a task store into the product checkout. In-repository stores can expose prompts, logs, attachments, or operational metadata when the repository is pushed, and they mix product source with orchestration state.

TE, CAC, and CAR are documented legacy exceptions. Do not use them as examples
for a new project and do not move them as part of ordinary onboarding. A
purpose-built migration must pause pickup, back up and copy the existing task
data, update `StorageLocation`, verify task counts and keys, and only then
remove the old in-repository copy. This migration is intentionally outside
AGT-2144. Do not hand-edit registry metadata or move folders under the central
task store to perform it.

## Verify the onboarding

1. Confirm `GET /api/projects` contains the new id and `storageLocation` is `<TaskRepository>/projects/PROJ-NNN/tasks`.
2. Create a small task through the UI or task API and place it in Ready.
3. For an executable project, start or enable its runner and confirm the task reaches review.
4. Return to **Project basics**, change one optional value, save, reload the
   project, and confirm the value remains editable and persisted.
5. Clear that optional value and confirm the project still appears and its
   `storageLocation` did not change.
6. Delete the test task.
7. Remove a disposable test project with `DELETE /api/projects/PROJ-NNN`. The endpoint removes its central project store and registry record.

## Troubleshooting

| Symptom | Cause and action |
|---|---|
| `409 shortCode ... is already used` | Choose another 2 to 6 character code. Codes are case-insensitively unique. |
| `400 repositoryPath ...` | Use an existing absolute local Git checkout. For a repository available only to a remote runner, omit the local path and provide `repositoryUrl`. |
| `404 Unknown workspaceId` | Read `GET /api/workspaces` and use a current workspace id. |
| Project exists but auto-pickup is unavailable | Check **Project Settings → Execution location** for a connected runner host with a source checkout, then check **Pickup mode**. If no host is available, complete [runner host onboarding](./linux-runner-host.md) next to the checkout. A local working directory on the orchestrator does not enable local coding. |
| Project is missing from the board after `201` | Refresh once and inspect `GET /api/workspaces`. If the API listing is also missing, inspect structured `project-onboarded` and `watch-path-activated` log events. No restart should be required. |
| Old project uses `.orchestrator/jobs` | Treat it as legacy. Follow the migration outline above; do not onboard a duplicate project or push that folder. |

For the first real run, continue with [Your first task](./your-first-task.md). For general setup failures, see [Troubleshooting](./troubleshooting.md).

## Library releases

For repository-owned npm and NuGet release scripts, see [Library releases](library-releases.md).
