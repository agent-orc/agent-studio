using System.Text.Json;
using AgentStudio.Magazine;
using AgentStudio.TeamMembers;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>Accepted workspace report articles in the weekly issue (AGT-4318). Deterministic, no model.</summary>
public sealed class WeeklyIssueReportArticleTests : IDisposable
{
    // clock-independent: every timestamp comes from the fake clock or fixed edition dates.
    private static readonly DateOnly Monday = new(2026, 11, 30);
    private static readonly MagazineScope Scope = new(MagazineScopeKind.Workspace, "ws-demo");
    private static readonly MagazineReportingWindow Week = new(new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 29));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "issue-articles-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.Zero));
    private readonly MagazineStore _store;

    public WeeklyIssueReportArticleTests() => _store = new MagazineStore(_root, _clock);

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private static MagazineEditorialItem Finding(string id, int importance, bool owner = false, string? origin = null)
        => new(id, "Finding " + id, importance, "Scored from " + id, ["evidence/" + id + ".md"], "Fix " + id, owner, origin);

    private void Accept(string slug, string title, string teamMember, string teamMemberId, string role,
        IReadOnlyList<MagazineEditorialItem> items, MagazineReportingWindow? window = null, int? expected = null,
        string card = "AGT-0000", MagazineScope? scope = null)
    {
        var target = scope ?? Scope;
        var declaration = new MagazineDeliverableDeclaration(target.ToString(), slug, teamMemberId, role, window ?? Week,
            "owner", _clock.GetUtcNow(), "v-" + card) { ExpectedRevision = expected };
        var request = new MagazineUpsertRequest(title, title + " summary", "# " + title, "report", teamMember,
            [new MagazineSource("card", card)], teamMemberId, role, items);
        var delivery = new MagazinePublication("d-" + card + "-" + expected, card, "v-" + card, target.ToString(), slug,
            window ?? Week, "pending");
        _store.PublishResearch(target, declaration, request, "agent-runner", "origin-" + card, delivery);
    }

    private void AcceptBundles()
    {
        Accept("security-review", "Security review", "Sentinel", "prs_security", "security",
            [Finding("S1", 96, owner: true), Finding("S2", 90, owner: true), Finding("S3", 85), Finding("S4", 80),
             Finding("S5", 70), Finding("S6", 60), Finding("S7", 50), Finding("S8", 40)], card: "AGT-4260");
        _clock.Advance(TimeSpan.FromHours(1));
        Accept("quality-review", "Quality review", "Gauge", "prs_quality", "quality",
            [Finding("Q1", 94, owner: true), Finding("Q2", 60), Finding("Q3", 30)], card: "AGT-4261");
    }

    private IReadOnlyList<SelectedReportArticle> Selection(DateOnly date) => IssueArticleSelection.Select(
        _store.Snapshot(Scope), Scope.ToString(), WeeklyIssueComposer.Cutoff(date.AddDays(-7), TimeZoneInfo.Utc),
        WeeklyIssueComposer.Cutoff(date, TimeZoneInfo.Utc));

    private WeeklyIssue Compose(DateOnly? date = null, IReadOnlyList<TeamMemberItemV1>? items = null,
        IReadOnlyList<IssueTeamMember>? teamMembers = null) => WeeklyIssueComposer.Compose("ws-demo", date ?? Monday, false,
        items ?? [], [], teamMembers ?? [], null, TimeZoneInfo.Utc, reportArticles: Selection(date ?? Monday));

    [Fact]
    public void Two_accepted_bundles_form_the_issue_without_activations()
    {
        AcceptBundles();
        var issue = Compose();

        Assert.Equal(["Security review", "Quality review"], issue.Articles.Select(a => a.Title));
        Assert.Equal("workspace:ws-demo/security-review@1", issue.ArticleLead);
        Assert.Equal(96, issue.Articles[0].LeadImportance);
        Assert.Equal(11, issue.StrapTotal);
        Assert.Equal(issue.StrapTotal, issue.Sections.Sum(s => s.Count));
        Assert.Equal("2 team members reported · 11 items", issue.CoverageLine);
        var stories = issue.Sections.SelectMany(s => s.Stories).ToArray();
        Assert.Equal(3, stories.Count(s => s.NeedsOwner == true));
        Assert.Equal(["security", "quality"], issue.Sections.Select(s => s.RoleId));
        var lead = stories.Single(s => s.Id == "art:workspace:ws-demo/security-review#S1");
        Assert.Equal(("prs_security", "Sentinel", 96, "workspace:ws-demo/security-review@1"),
            (lead.TeamMemberId, lead.TeamMember, lead.Importance, lead.ArticleRef));
        Assert.Equal(["evidence/S1.md"], lead.Evidence!);
        Assert.Equal("Scored from S1", lead.Reason);
        Assert.Equal(Week, issue.Articles[0].ReportingWindow);
        Assert.Equal(new DateOnly(2026, 11, 30), issue.PeriodStart);
        Assert.False(issue.Articles[0].Late);
        Assert.Null(issue.Lead);
        Assert.Empty(issue.DecisionsNeeded);
    }

    [Fact]
    public void Interval_selects_latest_eligible_revision_and_moves_late_acceptance_to_the_next_edition()
    {
        AcceptBundles();
        // Correction inside the interval wins; a later one after the cutoff does not change this edition.
        _clock.Advance(TimeSpan.FromHours(1));
        Accept("security-review", "Security review", "Sentinel", "prs_security", "security",
            [Finding("S1", 97, owner: true)], expected: 1, card: "AGT-4260");
        _clock.SetUtcNow(new DateTimeOffset(2026, 11, 30, 7, 0, 0, TimeSpan.Zero));
        Accept("late-report", "Late report", "Gauge", "prs_quality", "quality", [Finding("L1", 99)],
            new MagazineReportingWindow(new DateOnly(2026, 11, 9), new DateOnly(2026, 11, 15)), card: "AGT-4262");
        _clock.Advance(TimeSpan.FromSeconds(1));
        Accept("security-review", "Security review", "Sentinel", "prs_security", "security",
            [Finding("S1", 10)], expected: 2, card: "AGT-4260");
        Accept("next-week", "Next week", "Gauge", "prs_quality", "quality", [Finding("N1", 99)], card: "AGT-4263");
        // Unaccepted manual article, other scope and archived input stay out.
        _store.Upsert(Scope, "manual-note", new MagazineUpsertRequest("Manual", "", "body", "report", null, [],
            Items: [Finding("M1", 99)]), "owner", null);
        Accept("other-scope", "Other", "Gauge", "prs_quality", "quality", [Finding("O1", 99)], card: "AGT-4264",
            scope: new MagazineScope(MagazineScopeKind.Workspace, "ws-other"));

        var issue = Compose();
        Assert.Equal(["workspace:ws-demo/late-report@1", "workspace:ws-demo/security-review@2",
            "workspace:ws-demo/quality-review@1"], issue.Articles.Select(a => a.Reference));
        Assert.True(issue.Articles[0].Late);
        Assert.Equal(new DateOnly(2026, 11, 15), issue.Articles[0].ReportingWindow!.End);
        Assert.Equal(97, issue.Sections.SelectMany(s => s.Stories).Single(s => s.Id.EndsWith("#S1")).Importance);

        var next = Compose(Monday.AddDays(7));
        Assert.Equal(["workspace:ws-demo/next-week@1", "workspace:ws-demo/security-review@3"],
            next.Articles.Select(a => a.Reference));

        _store.SetArchived(Scope, "next-week", true);
        Assert.DoesNotContain(Compose(Monday.AddDays(7)).Articles, a => a.Slug == "next-week");
    }

    [Fact]
    public void Ties_unscored_reports_and_an_empty_week_stay_deterministic()
    {
        Assert.Empty(Compose().Articles);
        Assert.Equal(0, Compose().StrapTotal);
        Accept("zeta", "Zeta", "Gauge", "prs_q", "quality", [Finding("A", 80)], card: "AGT-1");
        Accept("alpha", "Alpha", "Gauge", "prs_q", "quality", [Finding("A", 80)], card: "AGT-2");
        _clock.Advance(TimeSpan.FromMinutes(1));
        Accept("unscored-b", "Unscored B", "Gauge", "prs_q", "quality", [], card: "AGT-3");
        Accept("unscored-a", "Unscored A", "Gauge", "prs_q", "quality", [], card: "AGT-4");
        Accept("earlier-tie", "Later tie", "Gauge", "prs_q", "quality", [Finding("A", 80)], card: "AGT-5");

        var issue = Compose();
        Assert.Equal(["alpha", "zeta", "earlier-tie", "unscored-a", "unscored-b"], issue.Articles.Select(a => a.Slug));
        // Identical local IDs in unrelated reports both count.
        Assert.Equal(3, issue.StrapTotal);
    }

    [Fact]
    public void Mixed_week_counts_a_shared_origin_once_and_recomposition_returns_the_published_snapshot()
    {
        Accept("security-review", "Security review", "Sentinel", "prs_security", "security",
            [Finding("S1", 96, origin: "pit_shared"), Finding("S2", 50, origin: "finding-x")], card: "AGT-4260");
        Accept("quality-review", "Quality review", "Gauge", "prs_quality", "quality",
            [Finding("Q1", 70, origin: "finding-x")], card: "AGT-4261");
        var at = new DateTime(2026, 11, 27, 9, 0, 0, DateTimeKind.Utc);
        var item = new TeamMemberItemV1("pit_shared", "prs_security", "security", "finding", "Shared", "Body", null, [],
            5, 5, 1, 0, 96, "fact:shared", "open", at, at, []);
        var issue = Compose(items: [item], teamMembers: [new IssueTeamMember("prs_security", "Sentinel", "security")]);
        Assert.Equal(2, issue.StrapTotal);
        Assert.Equal("pit_shared", issue.Lead!.Id);
        Assert.Equal(["art:workspace:ws-demo/security-review#S2"],
            issue.Articles[0].StoryIds);

        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
        var published = new WeeklyIssueStore(config).Publish(issue);
        _clock.Advance(TimeSpan.FromHours(1));
        Accept("security-review", "Security review", "Sentinel", "prs_security", "security",
            [Finding("S1", 10)], expected: 1, card: "AGT-4260");
        var restarted = new WeeklyIssueStore(config);
        var again = restarted.Publish(Compose());
        Assert.Equal(JsonSerializer.Serialize(published), JsonSerializer.Serialize(again));
        var reloaded = restarted.Get("ws-demo", issue.Id)!;
        Assert.Equal("workspace:ws-demo/security-review@1", reloaded.ArticleLead);
        Assert.Equal(1, _store.Get(Scope, "security-review", reloaded.Articles[0].Revision)!.Revision);
    }

    [Fact]
    public void Legacy_issue_json_without_report_fields_still_loads()
    {
        const string legacy = """
            {"id":"weekly-2026-11-02","workspaceId":"ws-demo","kind":"weekly","publishedAtUtc":"2026-11-02T07:00:00Z",
             "periodStart":"2026-11-02","periodEnd":"2026-11-08","masthead":"Studio Weekly","coverageLine":"0 team members reported · 0 items",
             "strapTotal":0,"lead":null,"sideStories":[],"decisionsNeeded":[],"operationsWatch":[],"sections":[],"trends":[],
             "corrections":[],"colophon":[],"articles":[{"scope":"workspace:ws-demo","slug":"a","revision":2,"title":"A",
             "summary":"S","teamMember":"P","teamMemberId":null,"role":"r"}]}
            """;
        var issue = JsonSerializer.Deserialize<WeeklyIssue>(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Null(issue.ArticleLead);
        Assert.Empty(issue.CitedArticles);
        Assert.Null(issue.Articles[0].Reference);
        Assert.Contains("By P · r · revision 2", WeeklyIssueHtml.Render(issue));
    }
}
