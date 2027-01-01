using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

public static partial class DeterministicTestScope
{
    internal const string PackageImpactSelector = "package-version-impact";

    private static StagedVerifyPlan PlanPackageChanges(string repository, VerifyPlan declared,
        IReadOnlyList<string> files, IReadOnlyDictionary<string, string>? statuses,
        TestExecutionPolicy? policy, string? lane, string level, GeneratedTestProjectMap? generatedMap,
        DotNetReferenceSelection? referenceSelection, PackageVersionChanges changes)
    {
        var reasons = changes.Reasons.ToList();
        var full = changes.Uncertain || level == TestExecutionLevels.Full;
        var tests = new List<VerifyCommand>();
        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var map = generatedMap;
        if (!changes.Uncertain)
        {
            map ??= GeneratedTestProjectMap.Generate(repository, declared);
            var built = DotNetBuiltProjects.Read(repository, declared);
            foreach (var path in changes.Paths)
            {
                var commands = WholePackageTests(repository, declared, map, built, path, projects).ToArray();
                if (commands.Length == 0 || commands.Any(command => command is null))
                {
                    full = true;
                    reasons.Add($"package consumers could not be determined for {path}; full suite required");
                }
                tests.AddRange(commands.OfType<VerifyCommand>());
            }
        }

        var remaining = new List<string>();
        if (!full)
        {
            foreach (var file in files)
            {
                var path = Normalize(file);
                if (changes.Paths.Contains(path, StringComparer.Ordinal)) continue;
                if (DocsOnlyDeliveryPolicy.IsDocsPath(path))
                    reasons.Add($"documentation path does not select tests: {path}");
                else
                    remaining.Add(file);
            }
        }
        var baseline = full
            ? PlanOrdinary(repository, declared, files, statuses, policy, lane, TestExecutionLevels.Full,
                map, referenceSelection, requiredLevel: TestExecutionLevels.Full)
            : remaining.Count > 0
                ? PlanOrdinary(repository, declared, remaining, statuses, policy, lane,
                    TestExecutionLevels.WorkPackage,
                    policy?.FolderToTestProjects is { Count: > 0 } ? generatedMap : map, referenceSelection, projects)
                : new StagedVerifyPlan([], new TestSelectionAudit { Level = TestExecutionLevels.WorkPackage, Lane = lane ?? "" });

        full |= baseline.Audit.FullSuiteRequired;
        var packageTests = tests.Select(command => command with
        {
            TestScope = TestExecutionLevels.WorkPackage,
            BlocksWorkPackage = true,
            SelectionReason = "whole test project for a package version change",
        });
        var combined = baseline.Commands.Where(command => command.Kind == VerifyCommandKind.Test)
            .Concat(packageTests).DistinctBy(command => (command.WorkingSubdir, command.Command, command.Shell)).ToArray();
        var selected = combined.Select(TestSelectionPlanner.Describe).ToArray();
        var suites = baseline.Audit.SuiteCommands.Count > 0
            ? baseline.Audit.SuiteCommands
            : (ProjectDefinitionReader.ReadWorkspace(repository).Definition?.TestSuites ?? [])
                .Where(suite => suite.Category == ProjectTestSuiteCategories.Routine)
                .ToDictionary(suite => suite.Id, suite => suite.Command, StringComparer.Ordinal);
        bool RunsSuite(KeyValuePair<string, string> suite) => combined.Any(test => test.Command == suite.Value);
        return WithDigest(new(declared.Commands.Where(command => command.Kind != VerifyCommandKind.Test)
            .Concat(combined).ToArray(), baseline.Audit with
        {
            DiffInput = files,
            Level = full ? TestExecutionLevels.Full : TestExecutionLevels.WorkPackage,
            FullSuiteRequired = full,
            Selector = PackageImpactSelector,
            ProjectMapDigest = string.IsNullOrEmpty(map?.Digest) ? null : map.Digest,
            Reasons = [.. reasons, .. baseline.Audit.Reasons],
            SelectedCommands = selected,
            OmittedTestCommands = declared.Commands.Where(command => command.Kind == VerifyCommandKind.Test)
                .Select(TestSelectionPlanner.Describe).Except(selected, StringComparer.Ordinal).ToArray(),
            SuiteCommands = suites,
            SelectedSuites = suites.Where(RunsSuite).Select(suite => suite.Key).ToArray(),
            OmittedSuites = suites.Where(suite => !RunsSuite(suite)).Select(suite => suite.Key).ToArray(),
        }), statuses);
    }

    private static IEnumerable<VerifyCommand?> WholePackageTests(string repository, VerifyPlan declared,
        GeneratedTestProjectMap map, DotNetBuiltProjects built, string path, HashSet<string> projects)
    {
        if (map.Failure is not null) yield break;
        var directory = Normalize(Path.GetDirectoryName(path) ?? "");
        if (Path.GetFileName(path) is "package.json" or "package-lock.json")
        {
            var row = map.Rows.FirstOrDefault(row => string.Equals(row.Folder, directory, StringComparison.OrdinalIgnoreCase));
            var suites = (row?.TestProjects ?? []).Where(map.SuiteCommands.ContainsKey).ToArray();
            if (suites.Length > 0)
            {
                foreach (var suite in suites)
                    yield return ResolveProject(repository, declared, built, suite, map, classes: null);
            }
            else
            {
                foreach (var command in declared.Commands.Where(command => command.Kind == VerifyCommandKind.Test
                             && command.Ecosystem == VerifyEcosystem.Node
                             && string.Equals(Normalize(command.WorkingSubdir), directory, StringComparison.OrdinalIgnoreCase)
                             && !command.Command.Contains("--include", StringComparison.Ordinal)))
                    yield return command;
            }
            yield break;
        }

        // An imported props file can reach multiple projects without a ProjectReference.
        if (path.EndsWith(".props", StringComparison.OrdinalIgnoreCase)) yield break;
        var owners = map.ProjectFiles.Where(project => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            ? string.Equals(project, path, StringComparison.OrdinalIgnoreCase)
            : string.Equals(Normalize(Path.GetDirectoryName(project) ?? ""), directory, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (owners.Length != 1) yield break;
        foreach (var project in map.ReferencingTestProjects(owners[0]))
        {
            var command = SafeRelative(project) ? DotNetProjectCommand(declared, built, project, null, wholeProject: true) : null;
            if (command is not null) projects.Add(project);
            yield return command;
        }
    }
}
