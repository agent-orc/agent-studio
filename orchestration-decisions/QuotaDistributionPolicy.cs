using AgentStudio.Cli;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>QD-D2 B, QD-D3 A and QD-D4 B. Computes a bounded set of time-boxed actions.</summary>
public static class QuotaDistributionPolicy
{
    private const int TailCeiling = 98;
    private const string Tail = "use-before-reset";

    public static DistributionDecision Decide(DistributionFacts facts)
    {
        var windows = facts.Windows.Select(window => Classify(window, facts)).ToArray();
        var allowed = new List<DistributionAction>();
        var refused = new List<DistributionRefusal>();
        var active = facts.ActiveMoves.Where(move => move.Until > facts.NowUtc).ToArray();
        if (windows.Where(window => window.State != "unknown")
            .Select(window => window.Outlook.CliType).Distinct().Count() < 2)
        {
            refused.Add(new("round", "", "single-provider"));
            return new(windows, allowed, refused, []);
        }

        foreach (var window in windows.Where(window => window.State == Tail))
        {
            var outlook = window.Outlook;
            if (!active.Any(move => move.Kind == "allowance" && SameWindow(move.Window, outlook)))
                allowed.Add(new("allowance", outlook.CliType, Tail, outlook.ResetAt!.Value, outlook, Ceiling: TailCeiling));
        }

        var budget = Math.Max(0, facts.Limits.MaxMoves - active.Count(IsRouteMove));
        var remainingCost = facts.Limits.OwnerCostCap - active.Sum(move => move.EstimatedCost);
        var orderedCards = facts.Cards.OrderByDescending(card => card.Equivalents.Any(eq => eq.Target.Route.CliType == card.Fit.Fit))
            .ThenBy(card => card.Fit.Fit == card.StoredRoute.Route.CliType)
            .ThenBy(card => card.ReadyEntry).ThenBy(card => card.CardKey, StringComparer.Ordinal).ToArray();

        foreach (var card in orderedCards)
        {
            var guard = CardGuard(card);
            var source = AccountWindows(windows, card.StoredRoute);
            var moved = TryMove("card-move", card.CardKey, card.StoredRoute, card.Equivalents,
                guard, card.Fit.Fit, source, null, null);
            if (guard is not null || moved || active.Any(move => move.Subject == card.CardKey && move.Kind is "card-move" or "hold"))
                continue;

            if (card.OwnerOrderPinned || card.Urgent || active.Any(move => move.Kind == "order" && move.Subject == card.CardKey)) continue;
            var tail = source.FirstOrDefault(window => window.State == Tail);
            if (tail is not null && card.Fit.Fit == card.StoredRoute.Route.CliType && IsOpen(source))
            {
                var rank = allowed.Count(move => move.Kind == "order" &&
                    facts.Cards.Any(other => other.CardKey == move.Subject && other.PriorityClass == card.PriorityClass));
                allowed.Add(new("order", card.CardKey, Tail, tail.Outlook.ResetAt!.Value, tail.Outlook, Rank: rank));
                continue;
            }

            var pressure = SourcePressure(source);
            var maxHolds = facts.Cards.Count(item => item.Lane == TaskStates.Ready) / 4;
            if (pressure?.Outlook.ResetAt is { } reset && reset <= facts.NowUtc.AddHours(24)
                && card.HoldRenewals == 0 && active.Concat(allowed).Count(move => move.Kind == "hold") < maxHolds)
                allowed.Add(new("hold", card.CardKey, "quota-near-limit", reset, pressure.Outlook));
        }

        foreach (var step in facts.ReviewSteps.OrderBy(step => step.Project, StringComparer.Ordinal)
                     .ThenBy(step => step.PipelineType, StringComparer.Ordinal).ThenBy(step => step.StepId, StringComparer.Ordinal))
            TryMove("step-move", step.Project, step.Route, step.Equivalents,
                step.PinMode == SelectionPinMode.Hard ? "hard-pin" : null, "either",
                AccountWindows(windows, step.Route), step.PipelineType, step.StepId);

        return new(windows, allowed.ToArray(), refused.ToArray(), allowed.ToArray());

        bool TryMove(string kind, string subject, DistributionRoute sourceRoute,
            IReadOnlyList<DistributionEquivalent> equivalents, string? guard, string fit,
            DistributionWindow[] source, string? pipeline, string? step)
        {
            if (active.Any(move => (move.Kind == kind || (kind == "card-move" && move.Kind == "hold")) && move.Subject == subject &&
                move.PipelineType == pipeline && move.StepId == step)) return false;

            if (equivalents.Count == 0)
                refused.Add(new(kind, subject, guard ?? "no-equivalent", PipelineType: pipeline, StepId: step));

            foreach (var equivalent in equivalents.OrderByDescending(eq => eq.Target.Route.CliType == fit)
                         .ThenBy(eq => eq.Target.Route.CliType, StringComparer.Ordinal)
                         .ThenBy(eq => eq.Target.SubscriptionKey, StringComparer.Ordinal))
            {
                var target = equivalent.Target;
                var targetWindows = AccountWindows(windows, target);
                var tail = targetWindows.Where(window => window.State == Tail).MinBy(window => window.MoveLimit);
                var pressure = SourcePressure(source);
                var anchor = tail ?? pressure ?? targetWindows.MinBy(window => window.Outlook.ResetAt);
                var reason = guard ?? RouteGuard(sourceRoute, equivalent, kind, targetWindows, facts.Limits, remainingCost);
                if (reason is null && (anchor?.Outlook.ResetAt is null || budget <= 0 ||
                    (tail is not null && active.Concat(allowed).Count(move => IsRouteMove(move) &&
                        SameAccount(move.Target!, tail.Outlook)) >= tail.MoveLimit)))
                    reason = "target-not-open";
                if (reason is null && tail is null && pressure is null && fit != target.Route.CliType)
                    continue;
                if (reason is null && kind == "card-move" && fit == sourceRoute.Route.CliType && pressure is null)
                    continue;

                if (reason is not null)
                {
                    refused.Add(new(kind, subject, reason, target.Route.CliType, pipeline, step));
                    continue;
                }

                var cost = equivalent.Metered ? equivalent.EstimatedCost!.Value : 0;
                allowed.Add(new(kind, subject, tail is not null ? Tail : pressure is not null ? "quota-near-limit" : "fit-match",
                    anchor!.Outlook.ResetAt!.Value, anchor.Outlook, target, pipeline, step, EstimatedCost: cost));
                budget--;
                remainingCost -= cost;
                return true;
            }
            return false;
        }
    }

