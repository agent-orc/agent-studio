# Runtime asset compatibility

[RuntimeAssetContracts](../../../contracts/TaskServer.Contracts/RuntimeAssetContracts.cs) lists the path pattern, reader role, source, revision rule, failure scope, readable format majors and reader capabilities for each governed family. Select the reader as well as the path. A project definition can come from the task worktree, a specified Git tree, or the Task Server's digest-approved host copy. Studio binds a named runbook step to the Git blob at the definition commit, and a capable deploy host checks its installed copy against that digest before starting the run. A built-in team member comes from the running Studio assembly. Benchmark creation reads the manifest bytes from the resolved kit commit and checks their SHA-256 before provisioning the run (see [benchmark runs](bench-runs.md)).

| Document | Readable form | Required semantics |
| --- | --- | --- |
| Project definition | YAML with `schemaVersion: 1` or `2` | `project.commands` interprets the declared command set. Project sections and deployment vocabulary retain their version checks. The existing `capabilities` list describes the execution environment. |
| Quality analysis policy | JSON object with `schemaVersion: 1` and the v1 schema identity | `quality.step-overrides` applies boolean overrides for known steps. An incompatible policy makes the requested analysis unavailable. |
| Review base | Unversioned array (major 1), or an object with `schemaVersion: 2` and a `checks` array | `review.required-classes` freezes the listed test classes into the plan and requires execution receipts. The presence of `requiredClasses` in either form carries this obligation. |
| Merge-window checks | JSON object with `schemaVersion: 1` and a `checks` array | Matching rows prioritize declared suites in the affected window on the pinned integration tip. The asset is optional. See the [merge-window rules](../domains/pipeline.md#post-merge-develop-checks-t3-agt-3311). |
| Team member descriptor | JSON object with `schemaVersion: 1` | `team-member.operations` validates the operation catalogue and autonomy constraints. Descriptor values, including metadata, contribute to the revision digest. |

Benchmark file checks read bounded Git blob bytes at the reviewed deployment commit. A failed read or content assertion fails the phase check according to the [benchmark check contract](bench-runs.md#phase-progression-and-runjson).

Within a supported object format, put informational additions in the top-level `extensions` mapping. Its contents have no effect on execution, authority, or proof. Declare mandatory reader behavior in the top-level `requiredCapabilities` list. Omission requires only the semantics of the fields already present. A capability name cannot grant permission or supply a test receipt. Each reader rejects unknown requirements before applying the document. YAML uses the existing bounded project syntax.

For example, a major 2 review document can contain the following fields.

```json
{
  "schemaVersion": 2,
  "requiredCapabilities": ["review.required-classes"],
  "extensions": { "description": "Contract checks for the backend" },
  "checks": [
    { "suite": "backend-routine", "paths": ["*"], "requiredClasses": ["Example.ContractTests"] }
  ]
}
```

## Rollout and rollback

Deploy dual readers first. Continue publishing the existing array and project versions while older readers are in service. A project field that requires a new schema must be introduced under a supported new `schemaVersion`. An earlier reader refuses that version with `requires-platform` and names the requested schema. Integrate and deploy platform support to the runner and gate hosts before delivering the new project definition. During rollback, finish or park work with outstanding proof obligations, then restore the last compatible asset bytes before reverting binaries. In particular, a reader predating `requiredClasses` needs the earlier array bytes. Removing requirements from an in-flight plan would discard its proof obligations.

The [historical fixture runner](../../../scripts/test-historical-runtime-assets.sh) builds the pre-AGT-4483 reader from its pinned Git revision. It uses the same matrix as the current reader, including the actual policy blobs on both sides of that change. The [architecture guard](../../../backend.Tests/Architecture/RuntimeAssetReadGuardTests.cs) inventories raw C# read sites in the asset owners and identifiable policy paths in consuming hosts. Register a new read with its source and path pattern in the [read-site manifest](../../../backend.Tests/Architecture/Fixtures/runtime-asset-reads.tsv).

## Integration publication

Single-delivery, batch and standalone remote publication require a runtime compatibility
receipt when the candidate exposes changed project definitions, referenced runtime files,
fixed review checks or quality analysis policy. Classification uses the target and candidate
Git objects, including removed paths. Built-in team member descriptors and installed named
runbook steps take effect through deployment and keep their installation contracts.

The Studio observes its running build, registered local runners and pull-gate workers.
The Task Server supplies its running assembly identity, eligible registered releases
and unresolved coding, review and gate worker instances. A replaced runner identity
is retained for an unresolved worker. A pull-gate job retains its worker identity
from claim through cleanup. For SSH gate hosts without registration, record the
installed release under `RuntimeCompatibility:SshReleases:<host>` with `Release`,
`Revision` and `Integrity` where available. Update this record with the installation
while the host is drained. An unknown applicable reader holds publication.

A review worker handed off at a planned restart of the review service keeps its
lease under the old instance (AGT-4805). The replacement instance reports the
attempt in `ActiveAttempts` at registration, together with `workerRelease`: the
release identity of the detached worker process it adopted. Studio records the
adopting instance (`adoptedByInstanceId`) and that release (`workerRelease`) on
the lease. A worker that runs the adopter's release is covered by the adopter's
reader. A worker that runs another release, for example an older one left
running across a promotion, is a `runner` reader of its own release with the
capability `review-worker`, and resolves to that release's catalog row. A lease
of a gone instance without a recorded worker release stays an unknown reader and
still holds publication.

Provision an operator-owned, absolute artifact directory using
`RuntimeCompatibility:ArtifactRoot` in Studio and
`RUNTIME_COMPATIBILITY_ARTIFACT_ROOT` on the standalone publisher. Its
`catalog.json` is an array of records with `role` (`studio`, `task-server`, `runner`
or `gate`), `release`, full Git `revision`, `integrity` when reported by the
running process, `archive`, archive `sha256` and `entryPoint`. Provision archives
from the corresponding immutable deployed releases. Keep the dependency files
beside the entry point at the archive root. A current executable supports the
fixture probe command. A legacy framework-dependent release can specify its
managed DLL for the isolated assembly probe. An unavailable archive or unsupported
probe holds publication. Only trusted deployment tooling or operators can write the
catalog, archives and receipt directory.

The networked monolith deploy provisions this directory as
`<STUDIO_DATA_DIR>/runtime-compatibility`. The API mounts it read-only at
`/run/runtime-compatibility`. Before admission reopens, the deploy writes one record
and archive for each Studio, gate and runner release it installed. Retention follows the
reader cohort of the operator catalog diagnostics read below (AGT-5032): the deploy keeps
the generations of the candidate, of the exact rollback release and of every observed
reader, and prunes the others only after that check. An unknown or unresolved reader, a
missing rollback generation or an unresolved archive holds pruning. An unavailable cohort
or an unresolved candidate reader keeps admission closed. The server switch records the
SSH gate release together with the gate worker path it describes. The
[networked deploy runbook](../../operations/setup/networked-deploy.md#runtime-compatibility-catalog)
lists the record values, retention and the steps to rebuild the catalog by hand. At startup
Studio logs one warning and raises one `runtime_compatibility_unavailable` operator
advisory when `RuntimeCompatibility:ArtifactRoot` is missing or not absolute, or when it
has no readable `catalog.json`. Publication still holds in that state.

The probe uses candidate Git bytes in a private fixture. The released project
reader validates the definition with its strict parser, and the Studio reader
exercises review planning and quality selection when affected. For required
review classes, the resulting plan must carry test receipt obligations.
Probes run only readers. They execute no project commands. Executable probe
results must attest strict validation when project files change. If an older
executable cannot provide that evidence, use its trusted managed assembly
with the isolated assembly probe.

A deployed reader's refusal of an unsupported project field, schema or reader
capability returns `project-definition-incompatible` with its issue and release
identity. Single and standalone integration report the finding on the card.
A batch refusal sends members through per-task fallback to attribute the
finding to the responsible delivery. Unavailable compatibility evidence continues
to hold publication.

When Studio's merge-into-develop push refuses runtime compatibility, the verifier's
cause appears as `detail` in the `merge-into-develop-push` log line and as `Reason`
on the delivery's `push-finished` lane event. The card's `integration.detail` in
the task and task Git detail reads includes the same cause. A pending catalog wait
also includes the cause in `integration.failure.reason`. Older event records may
have a null `Reason`.

On delivered cards, the current publication refusal also appears in
`parkedBlocker` on board and card detail reads, with `blockerType` set to
`runtime-compatibility` and `reason` containing the refusal status and detail.
This projection reads the existing push step and requires no card lane move.
Deferred publication recovery uses the push step to back off while
`catalog.json` is missing. The wait starts at 30 seconds after a failed push,
doubles up to 10 minutes. The backstop checks Accepted cards every 15 seconds
and bypasses the delay once the file exists.
Reviewed catalog waits use the integration queue's existing six-hour deadline.

### Operator catalog diagnostics

`GET /api/operator/runtime-compatibility/readers` requires `workspace.operate`.
Use `studio-op get /api/operator/runtime-compatibility/readers` after a publication
refusal. The read takes no parameters and returns HTTP `200` with
`catalogReadable` and `readers`. Each row includes `role`, `instance`, `release`,
`revision`, `integrity`, `source` and `resolved` for one reader Studio observes
during publication. Unreported identity fields are null. The source values are
`build`, `runner-snapshot`, `review-lease`, `pull-gate`, `ssh-gate` and
`task-server` for workers reported by a configured Task Server.

`catalogReadable` is true when Studio can load and parse a structurally valid
`catalog.json`. `resolved` is true when exactly one row matches the reader by
publication's release, revision and integrity rules. An unreadable catalog
yields `resolved: false` for every observed reader. An unavailable cohort returns
HTTP `503` with a problem detail. This read checks catalog rows only. Publication
also checks archive bytes and runtime probes.

### Reader-cohort API

A standalone publisher builds the cohort from two reads and holds publication if
either fails.

- `GET /api/v1/integrations/runtime-readers` on the Task Server requires the
  `tasks:read` scope of the `/api/v1/integrations` group and, in addition, either
  the `runs:claim` or the `management` scope. Behind the Studio proxy, runner tokens need
  the runner claim scope. The `200` response is a `RuntimeReaderCohort`:
  `{"readers":[{"role","instance","release","revision","integrity","capabilities"}]}`.
  `role` is `studio`, `task-server`, `runner` or `gate`. `release`, `revision` and
  `integrity` are `null` when a reader did not report them. The response covers the
  running Task Server, eligible registered releases and unresolved worker
  instances. A response without a `task-server` reader counts as unavailable.
- `GET /api/runner/post-merge/projects/{project}?runtimeReaders=true` on the Studio
  requires the runner claim scope and a runner bound to the project. Without that
  binding it returns `404`. A post-merge instance header without the current grant
  returns `409`. The `200` response is the post-merge project state, with
  `runtimeReaders` set to the Studio's local cohort: the running build, registered
  local runners and pull-gate workers. Without the query parameter,
  `runtimeReaders` is `null`.

The publisher joins both lists and resolves each reader in the artifact catalog.

The durable receipt binds the target ref and tip, candidate commit and tree,
input content digests, release and archive identities, capability set and receipt
version. Reuse checks the archived bytes and reads the live cohort again. The remote
push compares the expected tip atomically and still requires fast-forward ancestry.
Unavailable, incompatible and changed evidence preserve both the published ref
and the candidate. Standalone integration executors must register the receipt
protocol capability. Drain outstanding standalone publication leases before
upgrading a fleet from a release that can publish without this protocol.

## Release rehearsal

From a Linux checkout with a successful `scripts/agent-check.sh build`, run
`bash scripts/test-historical-runtime-assets.sh --rollout /absolute/path/to/new-evidence-directory`.
The rehearsal builds the pinned pre-AGT-4483 Studio and runner sources in a temporary
directory and resolves those binaries alongside the current build in a private
artifact catalog. It runs the publication path against a local bare Git ref
and exercises prompt and workspace reads, review claims, completion replay and
installed runbook execution in isolated fixtures.

Keep the generated JSON evidence and reader hashes with the rehearsal results.
The publication evidence includes the actual integration receipts with their
candidate, target, content hashes and fleet identities. The pending-review,
completion and helper evidence records the specific input and binary hashes
for each exercised boundary. The historical Studio parser runs from the pinned
source build. The endpoint test models the older planner capability on the
current host, and the completion test reopens the current store with a retained
legacy wire payload.

## Prompt rule blocks

The [prompt enrichment step](../domains/pipeline.md#mandatory-prompt-rules)
loads platform defaults from the installed backend assembly and project blocks
from the installation's [Studio data repository](studio-data-repository.md#goals-and-rules-for-agents).
Until a project's migration commit exists, it also reads the legacy blocks in
`.agent-studio/prompt-rules/` of the configured project repository. The backend validates every required
default before accepting work. A project rule read or validation failure is
scoped to that file and appears as a typed warning in the enrichment report.
The project file `card-writing-guide.md` is an addition to the platform
default of the same id; `GET /api/projects/{projectName}/card-writing-guide`
returns the effective text ([card-writing guide](card-writing-guide.md)).
