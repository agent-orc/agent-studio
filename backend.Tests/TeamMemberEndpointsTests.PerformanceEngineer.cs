using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.Deploy;
using AgentStudio.Diagnostics;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5640: the Performance engineer reads the page speed measurements after a deploy of Studio.</summary>
public sealed partial class TeamMemberEndpointsSteeringTests
{
    private static readonly PageSpeedPolicy PageSpeed = PageSpeedPolicy.Load();

    [Fact]
    public async Task A_measured_deploy_starts_a_session_that_reads_the_measurements_and_reports_the_short_version()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var (project, member, team, owner) = await PlaceEngineer(factory);
        var history = services.GetRequiredService<PageSpeedHistory>();
        for (var number = 1; number <= 11; number++)
            history.Save(Measurement($"Deploy {number}", _clock.GetUtcNow().AddDays(number - 20), _ => Speed(1)));
        var sweeps = services.GetRequiredService<TeamMemberSweepCoordinator>();

        var ended = Report(factory, "Deploy 12", "succeeded");
        _clock.Advance(TimeSpan.FromMinutes(1));
        // The pages of this deploy are still being measured.
        Assert.DoesNotContain(await sweeps.SweepAsync(_clock.GetUtcNow().UtcDateTime, [], default), row => row.WakeCause == "alarm");
        history.Save(Measurement("Deploy 12", ended, page => page.Id == "board" ? Speed(2.6) : Speed(1.2)));
        var now = _clock.GetUtcNow().UtcDateTime;
        var runner = FreeRunner(factory);
        var session = Assert.Single(await sweeps.SweepAsync(now, [], default), row => row.WakeCause == "alarm");

        Assert.Equal((TeamMemberOccurrenceStates.Admitted, null, member.InstanceId), (session.State, session.Reason, session.InstanceId));
        Assert.Equal([OperatorDecisionTypes.DeployCompleted], session.TriggerKinds);
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var lease = Assert.IsType<TeamMemberLeaseV1>(await occurrences.ClaimAsync(
            new(runner, SkipRunnerInstance, RoutedProviderSupported: true), now, default));
        Assert.Contains("d1 = Deploy 12, ", lease.Prompt);
        Assert.Contains("d10 = Deploy 3, ", lease.Prompt);
        Assert.DoesNotContain("Deploy 2,", lease.Prompt);
        Assert.Contains("over (readable 2.6 s, limit 2 s)", lease.Prompt);
        Assert.Contains("d1 | 2.6 | 0.4 | 0.1 | 40 | 60 | 1 | p1 500", lease.Prompt);
        Assert.Contains("p1 /api/tasks/grouped", lease.Prompt);
        Assert.All(PageSpeed.Pages, page => Assert.Contains($"\"ref\":\"page-speed:{page.Id}\"", lease.Prompt));

        var answer = new TeamMemberOccurrenceResponseV1([]) { Status = "good", StatusReason = "All is well.", Figures = [] };
        Assert.Equal((true, null), await occurrences.CompleteAsync(new(runner, project.WorkspaceId, lease.Key, lease.ClaimToken, true,
            JsonSerializer.Serialize(answer, JsonSerializerOptions.Web), 100, 20, "model"), now.AddSeconds(1), default));
        var report = Assert.Single(await ReadReportsAsync(owner, team), row => row.OccurrenceKey == lease.Key);
        Assert.Equal(("watch", $"{PageSpeed.Pages.Count - 1} of {PageSpeed.Pages.Count} pages are within their limits after Deploy 12; "
            + "the slowest is Board, readable after 2.6 s."), (report.Status, report.StatusReason));
        Assert.Equal(2.6, Assert.Single(report.Figures!, figure => figure.Name == "Slowest page readable after").Value);

