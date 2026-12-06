using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

public static partial class AuthorCheckProtocol
{
    public const string Kind = "author-check";
    public const string Name = "build";
    public const string BundleRef = "refs/heads/author-check";
    public const int BundleLimit = 64 * 1024 * 1024;
    public const int ExpandedLimit = 256 * 1024 * 1024;
    public const int ObjectLimit = 100_000;
    public const int LogLimit = 4 * 1024 * 1024;
    public const int QueueSeconds = 90;
    public const int WorkSeconds = 1500;
    public const int LeaseSeconds = 30;
    public const int RegistrationSeconds = 600;
    public const int SourceRetentionSeconds = 3600;
    public const int SettlementSeconds = 30;
    public const int DefaultExecutionSeconds = 600;
    public const int MaxPlanSteps = 32;

    public static bool IsName(string? value)
        => value is { Length: >= 1 and <= 64 } && char.IsAsciiLetterLower(value[0])
            && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    public static bool IsTarget(string? value, string extension)
        => value is { Length: > 0 and <= 256 } && value.EndsWith(extension, StringComparison.Ordinal)
            && value.Split('/').All(part => part.Length > 0 && part[0] != '-'
                && part is not ("." or "..") && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));

    public static string? SelectionError(string name, AuthorCheckTestClass? selector, int? timeoutSeconds)
    {
        if (!IsName(name)) return "Choose an approved check name of up to 64 lowercase letters, digits or hyphens.";
        if (selector is not null && (name != "test" || selector.FullyQualifiedName is not { Length: > 0 and <= 256 } className
            || !QualifiedClass().IsMatch(className)))
            return "A test check accepts one fully qualified test class, for example Project.Tests.ExampleTests.";
        if (timeoutSeconds is < 1 or > DefaultExecutionSeconds)
            return "Execution timeout must be between 1 and 600 seconds and within the approved plan limit.";
        return null;
    }

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)+(\+[A-Za-z_][A-Za-z0-9_]*)*\z")]
    private static partial Regex QualifiedClass();

    public static string PlanDigest(string revision, string name)
        => Digest($"author-check-plan-v1\n{revision}\n{name}");

    public static string ProfileDigest(AuthorCheckProfile profile)
        => Digest(FormattableString.Invariant(
            $"author-check-container-v1\n{profile.RepositoryId}\n{profile.Base}\n{profile.Solution}\n{profile.Image}\n{profile.TimeoutSeconds}\n{profile.HalfCores}\n{profile.MemoryMiB}"));

    public static string ReuseKey(string planDigest, string profileDigest, string? testClass, int timeoutSeconds)
        => Digest(FormattableString.Invariant($"{planDigest}\n{profileDigest}\n{testClass}\n{timeoutSeconds}"));

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static bool IsHex(string? value, int length)
        => value?.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

public sealed record AuthorCheckParent(string RunId, string RunnerId, string InstanceId, string LeaseId, long Fence);

public sealed record AuthorCheckSnapshot(
    string Base, string Commit, string Tree, string Sha256, int Bytes);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AuthorCheckSubmission(
    AuthorCheckParent Parent, Guid RequestId, string Name, AuthorCheckSnapshot Snapshot,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AuthorCheckSelection? Selection = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReplacesLocal = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AuthorCheckCommandEvidence? CommandEvidence = null);

