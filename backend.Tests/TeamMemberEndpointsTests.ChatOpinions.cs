using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Host;
using AgentStudio.Orchestrator;
using AgentStudio.Runner;
using AgentStudio.Runtime;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsOccurrenceTests
{
    private const string OpinionContext = "task:alpha/alpha-card";
    private const string OpinionChat = "/api/runner/" + OpinionContext + "/orchestrator-chat";
    private const string FirstMarker = "FIRST-ANSWER-ONLY-TEXT";
    private const string FirstPosition = "FIRST-POSITION-ONLY-TEXT";

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Second_opinion_giver_gets_the_same_question_and_envelope_and_no_text_of_the_first_answer()
    {
        await using var team = await OpinionTeam.CreateAsync(this);
        team.Runner.Reply(team.Quality, $"{FirstMarker}\n\n{VerdictBlock("yes", FirstPosition)}");
        team.Runner.Reply(team.Design, "I checked it myself.\n\n" + VerdictBlock("yes", "Ship it."));
        var answer = await team.AskFirstAsync(new
        {
            text = $"Shall we ship the importer, {team.Quality.Handle}?",
            navigationContext = new { currentPage = "task-detail", pageRef = "docs/page.md", pageTitle = "SHARED-ENVELOPE-PAGE", pageType = "wiki" },
        });
        Assert.Equal(FirstMarker, answer.GetProperty("text").GetString());
        Assert.Equal("yes", answer.GetProperty("verdict").GetProperty("stance").GetString());
        Assert.False(answer.TryGetProperty("sendContext", out _));

        await team.StartAsync(answer);
        var group = await team.FinishedGroupAsync();

        var giver = Assert.Single(team.Runner.Calls, call => call.Handle == team.Design.Handle);
        Assert.Contains($"Shall we ship the importer, {team.Quality.Handle}?", giver.Prompt);
        Assert.Contains("asked for a second opinion", giver.Prompt);
        Assert.Contains("This turn has no typed action proposals", giver.Prompt);
        Assert.DoesNotContain(FirstMarker, giver.Prompt);
        Assert.DoesNotContain(FirstPosition, giver.Prompt);
        var first = Assert.Single(team.Runner.Calls, call => call.Handle == team.Quality.Handle);
        Assert.Contains("SHARED-ENVELOPE-PAGE", first.Prompt);
        Assert.Contains("SHARED-ENVELOPE-PAGE", giver.Prompt);

        Assert.Equal("agree", group.GetProperty("outcome").GetString());
        var opinions = group.GetProperty("opinions");
        Assert.Equal(2, opinions.GetArrayLength());
        Assert.True(opinions[1].GetProperty("blind").GetBoolean());
        Assert.Equal(team.Design.Handle, opinions[1].GetProperty("member").GetProperty("handle").GetString());

        // The opinion is a run of its own, and the conversation stays with the first member.
        var turns = (await team.ReadAsync()).GetProperty("turns").EnumerateArray().ToArray();
        var reply = Assert.Single(turns, turn => turn.TryGetProperty("opinion", out _));
        Assert.NotEqual(answer.GetProperty("runId").GetString(), reply.GetProperty("runId").GetString());
        Assert.NotEmpty(team.Records.RunVersions(reply.GetProperty("runId").GetString()!));
        Assert.Single(turns, turn => turn.GetProperty("role").GetString() == "user");
        var next = await ReadOk(team.Client.PostAsJsonAsync(OpinionChat + "/recipient", new { text = "And the tests?" }));
        Assert.Equal(team.Quality.InstanceId, next.GetProperty("recipient").GetProperty("instanceId").GetString());
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task Coordinator_result_decides_whether_one_dispute_decider_turn_runs(bool dissent, int deciderTurns)
    {
        await using var team = await OpinionTeam.CreateAsync(this, fakeDissent: dissent);
        team.Runner.Reply(team.Quality, $"{FirstMarker}\n\n{VerdictBlock("yes", "Ship.")}");
        team.Runner.Reply(team.Design, "GIVER-TEXT\n\n" + VerdictBlock("no", "Wait."));
        team.Runner.Reply(team.Editor, "I decide.\n\n" + VerdictBlock("no", "Wait."));

        await team.StartAsync(await team.AskFirstAsync(new { text = $"Ship it, {team.Quality.Handle}?" }));
        await team.Coordinator.Decided.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Single(team.Runner.Calls, call => call.Handle == team.Design.Handle);
        var deciders = team.Runner.Calls.Where(call => call.Handle == team.Editor.Handle).ToArray();
        Assert.Equal(deciderTurns, deciders.Length);
        if (dissent)
        {
            Assert.Contains(FirstMarker, deciders[0].Prompt);
            Assert.Contains("GIVER-TEXT", deciders[0].Prompt);
        }
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("")]
    [InlineData("/ask")]
    public async Task Missing_giver_is_a_chat_message_and_starts_no_turn(string route)
    {
        await using var team = await OpinionTeam.CreateAsync(this, relations: false);
        var answer = await team.AskFirstAsync(new { text = $"Ship it, {team.Quality.Handle}?" });
        var calls = team.Runner.Calls.Count;
        var preview = await ReadOk(team.Client.PostAsJsonAsync(OpinionChat + "/opinions/preview", new { turnId = answer.GetProperty("id").GetString() }));
        Assert.Contains("names no second-opinion giver", preview.GetProperty("unavailable").GetString());

        var accepted = await ReadOk(team.Client.PostAsJsonAsync(OpinionChat + "/opinions" + route, route.Length == 0
            ? new { turnId = answer.GetProperty("id").GetString() } : (object)new { text = $"Again, {team.Quality.Handle}?" }));

        Assert.False(accepted.TryGetProperty("turnId", out var turn) && turn.ValueKind == JsonValueKind.String);
        var notice = Assert.Single((await team.ReadAsync()).GetProperty("turns").EnumerateArray(), item =>
            item.TryGetProperty("opinion", out var opinion) && opinion.GetProperty("role").GetString() == "notice");
        Assert.Contains("names no second-opinion giver", notice.GetProperty("text").GetString());
        Assert.Equal(calls, team.Runner.Calls.Count);
        Assert.Empty((await team.ReadAsync()).GetProperty("opinionGroups").EnumerateArray());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Owner_override_reaches_the_coordinator_and_becomes_a_lesson_for_every_verdict()
    {
        await using var team = await OpinionTeam.CreateAsync(this);
        team.Runner.Reply(team.Quality, "Yes.\n\n" + VerdictBlock("yes", "Ship."));
        team.Runner.Reply(team.Design, "No.\n\n" + VerdictBlock("no", "Wait."));
        team.Runner.Reply(team.Editor, "I decide.\n\n" + VerdictBlock("no", "Wait for the fix."));
        var preview = await ReadOk(team.Client.PostAsJsonAsync(OpinionChat + "/opinions/preview",
            new { text = $"Ship it, {team.Quality.Handle}?" }));
        Assert.Equal((2, 3), (preview.GetProperty("minTurns").GetInt32(), preview.GetProperty("maxTurns").GetInt32()));
        Assert.True(preview.GetProperty("estimatedCost").GetProperty("min").GetDecimal() > 0);

        // Both turns start together; the question is stored once.
        using var asked = await team.Client.PostAsJsonAsync(OpinionChat + "/opinions/ask", new { text = $"Ship it, {team.Quality.Handle}?" });
        Assert.True(asked.StatusCode == HttpStatusCode.Accepted, await asked.Content.ReadAsStringAsync());
        Assert.NotNull((await asked.Content.ReadFromJsonAsync<ChatOpinionAccepted>())!.TurnId);
        var group = await team.FinishedGroupAsync();
        Assert.Single((await team.ReadAsync()).GetProperty("turns").EnumerateArray(), turn => turn.GetProperty("role").GetString() == "user");
        Assert.Equal("dissent", group.GetProperty("outcome").GetString());
        Assert.Equal("no", group.GetProperty("choice").GetString());
        Assert.Equal(team.Editor.Handle, group.GetProperty("decision").GetProperty("member").GetProperty("handle").GetString());
        Assert.True(group.GetProperty("canOverride").GetBoolean());

        var id = group.GetProperty("decisionId").GetString()!;
        var steps = group.GetProperty("expectedSteps").GetInt32();
        using var refused = await team.Client.PostAsJsonAsync($"{OpinionChat}/opinions/{id}/override",
            new { expectedSteps = steps, choice = "yes", reason = " " });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Empty(team.Coordinator.Overrides);
        await ReadOk(team.Client.PostAsJsonAsync($"{OpinionChat}/opinions/{id}/override",
            new { expectedSteps = steps, choice = "yes", reason = "The customer accepts the known gap." }));

        var passed = Assert.Single(team.Coordinator.Overrides);
        Assert.Equal((id, "yes", "The customer accepts the known gap."), (passed.DecisionId, passed.Choice, passed.Reason));
        var record = team.Records.Read(id)!;
        Assert.Equal((StudioDecisionStatuses.Overridden, "yes"), (record.Status, record.Choice));
        Assert.All(new[] { team.Quality, team.Design, team.Editor }, member => Assert.Contains(
            team.Records.ReadLessons(member.InstanceId!, _ => true), lesson => lesson.Note.Text == passed.Reason));
        var shown = await team.FinishedGroupAsync();
        Assert.True(shown.GetProperty("overridden").GetProperty("lessonRecorded").GetBoolean());
        Assert.Equal("no", shown.GetProperty("overridden").GetProperty("replaces").GetString());
        Assert.Equal("no", shown.GetProperty("decision").GetProperty("verdict").GetProperty("stance").GetString());

        // A finished exchange is not asked twice.
        using var again = await team.Client.PostAsJsonAsync(OpinionChat + "/opinions", new { turnId = shown.GetProperty("answerTurnId").GetString() });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("yes")]
    [InlineData("no")]
    public async Task Proposal_with_second_opinion_shows_its_approval_only_when_the_outcome_supports_it(string giverStance)
    {
        await using var team = await OpinionTeam.CreateAsync(this, proposals: true);
        team.Runner.Reply(team.Quality, $$"""
            {{FirstMarker}}
            ```studio-action
            {"kind":"card.create","args":{"title":"Follow-up card"},"rationale":"HIDDEN-RATIONALE"}
            ```
            {{VerdictBlock("yes", FirstPosition)}}
            """);
        team.Runner.Reply(team.Design, "Checked.\n\n" + VerdictBlock(giverStance, "My view."));
        team.Runner.Reply(team.Editor, "Decided.\n\n" + VerdictBlock("no", "Not now."));

        var answer = await team.AskFirstAsync(new { text = $"What is missing, {team.Quality.Handle}?" });
        Assert.False(answer.TryGetProperty("proposals", out var early) && early.ValueKind == JsonValueKind.Array);
        var group = await team.FinishedGroupAsync();

        Assert.Equal("proposal", group.GetProperty("kind").GetString());
        var giver = Assert.Single(team.Runner.Calls, call => call.Handle == team.Design.Handle);
        Assert.Contains("Follow-up card", giver.Prompt);
        Assert.DoesNotContain("HIDDEN-RATIONALE", giver.Prompt);
        Assert.DoesNotContain(FirstMarker, giver.Prompt);
        var shown = Proposals(await team.ReadAsync());
        var id = group.GetProperty("decisionId").GetString()!;
        if (giverStance == "yes")
        {
            var approved = await ReadOk(team.Client.PostAsync($"{OpinionChat}/proposals/{Assert.Single(shown).GetProperty("id").GetString()}/approve", null));
            Assert.Equal("executed", approved.GetProperty("proposal").GetProperty("status").GetString());
            Assert.Equal("approve", team.Records.Read(id)!.Choice);
            return;
        }
        Assert.Empty(shown);
        Assert.Equal("reject", team.Records.Read(id)!.Choice);
        await ReadOk(team.Client.PostAsJsonAsync($"{OpinionChat}/opinions/{id}/override",
            new { expectedSteps = group.GetProperty("expectedSteps").GetInt32(), choice = "approve", reason = "We need the card." }));
        Assert.Single(Proposals(await team.ReadAsync()));

        static JsonElement[] Proposals(JsonElement transcript) => transcript.GetProperty("turns").EnumerateArray()
            .Where(turn => turn.TryGetProperty("proposals", out var items) && items.ValueKind == JsonValueKind.Array)
            .SelectMany(turn => turn.GetProperty("proposals").EnumerateArray()).ToArray();
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Interrupted_exchange_continues_on_its_record_and_an_unavailable_giver_can_be_asked_again()
    {
        await using var team = await OpinionTeam.CreateAsync(this);
        team.Runner.Reply(team.Quality, "Yes.\n\n" + VerdictBlock("yes", "Ship."));
        team.Runner.Reply(team.Design, "I have no verdict block.");
        var answer = await team.AskFirstAsync(new { text = $"Ship it, {team.Quality.Handle}?" });
        var question = answer.GetProperty("contextReceipt").GetProperty("userTurnId").GetString()!;

        // The host stopped after it opened the record: the same action finds it again.
        var request = new TeamChatOpinionRequest(team.Scope, team.Quality, "Ship it?", OpinionContext, question, null,
            [new("yes", "Yes"), new("no", "No"), new("conditional", "Conditional")]);
        var opened = ((ITeamChatDecisionCoordinator)team.Coordinator).OpenOpinion(request)!;
        Assert.Equal("interrupted", Assert.Single((await team.ReadAsync()).GetProperty("opinionGroups").EnumerateArray()).GetProperty("state").GetString());
        await team.StartAsync(answer);
        var unavailable = await team.FinishedGroupAsync();
        Assert.Equal(opened, unavailable.GetProperty("decisionId").GetString());
        Assert.Equal("pending", unavailable.GetProperty("outcome").GetString());
        Assert.Contains("gave no verdict", unavailable.GetProperty("notice").GetString());

        team.Runner.Reply(team.Design, "Now with one.\n\n" + VerdictBlock("yes", "Ship."));
        await team.StartAsync(answer);
        var second = await team.FinishedGroupAsync(except: opened);
        Assert.Equal("agree", second.GetProperty("outcome").GetString());
    }

    private static string VerdictBlock(string stance, string position) =>
        "```studio-verdict\n" + JsonSerializer.Serialize(new { position, stance }) + "\n```";

    private sealed class OpinionTeam : IAsyncDisposable
    {
        private WebApplicationFactory<Program> factory = null!;
        internal HttpClient Client { get; private set; } = null!;
        internal TeamMemberActivationV1 Quality { get; private set; } = null!;
        internal TeamMemberActivationV1 Design { get; private set; } = null!;
        internal TeamMemberActivationV1 Editor { get; private set; } = null!;
        internal TeamScope Scope { get; private set; } = null!;
        internal PerMemberRunner Runner { get; } = new();
        internal RecordingCoordinator Coordinator { get; private set; } = null!;
        internal StudioDecisionStore Records => factory.Services.GetRequiredService<StudioDecisionStore>();

        internal static async Task<OpinionTeam> CreateAsync(TeamMemberEndpointsOccurrenceTests tests,
            bool relations = true, bool? fakeDissent = null, bool proposals = false)
        {
            var team = new OpinionTeam();
            team.factory = tests.BuildFactory(configureServices: services =>
            {
                var artifact = new ReleaseArtifactIdentity("fixture", "1", "fixture", "fixture-commit", "fixture");
                services.AddSingleton(new BuildIdentity(1, "Studio", "fixture", "1", "fixture-commit", false,
                    null, "fixture", artifact, artifact));
                services.AddSingleton<ITeamChatDecisionCoordinator>(sp =>
                    new RecordingCoordinator(sp.GetRequiredService<TeamDecisionCoordinator>(), fakeDissent));
                services.AddSingleton(sp =>
                {
                    var config = new ConfigurationBuilder().AddInMemoryCollection(
                        new Dictionary<string, string?> { ["TaskRepository"] = tests._workspace }).Build();
                    return new OrchestratorChatService(TokenTestServices.Pricing(), sp.GetRequiredService<OrchestratorChat>(), team.Runner,
                        sp.GetRequiredService<GlobalOrchestratorSessionStore>(), sp.GetRequiredService<GlobalOrchestratorBootstrap>(),
                        sp.GetRequiredService<TaskScannerService>(), config, NullLogger<OrchestratorChatService>.Instance,
                        taskPromptContext: sp.GetRequiredService<OrchestratorTaskPromptContextComposer>(),
                        actions: sp.GetRequiredService<ChatActionService>(), recipients: sp.GetRequiredService<ChatRecipientResolver>(),
                        memberGrounds: sp.GetRequiredService<ChatMemberGrounds>(), memberProposals: sp.GetRequiredService<ChatMemberProposals>());
                });
            });
            var project = tests.RegisterAlpha(team.factory);
            team.Scope = new(project.WorkspaceId, project.Id);
            using var owner = await tests.OwnerClientAsync(team.factory);
            var collection = $"/api/workspaces/{project.WorkspaceId}/team-members/instances";
            var place = new TeamMemberPlace(TeamMemberPlaces.Project, project.Id);
            team.Quality = await tests.CreateNoteTeamMember(owner, collection, new("quality-lead", place));
            team.Design = await tests.CreateNoteTeamMember(owner, collection, new("design-lead", place));
            team.Editor = await tests.CreateNoteTeamMember(owner, collection, new("documentation-editor", place));
            tests._clock.SetUtcNow(new[] { team.Quality, team.Design, team.Editor }.Max(member => member.ShadowUntil).AddDays(1));
            team.Client = await tests.OwnerClientAsync(team.factory);
            var data = team.factory.Services.GetRequiredService<StudioDataRepository>();
            data.Read(team.Scope.Path);
            tests.WriteDataByHand(data.Root, team.Scope.Path, JsonSerializer.Serialize(new TeamDefinition(1,
                [team.Quality.InstanceId!, team.Design.InstanceId!, team.Editor.InstanceId!],
                relations ? [new(TeamRelation.SecondOpinionFor, team.Design.InstanceId!, team.Quality.InstanceId!),
                    new(TeamRelation.DecidesDisputesOf, team.Editor.InstanceId!, team.Quality.InstanceId!)] : [],
                proposals ? [new(OperatorOperationIds.TeamMemberProposalDraft, TeamDecisionRight.WithSecondOpinion,
                    team.Quality.Handle!, team.Scope)] : []), TeamDefinition.Json));
            team.Coordinator = (RecordingCoordinator)team.factory.Services.GetRequiredService<ITeamChatDecisionCoordinator>();
            return team;
        }

        internal async Task<JsonElement> AskFirstAsync(object body) =>
            (await ReadOk(Client.PostAsJsonAsync(OpinionChat, body))).GetProperty("reply");

        internal async Task StartAsync(JsonElement answer)
        {
            using var response = await Client.PostAsJsonAsync(OpinionChat + "/opinions", new { turnId = answer.GetProperty("id").GetString() });
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        }

        internal Task<JsonElement> ReadAsync() => ReadOk(Client.GetAsync(OpinionChat));

        internal async Task<JsonElement> FinishedGroupAsync(string? except = null)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                var groups = (await ReadAsync()).GetProperty("opinionGroups").EnumerateArray().ToArray();
                if (groups.FirstOrDefault(group => group.GetProperty("decisionId").GetString() != except
                        && group.GetProperty("state").GetString() == "done") is { ValueKind: JsonValueKind.Object } done)
                    return done;
                await Task.Delay(30, deadline.Token);
            }
        }

        public ValueTask DisposeAsync()
        {
            Client.Dispose();
            factory.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Answers by the member the prompt addresses, and keeps every prompt.</summary>
    private sealed class PerMemberRunner() : OrchestratorRunner(NullLogger<OrchestratorRunner>.Instance)
    {
        private readonly ConcurrentDictionary<string, string> replies = new(StringComparer.Ordinal);
        internal ConcurrentQueue<(string Handle, string Prompt)> Calls { get; } = new();
        internal void Reply(TeamMemberActivationV1 member, string text) => replies[member.Handle!] = text;

        public override Task<OrchestratorDecisionResult> DecideWithCliAsync(string cliType, string prompt, string? model,
            string? thinkingLevel, string workingDirectory, CancellationToken ct = default)
            => DecideCodexAsync(prompt, model ?? "", thinkingLevel, workingDirectory, ct);

        public override Task<OrchestratorDecisionResult> DecideCodexAsync(string prompt, string model,
            string? thinkingLevel, string workingDirectory, CancellationToken ct = default,
            string? projectName = null, string? watchPath = null)
        {
            var handle = prompt.Split('\n').First(line => line.StartsWith("Handle: ", StringComparison.Ordinal))["Handle: ".Length..].Trim();
            Calls.Enqueue((handle, prompt));
            return Task.FromResult(new OrchestratorDecisionResult(true, replies.GetValueOrDefault(handle, "Here is my answer."),
                model, null, null, null));
        }
    }

    /// <summary>The real coordinator with its overrides recorded, or a fake that only reports agreement or dissent.</summary>
    private sealed class RecordingCoordinator(ITeamChatDecisionCoordinator real, bool? fakeDissent) : ITeamChatDecisionCoordinator
    {
        internal List<TeamChatOpinionOverride> Overrides { get; } = [];
        internal TaskCompletionSource Decided { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlySet<string> Reachable(TeamScope team, TeamMemberActivationV1 member, IEnumerable<string> operations) =>
            real.Reachable(team, member, operations);
        public TeamChatProposalResult? Propose(TeamChatProposalRequest request) => real.Propose(request);
        public TeamChatOpinionRelations ReadOpinionRelations(TeamScope team, TeamMemberActivationV1 member) =>
            real.ReadOpinionRelations(team, member);
        public string? OpenOpinion(TeamChatOpinionRequest request) => real.OpenOpinion(request);

        public async Task<TeamDecisionResult> DecideOpinionAsync(TeamChatOpinionRequest request, string decisionId,
            ITeamVerdictRunner runner, CancellationToken ct)
        {
            if (fakeDissent is not { } dissent) return await real.DecideOpinionAsync(request, decisionId, runner, ct);
            var relations = real.ReadOpinionRelations(request.Team, request.Member);
            var decision = new TeamDecisionRequest(decisionId, request.Team, request.Member.InstanceId!, "chat.answer",
                request.ContextKey, request.QuestionTurnId, [], null, false);
            var first = await runner.Start(new(request.Member.InstanceId!, TeamDecisionCoordinator.First, decision, []), ct).Verdict;
            var second = await runner.Start(new(relations.Giver!, TeamDecisionCoordinator.SecondOpinion, decision, []), ct).Verdict;
            var final = dissent
                ? await runner.Start(new(relations.DisputeDecider!, TeamDecisionCoordinator.Dispute, decision, [first, second]), ct).Verdict
                : first;
            Decided.SetResult();
            return new(TeamDecisionOutcomes.Decided, final.Outcome, final.MemberId, null);
        }

        public bool OverrideOpinion(TeamChatOpinionOverride request)
        {
            Overrides.Add(request);
            return real.OverrideOpinion(request);
        }
    }
}
