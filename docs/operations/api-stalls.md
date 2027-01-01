# API stalls: measurement, causes and the stall alarm

What made the Studio API stop answering for tens of seconds on a real
workspace, what was changed, the numbers before and after, and how a stall
shows up now (AGT-3369).

## Request latency history and warnings (AGT-4954)

`GET /api/diagnostics/api-latency` uses the same access rules and security
profiles as `GET /api/diagnostics/api-stalls`. It takes no parameters and returns
JSON with `Cache-Control: no-store`. The top-level fields are:

| Field | Meaning |
|---|---|
| `asOfUtc` | UTC time used for both history windows. |
| `checkedAtUtc` | UTC time of the last warning evaluation, or `null` before the first check. |
| `lastHour`, `last24Hours` | Arrays of `{ method, route, p50Ms, p95Ms, maxMs, count }` for the latest 60 and 1,440 UTC minute buckets, including the current minute. Empty routes are omitted. Each array is sorted by descending `p95Ms × count`, then route and method. |
| `warnings` | The two watched routes, each with `method`, `route`, `thresholdMs`, `minimumCount`, `status` (`ok` or `warning`), and `raisedAtUtc` (`null` while clear). |

Duration measures the server-side request pipeline through handler completion,
including failed and unmatched requests. Route keys use the normalized
method and template from endpoint routing, like route usage. `unmatched`
covers requests without a template. The first 500 method/template keys include
reserved entries for board reads and card moves. Further keys roll up under
`other`. Both rollups have an empty `method`.

Each retained minute holds a count, sum, maximum and fixed histogram. The
percentiles use nearest rank, reported at the bucket's upper edge, capped by
the measured maximum. The default inclusive bucket edges in milliseconds
are 1, 20, 50, 100, 250, 500, 1,000, 2,000, 5,000, 10,000 and infinity. The
two configured thresholds replace the 2,000 and 5,000 ms edges so rounding
cannot change which side of a threshold a percentile falls on. History and
current warnings start empty at every API restart.

The middleware excludes streaming responses because their wall time depends
on how long clients stay connected or how many events they consume:

| Excluded response | Reason |
|---|---|
| SSE from `GET /api/operator/decisions/stream` | Operator feed subscription, with keep-alives. |
| SSE from `GET /api/search/stream` | Delivers progressively as search sources return. |
| SSE from `GET /api/devtools/update-stable/stream` | Streams the update process output. |
| Successful `GET /hubs/jobs` transport requests, HTTP/2 hub connections and protocol upgrades | SignalR connections and long polls wait for updates. Negotiation and send requests are measured. |

The monitor evaluates the most recent 15 minute buckets once a minute:

| Route | Strict p95 threshold | Minimum request count | Settings under `ApiLatency` |
|---|---:|---:|---|
| `GET /api/tasks/grouped` | 2,000 ms | 10 | `BoardReadThresholdMs`, `BoardReadMinimumCount` |
| `POST /api/tasks/{jobId}/move` | 5,000 ms | 3 | `CardMoveThresholdMs`, `CardMoveMinimumCount` |

A qualifying crossing produces one `api-latency-warning` log line and one
installation-wide `api_latency_warning` operator-feed item for that route.
The monitor retries an unsuccessful feed append on its next check. A warning
clears after 15 minutes of consecutive checks with enough requests and p95
at or below the threshold. Windows with insufficient traffic neither raise
a warning nor confirm recovery.

In **Operations**, the **Studio API responsiveness** panel refreshes once a
minute and shows the five highest hourly p95 values with their route, p95,
maximum and request count. Board-read and card-move warnings are shown
independently of the table ranking and the stall and memory states.

## Usage cockpit polls (10 December 2026, AGT-4952)

On Deploy 80 (`c003204c1`), a 40-second sample at 19:39 UTC attributed
10.6% of managed CPU to `GET /api/usage/cockpit`, including 10.2% in
`TokenLedgerMerge.WithoutDuplicates`. One live request took 568 ms. Every
visible Studio tab polls this route every 30 seconds.

The cockpit now retains one merged entry per project for the workspace's
current week. A changed project ledger, receipt summary, or attributed
workspace usage rebuilds that project's input. The first request of a new
week replaces the prior week's entries. The handler still computes time
windows, prices, freshness and the unattributed row on each request.

