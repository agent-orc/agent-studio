using AgentStudio.DecisionRecords;
using AgentStudio.Goals;
using AgentStudio.Milestones;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The goal journal (AGT-5284): goal history, decision records, chronicle
/// milestones and stored authored entries merge newest first, and paging with
/// <c>before</c> walks the whole journal without duplicates or gaps.
/// </summary>
public sealed class GoalJournalTests : IDisposable
{
    // clock-independent: journal times are record data; paging and order never compare them with "now".
    private static readonly DateTime T0 = new(2026, 12, 21, 8, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "goal-journal-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Journal_lists_state_change_milestone_move_decision_and_stored_entry_in_time_order()
    {
        var store = new GoalJournalStore(Config());
        var report = store.Append("Project", "AGT-G9", T0.AddHours(5), "@lead-agt", "team-member",
            GoalJournalKinds.TeamLeadReport, "Would request a decision on M1.", ["M1"]);
        store.Append("Project", "AGT-G10", T0.AddHours(6), "operator", "operator", GoalJournalKinds.Operator, "Other goal.");
        var goal = new GoalView
        {
            Key = "AGT-G9",
            History =
            [
                new(Iso(T0), "Operator", "Created.", null, "proposed"),
                new(Iso(T0.AddHours(1)), "human:owner", "Started.", "proposed", "active"),
                new(Iso(T0.AddHours(3)), "owner", "M1: Backup target not reachable.", "planned", "planned") { Field = "milestone" },
                new(Iso(T0.AddHours(4)), "Operator", "Owner confirmed.", "proposed", "confirmed") { Field = "threshold" },
            ],
        };
        var decision = new StudioDecisionRecord("DEC-AGT-5", "Project", "Keep the old host", [],
            new StudioDecisionPlaces { GoalKeys = ["AGT-G9"] }, [],
            [StudioDecisionWriter.Step("choice", T0.AddHours(2), "keep", null, "human:owner", "owner")]);
        var chronicle = Chronicle("MS-31", T0.AddHours(6), decidedAt: T0.AddHours(7));

        var entries = GoalJournal.Derive(goal, [decision], [chronicle], store.List("PROJECT", "AGT-G9"));

        Assert.Equal(
        [
            (GoalJournalKinds.Milestone, T0.AddHours(7)),
            (GoalJournalKinds.Milestone, T0.AddHours(6)),
            (GoalJournalKinds.TeamLeadReport, T0.AddHours(5)),
            (GoalJournalKinds.Governance, T0.AddHours(4)),
            (GoalJournalKinds.Milestone, T0.AddHours(3)),
            (GoalJournalKinds.Decision, T0.AddHours(2)),
            (GoalJournalKinds.State, T0.AddHours(1)),
            (GoalJournalKinds.State, T0),
        ], entries.Select(entry => (entry.Kind, entry.At)));
        var state = entries[6];
        Assert.Equal(("human:owner", "owner", "proposed to active. Started."), (state.Author, state.AuthorKind, state.Text));
        var move = entries[4];
        Assert.Equal(("owner", "operator"), (move.Author, move.AuthorKind));
        Assert.Equal(["M1"], move.Refs);
        Assert.Equal("M1: Backup target not reachable. (planned to planned)", move.Text);
        var decided = entries[5];
        Assert.Equal(("human:owner", "owner", "Keep the old host: keep"), (decided.Author, decided.AuthorKind, decided.Text));
        Assert.Equal(["DEC-AGT-5"], decided.Refs);
        Assert.Equal((report.Id, "@lead-agt", "team-member", "Would request a decision on M1."),
            (entries[2].Id, entries[2].Author, entries[2].AuthorKind, entries[2].Text));
        Assert.Equal(["M1"], entries[2].Refs);
        Assert.Equal(["MS-31", "DEC-AGT-9"], entries[0].Refs);
        Assert.Equal("MS-31 confirmed: Goal AGT-G9 reached", entries[0].Text);
        Assert.Equal(("chronicler", "team-member"), (entries[1].Author, entries[1].AuthorKind));
    }

    [Fact]
    public void Paging_with_before_returns_the_next_page_without_duplicates_or_gaps()
    {
        var store = new GoalJournalStore(Config());
        // Five stored entries share one time, so only the cursor id separates them.
        for (var index = 0; index < 5; index++)
            store.Append("Project", "AGT-G9", T0.AddHours(2), "@lead-agt", "team-member", GoalJournalKinds.TeamLeadReport, $"Report {index}");
        var goal = new GoalView
        {
            Key = "AGT-G9",
            History = [new(Iso(T0), "Operator", "Created.", null, "proposed"), new(Iso(T0.AddHours(2)), "Operator", "Started.", "proposed", "active")],
        };
        var all = GoalJournal.Derive(goal, [], [], store.List("Project", "AGT-G9"));
        Assert.Equal(7, all.Count);
        Assert.Equal(["Report 4", "Report 3", "Report 2", "Report 1", "Report 0"],
            all.Where(entry => entry.Kind == GoalJournalKinds.TeamLeadReport).Select(entry => entry.Text));

        var seen = new List<GoalJournalEntry>();
        GoalJournalCursor? cursor = null;
        var pages = 0;
        do
        {
            var page = GoalJournal.Page(all, cursor, 3);
            seen.AddRange(page.Entries);
            pages++;
            if (page.NextBefore is null) break;
            Assert.Null(GoalJournal.ParseQuery(page.NextBefore, null, out cursor, out _));
        }
        while (pages < 10);

        Assert.Equal(3, pages);
        Assert.Equal(all, seen);
        Assert.Equal(seen.Count, seen.Select(entry => entry.Id).Distinct().Count());

        // A plain time returns the entries strictly older than it.
        Assert.Null(GoalJournal.ParseQuery(Iso(T0.AddHours(2)), null, out var time, out _));
        Assert.Equal(["proposed. Created."], GoalJournal.Page(all, time, 50).Entries.Select(entry => entry.Text));
    }

    [Theory]
    [InlineData(null, null, null, 50)]
    [InlineData(null, "10", null, 10)]
    [InlineData(null, "500", null, 200)]
    [InlineData(null, "0", "limit must be a whole number of at least 1.", 0)]
    [InlineData(null, "ten", "limit must be a whole number of at least 1.", 0)]
    [InlineData("yesterday", null, "before must be an ISO 8601 time or a nextBefore value of the journal.", 50)]
    [InlineData("2026-12-21", null, "before must be an ISO 8601 time or a nextBefore value of the journal.", 50)]
    [InlineData("2026-12-21T08:00:00Z|", null, "before must be an ISO 8601 time or a nextBefore value of the journal.", 50)]
    public void Query_defaults_caps_and_refuses_malformed_values(string? before, string? limit, string? error, int count)
    {
        Assert.Equal(error, GoalJournal.ParseQuery(before, limit, out _, out var parsed));
        if (error is null) Assert.Equal(count, parsed);
    }

    [Fact]
    public void Store_keeps_only_authored_kinds_per_goal_and_survives_a_new_instance()
    {
        var store = new GoalJournalStore(Config());
        Assert.Empty(store.List("Project", "AGT-G9"));
        Assert.Throws<ArgumentException>(() => store.Append("Project", "AGT-G9", T0, "Operator", "operator",
            GoalJournalKinds.State, "Derived kinds are not stored."));
        Assert.Throws<ArgumentException>(() => store.Append("Project", "not-a-key", T0, "Operator", "operator",
            GoalJournalKinds.Operator, "Text."));
        var entry = store.Append("Project", "AGT-G9", T0, " Operator ", "operator", GoalJournalKinds.Operator, " Noted. ", ["AGT-12"]);

        var reopened = new GoalJournalStore(Config());
        var read = Assert.Single(reopened.List("project", "AGT-G9"));
        Assert.Equal((entry.Id, entry.At, "Operator", "operator", GoalJournalKinds.Operator, "Noted."),
            (read.Id, read.At, read.Author, read.AuthorKind, read.Kind, read.Text));
        Assert.Equal(["AGT-12"], read.Refs);
        Assert.Equal(DateTimeKind.Utc, read.At.Kind);
        Assert.Empty(reopened.List("Other", "AGT-G9"));
        Assert.True(File.Exists(Path.Combine(_root, ".metadata", "goals", "journal.sqlite")));
        Assert.False(new GoalJournalStore(new ConfigurationBuilder().Build()).Available);
    }

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    private static Milestone Chronicle(string id, DateTime createdAt, DateTime decidedAt) => new(id, "project",
        "Goal AGT-G9 reached", MilestoneSourceKinds.Goal, "AGT-G9", new string('a', 40), null, "chronicler",
        MilestoneStates.Confirmed, "DEC-AGT-9", createdAt, decidedAt,
        new(MilestoneCodeChangeStates.FirstMilestone, null, null, "first", []), MilestoneUiChange.Of([]))
    {
        DecidedBy = "owner",
        DecidedByKind = "owner",
    };

    private IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["TaskRepository"] = _root,
    }).Build();
}
