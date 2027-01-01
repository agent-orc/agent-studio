using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5457: one member without an access identity does not stop the renewal of the team.</summary>
public sealed partial class TeamMemberEndpointsInstallationTests : TeamMemberEndpointsTests
{
    private const string RenewalRole = "cost-controller";

    [Fact]
    public async Task Renewal_finds_an_identity_from_before_the_member_ids_after_a_restart()
    {
        var (workspace, members) = await ActivateForRenewalAsync(RenewalRole);
        var member = members[0];
        Assert.Equal(RenewalRole, member.TeamMemberId);
        Assert.NotEqual(member.TeamMemberId, member.InstanceId);
        EditAccounts(accounts => Account(accounts, RenewalRole).Remove("TeamMemberInstanceId"));

        using var restarted = BuildFactory(bootstrapOwner: false);
        using var owner = await OwnerClientAsync(restarted);
        var body = await RenewAsync(owner, workspace);

        Assert.Empty(body.GetProperty("skipped").EnumerateArray());
        var account = restarted.Services.GetRequiredService<AccessSecurityStore>()
            .FindTeamMemberPrincipal(workspace, member.InstanceId!)!;
        Assert.Equal(member.InstanceId, account.TeamMemberInstanceId);
        Assert.Equal(account.Id, Assert.Single(body.GetProperty("grants").EnumerateArray())
            .GetProperty("principalId").GetString());
    }

    [Fact]
    public async Task Loading_never_rebinds_an_account_or_binds_a_second_one_to_the_same_member()
    {
        var (workspace, members) = await ActivateForRenewalAsync(RenewalRole, "quality-lead");
        var instanceId = members[0].InstanceId!;
        EditAccounts(accounts =>
        {
            // An account from before the ids next to the one a later activation created.
            var older = Account(accounts, RenewalRole).DeepClone().AsObject();
            older["Id"] = "opa_older";
            older.Remove("TeamMemberInstanceId");
            accounts.Insert(0, older);
            Account(accounts, "quality-lead")["TeamMemberInstanceId"] = "prs_other";
        });

        using var restarted = BuildFactory(bootstrapOwner: false);
        using var owner = await OwnerClientAsync(restarted);
        await ReadOk(owner.GetAsync($"/api/workspaces/{workspace}/team-members"));

        var security = restarted.Services.GetRequiredService<AccessSecurityStore>();
        Assert.NotEqual("opa_older", security.FindTeamMemberPrincipal(workspace, instanceId)!.Id);
        Assert.Equal("prs_other", security.FindTeamMemberPrincipal(workspace, "quality-lead")!.TeamMemberInstanceId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Renewal_names_the_member_without_an_active_identity_and_renews_the_others(bool disabled)
    {
        var (workspace, members) = await ActivateForRenewalAsync("quality-lead", "documentation-editor", RenewalRole);
        var third = members[2];
        EditAccounts(accounts =>
        {
            var account = Account(accounts, RenewalRole);
            if (disabled) account["DisabledAt"] = _clock.GetUtcNow().UtcDateTime;
            else accounts.Remove(account);
        });

        using var restarted = BuildFactory(bootstrapOwner: false);
        using var owner = await OwnerClientAsync(restarted);
        var body = await RenewAsync(owner, workspace);

        var security = restarted.Services.GetRequiredService<AccessSecurityStore>();
        Assert.Equal(members.Take(2).Select(member => security.FindTeamMemberPrincipal(workspace, member.InstanceId!)!.Id).Order(),
            body.GetProperty("grants").EnumerateArray().Select(grant => grant.GetProperty("principalId").GetString()!).Order());
        var skipped = Assert.Single(body.GetProperty("skipped").EnumerateArray());
        Assert.Equal(third.InstanceId, skipped.GetProperty("instanceId").GetString());
        Assert.Equal(third.DisplayName, skipped.GetProperty("displayName").GetString());
        Assert.Equal(third.Descriptor.Title, skipped.GetProperty("roleTitle").GetString());
        Assert.Equal("team-member-principal-not-found", skipped.GetProperty("reason").GetString());

        var account = security.FindTeamMemberPrincipal(workspace, third.InstanceId!);
        if (disabled) Assert.NotNull(account!.DisabledAt);
        else Assert.Null(account);
        using var again = await owner.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/renew-grants", new { });
        Assert.Equal("step-up-required", (await Body(again)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Renewal_without_any_identity_answers_404_and_keeps_the_step_up()
    {
        var (workspace, _) = await ActivateForRenewalAsync("quality-lead", RenewalRole);
        EditAccounts(accounts => accounts.Clear());

        using var restarted = BuildFactory(bootstrapOwner: false);
        using var owner = await OwnerClientAsync(restarted);
        var path = $"/api/workspaces/{workspace}/team-members";
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        using var refused = await owner.PostAsJsonAsync($"{path}/renew-grants", new { });
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Equal("team-member-principal-not-found", (await Body(refused)).GetProperty("error").GetString());

        await ReadOk(owner.PostAsJsonAsync($"{path}/documentation-editor/activate", new { }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_duration_is_saved_and_names_the_members_without_an_identity(bool all)
    {
        var (workspace, members) = await ActivateForRenewalAsync("quality-lead", RenewalRole);
        EditAccounts(accounts =>
        {
            if (all) accounts.Clear();
            else accounts.Remove(Account(accounts, RenewalRole));
        });

        using var restarted = BuildFactory(bootstrapOwner: false);
        using var owner = await OwnerClientAsync(restarted);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var path = $"/api/workspaces/{workspace}/team-members";
        var body = await ReadOk(owner.PutAsJsonAsync($"{path}/grant-duration", new { duration = TeamGrantDurations.NinetyDays }));

        Assert.Equal(all ? 0 : 1, body.GetProperty("grants").GetArrayLength());
        Assert.Equal(members.Skip(all ? 0 : 1).Select(member => member.InstanceId).Order(),
            body.GetProperty("skipped").EnumerateArray().Select(member => member.GetProperty("instanceId").GetString()).Order());
        Assert.Equal(TeamGrantDurations.NinetyDays,
            (await ReadOk(owner.GetAsync(path))).GetProperty("permissionDuration").GetString());
    }

    private async Task<(string Workspace, TeamMemberActivationV1[] Members)> ActivateForRenewalAsync(params string[] roles)
    {
        using var factory = BuildFactory();
        var workspace = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        using var owner = await OwnerClientAsync(factory);
        foreach (var role in roles)
        {
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(owner.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/{role}/activate", new { }));
        }
        var instances = factory.Services.GetRequiredService<TeamMemberActivationStore>().Instances(workspace);
        return (workspace, roles.Select(role => instances.Single(instance => instance.RoleId == role)).ToArray());
    }

    private async Task<JsonElement> RenewAsync(HttpClient owner, string workspace)
    {
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        return await ReadOk(owner.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/renew-grants", new { }));
    }

    /// <summary>Edits the stored access state while no host runs, as a restored backup would.</summary>
    private void EditAccounts(Action<JsonArray> edit)
    {
        var path = Assert.Single(Directory.GetFiles(_workspace, "access-state.json", SearchOption.AllDirectories));
        var state = JsonNode.Parse(File.ReadAllText(path))!;
        edit(state["ServiceAccounts"]!.AsArray());
        File.WriteAllText(path, state.ToJsonString());
    }

    private static JsonObject Account(JsonArray accounts, string role)
        => accounts.Select(account => account!.AsObject()).Single(account => (string?)account["TeamMemberRoleId"] == role);
}
