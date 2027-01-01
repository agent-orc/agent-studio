using System.Collections.Concurrent;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>
/// One decision asked of a team member (AGT-4982). <c>Grounds</c> is opaque to the
/// coordinator and passed to every run; it never contains another member's verdict.
/// </summary>
internal sealed record TeamDecisionRequest(string DecisionId, TeamScope Team, string MemberId, string DecisionKind,
    string Target, string TargetRevision, IReadOnlyList<string> Outcomes, object? Grounds, bool Shadow)
{
    /// <summary>Set when a missing verdict keeps the decision open. Null records it as unavailable once.</summary>
    internal TeamVerdictRetry? Retry { get; init; }
}

/// <summary>
/// What one run receives. <c>Verdicts</c> is empty for the first member and the second-opinion
/// giver (blind, E12). A dispute decider receives both verdicts and an upward decider the proposal.
/// </summary>
internal sealed record TeamVerdictInput(string MemberId, string Role, TeamDecisionRequest Request,
    IReadOnlyList<TeamMemberVerdict> Verdicts);

/// <summary>A member's verdict. <c>Decider</c> optionally carries the run's model, read list and citations.</summary>
internal sealed record TeamMemberVerdict(string MemberId, string Outcome, string Reason, string Sensitivity,
    string? SensitivityReason = null, string? RequiredChange = null)
{
    internal const string Sensitive = "sensitive";
    internal StudioDecisionDecider? Decider { get; init; }
    internal string? RuleId { get; init; }
    internal bool IsSensitive => Sensitivity == Sensitive;
}

/// <summary>
/// A started run. <c>Sensitivity</c> completes when the member has rated the decision, which
/// can be before <c>Verdict</c>. A faulted task is a model or transport error (unavailable).
/// </summary>
internal sealed record TeamVerdictRun(Task<string> Sensitivity, Task<TeamMemberVerdict> Verdict);

internal interface ITeamVerdictRunner
{
    TeamVerdictRun Start(TeamVerdictInput input, CancellationToken ct);
}

internal static class TeamDecisionOutcomes
{
    internal const string Decided = "decided";
    internal const string Owner = "owner";
    internal const string Refused = "stale-revision";
    /// <summary>A required verdict is missing; the same decision can be asked again.</summary>
    internal const string Waiting = "waiting";
}

internal sealed record TeamDecisionResult(string Status, string? Outcome, string? DecidedBy, StudioDecisionStep? Final);

/// <summary>
/// Routes a team member's decision by the right its team file grants for that kind:
/// <c>alone</c>, <c>with-second-opinion</c>, <c>upward-only</c> or <c>owner-only</c>. The
/// plan is read once and stored on the start step, so a resumed decision keeps the team
/// version it started with (E33). Each step is written under a fixed operation key, so a
/// replay reuses recorded verdicts and applies nothing twice.
/// </summary>
public sealed partial class TeamDecisionCoordinator : ITeamChatDecisionCoordinator
{
    private readonly StudioDecisionStore records;
    private readonly TeamDefinitionReader teams;
    private readonly TimeProvider clock;
    private readonly Func<AgentStudio.Cli.DistributionRoundService>? rounds;

    /// <param name="rounds">The distribution rounds a <c>distribution.plan</c> applies to (AGT-5247).</param>
    internal TeamDecisionCoordinator(StudioDecisionStore records, TeamDefinitionReader teams, TimeProvider clock,
        Func<AgentStudio.Cli.DistributionRoundService>? rounds = null) =>
        (this.records, this.teams, this.clock, this.rounds) = (records, teams, clock, rounds);

    internal const string Start = "start";
    internal const string First = "first";
    internal const string SecondOpinion = "second-opinion";
    internal const string NoSecondOpinion = "no-second-opinion";
    internal const string Comparison = "comparison";
    internal const string Dispute = "dispute";
    internal const string Proposal = "proposal";
    internal const string Upward = "upward";
    internal const string Unavailable = "unavailable";
    internal const string Outcome = "outcome";
    internal const string StaleRevision = "stale-revision";

