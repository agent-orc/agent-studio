namespace AgentStudio.TaskServer.Contracts;

/// <summary>A single-use integration recovery instruction, separate from the original task prompt.</summary>
public sealed record MechanicalRoundDelta(
    string BaseSha,
    string DeliveryRef,
    string DeliverySha,
    IReadOnlyList<string> ConflictPaths,
    string Steer,
    string VerificationPlan,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? ParentRunId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? DecisionId = null)
{
    public const string ConflictVerification =
        "If the preparation lists unresolved paths, check their edits with `git diff --check <integrationSha> -- <resolved paths>`, using the SHA and paths from the record. "
        + "If the target is already present, confirm the preparation record and report that result. "
        + "Finish immediately so the platform can save the merge. Leave builds, tests, lint and live probes to the normal review and integration pipeline.";
}

/// <summary>A policy-qualified route for a fresh mechanical recovery attempt.</summary>
public sealed record MechanicalFreshRunRoute(
    string CliType,
    string Model,
    string ThinkingLevel,
    string Reason);

/// <summary>The saved coding route before admission and the choice made for this attempt.</summary>
public sealed record SessionRouteOrigin(SelectionRoute CardRoute, bool IsFallback)
{
    public bool MatchesFallback(string? previousCli, string? previousModel, string? previousLevel,
        string? selectedCli, string? selectedModel, string? selectedLevel)
        => !IsFallback || (!string.IsNullOrWhiteSpace(previousCli)
            && !string.IsNullOrWhiteSpace(previousModel)
            && string.Equals(previousCli, selectedCli, StringComparison.OrdinalIgnoreCase)
            && previousModel == selectedModel && previousLevel == selectedLevel);
}

/// <summary>Durable, fenced evidence for one coding generation on a task.</summary>
public sealed record SessionContinuationLedgerEntry(
    string AttemptId,
    string TaskKey,
    string Provider,
    string Repository,
    string WorktreePath,
    string Branch,
    string? ResultRef,
    string? ResultSha,
    string? CleanContextIdentity,
    string? InputSessionId,
    string? CapturedSessionId,
    string ResumeDecision,
    string? RejectionReason,
    bool MechanicalRound,
    int MechanicalResumesUsed,
    long? InputTokens,
    long? OutputTokens,
    long? CachedTokens,
    long? TotalTokens,
    double? DurationSeconds,
    DateTime RecordedAtUtc,
    string? FallbackReason = null,
    string? Model = null,
    string? ThinkingLevel = null,
    bool IntegrationConflictResolved = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    SessionRouteOrigin? RouteOrigin = null)
{
    public bool CanResumeOn(string? cli, string? model, string? thinking)
        => RouteOrigin?.MatchesFallback(Provider, Model, ThinkingLevel, cli, model, thinking) ?? true;

    /// <summary>The worker's launch choice, independent of token-cache hit rates.</summary>
    public string SessionMode => InputSessionId is null ? "fresh" : "resumed";
}

/// <summary>Pure admission decision. An unknown lineage or session always starts fresh.</summary>
public static class MechanicalSessionResumePolicy
{
    public const long TokenCeiling = 1_211_213;
    public const int DurationCeilingSeconds = 300;

    public static string? RejectionReason(
        SessionContinuationLedgerEntry? previous,
        MechanicalRoundDelta? delta,
        string taskKey,
        string provider,
        string repository,
        string worktreePath,
        string branch,
        string? cleanContextIdentity,
        bool sessionPresent)
    {
        if (delta is null) return "not-mechanical-recovery";
        if (previous is null) return "missing-prior-generation";
        if (previous.MechanicalResumesUsed >= 1) return "continuation-limit-reached";
        if (!string.Equals(previous.TaskKey, taskKey, StringComparison.OrdinalIgnoreCase)) return "task-key-mismatch";
        if (!string.Equals(previous.Provider, provider, StringComparison.OrdinalIgnoreCase)) return "provider-change";
        if (!string.Equals(previous.Repository, repository, StringComparison.Ordinal)) return "repository-mismatch";
        if (!string.Equals(previous.WorktreePath, worktreePath, StringComparison.Ordinal)) return "worktree-path-mismatch";
        if (!string.Equals(previous.Branch, branch, StringComparison.Ordinal)) return "branch-mismatch";
        if (string.IsNullOrWhiteSpace(previous.ResultRef) || string.IsNullOrWhiteSpace(previous.ResultSha)
            || !string.Equals(previous.ResultRef, delta.DeliveryRef, StringComparison.Ordinal)
            || !string.Equals(previous.ResultSha, delta.DeliverySha, StringComparison.OrdinalIgnoreCase))
            return "branch-lineage-mismatch";
        if (string.IsNullOrWhiteSpace(previous.CleanContextIdentity)
            || !string.Equals(previous.CleanContextIdentity, cleanContextIdentity, StringComparison.Ordinal))
            return "clean-context-mismatch";
        if (string.IsNullOrWhiteSpace(previous.CapturedSessionId)) return "missing-session";
        if (!sessionPresent) return "stale-session";
        return null;
    }
}
