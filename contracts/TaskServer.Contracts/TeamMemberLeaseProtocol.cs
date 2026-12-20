namespace AgentStudio.TaskServer.Contracts;

/// <summary>Compatibility between the original single-CLI lease and provider-aware runners.</summary>
public static class TeamMemberLeaseProtocol
{
    public const string RoutedExecutor = "executor:persona-routed";
    public const string LegacyProvider = "claude";
    public const string CardPlanningExecutor = "executor:card-planning";
    public const int CardPlanningMaxInputTokens = 48_000;
    public const int CardPlanningMaxOutputTokens = 8_000;

    public static bool Supports(string provider, bool providerAware)
        => provider == LegacyProvider || providerAware && provider == "codex";
}

public sealed record TeamMemberHistoryQuery(string? Figure = null, string? Source = null, DateTimeOffset? From = null,
    DateTimeOffset? To = null, string? Granularity = null);

public sealed record TeamMemberLeaseHistoryRequest(string RunnerId, string WorkspaceId, string Key,
    string ClaimToken, TeamMemberHistoryQuery Query);

public sealed record TeamMemberHistoryOperation(string Operation, TeamMemberHistoryQuery Query)
{
    public const string Id = "history.read";
    public const string RunnerPath = "/api/runner/team-members/history";
}
