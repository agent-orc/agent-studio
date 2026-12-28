using AgentStudio.Gates;
using AgentStudio.Integration;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5585: the full check of a project below its goal gets the next free gate place.</summary>
public sealed class PostMergeFullCheckPriorityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "full-check-priority-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero));
    private readonly HashSet<string> _first = [];
    private readonly MonolithGateStore _gates;
    private readonly PostMergeRunStore _store;
    private readonly ProjectRegistry _projects;
    private readonly PostMergeGateScheduler _scheduler;

    public PostMergeFullCheckPriorityTests()
    {
        Directory.CreateDirectory(_root);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root }).Build();
        _projects = new(configuration, NullLogger<ProjectRegistry>.Instance);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, configuration);
        _store = new(Path.Combine(_root, "post-merge"));
        _gates = new((string?)null, _clock, new Executor());
        _scheduler = new(new GateQueue(_gates), _store, _projects, settings, _clock, priority: new Priority(_first));
        foreach (var name in new[] { "at-goal", "below-goal" })
        {
            var project = _projects.EnsureProjectForStorage(Directory.CreateDirectory(Path.Combine(_root, name)).FullName, name,
                DefaultWorkspace.Id, _clock);
            _projects.AddUrl(project.Id, "repo", $"https://example.invalid/{name}.git");
            settings.SetTestingStrategy(name, TestingStrategies.Fast);
        }
    }

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task The_check_of_a_project_below_its_goal_is_taken_before_an_older_one()
    {
        await Queue("at-goal");
        _clock.Advance(TimeSpan.FromMinutes(5));
        await Queue("below-goal");
        _first.Add("below-goal");
        _clock.Advance(TimeSpan.FromMinutes(1));

        await _scheduler.MaintainAsync(default);
        var waiting = Subject("at-goal");
        _clock.Advance(TimeSpan.FromMinutes(1));
        // Once is enough: the check that waits is already behind the other one.
        await _scheduler.MaintainAsync(default);

        Assert.Equal(waiting, Subject("at-goal"));
        var claimed = _gates.Claim(new("gate", "instance"));
        Assert.Equal(Subject("below-goal"), claimed.Subject!.SubjectId);
        // The other check lost no place in the line, only its turn.
        _gates.Cancel(claimed.Subject.SubjectId);
        Assert.Equal(waiting, _gates.Claim(new("gate", "instance")).Subject!.SubjectId);
    }

    [Fact]
    public async Task Without_a_project_below_its_goal_the_older_check_is_taken_first()
    {
        await Queue("at-goal");
        _clock.Advance(TimeSpan.FromMinutes(5));
        await Queue("below-goal");

        await _scheduler.MaintainAsync(default);

        Assert.Equal(Subject("at-goal"), _gates.Claim(new("gate", "instance")).Subject!.SubjectId);
    }

    [Fact]
    public async Task A_check_that_runs_is_not_stopped()
    {
        await Queue("at-goal");
        var running = _gates.Claim(new("gate", "instance")).Subject!.SubjectId;
        _clock.Advance(TimeSpan.FromMinutes(5));
        await Queue("below-goal");
        _first.Add("below-goal");

        await _scheduler.MaintainAsync(default);

        Assert.Equal(running, Subject("at-goal"));
        Assert.False(GateStates.IsTerminal(_gates.GetStatus(running)!.Phase));
    }

    [Fact]
    public async Task A_window_that_left_out_a_suite_gets_one_full_check_below_the_goal()
    {
        Measure("below-goal", "affected", ["integration"]);
        await _scheduler.MaintainAsync(default);
        Assert.Null(State("below-goal").FreshRun);

        _first.Add("below-goal");
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _scheduler.MaintainAsync(default);
        var asked = State("below-goal");
        Assert.Equal((PostMergeGateScheduler.FreshRunReason, Tip), (asked.FreshRun!.Reason, asked.FreshRun.TipSha));
        Assert.Equal(Tip, _gates.GetStatus(asked.GateSubjectId!)!.Subject.ExpectedSha);

        _clock.Advance(TimeSpan.FromMinutes(1));
        _gates.Cancel(asked.GateSubjectId!);
        Measure("below-goal", "full", []);
        await _scheduler.MaintainAsync(default);
        await _scheduler.MaintainAsync(default);
        Assert.Null(State("below-goal").FreshRun);
        Assert.Null(State("below-goal").GateSubjectId);
    }

    private static readonly string Tip = new('a', 40);

    private ProjectRecord Project(string name) => _projects.FindByIdOrDisplayName(name)!;
    private PostMergeProjectState State(string name) => _store.Read(Project(name).Id);
    private string Subject(string name) => State(name).GateSubjectId!;

    private async Task Queue(string name)
    {
        var now = _clock.GetUtcNow();
        _store.ObserveWindow(Project(name).Id, new(Tip, now.AddHours(-1), now, 30, null));
        await _scheduler.MaintainAsync(default);
    }

    private void Measure(string name, string id, string[] omitted)
    {
        var started = new PostMergeRunRecord(id, name, "window", Tip, null, null, null, 1, ["test"], [], "running", _clock.GetUtcNow(), null)
            { SuiteSelection = new(["unit"], omitted, []) };
        Assert.NotNull(_store.Record(Project(name).Id, started));
        Assert.NotNull(_store.Record(Project(name).Id, started with
            { Status = "green", FinishedAtUtc = _clock.GetUtcNow(), Verdicts = [new("test", 0, false)] }));
    }

    private sealed class Priority(IReadOnlySet<string> first) : IFullCheckPriority
    {
        public bool ComesFirst(string project) => first.Contains(project);
    }

    private sealed class GateQueue(MonolithGateStore gates) : IBatchGateSubjectAuthority
    {
        public string Name => "queue";
        public Task<PostMergeHostAvailability> PostMergeHostsAsync(CancellationToken ct) => Task.FromResult(new PostMergeHostAvailability(true, true));
        public Task<GateStatus> CreateAsync(CreateGateSubjectRequest request, CancellationToken ct) => Task.FromResult(gates.Create(request));
        public Task<GateStatus?> GetAsync(string subjectId, CancellationToken ct) => Task.FromResult(gates.GetStatus(subjectId));
        public Task<bool> CancelBeforeTestsAsync(string subjectId, CancellationToken ct)
            => Task.FromResult(gates.Cancel(subjectId, onlyBeforeRunning: true).Phase == GateStates.Cancelled);
        public Task CancelAsync(string subjectId, CancellationToken ct) { gates.Cancel(subjectId); return Task.CompletedTask; }
        public Task<GateBundleLocator> UploadBundleAsync(string repositoryId, string path, string sha256, long sizeBytes, TimeSpan budget,
            CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Executor : IGateExecutorDirectory
    {
        public bool TryGetGateExecutor(string runnerId, string instanceId, out string hostId, out IReadOnlySet<string> capabilities)
        {
            hostId = "host";
            capabilities = new HashSet<string> { GateCapabilities.Executor, GateCapabilities.PostMerge, GateCapabilities.GitMaterialization,
                CapabilityProtocol.RepositoryAccess, CapabilityProtocol.GitFetch };
            return true;
        }
    }
}
