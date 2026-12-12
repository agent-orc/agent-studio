using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Host;
using AgentStudio.Magazine;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: Calendar dates are explicit and the HTTP fixture advances its injected test clock.

public sealed class ModelCallUsageReportTests
{
    [Theory]
    [InlineData(2026, 3, 29, 23)]
    [InlineData(2026, 10, 25, 25)]
    public void Calendar_uses_local_midnights_and_releases_at_eight(int year, int month, int day, int hours)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var date = new DateOnly(year, month, day);
        var daily = ModelCallUsagePeriod.For("day", date, zone);
        var weekly = ModelCallUsagePeriod.For("week", date, zone);
        Assert.Equal(TimeSpan.FromHours(hours).TotalMilliseconds, daily.UntilMs - daily.FromMs);
        Assert.Equal(TimeSpan.FromHours(8).TotalMilliseconds, daily.DueMs - daily.UntilMs);
        Assert.Equal(DayOfWeek.Monday, weekly.Date.DayOfWeek);
        Assert.Equal(TimeSpan.FromHours(144 + hours).TotalMilliseconds, weekly.UntilMs - weekly.FromMs);
        var due = DateTimeOffset.FromUnixTimeMilliseconds(daily.DueMs);
        Assert.Equal(daily, ModelCallUsagePeriod.LatestDue("day", due, zone));
        Assert.Equal(date.AddDays(-1), ModelCallUsagePeriod.LatestDue("day", due.AddMilliseconds(-1), zone).Date);
        Assert.Equal(weekly, ModelCallUsagePeriod.LatestDue("week", due, zone));
    }

    [Fact]
    public async Task Schedule_recovers_missed_issues_and_routes_read_the_same_authorized_revision()
    {
        var ledger = new LedgerSource();
        using var host = new MagazineEndpointTests.Host(services =>
            services.AddHttpClient(TaskServerPlaneProxy.ModelCallLedgerClientName).ConfigurePrimaryHttpMessageHandler(() => ledger));
        host.Services.GetRequiredService<IConfiguration>()["InstallationTeamMembers:ModelCallLedgerUrl"] = "https://ledger.test/";
        var registry = host.Services.GetRequiredService<ProjectRegistry>();
        var sibling = registry.EnsureProjectForStorage(Path.Combine(host.Workspace, "projects", "gamma"),
            "Gamma", host.AlphaWorkspaceId, host.Clock);
        ledger.Workspaces.Add(host.AlphaId, host.AlphaWorkspaceId);
        ledger.Workspaces.Add(sibling.Id, host.AlphaWorkspaceId);
        ledger.Workspaces.Add(host.BetaId, host.BetaWorkspaceId);
        var settings = host.Services.GetRequiredService<WorkspaceSettingsService>();
        settings.SetUsageCalendar(host.AlphaWorkspaceId, "Europe/Berlin", DayOfWeek.Sunday);

        using var worker = ActivatorUtilities.CreateInstance<ModelCallUsageReports>(host.Services);
        await worker.SweepAsync(default);
        var scope = "workspace:" + host.AlphaWorkspaceId;
        const string slug = "model-usage-day-2026-11-09";
        var permalink = $"/api/magazine/{scope}/{slug}";
        var api = $"/api/workspace/model-calls/reports?workspaceId={host.AlphaWorkspaceId}&period=day&date=2026-11-09";
        var original = await host.Send("GET", api, null, host.OwnerSession);
        Assert.Equal(HttpStatusCode.OK, original.Status);
        Assert.Equal(1, Revision(original));
        Assert.Equal(2, Calls(original));
        var viewer = host.AlphaViewerSession;
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Send("GET", api, null, viewer)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Send("GET", permalink, null, viewer)).Status);
        Assert.DoesNotContain(slug, (await host.Send("GET", $"/api/magazine?scope={scope}", null, viewer)).Body);
        Assert.Equal(1, Calls(await host.Send("GET", api + "&project=" + host.AlphaId, null, viewer)));
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Send("GET", api + "&project=" + sibling.Id, null, viewer)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Send("GET", api + "&project=" + host.BetaId, null, host.OwnerSession)).Status);

        // A restart reads the disk checkpoint. Changes outside the window
        // advance the Explorer revision without creating a Magazine revision.
        ledger.Revision = 2;
        host.Clock.Advance(TimeSpan.FromDays(3));
        var login = host.Services.GetRequiredService<AccessSecurityStore>()
            .Login("magazine.owner", "correct horse battery staple!", "model-usage-report-test");
        var afterRestart = new MagazineEndpointTests.Session(login.SessionToken, login.CsrfToken);
        using var restarted = ActivatorUtilities.CreateInstance<ModelCallUsageReports>(host.Services);
        await restarted.SweepAsync(default);
        Assert.Equal(1, Revision(await host.Send("GET", api, null, afterRestart)));
        Assert.Equal(1, Revision(await host.Send("GET", api.Replace("11-09", "11-11"), null, afterRestart)));
        var weekly = api.Replace("period=day", "period=week").Replace("11-09", "11-07");
        Assert.Equal(1, Revision(await host.Send("GET", weekly, null, afterRestart)));

        ledger.CallsByWindow[(host.AlphaId, new DateTimeOffset(2026, 11, 8, 23, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds())] = 4;
        ledger.Revision = 3;
        for (var attempt = 0; attempt < 4; attempt++) await restarted.SweepAsync(default);
        var revised = await host.Send("GET", api, null, afterRestart);
        Assert.Equal(2, Revision(revised));
        Assert.Equal(5, Calls(revised));
        Assert.Equal(2, Calls(await host.Send("GET", api + "&revision=1", null, afterRestart)));
        var magazine = await host.Send("GET", permalink + "?revision=2", null, afterRestart);
        Assert.Equal(2, Revision(magazine));
        using var article = JsonDocument.Parse(magazine.Body);
        Assert.Contains("5 observed requests", article.RootElement.GetProperty("body").GetString());
        Assert.Contains("Preliminary", article.RootElement.GetProperty("body").GetString());

        ledger.ErasedBeforeMs = host.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        Assert.Equal(HttpStatusCode.Gone, (await host.Send("GET", permalink + "?revision=1", null, afterRestart)).Status);
        Assert.Equal(HttpStatusCode.Gone, (await host.Send("GET", api + "&revision=1", null, afterRestart)).Status);

        // The reserved slug cannot be taken over through the normal editor.
        var attemptedWrite = await host.Send("PUT", permalink,
            new { title = "Other report", summary = "Other report.", body = "Other evidence.", kind = "report" },
            afterRestart, ifMatch: "\"2\"");
        Assert.Equal(HttpStatusCode.BadRequest, attemptedWrite.Status);
    }

    private static int Revision(MagazineEndpointTests.Reply reply)
    {
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        using var json = JsonDocument.Parse(reply.Body);
        return json.RootElement.GetProperty("revision").GetInt32();
    }

    private static long Calls(MagazineEndpointTests.Reply reply)
    {
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        using var json = JsonDocument.Parse(reply.Body);
        return json.RootElement.GetProperty("report").GetProperty("totals").GetProperty("calls").GetInt64();
    }

    private sealed class LedgerSource : HttpMessageHandler
    {
        internal Dictionary<string, string> Workspaces { get; } = new(StringComparer.Ordinal);
        internal Dictionary<(string Project, long From), long> CallsByWindow { get; } = [];
        internal long Revision { get; set; } = 1;
        internal long ErasedBeforeMs { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var id = uri.Segments[4].TrimEnd('/');
            var project = uri.Segments[3] == "projects/" ? id : "";
            var policy = new ModelCallReportPolicy(project == "" ? id : Workspaces[project], ErasedBeforeMs, 180);
            if (uri.AbsolutePath.EndsWith("/report-policy", StringComparison.Ordinal))
                return Reply(policy);
            var from = long.Parse(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query)["fromMs"].ToString(),
                System.Globalization.CultureInfo.InvariantCulture);
            var calls = CallsByWindow.GetValueOrDefault((project, from), project.Length == 0 ? 0 : 1);
            var totals = new ModelCallTotals(calls, 30 * calls, 0, calls, 20 * calls, 0, 10 * calls,
                0, 30 * calls, 0, null);
            var window = new ModelCallWindow(totals, [], null, [], null, Explorer: new($"{Revision}.0", 0, 3600000, [], [], 0));
            return Reply(new ModelCallReportQuery(project, policy, window,
                new([new("kind", [new("status", totals)], null)], [], [], [], 0, 0, 0, 0, 0, 0, 0, 0)));
        }

        private static Task<HttpResponseMessage> Reply<T>(T body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
    }
}
