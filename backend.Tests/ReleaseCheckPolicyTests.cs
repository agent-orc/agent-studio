using AgentStudio.Deploy;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ReleaseCheckPolicyTests
{
    [Fact]
    public void DefaultsAndLowerLimits()
    {
        Assert.Equal(new LoadTestLimits(25, 50, 180), ReleaseCheckPolicy.Limits(new("run-v1.omgai.dev")));
        Assert.Equal(new LoadTestLimits(1, 2, 3), ReleaseCheckPolicy.Limits(new("run-v1.omgai.dev", 1, 2, 3)));
    }

    [Theory]
    [InlineData("run-v1.omgai.dev", true)]
    [InlineData("foreign.omgai.dev", false)]
    [InlineData("robert.omgai.dev", false)]
    [InlineData("run-v1.omgai.dev.evil.test", false)]
    [InlineData("run-v1.omgai.dev:443", false)]
    [InlineData("https://run-v1.omgai.dev", false)]
    public void OnlyExactPublishedHostnameIsAuthorized(string hostname, bool allowed)
    {
        var run = new Deployment("run", "release", "stage", DeploymentStates.Succeeded, null, null, null,
            [], "deploy", null, DateTime.UnixEpoch) { DeployedHostnames = ["run-v1.omgai.dev", "robert.omgai.dev"] };
        Assert.Equal(allowed, ReleaseCheckPolicy.OwnsHostname(run, hostname, "omgai.dev", "robert.omgai.dev"));
        Assert.False(ReleaseCheckPolicy.OwnsHostname(run with { DeployedHostnames = [] }, hostname, "omgai.dev", "robert.omgai.dev"));
    }

    [Theory]
    [InlineData(26, 50, 180)]
    [InlineData(25, 51, 180)]
    [InlineData(25, 50, 181)]
    [InlineData(0, 50, 180)]
    [InlineData(25, -1, 180)]
    [InlineData(25, 50, 0)]
    public void OutOfBoundsLimitsAreRefused(int users, int rate, int seconds)
        => Assert.Null(ReleaseCheckPolicy.Limits(new("run-v1.omgai.dev", users, rate, seconds)));

    [Theory]
    [InlineData(799.99, 0.0099, true)]
    [InlineData(800, 0, false)]
    [InlineData(10, 0.01, false)]
    public void LoadThresholdsAreStrict(double p95, double rate, bool passed)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        { p95Milliseconds = p95, errorRate = rate, requests = 50, droppedIterations = 0 });
        var evidence = ReleaseCheckPolicy.ParseLoad(json, new(25, 50, 180));
        Assert.Equal(passed, ReleaseCheckPolicy.Passed(evidence));
    }

    [Fact]
    public void BaselineReportCountsEachAlertBySeverityAndFailsOnHighOrProbeFailure()
    {
        var evidence = ReleaseCheckPolicy.ParseScan("""
            {"site":[{"@host":"run-v1.omgai.dev","alerts":[{"riskcode":"3","name":"High finding"},{"riskcode":"2","name":"Medium finding"},
            {"riskcode":"1","name":"Low finding"},{"riskcode":"0","name":"Info finding"}]}]}
            """, "run-v1.omgai.dev", new(true, true, true));
        Assert.Equal((1, 1, 1, 1), (evidence.High, evidence.Medium, evidence.Low, evidence.Informational));
        Assert.False(ReleaseCheckPolicy.Passed(evidence));
        var noHigh = evidence with { Findings = evidence.Findings.Skip(1).ToArray() };
        Assert.True(ReleaseCheckPolicy.Passed(noHigh));
        Assert.False(ReleaseCheckPolicy.Passed(noHigh with { SiblingProbe = new(true, false, true) }));
        Assert.False(ReleaseCheckPolicy.Passed(noHigh with { SiblingProbe = null }));
        Assert.Throws<System.Text.Json.JsonException>(() => ReleaseCheckPolicy.ParseScan(
            """{"site":[{"@host":"foreign.omgai.dev","alerts":[]}]}""", "run-v1.omgai.dev", new(true, true, true)));
    }
}
