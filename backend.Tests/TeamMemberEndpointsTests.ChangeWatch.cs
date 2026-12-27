using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the host runs on the class's fake clock (_clock), which each test moves past its change.

/// <summary>AGT-4980: the Organisation department watches its team's changes.</summary>
public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_change_record_queues_an_event_and_the_departments_next_run_writes_the_expected_effect()
    {
        using var factory = BuildFactory(configureServices: WithoutOrganisationWorker);
        var watch = await ChangeWatchTeam(factory);
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var organisation = factory.Services.GetRequiredService<OrganisationDepartment>();
        var effects = factory.Services.GetRequiredService<ChangeEffectService>();
        var changed = new DateTime(2027, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        store.KeepVersion(StudioVersionKinds.TeamMember, watch.Member, "settings-2", changed, """{"model":"b"}""",
            actor: StudioChangeActor.From("human:owner", "Stronger model"));
        var decision = Assert.Single(store.ChangeHistory(StudioVersionKinds.TeamMember, watch.Member)).DecisionId;

        // The record queued its event in the transaction that wrote it.
        Assert.Equal([StudioChangeWatch.ChangeEvent], store.WatchEvents(decision));

        // A run before the first measurement waits: the change's area is not known yet.
        _clock.SetUtcNow(new DateTimeOffset(changed.AddHours(1)));
        await organisation.WakeAsync(default);
        Assert.DoesNotContain(store.Read(decision)!.Timeline, step => step.ExpectedEffect is not null);

        await effects.RefreshAsync(default);
        _clock.SetUtcNow(new DateTimeOffset(changed.AddHours(2)));
        await organisation.WakeAsync(default);
        var record = store.Read(decision)!;
        var step = Assert.Single(record.Timeline, entry => entry.Kind == StudioChangeWatch.ExpectedEffectKind);
        var expected = step.ExpectedEffect!;
        Assert.Equal((watch.TeamId, watch.Organisation, false), (expected.Team, expected.Author, expected.WrittenAfterChange));
        Assert.Contains(expected.Figures, figure => figure.Figure == MemberFigures.Acceptance && figure.Direction == "better");
        // A changed model makes the department expect a higher cost per run.
        Assert.Contains(expected.Figures, figure => figure.Figure == MemberFigures.CostPerRun && figure.Direction == "worse");
        Assert.All(expected.Figures, figure => Assert.Contains(store.Effect(decision)!.Figures, measured => measured.Figure == figure.Figure));
        // The expectation describes the change; the record keeps its status and choice.
        Assert.Equal((StudioDecisionStatuses.Decided, "apply"), (record.Status, record.Choice));

        // A second run writes nothing new.
        await organisation.WakeAsync(default);
        Assert.Single(store.Read(decision)!.Timeline, entry => entry.Kind == StudioChangeWatch.ExpectedEffectKind);

        // A change saved more than one day before the run is marked as written after the change.
        store.KeepVersion(StudioVersionKinds.TeamMember, watch.Member, "settings-3", changed.AddDays(1), """{"model":"c"}""",
            actor: StudioChangeActor.From("human:owner"));
        var later = store.ChangeHistory(StudioVersionKinds.TeamMember, watch.Member)[0].DecisionId;
        _clock.SetUtcNow(new DateTimeOffset(changed.AddDays(3)));
        await effects.RefreshAsync(default);
        await organisation.WakeAsync(default);
        var late = Assert.Single(store.Read(later)!.Timeline, entry => entry.ExpectedEffect is not null).ExpectedEffect!;
        Assert.True(late.WrittenAfterChange);
        Assert.EndsWith("Expectation written after the change.", late.Reason, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_closed_window_gets_a_verdict_in_the_departments_next_run_and_the_month_lists_the_change()
    {
        using var factory = BuildFactory(configureServices: WithoutOrganisationWorker);
        var watch = await ChangeWatchTeam(factory);
        var services = factory.Services;
        var store = services.GetRequiredService<StudioDecisionStore>();
        var organisation = services.GetRequiredService<OrganisationDepartment>();
        var effects = services.GetRequiredService<ChangeEffectService>();
        var changed = new DateTime(2027, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        store.KeepVersion(StudioVersionKinds.TeamMember, watch.Member, "settings-2", changed, """{"budget":5}""",
            actor: StudioChangeActor.From("human:owner"));
        var decision = Assert.Single(store.ChangeHistory(StudioVersionKinds.TeamMember, watch.Member)).DecisionId;
        for (var run = 0; run < 20; run++)
            store.StartRun(StudioRunIds.TeamMember(watch.Workspace, $"watch-closed-{run}"),
                [StudioVersionIdentity.TeamMember(watch.Member, 2)], changed.AddHours(run + 1));

        _clock.SetUtcNow(new DateTimeOffset(changed.AddHours(2)));
        await effects.RefreshAsync(default);
        await organisation.WakeAsync(default);
        var expected = Assert.Single(store.Read(decision)!.Timeline, step => step.ExpectedEffect is not null).ExpectedEffect!;
        Assert.DoesNotContain(store.Read(decision)!.Timeline, step => step.Verdict is not null);

        // Fourteen days and twenty runs: the window closes and queues its event for the next run.
        _clock.SetUtcNow(new DateTimeOffset(changed.AddDays(15)));
        await effects.RefreshAsync(default);
        var effect = store.Effect(decision)!;
        Assert.Equal(StudioChangeEffectStates.Closed, effect.State);
        Assert.Contains(StudioChangeWatch.WindowClosedEvent, store.WatchEvents(decision));
        Assert.DoesNotContain(store.Read(decision)!.Timeline, step => step.Verdict is not null);

        await organisation.WakeAsync(default);
        var verdict = Assert.Single(store.Read(decision)!.Timeline, step => step.Verdict is not null).Verdict!;
        Assert.Equal((watch.TeamId, effect.Outcome), (verdict.Team, verdict.Outcome));
        Assert.Equal(expected.Figures.Select(figure => figure.Figure), verdict.Comparison.Select(item => item.Figure));
        Assert.All(verdict.Comparison, item => Assert.Equal(
            effect.Figures.Single(figure => figure.Figure == item.Figure).Movement, item.Movement));
        Assert.Equal(effect.Overlaps.Count, verdict.AlsoChanged.Count);
        Assert.Contains(verdict.Recommendation, new[] { StudioChangeRecommendations.Keep, StudioChangeRecommendations.WatchLonger });
        Assert.Null(verdict.RevertProposalId);
        Assert.Empty(store.RevertProposals());
        await organisation.WakeAsync(default);
        Assert.Single(store.Read(decision)!.Timeline, step => step.Verdict is not null);

        // The magazine section "Changes and effects" carries the verdict.
        var story = Assert.Single(store.TeamChangeStories(watch.Workspace, changed.AddDays(-1), changed.AddDays(20),
            _ => true), entry => entry.Id == decision);
        Assert.Equal(verdict.Recommendation, story.Verdict?.Recommendation);
        Assert.Contains("Organisation verdict:", story.Summary(), StringComparison.Ordinal);

        // The monthly report of March has the section "Changes this month".
        _clock.SetUtcNow(new DateTimeOffset(new DateTime(2027, 4, 2, 9, 0, 0, DateTimeKind.Utc)));
        await organisation.WakeAsync(default);
        var march = Assert.Single(services.GetRequiredService<TeamArchiveStore>().Assessments(watch.TeamId),
            assessment => assessment.Month == "2027-03");
        var changes = march.Changes!;
        Assert.Equal(1, changes.Total);
        Assert.Equal([(StudioVersionKinds.TeamMember, 1)], changes.Kinds.Select(kind => (kind.Id, kind.Count)));
        Assert.Equal([(effect.Outcome!, 1)], changes.Outcomes.Select(outcome => (outcome.Id, outcome.Count)));
        Assert.Empty(changes.OpenReverts);
        Assert.NotNull(changes.Notes);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_worse_outcome_opens_a_revert_decision_for_the_actor_and_the_department_cannot_revert_itself()
    {
        using var factory = BuildFactory(configureServices: WithoutOrganisationWorker);
        var watch = await ChangeWatchTeam(factory);
        var services = factory.Services;
        var store = services.GetRequiredService<StudioDecisionStore>();
        var organisation = services.GetRequiredService<OrganisationDepartment>();
        // The department's session needs its standing grant, which lives seven days: this test stays near the hire.
        var changed = _clock.GetUtcNow().UtcDateTime.AddHours(1);
        store.KeepVersion(StudioVersionKinds.TeamMember, watch.Member, "settings-2", changed, """{"model":"b"}""",
            actor: StudioChangeActor.From("human:owner", "Cheaper model"));
        var decision = Assert.Single(store.ChangeHistory(StudioVersionKinds.TeamMember, watch.Member)).DecisionId;

        // The window closed worse: owner overrides rose beyond their weekly variation. The stored
        // effect stands for the measurement of AGT-4978; the department's next run reads it.
        var closedAt = changed.AddDays(14);
        Assert.True(store.KeepEffect(new StudioChangeEffect(decision, changed,
            new("member", StudioVersionKinds.TeamMember, watch.Member, [], [watch.Member]),
            new(changed.AddDays(-14), changed, 22), new(changed, closedAt, 21), StudioChangeEffectStates.Closed,
            StudioChangeOutcomes.Worse, "Owner overrides rose.",
            [new(MemberFigures.Overrides, "Owner overrides", "per 100 decisions", true, 5, 20, 30, 20, [4, 6], 2,
                StudioEffectMovements.Worse)], [], closedAt)));
        _clock.SetUtcNow(new DateTimeOffset(changed.AddHours(1)));
        await organisation.WakeAsync(default);

        var verdict = Assert.Single(store.Read(decision)!.Timeline, step => step.Verdict is not null).Verdict!;
        Assert.Equal((StudioChangeOutcomes.Worse, StudioChangeRecommendations.Revert), (verdict.Outcome, verdict.Recommendation));
        Assert.Contains(verdict.Comparison, item => item.Figure == MemberFigures.Overrides && item.Result == "missed");
        var proposalId = verdict.RevertProposalId!;
        var proposal = store.Read(proposalId)!;
        Assert.Equal(StudioDecisionStatuses.Open, proposal.Status);
        var revert = proposal.Timeline[0].RevertProposal!;
        var restore = store.ChangeHistory(StudioVersionKinds.TeamMember, watch.Member)[0].Change!.BeforeVersion;
        Assert.NotNull(restore);
        Assert.Equal((decision, StudioChangeActorKinds.Owner, "human:owner", StudioRevertActions.RestoreVersion, restore),
            (revert.ChangeDecisionId, revert.AddresseeKind, revert.Addressee, revert.Action, revert.RestoreVersion));
        Assert.Equal([MemberFigures.Overrides], revert.Figures.Select(figure => figure.Figure));
        Assert.Equal(["revert", "keep"], proposal.Options.Select(option => option.Id));
        // A repeated run writes neither a second verdict nor a second proposal.
        await organisation.WakeAsync(default);
        Assert.Single(store.RevertProposals());
        Assert.Single(store.Read(decision)!.Timeline, step => step.Verdict is not null);

        // The Decision Desk pins the open proposal.
        using (var owner = await OwnerClientAsync(factory))
        {
            var entries = await owner.GetFromJsonAsync<JsonElement>("/api/decision-records/team-changes");
            var pinned = Assert.Single(entries.EnumerateArray(), entry => entry.GetProperty("id").GetString() == proposalId);
            Assert.True(pinned.GetProperty("pinned").GetBoolean());
            Assert.Equal(StudioChangeWatch.RevertProposalKind, pinned.GetProperty("kind").GetString());
        }

        // The department's own session is refused; the proposal stays open.
        var security = services.GetRequiredService<AccessSecurityStore>();
        var session = security.MintTeamMemberOccurrenceSession(watch.Workspace, watch.Organisation, "organisation-revert");
        using (var department = BearerClient(factory, session.Secret, "organisation-revert"))
        using (var refused = await department.PostAsJsonAsync($"/api/decision-records/{proposalId}/revert",
            new { choice = "revert", reason = "Reverting myself." }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("revert-not-addressee", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        Assert.Equal(StudioDecisionStatuses.Open, store.Read(proposalId)!.Status);
        Assert.True(store.IsCurrentVersion(StudioVersionKinds.TeamMember, watch.Member, "settings-2"));

        // The monthly report lists the open proposal.
        var month = new DateTime(changed.Year, changed.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        _clock.SetUtcNow(new DateTimeOffset(month.AddMonths(1).AddDays(1)));
        await organisation.WakeAsync(default);
        var assessed = Assert.Single(services.GetRequiredService<TeamArchiveStore>().Assessments(watch.TeamId),
            assessment => assessment.Month == month.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(proposalId, Assert.Single(assessed.Changes!.OpenReverts).DecisionId);

        using var client = await OwnerClientAsync(factory);
        // The generic override does not answer a proposal.
        using (var overridden = await client.PostAsJsonAsync($"/api/decision-records/{proposalId}/override",
            new { expectedSteps = 1, choice = "revert", reason = "Revert." }))
            Assert.Equal(HttpStatusCode.BadRequest, overridden.StatusCode);
        // Reverting another kind needs the earlier version current again first.
        using (var early = await client.PostAsJsonAsync($"/api/decision-records/{proposalId}/revert", new { choice = "revert" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
            Assert.Contains("revert-restore-first", await early.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        store.KeepVersion(StudioVersionKinds.TeamMember, watch.Member, restore!, _clock.GetUtcNow().UtcDateTime, null,
            actor: StudioChangeActor.From("human:owner", "Back to the earlier model"), current: true);
        var decided = (await ReadOk<StudioDecisionRecord>(client.PostAsJsonAsync($"/api/decision-records/{proposalId}/revert",
            new { choice = "revert", reason = "Overrides rose." }), EffectJson))!;
        Assert.Equal((StudioDecisionStatuses.Decided, "revert"), (decided.Status, decided.Choice));
        Assert.Equal("owner", decided.Timeline[^1].Deciders[0].Kind);
        using (var again = await client.PostAsJsonAsync($"/api/decision-records/{proposalId}/revert", new { choice = "keep" }))
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected sealed record ChangeWatchFixture(string Workspace, string TeamId, string Member, string Organisation);

    /// <summary>A project team of one quality lead and the Organisation department; the hire kept the lead's first settings.</summary>
    private protected async Task<ChangeWatchFixture> ChangeWatchTeam(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory)
    {
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        using var seeding = await OwnerClientAsync(factory);
        var collection = $"/api/workspaces/{workspace}/team-members/instances";
        var quality = await CreateNoteTeamMember(seeding, collection, new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var organisation = await CreateNoteTeamMember(seeding, collection,
            new(OrganisationDepartment.RoleId, new(TeamMemberPlaces.Project, project.Id)));
        var data = services.GetRequiredService<StudioDataRepository>();
        var scope = new TeamScope(workspace, project.Id);
        data.Read(scope.Path);
        WriteDataByHand(data.Root, scope.Path, JsonSerializer.Serialize(
            new TeamDefinition(1, [quality.InstanceId!, organisation.InstanceId!], [], []), TeamDefinition.Json));
        services.GetRequiredService<StudioVersionCapture>().KeepDataSnapshot();
        return new(workspace, StudioVersionIdentity.TeamId(scope), quality.InstanceId!, organisation.InstanceId!);
    }
}
