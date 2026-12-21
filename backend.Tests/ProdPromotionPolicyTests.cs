using AgentStudio.Deploy;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ProdPromotionPolicyTests
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    internal static ProdPromotionRequest Candidate(DateTimeOffset now, string project = "alpha") =>
        new(project, new string('b', 40), "v1.2.3", new string('a', 40),
            new[] { "api", "web", "operations-server", "operations-agent", "runner" }
                .ToDictionary(key => key, _ => "sha256:" + new string('f', 64)),
            new string('c', 64), new string('d', 64), new string('e', 64),
            now.AddHours(-24), now, now.AddMinutes(30), true, true);

    [Fact]
    public void Fresh_exact_qualified_plan_passes_and_stale_or_incompatible_evidence_holds()
    {
        var request = Candidate(Now);
        Assert.Null(ProdPromotionPolicy.Refusal(request, Now));
        Assert.NotNull(ProdPromotionPolicy.Refusal(request, Now.AddMinutes(2)));
        Assert.NotNull(ProdPromotionPolicy.Refusal(request with { SoakStartedAt = Now.AddHours(-23) }, Now));
        Assert.NotNull(ProdPromotionPolicy.Refusal(request with { SchemaCompatible = false }, Now));
        request.Digests.Remove("runner");
        Assert.NotNull(ProdPromotionPolicy.Refusal(request, Now));
    }

    [Fact]
    public void Automatic_approval_starts_after_28_days_and_restarts_after_a_rollback()
    {
        var successful = Record("succeeded", Now.AddDays(-28));
        Assert.False(ProdPromotionPolicy.AutomaticAllowed([], Now));
        Assert.False(ProdPromotionPolicy.AutomaticAllowed([successful], Now.AddSeconds(-1)));
        Assert.True(ProdPromotionPolicy.AutomaticAllowed([successful], Now));
        var rollback = Record("rolled-back", Now.AddDays(-2));
        Assert.False(ProdPromotionPolicy.AutomaticAllowed([successful, rollback], Now));
        Assert.False(ProdPromotionPolicy.AutomaticAllowed([successful, rollback], Now.AddDays(30)));
        Assert.True(ProdPromotionPolicy.AutomaticAllowed([successful, rollback,
            Record("succeeded", Now.AddDays(-1))], Now.AddDays(28)));
        Assert.False(ProdPromotionPolicy.AutomaticAllowed([successful, Record(null, null)], Now));
    }

    internal static DeployRecord Record(string? outcome, DateTimeOffset? end) => new()
    {
        Id = "promotion-" + outcome, Outcome = outcome, StartedAtUtc = (end ?? Now).AddMinutes(-1),
        EndedAtUtc = end, ToCommit = new string('a', 40),
        Rollout = new("plan", "request", 60, "verified", "healthy", 30, null, null, null,
            null, null, null, null, null, null, null) { PromotionDecisionId = "DEC-AGT-1" },
    };
}
