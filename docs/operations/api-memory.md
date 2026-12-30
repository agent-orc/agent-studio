# API memory: the 6 December 2026 OOM, the 7 December allocation churn, the warnings and the GC settings

What made the Studio API run out of memory on runner-01, what was changed,
the memory measured before and after against its container limit, how the API
now warns before it runs out, and how to take a heap dump of the production
container (AGT-4744). Then the production measurement of 7 December, which
showed that the pressure came from allocation churn rather than retained
data, the churn warning, the production-shaped load test, the method to
repeat the diagnosis, and the decision on GC settings (AGT-4797). The stall
side of the API is in [api-stalls.md](api-stalls.md).

## The incident (6 December 2026)

Container `agent-studio-website-api-1` on runner-01, image
`v0.9.5-79fb2bfb4`, memory limit 20 GiB (`STUDIO_API_MEMORY_LIMIT`). .NET
caps its heap at 75 % of the container limit, here 15 GiB.

| Time (UTC) | Observation |
|---|---|
| 17:17:53 | API started. |
| 20:32:22 | The integration lane starts retrying the held push of AGT-4732 about every 15 s (AGT-4735). |
| 21:54:00 | First `System.OutOfMemoryException`; 146 in three minutes. The line before it: `runner-artifact-ingest taskKey=AGT-4719 ... uploaded=1`. |
| 21:56 | 16.1 GiB, 938 % CPU, host load 101.87 on 12 cores. |
| 21:57:25 | Operator restart. |
| 21:59:49 / 22:01:54 | 8.8 GiB / 12.4 GiB after the restart. The first four minutes logged 3,595 `git-info` lines, 691 `published-gate-evidence backfilled`, 93 slow `/api/tasks/grouped` reads and 43 slow Git spawns. |

The repeated stack ended in `TaskIndexCache.Refresh` ->
`JsonSerializer.WriteBytes`: the allocation that met the heap limit, not
necessarily the owner of the memory.

## What is and is not established

