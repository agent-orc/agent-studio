using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.TeamMembers;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsSteeringTests : TeamMemberEndpointsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Workspace_operator_lists_roles_and_redeems_only_the_exact_owner_approval(bool apiToken)
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var security = services.GetRequiredService<AccessSecurityStore>();
        var ownerId = security.ListUsers().Single(user => user.Username == "first.owner").Id;
        var workspaces = services.GetRequiredService<WorkspaceRegistry>();
        var workspace = workspaces.EnsureDefaultWorkspace(_clock);
        var otherWorkspace = workspaces.Create("Other workspace", clock: _clock);
        var path = $"/api/workspaces/{workspace.Id}/team-members";
        const string role = "cost-controller";
        var changes = $"{path}/{role}/change-requests";
        using var client = RoleOperatorClient(factory, apiToken, ownerId);

        var choices = await client.GetFromJsonAsync<WorkspaceListItem[]>("/api/workspaces");
        Assert.Equal(workspace.Id, Assert.Single(choices!, row => row.IsDefault).Id);
        var list = await client.GetFromJsonAsync<TeamMemberListResponse>(path);
        Assert.Equal(services.GetRequiredService<TeamMemberCatalogue>().Entries.Count, list!.TeamMembers.Count);
        Assert.Null(Assert.Single(list.TeamMembers, row => row.Id == role).Activation);
        Assert.Empty((await client.GetFromJsonAsync<TeamMemberReportRecordV1[]>($"{path}/reports"))!);
        using (var original = await client.PostAsJsonAsync($"{path}/{role}/activate", new { }))
            Assert.Equal(HttpStatusCode.Forbidden, original.StatusCode);
        var scopedToken = security.CreateApiToken(new("project role operator", StudioRoles.Operator, ["alpha"]), ownerId);
        using (var scopedClient = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false }))
        {
            scopedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scopedToken.Secret);
            using var refused = await SendRoleChange(scopedClient, changes, new { action = "activate" });
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Empty(security.ListOperatorApprovals());
        }

        var activate = new { action = "activate", reason = "Monitor cost changes" };
        var approvalId = await RequestApproval(client, changes, activate);
        Assert.Equal(approvalId, await RequestApproval(client, changes, activate));
        Assert.Null(services.GetRequiredService<TeamMemberActivationStore>().List(workspace.Id).TeamMembers
            .Single(row => row.Id == role).Activation);
        var attention = await owner.GetFromJsonAsync<JsonElement>("/api/operator/attention");
        var item = Assert.Single(attention.GetProperty("items").EnumerateArray(),
            row => row.GetProperty("id").GetString() == $"{OperatorDecisionTypes.OperatorApprovalPending}|{approvalId}");
        Assert.True(item.GetProperty("isDecision").GetBoolean());
        Assert.False(item.GetProperty("canDismiss").GetBoolean());
        var pending = Assert.Single(security.ListOperatorApprovals(), approval => approval.Id == approvalId);
        Assert.Equal(changes, pending.Path);
        Assert.Contains(activate.reason, pending.Parameters!);
        await AssertApprovalRefusal(client, changes, activate, approvalId, OperatorApprovalReasons.Pending);
        using (var selfApproval = await client.PostAsJsonAsync(ApprovalPath(approvalId), new { }))
            Assert.Equal(HttpStatusCode.Forbidden, selfApproval.StatusCode);
        await Approve(owner, approvalId);
        await AssertApprovalRefusal(client, changes, activate with { reason = "Different reason" },
            approvalId, OperatorApprovalReasons.DigestMismatch);
        await AssertApprovalRefusal(client, changes.Replace(workspace.Id, otherWorkspace.Id, StringComparison.Ordinal),
            activate, approvalId, OperatorApprovalReasons.DigestMismatch);
        using (var differentPrincipal = RoleOperatorClient(factory, !apiToken, ownerId))
            await AssertApprovalRefusal(differentPrincipal, changes, activate, approvalId, OperatorApprovalReasons.NotFound);

        var activated = await ReadOk(SendRoleChange(client, changes, activate, approvalId));
        Assert.Equal(("shadow", ownerId),
            (activated.GetProperty("state").GetString(), activated.GetProperty("activatedBy").GetString()));
        Assert.True(security.HasLiveTeamMemberGrant(workspace.Id, role));
        await AssertApprovalRefusal(client, changes, activate, approvalId, OperatorApprovalReasons.Used);
        Assert.Equal(200, security.ListOperatorApprovals().Single(approval => approval.Id == approvalId).ResultStatus);

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PutAsJsonAsync($"{path}/{role}/attributes", new { attributes = new { modelCategory = "Frontier" } }));

        async Task<JsonElement> Change(object body)
        {
            var id = await RequestApproval(client, changes, body);
            await Approve(owner, id);
            return await ReadOk(SendRoleChange(client, changes, body, id));
        }

        var risk = await Change(new { action = "attributes", attributes = new { riskAppetite = "high" } });
        Assert.Equal("high", risk.GetProperty("attributes").GetProperty("riskAppetite").GetString());
        var threshold = await Change(new { action = "attributes", attributes = new { signalThreshold = 0 } });
        var attributes = threshold.GetProperty("attributes");
        Assert.Equal(("high", 0), (attributes.GetProperty("riskAppetite").GetString(), attributes.GetProperty("signalThreshold").GetInt32()));
        Assert.Equal("Frontier", threshold.GetProperty("settings").GetProperty("attributes").GetProperty("modelCategory").GetString());
        foreach (var (action, state) in new[] { ("pause", "paused"), ("resume", "shadow"), ("deactivate", "inactive") })
            Assert.Equal(state, (await Change(new { action })).GetProperty("state").GetString());
        Assert.False(security.HasLiveTeamMemberGrant(workspace.Id, role));
    }

    [Fact]
    public async Task Operator_steering_activation_requires_the_scope_shown_in_the_approval()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var security = services.GetRequiredService<AccessSecurityStore>();
        var ownerId = security.ListUsers().Single(user => user.Username == "first.owner").Id;
        using var client = RoleOperatorClient(factory, apiToken: true, ownerId);
        var project = RegisterAlpha(factory);
        var path = $"/api/workspaces/{project.WorkspaceId}/team-members/steering";
        const string repository = "git.example.test/team/builds";
        var config = services.GetRequiredService<IConfiguration>();
        var key = $"Steering:Workspaces:{project.WorkspaceId}";
        await ReadOk(owner.PutAsJsonAsync($"/api/projects/{project.Id}", new { repositoryUrl = $"https://{repository}.git" }));
        config[$"{key}:ProjectId"] = project.Id;
        config[$"{key}:Repository"] = repository;
        config[$"{key}:AllowedPaths:0"] = ".agent-studio/project.yml";
        services.GetRequiredService<ProjectSettingsService>().SetRepositoryVisibility(project.DisplayName, "private");

        async Task<TeamMemberSteeringChangePreview> Preview() =>
            (await client.GetFromJsonAsync<JsonElement>($"{path}/operator-activation-preview"))
            .GetProperty("steering").Deserialize<TeamMemberSteeringChangePreview>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        var preview = await Preview();
        Assert.Equal((project.Id, "build.gates"), (preview.ProjectId, preview.Area));
        var change = new { action = "activate", steering = preview };
        var changes = $"{path}/change-requests";
        var id = await RequestApproval(client, changes, change);
        await Approve(owner, id);
        config[$"{key}:AllowedPaths:1"] = ".agent-studio/build/canary.sh";
        using var stale = await SendRoleChange(client, changes, change, id);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("steering-preview-required", (await Body(stale)).GetProperty("error").GetString());
        Assert.Null(security.FindTeamMemberPrincipal(project.WorkspaceId, SteeringPolicy.Id));

        change = change with { steering = await Preview() };
        id = await RequestApproval(client, changes, change);
        await Approve(owner, id);
        var active = await ReadOk(SendRoleChange(client, changes, change, id));
        Assert.Equal(project.Id, active.GetProperty("steering").GetProperty("projectId").GetString());
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected static HttpClient RoleOperatorClient(WebApplicationFactory<Program> factory, bool apiToken, string ownerId)
    {
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var token = apiToken
            ? security.CreateApiToken(new("role operator", StudioRoles.Operator, ["*"], null), ownerId).Secret
            : security.StartOperatorSession(security.CreateOperatorAgent(new("role operator", null,
                [new(IamRoles.OperatorAgent, IamScope.Workspace)]), ownerId).Id, new(null, null), ownerId).Secret;
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private protected static async Task<string> RequestApproval(HttpClient client, string path, object change)
    {
        using var response = await SendRoleChange(client, path, change);
        var body = await Body(response);
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{(int)response.StatusCode} {body}");
        Assert.Equal(("approval-required", OperatorOperationIds.TeamMemberChangeRequest, "second-factor"),
            (body.GetProperty("error").GetString(), body.GetProperty("operation").GetString(), body.GetProperty("level").GetString()));
        return body.GetProperty("approvalId").GetString()!;
    }

    private protected static async Task AssertApprovalRefusal(HttpClient client, string path, object change, string approval, string code)
    {
        using var response = await SendRoleChange(client, path, change, approval);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(code, (await Body(response)).GetProperty("error").GetString());
    }

    private protected static async Task<HttpResponseMessage> SendRoleChange(HttpClient client, string path, object change, string? approval = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(change) };
        if (approval is not null) request.Headers.Add(OperatorApprovalHeaders.Approval, approval);
        return await client.SendAsync(request);
    }

    private protected static string ApprovalPath(string id) => $"/api/auth/iam/operator-approvals/{id}/approve";

    private protected async Task Approve(HttpClient owner, string id)
    {
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync(ApprovalPath(id), new { }));
    }
}
