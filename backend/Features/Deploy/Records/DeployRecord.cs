using AgentStudio.Security;

namespace AgentStudio.Deploy;

public sealed record DeployRecordStep(string Name, DateTimeOffset? StartedAtUtc = null,
    DateTimeOffset? EndedAtUtc = null, string? Outcome = null, string? Note = null);

/// <summary>What the public path answered while the server switched (AGT-4548).</summary>
public sealed record DeployRecordAvailability(string Window, DateTimeOffset StartedAtUtc, DateTimeOffset EndedAtUtc,
    int Samples, int Failures, double LongestFailureSeconds);

/// <summary>How long the hosts took to run and confirm one switch, independent of client impact.</summary>
public sealed record DeployRecordConvergence(string Window, DateTimeOffset StartedAtUtc, DateTimeOffset EndedAtUtc,
    double Seconds);

/// <summary>Exact plan and fleet observations from a networked deploy journal.</summary>
public sealed record DeployRecordRollout(
    string? PlanId, string? RequestId, double DurationSeconds, string? EvidenceStatus,
    string? PreflightResult, int? PreflightSeconds, string? RollbackState,
    Dictionary<string, string>? HostVersions, string[]? ReviewHostsRolled, string? RecoveryStatus,
    string? RunnerMode, string? Strategy, int? DispatchRejections, string[]? Reattachments,
    string[]? FirstClaims, string? FirstPostMergeReceipt)
{
    public string? PromotionDecisionId { get; init; }

    internal DeployRecordRollout Redact() => this with
    {
        PlanId = Clean(PlanId), RequestId = Clean(RequestId), PromotionDecisionId = Clean(PromotionDecisionId), EvidenceStatus = Clean(EvidenceStatus),
        PreflightResult = Clean(PreflightResult), RollbackState = Clean(RollbackState), RecoveryStatus = Clean(RecoveryStatus),
        RunnerMode = Clean(RunnerMode), Strategy = Clean(Strategy), FirstPostMergeReceipt = Clean(FirstPostMergeReceipt),
        ReviewHostsRolled = CleanList(ReviewHostsRolled), Reattachments = CleanList(Reattachments),
        FirstClaims = CleanList(FirstClaims),
        HostVersions = HostVersions?.GroupBy(pair => CredentialRedactor.Redact(pair.Key), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => Clean(group.Last().Value) ?? "", StringComparer.Ordinal),
    };

    private static string? Clean(string? value) => value is null ? null : CredentialRedactor.Redact(value);
    private static string[]? CleanList(string[]? values) => values?.Select(value => Clean(value) ?? "").ToArray();
}

/// <summary>Kinds of a deploy that switched only a part. A full deploy has no kind.</summary>
public static class DeployKinds
{
    /// <summary>AGT-5575: only the API container was switched.</summary>
    public const string ServerOnly = "server-only";

    internal static bool IsKnown(string? kind) => kind is null or ServerOnly;
}

/// <summary>The cumulative observations supplied by the chain or by one import row.</summary>
public record DeployRecordReport
{
    public string Id { get; init; } = "";
    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset? EndedAtUtc { get; init; }
    public string? FromCommit { get; init; }
    public string ToCommit { get; init; } = "";
    public string? Version { get; init; }
    public string? Outcome { get; init; }
    public int? OutageSeconds { get; init; }
    public DeployRecordAvailability[]? ExternalAvailability { get; init; }
    public DeployRecordConvergence[]? HostConvergence { get; init; }
    public DeployRecordStep[]? Steps { get; init; }
    public string[]? Machines { get; init; }
    public string[]? Components { get; init; }
    public string? Note { get; init; }
    public string? Project { get; init; }
    public string? EnvironmentId { get; init; }
    public string? Responsible { get; init; }
    public DeployRecordRollout? Rollout { get; init; }
    /// <summary>One of <see cref="DeployKinds"/>, or null for a full deploy.</summary>
    public string? Kind { get; init; }
    /// <summary>The parts that a partial deploy did not switch, with the versions they keep.</summary>
    public Dictionary<string, string>? UnchangedVersions { get; init; }

