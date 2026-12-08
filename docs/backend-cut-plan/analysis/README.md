# Backend dependency map: analysis code

The data behind [the backend cut plan](../index.html), measured on
`2bc014b29da926e4125a6bbabd41f2aff954638a` on 6 December 2026.

## Run

```sh
docs/backend-cut-plan/analysis/run.sh /tmp/backend-map
```

`run.sh` captures the compiler inputs of `backend/OrchestratorApi.csproj`,
`backend.Tests` and `runner.Tests` with MSBuild, builds and runs the
dependency map, reads four weeks of change coupling from git, and derives the
data files into `<work-dir>/data`. A rerun at the same commit reproduces every
file in `../data` outside `recheck/` byte for byte except the run timings in
`../data/map/summary.json`.

The re-check of 8 December 2026 needs no build:

```sh
python3 -I docs/backend-cut-plan/analysis/recheck.py --at bd7222515b
```

It writes `../data/recheck/`; a rerun at the same commit with the same Dossier
text reproduces it byte for byte (`paths.csv` lists the paths the Dossier
names).

## Files

| File | Role |
|---|---|
| `DependencyMap.csproj`, `Program.cs` | Roslyn semantic model over the backend compilation, built from the MSBuild compiler inputs with the build's source generators. Every name is bound; a reference counts when its symbol is declared in another area. Test projects compile against the in-memory backend compilation. |
| `cochange.py` | Card-level change sets of the integration branch: first-parent history, one card per `Integrate AGT-N` merge or task trailer, backend areas per card and an API-change heuristic. |
| `analyze.py` | Areas, edges, cycles, the Shared to feature list, Host composition, change coupling, the type-level cut planner, the recompile model and the SVG figures. |
| `recheck.py` | The re-check against a later develop commit and the AGT-4750 test split plan, from git objects and the committed data without a build: drift per area, Shared rows, planned actions, named paths, the AGT-4750 test projects and their recompile column. It recounts the measured commit first and stops unless every file matches `../data/map/files.csv`. |

## Definitions

- **Area**: `backend/Features/<Area>`, `backend/Shared` or `backend/Host`.
- **Reference**: a name in hand-written code that binds to a type, method,
  property, field, event or constructor declared in another area. Inheritance,
  attributes, constructor parameters, generic arguments, `typeof`, `nameof`
  and extension-method calls count. Namespaces, `using` directives, comments,
  `var`, tuples, anonymous types, locals and parameters do not.
- **Edge weight**: distinct source files (as in the rough count), with
  references, distinct symbols and distinct top-level types alongside.
- **Planner**: per upward type reference in a target layout, a data type or
  static helper with an upward closure of at most 12 types and 1,500 lines
  moves down; otherwise a referencing type that nothing below needs moves up;
  otherwise the lower project gets an interface.
- **Recompile model**: per backend card of the window, the projects it
  touches plus every project that references a touched project whose
  declarations changed. Reference assemblies contain internal members because
  of `InternalsVisibleTo`, so a changed internal signature counts.

## Relation to tools/dependency-map

AGT-4750 added `tools/dependency-map` to develop at `afc2651a9a`, after this
measurement. It loads `agent-taskboard.sln` with MSBuildWorkspace to place the
files of `backend.Tests` in area test projects and can export area-to-area
counts (`--edges`). It records the types a file names (a member counts for its
containing type), splits Pipeline into its sub-folders, gives
`backend/Policies` and `backend/Properties` areas of their own, counts the
backend root files as Host and makes every other project an area; it records
no DI registrations or route wiring. Its edges therefore differ from
`../data/edges.csv`. The guard card of the Dossier ports the production
measurement of `Program.cs` into `tools/dependency-map` and points `run.sh` at
it, so that one Roslyn dependency tool remains.
