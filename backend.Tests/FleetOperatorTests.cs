using AgentStudio.Personas;
using AgentStudio.Quota;
using Xunit;

namespace AgentStudio.Tests;

public sealed class FleetOperatorTests
{
    private const string Workspace = "fleet-test";
    private static readonly DateTime Monday = new(2026, 11, 23, 8, 0, 0, DateTimeKind.Utc);
    private static readonly PersonaAdmissionFacts Ready = new(WorkspaceQuotaPolicy.Ok, true, ["runner"], false, true);

    [Fact]
    public void Schedule_is_utc_and_reserves_seven_daily_calls_and_one_investigation()
    {
        var store = new PersonaSchedulingService((string?)null);
        var activation = Fleet();
        for (var day = 0; day < 7; day++)
        {
            var at = Monday.AddDays(day);
            var row = Assert.Single(Run(store, activation, at), row => !PersonaSchedulingService.IsInvestigation(row));
            Assert.Equal(7_000, row.BudgetTokens);
            Assert.Equal(5, PersonaSchedulingService.Duration(row));
            Assert.Equal(PersonaOccurrenceStates.Admitted, row.State);
            Charge(store, row, at, 5_000, 1_000, 600, 400);
            Assert.Empty(Run(store, activation, at.AddMinutes(1)).Where(candidate =>
                !PersonaSchedulingService.IsInvestigation(candidate)));
        }
        var sunday = Monday.AddDays(6).AddMinutes(1);
        var investigation = Assert.Single(store.Receipts(Workspace), PersonaSchedulingService.IsInvestigation);
        Assert.Equal(15, PersonaSchedulingService.Duration(investigation));
        Charge(store, investigation, sunday, 7_000, 2_000, 600, 400);
        var budget = store.Budget(Workspace, sunday, null, [activation]);
        Assert.Equal((59_000L, 8), (budget.UsedTokens, budget.UsedSessions));
        Assert.Empty(Run(store, activation, sunday.AddHours(1)));
        Assert.Equal(0, store.Budget(Workspace, Monday.AddDays(7), null, [activation]).UsedTokens);
    }

    [Fact]
    public void Investigation_uses_its_own_model_ready_hosts()
    {
        var store = new PersonaSchedulingService((string?)null);
        var facts = Ready with
        {
            ModelReady = false,
            IdleHostIds = [],
            InvestigationIdleHostIds = ["investigation-runner"],
        };
        var rows = Run(store, Fleet(), Monday.AddDays(6), facts);
        var ordinary = Assert.Single(rows, row => !PersonaSchedulingService.IsInvestigation(row));
        Assert.Equal("model-route-wait", ordinary.Reason);
        var investigation = Assert.Single(rows, PersonaSchedulingService.IsInvestigation);
        Assert.Equal(PersonaOccurrenceStates.Admitted, investigation.State);
        Assert.Equal("investigation-runner", investigation.HostId);
    }

    [Theory]
    [InlineData("workspace-meter-unavailable")]
    [InlineData("ready-card-waiting")]
    [InlineData("grant-not-live")]
    [InlineData("allowances-exceed-pool")]
    [InlineData("persona-allowance-exhausted")]
    public void Refused_diagnosis_writes_a_stub_and_keeps_case_references(string reason)
    {
        var store = new PersonaSchedulingService((string?)null);
        var activation = Fleet();
        var facts = reason switch
        {
            "workspace-meter-unavailable" => Ready with { MeterComplete = false },
            "ready-card-waiting" => Ready with { ReadyCardWaiting = true },
            "grant-not-live" => Ready with { GrantLive = false },
            _ => Ready,
        };
        if (reason == "allowances-exceed-pool") store.SetBudget(Workspace, 59_999, 2);
        if (reason == "persona-allowance-exhausted") activation = activation with
            { Allowance = activation.Allowance with { TokensPerWeek = 6_999 } };
        var refused = Assert.Single(Run(store, activation, Monday, facts));
        Assert.Equal((PersonaOccurrenceStates.Waiting, reason, 0),
            (refused.State, refused.Reason, refused.ReservedTokens));
        Assert.Null(store.Claim(Workspace, refused.Key, "runner", Monday, "digest", "model"));
        var stub = new PersonaReportStore((string?)null).SaveStub(Workspace, refused, activation.Descriptor,
            [], store.Receipts(Workspace), Monday);
        Assert.Equal(("stub", reason), (stub.State, stub.Reason));
        Assert.Contains("case:current", stub.SourcesMissing);
    }

