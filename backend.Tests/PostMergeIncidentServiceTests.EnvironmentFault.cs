using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-4760: develop stop from an environment fault, its owner question and stale incidents.</summary>
public sealed partial class PostMergeIncidentServiceTests
{
    [Fact]
    public void Owner_question_of_the_current_incident_appears_while_typed_incidents_are_open()
    {
        var (project, clock, _, _, _, store, service) = Setup();
        // An older typed incident (held quarantine) and an older legacy question stay open.
        Record(store, service, project, TypedRed() with { Id = "typed" });
        store.UpdateIncidents(project.Id, items => [.. items, new("legacy", "legacy-card", "FixForward", Now.AddDays(-9),
            null, null, ["Old.Tests.Fails"], [], OwnerAskedAtUtc: Now.AddDays(-9),
            OwnerQuestion: new([nameof(RedDevelopOwnerOption.RevertAttributedMerge),
                nameof(RedDevelopOwnerOption.KeepFixingForward), nameof(RedDevelopOwnerOption.SwitchProjectToStrict)],
                nameof(RedDevelopOwnerOption.KeepFixingForward), "Old.", "old-run", Tip))]);
        clock.Advance(TimeSpan.FromMinutes(5));
        var current = Red() with { Id = "current", StartedAtUtc = clock.GetUtcNow(), FinishedAtUtc = clock.GetUtcNow(),
            Failure = Red().Failure! with { Fingerprint = "962d4bf10feb910b", FailingTests = ["Current.Tests.Fails"] } };
        Record(store, service, project, current);
        Assert.NotNull(store.Read(project.Id).LineStop);

        clock.Advance(TimeSpan.FromMinutes(119));
        service.AskOwnerWhenOverdue(project);
        Assert.All(store.Read(project.Id).Incidents!, item => Assert.Empty(item.OwnerQuestions));

        clock.Advance(TimeSpan.FromMinutes(1));
        service.AskOwnerWhenOverdue(project);
        service.AskOwnerWhenOverdue(project);
        var incidents = store.Read(project.Id).Incidents!;
        Assert.Contains(incidents, item => item.TestId is not null && item.ResolvedAtUtc is null);
        var asked = Assert.Single(incidents, item => item.OwnerQuestions.Count > 0);
        Assert.Equal("962d4bf10feb910b", asked.Fingerprint);
        var question = Assert.Single(asked.OwnerQuestions);
        Assert.Equal("current", question.RedRunId);
        Assert.Contains(nameof(RedDevelopOwnerOption.LiftEnvironmentStop), question.Options);

        // The owner's row for the project is the current question with its options, not a legacy one.
        var facts = OwnerItems(project, store);
        var row = Assert.Single(AgentStudio.Operator.OperatorAttention.Project(facts,
            new AgentStudio.Operator.OperatorDecisionReader(true, _ => true)).Items);
        Assert.Contains("962d4bf10feb910b", row.Id);
        Assert.Contains(row.OwnerOptions!, option => option.Id == nameof(RedDevelopOwnerOption.LiftEnvironmentStop));
    }

    [Fact]
    public void A_stop_from_an_environment_fault_recommends_the_lift()
    {
        var (project, clock, _, _, _, store, service) = Setup();
        var red = Red() with
        {
            Envelope = new("0123456789abcdef", "fedcba9876543210", PostMergeEnvironmentFaultPolicy.UnavailableEnvelope,
                null, 3, "10.0.100", "backend-base=1", 0.2, 0.4),
        };
        Record(store, service, project, red);
        clock.Advance(TimeSpan.FromHours(2));
        service.AskOwnerWhenOverdue(project);
        var question = Assert.Single(Assert.Single(store.Read(project.Id).Incidents!).OwnerQuestions);
        Assert.Equal(nameof(RedDevelopOwnerOption.LiftEnvironmentStop), question.Recommended);
    }