public sealed record AuthorCheckCommandEvidence(HostBinaryIdentity Binary, string? HelperSha256 = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AuthorCheckTestClass(string FullyQualifiedName);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AuthorCheckSelection(
    string PlanDigest, string ProfileDigest, AuthorCheckTestClass? TestClass = null, int? TimeoutSeconds = null);

public sealed record AuthorCheckStep(string Kind, string Target);

public sealed record AuthorCheckTypedPlan(string Revision, IReadOnlyList<AuthorCheckStep> Steps, int? TimeoutSeconds = null);

public sealed record AuthorCheckProfile(
    string RepositoryId, string Base, string Solution, string Image, int TimeoutSeconds, int HalfCores, int MemoryMiB,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PlanRevision = null,
    [property: JsonPropertyName("plan"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    AuthorCheckTypedPlan? TypedPlan = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommandCapability { get; init; }
}

public sealed record AuthorCheckPlanStep(string Id, string Command, string? TestProject = null, string? TestFilter = null);

public sealed record AuthorCheckPlan(
    string Name, string ProfileDigest, int TimeoutSeconds, IReadOnlyList<AuthorCheckPlanStep> Steps,
    AuthorCheckTestClass? TestClass = null);

public sealed record AuthorCheckStepResult(string Id, int? ExitCode, bool? TestsMatched = null);

public static class AuthorCheckPlanEvidence
{
    public static bool MatchesStep(AuthorCheckPlanStep expected, AuthorCheckStepResult? observed)
        => observed is not null && expected.Id == observed.Id
            && observed.ExitCode is not (< 0 or > 255)
            && (observed.TestsMatched is null || expected.TestProject is not null && observed.ExitCode is not null)
            && (observed.TestsMatched != true || observed.ExitCode == 0);

    public static bool IsConsistent(AuthorCheckPlan plan, string status, int? exitCode,
        IReadOnlyList<AuthorCheckStepResult>? steps)
    {
        var count = steps?.Count ?? 0;
        if (count > plan.Steps.Count) return false;
        for (var i = 0; i < count; i++)
        {
            if ((i > 0 && steps![i - 1].ExitCode != 0) || !MatchesStep(plan.Steps[i], steps![i]))
                return false;
        }

        var lastExitCode = steps?.LastOrDefault()?.ExitCode;
        return status switch
        {
            "passed" => exitCode == 0 && count == plan.Steps.Count && lastExitCode == 0
                && (plan.TestClass is null || steps!.Any(step => step.TestsMatched == true)),
            "failed" => lastExitCode is not (null or 0) && lastExitCode == exitCode,
            "timed-out" or "unavailable" => true,
            _ => false,
        };
    }
}

public sealed record AuthorCheckWork(
    AuthorCheckSnapshot Snapshot, AuthorCheckProfile Profile, string PlanDigest, DateTime DeadlineUtc,
    DateTime? ExecutionDeadlineUtc = null, AuthorCheckPlan? Plan = null,
    bool RecordExecutionBinary = false);

public sealed record AuthorCheckReceipt(
    string CheckId, string Status, string Tree, string PlanDigest, int InputBytes,
    string? HostId = null, int? ExitCode = null, long? ElapsedMs = null, long? QueueMs = null,
    int LogBytes = 0, long OmittedLogBytes = 0, string? LogPath = null,
    IReadOnlyList<string>? Diagnostics = null, string? Reason = null, bool LogRedacted = false,
    string? Name = null, string? RunId = null, string? ProfileDigest = null, int? TimeoutSeconds = null,
    AuthorCheckTestClass? TestClass = null, IReadOnlyList<AuthorCheckStepResult>? Steps = null,
    string? ParentRunId = null, long? ParentFence = null, string? RepositoryId = null, string? Commit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AuthorCheckWorkerTiming? WorkerTiming = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SubmissionDisposition = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReplacedLocal = false,
    AuthorCheckCommandEvidence? CommandEvidence = null, HostBinaryIdentity? ExecutionBinary = null)
{
    public string Purpose => "advisory";
}

public sealed record AuthorCheckSettlement(
    PostWorkAuthority Authority, string Status, int? ExitCode, long ElapsedMs,
    byte[] Log, long OmittedLogBytes, bool LogRedacted, IReadOnlyList<AuthorCheckStepResult>? Steps = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AuthorCheckWorkerTiming? WorkerTiming = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HostBinaryIdentity? ExecutionBinary = null);

public sealed record AuthorCheckWorkerTiming(long? DownloadMs, long? MaterializationMs, long? WorkloadCpuMicroseconds = null);

public sealed record AuthorCheckSourceGrant(PostWorkAuthority Authority, string Grant);

public sealed record AuthorCheckProtectedWork(string HostId, int Active, int Queued, int? BridgeSlots = null);

public sealed record AuthorCheckRouteRequest(AuthorCheckParent Parent, string Name, Guid RequestId, string DefinitionDigest,
    string? CacheBand, bool LocalOnly, Guid? RetryRequestId = null);

public sealed record AuthorCheckRoute(string Reason, AuthorCheckProfile? Profile = null, AuthorCheckPlan? LocalPlan = null);

public sealed record AuthorCheckTimingPair(
    DateTime ObservedAt, string PlanDigest, string ProfileDigest, string SourceLoadBand, string DestinationLoadBand,
    string CacheBand, string Tree, long LocalMs, long RemoteMs, double LocalCpuSeconds, double RemoteCpuSeconds);
