using AgentStudio.Personas;
using AgentStudio.Quota;
using AgentStudio.Bus;
using AgentStudio.Tokens;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AgentStudio.Tests;

public sealed class PersonaSchedulingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "persona-scheduling-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Now = new(2026, 11, 9, 10, 30, 0, DateTimeKind.Utc);
    private static readonly PersonaAdmissionFacts Open = new("ok", true, ["runner-a", "runner-b"], true);

    [Fact]
    public void Trigger_waits_in_the_inbox_after_restart_and_is_read_only_after_success()
    {
        var activation = Warden();
        var first = new PersonaSchedulingService(_root);
        var events = Events(new PersonaTrigger(Now, "deploy.completed", "evt-a"));
        Assert.Empty(first.Sweep("main", Now, null, [activation], events, _ => Open));
        Assert.Empty(first.Receipts("main"));

        var next = Now.Date.AddDays(1).AddHours(6.5);
        var restarted = new PersonaSchedulingService(_root);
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

        var replay = new PersonaSchedulingService(_root);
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
        var first = new PersonaSchedulingService(_root);
        var admitted = Assert.Single(first.Sweep("main", Now, null, [activation],
            Events(new PersonaTrigger(Now, PersonaSchedulingService.ManualRunTrigger, "manual")), _ => Open));
        var claim = first.Claim("main", admitted.Key, admitted.HostId!, Now, "digest", "model")!;
        var publication = new PersonaReportPublication(activation,
            new PersonaOccurrenceResponseV1([]) { NextWakeAt = Now.AddMinutes(requestedMinutes) });
        Assert.NotNull(first.FinishWithPublication(new(claim.HostId!, "main", claim.Key, claim.ClaimToken!,
            true, "{}", 1, 1, "model"), null, publication, Now));

        var restarted = new PersonaSchedulingService(_root);
        var expected = Now.AddMinutes(effectiveMinutes);
        Assert.Equal(new PersonaWake(expected, cause),
            PersonaSchedulingService.NextWake("main", activation, restarted.Receipts("main"), Now, TimeZoneInfo.Utc));
        Assert.Empty(restarted.Sweep("main", expected.AddSeconds(-1), null, [activation], Events(), _ => Open));
        var due = Assert.Single(restarted.Sweep("main", expected, null, [activation], Events(), _ => Open));
        Assert.Equal((expected, cause), (due.WindowEndUtc, due.WakeCause));
        Assert.Empty(restarted.Sweep("main", expected.AddSeconds(1), null, [activation], Events(), _ => Open));
    }

    [Fact]
    public void Scout_events_are_in_the_daily_run_input_after_restart()
    {
        var descriptor = new PersonaCatalogue().Find("improvement-scout")!.Descriptor;
        var activation = Warden() with { PersonaId = "prs_scout", RoleId = descriptor.Id,
            Descriptor = descriptor, DescriptorRevision = descriptor.Revision,
            ActivatedAt = Now.AddDays(-1), Attributes = descriptor.Attributes with { Thoroughness = 3 },
            Allowance = descriptor.Budget };
        var first = new PersonaSchedulingService(_root);
        var events = new Dictionary<string, IReadOnlyList<PersonaTrigger>>
        {
            [activation.PersonaId] = [new(Now.Date.AddHours(5), "watcher.material-case", "case:a"),
                new(Now.Date.AddHours(6), "watcher.material-case", "case:b")],
        };
        first.Sweep("main", Now, null, [activation], events, _ => Open);
        var restarted = new PersonaSchedulingService(_root);
        restarted.Sweep("main", Now.AddMinutes(5), null, [activation], events, _ => Open);
        var receipt = restarted.WithUnreadEvents(Assert.Single(restarted.Receipts("main")));
        Assert.Equal(Now.Date.AddHours(7).AddMinutes(30), receipt.WindowEndUtc);
        Assert.Contains("cadence", receipt.TriggerRefs);
        Assert.Contains("case:a", receipt.TriggerRefs);
        Assert.Contains("case:b", receipt.TriggerRefs);
    }

    [Fact]
    public void Activated_starter_personas_fit_pool_per_instance_and_all_defaults_are_refused()
    {
        var descriptors = new PersonaCatalogue().Entries.Select(e => e.Descriptor).ToArray();
        PersonaActivationV1 Activate(PersonaDescriptorV1 d) => Warden() with
        {
            PersonaId = "prs_" + d.Id, RoleId = d.Id, Descriptor = d,
            DescriptorRevision = d.Revision, Attributes = d.Attributes,
            Allowance = d.Budget, ActivatedAt = Now.AddMinutes(-1),
        };
        var selected = descriptors.Where(d => d.Id is "operations-warden" or "cost-controller" or "improvement-scout")
            .Select(Activate).ToArray();
        var store = new PersonaSchedulingService(_root);
        var allowed = store.Budget("main", Now, null, selected);
        Assert.Equal(310_000, allowed.Personas.Values.Sum(p => p.AllowanceTokens));
        Assert.True(allowed.Personas.Values.Sum(p => p.AllowanceTokens) <= allowed.PoolTokens);

        var all = descriptors.Select(Activate).ToArray();
        var triggers = all.ToDictionary(a => a.PersonaId,
            a => (IReadOnlyList<PersonaTrigger>)[new(Now,
                FleetOperatorPolicy.Is(a) ? FleetOperatorPolicy.DiagnosisTrigger : PersonaSchedulingService.ManualRunTrigger,
                "fixture:" + a.PersonaId)]);
        var refused = store.Sweep("main", Now, null, all, triggers, _ => Open);
        Assert.Equal(all.Length - 1, refused.Count);
        Assert.DoesNotContain(refused, receipt => receipt.RoleId == CardStewardRole.Id);
        Assert.All(refused, r => Assert.Equal("allowances-exceed-pool", r.Reason));
    }

    [Fact]
    public void Scout_weekly_review_has_one_separate_ninety_day_window()
    {
        var descriptor = new PersonaCatalogue().Find("improvement-scout")!.Descriptor;
        var activation = Warden() with { PersonaId = "prs_scout", RoleId = descriptor.Id,
            Descriptor = descriptor, DescriptorRevision = descriptor.Revision,
            ActivatedAt = Now.AddDays(-7), Attributes = descriptor.Attributes,
            Allowance = descriptor.Budget };
        var store = new PersonaSchedulingService(_root);
        store.Sweep("main", Now, null, [activation], new Dictionary<string, IReadOnlyList<PersonaTrigger>>(),
            _ => Open);
        var replay = new PersonaSchedulingService(_root);
        replay.Sweep("main", Now.AddMinutes(5), null, [activation],
            new Dictionary<string, IReadOnlyList<PersonaTrigger>>(), _ => Open);
        var receipts = replay.Receipts("main");
        Assert.Equal(2, receipts.Count);
        Assert.Single(receipts, r => r.TriggerRefs.Contains("cadence"));
        Assert.Single(receipts, r => r.TriggerRefs.Contains("investigation"));
        Assert.Equal("P90D", descriptor.Cadence.Review);
    }

    [Fact]
    public void Workspace_warning_refuses_persona_with_no_call_receipt_while_cards_still_pass_quota()
    {
        var activation = Warden();
        var store = new PersonaSchedulingService(_root);
        var receipt = Assert.Single(store.Sweep("main", Now, 2_000_000, [activation],
            Events(new PersonaTrigger(Now, PersonaSchedulingService.ManualRunTrigger, "evt-warning")),
            _ => Open with { QuotaStatus = WorkspaceQuotaPolicy.Warning }));

        Assert.Equal((PersonaOccurrenceStates.Waiting, "workspace-quota-warning", 0),
            (receipt.State, receipt.Reason, receipt.Tokens));
        Assert.Null(receipt.HostId);
        Assert.True(WorkspaceQuotaPolicy.Allows(new QuotaLimits(2_000_000, null, null),
            new QuotaUsage(1_600_000, 0, 0, 0), hosting: false));
        store.Sweep("main", Now.AddMinutes(5), 2_000_000, [activation],
            Events(new PersonaTrigger(Now, PersonaSchedulingService.ManualRunTrigger, "evt-warning")), _ => Open);
        var retried = Assert.Single(store.Receipts("main"));
        Assert.Equal(PersonaOccurrenceStates.Admitted, retried.State);
        Assert.Equal("workspace-quota-warning", Assert.Single(retried.NoCalls).Reason);
    }

    [Fact]
    public void Waiting_occurrence_admitted_after_attribute_edit_uses_the_new_activation_revision()
    {
        var original = Warden();
        var store = new PersonaSchedulingService(_root);
        var trigger = Events(new PersonaTrigger(Now, PersonaSchedulingService.ManualRunTrigger, "evt-revision"));
        var waiting = Assert.Single(store.Sweep("main", Now, null, [original], trigger,
            _ => Open with { QuotaStatus = WorkspaceQuotaPolicy.Warning }));
        Assert.Equal(PersonaOccurrenceStates.Waiting, waiting.State);
        var changed = original with { ActivationRevision = original.ActivationRevision + 1 };
        store.Sweep("main", Now.AddMinutes(5), null, [changed], trigger, _ => Open);
        var admitted = Assert.Single(store.Receipts("main"));
        Assert.Equal(PersonaOccurrenceStates.Admitted, admitted.State);
        Assert.Equal(changed.ActivationRevision, admitted.ActivationRevision);
    }

    [Fact]
    public void Replayed_week_budget_equals_completed_receipts_and_allowance_limits_sessions()
    {
        var activation = Warden() with { Allowance = Warden().Allowance with
            { TokensPerWeek = 40, SessionsPerWeek = 2 } };
        var store = new PersonaSchedulingService(_root);
        var first = Assert.Single(store.Sweep("main", Now, null, [activation],
            Events(new PersonaTrigger(Now, PersonaSchedulingService.ManualRunTrigger, "evt-one")), _ => Open));
        store.Complete("main", first.Key, 10, 5, 2, 3, "Demo");
        var secondAt = Now.AddHours(6);
        var second = Assert.Single(store.Sweep("main", secondAt, null, [activation],
            Events(new PersonaTrigger(secondAt, PersonaSchedulingService.ManualRunTrigger, "evt-two")), _ => Open));
        store.Complete("main", second.Key, 8, 4, 1, 1, "Demo");

        var replay = new PersonaSchedulingService(_root);
        var budget = replay.Budget("main", secondAt, null, [activation]);
        Assert.Equal(replay.Receipts("main").Sum(r => r.Tokens), budget.UsedTokens);
        Assert.Equal(34, budget.UsedTokens);
        Assert.Equal(2, budget.UsedSessions);
        Assert.Equal(34, budget.Personas[activation.PersonaId].UsedTokens);
        Assert.Equal(2, replay.TokenReceipts("Demo").Count);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
        }).Build();
        var tokenLedger = new ProjectTokenLedger(new AgentMessageBusStore(), configuration,
            new ProjectTokenReceiptReader(), personas: replay);
        var personaEntries = tokenLedger.LoadFreshSnapshot("Demo", Path.Combine(_root, "tasks")).Entries
            .Where(e => e.ParticipantId == "persona:operations-warden").ToArray();
        Assert.Equal(budget.UsedTokens, personaEntries.Sum(e => WorkspaceQuotaPolicy.ModelTokens(
            e.TokenUsage!.InputTokens, e.TokenUsage.OutputTokens,
            e.TokenUsage.CacheReadTokens, e.TokenUsage.CacheCreationTokens)));

        var thirdAt = secondAt.AddHours(6);
        var third = Assert.Single(replay.Sweep("main", thirdAt, null, [activation],
            Events(new PersonaTrigger(thirdAt, PersonaSchedulingService.ManualRunTrigger, "evt-three")), _ => Open));
        Assert.Equal("persona-allowance-exhausted", third.Reason);
        Assert.Equal(0, third.Tokens);
    }

    [Fact]
    public void Alarm_is_due_at_once_and_replays_once_while_waiting_for_capacity_and_grants()
    {
        var activation = Warden() with { Descriptor = Warden().Descriptor with
            { Alarms = ["gate-host.unreachable"] } };
        var store = new PersonaSchedulingService(_root);
        var first = Assert.Single(store.Sweep("main", Now, null, [activation],
            Events(new PersonaTrigger(Now, "gate-host.unreachable", "fact-a", 95)),
            _ => Open with { IdleHostIds = [] }));
        Assert.Equal((Now, "alarm", "runner-slot-unavailable"), (first.WindowEndUtc, first.WakeCause, first.Reason));
        Assert.Equal(95, first.FactFloors["fact-a"]);
        var restarted = new PersonaSchedulingService(_root);
        Assert.Equal(new PersonaWake(Now, "alarm"),
            PersonaSchedulingService.NextWake("main", activation, restarted.Receipts("main"), Now, TimeZoneInfo.Utc));
        var after = Now.AddHours(1);
        var next = restarted.Sweep("main", after, null, [activation],
            Events(new PersonaTrigger(Now, "gate-host.unreachable", "fact-a", 95),
                new PersonaTrigger(after, "gate-host.unreachable", "fact-b", 95)),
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
        var store = new PersonaSchedulingService(_root);
        var baseRun = Assert.Single(store.Sweep("main", Now, null, [activation], Events(), _ => Open));
        store.Complete("main", baseRun.Key, 1, 1, 0, 0, null);
        var alarms = Events(new PersonaTrigger(baseRun.WindowEndUtc, "gate-host.unreachable", "outage-1"));
        var alarm = Assert.Single(store.Sweep("main", Now, null, [activation], alarms, _ => Open));
        Assert.Equal((baseRun.WindowEndUtc, "alarm", PersonaOccurrenceStates.Admitted),
            (alarm.WindowEndUtc, alarm.WakeCause, alarm.State));
        Assert.NotEqual(baseRun.Key, alarm.Key);
    }

    [Fact]
    public void Workspace_limit_counts_persona_instances_even_when_they_share_one_role()
    {
        var activations = Enumerable.Range(1, 3).Select(i => Warden() with
            { PersonaId = "warden-" + i, RoleId = "operations-warden" }).ToArray();
        var triggers = activations.ToDictionary(a => a.PersonaId,
            a => (IReadOnlyList<PersonaTrigger>)[new PersonaTrigger(Now, PersonaSchedulingService.ManualRunTrigger, "evt-" + a.PersonaId)]);
        var store = new PersonaSchedulingService(_root);

        var receipts = store.Sweep("main", Now, null, activations, triggers,
            _ => Open with { IdleHostIds = ["host-a", "host-b", "host-c"] });

        Assert.Equal(2, receipts.Count(r => r.State == PersonaOccurrenceStates.Admitted));
        Assert.Equal("workspace-occurrences-full", Assert.Single(receipts.Where(r => r.State == PersonaOccurrenceStates.Waiting)).Reason);
        Assert.All(receipts, r => Assert.Equal("operations-warden", r.RoleId));
        Assert.Equal(3, store.Budget("main", Now, null, activations).Personas.Count);
    }

    [Fact]
    public void Model_selection_wait_keeps_the_occurrence_as_a_no_call_receipt()
    {
        var activation = Warden();
        var store = new PersonaSchedulingService(_root);
        var receipt = Assert.Single(store.Sweep("main", Now, null, [activation],
            Events(new PersonaTrigger(Now, PersonaSchedulingService.ManualRunTrigger, "evt-model")),
            _ => Open with { ModelReady = false }));

        Assert.Equal((PersonaOccurrenceStates.Waiting, "model-route-wait", 0),
            (receipt.State, receipt.Reason, receipt.Tokens));
    }

    [Fact]
    public void Deactivated_persona_keeps_its_week_usage_without_reserving_allowance()
    {
        var activation = Warden();
        var store = new PersonaSchedulingService(_root);
        var admitted = Assert.Single(store.Sweep("main", Now, null, [activation],
            Events(new PersonaTrigger(Now, PersonaSchedulingService.ManualRunTrigger, "evt-used")), _ => Open));
        store.Complete("main", admitted.Key, 4, 1, 0, 0, "Demo");

        var budget = store.Budget("main", Now, null,
            [activation with { State = PersonaStates.Inactive }]);

        Assert.Equal(5, budget.UsedTokens);
        Assert.Equal(5, budget.Personas[activation.PersonaId].UsedTokens);
        Assert.Equal(0, budget.Personas[activation.PersonaId].AllowanceTokens);
    }

    [Fact]
    public void Manual_run_trigger_needs_no_descriptor_opt_in_and_closes_its_window_at_the_request()
    {
        var activation = Warden() with { Descriptor = Warden().Descriptor with { Triggers = [] } };
        var store = new PersonaSchedulingService(_root);
        Assert.Empty(store.Sweep("main", Now, null, [activation],
            Events(new PersonaTrigger(Now.AddMinutes(-1), "deploy.completed", "evt-ignored")), _ => Open)
            .Where(r => r.TriggerRefs.Contains("evt-ignored")));

        var requested = Now.AddMinutes(-2);
        var receipt = Assert.Single(store.Sweep("main", Now, null, [activation],
            Events(new PersonaTrigger(requested, PersonaSchedulingService.ManualRunTrigger, "run-now:a")), _ => Open)
            .Where(r => r.TriggerRefs.Contains("run-now:a")));
        Assert.Equal((PersonaOccurrenceStates.Admitted, requested), (receipt.State, receipt.WindowEndUtc));
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<PersonaTrigger>> Events(params PersonaTrigger[] events)
        => new Dictionary<string, IReadOnlyList<PersonaTrigger>> { ["operations-warden"] = events };

    private static PersonaActivationV1 Warden()
    {
        var descriptor = new PersonaCatalogue().Find("operations-warden")!.Descriptor;
        return new PersonaActivationV1(descriptor.Id, PersonaSources.Catalogue, PersonaStates.Active, 1,
            descriptor.Revision, PersonaDescriptorDigest.Compute(descriptor), descriptor,
            new PersonaActivationSettingsV1(null, null, null), descriptor.Attributes, descriptor.Budget,
            descriptor.Scope, descriptor.Operations, Now.AddHours(-2), "owner", Now.AddHours(-1),
            null, null, []) { RoleId = descriptor.Id };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
