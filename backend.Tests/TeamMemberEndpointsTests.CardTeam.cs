using System.Net;
using System.Net.Http.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5870: what the team says about a card, and the later check of a condition that its review left open.</summary>
public sealed partial class TeamMemberEndpointsTeamChangeTests
{
    private const string TeamRoute = "/api/tasks/acceptance-card/team", CheckRoute = "/api/tasks/acceptance-card/conditions/check";

    [Fact]
    public async Task The_team_read_has_a_statement_per_staffed_role_and_keeps_an_objection_beside_its_later_check()
    {
        using var factory = BuildAcceptanceFactory(new AcceptanceAnswers("accept", "accept"));
        using var setup = await OwnerClientAsync(factory);
        var (project, _, quality, folder) = await HoldCardAsync(factory, setup, "shadow");
        // The probation of the members outlasts a session.
        using var owner = await OwnerClientAsync(factory);
        Brief(folder, "The plan names a date.", "The plan names its risks.");

        var before = await Team(owner);
        Assert.Equal([("quality-lead", quality.InstanceId!, CardStatementStates.Waits)],
            before.Statements.Select(item => (item.RoleId, item.MemberId, item.State)));
        Assert.Empty(before.Rounds);
        Assert.False(before.Conditions.Recorded);
        Assert.Equal(["The plan names a date.", "The plan names its risks."], before.Conditions.Items.Select(item => item.Text));

        Settle(folder, "rev_old", 1, null);
        var old = await Team(owner);
        Assert.False(old.Conditions.Recorded);
        Assert.All(old.Conditions.Items, item => Assert.Null(item.State));
        Assert.Equal(CardStatementStates.Fits, Assert.Single(old.Statements).State);

        foreach (var role in new[] { "review-lead", "release-manager", "cost-controller" })
            await CreateNoteTeamMember(owner, $"/api/workspaces/{project.WorkspaceId}/team-members/instances", new(role, new(TeamMemberPlaces.Project, project.Id)));
        Settle(folder, "rev_new", 2, Answers());
        var team = await Team(owner);
        Assert.Equal([("quality-lead", CardStatementStates.Objection), ("review-lead", CardStatementStates.Fits),
            ("release-manager", CardStatementStates.Fits), ("cost-controller", CardStatementStates.Waits)],
            team.Statements.Select(item => (item.RoleId, item.State)));
        Assert.Equal((true, "rev_new", 2, true), (team.Conditions.Recorded, team.Conditions.AttemptId!, team.Conditions.Round!.Value, team.MayCheck));
        Assert.Equal([1, 2], team.Rounds.Select(round => round.Number));
        Assert.Null(team.Recommendation);

        async Task<HttpStatusCode> Check(string attempt, int number, string reason)
        {
            using var response = await owner.PostAsJsonAsync(CheckRoute, new CheckConditionRequest(attempt, number, reason));
            return response.StatusCode;
        }
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var invite = security.InviteUser(new InviteUserRequest("card.viewer", "Card Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject(project.Id))]));
        var session = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, Password));
        using (var viewer = factory.CreateClient(new() { BaseAddress = new Uri("https://studio.test"), HandleCookies = false }))
        {
            viewer.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session.SessionToken}");
            viewer.DefaultRequestHeaders.Add("X-CSRF-Token", session.CsrfToken);
            viewer.DefaultRequestHeaders.Add("Origin", "https://studio.test");
            Assert.False((await Team(viewer)).MayCheck);
            using var refused = await viewer.PostAsJsonAsync(CheckRoute, new CheckConditionRequest("rev_new", 2, "Seen."));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
        Assert.Equal(HttpStatusCode.Conflict, await Check("rev_old", 2, "Seen."));
        Assert.Equal(HttpStatusCode.Conflict, await Check("rev_new", 1, "Seen."));
        Assert.Equal(HttpStatusCode.BadRequest, await Check("rev_new", 2, "  "));
        Assert.Equal(HttpStatusCode.BadRequest, await Check("rev_new", 2, new string('x', 501)));
        Assert.Equal(HttpStatusCode.Conflict, await Check("rev_new", 3, "Seen."));
        Assert.Null((await Team(owner)).Conditions.Items[1].Check);
        Assert.Equal(HttpStatusCode.OK, await Check("rev_new", 2, "Chapter 3 lists them."));
        Assert.Equal(HttpStatusCode.OK, await Check("rev_new", 2, "A second answer changes nothing."));

        var resolved = await Team(owner);
        var item = resolved.Conditions.Items[1];
        Assert.Equal(("partly", "Two risks are missing.", "Chapter 3 lists them."), (item.State, item.Proof, item.Check!.Reason));
        Assert.NotEmpty(item.Check.By);
        Assert.Equal(CardStatementStates.Fits, resolved.Statements[0].State);
        Assert.NotEqual(team.Revision, resolved.Revision);

        // A carried verdict keeps the check; a new answer of a review starts without it.
        Settle(folder, "rev_carried", 3, Answers(), "rev_new");
        Assert.NotNull((await Team(owner)).Conditions.Items[1].Check);
        Settle(folder, "rev_again", 4, Answers());
        Assert.Null((await Team(owner)).Conditions.Items[1].Check);

        Brief(folder, "The plan names a date.", "The plan names its cost.");
        Assert.False((await Team(owner)).Conditions.Recorded);
    }

