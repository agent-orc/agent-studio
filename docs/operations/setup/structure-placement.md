# Structure: observed hosts, placement file and facts

Operations / Structure (`#/workspace/operations/structure`) shows what runs. It
needs no declaration: every host that reports becomes a node, and the Studio
server shows with its components. A placement file adds names, locations,
externals and links. It is separate from the
[connectivity manifest](./connectivity-manifest.md) and cannot change
connectivity.

Source: `backend/Features/Management/Connectivity/` (`StructureProjection`,
`ObservedStructureProjection`, `StructureSnapshotService`,
`StructurePlacement`, `StudioSelfObserver`, `StructureDataLocations`).

## What shows without any declaration

| Node | Id | Source |
|---|---|---|
| Reporting host (coding, review, gate) | `machine:{hostId}` | The host's capability advertisement, or the gate host registration |
| Runner role on a host | `component:{hostId}:{runnerId}` | The capability advertisement. A structure reading can report the role as `coding`, `review`, `post` or `gate`. |
| Enclosing machine a host names | `machine:{id}` from `RUNNER_PARENT_MACHINE` | Host placement report |
| Studio server | `machine:{Structure:MachineId}`, default `machine:studio-server` | What the API observes about its own machine |
| API, web, edge, engine | `component:{machineId}:api`, `:web`, `:edge`, `:engine` | The API itself, engine readiness, forwarded requests, and a host container report |
| Container a host's container runtime lists | `observed-container:{hostId}:{name}` | Host container report |
| Observed runner connection | `link:machine:{hostId}>component:{machineId}:api:control` | Host telemetry or a receiver-observed heartbeat. |
| Supervised runner link | `link:machine:{machineId}>machine:{hostId}:{kind}` | `RunnerLinks` state |

A node that reports and is not declared has `provenance: "observed"` and the
view marks it "not declared". Nothing that reports is hidden: a host that
stopped reporting stays as `stale` with its last seen time.

Ids come from the reports and the configuration, never from a boot id, a
process id or an order. They stay the same across reports and restarts, so
assessments and the canvas layers can attach to nodes, links and data
locations by id.

## Machine kind and nesting from the hosts

Each agent host detects the kind of place it runs in and reports it in its
telemetry (`placement`): `container`, `vm`, `physical` or `unknown`. It reads
the container markers (`/.dockerenv`, `/run/.containerenv`, the cgroup of
process 1), asks `systemd-detect-virt` where the host has it, and otherwise
reads the DMI identity and the `hypervisor` processor flag.

Two optional runner settings add what a host cannot detect:

| Environment variable | CLI flag | Meaning |
|---|---|---|
| `RUNNER_PARENT_MACHINE` | `--parent-machine` | Enclosing machines as a slash-separated path, outermost first, for example `home-lab/linux-vm`. A segment may name its kind: `home-lab=physical/linux-vm=vm`. Without a kind the outermost machine is physical and inner ones are virtual machines. |
| `RUNNER_CONTAINER_NAME` | `--container-name` | Name of the container the daemon runs in. It labels the node and matches the container report of the machine. |

With `RUNNER_PARENT_MACHINE=home-lab/linux-vm` on a review host container the
view nests container in virtual machine in physical machine without a
manifest. A host without these settings shows with its detected kind directly
in the installation. A host on an older release reports no placement and
still shows, flat, as a host.

A daemon that runs on the Studio server itself (same kernel as the API, not in
a container) shows as an agent host inside the Studio server node, and the
containers it lists belong to that machine. The container whose id is the
API's host name is the API. Web, edge and engine match the last word of the
container name (`frontend` or `web`, `edge` or `caddy`, `engine`) within the
API container's name prefix. A container that matches nothing shows as it is,
for example a leftover stage container of a deploy run.

## Placement file

Set `Structure:PlacementPath` to a JSON file with `machines`, `externals` and
`structureLinks`. The schema of the three lists is the one the connectivity
manifest uses ([field table](./connectivity-manifest.md)). Any other key is
ignored.

- The file is read by the structure projection only. `ConnectivityPolicy`,
  listeners and `RunnerLinks` never see it; setting or editing it does not
  change connectivity and needs no restart.
- Declared and observed nodes join by id: a machine with `"id": "review-1"`
  is the node of the host that reports as `review-1`. The declaration gives
  name, kind, location and parent; the report gives state and facts.
- A declared machine that does not report stays "not observed".
- A link may end at a host that only reports.
- When a connectivity manifest also declares machines, the placement file
  wins per id and the manifest keeps what the file does not name.
- An unreadable or invalid file makes the view answer 503 with the reason
  instead of silently dropping the declarations.