    private static DistributionWindow Classify(QuotaOutlookWindow window, DistributionFacts facts)
    {
        var weekly = SelectionQuotaMath.InferWindowLength(window.WindowLabel) == TimeSpan.FromDays(7);
        var tail = weekly && window.HoursToReset is > 0 and <= 6;
        var ceiling = tail ? TailCeiling : window.CodingCapPct;
        var shortWindows = facts.Windows.Where(other => SameAccount(window, other) &&
            SelectionQuotaMath.InferWindowLength(other.WindowLabel) == TimeSpan.FromHours(5)).ToArray();
        // The allowance raises a cap, so a used five-hour window that is too young for a projection does not open it.
        var shortOpen = shortWindows.Length > 0 && shortWindows.All(other =>
            Fresh(other, facts.NowUtc) && other.UsedPct < other.CapPct &&
            (other.ProjectedAtResetPct is not null || other.UsedPct == 0));
        // Without a projection the headroom is zero: a young window is never unused budget before its reset.
        var headroom = ceiling - Math.Max(window.UsedPct ?? ceiling, window.ProjectedAtResetPct ?? ceiling);
        var state = !Fresh(window, facts.NowUtc) ? "unknown"
            : window.UsedPct >= ceiling ? "blocked"
            : tail && headroom >= 3 && shortOpen ? Tail
            : (window.HoursToReset > 6 && window.ProjectedAtResetPct >= 90) ||
              window.UsedPct >= window.CodingCapPct - 5 ? "near-limit"
            : "normal";
        var limit = state != Tail ? 0 : window.MedianPointsPerCard switch
        {
            null => 1,
            > 0 => (int)Math.Min(int.MaxValue, Math.Floor(headroom / window.MedianPointsPerCard.Value)),
            _ => 0
        };
        return new(window, state, ceiling, limit);
    }

