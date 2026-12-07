# dependency-map

Roslyn mapping of test files to the production areas they use (AGT-4750). It
plans the split of `backend.Tests` into area test projects for
`scripts/split-backend-tests.py` and can export area-to-area reference counts.

```sh
dotnet run --project tools/dependency-map/src -- \
  --config tools/dependency-map/backend-tests-split.json \
  --previous-plan tools/dependency-map/backend-tests.plan.json \
  --plan plan.json --summary plan-summary.md [--facts facts.json] \
  [--edges edges.csv --edges-scope production|tests|all]
```

- `src/`: the tool. It loads `agent-taskboard.sln` with MSBuildWorkspace, so
  run `dotnet restore agent-taskboard.sln` first. Exit code 1 means files
  without a target project; the summary lists them.
- `backend-tests-split.json`: the cut (areas per project, threshold, shared
  sources, pins).
- `backend-tests.plan.json`: the reviewed plan; a re-run keeps its placements.
- `templates/`: the shared build props and run settings the move installs.
- `tests/`: `dotnet test tools/dependency-map/tests`.

How the plan decides and what the layout looks like:
[docs/operations/testing/backend-test-projects.md](../../docs/operations/testing/backend-test-projects.md).
