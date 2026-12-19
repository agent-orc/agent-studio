using System.Text.Json;
using AgentStudio.Deploy;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ReleaseCheckPolicyTests
{
    [Fact]
    public void Defaults_and_lower_limits_are_used()
    {
        Assert.Equal(new LoadTestLimits(25, 50, 180), ReleaseCheckPolicy.Limits(new("stage.example.com")));
        Assert.Equal(new LoadTestLimits(4, 8, 15), ReleaseCheckPolicy.Limits(new("stage.example.com", 4, 8, 15)));
    }

    [Theory]
    [InlineData(26, 50, 180)]
    [InlineData(25, 51, 180)]
    [InlineData(25, 50, 181)]
    [InlineData(0, 50, 180)]
    [InlineData(25, -1, 180)]
    [InlineData(25, 50, 0)]
    public void Excessive_or_nonpositive_limits_are_refused(int users, int rate, int seconds)
        => Assert.Null(ReleaseCheckPolicy.Limits(new("stage.example.com", users, rate, seconds)));

    [Theory]
    [InlineData("https://stage.example.com")]
    [InlineData("stage.example.com:443")]
    [InlineData("stage.example.com/path")]
    [InlineData("stage.example.com@foreign.example.com")]
    [InlineData("127.0.0.1")]
    [InlineData("stage.example.com.")]
    public void Only_bare_dns_hostnames_are_admitted(string hostname)
        => Assert.False(ReleaseCheckPolicy.ValidHostname(hostname));

    [Theory]
    [InlineData(799.99, 0.0099, 0, true)]
    [InlineData(800, 0, 0, false)]
    [InlineData(801, 0, 0, false)]
    [InlineData(500, 0.01, 0, false)]
    [InlineData(500, 0.02, 0, false)]
    [InlineData(500, 0, 1, true)]
    public void Load_thresholds_are_strict(double p95, double error, int dropped, bool passed)
    {
        var json = JsonSerializer.Serialize(new { p95, errorRate = error, requests = 100, droppedIterations = dropped });
        var evidence = ReleaseCheckPolicy.ParseLoad(json, ReleaseCheckPolicy.Maximum);
        Assert.Equal(passed, ReleaseCheckPolicy.Passes(evidence));
    }

    [Fact]
    public void Scanner_findings_are_counted_by_severity_and_keep_evidence()
    {
        var scan = ReleaseCheckPolicy.ParseScan("""
            {"alerts":[{"risk":"High","name":"High alert"},{"risk":"Medium","name":"Medium alert"},
              {"risk":"Low","name":"Low alert"},{"risk":"Low","name":"Another low alert"},
              {"risk":"Informational","name":"Information"}]}
            """);
        Assert.Equal((1, 1, 2, 1), (scan.High, scan.Medium, scan.Low, scan.Informational));
        Assert.Contains(new SecurityFinding("high", "High alert"), scan.Findings);
        Assert.False(ReleaseCheckPolicy.Passes(scan));
        Assert.True(ReleaseCheckPolicy.Passes(ReleaseCheckPolicy.ParseScan("""{"alerts":[]}""")));
        Assert.True(ReleaseCheckPolicy.Passes(ReleaseCheckPolicy.ParseScan("""{"alerts":[{"risk":"Medium","name":"Medium alert"}]}""")));
        Assert.Throws<JsonException>(() => ReleaseCheckPolicy.ParseScan("""{"alerts":[{"risk":"Unknown","name":"Alert"}]}"""));
    }

    [Fact]
    public void Gate_command_uses_the_bounded_container_and_disables_redirects()
    {
        var command = ReleaseCheckGate.Command(ReleaseCheckPolicy.LoadTest, "stage.example.com", new(3, 5, 10), "test-id");
        Assert.Contains("-e VUS=3 -e RATE=5 -e DURATION=10", command);
        Assert.Contains("maxVUs: vus, gracefulStop: ", command);
        Assert.Contains("rps: rate, maxRedirects: 0", command);
        Assert.Contains("redirects: 0", command);
        Assert.Contains(ReleaseCheckGate.LoadImage, command);
        var scan = ReleaseCheckGate.Command(ReleaseCheckPolicy.SecurityScan, "stage.example.com", ReleaseCheckPolicy.Maximum, "test-id");
        Assert.Contains(ReleaseCheckGate.ScanImage, scan);
        Assert.Contains("""followRedirects='"'"'false'"'"'""", scan);
        Assert.Contains("pscan/view/recordsToScan", scan);
    }
}
