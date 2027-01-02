using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.Registry;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5016 (Owner decision 13.12.2026): archiving is not sensitive, so a
/// team member's occurrence session archives by the operator rule of
/// AGT-4743: a written one-line reason. Whether it may discard unintegrated
/// delivery follows the level of <c>card.archive-override</c> (AGT-5883);
/// the explicit override flag and acceptance stay with the Owner.
/// </summary>
public sealed partial class OperatorApprovalFlowTests
{
    private const string TeamMemberOccurrence = "occ-archive";

    [Fact]
    public async Task A_team_member_archives_an_unstarted_card_only_with_a_one_line_reason()
    {
        _guardedDelivery = true;
        using var factory = BuildFactory();
        var (member, actor) = await TeamMemberClientAsync(factory);
        using var _ = member;

        using (var missing = await Move(member, "alpha-card", new { targetState = TaskStates.Archive }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal(OperatorArchivePolicy.ReasonRequired, await Error(missing));
        }
        using (var multiline = await Move(member, "alpha-card", new { targetState = TaskStates.Archive, reason = "Stale card\nsecond line" }))
            Assert.Equal(OperatorArchivePolicy.ReasonRequired, await Error(multiline));
        Assert.Equal(TaskStates.Backlog, CardState(factory, "alpha-card"));

        await ReadOk(Move(member, "alpha-card", new { targetState = TaskStates.Archive, reason = StaleReason }));

        Assert.Equal(TaskStates.Archive, CardState(factory, "alpha-card"));
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob("alpha-card", ProjectPath("alpha"))!;
        var moved = factory.Services.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath)
            .Last(evt => evt.Kind == TimelineEventKinds.LaneChanged);
        Assert.Equal((actor, TaskStates.Archive, StaleReason), (moved.Actor, moved.Details!["to"], moved.Details["reason"]));
        var log = await factory.Services.GetRequiredService<OperatorCoordinationStore>().ReadAsync("alpha", 0, CancellationToken.None);
        var entry = Assert.Single(log, item => item.Kind == "did");
        Assert.Equal((actor, $"Archived alpha-card: {StaleReason}"), (entry.Actor, entry.Text));
    }

