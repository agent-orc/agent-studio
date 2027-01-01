using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace AgentStudio.Gates;

[JsonConverter(typeof(JsonStringEnumConverter<GateStageOutcome>))]
public enum GateStageOutcome
{
    Passed,
    Failed,
    CapacityRefused,
    AdmissionTimedOut,
    Cancelled,
    LaunchFailed,
    ExecutionTimedOut,
    OomKilled,
}

public sealed record GateStageEvidence(
    string Project, string? Revision, string StageId, string Host, string Source, string? DeclarationSource,
    long? RequestedBytes, long? ReservedBytes, int? MaxPerHost, string? MeasurementGroup,
    long AdmissionMs, long DurationMs, long? PeakRssBytes, long ExecutionBudgetMs, long RunBudgetMs,
    GateStageOutcome Outcome)
{
    public long? CapacityBytes { get; init; }
    public string? PeakMemoryMeasure { get; init; }
}

internal sealed record GateStageContext(
    string Project, VerifyPlan Plan, GateHostMemory? Memory)
{
    internal bool CaptureFullCheck { get; init; }

    internal static string ProjectKey(BuildTestGateRequest request)
        => request.ResourceProject ?? (string.IsNullOrWhiteSpace(request.Project)
            ? "repository-" + Hash(Path.GetFullPath(request.RepositoryPath))
            : request.Project.Trim().ToLowerInvariant());

    internal static string LegacyStageId(string kind, string command)
        => "legacy-" + Hash(kind + "\n" + command)[..24];

    private static string Hash(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
