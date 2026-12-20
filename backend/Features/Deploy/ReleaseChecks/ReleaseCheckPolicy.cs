using System.Text.Json;
using AgentStudio.Projects;

namespace AgentStudio.Deploy;

public sealed record ReleaseCheckRequest(string Hostname, int? VirtualUsers = null,
    int? RequestsPerSecond = null, int? DurationSeconds = null);

public sealed record LoadTestLimits(int VirtualUsers, int RequestsPerSecond, int DurationSeconds);
public sealed record LoadTestEvidence(LoadTestLimits Limits, double P95Milliseconds, double ErrorRate,
    long Requests, long DroppedIterations);
public sealed record SecurityFinding(string Severity, string Name);
public sealed record SiblingProbeEvidence(bool CookiesRejected, bool MutationRejected, bool SessionPreserved);
public sealed record SecurityScanEvidence(IReadOnlyList<SecurityFinding> Findings, SiblingProbeEvidence? SiblingProbe)
{
    public int High => Findings.Count(item => item.Severity == "high");
    public int Medium => Findings.Count(item => item.Severity == "medium");
    public int Low => Findings.Count(item => item.Severity == "low");
    public int Informational => Findings.Count(item => item.Severity == "informational");
}

public sealed record ReleaseCheckResult(string Kind, string Hostname, string Outcome, DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc, string Image, LoadTestEvidence? Load = null,
    SecurityScanEvidence? Security = null, string? Error = null, string? ProbeImage = null);

internal static class ReleaseCheckPolicy
{
    internal const string LoadTest = "load-test";
    internal const string SecurityScan = "security-scan";

    internal static LoadTestLimits? Limits(ReleaseCheckRequest request)
    {
        var limits = new LoadTestLimits(request.VirtualUsers ?? 25, request.RequestsPerSecond ?? 50,
            request.DurationSeconds ?? 180);
        return limits.VirtualUsers is >= 1 and <= 25 && limits.RequestsPerSecond is >= 1 and <= 50
            && limits.DurationSeconds is >= 1 and <= 180 ? limits : null;
    }

    internal static bool OwnsHostname(Deployment run, string? hostname, string baseDomain, string studioHost)
        => run.State == DeploymentStates.Succeeded && hostname is not null
            && RunTargetHostingDeclaration.Domain().IsMatch(hostname)
            && hostname.EndsWith('.' + baseDomain, StringComparison.Ordinal)
            && hostname != studioHost && run.DeployedHostnames.Contains(hostname, StringComparer.Ordinal);

    internal static LoadTestEvidence ParseLoad(string json, LoadTestLimits limits)
    {
        using var report = JsonDocument.Parse(json);
        var root = report.RootElement;
        var p95 = root.GetProperty("p95Milliseconds").GetDouble();
        var errors = root.GetProperty("errorRate").GetDouble();
        var requests = root.GetProperty("requests").GetInt64();
        var dropped = root.GetProperty("droppedIterations").GetInt64();
        if (!double.IsFinite(p95) || p95 < 0 || !double.IsFinite(errors) || errors is < 0 or > 1
            || requests <= 0 || dropped < 0 || requests > (long)limits.RequestsPerSecond * limits.DurationSeconds)
            throw new JsonException("Invalid load measurement.");
        return new(limits, p95, errors, requests, dropped);
    }

    internal static bool Passed(LoadTestEvidence evidence)
        => evidence.P95Milliseconds < 800 && evidence.ErrorRate < 0.01;

    internal static SecurityScanEvidence ParseScan(string json, string hostname, SiblingProbeEvidence? probe)
    {
        using var report = JsonDocument.Parse(json);
        var findings = new List<SecurityFinding>();
        var sites = report.RootElement.GetProperty("site").EnumerateArray().ToArray();
        if (sites.Length == 0 || !sites.Any(site => site.GetProperty("@host").GetString() == hostname))
            throw new JsonException("Scanner reported no target site.");
        foreach (var site in sites.Where(site => site.GetProperty("@host").GetString() == hostname))
        foreach (var alert in site.GetProperty("alerts").EnumerateArray())
        {
            var severity = alert.GetProperty("riskcode").GetString() switch
            {
                "3" => "high", "2" => "medium", "1" => "low", "0" => "informational",
                _ => throw new JsonException("Unknown scanner severity."),
            };
            var name = alert.GetProperty("name").GetString();
            if (string.IsNullOrWhiteSpace(name)) throw new JsonException("Missing scanner finding name.");
            findings.Add(new(severity, name));
        }
        return new(findings, probe);
    }

    internal static bool Passed(SecurityScanEvidence evidence)
        => evidence.High == 0 && evidence.SiblingProbe is { CookiesRejected: true, MutationRejected: true, SessionPreserved: true };
}
