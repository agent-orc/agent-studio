using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.TeamMembers;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTests
{
    [Theory]
    [InlineData("production-lead")]
    [InlineData("review-lead")]
    public async Task Project_only_departments_refuse_installation_placement(string role)
    {
        using var factory = BuildFactory();
        var project = RegisterAlpha(factory);
        using var owner = await OwnerClientAsync(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        using var response = await owner.PostAsJsonAsync($"/api/workspaces/{project.WorkspaceId}/team-members/instances",
            new TeamMemberCreateRequest(role, new(TeamMemberPlaces.Installation, InstallationModelWatch.ScopeId)));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("team-member-place-not-allowed", (await Body(response)).GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("production-lead")]
    [InlineData("quality-lead")]
    [InlineData("review-lead")]
    public async Task Project_department_publishes_measured_figures_in_the_workspace_report_feed(string role)
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        var team = $"/api/workspaces/{workspace}/team-members";
        using var owner = await OwnerClientAsync(factory);
        var activation = await CreateNoteTeamMember(owner, team + "/instances",
            new(role, new(TeamMemberPlaces.Project, project.Id)));
        _clock.SetUtcNow(activation.ShadowUntil.AddDays(1));
        using var reader = await OwnerClientAsync(factory);
        await ReadOk(reader.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(reader.PostAsJsonAsync(team + "/renew-grants", new { }));
        activation = services.GetRequiredService<TeamMemberActivationStore>().FindInstance(workspace, activation.InstanceId!)!;

        var now = _clock.GetUtcNow().UtcDateTime;
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var admitted = Assert.Single(scheduling.Sweep(workspace, now, null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [activation.InstanceId!] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "department-test")],
            }, _ => new("ok", true, ["runner"], true)), row => row.State == TeamMemberOccurrenceStates.Admitted);
        var cutoff = admitted.WindowEndUtc;
        var folder = Path.Combine(project.StorageLocation, TaskStates.Backlog, "alpha-card");
        var timeline = services.GetRequiredService<TimelineLog>();
        if (role == "quality-lead")
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
            {
                id = "alpha-card", title = "Alpha bug", state = TaskStates.Backlog,
                taskType = PipelineTypes.Bug, createdAt = cutoff.AddDays(-2),
            }));
            services.GetRequiredService<TaskIndexCache>().ForceRefresh();
            Assert.True(timeline.Append(folder, new TimelineEvent
            {
                Ts = cutoff.AddDays(-1), Kind = TimelineEventKinds.LaneChanged,
                Details = new() { ["from"] = TaskStates.Completed, ["to"] = TaskStates.Backlog },
            }));
            services.GetRequiredService<HealthCheckStore>().Save(project.DisplayName, new ProjectHealthState
            {
                Environments = new()
                {
                    ["live"] = new() { OpenIncident = new("live/incident", "live", "Live", cutoff.AddHours(-2),
                        EnvironmentKind: EnvironmentKinds.Production) },
                },
            });
            services.GetRequiredService<PostMergeRunStore>().UpdateIncidents(project.Id, _ =>
                [new("red", "repair", "FixForward", cutoff.AddHours(-1), cutoff, "merge", [], [], OriginalTaskId: "alpha-card")]);
        }
        else if (role == "review-lead")
        {
            var head = new string('a', 40);
            foreach (var (attempt, verdict, at) in new[]
            {
                ("first", "Pass", cutoff.AddHours(-2)), ("second", "ProductFailure", cutoff.AddHours(-1)),
            })
            {
                await File.WriteAllTextAsync(Path.Combine(folder, $"remote-review-grade-{attempt}.md"), $"""
                    ---
                    type: remote-review-grade
                    attemptId: {attempt}
                    receivedAt: {at:O}
                    outcome: {verdict}
                    actualHead: {head}
                    ---
                    """);
                Assert.True(timeline.Append(folder, new TimelineEvent
                {
                    Ts = at.AddMinutes(-20), Kind = TimelineEventKinds.ReviewAttemptClaimed, RunId = attempt,
                }));
            }
            Assert.True(timeline.Append(folder, new TimelineEvent
            {
                Ts = cutoff.AddHours(-2), Kind = TimelineEventKinds.OrchestratorVerdictAccepted,
            }));
            Assert.True(timeline.Append(folder, new TimelineEvent
            {
                Ts = cutoff.AddMinutes(-90), Kind = TimelineEventKinds.HumanReviewDecided,
                Actor = TimelineActors.Human("Owner"), Details = new() { ["decision"] = "send-back" },
            }));
        }

        var grounds = occurrences.BuildGrounds(admitted, activation, now);
        var body = JsonSerializer.SerializeToUtf8Bytes(grounds, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(body));
        var claim = Assert.IsType<TeamMemberOccurrenceReceipt>(
            scheduling.Claim(workspace, admitted.Key, "runner", now, digest, "model"));
        var groundsDir = Path.Combine(_workspace, ".metadata", "persona-grounds");
        Directory.CreateDirectory(groundsDir);
        await File.WriteAllBytesAsync(Path.Combine(groundsDir, claim.ClaimToken + ".json"), body);

        // Deliberately omit figures. The publisher must use the measurements from the saved grounds.
        var completion = new TeamMemberLeaseCompletion("runner", workspace, claim.Key, claim.ClaimToken!, true,
            """{"items":[],"status":"good","statusReason":"The project is on track."}""", 100, 20, "model");
        Assert.Equal((true, null), await occurrences.CompleteAsync(completion, now.AddSeconds(1), default));

        var report = Assert.Single(await ReadReportsAsync(reader, team), row => row.OccurrenceKey == claim.Key);
        Assert.Equal(("department-v1", "published", activation.InstanceId), (report.Template, report.State, report.InstanceId));
        var figures = Assert.IsAssignableFrom<IReadOnlyList<TeamMemberFigure>>(report.Figures)
            .ToDictionary(figure => figure.Name, figure => figure.Value);
        if (role == "production-lead")
        {
            Assert.Equal(("watch", "No production environment is declared for this project."), (report.Status, report.StatusReason));
            Assert.Equal(3, figures.Count);
            Assert.Equal(0, figures["Declared production environments"]);
        }
        else if (role == "quality-lead")
        {
            Assert.Equal(5, figures.Count);
            Assert.Equal(1, figures["Open bugs"]);
            Assert.Equal(1, figures["New bugs per week"]);
            Assert.Equal(1, figures["Live app incidents"]);
            Assert.Equal(1, figures["Revokes after acceptance"]);
            Assert.Equal(1, figures["Gate regressions"]);
        }
        else
        {
            Assert.Equal(2, figures["Review rounds per reviewed card"]);
            Assert.Equal(1, figures["Human reversals of auto accept"]);
            Assert.Equal(1, figures["Later verdict changes on the same delivery"]);
            Assert.Equal(20, figures["Median time to remote verdict"]);
            Assert.Equal(0, figures["Parked blocking aspects"]);
        }
        Assert.All(report.Figures!, figure => Assert.Contains(figure.Source, report.SourcesRead));
    }

    [Fact]
    public async Task Production_alarm_wakes_only_its_project_once_even_when_the_incident_has_recovered()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var other = services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Path.Combine(_workspace, "projects", "other"), "other", project.WorkspaceId, _clock);
        var team = $"/api/workspaces/{project.WorkspaceId}/team-members";
        using var owner = await OwnerClientAsync(factory);
        var production = await CreateNoteTeamMember(owner, team + "/instances",
            new("production-lead", new(TeamMemberPlaces.Project, project.Id)));
        var foreign = await CreateNoteTeamMember(owner, team + "/instances",
            new("production-lead", new(TeamMemberPlaces.Project, other.Id)));

        var now = _clock.GetUtcNow().UtcDateTime.AddMinutes(10);
        var incident = new EnvironmentIncident("live/incident", "live", "Live",
            production.ActivatedAt.AddMinutes(-1), now.AddMinutes(-1), EnvironmentKind: EnvironmentKinds.Production)
        {
            OpenedAt = now.AddMinutes(-5),
        };
        services.GetRequiredService<HealthCheckStore>().Save(project.DisplayName, new ProjectHealthState
        {
            Environments = new() { ["live"] = new() { LastIncident = incident, IncidentHistory = [incident] } },
        });
        var sweep = services.GetRequiredService<TeamMemberSweepCoordinator>();
        var alarm = Assert.Single(await sweep.SweepAsync(now, [], default), row => row.WakeCause == "alarm");
        Assert.Equal((production.InstanceId, incident.OpenedAt.Value.UtcDateTime), (alarm.InstanceId, alarm.WindowEndUtc));
        Assert.Contains(DepartmentSources.IncidentOpened, alarm.TriggerKinds);
        Assert.DoesNotContain(await sweep.SweepAsync(now.AddMinutes(1), [], default),
            row => row.WakeCause == "alarm" && (row.Key != alarm.Key || row.InstanceId == foreign.InstanceId));
    }
}
