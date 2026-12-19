using AgentStudio.TeamMembers;

namespace AgentStudio.Bench;

public sealed record BenchKit(string Repository, string Ref, string Version, string Checksum);

public sealed record BenchMember(string Cli, string Model, string Level, IReadOnlyList<RoleSkillDeclaration> Skills)
{
    internal TeamMemberDescriptorV1 Apply(TeamMemberDescriptorV1 descriptor) =>
        descriptor with { Skills = Skills, Model = descriptor.Model with { Thinking = Level } };
}

public sealed record BenchVariant(string Id, string TeamTemplateId,
    IReadOnlyDictionary<string, BenchMember> Members, int TeamTemplateVersion = 1);

public sealed record CreateBenchRunRequest(BenchKit Kit, string TemplateRepository, BenchVariant Variant,
    long BudgetTokens, double TimeLimitHours);

public sealed record BenchRun(Guid Id, BenchKit Kit, string TemplateRepository, BenchVariant Variant,
    long BudgetTokens, double TimeLimitHours, string ProjectName, string State,
    DateTimeOffset CreatedAt, DateTimeOffset? StartedAt = null, DateTimeOffset? EndedAt = null,
    string? ProjectId = null, string? Failure = null);

internal static class BenchRunStates
{
    internal const string Created = "created";
    internal const string Running = "running";
    internal const string BudgetReached = "budget-reached";
    internal const string TimeReached = "time-reached";
    internal const string Finished = "finished";
    internal const string Failed = "failed";

    internal static string? Limit(BenchRun run, long tokens, DateTimeOffset now)
    {
        if (run.State != Running) return null;
        if (run.StartedAt is { } start && (now - start).TotalHours >= run.TimeLimitHours)
            return TimeReached;
        return tokens >= run.BudgetTokens ? BudgetReached : null;
    }

    internal static string? HoldReason(string state) => state switch
    {
        BudgetReached => "bench-budget-reached",
        TimeReached => "bench-time-reached",
        _ => null,
    };
}
