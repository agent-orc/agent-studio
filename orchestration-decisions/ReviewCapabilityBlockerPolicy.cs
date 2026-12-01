using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

public static class ReviewCapabilityBlockerPolicy
{
    public const int DefaultMinutes = 30;

    public static IReadOnlyList<string> MissingFromEveryHost(IReadOnlyList<IReadOnlyList<string>> refusals)
        => refusals.Any(missing => missing.Count == 0) ? []
            : refusals.SelectMany(missing => missing).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    public static string Reason(IReadOnlyList<string> missing)
        => $"Every eligible review host lacks a required capability. Missing across the fleet: {string.Join(", ", missing)}.";

    public static ReviewCapabilityBlockerDto Describe(string attempt, string task, DateTime since, IReadOnlyList<string> missing)
        => new(attempt, task, since, missing, Reason(missing));

    public static ReviewPlanDto ApplyCurrentRoutes(ReviewPlanDto frozen, ReviewPlanDto current)
    {
        var routes = current.Commands.Where(command => ReviewCommandKinds.IsAgent(command.ExecutionKind))
            .ToLookup(command => command.StepId, StringComparer.OrdinalIgnoreCase);
        return frozen with
        {
            Commands = frozen.Commands.Select(command =>
                ReviewCommandKinds.IsAgent(command.ExecutionKind) && routes[command.StepId].FirstOrDefault() is { } route
                    ? command with
                    {
                        CliType = route.CliType,
                        FileName = route.FileName,
                        Model = route.Model,
                        ThinkingLevel = route.ThinkingLevel,
                        FindingVerifier = route.FindingVerifier ?? command.FindingVerifier,
                        ModelSelection = null,
                        LibraryStep = null,
                    }
                    : command).ToArray(),
        };
    }
}
