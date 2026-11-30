using AgentStudio.Deploy;
using AgentStudio.Host;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Pipeline;

public sealed partial class PipelineHealthService
{
    private async Task ImportResultPushesAsync(string project, string watchPath, CancellationToken ct)
    {
        if (_resultPushes is null || _httpClients is null || _configuration is null
            || !TaskServerPlaneProxy.IsConfigured(_configuration))
            return;

        try
        {
            using var client = _httpClients.CreateClient(TaskServerPlaneProxy.ClientName);
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            var requestToken = requestTimeout.Token;
            var after = _resultPushes.Cursor(watchPath);
            var url = $"/api/v1/studio/projects/{Uri.EscapeDataString(project)}/result-push-events?after={after}";
            using var response = await client.GetAsync(url, requestToken);
            // The runner event is safe to journal while the Task Server is still on an older release.
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return;
            response.EnsureSuccessStatusCode();
            var events = await response.Content.ReadFromJsonAsync<ProjectResultPushEvent[]>(cancellationToken: requestToken) ?? [];
            foreach (var entry in events)
                _resultPushes.Record(watchPath, entry.TaskKey, entry.Receipt, entry.Cursor);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not import result push receipts for {Project}", project);
        }
    }

    private IEnumerable<PipelineHealthAlert> ResultPushAlerts(string project, string watchPath) =>
        ResultPushEntries(project, watchPath)
            .Where(entry => entry.Kind == OrchestratorLogKinds.Alert)
            .Select(entry => new PipelineHealthAlert(entry.Topic, "high", entry.Summary,
                entry.Reasoning!, entry.Ts, entry.JobId, entry.ResultPush?.Repository, entry.ResultPush,
                entry.ResultPush is null ? null : entry.ReceiptId));

    internal IEnumerable<OrchestratorLogEntry> ResultPushEntries(string project, string watchPath)
    {
        if (_resultPushes is null) yield break;
        var projection = _resultPushes.Project(watchPath);
        if (projection.Deliveries.Count == 0) yield break;

        var deployments = ReadDeploymentContext(project);
        foreach (var delivery in projection.Deliveries)
        {
            var receipt = delivery.Receipt;
            var summary = delivery.IsOpen
                ? receipt.Custody == ResultPushCustody.LocalWorktreeRetained
                    ? $"Unsecured result delivery for {delivery.TaskKey}"
                    : $"Result ref rejected for {delivery.TaskKey}"
                : $"Result delivery finding resolved for {delivery.TaskKey}";
            var custody = receipt.Custody == ResultPushCustody.LocalWorktreeRetained
                ? "Local worktree retained." : "Salvage verified on the remote.";
            var detail = $"Attempt {receipt.AttemptId} could not publish {receipt.Ref} at {receipt.LocalSha} "
                + $"to {receipt.Remote}. Refusal {receipt.Refusal}, exit {receipt.ExitCode}, "
                + $"{receipt.Retries} retries. {custody}";
            yield return new OrchestratorLogEntry
            {
                Ts = delivery.ResolvedAtUtc ?? receipt.AtUtc,
                Kind = delivery.IsOpen ? OrchestratorLogKinds.Alert : OrchestratorLogKinds.Observation,
                Topic = ResultPushJournal.DeliveryKind,
                Summary = summary,
                Reasoning = $"{detail} {DeploymentContext(deployments, receipt.AtUtc)} {delivery.Resolution}".Trim(),
                JobId = delivery.TaskKey,
                ReceiptId = delivery.Id,
                ResultPush = receipt,
            };
        }

        foreach (var incident in projection.Incidents)
        {
            var pending = incident.Deliveries.Where(delivery => delivery.IsOpen).ToArray();
            var cards = (pending.Length == 0 ? incident.Deliveries : pending.AsEnumerable())
                .Select(delivery => delivery.TaskKey).Distinct(StringComparer.OrdinalIgnoreCase);
            var count = incident.Deliveries.Select(delivery => delivery.Receipt.AttemptId)
                .Distinct(StringComparer.Ordinal).Count();
            yield return new OrchestratorLogEntry
            {
                Ts = incident.ClosedAtUtc ?? incident.OpenedAtUtc,
                Kind = pending.Length == 0 ? OrchestratorLogKinds.Observation : OrchestratorLogKinds.Alert,
                Topic = ResultPushJournal.IncidentKind,
                Summary = pending.Length == 0 ? "Repository result push incident resolved" : "Repository result push incident",
                Reasoning = $"{incident.Repository} via {incident.Remote}. "
                    + $"{count} affected attempts, {pending.Length} unresolved deliveries. "
                    + $"Cards {string.Join(", ", cards)}. {DeploymentContext(deployments, incident.OpenedAtUtc)}".TrimEnd(),
                IncidentId = incident.Id,
            };
        }
    }

    private IReadOnlyList<DeploymentRecord> ReadDeploymentContext(string project)
    {
        if (_deployments is null || string.IsNullOrWhiteSpace(_configuration?["TaskRepository"])) return [];
        try
        {
            return _deployments.ReadDeployments(project)
                .Where(run => run.State == DeploymentStates.Succeeded && run.FinishedAtUtc is not null)
                .OrderByDescending(run => run.FinishedAtUtc).ToArray();
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "Could not read deployment context for {Project}", project);
            return [];
        }
    }

    private static string DeploymentContext(IReadOnlyList<DeploymentRecord> runs, DateTime atUtc) =>
        runs.FirstOrDefault(run => run.FinishedAtUtc <= atUtc) is { } run
            ? $"Deployment context {run.JobId ?? run.Id}, release {run.ReleaseId}, finished {run.FinishedAtUtc:O}."
            : "";
}
