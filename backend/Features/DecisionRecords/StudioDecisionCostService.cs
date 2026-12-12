using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Host;
using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.DecisionRecords;

internal sealed record DecisionMakingCost(ModelCallTotals Total, IReadOnlyList<ModelCallGroup> ByDecider);
internal sealed record DecisionCardWait(string Card, string Link, long Milliseconds, bool Held);
internal sealed record DecisionWaitingCost(int AffectedCards, long TotalMilliseconds, IReadOnlyList<DecisionCardWait> Cards);
internal sealed record DecisionConsequence(string Kind, string Id, string Link, ModelCallTotals Usage);
internal sealed record DecisionConsequencesCost(ModelCallTotals Total, IReadOnlyList<DecisionConsequence> Items);
internal sealed record StudioDecisionCost(string DecisionId, bool LedgerAvailable, DecisionMakingCost Making,
    DecisionWaitingCost Waiting, DecisionConsequencesCost Consequences);

internal sealed class StudioDecisionCostService(TaskScannerService scanner, TimelineLog timeline,
    ProjectRegistry projects, WorkspaceRegistry workspaces, DeployStore deploys, TimeProvider clock,
    IConfiguration configuration, IHttpClientFactory clients, ILogger<StudioDecisionCostService> logger)
{
    private static readonly ModelCallTotals Zero = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null);

    private sealed record Target(string Project, DecisionCostLedgerTarget Query, string Link);

    internal async Task<StudioDecisionCost?> ReadAsync(StudioDecisionRecord decision, Func<string?, bool> canRead,
        CancellationToken ct)
    {
        var cards = new List<DecisionCardWait>();
        var targets = new List<Target>();
        var visible = projects.List().Where(project => canRead(project.Id)).ToArray();
        var byId = visible.ToDictionary(project => project.Id, StringComparer.OrdinalIgnoreCase);
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var card in scanner.ScanAllJobsWithArchive())
        {
            ct.ThrowIfCancellationRequested();
            var project = projects.FindByStorageLocation(card.WatchPath);
            var projectId = project?.Id ?? card.ProjectName;
            if (!canRead(projectId) || card.Key is not { } key) continue;
            var link = $"#/tasks/{Uri.EscapeDataString(key)}";
            if (TaskJsonFile.TryReadStringField(card.FolderPath, "triggeredBy", logger, out var triggeredBy) &&
                SameDecision(triggeredBy, decision.Id))
                targets.Add(new(projectId, new("card", key, key), link));

            var events = timeline.ReadHistory(card.FolderPath, row =>
                SameDecision(row.Details?.GetValueOrDefault("triggeredBy"), decision.Id) ||
                SameDecision(row.Details?.GetValueOrDefault("decisionId"), decision.Id));
            var hold = decision.Places.CardKeys.Contains(key, StringComparer.OrdinalIgnoreCase)
                ? decision.Timeline.FirstOrDefault(step => step.BriefHold is not null) : null;
            if (hold is not null)
            {
                var settled = decision.Timeline.SkipWhile(step => step != hold).Skip(1)
                    .FirstOrDefault(step => !step.IsAdvisory && step.Status == StudioDecisionStatuses.Decided);
                var elapsed = (long)((settled?.AtUtc ?? now) - hold.AtUtc).TotalMilliseconds;
                cards.Add(new(key, link, Math.Max(0, elapsed), settled is null));
            }
            else if (ReadWait(key, link, events, now) is { } waiting) cards.Add(waiting);
            var rounds = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var row in events)
                if (SameDecision(row.Details?.GetValueOrDefault("triggeredBy"), decision.Id) &&
                    row.Details?.GetValueOrDefault("intentId") is { Length: > 0 } roundId)
                {
                    var run = row.Kind == TimelineEventKinds.FollowUpSuperseded ? null
                        : row.Details.GetValueOrDefault("ledgerRun") ?? row.RunId;
                    if (run is not null || !rounds.ContainsKey(roundId)) rounds[roundId] = run;
                }
            foreach (var name in new[] { "pending-intent.json", "pending-intent.consumed.json" })
                if (TaskMutationService.ReadDecisionRound(Path.Combine(card.FolderPath, name)) is { } pending &&
                    SameDecision(pending.TriggeredBy, decision.Id))
                    rounds.TryAdd(pending.Id, null);
            foreach (var (id, run) in rounds)
                targets.Add(new(projectId, new("round", id, key, run), link + "?view=timeline:protocol"));
        }
        foreach (var project in visible)
        {
            var runs = new[] { project.Id, project.DisplayName, project.ShortCode }
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .SelectMany(reference => deploys.ReadDeployments(reference).Select(run => (reference, run)))
                .Where(entry => SameDecision(entry.run.TriggeredBy, decision.Id))
                .DistinctBy(entry => entry.run.Id);
            foreach (var (reference, run) in runs)
                targets.Add(new(project.Id, new("deploy", run.Id, Run: run.JobId ?? run.Id),
                    $"/api/projects/{Uri.EscapeDataString(reference)}/deploy/deployments/{Uri.EscapeDataString(run.Id)}"));
        }

        var byDecider = new Dictionary<string, ModelCallTotals>(StringComparer.Ordinal);
        var byTarget = new Dictionary<(string Project, string Key), ModelCallTotals>();
        var consequences = Zero;
        var clientName = TaskServerPlaneProxy.ModelCallLedgerClient(configuration);
        if (clientName is not null)
        {
            using var client = clients.CreateClient(clientName);
            try
            {
                var requests = targets.GroupBy(target => target.Project, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Select(target => target.Query).Distinct().ToArray(),
                        StringComparer.OrdinalIgnoreCase);
                if (decision.Project is { } projectId) requests.TryAdd(projectId, []);
                foreach (var (project, query) in requests)
                    if (byId.ContainsKey(project))
                        await ReadLedgerAsync($"?project={Uri.EscapeDataString(project)}", project, query);
                if (decision.Project is null)
                {
                    await ReadLedgerAsync("", "", []);
                    foreach (var workspace in workspaces.List())
                        await ReadLedgerAsync($"?workspace={Uri.EscapeDataString(workspace.Id)}", "", []);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Decision cost ledger read failed for {DecisionId}", decision.Id);
                return null;
            }

            async Task ReadLedgerAsync(string scope, string project, DecisionCostLedgerTarget[] query)
            {
                using var response = await client.PostAsJsonAsync("/api/v1/model-calls/decision-cost" + scope,
                    new DecisionCostLedgerRequest(decision.Id, query), ct);
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<DecisionCostLedgerResult>(ct)
                    ?? throw new JsonException("The ledger did not return decision costs.");
                foreach (var group in result.ByDecider)
                    byDecider[group.Key] = ModelCallTotals.Add(byDecider.GetValueOrDefault(group.Key, Zero), group.Totals);
                foreach (var group in result.ByTarget)
                    byTarget[(project, group.Key)] = group.Totals;
                consequences = ModelCallTotals.Add(consequences, result.Consequences);
            }
        }

        return new(decision.Id, clientName is not null,
            new(byDecider.Values.Aggregate(Zero, ModelCallTotals.Add),
                byDecider.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new ModelCallGroup(pair.Key, pair.Value)).ToArray()),
            new(cards.Count, cards.Sum(card => card.Milliseconds), cards.OrderBy(card => card.Card, StringComparer.Ordinal).ToArray()),
            new(consequences, targets.Distinct().OrderBy(target => target.Query.Kind, StringComparer.Ordinal)
                .ThenBy(target => target.Query.Id, StringComparer.Ordinal).Select(target => new DecisionConsequence(
                    target.Query.Kind, target.Query.Id, target.Link,
                    byTarget.GetValueOrDefault((target.Project, $"{target.Query.Kind}:{target.Query.Id}"), Zero))).ToArray()));
    }

    private static bool SameDecision(string? value, string id) => string.Equals(value, id, StringComparison.OrdinalIgnoreCase);

    internal static DecisionCardWait? ReadWait(string key, string link, IEnumerable<TimelineEvent> events, DateTime now)
    {
        DateTime? start = null;
        long elapsed = 0;
        var affected = false;
        foreach (var row in events.OrderBy(row => row.Ts))
        {
            if (row.Kind == TimelineEventKinds.BriefCheckFindings)
            {
                start ??= row.Ts;
                affected = true;
            }
            else if (start is { } heldSince && row.Kind is TimelineEventKinds.BriefCheckReleased
                or TimelineEventKinds.BriefCheckPassed or TimelineEventKinds.BriefCheckSkipped
                or TimelineEventKinds.BriefCheckUnavailable)
            {
                elapsed += (row.Ts - heldSince).Ticks / TimeSpan.TicksPerMillisecond;
                start = null;
            }
        }
        if (start is { } openSince)
            elapsed += Math.Max(0, (now - openSince).Ticks / TimeSpan.TicksPerMillisecond);
        return affected ? new(key, link, elapsed, start is not null) : null;
    }
}