    /// <summary>Builds the pinned plan from a team resolution.</summary>
    internal static StudioTeamDecisionPlan Plan(TeamResolution resolution, IReadOnlyList<string> outcomes) =>
        new(resolution.MemberId, resolution.Right.Right, resolution.SecondOpinionGiver, resolution.DisputeDecider,
            resolution.ReportsTo, resolution.EscalationPath.Select(step => step.Id).ToArray(), outcomes,
            resolution.WorkspaceTeamVersion);

    /// <summary>Reads the member's right for the decision kind and its relations from the published team file.</summary>
    internal (StudioTeamDecisionPlan Plan, string? TeamVersion) ReadPlan(TeamDecisionRequest request)
    {
        var resolution = teams.Resolve(request.Team, request.MemberId, request.DecisionKind);
        return (Plan(resolution, request.Outcomes), resolution.TeamVersion);
    }

    internal (StudioTeamDecisionPlan Plan, string? TeamVersion) ReadHolderPlan(TeamScope? team, TeamDecisionRequest request)
    {
        var resolution = team is null ? null : teams.ResolveDecisionHolder(team, request.DecisionKind);
        return resolution is null
            ? (new(TeamDecisionRight.Owner, TeamDecisionRight.OwnerOnly, null, null, null,
                [TeamDecisionRight.Owner], request.Outcomes), null)
            : (Plan(resolution, request.Outcomes), resolution.TeamVersion);
    }

    /// <param name="plan">Reads the team version and rights. Called only when the decision has no start step yet.</param>
    /// <param name="currentRevision">Reads the target's current revision; checked at start and before the effect.</param>
    /// <param name="effect">Applies a member decision. Runs once, in the transaction that ends the flow. Never called in Shadow.</param>
    internal async Task<TeamDecisionResult> DecideAsync(TeamDecisionRequest request,
        Func<(StudioTeamDecisionPlan Plan, string? TeamVersion)> plan, ITeamVerdictRunner runner,
        Func<string?> currentRevision, Func<TeamDecisionResult, bool>? effect, CancellationToken ct)
    {
        var record = records.Read(request.DecisionId)
            ?? throw new SecurityOperationException(404, "decision-not-found", "The decision record is missing.");
        var flow = new Flow(this, request, record);
        if (flow.Finished is { } finished) return finished;
        if (!flow.Started && currentRevision() != request.TargetRevision)
            return new(TeamDecisionOutcomes.Refused, null, null, null);
        flow.Begin(plan);
        var result = flow.GivenUp ? (null, null) : await flow.RunAsync(runner, ct).ConfigureAwait(false);
        if (result.Verdict is null && flow.Waiting) return new(TeamDecisionOutcomes.Waiting, null, null, null);
        return flow.Finish(result, currentRevision, effect);
    }

    private sealed partial class Flow
    {
        private readonly TeamDecisionCoordinator _owner;
        private readonly TeamDecisionRequest _request;
        private readonly ConcurrentDictionary<string, StudioDecisionStep> _steps;
        private readonly Lock _writing = new();
        private StudioTeamDecisionPlan _plan = null!;
        private string? _teamVersion;

        internal Flow(TeamDecisionCoordinator owner, TeamDecisionRequest request, StudioDecisionRecord record)
        {
            _owner = owner;
            _request = request;
            _steps = new(record.Timeline.Where(step => step.TeamDecision?.Flow == request.TargetRevision)
                .GroupBy(step => step.TeamDecision!.Role)
                .Select(group => KeyValuePair.Create(group.Key, group.First())), StringComparer.Ordinal);
            if (_steps.TryGetValue(Start, out var start) && start.TeamDecision!.Plan is { } stored)
                (_plan, _teamVersion) = (stored, start.TeamDecision.TeamVersion);
        }

        internal bool Started => _steps.ContainsKey(Start);

        internal TeamDecisionResult? Finished => _steps.TryGetValue(Outcome, out var step)
            ? Result(step) : _steps.TryGetValue(StaleRevision, out var stale) ? Result(stale) : null;

        private static TeamDecisionResult Result(StudioDecisionStep step) => step.TeamDecision!.Role switch
        {
            StaleRevision => new(TeamDecisionOutcomes.Refused, null, null, step),
            _ when step.Choice is null => new(TeamDecisionOutcomes.Owner, null, null, step),
            _ => new(TeamDecisionOutcomes.Decided, step.Choice, step.TeamDecision.MemberId, step),
        };