    [Fact]
    public void Unknown_charges_survive_restart_and_expiry_until_metered_completion()
    {
        var directory = Path.Combine(Path.GetTempPath(), "fleet-scheduling-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PersonaSchedulingService(directory);
            var activation = Fleet();
            var admitted = Assert.Single(Run(store, activation, Monday));
            var claim = store.Claim(Workspace, admitted.Key, "runner", Monday, "digest", "model")!;
            var restarted = new PersonaSchedulingService(directory);
            var expired = Assert.Single(Run(restarted, activation, Monday.AddMinutes(5)));
            Assert.Equal("persona-lease-expired", expired.Reason);
            Assert.Equal(7_000, restarted.Budget(Workspace, Monday, null, [activation]).UsedTokens);
            Assert.NotNull(restarted.Finish(Workspace, claim.Key, "runner", claim.ClaimToken!,
                false, "late-receipt", 1_000, 300, null, cacheRead: 200, cacheWrite: 100, usageMetered: true));
            Assert.Equal(1_600, restarted.Budget(Workspace, Monday, null, [activation]).UsedTokens);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Paused_stopped_and_empty_case_sets_do_not_admit_calls()
    {
        var store = new PersonaSchedulingService((string?)null);
        var activation = Fleet();
        Assert.Empty(Run(store, activation with { State = PersonaStates.Paused }, Monday));
        Assert.Empty(Run(store, activation with { State = PersonaStates.Inactive }, Monday));
        Assert.Empty(store.Sweep(Workspace, Monday, null, [activation],
            new Dictionary<string, IReadOnlyList<PersonaTrigger>>(), _ => Ready));
    }

    [Fact]
    public void Diagnosis_allows_cited_report_lines_and_refuses_action_shaped_output()
    {
        var activation = Fleet();
        const string area = FleetOperatorPolicy.Acceptance;
        var source = new PersonaGroundsSourceV1("case:one", "operator-case", "alpha", 100, "Unverified delivery.", true)
            { Area = area };
        var grounds = new PersonaGroundsV1(1, "key", activation.PersonaId, FleetOperatorPolicy.RoleId, Workspace,
            activation.DescriptorRevision, activation.DescriptorDigest, [source], []);
        var draft = new PersonaItemDraftV1(PersonaItemKinds.ReportLine, "Needs suite evidence", "The published tree is unverified.",
            "alpha", [new(source.Ref, true)], 1, 1, 0.9, "one", Area: area);
        Assert.Null(Validate(draft));
        Assert.Equal("fleet-diagnosis-only", Validate(draft with { Kind = PersonaItemKinds.DecisionRequest }));
        Assert.Equal("fleet-diagnosis-only", Validate(draft with { DraftPrompt = "change a setting" }));
        Assert.Equal("project-out-of-scope", Validate(draft with { Project = "beta" }));
        Assert.Equal("fleet-diagnosis-only", Validate(draft with { Area = FleetOperatorPolicy.Gates }));

        string? Validate(PersonaItemDraftV1 value)
            => PersonaOutputValidator.Validate(new([value]), grounds, activation, [], [], [], Monday);
    }

    private static IReadOnlyList<PersonaOccurrenceReceipt> Run(PersonaSchedulingService store,
        PersonaActivationV1 activation, DateTime at, PersonaAdmissionFacts? facts = null)
        => store.Sweep(Workspace, at, null, [activation],
            new Dictionary<string, IReadOnlyList<PersonaTrigger>>
            {
                [activation.PersonaId] = [new(at, FleetOperatorPolicy.DiagnosisTrigger, "case:current"),
                    new(at, PersonaSchedulingService.ManualRunTrigger, "manual:fixture")],
            }, _ => facts ?? Ready, TimeZoneInfo.CreateCustomTimeZone("test-offset", TimeSpan.FromHours(9), "test", "test"));

    private static void Charge(PersonaSchedulingService store, PersonaOccurrenceReceipt row, DateTime at,
        long input, long output, long cacheRead, long cacheWrite)
    {
        var claim = store.Claim(Workspace, row.Key, "runner", at, "digest", "model");
        Assert.NotNull(claim);
        var activation = Fleet();
        var grounds = new PersonaGroundsV1(1, row.Key, row.PersonaId, row.RoleId, Workspace,
            activation.DescriptorRevision, activation.DescriptorDigest, [], row.TriggerRefs);
        var completion = new PersonaLeaseCompletion("runner", Workspace, row.Key, claim.ClaimToken!, true,
            null, input, output, "model", CacheReadTokens: cacheRead, CacheWriteTokens: cacheWrite, UsageMetered: true);
        var staged = store.StageFleetCompletion(completion, at, finished => new(
            PersonaReportStore.BuildCompleted(finished, activation, grounds, [], at), grounds, []));
        Assert.NotNull(staged);
        store.FinishFleetPublication(staged);
    }

    private static PersonaActivationV1 Fleet()
    {
        var entry = new PersonaCatalogue().Find(FleetOperatorPolicy.RoleId)!;
        var d = entry.Descriptor;
        return new(d.Id, PersonaSources.Catalogue, PersonaStates.Shadow, 1, d.Revision, entry.Digest, d,
            new(null, null, null), d.Attributes, d.Budget, d.Scope, d.Operations, Monday.AddDays(-1), "owner",
            Monday.AddHours(1), null, null, []) { RoleId = d.Id };
    }
}