The runner could not read the live bus files or access the Docker socket, so
the production counts are unverified. The synthetic HTTP fixture uses
25,000 historical ledger entries, 24 workspace events attributed to one
project and one unattributed event. It uses the real store and reader. The
test host runs with hosted services disabled and a fixed clock. Each
measurement includes HTTP handling and serialization. Managed allocations
are process-wide deltas from `GC.GetTotalAllocatedBytes`.

| Warm request | Before wall time | After wall time | Before allocated bytes | After allocated bytes |
|---|---:|---:|---:|---:|
| First repeat | 347.090 ms | 27.201 ms | 109,075,344 | 94,920 |
| Median of 15 repeats | 217.506 ms | 3.010 ms | 109,064,096 | 94,160 |

The fixed-clock response matched byte for byte before and after the cache
change. The first repeat used 7.84% of baseline wall time and 0.087% of
baseline allocated bytes. The fixture and optional measurement output are in
[UsageCockpitEndpointTests](../../backend.Tests/UsageCockpitEndpointTests.cs).

## Batch gate read endpoints (10 December 2026, AGT-4942)

Deploy 80 CPU samples attributed substantial work to batch triage and batch
gate state. Both routes now reuse parsed gate and ledger records in a shared
64-entry least-recently-used cache. Gate or ledger writes advance the version
used by the next request. The routes evaluate claim expiry, pending push age,
and UTC-day selection at request time. Completed isolation evidence still uses
the metadata-aware reader from AGT-4943.

The runner had no live storage mount or Docker socket, so the production file
counts and production-sized latency could not be verified. The synthetic
fixture uses the same `batch-gates` and `gate-run-ledger` layouts and contains
two projects, 1,004 gate-store files (673,881 bytes), and 1,000 ledger files
(647,840 bytes). `OperatorBatchTriageTests.Measure_batch_read_routes` sends
requests to the authenticated ASP.NET test host and includes response
serialization in wall time. Timings are from an untraced run. File counts are
successful read-only file opens recorded in a separate `strace` run.

| Endpoint | First request before → after | Median of 15 repeats before → after | Gate-store file opens per repeat before → after | Ledger file opens per repeat before → after |
|---|---:|---:|---:|---:|
| One project’s batch gate state, default history | 148.22 → 56.97 ms | 31.17 → 2.51 ms | 666 → 0 | 1,262 → 0 |
| Operator batch triage across two projects | 100.04 → 42.59 ms | 75.51 → 3.43 ms | 2,407 → 0 | 2,524 → 0 |

The second request took 4.49 ms for state and 4.37 ms for triage. The slowest
repeats were 12.37 ms and 7.28 ms, respectively. A cache miss opened 403 gate
records and 1,000 ledger files for state, and 803 gate records and 2,000 ledger
files for triage. The response bodies matched the uncached baseline byte for
byte at the same fixed clock, including on the repeated requests.

## The finding (1 November 2026)

With `mem_limit: 8g` the API sat at about 6.5 GB and logged nothing for up to
61 seconds at a time. Users saw the backend go offline and online. The process
had about 1500 threads. Raising the limit to 20 GB was the immediate relief.

## Live operator evidence and follow-up (2 November 2026)

The operator sampled the live API on version `e00a40663` after the first
synthetic investigation. These measurements supersede the synthetic run's
cause attribution for the real incident. The live process was starved of
thread-pool workers; GC pauses were too short to explain the stalls.

| Measure | Live before this follow-up | After this follow-up |
|---|---:|---:|
| Health probe, once per second for 280 s | p50 < 1 ms; two stalls of 17 s and 20 s | Live replay pending |
| Thread-pool queue during a stall | +69 in 14 s; drained when worker count jumped by 13 | Live replay pending |
| Pool minimum / scan worker cap | 12 / 12 | 64 / 4 (configured limits) |
| Concurrent full workspace scans | Several; 3,190 folders took 6 to 16 s each | One (code limit) |
| `git-index-run` scans | 21 in 28 min; Agent Studio mean 10 s | One project folder per index run |
| GC pause | < 0.2 s per 2 s window | No new live measurement |
| RSS | About 3.5 GB | No new live measurement |
| Shared ext4 4 KB durable write | p50 54 ms; p99 0.93 s; max 1.17 s | No new live measurement |

