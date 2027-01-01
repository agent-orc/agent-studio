using AgentStudio.TaskServer.Contracts;
using AgentStudio.OrchestrationDecisions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class QuotaDistributionPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

    private static DistributionRoute Route(string provider) =>
        new(new(provider, "model", "medium"), null, 2, 2, "standard", 1);

    private static QuotaOutlookWindow Window(string provider, string label, double used,
        double hours, double? projected, double? median = 1) =>
        new(provider, null, label, used, Now.AddHours(hours), hours, 95, 85,
            95 - used, projected, null, null, "fresh", median);

    private static DistributionCard Card(string key, int age = 1) =>
        new(key, TaskStates.Ready, false, Route("codex"), SelectionPinMode.Preference, null,
            new(key, "claude", [], "fixture", []), [new(Route("claude"), true)], Now.AddHours(-age));

    private static DistributionFacts Facts(params DistributionCard[] cards) =>
        new([Window("claude", "Weekly", 95, 2, 95), Window("claude", "5-hour", 20, 3, 30),
             Window("codex", "Weekly", 12, 134, null)], cards, [], [], new(10), Now);

    [Fact]
    public void December_fixture_uses_tail_with_bounded_oldest_fit_moves()
    {
        var facts = Facts(Card("new"), Card("old", 4), Card("middle", 2), Card("extra"),
            Card("pinned") with { PinMode = SelectionPinMode.Hard });
        var result = QuotaDistributionPolicy.Decide(facts);
        Assert.Equal("use-before-reset", result.Windows[0].State);
        Assert.Equal("normal", result.Windows[2].State);
        var allowance = Assert.Single(result.AllowedMoves, move => move.Kind == "allowance");
        Assert.Equal(98, allowance.Ceiling);
        Assert.Equal(Now.AddHours(2), allowance.Until);
        Assert.Equal(new[] { "old", "middle", "extra" },
            result.DefaultPlan.Where(move => move.Kind == "card-move").Select(move => move.Subject));
        Assert.Contains(result.RefusedCandidates, refusal => refusal.Subject == "pinned" && refusal.Reason == "hard-pin");
        var outside = facts with { Windows = [facts.Windows[0] with { HoursToReset = 7, ResetAt = Now.AddHours(7) }, ..facts.Windows.Skip(1)] };
        Assert.Equal("blocked", QuotaDistributionPolicy.Decide(outside).Windows[0].State);
    }

    [Theory]
    [InlineData("claimed")]
    [InlineData("hard-pin")]
    [InlineData("owner-route")]
    [InlineData("tier-increase")]
    [InlineData("no-equivalent")]
    [InlineData("no-host")]
    [InlineData("target-not-open")]
    [InlineData("target-unknown")]
    [InlineData("cost-guard")]
    [InlineData("single-provider")]
    [InlineData("metered-cap")]
    public void Refuses_unsafe_candidates(string reason)
    {
        var card = Card("card");
        var equivalent = card.Equivalents[0];
        card = reason switch
        {
            "claimed" => card with { Claimed = true },
            "hard-pin" => card with { PinMode = SelectionPinMode.Hard },
            "owner-route" => card with { LatestRouteChangedActor = "human:owner@example.test" },
            "tier-increase" => card with { Equivalents = [equivalent with { Target = equivalent.Target with { TierRank = 3 } }] },
            "no-equivalent" => card with { Equivalents = [] },
            "no-host" => card with { Equivalents = [equivalent with { HasFreshHost = false }] },
            "cost-guard" => card with { Equivalents = [equivalent with { Target = equivalent.Target with { PricePerMTok = 3 } }] },
            "metered-cap" => card with { Equivalents = [equivalent with { Metered = true, EstimatedCost = 1 }] },
            _ => card
        };
        var facts = Facts(card);
        facts = reason switch
        {
            "target-not-open" => facts with { Windows = [facts.Windows[0] with { UsedPct = 98 }, ..facts.Windows.Skip(1)] },
            "target-unknown" => facts with { Windows = [facts.Windows[0] with { Evidence = "suspicious" }, ..facts.Windows.Skip(1)] },
            "single-provider" => facts with { Windows = [facts.Windows[2]] },
            _ => facts
        };
        var result = QuotaDistributionPolicy.Decide(facts);
        Assert.Contains(result.RefusedCandidates, refusal => refusal.Reason == reason);
        Assert.DoesNotContain(result.AllowedMoves, move => move.Kind == "card-move");
    }

    [Fact]
    public void Unknown_median_allows_one_move_and_active_move_consumes_it()
    {
        var facts = Facts(Card("old", 2), Card("new"));
        facts = facts with { Windows = [facts.Windows[0] with { MedianPointsPerCard = null }, ..facts.Windows.Skip(1)] };
        var first = QuotaDistributionPolicy.Decide(facts);
        var move = Assert.Single(first.AllowedMoves, action => action.Kind == "card-move");
        Assert.Equal("old", move.Subject);
        var next = QuotaDistributionPolicy.Decide(facts with { ActiveMoves = first.DefaultPlan });
        Assert.DoesNotContain(next.AllowedMoves, action => action.Kind is "card-move" or "allowance");
    }

    [Fact]
    public void Review_step_uses_equivalent_capability_and_respects_pins()
    {
        var facts = Facts() with
        {
            ReviewSteps = [
                new("project", "review", "aspect", Route("codex"), SelectionPinMode.Preference, [new(Route("claude"), true)]),
                new("project", "review", "pinned", Route("codex"), SelectionPinMode.Hard, [new(Route("claude"), true)])
            ]
        };
        var result = QuotaDistributionPolicy.Decide(facts);
        var move = Assert.Single(result.DefaultPlan, action => action.Kind == "step-move");
        Assert.Equal("aspect", move.StepId);
        Assert.Equal(Now.AddHours(2), move.Until);
        Assert.Contains(result.RefusedCandidates, refusal => refusal.StepId == "pinned" && refusal.Reason == "hard-pin");
    }

    [Fact]
    public void Tail_order_is_within_priority_class_and_respects_owner_order()
    {
        DistributionCard Bound(string key, int age, int priority) => Card(key, age) with
        {
            StoredRoute = Route("claude"), Equivalents = [], PriorityClass = priority
        };
        var facts = Facts(Bound("older", 3, 1), Bound("newer", 2, 1), Bound("other-class", 1, 2),
            Bound("pinned", 4, 1) with { OwnerOrderPinned = true });
        var orders = QuotaDistributionPolicy.Decide(facts).DefaultPlan.Where(move => move.Kind == "order").ToArray();
        Assert.Equal(new[] { "older", "newer", "other-class" }, orders.Select(move => move.Subject));
        Assert.Equal(new int?[] { 0, 1, 0 }, orders.Select(move => move.Rank));
    }

    [Fact]
    public void Near_limit_hold_is_bounded_and_cannot_renew_twice()
    {
        DistributionCard Bound(string key, int age) => Card(key, age) with
        {
            StoredRoute = Route("claude"), Equivalents = []
        };
        var facts = Facts(Bound("already-renewed", 4) with { HoldRenewals = 1 },
            Bound("eligible", 3), Bound("later", 2), Bound("latest", 1));
        facts = facts with { Windows = [facts.Windows[0] with { HoursToReset = 7, ResetAt = Now.AddHours(7),
            UsedPct = 82, ProjectedAtResetPct = 92 }, ..facts.Windows.Skip(1)] };
        var result = QuotaDistributionPolicy.Decide(facts);
        Assert.Equal("near-limit", result.Windows[0].State);
        var hold = Assert.Single(result.DefaultPlan, move => move.Kind == "hold");
        Assert.Equal("eligible", hold.Subject);
        Assert.Equal(Now.AddHours(7), hold.Until);
    }

    [Theory]
    [InlineData(14, "normal")]
    [InlineData(81, "near-limit")]
    [InlineData(85, "blocked")]
    public void Window_without_a_projection_is_known_and_receives_work_up_to_its_ceiling(double used, string state)
    {
        // The Claude window is near its limit, so its card moves to Codex while Codex is open.
        var card = Card("card") with
        {
            StoredRoute = Route("claude"), Equivalents = [new(Route("codex"), true)],
            Fit = new("card", "codex", [], "fixture", [])
        };
        var facts = new DistributionFacts([Window("claude", "Weekly", 82, 33, 92), Window("codex", "Weekly", used, 144.5, null)],
            [card], [], [], new(10), Now);

        var result = QuotaDistributionPolicy.Decide(facts);

        Assert.Equal(state, result.Windows[1].State);
        Assert.DoesNotContain(result.RefusedCandidates, refusal => refusal.Reason is "single-provider" or "target-unknown");
        Assert.Equal(state == "normal", result.AllowedMoves.Any(move => move.Kind == "card-move" && move.Target!.Route.CliType == "codex"));
        Assert.Equal(state != "normal", result.RefusedCandidates.Any(refusal => refusal.Reason == "target-not-open"));
    }

    [Fact]
    public void Window_without_a_projection_is_never_the_reason_to_move_before_a_reset()
    {
        var facts = Facts(Card("card"), Card("bound") with { StoredRoute = Route("claude"), Equivalents = [] });
        Assert.Contains(QuotaDistributionPolicy.Decide(facts).AllowedMoves, move => move.Reason == "use-before-reset");

        // Points are left in the last hours, but the weekly window has no projection.
        var weekly = facts with { Windows = [facts.Windows[0] with { UsedPct = 40, ProjectedAtResetPct = null }, ..facts.Windows.Skip(1)] };
        var result = QuotaDistributionPolicy.Decide(weekly);
        Assert.Equal("normal", result.Windows[0].State);
        Assert.DoesNotContain(result.AllowedMoves, move => move.Reason == "use-before-reset" || move.Kind == "allowance");

        // A used five-hour window without a projection does not open the cap allowance either.
        var shortWindow = facts with { Windows = [facts.Windows[0], facts.Windows[1] with { ProjectedAtResetPct = null }, facts.Windows[2]] };
        Assert.DoesNotContain(QuotaDistributionPolicy.Decide(shortWindow).AllowedMoves,
            move => move.Reason == "use-before-reset" || move.Kind == "allowance");
        var unused = shortWindow with { Windows = [facts.Windows[0], shortWindow.Windows[1] with { UsedPct = 0 }, facts.Windows[2]] };
        Assert.Contains(QuotaDistributionPolicy.Decide(unused).AllowedMoves, move => move.Kind == "allowance");
    }
}
