using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Orchestrator;
using AgentStudio.Runner;
using AgentStudio.Runtime;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Member_chat_previews_and_persists_identity_and_versions_without_a_mention_occurrence_or_grant()
    {
        using var factory = BuildFactory(configureServices: services =>
        {
            var artifact = new ReleaseArtifactIdentity("fixture", "1", "fixture", "fixture-commit", "fixture");
            services.AddSingleton(new BuildIdentity(1, "Studio", "fixture", "1", "fixture-commit", false,
                null, "fixture", artifact, artifact));
        });
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        using var owner = await OwnerClientAsync(factory);
        var activation = await CreateNoteTeamMember(owner, $"/api/workspaces/{workspace}/team-members/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        _clock.SetUtcNow(activation.ShadowUntil.AddDays(1));
        using var current = await OwnerClientAsync(factory);

        var data = services.GetRequiredService<StudioDataRepository>();
        var team = new TeamScope(workspace, project.Id);
        data.Read(team.Path);
        WriteDataByHand(data.Root, team.Path,
            JsonSerializer.Serialize(new TeamDefinition(1, [activation.InstanceId!], [], []), TeamDefinition.Json));

        const string contextKey = "task:alpha/alpha-card";
        Assert.True(OrchestratorContextKey.TryParse(contextKey, out var context));
        var request = new SendOrchestratorChatRequest($"Please review this, {activation.Handle}.", Attachments: null);
        using var preview = await current.PostAsJsonAsync($"/api/runner/{contextKey}/orchestrator-chat/recipient", new { request.Text });
        Assert.True(preview.StatusCode == HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
        var recipient = await preview.Content.ReadFromJsonAsync<ChatRecipientResponse>();
        Assert.Equal("handle", recipient!.Reason);
        Assert.Equal(activation.InstanceId, recipient.Recipient!.InstanceId);

        var runner = new MemberChatRunner();
        var localConfig = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _workspace }).Build();
        var transcript = services.GetRequiredService<OrchestratorChat>();
        var chat = new OrchestratorChatService(TokenTestServices.Pricing(), transcript, runner,
            services.GetRequiredService<GlobalOrchestratorSessionStore>(),
            services.GetRequiredService<GlobalOrchestratorBootstrap>(), services.GetRequiredService<TaskScannerService>(),
            localConfig, NullLogger<OrchestratorChatService>.Instance,
            recipients: services.GetRequiredService<ChatRecipientResolver>(),
            memberGrounds: services.GetRequiredService<ChatMemberGrounds>());
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var security = services.GetRequiredService<AccessSecurityStore>();
        var occurrencesBefore = scheduling.Receipts(workspace).Select(row => row.Key).ToArray();
        var grantsBefore = security.ListStandingGrants().Select(row => row.Id).ToArray();

        var stream = new OrchestratorChatTurnStream(contextKey, "test-turn", "alpha");
        var reply = await chat.SendAsync("alpha", project.StorageLocation, request, "sender", context, stream, default);
        var runId = $"team-member:{workspace}:chat:{contextKey}:test-turn";
        var stored = Assert.Single(chat.Read(project.StorageLocation, context), turn => turn.Role == OrchestratorChatRoles.Orchestrator);
        Assert.Equal(reply.Id, stored.Id);
        Assert.Equal(activation.InstanceId, stored.MemberInstanceId);
        Assert.Equal(activation.Handle, stored.MemberHandle);
        Assert.Equal(activation.Name, stored.MemberName);
        Assert.Equal(activation.Descriptor.Title, stored.MemberRole);
        Assert.Equal("handle", stored.RecipientReason);
        Assert.Equal(runId, stored.RunId);
        Assert.Null(stored.Handover);
        Assert.Contains("Answer as yourself in the first person", runner.Prompt);
        Assert.Contains(activation.Descriptor.Charter, runner.Prompt);
        Assert.Contains("typed Studio action proposals", runner.Prompt);
        Assert.Equal("team-member", runner.Invocation!.Kind);
        Assert.Equal(activation.InstanceId, runner.Invocation.TeamMember);
        Assert.Equal(stored.ContextReceipt!.UserTurnId, runner.Invocation.Correlation);

        var versions = services.GetRequiredService<StudioDecisionStore>().RunVersions(runId);
        foreach (var kind in new[] { "team", "team-member", "prompt", "model", "platform" })
            Assert.Contains(versions, entry => entry.Kind == kind);
        Assert.Equal(occurrencesBefore, scheduling.Receipts(workspace).Select(row => row.Key));
        Assert.Equal(grantsBefore, security.ListStandingGrants().Select(row => row.Id));
        Assert.Empty(stored.Proposals ?? []);
        Assert.All(chat.Read(project.StorageLocation, context).Where(turn => turn.Role == OrchestratorChatRoles.User),
            turn => Assert.Null(turn.RunId));

        Assert.True(OrchestratorContextKey.TryParse("task:alpha/other-card", out var otherContext));
        var studio = await chat.SendAsync("alpha", project.StorageLocation,
            new("What is happening?", Attachments: null), "sender", otherContext, default);
        Assert.Null(studio.RunId);
        Assert.Null(studio.MemberHandle);
        Assert.Null(studio.RecipientReason);
        Assert.Contains("You are the Orchestrator", runner.Prompt);
    }

    private sealed class MemberChatRunner() : OrchestratorRunner(NullLogger<OrchestratorRunner>.Instance)
    {
        public string Prompt { get; private set; } = "";
        public ModelInvocationContext? Invocation { get; private set; }

        public override Task<OrchestratorDecisionResult> DecideCodexAsync(string prompt, string model,
            string? thinkingLevel, string workingDirectory, CancellationToken ct = default,
            string? projectName = null, string? watchPath = null)
        {
            Prompt = prompt;
            Invocation = ModelInvocationPublisher.Current;
            return Task.FromResult(new OrchestratorDecisionResult(true, "Here is my answer.", model, null, null, null));
        }
    }
}