`dotnet-stack` found 15 blocked pool workers. One waited for the PLINQ scan;
11 waited for `AttemptAuthorityService` or `ClientIdentityStore` monitors;
lock holders were doing filesystem calls from `RecordSeen`, runner
authentication, deployment column reads, and CLI log ingestion. This is why
limiting scans alone is insufficient. The pool minimum of 64 leaves at least
52 workers beyond a 12-processor scan or equivalent blocked group for health
and read requests. It is a reserve, not a concurrency target.

The first delivery added the detector, Operations panel, synthetic load harness,
30-minute before/after measurements, and allocation reductions described below.
This follow-up caps and serializes full scans, restricts Git index runs and
project-specific request paths to one watch path, raises the pool minimum,
coalesces identity and authentication last-seen writes onto a 30-second timer,
and verifies runner secrets outside the security store lock. Its source changes
have not yet been measured on the live production workspace. The synthetic
30-minute result below establishes the earlier implementation's result, not a
post-follow-up live result.

### Raw scan callers

| Caller | Trigger | Scope after follow-up |
|---|---|---|
| `TaskIndexCache` refresh | Watcher, mutation, safety TTL | Full scan; serialized |
| `GitStateIndexService.ReadTasks` | Repository index run | One watch path |
| `GitStateIndexService.SweepAsync` | Periodic safety sweep | Full scan once for all repositories |
| `AcceptedIntegrationBackstopHostedService` | Periodic reconciliation | Full scan; requires cross-project candidates |
| `HistoricalIntegrationVerificationSweep` | One-time migration | Full scan; requires terminal cards and duplicates |
| `TaskIntegrationRecordAddressResolver` | Request | Published archive-inclusive identity facts for scoped or unscoped ambiguity; one fresh target folder read before mutation |
| `OperatorCapacityEndpoints` | Request | Published archive-inclusive identity facts filtered by readable projects |
| `OperatorCandidateVerificationEndpoints` | Request | One watch path |
| `DeployService` failure-card reconciliation | Deployment event | One watch path |
| `PublishActionService.GetPanel` | Request | Cached archive-inclusive snapshot |
| `TaskScannerService` uncached fallback methods | Test or recovery | Full scan only without the production cache |

## How it was measured

The production API runs in a container this host cannot attach to, so the
measurement uses a synthetic workspace of the same size and the same load
shape, driven by the scripts in
[`scripts/api-stall-load/`](../../scripts/api-stall-load/):

- `generate-workspace.mjs` writes one project with 246 cards on the board and
  3,154 more in the archive. Each card has its prompt, `task.json`, pipeline
  record, run logs and results, so the workspace repository tracks about
  85,000 files. The code repository is a clone of this repository. Both
  remotes are local bare repositories.
- One API boot on that workspace backfills result scaffolds and integration
  verification records; the warmed state is committed and copied as the start
  state of every measured run, so before and after start from the same bytes
  (91,964 tracked files).
- `run.sh` boots a published API build (Release) on a copy of the warmed
  workspace, with a `PATH` that holds no agent CLI and a scratch `HOME`, then
  runs `drive.mjs` for 30 minutes: six board readers (grouped board, flat
  list, card detail), one writer moving cards between backlog and ready,
  commits on four agent worktrees and growing run logs every five seconds, and
  a `/healthz` probe every 250 ms. A probe slower than five seconds is what a
  user sees as the backend going offline.
- Alongside: `dotnet-counters` (`System.Runtime`, every 5 s), the OS thread
  count and RSS every 5 s, `dotnet-stack` every 5 minutes and `dotnet-gcdump`
  at 10 minutes and at the end. A 60-second `dotnet-trace` with the
  `gc-verbose` profile gave the allocation stacks.
- `summarize.mjs` turns a run directory into the numbers below.

