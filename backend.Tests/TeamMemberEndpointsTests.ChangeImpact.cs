using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using AgentStudio.Tokens;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-4977 (owner decision E55): the consequences of a watched change before it is saved.</summary>
public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Retiring_a_dispute_decider_reports_the_unheld_relation_and_only_a_fixed_limit_blocks()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var workspace = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock);
        var project = RegisterAlpha(factory);
        var data = factory.Services.GetRequiredService<StudioDataRepository>();
        var join = $"/api/workspaces/{workspace.Id}/team-members/instances";
        var projectScope = new TeamScope(workspace.Id, project.Id);
        var projectPlace = new TeamMemberPlace(TeamMemberPlaces.Project, project.Id);
        var workspacePlace = new TeamMemberPlace(TeamMemberPlaces.Workspace, workspace.Id);
        var cost = (await CreateNoteTeamMember(owner, join, new("cost-controller", projectPlace))).InstanceId!;
        var peer = (await CreateNoteTeamMember(owner, join, new("quality-lead", projectPlace))).InstanceId!;
        var lead = (await CreateNoteTeamMember(owner, join, new("chief-of-staff", workspacePlace))).InstanceId!;
        var steward = (await CreateNoteTeamMember(owner, join, new("budget-steward", workspacePlace))).InstanceId!;
        data.Read(projectScope.Path);
        WriteDataByHand(data.Root, projectScope.Workspace.Path,
            JsonSerializer.Serialize(new TeamDefinition(1, [lead, steward], [], []), TeamDefinition.Json));
        WriteDataByHand(data.Root, projectScope.Path, JsonSerializer.Serialize(new TeamDefinition(1, [cost, peer, lead],
            [
                new(TeamRelation.ReportsTo, cost, lead),
                new(TeamRelation.DecidesDisputesOf, peer, cost),
                new(TeamRelation.EscalatesTo, lead, steward, "workspace"),
            ], []), TeamDefinition.Json));

        // The dispute decider leaves: the relation is shown, and no fixed limit needs its holder.
        var dispute = await Preview(owner, new(StudioVersionKinds.TeamMember, peer, workspace.Id, new("retire")));
        var unheld = Assert.Single(dispute.UnheldRelations);
        Assert.Equal((TeamRelation.DecidesDisputesOf, peer, cost), (unheld.Kind, unheld.Holder, unheld.Subject));
        Assert.Equal(StudioVersionIdentity.TeamId(projectScope), unheld.Team);
        Assert.Contains("would have no dispute decider", unheld.Text);
        Assert.Contains(dispute.UsedBy, user => user.Kind == "relation" && user.Id == $"{TeamRelation.DecidesDisputesOf}:{peer}:{cost}");
        Assert.False(dispute.Blocked);
        Assert.Empty(dispute.Violations);

        // The workspace escalation destination leaves: the project team check requires a holder.
        var escalation = await Preview(owner, new(StudioVersionKinds.TeamMember, steward, workspace.Id, new("retire")));
        Assert.Contains(escalation.UnheldRelations, relation => relation.Kind == TeamRelation.EscalatesTo && relation.Subject == lead);
        Assert.True(escalation.Blocked);
        Assert.Equal("workspace-escalation-member", Assert.Single(escalation.Violations).Code);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        using (var refused = await owner.PostAsJsonAsync($"/api/workspaces/{workspace.Id}/team/members/{steward}/retire",
            new TeamMemberChangeRequest("Coverage moved.")))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            Assert.Equal("change-fixed-limit", (await Body(refused)).GetProperty("error").GetString());
        }
        var activations = factory.Services.GetRequiredService<TeamMemberActivationStore>();
        Assert.NotEqual(TeamMemberStates.Retired, activations.FindInstance(workspace.Id, steward)!.State);

        // The retirement saved after its preview stores the consequences shown on its change record.
        using var retire = new HttpRequestMessage(HttpMethod.Post, $"/api/projects/{project.Id}/team/members/{peer}/retire")
        { Content = JsonContent.Create(new TeamMemberChangeRequest("Disputes move to the Owner.")) };
        retire.Headers.Add(StudioChangePreviewScope.Header, dispute.Id);
        await ReadOk(owner.SendAsync(retire));
        var record = Assert.Single(factory.Services.GetRequiredService<StudioDecisionStore>().TeamDecisions(),
            row => row.Timeline[0].TeamChange?.Action == "retire");
        var shown = record.Timeline[0].ConsequencesShown;
        Assert.NotNull(shown);
        Assert.Equal(dispute.Id, shown.Id);
        Assert.Equal(TeamRelation.DecidesDisputesOf, Assert.Single(shown.UnheldRelations).Kind);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_model_change_reports_the_weekly_cost_before_and_after_and_its_change_record_keeps_the_preview()
    {
        _clock.Advance(TimeSpan.FromDays(14));
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        var join = $"/api/workspaces/{workspace}/team-members/instances";
        var member = await CreateNoteTeamMember(owner, join, new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var instance = member.InstanceId!;
        Assert.NotEqual("Frontier", member.Descriptor.Model.CapabilityClass);

        var preview = await Preview(owner, new(StudioVersionKinds.TeamMember, instance, workspace,
            new("settings", ModelCategory: "Frontier")));
        var cost = Assert.IsType<StudioChangeCost>(preview.WeeklyCost);
        Assert.Equal(ChangeImpactService.Allowance, cost.Basis);
        Assert.True(cost.BeforeUsd > 0, "The allowance at the current model's list price has a cost.");
        // The weekly allowance at the list price of the model each category routes to, input and output averaged.
        var pricing = factory.Services.GetRequiredService<ITokenPricing>();
        decimal Weekly(string category) => decimal.Round(member.Allowance.TokensPerWeek / 1_000_000m
            * TeamMemberModelCategory.Rank(category, member.Descriptor.Model.Thinking,
                _clock.GetUtcNow().UtcDateTime, pricing, null).First().PricePerMillion!.Value / 2, 4);
        Assert.Equal((Weekly(member.Descriptor.Model.CapabilityClass ?? "Balanced"), Weekly("Frontier")),
            (cost.BeforeUsd, cost.AfterUsd));
        Assert.NotEqual(cost.BeforeUsd, cost.AfterUsd);
        Assert.False(preview.Blocked);
        using (var invalid = await owner.PostAsJsonAsync(ChangeImpactEndpoints.Path, new ChangePreviewRequest(
            StudioVersionKinds.TeamMember, instance, workspace, new("settings", ModelCategory: "Giant"))))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        using var save = new HttpRequestMessage(HttpMethod.Put, $"/api/workspaces/{workspace}/team-members/{instance}/attributes")
        {
            Content = JsonContent.Create(new TeamMemberAttributeChangeRequest(new(ModelCategory: "Frontier"), "Deeper reviews.")),
        };
        save.Headers.Add(StudioChangePreviewScope.Header, preview.Id);
        await ReadOk(owner.SendAsync(save));
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var entry = Assert.Single(store.ChangeHistory(StudioVersionKinds.TeamMember, instance),
            row => row.Kind == StudioChanges.Kind);
        var shown = store.Read(entry.DecisionId)!.Timeline[0].ConsequencesShown;
        Assert.NotNull(shown);
        Assert.Equal((preview.Id, cost.AfterUsd), (shown.Id, shown.WeeklyCost!.AfterUsd));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_prompt_edit_lists_the_team_members_and_pipeline_steps_that_read_it_in_the_last_30_days()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        var join = $"/api/workspaces/{workspace}/team-members/instances";
        var place = new TeamMemberPlace(TeamMemberPlaces.Project, project.Id);
        var reader = await CreateNoteTeamMember(owner, join, new("quality-lead", place));
        var former = await CreateNoteTeamMember(owner, join, new("cost-controller", place));
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var now = _clock.GetUtcNow().UtcDateTime;
        const string prompt = "card-steward.md";
        StudioDecisionVersion Read(string version = "v1") => new(StudioVersionKinds.Prompt, prompt, version);
        store.StartRun(StudioRunIds.TeamMember(workspace, "recent"),
            [new(StudioVersionKinds.TeamMember, reader.InstanceId!, "1"), Read()], now.AddDays(-2));
        store.StartRun(StudioRunIds.TeamMember(workspace, "again"),
            [new(StudioVersionKinds.TeamMember, reader.InstanceId!, "1"), Read("v2")], now.AddDays(-1));
        store.StartRun(StudioRunIds.TeamMember(workspace, "old"),
            [new(StudioVersionKinds.TeamMember, former.InstanceId!, "1"), Read()], now.AddDays(-31));
        store.StartRun(StudioRunIds.Coding(project.Id, "card-1", "run-1"), [Read()], now.AddDays(-3));
        store.StartRun(StudioRunIds.TeamMember(workspace, "other"),
            [new(StudioVersionKinds.TeamMember, former.InstanceId!, "1"), new(StudioVersionKinds.Prompt, "brief-check.md", "v1")],
            now.AddDays(-1));

        var preview = await Preview(owner, new(StudioVersionKinds.Prompt, prompt));
        var member = Assert.Single(preview.UsedBy, user => user.Kind == StudioVersionKinds.TeamMember);
        Assert.Equal(reader.InstanceId, member.Id);
        Assert.Equal(reader.DisplayName, member.Label);
        Assert.StartsWith("2 runs", member.Detail);
        Assert.Equal(now.AddDays(-1), member.LastReadUtc);
        var step = Assert.Single(preview.UsedBy, user => user.Kind == "pipeline-step");
        Assert.Equal(("coding:" + project.Id, "Coding run"), (step.Id, step.Label));
        Assert.Empty(preview.Violations);
        Assert.Null(preview.WeeklyCost);
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected static readonly JsonSerializerOptions PreviewJson = new(JsonSerializerDefaults.Web);

    private protected static async Task<StudioChangePreview> Preview(HttpClient client, ChangePreviewRequest request)
    {
        using var response = await client.PostAsJsonAsync(ChangeImpactEndpoints.Path, request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {body}");
        return JsonSerializer.Deserialize<StudioChangePreview>(body, PreviewJson)!;
    }
}
