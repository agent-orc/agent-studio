using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Goals;
using AgentStudio.Orchestrator;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Chat_edits_require_their_own_preview_and_keep_it_with_the_human_and_turn_in_each_change_record()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var services = factory.Services;
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var member = await CreateNoteTeamMember(owner, $"/api/workspaces/{scope.WorkspaceId}/team-members/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var team = new TeamDefinition(1, [member.InstanceId!], [],
            [new(OperatorOperationIds.GoalChange, TeamDecisionRight.OwnerOnly, member.Handle!, scope),
             new(OperatorOperationIds.TeamMemberChangeRequest, TeamDecisionRight.OwnerOnly, member.Handle!, scope),
             new(OperatorOperationIds.CatalogueChange, TeamDecisionRight.OwnerOnly, member.Handle!, scope),
             new(TeamAuthority.Edit, TeamDecisionRight.Alone, member.Handle!, scope)]);
        var repository = services.GetRequiredService<StudioDataRepository>();
        repository.Read(scope.Path);
        WriteDataByHand(repository.Root, scope.Path, JsonSerializer.Serialize(team, TeamDefinition.Json));

        var root = $"/api/projects/{project.Id}";
        var goal = (await ReadOk(owner.PostAsJsonAsync(root + "/goals",
            new CreateGoalRequest { Type = "outcome", Title = "Reduce delays", Owner = member.Handle })))
            .GetProperty("goal").GetProperty("key").GetString()!;
        const string rule = "check-fixtures";
        const string ruleHeader = """
            ---
            {"schemaVersion":1,"id":"check-fixtures","version":"1.0.0","heading":"Check fixtures","appliesTo":{"cli":["*"],"mode":["*"]}}
            ---
            """;
        await ReadOk(owner.PutAsJsonAsync(root + "/prompt-rules/" + rule, new SetProjectRuleRequest(ruleHeader + "\nRun once.\n", null)));

        var turn = new OrchestratorChatTurn { Id = "chat-change-turn", Role = OrchestratorChatRoles.Orchestrator };
        var route = services.GetRequiredService<ChatMemberProposals>();
        var context = new ChatRecipientContext(project, "project", [], []);
        var draft = team with { WeeklyBudgetUsd = 10000 };
        var reply = route.Route(context, member, "alpha", project.StorageLocation, ChangeChatContext, null, "change-run",
            turn, [
                Action(ChatActionKinds.GoalSet, new { goal, changes = new { title = "Reduce wait times" } }),
                Action(ChatActionKinds.MemberModelSet, new { member = member.Handle, modelCategory = "Frontier" }),
                Action(ChatActionKinds.AgentRuleSet, new { rule, markdown = ruleHeader + "\nRun twice.\n" }),
                Action(ChatActionKinds.TeamEdit, new { definition = JsonSerializer.SerializeToElement(draft, TeamDefinition.Json) }),
            ]);
        Assert.Equal(4, reply.Proposals!.Count);

        var store = services.GetRequiredService<StudioDecisionStore>();
        foreach (var item in reply.Proposals)
        {
            var url = $"{ChangeChat}/proposals/{item.Id}/approve";
            using var missing = await owner.PostAsync(url, null);
            Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
            var request = item.ImpactPreview!.Value.Deserialize<ChangePreviewRequest>(PreviewJson)!;
            var wrong = await Preview(owner, request with { ChatProposalId = "other-proposal" });
            using var unrelated = await Confirm(owner, item, wrong.Id);
            Assert.Equal(HttpStatusCode.Conflict, unrelated.StatusCode);
            var preview = await Preview(owner, request);
            Assert.False(preview.Blocked, string.Join(" ", preview.Violations.Select(limit => limit.Message)));

            if (item.Kind == ChatActionKinds.MemberModelSet)
            {
                using var stepUpRequired = await Confirm(owner, item, preview.Id);
                Assert.Equal(HttpStatusCode.Forbidden, stepUpRequired.StatusCode);
                Assert.Equal("step-up-required", (await Body(stepUpRequired)).GetProperty("code").GetString());
                await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            }
            var saved = await ReadOk(Confirm(owner, item, preview.Id));
            Assert.Equal("executed", saved.GetProperty("proposal").GetProperty("status").GetString());
            var record = Assert.Single(store.ChangeHistory(preview.Kind, preview.ObjectId)
                .Select(row => store.Read(row.DecisionId)!)
                .Where(record => record.Timeline[0].ConsequencesShown?.Id == preview.Id));
            Assert.Contains(turn.Id, record.Timeline[0].Reasons);
            Assert.Contains(member.Handle!, record.Timeline[0].Reasons);
            Assert.StartsWith("human:", Assert.Single(record.Timeline[0].Deciders).Identity);
        }

        static ParsedChatAction Action(string kind, object args) => new(kind, JsonSerializer.SerializeToElement(args, PreviewJson), "", null);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Chat_right_edits_require_owner_and_csrf_and_use_the_team_validator_and_published_rights()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var services = factory.Services;
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var join = $"/api/workspaces/{scope.WorkspaceId}/team-members/instances";
        var place = new TeamMemberPlace(TeamMemberPlaces.Project, project.Id);
        var top = await CreateNoteTeamMember(owner, join, new("quality-lead", place));
        var member = await CreateNoteTeamMember(owner, join, new("cost-controller", place));
        var team = new TeamDefinition(1, [top.InstanceId!, member.InstanceId!],
            [new(TeamRelation.ReportsTo, member.InstanceId!, top.InstanceId!)], []);
        var repository = services.GetRequiredService<StudioDataRepository>();
        repository.Read(scope.Path);
        WriteDataByHand(repository.Root, scope.Path, JsonSerializer.Serialize(team, TeamDefinition.Json));

        var coordinator = services.GetRequiredService<ITeamChatDecisionCoordinator>();
        var grant = $"/grant {member.Handle} dossier.set";
        var security = services.GetRequiredService<AccessSecurityStore>();
        var invitation = security.InviteUser(new InviteUserRequest("chat.operator", "Chat Operator", "", null,
            [new IamGrantRequest(IamRoles.Admin, IamScope.Workspace)]));
        var operatorSession = security.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, Password));
        using var nonOwner = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        nonOwner.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={operatorSession.SessionToken}");
        nonOwner.DefaultRequestHeaders.Add("X-CSRF-Token", operatorSession.CsrfToken);
        using var denied = await Propose(nonOwner, grant);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        Assert.False(Reachable());
        var proposal = await Proposal(grant);
        Assert.Contains($"{member.Handle} can then propose dossier.document", proposal.Effect);
        var approvedPreview = await Preview(owner, proposal.ImpactPreview!.Value.Deserialize<ChangePreviewRequest>(PreviewJson)!);
        using var deniedApproval = await Confirm(nonOwner, proposal, approvedPreview.Id);
        Assert.Equal(HttpStatusCode.Forbidden, deniedApproval.StatusCode);
        var xsrf = owner.DefaultRequestHeaders.GetValues("X-CSRF-Token").Single();
        owner.DefaultRequestHeaders.Remove("X-CSRF-Token");
        using var csrfDenied = await Confirm(owner, proposal, approvedPreview.Id);
        Assert.Equal(HttpStatusCode.Forbidden, csrfDenied.StatusCode);
        owner.DefaultRequestHeaders.Add("X-CSRF-Token", xsrf);
        await ReadOk(Confirm(owner, proposal, approvedPreview.Id));
        Assert.True(Reachable());

        var revoke = await Proposal($"/revoke {member.Handle} dossier.set");
        var revokePreview = await Preview(owner, revoke.ImpactPreview!.Value.Deserialize<ChangePreviewRequest>(PreviewJson)!);
        await ReadOk(Confirm(owner, revoke, revokePreview.Id));
        Assert.False(Reachable());

        var before = repository.ReadSnapshot(refreshRemote: false);
        var invalid = await Proposal($"/grant {member.Handle} team.edit");
        var blocked = await Preview(owner, invalid.ImpactPreview!.Value.Deserialize<ChangePreviewRequest>(PreviewJson)!);
        var violation = Assert.Single(blocked.Violations, limit => limit.Code == "team-top-required");
        using var refused = await Confirm(owner, invalid, blocked.Id);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Contains(violation.Message, (await Body(refused)).GetProperty("error").GetString());
        Assert.Equal(before.CommitSha, repository.ReadSnapshot(refreshRemote: false).CommitSha);

        bool Reachable() => coordinator.Reachable(scope, member, [OperatorOperationIds.DossierSet]).Contains(OperatorOperationIds.DossierSet);
        async Task<ChatActionProposal> Proposal(string command) =>
            (await ReadOk(Propose(owner, command))).GetProperty("proposal").Deserialize<ChatActionProposal>(PreviewJson)!;
        static Task<HttpResponseMessage> Propose(HttpClient client, string command) =>
            client.PostAsJsonAsync(ChangeChat + "/actions", new { kind = ChatActionKinds.TeamEdit, args = new { command } });
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected const string ChangeChatContext = "project:alpha";
    private protected const string ChangeChat = "/api/runner/" + ChangeChatContext + "/orchestrator-chat";

    private protected static async Task<HttpResponseMessage> Confirm(HttpClient client, ChatActionProposal proposal, string previewId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ChangeChat}/proposals/{proposal.Id}/approve");
        request.Headers.Add(StudioChangePreviewScope.Header, previewId);
        return await client.SendAsync(request);
    }
}
