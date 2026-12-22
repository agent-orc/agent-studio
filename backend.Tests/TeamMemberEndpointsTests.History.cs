using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.TeamMembers;
using AgentStudio.Projects;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsInstallationTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task History_operation_and_series_API_use_the_scoped_teamMember_and_support_an_older_range()
    {
        var reports = new TeamMemberReportStore((string?)null);
        using var factory = BuildFactory(configureServices: services =>
        {
            services.RemoveAll<TeamMemberReportStore>();
            services.AddSingleton(reports);
        });
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        var team = $"/api/workspaces/{workspace}/team-members";
        using var owner = await OwnerClientAsync(factory);
        var activation = await CreateNoteTeamMember(owner, team + "/instances",
            new("reliability-engineer", new(TeamMemberPlaces.Project, project.Id)));
        var withoutReport = await CreateNoteTeamMember(owner, team + "/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        _clock.SetUtcNow(activation.ShadowUntil.AddMinutes(1));
        using var currentOwner = await OwnerClientAsync(factory);
        await ReadOk(currentOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(currentOwner.PostAsJsonAsync(team + "/renew-grants", new { }));
        activation = services.GetRequiredService<TeamMemberActivationStore>().FindInstance(workspace, activation.InstanceId!)!;

        var security = services.GetRequiredService<AccessSecurityStore>();
        var runner = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("history-runner", [RunnerScopes.Claim], null, null)).Code);
        using var client = factory.CreateClient(new() { BaseAddress = new("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", runner.Secret);

        var clockNow = _clock.GetUtcNow();
        var now = clockNow.UtcDateTime;
        var start = clockNow.AddDays(-55);
        for (var index = 0; index < 510; index++)
            reports.SaveCompleted(workspace, DepartmentReportTests.Report("old-" + index, activation.InstanceId!,
                start.AddHours(index), index));
        reports.SaveCompleted(workspace, DepartmentReportTests.Report("other", "other-instance", start, -42));
        var health = services.GetRequiredService<HealthCheckStore>();
        var sample = new HealthSample(start, true, 50, 200, null);
        var healthState = new ProjectHealthState();
        healthState.Checks["live/http"] = new() { LastSample = sample };
        health.Save(project.DisplayName, healthState);
        health.Append(project.DisplayName, "live", "http", sample);
        Assert.Equal(1, health.ApplyRetention(project.DisplayName, clockNow));

        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var admitted = Assert.Single(scheduling.Sweep(workspace, now, null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [activation.InstanceId!] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "history-test")],
            }, _ => new("ok", true, [runner.Runner.Id], true)),
            row => row.State == TeamMemberOccurrenceStates.Admitted);
        var grounds = occurrences.BuildGrounds(admitted, activation, now, historySupported: true);
        Assert.Equal("department-v1", grounds.ReportTemplate);
        Assert.Equal(grounds.HistoryTo!.Value.AddDays(-7), grounds.HistoryFrom);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var body = JsonSerializer.SerializeToUtf8Bytes(grounds, json);
        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(body));
        var claim = Assert.IsType<TeamMemberOccurrenceReceipt>(
            scheduling.Claim(workspace, admitted.Key, runner.Runner.Id, now, digest, "model"));
        var groundDir = Path.Combine(_workspace, ".metadata", "team-member-grounds");
        Directory.CreateDirectory(groundDir);
        await File.WriteAllBytesAsync(Path.Combine(groundDir, claim.ClaimToken + ".json"), body);

        var stubReceipt = admitted with { TeamMemberId = withoutReport.TeamMemberId, RoleId = "quality-lead",
            Key = "overview-stub", State = TeamMemberOccurrenceStates.Waiting, Reason = "workspace-quota-warning" };
        reports.SaveStub(workspace, stubReceipt, withoutReport.Descriptor, [], [], now);
        reports.SaveStub(workspace, stubReceipt with { TeamMemberId = activation.TeamMemberId, Key = "newer-stub" },
            activation.Descriptor, [], [], now);
        var overview = (await ReadOk(currentOwner.GetAsync(team + "/departments"))).EnumerateArray().ToArray();
        Assert.Equal(2, overview.Length);
        var row = Assert.Single(overview, entry => entry.GetProperty("instanceId").GetString() == activation.InstanceId);
        Assert.Equal(project.Id, row.GetProperty("projectId").GetString());
        Assert.Equal(now, row.GetProperty("lastRunAtUtc").GetDateTime());
        Assert.Equal("base-rhythm", row.GetProperty("nextWake").GetProperty("cause").GetString());
        Assert.Equal("good", row.GetProperty("report").GetProperty("status").GetString());
        Assert.Equal(3, row.GetProperty("report").GetProperty("figures").GetArrayLength());
        var empty = Assert.Single(overview, entry => entry.GetProperty("instanceId").GetString() == withoutReport.InstanceId);
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("report").ValueKind);
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("lastRunAtUtc").ValueKind);
        Assert.Equal("workspace-quota-warning", empty.GetProperty("stubReason").GetString());

        var query = new TeamMemberHistoryQuery("Latency", null, start, clockNow);
        var request = new TeamMemberLeaseHistoryRequest(runner.Runner.Id, workspace, claim.Key, claim.ClaimToken!, query);
        var page = await ReadOk(client.PostAsJsonAsync(TeamMemberHistoryOperation.RunnerPath, request));
        Assert.True(page.GetProperty("truncated").GetBoolean());
        Assert.Equal(500, page.GetProperty("points").GetArrayLength());
        Assert.Equal(start.AddHours(10), page.GetProperty("points")[0].GetProperty("at").GetDateTimeOffset());

        var coarse = await ReadOk(client.PostAsJsonAsync(TeamMemberHistoryOperation.RunnerPath,
            request with { Query = query with { Granularity = "day" } }));
        Assert.False(coarse.GetProperty("truncated").GetBoolean());
        Assert.All(coarse.GetProperty("points").EnumerateArray(), point =>
            Assert.True(point.GetProperty("data").GetProperty("value").GetDouble() >= 0));
        Assert.Empty((await ReadOk(client.PostAsJsonAsync(TeamMemberHistoryOperation.RunnerPath,
            request with { Query = query with { From = null, To = null } }))).GetProperty("points").EnumerateArray());

        var history = await ReadOk(client.PostAsJsonAsync(TeamMemberHistoryOperation.RunnerPath,
            request with { Query = query with { Figure = null, Source = $"health:{project.Id}/live/http", From = start.AddHours(-1) } }));
        Assert.Equal(1, Assert.Single(history.GetProperty("points").EnumerateArray())
            .GetProperty("data").GetProperty("total").GetInt32());

        var seriesPath = $"{team}/instances/{activation.InstanceId}/series?figure=Latency&granularity=day&from={start:O}";
        var viaApi = await ReadOk(currentOwner.GetAsync(seriesPath.Replace("+", "%2B", StringComparison.Ordinal)));
        Assert.Equal(coarse.GetProperty("points").GetArrayLength(), viaApi.GetProperty("points").GetArrayLength());

        using var stale = await client.PostAsJsonAsync(TeamMemberHistoryOperation.RunnerPath, request with { ClaimToken = "wrong" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var incomplete = new TeamMemberLeaseCompletion(runner.Runner.Id, workspace, claim.Key, claim.ClaimToken!,
            true, """{"items":[]}""", 10, 5, "model");
        Assert.Equal((false, "department-status-invalid"),
            await occurrences.CompleteAsync(incomplete, now.AddSeconds(1), default));
    }
}
