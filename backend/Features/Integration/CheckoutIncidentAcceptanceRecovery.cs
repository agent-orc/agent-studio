using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;

namespace AgentStudio.Integration;

/// <summary>Reads the existing acceptance and current delivery for the incident recovery admission.</summary>
internal static class CheckoutIncidentAcceptanceRecovery
{
    internal const string Evidence =
        "Restored the earlier acceptance after the 2026-12-22 server checkout damage was repaired.";

    internal static string? CurrentDeliverySha(TaskInfo job)
        => AcceptedIntegrationPublishedDeliveryGuard.CurrentDeliverySha(job, includeCompletionClaim: false)
            ?? job.Commits.Where(TaskCommitSupersession.IsEffectiveDelivery)
                .OrderBy(commit => commit.DeliveryGeneration ?? 0).ThenBy(commit => commit.At)
                .Select(commit => commit.ResultSha ?? commit.Sha)
                .LastOrDefault();

    internal static TaskCompletionClaim? ReadClaim(TaskInfo job, TimelineLog timeline, string branch)
    {
        if (!MonolithTransitionAdapter.IsCheckoutIncidentCandidate(job.ProjectName, job.State)) return null;
        var history = timeline.ReadLaneHistory(job.FolderPath)
            .Where(item => item.Kind == TimelineEventKinds.LaneChanged).TakeLast(2).ToArray();
        if (history.Length < 2) return null;
        var subject = TaskIntegrationStatusService.CurrentReviewSubject(job);
        var acceptance = history[0];
        var facts = new CheckoutIncidentRecoveryFacts(job.ProjectName, job.State,
            LaneChange(history[1]), LaneChange(acceptance), subject?.CompletedAtUtc.UtcDateTime);
        if (!MonolithTransitionAdapter.MatchesCheckoutIncident(facts)) return null;

        var delivery = CurrentDeliverySha(job);
        if (!ReviewSubjectStore.IsValidResultSha(delivery)) return null;
        var record = job.IntegrationRecords.LastOrDefault(item =>
            string.Equals(item.SourceSha, delivery, StringComparison.OrdinalIgnoreCase)
            && item.AcceptedAtUtc is { } acceptedAt && acceptedAt <= history[1].Ts);
        var latestCommit = job.Commits.Where(TaskCommitSupersession.IsEffectiveDelivery)
            .OrderBy(commit => commit.DeliveryGeneration ?? 0).ThenBy(commit => commit.At).LastOrDefault();
        return new TaskCompletionClaim
        {
            Basis = CompletionClaimBases.IntegratedDelivery,
            Evidence = Evidence,
            Actor = record?.Actor ?? acceptance.Actor,
            RecordedAtUtc = record?.AcceptedAtUtc ?? acceptance.Ts,
            CommitSha = delivery,
            ResultSha = delivery,
            DeliveryEpoch = subject?.RunAttemptId ?? latestCommit?.RunAttemptId
                ?? latestCommit?.DeliveryGeneration?.ToString() ?? latestCommit?.Sha
                ?? record?.DeliveryEpoch ?? delivery,
            IntegrationBranch = branch,
        };
    }

    private static CheckoutIncidentLaneChange LaneChange(TimelineEvent item) => new(
        item.Actor, item.Details?.GetValueOrDefault("from"), item.Details?.GetValueOrDefault("to"),
        item.Details?.GetValueOrDefault(LaneChangeCauses.DetailKey),
        item.Details?.GetValueOrDefault("reason"), item.Ts.ToUniversalTime());
}
