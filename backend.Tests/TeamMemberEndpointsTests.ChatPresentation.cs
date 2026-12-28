using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Host;
using AgentStudio.Orchestrator;
using AgentStudio.Runner;
using AgentStudio.StudioData;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using AgentStudio.Tokens;
using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsOccurrenceTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task The_style_note_is_the_only_thing_a_voice_changes_in_the_chat()
    {
        var runner = new MemberChatRunner();
        using var factory = BuildFactory(configureServices: services =>
        {
            var artifact = new ReleaseArtifactIdentity("fixture", "1", "fixture", "fixture-commit", "fixture");
            services.AddSingleton(new BuildIdentity(1, "Studio", "fixture", "1", "fixture-commit", false,
                null, "fixture", artifact, artifact));
            services.AddSingleton(sp =>
            {
                var config = new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?> { ["TaskRepository"] = _workspace }).Build();
                return new OrchestratorChatService(TokenTestServices.Pricing(), sp.GetRequiredService<OrchestratorChat>(), runner,
                    sp.GetRequiredService<GlobalOrchestratorSessionStore>(), sp.GetRequiredService<GlobalOrchestratorBootstrap>(),
                    sp.GetRequiredService<TaskScannerService>(), config, NullLogger<OrchestratorChatService>.Instance,
                    recipients: sp.GetRequiredService<ChatRecipientResolver>(),
                    memberGrounds: sp.GetRequiredService<ChatMemberGrounds>(), memberProposals: sp.GetRequiredService<ChatMemberProposals>());
            });
        });
        var project = RegisterAlpha(factory);
        using var owner = await OwnerClientAsync(factory);
        var member = await CreateNoteTeamMember(owner, $"/api/workspaces/{project.WorkspaceId}/team-members/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        _clock.SetUtcNow(member.ShadowUntil.AddDays(1));
        using var current = await OwnerClientAsync(factory);
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var data = factory.Services.GetRequiredService<StudioDataRepository>();
        data.Read(scope.Path);
        // With a right the member has a kind of action to propose.
        var team = new TeamDefinition(1, [member.InstanceId!], [],
            [new(OperatorOperationIds.TeamMemberProposalDraft, TeamDecisionRight.Alone, member.Handle!, scope)]);
        WriteDataByHand(data.Root, scope.Path, JsonSerializer.Serialize(team, TeamDefinition.Json));

        var (plain, plainCall) = await Ask("plain-card");
        Assert.DoesNotContain("Wording:", plain);
        Assert.DoesNotContain("ortraitUrl", await Seen("plain-card"));

        var name = TeamPortrait.NameOf(TeamPortraitTests.Picture);
        WriteDataByHand(data.Root, TeamPortrait.PathFor(project.WorkspaceId, name), TeamPortraitTests.Picture);
        var presentation = new TeamMemberPresentation("Objects when a proof is missing.", new(Warmth: 10), "Asks for the proof.",
            "Calm and short.", new(1, 2), name);
        WriteDataByHand(data.Root, scope.Path, JsonSerializer.Serialize(team with
        {
            MemberSettings = new Dictionary<string, TeamMemberSettings> { [member.InstanceId!] = new(Presentation: presentation) },
        }, TeamDefinition.Json));
        data.ReadSnapshot(refreshRemote: false);

        // Same question in another empty conversation: the prompt, with its rights and tools, differs by the note alone.
        var (styled, styledCall) = await Ask("style-card");
        const string note = "Wording: Calm and short. Answer in one line. " + TeamMemberStyleNote.Limits + "\n";
        Assert.Contains("Stay within your role. Use typed Studio action proposals to propose actions.\n" + note, styled);
        Assert.Equal(Comparable(plain, "plain-card"), Comparable(styled.Replace(note, "", StringComparison.Ordinal), "style-card"));
        Assert.Contains("Allowed kinds:", styled);
        Assert.Equal((plainCall.Kind, plainCall.TeamMember), (styledCall.Kind, styledCall.TeamMember));

        // The picture is on the preview and on every answer, also on one from before.
        var url = $"\"{TeamPortrait.UrlFor(project.WorkspaceId, name)}\"";
        foreach (var card in new[] { "plain-card", "style-card" })
        {
            var seen = await Seen(card);
            Assert.Contains("\"portraitUrl\":" + url, seen);
            Assert.Contains("\"memberPortraitUrl\":" + url, seen);
        }
        Assert.All(Directory.EnumerateFiles(_workspace, "*", SearchOption.AllDirectories)
            .Where(file => file.Contains("chat", StringComparison.OrdinalIgnoreCase) && !file.Contains(".git", StringComparison.Ordinal)),
            file => Assert.DoesNotContain("memberPortraitUrl", File.ReadAllText(file)));

        async Task<(string Prompt, ModelInvocationContext Call)> Ask(string card)
        {
            await ReadOk(current.PostAsJsonAsync(Route(card), new { text = $"Please review this, {member.Handle}." }));
            return (runner.Prompt.ReplaceLineEndings("\n"), runner.Invocation!);
        }

        async Task<string> Seen(string card) =>
            (await ReadOk(current.PostAsJsonAsync(Route(card) + "/recipient", new { text = member.Handle }))).GetRawText()
            + (await ReadOk(current.GetAsync(Route(card)))).GetRawText();

        static string Route(string card) => $"/api/runner/task:alpha/{card}/orchestrator-chat";
        // Ids and times of the two conversations differ; everything the member may do does not.
        static string Comparable(string prompt, string card) => System.Text.RegularExpressions.Regex.Replace(
            prompt.Replace(card, "card", StringComparison.Ordinal),
            @"\d{4}-\d{2}-\d{2}T[0-9:.]+Z?|\b[0-9a-f]{8,64}\b|[0-9a-f-]{36}|sha256:[0-9a-f]+|rcp_[0-9a-f]+", "x");
    }
}
