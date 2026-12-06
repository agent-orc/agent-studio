# Runtime asset compatibility

[RuntimeAssetContracts](../../../contracts/TaskServer.Contracts/RuntimeAssetContracts.cs) lists the path pattern, reader role, source, revision rule, failure scope, readable format majors and reader capabilities for each governed family. Select the reader as well as the path. A project definition can come from the task worktree, a specified Git tree, or the Task Server's digest-approved host copy. Studio binds a named runbook step to the Git blob at the definition commit, and a capable deploy host checks its installed copy against that digest before starting the run. A built-in persona comes from the running Studio assembly.

| Document | Readable form | Required semantics |
| --- | --- | --- |
| Project definition | YAML with `schemaVersion: 1` or `2` | `project.commands` interprets the declared command set. Project sections and deployment vocabulary retain their version checks. The existing `capabilities` list describes the execution environment. |
| Quality analysis policy | JSON object with `schemaVersion: 1` and the v1 schema identity | `quality.step-overrides` applies boolean overrides for known steps. An incompatible policy makes the requested analysis unavailable. |
| Review base | Unversioned array (major 1), or an object with `schemaVersion: 2` and a `checks` array | `review.required-classes` freezes the listed test classes into the plan and requires execution receipts. The presence of `requiredClasses` in either form carries this obligation. |
| Persona descriptor | JSON object with `schemaVersion: 1` | `persona.operations` validates the operation catalogue and autonomy constraints. Descriptor values, including metadata, contribute to the revision digest. |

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

Deploy dual readers first. Continue publishing the existing array and project versions while older readers are in service. Introduce an envelope, extension field or required capability only after every affected reader supports it. During rollback, finish or park work with outstanding proof obligations, then restore the last compatible asset bytes before reverting binaries. In particular, a reader predating `requiredClasses` needs the earlier array bytes. Removing requirements from an in-flight plan would discard its proof obligations.

The [historical fixture runner](../../../scripts/test-historical-runtime-assets.sh) builds the pre-AGT-4483 reader from its pinned Git revision. It uses the same matrix as the current reader, including the actual policy blobs on both sides of that change. The [architecture guard](../../../backend.Tests/Architecture/RuntimeAssetReadGuardTests.cs) inventories raw C# read sites in the asset owners and identifiable policy paths in consuming hosts. Register a new read with its source and path pattern in the [read-site manifest](../../../backend.Tests/Architecture/Fixtures/runtime-asset-reads.tsv).

## Integration publication

Single-delivery, batch and standalone remote publication require a runtime compatibility
receipt when the candidate exposes changed project definitions, referenced runtime files,
fixed review checks or quality analysis policy. Classification uses the target and candidate
Git objects, including removed paths. Built-in persona descriptors and installed named
runbook steps take effect through deployment and keep their installation contracts.

The Studio observes its running build, registered local runners and pull-gate workers.
The Task Server supplies its running assembly identity, eligible registered releases
and unresolved coding, review and gate worker instances. A replaced runner identity
is retained for an unresolved worker. A pull-gate job retains its worker identity
from claim through cleanup. For SSH gate hosts without registration, record the
installed release under `RuntimeCompatibility:SshReleases:<host>` with `Release`,
`Revision` and `Integrity` where available. Update this record with the installation
while the host is drained. Without that setting the Studio reads the host's record
from `ssh-releases.json` in the artifact directory, a JSON object keyed by host with
`release`, `revision` and `integrity`. An unknown applicable reader holds publication.

Provision an operator-owned, absolute artifact directory using
`RuntimeCompatibility:ArtifactRoot` in Studio and
`RUNTIME_COMPATIBILITY_ARTIFACT_ROOT` on the standalone publisher. Its
`catalog.json` is an array of records with `role` (`studio`, `task-server`, `runner`
or `gate`), `release`, full Git `revision`, `integrity` when reported by the
running process, `archive`, archive `sha256` and `entryPoint`. Provision archives
from the corresponding immutable deployed releases. The Studio executable writes
this directory with `OrchestratorApi.dll --runtime-compatibility-catalog add|ssh-gate|show`,
using the reader's row shape ([RuntimeAssetCatalog](../../../cli-hosting/RuntimeAssets/RuntimeAssetCatalog.cs)).
Without an explicit identity it takes `release`, `revision` and `integrity` from the
release directory's `build-manifest.json` and `RELEASE-SHA`, as the running reader
does. The networked stack runs it on every deploy through
[runtime-compatibility.sh](../../../deploy/compose/monolith-networked/runtime-compatibility.sh)
([runbook](../../operations/setup/studio-website.md#runtime-compatibility-evidence)). Keep the dependency files
beside the entry point at the archive root. A current executable supports the
fixture probe command. A legacy framework-dependent release can specify its
managed DLL for the isolated assembly probe. An unavailable archive or unsupported
probe holds publication. Only trusted deployment tooling or operators can write the
catalog, archives and receipt directory.

The probe uses candidate Git bytes in a private fixture. The released project
reader parses the definition, and the Studio reader exercises review planning and
quality selection when affected. For required review classes, the resulting plan
must carry test receipt obligations. Probes do not run project commands.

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
and the candidate. In single-delivery publication the Studio records such a hold in
`runtime-compatibility-hold.json` in the job folder. It projects the hold as the card's
parked blocker (`blockerType` `runtime-compatibility`, reason `<status>: <detail>`)
in any lane, so the board, card detail and `studio-op card` show it. The handoff
replay waits 30 seconds after the first hold and doubles the wait up to 10 minutes.
It replays at once when the evidence stamp changes: the Studio build, or the bytes of
`catalog.json` or `ssh-releases.json`. The next push that is not held clears the
record, and so does the replay sweep once the held candidate is on the remote branch. Standalone integration executors must register the receipt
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
