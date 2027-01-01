using AgentStudio.Operator;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: each pure policy call receives a fixed fixture instant.
public sealed class DeployPreflightPolicyTests
{
    [Fact]
    public void Pending_push_blocks_restart_until_it_clears()
    {
        var now = new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero);
        var pending = new DeployPreflightFacts(
            [new DeployPushFact("sample", "card-1", now.AddMinutes(-2))], [], []);
        var blocked = DeployPreflightPolicy.Check(pending, now);
        Assert.Contains(blocked, item => item.Code == "pending-push" && item.Project == "sample");
        Assert.Empty(DeployPreflightPolicy.Check(pending with { PendingPushes = [] }, now));
    }

    [Fact]
    public void Publishing_flight_and_mid_commit_are_named_blockers()
    {
        var facts = new DeployPreflightFacts([], [new DeployFlightFact("sample", "flight-1", "publishing")],
            [new DeployCommitFact("sample", "card-1", "post-merge-into-develop")]);
        var blockers = DeployPreflightPolicy.Check(facts,
            new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));
        Assert.Contains(blockers, item => item.Code == "flight-publishing");
        Assert.Contains(blockers, item => item.Code == "card-mid-commit");
    }

    [Fact]
    public void Active_integration_blocks_switch_until_both_runs_settle()
    {
        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var facts = new DeployPreflightFacts([], [], []) { IntegrationGateBusy = true };
        Assert.Equal("integration-gate-busy", Assert.Single(DeployPreflightPolicy.Check(facts, now)).Code);
        Assert.Empty(DeployPreflightPolicy.Check(facts with { IntegrationGateBusy = false }, now));
    }

    [Theory]
    [InlineData(null, true, DeploySwitchWindowAction.Open)]
    [InlineData(15, true, DeploySwitchWindowAction.Refuse)]
    [InlineData(null, false, DeploySwitchWindowAction.Refuse)]
    [InlineData(-1, false, DeploySwitchWindowAction.Refuse)]
    [InlineData(0, false, DeploySwitchWindowAction.Refuse)]
    [InlineData(1, false, DeploySwitchWindowAction.Hold)]
    [InlineData(120, false, DeploySwitchWindowAction.Hold)]
    [InlineData(121, false, DeploySwitchWindowAction.Refuse)]
    public void Switch_window_holds_for_two_hours_at_most_or_opens(int? minutes, bool open, DeploySwitchWindowAction expected)
    {
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        DateTimeOffset? until = minutes is { } offset ? now.AddMinutes(offset) : null;
        Assert.Equal(expected, DeploySwitchWindowPolicy.Decide(until, open, now));
    }

    [Fact]
    public void Plan_is_server_first_and_expires_at_the_window_end()
    {
        var now = new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero);
        var plan = DeployPlanPolicy.Create(now, TimeSpan.FromMinutes(30), "1.0.0", "1.1.0", 2,
            [new DeployHostVersion("host-1", "1.0.0")]);
        Assert.Equal(["drain", "task-server", "readiness", "engine", "hosts"],
            plan.Steps.Select(step => step.Kind));
        Assert.Equal("1.0.0", plan.CurrentVersion);
        Assert.Equal("1.1.0", plan.TargetVersion);
        Assert.False(DeployPlanPolicy.IsExpired(plan, now.AddMinutes(29)));
        Assert.True(DeployPlanPolicy.IsExpired(plan, now.AddMinutes(30)));
    }

    [Fact]
    public void Deploy_request_distinguishes_observed_canary_failure_from_missing_proof()
    {
        var now = new DateTimeOffset(2026, 11, 27, 8, 0, 0, TimeSpan.Zero);
        var target = new string('a', 40);
        var digest = new string('b', 64);
        var candidate = new DeployCandidate(target, $"repo/api@sha256:{digest}", $"repo/web@sha256:{digest}");
        var request = new DeployOperatorRequest("request-64", digest, "production", candidate,
            System.Text.Json.JsonSerializer.SerializeToElement(new { server = new { version = "previous" } }),
            new string('c', 40), 150, "auto",
            new(target, digest, digest, now, "observed", "passed"),
            new("production", "server", candidate, digest, now, "observed", "healthy", 30, 0));
        Assert.Empty(request.EvidenceGaps(target, now));
        Assert.Contains("startup-preflight-failed", (request with
        {
            Preflight = request.Preflight! with { Result = "unhealthy", Seconds = 150, ExitCode = 1 },
        }).EvidenceGaps(target, now));
        Assert.Contains("unverified-startup-preflight", (request with
        {
            Preflight = request.Preflight! with { Source = "fixture" },
        }).EvidenceGaps(target, now));
        Assert.Contains("unverified-clean-verification", (request with
        {
            Verification = request.Verification! with { CheckedAtUtc = now.AddHours(-3) },
        }).EvidenceGaps(target, now));
    }
}
