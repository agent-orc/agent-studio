using AgentStudio.Runner;
using AgentStudio.Watcher;

namespace AgentStudio.Security;

internal sealed class WorkloadKeyRotation(WorkloadIdentityOptions options, FileWorkloadSigner signer,
    WatcherActivityProjector activity, OrchestratorLog feed, TimeProvider clock, ILogger<WorkloadKeyRotation> logger)
    : BackgroundService
{
    internal const string InlineRefreshTopic = "workload-identity-inline-jwks-refresh";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Issuer is null) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5), clock);
        var unavailable = false;
        do
        {
            try
            {
                PublishInlineRefreshNotices();
                unavailable = false;
            }
            catch (Exception exception) when (WorkloadIdentityUnavailableException.IsExpected(exception))
            {
                if (!unavailable) logger.LogWarning("Workload identity signing keys or their publication directory are unavailable.");
                unavailable = true;
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal void PublishInlineRefreshNotices()
    {
        var pending = signer.PendingInlineRefreshes();
        var path = activity.WorkspaceWatchPath();
        if (path is null) return;
        foreach (var kid in pending)
        {
            var reason = $"Staged signing key {kid}.";
            if (!feed.Append(path, new OrchestratorLogEntry
                {
                    Ts = clock.GetUtcNow().UtcDateTime,
                    Kind = OrchestratorLogKinds.Alert,
                    Topic = InlineRefreshTopic,
                    Summary = "Owner: Studio staged a workload signing key. Export the current JWKS and upload it to targets configured with inline keys before the new key starts signing.",
                    Reasoning = reason
                }, entry => entry.Topic == InlineRefreshTopic && entry.Reasoning == reason))
                return;
            signer.AcknowledgeInlineRefresh(kid);
        }
    }
}
