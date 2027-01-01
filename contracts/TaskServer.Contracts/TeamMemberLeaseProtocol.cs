namespace AgentStudio.TaskServer.Contracts;

/// <summary>Compatibility between the original single-CLI lease and provider-aware runners.</summary>
public static class TeamMemberLeaseProtocol
{
    public const string RoutedExecutor = "executor:persona-routed";
    public const string LegacyProvider = "claude";
    public const string CardPlanningExecutor = "executor:card-planning";
    public const int SessionMaxInputTokens = 24_000;
    public const int SessionMaxOutputTokens = 2_500;
    public const int CardPlanningMaxInputTokens = 48_000;
    public const int CardPlanningMaxOutputTokens = 8_000;
    // At most 12,000 UTF-16 units of skill text, separators and heading. The lease
    // estimator allows three UTF-8 bytes per unit, two bytes per token and 20% margin.
    public const int MaxSessionSkillInputTokens = 26_000;

    public static int EstimateInputTokens(string prompt)
    {
        var bytes = System.Text.Encoding.UTF8.GetByteCount(prompt);
        var estimate = Math.Max((bytes + 1) / 2, prompt.Count(c => !char.IsLetterOrDigit(c)));
        return estimate + Math.Max(256, estimate / 5);
    }

    public static bool Supports(string provider, bool providerAware)
        => provider == LegacyProvider || providerAware && provider == "codex";
}

/// <summary>
/// The answer to a refused completion. With <see cref="Retry"/> the run stays claimed and the runner may
/// correct the answer once; <see cref="Detail"/> names the wrong field and the expected type (AGT-5408).
/// </summary>
public sealed record TeamMemberLeaseRefusal(bool Accepted, string? Error, bool Retry = false, string? Detail = null);

public sealed record TeamMemberHistoryQuery(string? Figure = null, string? Source = null, DateTimeOffset? From = null,
    DateTimeOffset? To = null, string? Granularity = null);

public sealed record TeamMemberLeaseHistoryRequest(string RunnerId, string WorkspaceId, string Key,
    string ClaimToken, TeamMemberHistoryQuery Query);

public sealed record TeamMemberHistoryOperation(string Operation, TeamMemberHistoryQuery Query)
{
    public const string Id = "history.read";
    public const string RunnerPath = "/api/runner/team-members/history";
}

public sealed record TeamMemberToolUseQuery(string Kind, string? RunId = null, string? Fingerprint = null, string? FindingId = null);

public sealed record TeamMemberLeaseToolUseRequest(string RunnerId, string WorkspaceId, string Key,
    string ClaimToken, TeamMemberToolUseQuery Query);

public sealed record TeamMemberToolUseOperation(string Operation, TeamMemberToolUseQuery Query)
{
    public const string Id = "tool-use.read";
    public const string RunnerPath = "/api/runner/team-members/tool-use";
    public const int MaxReads = 2;
}
