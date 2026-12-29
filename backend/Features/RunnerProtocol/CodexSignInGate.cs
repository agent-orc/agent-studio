using AgentStudio.OrchestrationDecisions;
using AgentStudio.Review;

namespace AgentStudio.RunnerProtocol;

/// <summary>A lease that may use a provider sign-in of its host.</summary>
/// <param name="SignInPool">Null when the lease was written before the pool was recorded.</param>
internal sealed record HostSignInLease(
    string TaskKey, string ExecutorId, string HostId, DateTime AcquiredAt, string? SignInPool);

/// <summary>The Codex sign-ins one connected coding runner last reported.</summary>
internal sealed record CodexSignInReport(
    string RunnerId, string RunnerName, string HostId, DateTime ReportedAt, IReadOnlyList<CodexSignInEntry> Entries);

/// <summary>
/// AGT-5481: gathers the facts for <see cref="CodexSignInAdmissionPolicy"/> during
/// one coding claim. The caller holds the claim gate, so the leases read here
/// include every earlier coding claim.
/// </summary>
internal sealed class CodexSignInGate(
    AttemptAuthorityService authority,
    V1ReviewExecutorRegistry registry,
    IReadOnlyCollection<TaskInfo> tasks,
    Func<string, string, bool> usesFederation)
{
    private readonly Lazy<IReadOnlyList<CodexSignInReport>> _reports = new(registry.ListCodexSignInReports);
    private readonly Lazy<IReadOnlyList<HostSignInLease>> _codexLeases = new(() =>
    {
        var byKey = new Lazy<ILookup<string, TaskInfo>>(
            () => tasks.ToLookup(TaskIdentity.AuthorityKey, StringComparer.OrdinalIgnoreCase));
        return authority.ListHostSignInLeases()
            .Where(lease => (lease.SignInPool ?? LegacyPool(byKey.Value[lease.TaskKey].FirstOrDefault(), usesFederation))
                == CliTypes.Codex)
            .ToArray();
    });

    /// <summary>The refusal of a Codex card on this runner's host, or null when a sign-in is free.</summary>
    /// <param name="servesProject">Whether a runner (id, name) may take the cards of the card's project.</param>
    internal (string Code, string Reason)? Refuse(string runnerId, Func<string, string, bool> servesProject)
    {
        var own = _reports.Value.FirstOrDefault(report => report.RunnerId == runnerId);
        if (own is null) return null;
        var decision = Decide(own);
        if (decision.Admit) return null;
        var free = _reports.Value.FirstOrDefault(report => !SameHost(report.HostId, own.HostId)
            && servesProject(report.RunnerId, report.RunnerName) && Decide(report).Admit);
        var here = decision.Reason == CodexSignInAdmissionPolicy.RequiredReason
            ? $"No Codex sign-in on {own.HostId} is valid"
            : $"All places for Codex sign-ins on {own.HostId} are in use";
        return (decision.Reason, free is not null
            ? $"{here}. {free.HostId} has a free place for Codex and can take the card."
            : decision.Reason == CodexSignInAdmissionPolicy.RequiredReason
                ? $"{here}. Sign in to Codex on that host."
                : "All places for Codex sign-ins on the connected hosts are in use.");
    }

    private CodexSignInDecision Decide(CodexSignInReport report)
        => MonolithTransitionAdapter.CodexSignIn(new CodexSignInFacts(report.Entries, report.ReportedAt,
            _codexLeases.Value.Where(lease => SameHost(HostOf(lease), report.HostId))
                .Select(lease => lease.AcquiredAt).ToArray()));

    // A lease names the host as the claim did; the registration is the common name of its identities.
    private string HostOf(HostSignInLease lease) => registry.HostIdOf(lease.ExecutorId) ?? lease.HostId;

    private static string LegacyPool(TaskInfo? task, Func<string, string, bool> usesFederation)
    {
        if (task is null) return "";
        var cli = CliTypes.Normalize(QuotaFallbackMarker.TryRead(task.FolderPath)?.CliType ?? task.CliType);
        return usesFederation(task.ProjectName, cli) ? "" : cli;
    }

    private static bool SameHost(string left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
