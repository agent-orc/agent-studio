using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the host runs on the class's fake clock (_clock), which each test moves past its change.

/// <summary>AGT-4978: the effect of a watched change over the runs and change records the Studio keeps.</summary>
public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Two_changes_on_one_team_member_inside_one_window_are_not_attributable()
    {
        using var factory = BuildFactory(configureServices: WithoutOrganisationWorker);
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var changed = new DateTime(2027, 2, 1, 10, 0, 0, DateTimeKind.Utc);
        const string member = "prs_effect_overlap";
        var owner = StudioChangeActor.From("human:owner", "Cheaper model");
        store.KeepVersion(StudioVersionKinds.TeamMember, member, "settings-1", changed.AddDays(-30), """{"model":"a"}""");
        store.KeepVersion(StudioVersionKinds.TeamMember, member, "settings-2", changed, """{"model":"b"}""", actor: owner);
        store.KeepVersion(StudioVersionKinds.TeamMember, member, "settings-3", changed.AddDays(3), """{"model":"c"}""", actor: owner);
        // A change of another team member in the same days shares no area.
        store.KeepVersion(StudioVersionKinds.TeamMember, "prs_effect_other", "settings-1", changed.AddDays(-30), """{"model":"a"}""");
        store.KeepVersion(StudioVersionKinds.TeamMember, "prs_effect_other", "settings-2", changed.AddDays(1), """{"model":"b"}""", actor: owner);
        var history = store.ChangeHistory(StudioVersionKinds.TeamMember, member);
        Assert.Equal(2, history.Count);
        var (second, first) = (history[0].DecisionId, history[1].DecisionId);
        var other = Assert.Single(store.ChangeHistory(StudioVersionKinds.TeamMember, "prs_effect_other")).DecisionId;

        _clock.SetUtcNow(new DateTimeOffset(changed.AddDays(5)));
        using var client = await OwnerClientAsync(factory);
        var effect = (await ReadOk<StudioChangeEffect>(client.PostAsync($"/api/decision-records/{first}/effect", null), EffectJson))!;

        Assert.Equal(StudioChangeOutcomes.NotAttributable, effect.Outcome);
        Assert.Equal(StudioChangeEffectStates.Measuring, effect.State);
        Assert.Equal("member", effect.Area.Level);
        Assert.Equal([member], effect.Area.TeamMemberIds);
        Assert.Equal([(other, false), (second, true)],
            effect.Overlaps.Select(overlap => (overlap.DecisionId!, overlap.SameArea)));
        Assert.Equal(MemberFigures.All.Select(figure => figure.Id), effect.Figures.Select(figure => figure.Figure));

        // The later change has the first one in its before-window; the outcome is kept on the record.
        var later = (await ReadOk<StudioChangeEffect>(client.PostAsync($"/api/decision-records/{second}/effect", null), EffectJson))!;
        Assert.Equal(StudioChangeOutcomes.NotAttributable, later.Outcome);
        // GET returns what was measured and stored.
        var stored = (await ReadOk<StudioChangeEffect>(client.GetAsync($"/api/decision-records/{first}/effect"), EffectJson))!;
        Assert.Equal((effect.Outcome, effect.ComputedAtUtc), (stored.Outcome, stored.ComputedAtUtc));
        Assert.Equal(StudioChangeOutcomes.NotAttributable, store.Effect(first)!.Outcome);
        var entry = Assert.Single(store.ChangeHistory(StudioVersionKinds.TeamMember, member), row => row.DecisionId == first);
        Assert.Equal(StudioChangeOutcomes.NotAttributable, entry.Effect?.Outcome);

        // GET never measures: the other member's change has no stored effect yet.
        using var unmeasured = await client.GetAsync($"/api/decision-records/{other}/effect");
        Assert.Equal(HttpStatusCode.NotFound, unmeasured.StatusCode);
        Assert.Contains("change-effect-not-measured", await unmeasured.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        // A decision record that is no change has no effect.
        using var missing = await client.GetAsync("/api/decision-records/DEC-INST-999/effect");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_window_with_14_days_and_8_runs_stays_open_and_is_still_measuring_after_60_days()
    {
        using var factory = BuildFactory(configureServices: WithoutOrganisationWorker);
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        var seeding = await OwnerClientAsync(factory);
        var collection = $"/api/workspaces/{workspace}/team-members/instances";
        var quality = await CreateNoteTeamMember(seeding, collection, new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var organisation = await CreateNoteTeamMember(seeding, collection,
            new(OrganisationDepartment.RoleId, new(TeamMemberPlaces.Project, project.Id)));
        seeding.Dispose();
        var member = quality.InstanceId!;
        var data = services.GetRequiredService<StudioDataRepository>();
        var scope = new TeamScope(workspace, project.Id);
        data.Read(scope.Path);
        WriteDataByHand(data.Root, scope.Path, JsonSerializer.Serialize(
            new TeamDefinition(1, [member, organisation.InstanceId!], [], []), TeamDefinition.Json));
        services.GetRequiredService<StudioVersionCapture>().KeepDataSnapshot();

        var store = services.GetRequiredService<StudioDecisionStore>();
        var changed = new DateTime(2027, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        // The hire kept the member's first settings version; this save is its first change.
        store.KeepVersion(StudioVersionKinds.TeamMember, member, "settings-2", changed, """{"model":"b"}""",
            actor: StudioChangeActor.From("human:owner"));
        var decision = Assert.Single(store.ChangeHistory(StudioVersionKinds.TeamMember, member)).DecisionId;
        for (var run = 0; run < 8; run++)
            store.StartRun(StudioRunIds.TeamMember(workspace, $"effect-open-{run}"),
                [StudioVersionIdentity.TeamMember(member, 2)], changed.AddDays(run + 1));
        var effects = services.GetRequiredService<ChangeEffectService>();

        // Fourteen days have passed, but only eight affected runs happened: the window stays open.
        _clock.SetUtcNow(new DateTimeOffset(changed.AddDays(15)));
        using (var client = await OwnerClientAsync(factory))
        {
            var open = (await ReadOk<StudioChangeEffect>(client.PostAsync($"/api/decision-records/{decision}/effect", null), EffectJson))!;
            Assert.Equal((StudioChangeEffectStates.Measuring, (string?)null, 8), (open.State, open.Outcome, open.After.Runs));
            Assert.Equal("Measuring until 20 affected runs (8 so far).", open.Reason);
        }

        // Sixty days later it has not closed early; the Organisation department lists it as still measuring.
        _clock.SetUtcNow(new DateTimeOffset(changed.AddDays(61)));
        Assert.True(await effects.RefreshAsync(default) >= 1);
        var late = store.Effect(decision)!;
        Assert.Equal((StudioChangeEffectStates.StillMeasuring, (string?)null), (late.State, late.Outcome));
        Assert.Equal(StudioChangeEffectStates.StillMeasuring, store.EffectSummaries()[decision].State);

        Assert.Equal(1, await services.GetRequiredService<OrganisationDepartment>().WakeAsync(default));
        var assessment = Assert.Single(services.GetRequiredService<TeamArchiveStore>().Assessments(workspace + ":" + project.Id));
        var listed = Assert.Single(assessment.StillMeasuring);
        Assert.Equal((decision, 8), (listed.DecisionId, listed.AfterRuns));
        var report = Assert.Single(services.GetRequiredService<TeamMemberReportStore>().List(workspace),
            row => row.InstanceId == organisation.InstanceId);
        Assert.Contains(report.OpenItems, item => item.ItemId == "still-measuring:" + decision);
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected static readonly JsonSerializerOptions EffectJson = new(JsonSerializerDefaults.Web);
}
