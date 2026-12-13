using System.Diagnostics;
using AgentStudio.DecisionRecords;
using AgentStudio.Git;
using AgentStudio.Milestones;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

// AGT-5024: milestone storage, the code comparison by area and the before and after screenshot per view.
public sealed class MilestoneServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "milestones-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero));

    private string Workspace => Path.Combine(_root, "workspace");
    private string Watch => Path.Combine(Workspace, "projects", "demo");
    private string Repo => Path.Combine(_root, "repo");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Store_keeps_milestones_per_project_newest_first_and_decides_a_proposal_once()
    {
        var store = new MilestoneStore(Config());
        Assert.Empty(store.List("demo"));

        var first = store.Add("demo", (id, known) => { Assert.Empty(known); return Sample(id, "demo", "1.0.0"); })!;
        var second = store.Add("DEMO", (id, known) => { Assert.Single(known); return Sample(id, "demo", "1.1.0"); })!;
        var other = store.Add("other", (id, known) => { Assert.Empty(known); return Sample(id, "other", "1.0.0"); })!;
        Assert.Equal(("MS-1", "MS-2", "MS-1"), (first.Id, second.Id, other.Id));
        Assert.Null(store.Add("demo", (_, _) => null));

        // A second instance reads the same installation database.
        var reopened = new MilestoneStore(Config());
        Assert.Equal(["MS-2", "MS-1"], reopened.List("demo").Select(milestone => milestone.Id));
        AssertSame(second, reopened.Read("demo", "ms-2"));

        var decided = reopened.Decide("demo", "MS-1", proposed => proposed with
        {
            State = MilestoneStates.Confirmed,
            DecisionRecordKey = "DEC-DEMO-1",
            DecidedAt = _clock.GetUtcNow().UtcDateTime,
        })!;
        Assert.Equal(MilestoneStates.Confirmed, store.Read("demo", "MS-1")!.State);
        Assert.Equal("DEC-DEMO-1", store.Read("demo", "MS-1")!.DecisionRecordKey);
        AssertSame(first.CodeChange, decided.CodeChange);
        Assert.Null(store.Decide("demo", "MS-1", _ => throw new InvalidOperationException("decided twice")));
        Assert.Null(store.Decide("demo", "MS-9", _ => throw new InvalidOperationException("unknown")));

        // A decision that fails leaves the milestone proposed.
        Assert.Throws<InvalidOperationException>(() => store.Decide("demo", "MS-2", _ => throw new InvalidOperationException("record failed")));
        Assert.Equal(MilestoneStates.Proposed, store.Read("demo", "MS-2")!.State);
        Assert.Equal(MilestoneStates.Proposed, store.Read("other", "MS-1")!.State);
    }

    [Theory]
    [InlineData("backend/Features/Milestones/MilestoneStore.cs", "backend/Features/Milestones")]
    [InlineData("backend/Features/Milestones/Sub/Deep.cs", "backend/Features/Milestones")]
    [InlineData("backend/Features/README.md", "backend/Features")]
    [InlineData("backend/Host/Program.cs", "backend")]
    [InlineData("frontend/src/app/features/progress/progress.component.ts", "frontend/src/app/features/progress")]
    [InlineData("frontend/src/app/app.config.ts", "frontend")]
    [InlineData("docs/design/README.md", "docs/design")]
    [InlineData("docs/README.md", "docs")]
    [InlineData("backend.Tests/MilestoneServiceTests.cs", "backend.Tests")]
    [InlineData("AGENTS.md", MilestoneComparison.RootArea)]
    public void Area_of_a_path_is_its_top_level_area(string path, string area)
        => Assert.Equal(area, MilestoneComparison.AreaOf(path));

    [Fact]
    public void Numstat_output_with_a_rename_and_a_binary_file_groups_by_area()
    {
        var files = GitService.ParseNumstat(
            "3\t1\tbackend/Features/Alpha/A.cs\0"
            + "2\t0\t\0backend/Features/Alpha/Old.cs\0backend/Features/Alpha/New.cs\0"
            + "-\t-\tdocs/design/shot.png\0"
            + "0\t4\tdocs/design/README.md\0");
        Assert.Equal(
            [
                new GitFileLineChange("backend/Features/Alpha/A.cs", 3, 1),
                new GitFileLineChange("backend/Features/Alpha/New.cs", 2, 0),
                new GitFileLineChange("docs/design/shot.png", null, null),
                new GitFileLineChange("docs/design/README.md", 0, 4),
            ], files);
        Assert.Equal(
            [
                new MilestoneAreaChange("backend/Features/Alpha", 2, 5, 1),
                new MilestoneAreaChange("docs/design", 2, 0, 4),
            ], MilestoneComparison.GroupByArea(files));
    }

    [Fact]
    public void Before_and_after_are_the_earliest_and_latest_screenshot_of_each_view_since_the_previous_milestone()
    {
        var previous = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var until = new DateTime(2026, 12, 13, 0, 0, 0, DateTimeKind.Utc);
        var shots = new[]
        {
            // Before the previous milestone: belongs to the earlier comparison.
            Shot("AGT-1", "progress-view-light.png", previous.AddHours(-1)),
            Shot("AGT-2", "progress-view-dark-1440--real.png", previous.AddDays(1)),
            Shot("AGT-3", "progress-view-light.png", previous.AddDays(3)),
            Shot("AGT-4", "progress_view_after--mocked.png", previous.AddDays(5)),
            // A failed test shows no state of the view.
            Shot("AGT-5", "progress-view.png", previous.AddDays(6), status: "failed"),
            Shot("AGT-3", "board.png", previous.AddDays(2)),
            // A generic Playwright name takes the spec caption.
            Shot("AGT-6", "test-finished-1.png", previous.AddDays(4), caption: "Settings-Page"),
            // After the proposal: belongs to the next milestone.
            Shot("AGT-7", "board.png", until.AddMinutes(1)),
        };

        var views = MilestoneComparison.SelectViews(shots, previous, until);

        Assert.Equal(["board", "progress-view", "settings-page"], views.Select(view => view.View));
        var progress = views.Single(view => view.View == "progress-view");
        Assert.Equal(("AGT-2", previous.AddDays(1)), (progress.Before.CardKey, progress.Before.TakenAt));
        Assert.Equal(("AGT-4", previous.AddDays(5)), (progress.After.CardKey, progress.After.TakenAt));
        Assert.Equal("results/progress_view_after--mocked.png", progress.After.RelativePath);
        var board = views.Single(view => view.View == "board");
        Assert.Equal(board.Before, board.After);
        Assert.Equal("AGT-3", board.Before.CardKey);

        // The first milestone of a project takes every screenshot up to its proposal.
        Assert.Equal("AGT-1", MilestoneComparison.SelectViews(shots, null, until)
            .Single(view => view.View == "progress-view").Before.CardKey);
    }

    // MachineBound: a fixture repository and card folders on disk, compared through the real git service.
    [Fact, Trait("Category", "MachineBound")]
    public void Proposal_compares_code_by_area_and_screenshots_by_view_with_the_previous_confirmed_milestone()
    {
        var (first, second) = FixtureRepository();
        var start = _clock.GetUtcNow().UtcDateTime;
        Card("AGT-10", start.AddMinutes(-30), ("progress-view-light.png", start.AddMinutes(-30)));
        var (service, decisions, store) = Service();
        var context = new DefaultHttpContext();

        var proposed = service.Propose("demo", Proposal("Release 1.0", MilestoneSourceKinds.Release, "1.0.0", first[..10]));
        Assert.Equal(201, proposed.Status);
        var one = proposed.Milestone!;
        Assert.Equal(("MS-1", first, MilestoneStates.Proposed), (one.Id, one.Commit, one.State));
        Assert.Equal(MilestoneCodeChangeStates.FirstMilestone, one.CodeChange.State);
        Assert.Empty(one.CodeChange.Areas);
        Assert.Contains("first milestone", one.CodeChange.Note);
        Assert.Equal("AGT-10", Assert.Single(one.UiChange).Before.CardKey);

        // The same source cannot stand for a second open milestone.
        Assert.Equal("milestone-exists",
            service.Propose("demo", Proposal("Again", MilestoneSourceKinds.Release, "1.0.0", first)).Error);
        Assert.Equal("unknown-commit",
            service.Propose("demo", Proposal("Bad", MilestoneSourceKinds.Goal, "G-1", "0123456789abcdef")).Error);
        Assert.Equal("invalid-milestone",
            service.Propose("demo", Proposal("Bad", "wish", "G-1", first)).Error);

        var confirmed = service.Confirm(context, "demo", "MS-1", new("The first release ships the board.", "team-lead"));
        Assert.Null(confirmed.Error);
        var record = decisions.Read(confirmed.Milestone!.DecisionRecordKey!)!;
        Assert.Equal(("confirm", decisions.ProjectKey("demo")), (record.Choice, record.Project));
        Assert.Equal("The first release ships the board.", record.Timeline[^1].Reasons);
        AssertSame(one.CodeChange, confirmed.Milestone.CodeChange);
        AssertSame(one.UiChange, confirmed.Milestone.UiChange);
        Assert.Equal("milestone-decided", service.Reject(context, "demo", "MS-1", new("Too late.", "team-lead")).Error);

        _clock.Advance(TimeSpan.FromHours(2));
        var later = _clock.GetUtcNow().UtcDateTime;
        Card("AGT-11", later.AddMinutes(-60),
            ("progress-view-dark.png", later.AddMinutes(-60)), ("progress-view-dark.png", later.AddMinutes(-60)));
        Card("AGT-12", later.AddMinutes(-10), ("progress-view-light.png", later.AddMinutes(-10)), ("board.png", later.AddMinutes(-20)));

        var two = service.Propose("demo", Proposal("Progress concept", MilestoneSourceKinds.Concept, "AGT-5017", second)).Milestone!;
        Assert.Equal(("MS-2", "MS-1"), (two.Id, two.PreviousMilestoneId));
        Assert.Equal((MilestoneCodeChangeStates.Compared, first), (two.CodeChange.State, two.CodeChange.FromCommit));
        Assert.Equal(
            [
                new MilestoneAreaChange("backend/Features/Beta", 1, 4, 0),
                new MilestoneAreaChange("backend/Features/Alpha", 1, 2, 1),
                new MilestoneAreaChange("frontend/src/app/features/progress", 1, 2, 0),
                new MilestoneAreaChange(MilestoneComparison.RootArea, 1, 1, 0),
                new MilestoneAreaChange("docs", 1, 1, 0),
                new MilestoneAreaChange("docs/guide", 1, 0, 1),
                new MilestoneAreaChange("tools", 1, 0, 0),
            ], two.CodeChange.Areas);
        Assert.Equal(["board", "progress-view"], two.UiChange.Select(view => view.View));
        var progress = two.UiChange.Single(view => view.View == "progress-view");
        Assert.Equal(("AGT-11", "AGT-12"), (progress.Before.CardKey, progress.After.CardKey));

        var rejected = service.Reject(context, "demo", "MS-2", new("The concept is not built yet.", "team-lead"));
        Assert.Equal(MilestoneStates.Rejected, rejected.Milestone!.State);
        Assert.Equal("reject", decisions.Read(rejected.Milestone.DecisionRecordKey!)!.Choice);
        AssertSame(two.CodeChange, rejected.Milestone.CodeChange);
        Assert.Equal(["MS-2", "MS-1"], store.List("demo").Select(milestone => milestone.Id));
    }

    /// <summary>Stored milestones come back with lists of their own, so compare their wire shape.</summary>
    private static void AssertSame<T>(T expected, T actual) => Assert.Equal(
        System.Text.Json.JsonSerializer.Serialize(expected), System.Text.Json.JsonSerializer.Serialize(actual));

    private (MilestoneService Service, StudioDecisionStore Decisions, MilestoneStore Store) Service()
    {
        var config = Config();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var decisions = new StudioDecisionStore(config, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
        var store = new MilestoneStore(config);
        var service = new MilestoneService(store, decisions, git, scanner,
            new ScreenshotIndexService(scanner, NullLogger<ScreenshotIndexService>.Instance), _clock,
            NullLogger<MilestoneService>.Instance);
        return (service, decisions, store);
    }

    private IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["TaskRepository"] = Workspace,
        ["WatchPaths:0:Name"] = "demo", ["WatchPaths:0:Path"] = Watch,
        ["WatchPaths:0:RootPath"] = Repo, ["WatchPaths:0:RepositoryPath"] = Repo,
    }).Build();

    private static MilestoneProposal Proposal(string name, string kind, string sourceRef, string commit) =>
        new(name, kind, sourceRef, commit, "What changed, told short.", "chronicler");

    private Milestone Sample(string id, string project, string version) => new(id, project, "Release " + version,
        MilestoneSourceKinds.Release, version, new string('a', 40), null, "chronicler", MilestoneStates.Proposed, null,
        _clock.GetUtcNow().UtcDateTime, null,
        new(MilestoneCodeChangeStates.FirstMilestone, null, null, "first", []), []);

    private static MilestoneComparison.CardScreenshot Shot(string card, string file, DateTime at,
        string? status = null, string caption = "") => new(card, new TaskScreenshot
    {
        JobId = card, FileName = file, RelativePath = "results/" + file, Url = "/api/tasks/" + card + "/screenshot",
        Caption = caption, Status = status, TimestampUtc = at,
    });

    private void Card(string key, DateTime at, params (string File, DateTime At)[] shots)
    {
        foreach (var lane in TaskStates.All) Directory.CreateDirectory(Path.Combine(Watch, lane));
        var folder = Path.Combine(Watch, TaskStates.Completed, key.ToLowerInvariant());
        var results = Path.Combine(folder, "results");
        Directory.CreateDirectory(results);
        File.WriteAllText(Path.Combine(folder, "task.json"), System.Text.Json.JsonSerializer.Serialize(new
        { id = key.ToLowerInvariant(), key, title = "Card " + key, state = TaskStates.Completed, order = 1, agent = "codex",
          createdAt = at }));
        var index = 0;
        foreach (var (file, when) in shots)
        {
            var path = Path.Combine(results, index++ == 0 ? file : Path.Combine("step" + index, file));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47]);
            File.SetLastWriteTimeUtc(path, when);
        }
    }

    /// <summary>Two commits whose difference touches every kind of area, a deletion and a binary file.</summary>
    private (string First, string Second) FixtureRepository()
    {
        Directory.CreateDirectory(Repo);
        Git("init", "-q", "-b", "main");
        Write("backend/Features/Alpha/A.cs", "a1\na2\na3\n");
        Write("docs/guide/a.md", "guide\n");
        Write("README.md", "readme\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "first");
        var first = Git("rev-parse", "HEAD");

        Write("backend/Features/Alpha/A.cs", "a1\nb2\na3\na4\n");
        Write("backend/Features/Beta/B.cs", "b1\nb2\nb3\nb4\n");
        Write("frontend/src/app/features/progress/progress.ts", "p1\np2\n");
        File.Delete(Path.Combine(Repo, "docs/guide/a.md"));
        Write("docs/index.md", "index\n");
        Write("README.md", "readme\nmore\n");
        Directory.CreateDirectory(Path.Combine(Repo, "tools"));
        File.WriteAllBytes(Path.Combine(Repo, "tools", "tool.bin"), [0, 1, 2, 0, 3]);
        Git("add", "-A");
        Git("commit", "-q", "-m", "second");
        return (first, Git("rev-parse", "HEAD"));

        void Write(string relative, string content)
        {
            var path = Path.Combine(Repo, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
    }

    private string Git(params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = Repo, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-c", "user.name=Fixture", "-c", "user.email=fixture@example.com",
                     "-c", "commit.gpgsign=false" }.Concat(arguments))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {error}");
        return output.Trim();
    }
}
