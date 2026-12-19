using System.Text.Json;
using AgentStudio.Projects;

namespace AgentStudio.Deploy;

public sealed record ReleaseCheckRequest(string Hostname, int? VirtualUsers = null,
    int? RequestsPerSecond = null, int? DurationSeconds = null);

public sealed record LoadTestLimits(int VirtualUsers, int RequestsPerSecond, int DurationSeconds);
public sealed record LoadTestEvidence(LoadTestLimits Limits, double P95Milliseconds, double ErrorRate,
    int Requests, int DroppedIterations);
public sealed record SecurityFinding(string Severity, string Name);
public sealed record SecurityScanEvidence(int High, int Medium, int Low, int Informational,
    IReadOnlyList<SecurityFinding> Findings);
public sealed record ReleaseCheckResult(string Kind, string Hostname, string Status, DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc, string Image, LoadTestEvidence? LoadTest = null,
    SecurityScanEvidence? SecurityScan = null, string? Error = null);

internal static class ReleaseCheckPolicy
{
    public const string LoadTest = "load-test";
    public const string SecurityScan = "security-scan";
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Error = "error";
    public static readonly LoadTestLimits Maximum = new(25, 50, 180);

    public static LoadTestLimits? Limits(ReleaseCheckRequest request)
    {
        var limits = new LoadTestLimits(request.VirtualUsers ?? Maximum.VirtualUsers,
            request.RequestsPerSecond ?? Maximum.RequestsPerSecond, request.DurationSeconds ?? Maximum.DurationSeconds);
        return limits.VirtualUsers > 0 && limits.VirtualUsers <= Maximum.VirtualUsers
            && limits.RequestsPerSecond > 0 && limits.RequestsPerSecond <= Maximum.RequestsPerSecond
            && limits.DurationSeconds > 0 && limits.DurationSeconds <= Maximum.DurationSeconds ? limits : null;
    }

    public static bool ValidHostname(string? hostname) => hostname is not null
        && RunTargetHostingDeclaration.Domain().IsMatch(hostname.ToLowerInvariant())
        && !System.Net.IPAddress.TryParse(hostname, out _);

    public static bool OwnsHostname(string state, IReadOnlyList<string> deployedHostnames, string hostname)
        => state == DeploymentStates.Succeeded && deployedHostnames.Contains(hostname, StringComparer.Ordinal);

    public static LoadTestEvidence ParseLoad(string json, LoadTestLimits limits)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var p95 = root.GetProperty("p95").GetDouble();
        var rate = root.GetProperty("errorRate").GetDouble();
        var requests = root.GetProperty("requests").GetInt32();
        var dropped = root.GetProperty("droppedIterations").GetInt32();
        if (!double.IsFinite(p95) || p95 < 0 || !double.IsFinite(rate) || rate is < 0 or > 1
            || requests <= 0 || dropped < 0)
            throw new JsonException("Invalid or empty load test measurement.");
        return new(limits, p95, rate, requests, dropped);
    }

    public static bool Passes(LoadTestEvidence evidence) => evidence.P95Milliseconds < 800
        && evidence.ErrorRate < 0.01;

    public static bool Passes(SecurityScanEvidence evidence) => evidence.High == 0;

    public static SecurityScanEvidence ParseScan(string json)
    {
        using var document = JsonDocument.Parse(json);
        var findings = document.RootElement.GetProperty("alerts").EnumerateArray().Select(alert =>
        {
            var severity = alert.GetProperty("risk").GetString()?.ToLowerInvariant();
            var name = alert.GetProperty("name").GetString();
            if (severity is not ("high" or "medium" or "low" or "informational") || string.IsNullOrWhiteSpace(name)
                || name.Length > 256 || name.Any(char.IsControl))
                throw new JsonException("Invalid passive scan finding.");
            return new SecurityFinding(severity, name);
        }).ToArray();
        return new(findings.Count(item => item.Severity == "high"), findings.Count(item => item.Severity == "medium"),
            findings.Count(item => item.Severity == "low"), findings.Count(item => item.Severity == "informational"), findings);
    }
}
