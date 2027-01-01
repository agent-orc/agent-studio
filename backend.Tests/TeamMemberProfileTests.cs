using AgentStudio.DecisionRecords;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: The profile and schedule both receive the fixed fixture time.
public sealed class TeamMemberProfileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "member-profile-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Now = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Profile_projects_log_notes_decisions_model_context_costs_and_names()
    {
        var member = Member();
        var runs = new[] { Now.AddDays(-9), Now.AddDays(-8), Now.AddDays(-1) };
        var first = new StudioDecisionSource("card", "card:AGT-10", "v2", 28);
        TeamMemberLogEntryV1 Event(int sequence, string kind, int run, string? model = null) =>
            new(1, member.InstanceId!, sequence, null,
                new(kind, runs[run], $"run-{run}", [], [], [], [], [], model, "completed", 0, 0, 0, 0)
                {
                    ReadSources = run == 2 && kind == "run-start" ? [first] : null,
                    OmittedSources = run == 2 && kind == "run-start" ? ["card:AGT-11"] : null,
                    ThinkingLevel = model is null ? null : "medium",
                }, "");
        var log = new[] { Event(1, "run-start", 0), Event(2, "run-end", 0, "model-a"), Event(3, "run-start", 1),
            Event(4, "run-end", 1, "model-a"), Event(5, "run-start", 2), Event(6, "run-end", 2, "model-b") };
        TeamMemberDecisionV1 Item(string id, DateTime at, string outcome) =>
            new(id, member.InstanceId!, "proposal", id, "Proposal", [], at, outcome,
                new(outcome, "Owner reviewed the result.", "owner", at), DecisionId: "DEC-" + id);
        var items = new[] { Item("one", runs[0], "accepted"), Item("two", runs[2], "changed") };
        var decisions = items.Select((item, index) => new StudioDecisionRecord(item.DecisionId!, null, item.Title, [],
            new(), [], [new("team-member-recommendation", item.CreatedAtUtc, StudioDecisionStatuses.Open, null, null,
                [new StudioDecisionDecider("team-member", member.InstanceId!, "recommend", item.CreatedAtUtc)
                { Model = index == 0 ? "model-a" : "model-b", ThinkingLevel = "medium" }])])).ToArray();
        TeamMemberOccurrenceReceipt Charge(int run, double usd) =>
            new($"run-{run}", "main", member.TeamMemberId, member.RoleId!, "1", runs[run], runs[run],
                TeamMemberOccurrenceStates.Completed, null, [], null) { CostUsd = usd, FinishedAtUtc = runs[run] };

        var profile = TeamMemberProfile.Build(member, log,
            [new("N-1", "lesson", "owner", DateOnly.FromDateTime(runs[2]), null, [], "Use the receipt."),
             new("N-2", "observation", "owner", DateOnly.FromDateTime(runs[0]), null, [], "The reports improved.")],
            items, decisions, [Charge(0, .04), Charge(1, .06), Charge(2, .08)], new(5000, 5, 800, 1), Now, null);

        Assert.Equal((member.ActivatedAt, 3, 2), (profile.MemberSinceUtc, profile.Runs, profile.ActiveDays));
        Assert.Equal((2, 1), (profile.Notes, profile.Lessons));
        Assert.Equal(new ProfileDecisions(2, 1, 1, 50), profile.Decisions);
        Assert.Equal((1, 100d, .10), (profile.Weeks[^2].Notes, profile.Weeks[^2].AcceptancePercent, profile.Weeks[^2].PricedUsd));
        Assert.Equal((1, 0d, .08), (profile.Weeks[^1].Notes, profile.Weeks[^1].AcceptancePercent, profile.Weeks[^1].PricedUsd));
        Assert.Equal([("model-b", 1), ("model-a", 1)], profile.Models.Select(model => (model.Model, model.Decisions)));
        Assert.Equal(first, Assert.Single(profile.LastContext!.Sources));
        Assert.Equal(["card:AGT-11"], profile.LastContext.Omitted);
        Assert.Equal(.06, profile.Costs.AverageSessionUsd!.Value, precision: 8);
        Assert.Equal(new ProfileCosts(.08, .06, .08, 0, 800, 5000), profile.Costs with { AverageSessionUsd = .06 });
        Assert.Collection(profile.Names,
            row => Assert.Equal(("Quinn", "@quinn-agt", (DateTime?)null, "renamer"), (row.Name, row.Handle, row.ToUtc, row.Actor)),
            row => Assert.Equal(("River", "@river-agt", (DateTime?)Now.AddDays(-2), "owner"), (row.Name, row.Handle, row.ToUtc, row.Actor)));
    }

    [Fact]
    public void Non_deciding_runs_persist_context_and_one_model_change_across_restart()
    {
        var member = Member();
        var scheduling = new TeamMemberSchedulingService(_root);
        var source = StudioDecisionSource.CaptureContext("card", "card:AGT-10", new { Summary = "Review approved findings." });
        var open = new TeamMemberAdmissionFacts("ok", true, ["runner"], true);
        for (var index = 0; index < 3; index++)
        {
            var at = Now.AddDays(index - 3);
            var (model, level) = index == 0 ? ("model-a", "low") : ("model-b", "medium");
            var admitted = Assert.Single(scheduling.Sweep("main", at, null, [member],
                new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(), _ => open),
                row => row.State == TeamMemberOccurrenceStates.Admitted);
            var run = scheduling.Claim("main", admitted.Key, admitted.HostId!, at, "digest", model,
                thinkingLevel: level, readSources: [source], omittedSources: ["card:AGT-11"])!;
            Assert.NotNull(scheduling.Finish("main", run.Key, run.HostId!, run.ClaimToken!, true, null,
                10, 4, null, actualModel: model, finishedAt: at.AddMinutes(1)));
            Assert.Null(scheduling.Finish("main", run.Key, run.HostId!, run.ClaimToken!, true, null,
                10, 4, null, actualModel: model, finishedAt: at.AddMinutes(2)));
        }
        scheduling = new TeamMemberSchedulingService(_root);
        var (log, ledger) = scheduling.ProfileRecords("main", member);
        Assert.True(scheduling.VerifyLog("main", member.InstanceId!).Valid);
        var change = Assert.Single(log, row => row.Event.Kind == "model-change").Event;
        Assert.Equal(("model-b", "medium"), (change.Model, change.ThinkingLevel));
        var starts = log.Where(row => row.Event.Kind == "run-start").ToArray();
        Assert.Equal(3, starts.Length);
        Assert.All(starts, row =>
        {
            Assert.True(Assert.Single(row.Event.ReadSources!).TokenCount > 0);
            Assert.Equal(["card:AGT-11"], row.Event.OmittedSources);
            Assert.Empty(row.Event.OutputIds);
        });
        var profile = TeamMemberProfile.Build(member, log, [], [], [], ledger, null, Now, null);
        Assert.Equal(["model-b", "model-a"], profile.Models.Select(model => model.Model));
    }

    private static TeamMemberActivationV1 Member()
    {
        var descriptor = new TeamMemberCatalogue().Find("operations-warden")!.Descriptor;
        var since = Now.AddDays(-20);
        return new(descriptor.Id, TeamMemberSources.Catalogue, TeamMemberStates.Active, 1, descriptor.Revision,
            TeamMemberDescriptorDigest.Compute(descriptor), descriptor, new(null, null, null), descriptor.Attributes,
            descriptor.Budget, descriptor.Scope, descriptor.Operations, since, "owner", since, null, null,
            [new(since, "owner", "activate", TeamMemberStates.Active, 1, descriptor.Revision, "", null),
             new(Now.AddDays(-8).AddHours(-1), "owner", "pause", TeamMemberStates.Paused, 1, descriptor.Revision, "", null),
             new(Now.AddDays(-7), "owner", "resume", TeamMemberStates.Active, 1, descriptor.Revision, "", null)])
        {
            InstanceId = TeamMemberActivationStore.InstanceKey("main", descriptor.Id), RoleId = descriptor.Id, Name = "Quinn", Handle = "@quinn-agt",
            NameHistory = [new(Now.AddDays(-2), "renamer", "rename", "River", "Quinn", "@river-agt", "@quinn-agt",
                null, TeamMemberStates.Active, 1, descriptor.Revision, "")],
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
