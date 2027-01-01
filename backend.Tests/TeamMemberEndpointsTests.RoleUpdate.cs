using System.Net.Http.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the dates meet only the FakeTimeProvider _clock of TeamMemberEndpointsTests.
/// <summary>AGT-5654: the start of Studio with a newer role catalogue, seen through the API.</summary>
public sealed class TeamMemberEndpointsRoleUpdateTests : TeamMemberEndpointsTests
{
    private const string Role = "quality-lead";

    [Fact]
    public async Task A_start_with_new_text_moves_the_live_member_and_a_start_with_more_rights_waits_for_the_owner()
    {
        string workspace, team, instance;
        TeamMemberActivationV1 before;
        using (var factory = BuildFactory())
        {
            var project = RegisterAlpha(factory);
            workspace = project.WorkspaceId;
            team = $"/api/workspaces/{workspace}/team-members";
            using var owner = await OwnerClientAsync(factory);
            before = await CreateNoteTeamMember(owner, team + "/instances", new(Role, new(TeamMemberPlaces.Project, project.Id),
                Attributes: new(Thoroughness: 2), Allowance: new(TokensPerWeek: 50_000)));
            instance = before.InstanceId!;
        }
        _clock.Advance(TimeSpan.FromHours(1));
        TeamMemberDescriptorV1 NewText(TeamMemberDescriptorV1 role) => role with { Revision = "2099.1.1", Charter = "Read the bug counts first." };

        for (var start = 0; start < 2; start++)
        {
            using var factory = await StartWith(NewText);
            var after = factory.Services.GetRequiredService<TeamMemberActivationStore>().FindInstance(workspace, instance)!;
            Assert.Equal(("Read the bug counts first.", "2099.1.1"), (after.Descriptor.Charter, after.DescriptorRevision));
            Assert.Equal((before.State, before.ShadowUntil, 2, 50_000),
                (after.State, after.ShadowUntil, after.Attributes.Thoroughness, after.Allowance.TokensPerWeek));
            Assert.Equal(before.Scope.Projects, after.Scope.Projects);
            Assert.Equal(before.Operations, after.Operations);
            Assert.Equal(before.History.Count + 1, after.History.Count);

            // The same change record as after an adoption by the Owner, with Studio as the actor.
            var record = Assert.Single(factory.Services.GetRequiredService<StudioDecisionStore>()
                .ChangeHistory(StudioVersionKinds.TeamMember, instance));
            Assert.Equal((StudioChangeActorKinds.Engine, "studio"), (record.ActorKind, record.Actor));

            using var owner = await OwnerClientAsync(factory);
            var row = (await ReadOk(owner.GetAsync(team))).GetProperty("instances").EnumerateArray()
                .Single(item => item.GetProperty("instanceId").GetString() == instance);
            Assert.False(row.TryGetProperty("needsOwner", out _));
            var change = row.GetProperty("history").EnumerateArray().Last();
            Assert.Equal(("studio", "adopted", before.DescriptorRevision, "2099.1.1"), (change.GetProperty("actor").GetString(),
                change.GetProperty("action").GetString(), change.GetProperty("previousRevision").GetString(),
                change.GetProperty("descriptorRevision").GetString()));
            Assert.Equal(["charter"], change.GetProperty("changedFields").EnumerateArray().Select(field => field.GetString()));
            _clock.Advance(TimeSpan.FromHours(1));
        }

        using var wider = await StartWith(role => NewText(role) with
        {
            Revision = "2099.1.2", Charter = "Also draft cards.", Operations = [.. role.Operations, "card.plan"],
        });
        using var reader = await OwnerClientAsync(wider);
        var waiting = (await ReadOk(reader.GetAsync(team))).GetProperty("instances").EnumerateArray()
            .Single(item => item.GetProperty("instanceId").GetString() == instance);
        Assert.Equal("2099.1.1", waiting.GetProperty("descriptorRevision").GetString());
        Assert.Equal(before.Operations, waiting.GetProperty("operations").EnumerateArray().Select(value => value.GetString()));
        var field = Assert.Single(waiting.GetProperty("needsOwner").EnumerateArray());
        Assert.Equal("operations", field.GetProperty("field").GetString());
        Assert.Contains("card.plan", field.GetProperty("to").EnumerateArray().Select(value => value.GetString()));
    }

    /// <summary>A restart of Studio whose assembly ships a changed role; returns once the start work ended.</summary>
    private async Task<WebApplicationFactory<Program>> StartWith(Func<TeamMemberDescriptorV1, TeamMemberDescriptorV1> change)
    {
        var factory = BuildFactory(bootstrapOwner: false, configureServices: services =>
        {
            services.RemoveAll<TeamMemberCatalogue>();
            services.AddSingleton(new TeamMemberCatalogue(new TeamMemberCatalogue().Entries.Select(entry =>
                entry.Descriptor.Id == Role ? change(entry.Descriptor) : entry.Descriptor), fromPolicy: true));
            services.AddHostedService<TeamMemberRoleUpdateWorker>();
        });
        var worker = Assert.Single(factory.Services.GetServices<IHostedService>().OfType<TeamMemberRoleUpdateWorker>());
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(60));
        return factory;
    }
}
