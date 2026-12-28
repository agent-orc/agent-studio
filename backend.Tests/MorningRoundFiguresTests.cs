using AgentStudio.Deploy;
using AgentStudio.MorningRound;
using AgentStudio.Operator;
using AgentStudio.Projects;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: a figure gets its time as an argument.
/// <summary>AGT-5544: the facts of each role follow the definitions of the page (round-figures.ts).</summary>
public sealed class MorningRoundFiguresTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly DateTime Now = new(2026, 11, 10, 6, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Questions_count_this_project_and_the_whole_workspace_and_name_the_oldest_day()
    {
        DecisionBriefItem Item(string key, string group, string? project, int days) =>
            new("o-" + key, "card", key, group, "Title of " + key, "Text", Now.AddDays(-days)) { Project = project, CardKey = key };
        var facts = new RoundFacts();
        var waiting = new WaitingDecisions(
        [
            Item("AGT-1", DecisionBriefGroups.Questions, "P1", 1), Item("AGT-2", DecisionBriefGroups.Questions, "P1", 3),
            Item("AGT-3", DecisionBriefGroups.Questions, "P2", 9), Item("AGT-4", DecisionBriefGroups.Accept, "P1", 5),
            Item("AGT-5", DecisionBriefGroups.Questions, null, 2), Item("AGT-6", DecisionBriefGroups.Accept, null, 7),
        ], 2, []);
        RoundFigures.Questions(facts, waiting, "P1", Berlin);
        Assert.Equal(("3", "2026-11-07", "2"), (facts.Values["questions.open"], facts.Values["questions.oldest-since"], facts.Values["questions.unread-sources"]));
        Assert.Equal(["AGT-2", "AGT-5", "AGT-1"], facts.CardKeys);
        RoundFigures.Accept(facts, waiting, "P1");
        Assert.Equal("1", facts.Values["review.owner"]);
    }

    [Fact]
    public void Deploys_count_finished_runs_and_describe_the_live_version()
    {
        var facts = new RoundFacts();
        RoundFigures.Deploys(facts, new([], 0, 1, 4), new([], 0, 1, 1));
        Assert.Equal(("5", "1"), (facts.Values["deploys.week"], facts.Values["deploys.week-failed"]));

        // The switch was at 00:30 in Berlin, a day later than in UTC.
        var switched = new DateTime(2026, 11, 8, 23, 30, 0, DateTimeKind.Utc);
        RoundFigures.Live(facts, new Deployment("d-1", "r-1", "production", DeploymentStates.Succeeded, switched.AddMinutes(-6), switched, null, [], "deploy", null, switched),
            new Release("r-1", "P1", "3.2", "abc", [], "1", "1", ["AGT-5", "AGT-6"], switched, "stable"), null, Berlin);
        Assert.Equal(("3.2", "2", "6", "2026-11-09", "00:30"), (facts.Values["live.version"], facts.Values["live.cards"],
            facts.Values["live.minutes"], facts.Values["live.date"], facts.Values["live.time"]));
        // Without a measurement the member cannot claim that nothing failed.
        Assert.DoesNotContain("live.errors", facts.Values.Keys);
    }

    [Fact]
    public void Environments_without_an_observation_are_not_counted_as_down()
    {
        EnvironmentOperationsView View(string id) => new(new DeployEnvironment(id, "P1", id, 1, "production"), false, null, []);
        var unobserved = new RoundFacts();
        RoundFigures.Environments(unobserved, [View("dev"), View("prod")], Berlin);
        Assert.DoesNotContain("environments.running", unobserved.Values.Keys);
        Assert.Equal(("2", "2"), (unobserved.Values["environments.total"], unobserved.Values["environments.not-observed"]));

        var observed = new RoundFacts();
        RoundFigures.Environments(observed, [View("dev"), View("prod") with { RuntimeIncident = new("i-1", "unhealthy", Now.AddHours(-2), Now, 3) }], Berlin);
        Assert.Equal(("0", "unhealthy", "2026-11-10"), (observed.Values["environments.running"],
            observed.Values["environment.prod.state"], observed.Values["environment.prod.incident-since"]));
    }

    [Fact]
    public void Bugs_compare_with_a_week_ago_and_name_new_cards_first()
    {
        BugDailyCount Cards(params string[] keys) => new(keys.Length, keys);
        ProjectBugDay Day(int day, BugDailyCount open, BugDailyCount opened) => new(new(2026, 11, day), open, opened, Cards(), Cards(), Cards(), Cards());
        var facts = new RoundFacts();
        RoundFigures.Bugs(facts, new("P1", new(2026, 11, 3), new(2026, 11, 10),
            [Day(3, Cards("AGT-1"), Cards()), Day(10, Cards("AGT-1", "AGT-2", "AGT-3"), Cards("AGT-3"))]));
        Assert.Equal(("3", "1", "2", "1"), (facts.Values["bugs.open"], facts.Values["bugs.open-week-ago"], facts.Values["bugs.change"], facts.Values["bugs.reported-week"]));
        Assert.Equal(["AGT-3", "AGT-1", "AGT-2"], facts.CardKeys);
    }

    [Fact]
    public void The_quota_is_the_most_used_week_over_all_models()
    {
        UsageCliWindow Window(string label, double? used) => new(label, label, used, Now.AddDays(2), null, null);
        UsageCli Cli(string id, bool suspicious, params UsageCliWindow[] windows) =>
            new(id, false, null, null, windows, Now.AddMinutes(-1), 600, suspicious, null, null, null, null, new("available", Now, 600));
        var week = Window("Weekly (all models)", 61.5);
        var codex = Cli("codex", false, Window("5h", 99), Window("Weekly spark", 98), Window("Weekly", 40));
        var claude = Cli("claude", false, Window("Weekly fable", 97), week);
        var facts = new RoundFacts();
        Assert.True(RoundFigures.Quota(facts, [codex, claude, Cli("gemini", true, Window("Weekly", 90))],
            new Dictionary<UsageCliWindow, double> { [week] = 88.4 }, Now, Berlin));
        Assert.Equal(("claude", "62", "88", "2026-11-12", "07:00"), (facts.Values["quota.name"], facts.Values["quota.used"],
            facts.Values["quota.expected"], facts.Values["quota.reset-date"], facts.Values["quota.reset-time"]));
        Assert.Equal(("codex", "40"), (facts.Values["quota.codex-2.name"], facts.Values["quota.codex-2.used"]));
        Assert.DoesNotContain("quota.measured-date", facts.Values.Keys);

        var old = new RoundFacts();
        Assert.True(RoundFigures.Quota(old, [codex with { FetchedAt = Now.AddDays(-1) }], new Dictionary<UsageCliWindow, double>(), Now, Berlin));
        Assert.Equal("2026-11-09", old.Values["quota.measured-date"]);
        Assert.False(RoundFigures.Quota(new RoundFacts(), [], new Dictionary<UsageCliWindow, double>(), Now, Berlin));
    }

    [Theory]
    [InlineData(30, "1 min")]
    [InlineData(3_600, "1 h")]
    [InlineData(25_560, "7.1 h")]
    [InlineData(259_200, "3 d")]
    public void An_amount_of_time_uses_the_unit_of_the_page(double seconds, string text) => Assert.Equal(text, RoundFigures.Amount(seconds));

    [Fact]
    public void Numbers_carry_the_value_of_the_round_before_and_of_a_week_ago()
    {
        var facts = new RoundFacts();
        facts.Figure("bugs.open", "bugs", 3, "Open bug cards.");
        RoundGrounds.Compare(facts, new(new(2026, 11, 9), new Dictionary<string, string> { ["bugs.open"] = "4" }),
            new(new(2026, 11, 3), new Dictionary<string, string> { ["bugs.open"] = "6" }), new(2026, 11, 10));
        Assert.Equal(("3", "4", "6", "2026-11-09"), (facts.Values["bugs.open"], facts.Values["bugs.open.previous"],
            facts.Values["bugs.open.last-week"], facts.Values["round.previous-date"]));
    }

    [Fact]
    public void A_long_card_title_is_cut_without_breaking_a_character()
    {
        Assert.Equal("ab cd", RoundFacts.Cut("ab\n  cd", 10));
        Assert.Equal("abcd…", RoundFacts.Cut("abcdefgh", 5));
        Assert.Equal("abc…", RoundFacts.Cut("abc😀efgh", 5));
    }
}