        internal void Begin(Func<(StudioTeamDecisionPlan Plan, string? TeamVersion)> read)
        {
            if (Started) return;
            (_plan, _teamVersion) = read();
            var reasons = _plan.Note ?? $"The team grants '{_plan.Right}' for '{_request.DecisionKind}'"
                + (_teamVersion is null ? "." : $" in team version {_teamVersion}.");
            Write(Start, null, reasons, [], plan: _plan);
        }

        internal async Task<(TeamMemberVerdict? Verdict, string? Role)> RunAsync(ITeamVerdictRunner runner, CancellationToken ct)
        {
            switch (_plan.Right)
            {
                case TeamDecisionRight.Alone:
                case TeamDecisionRight.WithSecondOpinion:
                    return await SecondOpinionAsync(runner, ct).ConfigureAwait(false);
                case TeamDecisionRight.UpwardOnly:
                    var proposal = await VerdictAsync(runner, Proposal, _plan.MemberId, null, [], ct).ConfigureAwait(false);
                    if (proposal is null)
                        return (null, null);
                    var upward = _plan.ReportsTo is { } superior ? [superior]
                        : _plan.EscalationPath.Where(id => id != TeamDecisionRight.Owner).ToArray();
                    return await FirstAvailableAsync(runner, Upward, upward, [proposal], ct).ConfigureAwait(false);
                default:
                    return (null, null);
            }
        }

        private async Task<(TeamMemberVerdict?, string?)> SecondOpinionAsync(ITeamVerdictRunner runner, CancellationToken ct)
        {
            var member = _plan.MemberId;
            var giver = _plan.SecondOpinionGiver is { } named && named != member ? named : null;
            var always = _plan.Right == TeamDecisionRight.WithSecondOpinion;
            var firstRun = Pending(First) ? Begin(runner, First, member, [], ct) : null;
            Task<TeamMemberVerdict?>? second = null;
            if (always) second = Opinion();

            if (!always)
            {
                // E10/E12: the giver starts as soon as the member reports its rating, before its verdict.
                var rating = Recorded(First)?.Sensitivity
                    ?? (firstRun is null ? null : await Rating(firstRun).ConfigureAwait(false));
                if (rating == TeamMemberVerdict.Sensitive) second = Opinion();
            }

            var first = await VerdictAsync(runner, First, member, firstRun, [], ct).ConfigureAwait(false);
            if (!always && second is null && first?.IsSensitive == true) second = Opinion();
            var opinion = second is null ? null : await second.ConfigureAwait(false);
            if (first is null) return (null, null);
            if (opinion is null) return _plan.RequireAgreement ? (null, null) : (first, First);

            var agree = opinion.Outcome == first.Outcome;
            Write(Comparison, agree ? first.Outcome : null, agree
                ? $"First verdict and second opinion agree on '{first.Outcome}'."
                : $"First verdict '{first.Outcome}' and second opinion '{opinion.Outcome}' differ.", [],
                comparison: agree ? "agree" : "split");
            if (agree) return (first, First);
            if (_plan.RequireAgreement) return (null, null);

            var deciders = new List<string>();
            if (_plan.DisputeDecider is { } decider) deciders.Add(decider);
            deciders.AddRange(_plan.EscalationPath.Where(id => id != TeamDecisionRight.Owner));
            var eligible = deciders.Where(id => id != member && id != giver).Distinct(StringComparer.Ordinal).ToArray();
            return await FirstAvailableAsync(runner, Dispute, eligible, [first, opinion], ct).ConfigureAwait(false);

            Task<TeamMemberVerdict?> Opinion()
            {
                if (giver is null)
                {
                    Write(NoSecondOpinion, null, "No second opinion in the team.", []);
                    return Task.FromResult<TeamMemberVerdict?>(null);
                }
                // Started before the first verdict is awaited; its input never contains that verdict.
                var run = Pending(SecondOpinion) ? Begin(runner, SecondOpinion, giver, [], ct) : null;
                return VerdictAsync(runner, SecondOpinion, giver, run, [], ct);
            }
        }

