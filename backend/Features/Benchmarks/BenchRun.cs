using AgentStudio.TeamMembers;

namespace AgentStudio.Benchmarks;

public sealed record BenchKit(string Repository, string Ref, string Version, string Checksum);
public sealed record BenchMemberSettings(string Cli, string Model, string Level, IReadOnlyList<RoleSkillDeclaration> Skills, string? Role = null, string? InstanceId = null);
public sealed record BenchVariant(string Id, string TeamTemplateId, IReadOnlyDictionary<string, BenchMemberSettings> Members,
    int TeamTemplateVersion = 1);
public sealed record CreateBenchRunRequest(BenchKit Kit, string TemplateRepository, BenchVariant Variant,
    long BudgetTokens, double TimeLimitHours);

public sealed record BenchRun(Guid Id, BenchKit Kit, string KitCommit, string TemplateRepository, BenchVariant Variant,
    long BudgetTokens, double TimeLimitHours, string ProjectName, string State, DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt = null, DateTimeOffset? EndedAt = null, string? ProjectId = null, string? Failure = null,
    string? RequestedBy = null, string? PendingLimit = null, DateTimeOffset? LimitReachedAt = null,
    IReadOnlyList<BenchPhase>? Phases = null, IReadOnlyList<BenchIntervention>? Interventions = null,
    string? BaseDomain = null, long PhaseRevision = 0)
{
    public Guid RunId => Id;
    public BenchBudget Budget => new(BudgetTokens, TimeLimitHours);
    public DateTimeOffset? FinishedAt => EndedAt;
    public string? Brief { get; init; }
    public string? InitialPlanner { get; init; }
    public string? UsageReaderSponsorId { get; init; }
    public string? StudioHostname { get; init; }
}

internal static class BenchRunStates
{
    internal const string Created = "created";
    internal const string Running = "running";
    internal const string BudgetReached = "budget-reached";
    internal const string TimeReached = "time-reached";
    internal const string Finished = "finished";
    internal const string Failed = "failed";
}

internal static class BenchLimitPolicy
{
    internal static string? Reached(BenchRun run, DateTimeOffset now, long tokens)
    {
        if (run.State != BenchRunStates.Running || run.StartedAt is not { } started) return null;
        if (now - started >= TimeSpan.FromHours(run.TimeLimitHours)) return BenchRunStates.TimeReached;
        return tokens >= run.BudgetTokens ? BenchRunStates.BudgetReached : null;
    }

    internal static string? HoldReason(string state) => state switch
    {
        BenchRunStates.BudgetReached => "bench-budget-reached",
        BenchRunStates.TimeReached => "bench-time-reached",
        _ => null,
    };
}
