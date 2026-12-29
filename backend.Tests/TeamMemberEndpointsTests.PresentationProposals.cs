using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Orchestrator;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5580: a member proposes a change of its own look and voice, and it applies only after the Owner approved it.</summary>
public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_member_with_the_right_to_act_alone_still_waits_for_the_Owner()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var stage = await PresentationStage.Create(this, factory, owner);
        var before = stage.File();

        // While the installation does not write look and voice, the member is offered nothing.
        Write(factory, false);
        Assert.DoesNotContain(ChatActionKinds.MemberPresentationSet, stage.Route.Reachable(stage.Context, stage.Member));
        Assert.Null(stage.Propose(new { reason = "Asked.", habit = "Counts in hours." }));
        Write(factory, true);
        Assert.Contains(ChatActionKinds.MemberPresentationSet, stage.Route.Reachable(stage.Context, stage.Member));
        Assert.Contains("at least three times", stage.Route.PresentationInstructions(stage.Context, stage.Member));

        // Another member, other fields, a missing reason, a broken limit and an unchanged value propose nothing.
        foreach (var refused in new object[]
        {
            new { reason = "Asked.", member = stage.Other.Handle, line = "Calm." },
            new { reason = "Asked.", line = "Calm.", voice = "Shout." },
            new { reason = "Asked.", line = "Calm.", portrait = new string('a', 64) },
            new { reason = "Asked.", line = "Calm.", presentationStyle = new { set = "toys" } },
            new { line = "Calm." },
            new { reason = "Asked.", line = new string('x', 91) },
            new { reason = "Asked.", tone = new { warmth = 101 } },
            new { reason = "Asked.", line = "Checks twice." },
        }) Assert.Null(stage.Propose(refused));
        Assert.Empty(stage.Records());

        var proposal = stage.Propose(new { reason = "Asked for details three times.", tone = new { length = 80 }, answerLength = new { chat = 4 } })!;
        Assert.Equal(before, stage.File());
        var record = Assert.Single(stage.Records());
        Assert.Equal((StudioDecisionStatuses.Open, "Asked for details three times."), (record.Status, record.Reasons));
        Assert.Equal(TeamDecisionRight.OwnerOnly, record.Timeline[0].ChatProposal!.Mode);
        var changes = record.Timeline[0].ChatProposal!.Args.GetProperty("changes").EnumerateArray()
            .ToDictionary(row => row.GetProperty("field").GetString()!);
        Assert.Equal(("Short", "Full"), (Text("answerLength.chat", "before"), Text("answerLength.chat", "after")));
        Assert.Equal("Tone: detailed.", Text("voice", "after"));

        // The Owner finds it in the lists of open decisions, another person does not.
        var entry = Assert.Single(await Entries(owner), row => row.Id == record.Id);
        Assert.True(entry.Pinned);
        Assert.Contains(record.Id, await owner.GetStringAsync("/api/operator/attention/brief"));
        var shown = await ReadOk(owner.GetAsync($"/api/decision-records/{record.Id}/chat-proposal"));
        Assert.Equal(proposal.Id, shown.GetProperty("id").GetString());
        using (var viewer = Viewer(factory, stage.Project))
        {
            Assert.DoesNotContain(await Entries(viewer), row => row.Id == record.Id);
            using var hidden = await viewer.GetAsync($"/api/decision-records/{record.Id}/chat-proposal");
            Assert.Equal(HttpStatusCode.Forbidden, hidden.StatusCode);
            using var denied = await Confirm(viewer, proposal, "none");
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        // A second open proposal is refused, also in another chat of the member.
        Assert.Null(stage.Propose(new { reason = "Again.", line = "Calm." }));
        using (var unseen = await owner.PostAsync($"{ChangeChat}/proposals/{proposal.Id}/approve", null))
            Assert.Equal(HttpStatusCode.Conflict, unseen.StatusCode);
        Assert.Equal(before, stage.File());

        await ReadOk(Confirm(owner, proposal, await stage.PreviewId(proposal)));
        var saved = TeamDefinition.Parse(stage.File()).MemberSettings![stage.Member.InstanceId!].Presentation!;
        Assert.Equal(("Checks twice.", "Tone: detailed.", 80, 4, 1),
            (saved.Line, saved.Voice, saved.Tone!.Length, saved.AnswerLength!.Chat, saved.AnswerLength.Alert));
        Assert.Equal("approve", Assert.Single(stage.Records()).Choice);
        var change = stage.Store.TeamDecisions().First(row => row.Timeline[0].TeamChange is not null);
        Assert.Contains(stage.Member.Handle!, change.Timeline[0].Reasons);
        Assert.Contains("\"status\":\"approved\"", stage.Grounds());
        Assert.DoesNotContain(await Entries(owner), row => row.Id == record.Id);

        string? Text(string field, string side) => changes[field].GetProperty(side).GetString();
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_rejection_pauses_new_proposals_and_a_changed_team_applies_nothing()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var stage = await PresentationStage.Create(this, factory, owner);
        var before = stage.File();

        var rejected = stage.Propose(new { reason = "Asked three times.", line = "Calm." })!;
        await ReadOk(owner.PostAsync($"{ChangeChat}/proposals/{rejected.Id}/reject", null));
        Assert.Equal(before, stage.File());
        Assert.Equal("reject", Assert.Single(stage.Records()).Choice);
        Assert.Contains("\"status\":\"rejected\"", stage.Grounds());
        Assert.Contains("noNewProposalBefore", stage.Grounds());
        _clock.Advance(TimeSpan.FromDays(14) - TimeSpan.FromMinutes(1));
        Assert.Null(stage.Propose(new { reason = "Asked three times.", line = "Calm." }));
        _clock.Advance(TimeSpan.FromMinutes(2));
        using var later = await OwnerClientAsync(factory);
        var proposal = stage.Propose(new { reason = "Asked three times.", line = "Calm." })!;

        // Somebody else publishes the team while the proposal waits.
        var changed = TeamDefinition.Parse(before) with { WeeklyBudgetUsd = 7 };
        WriteDataByHand(stage.Data.Root, stage.Scope.Path, JsonSerializer.Serialize(changed, TeamDefinition.Json));
        var current = stage.File();
        using (var conflict = await Confirm(later, proposal, await stage.PreviewId(proposal, later)))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            var body = await Body(conflict);
            Assert.Equal(("team-version-changed", "failed"), (body.GetProperty("code").GetString(), body.GetProperty("proposal").GetProperty("status").GetString()));
            Assert.Contains("nothing was applied", body.GetProperty("error").GetString());
        }
        Assert.Equal(current, stage.File());
        Assert.Contains("\"status\":\"not-applied\"", stage.Grounds());

        // The closed decision blocks nothing: the member proposes on the new version and the Owner approves.
        var again = stage.Propose(new { reason = "Asked three times.", line = "Calm." })!;
        await ReadOk(Confirm(later, again, await stage.PreviewId(again, later)));
        var saved = TeamDefinition.Parse(stage.File());
        Assert.Equal((7m, "Calm."), (saved.WeeklyBudgetUsd, saved.MemberSettings![stage.Member.InstanceId!].Presentation!.Line));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Rejecting_on_the_decision_page_while_the_team_write_waits_cannot_overrule_approval()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var stage = await PresentationStage.Create(this, factory, owner);
        var proposal = stage.Propose(new { reason = "Asked three times.", line = "Calm." })!;
        var preview = await stage.PreviewId(proposal);
        var actions = factory.Services.GetRequiredService<ChatActionStore>();
        var changes = factory.Services.GetRequiredService<TeamChangeLog>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var release = new ManualResetEventSlim();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(() =>
        {
            lock (changes.Gate)
            {
                held.SetResult();
                release.Wait(deadline.Token);
            }
        });
        await held.Task.WaitAsync(deadline.Token);
        var approval = Confirm(owner, proposal, preview);
        HttpResponseMessage rejection;
        try
        {
            while (actions.Find(stage.Project.StorageLocation, ChangeChatContext, proposal.Id)?.Status != ChatActionStatuses.Approved)
                await Task.Delay(10, deadline.Token);
            rejection = await owner.PostAsJsonAsync($"/api/decision-records/{proposal.DecisionId}/resolve-chat-proposal",
                new { choice = "reject" }, deadline.Token);
        }
        finally
        {
            release.Set();
            await writer;
            await ReadOk(approval);
        }

        using (rejection)
        {
            Assert.Equal(HttpStatusCode.Conflict, rejection.StatusCode);
            var body = await Body(rejection);
            Assert.Equal("decision-changed", body.GetProperty("error").GetString());
            Assert.Contains("Approval is running", body.GetProperty("message").GetString());
        }
        Assert.Equal("approve", Assert.Single(stage.Records()).Choice);
        Assert.Equal("Calm.", TeamDefinition.Parse(stage.File()).MemberSettings![stage.Member.InstanceId!].Presentation!.Line);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task An_approval_the_Studio_stopped_in_can_be_finished_and_an_orphan_can_be_rejected()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var stage = await PresentationStage.Create(this, factory, owner);
        var actions = factory.Services.GetRequiredService<ChatActionStore>();

        var proposal = stage.Propose(new { reason = "Asked three times.", line = "Calm." })!;
        actions.Update(stage.Project.StorageLocation, ChangeChatContext, proposal.Id, current => current with
            { Status = ChatActionStatuses.Approved, DecidedAt = _clock.GetUtcNow().UtcDateTime, DecidedBy = "human:owner" });
        using (var running = await owner.PostAsync($"{ChangeChat}/proposals/{proposal.Id}/reject", null))
            Assert.Equal(HttpStatusCode.Conflict, running.StatusCode);
        _clock.Advance(ChatActionService.StaleApproval + TimeSpan.FromSeconds(1));
        var shown = await ReadOk(owner.GetAsync($"/api/decision-records/{proposal.DecisionId}/chat-proposal"));
        Assert.Equal("proposed", shown.GetProperty("status").GetString());
        await ReadOk(Confirm(owner, proposal, await stage.PreviewId(proposal)));
        Assert.Equal("Calm.", TeamDefinition.Parse(stage.File()).MemberSettings![stage.Member.InstanceId!].Presentation!.Line);

        // A decision rejected on its own page can no longer be approved in the chat.
        var before = stage.File();
        var second = stage.Propose(new { reason = "Asked three times.", line = "Dry." })!;
        var resolve = $"/api/decision-records/{second.DecisionId}/resolve-chat-proposal";
        using (var approve = await owner.PostAsJsonAsync(resolve, new { choice = "approve" }))
            Assert.Equal(HttpStatusCode.Conflict, approve.StatusCode);
        await ReadOk(owner.PostAsJsonAsync(resolve, new { choice = "reject" }));
        using (var late = await Confirm(owner, second, await stage.PreviewId(second)))
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Equal("reject", stage.Store.Read(second.DecisionId!)!.Choice);
        Assert.Equal(before, stage.File());
    }

    private static async Task<TeamDecisionEntry[]> Entries(HttpClient client) =>
        (await client.GetFromJsonAsync<TeamDecisionEntry[]>("/api/decision-records/team-changes"))!;

    /// <summary>A project team with two members; the first may edit the team alone, the widest right a team file can give.</summary>
    private sealed record PresentationStage(IServiceProvider Services, HttpClient Owner, ProjectRecord Project, TeamScope Scope,
        TeamMemberActivationV1 Member, TeamMemberActivationV1 Other)
    {
        private int _turn;
        internal StudioDataRepository Data => Services.GetRequiredService<StudioDataRepository>();
        internal StudioDecisionStore Store => Services.GetRequiredService<StudioDecisionStore>();
        internal ChatMemberProposals Route => Services.GetRequiredService<ChatMemberProposals>();
        internal ChatRecipientContext Context => new(Project, "project", [], []);

        internal static async Task<PresentationStage> Create(TeamMemberEndpointsTeamChangeTests test,
            WebApplicationFactory<Program> factory, HttpClient owner)
        {
            Write(factory, true);
            var project = test.RegisterAlpha(factory);
            var scope = new TeamScope(project.WorkspaceId, project.Id);
            var place = new TeamMemberPlace(TeamMemberPlaces.Project, project.Id);
            var join = $"/api/workspaces/{scope.WorkspaceId}/team-members/instances";
            var member = await test.CreateNoteTeamMember(owner, join, new("quality-lead", place));
            var other = await test.CreateNoteTeamMember(owner, join, new("cost-controller", place));
            var stage = new PresentationStage(factory.Services, owner, project, scope, member, other);
            var team = new TeamDefinition(1, [member.InstanceId!, other.InstanceId!],
                [new(TeamRelation.ReportsTo, other.InstanceId!, member.InstanceId!)],
                [new(OperatorOperationIds.TeamMemberChangeRequest, TeamDecisionRight.OwnerOnly, member.Handle!, scope),
                 new(TeamAuthority.Edit, TeamDecisionRight.Alone, member.Handle!, scope)],
                MemberSettings: new Dictionary<string, TeamMemberSettings>
                    { [member.InstanceId!] = new(Presentation: new("Checks twice.", AnswerLength: new(2, 1))) });
            stage.Data.Read(scope.Path);
            test.WriteDataByHand(stage.Data.Root, scope.Path, JsonSerializer.Serialize(team, TeamDefinition.Json));
            stage.File();
            return stage;
        }

        internal string File() => Data.ReadSnapshot(refreshRemote: true).Files[Scope.Path];

        internal IReadOnlyList<StudioDecisionRecord> Records() => Store.ChatProposals(ChatActionKinds.MemberPresentationSet, Member.InstanceId);

        internal string Grounds() => Services.GetRequiredService<ChatMemberGrounds>().Read(Context, Member, Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime).Text;

        /// <summary>One answer of the member with one proposal; null when nothing reaches the person.</summary>
        internal ChatActionProposal? Propose(object args)
        {
            var turn = new OrchestratorChatTurn { Id = $"look-turn-{++_turn}", Role = OrchestratorChatRoles.Orchestrator };
            var reply = Route.Route(Context, Member, "alpha", Project.StorageLocation, ChangeChatContext, null, $"look-run-{_turn}", turn,
                [new ParsedChatAction(ChatActionKinds.MemberPresentationSet, JsonSerializer.SerializeToElement(args, PreviewJson), "", null)]);
            return reply.Proposals is null ? null : Assert.Single(reply.Proposals);
        }

        internal async Task<string> PreviewId(ChatActionProposal proposal, HttpClient? client = null) =>
            (await Preview(client ?? Owner, proposal.ImpactPreview!.Value.Deserialize<ChangePreviewRequest>(PreviewJson)!)).Id;
    }
}
