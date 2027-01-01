using System.Net.Http.Json;
using AgentStudio.Cli;
using AgentStudio.Security;
using AgentStudio.TaskServer;

namespace AgentStudio.Host;

/// <summary>
/// AGT-5789: copies Studio's codex-runs-per-sign-in policy (<see cref="ModelSelectionPolicyStore"/>)
/// into the standalone Task Server's claim-plane cache, since that process has no access to Studio's
/// model-selection policy store. Runs on a short interval and is also triggered immediately after a
/// successful <c>PUT /api/cli/quota/codex-runs-per-sign-in</c>, so the versioned claim plane
/// (<c>/api/v1/runners/{id}/claims</c>) reflects a change without waiting for the next interval.
/// </summary>
public sealed class CodexRunsPerSignInSyncService(
    IConfiguration configuration, IHttpClientFactory clients, ModelSelectionPolicyStore policy,
    ILogger<CodexRunsPerSignInSyncService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (SecurityProfiles.IsLocal(configuration) || !TaskServerPlaneProxy.IsConfigured(configuration)) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            await PushOnceAsync(stoppingToken);
            try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }

    /// <summary>Best-effort: a failed push leaves the Task Server cache stale (degrading to "no
    /// choice" there once it empties) rather than failing the caller's own request.</summary>
    public async Task PushOnceAsync(CancellationToken ct)
    {
        if (!TaskServerPlaneProxy.IsConfigured(configuration)) return;
        try
        {
            var setting = policy.Get().CodexRunsPerSignIn;
            var client = clients.CreateClient(TaskServerPlaneProxy.ClientName);
            await client.PutAsJsonAsync("/api/v1/codex-runs-per-sign-in-cache",
                new CodexRunsPerSignInCacheUpdateRequest(setting.Limit, setting.HostOverrides), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception exception)
        {
            logger.LogWarning("Codex-runs-per-sign-in sync failed: {ErrorType}", exception.GetType().Name);
        }
    }
}
