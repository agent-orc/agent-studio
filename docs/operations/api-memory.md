# API memory: the 6 December 2026 OOM, the causes fixed, the measured footprint and the 70 % warning

What made the Studio API run out of memory on runner-01, what was changed,
the memory measured before and after against its container limit, how the API
now warns before it runs out, and how to take a heap dump of the production
container (AGT-4744). The stall side of the API is in
[api-stalls.md](api-stalls.md).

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

### Checked and not changed

- **Held-push retry loop (AGT-4735).** Each attempt allocates and drops its
  work: `git ls-tree -r` of the runtime asset tree (at most 8 MiB of output),
  the merge and the gate run. Across attempts it keeps one line per retry in
  the card's `integration-lane-events.jsonl` and the bounded replay list in
  `RemoteDeliveryIntegrationCoordinator`. It is CPU and allocation churn, not
  retention; AGT-4735 owns the loop.
- **Board bodies.** `BoardReadConcurrencyGate` keeps at most 24 serialized
  board bodies (8.5 MB each on Stable), about 200 MB.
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
| `boundedCaches` | Every bounded cache of a service created so far: `owner`, `cache`, `entries`, `estimatedBytes`, `limitBytes` and `limitEntries` (null when that axis is not bounded), `onMiss` (where an evicted entry is read again). See [bounded caches](#bounded-caches-agt-4799). |
| `warningPercent`, `criticalPercent`, `intervalSeconds`, `startedAtUtc`, `checkedAtUtc` | Thresholds and timing. |

Operations shows the reading in the **Studio API responsiveness** panel:
**Memory normal**, **Memory high** from 70 %, **Memory critical** from 85 %,
after a crossing, when it happened and the largest owners, and a table of the
eight largest bounded caches with entries, size and limit.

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
| `GitRepositoryFactCatalog` per repository (K8) | Commits 64 MiB, ranges and open run windows 16 MiB each, diff manifests 16 MiB, in-memory diff objects 64 MiB, all least recently used first; abbreviations, store misses and missing SHAs at most 16,384 entries each. | Commits (also by abbreviation) and ranges: the Git fact store, an indexed read without Git; a store miss is remembered until the producer adds the fact. Manifests: the fact store through `GitCardFactReader.DiffObject` and the producer. Open windows, in-memory diff objects and missing SHAs: the producer's next pass, from Git. |

The archive caches of attempt authority (AGT-4793) also report here
(`archive-cards`, `archive-shards`). Byte figures are estimates of the
retained objects (UTF-16 text plus a fixed overhead per object), not exact
heap sizes. The census reads only services that already exist, so a cache
appears after its owner was first used.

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
