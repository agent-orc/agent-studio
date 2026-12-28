using AgentStudio.Host;
using AgentStudio.Orchestrator;
using AgentStudio.Runner;
using AgentStudio.Runtime;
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
    /// <summary>AGT-5546: a question from the round reaches the member with what the page shows, and its answer keeps its mark.</summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Question_from_the_morning_round_is_answered_with_a_stored_mark()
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
        var member = await CreateNoteTeamMember(owner, $"/api/workspaces/{project.WorkspaceId}/team-members/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        _clock.SetUtcNow(member.ShadowUntil.AddDays(1));

        const string mark = "\n\n```studio-mark\n{\"mark\": \"proven\", \"sources\": [{\"kind\": \"card\", \"ref\": \"FIX-31\"}]}\n```";
        var runner = new MemberChatRunner { Reply = "FIX-31 goes first." + mark };
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _workspace }).Build();
        var chat = new OrchestratorChatService(TokenTestServices.Pricing(), services.GetRequiredService<OrchestratorChat>(), runner,
            services.GetRequiredService<GlobalOrchestratorSessionStore>(),
            services.GetRequiredService<GlobalOrchestratorBootstrap>(), services.GetRequiredService<TaskScannerService>(),
            config, NullLogger<OrchestratorChatService>.Instance,
            recipients: services.GetRequiredService<ChatRecipientResolver>(),
            memberGrounds: services.GetRequiredService<ChatMemberGrounds>());
        Assert.True(OrchestratorContextKey.TryParse("project:alpha", out var context));
        var page = new ChatNavigationContext(PageRef: "apps/morning-round/alpha/quality-lead", PageTitle: "Quality lead",
            PageExcerpt: "Both new bugs sit in the sign-in.");
        Task<OrchestratorChatTurn> Ask(string text, ChatNavigationContext? from) => chat.SendAsync("alpha", project.StorageLocation,
            new(text, Attachments: null, NavigationContext: from, Recipient: new(member.InstanceId)), "sender", context, default);
        OrchestratorChatTurn Stored(string id) => chat.Read(project.StorageLocation, context).Single(turn => turn.Id == id);

        var answered = await Ask("Which one first?", page);
        Assert.Equal((member.InstanceId, "FIX-31 goes first."), (answered.MemberInstanceId, answered.Text));
        var stored = Stored(answered.Id);
        Assert.Equal("proven", stored.Mark!.Mark);
        Assert.Equal(new("card", "FIX-31"), Assert.Single(stored.Mark.Sources));
        Assert.EndsWith(ChatMarkParser.Instructions + "\n", InstructionsOf(runner.Prompt));
        Assert.Contains("pageExcerpt: Both new bugs sit in the sign-in.", runner.Prompt);
        Assert.Contains("it is a team member's page in the morning round", runner.Prompt);
        // The page of the round is no document, so nothing looks for one.
        Assert.DoesNotContain(answered.ContextReceipt!.Sources!, source => source.SourceId.Contains("morning-round", StringComparison.Ordinal));

        runner.Reply = "Nobody measures it.";
        Assert.Null(Stored((await Ask("How many people?", page)).Id).Mark);

        runner.Reply = "Two people wrote." + mark.Replace("proven", "certain", StringComparison.Ordinal);
        var invalid = Stored((await Ask("And today?", page)).Id);
        Assert.Equal(("Two people wrote.", (ChatAnswerMark?)null), (invalid.Text, invalid.Mark));

        // Beside the round nobody asks for a mark; one that comes anyway stays out of the text.
        runner.Reply = "FIX-32 is next." + mark;
        var elsewhere = Stored((await Ask("What is next?", null)).Id);
        Assert.Equal(("FIX-32 is next.", (ChatAnswerMark?)null), (elsewhere.Text, elsewhere.Mark));
        Assert.DoesNotContain("studio-mark", runner.Prompt);
    }

    private static string InstructionsOf(string prompt)
    {
        var start = prompt.IndexOf("=== TEAM MEMBER ===", StringComparison.Ordinal);
        return prompt[start..prompt.IndexOf("=== ", start + 20, StringComparison.Ordinal)];
    }
}
