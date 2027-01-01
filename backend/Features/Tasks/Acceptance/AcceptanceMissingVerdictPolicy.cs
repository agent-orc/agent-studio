using AgentStudio.Cli;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;

namespace AgentStudio.Tasks;

/// <summary>
/// Classifies an acceptance call that returned no answer. A refusal for capacity or quota is no
/// attempt, whether admission or the provider refused. Every other failed call is one.
/// </summary>
internal static class AcceptanceMissingVerdictPolicy
{
    internal static TeamVerdictMissingException Classify(CliOneShotResult result, QuotaRoutingEvidence claude, DateTimeOffset now)
    {
        if (result.HostWaiting) return Refused(result.Error ?? "no host is available for the model call");
        if (result.QuotaDeferred)
            return Refused(claude.Kind == QuotaRoutingEvidenceKind.Missing
                || claude is { Kind: QuotaRoutingEvidenceKind.Unscoped, Snapshot: null }
                ? "no Claude account with a current usage reading"
                : $"no model capacity: {result.QuotaAdmission?.Reason ?? result.Error}");
        return ProviderAccessClassifier.ClassifyRun(result.ExitCode, result.Stdout, $"{result.Stderr}\n{result.Error}",
                observedAt: now, localZone: TimeZoneInfo.Utc).Kind
            is ProviderAccessEvidenceKind.RateLimited or ProviderAccessEvidenceKind.ModelCapacity
            ? Refused("the provider refused the call for quota or capacity")
            : new($"the model call failed: {result.Error ?? $"exit code {result.ExitCode}"}", countsAsAttempt: true);
    }

    private static TeamVerdictMissingException Refused(string reason) => new(reason, countsAsAttempt: false);
}