    [Fact]
    public async Task A_team_member_archive_of_unintegrated_delivery_is_refused_and_recorded_for_the_Owner()
    {
        _guardedDelivery = true;
        using var factory = BuildFactory(("alpha-done", TaskStates.Completed));
        var folder = Path.Combine(ProjectPath("alpha"), TaskStates.Completed, "alpha-done");
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "alpha-done", title = "alpha-done", state = TaskStates.Completed, order = 9, agent = "codex", kind = "task",
            requiresIntegration = true,
            commits = new[] { new { sha = new string('a', 40), message = "Delivery" } },
        }));
        factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        SetArchiveLevel(factory, OperatorOperationIds.CardArchiveOverride, OperatorConfirmationLevels.Click);
        var (member, actor) = await TeamMemberClientAsync(factory);
        using var _ = member;

        using (var refused = await Move(member, "alpha-done", new { targetState = TaskStates.Archive, reason = StaleReason }))
        {
            var body = await refused.Content.ReadAsStringAsync();
            Assert.True(refused.StatusCode == HttpStatusCode.Conflict, body);
            var root = JsonDocument.Parse(body).RootElement;
            Assert.Equal(OperatorArchivePolicy.NeedsOwner, root.GetProperty("error").GetString());
            Assert.True(root.GetProperty("requested").GetBoolean());
        }
        Assert.Equal(TaskStates.Completed, CardState(factory, "alpha-done"));
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob("alpha-done", ProjectPath("alpha"))!;
        var request = Assert.IsType<TaskArchiveRequest>(OperatorArchivePolicy.OpenRequest(card));
        Assert.Equal((actor, StaleReason), (request.RequestedBy, request.Reason));
        Assert.Single(factory.Services.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath),
            evt => evt.Kind == TimelineEventKinds.ArchiveRequested && evt.Actor == actor);

        // The override stays with the Owner: a team member cannot request it.
        await AssertRefused(Move(member, "alpha-done", new
        {
            targetState = TaskStates.Archive, archiveOverride = true, reason = StaleReason,
        }), OperatorPolicyReasons.GrantRequired);
        Assert.Equal(TaskStates.Completed, CardState(factory, "alpha-done"));
    }

    [Fact]
    public async Task A_team_member_archive_keeps_its_grant_path_when_the_Owner_raises_the_archive_level()
    {
        _guardedDelivery = true;
        using var factory = BuildFactory();
        var (member, _) = await TeamMemberClientAsync(factory);
        using var client = member;
        using (var owner = await OwnerClientAsync(factory))
        {
            await StepUpAsync(factory, owner);
            await ReadOk(owner.PutAsJsonAsync("/api/auth/iam/operator-confirmation-levels/" + OperatorOperationIds.CardArchive,
                new { level = OperatorConfirmationLevels.Click }));
        }

        await AssertRefused(Move(member, "alpha-card", new { targetState = TaskStates.Archive, reason = StaleReason }),
            OperatorPolicyReasons.GrantRequired);
        Assert.Equal(TaskStates.Backlog, CardState(factory, "alpha-card"));
    }

    [Fact]
    public async Task Other_service_accounts_stay_outside_the_team_member_admission_and_the_archive_rule()
    {
        _guardedDelivery = true;
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var ownerId = store.ListUsers().Single(user => user.Username == "first.owner").Id;
        var account = store.CreateServiceAccount(new CreateServiceAccountRequest("plain developer", null,
            [new IamGrantRequest(IamRoles.Developer, IamScope.ForProject("alpha"))]), ownerId);
        var token = store.CreateServiceAccountToken(account.Id, new CreateServiceAccountTokenRequest("test", null), ownerId);
        var principal = store.AuthenticateServiceAccount(token.Secret, recordOperatorUse: false)!;
        var (_, _, sessionToken) = StartSession(factory);
        var operatorSession = store.AuthenticateOperatorSession(sessionToken, recordUse: false)!;

        // The team member admission is for team members only; other principals keep their own paths.
        Assert.False(OperatorArchivePolicy.IsTeamMember(principal));
        Assert.False(OperatorArchivePolicy.IsTeamMember(operatorSession));
        Assert.False(OperatorArchivePolicy.AdmitsTeamMemberArchive(principal, OperatorOperationIds.CardArchive,
            OperatorConfirmationLevels.Free));
        Assert.False(OperatorArchivePolicy.AdmitsTeamMemberArchive(operatorSession, OperatorOperationIds.CardArchive,
            OperatorConfirmationLevels.Free));

        // Without the Admin or Operator role (AGT-5883) a service account keeps its role path:
        // the archive rule does not apply, so it writes no operator log entry.
        using var plain = BearerClient(factory, token.Secret);
        await ReadOk(Move(plain, "alpha-card", new { targetState = TaskStates.Archive, reason = StaleReason }));
        var log = await factory.Services.GetRequiredService<OperatorCoordinationStore>().ReadAsync("alpha", 0, CancellationToken.None);
        Assert.DoesNotContain(log, item => item.Kind == "did");
    }

    /// <summary>
    /// Activates the operations warden in the default workspace and mints one
    /// occurrence session, as the platform does when it admits an occurrence.
    /// </summary>
    private async Task<(HttpClient Client, string Actor)> TeamMemberClientAsync(WebApplicationFactory<Program> factory)
    {
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        using (var owner = await OwnerClientAsync(factory))
        {
            await StepUpAsync(factory, owner);
            await ReadOk(owner.PostAsJsonAsync($"/api/workspaces/{workspaceId}/team-members/operations-warden/activate", new { }));
        }
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var session = security.MintTeamMemberOccurrenceSession(workspaceId, "operations-warden", TeamMemberOccurrence);
        var principal = security.AuthenticateOperatorSession(session.Secret, recordUse: false)!;
        Assert.True(OperatorArchivePolicy.IsTeamMember(principal));
        Assert.DoesNotContain(security.ListStandingGrants(session.Principal.Id),
            grant => grant.Operations.Contains(OperatorOperationIds.CardArchive));
        var client = BearerClient(factory, session.Secret);
        client.DefaultRequestHeaders.Add("X-TeamMember-Occurrence-Id", TeamMemberOccurrence);
        return (client, principal.ActorId);
    }
}
