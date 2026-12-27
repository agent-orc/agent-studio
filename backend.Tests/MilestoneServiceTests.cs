using System.Diagnostics;
using AgentStudio.DecisionRecords;
using AgentStudio.Git;
using AgentStudio.Goals;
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

    // AGT-5279: a reached goal milestone proposes at the repository head, once per goal milestone.
    [Fact, Trait("Category", "MachineBound")]
    public void A_goal_chronicle_proposes_once_at_the_head_and_reuses_the_standing_proposal()
    {
        var (_, head) = FixtureRepository();
        var (service, _, store) = Service();
        IGoalChronicle chronicle = new MilestoneGoalChronicle(service);
        var request = new GoalChronicleRequest("Review", "DEMO-G1/M1", "Goal DEMO-G1: milestone M1 reached.", "human:owner");

        var first = chronicle.Propose("demo", request);
        var repeated = chronicle.Propose("demo", request with { Name = "Review again" });

        Assert.Equal(new GoalChronicleResult("MS-1"), first);
        Assert.Equal(first, repeated);
        var proposed = Assert.Single(store.List("demo"));
        Assert.Equal((MilestoneSourceKinds.Goal, "DEMO-G1/M1", head, "Review", "human:owner", MilestoneStates.Proposed),
            (proposed.SourceKind, proposed.SourceRef, proposed.Commit, proposed.Name, proposed.ProposedBy, proposed.State));
        Assert.Equal("Goal DEMO-G1: milestone M1 reached.", proposed.Story);
        // Another milestone of the goal is another source.
        Assert.Equal("MS-2", chronicle.Propose("demo", request with { SourceRef = "DEMO-G1/M2" }).MilestoneId);
        // A refusal comes back without an id.
        var refused = chronicle.Propose("unknown", request);
        Assert.Equal((null, "project-not-found"), (refused.MilestoneId, refused.Error));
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

        var proposed = service.Propose("demo", Proposal("Release 1.0", MilestoneSourceKinds.Release, "1.0.0", first[..10],
            MilestoneCategories.Ui));
        Assert.Equal(201, proposed.Status);
        var one = proposed.Milestone!;
        Assert.Equal(("MS-1", first, MilestoneStates.Proposed), (one.Id, one.Commit, one.State));
        Assert.Equal(MilestoneCodeChangeStates.FirstMilestone, one.CodeChange.State);
        Assert.Empty(one.CodeChange.Areas);
        Assert.Contains("first milestone", one.CodeChange.Note);
        Assert.Equal("AGT-10", Assert.Single(one.UiChange.Views).Before.CardKey);
        Assert.Equal((1, MilestoneCategories.Ui), (one.UiChange.ViewsChanged, one.Category));
        // Usage of the cards completed up to the first proposal.
        Assert.Equal((1, 1_000L, 0.10m), (one.Usage.Cards, one.Usage.Tokens, one.Usage.Cost));
        Assert.Equal("invalid-milestone",
            service.Propose("demo", Proposal("Bad", MilestoneSourceKinds.Goal, "G-2", first, category: "music")).Error);

        // The same source cannot stand for a second open milestone.
        Assert.Equal("milestone-exists",
            service.Propose("demo", Proposal("Again", MilestoneSourceKinds.Release, "1.0.0", first)).Error);
        Assert.Equal("unknown-commit",
            service.Propose("demo", Proposal("Bad", MilestoneSourceKinds.Goal, "G-1", "0123456789abcdef")).Error);
        Assert.Equal("invalid-milestone",
            service.Propose("demo", Proposal("Bad", "wish", "G-1", first)).Error);

        Assert.Equal("invalid-milestone-decision", service.Confirm(context, "demo", "MS-1",
            new("Ships.", Lead, new(Lead, "Agreed"))).Error);
        var confirmed = service.Confirm(context, "demo", "MS-1",
            new("The first release ships the board.", Lead, new(SecondOpinion, "Agreed after reading the diff")));
        Assert.Null(confirmed.Error);
        var record = decisions.Read(confirmed.Milestone!.DecisionRecordKey!)!;
        Assert.Equal(("confirm", decisions.ProjectKey("demo")), (record.Choice, record.Project));
        Assert.Equal("The first release ships the board.", record.Timeline[^1].Reasons);
        Assert.Equal([Lead, SecondOpinion], record.Timeline[^1].Deciders.Select(decider => decider.Identity));
        // Decider, second opinion and pitch come from the confirming decision record.
        Assert.Equal((Lead, MilestoneDeciderKinds.TeamMember), (confirmed.Milestone.DecidedBy, confirmed.Milestone.DecidedByKind));
        Assert.Equal(new MilestoneSecondOpinion(SecondOpinion, MilestoneDeciderKinds.TeamMember, "Agreed after reading the diff"),
            confirmed.Milestone.SecondOpinion);
        Assert.Equal("The first release ships the board.", confirmed.Milestone.Pitch);
        Assert.Equal(new MilestoneDecisionLink(record.Id, "confirm", Lead, MilestoneDeciderKinds.TeamMember,
            MilestoneDecisionRelations.Decision), Assert.Single(confirmed.Milestone.Decisions));
        AssertSame(one.CodeChange, confirmed.Milestone.CodeChange);
        AssertSame(one.UiChange, confirmed.Milestone.UiChange);
        Assert.Equal("milestone-decided", service.Reject(context, "demo", "MS-1", new("Too late.", "team-lead")).Error);

        _clock.Advance(TimeSpan.FromHours(2));
        var later = _clock.GetUtcNow().UtcDateTime;
        Card("AGT-11", later.AddMinutes(-60),
            ("progress-view-dark.png", later.AddMinutes(-60)), ("progress-view-dark.png", later.AddMinutes(-60)));
        Card("AGT-12", later.AddMinutes(-10), ("progress-view-light.png", later.AddMinutes(-10)), ("board.png", later.AddMinutes(-20)));
        var ownerChoice = CardDecision(decisions, "AGT-11", "human:owner", "keep");
        var teamChoice = CardDecision(decisions, "AGT-12", Lead, "ship");
        CardDecision(decisions, "AGT-12", Lead, null);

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
        Assert.Equal(["board", "progress-view"], two.UiChange.Views.Select(view => view.View));
        Assert.Equal(2, two.UiChange.ViewsChanged);
        Assert.Equal("#/board", two.UiChange.Views[0].Route);
        var progress = two.UiChange.Views.Single(view => view.View == "progress-view");
        Assert.Equal(("AGT-11", "AGT-12"), (progress.Before.CardKey, progress.After.CardKey));
        Assert.Null(progress.Route);
        Assert.Equal((7, 10, 2), (two.CodeChange.FilesChanged, two.CodeChange.LinesAdded, two.CodeChange.LinesRemoved));
        Assert.Equal(MilestoneCategories.Other, two.Category);
        // Only the cards completed since MS-1 count: AGT-10 completed before it.
        Assert.Equal((2, 5_000L, 0.50m), (two.Usage.Cards, two.Usage.Tokens, two.Usage.Cost));
        Assert.Equal([new MilestoneModelUsage("model-b", 3_000, 0.30m), new MilestoneModelUsage("model-a", 2_000, 0.20m)],
            two.Usage.Models);
        // The decided records of those cards; the open one is left out.
        Assert.Equal(
            [
                new MilestoneDecisionLink(ownerChoice, "keep", "human:owner", MilestoneDeciderKinds.Owner, MilestoneDecisionRelations.Card, "AGT-11"),
                new MilestoneDecisionLink(teamChoice, "ship", Lead, MilestoneDeciderKinds.TeamMember, MilestoneDecisionRelations.Card, "AGT-12"),
            ], two.Decisions);

        var rejected = service.Reject(context, "demo", "MS-2", new("The concept is not built yet.", "human:owner"));
        Assert.Equal(MilestoneStates.Rejected, rejected.Milestone!.State);
        Assert.Equal("reject", decisions.Read(rejected.Milestone.DecisionRecordKey!)!.Choice);
        Assert.Equal((MilestoneDeciderKinds.Owner, null), (rejected.Milestone.DecidedByKind, rejected.Milestone.Pitch));
        AssertSame(two.CodeChange, rejected.Milestone.CodeChange);
        AssertSame(two.Usage, rejected.Milestone.Usage);
        Assert.Equal(3, rejected.Milestone.Decisions.Count);
        Assert.Equal(["MS-2", "MS-1"], store.List("demo").Select(milestone => milestone.Id));

        // Seen and course corrections leave the state alone.
        Assert.Equal(["human:owner"], service.MarkSeen("demo", "ms-1", "human:owner").Milestone!.SeenBy);
        Assert.Equal(["human:owner"], service.MarkSeen("demo", "MS-1", "human:owner").Milestone!.SeenBy);
        Assert.Equal("milestone-not-found", service.MarkSeen("demo", "MS-9", "human:owner").Error);
        Assert.Equal("invalid-course-correction", service.CorrectCourse("demo", "MS-1", new("  "), "human:owner").Error);
        var corrected = service.CorrectCourse("demo", "MS-1", new("Keep the board columns as they were."), "human:owner");
        Assert.Equal(201, corrected.Status);
        Assert.Equal(MilestoneStates.Confirmed, corrected.Milestone!.State);
        var correction = Assert.Single(corrected.Milestone.CourseCorrections);
        Assert.Equal(("CC-1", MilestoneCourseCorrectionStates.Open, "human:owner"), (correction.Id, correction.State, correction.Author));
        var correctionRecord = decisions.Read(correction.DecisionRecordKey)!;
        Assert.Equal((StudioDecisionStatuses.Open, "Keep the board columns as they were."),
            (correctionRecord.Status, correctionRecord.Reasons));
        Assert.Contains(corrected.Milestone.Decisions, link => link.Key == correction.DecisionRecordKey
            && link.Choice is null && link.Relation == MilestoneDecisionRelations.CourseCorrection);

        var unread = service.List("demo", MilestoneFilters.Unread, "human:owner").List!;
        Assert.Equal(["MS-2"], unread.Milestones.Select(milestone => milestone.Id));
        Assert.Equal(1, unread.Summary.UnreadCount);
        Assert.Equal(["CC-1"], unread.Summary.OpenCourseCorrections.Select(entry => entry.Id));
        // MS-1's confirmation and AGT-12's record by a team member, MS-2's rejection and AGT-11's record by the owner.
        Assert.Equal((2, 2, 0.5m), (unread.Summary.TeamMemberDecisions, unread.Summary.OwnerDecisions, unread.Summary.AutonomyShare));
        Assert.Equal(["MS-1"], service.List("demo", MilestoneFilters.Autonomous, "human:owner").List!.Milestones.Select(milestone => milestone.Id));
        Assert.Equal(2, service.List("demo", null, "human:someone-else").List!.Summary.UnreadCount);
        Assert.Equal("invalid-milestone-filter", service.List("demo", "everything", "human:owner").Error);
    }

    private const string Lead = "team-member:chief-of-staff";
    private const string SecondOpinion = "team-member:design-lead";

    /// <summary>A decision record of a card; an open one when <paramref name="choice"/> is null.</summary>
    private string CardDecision(StudioDecisionStore decisions, string card, string actor, string? choice)
    {
        var at = _clock.GetUtcNow().UtcDateTime;
        var step = StudioDecisionWriter.Step("card-choice", at, choice, "Because.", actor,
            actor.StartsWith("team-member:", StringComparison.Ordinal) ? "team-member" : "owner",
            choice is null ? StudioDecisionStatuses.Open : StudioDecisionStatuses.Decided);
        return decisions.WriteChoice(StudioDecisionWriter.Source("milestone-test", card, choice), "demo",
            "Which way for " + card + "?", card, step)!;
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
            new ScreenshotIndexService(scanner, NullLogger<ScreenshotIndexService>.Instance), new Usage(), _clock,
            NullLogger<MilestoneService>.Instance);
        return (service, decisions, store);
    }

    private IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["TaskRepository"] = Workspace,
        ["WatchPaths:0:Name"] = "demo", ["WatchPaths:0:Path"] = Watch,
        ["WatchPaths:0:RootPath"] = Repo, ["WatchPaths:0:RepositoryPath"] = Repo,
    }).Build();

    private static MilestoneProposal Proposal(string name, string kind, string sourceRef, string commit,
        string? category = null) =>
        new(name, kind, sourceRef, commit, "What changed, told short.", "chronicler", category);

    /// <summary>Token usage per card id: AGT-10 used model-a, AGT-11 and AGT-12 both models.</summary>
    private sealed class Usage : IMilestoneCardUsage
    {
        public TaskTokenSummary? Read(string project, string watchPath, string cardId) => cardId switch
        {
            "agt-10" => Summary(("model-a", 1_000, 0.10m)),
            "agt-11" => Summary(("model-a", 2_000, 0.20m), ("model-b", 1_000, 0.10m)),
            "agt-12" => Summary(("model-b", 2_000, 0.20m)),
            _ => null,
        };

        private static TaskTokenSummary Summary(params (string Model, long Tokens, decimal Cost)[] calls) => new()
        {
            Entries = calls.Select(call => new TaskTokenCall
            {
                Model = call.Model, InputTokens = call.Tokens / 2, OutputTokens = call.Tokens - call.Tokens / 2,
                EstimatedApiCostUsd = call.Cost, ModelPriced = true,
            }).ToList(),
        };
    }

    private Milestone Sample(string id, string project, string version) => new(id, project, "Release " + version,
        MilestoneSourceKinds.Release, version, new string('a', 40), null, "chronicler", MilestoneStates.Proposed, null,
        _clock.GetUtcNow().UtcDateTime, null,
        new(MilestoneCodeChangeStates.FirstMilestone, null, null, "first", []), MilestoneUiChange.Of([]));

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
          createdAt = at, enteredLaneAt = at }));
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
