extern alias Runner;

using AgentStudio.Gates;
using AgentStudio.Integration;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5683: Studio asks for the develop checks that a held quarantine still needs.</summary>
public sealed partial class PostMergeIncidentServiceTests
{
    private const string Repaired = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Theory]
    [InlineData("green")]
    [InlineData("red")]
    public async Task Requested_windows_cover_the_held_suite_and_only_two_passes_lift_it(string second)
    {
        var hold = Held([Repaired], nightly: true);
        hold.Check("repair", "green");
        var before = PostMergeNightlySchedule.Decide(hold.State, hold.Clock.GetUtcNow());
        Assert.Equal(Now, before.LastResultAtUtc);
        for (var index = 1; index <= 2; index++)
        {
            await hold.Maintain();
            Assert.Equal(index, hold.State.QuarantineCheckRequests.Count);
            hold.Restart();
            var plan = RequestedWindow(hold.State);
            Assert.Equal(["routine", "night"], plan.Commands);
            Assert.Equal(["backend-routine", "backend-nightly"], plan.Selection.SelectedSuites);
            var ordinal = index == 1 ? "first" : "second";
            Assert.EndsWith($"Awaits the {ordinal} of two green develop checks with backend-nightly; it is requested.",
                hold.WaitingText("waiting"));
            var status = index == 1 ? "green" : second;
            hold.Start("requested-" + index, selection: plan.Selection);
            hold.Finish("requested-" + index, status);
            Assert.Equal("window", hold.State.Runs.Last().Kind);
            Assert.Equal(before, PostMergeNightlySchedule.Decide(hold.State, hold.Clock.GetUtcNow()));
            if (index == 1 || status == "red") Assert.Single(hold.Service.ActiveQuarantines(hold.Project));
        }
        if (second == "green") Assert.Empty(hold.Service.ActiveQuarantines(hold.Project));
    }

    [Fact]
    public async Task The_held_card_names_the_host_refusal_while_the_requested_window_waits()
    {
        var hold = Held([Repaired], nightly: true);
        hold.Check("repair", "green");
        await hold.Maintain();
        var now = hold.Clock.GetUtcNow();
        hold.Store.ObserveWindow(hold.Project.Id, new(Repaired, now, now, 30, "no free coding slot"));
        Assert.EndsWith("with backend-nightly; it is requested but waiting for a host: no free coding slot.",
            hold.WaitingText("waiting"));
        hold.Store.CloseWindow(hold.Project.Id, "no connected execution host", now);
        Assert.EndsWith("waiting for a host: no connected execution host.", hold.WaitingText("waiting"));
    }

    private static (IReadOnlyList<string> Commands, ReviewSuiteSelectionDto Selection) RequestedWindow(PostMergeProjectState state)
    {
        ProjectExecutionDefinition definition = new(1, [], new Dictionary<string, string>(),
            new("", [], ["routine"], []),
            [new("backend-routine", "routine", 5, "routine"), new("backend-nightly", "nightly", 5, "night"),
                new("runner-nightly", "nightly", 5, "other")], [], [], new Dictionary<string, string>(), null, null, null, null, null);
        var plan = Runner::AgentRunner.PostMergeRunPlan.Plan(definition, "window", [], state.WindowSuites, [],
            state.PendingQuarantineRequest());
        return (plan.Commands, plan.Selection with
        {
            SuiteCommands = definition.TestSuites.ToDictionary(item => item.Id, item => item.Command),
        });
    }

    [Fact]
    public async Task Quarantine_check_asks_once_for_the_second_green_run_which_lifts_the_hold_and_merges_the_waiting_card()
    {
        var hold = Held();
        var merged = new List<string>();
        var board = new DeliveryIntegrationQueueBoard();
        var coordinator = new RemoteDeliveryIntegrationCoordinator(request =>
        {
            merged.Add(request.JobId);
            return Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged));
        }, NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, queueBoard: board,
            quarantineHold: request => hold.WaitingText(request.JobId)) { HoldRetryDelay = TimeSpan.FromMilliseconds(20) };
        var folder = Directory.CreateDirectory(Path.Combine(_root, "waiting")).FullName;
        var waiting = coordinator.EnqueueAsync(new RemoteDeliveryIntegrationRequest("demo", "waiting", folder, _root, "develop",
            IntegrationStrategies.DirectMerge, PipelineTypes.Task, hold.Clock.GetUtcNow()));

        hold.Check("green-1", "green");
        Assert.Contains("Awaits the first", hold.WaitingText("waiting"));
        await hold.Maintain(times: 3);

        var request = Assert.Single(hold.State.QuarantineCheckRequests);
        Assert.Equal((Repaired, Repaired), (request.TipSha, hold.State.FreshRun!.TipSha));
        Assert.Contains("Demo.Tests.Fails (check 2 of 2)", hold.State.FreshRun.Reason);
        Assert.Equal(Repaired, Assert.Single(hold.Gates.Created).ExpectedSha);
        var logged = Assert.Single(hold.Requests);
        Assert.Equal(("Demo.Tests.Fails", Repaired), (logged.Test, logged.Sha));
        Assert.EndsWith("Awaits the second of two green develop checks; it is requested.", hold.WaitingText("waiting"));
        Assert.Empty(merged);

        hold.Start("green-2");
        await hold.Maintain();
        Assert.EndsWith("Awaits the second of two green develop checks; it is running.", hold.WaitingText("waiting"));
        for (var i = 0; i < 100 && board.PositionOf("demo", "waiting")?.Describe().Contains("it is running.") != true; i++) await Task.Delay(20);
        Assert.Contains("it is running.", board.PositionOf("demo", "waiting")!.Describe());

        hold.Finish("green-2", "green");
        Assert.Empty(hold.Service.ActiveQuarantines(hold.Project));
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, (await waiting.WaitAsync(TimeSpan.FromSeconds(10))).Outcome);
        Assert.Equal(["waiting"], merged);
        await hold.Maintain(times: 2);
        Assert.Single(hold.State.QuarantineCheckRequests);
        Assert.Empty(hold.State.QuarantineChecks);
    }

    [Fact]
    public async Task Quarantine_check_asks_for_nothing_before_the_repair_is_merged()
    {
        var hold = Held(repairs: []);
        hold.Check("green-1", "green");
        await hold.Maintain(times: 2);

        Assert.Empty(hold.State.QuarantineCheckRequests);
        Assert.Null(hold.State.FreshRun);
        Assert.EndsWith("Awaits the first of two green develop checks; the repair is not in the newest develop tip.",
            hold.WaitingText("waiting"));
    }

    [Theory]
    [InlineData("red", 1)]
    [InlineData("inconclusive", 2)]
    public async Task Quarantine_check_is_asked_for_at_most_twice_on_a_tip(string second, int requests)
    {
        var hold = Held();
        hold.Check("green-1", "green");
        for (var i = 0; i < 5; i++)
        {
            await hold.Maintain();
            if (hold.State.FreshRun is not null) hold.Check("again-" + i, second);
        }

        Assert.Equal(requests, hold.State.QuarantineCheckRequests.Count);
        Assert.Equal(requests, hold.Requests.Length);
        Assert.Single(hold.Service.ActiveQuarantines(hold.Project));
        Assert.EndsWith("it is not requested.", hold.WaitingText("waiting"));
    }

    [Fact]
    public async Task A_red_covering_run_before_the_repair_leaves_the_first_check_due_on_the_new_tip()
    {
        var hold = Held();
        Assert.Equal("red", Assert.Single(hold.State.Runs).Status);
        Assert.Equal(Tip, hold.State.Runs[0].TipSha);
        var now = hold.Clock.GetUtcNow();
        hold.Store.ObserveWindow(hold.Project.Id, new(Repaired, null, now, 30, null));
        await hold.Maintain(times: 2);

        var request = Assert.Single(hold.State.QuarantineCheckRequests);
        Assert.Equal(Repaired, request.TipSha);
        Assert.Contains("(check 1 of 2)", request.Reason);
        Assert.Equal(Repaired, Assert.Single(hold.Gates.Created).ExpectedSha);
    }

    [Fact]
    public async Task Quarantine_check_asks_for_the_first_run_when_none_covered_the_repaired_tip()
    {
        var hold = Held();
        hold.Check("other-suite", "green", suite: "other-suite");
        await hold.Maintain();
        Assert.Contains("(check 1 of 2)", hold.State.FreshRun!.Reason);
        Assert.Equal(["routine"], RequestedWindow(hold.State).Commands);

        hold.Check("green-1", "green");
        await hold.Maintain();
        Assert.Contains("(check 2 of 2)", hold.State.FreshRun!.Reason);
        hold.Check("green-2", "green");

        Assert.Empty(hold.Service.ActiveQuarantines(hold.Project));
        Assert.Equal(2, hold.State.QuarantineCheckRequests.Count);
    }

    [Theory]
    [InlineData("active run")]
    [InlineData("pending window")]
    [InlineData("develop stop")]
    [InlineData("strict project")]
    [InlineData("red receipt before its triage")]
    [InlineData("queued nightly check")]
    public async Task Quarantine_check_is_not_asked_for_while_the_line_is_busy_or_stopped(string blocker)
    {
        var hold = Held();
        hold.Check("green-1", "green");
        var now = hold.Clock.GetUtcNow();
        if (blocker == "active run") hold.Start("running");
        if (blocker == "pending window") hold.Store.ObserveWindow(hold.Project.Id, new(Repaired, now, now, 30, null));
        if (blocker == "develop stop") hold.Store.SetDevelopDisposition(hold.Project.Id, "red", "A base test failed twice.");
        if (blocker == "strict project") hold.Settings.SetTestingStrategy("demo", TestingStrategies.Strict);
        if (blocker == "red receipt before its triage") hold.Store.SetDevelopDisposition(hold.Project.Id, "red", null);
        if (blocker == "queued nightly check") hold.Store.RequireVerification(hold.Project.Id, new(Repaired, "nightly"));
        await hold.Maintain(times: 2);

        Assert.Empty(hold.State.QuarantineCheckRequests);
        Assert.Null(hold.State.FreshRun);
        Assert.Empty(hold.Requests);
    }

    [Fact]
    public async Task Quarantine_check_is_asked_for_when_a_host_only_reports_that_develop_did_not_move()
    {
        var hold = Held();
        hold.Check("green-1", "green");
        var now = hold.Clock.GetUtcNow();
        hold.Store.ObserveWindow(hold.Project.Id, new(Repaired, OpenedAtUtc: null, now, 30, null));
        await hold.Maintain();

        Assert.Single(hold.State.QuarantineCheckRequests);
        Assert.Equal(Repaired, Assert.Single(hold.Gates.Created).ExpectedSha);
    }

    [Fact]
    public async Task Quarantine_check_of_one_tip_serves_two_held_quarantines()
    {
        var hold = Held("Demo.Tests.Fails", "Demo.Tests.Other");
        hold.Check("green-1", "green");
        await hold.Maintain(times: 2);

        var request = Assert.Single(hold.State.QuarantineCheckRequests);
        Assert.Equal(2, request.QuarantineIds.Count);
        Assert.Contains("Demo.Tests.Fails", request.Reason);
        Assert.Contains("Demo.Tests.Other", request.Reason);
        Assert.Equal(["Demo.Tests.Fails", "Demo.Tests.Other"], hold.Requests.Select(log => log.Test).Order());
        hold.Check("green-2", "green");
        Assert.Empty(hold.Service.ActiveQuarantines(hold.Project));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Quarantine_check_is_not_asked_for_again_after_a_restart(bool logWritten)
    {
        var hold = Held();
        hold.Check("green-1", "green");
        if (logWritten) await hold.Maintain();
        else
        {
            // The process ended between the stored request and its incident log row.
            var entry = Assert.Single(hold.Service.ActiveQuarantines(hold.Project));
            Assert.NotNull(hold.Store.RequestQuarantineCheck(hold.Project.Id, "Studio", _ =>
                new(Repaired, hold.Clock.GetUtcNow(), "reason", [entry.Id])));
            Assert.Empty(hold.Requests);
        }

        hold.Restart();
        await hold.Maintain(times: 2);

        Assert.Single(hold.State.QuarantineCheckRequests);
        Assert.Single(hold.Requests);
        Assert.Single(hold.Gates.Created);
    }

    [Fact]
    public async Task Quarantine_check_facts_that_cannot_be_read_do_not_stop_the_gate_maintenance()
    {
        var hold = Held();
        hold.Check("green-1", "green");
        var intact = File.ReadAllText(hold.QuarantineFile);
        File.WriteAllText(hold.QuarantineFile, "{ interrupted");
        var opened = hold.Clock.GetUtcNow().AddHours(-1);
        hold.Store.ObserveWindow(hold.Project.Id, new(Repaired, opened, hold.Clock.GetUtcNow(), 30, null));

        await hold.Maintain();

        Assert.Single(hold.Gates.Created);
        Assert.Empty(hold.State.QuarantineCheckRequests);
        File.WriteAllText(hold.QuarantineFile, intact);
        Assert.Single(hold.Service.ActiveQuarantines(hold.Project));
    }

    [Fact]
    public async Task Quarantine_check_whose_log_row_cannot_be_written_is_still_run_once_and_logged_later()
    {
        var hold = Held();
        hold.Check("green-1", "green");
        var held = hold.Service.RecordQuarantineChecks(hold.Project)!;
        var intact = File.ReadAllText(hold.QuarantineFile);
        File.WriteAllText(hold.QuarantineFile, "{ interrupted");

        Assert.NotNull(hold.Service.RequestQuarantineCheck(hold.Project, held, usesPostMergeRuns: true)?.FreshRun);

        File.WriteAllText(hold.QuarantineFile, intact);
        Assert.Empty(hold.Requests);
        await hold.Maintain(times: 2);
        Assert.Single(hold.Requests);
        Assert.Single(hold.State.QuarantineCheckRequests);
        Assert.Single(hold.Gates.Created);
    }

    [Theory]
    [InlineData("running")]
    [InlineData("completed")]
    [InlineData("new tip")]
    [InlineData("queued gate")]
    public void Quarantine_check_discards_facts_superseded_before_the_write(string change)
    {
        var hold = Held();
        hold.Check("green-1", "green");
        var held = hold.Service.RecordQuarantineChecks(hold.Project)!;
        if (change == "running") hold.Start("green-2");
        if (change == "completed") hold.Check("green-2", "green");
        if (change == "new tip")
            hold.Store.ObserveWindow(hold.Project.Id, new(Tip, null, hold.Clock.GetUtcNow(), 30, null));
        if (change == "queued gate") hold.Store.SetGateSubject(hold.Project.Id, "other");

        Assert.Null(hold.Service.RequestQuarantineCheck(hold.Project, held, usesPostMergeRuns: true));
        Assert.Null(hold.State.FreshRun);
        Assert.Empty(hold.State.QuarantineCheckRequests);
        Assert.Empty(hold.Requests);
    }

    [Theory]
    [InlineData("gate")]
    [InlineData("nightly")]
    [InlineData("window")]
    [InlineData("fresh")]
    public void Unrelated_queued_checks_do_not_change_the_waiting_text(string source)
    {
        var hold = Held();
        hold.Check("green-1", "green");
        hold.Service.RecordQuarantineChecks(hold.Project);
        var now = hold.Clock.GetUtcNow();
        if (source == "gate") hold.Store.SetGateSubject(hold.Project.Id, "other");
        if (source == "nightly") hold.Store.RequireVerification(hold.Project.Id, new(Tip, "nightly"));
        if (source == "window") hold.Store.ObserveWindow(hold.Project.Id, new(Tip, now, now, 30, null));
        if (source == "fresh")
            hold.Store.RequestQuarantineCheck(hold.Project.Id, "Studio", _ => new(Repaired, now, "another hold", ["other"]));

        Assert.EndsWith("Awaits the second of two green develop checks; it is not requested.", hold.WaitingText("waiting"));
    }

    [Fact]
    public void Quarantine_check_keeps_a_request_that_came_first()
    {
        var hold = Held();
        hold.Check("green-1", "green");
        hold.Store.RequestFreshRun(hold.Project.Id, "owner", "Measure again", hold.Clock.GetUtcNow());

        Assert.Null(hold.Store.RequestQuarantineCheck(hold.Project.Id, "Studio", _ =>
            new(Repaired, hold.Clock.GetUtcNow(), "reason", ["q"])));

        Assert.Equal("owner", hold.State.FreshRun!.RequestedBy);
        Assert.Empty(hold.State.QuarantineCheckRequests);
    }

    private HeldLine Held(params string[] tests) => Held([Repaired], false, tests);

    private HeldLine Held(string[] repairs, bool nightly = false, params string[] tests)
    {
        var (project, clock, scanner, mutations, states, store, _) = Setup();
        var line = new HeldLine(_root, project, clock, store, () => new PostMergeIncidentService(new PostMergeRunStore(store.Root),
            mutations, scanner, states, clock, NullLogger<PostMergeIncidentService>.Instance,
            containsRepair: (_, _, tip) => repairs.Contains(tip)));
        if (tests.Length == 0) tests = ["Demo.Tests.Fails"];
        var suite = nightly ? "backend-nightly" : "backend-routine";
        Record(line.Store, line.Service, project, TypedRed() with
        {
            Kind = nightly ? "nightly" : "window",
            Verdicts = [new("dotnet test", 1, false) { SuiteId = suite }],
            TestVerdicts = tests.Select(test => TypedRed(nightly ? "nightly" : "routine", test).TestVerdicts![0]
                with { SuiteId = suite }).ToArray(),
        });
        Assert.Equal(tests.Length, line.Service.ActiveQuarantines(project).Count(entry => entry.Kind == "held"));
        return line;
    }

    /// <summary>One project with held quarantines, its scheduler and a gate that finishes no check by itself.</summary>
    private sealed class HeldLine
    {
        private readonly string _root;
        private readonly Func<PostMergeIncidentService> _createService;
        private PostMergeRunRecord? _running;

        public HeldLine(string root, ProjectRecord project, FakeTimeProvider clock, PostMergeRunStore store,
            Func<PostMergeIncidentService> createService)
        {
            (_root, Clock, _createService) = (root, clock, createService);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["TaskRepository"] = root }).Build();
            Projects = new ProjectRegistry(configuration, NullLogger<ProjectRegistry>.Instance);
            Project = Projects.AddUrl(project.Id, "repo", "https://example.invalid/demo.git")!;
            Settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, configuration);
            Settings.SetTestingStrategy("demo", TestingStrategies.Balanced);
            Store = store;
            Restart();
        }

        public ProjectRegistry Projects { get; }
        public ProjectRecord Project { get; }
        public ProjectSettingsService Settings { get; }
        public FakeTimeProvider Clock { get; }
        public CheckGates Gates { get; } = new();
        public PostMergeRunStore Store { get; private set; }
        public PostMergeIncidentService Service { get; private set; } = null!;
        public PostMergeProjectState State => Store.Read(Project.Id);
        public string QuarantineFile => Path.Combine(_root, "test-quarantines", Project.Id + ".json");
        public PostMergeIncidentLogEntry[] Requests => Quarantines(Store).Read(Project.Id).IncidentLog
            .Where(log => log.Rule == nameof(TestQuarantineCheckPolicy)).ToArray();

        public void Restart()
        {
            Store = new PostMergeRunStore(Store.Root);
            Service = _createService();
        }

        public async Task Maintain(int times = 1)
        {
            for (var i = 0; i < times; i++)
            {
                Clock.Advance(TimeSpan.FromMinutes(1));
                await new PostMergeGateScheduler(Gates, Store, Projects, Settings, Clock, incidents: Service).MaintainAsync(default);
            }
        }

        public string? WaitingText(string card)
            => HoldScopePolicy.IntegrationBlock(["backend/Features/Pipeline/A.cs"], HoldScopePolicy.ActiveHolds(new PostMergeModeService(Projects, Store, Service).ReadState("demo"), Clock.GetUtcNow()), card);

        public void Check(string id, string status, string suite = "backend-routine")
        {
            Start(id, suite);
            Finish(id, status);
        }

        public void Start(string id, string suite = "backend-routine", ReviewSuiteSelectionDto? selection = null)
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            _running = Green(id, Clock.GetUtcNow(), suite) with
                { TipSha = Repaired, Status = "running", Verdicts = [], FinishedAtUtc = null };
            if (selection is not null)
                _running = _running with
                {
                    SuiteSelection = selection,
                    Commands = selection.SelectedSuites.Select(id => selection.SuiteCommands[id]).ToArray(),
                };
            Assert.NotNull(Store.Record(Project.Id, _running));
        }

        public void Finish(string id, string status)
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            var run = _running! with { Status = status, FinishedAtUtc = Clock.GetUtcNow() };
            Assert.Equal(id, run.Id);
            var selection = run.SuiteSelection!;
            var suite = selection.SelectedSuites.Last();
            var verdicts = selection.SelectedSuites.Select(item => new PostMergeCommandVerdict(selection.SuiteCommands[item],
                status == "red" && item == suite ? 1 : 0, false) { SuiteId = item }).ToArray();
            run = run with { SuiteSelection = selection with { AttemptedSuites = selection.SelectedSuites } };
            run = status switch
            {
                "green" => run with { Verdicts = verdicts },
                "red" => run with { Verdicts = verdicts, Failure = Red().Failure,
                    TestVerdicts = [new("Demo.Tests.Fails", suite, suite == "backend-nightly" ? "nightly" : "routine",
                        [new("initial", "fail", null, Repaired), new("repeat", "fail", 10, Repaired)], "ambiguous")
                        { CoveringFolders = ["backend/Features/Pipeline"] }] },
                _ => run with { Reason = "The host ended the run." },
            };
            Assert.NotNull(Store.Record(Project.Id, run));
            Gates.Phase = GateStates.Passed;
            Service.Apply(Project, run);
        }
    }

    private sealed class CheckGates : IBatchGateSubjectAuthority
    {
        private readonly Dictionary<string, GateStatus> _subjects = [];
        public string Name => "checks";
        public List<CreateGateSubjectRequest> Created { get; } = [];
        /// <summary>The phase of the newest subject.</summary>
        public string Phase { set { if (Created.Count > 0) _subjects["check-" + Created.Count] = _subjects["check-" + Created.Count] with { Phase = value }; } }

        public Task<PostMergeHostAvailability> PostMergeHostsAsync(CancellationToken ct) => Task.FromResult(new PostMergeHostAvailability(true, true));
        public Task<GateStatus> CreateAsync(CreateGateSubjectRequest request, CancellationToken ct)
        {
            Created.Add(request);
            var id = "check-" + Created.Count;
            var subject = new GateSubject(id, request.TaskId, request.SourceRunId, request.RepositoryId, request.RepositoryUrl,
                request.ExpectedSha, request.ResultRef, null, null, request.PlanHash, request.PolicyHash, "1",
                request.TestSelectionAuditDigest, request.Plan, DateTime.UnixEpoch, request.DispatchDeadline, 2, Kind: request.Kind);
            return Task.FromResult(_subjects[id] = new GateStatus(subject, [], null, 0, null, GateStates.Queued, 0, null, null, null, false));
        }
        public Task<GateStatus?> GetAsync(string subjectId, CancellationToken ct) => Task.FromResult(_subjects.GetValueOrDefault(subjectId));
        public Task<bool> CancelBeforeTestsAsync(string subjectId, CancellationToken ct) => Task.FromResult(true);
        public Task CancelAsync(string subjectId, CancellationToken ct) => Task.CompletedTask;
        public Task<GateBundleLocator> UploadBundleAsync(string repositoryId, string path, string sha256, long sizeBytes, TimeSpan budget,
            CancellationToken ct) => throw new NotSupportedException();
    }
}
