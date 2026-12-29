extern alias Runner;

using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PostMergeAttributor = Runner::AgentRunner.PostMergeAttributor;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class PostMergeIncidentServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "post-merge-incidents-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);
    private const string Tip = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static string HostingFailure(string firstDuration, string secondDuration) => $$"""

        ..........
        ----------------------------------------------------------------------
        Ran 10 tests in {{firstDuration}}s

        OK

        SKIPPED test_nft_accepts_the_filled_in_firewall: nft needs root or a user namespace here
        s.........E.....................
        ======================================================================
        ERROR: test_the_traefik_chart_renders_the_values (__main__.HostingPackageTests.test_the_traefik_chart_renders_the_values)
        ----------------------------------------------------------------------
        Traceback (most recent call last):
          File "/home/agent/runner-work/.runner-state/post-merge/PROJ-002/deploy/k8s/tests/test_k8s_package.py", line 674, in test_the_traefik_chart_renders_the_values
            charts = [Path(named)] if named else sorted(K3S_CHARTS.glob("traefik-[0-9]*.tgz"))
                                                 ^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^
          File "/usr/lib/python3.12/pathlib.py", line 1096, in glob
            for p in selector.select_from(self):
                     ^^^^^^^^^^^^^^^^^^^^^^^^^^
          File "/usr/lib/python3.12/pathlib.py", line 168, in select_from
            if not parent_path.is_dir():
                   ^^^^^^^^^^^^^^^^^^^^
          File "/usr/lib/python3.12/pathlib.py", line 877, in is_dir
            return S_ISDIR(self.stat().st_mode)
                           ^^^^^^^^^^^
          File "/usr/lib/python3.12/pathlib.py", line 842, in stat
            return os.stat(self, follow_symlinks=follow_symlinks)
                   ^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^
        PermissionError: [Errno 13] Permission denied: '/var/lib/rancher/k3s/server/static/charts'

        ----------------------------------------------------------------------
        Ran 32 tests in {{secondDuration}}s

        FAILED (errors=1, skipped=1)

        """;

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Repeated_hosting_error_updates_one_repair(bool readNames, bool runnerEvidence)
    {
        var (project, _, scanner, _, _, store, service) = Setup();
        const string command = "python deploy/k8s/tests/test_k8s_package.py";
        const string name = "HostingPackageTests.test_the_traefik_chart_renders_the_values";
        PostMergeRunRecord Receipt(string tip, string output)
        {
            IReadOnlyList<string> tests = readNames ? PostMergeAttributor.FailedTests(output) : [];
            return Red() with
            {
                Id = tip, TipSha = tip, Commands = [command], Verdicts = [new(command, 1, false, output, tests)],
                Failure = runnerEvidence ? new(PostMergeAttributor.Fingerprint(tests, command, output),
                    tests, output, [], [], null, false, false) : null,
            };
        }

        var first = Receipt("05097a09", HostingFailure("0.739", "4.320"));
        var second = Receipt("5b0da2a6", HostingFailure("0.748", "4.205"));
        Record(store, service, project, first);
        var opened = Assert.Single(store.Read(project.Id).Incidents!);
        if (runnerEvidence) Assert.Equal(opened.Fingerprint, second.Failure!.Fingerprint);
        var card = Assert.Single(scanner.ScanAllJobs());
        if (readNames)
        {
            var prompt = File.ReadAllText(Path.Combine(card.FolderPath, "prompt.md"));
            Assert.Contains("Failing tests:\n- " + name + ":", prompt);
        }
        Record(store, service, project, second);
        service.Apply(project, second);
        var incident = Assert.Single(store.Read(project.Id).Incidents!);
        Assert.Equal(second.Id, incident.LatestEvidenceRunId);
        Assert.Equal(card.Id, Assert.Single(scanner.ScanAllJobs()).Id);
        Assert.Equal(card.Id, incident.RepairCardId);
        var updated = File.ReadAllText(Path.Combine(card.FolderPath, "prompt.md"));
        Assert.Contains("Ran 32 tests in 4.320s", updated);
        Assert.Single(updated.Split('\n'), line => line == "Ran 32 tests in 4.205s");
    }

    [Fact]
    public void Per_test_receipts_without_failure_evidence_ignore_elapsed_time()
    {
        var (project, _, _, _, _, store, service) = Setup();
        var red = TypedRed() with
        {
            Failure = null,
            Verdicts = [new("dotnet test", 1, false, HostingFailure("0.739", "4.320"))],
        };
        Record(store, service, project, red);
        var incident = Assert.Single(store.Read(project.Id).Incidents!);
        Assert.Equal(PostMergeAttributor.Fingerprint([], red.TestVerdicts!.Single().Test, HostingFailure("0.748", "4.205")),
            incident.Fingerprint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IdenticalRedReceiptsCreateOneCardAndGreenRecordsRedTime(bool noRelevantMerges)
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        var projectPath = project.StorageLocation;
        var failure = new PostMergeFailureEvidence("fingerprint", ["Demo.Tests.Fails"], "Failed Demo.Tests.Fails",
            noRelevantMerges ? [] : ["backend/Foo.cs"], noRelevantMerges ? [] : [Tip], null, false, false,
            NoRelevantMerges: noRelevantMerges);
        var red = new PostMergeRunRecord("red", "demo", "window", Tip, null, Now, Now, 1,
            ["dotnet test"], [new("dotnet test", 1, false)], "red", Now, Now, Failure: failure);
        store.Record(project.Id, red with { Status = "running", Verdicts = [], FinishedAtUtc = null });
        Assert.NotNull(store.Record(project.Id, red));
        // The terminal receipt may persist before card creation; the scheduled
        // check must resume that step without creating a second card.
        service.AskOwnerWhenOverdue(project);
        service.Apply(project, red);
        service.Apply(project, red);

        var opened = Assert.Single(store.Read(project.Id).Incidents!);
        Assert.Single(scanner.ScanAllJobs(), card => card.Id == opened.RepairCardId);
        var created = scanner.FindJob(opened.RepairCardId, projectPath)!;
        Assert.Equal(TaskStates.Ready, created.State);
        Assert.Equal(CliTypes.Codex, created.CliType);
        Assert.Equal(ModelIds.Gpt62Sol, created.Model);
        Assert.Equal("medium", created.ThinkingLevel);
        CardBriefAssert.HasSummaryAndSections(created);
        Assert.Null(opened.RedMinutes);
        if (noRelevantMerges)
        {
            var repair = scanner.FindJob(opened.RepairCardId, projectPath)!;
            var prompt = File.ReadAllText(Path.Combine(repair.FolderPath, "prompt.md"));
            Assert.Contains("environmental or flaky suspect", prompt);
            Assert.Contains("No merge is blamed", prompt);
            Assert.Contains("Attributed merge: unresolved", prompt);
            Assert.DoesNotContain("Suspects: " + Tip, prompt);
        }

        clock.Advance(TimeSpan.FromHours(2));
        service.AskOwnerWhenOverdue(project);
        service.AskOwnerWhenOverdue(project);
        // AGT-4760: the stopped line asks the owner once; the timer leaves the repair and its lane in place.
        var asked = Assert.Single(store.Read(project.Id).Incidents!);
        Assert.False(asked.Escalated);
        Assert.Equal(clock.GetUtcNow(), asked.OwnerAskedAtUtc);
        Assert.Null(asked.OwnerQuestion);
        Assert.Equal(RedDevelopRepairPolicy.StoppedLineQuestionReason, Assert.Single(asked.OwnerQuestions).Reason);
        Assert.Equal(TaskStates.Ready, scanner.FindJob(opened.RepairCardId, projectPath)!.State);
        Assert.Null(store.Read(project.Id).AttributionEscalatedTaskId);
        Assert.DoesNotContain(ReviewDecisionLog.ReadAll(_root, project.DisplayName),
            record => record.JobId == opened.RepairCardId);
        Assert.Contains(nameof(RedDevelopOwnerOption.LiftEnvironmentStop),
            Assert.Single(OwnerItems(project, store)).OwnerOptions!.Select(option => option.Id));
        clock.Advance(TimeSpan.FromMinutes(37));
        var green = red with { Id = "green", Status = "green", Verdicts = [new("dotnet test", 0, false)],
            StartedAtUtc = Now.AddMinutes(156), FinishedAtUtc = Now.AddMinutes(157), Failure = null };
        store.Record(project.Id, green with { Status = "running", Verdicts = [], FinishedAtUtc = null });
        Assert.NotNull(store.Record(project.Id, green));
        service.Apply(project, green);
        var closed = Assert.Single(store.Read(project.Id).Incidents!);
        Assert.Equal(157, closed.RedMinutes);
        Assert.Equal(green.FinishedAtUtc, closed.ResolvedAtUtc);
    }

    [Theory]
    [InlineData(TaskStates.AutoReview)]
    [InlineData(TaskStates.HumanReview)]
    [InlineData(TaskStates.Completed)]
    [InlineData(TaskStates.Archive)]
    public void Overdue_receipt_and_poll_leave_delivery_owned_repairs_in_place(string lane)
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        var repair = mutations.CreateJob(new AgentStudio.Shared.CreateTaskRequest
        {
            Project = project.Id, Title = "Repair in delivery", TargetState = lane,
        })!;
        var red = Red();
        store.Record(project.Id, red with { Status = "running", FinishedAtUtc = null });
        store.Record(project.Id, red);
        store.UpdateIncidents(project.Id, _ => [new("fingerprint", repair, "FixForward", Now,
            null, null, [], [])]);
        clock.Advance(TimeSpan.FromHours(3));

        service.Apply(project, red);
        service.AskOwnerWhenOverdue(project);

        service.Apply(project, red);
        service.AskOwnerWhenOverdue(project);

        Assert.Equal(lane, scanner.FindJob(repair, project.StorageLocation)!.State);
        var incident = Assert.Single(store.Read(project.Id).Incidents!);
        Assert.False(incident.Escalated);
        // AGT-4760: a line stopped for three hours asks the owner exactly once and moves no card.
        Assert.Equal(RedDevelopRepairPolicy.StoppedLineQuestionReason, Assert.Single(incident.OwnerQuestions).Reason);
        Assert.DoesNotContain(ReviewDecisionLog.ReadAll(_root, project.DisplayName), row => row.JobId == repair);
        Assert.Single(OwnerItems(project, store));
    }

    [Fact]
    public void A_clean_independent_suspect_routes_to_a_revert_card()
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        var red = Red() with
        {
            Failure = new("fingerprint", ["Demo.Tests.Fails"], "failure", ["backend/Foo.cs"], [Tip], Tip, true, false),
        };
        store.Record(project.Id, red with { Status = "running", FinishedAtUtc = null });
        store.Record(project.Id, red);
        service.Apply(project, red);
        clock.Advance(TimeSpan.FromHours(2));
        service.AskOwnerWhenOverdue(project);

        var incident = Assert.Single(store.Read(project.Id).Incidents!);
        Assert.Equal(nameof(RedDevelopRepairAction.Revert), incident.Action);
        Assert.Null(incident.OwnerQuestion);
        // AGT-4760: the stopped line's question recommends the clean revert.
        Assert.Equal(nameof(RedDevelopOwnerOption.RevertAttributedMerge), Assert.Single(incident.OwnerQuestions).Recommended);
    }

    [Fact]
    public void Each_incident_keeps_its_own_clock()
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        var first = Red();
        store.Record(project.Id, first with { Status = "running", FinishedAtUtc = null });
        store.Record(project.Id, first);
        service.Apply(project, first);
        clock.Advance(TimeSpan.FromMinutes(90));
        var second = first with
        {
            Id = "red-2", StartedAtUtc = clock.GetUtcNow(), FinishedAtUtc = clock.GetUtcNow(),
            Failure = first.Failure! with { Fingerprint = "other", FailingTests = ["Other.Tests.Fails"] },
        };
        store.Record(project.Id, second with { Status = "running", FinishedAtUtc = null });
        store.Record(project.Id, second);
        service.Apply(project, second);
        clock.Advance(TimeSpan.FromMinutes(30));
        service.AskOwnerWhenOverdue(project);

        var incidents = store.Read(project.Id).Incidents!;
        Assert.Equal(Now, incidents.Single(item => item.Fingerprint == "fingerprint").FirstRedAtUtc);
        Assert.Equal(Now.AddMinutes(90), incidents.Single(item => item.Fingerprint == "other").FirstRedAtUtc);
        Assert.Null(incidents.Single(item => item.Fingerprint == "other").OwnerAskedAtUtc);
        Assert.Empty(OwnerItems(project, store));
    }

    [Theory]
    [InlineData(TaskStates.Completed, false)]
    [InlineData(TaskStates.Archive, false)]
    [InlineData(TaskStates.AutoReview, true)]
    [InlineData(TaskStates.HumanReview, true)]
    public void A_recurring_fingerprint_never_pulls_a_delivery_or_settled_repair_back(string lane, bool attaches)
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        var prior = mutations.CreateJob(new AgentStudio.Shared.CreateTaskRequest
        {
            Project = project.Id, Title = "Repair red develop: fingerprint", TargetState = lane,
            CreationSource = HumanReviewEscalationCategories.PostMergeRepairCreationSource,
        })!;
        var red = Red();
        store.Record(project.Id, red with { Status = "running", FinishedAtUtc = null });
        store.Record(project.Id, red);

        service.Apply(project, red);

        Assert.Equal(lane, scanner.FindJob(prior, project.StorageLocation)!.State);
        var incident = Assert.Single(store.Read(project.Id).Incidents!);
        if (attaches) Assert.Equal(prior, incident.RepairCardId);
        else
        {
            Assert.NotEqual(prior, incident.RepairCardId);
            Assert.Equal(TaskStates.Ready, scanner.FindJob(incident.RepairCardId, project.StorageLocation)!.State);
        }
    }

    private static IReadOnlyList<AgentStudio.Operator.OperatorDecisionFact> OwnerItems(ProjectRecord project,
        PostMergeRunStore store)
        => new AgentStudio.Operator.OperatorPostMergeRedIncidentFactSource(
            () => [(project.DisplayName, store.Read(project.Id))]).Collect(Now.UtcDateTime);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_revert_recommendation_and_green_receipt_do_not_prove_the_original_was_reverted(bool alreadyResolved)
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        var original = mutations.CreateJob(new AgentStudio.Shared.CreateTaskRequest
        {
            Project = project.Id, Title = "Completed suspect", TargetState = TaskStates.Completed,
        })!;
        var repair = mutations.CreateJob(new AgentStudio.Shared.CreateTaskRequest
        {
            Project = project.Id, Title = "Fix forward despite old revert recommendation", TargetState = TaskStates.HumanReview,
        })!;
        store.UpdateIncidents(project.Id, _ => [new("fingerprint", repair, "Revert", Now,
            alreadyResolved ? Now : null, Tip, ["Demo.Tests.Fails"], [], OriginalTaskId: original)]);
        if (!alreadyResolved)
            service.Apply(project, Red() with { Status = "green", Failure = null, FinishedAtUtc = Now });
        service.AskOwnerWhenOverdue(project);

        Assert.Equal(TaskStates.Completed, scanner.FindJob(original, project.StorageLocation)!.State);
        Assert.False(Assert.Single(store.Read(project.Id).Incidents!).OriginalReopened);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Guardian_receipts_are_shadow_by_default_and_owner_live_switch_attributes_mutations(bool live)
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        var guardian = new AgentStudio.TeamMembers.LineGuardianStore(Path.Combine(store.Root, "..", "line-guardian"));
        if (live)
        {
            EnableLiveGuardian(guardian, project.Id, clock.GetUtcNow());
            Assert.Null(mutations.CreateJob(new()
            {
                Project = project.Id,
                Title = "Untrusted repair request",
                CreationSource = HumanReviewEscalationCategories.PostMergeRepairCreationSource,
                CreatedBy = AgentStudio.TeamMembers.LineGuardianStore.Principal(project.Id),
            }));
        }
        Record(store, service, project, TypedRed());
        var entry = Assert.Single(service.ActiveQuarantines(project));
        var expected = live ? AgentStudio.TeamMembers.LineGuardianStore.Principal(project.Id) : "system:post-merge";
        Assert.Equal(expected, entry.StartedBy);
        Assert.Equal(expected, scanner.FindJob(entry.Card, project.StorageLocation)!.CreatedBy);
        Assert.Equal(expected, Assert.Single(Quarantines(store).Read(project.Id).Audit).Actor);
        var comparison = Assert.Single(guardian.Read(project.Id).Decisions);
        Assert.Equal(!live, comparison.Shadow);
        Assert.Equal(expected, Assert.Single(Quarantines(store).Read(project.Id).IncidentLog,
            log => log.Test == entry.Test).Principal);
        var request = service.RequestGuardianOperation(project, "red", "Demo.Tests.Fails", "quarantine.lift");
        Assert.NotNull(request);
        Assert.Null(entry.LiftedAtUtc);
    }

    [Fact]
    public void Guardian_base_quarantine_request_creates_owner_item_without_applying_it()
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        Record(store, service, project, TypedRed(category: "base"));
        var item = service.RequestGuardianOperation(project, "red", "Demo.Tests.Fails", "quarantine.hold.start");
        Assert.NotNull(item);
        Assert.Equal("Refuse", item.Recommended);
        Assert.Equal(1, item.UseCap);
        Assert.Equal(clock.GetUtcNow().AddHours(24), item.ExpiresAt);
        Assert.Empty(service.ActiveQuarantines(project));
    }

    [Theory]
    [InlineData("green")]
    [InlineData("inconclusive")]
    public void Running_and_terminal_receipts_each_have_a_guardian_observation(string terminalStatus)
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        var green = Green("green", clock.GetUtcNow());
        service.Apply(project, green with { Status = "running", FinishedAtUtc = null });
        service.Apply(project, green with { Status = terminalStatus });
        var guardian = new AgentStudio.TeamMembers.LineGuardianStore(Path.Combine(store.Root, "..", "line-guardian"));
        Assert.Equal(2, guardian.Read(project.Id).Decisions.Count);
        Assert.Equal(2, guardian.Read(project.Id).Decisions.Select(d => d.Log.DecisionId).Distinct().Count());
    }

    [Fact]
    public void Routine_twice_red_is_green_with_one_held_entry_one_first_repair_and_one_log()
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        mutations.CreateJob(new AgentStudio.Shared.CreateTaskRequest
            { Project = project.Id, Title = "Waiting", TargetState = TaskStates.Preparation, Order = -10 });
        var red = TypedRed();
        Record(store, service, project, red);
        service.Apply(project, red);
        var entry = Assert.Single(service.ActiveQuarantines(project));
        Assert.Equal("held", entry.Kind);
        Assert.Equal("green", store.Read(project.Id).DevelopState);
        Assert.Null(store.Read(project.Id).LineStop);
        var repair = scanner.FindJob(entry.Card, project.StorageLocation)!;
        Assert.Equal("Repair red test: Demo.Tests.Fails", repair.Title);
        CardBriefAssert.HasSummaryAndSections(repair);
        Assert.Equal(CliTypes.Codex, repair.CliType);
        Assert.Equal(ModelIds.Gpt62Sol, repair.Model);
        Assert.Equal("medium", repair.ThinkingLevel);
        Assert.Equal(TaskStates.Ready, repair.State);
        Assert.Equal(repair.Id, scanner.ScanAllJobs().Where(card => card.State == TaskStates.Ready).MinBy(card => card.Order)!.Id);
        var quarantine = Quarantines(store).Read(project.Id);
        var decision = Assert.Single(quarantine.IncidentLog, log => log.Test == entry.Test);
        Assert.True(decision.Reason.Length <= 280);
        Assert.Single(quarantine.Audit);
    }

    [Fact]
    public void Base_twice_red_keeps_the_line_stopped_after_sixty_minutes()
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        var red = TypedRed(category: "base");
        Record(store, service, project, red);
        Assert.Empty(service.ActiveQuarantines(project));
        Assert.Equal("red", store.Read(project.Id).DevelopState);
        Assert.Contains("Demo.Tests.Fails", store.Read(project.Id).LineStop);
        clock.Advance(TimeSpan.FromHours(1));
        service.AskOwnerWhenOverdue(project);
        service.AskOwnerWhenOverdue(project);
        var incident = Assert.Single(store.Read(project.Id).Incidents!);
        Assert.Empty(incident.OwnerQuestions);
        Assert.NotNull(store.Read(project.Id).LineStop);
        Assert.Empty(OwnerItems(project, store));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Lift_requires_two_covering_greens_and_relapse_routes_a_new_repair(bool containsRepair, bool live)
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup(containsRepair);
        if (live)
        {
            var guardian = new AgentStudio.TeamMembers.LineGuardianStore(Path.Combine(store.Root, "..", "line-guardian"));
            EnableLiveGuardian(guardian, project.Id, clock.GetUtcNow());
        }
        Record(store, service, project, TypedRed());
        var entry = Assert.Single(service.ActiveQuarantines(project));
        clock.Advance(TimeSpan.FromMinutes(1));
        Record(store, service, project, Green("unrelated", clock.GetUtcNow(), "other-suite"));
        Record(store, service, project, Green("green-1", clock.GetUtcNow()));
        Assert.Single(service.ActiveQuarantines(project));
        clock.Advance(TimeSpan.FromMinutes(1));
        Record(store, service, project, Green("green-2", clock.GetUtcNow()));
        if (!containsRepair)
        {
            Assert.Single(service.ActiveQuarantines(project));
            return;
        }
        Assert.Empty(service.ActiveQuarantines(project));
        var lifted = Assert.Single(Quarantines(store).Read(project.Id).Entries);
        Assert.Equal(["green-1", "green-2"], lifted.LiftEvidence);
        clock.Advance(TimeSpan.FromDays(1));
        Record(store, service, project, TypedRed() with
            { Id = "relapse", StartedAtUtc = clock.GetUtcNow(), FinishedAtUtc = clock.GetUtcNow() });
        var relapse = Assert.Single(service.ActiveQuarantines(project));
        Assert.NotEqual(entry.Card, relapse.Card);
        var incident = store.Read(project.Id).Incidents!.Single(item => item.ResolvedAtUtc is null);
        Assert.Empty(incident.OwnerQuestions);
    }

    private static void EnableLiveGuardian(AgentStudio.TeamMembers.LineGuardianStore guardian, string projectId, DateTimeOffset now)
    {
        guardian.SetLive(projectId, false, "owner", true, now.AddDays(-7));
        guardian.SetLive(projectId, true, "owner", true, now);
    }

    [Fact]
    public void Owner_lift_before_first_poll_requires_a_new_failure_for_relapse()
    {
        var (project, clock, scanner, _, _, store, service) = Setup();
        var red = TypedRed();
        Record(store, service, project, red);
        var quarantines = Quarantines(store);
        var entry = Assert.Single(service.ActiveQuarantines(project));
        clock.Advance(TimeSpan.FromMinutes(1));
        var lifted = quarantines.Lift(project.Id, entry.Id, "owner", true, [], [], clock.GetUtcNow());
        service.CloseLifted(project, lifted);

        service.AskOwnerWhenOverdue(project);
        clock.Advance(TimeSpan.FromHours(2));
        service.AskOwnerWhenOverdue(project);
        service.Apply(project, red);

        Assert.Empty(service.ActiveQuarantines(project));
        Assert.Single(quarantines.Read(project.Id).Entries);
        Assert.Single(scanner.ScanAllJobsWithArchive());
        var closed = Assert.Single(store.Read(project.Id).Incidents!);
        Assert.Equal(lifted.LiftedAtUtc, closed.ResolvedAtUtc);
        Assert.Equal(red.Id, closed.LatestEvidenceRunId);

        var relapse = red with { Id = "post-lift", StartedAtUtc = clock.GetUtcNow(), FinishedAtUtc = clock.GetUtcNow() };
        Record(store, service, project, relapse);
        service.CloseLifted(project, lifted);
        service.Apply(project, red);
        var active = Assert.Single(store.Read(project.Id).Incidents!, item => item.ResolvedAtUtc is null);
        Assert.Equal(relapse.Id, active.LatestEvidenceRunId);
        Assert.NotEqual(entry.Card, Assert.Single(service.ActiveQuarantines(project)).Card);
    }

    [Fact]
    public void Poll_after_restart_recovers_a_terminal_receipt_even_with_an_open_incident()
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        Record(store, service, project, TypedRed());
        var first = Assert.Single(service.ActiveQuarantines(project));
        states.MoveJob(first.Card, TaskStates.Progress, project.StorageLocation);
        store.UpdateIncidents(project.Id, items => [Assert.Single(items) with { LatestEvidenceRunId = null }]);
        clock.Advance(TimeSpan.FromMinutes(1));
        var red = TypedRed(test: "Demo.Tests.Second") with
        {
            Id = "unapplied", StartedAtUtc = clock.GetUtcNow(), FinishedAtUtc = clock.GetUtcNow(),
            Failure = Red().Failure! with { FailingTests = ["Demo.Tests.Second"] },
        };
        Assert.NotNull(store.Record(project.Id, red with { Status = "running", Verdicts = [], FinishedAtUtc = null }));
        Assert.NotNull(store.Record(project.Id, red));

        store = new PostMergeRunStore(store.Root);
        service = new PostMergeIncidentService(store, mutations, scanner, states, clock,
            NullLogger<PostMergeIncidentService>.Instance);
        service.AskOwnerWhenOverdue(project);
        Assert.Equal("green", store.Read(project.Id).DevelopState);
        Assert.Equal(2, service.ActiveQuarantines(project).Count);
        service.AskOwnerWhenOverdue(project);
        service.Apply(project, red);

        Assert.Equal(2, service.ActiveQuarantines(project).Count);
        Assert.Equal(2, scanner.ScanAllJobsWithArchive().Count());
        Assert.Equal(2, store.Read(project.Id).Incidents!.Count);
        Assert.Single(Quarantines(store).Read(project.Id).Audit, row => row.After.Test == "Demo.Tests.Second");
        clock.Advance(TimeSpan.FromHours(24));
        service.AskOwnerWhenOverdue(project);
        Assert.Equal(1, Quarantines(store).Read(project.Id).Entries.Single(entry => entry.Id == first.Id).Renewals);
    }

    [Fact]
    public void Poll_finishes_a_persisted_lift_and_does_not_apply_a_pre_lift_failure()
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        var initial = TypedRed();
        Record(store, service, project, initial);
        var entry = Assert.Single(service.ActiveQuarantines(project));
        clock.Advance(TimeSpan.FromMinutes(1));
        var unapplied = initial with { Id = "pre-lift", StartedAtUtc = clock.GetUtcNow(), FinishedAtUtc = clock.GetUtcNow() };
        Assert.NotNull(store.Record(project.Id, unapplied with { Status = "running", Verdicts = [], FinishedAtUtc = null }));
        Assert.NotNull(store.Record(project.Id, unapplied));
        var lifted = Quarantines(store).Lift(project.Id, entry.Id, "owner", true, [], [], clock.GetUtcNow());

        service = new PostMergeIncidentService(new PostMergeRunStore(store.Root), mutations, scanner, states, clock,
            NullLogger<PostMergeIncidentService>.Instance);
        service.AskOwnerWhenOverdue(project);
        service.AskOwnerWhenOverdue(project);

        Assert.Equal("green", store.Read(project.Id).DevelopState);
        Assert.Empty(service.ActiveQuarantines(project));
        Assert.Single(scanner.ScanAllJobsWithArchive());
        var incident = Assert.Single(store.Read(project.Id).Incidents!);
        Assert.Equal(lifted.LiftedAtUtc, incident.ResolvedAtUtc);
        Assert.Equal(initial.Id, incident.LatestEvidenceRunId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Later_unrelated_receipt_does_not_strand_a_persisted_failure(bool deliverLaterReceipt)
    {
        var (project, clock, scanner, mutations, states, store, _) = Setup();
        var first = TypedRed();
        Assert.NotNull(store.Record(project.Id, first with { Status = "running", Verdicts = [], FinishedAtUtc = null }));
        Assert.NotNull(store.Record(project.Id, first));

        clock.Advance(TimeSpan.FromMinutes(1));
        var second = TypedRed(test: "Demo.Tests.Second") with
        {
            Id = "later", StartedAtUtc = clock.GetUtcNow(), FinishedAtUtc = clock.GetUtcNow(),
            Failure = Red().Failure! with { Fingerprint = "second", FailingTests = ["Demo.Tests.Second"] },
        };
        Assert.NotNull(store.Record(project.Id, second with { Status = "running", Verdicts = [], FinishedAtUtc = null }));
        Assert.NotNull(store.Record(project.Id, second));

        store = new PostMergeRunStore(store.Root);
        var service = new PostMergeIncidentService(store, mutations, scanner, states, clock,
            NullLogger<PostMergeIncidentService>.Instance);
        if (deliverLaterReceipt) service.Apply(project, second);
        else service.AskOwnerWhenOverdue(project);

        Assert.Equal(new[] { first.Id, second.Id }, store.Read(project.Id).Incidents!.Select(item => item.LatestEvidenceRunId));
        service.AskOwnerWhenOverdue(project);
        service.Apply(project, first);
        service.Apply(project, second);
        Assert.Equal(2, service.ActiveQuarantines(project).Count);
        Assert.Equal(2, scanner.ScanAllJobsWithArchive().Count());
        var quarantine = Quarantines(store).Read(project.Id);
        Assert.Equal(2, quarantine.Audit.Count);
        Assert.Equal(new[] { "red:applied", "later:applied" }, quarantine.IncidentLog
            .Where(log => log.Class == "Applied").Select(log => log.DecisionId));
        Assert.Equal("green", store.Read(project.Id).DevelopState);
    }

    [Fact]
    public void Sharded_covering_receipts_lift_even_when_filters_are_rewritten()
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup(containsRepair: true);
        Record(store, service, project, TypedRed());
        foreach (var id in new[] { "shard-1", "shard-2" })
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            const string command = "dotnet test --no-build --filter Category!=MachineBound";
            var shards = Runner::AgentRunner.PostMergeShards.Commands(command,
                ["Demo.Tests", "Other.Tests"], 2, Path.Combine(_root, "post-merge-" + id));
            Record(store, service, project, Green(id, clock.GetUtcNow()) with
            {
                Commands = [command],
                Verdicts = shards.Select(shard => new PostMergeCommandVerdict(shard, 0, false)
                    { SuiteId = "backend-routine" }).ToArray(),
                Envelope = new("a", "b", "worker", null, 2, null, "backend-routine=2", null, null),
                SuiteSelection = new(["backend-routine"], [], [])
                    { SuiteCommands = new Dictionary<string, string> { ["backend-routine"] = command } },
            });
        }
        Assert.Empty(service.ActiveQuarantines(project));
    }

    [Fact]
    public void Fourth_held_test_stops_line_without_raising_the_cap()
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        for (var i = 1; i <= 4; i++)
        {
            var red = TypedRed(test: "Tests.Fail" + i) with { Id = "red-" + i };
            Record(store, service, project, red);
        }
        Assert.Equal(3, service.ActiveQuarantines(project).Count);
        Assert.NotNull(store.Read(project.Id).LineStop);
        Assert.Empty(store.Read(project.Id).Incidents!.SelectMany(item => item.OwnerQuestions));
        Assert.Contains(Quarantines(store).Read(project.Id).IncidentLog, log => log.Actions.Contains("LineStop"));
    }

    [Theory]
    [InlineData("command")]
    [InlineData("per-test")]
    [InlineData("failure-list")]
    [InlineData("host-report")]
    public void Missing_reference_envelope_disqualifies_the_whole_receipt(string source)
    {
        const string canary = "OrchestratorApi.Tests.TestEnvelopeCanaryTests.Test_process_has_the_declared_envelope";
        var (project, _, _, _, _, store, service) = Setup();
        var red = TypedRed(category: "base");
        red = source switch
        {
            "command" => red with { Verdicts = [new("dotnet test", 1, false, FailedTests: [canary])] },
            "per-test" => red with { TestVerdicts = [.. red.TestVerdicts!, TypedRed("base", canary).TestVerdicts![0]] },
            "failure-list" => red with { Failure = red.Failure! with { FailingTests = [canary] }, TestVerdicts = null },
            _ => red with { EnvelopeCanaryPassed = false },
        };
        Record(store, service, project, red);
        var state = store.Read(project.Id);
        Assert.Equal("inconclusive", state.DevelopState);
        Assert.Equal("Run had no reference envelope.", state.InconclusiveReason);
        Assert.Null(state.LineStop);
        Assert.Null(state.LastWindowTipSha);
        Assert.Empty(state.Incidents!);
        Assert.Empty(service.ActiveQuarantines(project));
        Assert.False(new AgentStudio.OrchestrationDecisions.PostMergeVerification(Tip, "window").IsMeasuredBy(red));
        Assert.Null(PostMergeCoveragePolicy.LastMeasurement(state));
    }

    [Fact]
    public void Flaky_third_distinct_run_starts_report_only_and_environment_remains_inconclusive()
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        for (var i = 1; i <= 3; i++)
        {
            var run = TypedRed() with { Id = "flaky-" + i, Status = "green", Failure = null,
                Verdicts = [new("dotnet test", 0, false, FlakyTests: ["Demo.Tests.Fails"])],
                TestVerdicts = [new("Demo.Tests.Fails", "backend-routine", "routine",
                    [new("initial", "fail", null, Tip), new("repeat", "pass", 1, Tip)], "flaky")] };
            Record(store, service, project, run);
            if (i < 3) Assert.Empty(service.ActiveQuarantines(project));
        }
        Assert.Equal("report-only", Assert.Single(service.ActiveQuarantines(project)).Kind);
        Assert.Equal("green", store.Read(project.Id).DevelopState);
        var environment = TypedRed(test: "Environment.Fail") with { Id = "environment", Status = "inconclusive", EnvelopeCanaryPassed = false };
        Record(store, service, project, environment);
        Assert.Equal("environment", store.Read(project.Id).InconclusiveRunId);
        Assert.Null(store.Read(project.Id).LineStop);
        var guardian = new AgentStudio.TeamMembers.LineGuardianStore(Path.Combine(store.Root, "..", "line-guardian"));
        var comparison = Assert.Single(guardian.Read(project.Id).Decisions, item => item.Log.RunId == environment.Id
            && item.Log.Test == TestEnvelope.CanaryName);
        Assert.Equal(RedTestClassification.Environment, comparison.Applied.Classification);
        Assert.Equal(RedTestClassification.Environment, comparison.Guardian.Classification);
    }

    [Fact]
    public void Ladder_renews_once_then_preserves_the_evidence_floor_after_unrelated_green()
    {
        var (project, clock, scanner, mutations, states, store, service) = Setup();
        Record(store, service, project, TypedRed());
        var entry = Assert.Single(service.ActiveQuarantines(project));
        states.MoveJob(entry.Card, TaskStates.Ready, project.StorageLocation);
        states.MoveJob(entry.Card, TaskStates.Progress, project.StorageLocation);
        clock.Advance(TimeSpan.FromMinutes(1));
        Record(store, service, project, Green("unrelated", clock.GetUtcNow(), "other-suite"));
        clock.Advance(TimeSpan.FromHours(24));
        service.AskOwnerWhenOverdue(project);
        Assert.Equal(1, Quarantines(store).Read(project.Id).Entries.Single().Renewals);
        clock.Advance(TimeSpan.FromHours(24));
        service.AskOwnerWhenOverdue(project);
        service.AskOwnerWhenOverdue(project);
        // No ladder question; only the stopped line's single owner question (AGT-4760).
        Assert.Equal(RedDevelopRepairPolicy.StoppedLineQuestionReason,
            Assert.Single(store.Read(project.Id).Incidents!.Single().OwnerQuestions).Reason);
        Assert.NotNull(store.Read(project.Id).LineStop);
        Assert.Equal(1, Quarantines(store).Read(project.Id).Entries.Single().Renewals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Guardian_request_uses_the_recorded_incident_identity_after_the_log_fingerprint_changes(bool newerReceipt)
    {
        var (project, _, _, _, _, store, service) = Setup();
        Record(store, service, project, TypedRed());
        var next = TypedRed() with { Id = "next", Failure = Red().Failure! with { Fingerprint = "changed" } };
        Record(store, service, project, next);
        if (newerReceipt)
            Record(store, service, project, next with { Id = "latest",
                Failure = next.Failure! with { Fingerprint = "changed-again" } });
        var incident = Assert.Single(store.Read(project.Id).Incidents!);
        var item = service.RequestGuardianOperation(project, next.Id, "Demo.Tests.Fails", "quarantine.lift");
        Assert.Equal("Demo.Tests.Fails:" + incident.Fingerprint + ":" + incident.FirstRedAtUtc.ToString("O"), item!.Incident);
    }

    private static TestQuarantineStore Quarantines(PostMergeRunStore store)
        => new(Path.Combine(store.Root, "..", "test-quarantines"));
    private static void Record(PostMergeRunStore store, PostMergeIncidentService service, ProjectRecord project, PostMergeRunRecord run)
    {
        Assert.NotNull(store.Record(project.Id, run with { Status = "running", Verdicts = [], FinishedAtUtc = null }));
        Assert.NotNull(store.Record(project.Id, run));
        service.Apply(project, run);
    }
    private static PostMergeRunRecord Green(string id, DateTimeOffset now, string suite = "backend-routine")
        => Red() with { Id = id, Status = "green", StartedAtUtc = now, FinishedAtUtc = now,
            Failure = null, Verdicts = [new("dotnet test", 0, false)],
            SuiteSelection = new([suite], [], []) { SuiteCommands = new Dictionary<string, string> { [suite] = "dotnet test" } } };
    private static PostMergeRunRecord TypedRed(string category = "routine", string test = "Demo.Tests.Fails")
        => Red() with { TestVerdicts = [new(test, "backend-routine", category,
            [new("initial", "fail", null, Tip), new("repeat", "fail", 10, Tip)], "ambiguous")
            { CoveringFolders = ["backend/Features/Pipeline"] }] };

    private static PostMergeRunRecord Red() => new("red", "demo", "window", Tip, null, Now, Now, 1,
        ["dotnet test"], [new("dotnet test", 1, false)], "red", Now, Now,
        Failure: new("fingerprint", ["Demo.Tests.Fails"], "failure", [], [], null, false, false));

    private (ProjectRecord Project, FakeTimeProvider Clock, TaskScannerService Scanner,
        TaskMutationService Mutations, TaskStateMachine States, PostMergeRunStore Store,
        PostMergeIncidentService Service) Setup(bool containsRepair = false)
    {
        var projectPath = Path.Combine(_root, "projects", "demo");
        Directory.CreateDirectory(projectPath);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "demo",
            ["WatchPaths:0:Path"] = projectPath,
            ["WatchPaths:0:RootPath"] = projectPath,
        }).Build();
        var clock = new FakeTimeProvider(Now);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var project = registry.EnsureProjectForStorage(projectPath, "demo", DefaultWorkspace.Id, clock);
        var mutations = new TaskMutationService(scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance), registry,
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance,
            new TimelineLog(NullLogger<TimelineLog>.Instance));
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance, timeline: new TimelineLog(NullLogger<TimelineLog>.Instance));
        var store = new PostMergeRunStore(Path.Combine(_root, "post-merge"));
        var service = new PostMergeIncidentService(store, mutations, scanner, states, clock,
            NullLogger<PostMergeIncidentService>.Instance, containsRepair: (_, _, _) => containsRepair);
        return (project, clock, scanner, mutations, states, store, service);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
