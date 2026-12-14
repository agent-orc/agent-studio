using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Host;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.DecisionRecords;

internal sealed record DecisionMakingCost(ModelCallTotals Total, IReadOnlyList<ModelCallGroup> ByDecider);
internal sealed record DecisionCardWait(string Card, string Link, long Milliseconds, bool Held);
internal sealed record DecisionWaitingCost(int AffectedCards, long TotalMilliseconds, IReadOnlyList<DecisionCardWait> Cards);
internal sealed record DecisionConsequence(string Kind, string Id, string Link, ModelCallTotals Usage);
internal sealed record DecisionConsequencesCost(ModelCallTotals Total, IReadOnlyList<DecisionConsequence> Items);
internal sealed record DecisionCardAftermath(string Card, string Link, string? ReviewOutcome, DateTime? ReviewedAt,
    IReadOnlyList<string> LinkedBugs);
internal sealed record StudioDecisionCost(string DecisionId, bool LedgerAvailable, DecisionMakingCost Making,
    DecisionWaitingCost Waiting, DecisionConsequencesCost Consequences, IReadOnlyList<DecisionCardAftermath> Aftermath);

internal sealed class StudioDecisionCostService(TaskScannerService scanner, TimelineLog timeline,
    ProjectRegistry projects, WorkspaceRegistry workspaces, DeployStore deploys, TimeProvider clock,
    ReviewProjectionService reviews,
    IConfiguration configuration, IHttpClientFactory clients, ILogger<StudioDecisionCostService> logger)
{
    private static readonly ModelCallTotals Zero = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null);

    private sealed record Target(string Project, DecisionCostLedgerTarget Query, string Link);

    internal async Task<StudioDecisionCost?> ReadAsync(StudioDecisionRecord decision, Func<string?, bool> canRead,
        CancellationToken ct) =>
        (await ReadManyAsync([decision], canRead, ct))?.GetValueOrDefault(decision.Id);

    /// <summary>
    /// Costs of several decisions from one pass over the cards and their timelines (AGT-4965
    /// reads every decision of a team version). Null when the ledger could not be read.
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, StudioDecisionCost>?> ReadManyAsync(
        IReadOnlyList<StudioDecisionRecord> decisions, Func<string?, bool> canRead, CancellationToken ct)
    {
        var byDecision = decisions.DistinctBy(decision => decision.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(decision => decision.Id, decision => new Collected(decision), StringComparer.OrdinalIgnoreCase);
        if (byDecision.Count == 0) return new Dictionary<string, StudioDecisionCost>();
        var visible = projects.List().Where(project => canRead(project.Id)).ToArray();
        var byId = visible.ToDictionary(project => project.Id, StringComparer.OrdinalIgnoreCase);
        var now = clock.GetUtcNow().UtcDateTime;
        var visibleCards = scanner.ScanAllJobsWithArchive().Where(card => card.Key is not null)
            .Select(card => (Card: card, Project: projects.FindByStorageLocation(card.WatchPath)?.Id ?? card.ProjectName))
            .Where(item => canRead(item.Project)).ToArray();
        var bugs = visibleCards.Where(item => item.Card.TaskType == TaskTypes.Bug)
            .Select(item => item.Card.Key!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reverseBugLinks = visibleCards.Where(item => item.Card.TaskType == TaskTypes.Bug)
            .SelectMany(item => item.Card.References.Enumerate().Select(edge => (edge.Target, Bug: item.Card.Key!)))
            .ToLookup(item => item.Target, item => item.Bug, StringComparer.OrdinalIgnoreCase);
        bool Named(string? value) => value is not null && byDecision.ContainsKey(value);
        foreach (var (card, projectId) in visibleCards)
        {
            ct.ThrowIfCancellationRequested();
            var key = card.Key!;
            var link = $"#/tasks/{Uri.EscapeDataString(key)}";
            var triggeredBy = TaskJsonFile.TryReadStringField(card.FolderPath, "triggeredBy", logger, out var trigger)
                ? trigger : null;
            var events = timeline.ReadHistory(card.FolderPath, row =>
                Named(row.Details?.GetValueOrDefault("triggeredBy")) || Named(row.Details?.GetValueOrDefault("decisionId")))
                .ToArray();
            var pendingRounds = new[] { "pending-intent.json", "pending-intent.consumed.json" }
                .Select(name => TaskMutationService.ReadDecisionRound(Path.Combine(card.FolderPath, name)))
                .Where(round => round is not null).Select(round => round!.Value).ToArray();
            foreach (var collected in byDecision.Values)
            {
                var decision = collected.Decision;
                var triggeredCard = SameDecision(triggeredBy, decision.Id);
                if (triggeredCard)
                    collected.Targets.Add(new(projectId, new("card", key, key), link));
                var decisionEvents = events.Where(row =>
                    SameDecision(row.Details?.GetValueOrDefault("triggeredBy"), decision.Id) ||
                    SameDecision(row.Details?.GetValueOrDefault("decisionId"), decision.Id)).ToArray();
                var decisionCard = decision.Places.CardKeys.Contains(key, StringComparer.OrdinalIgnoreCase);
                var hold = decisionCard
                    ? decision.Timeline.FirstOrDefault(step => step.BriefHold is not null) : null;
                DecisionCardWait? waiting;
                if (hold is null)
                    waiting = ReadWait(key, link, decisionEvents, now);
                else
                {
                    var settled = decision.Timeline.SkipWhile(step => step != hold).Skip(1)
                        .FirstOrDefault(step => !step.IsAdvisory && step.Status == StudioDecisionStatuses.Decided);
                    var elapsed = (long)((settled?.AtUtc ?? now) - hold.AtUtc).TotalMilliseconds;
                    waiting = new(key, link, Math.Max(0, elapsed), settled is null);
                }
                if (waiting is not null) collected.Cards.Add(waiting);
                var rounds = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var row in decisionEvents)
                    if (SameDecision(row.Details?.GetValueOrDefault("triggeredBy"), decision.Id) &&
                        row.Details?.GetValueOrDefault("intentId") is { Length: > 0 } roundId)
                    {
                        var run = row.Kind == TimelineEventKinds.FollowUpSuperseded ? null
                            : row.Details.GetValueOrDefault("ledgerRun") ?? row.RunId;
                        if (run is not null || !rounds.ContainsKey(roundId)) rounds[roundId] = run;
                    }
                foreach (var pending in pendingRounds.Where(pending => SameDecision(pending.TriggeredBy, decision.Id)))
                    rounds.TryAdd(pending.Id, null);
                foreach (var (id, run) in rounds)
                    collected.Targets.Add(new(projectId, new("round", id, key, run), link + "?view=timeline:protocol"));

                if (triggeredCard || waiting is not null || rounds.Count > 0 || decisionCard)
                {
                    var review = reviews.Read(card);
                    var linkedBugs = card.References.Enumerate().Select(edge => edge.Target).Where(bugs.Contains)
                        .Concat(reverseBugLinks[key]).Distinct(StringComparer.OrdinalIgnoreCase)
                        .Order(StringComparer.OrdinalIgnoreCase).ToArray();
                    var reviewedAfter = review.LatestReceivedAt >= decision.Timeline[0].AtUtc;
                    collected.Aftermath.Add(new(key, link, reviewedAfter ? review.LatestOutcome : null,
                        reviewedAfter ? review.LatestReceivedAt : null, linkedBugs));
                }
            }
        }
        foreach (var project in visible)
        {
            var runs = new[] { project.Id, project.DisplayName, project.ShortCode }
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .SelectMany(reference => deploys.ReadDeployments(reference).Select(run => (reference, run)))
                .Where(entry => Named(entry.run.TriggeredBy))
                .DistinctBy(entry => entry.run.Id);
            foreach (var (reference, run) in runs)
                byDecision[run.TriggeredBy!].Targets.Add(new(project.Id, new("deploy", run.Id, Run: run.JobId ?? run.Id),
                    $"/api/projects/{Uri.EscapeDataString(reference)}/deploy/deployments/{Uri.EscapeDataString(run.Id)}"));
        }

        var clientName = TaskServerPlaneProxy.ModelCallLedgerClient(configuration);
        var result = new Dictionary<string, StudioDecisionCost>(StringComparer.OrdinalIgnoreCase);
        using var client = clientName is null ? null : clients.CreateClient(clientName);
        foreach (var collected in byDecision.Values)
        {
            var decision = collected.Decision;
            var targets = collected.Targets;
            var byDecider = new Dictionary<string, ModelCallTotals>(StringComparer.Ordinal);
            var byTarget = new Dictionary<(string Project, string Key), ModelCallTotals>();
            var consequences = Zero;
            if (client is not null)
            {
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
            }

            async Task ReadLedgerAsync(string scope, string project, DecisionCostLedgerTarget[] query)
            {
                using var response = await client!.PostAsJsonAsync("/api/v1/model-calls/decision-cost" + scope,
                    new DecisionCostLedgerRequest(decision.Id, query), ct);
                response.EnsureSuccessStatusCode();
                var ledger = await response.Content.ReadFromJsonAsync<DecisionCostLedgerResult>(ct)
                    ?? throw new JsonException("The ledger did not return decision costs.");
                foreach (var group in ledger.ByDecider)
                    byDecider[group.Key] = ModelCallTotals.Add(byDecider.GetValueOrDefault(group.Key, Zero), group.Totals);
                foreach (var group in ledger.ByTarget)
                    byTarget[(project, group.Key)] = group.Totals;
                consequences = ModelCallTotals.Add(consequences, ledger.Consequences);
            }

            var cards = collected.Cards;
            result[decision.Id] = new(decision.Id, clientName is not null,
                new(byDecider.Values.Aggregate(Zero, ModelCallTotals.Add),
                    byDecider.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new ModelCallGroup(pair.Key, pair.Value)).ToArray()),
                new(cards.Count, cards.Sum(card => card.Milliseconds), cards.OrderBy(card => card.Card, StringComparer.Ordinal).ToArray()),
                new(consequences, targets.Distinct().OrderBy(target => target.Query.Kind, StringComparer.Ordinal)
                    .ThenBy(target => target.Query.Id, StringComparer.Ordinal).Select(target => new DecisionConsequence(
                        target.Query.Kind, target.Query.Id, target.Link,
                        byTarget.GetValueOrDefault((target.Project, $"{target.Query.Kind}:{target.Query.Id}"), Zero))).ToArray()),
                collected.Aftermath.OrderBy(item => item.Card, StringComparer.OrdinalIgnoreCase).ToArray());
        }
        return result;
    }

    private sealed class Collected(StudioDecisionRecord decision)
    {
        internal StudioDecisionRecord Decision { get; } = decision;
        internal List<DecisionCardWait> Cards { get; } = [];
        internal List<Target> Targets { get; } = [];
        internal List<DecisionCardAftermath> Aftermath { get; } = [];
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
