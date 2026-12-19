namespace AgentStudio.Gates;

/// <summary>Measures a bounded alternative using the same fast review candidates and fixed checks.</summary>
internal static class DotNetReviewPilot
{
    private const string OptionalScope = "review-dotnet-pilot-optional";

    internal static (StagedVerifyPlan Plan, Match[] Matches) Plan(string repositoryPath, VerifyPlan declared,
        StagedVerifyPlan affected, IReadOnlyList<string>? paths, IReadOnlyList<DotNetFastReviewCandidates> candidates,
        List<string> inputIssues)
    {
        var built = DotNetBuiltProjects.Read(repositoryPath, declared);
        var mandatory = PerCardVerifyPlanner.WithDotNetReviewCandidates(declared, built, affected, paths, candidates,
            [.. inputIssues], useBudgetedScope: true, measurement: true);
        var commands = mandatory.Commands.ToList();
        var optionalFileCount = candidates.SelectMany(project => project.OptionalClassFiles.Values)
            .SelectMany(files => files).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var pending = new List<(DotNetFastReviewCandidates Project, string? Omission)>();
        foreach (var project in candidates)
        {
            if (project.OptionalClassFiles.Count == 0) continue;
            var omission = inputIssues.Count > 0 ? "incomplete selection inputs"
                : optionalFileCount > PerCardVerifyPlanner.OptionalDotNetFileBudget
                    ? $"file budget: {optionalFileCount} sources exceed {PerCardVerifyPlanner.OptionalDotNetFileBudget}" : null;
            if (omission is null)
            {
                var classes = project.OptionalClassFiles.Keys.Order(StringComparer.Ordinal).ToArray();
                var command = DeterministicTestScope.DotNetProjectCommand(declared, built, project.TestProject, classes,
                    excludeMachineBound: true);
                if (command is null || !GateFlakyRerunPolicy.IsTargetableDotNetTest(command.Command)
                    || ReviewBaseChecks.HasWholeProjectFilter(command.Command))
                    omission = "no bounded test invocation";
                else
                    commands.Add(command with { TestScope = OptionalScope });
            }
            pending.Add((project, omission));
        }

        var fixedPlan = ReviewBaseChecks.Apply(repositoryPath, declared, mandatory with { Commands = commands }, paths);
        var kept = fixedPlan.Commands.Where(command => command.TestScope != OptionalScope
            || !FilterOverflows(command)).ToArray();
        var matches = pending.SelectMany(entry =>
        {
            var planned = fixedPlan.Commands.FirstOrDefault(command => command.TestScope == OptionalScope
                && ReviewBaseChecks.TestProject(repositoryPath, command) == entry.Project.TestProject);
            var filter = planned is null ? null : ReviewBaseChecks.ExplicitFilter(planned.Command);
            var omission = entry.Omission ?? (filter?.Length > DotNetReferenceSelectionPlanner.MaxFilterCharacters
                ? $"filter budget: {filter.Length} characters exceed {DotNetReferenceSelectionPlanner.MaxFilterCharacters}" : null);
            var terms = filter?.Split(['(', ')', '&', '|']).ToHashSet(StringComparer.Ordinal);
            return entry.Project.OptionalClassFiles.Keys.Order(StringComparer.Ordinal).Select(name =>
                new Match(entry.Project.TestProject, name, entry.Project.OptionalMatchedTokens![name],
                    entry.Project.OptionalClassFiles[name], omission ?? (terms?.Contains($"FullyQualifiedName~{name}") == true
                        ? null : "selector removed by fixed checks")));
        }).ToArray();
        return (fixedPlan with { Commands = kept }, matches);
    }

    private static bool FilterOverflows(VerifyCommand command)
        => ReviewBaseChecks.ExplicitFilter(command.Command)?.Length > DotNetReferenceSelectionPlanner.MaxFilterCharacters;

    internal static Estimate Count(string repositoryPath, IReadOnlyList<VerifyCommand> commands,
        Func<string, DotNetTestIndex?> inventory)
    {
        var problems = new List<string>();
        var projects = new List<ProjectEstimate>();
        var slices = commands.Where(command => command.Kind == VerifyCommandKind.Test
                && GateFlakyRerunPolicy.IsTargetableDotNetTest(command.Command))
            .Select(command => (Project: ReviewBaseChecks.TestProject(repositoryPath, command), Command: command))
            .GroupBy(slice => slice.Project, StringComparer.OrdinalIgnoreCase);
        foreach (var project in slices)
        {
            if (project.Key is null || inventory(project.Key) is not { } index)
            {
                problems.Add($"test sources unavailable for {project.Key ?? "a command without one project"}");
                continue;
            }
            if (!index.HasCompleteReviewSources)
                problems.Add($"source inventory may be incomplete for {project.Key}");

            var filters = project.Select(slice => (Match: DotNetReviewCaseFilter.Parse(
                ReviewBaseChecks.ExplicitFilter(slice.Command.Command)), slice.Command)).ToArray();
            if (filters.Any(filter => filter.Match is null))
                problems.Add($"unsupported filter in {project.Key}");
            var classes = new Dictionary<string, int>(StringComparer.Ordinal);
            var methods = new Dictionary<string, int>(StringComparer.Ordinal);
            var dynamicSources = 0;
            var optionalRows = 0;
            var unknownCategory = false;
            foreach (var test in index.ReviewCases)
            {
                var included = false;
                var required = false;
                var onlyOptional = true;
                foreach (var filter in filters)
                {
                    if (filter.Match is null) continue;
                    var matches = filter.Match(test);
                    unknownCategory |= matches is null;
                    if (matches != true) continue;
                    included = true;
                    required = required || filter.Command.RequiredTests?.Classes.Contains(test.Class, StringComparer.Ordinal) == true;
                    onlyOptional &= filter.Command.TestScope == OptionalScope;
                }
                if (!included) continue;
                classes[test.Class] = classes.GetValueOrDefault(test.Class) + test.Rows;
                if (required)
                    methods[test.Name] = methods.GetValueOrDefault(test.Name) + test.Rows;
                if (onlyOptional) optionalRows += test.Rows;
                dynamicSources += test.DynamicSources;
            }
            if (unknownCategory)
                problems.Add($"category membership could not be determined for some cases in {project.Key}");
            projects.Add(new(project.Key, classes.Values.Sum(), optionalRows, dynamicSources, classes, methods));
        }
        return new(projects.Sum(project => project.Cases), projects.Sum(project => project.OptionalCases), projects, problems);
    }

    internal sealed record Match(string Project, string Class, string[] Tokens, string[] Sources, string? Omission);
    internal sealed record ProjectEstimate(string Project, int Cases, int OptionalCases, int DynamicSources,
        Dictionary<string, int> Classes, Dictionary<string, int> RequiredMethods);
    internal sealed record Estimate(int Cases, int OptionalCases, List<ProjectEstimate> Projects, List<string> Limitations);
}
