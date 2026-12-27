using AgentStudio.Dispatch;
using AgentStudio.ModelRouting;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Cli;

public sealed record CardMoveRequest(string CardKey, string Project, string TargetCli, string Model,
    string ThinkingLevel, DateTime Until, int? EndsAtUsedPct, string RoundId, string DecisionRecordId, string Reason);
public sealed record CardMoveResponse(CardMove? Move, string? Reason);

public sealed class CardMoveService(CardMoveStore store, TaskScannerService scanner, TimelineLog timeline,
    AttemptAuthorityService authority, PickupLockFile pickup, QuotaService quota, CliQuotaCapsService caps,
    ModelSelectionPolicyStore selectionPolicy, CliQuotaFallbackService fallback, ModelRoutingPolicyRegistry routing,
    V1ReviewExecutorRegistry hosts, ProviderFitRegistry fitRegistry, DispatchStore dispatch,
    RemoteDispatchRejectionStore rejections, TimeProvider clock,
    LaneMutexRegistry? lanes = null, QuotaHistoryStore? history = null)
{
    /// <summary>The route-move budget of one round (QD-D2 option B).</summary>
    internal const int MaxMoves = 10;
    private readonly object _receiptGate = new();

    private TaskInfo? Find(string project, string key) => scanner.GetWatchPaths()
        .Where(path => path.Name.Equals(project, StringComparison.OrdinalIgnoreCase))
        .Select(path => scanner.FindJob(key, path.Path)).FirstOrDefault(card => card is not null);

    private DistributionCard CardFacts(TaskInfo card, bool claimed, IReadOnlyList<DistributionEquivalent> equivalents,
        DistributionRoute source)
    {
        var key = card.Key ?? card.TaskKey;
        var fit = equivalents.Count == 0 ? new ProviderFitResult(key, "either", [], "", []) :
            MonolithTransitionAdapter.ProviderFit(fitRegistry.Table, key,
                TaskScopePrediction.Predict(card).PredictedScope.Concat(card.CitedPaths).Distinct().ToArray(),
                TouchForecast.ForDecision(dispatch.Read(card.ProjectName, card.TaskKey)), card.Mode, card.Title);
        return new(key, card.State, claimed || pickup.HasLiveOwner(card.FolderPath) || card.Phase is LifecyclePhases.ExecutionRunning or LifecyclePhases.ExecutionStalled or LifecyclePhases.IntakeRunning or LifecyclePhases.PostProcessingRunning, source,
            card.PinMode == "hard" ? SelectionPinMode.Hard : SelectionPinMode.Preference,
            timeline.ReadHistory(card.FolderPath, e => e.Kind == TimelineEventKinds.RouteChanged).LastOrDefault()?.Actor,
            fit, equivalents, card.EnteredLaneAt, OwnerOrderPinned: card.Order != DispatchReadyCard.UnpinnedOrder,
            Urgent: card.Tags.Contains("urgent", StringComparer.OrdinalIgnoreCase),
            Continuation: CodingSelectionCalls.ContinuationFor(card) is not null);
    }

    /// <summary>
    /// The distribution facts of one Ready card for a round (AGT-5246): its stored route and the
    /// published equivalent on every other provider.
    /// </summary>
    internal DistributionCard RoundCard(TaskInfo card)
    {
        var from = StoredRoute(card);
        var options = CliTypes.All.Where(cli => !string.Equals(cli, from.CliType, StringComparison.OrdinalIgnoreCase))
            .Select(cli => Equivalent(from, cli, CapabilityProtocol.CodingExecutor)).ToArray();
        var source = options.Select(option => option.Source).OfType<DistributionRoute>().FirstOrDefault()
            ?? new(from, null, 0, 0, "", null);
        return CardFacts(card, false, options.Select(option => option.Equivalent).OfType<DistributionEquivalent>().ToArray(), source);
    }

    /// <summary>The distribution facts of one review step route of a project for a round (AGT-5246).</summary>
    internal DistributionReviewStep RoundStep(string project, string pipelineType, string stepId, SelectionRoute route, bool hardPin)
    {
        var options = CliTypes.All.Where(cli => !string.Equals(cli, route.CliType, StringComparison.OrdinalIgnoreCase))
            .Select(cli => Equivalent(route, cli, CapabilityProtocol.ReviewExecutor)).ToArray();
        var source = options.Select(option => option.Source).OfType<DistributionRoute>().FirstOrDefault()
            ?? new(route, null, 0, 0, "", null);
        return new(project, pipelineType, stepId, source, hardPin ? SelectionPinMode.Hard : SelectionPinMode.Preference,
            options.Select(option => option.Equivalent).OfType<DistributionEquivalent>().ToArray());
    }

    /// <summary>
    /// The source route and its published equivalent on <paramref name="targetCli"/>, with whether a fresh
    /// host of <paramref name="executor"/> accepts the target model.
    /// </summary>
    private (DistributionRoute? Source, DistributionEquivalent? Equivalent) Equivalent(SelectionRoute from, string targetCli,
        string executor)
    {
        var pair = fallback.RoutingFacts().Equivalence?.TryGetRoute(from.CliType, from.Model, from.ThinkingLevel, targetCli);
        var source = Resolve(from, pair?.CapabilityClass ?? "", pair is null ? null : pair.FromInputPerMTok + pair.FromOutputPerMTok);
        if (pair is null) return (source, null);
        var target = new SelectionRoute(targetCli, pair.ToModel, pair.ToThinkingLevel);
        var destination = Resolve(target, pair.CapabilityClass, pair.ToInputPerMTok + pair.ToOutputPerMTok);
        return (source, destination is null ? null : new DistributionEquivalent(destination, hosts.ListCapabilitySnapshots().Any(host =>
                hosts.EvaluateCodingAdmission(host.RunnerId, host.InstanceId, [executor]).Eligible
                && hosts.ModelAdmission(host.RunnerId, host.InstanceId, target.CliType, target.Model) == ModelAcceptanceAdmission.Accepted),
            Metered: !ProviderPreferencePolicy.Providers.Contains(target.CliType)));
    }

    private static SelectionRoute StoredRoute(TaskInfo card) => new(card.CliType ?? CliTypes.Claude,
        ModelMetadataRegistry.NormalizeForCli(card.CliType ?? CliTypes.Claude, card.Model),
        ModelMetadataRegistry.ResolveThinkingLevel(card.CliType ?? CliTypes.Claude, card.Model, card.ThinkingLevel));

    private DistributionRoute? Resolve(SelectionRoute route, string capability, decimal? price)
    {
        var vendorKey = route.CliType == CliTypes.Claude ? "anthropic" : "openai";
        // Older generations count as their current family, so a card still stored on
        // Sonnet 5.5 resolves to the tier that now names Sonnet 5.6.
        static string Family(string? model) => ModelSelectionPlanner.NormalizeModelForFloor(ModelMetadataRegistry.NormalizeId(model));
        var tier = routing.Policy.Tiers.OrderByDescending(t => t.Rank).FirstOrDefault(t =>
            Family(t.VendorOverrides.TryGetValue(vendorKey, out var vendor) ? vendor.Model : t.Model) == Family(route.Model) &&
            (t.VendorOverrides.TryGetValue(vendorKey, out vendor) ? vendor.ThinkingLevel : t.ThinkingLevel) == route.ThinkingLevel);
        var thinking = Array.IndexOf(new[] { "minimal", "low", "medium", "high", "xhigh", "max", "ultra" }, route.ThinkingLevel);
        return tier is null || thinking < 0 ? null : new(route, quota.GetRoutingEvidence(route.CliType).Snapshot?.SubscriptionKey,
            tier.Rank, thinking, capability, price);
    }

    public CardMoveResponse Apply(CardMoveRequest request, string actor)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (request is null || string.IsNullOrWhiteSpace(request.Project) || string.IsNullOrWhiteSpace(request.CardKey)
            || string.IsNullOrWhiteSpace(request.Reason) || string.IsNullOrWhiteSpace(request.RoundId)
            || string.IsNullOrWhiteSpace(request.DecisionRecordId) || string.IsNullOrWhiteSpace(request.Model)
            || string.IsNullOrWhiteSpace(request.ThinkingLevel) || request.Until <= now
            || request.EndsAtUsedPct is < 1 or > 100 || !CliTypes.IsValid(request.TargetCli))
            return new(null, "invalid-move");
        var known = Find(request.Project, request.CardKey);
        if (known is null) return new(null, "card-not-found");
        using var lane = (lanes ?? LaneMutexRegistry.NullSingleton).TryAcquireStrict(known.WatchPath);
        if (lane is null) return new(null, "claimed");
        return authority.WithRoutingFence(TaskIdentity.AuthorityKey(known), (_, claimed) =>
        {
            var card = Find(request.Project, request.CardKey);
            if (card is null) return new(null, "card-not-found");
            var from = StoredRoute(card);
            var target = new SelectionRoute(request.TargetCli, request.Model, request.ThinkingLevel);
            var (source, equivalent) = Equivalent(from, target.CliType, CapabilityProtocol.CodingExecutor);
            var equivalents = equivalent is not null && equivalent.Target.Route == target ? new[] { equivalent } : [];
            var facts = CardFacts(card, claimed, equivalents, source ?? new(from, null, 0, 0, "", null));
            var guard = MonolithTransitionAdapter.DistributionCardGuard(facts);
            if (guard is not null) return new(null, guard);
            if (source is null) return new(null, "no-equivalent");
            var report = quota.GetCached();
            var windows = QuotaOutlook.Compute(report.Snapshots, caps, selectionPolicy.Get().ShortStepReservePoints,
                now, TimeSpan.FromSeconds(report.TtlSeconds), history is null ? null : QuotaOutlookHistory.Read(history, scanner, report));
            var usedPct = ProviderPreferencePolicy.MostUsedPercent(quota.GetRoutingEvidence(target.CliType).Snapshot);
            var result = store.Transact<CardMoveResponse>(rows =>
            {
                var repeated = rows.FirstOrDefault(m => m.Project == card.ProjectName && m.CardKey == facts.CardKey
                    && m.RoundId == request.RoundId && m.DecisionRecordId == request.DecisionRecordId
                    && m.TargetCli == request.TargetCli && m.Model == request.Model && m.ThinkingLevel == request.ThinkingLevel
                    && m.Until == request.Until && m.EndsAtUsedPct == request.EndsAtUsedPct && m.Reason == request.Reason);
                if (repeated is not null) return (null, new(repeated, null));
                var existing = rows.FirstOrDefault(m => m.Project == card.ProjectName && m.CardKey == facts.CardKey && m.EndReason is null && m.Until > now);
                if (existing is not null) return (null, new(null, "active-move"));
                var decision = MonolithTransitionAdapter.QuotaDistribution(new(windows, [facts], [],
                    rows.Where(m => m.EndReason is null && m.Until > now).Select(m => m.Action).ToArray(), new(MaxMoves), now));
                var allowed = decision.AllowedMoves.FirstOrDefault(m => m.Kind == "card-move" && m.Target?.Route == target);
                if (allowed is null) return (null, new(null, decision.RefusedCandidates.FirstOrDefault()?.Reason ?? "not-allowed"));
                if (request.Until > allowed.Until) return (null, new(null, "beyond-reset"));
                if (request.EndsAtUsedPct is { } limit && usedPct >= limit) return (null, new(null, "quota-limit"));
                var move = new CardMove(Guid.NewGuid().ToString("N"), facts.CardKey, card.ProjectName,
                    target.CliType, request.Model, request.ThinkingLevel, request.Until, request.EndsAtUsedPct,
                    request.RoundId, request.DecisionRecordId, request.Reason, actor, now, from, allowed with { Until = request.Until });
                return (rows.Append(move).ToArray(), new(move, null));
            });
            if (result.Move is { } move) Record(card, move, "apply", move.Reason, move.SetBy);
            return result;
        });
    }

    public IReadOnlyList<CardMove> Active()
    {
        var active = new List<CardMove>();
        foreach (var move in store.Read().Where(move => move.EndReason is null || !move.ApplyRecorded || !move.EndRecorded))
        {
            var card = Find(move.Project, move.CardKey);
            if (card is not null)
            {
                if (!move.ApplyRecorded) Record(card, move, "apply", move.Reason, move.SetBy);
                if (move.EndReason is not null && !move.EndRecorded)
                    Record(card, move, move.EndReason == "undone" ? "undo" : "end", move.EndReason, move.EndedBy ?? "system");
            }
            if (move.EndReason is null && Check(move, false) is { } current) active.Add(current);
        }
        return active;
    }

    public CardMove? ForSelection(SelectionRequest request, bool preview)
    {
        if (request.Consumer != SelectionConsumers.Coding || request.TaskKey is null || request.Project is null) return null;
        var candidates = store.Read().Where(m => m.Project.Equals(request.Project, StringComparison.OrdinalIgnoreCase) && m.EndReason is null).ToArray();
        if (candidates.Length == 0) return null;
        var card = Find(request.Project, request.TaskKey);
        if (card is null) return null;
        var move = candidates.LastOrDefault(m => m.CardKey == (card.Key ?? card.TaskKey));
        if (move is null) return null;
        if (!preview && !move.ApplyRecorded) Record(card, move, "apply", move.Reason, move.SetBy);
        if (request.Pins.Mode == SelectionPinMode.Hard || request.Continuation is not null)
        {
            if (!preview && request.Pins.Mode == SelectionPinMode.Hard) End(move, "hard-pin", "system");
            return null;
        }
        return Check(move, preview);
    }

    private CardMove? Check(CardMove move, bool preview)
    {
        var card = Find(move.Project, move.CardKey);
        var reason = clock.GetUtcNow().UtcDateTime >= move.Until ? "expired" :
            move.EndsAtUsedPct is { } limit && ProviderPreferencePolicy.MostUsedPercent(quota.GetRoutingEvidence(move.TargetCli).Snapshot) >= limit
                ? "quota-limit" : card is null ? "card-not-found" : authority.WithRoutingFence(TaskIdentity.AuthorityKey(card), (_, claimed) =>
                    GuardCurrent(move, claimed));
        if (reason is null) return store.Read().FirstOrDefault(m => m.Id == move.Id && m.EndReason is null);
        if (!preview) End(move, reason, "system");
        return null;
    }

    private string? GuardCurrent(CardMove move, bool claimed)
    {
        var card = Find(move.Project, move.CardKey);
        if (card is null) return "card-not-found";
        var route = StoredRoute(card);
        return MonolithTransitionAdapter.DistributionCardGuard(CardFacts(card, claimed, [], new(route, null, 0, 0, "", null)))
            ?? (route != move.From ? "route-changed" : null);
    }

    public CardMove? Undo(string id, string actor)
    {
        var move = store.Read().FirstOrDefault(m => m.Id == id);
        return move is null ? null : End(move, "undone", actor);
    }

    private CardMove End(CardMove move, string reason, string actor)
    {
        var ended = store.Transact<CardMove>(rows =>
        {
            var current = rows.Single(m => m.Id == move.Id);
            if (current.EndReason is not null) return (null, current);
            var updated = current with { EndReason = reason, EndedAt = clock.GetUtcNow().UtcDateTime, EndedBy = actor };
            return (rows.Select(m => m.Id == move.Id ? updated : m).ToArray(), updated);
        });
        var card = Find(move.Project, move.CardKey);
        if (card is not null)
        {
            if (!ended.ApplyRecorded) Record(card, ended, "apply", ended.Reason, ended.SetBy);
            Record(card, ended, ended.EndReason == "undone" ? "undo" : "end", ended.EndReason!, ended.EndedBy ?? actor);
        }
        return ended;
    }

    private static SelectionRoute Target(CardMove move) => new(move.TargetCli, move.Model, move.ThinkingLevel);

    private static string Describe(SelectionRoute route) => $"{route.CliType}/{route.Model}/{route.ThinkingLevel}";

    private void Record(TaskInfo card, CardMove move, string operation, string reason, string actor)
    {
        // An admission caller can already own the attempt fence. Never wait for a lane
        // writer that might be waiting on that fence. The durable move retains the receipt
        // for the next reconciliation if the lane is moving now.
        using var lane = (lanes ?? LaneMutexRegistry.NullSingleton).TryAcquireStrict(card.WatchPath, TimeSpan.Zero);
        if (lane is null) throw new IOException("Card lane is busy; distribution timeline receipt is pending.");
        lock (_receiptGate)
        {
            var currentCard = Find(move.Project, move.CardKey);
            if (currentCard is null || !File.Exists(Path.Combine(currentCard.FolderPath, "task.json")))
                throw new IOException("Card folder moved; distribution timeline receipt is pending.");
            var evt = new TimelineEvent
            {
                Ts = operation == "apply" ? move.SetAt : move.EndedAt ?? clock.GetUtcNow().UtcDateTime,
                Kind = TimelineEventKinds.DistributionMove,
                Actor = actor,
                Summary = $"Distribution move {operation}: {reason}",
                Details = new()
                {
                    ["moveId"] = move.Id, ["operation"] = operation, ["reason"] = reason,
                    ["from"] = operation == "apply" ? Describe(move.From) : Describe(Target(move)),
                    ["to"] = operation == "apply" ? Describe(Target(move)) : Describe(move.From),
                    ["decisionRecordId"] = move.DecisionRecordId,
                },
            };
            if (!timeline.Append(currentCard.FolderPath, evt, e => e.Kind == TimelineEventKinds.DistributionMove &&
                e.Details?.GetValueOrDefault("moveId") == move.Id && e.Details.GetValueOrDefault("operation") == operation))
                throw new IOException("Could not record distribution move timeline event.");
            // AGT-5515: before the receipt, so an interrupted clear is repeated. The late
            // apply receipt of an ended move changes no route.
            var cleared = operation == "apply"
                ? move.EndReason is not null || rejections.ClearForRouteChange(currentCard, move.From, Target(move))
                : rejections.ClearForRouteChange(currentCard, Target(move), StoredRoute(currentCard));
            if (!cleared) throw new IOException("Could not clear the obsolete dispatch refusal of the moved card.");
            store.Transact<bool>(rows =>
            {
                var current = rows.Single(m => m.Id == move.Id);
                var updated = operation == "apply" ? current with { ApplyRecorded = true } : current with { EndRecorded = true };
                return (updated == current ? null : rows.Select(m => m.Id == move.Id ? updated : m).ToArray(), true);
            });
        }
    }
}