The live production process was sampled from `/proc` for 25 minutes on
2 November 2026, already on the 20 GB limit: 105 threads on average
(maximum 144) and 3.4 to 4.0 GB RSS. The 1500 threads did not recur there or
in any synthetic run; see [Open points](#open-points).

## What the measurement showed

- **No thread explosion and no starved pool in the synthetic reproduction.** The API ran
  with 33 to 48 OS threads. In the stack snapshots most pool threads waited
  idle in the pool's semaphore; one thread sat in a synchronous Git call.
- **The synthetic run's pauses were garbage collection.** Before the change the API spent
  341 of 1,800 seconds in GC pauses (19 percent), up to 3.7 seconds in one
  five-second window. A 60-second allocation trace counted 14.6 GB allocated
  while the live heap stayed at 130 MB: almost everything allocated was
  garbage from re-reading and re-indexing cards that had not changed. The
  rebuilt index maps are larger than 85 KB, land on the large-object heap and
  trigger gen2 collections (16 per minute, reason `AllocLarge`).
- **Live heap by owner** (`dotnet-gcdump`, a few minutes into the load):
  129 MB before and 130 MB after, and still 130 MB at the end of the
  30-minute after run. The largest single objects are the file
  watcher's directory map (1.8 MB for the watched workspace tree) and the
  task index maps (about 0.3 MB each). No cache grew without a bound; the receipt
  memo added by this change holds a 67 KB map for 3,400 cards, and the
  timeline memo is capped at 4,096 folders.

Allocation by owner, inclusive MB in one 60-second `dotnet-trace` window
(steady state, same load):

| Owner | Before | After |
|---|---:|---:|
| Whole process | 14,583 | 7,890 |
| `TaskIndexCache.PublishCore` (one card's publication) | 3,121 | 344 |
| `TaskIndexCache.PublishCoreFacts` (index rebuild per publication) | 3,106 | 510 |
| `ProjectTokenLedger.LoadSnapshotUncached` (receipt walk) | 2,294 | 128 |
| `ReviewProjectionService.BuildLookup` (timelines) | 1,345 | 381 |
| `TaskIntegrationStatusService.BuildLookupCore` | 1,132 | 354 |
| `TaskIndexCache.AddCoreAliases` | 978 | 143 |
| `TaskGitSignature.For` | 965 | 596 |
| Watcher republication (`NotifyCoreFileChanged`) | 832 | 175 |
| `ProjectGitGraphService.BuildInventorySnapshot` | 726 | 84 |
| GC pause inside the window | 13.6 s | 5.4 s |

## What changed

| Cause | Change |
|---|---|
| A watcher event for a `status.md`, `prompt.md` or `timeline.jsonl` write the API had already published triggered a second full core publication. | `TaskIndexCache.NotifyCoreFileChanged` skips a sidecar whose length and write time the published record already carries, like it already did for `task.json`. |
| Every core publication rebuilt the identity map with per-card LINQ, sorted with LINQ, rebuilt three alias strings per card and allocated three comparison arrays per card. | `PublishCoreFacts` builds the same maps with plain loops and one array sort; alias keys are cached per immutable record; `TaskCoreRecord.WithDependencies` compares in place before it allocates. |
| The token ledger re-read and re-parsed `task.json` of every card, archive included, whenever the task index moved. | `ProjectTokenReceiptReader` keeps each folder's parsed receipt against the file's length and write time and forgets removed folders. |
| The board's Git projection re-parsed the whole timeline of every board card on every index run. | `ReviewProjectionService` keeps parsed timelines against the file's length and write time, bounded to 4,096 folders. |
| The integration verdict resolved the repository root once per card, and each resolution re-bound the `WatchPaths` configuration. | `TaskIntegrationStatusService` resolves it once per watch path per computation. |
| The Git inventory matched every branch against every card and read each card's review subject once per branch. | `ProjectGitGraphService.BuildTaskByBranch` indexes each card's branch names once. |
| The Git signature of a card was serialized to a string and then encoded. | `TaskGitSignature` hashes the UTF-8 JSON directly; the hash is unchanged. |

## Numbers before and after

Two 30-minute runs on 2 November 2026, same host, same warmed workspace,
same driver; only the published API build differs. Raw files, counters and
trace reports are in the task's `results/measure/` folder.

| Measure | Before | After |
|---|---:|---:|
| `/healthz` probes slower than 5 s (stall) | 2 | **0** |
| Longest probe | 6.2 s | 3.9 s |
| Probes slower than 1 s | 176 | 13 |
| Probe p50 / p99 | 28 ms / 2,007 ms | 3 ms / 353 ms |
| Longest late tick seen by the stall detector | (not present) | 3.7 s, 9 warnings, none at 5 s |
| GC pause, total over 30 min | 341 s (19 %) | 113 s (6 %) |
| Longest GC pause per 5 s window | 3.7 s | 1.2 s |
| gen2 collections | 242 | 611 (shorter) |
| Board read (grouped) mean / max | 954 ms / 6.5 s | 83 ms / 6.3 s |
| Card move mean / max | 6.7 s / 19.5 s | 1.8 s / 15.7 s |
| Requests served in 30 min | 10,706 | 19,778 |
| Allocation per second / per request | 88 MB/s / 15 MB | 115 MB/s / 10 MB |
| CPU (cores, mean) | 0.41 | 0.69 |
| OS threads mean / max | 38 / 48 | 33 / 48 |
| RSS mean / max | 766 / 1,042 MB | 751 / 1,036 MB |
| Live heap (gcdump) | 129 MB | 130 MB |

The first delivery's after build served almost twice the requests in the same time, which is
why its CPU and allocation per second are higher; per request it allocates a
third less, and the process no longer pauses for more than four seconds.

## The stall alarm

`ApiStallDetector` (hosted service, every API host) waits 500 ms on a timer in
a loop. The continuation runs on the thread pool, so a stop-the-world GC pause
or a starved pool makes it run late. A tick that runs at least one second late
logs a warning, here a line from the after run:

```text
api-stall delayMs=1758 level=Warning gcPauseMs=524 threadPoolThreads=19 pendingWorkItems=6 processThreads=45
```

`gcPauseMs` is the GC pause time since the previous tick. A large value means
a GC pause; a small one with many `pendingWorkItems` means a starved pool.
The detector keeps the last 50 stalls and the longest delay since start.
`GET /api/diagnostics/api-stalls` serves them (every security profile), and
Operations shows them in the **Studio API responsiveness** panel: quiet while
nothing is recorded, **Slow** for a late tick of one second or more, and
**Stalled** for a delay of five seconds or more within the last hour.

## Memory footprint census (AGT-4651)

`GET /api/diagnostics/memory-footprint[?fresh=true]` (every security profile)
returns a `MemoryFootprintReport`:

| Field | Meaning |
|---|---|
| `takenAt` | When the census ran. |
| `gen2HeapBytes`, `totalHeapBytes`, `totalAllocatedBytes` | GC heap figures at that time. |
| `ownersScanned` | Static fields and resolved singletons walked. |
| `singletonsAvailable` | `false` when the service container could not be read; only static fields were walked. |
| `duration` | How long the walk took. |
| `largest` | Top 10 entries, largest first: `owner`, `field`, `collectionType`, `items`, `estimatedBytes`. |

The response is cached: `MemoryFootprintCensusService` runs a census every
five minutes, logs it as one `memory-footprint ...` line and serves that last
report. Before the first pass, or with `fresh=true`, the request runs a new
census synchronously (and replaces the cached one). `items` is the exact
count; `estimatedBytes` is an estimate from a sample of at most eight items per
collection level, extrapolated to the count, so use it to rank owners, not as
an exact retained size.

The memory monitor names the same owners when the API passes 70 % of its
memory limit; see [api-memory.md](api-memory.md).

## Sample managed CPU stacks

Send `POST /api/diagnostics/cpu-sample` to sample the backend process that
runs the Git integration classifier and hosting-slot reconciliation. For the
standalone Task Server process, send
`POST /api/v1/studio/diagnostics/cpu-sample` with its management-scoped
principal credential and the Studio session. Both routes require a signed-in
Owner or Operator. The process records the requesting user in its audit log
before starting EventPipe.

A successful response is plain text with the 20 most frequently sampled named
managed stacks, leaf first. The collection window is 10 seconds. Only one
capture can run per process. A concurrent request returns HTTP 409, and an
unavailable diagnostics socket or a capture that exceeds the size or time
budget returns HTTP 503. The route samples the serving process through its own
runtime diagnostic socket and requires no diagnostic executable.

Managed-mode sample counts include some wait and spin frames. Use OS CPU time
over the same window to measure cores, and use the stacks to attribute work.

## Delivery reconciliation and board integration lookups (AGT-4941)

A local fixture used 1,900 real task folders and a Git checkout. It held
1,840 Completed cards, 57 in Human Review, and three in Auto Review. All
had integrated delivery commits. The task index and repository were warm
for the reconciler timings. The baseline warmed every card through the
projection before the first pass. The incremental run primed one card and
measured the projection separately with a fresh service.

| Operation | Baseline wall time | Incremental wall time | Baseline cards computed | Incremental cards computed |
|---|---:|---:|---:|---:|
| First reconciler pass | 166.3 ms | 389.3 ms | 1,900 | 1,900 |
| Unchanged reconciler pass | 184.1 ms | 5.8 ms | 1,900 | 0 |
| First integration projection lookup | 396.6 ms | 146.2 ms | 1,900 | 1,900 |
| Unchanged integration projection lookup | 131.5 ms | 4.3 ms | 1,900 | 0 |

The unchanged pass took 1.5% of the incremental run's first pass. The
projection test checks that all 1,900 integration and merge results are
reused. The first incremental pass also populated its card caches.

Each completed pass emits one `delivery-chain-reconcile-summary` with
`scanned`, `recomputed` and `elapsedMs`. The recomputed count records
fresh delivery facts. It excludes retries of effects already decided from
those facts. A target ref change invalidates card results that depend on the
changed repository and branch, including secondary repositories on
multi-repository cards. If all scanned cards need new facts because their
target-ref fingerprints changed, the summary includes
`recomputeReason=target-refs-changed-for-all-cards`.

## Automatic tag scans (AGT-4951)

On 10 December 2026, Deploy 80 (`c003204c1`) showed 1,128, 5,103 and
3,460 samples in `AutoTagCreationWorker.ScanOnceAsync` across three 10-second
CPU captures. About 110 cycles over six hours classified zero items and
deferred 358 to 361 each time. The start-to-start interval was about 172
seconds, including a 120-second wait.

The local fixture ran the automatic worker against 3,869 real task folders
including archive, with 7,318-byte prompts, 111 Dossiers, 843 wiki pages and
358 unchanged items in backoff. It used a warm task index, a fake clock and
classifier, and three measured cycles after one warm-up cycle. Allocation
counts are process-wide .NET allocated bytes. The read counts cover direct
classification capture reads of prompts, Dossier entries and wiki pages.
The baseline also rebuilt the wiki cache, which performed additional I/O.

| Unchanged automatic cycle | Wall time, median (range) | Allocated bytes, median | Prompt / Dossier / wiki reads |
|---|---:|---:|---:|
| Full capture | 5,488.77 ms (4,061.20–6,805.63) | 1,029,781,400 | 3,869 / 111 / 843 |
| Inventory and file stamps | 35.59 ms (33.61–35.79) | 7,341,312 | 0 / 0 / 0 |

The median fell to 0.65% of baseline. Both versions deferred all 358 items
and classified none. The automatic worker uses the wiki inventory published
by the existing watcher and publication paths. Within a running process it
uses matching content stamps and classification inputs to reuse a verified
refusal, with a fresh budget check and a route preview for route-specific
quarantines. The first cycle after restart verifies persisted failures from
content as needed. The `auto-tag-cycle` line reports `backoff` and
`quarantined` alongside the total `deferred`.

## Test evidence ancestry (AGT-4950)

On 10 December 2026, two ten-second managed CPU samples on Deploy 80
attributed 5,676 of 5,837 and 6,528 of 9,988 named samples to
`TestRunService.BuildLookup`. The live `GET /api/projects/Agent%20Studio/test-runs`
request took 17.8 seconds and returned zero runs.

`TestRunServiceTests.BuildLookup_ProductionFixture` uses 2,000 distinct card
anchors near the tip of a 12,000-commit Git history with 2,000 merges. Fifty
cards have task-scoped build gate evidence. Both variants measured one cold
`BuildLookup` call using elapsed wall time and managed bytes allocated on the
calling thread. Fixture setup and evidence serialization were outside the
measurement. The calls ran on the same host with .NET 10.0.9 and Debug builds.

| Project runs | Before wall time | After wall time | Before allocated bytes | After allocated bytes |
|---:|---:|---:|---:|---:|
| 0 | 3,569.475 ms | 168.405 ms | 2,594,628,968 | 65,485,680 |
| 20 | 4,041.876 ms | 331.459 ms | 2,603,356,392 | 102,129,256 |

With zero runs, the cold call used 4.7% of the baseline wall time and 2.5% of
the allocated bytes. The field-by-field evidence, including ordered sources,
matched the baseline for all 2,000 cards in each variant. With zero runs, the
lookup computed ancestry only for the 50 task-scoped source commits. Both
variants computed zero additional results after a card state change.

AGT-5410 replaced the ancestor maps of this change by answers per pair of
commits, described next.

## Test evidence pair answers (AGT-5410)

On 27 December 2026, a 25-second CPU profile of the live API attributed 25.6%
of the managed CPU time to the ancestor maps of `TestRunService.BuildLookup`.
`GET /api/projects/PROJ-002/test-runs` took 28.8 seconds and returned zero
runs. About 4,500 review commits each needed a map of about 2.3 MB, so the
160 MiB budget evicted every map before its next use. Each rewrite of
`packed-refs` also discarded all maps.

`TestRunAncestryCache` now keeps one answer per pair of commits: the distance
from a source to a target, or "not contained". Review commits ask only for
the anchor of their card, and for its integration merges when the anchor is
not contained. Test runs ask the same for every card, and the reverse
distance for the cards they do not contain. One breadth-first walk answers
all open pairs of a source and ends when every target is found. Reverse
distances are walked from the side with fewer commits.

The history behind a full commit id does not change, so an answer stays valid
as long as the process runs. The key contains the two commits and a digest of
the common Git directory and the replace refs, loose and packed. A move of a
card or a rewrite of `packed-refs` with the same replace refs walks nothing.
Shallow repositories, grafts and `reftable` stay uncached.

The answers have a budget of 16 MiB at about 256 estimated bytes per entry: 4 MiB for
review commits (about 16,000 pairs) and 12 MiB for test runs (about 49,000
pairs). The shares are separate so that many test runs cannot evict the review
answers. A board whose run pairs exceed their share repeats at most two walks
per run commit and lookup. The memory monitor reports both shares under the
owner `TestRunService`.

`TestRunAncestryCacheTests.KnownPairs_AreNotWalkedAgain_OnALargeBoard` counts
the walks on a history of 13,000 commits with 2,000 cards and 5,000 reports.
`TestRunServiceTests.BuildLookup_KnownPairs_AreNotWalkedAgain` repeats it
through `BuildLookup` with real Git (`MachineBound`, so routine runs skip it).

## Open points

- **The 6.5 GB heap and the 1500 threads did not reproduce.** The synthetic
  workspace has the incident's card and file counts, but its live heap is
  130 MB and it never exceeded 48 threads. Production cards carry larger logs
  and receipts, and production Git talks to real remotes with a 30-second
  timeout per call. Each synchronous Git call holds a pool thread plus two or
  three reader threads (`GitNetworkProcessRunner`), so many slow network
  calls at once are a plausible source of the thread count; the load here had
  local remotes only. Every `api-stall` warning now carries the GC pause, the
  pool's thread count and its queue, so the next production stall says which
  of the two it was. Take a `dotnet-gcdump` inside the container when RSS
  passes 4 GB to settle the heap question.
- **Remaining allocators after this change:** the Git index's per-card
  signatures (`TaskGitSignature`, 0.6 GB per minute), the full workspace
  rescans of `TaskIndexCache.Refresh` on the 30-second safety TTL and on
  mutations, and the wiki content snapshot (0.65 GB per minute).
- **Single slow requests remain.** A card move still takes up to 16 seconds
  at the tail and a board read up to 6 seconds; the process itself no longer
  stalls, but those requests wait on locks and full rescans.
- The live production process sampled from `/proc` on 2 November 2026 (20 GB
  limit): 105 threads on average, maximum 144, RSS 3.4 to 4.0 GB, one restart
  at 06:40 UTC during the 25-minute window.