    internal string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || Id.Length > 128 || Id.Any(char.IsControl))
            return "id must contain 1 to 128 printable characters.";
        if (StartedAtUtc == default) return "startedAtUtc is required.";
        if (!IsSha(ToCommit) || FromCommit is not null && !IsSha(FromCommit))
            return "toCommit and any supplied fromCommit must be full Git commit SHAs.";
        if (EndedAtUtc < StartedAtUtc) return "endedAtUtc precedes startedAtUtc.";
        if (Outcome is not (null or "succeeded" or "rolled-back" or "stopped-before-switch" or "partial" or "failed"))
            return "outcome must be succeeded, rolled-back, stopped-before-switch, partial or failed.";
        if (!DeployKinds.IsKnown(Kind)) return $"kind must be {DeployKinds.ServerOnly}, or absent for a full deploy.";
        if (UnchangedVersions?.Any(part => string.IsNullOrWhiteSpace(part.Key) || string.IsNullOrWhiteSpace(part.Value)) == true)
            return "Each unchanged part needs a name and a version.";
        if (Rollout is { } rollout && (!(rollout.DurationSeconds >= 0)
                || rollout.PreflightSeconds < 0 || rollout.DispatchRejections < 0))
            return "Rollout observations need nonnegative durations and counts.";
        if ((Outcome is null) != (EndedAtUtc is null)) return "Supply endedAtUtc and outcome together.";
        if (OutageSeconds < 0) return "outageSeconds must be nonnegative.";
        if (Machines?.Any(string.IsNullOrWhiteSpace) == true || Components?.Any(string.IsNullOrWhiteSpace) == true)
            return "Each reported machine and component needs a name.";
        foreach (var window in ExternalAvailability ?? [])
        {
            if (string.IsNullOrWhiteSpace(window?.Window)) return "Each availability window needs a name.";
            if (window.EndedAtUtc < window.StartedAtUtc || window.Samples < 0 || window.Failures < 0
                || window.Failures > window.Samples || !(window.LongestFailureSeconds >= 0))
                return "Availability windows need ordered times, nonnegative counts and failures within samples.";
        }
        foreach (var window in HostConvergence ?? [])
        {
            if (string.IsNullOrWhiteSpace(window?.Window)) return "Each convergence window needs a name.";
            if (window.EndedAtUtc < window.StartedAtUtc || !(window.Seconds >= 0))
                return "Convergence windows need ordered times and nonnegative seconds.";
        }
        foreach (var step in Steps ?? [])
        {
            if (string.IsNullOrWhiteSpace(step?.Name)) return "Each step needs a name.";
            if (step.StartedAtUtc < StartedAtUtc || step.EndedAtUtc < StartedAtUtc ||
                step.EndedAtUtc < step.StartedAtUtc || step.StartedAtUtc > EndedAtUtc || step.EndedAtUtc > EndedAtUtc)
                return "Step times must be ordered and within the deployment.";
            if (step.Outcome is not (null or "running" or "succeeded" or "failed" or "skipped"))
                return "Step outcome must be running, succeeded, failed or skipped.";
            if (step.EndedAtUtc is not null && step.Outcome == "running")
                return "A running step cannot have an end time.";
        }
        return null;
    }

    private static bool IsSha(string? value) => value is { Length: 40 } && value.All(char.IsAsciiHexDigit);
}

public sealed record DeployRecord : DeployRecordReport
{
    public DeployRecord() { }
    internal DeployRecord(DeployRecordReport report) : base(report) { }

    public string[]? CardsInRange { get; init; }
    public int CardRangeVersion { get; init; }
    public string[]? CardsShipped => Outcome switch
    {
        "succeeded" => CardsInRange,
        "rolled-back" or "stopped-before-switch" => [],
        _ => null,
    };
    public string? CardRangeDetail { get; init; }

    internal DeployRecord RedactNotes() => this with
    {
        Note = Note is null ? null : CredentialRedactor.Redact(Note),
        Rollout = Rollout?.Redact(),
        UnchangedVersions = UnchangedVersions?.GroupBy(part => CredentialRedactor.Redact(part.Key), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => CredentialRedactor.Redact(group.Last().Value), StringComparer.Ordinal),
        Steps = Steps?.Select(step => step?.Note is { } note
            ? step with { Note = CredentialRedactor.Redact(note) }
            : step).ToArray(),
    };

    internal DeployRecord At(DateTimeOffset now) => Outcome is not null ? this : this with
    {
        Outcome = now - StartedAtUtc >= TimeSpan.FromHours(2) ? "unknown-outcome" : "running",
    };
}

public sealed record DeployRecordPage(IReadOnlyList<DeployRecord> Items, int Total, int Offset, int Limit, string? MissingRecordVersion = null);
public sealed record DeployRecordImport(int Imported, int Skipped);
