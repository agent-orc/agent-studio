using AgentStudio.DecisionRecords;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the policies receive every time as an argument.

/// <summary>AGT-5471: which runs without a verdict count as attempts, and what the member's entry keeps.</summary>
public sealed class MissingVerdictPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 27, 9, 0, 0, DateTimeKind.Utc);
    private static readonly QuotaSnapshot Reading = new() { CliType = "claude" };

    [Theory]
    [InlineData(QuotaRoutingEvidenceKind.Missing, false, "no Claude account with a current usage reading")]
    [InlineData(QuotaRoutingEvidenceKind.Unscoped, false, "no Claude account with a current usage reading")]
    [InlineData(QuotaRoutingEvidenceKind.Unscoped, true, "no model capacity: the weekly window is used up")]
    [InlineData(QuotaRoutingEvidenceKind.CurrentAccount, true, "no model capacity: the weekly window is used up")]
    [InlineData(QuotaRoutingEvidenceKind.MultipleAccounts, false, "no model capacity: the weekly window is used up")]
    public void An_admission_refusal_is_no_attempt_and_names_the_missing_reading_or_the_plan(
        QuotaRoutingEvidenceKind kind, bool hasReading, string reason)
    {
        var result = Failed("[quota-deferred]") with
        {
            QuotaDeferred = true,
            QuotaAdmission = new(QuotaAdmissionOutcome.Wait, "claude", null, null, false, "the weekly window is used up", null, null),
        };
        AssertMissing(reason, false, AcceptanceMissingVerdictPolicy.Classify(result, new(kind, hasReading ? Reading : null, []), Now));
    }

    [Theory]
    [InlineData("API Error: 429 rate limit exceeded", "the provider refused the call for quota or capacity", false)]
    [InlineData("Selected model is at capacity", "the provider refused the call for quota or capacity", false)]
    [InlineData("the connection was reset", "the model call failed: the connection was reset", true)]
    [InlineData(null, "the model call failed: exit code 1", true)]
    public void A_launched_call_counts_unless_the_provider_refused_it(string? error, string reason, bool counts) =>
        AssertMissing(reason, counts, AcceptanceMissingVerdictPolicy.Classify(Failed(error), Current, Now));

    [Theory]
    [InlineData("waiting for a host with claude", "waiting for a host with claude")]
    [InlineData(null, "no host is available for the model call")]
    public void Waiting_for_a_host_is_no_attempt(string? error, string reason) =>
        AssertMissing(reason, false, AcceptanceMissingVerdictPolicy.Classify(Failed(error) with { HostWaiting = true }, Current, Now));

    [Fact]
    public void The_same_reason_keeps_its_start_and_only_failures_use_up_attempts()
    {
        var refusal = new TeamVerdictMissingException("no quota.", countsAsAttempt: false);
        var first = TeamVerdictRetryPolicy.Next(null, refusal, Now);
        Assert.Equal(new("no quota", Now, 0), first);
        Assert.Equal(first, TeamVerdictRetryPolicy.Next(first, refusal, Now.AddHours(1)));

        var failed = TeamVerdictRetryPolicy.Next(first, new TimeoutException(), Now.AddHours(2));
        Assert.Equal(new("the model call timed out", Now.AddHours(2), 1), failed);
        var again = TeamVerdictRetryPolicy.Next(failed, new TaskCanceledException(), Now.AddHours(3));
        Assert.Equal(new("the model call timed out", Now.AddHours(2), 2), again);
        var refused = TeamVerdictRetryPolicy.Next(again, refusal, Now.AddHours(4));
        Assert.Equal(new("no quota", Now.AddHours(4), 2), refused);
        Assert.False(TeamVerdictRetryPolicy.Exhausted(refused));

        var last = TeamVerdictRetryPolicy.Next(refused, new InvalidOperationException("line one\nline two."), Now.AddHours(5));
        Assert.Equal(new StudioMissingVerdict("line one line two", Now.AddHours(5), 3), last);
        Assert.True(TeamVerdictRetryPolicy.Exhausted(last));
        Assert.Equal(300, TeamVerdictRetryPolicy.Next(null, new IOException(new string('x', 900)), Now).Reason.Length);
    }

    private static QuotaRoutingEvidence Current => new(QuotaRoutingEvidenceKind.CurrentAccount, Reading, []);

    private static CliOneShotResult Failed(string? error) =>
        new(false, 1, "", "", TimeSpan.Zero, "", null, null, new(null, null), error);

    private static void AssertMissing(string reason, bool counts, TeamVerdictMissingException missing) =>
        Assert.Equal((reason, counts), (missing.Message, missing.CountsAsAttempt));
}
