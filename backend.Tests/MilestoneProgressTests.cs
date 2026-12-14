using AgentStudio.DecisionRecords;
using AgentStudio.Git;
using AgentStudio.Milestones;
using AgentStudio.Shared;
using Xunit;

namespace AgentStudio.Tests;

// AGT-5024 (owner prototype update of 13 December 2026): the Progress and Story numbers over stored milestones.
// clock-independent: the rollups take milestones with fixed timestamps as pure inputs and never read the clock.
public sealed class MilestoneProgressTests
{
    private const string Owner = "human:owner";
    private const string Lead = "team-member:chief-of-staff";
    private static readonly DateTime Day = new(2026, 12, 13, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Filter_values_select_unread_for_the_caller_autonomous_confirmations_and_categories()
    {
        var milestones = new[]
        {
            Sample("MS-4", MilestoneCategories.Ui, MilestoneStates.Confirmed, MilestoneDeciderKinds.TeamMember, seenBy: [Owner]),
            Sample("MS-3", MilestoneCategories.Ops, MilestoneStates.Confirmed, MilestoneDeciderKinds.Owner),
            // Rejected by a team member: not an autonomous milestone.
            Sample("MS-2", MilestoneCategories.Ui, MilestoneStates.Rejected, MilestoneDeciderKinds.TeamMember),
            Sample("MS-1", MilestoneCategories.Governance, MilestoneStates.Proposed, null, seenBy: ["HUMAN:Owner", Lead]),
        };

        Assert.Equal(["MS-4", "MS-3", "MS-2", "MS-1"], Ids(MilestoneProgress.Filter(milestones, null, Owner)));
        Assert.Equal(["MS-4", "MS-3", "MS-2", "MS-1"], Ids(MilestoneProgress.Filter(milestones, " ", Owner)));
        Assert.Equal(["MS-3", "MS-2"], Ids(MilestoneProgress.Filter(milestones, MilestoneFilters.Unread, Owner)));
        Assert.Equal(["MS-4", "MS-3", "MS-2"], Ids(MilestoneProgress.Filter(milestones, MilestoneFilters.Unread, Lead)));
        Assert.Equal(["MS-4"], Ids(MilestoneProgress.Filter(milestones, MilestoneFilters.Autonomous, Owner)));
        Assert.Equal(["MS-4", "MS-2"], Ids(MilestoneProgress.Filter(milestones, MilestoneFilters.Ui, Owner)));
        Assert.Equal(["MS-3"], Ids(MilestoneProgress.Filter(milestones, MilestoneFilters.Ops, Owner)));

        Assert.True(MilestoneProgress.IsFilter(null));
        Assert.True(MilestoneProgress.IsFilter("autonomous"));
        Assert.False(MilestoneProgress.IsFilter("governance"));
        Assert.Throws<ArgumentOutOfRangeException>(() => MilestoneProgress.Filter(milestones, "chat", Owner));
    }

    [Fact]
    public void Summary_counts_unread_per_user_open_corrections_autonomy_share_and_area_totals()
    {
        var shared = Link("DEC-1", "ship", MilestoneDeciderKinds.TeamMember);
        var milestones = new[]
        {
            Sample("MS-3", MilestoneCategories.Ui, MilestoneStates.Confirmed, MilestoneDeciderKinds.TeamMember, seenBy: [Owner],
                areas: [new("backend/Features/Milestones", 2, 30, 4), new("docs/system", 1, 10, 0)],
                decisions: [shared, Link("DEC-2", "confirm", MilestoneDeciderKinds.TeamMember),
                    // An open course-correction record has no choice and does not count.
                    Link("DEC-3", null, MilestoneDeciderKinds.Owner)],
                corrections: [Correction("CC-1", MilestoneCourseCorrectionStates.Open, Day.AddHours(3)),
                    Correction("CC-2", MilestoneCourseCorrectionStates.Answered, Day.AddHours(4))]),
            Sample("MS-2", MilestoneCategories.Ops, MilestoneStates.Confirmed, MilestoneDeciderKinds.Owner,
                areas: [new("backend/Features/Milestones", 1, 5, 5)],
                // The same record linked twice counts once; engine and operator records do not count.
                decisions: [shared, Link("DEC-4", "confirm", MilestoneDeciderKinds.Owner),
                    Link("DEC-5", "pass", MilestoneDeciderKinds.Engine), Link("DEC-6", "pass", MilestoneDeciderKinds.Operator)],
                corrections: [Correction("CC-1", MilestoneCourseCorrectionStates.Open, Day.AddHours(5))]),
        };

        var summary = MilestoneProgress.Summarize(milestones, milestones, Owner);
        Assert.Equal(1, summary.UnreadCount);
        Assert.Equal(2, MilestoneProgress.Summarize(milestones, milestones, Lead).UnreadCount);
        Assert.Equal([("MS-2", "CC-1"), ("MS-3", "CC-1")],
            summary.OpenCourseCorrections.Select(entry => (entry.MilestoneId, entry.Id)));
        Assert.Equal((2, 1, 0.6667m), (summary.TeamMemberDecisions, summary.OwnerDecisions, summary.AutonomyShare));
        Assert.Equal(
            [new MilestoneAreaChange("backend/Features/Milestones", 3, 35, 9), new MilestoneAreaChange("docs/system", 1, 10, 0)],
            summary.CodeChangeByArea);

        // Area totals cover the listed milestones only; the other numbers cover the project.
        var listed = MilestoneProgress.Summarize(milestones, [milestones[1]], Owner);
        Assert.Equal([new MilestoneAreaChange("backend/Features/Milestones", 1, 5, 5)], listed.CodeChangeByArea);
        Assert.Equal((1, 2), (listed.UnreadCount, listed.OpenCourseCorrections.Count));

        Assert.Null(MilestoneProgress.Summarize([], [], Owner).AutonomyShare);
    }

    [Fact]
    public void Day_rollup_has_one_entry_per_utc_day_newest_first_with_code_views_and_usage()
    {
        var milestones = new[]
        {
            Sample("MS-3", MilestoneCategories.Ui, MilestoneStates.Proposed, null, createdAt: Day.AddHours(23).AddMinutes(30),
                lines: (100, 10), views: 2, usage: Usage(("model-a", 300, 0.30m), ("model-b", 100, 0.05m))),
            // 00:30 in Zurich on 14 December is still 13 December in UTC.
            Sample("MS-2", MilestoneCategories.Ops, MilestoneStates.Confirmed, MilestoneDeciderKinds.Owner,
                createdAt: new DateTimeOffset(2026, 12, 14, 0, 30, 0, TimeSpan.FromHours(1)).UtcDateTime,
                lines: (20, 5), views: 1, usage: Usage(("model-a", 200, 0.20m))),
            Sample("MS-1", MilestoneCategories.Ui, MilestoneStates.Confirmed, MilestoneDeciderKinds.Owner,
                createdAt: Day.AddDays(-2).AddHours(8), lines: (7, 3), views: 0, usage: MilestoneUsage.None),
        };

        var days = MilestoneProgress.Days(milestones);

        Assert.Equal(["2026-12-13", "2026-12-11"], days.Select(day => day.Date));
        var today = days[0];
        Assert.Equal((2, 120, 15, 3, 600L, 0.55m), (today.MilestoneCount, today.LinesAdded, today.LinesRemoved,
            today.ViewsChanged, today.Tokens, today.Cost));
        Assert.Equal([new MilestoneModelUsage("model-a", 500, 0.50m), new MilestoneModelUsage("model-b", 100, 0.05m)], today.Models);
        var earlier = days[1];
        Assert.Equal(("2026-12-11", 1, 7, 3, 0, 0L, 0m), (earlier.Date, earlier.MilestoneCount, earlier.LinesAdded,
            earlier.LinesRemoved, earlier.ViewsChanged, earlier.Tokens, earlier.Cost));
        Assert.Empty(earlier.Models);
        Assert.Empty(MilestoneProgress.Days([]));
    }

    [Fact]
    public void Usage_sum_adds_all_four_token_counts_and_cost_per_model()
    {
        var cards = new[]
        {
            new TaskTokenSummary
            {
                Entries =
                [
                    Call("claude-opus-5-5", 100, 20, 1_000, 50, 0.40m),
                    Call("gpt-5", 10, 5, 0, 0, 0.01m),
                ],
            },
            new TaskTokenSummary
            {
                Entries =
                [
                    Call("claude-opus-5-5", 200, 30, 0, 0, 0.20m),
                    // A call without a price leaves the sum a lower bound.
                    Call(null, 1, 1, 0, 0, 0m, priced: false),
                ],
            },
            new TaskTokenSummary(),
        };

        var usage = MilestoneProgress.SumUsage(cards);

        Assert.Equal((3, 1_417L, 0.61m, false), (usage.Cards, usage.Tokens, usage.Cost, usage.AllPriced));
        Assert.Equal(
            [
                new MilestoneModelUsage("claude-opus-5-5", 1_400, 0.60m),
                new MilestoneModelUsage("gpt-5", 15, 0.01m),
                new MilestoneModelUsage("(unknown)", 2, 0m),
            ], usage.Models);
        var none = MilestoneProgress.SumUsage([]);
        Assert.Equal((0, 0L, 0m, true), (none.Cards, none.Tokens, none.Cost, none.AllPriced));
        Assert.Empty(none.Models);
        Assert.True(MilestoneProgress.SumUsage([new TaskTokenSummary { Entries = [Call("m", 0, 0, 0, 0, 0m, priced: false)] }]).AllPriced);
    }

    [Theory]
    [InlineData("backend.Tests/MilestoneServiceTests.cs", true)]
    [InlineData("contracts/TaskServer.Contracts.Test/Thing.cs", true)]
    [InlineData("frontend/src/app/features/progress/progress.component.spec.ts", true)]
    [InlineData("frontend/e2e/progress.ts", true)]
    [InlineData("tools/lib/__tests__/run.js", true)]
    [InlineData("scripts/test_milestones.py", true)]
    [InlineData("cmd/tool/main_test.go", true)]
    [InlineData("backend/Features/Milestones/MilestoneService.cs", false)]
    [InlineData("docs/quality/testing.md", false)]
    [InlineData("frontend/src/app/features/progress/progress.component.ts", false)]
    public void Test_paths_are_test_projects_folders_and_spec_files(string path, bool test)
        => Assert.Equal(test, MilestoneComparison.IsTestPath(path));

    [Fact]
    public void Compared_code_change_has_totals_test_lines_and_the_ten_largest_files()
    {
        var files = Enumerable.Range(1, 12)
            .Select(index => new GitFileLineChange($"backend/Features/Alpha/F{index:00}.cs", index, 1))
            .Append(new GitFileLineChange("backend.Tests/AlphaTests.cs", 40, 2))
            .Append(new GitFileLineChange("docs/shot.png", null, null))
            .ToArray();

        var change = MilestoneComparison.Compared("MS-1", "abc", files);

        Assert.Equal((MilestoneCodeChangeStates.Compared, "MS-1", "abc"), (change.State, change.FromMilestoneId, change.FromCommit));
        Assert.Equal((14, 118, 14), (change.FilesChanged, change.LinesAdded, change.LinesRemoved));
        Assert.Equal((1, 40, 2), (change.TestFilesChanged, change.TestLinesAdded, change.TestLinesRemoved));
        Assert.Equal(MilestoneComparison.TopFileLimit, change.TopFiles.Count);
        Assert.Equal(new MilestoneFileChange("backend.Tests/AlphaTests.cs", 40, 2), change.TopFiles[0]);
        Assert.Equal(new MilestoneFileChange("backend/Features/Alpha/F12.cs", 12, 1), change.TopFiles[1]);
        Assert.Equal(new MilestoneFileChange("backend/Features/Alpha/F04.cs", 4, 1), change.TopFiles[^1]);
        Assert.Equal(["backend/Features/Alpha", "backend.Tests", "docs"], change.Areas.Select(area => area.Area));
    }

    [Fact]
    public void A_view_names_its_route_by_a_hash_route_in_the_caption_or_a_studio_surface()
    {
        var at = Day.AddHours(1);
        var views = MilestoneComparison.SelectViews(
            [
                Shot("AGT-1", "board-dark--real.png", at),
                Shot("AGT-2", "project-hub--token-usage--narrow--light--real.png", at),
                Shot("AGT-3", "task-detail--activity--desktop--dark--real.png", at),
                Shot("AGT-4", "test-finished-1.png", at, caption: "Progress page #/projects/demo/progress?view=story"),
                Shot("AGT-5", "chart-light.png", at),
                Shot("AGT-6", "boardroom.png", at),
            ], null, at, "my demo");

        Assert.Equal(
            [
                ("board", "#/board"),
                ("boardroom", null),
                ("chart", null),
                ("progress page #/projects/demo/progress?view=story", "#/projects/demo/progress?view=story"),
                ("project-hub-token-usage", "#/projects/my%20demo"),
                ("task-detail-activity", "#/tasks/AGT-3"),
            ], views.Select(view => (view.View, view.Route)));
        Assert.Null(MilestoneComparison.SelectViews([Shot("AGT-2", "project-hub.png", at)], null, at).Single().Route);
    }

    [Fact]
    public void Decider_kinds_follow_the_actor_identity()
    {
        Assert.Equal(MilestoneDeciderKinds.TeamMember, MilestoneProgress.KindOf(Lead));
        Assert.Equal(MilestoneDeciderKinds.TeamMember, MilestoneProgress.KindOf("prs_42"));
        Assert.Equal(MilestoneDeciderKinds.Owner, MilestoneProgress.KindOf(Owner));
        Assert.Equal(MilestoneDeciderKinds.Operator, MilestoneProgress.KindOf("service-account:ci"));
        Assert.Equal(MilestoneDeciderKinds.Operator, MilestoneProgress.KindOf("operator-agent:ops/session:1"));
        Assert.Equal(MilestoneDeciderKinds.Engine, MilestoneProgress.KindOf("system"));
        Assert.Equal(MilestoneDeciderKinds.Owner,
            MilestoneProgress.KindOf(new StudioDecisionDecider("operator", Owner, "confirm", Day)));
        Assert.Equal(MilestoneDeciderKinds.TeamMember,
            MilestoneProgress.KindOf(new StudioDecisionDecider("team-member", "chronicler-1", "confirm", Day)));
    }

    private static string[] Ids(IEnumerable<Milestone> milestones) => milestones.Select(milestone => milestone.Id).ToArray();

    private static Milestone Sample(string id, string category, string state, string? decidedByKind,
        IReadOnlyList<string>? seenBy = null, IReadOnlyList<MilestoneAreaChange>? areas = null,
        IReadOnlyList<MilestoneDecisionLink>? decisions = null, IReadOnlyList<MilestoneCourseCorrection>? corrections = null,
        DateTime? createdAt = null, (int Added, int Removed)? lines = null, int views = 0, MilestoneUsage? usage = null) =>
        new(id, "demo", "Milestone " + id, MilestoneSourceKinds.Release, id, new string('a', 40), null, "chronicler", state,
            null, createdAt ?? Day, null,
            new(MilestoneCodeChangeStates.Compared, null, null, null, areas ?? [])
            {
                LinesAdded = lines?.Added ?? 0,
                LinesRemoved = lines?.Removed ?? 0,
            },
            new(views, []))
        {
            Category = category,
            DecidedByKind = decidedByKind,
            SeenBy = seenBy ?? [],
            Decisions = decisions ?? [],
            CourseCorrections = corrections ?? [],
            Usage = usage ?? MilestoneUsage.None,
        };

    private static MilestoneDecisionLink Link(string key, string? choice, string kind) =>
        new(key, choice, kind == MilestoneDeciderKinds.TeamMember ? Lead : Owner, kind, MilestoneDecisionRelations.Card);

    private static MilestoneCourseCorrection Correction(string id, string state, DateTime at) =>
        new(id, "Change course.", Owner, at, state, "DEC-CC-" + id);

    private static MilestoneUsage Usage(params (string Model, long Tokens, decimal Cost)[] models) =>
        new(1, models.Sum(model => model.Tokens), models.Sum(model => model.Cost), true,
            models.Select(model => new MilestoneModelUsage(model.Model, model.Tokens, model.Cost)).ToArray());

    private static TaskTokenCall Call(string? model, long input, long output, long cacheRead, long cacheCreation,
        decimal cost, bool priced = true) => new()
    {
        Model = model, InputTokens = input, OutputTokens = output, CacheReadTokens = cacheRead,
        CacheCreationTokens = cacheCreation, EstimatedApiCostUsd = cost, ModelPriced = priced,
    };

    private static MilestoneComparison.CardScreenshot Shot(string card, string file, DateTime at, string caption = "") =>
        new(card, new TaskScreenshot
        {
            JobId = card, FileName = file, RelativePath = "results/" + file, Url = "/api/tasks/" + card + "/screenshot",
            Caption = caption, TimestampUtc = at,
        });
}