        // One deploy starts one session.
        Assert.DoesNotContain(await sweeps.SweepAsync(now.AddMinutes(1), [], default), row => row.WakeCause == "alarm");
    }

    [Fact]
    public async Task An_inactive_member_stays_quiet_and_a_rollback_starts_a_session_without_a_measurement()
    {
        using var factory = BuildFactory();
        var (_, member, team, owner) = await PlaceEngineer(factory);
        var sweeps = factory.Services.GetRequiredService<TeamMemberSweepCoordinator>();
        await ReadOk(owner.PostAsJsonAsync($"{team}/instances/{member.InstanceId}/deactivate", new { }));

        Report(factory, "Deploy 1", "rolled-back");
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(await sweeps.SweepAsync(_clock.GetUtcNow().UtcDateTime, [], default));

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{team}/instances/{member.InstanceId}/activate", new { }));
        // The deploy that ended while the member was inactive stays closed.
        Assert.DoesNotContain(await sweeps.SweepAsync(_clock.GetUtcNow().UtcDateTime, [], default), row => row.WakeCause == "alarm");
        _clock.Advance(TimeSpan.FromMinutes(5));
        Report(factory, "Deploy 2", "rolled-back");
        var session = Assert.Single(await sweeps.SweepAsync(_clock.GetUtcNow().UtcDateTime, [], default), row => row.WakeCause == "alarm");
        Assert.Equal([PerformanceEngineerSources.DeployRolledBack], session.TriggerKinds);
    }

    [Fact]
    public async Task A_report_without_measurements_says_so_and_a_card_needs_a_measured_page()
    {
        using var factory = BuildFactory();
        var (project, member, _, _) = await PlaceEngineer(factory);
        var services = factory.Services;
        var now = _clock.GetUtcNow().UtcDateTime;
        var receipt = new TeamMemberOccurrenceReceipt("occurrence", project.WorkspaceId, member.TeamMemberId, PerformanceEngineerRole.Id,
            member.DescriptorRevision, now, now, TeamMemberOccurrenceStates.Admitted, null, [], null);
        TeamMemberGroundsV1 Grounds() => services.GetRequiredService<TeamMemberOccurrenceService>().BuildGrounds(receipt, member, now);
        TeamMemberOccurrenceResponseV1 Published(TeamMemberGroundsV1 grounds) => DepartmentReport.WithMeasurements(new([])
            { Status = "good", StatusReason = "Board is readable after 1.2 s." }, grounds);
        var draft = new TeamMemberItemDraftV1(TeamMemberItemKinds.Proposal, "Make the board fast", "The board loads too much.", project.DisplayName,
            [new("page-speed:board", true)], 3, 3, 0.9, "board", DraftCard: true,
            DraftPrompt: "Measured before: 2.6 s, Deploy 1\nValue to reach: 2 s");

        var empty = Grounds();
        var without = Published(empty);
        Assert.Equal(("watch", "No deploy was measured yet, so there are no values."), (without.Status, without.StatusReason));
        Assert.Null(DepartmentReport.Validate(without));
        Assert.DoesNotContain(without.Figures!, figure => figure!.Unit is "s" or "MB");
        Assert.Equal("page-speed-evidence-required", PerformanceEngineerRole.Validate(draft, member, empty));

        var history = services.GetRequiredService<PageSpeedHistory>();
        history.Save(Measurement("Deploy 1", _clock.GetUtcNow().AddHours(-3), _ => Speed(1)));
        var measured = Grounds();
        Assert.Equal("good", Published(measured).Status);
        Assert.StartsWith($"{PageSpeed.Pages.Count} of {PageSpeed.Pages.Count} pages are within their limits after Deploy 1; the slowest is ",
            Published(measured).StatusReason);
        Assert.Null(PerformanceEngineerRole.Validate(draft, member, measured));
        Assert.Equal("page-speed-values-required",
            PerformanceEngineerRole.Validate(draft with { DraftPrompt = "Make it fast." }, member, measured));

        // The brief of an earlier card comes back with its values, so the member can compare after delivery.
        services.GetRequiredService<TeamMemberItemStore>().Upsert(project.WorkspaceId, member.InstanceId!, PerformanceEngineerRole.Id,
            "earlier-run", draft, 0, now);
        history.Save(Measurement("Deploy 2. Again", _clock.GetUtcNow().AddHours(-1), _ => null));
        var failed = Grounds();
        Assert.Equal("No page could be measured after Deploy 2 Again, so there are no current values.", Published(failed).StatusReason);
        Assert.Null(DepartmentReport.Validate(Published(failed)));
        Assert.Contains("d1 | not measured: The browser stopped.", Assert.Single(failed.Sources, row => row.Ref == "page-speed:board").Summary);
        Assert.Contains("Measured before: 2.6 s, Deploy 1 Value to reach: 2 s",
            Assert.Single(failed.Sources, row => row.Kind == PerformanceEngineerRole.CardKind).Summary);
    }

    private async Task<(ProjectRecord Project, TeamMemberActivationV1 Member, string Team, HttpClient Owner)> PlaceEngineer(
        WebApplicationFactory<Program> factory)
    {
        var settings = factory.Services.GetRequiredService<IConfiguration>();
        settings["InstanceDeploy:SourceProject"] = "alpha";
        settings["PageSpeed:StudioUrl"] = "https://studio.example.test";
        settings["DesignWalk:DevelopCheckout"] = _workspace;
        var project = RegisterAlpha(factory);
        var team = $"/api/workspaces/{project.WorkspaceId}/team-members";
        TeamMemberActivationV1 hired;
        using (var first = await OwnerClientAsync(factory))
            hired = await CreateNoteTeamMember(first, team + "/instances",
                new(PerformanceEngineerRole.Id, new(TeamMemberPlaces.Workspace, project.WorkspaceId)));
        // The first weeks are a trial; the member is active after them.
        _clock.SetUtcNow(hired.ShadowUntil.AddDays(1));
        var owner = await OwnerClientAsync(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync(team + "/renew-grants", new { }));
        var member = factory.Services.GetRequiredService<TeamMemberActivationStore>().FindInstance(project.WorkspaceId, hired.InstanceId!)!;
        return (project, member, team, owner);
    }

    private string FreeRunner(WebApplicationFactory<Program> factory)
    {
        var runner = EnrollSkipRunner(factory);
        var clients = factory.Services.GetRequiredService<ClientIdentityStore>();
        clients.EnsureEnrolledRunner(runner, "skip-runner");
        clients.RecordRunnerActivity(runner, activeSlots: 0, availableSlots: 1, claimed: false);
        AdvertiseSkipRunner(factory, runner, _clock.GetUtcNow().UtcDateTime);
        return runner;
    }

    private DateTimeOffset Report(WebApplicationFactory<Program> factory, string id, string outcome)
    {
        var ended = _clock.GetUtcNow();
        var saved = factory.Services.GetRequiredService<DeployRecordStore>().Upsert(new DeployRecordReport
        {
            Id = id, ToCommit = new string('a', 40), StartedAtUtc = ended.AddMinutes(-4), EndedAtUtc = ended, Outcome = outcome,
        }, "test");
        Assert.NotNull(saved.Value);
        return ended;
    }

    private static PageSpeedValues Speed(double readable)
        => new(readable, 0.4, 0.1, 40_000_000, 60, 1_000_000, [new("/api/tasks/grouped", 500_000)]);

    private static PageSpeedMeasurement Measurement(string id, DateTimeOffset ended, Func<PageSpeedPage, PageSpeedValues?> values)
        => new(new(id, null, new string('a', 40), ended), ended.AddMinutes(5), PageSpeed.Pages.Select(page =>
            new PageSpeedPageResult(page.Id, page.Route, values(page), values(page) is null ? "The browser stopped." : null)).ToArray());
}
