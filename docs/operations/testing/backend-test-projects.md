# Backend test projects

The backend tests in `backend.Tests/` compile into one assembly,
`OrchestratorApi.Tests`, until the split of AGT-4750 runs. After the split
they are about ten small projects, so a change to one area recompiles one
test project instead of all 450,000 test lines. This page describes the
tooling that plans and applies the split, the layout it produces, and how to
add and run tests in that layout.

## Tooling

| Part | Path | What it does |
| --- | --- | --- |
| Mapping tool | `tools/dependency-map/src` | Loads `agent-taskboard.sln` with Roslyn (MSBuildWorkspace), records for every test file the production areas and other test files it names, and plans a target project per file. |
| The cut | `tools/dependency-map/backend-tests-split.json` | Areas per target project, the main-area threshold, shared sources and pins. Every area under `backend/Features` and every referenced project needs a project here, so a new area fails the plan instead of landing anywhere. |
| Reviewed plan | `tools/dependency-map/backend-tests.plan.json` | The placements a re-run keeps (`--previous-plan`); new files are planned fresh. |
| Templates | `tools/dependency-map/templates/` | The shared `Directory.Build.props` and run settings the move installs. They are inert until then. |
| Move script | `scripts/split-backend-tests.py` | Plans with the tool, creates the projects, moves every file with `git mv`, and updates the solution and every consumer that names the old project. It stages its changes and never commits. |
| Layout guard | `TestProjectLayoutGuardTests` | Fails when a backend test source compiles in no project or in two, and, once split, when a guard test sits outside the Guards project. |

Run the tool with `dotnet run --project tools/dependency-map/src -- --config
tools/dependency-map/backend-tests-split.json --plan <file> --summary <file>`.
`--edges <file> --edges-scope production|tests|all` writes area-to-area
reference counts as CSV, for example as input to a core concept of the
backend. The tool is not part of the solution; its tests run with
`dotnet test tools/dependency-map/tests`. The script's tests run with
`python3 -B scripts/split-backend-tests.test.py`.

## How the plan places a file

1. A pin in the cut wins. Architecture tests and files with a
   `Category=Guard` test go to `Guards`.
2. Otherwise the main area decides. A test class named after a production
   type (`FooTests` tests `Foo`) takes that type's area. Else the file goes to
   the project that holds at least 40 % of its references into feature areas;
   shared kernel areas (`Shared`, `Host`, contracts, `testsupport`) do not
   count. Files below the threshold go to `Cross`.
3. Parts of one partial type and the definition and members of one xUnit
   collection stay together, in the project that holds most of their lines.
4. Project references are fixed: every project references `Support`, `Guards`
   references every project, area projects do not reference each other. A
   helper without tests that another project uses moves to its only user
   project or to `Support`. A file that uses a test class of another project
   joins that project, or `Guards` when it uses tests of several projects.
5. Sources that apply to a whole assembly stay in `backend.Tests/Module/`
   and every project compiles them: the module initializer that redirects the
   temp root (`BackendTestModule`) and files with `global using` directives.
   A new file with a `global using` fails the plan until it is listed there.

## Layout after the split

- One folder per project: `backend.Tests/<Name>/OrchestratorApi.<Name>.Tests.csproj`.
  No project sits in the `backend.Tests` root, so a `.cs` file left there
  compiles nowhere; the layout guard catches it.
- `backend.Tests/Directory.Build.props` holds everything the projects share:
  target framework, packages, production references and their aliases,
  global usings, fixture copy items, the test case orderer attribute and
  `RunSettingsFilePath`. A project file only adds references between test
  projects. The shared run settings (`backend.Tests/backend.runsettings`)
  bound one project's test session to an hour; `dotnet test` reads them
  through `RunSettingsFilePath`, and a command with its own `--settings`
  (a gate shard) replaces them.
- Namespaces stay as they were. Fixture data stays in `backend.Tests/Fixtures`,
  `backend.Tests/Golden` and the `Fixtures` folders of the old sub-folders;
  every project copies the shared fixtures to its output.
- `backend.Tests/OrchestratorApi.Tests.slnf` lists every backend test project.
- Going back to a commit before the split in a checkout that has built the
  area projects works because the former project ignores the `bin/` and
  `obj/` folders of its sub-folders (`DefaultItemExcludes`). Commits older
  than that line compile the area projects' generated sources and fail; run
  `git clean -fdX backend.Tests` before building one of them.

## Adding and running tests

- Put a new test file in the project of the area it tests; a helper that
  several projects use goes to `Support`, a guard test to `Guards`.
- `scripts/agent-check.sh test <Class> --project backend` runs every backend
  test project (in parallel through the solution filter once it exists);
  `--project backend-<name>` runs one area project.
  `scripts/agent-check.sh verify --test backend <Class>` finds the project
  that declares the class.
- `scripts/agent-check.sh guards` runs the guards of the `Guards` project and
  of the other test projects.
- A test that forces a garbage collection (`GC.Collect`,
  `GC.WaitForPendingFinalizers`) goes to `backend.Isolated.Tests`.
  `ForcedCollectionGuardTests` rejects it elsewhere. The collection stops every
  thread of its process, and on the heap of a full run it lasts longer than the
  30 second waits of the tests beside it, while their child processes keep
  running (AGT-5706).
- Directly: `dotnet test backend.Tests/OrchestratorApi.Tests.slnf --no-build
  --filter <filter>` for all backend tests, or one project file.

## Running the projects in parallel

`dotnet test` on the solution filter runs every backend test assembly in its
own process at the same time. What keeps them apart:

- Each assembly redirects its temp root through `BackendTestModule`
  (`TestTempRoot`), so every process gets its own suite root.
- Tests bind port 0 or the in-memory test server; none binds a fixed port.
- `DisableParallelization` collections only serialize within one assembly.
  The plan keeps each collection with its members; timing-sensitive classes
  get less quiet time when all projects run at once.
- MachineBound tests stay excluded from routine runs; some of them change the
  checkout and must not run next to each other.

## When MachineBound tests run

| Tests | Filter | When |
| --- | --- | --- |
| MachineBound tests that do not measure durations | `Category=MachineBound&Measurement!=true` | Every night, in the nightly run |
| MachineBound tests that compare a measured duration; they also carry `Measurement=true` | `Category=MachineBound&Measurement=true` | Only by hand, on a quiet host, because the result depends on the load |

Card checks and merge windows run neither group. The nightly run executes the
suites with the category `nightly` in `.agent-studio/project.yml` one after
the other, after the routine suites (see
[which test suites run when](../gates/batch-gate.md#which-test-suites-run-when-agt-5506)):
`backend-nightly`, `runner-nightly`, `task-server-nightly` and
`operations-server-nightly`.

- To repeat a suite by hand, build the solution and run its `command` from
  `.agent-studio/project.yml` in the repository root.
- Each command ends with `-- RunConfiguration.TestSessionTimeout=2400000`. The
  test host stops after these 40 minutes, the command fails, and the output
  says `Test Run Aborted`.
- The nightly run gives a nightly suite the same memory reservation as a
  routine suite. An entry in `stages` is not possible, because it would have
  to name a command that also runs by day.
- Every .NET test project with MachineBound tests that do not measure
  durations needs a nightly suite with exactly the filter above.
  `NightlySuiteGuardTests` fails when it is missing, also for a new project.
