// clock-independent: the shared Magazine host injects a FakeTimeProvider and the tests advance it to each cutoff.
using System.Net;
using System.Text.Json;
using AgentStudio.Magazine;
using AgentStudio.Operator;
using AgentStudio.TeamMembers;
using AgentStudio.Registry;
using AgentStudio.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AgentStudio.Tests;

public sealed class DailyLeadArticleTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Cutoff = new(2026, 11, 11, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Workspace_sweep_and_manual_compose_share_a_pinned_lead_with_zero_activations()
    {
        using var host = new MagazineEndpointTests.Host();
        ConfigureCalendar(host);
        Assert.DoesNotContain(Service<TeamMemberActivationStore>(host).List(host.AlphaWorkspaceId).TeamMembers,
            teamMember => teamMember.Activation is not null);
        var config = Service<IConfiguration>(host);
        config["DecisionDesk:CodingHosts:0:HostId"] = "coding-west";
        config["DecisionDesk:CodingHosts:0:Project"] = host.AlphaId;
        config["DecisionDesk:CodingHosts:0:Provider"] = "codex";

        var log = Service<OperatorCoordinationStore>(host);
        await RecordDecision(host, "routing-receipt", "Enable the Claude review route", "operator:41");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await RecordDecision(host, "reversal-receipt", "Restore the earlier review route", "operator:42");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await log.AppendAsync("private.actor", new(host.AlphaId, "decided", "PRIVATE JOURNAL TEXT", ["PRIVATE-CARD"], ["private-audit"]));
        await log.AppendAsync("outside.actor", new(host.BetaId, "decided", "OTHER WORKSPACE", [], ["outside-audit"]));

        var receipt = new DailyLeadContribution("decision", "Applied review routing", "Enable the Claude review route",
            "The review host passed the smoke check for ALPHA-17.", "The next review started on the Claude route. Audit operator:41.",
            "routing-receipt", Actor: "night.operator");
        var enrollment = $"In Access, open Runners, choose New enrollment code for coding-west, select Coding and review, grant project {host.AlphaId}, and complete enrollment through the protected host receiver.";
        await Publish(host, Scope(host), "routing-account", new("Routing account", "", "Public routing account.", "decision-brief",
            null, [], Items: [new("suggested", "Increase review capacity", 99, "Capacity estimate", ["Queue size"],
                "Review spare slots", true)], DailyContributions:
            [
                receipt, receipt,
                new("decision", "Restored routing", "Restore the earlier review route",
                    Receipt: "reversal-receipt", Reverses: "routing-receipt"),
                new("handoff", "Enroll the second coding runner", enrollment,
                    Handoff: "host-onboarding.requested|coding-west", Subject: "coding-west · coding"),
                new("handoff", "Unverified access step", "Approve whatever is waiting",
                    Handoff: "not-an-existing-handoff", Subject: "unknown"),
                new("update", "Routine operator follow-up", "The operator checked the review queue."),
                new("decision", "Outside account", "Uncorroborated workspace copy", Receipt: "outside-audit"),
            ]));
        await Publish(host, new MagazineScope(MagazineScopeKind.Project, host.AlphaId), "private-report",
            new("PRIVATE REPORT", "", "Private content.", "report", null, []));
        await Publish(host, MagazineScope.Installation, "installation-report",
            new("INSTALLATION REPORT", "", "Installation content.", "report", null, []));

        var operatorBrief = OperatorDecisionBrief.Render(new(host.AlphaWorkspaceId,
            host.Clock.GetUtcNow().UtcDateTime.AddHours(-1), host.Clock.GetUtcNow().UtcDateTime.AddHours(1),
            [new("advice", host.AlphaId, host.Clock.GetUtcNow().UtcDateTime, "night.operator", "Run one more check",
                "Switch the review host", "west", "east", null, "Pending", "proposed", "prospective", "none", "routing", "manual")],
            [], OperatorBriefFacts.None), new HashSet<string> { host.AlphaId });
        new OperatorBriefPublisher(Service<MagazineStore>(host)).Publish(Scope(host), operatorBrief,
            new("night.operator", new HashSet<string> { OperatorOperationIds.TeamMemberReportPublish }, true));

        var issues = Service<WeeklyIssueService>(host);
        var magazine = Service<MagazineStore>(host);
        host.Clock.SetUtcNow(Cutoff.AddSeconds(-1));
        await issues.ComposeDueAllAsync(host.Clock.GetUtcNow().UtcDateTime);
        Assert.DoesNotContain(magazine.List(Scope(host)), article => article.Slug.StartsWith("daily-lead-"));
        var ownerLogin = Service<AccessSecurityStore>(host).Login("magazine.owner", "correct horse battery staple!", "daily-lead-test");
        var ownerSession = new MagazineEndpointTests.Session(ownerLogin.SessionToken, ownerLogin.CsrfToken);
        var before = await host.Send("POST", ComposePath(host), null, ownerSession);
        Assert.Equal(HttpStatusCode.Conflict, before.Status);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var sweep = Task.Run(() => issues.ComposeDueAllAsync(Cutoff.UtcDateTime));
        var manual = await host.Send("POST", ComposePath(host), null, ownerSession);
        await sweep;
        Assert.Equal(HttpStatusCode.OK, manual.Status);
        var issue = JsonSerializer.Deserialize<WeeklyIssue>(manual.Body, Json)!;
        var lead = Assert.Single(issue.Articles);
        Assert.Equal("daily-lead-2026-11-11", lead.Slug);
        Assert.Equal($"{Scope(host)}/{lead.Slug}@1", issue.ArticleLead);
        Assert.Equal(issue.ArticleLead, issues.Get(host.AlphaWorkspaceId, issue.Id)!.ArticleLead);
        Assert.Single(magazine.History(Scope(host), lead.Slug)!);

        var articlePath = $"/api/magazine/{Scope(host)}/{lead.Slug}?revision=1";
        var access = Service<AccessSecurityStore>(host);
        var enrollments = access.ListEnrollments().Count;
        var reply = await host.Send("GET", articlePath, null, bearer: host.ViewerToken);
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        var article = JsonSerializer.Deserialize<MagazineArticle>(reply.Body, Json)!;
        Assert.Equal("decision-brief", article.Kind);
        var body = article.Body;
        var owner = body.IndexOf("## Owner steps", StringComparison.Ordinal);
        var pending = body.IndexOf("## Pending recommendations", StringComparison.Ordinal);
        var chronology = body.IndexOf("## Chronology", StringComparison.Ordinal);
        var decisions = body[..owner];
        Assert.Contains("Applied review routing", decisions);
        Assert.Equal(1, decisions.Split("Applied review routing", StringSplitOptions.None).Length - 1);
        Assert.Contains("Actor: night\\.operator", decisions);
        Assert.Contains("Reported reversal of routing\\-receipt", decisions);
        Assert.DoesNotContain("Outside account", decisions);
        var steps = body[owner..pending];
        Assert.Contains("New enrollment code for coding\\-west", steps);
        Assert.Contains("#/workspace/settings/access", steps);
        Assert.DoesNotContain("Unverified access step", steps);
        Assert.Contains("Increase review capacity", body[pending..chronology]);
        Assert.Contains("Switch the review host", body[pending..chronology]);
        Assert.Contains("Routine operator follow\\-up", body[chronology..]);
        Assert.DoesNotContain("PRIVATE", body);
        Assert.DoesNotContain("INSTALLATION REPORT", body);
        Assert.Equal(enrollments, access.ListEnrollments().Count);

        magazine.Upsert(Scope(host), lead.Slug, new("Later edit", "", "New text.", "decision-brief", null, []),
            "editor", expectedRevision: 1);
        var html = await host.Send("GET", $"/api/workspaces/{host.AlphaWorkspaceId}/team-members/issues/{issue.Id}/export",
            null, ownerSession);
        Assert.Equal(HttpStatusCode.OK, html.Status);
        Assert.Contains("Applied review routing", html.Body);
        Assert.DoesNotContain("Later edit", html.Body);
        Assert.True(html.Body.IndexOf("Decisions taken", StringComparison.Ordinal) <
            html.Body.IndexOf("Chronology", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dst_uses_both_local_cutoffs_and_restart_reuses_the_committed_article()
    {
        using var host = new MagazineEndpointTests.Host();
        ConfigureCalendar(host);
        var scope = Scope(host);
        var magazine = Service<MagazineStore>(host);
        var date = new DateOnly(2027, 3, 28);
        var end = new DateTimeOffset(2027, 3, 28, 5, 0, 0, TimeSpan.Zero);
        host.Clock.SetUtcNow(end.AddHours(-23));
        magazine.Upsert(scope, "previous-window", new("Previous window", "", "", "report", null, []), "editor", null);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        magazine.Upsert(scope, "inside-window", new("Inside window", "", "", "report", null, []), "editor", null);
        host.Clock.SetUtcNow(end.AddSeconds(-1));
        var issues = Service<WeeklyIssueService>(host);
        Assert.Null(await issues.ComposeDueAsync(host.AlphaWorkspaceId, host.Clock.GetUtcNow().UtcDateTime, daily: true));

        host.Clock.SetUtcNow(end);
        var article = await Service<DailyLeadArticle>(host).PublishAsync(scope, date,
            TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"), default);
        Assert.Contains("2027-03-27 06:00:00Z through 2027-03-28 05:00:00Z", article.Body);
        Assert.Contains("Inside window", article.Body);
        Assert.DoesNotContain("Previous window", article.Body);
        Assert.Contains("No workspace-published decision", article.Body);
        Assert.Null(issues.Get(host.AlphaWorkspaceId, "daily-2027-03-28"));

        var config = Service<IConfiguration>(host);
        var restartedMagazine = new MagazineStore(config, host.Clock);
        var restartedLead = new DailyLeadArticle(restartedMagazine, Service<OperatorCoordinationStore>(host),
            Service<ProjectRegistry>(host), Service<DecisionDeskPersonSteps>(host), Service<ILogger<DailyLeadArticle>>(host));
        var restarted = ActivatorUtilities.CreateInstance<WeeklyIssueService>(host.Services,
            new WeeklyIssueStore(config), restartedMagazine, restartedLead);
        var issue = await restarted.ComposeDueAsync(host.AlphaWorkspaceId, end.UtcDateTime, daily: true);
        Assert.Equal($"{scope}/{article.Slug}@1", issue!.ArticleLead);
        Assert.Single(restartedMagazine.History(scope, article.Slug)!);
        Assert.Equal(article.Body, restartedMagazine.Get(scope, article.Slug, 1)!.Body);
    }

    [Fact]
    public async Task Attached_legacy_account_cites_the_exact_revision_and_marks_private_fields_unknown()
    {
        using var host = new MagazineEndpointTests.Host();
        ConfigureCalendar(host);
        var log = Service<OperatorCoordinationStore>(host);
        var entry = await log.AppendAsync("private.actor", new(host.AlphaId, "decided", "PRIVATE TEXT", [], []));
        var scope = Scope(host);
        var magazine = Service<MagazineStore>(host);
        var original = magazine.Upsert(scope, "legacy-routing",
            new("Routing account first edition", "", "Legacy account.", "decision-brief", null, []),
            "editor", null).Article;
        var attachment = await host.Send("POST", "/api/operator/log/article", new
        {
            Project = host.AlphaId, Scope = scope.ToString(), original.Slug, Revision = 1, Cursors = new[] { entry.Cursor },
        }, host.OwnerSession);
        Assert.Equal(HttpStatusCode.OK, attachment.Status);
        magazine.Upsert(scope, original.Slug, new("Later edition", "", "Edited account.", "decision-brief", null, []),
            "editor", expectedRevision: 1);
        host.Clock.SetUtcNow(Cutoff);
        var article = await Service<DailyLeadArticle>(host).PublishAsync(scope, new(2026, 11, 11),
            TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"), default);
        Assert.Contains("/legacy-routing/1", article.Body);
        Assert.DoesNotContain("/legacy-routing/2", article.Body);
        Assert.Contains("Actor: unknown", article.Body);
        Assert.DoesNotContain("private.actor", article.Body);
        Assert.DoesNotContain("PRIVATE TEXT", article.Body);
    }

    [Fact]
    public async Task Unavailable_journal_is_explicit_in_an_otherwise_empty_edition()
    {
        using var host = new MagazineEndpointTests.Host();
        ConfigureCalendar(host);
        var folder = Path.Combine(host.Workspace, ".operator");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "operator-log.jsonl"), "{");
        host.Clock.SetUtcNow(Cutoff);
        var issue = await Service<WeeklyIssueService>(host).ComposeDueAsync(host.AlphaWorkspaceId, Cutoff.UtcDateTime, daily: true);
        var lead = Assert.Single(issue!.Articles);
        var body = Service<MagazineStore>(host).Get(Scope(host), lead.Slug, lead.Revision)!.Body;
        Assert.Contains("journal evidence was unavailable", body);
        Assert.Contains("No protected owner step was verified", body);
    }

    private static MagazineScope Scope(MagazineEndpointTests.Host host) => new(MagazineScopeKind.Workspace, host.AlphaWorkspaceId);

    private static T Service<T>(MagazineEndpointTests.Host host) where T : notnull => host.Services.GetRequiredService<T>();

    private static void ConfigureCalendar(MagazineEndpointTests.Host host) =>
        Service<WorkspaceSettingsService>(host).SetUsageCalendar(host.AlphaWorkspaceId, "Europe/Berlin", DayOfWeek.Monday);

    private static string ComposePath(MagazineEndpointTests.Host host) =>
        $"/api/workspaces/{host.AlphaWorkspaceId}/team-members/issues/compose?daily=true";

    private static async Task Publish(MagazineEndpointTests.Host host, MagazineScope scope, string slug, MagazineUpsertRequest copy)
    {
        var response = await host.Send("PUT", $"/api/magazine/{scope}/{slug}", copy, host.OwnerSession);
        Assert.Equal(HttpStatusCode.Created, response.Status);
    }

    private static Task RecordDecision(MagazineEndpointTests.Host host, string receipt, string choice, string audit) =>
        Service<OperatorCoordinationStore>(host).ProjectDecisionAsync(new(0, "night.operator",
            host.Clock.GetUtcNow().UtcDateTime, host.AlphaId, "decided", choice, ["ALPHA-17"], [audit])
        {
            Decision = new(receipt, "delegated", "Review routing", choice, "A green smoke check", null, null,
                null, null, "applied", null, null, null, null),
        }, "Alpha", default);
}