Role-named example: [`deploy/connectivity/structure-placement.example.json`](../../../deploy/connectivity/structure-placement.example.json).
Host names, domains and addresses of an installation belong in the file on
that installation, not in a repository.

| Setting | Default | Meaning |
|---|---|---|
| `Structure:PlacementPath` | unset | Path of the placement file. |
| `Structure:MachineId` | `studio-server` | Id of the Studio server node. Use the id the placement file declares for it. |
| `Structure:MachineName` | `Studio server` | Label of the Studio server node when nothing declares it. |
| `Structure:MachineKind` | detected | Kind of the Studio server node, for example `cloud-server`. |
| `Structure:EdgeCertificatesPath` | unset | Directory of the edge certificates, when the API can read it. |

## Facts per node and link

Facts are values, not judgements. Ranking and wording come later from
assessments. Every member is optional; a host that does not report a value
omits it.

| Field of `facts` | Content |
|---|---|
| `hostId`, `machineKind`, `virtualization`, `containerName`, `roles`, `lastSeenAt` | Identity and placement as reported |
| `performance` | `cpuPercent`, `cpuCores`, `load1`, `load5`, `load15`, `memoryUsedBytes`, `memoryTotalBytes`, `disks[]` (`mount`, `purpose`, `usedBytes`, `freeBytes`, `totalBytes`), `networkReceiveBytesPerSecond`, `networkTransmitBytesPerSecond`, `observedAt` |
| `capacity` | `busySlots`, `freeSlots`, `totalSlots`, `runningCards[]` |
| `release` | `version`, `stableVersion`, `state` (`current`, `behind`, `differs`, `unknown`), `behind`, `pendingInstall` |
| `dataLocations[]` | On the Studio server: `id` (`data:{machineId}:{role}`), `role`, `label`, `sourceRef`, `exists`, `sizeBytes`, `sizeComplete`, `measuredAt`, `backupCovered`, `gitRemoteCovered`, `coverage` |
| `warnings` | `tools[]` (`name`, `kind`, `version`, `targetVersion`, `state`), `missingRequired[]`, `behindRequired[]`, `releaseBehind`, `pendingHostInstall`, `linksDown[]`, `blockedCards[]` (`key`, `state`, `reason`) |

Data location roles: `workspace-repository` (`TaskRepository`),
`project-checkouts` (project registry), `application-state` (local state
root), `secrets-key` (`Secrets:KeyFile`) and `edge-certificates`
(`Structure:EdgeCertificatesPath`). The absolute path never leaves the host;
`sourceRef` names the setting. `backupCovered` is true when backups are
configured and a source of `/api/operator/backups` contains the location.
`gitRemoteCovered` is true when the location is a git checkout with a remote
(for project checkouts: every checkout). Sizes come from a bounded walk at
most every 15 minutes; `sizeComplete` is false when the walk stopped early.

`blockedCards[].state` is `refused` when a claim was refused because the role
never offered the capability in `reason`, and `parked` when the capability is
held back for now (stale, not ready, probe undecided).

