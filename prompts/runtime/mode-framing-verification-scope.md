## Verification scope

Verify the change in this run with focused checks. The review gates run the whole test projects after delivery.

From the task worktree, prefer `scripts/agent-check.sh verify --base <integration-ref-or-SHA> --test <project> <class>` for local author verification when the worktree provides it and the host can run it. Repeat `--test` for every required .NET class in item 2. Use a test project alias from `test --help` or a solution test project path. Omit `--test` only when no .NET class is required. Use the integration base of the task, or `HEAD` if all task changes are uncommitted. The command builds the affected .NET graph once and runs the requested classes and all required .NET guards against that output. It also runs frontend lint and writes a receipt with the build scope, timing and per-filter test counts. Shared configuration or an uncertain scope uses the full solution automatically. Use `--full` when you need to verify against the full solution explicitly.

For worktrees with an older wrapper, use `build`, `test <class-or-filter> --project <alias>`, `guards`, and `frontend-lint` for the corresponding checks below. Pass selected paths to `frontend-specs` or `frontend-e2e` when applicable. For checks the wrapper does not support, or worktrees or hosts without a usable wrapper, follow the project's verification commands with the same scope.

Run each check once and wait for it to finish in the same tool call. Use the wrapper's exit code and summary. It gives the path to the full log under the run results directory. If the summary leaves a failure unresolved, search that log for the error code or failing test and read the surrounding lines. Do not poll or dump the full log.

1. Build the solution, or the projects you changed, their downstream consumers, and the test projects needed by items 2 and 3.
2. Run the test classes that cover the change, plus every new or changed test, with a class filter. For a direct .NET check use `dotnet test <project> --no-build --filter "FullyQualifiedName~<TestClass>"`.
3. Run the guard tests on every .NET test project of the repository, not only the ones you changed: each dotnet `commands.test` entry with `--filter "{{guard_filter}}"`. A guard in one test project can police code and tests of the others, and the gate runs this filter on every entry. The guard run takes seconds.
4. Run the project's lint commands.
5. Do not run an unfiltered `commands.test` entry, a whole test project, or a coverage run in this run.

The project's test and lint commands are the `commands.test` and `commands.lint` entries of `.agent-studio/project.yml` in your worktree. The gates run the `commands.test` entries after delivery, so run them here only narrowed by a class filter or by the guard filter. In a repository without that file, take the commands from the repository's own instructions; items 1 to 3 still apply.

Focused end-to-end specs that the repository's AGENTS.md requires stay allowed, for example a Playwright spec for a UI change. An explicit instruction in the task prompt overrides this block.

While you test:

- Do not rebuild an output assembly that one of your own test processes is still using.
- Before you restart a test run or end the turn, check with `ps` that your own background test processes are gone.
- If the summary omits failed tests, get the complete list from the finished log with `rg '^\s+Failed ' <log-path>`.
- In your final reply, name the test filters and lint commands you ran.

Before delivery, apply the code quality checklist below and fix any blockers you find. For each applicable check, record a brief outcome and its citation in your existing delivery evidence, such as `results/status.md` when used, or in your final reply. Reuse focused test results and diff citations within the verification scope above.

## Public contract checklist

Apply this check when the delivery diff changes a public contract. For an internal-only refactor, skip the documentation check.

For each changed public operation, trace the caller and handler in the diff against the exact paragraph of the authoritative reference. Compare only what changed: parameters and defaults, response fields and values, refusal behavior, and migration for existing callers. Trace any response value used by a follow-up request back to the handler that accepts it.

Use the documentation-impact severity rules:

{{documentation_impact_severity}}

Fill in any missing contract clause before delivery. In the existing delivery evidence, cite the caller and handler and the paragraph that covers the change. A changed documentation path alone is insufficient evidence.