    private static bool Fresh(QuotaOutlookWindow window, DateTime now) =>
        window.Evidence == "fresh" && window.UsedPct is >= 0 and <= 100 && window.ResetAt > now &&
        window.HoursToReset is > 0;

    public static string? CardGuard(DistributionCard card) =>
        card.Claimed || card.Lane != TaskStates.Ready || card.Continuation ? "claimed"
        : card.PinMode == SelectionPinMode.Hard ? "hard-pin"
        : card.LatestRouteChangedActor is { } actor &&
          (actor.Equals("owner", StringComparison.OrdinalIgnoreCase) ||
           actor.Equals("human", StringComparison.OrdinalIgnoreCase) ||
           actor.StartsWith("human:", StringComparison.OrdinalIgnoreCase)) ? "owner-route"
        : null;

    private static string? RouteGuard(DistributionRoute source, DistributionEquivalent equivalent, string kind,
        DistributionWindow[] targetWindows, DistributionLimits limits, decimal remainingCost)
    {
        var target = equivalent.Target;
        if (source.Route.CliType == target.Route.CliType) return "no-equivalent";
        if (target.TierRank > source.TierRank || target.ThinkingRank > source.ThinkingRank) return "tier-increase";
        if (target.TierRank != source.TierRank || target.ThinkingRank != source.ThinkingRank ||
            (kind == "step-move" && source.CapabilityClass != target.CapabilityClass)) return "no-equivalent";
        if (!equivalent.HasFreshHost) return "no-host";
        if (targetWindows.Length == 0 || targetWindows.Any(window => window.State == "unknown")) return "target-unknown";
        if (!IsOpen(targetWindows)) return "target-not-open";
        if (target.PricePerMTok is { } price && source.PricePerMTok is > 0 &&
            price > source.PricePerMTok * limits.CostGuardFactor) return "cost-guard";
        if (equivalent.Metered && (limits.OwnerCostCap <= 0 || equivalent.EstimatedCost is null or < 0 ||
            equivalent.EstimatedCost > remainingCost)) return "metered-cap";
        return null;
    }

    private static bool IsOpen(DistributionWindow[] windows) =>
        windows.Length > 0 && windows.All(window => window.State == Tail ||
            (window.State == "normal" && window.Outlook.ProjectedAtResetPct is null or < 90));

    private static DistributionWindow? SourcePressure(DistributionWindow[] windows) =>
        windows.Where(window => window.State is "near-limit" or "blocked").MinBy(window => window.Outlook.ResetAt);

    private static DistributionWindow[] AccountWindows(DistributionWindow[] windows, DistributionRoute route) =>
        windows.Where(window => SameAccount(route, window.Outlook)).ToArray();

    private static bool SameAccount(DistributionRoute route, QuotaOutlookWindow window) =>
        route.Route.CliType == window.CliType && route.SubscriptionKey == window.SubscriptionKey;

    private static bool SameAccount(QuotaOutlookWindow left, QuotaOutlookWindow right) =>
        left.CliType == right.CliType && left.SubscriptionKey == right.SubscriptionKey;

    private static bool SameWindow(QuotaOutlookWindow left, QuotaOutlookWindow right) =>
        SameAccount(left, right) && left.WindowLabel == right.WindowLabel && left.ResetAt == right.ResetAt;

    private static bool IsRouteMove(DistributionAction move) => move.Kind is "card-move" or "step-move";
}