        private async Task<(TeamMemberVerdict?, string?)> FirstAvailableAsync(ITeamVerdictRunner runner, string role,
            IReadOnlyList<string> candidates, IReadOnlyList<TeamMemberVerdict> prior, CancellationToken ct)
        {
            foreach (var (candidate, index) in candidates.Select((id, index) => (id, index)))
            {
                var key = index == 0 ? role : $"{role}:{index}";
                if (await VerdictAsync(runner, key, candidate, null, prior, ct).ConfigureAwait(false) is { } verdict)
                    return (verdict, key);
            }
            return (null, null);
        }

        private TeamVerdictRun Begin(ITeamVerdictRunner runner, string role, string member,
            IReadOnlyList<TeamMemberVerdict> prior, CancellationToken ct)
        {
            var run = runner.Start(new(member, RoleName(role), _request, prior), ct);
            // A rating that is never awaited (with-second-opinion) must not surface as an unobserved fault.
            _ = run.Sensitivity.ContinueWith(static rating => _ = rating.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return run;
        }

        private static async Task<string?> Rating(TeamVerdictRun run)
        {
            try { return await run.Sensitivity.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SilentCatch.Note(ex, "A missing rating waits for the verdict's rating.");
                return null;
            }
        }

        /// <summary>Returns the recorded or new verdict, or null when the run was unavailable (fail-open, E15).</summary>
        private async Task<TeamMemberVerdict?> VerdictAsync(ITeamVerdictRunner runner, string role, string member,
            TeamVerdictRun? run, IReadOnlyList<TeamMemberVerdict> prior, CancellationToken ct)
        {
            if (Recorded(role) is { } recorded) return recorded;
            if (!Pending(role)) return null;
            run ??= Begin(runner, role, member, prior, ct);
            TeamMemberVerdict verdict;
            try
            {
                verdict = await run.Verdict.ConfigureAwait(false);
                if (!_request.Outcomes.Contains(verdict.Outcome, StringComparer.Ordinal))
                    throw new InvalidOperationException($"The verdict '{verdict.Outcome}' is not an allowed outcome.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (_request.Retry is not null)
            {
                WriteMissing(role, member, ex);
                return null;
            }
            catch (Exception ex)
            {
                Write(Unavailable + ":" + role, null, $"The {RoleName(role).Replace('-', ' ')} check by {member} was unavailable: {ex.Message}",
                    [], member: member, unavailable: RoleName(role));
                return null;
            }

            var now = _owner.clock.GetUtcNow().UtcDateTime;
            var decider = (verdict.Decider ?? new("team-member", member, verdict.Outcome, now)) with
            {
                Kind = "team-member", Identity = member, Verdict = verdict.Outcome, Shadow = _request.Shadow,
            };
            Write(role, verdict.Outcome, verdict.Reason, [decider], member: member, sensitivity: verdict.Sensitivity,
                sensitivityReason: verdict.SensitivityReason, requiredChange: verdict.RequiredChange, ruleId: verdict.RuleId);
            return verdict with { MemberId = member };
        }

        /// <summary>True when the role has no verdict and may be asked: a retried decision asks again after a missing one.</summary>
        private bool Pending(string role) => Recorded(role) is null
            && (_request.Retry is not null || !_steps.ContainsKey(Unavailable + ":" + role));

        private TeamMemberVerdict? Recorded(string role) =>
            _steps.TryGetValue(role, out var step) && step.Choice is { } choice && step.Deciders is [var decider, ..]
                ? new TeamMemberVerdict(decider.Identity, choice, step.Reasons ?? "", step.Sensitivity ?? "",
                    step.SensitivityReason, step.RequiredChange) { Decider = decider, RuleId = step.RuleId }
                : null;

        internal TeamDecisionResult Finish((TeamMemberVerdict? Verdict, string? Role) decided,
            Func<string?> currentRevision, Func<TeamDecisionResult, bool>? effect)
        {
            var (verdict, role) = decided;
            var members = _steps.Values.SelectMany(step => step.Deciders).Select(decider => decider.Identity)
                .Append(_plan.MemberId).Distinct(StringComparer.Ordinal).ToArray();
            if (verdict is null)
            {
                var reason = _plan.Right switch
                {
                    TeamDecisionRight.OwnerOnly => "The team reserves this decision for the owner.",
                    TeamDecisionRight.UpwardOnly when _steps.ContainsKey(Proposal) =>
                        "No member above the proposer could decide. The decision goes to the owner.",
                    _ when _plan.RequireAgreement && _steps.ContainsKey(Comparison) =>
                        "The two acceptance verdicts differ. The decision goes to the owner.",
                    _ when GivenUp => GivenUpReason,
                    _ when _plan.RequireAgreement => "Both acceptance verdicts are required. The decision goes to the owner.",
                    _ when _steps.ContainsKey(Comparison) => "No third member could settle the split. The decision goes to the owner.",
                    _ => "The deciding member was unavailable. The decision goes to the owner.",
                };
                var open = Step(Outcome, null, reason, [], StudioDecisionStatuses.Open);
                return Settle(open, new(TeamDecisionOutcomes.Owner, null, null, open), members, null);
            }

            var final = Step(Outcome, verdict.Outcome,
                $"Decided by {verdict.MemberId} as {RoleName(role!).Replace('-', ' ')}: {verdict.Reason}", [],
                _request.Shadow || _plan.AwaitApplication ? StudioDecisionStatuses.Open : StudioDecisionStatuses.Decided, verdict.MemberId) with { RuleId = verdict.RuleId };
            var result = new TeamDecisionResult(TeamDecisionOutcomes.Decided, verdict.Outcome, verdict.MemberId, final);
            if (_request.Shadow || effect is null) return Settle(final, result, members, null);

            // Only the target revision is checked again before the effect (E33).
            if (currentRevision() != _request.TargetRevision)
            {
                var stale = Step(StaleRevision, null, "The target changed since the decision started. Nothing was applied.",
                    [], StudioDecisionStatuses.Open);
                _owner.records.FinishTeamFlow(_request.DecisionId, Operation(StaleRevision), stale, members);
                return new(TeamDecisionOutcomes.Refused, null, null, stale);
            }
            return Settle(final, result, members, () => effect(result));
        }

        private TeamDecisionResult Settle(StudioDecisionStep step, TeamDecisionResult result, IReadOnlyList<string> members,
            Func<bool>? apply)
        {
            if (_owner.records.FinishTeamFlow(_request.DecisionId, Operation(Outcome), step, members, apply)) return result;
            var current = _owner.records.Read(_request.DecisionId)!;
            return new Flow(_owner, _request, current).Finished ?? new(TeamDecisionOutcomes.Refused, null, null, null);
        }

        private StudioDecisionStep Step(string role, string? choice, string? reasons, IReadOnlyList<StudioDecisionDecider> deciders,
            string status, string? member = null) =>
            new($"team-{RoleName(role)}", _owner.clock.GetUtcNow().UtcDateTime, status, choice, reasons, deciders)
            {
                TeamDecision = new(_request.TargetRevision, role, _request.DecisionKind, _plan.Right, _teamVersion,
                    _request.Target, _request.TargetRevision, _request.Shadow) { MemberId = member },
            };

        private void Write(string role, string? choice, string? reasons, IReadOnlyList<StudioDecisionDecider> deciders,
            StudioTeamDecisionPlan? plan = null, string? comparison = null, string? member = null, string? unavailable = null,
            string? sensitivity = null, string? sensitivityReason = null, string? requiredChange = null, string? ruleId = null)
        {
            var step = Step(role, choice, reasons, deciders, StudioDecisionStatuses.Open, member) with
            {
                Sensitivity = sensitivity,
                SensitivityReason = sensitivityReason,
                RequiredChange = requiredChange,
                RuleId = ruleId,
            };
            step = step with
            {
                TeamDecision = step.TeamDecision! with { Plan = plan, Comparison = comparison, UnavailableRole = unavailable },
            };
            lock (_writing)
            {
                if (_steps.ContainsKey(role)) return;
                _owner.records.Append(_request.DecisionId, Operation(role), step,
                    teamMembers: member is null ? null : [member]);
                _steps[role] = step;
            }
        }

        private string Operation(string role) => $"team:{_request.TargetRevision}:{role}";

        private static string RoleName(string role) => role.Split(':')[0];
    }
}
