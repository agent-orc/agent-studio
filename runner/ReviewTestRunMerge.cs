using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Combines the focused <c>dotnet test</c> steps of one test project into one
/// run (AGT-4644: a median of 13 commands per review, many of them runs of the
/// same project with different filters, each paying test-host start-up).
/// <para>
/// Attribution stays per step. The combined run executes
/// <c>(filter A)|(filter B)</c> once with a VSTest report. A step takes that
/// result only when the run passed cleanly and the report holds a passed case
/// that can be shown to satisfy the step's full filter. Every unproven step
/// and every failure runs on its own through the ordinary path, where VSTest
/// reports the empty selection or failure the review judges.
/// </para>
/// </summary>
internal static partial class ReviewTestRunMerge
{
    /// <summary>Bounds one combined filter; more steps form another unit.</summary>
    public const int MaximumSteps = 8;

    /// <summary>
    /// The pending tool steps as scheduling units in plan order. Steps join
    /// the unit of an earlier step only when both are marked focused runs of
    /// the same test project with the same command apart from the filter, and
    /// both wait for exactly the same other steps and have provable filters.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<ReviewCommandDto>> Units(
        IReadOnlyList<ReviewCommandDto> pending,
        IReadOnlyDictionary<string, IReadOnlyList<string>> dependencies,
        Func<ReviewCommandDto, bool> reused)
    {
        var units = new List<List<ReviewCommandDto>>();
        foreach (var command in pending)
        {
            var project = Project(command, reused);
            var target = project is null ? null : units.FirstOrDefault(unit =>
                unit.Count < MaximumSteps
                && Project(unit[0], reused) == project
                && Combine([.. unit, command]) is not null
                && SameOtherDependencies(unit, command, dependencies));
            if (target is null) units.Add([command]);
            else target.Add(command);
        }
        return units;
    }

    /// <summary>
    /// The combined command for <paramref name="steps"/>, or null when they
    /// differ in anything but their <c>--filter "..."</c>, or a filter cannot
    /// be proven from the report.
    /// </summary>
    public static ReviewCommandDto? Combine(IReadOnlyList<ReviewCommandDto> steps)
    {
        if (steps.Count < 2) return null;
        string? template = null;
        var filters = new List<string>(steps.Count);
        foreach (var step in steps)
        {
            if (step.FileName != "sh" || step.Arguments is not ["-lc", var shell]
                || step.RequiredTests is not null || ReviewCommandKinds.IsAgent(step.ExecutionKind)
                || !string.Equals(step.WorkingSubdir, steps[0].WorkingSubdir, StringComparison.Ordinal))
                return null;
            var matches = ReviewRequiredTestPolicy.FilterMatches(shell);
            if (matches.Count != 1) return null;
            var filter = matches[0].Groups[1];
            if (ProvableFilter(step) is null) return null;
            var rest = shell[..filter.Index] + '\0' + shell[(filter.Index + filter.Length)..];
            if (template is null) template = rest;
            else if (!string.Equals(template, rest, StringComparison.Ordinal)) return null;
            filters.Add(filter.Value);
        }
        var combined = string.Join('|', filters.Select(filter => "(" + filter + ")"));
        return steps[0] with
        {
            StepId = string.Join('+', steps.Select(step => step.StepId)),
            Arguments = ["-lc", template!.Replace("\0", combined, StringComparison.Ordinal)],
            // The shortest budget: a combined run that needs longer ends, and
            // each step then runs on its own within its own budget.
            TimeoutSeconds = steps.Min(step => step.TimeoutSeconds),
            // Runs with a VSTest report, so each step's share can be checked.
            RequiredTests = new ReviewTestSelectionDto(combined, []),
            DependsOn = null,
            LibraryStep = null,
        };
    }

    /// <summary>A completed VSTest run with exit 0, no failed case and no stop signal.</summary>
    public static bool CleanPass(ProcessResult process, string? signal)
        => signal is null && process.ExitCode == 0
           && process.ReviewTestRun is { IncompleteReason: null } run
           && ReviewRequiredTestPolicy.Completed(run, 0, signal: null)
           && run.Cases.All(test => test.Outcome != "Failed");

    /// <summary>
    /// A passed result can prove a single fully qualified name predicate.
    /// Other filters run on their own because the report does not supply
    /// reliable values for every VSTest property or adapter.
    /// </summary>
    public static bool Evidenced(ReviewCommandDto step, ReviewTestRunEvidenceDto run)
    {
        if (ProvableFilter(step) is not { } match) return false;

        var value = match.Groups["value"].Value;
        var contains = match.Groups["operator"].Value == "~";
        return run.Cases.Any(test => test.Outcome == "Passed"
            && test.FilterFullyQualifiedName is { } name
            && (contains ? name.Contains(value, StringComparison.OrdinalIgnoreCase)
                : name.Equals(value, StringComparison.OrdinalIgnoreCase)));
    }

    private static Match? ProvableFilter(ReviewCommandDto step)
        => ReviewRequiredTestPolicy.Filter(step.Arguments) is { } filter
           && FullNameFilter().Match(filter) is { Success: true } match
            ? match
            : null;

    private static string? Project(ReviewCommandDto command, Func<ReviewCommandDto, bool> reused)
        => command.DependsOn is not null && command.RequiredTests is null && !reused(command)
           && ReviewToolStepDependencies.Classify(command) is { Area: ReviewToolStepDependencies.StepArea.DotNetTest } step
            ? step.TestProject
            : null;

    private static bool SameOtherDependencies(
        IReadOnlyList<ReviewCommandDto> unit,
        ReviewCommandDto command,
        IReadOnlyDictionary<string, IReadOnlyList<string>> dependencies)
    {
        var members = unit.Select(step => step.StepId).Append(command.StepId).ToHashSet(StringComparer.Ordinal);
        var expected = dependencies[unit[0].StepId].Where(id => !members.Contains(id)).ToHashSet(StringComparer.Ordinal);
        return unit.Append(command).All(step => dependencies[step.StepId]
            .Where(id => !members.Contains(id)).ToHashSet(StringComparer.Ordinal).SetEquals(expected));
    }

    [GeneratedRegex(@"\AFullyQualifiedName(?<operator>~|=)(?<value>[\w.]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex FullNameFilter();
}