    [Fact]
    public async Task A_member_that_accepts_the_card_answers_the_conditions_its_review_left_open()
    {
        using var factory = BuildAcceptanceFactory(new AcceptanceAnswers("accept", "accept"));
        using var setup = await OwnerClientAsync(factory);
        var (project, holder, _, folder) = await HoldCardAsync(factory, setup, "act", legacyLaneEntry: true);
        Brief(folder, "The plan names a date.", "The plan names its risks.");
        Settle(folder, "rev_1", 1, Answers());
        factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();

        await PassAsync(factory);
        factory.Services.GetRequiredService<AcceptanceTeamDecisions>().ReconcilePending();
        using var owner = await OwnerClientAsync(factory);

        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob("acceptance-card", project.StorageLocation)!;
        Assert.Equal(TaskStates.Completed, card.State);
        var check = (await Team(owner)).Conditions.Items[1].Check!;
        Assert.Equal((holder.Name, AcceptanceAnswers.FirstReason), (check.By, check.Reason));
        Assert.Single(factory.Services.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath),
            row => row.Kind == TimelineEventKinds.ConditionChecked);
    }

    [Fact]
    public async Task An_acceptance_that_stopped_between_two_answers_stores_the_rest_before_its_receipt()
    {
        var gate = (PipelineStepStatus status) => { };
        using var factory = BuildAcceptanceFactory(new AcceptanceAnswers("accept", "accept", () => gate(PipelineStepStatus.Failed)));
        using var setup = await OwnerClientAsync(factory);
        var (project, holder, _, folder) = await HoldCardAsync(factory, setup, "act", legacyLaneEntry: true);
        Brief(folder, "The plan names a date.", "The plan names its risks.");
        Settle(folder, "rev_1", 1, Answers().Select(answer => answer with { State = "open" }).ToArray());
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        scanner.InvalidateCache();
        var pipeline = factory.Services.GetRequiredService<PipelineExecutionLog>();
        gate = status =>
        {
            pipeline.Begin(folder, PipelineCatalogue.Standard, project.DisplayName, "acceptance-card");
            pipeline.RecordStep(folder, new PipelineStepExecution
            {
                StepId = PipelineCatalogue.BuildTestGateStepId, Kind = StepKind.Tool, Status = status,
                StartedAt = _clock.GetUtcNow().UtcDateTime, CompletedAt = _clock.GetUtcNow().UtcDateTime,
            });
        };

        // Both members accept, and a gate that fails meanwhile keeps the decision from being applied.
        await PassAsync(factory);
        gate(PipelineStepStatus.Passed);
        TaskInfo Card() => scanner.FindJob("acceptance-card", project.StorageLocation)!;
        Assert.Equal(TaskStates.HumanReview, Card().State);
        var records = factory.Services.GetRequiredService<StudioDecisionStore>();
        var record = Assert.Single(records.List("card", "ALP-456"));
        Assert.Contains(record.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome && step.Choice == "accept");

        // What a process leaves behind that ends after the move and the first answer.
        var actor = "team-member:" + holder.InstanceId;
        var move = await factory.Services.GetRequiredService<TaskTransitionService>().MoveAsync("acceptance-card", TaskStates.Completed,
            project.StorageLocation, cause: actor, reason: "Accepted.", operatorOverride: true, operationId: record.Id);
        Assert.Equal(MoveJobStatus.Success, move.Status);
        var conditions = factory.Services.GetRequiredService<CardConditionStore>();
        Assert.True(conditions.Check(Card(), "rev_1", conditions.Read(Card()).Items[0], actor, holder.Name!, "Stored before the stop.", _clock.GetUtcNow()));

        var acceptance = factory.Services.GetRequiredService<AcceptanceTeamDecisions>();
        acceptance.ReconcilePending();
        acceptance.ReconcilePending();
        Assert.Contains(records.Read(record.Id)!.Timeline, step => step.Kind == "acceptance-applied");

        Assert.Equal(["Stored before the stop.", AcceptanceAnswers.FirstReason],
            conditions.Read(Card()).Items.Select(item => item.Check!.Reason));
        Assert.Equal(["condition", "condition", "acceptance-applied"],
            factory.Services.GetRequiredService<TimelineLog>().ReadAll(Card().FolderPath)
                .Select(row => row.Kind == TimelineEventKinds.ConditionChecked ? "condition" : row.Details?.GetValueOrDefault("action"))
                .Where(step => step is "condition" or "acceptance-applied"));
        Assert.Equal("accept", records.Read(record.Id)!.Choice);
    }

    [Fact]
    public async Task The_review_lead_recommends_what_its_verdict_says()
    {
        using var factory = BuildAcceptanceFactory(new AcceptanceAnswers("accept", "accept"));
        using var setup = await OwnerClientAsync(factory);
        var (_, _, _, folder) = await HoldCardAsync(factory, setup, "shadow", giverRole: "review-lead");
        Brief(folder, "The plan names a date.", "The plan names its risks.");
        Settle(folder, "rev_1", 1, Answers());
        factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();

        await PassAsync(factory);
        using var owner = await OwnerClientAsync(factory);

        var team = await Team(owner);
        var lead = team.Statements.Single(item => item.RoleId == "review-lead");
        Assert.Equal(("Acceptance verdict", "accept", lead.MemberId), (lead.Source.Label, team.Recommendation!.Choice, team.Recommendation.MemberId));
        // A verdict on an earlier delivery no longer counts after another review.
        Settle(folder, "rev_2", 24 * 365 * 60, Answers());
        Assert.Null((await Team(owner)).Recommendation);
    }

    private static async Task<CardTeamResponse> Team(HttpClient client)
    {
        using var response = await client.GetAsync(TeamRoute);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<CardTeamResponse>())!;
    }

    private static void Brief(string folder, params string[] conditions)
        => File.WriteAllText(Path.Combine(folder, "prompt.md"),
            "# Plan\n\nDeliver a plan for the next release.\n\n## Acceptance\n\n" + string.Concat(conditions.Select(text => $"- {text}\n")));

    private static ReviewConditionDto[] Answers() =>
    [
        new(1, "proven", "The plan says March.", "file", "results/status.md") { Text = "The plan names a date." },
        new(2, "partly", "Two risks are missing.") { Text = "The plan names its risks." },
    ];

    private void Settle(string folder, string attempt, int hour, ReviewConditionDto[]? answers, string? carriedFrom = null)
    {
        var report = RunTimeBreakdownTests.Report(ReviewOutcomeKinds.Pass) with
        {
            Verdicts = [new("requirement-fit", "pass", "", "The plan is complete.", CarriedOverFrom: carriedFrom) { Conditions = answers }],
        };
        RemoteReviewSettlementJournal.Write(folder, new RemoteReviewSettlementEntry
        {
            AttemptId = attempt, TaskKey = "ALP-456", IdempotencyKey = report.IdempotencyKey, Report = report,
            ReportSha256 = RemoteReviewSettlementJournal.Hash(report), ReceivedAtUtc = DateTime.UnixEpoch.AddHours(hour),
        });
    }
}