    [Fact]
    public void Owner_lift_clears_the_stop_logs_actor_reason_and_run_and_requests_a_fresh_run()
    {
        var (project, clock, scanner, _, _, store, service) = Setup();
        var red = TypedRed(category: "base") with { Id = "213067d643674f17b3703bd4d0d661dc" };
        Record(store, service, project, red);
        var stopped = store.Read(project.Id);
        Assert.Equal("red", stopped.DevelopState);
        Assert.NotNull(stopped.LineStop);
        var repair = Assert.Single(stopped.Incidents!).RepairCardId;
        clock.Advance(TimeSpan.FromHours(1));

        var (lift, refusal) = service.LiftEnvironmentStop(project, null, "operator-agent",
            "kori-coding ran without the reference envelope", approvedBy: "owner-1", approvalId: "approval-1");

        Assert.Null(refusal);
        Assert.NotNull(lift);
        var state = store.Read(project.Id);
        Assert.Null(state.LineStop);
        Assert.Equal("inconclusive", state.DevelopState);
        Assert.Equal(red.Id, state.InconclusiveRunId);
        var logged = Assert.Single(state.StopLifts);
        Assert.Equal((red.Id, Tip, "operator-agent", "kori-coding ran without the reference envelope", "owner-1", "approval-1"),
            (logged.RunId, logged.TipSha, logged.Actor, logged.Reason, logged.ApprovedBy, logged.ApprovalId));
        Assert.Equal(stopped.LineStop, logged.LineStop);
        Assert.Equal(clock.GetUtcNow(), Assert.Single(state.Incidents!).ResolvedAtUtc);
        Assert.Equal(new PostMergeFreshRunRequest(Tip, clock.GetUtcNow(), "operator-agent",
            "kori-coding ran without the reference envelope") { LiftedRunId = red.Id }, state.FreshRun);
        Assert.Equal(TaskStates.Archive, scanner.FindJob(repair, project.StorageLocation)!.State);
        // The red receipt stays unchanged as evidence and the decision journal names the lift.
        Assert.Equal("red", state.Runs.Single(run => run.Id == red.Id).Status);
        Assert.Contains(Quarantines(store).Read(project.Id).IncidentLog, log => log.RunId == red.Id
            && log.Actions.Contains("LiftEnvironmentStop") && log.Principal == "operator-agent");

        // The periodic check does not stop the line again, and a second lift has nothing to lift.
        clock.Advance(TimeSpan.FromHours(3));
        service.AskOwnerWhenOverdue(project);
        Assert.Null(store.Read(project.Id).LineStop);
        Assert.Equal("develop-not-stopped", service.LiftEnvironmentStop(project, null, "owner", "again").Refusal);

        // The first measurement started after the request consumes it.
        var fresh = Green("fresh", clock.GetUtcNow());
        Record(store, service, project, fresh);
        Assert.Null(store.Read(project.Id).FreshRun);
    }

    [Fact]
    public void Owner_lift_refuses_an_older_red_receipt()
    {
        var (project, clock, _, _, _, store, service) = Setup();
        Record(store, service, project, TypedRed(category: "base") with { Id = "older" });
        clock.Advance(TimeSpan.FromMinutes(5));
        Record(store, service, project, TypedRed(category: "base") with { Id = "newer",
            StartedAtUtc = clock.GetUtcNow(), FinishedAtUtc = clock.GetUtcNow() });
        Assert.Equal("newer-red-receipt", service.LiftEnvironmentStop(project, "older", "owner", "envelope").Refusal);
        Assert.Equal("run-not-found", service.LiftEnvironmentStop(project, "missing", "owner", "envelope").Refusal);
        Assert.NotNull(store.Read(project.Id).LineStop);
        Assert.Empty(store.Read(project.Id).StopLifts);
    }

    [Fact]
    public void A_red_receipt_without_the_envelope_is_inconclusive_and_never_stops_the_line()
    {
        var (project, _, _, _, _, store, service) = Setup();
        var red = TypedRed(category: "base") with
        {
            Envelope = new("0123456789abcdef", "fedcba9876543210", PostMergeEnvironmentFaultPolicy.UnavailableEnvelope,
                null, 3, "10.0.100", "backend-base=1", 0.2, 0.4),
        };
        var normalized = PostMergeEnvironmentFault.Normalize(red);
        Assert.Equal("inconclusive", normalized.Status);
        Assert.False(normalized.FingerprintMatchesReference);
        Assert.StartsWith("Environment fault", normalized.Reason);
        // Deterministic, so a runner's repeated delivery matches the stored receipt.
        Assert.Equal(normalized, PostMergeEnvironmentFault.Normalize(red));
        Record(store, service, project, normalized);
        var state = store.Read(project.Id);
        Assert.Null(state.LineStop);
        Assert.NotEqual("red", state.DevelopState);
        Assert.DoesNotContain(state.Incidents ?? [], item => item.LineStopReason is not null);
    }

    [Fact]
    public void Throttled_failure_is_environment_evidence_even_with_typed_test_failures_and_replay()
    {
        var (project, _, _, _, _, store, service) = Setup();
        var red = TypedRed(category: "base");
        var memory = new TestMemoryEvidence(1000, 900, 935, 42, 12_500_000);
        var evidence = new PostMergeCommandMemory(new string('a', 64), 1, false, memory);
        Assert.Same(red, PostMergeEnvironmentFault.Normalize(red));
        Assert.Equal("red", PostMergeEnvironmentFault.Normalize(red with
            { CommandMemory = [evidence with { Memory = memory with { HighEvents = null } }] }).Status);
        var safe = PostMergeEnvironmentFault.Normalize(red with { CommandMemory = [evidence] });
        Assert.Equal("inconclusive", safe.Status);
        Assert.Contains("memory.high=900", safe.Reason);
        Assert.Contains("peak=935", safe.Reason);
        Assert.Contains("12.500 s", safe.Reason);
        Assert.Equal(safe, PostMergeEnvironmentFault.Normalize(safe));
        Record(store, service, project, safe);
        service.Apply(project, safe);
        var state = store.Read(project.Id);
        Assert.Equal("inconclusive", state.DevelopState);
        Assert.Null(state.LineStop);
        Assert.Empty(state.Incidents ?? []);
        Assert.Empty(service.ActiveQuarantines(project));
        Assert.Empty(service.ActiveHolds(project));
    }

