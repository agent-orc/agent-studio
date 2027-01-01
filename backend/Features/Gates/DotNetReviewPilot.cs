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
        var budget = DotNetReviewBudget.Select(candidates);
        var omissions = new Dictionary<(string Project, string Class), string>();
        foreach (var project in candidates)
        {
            if (inputIssues.Count > 0) break;
            var selected = budget.Classes(project.TestProject).Order(StringComparer.Ordinal);
            foreach (var (command, classes) in PerCardVerifyPlanner.ReviewBatches(declared, built, project.TestProject, selected))
            {
                if (command is null || !GateFlakyRerunPolicy.IsTargetableDotNetTest(command.Command)
                    || ReviewBaseChecks.HasWholeProjectFilter(command.Command))
                {
                    foreach (var name in classes) omissions[(project.TestProject, name)] = "no bounded test invocation";
                }
                else
                    commands.Add(command with { TestScope = OptionalScope });
            }
        }

        var fixedPlan = ReviewBaseChecks.Apply(repositoryPath, declared, mandatory with { Commands = commands }, paths);
        var kept = fixedPlan.Commands.Where(command => command.TestScope != OptionalScope
            || !FilterOverflows(command)).ToArray();
        var matches = new List<Match>();
        foreach (var project in candidates)
        {
            var selected = budget.Classes(project.TestProject).ToHashSet(StringComparer.Ordinal);
            var planned = fixedPlan.Commands.Where(command => command.TestScope == OptionalScope
                && ReviewBaseChecks.TestProject(repositoryPath, command) == project.TestProject).ToArray();
            var terms = planned.Where(command => !FilterOverflows(command))
                .SelectMany(command => Terms(command)).ToHashSet(StringComparer.Ordinal);
            var overflow = planned.Where(FilterOverflows).SelectMany(command => Terms(command)).ToHashSet(StringComparer.Ordinal);
            foreach (var name in project.OptionalClassFiles.Keys.Order(StringComparer.Ordinal))
            {
                var selector = $"FullyQualifiedName~{name}";
                var omission = inputIssues.Count > 0 ? "incomplete selection inputs"
                    : !selected.Contains(name) ? "time budget: deferred to the post-merge routine suite"
                    : omissions.TryGetValue((project.TestProject, name), out var issue) ? issue
                    : terms.Contains(selector) ? null
                    : overflow.Contains(selector) ? "filter budget exceeded after fixed checks"
                    : "selector removed by fixed checks";
                matches.Add(new(project.TestProject, name, project.OptionalMatchedTokens[name],
                    project.OptionalClassFiles[name], omission));
            }
        }
        return (fixedPlan with { Commands = kept }, [.. matches]);
    }

    private static string[] Terms(VerifyCommand command)
        => ReviewBaseChecks.ExplicitFilter(command.Command)?.Split(['(', ')', '&', '|']) ?? [];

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
