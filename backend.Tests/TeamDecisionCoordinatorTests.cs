using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-4982: decision rights, blind parallel second opinion, dispute decider and replay.</summary>
public sealed class TeamDecisionCoordinatorTests : IDisposable
{
    private const string Member = "prs_first";
    private const string Giver = "prs_giver";
    private const string Decider = "prs_decider";
    private const string Lead = "prs_lead";
    private const string Revision = "rev-1";
    private static readonly string[] Outcomes = ["release", "keep"];

    private readonly string _root = Directory.CreateTempSubdirectory("team-decisions-").FullName;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero));
    private readonly StudioDecisionStore _store;
    private readonly TeamDecisionCoordinator _coordinator;

    public TeamDecisionCoordinatorTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
        }).Build();
        _store = new StudioDecisionStore(config, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
        // Plans are supplied by each test; the team file reader is not consulted.
        _coordinator = new TeamDecisionCoordinator(_store, null!, _clock);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Second_opinion_starts_after_the_rating_before_the_first_verdict_and_never_sees_it()
    {
        var runner = new FakeRunner();
        runner.Rate(Member, "sensitive");
        var firstVerdict = runner.Hold(Member);
        runner.Answer(Giver, "release", "The giver's own reading.");
        var id = Create();

        var decision = Decide(id, Plan(TeamDecisionRight.Alone, giver: Giver), runner);
        var giverInput = await runner.Started(Giver).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(firstVerdict.Task.IsCompleted);
        Assert.Equal("second-opinion", giverInput.Role);
        Assert.Empty(giverInput.Verdicts);
        Assert.DoesNotContain(_store.Read(id)!.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.First);

        firstVerdict.SetResult(Verdict(Member, "release", "The first member's hidden reason."));
        var result = await decision;

        Assert.DoesNotContain("hidden reason", JsonSerializer.Serialize(giverInput));
        Assert.Equal((TeamDecisionOutcomes.Decided, "release", Member), (result.Status, result.Outcome, result.DecidedBy));
        var record = _store.Read(id)!;
        Assert.Equal(new[] { "team-start", "team-second-opinion", "team-first", "team-comparison", "team-outcome" }
            .Order(StringComparer.Ordinal), record.Timeline.Skip(1).Select(step => step.Kind).Order(StringComparer.Ordinal));
        Assert.Equal("agree", Single(record, TeamDecisionCoordinator.Comparison).TeamDecision!.Comparison);
        Assert.Equal(2, record.Deciders.Count(decider => decider.Kind == "team-member"));
        Assert.Equal("sensitive", Single(record, TeamDecisionCoordinator.First).Sensitivity);
        Assert.Equal(StudioDecisionStatuses.Decided, record.Status);
    }

    [Fact]
    public async Task Alone_without_sensitivity_records_one_verdict_and_never_asks_the_giver()
    {
        var runner = new FakeRunner();
        runner.Answer(Member, "keep", "Nothing sensitive.", "not-sensitive");
        var id = Create();

        var result = await Decide(id, Plan(TeamDecisionRight.Alone, giver: Giver), runner);

        Assert.Equal(("keep", Member), (result.Outcome, result.DecidedBy));
        Assert.Equal([Member], runner.Calls);
        var record = _store.Read(id)!;
        Assert.Single(record.Timeline, step => step.Deciders.Count > 0);
        Assert.DoesNotContain(record.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.Comparison);
    }

    [Fact]
    public async Task Alone_and_sensitive_without_a_giver_says_there_is_no_second_opinion()
    {
        var runner = new FakeRunner();
        runner.Answer(Member, "release", "Sensitive but alone.");
        var id = Create();

        var result = await Decide(id, Plan(TeamDecisionRight.Alone), runner);

        Assert.Equal("release", result.Outcome);
        Assert.Equal("No second opinion in the team.", Single(_store.Read(id)!, TeamDecisionCoordinator.NoSecondOpinion).Reasons);
    }

    [Fact]
    public async Task A_split_under_with_second_opinion_is_decided_by_the_named_dispute_decider()
    {
        var runner = new FakeRunner();
        runner.Answer(Member, "release", "Release it.", "not-sensitive");
        runner.Answer(Giver, "keep", "Keep it.");
        runner.Answer(Decider, "keep", "The giver's finding stands.");
        var id = Create();

        var result = await Decide(id, Plan(TeamDecisionRight.WithSecondOpinion, giver: Giver, dispute: Decider,
            escalation: [Lead]), runner);

        Assert.Equal((TeamDecisionOutcomes.Decided, "keep", Decider), (result.Status, result.Outcome, result.DecidedBy));
        var disputeInput = await runner.Started(Decider);
        Assert.Equal(["release", "keep"], disputeInput.Verdicts.Select(verdict => verdict.Outcome));
        Assert.Equal(["Release it.", "Keep it."], disputeInput.Verdicts.Select(verdict => verdict.Reason));
        Assert.DoesNotContain(Lead, runner.Calls);
        var record = _store.Read(id)!;
        Assert.Equal("split", Single(record, TeamDecisionCoordinator.Comparison).TeamDecision!.Comparison);
        Assert.Equal(Decider, Assert.Single(Single(record, TeamDecisionCoordinator.Dispute).Deciders).Identity);
        Assert.Equal("keep", record.Choice);
    }

    [Fact]
    public async Task A_split_without_a_usable_dispute_decider_escalates_along_escalates_to_up_to_the_owner()
    {
        var runner = new FakeRunner();
        runner.Answer(Member, "release", "Release it.", "not-sensitive");
        runner.Answer(Giver, "keep", "Keep it.");
        var id = Create();

        // The named dispute decider is one of the two, and the only escalation member is the giver.
        var result = await Decide(id, Plan(TeamDecisionRight.WithSecondOpinion, giver: Giver, dispute: Giver,
            escalation: [Giver]), runner);

        Assert.Equal(TeamDecisionOutcomes.Owner, result.Status);
        Assert.Equal([Member, Giver], runner.Calls.Order(StringComparer.Ordinal));
        var record = _store.Read(id)!;
        Assert.Equal(StudioDecisionStatuses.Open, record.Status);
        Assert.Contains("owner", record.Reasons);

        var escalated = Create("escalated");
        runner.Answer(Lead, "keep", "The lead settles it.");
        var settled = await Decide(escalated, Plan(TeamDecisionRight.WithSecondOpinion, giver: Giver,
            escalation: [Lead]), runner);
        Assert.Equal(("keep", Lead), (settled.Outcome, settled.DecidedBy));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Required_agreement_leaves_a_split_or_unavailable_opinion_with_the_owner(bool unavailable)
    {
        var runner = new FakeRunner();
        runner.Answer(Member, "release", "Release it.", "not-sensitive");
        if (unavailable) runner.Fail(Giver, new InvalidOperationException("No model response."));
        else runner.Answer(Giver, "keep", "Keep it.");
        var id = Create();

        var result = await Decide(id, Plan(TeamDecisionRight.WithSecondOpinion, giver: Giver, dispute: Decider,
            escalation: [Lead]) with { RequireAgreement = true }, runner,
            effect: _ => throw new InvalidOperationException("A single or split verdict cannot apply an effect."));

        Assert.Equal(TeamDecisionOutcomes.Owner, result.Status);
        Assert.Equal([Member, Giver], runner.Calls.Order(StringComparer.Ordinal));
        var record = _store.Read(id)!;
        Assert.Equal(StudioDecisionStatuses.Open, record.Status);
        Assert.Null(record.Choice);
        Assert.Contains("owner", record.Reasons);
    }

    [Fact]
    public async Task A_retried_decision_stays_open_and_a_resumed_flow_that_used_its_attempts_asks_nobody()
    {
        var runner = new FakeRunner();
        runner.Answer(Member, "release", "Release it.");
        runner.Fail(Giver, new TeamVerdictMissingException("no quota", countsAsAttempt: false));
        var plan = Plan(TeamDecisionRight.WithSecondOpinion, giver: Giver, dispute: Decider) with { RequireAgreement = true };
        var id = Create();
        Task<TeamDecisionResult> Pass() => _coordinator.DecideAsync(
            Request(id) with { Retry = new(new Dictionary<string, string> { [Giver] = "Jordan" }) },
            () => (plan, "team-v1"), runner, () => Revision, null, CancellationToken.None);

        for (var pass = 0; pass < 4; pass++) Assert.Equal(TeamDecisionOutcomes.Waiting, (await Pass()).Status);
        var record = _store.Read(id)!;
        Assert.Equal("Jordan: no verdict yet, no quota", record.Reasons);
        Assert.Null(record.Choice);
        var since = _clock.GetUtcNow().UtcDateTime;

        _clock.Advance(TimeSpan.FromMinutes(5));
        runner.Fail(Giver, new HttpRequestException("The connection was refused."));
        Assert.Equal(TeamDecisionOutcomes.Waiting, (await Pass()).Status);
        Assert.Equal(TeamDecisionOutcomes.Waiting, (await Pass()).Status);
        var missing = Assert.Single(_store.Read(id)!.Timeline, step => step.TeamDecision?.Missing is not null).TeamDecision!.Missing!;
        Assert.Equal(new("The connection was refused", since.AddMinutes(5), 2), missing);
        Assert.Equal(TeamDecisionOutcomes.Owner, (await Pass()).Status);
        Assert.Equal(TeamDecisionOutcomes.Owner, (await Pass()).Status);
        Assert.Equal((1, 7), (runner.Calls.Count(call => call == Member), runner.Calls.Count(call => call == Giver)));
        Assert.Contains("No verdict from Jordan after 3 failed attempts", _store.Read(id)!.Reasons);
        Assert.DoesNotContain(Decider, runner.Calls);

        // The process stopped after the third failed attempt was saved and before the outcome was.
        var stopped = Create("stopped");
        var start = record.Timeline.Single(step => step.TeamDecision?.Role == TeamDecisionCoordinator.Start);
        _store.Append(stopped, $"team:{Revision}:start", start);
        var last = _store.Read(id)!.Timeline.Single(step => step.TeamDecision?.Missing is not null);
        _store.SaveTeamFlowStep(stopped, $"team:{Revision}:unavailable:second-opinion", last, [Giver]);
        var calls = runner.Calls.Count;
        id = stopped;
        Assert.Equal(TeamDecisionOutcomes.Owner, (await Pass()).Status);
        Assert.Equal(calls, runner.Calls.Count);
    }

    [Fact]
    public async Task Upward_only_proposes_and_the_reports_to_member_decides_with_the_proposal()
    {
        var runner = new FakeRunner();
        runner.Answer(Member, "release", "My proposal.");
        runner.Answer(Lead, "keep", "Not yet.");
        var id = Create();

        var result = await Decide(id, Plan(TeamDecisionRight.UpwardOnly, reportsTo: Lead), runner);

        Assert.Equal(("keep", Lead), (result.Outcome, result.DecidedBy));
        Assert.Equal("My proposal.", Assert.Single((await runner.Started(Lead)).Verdicts).Reason);
        var record = _store.Read(id)!;
        Assert.Equal(Member, Assert.Single(Single(record, TeamDecisionCoordinator.Proposal).Deciders).Identity);
        Assert.Equal(Lead, Assert.Single(Single(record, TeamDecisionCoordinator.Upward).Deciders).Identity);
    }

    [Fact]
    public async Task Upward_only_without_reports_to_follows_escalates_to_and_without_either_opens_an_owner_decision()
    {
        var runner = new FakeRunner();
        runner.Answer(Member, "release", "My proposal.");
        runner.Answer(Decider, "release", "Agreed from above.");
        var escalated = await Decide(Create(), Plan(TeamDecisionRight.UpwardOnly, escalation: [Decider]), runner);
        Assert.Equal(("release", Decider), (escalated.Outcome, escalated.DecidedBy));

        var id = Create("nobody-above");
        var result = await Decide(id, Plan(TeamDecisionRight.UpwardOnly), runner);
        Assert.Equal(TeamDecisionOutcomes.Owner, result.Status);
        var record = _store.Read(id)!;
        Assert.Single(record.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.Proposal);
        Assert.Equal(StudioDecisionStatuses.Open, record.Status);
    }

    [Fact]
    public async Task Owner_only_opens_an_owner_decision_without_a_member_verdict()
    {
        var runner = new FakeRunner();
        var id = Create();

        var result = await Decide(id, Plan(TeamDecisionRight.OwnerOnly, giver: Giver), runner);

        Assert.Equal(TeamDecisionOutcomes.Owner, result.Status);
        Assert.Empty(runner.Calls);
        var record = _store.Read(id)!;
        Assert.DoesNotContain(record.Deciders, decider => decider.Kind == "team-member");
        Assert.Equal(StudioDecisionStatuses.Open, record.Status);
        Assert.Equal("The team reserves this decision for the owner.", record.Reasons);
    }

    [Fact]
    public async Task An_unavailable_second_opinion_lets_the_first_verdict_through_and_records_the_check()
    {
        var runner = new FakeRunner();
        runner.Answer(Member, "release", "Release it.", "not-sensitive");
        runner.Fail(Giver, new HttpRequestException("The model endpoint refused the connection."));
        var id = Create();

        var result = await Decide(id, Plan(TeamDecisionRight.WithSecondOpinion, giver: Giver, dispute: Decider), runner);

        Assert.Equal(("release", Member), (result.Outcome, result.DecidedBy));
        var unavailable = Assert.Single(_store.Read(id)!.Timeline, step => step.TeamDecision?.UnavailableRole is not null);
        Assert.Equal(("second-opinion", Giver), (unavailable.TeamDecision!.UnavailableRole, unavailable.TeamDecision.MemberId));
        Assert.Contains("refused the connection", unavailable.Reasons);
        Assert.DoesNotContain(Decider, runner.Calls);
    }

    [Fact]
    public async Task A_late_missing_verdict_cannot_reopen_a_finished_flow()
    {
        var id = Create();
        var slow = new FakeRunner();
        var request = Request(id) with { Retry = new(new Dictionary<string, string> { [Member] = "Alex" }) };
        var late = _coordinator.DecideAsync(request, () => (Plan(TeamDecisionRight.Alone), "v1"),
            slow, () => Revision, null, CancellationToken.None);
        Assert.False(late.IsCompleted);

        var fast = new FakeRunner();
        fast.Answer(Member, "release", "Release it.", "not-sensitive");
        await Decide(id, Plan(TeamDecisionRight.Alone), fast);
        slow.Hold(Member).SetException(new HttpRequestException("Connection lost."));
        await late;

        var record = _store.Read(id)!;
        Assert.Equal("release", record.Choice);
        Assert.DoesNotContain(record.Timeline, step => step.TeamDecision?.Missing is not null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concurrent_replies_keep_only_the_first_terminal_step_for_a_revision(bool staleFirst)
    {
        var id = Create();
        var slow = new FakeRunner();
        var applied = 0;
        var current = Revision;
        var late = Decide(id, Plan(TeamDecisionRight.Alone), slow,
            revision: () => current, effect: _ => ++applied > 0);
        Assert.False(late.IsCompleted);
        var fast = new FakeRunner();
        fast.Answer(Member, "release", "Release it.", "not-sensitive");
        await Decide(id, Plan(TeamDecisionRight.Alone), fast,
            revision: () => staleFirst ? "rev-2" : Revision, effect: _ => ++applied > 0);
        if (!staleFirst) current = "rev-2";
        slow.Hold(Member).SetResult(Verdict(Member, "release", "Release it.", "not-sensitive"));
        await late;

        var final = Assert.Single(_store.Read(id)!.Timeline, step =>
            step.TeamDecision?.Role is TeamDecisionCoordinator.StaleRevision or TeamDecisionCoordinator.Outcome);
        Assert.Equal(staleFirst ? TeamDecisionCoordinator.StaleRevision : TeamDecisionCoordinator.Outcome, final.TeamDecision!.Role);
        Assert.Equal(staleFirst ? 0 : 1, applied);
    }

    [Fact]
    public async Task A_stale_target_revision_is_refused_at_start_and_before_the_effect()
    {
        var runner = new FakeRunner();
        runner.Answer(Member, "release", "Release it.", "not-sensitive");
        var unstarted = Create();
        var refused = await Decide(unstarted, Plan(TeamDecisionRight.Alone), runner, revision: () => "rev-2");
        Assert.Equal(TeamDecisionOutcomes.Refused, refused.Status);
        Assert.Empty(runner.Calls);
        Assert.Single(_store.Read(unstarted)!.Timeline);

        var id = Create("changed-during-decision");
        var current = Revision;
        var applied = 0;
        runner.OnVerdict = () => current = "rev-2";
        var stale = await Decide(id, Plan(TeamDecisionRight.Alone), runner, revision: () => current,
            effect: _ => ++applied > 0);

        Assert.Equal(TeamDecisionOutcomes.Refused, stale.Status);
        Assert.Equal(0, applied);
        Assert.Single(_store.Read(id)!.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.StaleRevision);
        Assert.DoesNotContain(_store.Read(id)!.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome);
    }

    [Fact]
    public async Task A_decision_keeps_the_rights_of_the_team_version_it_started_with()
    {
        var id = Create();
        using (var stop = new CancellationTokenSource())
        {
            var interrupted = new FakeRunner { OnStart = stop.Cancel };
            interrupted.Hold(Member);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _coordinator.DecideAsync(Request(id),
                () => (Plan(TeamDecisionRight.Alone), "team-v1"), interrupted, () => Revision, null, stop.Token));
        }

        // Team version 2 removes the right; the started decision still uses version 1.
        var runner = new FakeRunner();
        runner.Answer(Member, "keep", "Still mine.", "not-sensitive");
        var result = await _coordinator.DecideAsync(Request(id),
            () => throw new InvalidOperationException("A started decision must not read the team again."),
            runner, () => Revision, null, CancellationToken.None);

        Assert.Equal(("keep", Member), (result.Outcome, result.DecidedBy));
        var start = Single(_store.Read(id)!, TeamDecisionCoordinator.Start).TeamDecision!;
        Assert.Equal(("team-v1", TeamDecisionRight.Alone), (start.TeamVersion, start.Right));
        Assert.All(_store.Read(id)!.Timeline.Where(step => step.TeamDecision is not null),
            step => Assert.Equal("team-v1", step.TeamDecision!.TeamVersion));
    }

    [Fact]
    public async Task A_replay_reuses_recorded_steps_and_applies_the_effect_once()
    {
        var runner = new FakeRunner();
        runner.Answer(Member, "release", "Release it.", "not-sensitive");
        var id = Create();
        var applied = 0;
        bool Effect(TeamDecisionResult _) { applied++; return true; }

        var first = await Decide(id, Plan(TeamDecisionRight.Alone), runner, effect: Effect);
        var steps = _store.Read(id)!.Timeline.Count;
        var replay = await Decide(id, Plan(TeamDecisionRight.OwnerOnly), runner, effect: Effect);

        Assert.Equal((first.Status, first.Outcome), (replay.Status, replay.Outcome));
        Assert.Equal(1, applied);
        Assert.Equal([Member], runner.Calls);
        Assert.Equal(steps, _store.Read(id)!.Timeline.Count);
    }

    [Fact]
    public async Task Shadow_steps_are_advisory_and_leave_the_record_choice_alone()
    {
        var runner = new FakeRunner();
        runner.Answer(Member, "release", "Release it.", "not-sensitive");
        var id = Create();

        await _coordinator.DecideAsync(Request(id) with { Shadow = true }, () => (Plan(TeamDecisionRight.Alone), "v1"),
            runner, () => Revision, _ => throw new InvalidOperationException("Shadow applies no effect."), CancellationToken.None);

        var record = _store.Read(id)!;
        Assert.Equal(("open", (string?)null), (record.Status, record.Choice));
        Assert.All(record.Timeline.SelectMany(step => step.Deciders), decider => Assert.True(decider.Shadow));
        Assert.Equal("release", Single(record, TeamDecisionCoordinator.Outcome).Choice);
    }

    private string Create(string source = "team-decision") => _store.Create(source, null, "Release the hold?",
        [new("release", "Release"), new("keep", "Keep")], new(),
        new("held", _clock.GetUtcNow().UtcDateTime, StudioDecisionStatuses.Open, null, "Held for a decision.", []))!;

    private Task<TeamDecisionResult> Decide(string id, StudioTeamDecisionPlan plan, FakeRunner runner,
        Func<string?>? revision = null, Func<TeamDecisionResult, bool>? effect = null) =>
        _coordinator.DecideAsync(Request(id), () => (plan, "team-v1"), runner, revision ?? (() => Revision), effect,
            CancellationToken.None);

    private static TeamDecisionRequest Request(string id) => new(id, new("ws-default", "PROJ-1"), Member, "card.object",
        "AGT-100", Revision, Outcomes, new { brief = "The brief." }, Shadow: false);

    private static StudioTeamDecisionPlan Plan(string right, string? giver = null, string? dispute = null,
        string? reportsTo = null, string[]? escalation = null) =>
        new(Member, right, giver, dispute, reportsTo, [.. escalation ?? [], TeamDecisionRight.Owner], Outcomes);

    private static StudioDecisionStep Single(StudioDecisionRecord record, string role) =>
        Assert.Single(record.Timeline, step => step.TeamDecision?.Role == role);

    private static TeamMemberVerdict Verdict(string member, string outcome, string reason, string sensitivity = "sensitive") =>
        new(member, outcome, reason, sensitivity, "Rated by the member.");

    private sealed class FakeRunner : ITeamVerdictRunner
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<TeamVerdictInput>> _started = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<TeamMemberVerdict>> _verdicts = new();
        private readonly ConcurrentDictionary<string, string> _ratings = new();
        private readonly ConcurrentQueue<string> _calls = new();
        internal Action? OnStart { get; init; }
        internal Action? OnVerdict { get; set; }
        internal IReadOnlyList<string> Calls => [.. _calls];

        internal Task<TeamVerdictInput> Started(string member) => Source(member).Task;

        internal void Rate(string member, string rating) => _ratings[member] = rating;

        internal TaskCompletionSource<TeamMemberVerdict> Hold(string member) =>
            _verdicts.GetOrAdd(member, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        internal void Answer(string member, string outcome, string reason, string sensitivity = "sensitive") =>
            _verdicts[member] = Completed(Verdict(member, outcome, reason, sensitivity));

        internal void Fail(string member, Exception error)
        {
            var source = new TaskCompletionSource<TeamMemberVerdict>();
            source.SetException(error);
            _verdicts[member] = source;
        }

        public TeamVerdictRun Start(TeamVerdictInput input, CancellationToken ct)
        {
            _calls.Enqueue(input.MemberId);
            Source(input.MemberId).TrySetResult(input);
            OnStart?.Invoke();
            var verdict = VerdictAsync();
            return new(_ratings.TryGetValue(input.MemberId, out var early) ? Task.FromResult(early) : RatingAsync(), verdict);

            async Task<TeamMemberVerdict> VerdictAsync()
            {
                var answer = await Hold(input.MemberId).Task.WaitAsync(ct);
                OnVerdict?.Invoke();
                return answer;
            }

            async Task<string> RatingAsync() => (await verdict).Sensitivity;
        }

        private TaskCompletionSource<TeamVerdictInput> Source(string member) =>
            _started.GetOrAdd(member, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        private static TaskCompletionSource<TeamMemberVerdict> Completed(TeamMemberVerdict verdict)
        {
            var source = new TaskCompletionSource<TeamMemberVerdict>();
            source.SetResult(verdict);
            return source;
        }
    }
}
