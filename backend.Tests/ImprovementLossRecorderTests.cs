using AgentStudio.Improvements;
using AgentStudio.Registry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>The daily recording: when a list is due, that it is computed once, and what the store keeps.</summary>
public sealed class ImprovementLossRecorderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "improvement-losses-" + Guid.NewGuid().ToString("N"));
    private readonly IConfiguration _config;
    private readonly ProjectRegistry _projects;
    private readonly ImprovementLossStore _store;
    private readonly CountingEffects _effects;

    public ImprovementLossRecorderTests()
    {
        Directory.CreateDirectory(_root);
        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
        _projects = new ProjectRegistry(_config, NullLogger<ProjectRegistry>.Instance);
        _store = new ImprovementLossStore(Path.Combine(_root, "losses"));
        _effects = new CountingEffects(_store);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData("2026-12-27T02:59:00Z", "Europe/Berlin", null)]
    [InlineData("2026-12-27T03:00:00Z", "Europe/Berlin", "2026-12-27")]
    [InlineData("2026-12-27T22:59:00Z", "Europe/Berlin", "2026-12-27")]
    [InlineData("2026-12-27T23:30:00Z", "Europe/Berlin", null)]
    [InlineData("2026-12-27T04:00:00Z", "UTC", "2026-12-27")]
    // 04:00 in Tokyo on 28 December is 19:00 UTC on 27 December: the 27th has not ended.
    [InlineData("2026-12-27T19:00:00Z", "Asia/Tokyo", "2026-12-27")]
    [InlineData("2026-12-28T02:00:00Z", "Asia/Tokyo", "2026-12-27")]
    [InlineData("2026-12-27T12:00:00Z", "America/Los_Angeles", "2026-12-27")]
    [InlineData("2026-12-28T02:00:00Z", "America/Los_Angeles", "2026-12-27")]
    public void A_list_is_due_from_four_o_clock_local_time_for_a_window_that_has_ended(string now, string zone, string? day)
    {
        var due = ImprovementLossRecorder.DueDay(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture),
            TimeZoneInfo.FindSystemTimeZoneById(zone));

        Assert.Equal(day, due?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void A_second_start_on_the_same_day_computes_nothing()
    {
        var open = Project("Open");
        _projects.SetArchived(Project("Old").Id, archived: true);
        var first = new CountingLosses();
        Assert.Equal(1, Recorder(first, "2026-12-27T04:00:00Z").Sweep(default));
        Assert.Equal([open.Id], first.Computed);

        var second = new CountingLosses();
        Assert.Equal(0, Recorder(second, "2026-12-27T18:00:00Z").Sweep(default));
        Assert.Empty(second.Computed);

        Assert.Equal(1, Recorder(second, "2026-12-28T04:00:00Z").Sweep(default));
        Assert.Equal(new DateOnly(2026, 12, 28), _store.ReadNewest(open.Id)!.Day);
    }

    [Fact]
    public void A_restart_before_the_start_time_computes_nothing()
    {
        Project("Open");
        var losses = new CountingLosses();
        Assert.Equal(0, Recorder(losses, "2026-12-27T03:59:00Z").Sweep(default));
        Assert.Empty(losses.Computed);
    }

    [Fact]
    public void A_failed_project_does_not_stop_the_others_and_is_tried_again()
    {
        var failing = Project("Failing");
        var other = Project("Other");
        var losses = new CountingLosses { Fails = failing.Id };
        var recorder = Recorder(losses, "2026-12-27T05:00:00Z");

        Assert.Equal(1, recorder.Sweep(default));
        Assert.Null(_store.ReadNewest(failing.Id));
        Assert.NotNull(_store.ReadNewest(other.Id));

        losses.Fails = null;
        Assert.Equal(1, recorder.Sweep(default));
        Assert.NotNull(_store.ReadNewest(failing.Id));
        Assert.Equal([failing.Id, other.Id, failing.Id], losses.Computed);
    }

    [Fact]
    public void The_improvement_checks_run_once_after_the_list_of_a_day_is_stored_and_again_after_a_failure()
    {
        var project = Project("Open");
        var recorder = Recorder(new CountingLosses(), "2026-12-27T05:00:00Z");
        _effects.Complete = false;
        recorder.Sweep(default);
        Assert.Equal([(project.Id, new DateOnly(2026, 12, 27))], _effects.Runs);

        _effects.Complete = true;
        recorder.Sweep(default);
        recorder.Sweep(default);
        Assert.Equal(2, _effects.Runs.Count);
    }

    [Fact]
    public void The_store_deletes_lists_older_than_400_days_and_skips_an_unreadable_one()
    {
        var day = new DateOnly(2026, 12, 27);
        _store.Write("PROJ-001", List(day.AddDays(-401)));
        _store.Write("PROJ-002", List(day.AddDays(-400)));
        _store.Write("PROJ-002", List(day.AddDays(-401)));
        _store.Write("PROJ-002", List(day));

        Assert.Null(_store.ReadNewest("PROJ-001"));
        Assert.Null(_store.Read("PROJ-002", day.AddDays(-401)));
        Assert.NotNull(_store.Read("PROJ-002", day.AddDays(-400)));

        File.WriteAllText(Path.Combine(_store.Root, "PROJ-002", "2026-12-27.json"), "{\"day\":");
        Assert.Null(_store.Read("PROJ-002", day));
        Assert.Equal(day.AddDays(-400), _store.ReadNewest("PROJ-002")!.Day);
    }

    private ProjectRecord Project(string name)
        => _projects.EnsureProjectForStorage(Path.Combine(_root, name, "tasks"), name, DefaultWorkspace.Id);

    private ImprovementLossRecorder Recorder(ImprovementLossService losses, string now) => new(losses, _store, _effects, _projects,
        new WorkspaceSettingsService(NullLogger<WorkspaceSettingsService>.Instance, _config),
        new FixedTime(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture)),
        NullLogger<ImprovementLossRecorder>.Instance);

    private static ImprovementLossList List(DateOnly day) => ImprovementLossList.Empty with { Day = day };

    private sealed class CountingLosses() : ImprovementLossService(null!, null!, null!, null!, null!,
        NullLogger<ImprovementLossService>.Instance)
    {
        public List<string> Computed { get; } = [];
        public string? Fails { get; set; }

        public override ImprovementLossList? Compute(ProjectRecord project, DateOnly day)
        {
            Computed.Add(project.Id);
            if (project.Id == Fails) throw new IOException("unreadable report");
            return List(day);
        }
    }

    /// <summary>Records each run with the newest stored list it could see.</summary>
    private sealed class CountingEffects(ImprovementLossStore store) : ImprovementEffectService(store, null!, null!, null!, null!,
        NullLogger<ImprovementEffectService>.Instance)
    {
        private readonly ImprovementLossStore _lists = store;
        public List<(string Project, DateOnly? Day)> Runs { get; } = [];
        public bool Complete { get; set; } = true;

        public override bool Run(ProjectRecord project)
        {
            Runs.Add((project.Id, _lists.ReadNewest(project.Id)?.Day));
            return Complete;
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