    [Fact]
    public void Container_red_is_blocking_unless_the_canary_or_memory_failed()
    {
        var red = TypedRed(category: "base") with
        {
            Envelope = new("0123456789abcdef", "fedcba9876543210", "container", null, 3, null, "base=1", null, null),
        };
        Assert.True(PostMergeEnvironmentFaultPolicy.HostMayExecute("container", "unavailable"));
        Assert.Equal("red", PostMergeEnvironmentFault.Normalize(red).Status);
        Assert.Equal("inconclusive", PostMergeEnvironmentFault.Normalize(red with { EnvelopeCanaryPassed = false }).Status);
        var killed = PostMergeEnvironmentFault.Normalize(red with
        {
            CommandMemory = [new(new string('f', 64), 137, false, new(1000, null, null, 0, 0) { OomKills = 1 })],
        });
        Assert.Equal("inconclusive", killed.Status);
        Assert.Contains("memory failure", killed.Reason);
        Assert.Contains("OOM", killed.Reason);
    }

    [Fact]
    public void A_red_canary_marks_the_receipt_inconclusive_even_without_the_runner_flag()
    {
        var canary = "OrchestratorApi.Tests.TestEnvelopeCanaryTests.Test_process_has_the_declared_envelope";
        var red = TypedRed(category: "base", test: canary) with
        {
            Verdicts = [new("dotnet test", 1, false, FailedTests: [canary])],
        };
        var normalized = PostMergeEnvironmentFault.Normalize(red);
        Assert.Equal("inconclusive", normalized.Status);
        Assert.False(normalized.EnvelopeCanaryPassed);
        var green = Green("green", Now);
        Assert.Same(green, PostMergeEnvironmentFault.Normalize(green));
    }

    [Fact]
    public void An_incident_that_holds_nothing_closes_after_two_standard_envelope_passes()
    {
        var (project, clock, scanner, _, _, store, service) = Setup();
        // A failing last-green control makes the failure environment evidence: a repair card,
        // no hold and no stop. Before AGT-4760 no rule ever closed such an incident.
        var environment = Red() with
        {
            TestVerdicts = [new("Demo.Tests.Fails", "backend-routine", "routine",
                [new("initial", "fail", null, Tip), new("repeat", "fail", 10, Tip), new("control", "fail", 10, Tip)],
                "environment")],
        };
        Record(store, service, project, environment);
        var incident = Assert.Single(store.Read(project.Id).Incidents!);
        Assert.Null(incident.LineStopReason);
        Assert.Empty(service.ActiveQuarantines(project));

        clock.Advance(TimeSpan.FromHours(1));
        Record(store, service, project, Green("green-1", clock.GetUtcNow()));
        Assert.Null(Assert.Single(store.Read(project.Id).Incidents!).ResolvedAtUtc);

        clock.Advance(TimeSpan.FromHours(1));
        Record(store, service, project, Green("green-2", clock.GetUtcNow()));
        Assert.Equal(clock.GetUtcNow(), Assert.Single(store.Read(project.Id).Incidents!).ResolvedAtUtc);
        Assert.Equal(TaskStates.Archive, scanner.FindJob(incident.RepairCardId, project.StorageLocation)!.State);
    }

    private const string Canary = "OrchestratorApi.Tests.TestEnvelopeCanaryTests.Test_process_has_the_declared_envelope";

    private static PostMergeTestVerdict FailedTest(string test) => TypedRed(test: test).TestVerdicts![0];

