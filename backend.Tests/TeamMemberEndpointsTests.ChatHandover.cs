using System.Text.Json;
using AgentStudio.Host;
using AgentStudio.Orchestrator;
using AgentStudio.Runner;
using AgentStudio.Runtime;
using AgentStudio.StudioData;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;
using AgentStudio.Tokens;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsOccurrenceTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Confirmed_handover_is_recorded_and_the_receiving_member_reads_the_summary_and_stays()
    {
        using var factory = BuildFactory(configureServices: services =>
        {
            var artifact = new ReleaseArtifactIdentity("fixture", "1", "fixture", "fixture-commit", "fixture");
            services.AddSingleton(new BuildIdentity(1, "Studio", "fixture", "1", "fixture-commit", false,
                null, "fixture", artifact, artifact));
        });
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        using var owner = await OwnerClientAsync(factory);
        var collection = $"/api/workspaces/{project.WorkspaceId}/team-members/instances";
        var quality = await CreateNoteTeamMember(owner, collection, new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var reliability = await CreateNoteTeamMember(owner, collection,
            new("reliability-engineer", new(TeamMemberPlaces.Project, project.Id)));
        _clock.SetUtcNow(new[] { quality.ShadowUntil, reliability.ShadowUntil }.Max().AddDays(1));

        var data = services.GetRequiredService<StudioDataRepository>();
        var team = new TeamScope(project.WorkspaceId, project.Id);
        data.Read(team.Path);
        WriteDataByHand(data.Root, team.Path, JsonSerializer.Serialize(new TeamDefinition(1,
            [quality.InstanceId!, reliability.InstanceId!],
            [new(TeamRelation.HandsOffTo, quality.InstanceId!, reliability.InstanceId!)], []), TeamDefinition.Json));

        var runner = new MemberChatRunner
        {
            Reply = $$"""
                The deploy check belongs to reliability.

                ```studio-handover
                {"to": "{{reliability.Handle}}", "reason": "The failing check is a deploy probe.", "summary": "SUMMARY-7: the probe times out after 30 s on staging."}
                ```
                """,
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _workspace }).Build();
        var chat = new OrchestratorChatService(TokenTestServices.Pricing(), services.GetRequiredService<OrchestratorChat>(), runner,
            services.GetRequiredService<GlobalOrchestratorSessionStore>(),
            services.GetRequiredService<GlobalOrchestratorBootstrap>(), services.GetRequiredService<TaskScannerService>(),
            config, NullLogger<OrchestratorChatService>.Instance,
            recipients: services.GetRequiredService<ChatRecipientResolver>(),
            memberGrounds: services.GetRequiredService<ChatMemberGrounds>(),
            handovers: services.GetRequiredService<ChatHandovers>());
        Assert.True(OrchestratorContextKey.TryParse("project:alpha", out var context));

        var offered = await chat.SendAsync("alpha", project.StorageLocation,
            new($"Why does the check fail, {quality.Handle}?", Attachments: null), "sender", context, default);
        Assert.Equal(quality.InstanceId, offered.MemberInstanceId);
        Assert.Equal("The deploy check belongs to reliability.", offered.Text);
        Assert.Contains($"{reliability.Handle} ({reliability.Descriptor.Title}, you hand off to this member)", runner.Prompt);
        var offer = offered.Handover!;
        Assert.Equal((quality.InstanceId, reliability.InstanceId, reliability.Handle, quality.Handle),
            (offer.FromInstanceId, offer.ToInstanceId, offer.ToHandle, offer.FromHandle));
        Assert.Equal("The failing check is a deploy probe.", offer.Reason);
        Assert.Equal(offer, chat.Read(project.StorageLocation, context).Single(turn => turn.Id == offered.Id).Handover);

        runner.Reply = "I take over the deploy probe.";
        var taken = await chat.SendAsync("alpha", project.StorageLocation,
            new($"Continue with {reliability.Handle}.", Attachments: null, Handover: new(offered.Id)), "sender", context, default);
        Assert.Equal(reliability.InstanceId, taken.MemberInstanceId);
        Assert.Equal("handover", taken.RecipientReason);
        Assert.Contains("=== HANDOVER ===", runner.Prompt);
        Assert.Contains("SUMMARY-7: the probe times out after 30 s on staging.", runner.Prompt);
        Assert.Contains($"{quality.Handle} [{offered.Id}]: The deploy check belongs to reliability.", runner.Prompt);
        var confirmed = chat.Read(project.StorageLocation, context).Last(turn => turn.Role == OrchestratorChatRoles.User);
        Assert.Equal(offer, confirmed.Handover);

        // The offer is spent once a later answer exists; the receiving member continues the conversation.
        await Assert.ThrowsAsync<OrchestratorContextEnvelopeException>(() => chat.SendAsync("alpha", project.StorageLocation,
            new("Again", Attachments: null, Handover: new(offered.Id)), "sender", context, default));
        runner.Reply = "Still on it.";
        var sticky = await chat.SendAsync("alpha", project.StorageLocation,
            new("What next?", Attachments: null), "sender", context, default);
        Assert.Equal(reliability.InstanceId, sticky.MemberInstanceId);
        Assert.Equal("conversation", sticky.RecipientReason);
        Assert.DoesNotContain("=== HANDOVER ===", runner.Prompt);
    }
}
