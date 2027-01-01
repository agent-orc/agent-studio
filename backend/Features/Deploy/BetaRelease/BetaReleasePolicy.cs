namespace AgentStudio.Deploy;

/// <summary>One condition a Beta version does not meet yet; <c>Text</c> is a sentence for the deploy area.</summary>
public sealed record BetaReleaseCondition(string Code, string Text);

/// <summary>
/// What Studio read outside the deploy lock about one version: its place in
/// Git, its full checks, the secrets Master misses and the grant.
/// </summary>
/// <param name="OnIntegrationBranch">Null when Git gave no answer.</param>
internal sealed record BetaReleaseReading(string ReleaseId, bool? OnIntegrationBranch,
    IReadOnlyList<FullCheckFact> Checks, IReadOnlyList<string> MissingSecrets, bool Granted);

/// <summary>The evidence and version a release decision was asked for, kept in its decision record.</summary>
public sealed record BetaReleaseGrounds(string Project, string ReleaseId, string Version, string Commit,
    IReadOnlyList<string> ArtifactDigests, IReadOnlyList<string> CardKeys, IReadOnlyList<string> Checks) : IReleaseVerdictGrounds;

/// <summary>
/// AGT-5572: when the version that is live in the Beta may go to Master. Pure:
/// the callers read the deploy state, Git and the evidence.
/// </summary>
internal static class BetaReleasePolicy
{
    internal const string Kind = "deploy.release-beta";
    internal const string Release = "release";
    internal const string Wait = "wait";

    /// <summary>The internal approval role of a decided release. No account has it.</summary>
    internal const string ApprovalRole = "ReleaseManager";
    internal const string Actor = "release-manager";
    internal const string HoldActor = "release-hold";
    internal const string AuditAction = "beta-release-decided";

    internal const string OnHold = "Releases are on hold.";
    internal const string OwnerOnlyClass = "Class K3 stays with the Owner.";
    internal const string BetaChanged = "The Beta runs another version now. Read the deploy area again.";
    internal const string AlreadyReleased = "This version was already sent to Master once.";

    /// <summary>
    /// Everything the version misses, in the order a person reads it. Empty
    /// means ready. Without a reading nothing is known, so it is not ready.
    /// </summary>
    internal static IReadOnlyList<BetaReleaseCondition> Missing(BetaReleaseState state, BetaReleaseReading? reading)
    {
        if (state.Live is not { } live)
            return [new("no-live-version", "The Beta has no live version.")];
        var missing = new List<BetaReleaseCondition>();
        if (!state.Healthy) missing.Add(new("not-healthy", "The live version of the Beta is not healthy."));
        if (live.Kind == QuickReleasePolicy.Kind)
            missing.Add(new("quick-release", "The live version is a quick change. Master needs a version from the full way."));
        if (reading is null || reading.ReleaseId != live.Id)
        {
            missing.Add(new("evidence-not-read", "Studio has not read the tests of this version yet."));
            return missing;
        }
        if (reading.OnIntegrationBranch != true)
            missing.Add(reading.OnIntegrationBranch is null
                ? new("integration-branch-unreadable", "Studio could not read the integration branch.")
                : new("not-on-integration-branch", "The commit is not on the integration branch."));
        foreach (var check in reading.Checks.Where(check => check.Status != FullCheckStatus.Green))
            missing.Add(check.Status switch
            {
                FullCheckStatus.Red => new("red-check", $"A full check of this commit is red: {check.Name}."),
                FullCheckStatus.Unfinished => new("unfinished-check", $"A full check of this commit is still running: {check.Name}."),
                _ => new("unreadable-check", $"Studio could not read a full check of this commit: {check.Name}."),
            });
        if (reading.Checks.All(check => check.Status != FullCheckStatus.Green))
            missing.Add(new("no-green-check", "No full check of this commit is green."));
        if (reading.MissingSecrets.Count > 0)
            missing.Add(new("missing-secrets", $"Master misses these secrets: {string.Join(", ", reading.MissingSecrets)}."));
        if (state.Refusal is { } refusal) missing.Add(new("deploy-refused", refusal));
        return missing;
    }

    /// <summary>Why the release manager is not asked although the version may be ready; null when the question is due.</summary>
    internal static string? NotAsked(DeploySettingsResponse settings, bool granted) => settings switch
    {
        { DeployClass: DeployClasses.K3 } => OwnerOnlyClass,
        { BetaReleaseBy: not BetaReleaseModes.ReleaseManager } => "The Owner releases the Beta to Master.",
        { DeployClass: DeployClasses.K1 } => "Class K1 goes to Master by itself after a green check.",
        _ when !granted => $"The release manager has no grant for {Kind} in the team definition.",
        _ => null,
    };

    /// <summary>
    /// Whether an automatic release already used its one attempt: a deploy job
    /// for this version existed, or a person closed its request. A job the hold
    /// stopped, and a request that only expired, do not count.
    /// </summary>
    internal static bool Attempted(IEnumerable<DeploymentRecord> masterRuns) => masterRuns.Any(run =>
        run.CancelledBy != HoldActor && (run.JobId is not null
            || run.State == DeploymentStates.Cancelled && run.CancelledBy != DeploymentReconciler.LifecycleActor));

    internal static string EvidenceText(string commit, IEnumerable<string> checks)
        => $"commit {(commit.Length > 7 ? commit[..7] : commit)} on the integration branch, {string.Join(", ", checks)}";

    internal static IReadOnlyList<string> CheckTexts(IEnumerable<FullCheckFact> checks)
        => checks.Select(check => $"{check.Name} {check.Status.ToString().ToLowerInvariant()}").ToArray();

    /// <summary>The five audit values: version, decision, reason, evidence and who decided.</summary>
    internal static DeployAuditEntry Audit(DateTime atUtc, string actor, string releaseId, string version, string decision,
        string reason, string evidence, string decidedBy)
        => new(atUtc, actor, AuditAction, releaseId, null, null,
            $"Version: {version}. Decision: {decision}. Reason: {reason.Trim().TrimEnd('.')}. "
            + $"Evidence: {evidence}. Decided by: {decidedBy}.");
}
