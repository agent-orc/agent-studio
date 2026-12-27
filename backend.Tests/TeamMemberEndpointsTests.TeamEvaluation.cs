using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.StudioData;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the host runs on the class's fake clock (_clock), which the fixture moves past these dates.

/// <summary>AGT-4965: figures per team version, the evaluation page and the Organisation department.</summary>
public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Team_version_figures_come_from_fixture_decisions_ledger_rows_and_overrides()
    {
        using var factory = BuildFactory(taskServer: () => new TeamFigureLedger(), configureServices: WithoutOrganisationWorker);
        var fixture = await SeedTeamEvaluationAsync(factory);
        using var owner = fixture.Owner;
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var evaluation = (await ReadOk<TeamEvaluation>(fixture.Owner.PostAsJsonAsync(
            $"/api/projects/{fixture.Project.Id}/team/evaluation", new { }), json))!;

        Assert.Equal(fixture.TeamId, evaluation.TeamId);
        Assert.True(evaluation.LedgerAvailable);
        // The decision written without a version set is counted, not attributed. The change
        // record of the hand-edited team file is no team decision.
        Assert.Equal(1, evaluation.DecisionsWithoutTeamVersion);
        Assert.Equal([fixture.First, fixture.Second], evaluation.Versions.Select(version => version.Version));
        Assert.Equal([1, 2], evaluation.Versions.Select(version => version.Number ?? 0));
        Assert.True(evaluation.Versions[1].Current);

        var first = evaluation.Versions[0];
        // The owner's own decision carries the team version but is not a team decision.
        Assert.Equal(3, first.Decisions);
        double? Value(TeamEvaluationVersion version, string figure) =>
            version.Figures.Single(cell => cell.Figure == figure).Value;
        Assert.Equal(2, Value(first, TeamFigures.EffectP50));
        Assert.Equal(3.6, Value(first, TeamFigures.EffectP90));
        Assert.Equal(33.3, Value(first, TeamFigures.Overrides));
        Assert.Equal(100, Value(first, TeamFigures.Disagreement));
        Assert.Equal(1, first.Figures.Single(cell => cell.Figure == TeamFigures.Disagreement).Basis);
        Assert.Equal(33.3, Value(first, TeamFigures.EscalatedUpward));
        Assert.Equal(33.3, Value(first, TeamFigures.EscalatedToOwner));
        Assert.Equal(0.1, Value(first, TeamFigures.Cost));
        Assert.Equal(0.0333, Value(first, TeamFigures.FollowUpCost));
        // The override and the bug card it triggered count once each.
        Assert.Equal(66.7, Value(first, TeamFigures.LaterErrors));
        Assert.Equal(33.3, Value(first, TeamFigures.SkippedChecks));
        Assert.Equal(1, Value(first, TeamFigures.DepartmentStatus));

        var second = evaluation.Versions[1];
        Assert.Equal(1, second.Decisions);
        Assert.Equal(1, Value(second, TeamFigures.EffectP50));
        var effect = second.Figures.Single(cell => cell.Figure == TeamFigures.EffectP50);
        Assert.Equal((2.0, "better"), (effect.PreviousValue, effect.Direction));
        Assert.Equal("better", second.Figures.Single(cell => cell.Figure == TeamFigures.Overrides).Direction);
        Assert.Equal("same", second.Figures.Single(cell => cell.Figure == TeamFigures.Cost).Direction);

        // Every figure is stored per team version and week.
        var points = factory.Services.GetRequiredService<TeamArchiveStore>().Points(fixture.TeamId);
        Assert.Equal(TeamFigures.All.Count * 2, points.Count);
        Assert.Equal(new DateOnly(2026, 11, 9), Assert.Single(points,
            point => point.Version == fixture.First && point.Figure == TeamFigures.Overrides).Week);
        Assert.Equal(new DateOnly(2026, 11, 16), Assert.Single(points,
            point => point.Version == fixture.Second && point.Figure == TeamFigures.Overrides).Week);
        Assert.Equal(evaluation.Series.Count, points.Count);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Organisation_department_writes_one_monthly_assessment_into_the_team_archive()
    {
        using var factory = BuildFactory(taskServer: () => new TeamFigureLedger(), configureServices: WithoutOrganisationWorker);
        var fixture = await SeedTeamEvaluationAsync(factory);
        fixture.Owner.Dispose();
        var services = factory.Services;
        var organisation = services.GetRequiredService<OrganisationDepartment>();

        // Within November nothing is due: the month is not closed yet.
        Assert.Equal(0, await organisation.WakeAsync(default));
        _clock.SetUtcNow(new DateTimeOffset(2026, 12, 1, 6, 0, 0, TimeSpan.Zero));
        Assert.Equal(1, await organisation.WakeAsync(default));
        Assert.Equal(0, await organisation.WakeAsync(default));

        var assessment = Assert.Single(services.GetRequiredService<TeamArchiveStore>().Assessments(fixture.TeamId));
        Assert.Equal(("2026-11", fixture.OrganisationId), (assessment.Month, assessment.AuthorInstanceId));
        Assert.Equal("bad", assessment.Status);
        Assert.InRange(assessment.Figures.Count, 3, 5);
        Assert.Equal("decisions", assessment.Figures[0].Figure);
        Assert.Equal(4, assessment.Figures[0].Value);
        Assert.Equal((0.0, "up"), (assessment.Figures[0].PreviousValue!.Value, assessment.Figures[0].Direction));
        Assert.Equal(25, assessment.Figures.Single(figure => figure.Figure == TeamFigures.Overrides).Value);
        Assert.Equal((fixture.Second, 2), (assessment.Version, assessment.VersionNumber));
        Assert.StartsWith("Find why checks were skipped", assessment.Recommendation, StringComparison.Ordinal);

        // The assessment is also the department report of the Organisation member.
        var report = Assert.Single(services.GetRequiredService<TeamMemberReportStore>().List(fixture.Project.WorkspaceId),
            row => row.InstanceId == fixture.OrganisationId);
        Assert.Equal((DepartmentReport.Template, "bad", assessment.Figures.Count),
            (report.Template, report.Status, report.Figures!.Count));
        Assert.Equal(assessment.Recommendation, Assert.Single(report.OpenItems).Title);
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected static readonly DateTime EvaluationStart = new(2026, 11, 10, 10, 0, 0, DateTimeKind.Utc);

    // The test wakes the department and measures change effects itself; the hourly workers would race it on the fake clock.
    private protected static void WithoutOrganisationWorker(IServiceCollection services)
    {
        foreach (var hosted in services.Where(service => service.ImplementationType == typeof(OrganisationWorker)
            || service.ImplementationType == typeof(ChangeEffectWorker)).ToArray())
            services.Remove(hosted);
    }

    private protected sealed record TeamEvaluationFixture(ProjectRecord Project, HttpClient Owner, string TeamId,
        string First, string Second, string OrganisationId);

    /// <summary>
    /// Two team versions. Version 1 has three team decisions (one escalated to the owner, one
    /// overridden with a bug card it triggered, one escalated upward with a second opinion and a
    /// skipped check), one owner decision and a watch report of its department. Version 2 has one
    /// decision. One decision of the project has no version set.
    /// </summary>
    private protected async Task<TeamEvaluationFixture> SeedTeamEvaluationAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory)
    {
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        var owner = await OwnerClientAsync(factory);
        var collection = $"/api/workspaces/{workspace}/team-members/instances";
        var quality = await CreateNoteTeamMember(owner, collection, new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var organisation = await CreateNoteTeamMember(owner, collection, new(OrganisationDepartment.RoleId,
            new(TeamMemberPlaces.Project, project.Id)));

        var data = services.GetRequiredService<StudioDataRepository>();
        var capture = services.GetRequiredService<StudioVersionCapture>();
        var scope = new TeamScope(workspace, project.Id);
        var teamId = workspace + ":" + project.Id;
        data.Read(scope.Path);
        WriteDataByHand(data.Root, scope.Path, JsonSerializer.Serialize(
            new TeamDefinition(1, [quality.InstanceId!, organisation.InstanceId!], [], []), TeamDefinition.Json));
        var first = GitNotes(data.Root, "rev-parse HEAD");
        capture.KeepDataSnapshot();

        var store = services.GetRequiredService<StudioDecisionStore>();
        var timeline = services.GetRequiredService<TimelineLog>();
        StudioDecisionVersion[] firstSet = [new(StudioVersionKinds.Team, teamId, first)];
        var t0 = EvaluationStart;
        StudioDecisionDecider Decider(string identity, string verdict, DateTime at, string kind = "operator") =>
            new(kind, identity, verdict, at);
        string Decision(string source, StudioDecisionStep step, StudioDecisionVersion[]? versions = null) =>
            store.Create(source, project.Id, source, [], new(), step, versions: versions)!;

        // Escalated to the owner, takes effect after two hours.
        var toOwner = Decision("evaluation-owner", new("team-member-recommendation", t0, StudioDecisionStatuses.Open,
            null, null, [Decider("quality", "track", t0)]), firstSet);
        store.Append(toOwner, "decided", new("item-decision", t0.AddHours(2), StudioDecisionStatuses.Decided, "track", null,
            [Decider("human:owner", "track", t0.AddHours(2), "owner")]));
        // Takes effect at once, later overridden by the owner; it triggered a bug card.
        var overridden = Decision("evaluation-override", new("review", t0, StudioDecisionStatuses.Decided, "ship", null,
            [Decider("quality", "ship", t0)]), firstSet);
        Assert.True(store.Override(store.Read(overridden)!, 1, new("owner-override", t0.AddDays(1),
            StudioDecisionStatuses.Overridden, "hold", "Too early.", [Decider("human:owner", "hold", t0.AddDays(1), "owner")],
            OverrideReference: "override:1"), []));
        // Escalated upward, where the second opinion disagrees; takes effect after four hours.
        var upward = Decision("evaluation-upward", new("team-member-recommendation", t0, StudioDecisionStatuses.Open,
            null, null, [Decider("quality", "ship", t0)]), firstSet);
        store.Append(upward, "decided", new("item-decision", t0.AddHours(4), StudioDecisionStatuses.Decided, "hold", null,
            [Decider("chief-of-staff", "hold", t0.AddHours(4))]));
        // The owner's own decision and a decision written before version sets existed.
        Decision("evaluation-owner-own", new("choice-recorded", t0, StudioDecisionStatuses.Decided, "a", null,
            [Decider("human:owner", "a", t0, "owner")]), firstSet);
        Decision("evaluation-legacy", new("review", t0, StudioDecisionStatuses.Decided, "ship", null,
            [Decider("quality", "ship", t0)]));

        WriteCard("evaluation-bug", "ALPHA-91", overridden, PipelineTypes.Bug);
        var checkedCard = WriteCard("evaluation-check", "ALPHA-92", upward, "feature");
        timeline.Append(checkedCard, new TimelineEvent
        {
            Kind = TimelineEventKinds.BriefCheckUnavailable, Ts = t0.AddHours(1),
            Details = new() { ["reason"] = "model-error" },
        });
        services.GetRequiredService<TaskIndexCache>().ForceRefresh();

        services.GetRequiredService<TeamMemberReportStore>().SaveCompleted(workspace, new TeamMemberReportRecordV1(
            "prp_evaluation", quality.TeamMemberId, "quality-lead", "evaluation-week", DepartmentReport.Template,
            "published", "completed", t0.AddHours(1), [], [], [], 0, 1)
        {
            InstanceId = quality.InstanceId,
            Status = "watch",
            StatusReason = "Two gate regressions this week",
            Figures = [new("Open bugs", 3, "cards", "bugs", null), new("Gate regressions", 2, "runs", "gate", null),
                new("Revokes after acceptance", 0, "cards", "lanes", null)],
        });

        WriteDataByHand(data.Root, scope.Path, JsonSerializer.Serialize(
            new TeamDefinition(1, [quality.InstanceId!, organisation.InstanceId!], [], [], WeeklyBudgetUsd: 40), TeamDefinition.Json));
        var second = GitNotes(data.Root, "rev-parse HEAD");
        capture.KeepDataSnapshot();
        var later = t0.AddDays(7);
        var calm = Decision("evaluation-second", new("team-member-recommendation", later, StudioDecisionStatuses.Open,
            null, null, [Decider("quality", "track", later)]), [new(StudioVersionKinds.Team, teamId, second)]);
        store.Append(calm, "decided", new("item-decision", later.AddHours(1), StudioDecisionStatuses.Decided, "track", null,
            [Decider("quality", "track", later.AddHours(1))]));

        _clock.SetUtcNow(new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero));
        owner.Dispose();
        return new(project, await OwnerClientAsync(factory), teamId, first, second, organisation.InstanceId!);

        string WriteCard(string folder, string key, string triggeredBy, string taskType)
        {
            var path = Path.Combine(project.StorageLocation, TaskStates.Backlog, folder);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "task.json"), JsonSerializer.Serialize(new
            {
                id = folder, key, title = folder, state = TaskStates.Backlog, taskType, triggeredBy,
                createdAt = EvaluationStart.AddHours(3),
            }));
            File.WriteAllText(Path.Combine(path, "prompt.md"), "Evaluation fixture card.");
            return path;
        }
    }

    private protected static async Task<T?> ReadOk<T>(Task<HttpResponseMessage> request, JsonSerializerOptions json)
    {
        using var response = await request;
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<T>(json);
    }

    /// <summary>Ledger rows: every decision cost 0.10 USD to make; each triggered card 0.05 USD.</summary>
    private protected sealed class TeamFigureLedger : HttpMessageHandler
    {
        private static ModelCallTotals Usd(decimal usd, long calls = 1) => new(calls, 100, 0, 0, 80, 0, 20, calls, 0, 0, usd);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsolutePath != "/api/v1/model-calls/decision-cost")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            var body = (await request.Content!.ReadFromJsonAsync<DecisionCostLedgerRequest>(ct))!;
            var targets = body.Targets.Select(target => new ModelCallGroup($"{target.Kind}:{target.Id}", Usd(0.05m))).ToArray();
            var consequences = targets.Length == 0 ? new ModelCallTotals(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null)
                : Usd(0.05m * targets.Length, targets.Length);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new DecisionCostLedgerResult([new("quality", Usd(0.10m))], targets, consequences)),
            };
        }
    }
}
