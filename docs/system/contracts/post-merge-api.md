# After-merge host API contract

Studio serves these routes with camel-case JSON. On networked installations,
use HTTPS and a Runner service bearer with the scope listed per route. The
server derives the Runner identity from the authenticated principal. The worker
sends `X-Post-Merge-Instance` with the instance ID from its Runner registration
on discovery and all subsequent requests. Studio checks that registration and
the project's binding before offering custody.

The coding role advertises `coding:post-merge` with status `ready`,
`disabled`, or `unavailable`. The latter reports a missing worker resource
envelope in the capability's `detail`. A coding role with an unavailable
envelope skips polling and is ineligible for discovery, execution and
placement-only claims, and renewal. Claim admission requires a fresh
`ready` advertisement, the coding executor role, and open host admission.
Existing agents continue to use their advertised status during rollout.
The Studio host view displays the setting under **After-merge work** and
shows capability detail under **Capacity and leases**. See the
[coding role setting and rollout](../../operations/setup/linux-runner-host.md#post-merge-develop-checks).

## Discovery and custody

The Runner routes below use the prefix `/api/runner/post-merge/projects`.
Use the returned stable `projectId` as `{project}`.

| Method and suffix | Runner scope | Request and response |
|---|---|---|
| `GET` (prefix itself) | `runner.claim` | No body. `200` with an array of `{projectId, project, repositoryUrl, branch, nightlyPriority}`, where `project` is the display name. Only bound, non-archived fast or balanced projects with a repository locator are offered. An ineligible coding instance receives an empty array. Projects whose live version is [below its goal](../../operations/quick-changes.md#the-full-check-comes-first) come first (AGT-5585); preserve this order within a priority group. The optional boolean `nightlyPriority` defaults to false when omitted by older servers. It gives the runner a cross-project polling hint from the most recent coverage refresh. Recheck the receipts under the grant before execution. |
| `POST /{project}/claim` | `runner.claim` | Send `{repositoryUrl, branch, readTip, occupiedSlots, loadPerCore, recoveryOwner?, placementOnly?, maxLoadPerCore?, dedicated?}`. The locator and branch must match discovery, `readTip` is the 40-hex commit from a successful authenticated branch probe, `occupiedSlots` is a nonnegative integer counting the claiming runner's own coding slots (AGT-5344), and `loadPerCore` is a nonnegative number or null. Supply `recoveryOwner` only when resuming a local receipt journal. The optional boolean `placementOnly` defaults to false. The optional `maxLoadPerCore` is the claiming host's own load limit from 0.1 to 4.0 and defaults to 0.5; a value outside the range is refused. The optional boolean `dedicated` defaults to false, see [Dedicated host](#dedicated-host-and-load-limit). `200` returns `{id, expiresAtUtc, placementOnly}`. `204` means no grant, including contention or failed admission. `404` means the project is unavailable to the caller or has no eligible target. |
| `POST /{project}/grant` | `runner.lease` | No body. `200` returns the same grant ID and permissions with a renewed expiry. A stale or missing grant, stale registration or an unavailable envelope returns `409`. The owner retries other failures as described below the table. |
| `POST /{project}/grant?release=true` | `runner.lease` | No body. `204` releases the current grant or acknowledges a stale or repeated release without affecting its successor. |
| `GET /{project}` | `runner.claim` | `200` returns `PostMergeProjectState`, including pending window, active and historical receipts, test selection, quarantines and holds. `quarantineCheckRequests` lists the fresh runs Studio requested for held quarantines (`{tipSha, requestedAtUtc, reason, quarantineIds, nightlySuiteIds}`, the last 16), and `quarantineChecks` lists the check each held quarantine waits for (`{quarantineId, awaitedCheck, repairTips, nightlySuiteId}`, where `awaitedCheck` is 1, 2 or null when both passed). Each entry of `holds` has the text `awaitedCheck`, and a hold refusal ends with it; `quarantines` does not repeat it, because review plans and gate requests copy and digest those entries (AGT-5683). While the live version of the project is below its goal, `windowMaxMerges` is 1 and `windowSuites` is `routine` (AGT-5585). A coding instance without current custody receives `409`. |

Studio validates the probe fields against the registered target. The coding host
performs the authenticated Git probe with its own repository credentials. After
a grant, send its ID in `X-Post-Merge-Grant` alongside the instance header.
The grant is exclusive to the project, authenticated Runner and instance. It
expires after three minutes, and the daemon renews it every minute while it
owns the project. Treat stale custody as lost and stop using its ID. Keep the
ID out of logs and UI responses. A repeated eligible claim preserves the ID
and permissions. A placement-only request for a project on which the instance
already holds an execution grant receives `204`. A drain stops new claims,
see [Drained host](#drained-host). The current owner may finish its work and
release the grant.

One failed renewal does not end a run (AGT-5677). After a time limit, a
connection error, a `408` or a `5xx` answer the daemon tries again every five
seconds while the run goes on. It stops 30 seconds before the grant expires
(`PostMergeRenewalPolicy.SafetyMargin`). The expiry is `expiresAtUtc` of the
last accepted claim or renewal, and never later than three minutes after that
request was sent. An expiry before the request means that the host clock is
ahead, and the three minutes apply. When the attempts end, the daemon ends the
run as `inconclusive` with a reason like
`grant renewal failed: attempts: 18, last success 150 s ago: <last error>`.
Any other answer, for example `401`, `403`, `404` or `409`, ends the run at once.
The daemon logs one line when a renewal fails and one when it works again.
A short or already aged grant is renewed earlier, after half of the time that is
left before the margin. The first request then leaves time for one retry. A grant
shorter than two minutes keeps a quarter of its duration as the margin. A daemon
that wakes up after the expiry, for example on a suspended host, sends one
request with a five-second limit, and Studio refuses it if the grant is gone.
The renewal of the run custody, every 30 seconds for a two-minute lease,
follows the same rules and names `run custody renewal` in its lines and reason.

Claim refusals with `204` and grant conflicts with `409` carry the
`X-Post-Merge-Refusal` header. The text identifies failed admission, capacity
or competing custody without exposing grant IDs. Studio also supplies the
header on coding state and write conflicts involving window or run custody.
The daemon logs the project, operation and reason, and publishes an outstanding
refusal in its next capability advertisement. With status `unavailable` the
detail is the refusal itself. Otherwise the detail is the measured envelope
(`test-envelope=<kind>`, AGT-4760) followed by `; ` and the outstanding refusal,
for example `test-envelope=worker; PROJ-002 claim (409): Window grant expired.`
Studio reads the kind up to the separator. **Capacity and leases** shows the
worker or container envelope and any outstanding refusal. A daemon with
neither delegation nor an eligible container at startup reports status
`unavailable` and skips polling. A polling daemon keeps status `ready` with
`test-envelope=unavailable` for observation and placement only. With an older server
that omits the header, a `409` still identifies the operation in the daemon
log and capability detail.

With free coding capacity the server can grant execution custody. When coding
capacity is unavailable and a connected post-merge gate is available, Studio
can issue `placementOnly: true` so the owner can observe and queue work.
A runner can explicitly request `placementOnly: true` when coding admission
is unavailable or it is already handling a suite, even when no gate is connected.
While a run is active, a claim whose `recoveryOwner` is the custody owner of that
run on the same host can receive this grant too, without waiting for the takeover
bound (AGT-5652). Closures and run writes from a placement-only grant receive
`409`, with one exception: Studio accepts a `green`, `red` or `inconclusive`
receipt of the project's active run when the grant's host is its execution host
and `X-Post-Merge-Owner` and `X-Post-Merge-Fence` match its custody. A replay
after that receipt was recorded receives `409`; the project state then lists the
run. When placement returns `run`, a placement-only holder
releases the grant and defers execution to a later claim with execution
permission. Older stored grants without `placementOnly` load with their
original execution permissions.

For `GET /{project}`, `quarantineCheckRequests[].nightlySuiteIds` lists the distinct
nightly suite IDs from the failed tests of the named holds. An absent list
defaults to `[]`. The host matches `freshRun` by both `tipSha` and `requestedAtUtc`.
Only that request adds suites to a `window`. The host runs the matching declared
nightly commands under normal window admission and reports them in
`suiteSelection.selectedSuites`, `suiteSelection.attemptedSuites` and the command
verdicts. A missing declaration leaves the request pending with an admission
reason. The window does not advance `lastNightlyResultAtUtc` or clear
`nightlyOverdue`. The optional `quarantineChecks[].nightlySuiteId` defaults to
null. When present, the held card's `awaitedCheck` includes the ID and any
host admission or closure reason while it waits.

## Dedicated host and load limit

Two options of the coding role belong to one host (AGT-5583). They are read at
start.

- `RUNNER_POST_MERGE_MAX_LOAD_PER_CORE` or `--post-merge-max-load-per-core`
  is the load per core up to which a check starts on this host. It accepts 0.1
  to 4.0 and defaults to 0.5. The runner refuses to start with another value.
  The host sends the limit as `maxLoadPerCore`, and Studio admits execution
  against it. The coding claim gate (`RUNNER_CLAIM_MAX_LOAD_PER_CORE`) closed by
  load also holds a window, except on a host whose limit is above both 0.5 and
  the gate's threshold. A gate closed by memory always holds it. The coverage
  run keeps its own limit, `COVERAGE_RUN_MAX_LOAD_PER_CORE`.
- `RUNNER_POST_MERGE_DEDICATED` or `--post-merge-dedicated` sets the host aside
  for the check. It defaults to off. `1` or `true` turns it on, and the flag also
  works without a value. The host normally sends `dedicated: true`. With a
  delegated worker subtree it keeps admitting coding cards while the window
  waits. The window keeps its place in the poll order.

**Dedicated container execution.**

A delegated host continues to report `test-envelope=worker`. A dedicated
Linux coding daemon without delegation can report `test-envelope=container`
when its own cgroup v2 directory supplies a positive finite `memory.max` and
a readable `cgroup.procs` on a read-only mount. The list must include the daemon
and expose process identities in its PID namespace. If cleanup cannot be
established at startup, the capability reports `unavailable` with the reason
in `detail`. `RUNNER_POST_MERGE_DEDICATED` defaults to false. The container
requests placement only while coding slots are occupied. Before starting or
resuming execution the daemon checks for active work and pending claims under
the same lock that admits coding. It closes claims for the check and releases
them on completion, failure or cancellation. The check runs commands serially.

When placement returns `run` for a due window, the container reserves coding
capacity immediately. It stops taking new cards and lets running cards finish.
Even one occupied slot prevents execution and counts as a slot wait for the
50-minute reservation bound. The 10-minute load-only bound applies once load
is the sole refusal. At either bound the runner reopens coding claims and sends
`dedicated: false` for this project on its next claim and throughout the
50-minute yield. A busy container still sends `placementOnly: true`. Studio
clears that runner's dedicated request on the claim, so another eligible host
can take the window as soon as the grant is free. The yielding host can also
start if capacity becomes available. If the window is still waiting when the
yield ends, the host requests priority and can reserve again.

At the fetched tip the largest stage memory reservation in the project plan
must fit in `memory.max`. With no declared reservations the initial full-suite
budget is 16 GiB. A smaller limit yields `test-envelope=unavailable` followed
by both byte counts. The runner reports the window wait before posting the
running receipt. Subsequent requests for that project use `placementOnly: true`
and `dedicated: false` while it rechecks the plan and the limit. The [custody rules](#discovery-and-custody) apply.

Example environment of a dedicated host:

```bash
RUNNER_ROLE=coding
RUNNER_POST_MERGE_DEDICATED=true
RUNNER_POST_MERGE_MAX_LOAD_PER_CORE=1.5
```

Studio stores the time of each admissible claim with `dedicated: true` per
project. A grant renewal by that host counts as a request too. For five
minutes after the last request
(`PostMergeSchedulingPolicy.DedicatedRequestLifetime`) only dedicated hosts
receive this project's window. Another host's claim receives `204` with the
refusal `window waits for dedicated host <host>`, and that host releases any
coding slots it reserved. Placement does not queue the window on a gate in this
time; a queued gate subject is withdrawn at the next placement, and tests that
already run on a gate finish. After the five minutes other hosts and gates can
take the window again.

A host that recovers its own active run is not refused. A host without a
reference envelope cannot execute, so its `dedicated` flag has no effect. When
a host claims without the flag, its earlier request ends at once.

`pendingWindow.admissionReason` in the project state names what the window
waits for:

| Waits for | Example |
|---|---|
| Dedicated host | `window waits for dedicated host heavy-host`, followed by `: run of PROJ-003 active` while that host runs another project |
| Load | `load/core 1.65, above the limit of 1.50` |
| Memory | the memory admission detail |
| Slot | `coding slots 5/5 in use, no free coding slot` or the coding share reason |
| Busy container | `container is busy: 2 coding cards running, the check needs an empty container` |

The dedicated host's own reason replaces the general one, because it names the
condition on the host that will run the check. `pendingWindow.hostId` names the
coding host that reported the window, and is null in older records.

### Drained host

A runner whose drain an operator requested in Studio
(`studio-op host drain <runner>`, `POST /api/clients/{id}/drain`) takes no new
window, dedicated or not (AGT-5701). A retired runner is treated the same way.

- `POST /{project}/claim` returns `204` with the refusal `runner is drained`. The
  same call removes the dedicated request of this runner for the project, so other
  hosts and gates can take the window at once. Another host's claim also removes
  the request of a drained runner. If no host claims, the request ends after the
  five minutes above.
- A check that already runs on the host is finished. While the project's active
  run belongs to the host, a claim by the owner of the current grant or with the
  matching `recoveryOwner` stays possible. So do the renewals of the grant and the
  run custody and the delivery of the result. A grant renewal by a drained runner
  does not count as a dedicated request, it removes the request.
- `POST /{project}/placement` returns `409` with the refusal `runner is drained`,
  also when the drain came after the claim. The host then starts no check and
  releases its grant. Studio itself can still queue the window on a gate.
- When Studio removes the request, or refuses the claim or the placement,
  `pendingWindow.admissionReason` changes from a reason of the drained host to
  `window waits for an available host`, and `pendingWindow.hostId` becomes null.
  The start of the wait is kept, and so is the progress of a live run.

After `studio-op host resume <runner>` the next claim is decided by the usual rules.

## Nightly admission and testing status

From 02:15 UTC until the end of the UTC day, a project is overdue if its
latest green or red nightly started more than 24 hours ago. Use the start
time even for a run that finished on a later date. A project without a
result uses the routine schedule. Ordinary nightlies start from 02:15
inclusive to 06:15 exclusive, after windows, and yield to a due local window.

An overdue nightly takes the next available turn after active work. A due
window waits with an admission reason naming the nightly. The host can admit
the nightly during a window reservation or its yield, subject to the same
load, memory, coding share and slot checks. Waiting for admission, gate
placement and receipt replay consume no starts. A green or red result closes
that UTC date. An inconclusive receipt permits one more overdue start, up to two
per project and UTC start date across restarts. A pending gate requirement
survives the limit. Window work can proceed after the limit.

`GET /api/projects/{project}/testing` returns the latest published
`postMergeCoverage`. Its additive `lastNightlyResultAtUtc` field is the UTC
start of the latest green or red nightly, nullable when none is known.
`nightlyOverdue` is a boolean and remains true after the retry limit while
the result is overdue. Projects outside post-merge testing and projects
awaiting initial evaluation report false. Older responses can omit both
fields. Existing strategy writes and coverage states keep their meanings.

## Window updates and run history

Coding calls to the routes below require the current grant and both headers.
An out-of-binding project returns `404`. Missing or stale custody returns
`409`. The existing gate worker uses its assigned gate attempt for state
writes.

Trusted local manual writes require Studio's local security profile and the
`X-Client-Id: local-default` header. Send these requests without an authenticated
Runner identity, `X-Principal-Consumer-Id`, or `X-Post-Merge-Instance`. A live
coding grant prevents manual writes. The standalone `post-merge-run` command
and the legacy timer units do not send the required local client header. Use
the coding role's claim protocol for scheduled execution.

| Method and suffix | Runner scope | Request and response |
|---|---|---|
| `POST /{project}/window` | `runner.completion` | `{tipSha, openedAtUtc, observedAtUtc, windowMinutes, admissionReason, ownerRunId?}`. The opening time and admission reason can be null. `ownerRunId` optionally identifies the live checkout owner and allows a progress observation on the active run’s exact tip. Older observations omit it. Studio sets `hostId` on the stored observation from the grant and ignores a sent value. `204` records the observation, `400` rejects invalid values. |
| `POST /{project}/placement?kind=window` | `runner.completion` | Same observation body. `kind` is `window` by default or `nightly`. `200` returns `{executor, reason, subjectId}`. The executor is `gate` for a queued or existing gate subject, `run` for coding fallback, or `closed` for a closed obligation. The subject ID is set for gate placement. Invalid tip or kind returns `400`. |
| `POST /{project}/close-window` | `runner.completion` | `{tipSha, closedAtUtc, reason}`. `204` closes the matching pending tip. A stale tip or invalid reason returns `409`. |
| `POST /{project}/escalation-check` | `runner.completion` | No body. `204` acknowledges the overdue-window check. |
| `POST /{project}/runs` | `runner.completion` | A `PostMergeRunRecord`. Existing `X-Post-Merge-Owner`, `X-Post-Merge-Fence`, and renew/recover headers still apply to exact-tip receipt custody. `200` returns project state after recording, or custody for renewal or recovery. `400` marks invalid evidence or headers and `409` marks stale or competing custody. A placement-only grant can only deliver the terminal receipt described under [Discovery and custody](#discovery-and-custody). For coding grants Studio records the registered host ID as `executionHost`. Studio also sets the optional `hostEnvelopeUnavailable` field on a terminal receipt when the registered host reports an unavailable envelope. The accepted receipt retains this observation across retries. |

Studio's project read `GET /api/projects/{project}/post-merge-runs` requires
project read access. It returns `200` with newest-first summaries
`{id, kind, status, tipSha, startedAtUtc, executionHost}`, including the active
run when present. Older receipts can have null `executionHost`. An
unavailable, archived or inaccessible project returns `404`.

### Evidence of several red suites

`POST /{project}/runs` accepts an optional `suiteId` in `failure` and an
optional `furtherFailures` array of at most 64 entries with the same shape and
bounds as `failure`. A nightly run sends one entry for each red suite after
the first. `furtherFailures` without `failure`, or an entry outside the
bounds, returns `400`. Studio attributes and repairs each test with the entry
of its suite, and with `failure` when no entry matches. Receipts of older
runners omit both fields.

### Command memory evidence

`POST /{project}/runs` accepts optional `commandMemory` in launch order. Each
entry carries the SHA-256 hex `commandDigest` of the UTF-8 command, `exitCode`,
`timedOut` and `memory`. The optional `envelope.memory` summarizes the final
command or the failed throttled command. The reference fingerprint can carry
the same fields. The server rejects negative measurements and malformed
digests with `400`. Earlier receipts omit this evidence.

`maxBytes`, `highBytes` and `peakBytes` describe the leaf. `highEvents` and
`fullStallMicroseconds` are command-local increases in the high event count
and full pressure total. Unavailable readings are null. The runner state read
returns this evidence for subsequent sizing. The terminal receipt and retries
use the measurements saved with the original command.

For a dedicated container the receipt sets `envelope.cgroupKind` to
`container`. The start, terminal and reference fingerprints accept the same
value. A red result in this envelope can stop develop. The same canary and
environment fault rules apply as for `worker`.

In `commandMemory[].memory`, `maxBytes` is the inherited limit and `highBytes`
is null when `memory.high` is unlimited. Command-local deltas cover
`memory.events` counters `lowEvents`, `highEvents`, `maxEvents`, `oomEvents`,
`oomKills` and `oomGroupKills` and pressure totals `partialStallMicroseconds` and `fullStallMicroseconds`.
An increase in `oomKills` or `oomGroupKills` makes the receipt `inconclusive` with a memory
failure reason, even when the killed child left a successful parent.

A read-only `memory.peak` supplies the exact command `peakBytes` only when
the counter rises above its starting value. Otherwise `peakBytes` is null.
`containerLifetimePeakBytes` names the kernel's cumulative high-water mark.
`sampledRunPeakBytes` is the highest `memory.current` sample across the run
through this command, sampled at command boundaries and once per second.
Short spikes can fall between samples. These optional fields also appear in
`envelope.memory`. Older readers can ignore them. A missing counter or a
counter that moved backwards produces a null delta.

A failed or timed-out command with at least one high event and at least
10,000,000 microseconds of full stalls makes the run `inconclusive`. Studio
reports the limits, peak and stall time in `reason` and `inconclusiveReason`.
This evidence bypasses regression attribution, quarantine and repair cards.
An existing independent line stop still applies.

## Develop disposition

A failed test-envelope canary in command, failure-list or per-test evidence,
an explicit failed envelope check, or a terminal host observation of an
unavailable envelope makes the receipt inconclusive. Such a receipt cannot
satisfy measurement coverage, advance the window, open a repair card or add
a line stop. Runner state and run summaries return `inconclusive` for this
evidence. The stored receipt keeps its original verdict for replay and
historical stop recovery.
`GET /api/develop-states` and the runner state read expose the optional
`inconclusiveReason` value `Run had no reference envelope.` when it is the
recorded reason. A planning tick clears a stored stop whose supporting
incidents have only this evidence, so the tip can be measured again.

`GET /api/develop-states` returns `lastRed` for each project. It is an object
while `lineStop` is set and the project has a run with status `red`, and null
otherwise. It describes the latest such run:

| Field | Value |
|---|---|
| `runId` | ID of the run. |
| `tipSha` | Full commit the run measured. |
| `finishedAtUtc` | End of the run, or null when the receipt has none. |
| `failedCommands` | Commands whose verdict has an exit code other than 0, in verdict order, at most three. |
| `failedCommandCount` | Number of all such commands, also above three. |

A run reported as `inconclusive`, including one without a reference envelope,
is never `lastRed`. The field is informational and changes no stop or release
rule. The live state panel shows the first failed command, the run time and
the commit. Servers before AGT-5562 omit the field, and the panel then shows
only the label and the effect on releases.

## Missed-fault reason

An incident of the state read (`incidents[]`) that was classified as a
regression has the optional object `missedFault` (AGT-5584). Older incidents
and all other incidents leave it out.

| Field | Meaning |
|---|---|
| `reason` | `not-selected-rule-test`, `not-selected`, `selected-and-green` or `unknown`. |
| `test`, `runId` | The red test and the run that first showed it. |
| `cardKey`, `attributedMerge` | The attribution that the reason was computed from, or `null`. |
| `reviewId` | The review whose selection audit was compared, or `null`. |
| `hoursToRed` | Hours between the integration and the end of that run, or `null`. |
| `computedAtUtc` | When the reason was computed. |

Studio computes the reason once. When a later receipt confirms another merge as
the cause, the incident takes the new `attributedMerge` and card, the old reason
goes to the incident log as a row of class `MissedFault`, and a new reason is
stored. The [gates and review guide](../../areas/gates-and-review/guide.md#why-a-cards-tests-did-not-find-a-fault)
explains the reasons.

## Bounded coding execution

The checkout owner reports its run, step and elapsed age in the admission
reason while it holds custody. Requests have a two-minute limit, Git operations
five minutes, reference admission five minutes, and test commands two hours.
The window execution limit is three hours and the nightly limit is twelve hours.
A test command ends at most two minutes after its main process exits, also
while a descendant still holds its output open (AGT-5237). The command keeps
the main process's exit code. The runner ends descendants in the command's
process group and cgroup and logs
`post-merge test command N: main process exited with 0, a descendant held its output open for 120 s; output collection ended`.
The command and run limits apply also when a step ignores cancellation. Such a
step gets two minutes past the run limit. The run then ends as interrupted with
the reason `exceeded its time limit of 3 hours: a step did not stop after cancellation`
(12 hours for a nightly run). The checkout stays claimed until that step returns.
Workspace checkpoints have a separate two-minute budget. They hash regular
file contents and record the path, mode and kind of special Unix entries
without reading their contents. An unavailable or timed-out digest is stored
as null, preventing checkpoint reuse after restart. A live run continues.
The runner logs the entry at timeout. After each checkpoint it logs `post-merge
checkpoint entries=N durationMs=N` followed by `calculated` or `kept`. The
digest taken when the last running command ends is kept in memory (AGT-5523).
The checkpoint after the verdict uses it and reports `entries=0` when no
command, retry or reference run started and the runner wrote nothing else into
the work folder since. Journal writes do not count. A digest that was given up
is calculated again. After the last concurrent command finishes, the runner
collects its reports and empties the owned command temp directory (`t`) before
hashing the workspace. A cleanup error leaves the digest null for both the
command and its verdict. The runner logs the path and reports each refusal
cause once per run. A restarted runner always calculates the digest before it
reuses a checkpoint. The runner stops leftover processes in a command's cgroup
and its compiler server before it takes that digest. For a dedicated container the
local journal records the compilation ID and the existing process IDs and
kernel start times before launch. Cleanup and recovery compare these identities
with the read-only cgroup process list. A detached child remains in that
cgroup even after clearing its environment or starting a new session. Before recovery
uses the saved process list, the runner waits for coding slots and pending
claims to drain and closes new coding claims through cleanup. This also applies
when a placement-only grant permits delivery of a stored result. A busy host
or failed sweep leaves the journal in flight for retry before delivery.
Older journals with only the compilation ID use the saved marker. Journals
without the ID use workspace cleanup. Superseded journals are
archived and their owned work and short temp directories are removed. A fresh
run sweeps abandoned work folders and their owned short temp directories
without following links.
Other expired steps interrupt execution, cancel their child processes and record an
inconclusive receipt through the existing journal when a run has started. Before
start, a deadline records an admission reason on the pending window. Receipt
delivery has a separate two-minute settlement budget and a failed delivery stays
in the journal for recovery. Grant release has a ten-second request limit and
falls back to the existing lease expiry. A due window waiting for coding capacity
requests placement and reserves the next local coding admission opportunity when
placement returns `run` and no other project's post-merge run occupies the local
lane. While another project's run is active, the waiting window releases any
reservation it holds and reports `run of <project> active`, with one log entry
per refusal. It can reserve capacity on its next poll after the active run ends.
After six hours, the pending observation includes the age and refusal. Coding
share and memory admission continue to apply.
The coding share, the slot ceiling and the claim's `occupiedSlots` count the
same slots that the reservation holds: the coding slots of the reserving
runner (AGT-5344). Slots of other runners, reviews and gates on the same
machine do not count toward them; the host's load limit (0.50 per core by default) and memory
admission still measure the whole machine. A window waits for one or more of
these conditions, each named with its value and limit:

- `coding slots 4/5 in use, above the post-merge share of 50%`
- `coding slots 5/5 in use, no free coding slot`
- `load/core 0.72, above the limit of 0.50`
- the memory admission detail

The runner logs `post-merge waiting: <condition>` and records the condition as
the window's admission reason.
These reservations apply to shared hosts and [dedicated containers](#dedicated-host-and-load-limit).
A dedicated host with a delegated worker subtree keeps accepting coding work.
While the reservation holds coding slots, the coding runner reports the claim
hold `post-merge-reservation` (AGT-5237) with the reason
`Due post-merge window has reserved coding capacity, waiting for: <condition>.`
A run releases its reservation when it starts executing and when it ends. An
interrupted, failed or timed-out run always releases it. Each poll of a
waiting window that can reserve confirms the reservation and updates its
condition. Two bounds limit how long a reservation keeps coding slots closed
without its window starting. The one reached first ends it:

- 50 minutes in total (`PostMergeSchedulingPolicy.CodingReservationBound`), which
  applies while occupied slots have to become free: the p90 of 437 measured
  coding runs was 49 minutes.
- 10 minutes of waiting for the load alone
  (`PostMergeSchedulingPolicy.LoadReservationBound`, AGT-5532), which applies when
  the coding share and the slot ceiling no longer refuse and the load does. The
  reservation then has nothing left to free. The time starts at that change and
  starts again from zero when a slot condition or the memory admission refuses.
  A poll in which no condition refuses does not restart it.

The runner then releases the reservation, also while a poll does not return, and
logs the whole time the reservation was held and the bound that ended it,
`(bound 10 minutes)` or `(bound 50 minutes)`:
`post-merge project=<id>: coding reservation yielded after 10 minutes without a start (bound 10 minutes), waiting for: <condition>; coding work resumes until <time>, the window keeps its place`.
After either bound the host takes coding work again for 50 minutes and does not
start a routine nightly run. The window stays pending, is polled first among windows and starts in that
time when its conditions allow. After that time it reserves again.

The existing project coverage attention fact includes elapsed age and the latest
available admission or receipt reason once unmeasured develop history exceeds
24 hours. An exact-tip measurement clears the overdue coverage warning.
