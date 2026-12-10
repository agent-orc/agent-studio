namespace AgentStudio.TaskServer.Contracts;

/// <summary>Compatibility between the original single-CLI lease and provider-aware runners.</summary>
public static class PersonaLeaseProtocol
{
    public const string RoutedExecutor = "executor:persona-routed";
    public const string LegacyProvider = "claude";

    public static bool Supports(string provider, bool providerAware)
        => provider == LegacyProvider || providerAware && provider == "codex";
}

public sealed record PersonaHistoryQuery(string? Figure = null, string? Source = null, DateTimeOffset? From = null,
    DateTimeOffset? To = null, string? Granularity = null);

public sealed record PersonaLeaseHistoryRequest(string RunnerId, string WorkspaceId, string Key,
    string ClaimToken, PersonaHistoryQuery Query);

public sealed record PersonaHistoryOperation(string Operation, PersonaHistoryQuery Query)
{
    public const string Id = "history.read";
    public const string RunnerPath = "/api/runner/personas/history";
}
