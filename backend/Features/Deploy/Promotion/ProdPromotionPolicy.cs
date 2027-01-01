namespace AgentStudio.Deploy;

/// <summary>The trusted deploy controller's qualification of a private, exact plan.</summary>
public sealed record ProdPromotionRequest(string Project, string Deployment, string ReleaseId, string Commit,
    Dictionary<string, string> Digests, string QualificationSha256, string PlanSha256, string ReadinessSha256,
    DateTimeOffset SoakStartedAt, DateTimeOffset SoakFinishedAt, DateTimeOffset PlanExpiresAt,
    bool SchemaCompatible, bool RollbackApproved) : IReleaseVerdictGrounds;

public sealed record ProdPromotionView(string? HoldDecisionId, bool Held, string? DecisionId,
    string? ReleaseId, string? Choice, string? Mode, string? Reason)
{
    public bool CanManageHold { get; init; }
    public bool Expired { get; init; }
    public string? RolloutOutcome { get; init; }
}

public sealed record ProdPromotionResponse(string DecisionId, string PlanSha256, bool Approved, string? Reason);

internal static class ProdPromotionPolicy
{
    internal const string Kind = "deploy.promote-prod";
    internal const string Approve = "promote";
    internal const string Hold = "hold";
    internal const string Lift = "lift";
    internal const string Automatic = "prod-promotion-28-clean-days";

    private static readonly string[] ImageKeys = ["api", "web", "operations-server", "operations-agent", "runner"];

    internal static string? Refusal(ProdPromotionRequest request, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(request.Project) || !Hex(request.Commit, 40) || !Hex(request.Deployment, 40) || !Hex(request.PlanSha256, 64)
            || !Hex(request.QualificationSha256, 64) || !Hex(request.ReadinessSha256, 64)
            || string.IsNullOrWhiteSpace(request.ReleaseId) || request.ReleaseId.Length > 120
            || request.ReleaseId.Any(char.IsControl) || request.Digests is null
            || !request.Digests.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(ImageKeys)
            || request.Digests.Values.Any(digest => digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal)
                || !Hex(digest[7..], 64) || digest[7..].All(c => c == '0')))
            return "A complete exact release and plan identity is required.";
        if (request.SoakFinishedAt - request.SoakStartedAt < TimeSpan.FromHours(24)
            || request.SoakFinishedAt > now || now - request.SoakFinishedAt > TimeSpan.FromSeconds(90))
            return "The continuous DEV soak is stale or incomplete.";
        if (request.PlanExpiresAt <= now || request.PlanExpiresAt > now.AddHours(2))
            return "The PROD plan window is closed.";
        if (!request.SchemaCompatible && request.RollbackApproved)
            return "A schema advance requires maintenance recovery instead of an in-place rollback.";
        return null;
    }

    internal static bool AutomaticAllowed(IEnumerable<DeployRecord> history, DateTimeOffset now,
        string? activeDecisionId = null)
    {
        // The authorized rollout's own open report cannot disqualify itself.
        // Another open report, or any recorded rollback, still closes automatic approval.
        var rows = history.Where(row => row.Project is null && (activeDecisionId is null
            || row.EndedAtUtc is not null || row.Rollout?.PromotionDecisionId != activeDecisionId)).ToArray();
        if (rows.Any(row => row.EndedAtUtc is null || row.EndedAtUtc > now)
            || rows.Any(row => row.EndedAtUtc > now.AddDays(-28)
                && row.Outcome is "rolled-back" or "partial" or "failed"))
            return false;
        // Start a new clean period with the first verified promotion after recovery.
        var lastFailure = rows.Where(row => row.Outcome is "rolled-back" or "partial" or "failed")
            .Select(row => row.EndedAtUtc).Max();
        return rows.Any(row => row.Outcome == "succeeded" && row.EndedAtUtc <= now.AddDays(-28)
            && (lastFailure is null || row.EndedAtUtc > lastFailure)
            && row.Rollout is { EvidenceStatus: "verified", PromotionDecisionId: not null });
    }

    private static bool Hex(string? value, int length) =>
        value?.Length == length && value.All(c => char.IsAsciiHexDigitLower(c));
}
