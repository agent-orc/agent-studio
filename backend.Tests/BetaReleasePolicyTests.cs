using AgentStudio.Deploy;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5572: when the version that is live in the Beta is ready for Master.</summary>
public sealed class BetaReleasePolicyTests
{
    private static readonly Release Live = new("rel-1", "demo", "2026.12.28.1", new string('a', 40), ["app@sha256:1"],
        "p", "v", ["DEMO-1"], new(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc), "stable");

    [Fact]
    public void A_healthy_integrated_version_with_only_green_full_checks_is_ready()
        => Assert.Empty(BetaReleasePolicy.Missing(State(), Reading()));

    [Theory]
    [InlineData("no version", "no-live-version")]
    [InlineData("unhealthy", "not-healthy")]
    [InlineData("quick", "quick-release")]
    [InlineData("not read", "evidence-not-read")]
    [InlineData("read for another version", "evidence-not-read")]
    [InlineData("other branch", "not-on-integration-branch")]
    [InlineData("branch unreadable", "integration-branch-unreadable")]
    [InlineData("red", "red-check")]
    [InlineData("unfinished", "unfinished-check")]
    [InlineData("unreadable", "unreadable-check")]
    [InlineData("no evidence", "no-green-check")]
    [InlineData("secrets", "missing-secrets")]
    [InlineData("refused", "deploy-refused")]
    public void Each_missing_condition_keeps_the_version_from_Master(string obstacle, string code)
    {
        FullCheckFact green = new("post-merge run", FullCheckStatus.Green);
        var (state, reading) = obstacle switch
        {
            "no version" => (State() with { Live = null }, Reading()),
            "unhealthy" => (State() with { Healthy = false }, Reading()),
            "quick" => (State() with { Live = Live with { Quick = new("DEMO-1", new string('b', 40), "rel-0", Live.CreatedAtUtc) } }, Reading()),
            "not read" => (State(), null),
            "read for another version" => (State(), Reading() with { ReleaseId = "rel-0" }),
            "other branch" => (State(), Reading() with { OnIntegrationBranch = false }),
            "branch unreadable" => (State(), Reading() with { OnIntegrationBranch = null }),
            "red" => (State(), Reading() with { Checks = [green, new("batch gate", FullCheckStatus.Red)] }),
            "unfinished" => (State(), Reading() with { Checks = [green, new("batch gate", FullCheckStatus.Unfinished)] }),
            "unreadable" => (State(), Reading() with { Checks = [green, new("batch gate", FullCheckStatus.Unreadable)] }),
            "no evidence" => (State(), Reading() with { Checks = [] }),
            "secrets" => (State(), Reading() with { MissingSecrets = ["mail"] }),
            _ => (State() with { Refusal = "A passed production backup step is required." }, (BetaReleaseReading?)Reading()),
        };

        var condition = Assert.Single(BetaReleasePolicy.Missing(state, reading));

        Assert.Equal(code, condition.Code);
        Assert.EndsWith(".", condition.Text);
    }

    [Theory]
    [InlineData("K2", "release-manager", true, null)]
    [InlineData("K2", "release-manager", false, "no grant")]
    [InlineData("K2", "owner", true, "The Owner")]
    [InlineData("K1", "release-manager", true, "Class K1")]
    [InlineData("K3", "release-manager", true, "Class K3 stays with the Owner")]
    public void The_release_manager_is_asked_only_for_K2_with_the_setting_and_the_grant(string deployClass, string releaseBy,
        bool granted, string? reason)
    {
        var note = BetaReleasePolicy.NotAsked(new(deployClass, false, "off", releaseBy), granted);
        if (reason is null) Assert.Null(note);
        else Assert.Contains(reason, note);
    }

    [Fact]
    public void Only_the_Owner_and_the_allowed_release_manager_give_the_class_approval()
    {
        var closed = new DeployClassDecision(DeployClassOutcome.RequestApproval);
        var open = closed with { ReleaseManagerApproves = true };
        DeployActor manager = new(BetaReleasePolicy.Actor, true, BetaReleasePolicy.ApprovalRole);

        Assert.True(closed.Admits(new("owner", true, "Owner")));
        Assert.False(closed.Admits(manager));
        Assert.True(open.Admits(manager));
        Assert.False(open.Admits(new("maintainer", true, "Maintainer")));
        Assert.False(open.Admits(manager with { IsApprover = false }));
    }

    private static BetaReleaseState State() => new(new("stage", "demo", "Beta", 0, EnvironmentKinds.Staging),
        new("production", "demo", "Master", 1, EnvironmentKinds.Production), Live, true, false, false, null, false,
        new("K2", false, "off", BetaReleaseModes.ReleaseManager));

    private static BetaReleaseReading Reading()
        => new(Live.Id, true, [new("post-merge run", FullCheckStatus.Green)], [], true);
}