A link has a stable `id`, its current `kind` and `facts`. Link facts include `state`
(`up`, `down`, `stale`, `not observed`), `latencyMs` where the link is probed
(the round trip of the host's capability advertisement), `probedAt` and
`transport`.

Host telemetry gained `placement`, `networkReceiveBytesPerSecond`,
`networkTransmitBytesPerSecond` and `taskServerRoundTripMs`, and each listed
container its short `id`. All are optional on the wire.

## Host and API readings in schema 3

Each Linux runner includes a `structure` reading with its capability advertisement.
The reading names the enrolled observer and gives `observedAt` and `freshUntil`
(90 seconds). Collectors use their service account. Block devices come from
sysfs, RAID membership from the MD driver, and mount usage joins on the kernel
device number. The service and each delegated worker report cumulative CPU
microseconds, mean cores used since the preceding sample, and current memory
bytes. Slot records associate card keys with workers.

The structure map lists data devices. Linux skips RAM, compressed RAM and
loop devices. It also skips an unmounted virtio boot image (`vda` up to
128 MiB with no reported filesystem or array members). The optional
`structure.devices[].mounted` flag includes partition mounts outside the
sampled paths. Older reports omit it, so the map uses the reported filesystems,
members and size. A work mount without a block device, such as virtiofs,
appears once as `Runner work` with its measured capacity and free space in
`filesystems[]`. For older VM reports the map can use the heartbeat's
`filesystems[]` entry for `runner work` only when no remaining data device
could back the work path. A disk with unknown mount status can also host the
work directory even if its only sample covers another path.
The VM shows services above storage.
At overview zoom the map shortens long names with an ellipsis. Select a box
to read its full name.

When several observers report machine performance, the newest performance
measurement wins. Its `facts.performance.sample` gives the observer, measurement
time and 90-second expiry. A later structure collection has its own
`facts.sample` and does not extend the lifetime of the performance measurement.
A container's `detectedContainer` reports the result of its own
`systemd-detect-virt --container` check. Its DMI product and VM detector can
describe the enclosing machine. When that machine also reports directly, its
own structure reading supplies its placement fields and their timestamp.

Disk usage from an independent SSH gate probe carries its own `disks[].sample`.
It fills a missing disk reading or replaces one of the same age or older.

On the Studio machine the collector reads Docker scopes directly under
`studio.slice`. The namespace init process identifies the API and engine
assemblies, or the frontend and edge Caddyfile mounts. The init start tick
gives uptime. Image and restart count require readable container metadata.
Missing files leave individual values null. The collector uses no Docker
socket for this slice. Systemd post-merge window units report independently.

The API measures requests in flight and arrivals per second. Queue counts cover
waiting integration rows, pending reviews, pending post-merge windows and
the published coding Ready lane. The last two count windows and cards,
respectively. The review queue is shared among review runners. A missing board or
authority reading leaves the corresponding count null. The queued-tasks trend sums the coding, review
and pull-gate queues, matching the prototype.
A five-second sampler retains at most 180 points for 15 minutes in memory.
An API restart or disconnected copy reads the last Linux host observations from
`telemetry/structure/last-reports.json` under the task repository. They retain
their original observation times and expire from the cache 14 days after the
last heartbeat. During a Task Server outage, repeated reads respect the same
deadline. Legacy reports from the last successful read remain available in
memory until that deadline.
The activity feed holds the 20 most recent distinct observed events, newest
first. The API also exposes weekly subscription windows from its quota cache
with the original fetch time and cache expiry.

A receiver records the address class and scheme of the runner advertisement.
The public route follows `Security:PublicCloudflareEdge` and the Studio proxy
configuration. `RemoteGate:SshHost` declares an SSH route. Where the gate uses
an overlay, set `Structure:GateNetwork` to `overlay` or declare the specific
overlay links in the placement file. Declare operator workstation membership
there if the workstation sends no reports. Declared routes have unknown
health until a probe or supervisor supplies evidence.

### Migrating workspace consumers from schema 2 to 3

The original six-node Studio view (installation, server and four components)
is still valid. As hosts supply structure readings, an existing node ID can
acquire a different `kind` or `parentId`.

| Existing node | Schema 2 or legacy report | With a schema 3 structure reading |
|---|---|---|
| Runner component, normally `component:{hostId}:{runnerId}` | An observed runner is a `process` under its reporting host. A declared runner uses its declared kind and parent. | The same component becomes a `service` when the runner reports container placement, or a `host-service` otherwise. Its parent stays the same. |
| Studio API, web, edge or engine, normally `component:{machineId}:{role}` | A direct child of `machine:{machineId}`, with kind `process`, `container` or its declared kind. | When the Studio slice reports a unique container for that role and it matches the component, the component keeps its ID, has kind `container` and moves under `stack:machine:{machineId}:studio`. This new `container-stack` is itself a child of `machine:{machineId}`. |

A runner without a structure reading keeps its earlier representation. The
stack appears when the slice reports containers. A Studio component without a
matching slice container stays under the machine. A slice container with no
match gets its own ID under the stack.

For snapshots and `structureDelta.nodes`, match nodes by `id`, classify each
by its current `kind` and use `parentId` to place it in the tree. For example,
`component:studio-server:api` moves under `stack:machine:studio-server:studio`.
Links still refer to that API by its component ID.
[Recorded workspace response](../../../testdata/structure/workspace.json)

In schema 2 a reported runner control connection has kind `control`. Schema 3
keeps that kind for legacy reports. An observed runner connection always uses
`link:{from}>{to}:control` when there is no matching declaration. When a
heartbeat includes receiver-observed peer information, the connection has kind
`runner-to-server`. The ID is the same even when the control status is unknown.
For several runners on one host, the newest receiver timestamp supplies the
shared link's health, address class, transport and accompanying round trip.
The heartbeat expires after 90 seconds. A matching declared connection keeps
its ID and label when the receiver supplies these measurements.
Consumers should join snapshots and deltas by the returned `id` and use
`kind` to classify the connection.

## Reading and live updates

`GET /api/v1/operations/structure?scope=workspace|project:{id}&environment={id}`
returns `nodes`, `links`, `revision`, `generatedAt` and `schemaVersion` (3). The workspace scope also returns `history`.

- The projection is cached per scope and refreshed every 5 seconds in the
  background while a view reads or subscribes. A request reads the cache. It
  never rebuilds the projection per client and never asks a host: host
  reports, the declared part (at most every 30 seconds) and data locations
  are read on the service's own cadence.
- `revision` is the entity tag. A read with `If-None-Match: "{revision}"`
  answers 304 when nothing changed.
- The Studio hub pushes `structureDelta` to views that called
  `SubscribeToStructure(scope, environment)` (`UnsubscribeFromStructure` to
  leave). A delta has `scope`, `environment`, `baseRevision`, `revision`,
  `generatedAt`, `nodes`, `removedNodes`, `links` and `removedLinks`, plus `history` when the recorded series or events changed, and
  holds only what changed. A view whose revision differs from `baseRevision`
  reads the structure again.
- The view applies fact updates in place, reads again when nodes or links
  come or go, converges every 15 seconds with its entity tag, and reads every
  5 seconds while the hub is down.

Observed hosts show in the workspace picture. A project or environment excerpt
stays declaration driven.

## Where work runs

Open **Operations → Structure → Where work runs** to compare the kinds of work
each host can take. Containers and services contribute to their enclosing
execution host. Use the project selector to see which coding runners match a
project's execution location and host policy. The matrix uses current
registrations, available telemetry, and gate transport settings. A specific
job can require additional capabilities.

### Studio work placement API

`GET /api/v1/operations/structure/work-placement` requires the
`workspace.operate` permission. It returns a read-only workspace snapshot as
JSON with HTTP 200 and `Cache-Control: no-store`. The view polls it every ten seconds
while open. The optional `?project={id}` selects a non-archived project by
its exact registry ID. The selection applies the project's coding location,
runner project policy and gate canary route while retaining the workspace
host list. An absent or unmatched ID returns the workspace view with
`project: null`. The optional `?host={id}` scopes the readiness blocks to
one execution machine, including the roles reported by its containers.
The first machine in display order is selected when no host ID matches.
If the workspace Structure snapshot is unavailable, the
endpoint returns a 503 problem response with its error detail.

| Response field | Meaning |
|---|---|
| `hosts[]` | Each entry has `id` (an execution host ID in the Structure namespace), `name`, `taskServer`, `publicWeb`, `load` (one-minute load average), `cores`, `cpu` (percent), `observedAt` and `pressure`. The entry's `cells[]` lists its work types. |
| `projects[]` | Non-archived projects with `id`, `name`, effective coding `location` (`local`, `class:{platform}` or a runner ID or name) and `claimedGate` (whether that project's merge gate resolves to the claimed transport). |
| `project` | Selected project ID or null. |
| `host` | Selected execution machine ID or null. |
| `blocks[]` | Each readiness block has a stable `id`, a `state` (`in-use`, `off`, `missing` or `unknown`), a `source` and a nullable configured `mode`. When available, `delivered` gives capability availability, `explanation` describes the effect of the configuration and `observation` identifies recent evidence or its absence. |
| `enrollOnHost` | Name of the first idle host with a runner registration and a missing coding role, or null when there is no such suggestion. |
| `sshHost` | Structure host label for the fixed gate route when SSH applies and the target resolves to a host in the view, otherwise null. |
| `unevenLoad` | True when the snapshot contains both a full and an idle host. |

The pressure values are `full` (CPU at least 90 percent or one-minute load
at least the reported positive core count), `idle` (CPU at most 10 percent
and load below that core threshold, if reported), `normal` or `unknown`.
An expired or missing performance sample gives `unknown` with null metrics.
The expiry comes from the performance sample's `freshUntil`, or 90 seconds
after its measurement for older samples. `observedAt` can still carry the
last measurement time. Role registrations are considered connected when
their status is active or online and their heartbeat is at most three minutes old.

Each cell identifies its `work` as `coding`, `review`, `gate`,
`integration`, `post-merge` or `one-shot`. The `state` is `runs` for work
running or assigned to that host, `available` for a host that can take it,
`waiting` for a temporary hold, `blocked` for a missing requirement or
route, or `special` for work handled centrally on the Task Server.

The localized UI uses the cell's `reason` code and these supporting fields.

| Fields | Meaning |
|---|---|
| `reason`, `subject` | Machine-readable explanation, with `subject` carrying the location or project name for `project-pinned`, `project-class` and `project-policy`. Other codes include `role-missing`, `provider`, `push`, `fixed-ssh` and `studio-only`. |
| `busy`, `free`, `slots` | Observed slot counts where available. A cell can sum counts from several role registrations on a host. A fixed SSH gate cell can report `slots` when occupancy is unavailable. |
| `loadPerCore`, `limit` | The runner's measured load per core and its claim threshold when the reason is `claim-load`. |
| `runnerId` | The runner behind the selected explanation, when applicable. |

Nullable metrics and slot counts represent unavailable or inapplicable data.
Zero is a reported or derived value. Cell states explain the current
registration, settings and telemetry. Claim admission still checks the
requirements of each job.

### Task Server placement modes API

`GET /api/v1/management/work-placement-modes` on the standalone Task Server
requires the `management` scope and the versioned
[`X-Task-Protocol-Version` header](./task-server.md#configuration-and-health). It takes no query
parameters and returns the following configured values as JSON with HTTP 200.

| Field | Setting and default |
|---|---|
| `dynamicPlacementMode` | `TaskServer:DynamicPlacementMode`, default `shadow`. |
| `dynamicPlacementCanaryHostIds` | The two distinct host IDs where Coding enforces placement for the configured project in `canary` mode. Coding records shadow comparisons in other modes, including an unsupported value such as `on`. |
| `dynamicPlacementCanaryProjectId` | Canonical Task Server project ID for coding enforcement. An empty value indicates that no project is configured. |
| `gateGrantCanaryHostIds` | Host IDs where claimed gates use grants in `canary` mode. |
| `accountAwareAdmission` | Whether Task Server model-route admission is enabled. Account binding evidence alone does not establish a claim outcome. |
| `gateAdmissionMode` | `TaskServer:GateAdmissionMode`, default `slot`. `canary` reserves host grants for the configured cohort and `grant` uses host grants across the fleet. |
| `attemptCredentialCanaryEnabled` | Boolean from `TaskServer:AttemptCredentialCanaryEnabled`, default `false`. |

Studio gives its configured Task Server four seconds to read the modes,
provider account bindings and, when a remote project is selected, its
recent placement receipts. Absent authorities and older responses leave
the affected facts unknown. Runner containment mode and host-agent
adapter evidence come from fresh capability advertisements. A connected
runner proves a current registration, while the enrollment method remains
unknown. A canonical binding identifies the provider account for the reporting
role. Model-route admission can use that binding when enabled.

Active coding canary placement requires fresh coding executor evidence. The
snapshot also describes the latest placement receipt from the last 90 seconds
for the selected project and a current coding role on the selected host. Each
new job goes through admission independently. The Task Server's
`GET /api/v1/hosts/placement-shadow` endpoint accepts an optional `projectId`
filter with a `projectName` fallback for Studio registry IDs. Repeated
`runnerIds` and the inclusive `observedSince` and `observedThrough` timestamps
scope the receipts before the limit applies. A runner filter matches receipts
for the runner's registered host. Filtered responses identify the canonical
project even when no receipts match. Each receipt includes the project ID
when its task still exists and includes the coding evaluation when recorded.

## Execution history API

`GET /api/v1/operations/structure/execution` returns the shared Structure
worker's execution observations. The route requires `workspace.operate`.
Workload identities also require `project.read` for the associated project.
The optional `?project={id}` narrows current and historical workloads and
returns 404 when the project is unknown or outside the caller's scope.
Capacity measurements describe installation infrastructure and remain
workspace-wide. Responses set `Cache-Control: no-store`.

The worker samples at most once every 15 seconds and keeps 15 minutes of
history in memory. Each frame accepts up to 128 runner reports, 128 container
measurements, and 128 active leases. `capacityTruncated` and
`workloads.incomplete` indicate partial observations. A browser read only
uses the published history. History starts empty when Studio starts.

- `hostCpu` reports whole-host CPU percent and logical cores from the
  heartbeat, once per machine per frame. A VM's percentage uses its own
  kernel and cores.
- `containerCpu` reports CPU cores used from the container cgroup rate.
  `task-server` identifies standalone Task Server and `api` identifies the
  Studio API. Rates can be null while counters are unavailable or warming up.
- `roleSlots` keeps each executor instance's advertised and occupied slots
  with separate source timestamps. An absent occupied measurement stays null.
- `workloads` records coding and review lease bindings as observed in each
  frame. Its bindings carry the project, card, attempt, executor instance and
  location. An empty list records an observation with no visible bindings.
  A null list indicates an unavailable authority observation.
  `currentWorkloads` removes expired bindings using the response's `asOf`
  time. Historical frames retain the bindings and expiry times they observed.

Compare each source's `observedAt` and `freshUntil` against the frame time or
response `asOf`. Capacity lists contain new observations since the previous
frame. A source can be unchanged across a frame and expire between frames.