    /// <summary>Applies the receipt and checks the disposition and actions, which the signal must not change.</summary>
    private PostMergeIncidentLogEntry EnvironmentEntry(PostMergeRunRecord run, bool hostEnvelopeUnavailable = false)
    {
        run = run with { Commands = run.Verdicts.Select(verdict => verdict.Command).ToArray() };
        var (project, _, _, _, _, store, service) = Setup();
        Assert.NotNull(store.Record(project.Id, run with { Status = "running", Verdicts = [], FinishedAtUtc = null }));
        var recorded = store.Record(project.Id, run, hostEnvelopeUnavailable: hostEnvelopeUnavailable);
        Assert.NotNull(recorded);
        service.Apply(project, recorded.Runs.Single(item => item.Id == run.Id));

        var state = store.Read(project.Id);
        Assert.Equal(("inconclusive", run.Id), (state.DevelopState, state.InconclusiveRunId));
        Assert.Null(state.LineStop);
        Assert.Empty(state.Incidents ?? []);
        Assert.Empty(service.ActiveQuarantines(project));
        var entry = Assert.Single(Quarantines(store).Read(project.Id).IncidentLog);
        Assert.Equal((run.Id + ":applied", "Environment", run.Id), (entry.DecisionId, entry.Class, entry.IncidentFingerprint));
        Assert.Equal([nameof(RedTestAction.MarkInconclusive)], entry.Actions);
        Assert.Empty(entry.HeldCards);
        Assert.StartsWith(PostMergeRunRecord.MissingEnvelopeReason, entry.Reason);
        return entry;
    }

    [Fact]
    public void A_failed_canary_is_named_with_the_other_failed_tests_and_its_time()
    {
        var others = Enumerable.Range(1, 7).Select(number => $"Demo.Tests.Fails{number}").ToArray();
        var entry = EnvironmentEntry(TypedRed() with
        {
            Failure = null,
            TestVerdicts = [.. others.Select(FailedTest), FailedTest(Canary)],
            // The two shards of the routine suite ran together, so only the longer one counts.
            Verdicts =
            [
                new("dotnet build", 0, false) { DurationMs = 60_000 },
                new("dotnet test --shard 1", 1, false, FailedTests: others) { DurationMs = 30_000, SuiteId = "routine" },
                new("dotnet test --shard 2", 0, false) { DurationMs = 40_000, SuiteId = "routine" },
                new("dotnet test", 1, false, FailedTests: [Canary]) { DurationMs = 5_000, SuiteId = "base" },
            ],
        });

        Assert.Equal(TestEnvelope.CanaryName, entry.Test);
        Assert.Contains("Signal: canary-failed.", entry.Reason);
        Assert.Contains($"Other failed tests: {string.Join(", ", others.Take(5))} and 2 more.", entry.Reason);
        Assert.DoesNotContain(others[5], entry.Reason);
        Assert.Contains("ended after at least 105 s of the run", entry.Reason);
    }

    [Fact]
    public void A_host_without_an_envelope_is_named_before_any_test()
    {
        var entry = EnvironmentEntry(TypedRed(), hostEnvelopeUnavailable: true);
        Assert.Equal("host envelope", entry.Test);
        Assert.Contains("Signal: host-envelope-unavailable. Other failed tests: Demo.Tests.Fails.", entry.Reason);
        Assert.Contains("time of the signal not recorded", entry.Reason);

        var both = TypedRed(test: Canary) with { HostEnvelopeUnavailable = true };
        Assert.Equal(PostMergeEnvelopeSignals.HostEnvelopeUnavailable, both.MissingEnvelopeSignal());
    }

    [Fact]
    public void An_ordinary_failure_in_the_envelope_is_not_an_environment_case()
    {
        var (project, _, _, _, _, store, service) = Setup();
        var red = TypedRed() with { EnvelopeCanaryPassed = true };
        Assert.Null(red.MissingEnvelopeSignal());
        Assert.False(red.HasMissingEnvelopeEvidence());
        Record(store, service, project, red);

        var journal = Quarantines(store).Read(project.Id).IncidentLog;
        Assert.DoesNotContain(journal, entry => entry.Class == "Environment" || entry.Reason.Contains("Signal:"));
        Assert.Equal("Applied", Assert.Single(journal, entry => entry.DecisionId == red.Id + ":applied").Class);
        var decision = Assert.Single(journal, entry => entry.Test == "Demo.Tests.Fails");
        Assert.Contains("StartHeld", decision.Actions);
        Assert.Equal("Demo.Tests.Fails", Assert.Single(store.Read(project.Id).Incidents!).TestId);
        Assert.Equal("red", store.Read(project.Id).Runs.Single().Status);
        Assert.Null(store.Read(project.Id).InconclusiveRunId);
    }

    [Fact]
    public void A_receipt_without_times_says_that_the_time_is_not_recorded()
    {
        var entry = EnvironmentEntry(TypedRed(test: Canary) with
        {
            Failure = null,
            Verdicts = [new("dotnet build", 0, false), new("dotnet test", 1, false, FailedTests: [Canary]) { DurationMs = 5_000 }],
        });
        Assert.Equal(TestEnvelope.CanaryName, entry.Test);
        Assert.Contains("Other failed tests: none.", entry.Reason);
        Assert.Contains("time of the signal not recorded", entry.Reason);
    }
}
