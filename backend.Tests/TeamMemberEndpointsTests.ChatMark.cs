using AgentStudio.Host;
using AgentStudio.MorningRound;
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

    /// <summary>Even with the start page as context, an ordinary chat send needs a confirmed offer.</summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Ordinary_chat_needs_a_tap_even_when_the_round_is_open()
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
        var chief = await CreateNoteTeamMember(owner, collection, new("chief-of-staff", new(TeamMemberPlaces.Workspace, project.WorkspaceId)));
        var quality = await CreateNoteTeamMember(owner, collection, new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        _clock.SetUtcNow(new[] { chief.ShadowUntil, quality.ShadowUntil }.Max().AddDays(1));

        const string mark = "\n\n```studio-mark\n{\"mark\": \"proven\", \"sources\": [{\"kind\": \"card\", \"ref\": \"FIX-31\"}]}\n```";
        var runner = new MemberChatRunner
        {
            Reply = "Two bugs are open.\n\n```studio-handover\n{\"to\": \"" + quality.Handle
                + "\", \"reason\": \"Quality knows both bugs.\", \"summary\": \"Which bug first?\"}\n```" + mark,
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
        var page = new ChatNavigationContext(PageRef: "apps/morning-round/alpha/all", PageTitle: "Morning round: the whole team",
            PageExcerpt: "Quality lead: Two new bugs. (proven; sources: card FIX-31)");
        Task<OrchestratorChatTurn> Send(string text, ChatRecipientChoice? recipient, ChatHandoverChoice? handover = null) =>
            chat.SendAsync("alpha", project.StorageLocation,
                new(text, Attachments: null, NavigationContext: page, Recipient: recipient, Handover: handover), "sender", context, default);

        var answered = await Send("Which bug first?", new(chief.InstanceId));
        Assert.Equal((chief.InstanceId, "Two bugs are open.", "proven", quality.InstanceId),
            (answered.MemberInstanceId, answered.Text, answered.Mark?.Mark, answered.Handover?.ToInstanceId));
        Assert.Equal(2, chat.Read(project.StorageLocation, context).Count());
        var instructions = InstructionsOf(runner.Prompt);
        Assert.Contains("Members you may hand over to: " + quality.Handle, instructions);
        Assert.EndsWith(ChatMarkParser.Instructions + "\n", instructions);
        Assert.Contains("pageExcerpt: Quality lead: Two new bugs. (proven; sources: card FIX-31)", runner.Prompt);
        Assert.Contains("it is the start page of the morning round", runner.Prompt);

        runner.Reply = "FIX-31 goes first." + mark;
        var taken = await Send($"Continue with {quality.Handle}.", null, new(answered.Id));
        Assert.Equal((quality.InstanceId, "FIX-31 goes first.", "proven"), (taken.MemberInstanceId, taken.Text, taken.Mark?.Mark));
        Assert.DoesNotContain("studio-team", runner.Prompt);

        runner.Reply = "Studio answers.";
        var studio = await Send("And today?", new(null));
        Assert.Equal((null, "Studio answers."), (studio.MemberInstanceId, studio.Text));
        Assert.Contains("Answer in at most five short sentences.", runner.Prompt);
        Assert.DoesNotContain("studio-handover", runner.Prompt[..runner.Prompt.IndexOf("=== CONVERSATION CONTINUITY", StringComparison.Ordinal)]);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(5, true)]
    [InlineData(3, false)]
    [Trait("Category", "MachineBound")]
    public async Task Team_turns_continue_in_round_order_without_a_reader(int count, bool hasChief)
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
        // The deployment role only covers its configured project. The product manager follows the round.
        var roles = RoundTeam.Roles.Where(role => role != RoundTeam.DeploymentHosting)
            .Append("product-manager").Take(count + 1);
        var ids = new List<string?>();
        if (!hasChief) ids.Add(null);
        var activeAt = _clock.GetUtcNow();
        foreach (var role in roles.Skip(hasChief ? 0 : 1))
        {
            var member = await CreateNoteTeamMember(owner, collection, new(role, role == RoundTeam.ChiefOfStaff
                ? new(TeamMemberPlaces.Workspace, project.WorkspaceId) : new(TeamMemberPlaces.Project, project.Id)));
            ids.Add(member.InstanceId!);
            if (member.ShadowUntil > activeAt) activeAt = member.ShadowUntil;
        }
        _clock.SetUtcNow(activeAt.AddDays(1));

        var prompts = new List<string>();
        var runner = new MemberChatRunner();
        runner.Answer = prompt =>
        {
            prompts.Add(prompt);
            if (!hasChief && prompts.Count == 3) throw new InvalidOperationException("No budget left.");
            if (prompts.Count > 1) return $"Answer {prompts.Count}.";
            var choice = ids.Skip(1).Reverse().Select(id => new { id, answer = true });
            return "Chief answers.\n```studio-team\n" + System.Text.Json.JsonSerializer.Serialize(choice) + "\n```";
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
        var page = new ChatNavigationContext(PageRef: "apps/morning-round/alpha/all", PageTitle: "Morning round: the whole team",
            PageExcerpt: "Quality lead: Two new bugs. (proven; sources: card FIX-31)");
        using var turns = new OrchestratorChatTurnService(chat, NullLogger<OrchestratorChatTurnService>.Instance);
        Assert.Null(turns.AskTeam("alpha", project.StorageLocation, context!,
            new("Which bug first?", page with { PageRef = "apps/morning-round/alpha/quality-lead" }), "sender", null));
        var accepted = turns.AskTeam("alpha", project.StorageLocation, context!, new("Which bug first?", page), "sender", null);
        Assert.NotNull(accepted);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (turns.TeamQuestion(context!)!.Running) await Task.Delay(20, deadline.Token);
        var restored = turns.TeamQuestion(context!)!;
        Assert.Equal(ids, restored.Answers.Select(row => row.Member?.InstanceId));
        if (hasChief)
            Assert.All(restored.Answers, row => Assert.True(row.Status == "completed", row.Reason));
        else
        {
            Assert.Null(restored.Answers[0].Member);
            Assert.Equal("failed", restored.Answers[2].Status);
            Assert.False(string.IsNullOrWhiteSpace(restored.Answers[2].Reason));
            Assert.Equal("Answer 4.", restored.Answers[3].Text);
        }
        var stored = chat.Read(project.StorageLocation, context);
        Assert.Single(stored, turn => turn.Role == OrchestratorChatRoles.User);
        if (hasChief) Assert.Equal(ids, stored.Skip(1).Select(turn => turn.MemberInstanceId));
        Assert.Equal("Chief answers.", stored[1].Text);
        Assert.Contains("studio-team", prompts[0]);
        Assert.Contains(ids[2]!, prompts[0]);
        Assert.Contains("Chief answers.", prompts[1]);
        Assert.Contains("Answer 2.", prompts[2]);
    }

    private static string InstructionsOf(string prompt)
    {
        var start = prompt.IndexOf("=== TEAM MEMBER ===", StringComparison.Ordinal);
        return prompt[start..prompt.IndexOf("=== ", start + 20, StringComparison.Ordinal)];
    }
}
