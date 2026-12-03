using System.Text.Json;

namespace AgentStudio.Operator;

public sealed record DeployCandidate(string Commit, string ApiImage, string WebImage);
public sealed record DeployVerificationReceipt(string Commit, string PlanDigest, string LogDigest,
    DateTimeOffset CheckedAtUtc, string Source, string Outcome);
public sealed record DeployStartupReceipt(string Environment, string HostId, DeployCandidate Candidate,
    string LogDigest, DateTimeOffset CheckedAtUtc, string Source, string Result, int Seconds, int ExitCode);
public sealed record DeployOperatorRequest(string RequestId, string ManifestSha256, string Environment,
    DeployCandidate Candidate, JsonElement? LiveIdentities, string RollbackCommit, int HealthDeadlineSeconds,
    string RunnerMode, DeployVerificationReceipt? Verification, DeployStartupReceipt? Preflight)
{
    internal string[] EvidenceGaps(string target, DateTimeOffset now)
    {
        var gaps = new List<string>();
        if (string.IsNullOrWhiteSpace(RequestId) || !Hex(ManifestSha256, 64)
            || string.IsNullOrWhiteSpace(Environment) || !Hex(RollbackCommit, 40)
            || Candidate is null || !Hex(target, 40) || Candidate.Commit != target || RollbackCommit == target
            || !Pinned(Candidate.ApiImage) || !Pinned(Candidate.WebImage)
            || HealthDeadlineSeconds is < 1 or > 600 || string.IsNullOrWhiteSpace(RunnerMode)
            || LiveIdentities is not { ValueKind: JsonValueKind.Object } identities
            || !identities.EnumerateObject().Any())
            gaps.Add("unverified-target-context");
        if (Verification is not { Source: "observed", Outcome: "passed" } verification
            || verification.Commit != target || !Hex(verification.PlanDigest, 64)
            || !Hex(verification.LogDigest, 64) || !Recent(verification.CheckedAtUtc, now))
            gaps.Add("unverified-clean-verification");
        if (Preflight is not { Source: "observed" } preflight || preflight.Environment != Environment
            || string.IsNullOrWhiteSpace(preflight.HostId) || preflight.Candidate != Candidate
            || !Hex(preflight.LogDigest, 64) || !Recent(preflight.CheckedAtUtc, now) || preflight.Seconds < 0)
            gaps.Add("unverified-startup-preflight");
        else if (preflight.Result != "healthy" || preflight.ExitCode != 0)
            gaps.Add("startup-preflight-failed");
        return gaps.ToArray();
    }

    private static bool Recent(DateTimeOffset checkedAt, DateTimeOffset now)
        => checkedAt <= now && checkedAt >= now.AddHours(-2);

    private static bool Hex(string? value, int length) =>
        value?.Length == length && value.All(c => char.IsAsciiHexDigitLower(c));

    private static bool Pinned(string? image)
    {
        var marker = image?.LastIndexOf("@sha256:", StringComparison.Ordinal) ?? -1;
        return marker > 0 && Hex(image![(marker + 8)..], 64);
    }
}
