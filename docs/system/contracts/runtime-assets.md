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
