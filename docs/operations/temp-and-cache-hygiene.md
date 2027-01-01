# Temp and cache hygiene on a runner host

Who owns the bytes an agent host writes outside its workspaces, what bounds
them, and the one supported way to reset each of them.

The shared `/tmp` on an agent host is **not** a cache root and not a workspace
root. Everything the product writes there must be either short-lived and
self-removing, or it must live somewhere product-owned instead.

Per-task batch fallback evidence in the workspace repository stores verdicts,
hashes, budgets, shard counts and outcomes, failing test names, and at most
64 KiB of output. The card folder receives no full-output copy. Workspace artifact
commits refuse files above `WorkspaceArtifacts:MaximumFileBytes` (5 MiB by
default) before staging. Repository maintenance untracks legacy fallback
records above 1 MiB, adds their exact paths to `.git/info/exclude`, and uses
the ordinary tracked sweep to commit the removal. The files stay on disk;
the Task Server classifies these JSON files as evidence and moves originals
after 180 terminal days (see [Task Server retention](setup/task-server.md#retention-against-the-sqlite-store)).
Historical Git objects remain reachable through old commits, so a repack alone
cannot reclaim their bytes. They become reclaimable only after the old refs
expire or an explicitly authorized history rewrite.
When a deterministic gate also has full result evidence in `GateResultCache`,
the compact record links its `OriginEvidencePath`. That cache lives in local
application data outside the workspace, caps entries at 2 MB, keeps at most
128 per project, and expires entries after 30 days.

## The finding this page exists for (AGT-2858, 17.09.2026)

The review host's `/tmp` held **19,313 entries and 42 GB**; 15,959 entries were
older than one day, all owned by the runner service account. Every review runs
the full backend suite, so the leak compounded by roughly a hundred directories
per review.

| Prefix | Older than a day / all | Origin |
|---|---|---|
| `clr-debug-pipe*`, `dotnet-diagnostic*` | 7,488 / 8,752 | IPC sockets of killed or finished dotnet processes (test hosts, MSBuild nodes) |
| `bus-bridge-fake-job*` | 804 / 851 | `backend.Tests` bus-bridge fixtures |
| `atp-crash*` | 776 / 846 | `backend.Tests` crash and recovery fixtures |
| `atp-pickup-atomicity*` | 333 / 459 | `backend.Tests` pickup-atomicity fixtures |
| `MSBuild*` | 710 / 814 | MSBuild node temp |
| `studio-task-artifacts*` | 280 / 343 | `task-server.Tests` artifact fixtures |
| `agent-studio-m1-pilot-cache*` | 3 directories, **36 GB** | The M1 pilot preparation cache plus two hand-made operator copies |

Two product gaps, both closed by AGT-2858 and described below: test fixtures
that nothing removed, and a preparation cache with no owner, no bound and no
supported reset.

> This is hygiene, not isolation. The `PrivateTmp=no` decision from AGT-2750
> stands: detached workers outlive a daemon restart and need a shared `/tmp`
> that no unit restart unmounts underneath them
> (`runner/DetachedWorkerTmpMountGuard.cs`). Do not "fix" temp growth by turning
> `PrivateTmp` back on.

## 1. Test suites: one suite root per test host process

Every .NET test project installs a module initializer
(`<project>/TempRootBootstrap.cs`) that calls
`AgentStudio.TestSupport.TestTempRoot.Redirect()` before any test type is
touched. It points `TMPDIR`, `TMP` and `TEMP` - the variables
`Path.GetTempPath()` reads on Linux and Windows - at

```text
<base>/ats-<8 hex>          # /tmp/ats-3f9c21ab
```

so the several hundred fixtures that build their paths from
`Path.GetTempPath()` land inside that directory instead of beside it. The
host tries to remove its directory at process exit. A killed host can miss
this callback. The full check owns a separate directory for each command and
removes it after reading its output and reports, including on a failed test.
In a shared base directory the next test host sweeps suite roots older than
six hours. It checks both the exact name (`ats-` plus eight hex characters) and
the exclusive handle on `.active` so a long-running suite keeps its files.

### The suite root is bounded in length

A redirect that *lengthens* the temp root is not free: paths are a budget.
Windows resolves a bare path against MAX_PATH (260), and a fixture that builds a
repository, clones it and writes a long ref spends that budget below the temp
root. The first cut of this work nested the suite root inside a review
attempt's own temp directory, produced roots of ~190 characters, and broke
`RemoteCommitAttributionGuardTests`, which sizes a branch name so that the
product's fetch crosses MAX_PATH while the fixture's own refs stay below it.

`TempRootLengthPolicy` therefore bounds the redirected root:

| Platform | Bound | Why |
|---|---|---|
| Linux, macOS | **60 characters** | Leaves the ~120 characters a repository-building fixture needs inside MAX_PATH, and `/tmp` fits with room to spare. A macOS `$TMPDIR` (`/var/folders/...`, ~48 characters) does not, so the suite root lands in `/tmp` there |
| Windows | **64 characters** | `%LOCALAPPDATA%\Temp` is 33 to 40 characters on a normal profile, so a tighter bound would fail every Windows suite instead of bounding anything. Still leaves ~195 of the 260 MAX_PATH characters to the tests |

The base directory is the first of these whose suite root fits the bound:

| Order | Base | Note |
|---|---|---|
| 1 | `$AGENT_STUDIO_TEST_TEMP_ROOT` | Operator override, e.g. a short attempt-owned directory |
| 2 | The inherited temp root (`$TMPDIR`) | Preferred while it fits: under a review attempt this is the attempt's own fenced temp directory |
| 3 | `/tmp`, or `%LOCALAPPDATA%\Temp` on Windows | Last resort |

Under a review attempt the inherited root is
`$RUNNER_REVIEW_WORKDIR/<attempt>/tmp`, roughly 80 characters, so the suite root
falls back to `/tmp/ats-<8 hex>`: one self-deleting directory per test host
instead of a hundred fixture directories, swept after six hours if the host is
killed. Point `AGENT_STUDIO_TEST_TEMP_ROOT` at a short attempt-owned directory
to keep even that inside the attempt.

`TempRootHygieneGuardTests.Redirected_temp_root_stays_within_the_documented_length_bound`
fails the suite if no candidate fits, rather than letting a silently long root
break path-length-sensitive tests somewhere else.

Individual fixtures additionally remove their own directory
(`TempWorkspace`, or `TestTempRoot.TryDelete` in a hand-written `Dispose`),
which clears the read-only attribute Git puts on `.git/objects` and retries a
handle Windows has not released yet.

A fixture that needs a starting Git repository can take a copy of a
`GitRepositoryTemplate` instead of running `git init`, `git config` and
`git commit` per test (AGT-3419). The template is built once per test host
below the suite root and is read-only throughout, folders included, so a test
can write only into its copy. `TestTempRoot.TryDelete` restores a folder's
write permission before it removes the entries, so the template goes with the
suite root.

Two checks keep this in place, both in `backend.Tests`:

- `TempRootHygieneGuardTests` asserts the redirect is active, that every listed
  test project still carries its module initializer, and that the shared temp
  root gained no entry with a known fixture prefix while the suite ran.
- `scripts/measure-temp-residue.sh` takes the same count from outside the
  process, which is the only way to see what the .NET runtime itself created
  (`clr-debug-pipe*`, `dotnet-diagnostic*`) before any managed code ran.

```bash
scripts/measure-temp-residue.sh --label run1 --out residue.jsonl -- \
  dotnet test backend.Tests/OrchestratorApi.Tests.csproj
```

**Override.** `AGENT_STUDIO_TEST_TEMP_ROOT` moves the base directory. A host
that already fences its verify commands can point it at the attempt-owned temp
path so not even the suite root touches the shared root - provided that path
leaves the suite root inside the bound above (base plus 13 characters).

**What the redirect cannot move.** The runtime creates its own diagnostic
sockets (`clr-debug-pipe-<pid>-*`, `dotnet-diagnostic-<pid>-*`) while the
process starts, before any managed code runs, so they follow the `TMPDIR` the
test host was *launched* with. A review attempt already launches its commands
with the attempt temp path, so they land there and go with the attempt. Outside
a review - an operator or agent running the suite by hand on a shared host -
export a temp root first, otherwise each killed test host leaves its socket
behind in `/tmp`:

```bash
export TMPDIR="$PWD/.tmp"; mkdir -p "$TMPDIR"
dotnet test --filter 'Category!=MachineBound'
```

The second case is a child process that **outlives** the test host it was
spawned from - a reusable MSBuild node (`/nodeReuse:true`) is the usual one. It
inherited the suite root as its `TMPDIR`, so it recreates its sockets there
after the host already deleted the directory on its way out. The result is one
`ats-*` entry that reappears after the run and is then reclaimed by the
six-hour sweep. A verify command avoids it up front:
`MSBUILDDISABLENODEREUSE=1` and `-nodeReuse:false` are already part of the
review attempt environment and of the frozen plan.

### Test-host Git checkouts

Saving a repository URL can start a background checkout. In backend HTTP tests
that only pass repository identity to another service, call
`builder.WithoutAutomaticCheckout()` in the test host setup. For checkout
behavior, seed a local origin. A retry test that needs a missing repository
can use `builder.UseMissingLocalOrigin()`.

The backend test host checks clone requests at `GitProcessBoundary` before Git
starts. It reports the remote address even when the checkout runs in the
background. Local paths, loopback Git fixtures and registered addresses routed
to local transports can exercise the real checkout path.

### Provider CLIs are stubbed below the suite root (AGT-3087)

Services built without `ClaudeCli:Path` fall back to the bare name `claude`,
and on a runner host that is the real npm-installed CLI. On 12.10.2026 the
runner host measured about 90 real `claude -p` spawns a minute from
`OrchestratorApi.Tests` and 76,269 leftover `~/.claude/projects/-tmp-ats-*`
transcript folders. So `Redirect()` also calls
`AgentStudio.TestSupport.TestCliGuard.Install()`. It writes a stub to
`<suiteRoot>/cli-guard/claude` (`claude.cmd` on Windows) and puts that
directory first on the process `PATH`:

- `claude --version` prints `99.0.0 (agent-studio test guard)` and exits 0,
  so availability probes and model admission keep working.
- Any other call logs one line (`claude`, cwd, argv) to
  `<suiteRoot>/cli-guard/invocations/`, drains stdin for `-p`, prints
  `agent-studio test guard: the real claude CLI is not available in tests` to
  stderr and exits 1.

An explicitly configured `ClaudeCli:Path` (a `StubCli` script,
`fake-cli.mjs`) is not affected. `Redirect()` also points `CODEX_HOME` and
`CLAUDE_CONFIG_DIR` at [stand-in sign-ins](testing/test-host-startup.md#stand-in-provider-sign-ins)
below the suite root. To keep the invocation log after the suite root is deleted, set
`AGENT_STUDIO_TEST_CLI_GUARD_LOG` to an absolute directory outside it. The
tripwire `TestCliGuardTests.No_claude_transcript_carries_the_suite_root_token`
fails when a transcript folder carries this host's `ats-<token>`. Clean up the
old folders by hand: check the naming on the host first, then delete only the
`~/.claude/projects` entries whose name starts with `-tmp-ats-`.

## 2. Review attempts: the executor empties its own temp

`RemoteReviewWorkspace` roots every writable path of an attempt under the
attempt directory and points `TMPDIR`/`TMP`/`TEMP`, `DOTNET_CLI_HOME`,
`XDG_CACHE_HOME`, the package caches and `MSBUILDDEBUGPATH` at it:

```text
$RUNNER_REVIEW_WORKDIR/<attempt>/tmp
```

Nothing a verify command writes reaches the shared `/tmp` - including the
runtime's own diagnostic sockets, which follow `TMPDIR` on Linux.

Since AGT-2858 the residue is also bounded *inside* the attempt: after each
review command's process tree is gone, `ReviewTempResidue` empties that
command's temp directory and keeps the directory itself (it is the value the
next command inherits). A frozen plan runs preparation, build, several test
commands and the semantic aspects one after another, so without this they all
accumulated until the attempt workspace was finally deleted. The journal line is

```text
review-temp-purged step=<stepId> removed=<n> retained=<n>
```

The purge is fenced to paths strictly below the attempt root, so an attempt can
never empty a host-shared or foreign temp directory.

Whole attempt workspaces are removed after report acceptance; inactive remnants
older than 72 hours are swept hourly (`ReviewWorkspaceRetention`).

## 2a. Coding workers: private temp and compiler CPU accounting (AGT-4745)

With SDK 10.0.301 on Linux, builds with distinct `TMPDIR` values can still
connect to the same `VBCSCompiler` pipe. AGT-5219 assigns each Linux coding
attempt a random `SharedCompilationId` and sets `UseSharedCompilation=true`
at both the worker and CLI boundaries. The first build starts the compiler
inside that worker's cgroup, where subsequent builds reuse it. Older specs
without an ID and non-Linux workers disable shared compilation. The runner
reaps only the compiler with the attempt's exact pipe name and user before
writing the result, with slot cleanup covering interrupted workers. SDK
shutdown still skips the shared default compiler endpoint.

`agent-check verify` reuses this compiler and starts no other build server.
After the build it stops the compiler if less than 30 % of the memory of the
host or of a limited cgroup above the check is free. The build step of the
receipt shows `compiler` (`new`, `kept`, `stopped`) and `freeMemoryShare`.
Without an attempt-owned ID it builds with `--disable-build-servers`.

The runner starts each coding worker with `TMPDIR=/tmp/cw-<12 hex>`, a short
path based on the worker directory digest that leaves room for Unix socket
names. .NET diagnostics sockets and other tools that follow `TMPDIR` use this
directory. Explicit cache paths and host-level locks retain their configured
locations. The worker removes the folder before writing its result, and
`RunnerStateStore.Delete` removes it during slot cleanup if the worker was killed.

## 3. Repository preparation cache: product-owned, bounded, resettable

The prepare cache holds the restored npm, NuGet and Playwright trees that make a
second preparation of an unchanged repository a cache hit. It is **not** in a
temp directory.

**Where it lives.** A coding run uses the runner's own cache root,
`$RUNNER_WORKDIR/<project>/caches/preparation` (`GitWorkspace.PreparationCachePath`).
Anything that has no runner workspace - the M1 pilot preparation, local
experiments - resolves `ProjectPreparationPaths.ProjectCacheRoot(<project>)`:

| Order | Location | When |
|---|---|---|
| 1 | `$AGENT_STUDIO_CACHE_ROOT/<project>` | The operator set the variable |
| 2 | `/var/lib/agent-runner/cache/<project>` | A service-managed Linux host has the directory and the service account can write it |
| 3 | `$LOCALAPPDATA`/`~/.local/share` + `/agent-studio/cache/<project>` | Otherwise |

The temp root is deliberately not a candidate. A cache there has no owner, no
bound, and is a legitimate target for every `/tmp` sweep on the host - which is
exactly how the pilot cache reached 36 GB and then had to be deleted by hand.

**What bounds it.** Every preparation sweeps the project's published entries
(`ProjectPreparationCachePolicy`):

| Bound | Default | Override |
|---|---|---|
| Age since last use | 30 days | `AGENT_STUDIO_PREPARE_CACHE_MAX_AGE_DAYS` |
| Total size per project | 20 GiB | `AGENT_STUDIO_PREPARE_CACHE_MAX_GIB` |

A cache *hit* stamps the entry, so age measures last use, not publication: a
repository that keeps hitting the same key never expires. Over the size bound,
the least recently used entries go until the cache fits. The entries the running
preparation just restored from or published are never evicted. An unparsable or
non-positive override is ignored rather than removing the bound. The journal
lines are `project-prepare cache evicted ...` and `project-prepare cache swept
...`.

Empty blocks are not published. A pre-fix entry with `sizeBytes: 0` and an
empty `content/` directory is treated as a compatibility miss and replaced
when the block produces files. A genuinely incomplete entry is atomically
renamed into `.quarantine/` under a per-entry lock, logged as
`state=evicted-incomplete`, and treated as a miss; it never fails a preparation.
The existing sweep removes quarantined entries. The lock ensures one run cannot
rename an entry while another run is copying it into its private run root.

**Where the bytes actually are.** The published entries are the smaller half.
Each preparation also gets a private working copy of every block it uses, under
`.runs/<runId>/`, and the gate or coding run releases it when its last command
finishes. A run that is killed never gets to, so those copies accumulate. On
this repository's own runner cache that was 1.3 GB of published entries under
16 GB of unreleased run folders. They are reclaimed once they are older than 24
hours - long enough that a live run is never touched - and the reclamation now
runs both before and after every preparation, with the journal line
`project-prepare cache run-root released path=... ageHours=... bytes=...`. The
report mode of the reset script prints both numbers:

```text
size           17G
block          npm          entries=1 size=133M
block          nuget        entries=1 size=473M
block          playwright   entries=1 size=631M
run folders    13 size=16G
```

**How to reset it.** One script, with a report-only default:

```bash
# Report what is cached for a project, safe on a busy host
scripts/reset-preparation-cache.sh --project agent-studio-m1-pilot

# A runner coding cache has the other layout, so address it directly
scripts/reset-preparation-cache.sh \
  --project-cache "$RUNNER_WORKDIR/<project>/caches/preparation"

# Drop everything, costing the next preparation one cold restore
scripts/reset-preparation-cache.sh --project agent-studio-m1-pilot --reset

# Drop one technology block only
scripts/reset-preparation-cache.sh --project agent-studio-m1-pilot --reset-block nuget
```

It never touches task storage, worktrees or review workspaces. Do not make ad
hoc copies of a cache directory: on the review host the cache plus two hand-made
`-before-*` copies of it added up to the 36 GB.

## 4. Remote gate transport: one GUID folder per dispatch

The task server host stages each remote build/test gate dispatch in
`<temp>/agentstudio-gate-transport/<runId>` (`%TEMP%` on Windows). The folder
holds the private bare repository, the source bundle, `request.json` and
`response.json`. `RemoteGateTransport` deletes it after every run, clearing the
read-only attribute that git sets on `pack-*.{idx,pack,rev}` and never
following reparse points. A delete that still fails (a file held open) logs
`remote_gate_local_transport_cleanup_failed run_id=...` and leaves the gate
result unchanged.

At most once per hour per backend process, the next dispatch also sweeps that
root: direct child directories named as 32 lowercase hex characters whose last
write is more than **26 hours** old are removed, and one
`remote_gate_local_transport_sweep removed=<n> failed=<m>` line is logged. Dev
and Stable share the root, so the name shape and the age are the only ownership
proof; the 26 hours cover the 24-hour gate budget plus the transport steps
around it. Files, other names and top-level reparse points are never touched.

AGT-3078 (12.10.2026): before this fix, the delete stopped at the read-only pack
files, so every dispatch left its full fetched pack behind - 681 folders and
56.2 GiB on the Stable host, 36 GiB of it from one day.

## 5. Shared project repositories: one pack, no interrupted transfers

Every project has one shared repository per host, `$RUNNER_WORKDIR/<project>/repo`,
and all task worktrees of the project use its objects. Each fetch can add a
pack that repeats existing objects, and a killed transfer leaves a `tmp_pack_*`
file. On 27.12.2026 runner-01 held 4.7 GB for a project whose complete pack
has 0.35 GB.

`runner/SharedRepositoryMaintenance.cs` (AGT-5445) cleans them. It runs in the
coding daemon after the salvage and worktree sweep: five minutes after start,
then every `RUNNER_SALVAGE_SWEEP_HOURS`, and only with
`RUNNER_SALVAGE_RETENTION=apply`. It does not need the Task Server.

| Step | When | What |
|---|---|---|
| Remove interrupted transfers | Every sweep | Deletes `tmp_pack_*`, `tmp_idx_*` and `tmp_rev_*` in `objects/pack` whose last write is older than one hour |
| `git gc --prune=2.weeks.ago` | At most once in 24 hours, with more than 10 packs or more than 3000 loose objects | Two threads, 256 MB window memory per thread, `nice -n 15` on Linux, stopped after 30 minutes |

Refs, remotes and worktrees stay. `gc.worktreePruneExpire=never` keeps the
metadata of every worktree, and unreachable objects survive for two weeks. The
deletion holds the repository gate that preparation and saving use. `git gc`
holds it only until its process has started, so a card never waits for it.

The start time of the last `git gc` per repository is written to
`$RUNNER_STATE_DIR/shared-repository-maintenance.json` before the run. A
restart, a failure or a timeout therefore does not repeat it within 24 hours.

Each action writes one line:

```text
shared-repository-maintenance project=PROJ-002 action=gc reason=completed packsBefore=17 packsAfter=1 bytesBefore=... bytesAfter=... seconds=...
```

| `action` | `reason` |
|---|---|
| `remove-temp` | `interrupted-transfer`, or `delete-failed` with `error=` |
| `gc` | `completed`, `timed-out`, or `exit-<code>` with `error=` |
| `skipped` | `below-threshold`, `ran-recently`, `low-disk-space` (less free space than the packs use), `disk-space-unknown`, `repository-busy` (a card held the gate), `inventory-failed`, `state-write-failed`, `failed` |

```bash
journalctl -u agent-runner --since '-1 day' | grep shared-repository-maintenance
```

## When `/tmp` fills up anyway

1. Measure before deleting, so the next card has a prefix breakdown:

   ```bash
   find /tmp -maxdepth 1 -mindepth 1 -user "$(id -un)" -mtime +1 \
     | sed 's#.*/##; s/[0-9a-f]\{8,\}.*//' | sort | uniq -c | sort -rn | head -20
   du -sh /tmp
   ```

2. Remove only what is provably residue - entries owned by the service account
   and untouched for more than a day:

   ```bash
   sudo -u agent find /tmp -maxdepth 1 -mindepth 1 -user agent -mtime +1 -exec rm -rf {} +
   ```

3. If a prefix in the breakdown is not on this page, it is a new leak: file a
   card with the prefix, the count and the owning component rather than adding a
   cron job.

## Host disk pressure and owned retention

The API samples the file systems holding `TaskRepository` and batch gate
evidence once a minute. Set
`DiskPressure:RunnerWorkRoot` and `DiskPressure:ContainerStoragePath` when those
paths are on other mounts. Runner heartbeats measure their work, state, review,
salvage, and visible container-storage mounts. Operations shows each file system
with free bytes and percentage. For the compatibility SSH gate host, the API's
minute sampler reads the filesystem containing `RemoteGate:Root` over the
configured SSH connection. The bridge preflights that filesystem before starting
a gate and waits above the warning limits after a critical reading. Operations
shows this host as `gate-ssh:<host>`; a missing work root uses its nearest existing
parent filesystem. A low-space finding includes measured product
consumers when the directory scan can finish.

A runner reads free space in every sample. It counts its worktree, log and result
archive folders in one background task, only while a disk is below a warning
limit and at most every 30 minutes. Samples carry the last finished folder sizes
and omit them until the first count finishes, so a size can be older than the
free space beside it.

The warning defaults are 20 GiB or 15% free. The critical defaults are 8 GiB
or 5% free. Either limit crossing is enough. Critical space pauses new coding,
review and gate claims on that host, and the API batch planner reports
`diskPauseReason`. Existing attempts continue. Admission reopens when every
measured file system rises above both warning limits. The four limits can be
set with `DiskPressure:WarningFreeBytes`, `WarningFreePercent`,
`CriticalFreeBytes`, and `CriticalFreePercent`.

`DiskPressure:RetentionDays` defaults to 14. Every six hours, the API removes
old `gate-evidence.jsonl` from published or abandoned batches whose members
are terminal, and rotated `cli-output.log.1` on completed or archived cards.
Pending batches, nonterminal members, and isolation evidence references are
kept.

The same `HostStorageRetention` pass owns abandoned instance directories under
`<local-state-root>/agentstudio/instances`. Cleanup requires the store to be
`batch-gates` directly below an identity in the exact instances directory
resolved by `LocalStateRoot`; a directory named `instances` elsewhere does not
authorize deletion. Links from the identity through the configured local state
root disable instance cleanup. Rejected roots are logged before any sibling
enumeration. Linux opens every ancestor with `openat(O_NOFOLLOW | O_DIRECTORY)`.
Before unlinking a child or origin file, cleanup moves it to a staging directory
beside the inspected instance. The kernel serializes this cross-directory claim
with other moves between parents on the same filesystem. A dedicated Linux
thread uses [Landlock](https://kernel.org/doc/html/v6.15/userspace-api/landlock.html)
rules layered over the pinned ancestors. The kernel denies a claim if the source
has moved outside the authorized hierarchy. Cleanup verifies original locations,
checks the identity of claimed directories, and checks the claimed metadata's
age before unlinking. An interrupted claim or failed restoration can leave a
`.retention-<token>` directory. The same age and content checks apply to that
directory on the next retention pass.
Windows directory handles deny rename until their children have been inspected
and removed. Platforms without the safe directory implementation skip instance
cleanup and log `reason=unavailable-instance-anchor`. Linux kernels without
enabled Landlock ABI 2 support (or with too few available policy layers for the root)
retain instances and log `reason=unavailable-deletion-confinement`.
`InstanceRetentionDays` is 14 days.
It always keeps the current identity, every instance with a batch manifest,
pending evidence, a persisted push reservation, or any unknown file. Only
empty directories and the `batch-state-origin` metadata are eligible, and all
inspected directories and metadata must be older than the retention age.
Links, unreadable state, and instances exceeding 10,000 inspected entries are
kept. Deletion is nonrecursive: evidence written during inspection prevents
removal. Events report the first 100 paths and their reasons, with totals for
every keep/delete reason in `instance-retention-summary`.

Host startup prepares only its own identity and never enumerates siblings.
For restore migration diagnostics, explicitly run:

```sh
dotnet backend/bin/Debug/net10.0/OrchestratorApi.dll --inspect-batch-state-instances /path/to/workspace /path/to/local-state-root
```

The state-root argument is optional and defaults to `LocalStateRoot.Resolve()`.
This read-only command reports `batch-state-unmatched-instance` for other
instances containing manifests. It inspects at most 10,000 entries across
instances and their batch folders, or two seconds of elapsed time, and reports
`limitReached` when truncated. It skips links and reports unreadable folders.
The time budget is checked between filesystem operations; a blocked disk call
can exceed it. A truncated report is not a complete inventory.

The runner's existing salvage sweep also removes clean worktrees and
runner result copies for
completed or archived cards after its configured `SalvageRetentionDays`, while
active attempts, lease markers, retained worktree markers, dirty worktrees, and
commits without a remote tracking copy are kept. Unknown card state is a keep
decision.

Remote review retention runs hourly, including while admission is paused. It
removes inactive `review-*` attempts older than 72 hours and then removes the
oldest inactive attempts until their combined size is within 20 GiB. The budget
includes associated temp directories and the configured review work root's
`-stale` sibling (`review-work-stale` for `review-work`). Set
`RUNNER_REVIEW_RETENTION_GIB` on each review role to change the budget. When
several containers have separate work mounts on one VM, divide the VM's desired
retention budget among them. Active namespaces, the current root's reusable
caches, links, and unrecognized folders are excluded. Known caches in the stale
sibling are abandoned data and join its age and size sweep; they are kept when
that sibling still contains a known active attempt. A cache or active attempt can therefore
still exhaust the disk; admission is the final protection.

Temp cleanup preserves `.owner` until child deletion succeeds. A failed delete
is retried by retention even when the work root no longer exists. If cleanup
continues to fail, inspect ownership and permissions in the container and the
logged path. Do not remove active attempt state. The presence of the cleanup
warning alone does not prove disk exhaustion or a permissions problem.

Disk-full command output and write exceptions settle as `ReviewInfra/DiskFull`.
The worker waits for space above warning before writing its result, and the
review executor waits before reporting it. The infrastructure successor uses
backoff and host admission, without charging the card's ordinary infrastructure
retry budget or opening a product finding. Operations retains the disk reason;
Needs you shows a host disk-space item until recovery. Existing gates already
classify disk-full output as `DiskFull` and use infrastructure retry handling.

For a low-space host, inspect `df -h`, `docker system df`, the review work and
stale roots, and the retention logs. Reclaim unused review images through the
verified rollout procedure, or remove specific unused images after confirming
the current and previous images. Build cache may be reclaimed with
`docker builder prune` during maintenance. Restore free space above both warning
limits so paused claims resume. Avoid broad volume pruning.

Container image and build-cache pruning belongs to the deployment tooling;
the product reports that mount but does not delete container images.

## Related

- [Linux runner host runbook](./setup/linux-runner-host.md) - service setup,
  `RUNNER_REVIEW_WORKDIR`, build-server isolation, workspace retention.
- [Runner domain](../system/domains/runner.md) - detached workers and the
  `/tmp` mount guard behind the `PrivateTmp=no` decision.
