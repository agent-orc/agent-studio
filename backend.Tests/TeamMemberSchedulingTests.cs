using AgentStudio.TeamMembers;
using AgentStudio.Quota;
using AgentStudio.Bus;
using AgentStudio.Tokens;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberSchedulingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "team-member-scheduling-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Now = new(2026, 11, 9, 10, 30, 0, DateTimeKind.Utc);
    private static readonly TeamMemberAdmissionFacts Open = new("ok", true, ["runner-a", "runner-b"], true);

    [Fact]
    public void Goal_event_bursts_are_debounced_across_sweeps_and_restart()
    {
        var activation = Warden();
        var scheduler = new TeamMemberSchedulingService(_root);
        var reference = GoalOccurrence.Reference("PROJ-002", "AGT-G1");
        scheduler.Sweep("main", Now, null, [activation], Events(new TeamMemberTrigger(Now, GoalOccurrence.Event, reference)), _ => Open);
        var restarted = new TeamMemberSchedulingService(_root);
        restarted.Sweep("main", Now.AddMinutes(20), null, [activation],
            Events(new TeamMemberTrigger(Now.AddMinutes(20), GoalOccurrence.Event, reference)), _ => Open);
        Assert.Single(restarted.Receipts("main").Where(row => row.WakeCause == GoalOccurrence.Event));
    }

    [Fact]
    public void Trigger_waits_in_the_inbox_after_restart_and_is_read_only_after_success()
    {
        var activation = Warden();
        var first = new TeamMemberSchedulingService(_root);
        var events = Events(new TeamMemberTrigger(Now, "deploy.completed", "evt-a"));
        Assert.Empty(first.Sweep("main", Now, null, [activation], events, _ => Open));
        Assert.Empty(first.Receipts("main"));

        var next = Now.Date.AddDays(1).AddHours(6.5);
        var restarted = new TeamMemberSchedulingService(_root);
        var admitted = Assert.Single(restarted.Sweep("main", next, null, [activation], Events(), _ => Open));
        var input = restarted.WithUnreadEvents(admitted);
        Assert.Equal("evt-a", Assert.Single(input.UnreadEvents).Ref);
        Assert.Equal(["cadence", "evt-a"], input.TriggerRefs);
        var claim = restarted.Claim("main", admitted.Key, admitted.HostId!, next, "digest", "model",
            groundsReceipt: input)!;
        restarted.Finish("main", claim.Key, claim.HostId!, claim.ClaimToken!, false, "model-call-failed",
            0, 0, null, finishedAt: next.AddMinutes(1));

        var retryAt = next.AddDays(1);
        var retry = Assert.Single(restarted.Sweep("main", retryAt, null, [activation], events, _ => Open));
        var retryInput = restarted.WithUnreadEvents(retry);
        Assert.Equal("evt-a", Assert.Single(retryInput.UnreadEvents).Ref);
        var retryClaim = restarted.Claim("main", retry.Key, retry.HostId!, retryAt, "digest", "model",
            groundsReceipt: retryInput)!;
        restarted.Finish("main", retry.Key, retry.HostId!, retryClaim.ClaimToken!, true, null,
            1, 1, null, finishedAt: retryAt.AddMinutes(1));

        var replay = new TeamMemberSchedulingService(_root);
        var later = Assert.Single(replay.Sweep("main", retryAt.AddDays(1), null, [activation], events, _ => Open));
        Assert.Empty(replay.WithUnreadEvents(later).UnreadEvents);
    }

    [Theory]
    [InlineData(10, null, 30, "self-set")]
    [InlineData(55, null, 55, "self-set")]
    [InlineData(10, "PT45M", 45, "self-set")]
    [InlineData(1200, null, 1200, "base-rhythm")]
    [InlineData(1500, null, 1200, "base-rhythm")]
    public void Accepted_wake_respects_minimum_gap_and_base_rhythm_after_restart(
        int requestedMinutes, string? minGap, int effectiveMinutes, string cause)
    {
        var activation = Warden();
        activation = activation with { Descriptor = activation.Descriptor with
            { Cadence = activation.Descriptor.Cadence with { MinGap = minGap } } };
        var first = new TeamMemberSchedulingService(_root);
        var admitted = Assert.Single(first.Sweep("main", Now, null, [activation],
            Events(new TeamMemberTrigger(Now, TeamMemberSchedulingService.ManualRunTrigger, "manual")), _ => Open));
        var claim = first.Claim("main", admitted.Key, admitted.HostId!, Now, "digest", "model")!;
        var publication = new TeamMemberReportPublication(activation,
            new TeamMemberOccurrenceResponseV1([]) { NextWakeAt = Now.AddMinutes(requestedMinutes) });
        Assert.NotNull(first.FinishWithPublication(new(claim.HostId!, "main", claim.Key, claim.ClaimToken!,
            true, "{}", 1, 1, "model"), null, publication, Now));

        var restarted = new TeamMemberSchedulingService(_root);
        var expected = Now.AddMinutes(effectiveMinutes);
        Assert.Equal(new TeamMemberWake(expected, cause),
            TeamMemberSchedulingService.NextWake("main", activation, restarted.Receipts("main"), Now, TimeZoneInfo.Utc));
        Assert.Empty(restarted.Sweep("main", expected.AddSeconds(-1), null, [activation], Events(), _ => Open));
        var due = Assert.Single(restarted.Sweep("main", expected, null, [activation], Events(), _ => Open));
        Assert.Equal((expected, cause), (due.WindowEndUtc, due.WakeCause));
        Assert.Empty(restarted.Sweep("main", expected.AddSeconds(1), null, [activation], Events(), _ => Open));
    }

    [Fact]
    public void Scout_events_are_in_the_daily_run_input_after_restart()
    {
        var descriptor = new TeamMemberCatalogue().Find("improvement-scout")!.Descriptor;
        var activation = Warden() with { TeamMemberId = "prs_scout", RoleId = descriptor.Id,
            Descriptor = descriptor, DescriptorRevision = descriptor.Revision,
            ActivatedAt = Now.AddDays(-1), Attributes = descriptor.Attributes with { Thoroughness = 3 },
            Allowance = descriptor.Budget };
        var first = new TeamMemberSchedulingService(_root);
        var events = new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
        {
            [activation.TeamMemberId] = [new(Now.Date.AddHours(5), "watcher.material-case", "case:a"),
                new(Now.Date.AddHours(6), "watcher.material-case", "case:b")],
        };
        first.Sweep("main", Now, null, [activation], events, _ => Open);
        var restarted = new TeamMemberSchedulingService(_root);
        restarted.Sweep("main", Now.AddMinutes(5), null, [activation], events, _ => Open);
        var receipt = restarted.WithUnreadEvents(Assert.Single(restarted.Receipts("main")));
        Assert.Equal(Now.Date.AddHours(7).AddMinutes(30), receipt.WindowEndUtc);
        Assert.Contains("cadence", receipt.TriggerRefs);
        Assert.Contains("case:a", receipt.TriggerRefs);
        Assert.Contains("case:b", receipt.TriggerRefs);
    }

    [Fact]
    public void Activated_starter_teamMembers_fit_the_default_pool_and_respect_a_workspace_limit()
    {
        var descriptors = new TeamMemberCatalogue().Entries.Select(e => e.Descriptor).ToArray();
        TeamMemberActivationV1 Activate(TeamMemberDescriptorV1 d) => Warden() with
        {
            TeamMemberId = "prs_" + d.Id, RoleId = d.Id, Descriptor = d,
            DescriptorRevision = d.Revision, Attributes = d.Attributes,
            Allowance = d.Budget, ActivatedAt = Now.AddMinutes(-1),
        };
        var selected = descriptors.Where(d => d.Id is "operations-warden" or "cost-controller" or "improvement-scout")
            .Select(Activate).ToArray();
        var store = new TeamMemberSchedulingService(_root);
        var allowed = store.Budget("main", Now, null, selected);
        Assert.Equal(610_000, allowed.TeamMembers.Values.Sum(p => p.AllowanceTokens));
        Assert.True(allowed.TeamMembers.Values.Sum(p => p.AllowanceTokens) <= allowed.PoolTokens);

        var all = descriptors.Select(Activate).ToArray();
        var triggers = all.ToDictionary(a => a.TeamMemberId,
            a => (IReadOnlyList<TeamMemberTrigger>)[new(Now,
                FleetOperatorPolicy.Is(a) ? FleetOperatorPolicy.DiagnosisTrigger : TeamMemberSchedulingService.ManualRunTrigger,
                "fixture:" + a.TeamMemberId)]);
        Assert.Equal(TeamMemberSchedulingService.DefaultWeeklyPool, allowed.PoolTokens);
        Assert.True(store.Budget("main", Now, null, all).TeamMembers.Values.Sum(p => p.AllowanceTokens) <= allowed.PoolTokens);
        Assert.Equal(1_000_000, store.Budget("main", Now, 10_000_000, selected).PoolTokens);
        store.SetBudget("override", 900_000, 2, 550_000);
        Assert.Equal(900_000, store.Budget("override", Now, 10_000_000, selected).PoolTokens);
        var refused = store.Sweep("main", Now, 10_000_000, all, triggers, _ => Open);
        // The Card steward and the Chronicler run outside the base rhythm.
        Assert.Equal(all.Length - 2, refused.Count);
        Assert.DoesNotContain(refused, receipt => receipt.RoleId is CardStewardRole.Id or ChroniclerRole.Id);
        Assert.All(refused, r => Assert.Equal("allowances-exceed-pool", r.Reason));
    }

    [Fact]
    public void Scout_weekly_review_has_one_separate_ninety_day_window()
    {
        var descriptor = new TeamMemberCatalogue().Find("improvement-scout")!.Descriptor;
        var activation = Warden() with { TeamMemberId = "prs_scout", RoleId = descriptor.Id,
            Descriptor = descriptor, DescriptorRevision = descriptor.Revision,
            ActivatedAt = Now.AddDays(-7), Attributes = descriptor.Attributes,
            Allowance = descriptor.Budget };
        var store = new TeamMemberSchedulingService(_root);
        store.Sweep("main", Now, null, [activation], new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(),
            _ => Open);
        var replay = new TeamMemberSchedulingService(_root);
        replay.Sweep("main", Now.AddMinutes(5), null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(), _ => Open);
        var receipts = replay.Receipts("main");
        Assert.Equal(2, receipts.Count);
        Assert.Single(receipts, r => r.TriggerRefs.Contains("cadence"));
        Assert.Single(receipts, r => r.TriggerRefs.Contains("investigation"));
        Assert.Equal("P90D", descriptor.Cadence.Review);
    }

    [Fact]
    public void Workspace_warning_refuses_teamMember_with_no_call_receipt_while_cards_still_pass_quota()
    {
        var activation = Warden();
        var store = new TeamMemberSchedulingService(_root);
        var receipt = Assert.Single(store.Sweep("main", Now, 2_000_000, [activation],
            Events(new TeamMemberTrigger(Now, TeamMemberSchedulingService.ManualRunTrigger, "evt-warning")),
            _ => Open with { QuotaStatus = WorkspaceQuotaPolicy.Warning }));

        Assert.Equal((TeamMemberOccurrenceStates.Waiting, "workspace-quota-warning", 0),
            (receipt.State, receipt.Reason, receipt.Tokens));
        Assert.Null(receipt.HostId);
        Assert.True(WorkspaceQuotaPolicy.Allows(new QuotaLimits(2_000_000, null, null),
            new QuotaUsage(1_600_000, 0, 0, 0), hosting: false));
        store.Sweep("main", Now.AddMinutes(5), 2_000_000, [activation],
            Events(new TeamMemberTrigger(Now, TeamMemberSchedulingService.ManualRunTrigger, "evt-warning")), _ => Open);
        var retried = Assert.Single(store.Receipts("main"));
        Assert.Equal(TeamMemberOccurrenceStates.Admitted, retried.State);
        Assert.Equal("workspace-quota-warning", Assert.Single(retried.NoCalls).Reason);
    }

    [Fact]
    public void Waiting_occurrence_admitted_after_attribute_edit_uses_the_new_activation_revision()
    {
        var original = Warden();
        var store = new TeamMemberSchedulingService(_root);
        var trigger = Events(new TeamMemberTrigger(Now, TeamMemberSchedulingService.ManualRunTrigger, "evt-revision"));
        var waiting = Assert.Single(store.Sweep("main", Now, null, [original], trigger,
            _ => Open with { QuotaStatus = WorkspaceQuotaPolicy.Warning }));
        Assert.Equal(TeamMemberOccurrenceStates.Waiting, waiting.State);
        var changed = original with { ActivationRevision = original.ActivationRevision + 1 };
        store.Sweep("main", Now.AddMinutes(5), null, [changed], trigger, _ => Open);
        var admitted = Assert.Single(store.Receipts("main"));
        Assert.Equal(TeamMemberOccurrenceStates.Admitted, admitted.State);
        Assert.Equal(changed.ActivationRevision, admitted.ActivationRevision);
    }

    [Fact]
    public void Replayed_week_budget_equals_completed_receipts_and_allowance_limits_sessions()
    {
        var activation = Warden() with { Allowance = Warden().Allowance with
            { TokensPerWeek = 40, SessionsPerWeek = 2, InvestigationsPerWeek = 0 } };
        var store = new TeamMemberSchedulingService(_root);
        var first = Assert.Single(store.Sweep("main", Now, null, [activation],
            Events(new TeamMemberTrigger(Now, TeamMemberSchedulingService.ManualRunTrigger, "evt-one")), _ => Open));
        store.Complete("main", first.Key, 10, 5, 2, 3, "Demo");
        var secondAt = Now.AddHours(6);
        var second = Assert.Single(store.Sweep("main", secondAt, null, [activation],
            Events(new TeamMemberTrigger(secondAt, TeamMemberSchedulingService.ManualRunTrigger, "evt-two")), _ => Open));
        store.Complete("main", second.Key, 8, 4, 1, 1, "Demo");

        var replay = new TeamMemberSchedulingService(_root);
        var budget = replay.Budget("main", secondAt, null, [activation]);
        Assert.Equal(replay.Receipts("main").Sum(r => r.Tokens), budget.UsedTokens);
        Assert.Equal(34, budget.UsedTokens);
        Assert.Equal(2, budget.UsedSessions);
        Assert.Equal(34, budget.TeamMembers[activation.TeamMemberId].UsedTokens);
        Assert.Equal(2, replay.TokenReceipts("Demo").Count);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
        }).Build();
        var tokenLedger = new ProjectTokenLedger(new AgentMessageBusStore(), configuration,
            new ProjectTokenReceiptReader(), teamMembers: replay);
        var teamMemberEntries = tokenLedger.LoadFreshSnapshot("Demo", Path.Combine(_root, "tasks")).Entries
            .Where(e => e.ParticipantId == "persona:operations-warden").ToArray();
        Assert.Equal(budget.UsedTokens, teamMemberEntries.Sum(e => WorkspaceQuotaPolicy.ModelTokens(
            e.TokenUsage!.InputTokens, e.TokenUsage.OutputTokens,
            e.TokenUsage.CacheReadTokens, e.TokenUsage.CacheCreationTokens)));

        var thirdAt = secondAt.AddHours(6);
        var third = Assert.Single(replay.Sweep("main", thirdAt, null, [activation],
            Events(new TeamMemberTrigger(thirdAt, TeamMemberSchedulingService.ManualRunTrigger, "evt-three")), _ => Open));
        Assert.Equal("team-member-allowance-exhausted", third.Reason);
        Assert.Equal(0, third.Tokens);
    }

    [Fact]
    public void Alarm_is_due_at_once_and_replays_once_while_waiting_for_capacity_and_grants()
    {
        var activation = Warden() with { Descriptor = Warden().Descriptor with
            { Alarms = ["gate-host.unreachable"] } };
        var store = new TeamMemberSchedulingService(_root);
        var first = Assert.Single(store.Sweep("main", Now, null, [activation],
            Events(new TeamMemberTrigger(Now, "gate-host.unreachable", "fact-a", 95)),
            _ => Open with { IdleHostIds = [] }));
        Assert.Equal((Now, "alarm", "runner-slot-unavailable"), (first.WindowEndUtc, first.WakeCause, first.Reason));
        Assert.Equal(95, first.FactFloors["fact-a"]);
        var restarted = new TeamMemberSchedulingService(_root);
        Assert.Equal(new TeamMemberWake(Now, "alarm"),
            TeamMemberSchedulingService.NextWake("main", activation, restarted.Receipts("main"), Now, TimeZoneInfo.Utc));
        var after = Now.AddHours(1);
        var next = restarted.Sweep("main", after, null, [activation],
            Events(new TeamMemberTrigger(Now, "gate-host.unreachable", "fact-a", 95),
                new TeamMemberTrigger(after, "gate-host.unreachable", "fact-b", 95)),
            _ => Open with { GrantLive = false }).Single(r => r.WindowEndUtc == after);
        Assert.Equal(2, restarted.Receipts("main").Count);
        Assert.Equal("grant-not-live", next.Reason);
    }

    [Fact]
    public void Alarm_at_a_completed_base_wake_time_still_gets_its_own_occurrence()
    {
        var activation = Warden();
        activation = activation with { ActivatedAt = Now.AddDays(-1), Descriptor = activation.Descriptor with
            { Alarms = ["gate-host.unreachable"] } };
        var store = new TeamMemberSchedulingService(_root);
        var baseRun = Assert.Single(store.Sweep("main", Now, null, [activation], Events(), _ => Open));
        store.Complete("main", baseRun.Key, 1, 1, 0, 0, null);
        var alarms = Events(new TeamMemberTrigger(baseRun.WindowEndUtc, "gate-host.unreachable", "outage-1"));
        var alarm = Assert.Single(store.Sweep("main", Now, null, [activation], alarms, _ => Open));
        Assert.Equal((baseRun.WindowEndUtc, "alarm", TeamMemberOccurrenceStates.Admitted),
            (alarm.WindowEndUtc, alarm.WakeCause, alarm.State));
        Assert.NotEqual(baseRun.Key, alarm.Key);
    }

    [Fact]
    public void Workspace_limit_counts_teamMember_instances_even_when_they_share_one_role()
    {
        var activations = Enumerable.Range(1, 3).Select(i => Warden() with
            { TeamMemberId = "warden-" + i, RoleId = "operations-warden" }).ToArray();
        var triggers = activations.ToDictionary(a => a.TeamMemberId,
            a => (IReadOnlyList<TeamMemberTrigger>)[new TeamMemberTrigger(Now, TeamMemberSchedulingService.ManualRunTrigger, "evt-" + a.TeamMemberId)]);
        var store = new TeamMemberSchedulingService(_root);

        var receipts = store.Sweep("main", Now, null, activations, triggers,
            _ => Open with { IdleHostIds = ["host-a", "host-b", "host-c"] });

        Assert.Equal(2, receipts.Count(r => r.State == TeamMemberOccurrenceStates.Admitted));
        Assert.Equal("workspace-occurrences-full", Assert.Single(receipts.Where(r => r.State == TeamMemberOccurrenceStates.Waiting)).Reason);
        Assert.All(receipts, r => Assert.Equal("operations-warden", r.RoleId));
        Assert.Equal(3, store.Budget("main", Now, null, activations).TeamMembers.Count);
    }

    [Fact]
    public void Model_selection_wait_keeps_the_occurrence_as_a_no_call_receipt()
    {
        var activation = Warden();
        var store = new TeamMemberSchedulingService(_root);
        var receipt = Assert.Single(store.Sweep("main", Now, null, [activation],
            Events(new TeamMemberTrigger(Now, TeamMemberSchedulingService.ManualRunTrigger, "evt-model")),
            _ => Open with { ModelReady = false }));

        Assert.Equal((TeamMemberOccurrenceStates.Waiting, "model-route-wait", 0),
            (receipt.State, receipt.Reason, receipt.Tokens));
    }

    [Fact]
    public void Deactivated_teamMember_keeps_its_week_usage_without_reserving_allowance()
    {
        var activation = Warden();
        var store = new TeamMemberSchedulingService(_root);
        var admitted = Assert.Single(store.Sweep("main", Now, null, [activation],
            Events(new TeamMemberTrigger(Now, TeamMemberSchedulingService.ManualRunTrigger, "evt-used")), _ => Open));
        store.Complete("main", admitted.Key, 4, 1, 0, 0, "Demo");

        var budget = store.Budget("main", Now, null,
            [activation with { State = TeamMemberStates.Inactive }]);

        Assert.Equal(5, budget.UsedTokens);
        Assert.Equal(5, budget.TeamMembers[activation.TeamMemberId].UsedTokens);
        Assert.Equal(0, budget.TeamMembers[activation.TeamMemberId].AllowanceTokens);
    }

    [Fact]
    public void Manual_run_trigger_needs_no_descriptor_opt_in_and_closes_its_window_at_the_request()
    {
        var activation = Warden() with { Descriptor = Warden().Descriptor with { Triggers = [] } };
        var store = new TeamMemberSchedulingService(_root);
        Assert.Empty(store.Sweep("main", Now, null, [activation],
            Events(new TeamMemberTrigger(Now.AddMinutes(-1), "deploy.completed", "evt-ignored")), _ => Open)
            .Where(r => r.TriggerRefs.Contains("evt-ignored")));

        var requested = Now.AddMinutes(-2);
        var receipt = Assert.Single(store.Sweep("main", Now, null, [activation],
            Events(new TeamMemberTrigger(requested, TeamMemberSchedulingService.ManualRunTrigger, "run-now:a")), _ => Open)
            .Where(r => r.TriggerRefs.Contains("run-now:a")));
        Assert.Equal((TeamMemberOccurrenceStates.Admitted, requested), (receipt.State, receipt.WindowEndUtc));
    }

    [Fact]
    public void A_second_run_now_while_the_first_is_still_open_waits_instead_of_opening_a_second_session()
    {
        var store = new TeamMemberSchedulingService(_root);
        var activation = Warden() with { ActivatedAt = Now };
        var instance = activation.InstanceId ?? activation.TeamMemberId;
        var firstRequest = store.RequestRun("main", instance, Now);
        var admitted = Assert.Single(store.Sweep("main", Now, null, [activation], Events(), _ => Open));
        Assert.Equal((TeamMemberOccurrenceStates.Admitted, firstRequest.Ref),
            (admitted.State, Assert.Single(admitted.TriggerRefs)));

        // A second "Run now" arrives for the same member before the first session is claimed or finished.
        var secondRequest = store.RequestRun("main", instance, Now.AddMinutes(1));
        var waiting = Assert.Single(store.Sweep("main", Now.AddMinutes(1), null, [activation], Events(), _ => Open));
        Assert.Equal((TeamMemberOccurrenceStates.Waiting, "team-member-occurrence-open", secondRequest.Ref),
            (waiting.State, waiting.Reason, Assert.Single(waiting.TriggerRefs)));

        // The first occurrence is untouched: it stays the only open session for the member.
        var receipts = store.Receipts("main");
        Assert.Equal(2, receipts.Count);
        Assert.Equal(TeamMemberOccurrenceStates.Admitted, Assert.Single(receipts, r => r.Key == admitted.Key).State);
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<TeamMemberTrigger>> Events(params TeamMemberTrigger[] events)
        => new Dictionary<string, IReadOnlyList<TeamMemberTrigger>> { ["operations-warden"] = events };

    private static TeamMemberActivationV1 Warden()
    {
        var descriptor = new TeamMemberCatalogue().Find("operations-warden")!.Descriptor;
        return new TeamMemberActivationV1(descriptor.Id, TeamMemberSources.Catalogue, TeamMemberStates.Active, 1,
            descriptor.Revision, TeamMemberDescriptorDigest.Compute(descriptor), descriptor,
            new TeamMemberActivationSettingsV1(null, null, null), descriptor.Attributes, descriptor.Budget,
            descriptor.Scope, descriptor.Operations, Now.AddHours(-2), "owner", Now.AddHours(-1),
            null, null, []) { RoleId = descriptor.Id };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