- **No production heap dump exists yet.** The task host of AGT-4744 cannot
  reach runner-01, so the dump the card asks for was not taken. Take it with
  the [procedure below](#heap-dump-of-the-production-api) once after startup
  settles and once above 12 GiB, and add the dominant retained types and their
  roots here. Until then the owner of the 12.4 GiB is not proven.
- **The board index is not that owner at this size.** A synthetic workspace
  with 4,400 cards (2,001 on the board) under six-minute board load kept a
  live heap of 221 to 348 MB in two `dotnet-gcdump` reports; the largest
  owners were the task index maps at about 9 MB each. The production heap
  growth comes from work the synthetic load does not have (see the table
  below).
- **The AGT-4719 upload was small.** Its result files total about 1.2 MB, so
  the ingest that preceded the first exception did not exhaust the heap by
  itself.

## Causes found and changed

| Cause | Evidence | Change |
|---|---|---|
| The gate-evidence backfill repeated its work on every start and dropped real gate records. It stamped each backfilled entry with the time of the repair, so old receipts became the newest entries, and the store keeps 200 per branch. | 691 entries backfilled in the first four minutes, against a bound of 200: at least 491 were dropped again in the same run and came back at the next start, each time pushing out entries recorded by real pushes. | `PublishedGateEvidenceBackfill` stamps an entry with the time its receipt was written. `PublishedGateEvidenceStore.Append` refuses, without a write, an entry the bound would drop at once. A restart now adds nothing that is already settled. |
| The index refresh serialized every changed card's core record into a new byte array to hash it. | The `JsonSerializer.WriteBytes` frame of the incident stack. | `TaskCoreRecord.VersionOf` serializes into a per-thread buffer: 344 instead of at least 4,389 bytes allocated per card (`TaskCoreRecordVersionTests`). The validator is unchanged. |
| Artifact ingest decoded each upload into one array and hashed its base64 through one UTF-8 copy. | `ArtifactIngestionEndpoints.WriteArtifacts`, `AttemptAuthorityService.Hash`. | The upload is decoded in 64 KB chunks into a temporary file that is renamed into place; the digest is computed in chunks to the same value. A 12 MiB artifact allocates less than 1.5 MiB on the request thread. The JSON request itself (at most 25 MiB, `Security:MaxRequestBodyBytes`) is still read whole; text artifacts are still redacted as a whole file within the per-file limit. |
| The Git SHA-range cache was bounded to 512 entries but not by size, and its entries are whole range diffs and file contents. | `GitService` `_shaRangeCache`. | A 64 MiB budget and an 8 MiB limit per entry; a larger answer is returned and not kept. |
| The Git status cache kept one answer per card ever opened, although an answer expires after one second. | `GitService` `_statusCache`. | Expired answers are removed when a new one is stored. |
| AGT-4798: four caches were bounded by entry count only, or not at all, while their entries are large strings and byte arrays. The 7 December 2026 gcdump showed about 1.2 GB of retained large strings and byte arrays in caches like these. | `GitService` `_shaRangeCache` (its AGT-4744 estimate charged 256 bytes per commit, so commit bodies were not counted) and `_headKeyedCache` (256 entries of any size), `BoardReadConcurrencyGate._bodies` (24 bodies of about 8.5 MB), `GlobalSearchIndexes._taskText` (every card). | Each cache has a byte budget and evicts the least recently read entry above it; see [Cache byte budgets](#cache-byte-budgets-agt-4798). |

### Checked and not changed

- **Held-push retry loop (AGT-4735).** Each attempt allocates and drops its
  work: `git ls-tree -r` of the runtime asset tree (at most 8 MiB of output),
  the merge and the gate run. Across attempts it keeps one line per retry in
  the card's `integration-lane-events.jsonl` and the bounded replay list in
  `RemoteDeliveryIntegrationCoordinator`. It is CPU and allocation churn, not
  retention; AGT-4735 owns the loop.
- **Board bodies.** `BoardReadConcurrencyGate` kept at most 24 serialized
  board bodies (8.5 MB each on Stable), about 200 MB. AGT-4798 bounds them by
  bytes as well (64 MiB by default).
- **Board merge signal.** `BoardMergeStatusService` keeps one pair of
  ancestor SHA sets per repository, replaced when the branch moves.

## Measured footprint

Measured on 6 December 2026 on the AGT-4744 task host (28 cores), with the
synthetic workspace of [`scripts/api-stall-load/`](../../scripts/api-stall-load/)
at 4,400 cards (`--board 2000 --cards 4400`). Each run boots the published
Release API, waits 90 seconds, takes a `dotnet-gcdump`, drives five minutes
of board load (12 readers, one writer, agent churn) and takes a second dump.
The heap limit was set to that of a 20 GiB container
(`DOTNET_GCHeapHardLimit=0x3C0000000`, 15 GiB). The raw reports are in the
task results (`memory-measurement/`).

| Measure (limit 20 GiB) | Before (`2bc014b29d`) | After (AGT-4744) |
|---|---:|---:|
| Startup peak RSS, first 110 s | 1,239 MiB (6.0 %) | 1,218 MiB (5.9 %) |
| RSS after five minutes of load (steady state) | 1,439 MiB (7.0 %) | 1,474 MiB (7.2 %) |
| Peak RSS | 1,479 MiB (7.2 %) | 1,526 MiB (7.5 %) |
| Live heap after startup (gcdump) | 221 MB | 224 MB |
| Live heap after load (gcdump) | 348 MB | 348 MB |
| Requests served / errors | 5,593 / 0 | 5,524 / 0 |

Both builds stay below 10 % of the limit on this workspace, so the synthetic
run is the floor, not the production figure. The production steady state and
startup peak against the 20 GiB limit are to be read from the memory monitor
after the next deploy (`startupPeakBytes`, `peakBytes`, and the
`api-memory-pressure` lines); the card's target is below 50 % (10 GiB) during
startup and over 24 hours.

## Allocation churn: production, 7 December 2026

Measured by the operator on runner-01 against the live API at commit
`a01bcc72c1` (image of that day), with the [method below](#diagnosing-allocation-churn-on-the-production-api).

| Measure | Value |
|---|---|
| Working set | 11.3 GiB |
| GC committed | 9.8 to 10.2 GiB, of a 15 GiB heap hard limit (container limit 20 GiB) |
| Live objects after a full GC (`dotnet-gcdump`) | 2.24 GB |
| Allocation rate | 1.1 to 1.75 GiB per second, 24 % of it large objects (85 KB or more) |
| Gen2 collections | about one every 5 seconds |
| Time paused in GC | about 10 % |
| Large object heap | 5.75 to 6.0 GiB, 1.0 GiB of it fragmentation |

Most of the memory was garbage waiting for collection, not data the API keeps.
The AGT-4744 monitor saw only the footprint (working set 56 % of the limit,
below its 70 % warning), so it stayed quiet.

Share of all allocated bytes by first application frame (15-second
allocation trace):

| Site | Share | What it allocates | Follow-up |
|---|---:|---|---|
| U1 `OverlapComparisonSet.IsCurrentCard` | 38 % | `File.ReadAllText` and `JsonDocument.Parse` of every card's `task.json`, about three times per live card for every Ready card on each coding-capacity read | Fixed by AGT-4792 |
| U2 `AttemptAuthorityService.LoadArchive` via `LoadCachedArchive` | 27 % | Whole archive shards (up to 32 MB) parsed again for each history read of a completed card; the cache held four shards | Fixed by AGT-4793 |
| U5 `TimelineLog`, `BoundedFileRead`, `OrchestratorLog` | 10 % | Log tails and whole orchestrator logs re-read per request | Open |
| U3 `OrchestrationRolloutStore` | 8 % | `.orchestration-rollout.json` read whole for each shadow comparison | Open |
| U4 `AttemptAuthorityService.ResolveSubject` | 6 % | Review subject deserialized on every projection read | Open |
| U6 `TaskGitSignature` | 3 % | SHA-256 over a serialization of each card | Open |
| U7 `HostTelemetryStore.Append` | 2.5 % | The whole telemetry file read and rewritten per heartbeat | Open |
| Board rebuild, core index, wiki fill, message bus | at most 0.1 % each | | |

Data shape of that day: 3,778 `task.json` files (45 MB) in the Agent Studio
workspace; 734 attempt authority archive shards in `workspace/.metadata`
(706 hourly `attempt-authority.archive-yyyy-MM-dd-HH.json` and 28 daily,
208 MB in total, the largest 32 MB); FileSystemWatchers on 27,681
directories. The AGT-4744 synthetic load had no runner claims and no archive,
which is why it did not show U1 and U2.

## Diagnosing allocation churn on the production API

Use this when the `api-memory-churn` warning fires, or when the working set is
high but a heap dump shows little live data. The tools run on the host, not in
the container; they talk to the runtime through its diagnostic socket, which
the container keeps in `${STUDIO_DATA_DIR}/api-tmp` (its `/tmp`).

1. **Install the tools once on the host**, next to a .NET runtime of the same
   major version:
   `dotnet tool install --tool-path /opt/dotnet-diag dotnet-counters` (and
   `dotnet-gcdump`, `dotnet-trace`). Set `DOTNET_ROOT` to the host runtime if
   the tools do not find it.
2. **Find the socket** as root. Either through the data directory, as in the
   [heap dump procedure](#heap-dump-of-the-production-api), or through the
   process: `ls -t /proc/<pid>/root/tmp/dotnet-diagnostic-*-socket | head -n 1`,
   where `<pid>` is the API's host process id (`docker top`). Every tool takes
   `--diagnostic-port "<socket>,connect"`.
3. **Counters (a minute, no pause).**
   `dotnet-counters monitor --diagnostic-port "$sock,connect" --counters System.Runtime`
   shows allocation rate (`dotnet.gc.heap.total_allocated`), collections per
   generation (`dotnet.gc.collections`), time paused (`dotnet.gc.pause.time`),
   heap size per generation including the large object heap, and its
   fragmentation. Allocation in GiB per second with a gen2 collection every
   few seconds is churn; a large gen2 that keeps growing is retention.
4. **Live data (one dump).** `dotnet-gcdump collect` as in the heap dump
   procedure. It forces a full blocking collection and pauses the API for
   several seconds; take one, not a series. In the report, size times count is
   the bytes per type; the total is the live heap. Compare it with GC
   committed: a large gap is garbage, not data.
5. **Allocation sites (15 seconds).**
   `dotnet-trace collect --diagnostic-port "$sock,connect" --duration 00:00:00:15 --clrevents gc --clreventlevel verbose -o /var/tmp/alloc.nettrace`
   records the GC `AllocationTick` event (about one per 100 KB allocated) with
   its stack. Group the sampled bytes by the first frame in an `AgentStudio`
   namespace: `dotnet run -c Release --project tools/alloc-sites -- /var/tmp/alloc.nettrace`
   prints the share, the bytes and the large-object share per site (a small
   console tool over `Microsoft.Diagnostics.Tracing.TraceEvent`; build it where
   NuGet is reachable and copy the output if the host has no SDK). PerfView's
   "GC Heap Alloc Ignore Free" view gives the same grouping on Windows.
6. **Record the result here** with the date, the deployed commit, the
   counters, the live heap and the top sites, as in the section above.

## The memory warning

`ApiMemoryMonitor` (hosted service, every API host) reads the process every
15 seconds:

- **Used**: the larger of the process working set and the GC's committed
  bytes.
- **Limit**: the innermost cgroup v2 `memory.max` of the process; without
  one, the memory the GC may use (`limitSource` `cgroup` or `gc-available`).
- **Container figure**: `memory.current` minus `inactive_file`, as
  `docker stats` shows it. It includes Git and build-gate child processes and
  file cache, so it is shown but never alarms.

At 70 % of the limit it raises a warning, at 85 % a critical event. Each level
is raised once per crossing: the warning again only after usage fell below
65 %, the critical event again only after it fell below 70 %. A raised level:

- logs one line with the largest long-lived owners from the
  [memory footprint census](api-stalls.md#memory-footprint-census-agt-4651):

  ```text
  api-memory-pressure level=warning percent=72.5 usedMiB=14848 limitMiB=20480 limitSource=cgroup gcHeapMiB=13414 gcCommittedMiB=14540 containerMiB=16179 top=TaskIndexCache._folderFacts items=4017 est=300.0MiB; ...
  ```

- appends one installation-wide operator-feed event: topic
  `api_memory_pressure`, no project, severity `Warn` (critical: `High`), tags
  `api-memory`, `installation`, `level:<level>`, the crossing as payload. An
  event that could not be appended is sent again on the next reading;
- logs `api-memory-recovered` once usage fell below 65 %.

`GET /api/diagnostics/api-memory` (every security profile) serves the reading:

| Field | Meaning |
|---|---|
| `status` | `ok`, `warning` or `critical` for the current reading. |
| `usedBytes`, `limitBytes`, `limitSource`, `percent` | The current reading. |
| `gcHeapBytes`, `gcCommittedBytes`, `containerUsedBytes` | Context; `containerUsedBytes` is null outside a limited cgroup. |
| `peakBytes`, `peakAtUtc` | Highest reading since start. |
| `startupPeakBytes`, `startupWindowMinutes` | Highest reading in the first ten minutes. |
| `lastCrossing` | The last raised level: time, level, reading and `topConsumers` (`owner`, `field`, `items`, `estimatedBytes`). |
| `boundedCaches` | Every bounded cache of a service created so far: `owner`, `cache`, `entries`, `estimatedBytes`, `limitBytes` and `limitEntries` (null when that axis is not bounded), `onMiss` (where an evicted entry is read again). AGT-5414 adds `hits`, `misses` and `evictions` since the cache was created, and `lastHour` with `requests`, `hitRatePercent` (null without a request), `evictionsPerHour` and `windowMinutes`. All four are null for a cache without counters; `lastHour` is also null before the first check. AGT-5681 adds `callers`, null for a cache that does not count them: at most ten call sites (`caller` as `Type.Member`, `requests`, `misses` since the cache was created), most misses first. See [derived results per log](#derived-results-per-log-agt-5681) and [bounded caches](#bounded-caches-agt-4799). |
| `cacheFindings` | AGT-5414: the open findings of caches without effect, oldest first: `detectedAtUtc`, `owner`, `cache`, `limitBytes`, `limitEntries`, `entries`, `requests`, `hitRatePercent`, `evictionsPerHour`, `windowMinutes`, `onMiss`, with the numbers of the check that raised it. Empty when there is none. See [cache without effect](#cache-without-effect-agt-5414). |
| `warningPercent`, `criticalPercent`, `intervalSeconds`, `startedAtUtc`, `checkedAtUtc` | Thresholds and timing. |
| `churnStatus` | `ok`, or `warning` while a churn warning is raised (below). |
| `allocationBytesPerSecond`, `gen2PerMinute`, `gcPausePercent` | Bytes allocated per second, gen2 collections per minute and the share of wall time the GC paused the process, averaged over `churnWindowSeconds`; null before the second reading. |
| `churnWindowSeconds`, `churnWindowMinutes` | The span the averages cover now, and the configured window. |
| `allocationWarningBytesPerSecond`, `gen2WarningIntervalSeconds` | The churn limits; 0 means that warning is off. |
| `lastChurnCrossing` | The last churn warning: time, the three averages, the window, `reasons` (`allocation`, `gen2`), GC heap and committed bytes. |
| `caches` | AGT-4798: the byte-budgeted caches. `estimatedBytes` and `budgetBytes` are the sums; `items` holds one entry per cache with `name`, `owner`, `entries`, `estimatedBytes`, `budgetBytes` and `estimateMethod`. Read when the snapshot is served, not every 15 seconds. A host before AGT-4798 omits the field. |
| `fileWatches` | Directories the file watchers cover: `watchers`, `watchedDirectories`, `excludedSubtrees` and `owners` (`owner`, `watchers`, `watchedDirectories`, `excludedSubtrees`), largest first. See [File watchers](#file-watchers-agt-4800). |

Operations shows the reading in the **Studio API responsiveness** panel:
**Memory normal**, **Memory high** from 70 %, **Memory critical** from 85 %,
the directories the file watchers cover per owner, and, after a crossing, when
it happened and the largest owners. The `api-memory-pressure` line carries
`watchedDirectories` as well. Below the memory line, the churn line shows the
three averages with **Churn normal** or **Churn high**. Below the reading a
table lists each budgeted cache with its entries, estimated MiB and budget
MiB; hovering a cache name shows its estimate method. A second table lists the
eight largest bounded caches with entries, size and limit.

### The churn warning (AGT-4797)

The footprint shares above cannot see the 7 December pattern: the working set
stayed at 56 % while the API spent a tenth of its time collecting garbage.
Each reading therefore also takes the GC's running totals
(`GC.GetTotalAllocatedBytes`, `GC.CollectionCount(2)`,
`GC.GetTotalPauseDuration`), and the monitor averages them over the churn
window. When the readings cover the whole window and either average passes
its limit, the monitor:

- logs one line:

  ```text
  api-memory-churn level=warning reasons=allocation,gen2 allocMiBPerSecond=1229 gen2PerMinute=12 gcPausePercent=10.2 windowSeconds=300 allocLimitMiBPerSecond=500 gen2LimitSeconds=30 gcHeapMiB=4096 gcCommittedMiB=10240 usedMiB=11571
  ```

- appends one installation-wide operator-feed event: topic `api_memory_churn`,
  no project, severity `Warn`, tags `api-memory`, `installation` and
  `churn:<reason>`, the crossing as payload; an event that could not be
  appended is sent again on the next reading;
- stays raised until both averages fell below 80 % of their limits, then logs
  `api-memory-churn-recovered`. Churn that hovers at a limit is one warning.

| Setting | Default | Meaning |
|---|---:|---|
| `ApiMemory:AllocationWarningMiBPerSecond` | 500 | Warn when the average allocation rate is above this. 0 turns it off. |
| `ApiMemory:Gen2WarningIntervalSeconds` | 30 | Warn when gen2 collections run more often than once per this many seconds on average. 0 turns it off. |
| `ApiMemory:ChurnWindowMinutes` | 5 | The averaging window, and how long churn must last before it warns. |

A value that is not a whole number in range stops the API at start, like
other misread limits. In the Compose deployment set them as
`ApiMemory__AllocationWarningMiBPerSecond` and so on.

Why these defaults: 7 December ran at 1.1 to 1.75 GiB/s with a gen2 every
5 seconds and 10 % of the time in GC. 500 MiB/s is about a third of that
rate, and one gen2 per 30 seconds is six times rarer; below both, the GC
keeps up without scanning the whole heap all the time. The production-shaped
load test still passes both after AGT-4792 and AGT-4793 (about 1 GiB/s, a gen2
every 2 seconds, see [below](#measured-after-the-fixes)), because the other
sites of that day are open, so expect the warning after the next deploy. It
is raised once and stays raised; it should clear when the follow-up fixes
land. Raise a limit by configuration only with a measurement that shows the
higher rate is harmless. Five minutes, because one 15-second reading sees
zero or one gen2 collection and a single burst (a board rebuild, a
`dotnet-gcdump`, the archive index at start) must not warn.

## Production-shaped load test

The AGT-4744 load had small cards, no runner traffic and no attempt archive,
so the sites of 7 December did not run. One command now measures a commit on
a workspace with the shape of that day:

```sh
DIAG_TOOLS=/opt/dotnet-diag scripts/api-stall-load/memory-load.sh --ref develop --duration 900
```

It publishes the commit (Release) from a clean export, generates the
workspace once into `--work` (default `/tmp/api-memory-load`, about 2.3 GB
and 20 minutes; with the copy each run makes and the published API, keep 6 GB free), drives it for the duration and prints:

```text
commit 2632fdfbdc-worktree, steady state after 180 s:
  allocation rate   972 MiB/s (max 1932 MiB/s over 5 s)
  gen2 collections  28.93 per minute (one every 2 s), GC pause 25.3 %
  live heap         1045 MB (gcdump at the end)
```

`summary.json` in the run directory has the same figures under `memory`, the
first 180 seconds apart as `startup` (`WARMUP_SECONDS`), the large object heap
and its fragmentation, the API's own monitor reading at the end, and the
request counts. `--ref worktree` measures the checkout with uncommitted
changes. `TRACE_AT_SECONDS=600` records a 15-second allocation trace
(`alloc.nettrace`, needs `dotnet-trace`) at that point of the load; group it
with `tools/alloc-sites` as in step 5 of the method above. The API gets the heap limit of the 20 GiB container
(`DOTNET_GCHeapHardLimit=0x3C0000000`) and 12 processors like runner-01
(`DOTNET_PROCESSOR_COUNT=12`); any other `DOTNET_GC*` variable is passed
through, which is how a GC setting is measured. It needs `node`, `curl`,
`dotnet-counters`, `dotnet-gcdump` and `dotnet-stack`.

| Shape | Workspace (`generate-workspace.mjs --shape production`) | Production, 7 December |
|---|---|---|
| Cards | 4,000 in one project; 2,000 on the board, 30 Ready, 25 in Progress and 15 in review (40 in flight) | 3,778 |
| `task.json` | 4,000 files, 60 MB, mostly lane provenance | 45 MB |
| Attempt archive | 734 shards (706 hourly, 28 daily), 196 MB, the largest 31 MB; 3,310 completed cards whose current run and review point into it, history over 1 to 12 shards (p50 1, p95 7) | 734 shards, 208 MB, largest 32 MB |
| Review subjects | One digest-addressed subject per archived card | |
| Telemetry | Four runners with 48 hours of 15-second samples | |
| Shadow orchestration | `ReviewReport` in shadow, 400 occurrences with both receipts, a 1 MB rollout file | |
| Logs | 3 MB timelines on the 40 cards in flight, a 4 MB orchestrator log | |

The traffic (`drive.mjs --shape production`) adds to the AGT-4744 board
readers, mover and agent churn: four runners with a capability heartbeat and
telemetry every 15 s and a claim every 5 s; a coding-capacity read every 5 s;
two history readers on detail, runs and timeline of completed cards, the
timeline of cards in flight and the orchestrator log; and agents appending to
the timelines in flight. The API's own operator decision publisher reads
coding capacity every 5 s in the background, as in production.

## Measured after the fixes

Measured on 7 and 8 December 2026 on the AGT-4797 task host (28 cores, the API
limited to 12 processors and a 15 GiB heap as above), 900 seconds of
production-shaped load per run, figures for the steady state after the first
180 seconds. Before is the deployed commit `a01bcc72c1`; after is `develop` at
`2632fdfbdc` with AGT-4792 (overlap check) and AGT-4793 (archive cache), plus
this card's monitor. Each version ran twice; the second run of each recorded a
15-second allocation trace at 600 seconds. The raw reports are in the task
results (`memory-load/`).

| Measure | Production 7 Dec (`a01bcc72c1`) | Before, run 1 / run 2 | After, run 1 / run 2 |
|---|---:|---:|---:|
| Allocation rate | 1.1 to 1.75 GiB/s | 822 / 1,345 MiB/s | 972 / 1,245 MiB/s |
| Gen2 collections | one every 5 s | one every 3 s (19.5 / 21.6 per minute) | one every 2 s (28.9 / 34.0 per minute) |
| Time paused in GC | about 10 % | 43.0 / 36.9 % | 25.3 / 22.8 % |
| Live heap (gcdump at the end) | 2.24 GB | dump failed / 1,414 MB | 1,045 / 941 MB |
| GC committed, mean / max | 9.8 to 10.2 GiB | 3,769 / 5,111 and 4,694 / 6,589 MB | 3,218 / 3,874 and 3,591 / 3,934 MB |
| Large object heap at the end, fragmentation | 5.75 to 6.0 GiB, 1.0 GiB | 1,561 MB, 239 MB / 1,542 MB, 473 MB | 833 MB, 488 MB / 1,101 MB, 590 MB |
| Requests served in 900 s | | 6,912 / 8,130 | 9,238 / 10,987 |
| Coding-capacity read, mean | | 89.2 / 66.8 s | 0.6 / 0.4 s |
| Runner claim, mean | | 66.2 / 57.7 s (19 timeouts in run 1) | 21.6 / 7.1 s |
| Card detail, mean | | 1,050 / 597 ms | 78 / 40 ms |
| Monitor churn status at the end | (no churn fields) | (no churn fields) | `warning`, raised at the first full window |

Allocation sites, share of sampled bytes:

| Site | Production 7 Dec | Before (run 2) | After (run 2) |
|---|---:|---:|---:|
| U1 `OverlapComparisonSet.IsCurrentCard` | 38 % | 44.4 % | not sampled |
| U2 `AttemptAuthorityService.LoadArchive` | 27 % | 27.7 % | not sampled |
| U5 timeline and log tails (`TaskCoreTimeline.Read`, `BoundedFileRead`, `TimelineLog`, `OrchestratorLog`) | 10 % | 9.0 % | 25.7 % |
| U3 `OrchestrationRolloutStore.Read` | 8 % | 4.8 % | below 0.9 % |
| U4 `AttemptAuthorityService.ResolveSubject` | 6 % | below 0.1 % | below 0.9 % |
| U6 `TaskGitSignature.For` | 3 % | 0.1 % | 24.0 % |
| U7 `HostTelemetryStore` (`Read`, `Append`) | 2.5 % | 1.2 % | 9.5 % |
| Large objects | 24 % | 15.1 % | 20.8 % |

What this shows:

- **The load test reproduces 7 December on the deployed commit.** U1 and
  U2 lead with 44 % and 28 %, as in production (38 % and 27 %); the API
  spends a third of its time in GC, and claims and capacity reads time out.
  The AGT-4744 load would not have shown this. It reproduces the churn and
  its sites, not the footprint: GC committed reaches 3.8 to 6.6 GB here
  against 10 GiB in production, which had run for hours with watchers on
  27,681 directories.
- **AGT-4792 and AGT-4793 remove U1 and U2.** Neither appears in the after
  trace. Capacity reads fall from over a minute to under a second, claims stop
  timing out, the live heap and the large object heap shrink, and the GC pause
  share falls from about 40 % to about 24 %.
- **Total churn did not fall.** The fixed API serves a third more requests
  in the same time, and the sites that remain open allocate as much as before:
  `TaskGitSignature` (U6) and the log tail reads (U5) now lead with about a
  quarter each, host telemetry (U7) follows. The allocation rate stays near
  1 GiB/s with a gen2 collection every 2 seconds, above both churn limits.
  These sites are the follow-up cards; the churn warning stays raised until
  they land. The after shares come from this load's traffic mix; production
  may weight U6 and U7 differently, so confirm the order with one production
  trace after the deploy.
- **Footprint is not the problem here.** GC committed stays at 3.2 to 3.9 GB
  and the working set below 4.4 GB, about a fifth of the 20 GiB limit.

## GC settings decision (8 December 2026)

**Decision: keep the .NET GC defaults** (Server GC, concurrent, heap limit
75 % of the container limit). No `DOTNET_GC*` setting is added to the deploy
configuration; `deploy/compose/monolith-networked/compose.yaml` points here
next to the API's `mem_limit`.

Measured with the production-shaped load test on the fixed `develop`, the
candidate the 7 December numbers suggested against two default runs:

| Measure (steady state) | Defaults, run 1 / run 2 | `DOTNET_GCConserveMemory=5` |
|---|---:|---:|
| Allocation rate | 972 / 1,245 MiB/s | 1,372 MiB/s |
| Gen2 collections per minute | 28.9 / 34.0 | 36.7 |
| Time paused in GC | 25.3 / 22.8 % | 22.3 % |
| GC committed, mean / max | 3,218 / 3,874 and 3,591 / 3,934 MB | 3,873 / 4,233 MB |
| Working set, max | 3,957 / 4,362 MB | 4,667 MB |
| Large object heap at the end, fragmentation | 833 MB, 488 MB / 1,101 MB, 590 MB | 1,304 MB, 481 MB |
| Live heap at the end | 1,045 / 941 MB | 933 MB |
| Requests served in 900 s | 9,238 / 10,987 | 11,994 |

Why no change:

- **The footprint levers have nothing to fix.** `GCConserveMemory` (compact
  the large object heap sooner) and `GCHeapHardLimitPercent` (a lower heap
  cap) trade CPU for less committed memory. After the fixes the API commits
  3.2 to 4.2 GB and its working set stays below 4.7 GB, under a quarter of the
  20 GiB limit. `GCConserveMemory=5` left committed memory and fragmentation
  within the spread of the default runs, at the same pause share; the
  differences in rate and throughput track the run order (each run served
  more requests than the one before), not the setting.
- **A lower heap cap makes churn worse, not better.** At about 1 GiB/s the GC
  would reach a lower cap sooner and collect gen2 more often. On 6 December the
  API ran out of memory at the current cap, so headroom is not to be given up
  before production shows it unused. Not measured, because the direction is
  given by the mechanism.
- **The remaining pressure is allocation, and its owners are known.** U5, U6
  and U7 (and U3 and U4 in production) allocate the churn. A GC setting would
  move the cost, not remove it, and would blur the signal the churn warning
  now gives.

Revisit when one of these holds, and measure first with
`DOTNET_GCConserveMemory=<n>` (or another `DOTNET_GC*`) on
`scripts/api-stall-load/memory-load.sh`:

- production shows `api-memory-pressure` (70 % of the limit) while a
  `dotnet-gcdump` finds the live heap far below GC committed;
- the follow-up fixes of U3 to U7 have landed and the churn warning still
  fires.

## Cache byte budgets (AGT-4798)

Four caches hold entries that can be large strings or byte arrays. Each is a
least recently used cache bounded by the estimated bytes of its entries. A
read moves an entry to the newest end; a store evicts from the oldest end
until the cache is within its budget again. An entry larger than the per-entry
limit is returned to the caller but not kept, so one answer cannot empty the
cache of everything else.

| Cache (`name`) | Owner and field | Default budget | Configuration key | Other bounds | Estimate method |
|---|---|---:|---|---|---|
| `git-sha-range` | `GitService._shaRangeCache`: commits, file lists, diffs and file contents between fixed SHAs | 64 MiB | `ApiMemory:CacheBudgets:GitShaRangeMiB` | 512 entries; one entry at most 1/8 of the budget (8 MiB) | Walked value graph (below) |
| `git-head-keyed` | `GitService._headKeyedCache`: answers memoized by HEAD (search file and commit indexes, wiki history and recent edits, .NET review indexes) | 64 MiB | `ApiMemory:CacheBudgets:GitHeadKeyedMiB` | 256 entries; one entry at most 1/4 of the budget (16 MiB) | Walked value graph |
| `board-bodies` | `BoardReadConcurrencyGate._bodies`: serialized board bodies by board signature | 64 MiB | `ApiMemory:CacheBudgets:BoardBodiesMiB` | 24 bodies; a body larger than the whole budget is served but not kept | Body byte length plus 2 bytes per ETag character |
| `search-task-text` | `GlobalSearchIndexes._taskText`: prompt and status text per card (at most 32,000 characters each) | 128 MiB | `ApiMemory:CacheBudgets:SearchTaskTextMiB` | none | 2 bytes per character of the text and the task key, plus 40 bytes |

Combined default budget: 320 MiB. Values are whole MiB; a missing, unreadable
or negative value keeps the default and 0 keeps nothing in that cache. The
memory monitor reports the combined budget as `caches.budgetBytes`.

**Walked value graph** (`CacheEntrySize`): the stored value is walked once
when it is stored. A string costs 22 bytes plus 2 per UTF-16 character; an
array 24 bytes plus its length times the element size; a `System.Collections`
collection 64 bytes plus 24 per item; any other object 16 bytes plus 8 per
reference field and the inline size of its value fields; each referenced object
is added once. Delegates, reflection objects and tasks are charged 64 bytes and
not followed. A walk stops after one million objects. The estimate is close to
the retained size for the text-heavy entries these caches hold; it does not
count allocator padding or a collection's spare capacity.

**What the common case keeps.** The board body just read is never the one
evicted, and a body read again moves to the newest end, so the current board
and the one a client is about to revalidate stay hits. The answers for the
current HEAD are the most recently read ones, so they stay too.

**Search card text.** A palette query walks every card in order. While the
text of all cards fits the 128 MiB budget every query after the first reads no
file. When the cards' text exceeds the budget, the least recently read cards
are read from disk again on the next query. Raise `SearchTaskTextMiB` if the
`search-task-text` row stays at its budget.

## Append-only log cache (AGT-4796, AGT-4821)

`AppendOnlyLogCache` keeps the parsed rows of the card timelines and the
orchestrator journals with the byte position read so far, so an unchanged log
is not read again and a grown one reads only its new bytes. Its retained size
is estimated as twice the text plus 64 bytes per row, and all logs share one
budget, `AppendOnlyLogCache:BudgetBytes` (bytes; `0` disables the cache). A log
estimated above the budget is read without caching, on every read.

On 8 December 2026 (Deploy 75, `caaa49b8dd`) the Task Server allocated
1.35 GB/s; 27 % came from `OrchestratorLog.ReadEntries` ->
`AppendOnlyLogCache.Read` parsing the whole Agent Studio journal again. That
journal held 18.8 MB in four segments (23,544 lines), an estimate of about
39 MB, above the old 32 MiB default budget, so it was never kept.

AGT-4821 raised the default budget to **256 MiB**. It keeps that journal
beside the card timelines and the smaller project journals until the journal
grows about five-fold, and it is the upper bound of the cache: under 2 % of
the 15 GiB heap limit of a 20 GiB container. If a journal outgrows it, its
reads stop being cached again; raise `AppendOnlyLogCache:BudgetBytes` rather
than trimming the journal.

Readers that show only recent entries call `OrchestratorLog.ReadLatest`, which
reads the newest 2 MiB of the journal (about 2,600 entries at the measured
800 bytes per entry) or serves them from a cached whole read, and reads the
whole journal only when that tail holds fewer entries than requested:

| Reader | Read |
|---|---|
| `GET /api/runner/orchestrator-feed` (newest 500 of all projects and the workspace) | Newest 500 per journal |
| Project snapshot (`ProjectSnapshotEndpoints`, latest 5) | Newest 5 |
| Project orchestrator boot context (`ProjectRunner`, latest 10) | Newest 10 |
| `GET /api/runner/{projectName}/orchestrator-log` (returns every entry, no paging) | Whole journal |
| Duplicate checks before an append (`PipelineHealthService.BatchAdmissionFailed`, `DecisionReminderSweep`, `AutoTaggingService`, the engine admission and applier checks, receipt replays in `OrchestratorLog.Append`) | Whole journal |
| `BetterCandidateUsageReportService` (admissions of every job in a date range) | Whole journal |

The workspace feed also keeps its finished parts between requests: the card
order and the owner rows of each card timeline, and the steering feedback of a
card until its attempts, stop receipts or settlement files change. The feedback
cache holds at most 16 MiB. Every part is shared between users; the projects a
user may read are applied afterwards, for each request.

The whole-journal readers keep the full journal in the cache, so the bounded
readers are served from it without reading; the bounded tail matters when the
cache holds no whole read, for example after a restart or an eviction.
`WatcherActivityProjector` and `StallInterventionReceipts` only append.

## Derived results per log (AGT-5681)

A pass over all cards needs more parsed timelines than `AppendOnlyLogCache`
holds, so each timeline was evicted before the next pass asked for it, and every
pass parsed all of them again. The same happened to the older day files of the
message bus. A larger budget only moves the point at which this starts.

Both caches therefore count requests and misses per call site and name the ten
with the most misses in `callers`. The counts add no background job. A reader
that repeats one question over many logs keeps its small answer per log in a
`LogDerivedCache`, together with the length, write time and creation time of the
file. The log is read again only when one of them changed, so an unchanged card
costs one file metadata read. A truncated, replaced or rewritten log is read
again. A file that changes during its read gives an answer that is not kept, and
a missing file is never kept.

| Reader | Kept per log |
|---|---|
| `ProjectThroughputService` | Completion anchors of the card (`CompletionAnchors.PerCard`) |
| `DispatchLeaseScheduler`, `DispatchReviewService` | Time of the last integration receipt; the review also takes the lane moves |
| `PipelineHealthService.BuildLaneDrainHealth` | Lane moves of the card (`TimelineLog.LaneMoves`) |
| Weekly hold reporting (`TimelineLog.ReadIntegrationWaitHistory`) | The integration wait and receipt events |
| Token readers of the bus (a query with `kind=token-usage`) | The `token-usage` messages of an older day |
| Team member receipt check (`TeamMemberOccurrenceService`) | Occurrence key, id and state of each message of an older day |

The answers have their own limits and appear in `boundedCaches`:
`TimelineLog.derived` and `AgentMessageBusStore.older-days-derived`
([bounded caches](#bounded-caches-agt-4799)). To convert another reader, declare
one `LogDerivation` in a static field and call `TimelineLog.ReadDerived`. The
derivation may depend only on the rows of the log. A result that also depends on
the time or on settings is computed from the kept answer on each read.

To see which background readers cause the misses, before and after the change:

```sh
scripts/api-stall-load/caller-measurement.sh --out caller-measurement.md
```

It publishes the checkout twice, once with the readers above reverted, and runs
both APIs side by side on copies of one generated project (400 cards, a week of
timelines, live dispatch) whose logs do not fit in the caches. No client sends
requests, so only the hosted services read, on their own timers. The table holds
the misses per caller in a window of 15 minutes, the longest timer among the
readers that walk all cards. The run takes about 20 minutes. It does not cover
readers that only requests start, such as `ProjectThroughputService`, or the
team member receipt check, because the project has no active team member.

On 29 December 2026 the changed readers caused 89.8 % of the timeline reads
(3,555 of 3,958) and all 21 reads of older message days before the change, and
none after it. `DispatchLeaseScheduler` alone was 88.0 %: with live dispatch it
asks every card about once a minute. The largest reader left is
`AcceptedIntegrationBackstopHostedService`, one read per completed or archived
card every 15 minutes.

## Operator writes on a large board (AGT-5691)

On 29 December 2026 the live API answered `POST /api/tasks/{id}/move`,
`/attention` and `/continue` in 2.4 to 8 s. Each write waited for the refresh of
the whole index, and most waits happened under the claim gate, so every other
write waited behind them. Which reads changed is described under
[Tasks](../system/domains/tasks.md) with the stage names.

Measured on 30 December 2026 on a generated project of 2,800 cards with 140 in
Human Review, 40 writes of each kind, one every 1.5 s, while titles, lane order,
lanes and `task.json` files of other cards changed, two runners asked for work,
two readers loaded the board and develop advanced. Two runs each of the same
workspace and load:

| Operation | Median before | p95 before | Median after | p95 after |
|---|---:|---:|---:|---:|
| move (accept) | 3,736 to 4,047 ms | 5,155 to 5,455 ms | 184 to 238 ms | 241 to 356 ms |
| attention | 3,615 to 3,671 ms | 5,027 to 5,368 ms | 3 to 4 ms | 8 to 56 ms |
| continue | 3,979 to 4,020 ms | 5,022 to 5,431 ms | 155 to 239 ms | 218 to 330 ms |

| Stage (p95) | Before | After |
|---|---:|---:|
| move `lock.claim-gate` | 3,663 to 3,731 ms | 200 to 326 ms |
| move `index.wait` | 1,533 to 1,741 ms | none |
| move `lock.lane` | 509 to 515 ms | 0 ms |
| move `move.admission` | 46 to 48 ms | 7 to 12 ms |
| attention `lock.claim-gate` | 4,684 to 5,330 ms | not taken |
| continue `lock.claim-gate` | 2,440 to 2,592 ms | 0 to 45 ms |
| continue `index.wait` | 1,916 to 2,078 ms | none |
| continue `lane.order` | no stage | 155 to 236 ms |

The generated cards have no batch evidence and a local remote, so this load does
not reproduce the live `move.admission` of 1.3 to 4 s. The admission stages in
the live `task-operation-timing` lines show which check takes that time. One
candidate no longer runs under the claim gate: the fetch of the published branch
for a card whose batch evidence does not match its delivery.

To repeat the measurement against a published API:

```sh
node scripts/api-stall-load/generate-workspace.mjs --root <workspace> --shape card-writes --repo .
scripts/api-stall-load/card-writes.sh <published-api> backend <workspace> <out>
```

## Bounded caches (AGT-4799)

On 7 December 2026 the operator measured the live API (`a01bcc72c1`) at a
working set of 11.3 GiB with 2.24 GB of live objects after a full GC; the
rest was garbage from an allocation rate of 1.1 to 1.75 GiB per second. Four
caches in that build only grew until a restart. Each now has a limit and a
read path for an entry it dropped:

| Cache | Limit | Read on miss |
|---|---|---|
| `AttemptAuthorityService` review subjects by digest (K5) | 64 MiB estimated, least recently used first (`AttemptAuthority:SubjectCacheBytes`). It keeps parsed subjects, so a hit no longer parses JSON; that parse was 6 % of all allocated bytes. | `attempt-authority.subjects/<digest>.json`, verified against its digest. |
| `PipelineExecutionLog` records by job folder (K6) | 64 MiB estimated, least recently used first. | `<job folder>/pipeline-execution.json`; a hit still requires the same length and write time. |
| `AgentMessageBusStore` projection per project (K7) | The newest 7 days of day files, whole oldest days dropped above 50,000 messages; older day files parsed on demand in a 32 MiB cache. An append adds to an immutable list instead of copying it. | `logs/bus/<project>/<yyyy-mm-dd>.jsonl` ([bus query surface](../system/architecture/bus/agent-message-bus.md#9a-http-query-surface)). |
| `TimelineLog` results per card (`derived`, AGT-5681) | 64 MiB estimated and 131,072 entries, least recently used first. | The card's `logs/timeline.jsonl` through `AppendOnlyLogCache`. |
| `AgentMessageBusStore` results per older day (`older-days-derived`, AGT-5681) | 32 MiB estimated and 16,384 entries, least recently used first. | The day file through the 32 MiB cache of parsed day files (`older-days`). |
| `GitRepositoryFactCatalog` per repository (K8) | `known-commits` holds one entry per full SHA for the repository lifetime, estimated at 368 bytes for the tree node, SHA, first parent and author timestamp. Commits 64 MiB, ranges and open run windows 16 MiB each, diff manifests 16 MiB, in-memory diff objects 64 MiB, all least recently used first; abbreviations, store misses and missing SHAs at most 16,384 entries each. | The producer seeds `known-commits` from SQLite and adds new Git commits. It resolves unique prefixes in memory and reports full rows loaded for missing diffs as `storeCommitReads` in `git-card-facts-pass`. Commits (also by abbreviation) and ranges: the Git fact store, an indexed read without Git; a store miss is remembered until the producer adds the fact. Manifests: the fact store through `GitCardFactReader.DiffObject` and the producer. Open windows, in-memory diff objects and missing SHAs: the producer's next pass, from Git. |
| `TestRunService` ancestry answers per pair of commits (AGT-5410) | 16 MiB estimated in two shares, least recently used first: `review-ancestry-pairs` 4 MiB, `run-ancestry-pairs` 12 MiB. | One walk over the Git commit graph per source commit ([test evidence pair answers](api-stalls.md#test-evidence-pair-answers-agt-5410)). |
| `SteeringFeedbackProjection` feedback histories of the workspace feed, per card (`feed-histories`, AGT-5413) | 16 MiB estimated, least recently used first. | Attempt authority, stop receipts and the settlement files in the card folder. A hit requires unchanged versions of the first two and the same length and write time of the files. |

`TaskScannerService` reports `publication-blockers` (AGT-5411): one short
result per accepted or delivery-lane card, "no blocker" for nearly all of
them. It has no byte or entry limit of its own; an entry leaves with its card
folder or when the card leaves those lanes. The scanner reads
`<job folder>/pipeline-execution.json` again only when the write time or
length of that file or of `logs/review-subject.json` changed. Before, each
index pass parsed the logs of all accepted cards, more than the 64 MiB record
cache holds.

The archive caches of attempt authority (AGT-4793) also report here
(`archive-cards`, `archive-shards`). Since AGT-5414 so do the
test run ancestry answers (`TestRunAncestryCache`), the [append-only log
cache](#append-only-log-cache-agt-4796-agt-4821) and the publication answers of
`GitService`. Byte figures are estimates of the
retained objects (UTF-16 text plus a fixed overhead per object), not exact
heap sizes. The census reads only services that already exist, so a cache
appears after its owner was first used.

## Cache without effect (AGT-5414)

On 27 December 2026 a CPU profile showed 38 % of the managed CPU time of the
API in two caches that were smaller than one pass over their data:
`TestRunAncestryCache` (160 MB budget, one pass needs about 10 GB) and the read
cache of `PipelineExecutionLog` (64 MB budget, one pass needs 129 MB). A least
recently used cache that is read in the same order over more data than it holds
drops every value just before its next use. It never returns a stored value,
and storing and evicting cost more than no cache.

Every five minutes the monitor reads the counters of the bounded caches and
keeps the last hour. A cache is without effect when in that hour it had:

- at least 1,000 requests,
- a hit rate below 20 %, and
- more evictions than it holds entries.

The limits are constants in `ApiMemoryPolicy`, not settings. Two checks in a
row raise one finding for the cache, so a cache that is without effect from the
start is reported about ten minutes after it. In the first hour the counts cover
the time since the start (`windowMinutes`) and are not extrapolated. A cache
that is still filling evicts nothing and raises no finding. Raising a finding:

- logs one line:

  ```text
  api-memory-cache-without-effect level=warning owner=PipelineExecutionLog cache=records budget=64 MiB entries=2100 requests=51240 hitRatePercent=0.4 evictionsPerHour=48900 windowMinutes=60 onMiss=<job folder>/pipeline-execution.json
  ```

- appends one installation-wide operator-feed event: topic
  `api_memory_cache_without_effect`, no project, severity `Warn`, tags
  `api-memory` and `installation`, the finding as payload; an event that could
  not be appended is sent again on the next reading;
- lists the finding in `cacheFindings` until the hit rate over one full hour is
  above 40 %, then logs `api-memory-cache-without-effect-ended`. An hour without
  requests does not end it. A cache that stopped reporting for an hour does.

The Watcher (`Watcher:Enabled`) reads the open findings with its
`cache-without-effect` probe and drafts one card per cache after two sweeps. The
card carries the numbers above and `onMiss`. While that card is open, the same
cache gets no second one. The monitor starts empty after a restart, so for the
first hour the probe keeps the cases that already have a draft.

Three repairs are usual. The monitor changes no budget itself; the repair is a
card of its own. When the cache reports `callers`, start with the ones that
cause most of the misses:

1. **A smaller value per entry.** Store only what readers use, or share strings
   and objects between entries. Prefer this when one pass is many times the
   budget, as for `TestRunAncestryCache`; AGT-5410 replaced its maps by [one
   answer per pair of commits](api-stalls.md#test-evidence-pair-answers-agt-5410).
2. **A larger budget.** It must hold one full pass over the data plus growth; a
   budget just below one pass has as little effect as a tiny one. Prefer this
   when the pass is close to the budget, as for `PipelineExecutionLog`, and
   check the total against the container limit first.
3. **A small result per log.** When a few callers read many logs for one fact,
   keep that fact as a [derived result](#derived-results-per-log-agt-5681).
   Prefer this when every pass covers all cards, as for `AppendOnlyLogCache`.

`estimatedBytes` divided by `entries` gives the size of one value; multiplied by
the number of distinct keys of one pass it gives the budget the cache needs. If
no repair fits, remove the cache: the read named in `onMiss` already
happens on nearly every request.

## File watchers (AGT-4800)

The API watches files so it notices changes without polling. On Linux every
watched directory is one kernel inotify watch, and every change below it is an
event the API reads and then usually discards. On 7 December 2026 production
watched 27,681 directories: every card folder including archived ones, whole
Git directories (`objects/`, `logs/`, all refs) and whole repository
checkouts including dependency folders.

All recursive watchers now go through `SelectiveDirectoryWatcher`
(`backend/Shared/FileWatching/`). On Linux x64 and arm64 it uses one inotify
instance per root and adds a watch only for directories its owner's rule
keeps; an excluded directory is still reported by its parent when it is
created, deleted or renamed. Elsewhere it uses a recursive
`FileSystemWatcher` and drops events below an excluded directory.

| Owner | Root | Not watched |
|---|---|---|
| `task-folders` | Each project's task folder | Archived cards: every card folder under the legacy `7-archive` lane, and flat card folders whose `task.json` state is `7-archive`. A card archived in place raises its last event and is then dropped; a restored card is watched again when the API announces the move out of the archive, and every 60 s (`TaskWatcher:ArchiveReconcileSeconds`) for archived cards whose `task.json` stamp changed. |
| `wiki-docs` | Each project's `docs/` | Nothing. |
| `git-state` | Each repository's Git directory and common Git directory | Everything except the top-level files and `refs/` and `reftable/`; below `refs/remotes/` every remote except `origin`, and below `origin` the per-attempt namespaces `task`, `runner`, `delivery`, `agent-studio/results`, `agent-studio/salvage`, `agent-studio/quarantine`. No index input (`GitRefSignature`, `ReadOnlyGitRefFingerprint`) reads them; the 45 s sweep stays the safety net. |
| `publish-inputs` | Repository checkouts whose publish targets were read | `.git`, `node_modules`, `bin`, `obj`, `dist`, `build`, `out`, `coverage`, `.orchestrator`, `test-results`, `playwright-report`, and nested checkouts (a directory with its own `.git`, such as agent worktrees under `.claude/worktrees`). |

Each watcher logs its count once at start (`watch-path-activated ...
directories=`, `file-watch-started owner=task-folders ...`,
`file-watch-started owner=git-state ...`). `fileWatches` on
`GET /api/diagnostics/api-memory` serves the live totals.

Measured on the AGT-4800 task host against the production workspace copy on
runner-01 (`/srv/agent-studio-website/workspace`, 14 project folders, 2,263
archived cards) and the 11 project repositories of the runner checkouts. The
kernel watch counts are read from `/proc/self/fdinfo`; "before" is the
recursive `FileSystemWatcher` of `a01bcc72c1` on the same roots.

| Owner | Watchers | Watched directories before | After | Subtrees left out |
|---|---:|---:|---:|---:|
| `task-folders` | 14 | 11,093 | 1,464 | 2,263 archived cards |
| `wiki-docs` | 1 | 319 | 319 | 0 |
| `git-state` | 11 | 55,776 | 177 | 105 |
| `publish-inputs` | 11 | 69,860 | 2,660 | 55 |
| **Total** | 37 | **136,548** | **4,620** | |

The "before" total is larger than production's 27,681 because it watches every
local repository checkout, including `.claude/worktrees` agent checkouts
(11,005 directories in one repository); production's publish tracker only
watches repositories whose publish targets were read. Starting the task
watchers over the 14 project folders, including the `task.json` state read of
every card, took 1.1 s.

## Heap dump of the production API

The API container mounts `${STUDIO_DATA_DIR}/api-tmp` as `/tmp`, and .NET
creates its diagnostic socket there. `dotnet-gcdump` on the host can connect
to that socket; the container needs no tool and no extra capability.

Install the tool once on the host (it needs the .NET runtime there):
`dotnet tool install --tool-path /opt/dotnet-diag dotnet-gcdump`. Then, as
root (the socket belongs to UID 10001):

```sh
cd /path/to/stack                     # the directory with compose.yaml and .env
data_dir=$(sed -n 's/^STUDIO_DATA_DIR=//p' .env)
sock=$(ls -t "$data_dir"/api-tmp/dotnet-diagnostic-*-socket | head -n 1)
out="/var/tmp/api-$(date -u +%Y%m%dT%H%M%SZ).gcdump"
/opt/dotnet-diag/dotnet-gcdump collect --diagnostic-port "$sock,connect" --timeout 600 -o "$out"
/opt/dotnet-diag/dotnet-gcdump report "$out" | head -n 40
```

- `ls -t` picks the newest socket; a restart can leave the socket of the
  previous process behind.
- A dump forces a full blocking collection; on a heap of 12 GiB expect a
  pause of several seconds. Take one after startup settles and one above
  12 GiB, not in a loop.
- On .NET 10 the tool warns that it buffers lossily and that a dump of a very
  large heap may be incomplete. The type table remains usable for ranking;
  for roots open the file in PerfView or Visual Studio.
- The `api-memory-pressure` line and `GET /api/diagnostics/memory-footprint`
  name long-lived owners without a dump.

## Open points

- After the AGT-4799 deploy, read `boundedCaches` once the API has run for a
  day and check that the subject, pipeline and Git fact caches sit below their
  limits without constant evictions; raise a limit only with that reading.

- Take the two production dumps and record the dominant retained types and
  roots above; then decide whether further owners need a bound.
- Record the production startup peak and 24-hour steady state from the memory
  monitor after the deploy.
- After the deploy of AGT-4792, AGT-4793 and AGT-4797: record the churn
  averages from `GET /api/diagnostics/api-memory` and one production
  allocation trace, and compare them with the 7 December numbers above.
- Fix the remaining allocation sites U3 to U7 (separate cards); the churn
  warning should clear after them.
- Read `fileWatches` on production after the AGT-4800 deploy and record the
  per-owner counts next to the 27,681 directories of 7 December.
