using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Goals;
using AgentStudio.TeamMembers;
using AgentStudio.Registry;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsOccurrenceTests : TeamMemberEndpointsTests
{
    [Theory]
    [InlineData("rejected")]
    [InlineData("adopted")]
    [InlineData("changed")]
    [Trait("Category", "MachineBound")]
    public async Task Goal_draft_stays_pending_until_the_Owner_decides_and_the_next_grounds_include_the_answer(string outcome)
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var project = SetNotesRepository(services.GetRequiredService<ProjectRegistry>(), RegisterAlpha(factory));
        var goalsUrl = $"/api/projects/{project.Id}/goals";
        var teamUrl = $"/api/workspaces/{project.WorkspaceId}/team-members";
        var legacy = await owner.PostAsJsonAsync(goalsUrl, new CreateGoalRequest
        {
            Type = "outcome", Title = "Legacy goal", Owner = "quality-lead", Contributors = ["documentation-editor"],
        });
        Assert.True(legacy.IsSuccessStatusCode, await legacy.Content.ReadAsStringAsync());
        var legacyKey = (await legacy.Content.ReadFromJsonAsync<GoalWriteResult>())!.Goal!.Key;

        var teamMember = await CreateNoteTeamMember(owner, teamUrl + "/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var editor = await CreateNoteTeamMember(owner, teamUrl + "/instances",
            new("documentation-editor", new(TeamMemberPlaces.Project, project.Id)));
        _clock.SetUtcNow(teamMember.ShadowUntil.AddMinutes(1));
        using var currentOwner = await OwnerClientAsync(factory);
        await ReadOk(currentOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(currentOwner.PostAsJsonAsync(teamUrl + "/renew-grants", new { }));
        teamMember = services.GetRequiredService<TeamMemberActivationStore>().FindInstance(project.WorkspaceId, teamMember.InstanceId!)!;

        var oldGoal = (await currentOwner.GetFromJsonAsync<GoalView>($"{goalsUrl}/{legacyKey}"))!;
        Assert.Equal((teamMember.Handle, teamMember.DisplayName), (oldGoal.Owner, oldGoal.OwnerName));
        Assert.Equal(editor.Handle, Assert.Single(oldGoal.Contributors));
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        TeamMemberLeaseCompletion Completion(TeamMemberOccurrenceReceipt admitted, string response)
        {
            var grounds = occurrences.BuildGrounds(admitted, teamMember, now);
            var body = JsonSerializer.Serialize(grounds, json);
            var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
            var claim = scheduling.Claim(project.WorkspaceId, admitted.Key, "runner", now, digest, "model")!;
            var groundDir = Path.Combine(_workspace, ".metadata", "team-member-grounds");
            Directory.CreateDirectory(groundDir);
            File.WriteAllText(Path.Combine(groundDir, claim.ClaimToken + ".json"), body);
            return new("runner", project.WorkspaceId, claim.Key, claim.ClaimToken!, true, response, 100, 20, "model");
        }

        TeamMemberOccurrenceReceipt Admit(string trigger) => Assert.Single(scheduling.Sweep(project.WorkspaceId, now, null, [teamMember],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [teamMember.InstanceId!] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, trigger)],
            }, _ => new("ok", true, ["runner"], true)));

        var response = new TeamMemberOccurrenceResponseV1([])
        {
            Status = "watch", StatusReason = "Review churn needs attention.",
            Figures = [new("Review rounds", 2, "rounds", "card:alpha-card"),
                new("Draft goals", 1, "goals", "goals"), new("Test regressions", 0, "tests", "card:alpha-card")],
            GoalDraft = new(project.DisplayName, "Keep review churn low", "guardrail", "Review rounds per card", "At most two"),
            GoalReports = [new(legacyKey, oldGoal.State, "steady")],
        };
        var spoofed = JsonSerializer.SerializeToNode(response, json)!;
        spoofed["goalDraft"]!["state"] = "healthy";
        Assert.Equal((false, "response-schema-invalid"),
            await occurrences.CompleteAsync(Completion(Admit("forged-state"), spoofed.ToJsonString()), now, default));
        Assert.Single((await currentOwner.GetFromJsonAsync<GoalList>(goalsUrl))!.Items);

        now = now.AddMinutes(1);
        var valid = Completion(Admit("valid-draft"), JsonSerializer.Serialize(response, json));
        Assert.Equal((true, null), await occurrences.CompleteAsync(valid, now, default));
        Assert.Equal((true, null), await occurrences.CompleteAsync(valid, now.AddSeconds(1), default));

        var draft = Assert.Single((await currentOwner.GetFromJsonAsync<GoalList>(goalsUrl))!.Items, row => row.Key != legacyKey);
        Assert.Equal((GoalContracts.Draft, teamMember.Handle, "Review rounds per card", "At most two"),
            (draft.State, draft.Owner, draft.Measure, draft.Threshold!.Value));
        using var move = await currentOwner.PostAsJsonAsync($"{goalsUrl}/{draft.Key}/move",
            new MoveGoalRequest { To = "healthy", Reason = "Skip review." });
        Assert.Equal(HttpStatusCode.Conflict, move.StatusCode);

        var decisionsUrl = $"{teamUrl}/instances/{teamMember.InstanceId}/decisions";
        var proposed = Assert.Single((await currentOwner.GetFromJsonAsync<TeamMemberDecisionV1[]>(decisionsUrl))!);
        Assert.Equal(("goal.draft", "draft", null), (proposed.Kind, proposed.State, proposed.OwnerDecision));
        const string reason = "The Owner reviewed the review-rounds measure.";
        var decision = new DecideGoalDraftRequest { ExpectedRevision = draft.Revision, Outcome = outcome, Reason = reason };
        if (outcome != "rejected")
            decision = decision with { Rank = 1, CheckFrequency = "weekly", Consequence = "Review repeated findings." };
        if (outcome == "changed")
            decision = decision with { Title = "Reduce repeat reviews", Measure = "Repeat reviews per card",
                Threshold = "At most one", Owner = editor.Handle };
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var reviewed = await currentOwner.PostAsJsonAsync($"{goalsUrl}/{draft.Key}/draft-decision", decision);
            Assert.True(reviewed.IsSuccessStatusCode, await reviewed.Content.ReadAsStringAsync());
            var result = (await reviewed.Content.ReadFromJsonAsync<GoalWriteResult>())!.Goal!;
            Assert.Equal(outcome == "rejected" ? "rejected" : "defined", result.State);
            Assert.Equal(decision.Owner ?? teamMember.Handle, result.Owner);
            Assert.Equal(decision.Title ?? draft.Title, result.Title);
            Assert.Equal(decision.Threshold ?? draft.Threshold.Value, result.Threshold!.Value);
            if (outcome != "rejected") Assert.Equal(decision.Measure ?? draft.Measure, result.Check!.What);
        }
        var decided = Assert.Single((await currentOwner.GetFromJsonAsync<TeamMemberDecisionV1[]>(decisionsUrl))!);
        Assert.Equal((proposed.Id, outcome, reason), (decided.Id, decided.OwnerDecision!.Outcome, decided.OwnerDecision.Reason));

        now = now.AddMinutes(1);
        var next = occurrences.BuildGrounds(Admit("next"), teamMember, now);
        var recorded = Assert.Single(next.Decisions!);
        Assert.Equal((proposed.Id, outcome, reason), (recorded.Id, recorded.State, recorded.Reason));
        if (outcome == "rejected") Assert.DoesNotContain(next.Goals!, goal => goal.Key == draft.Key);
        else Assert.Contains(next.Goals!, goal => goal.Key == draft.Key && goal.State == "defined");
    }
}
