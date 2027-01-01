using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.StudioData;
using AgentStudio.Tokens;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-4978: measures the effect of every watched change (owner decision E56). It reads the
/// affected runs from the run version sets (AGT-4975), the team figures of AGT-4965 for team
/// changes and the per-member figures otherwise, lists what else happened in the window, and keeps
/// figures, windows and outcome on the change record. A closed window is final.
/// </summary>
internal sealed class ChangeEffectService(StudioDecisionStore decisions, TeamEvaluationService evaluation,
    TeamMemberActivationStore activations, TeamMemberSchedulingService scheduling, StudioDataRepository data,
    WorkspaceRegistry workspaces, ITokenPricing pricing, TimeProvider clock, ILogger<ChangeEffectService> logger)
{
    /// <summary>Changes older than this were measured long ago or predate change records; they are left alone.</summary>
    internal static readonly TimeSpan Horizon = TimeSpan.FromDays(400);

    /// <summary>A stored open window younger than this is shown without a new computation.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly StudioDecisionStore _decisions = decisions;
    private readonly TeamEvaluationService _evaluation = evaluation;
    private readonly TeamMemberActivationStore _activations = activations;
    private readonly TeamMemberSchedulingService _scheduling = scheduling;
    private readonly StudioDataRepository _data = data;
    private readonly WorkspaceRegistry _workspaces = workspaces;
    private readonly ITokenPricing _pricing = pricing;

    /// <summary>Measures every change record whose window is not closed yet. Returns the number kept.</summary>
    internal async Task<int> RefreshAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var summaries = _decisions.EffectSummaries();
        var open = _decisions.Changes(now - Horizon, now.AddMinutes(1))
            .Where(entry => summaries.GetValueOrDefault(entry.DecisionId)?.State != StudioChangeEffectStates.Closed)
            .OrderBy(entry => entry.AtUtc).ToArray();
        if (open.Length == 0) return 0;
        await _gate.WaitAsync(ct);
        try
        {
            var pass = new Pass(this, now);
            var kept = 0;
            foreach (var entry in open)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (await pass.EvaluateAsync(entry, ct) is { } effect && _decisions.KeepEffect(effect)) kept++;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                    or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or System.Text.Json.JsonException)
                {
                    logger.LogWarning(error, "The effect of change {Decision} could not be measured.", entry.DecisionId);
                }
            }
            return kept;
        }
        finally { _gate.Release(); }
    }

    /// <summary>The stored effect of one change record; an open window older than an hour is measured again first.</summary>
    internal async Task<StudioChangeEffect?> ReadAsync(StudioDecisionRecord record, CancellationToken ct)
    {
        var stored = _decisions.Effect(record.Id);
        var now = clock.GetUtcNow().UtcDateTime;
        if (stored is not null && (stored.Closed || now - stored.ComputedAtUtc < Fresh)) return stored;
        if (StudioDecisionStore.Entry(record) is not { } entry) return null;
        await _gate.WaitAsync(ct);
        try
        {
            var effect = await new Pass(this, now).EvaluateAsync(entry, ct);
            if (effect is null) return stored;
            _decisions.KeepEffect(effect);
            return _decisions.Effect(record.Id) ?? effect;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Open windows still measuring 60 days after their change, in a team's area.</summary>
    internal IReadOnlyList<StudioChangeEffect> StillMeasuring(string teamId, IReadOnlyCollection<string> members) =>
        _decisions.OpenEffects().Where(effect => effect.State == StudioChangeEffectStates.StillMeasuring
            && (effect.Area.TeamIds.Contains(teamId, StringComparer.Ordinal)
                || effect.Area.TeamMemberIds.Any(members.Contains))).ToArray();

    /// <summary>One refresh: team figures, receipts and decision records are read once and shared by all changes.</summary>
    private sealed class Pass(ChangeEffectService owner, DateTime now)
    {
        private readonly Dictionary<string, TeamFigureRun> _teams = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyDictionary<string, TeamMemberOccurrenceReceipt>> _receipts =
            new(StringComparer.Ordinal);
        private readonly Dictionary<string, (int LaterErrors, int SkippedChecks)> _signals = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, StudioEffectArea?> _areas = new(StringComparer.OrdinalIgnoreCase);
        private IReadOnlyList<StudioDecisionRecord>? _memberDecisions;
        private IReadOnlyList<StudioChangeEntry>? _changes;
        private StudioDataSnapshot? _snapshot;

        internal async Task<StudioChangeEffect?> EvaluateAsync(StudioChangeEntry entry, CancellationToken ct)
        {
            if (owner._decisions.Read(entry.DecisionId) is not { } record) return null;
            var at = entry.AtUtc;
            var from = at - Max(now - at, ChangeEffectCalculator.MinimumWindow);
            var area = Area(record, entry, from);
            if (area is null) return null;
            var (kind, id) = ReadKey(area);
            var reads = owner._decisions.Reads(kind, id, from).OrderBy(read => read.AtUtc).ToArray();
            var after = entry.Change?.AfterVersion;
            bool? UsedAfter(IReadOnlyList<StudioDecisionVersion> versions) => area.Level == "instruction" && after is not null
                ? versions.Any(version => version.Kind == kind && version.Id == id && version.Version == after) : null;
            var runs = reads.Select(read => new EffectRun(read.Run, read.AtUtc, UsedAfter(read.Versions))).ToArray();
            var events = Overlaps(record, area, from).Concat(Deploys(reads)).ToArray();

            if (area.Level == "team")
            {
                var team = await TeamAsync(area.TeamIds[0], ct);
                return ChangeEffectCalculator.Evaluate(new(record.Id, at, area, TeamFigures.All, runs, events,
                    (start, end, _) => TeamFigures.Compute(
                        team.Decisions.Where(fact => fact.CreatedAtUtc >= start && fact.CreatedAtUtc < end).ToArray(),
                        team.Departments(start, end))), now);
            }

            var records = area.Level == "instruction"
                ? owner._decisions.DecisionsUsing(kind, id).Where(TeamFigures.IsTeamDecision).ToArray()
                : MemberDecisions(area.TeamMemberIds);
            Signals(records);
            var cards = records.SelectMany(decision => decision.Deciders.Where(decider => decider.RunId is not null)
                    .Select(decider => (Run: decider.RunId!, decision.Places.CardKeys)))
                .GroupBy(item => item.Run, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.SelectMany(item => item.CardKeys).ToArray(), StringComparer.Ordinal);
            var runFacts = reads.Select(read => new MemberRunFacts(read.Run, read.AtUtc, UsedAfter(read.Versions),
                Cost(read.Run), [.. RunCards(read.Run), .. cards.GetValueOrDefault(read.Run) ?? []])).ToArray();
            var decisionFacts = records.Select(decision => new MemberDecisionFacts(decision.Id, decision.Timeline[0].AtUtc,
                UsedAfter(decision.Versions), decision.Status != StudioDecisionStatuses.Open,
                decision.Timeline.Any(step => step.Kind == "owner-override"),
                _signals.GetValueOrDefault(decision.Id).LaterErrors)).ToArray();
            return ChangeEffectCalculator.Evaluate(new(record.Id, at, area, MemberFigures.All, runs, events,
                MemberFigures.Measure(runFacts, decisionFacts)), now);
        }

        /// <summary>
        /// The affected area (Do step 1): the team member for its settings and owner preferences; the
        /// team for team edits, hires and retirements; the members of an agent role; and for a
        /// prompt, skill, rule or goal the members whose runs read it in the window.
        /// </summary>
        private StudioEffectArea? Area(StudioDecisionRecord record, StudioChangeEntry entry, DateTime from)
        {
            if (record.Timeline[0].TeamChange is { } teamChange)
            {
                var scope = new TeamScope(teamChange.WorkspaceId, teamChange.ProjectId);
                return Team(scope, teamChange.MemberId);
            }
            if (entry.Change is not { } change) return null;
            var (kind, id) = (change.ObjectKind, change.ObjectId);
            switch (kind)
            {
                case StudioVersionKinds.Team:
                    return StudioVersionIdentity.TeamScopeOf(id) is { } scope ? Team(scope, null) : null;
                case StudioVersionKinds.TeamMember:
                    return new("member", kind, id, [], [id]);
                case StudioVersionKinds.OwnerPreference:
                    return new("member", kind, id, [], id.Split(':') is [_, var instance] ? [instance] : []);
                case StudioVersionKinds.AgentRole:
                    return new("member", kind, id, [], owner._workspaces.List()
                        .SelectMany(workspace => owner._activations.Instances(workspace.Id))
                        .Where(member => (member.RoleId ?? member.Descriptor.Id) == id && member.InstanceId is not null)
                        .Select(member => member.InstanceId!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
                default:
                    var readers = owner._decisions.Reads(kind, id, from)
                        .SelectMany(read => read.Versions.Where(version => version.Kind == StudioVersionKinds.TeamMember))
                        .Select(version => version.Id).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                    return new(kind is StudioVersionKinds.Prompt or StudioVersionKinds.Skill ? "instruction" : "member",
                        kind, id, [], readers);
            }

            StudioEffectArea Team(TeamScope scope, string? member)
            {
                var members = TeamDefinitionEditor.Definition(Snapshot(), scope)?.Members ?? [];
                var teamId = StudioVersionIdentity.TeamId(scope);
                return new("team", StudioVersionKinds.Team, teamId, [teamId],
                    members.Append(member).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
            }
        }

        /// <summary>The version set entry whose readers are the affected runs.</summary>
        private static (string Kind, string Id) ReadKey(StudioEffectArea area) => (area.ObjectKind, area.ObjectId);

        /// <summary>Every other watched change inside the window, marked when it shares the area (Do step 4).</summary>
        private IEnumerable<EffectEvent> Overlaps(StudioDecisionRecord record, StudioEffectArea area, DateTime from)
        {
            _changes ??= owner._decisions.Changes(now - 2 * Horizon, now.AddMinutes(1));
            foreach (var other in _changes.Where(change => change.DecisionId != record.Id && change.AtUtc >= from))
            {
                var otherArea = AreaOf(other);
                var same = otherArea is not null && (otherArea.ObjectKind == area.ObjectKind && otherArea.ObjectId == area.ObjectId
                    || otherArea.TeamIds.Intersect(area.TeamIds, StringComparer.Ordinal).Any()
                    || otherArea.TeamMemberIds.Intersect(area.TeamMemberIds, StringComparer.Ordinal).Any());
                yield return new("change", other.AtUtc, other.Question, other.DecisionId, same);
            }
        }

        /// <summary>The area of another change over its own window, kept for the rest of the pass.</summary>
        private StudioEffectArea? AreaOf(StudioChangeEntry entry)
        {
            if (_areas.TryGetValue(entry.DecisionId, out var known)) return known;
            var area = owner._decisions.Read(entry.DecisionId) is { } record
                ? Area(record, entry, entry.AtUtc - Max(now - entry.AtUtc, ChangeEffectCalculator.MinimumWindow)) : null;
            _areas[entry.DecisionId] = area;
            return area;
        }

        /// <summary>Platform deploys and models the affected runs used for the first time, from their version sets.</summary>
        private static IEnumerable<EffectEvent> Deploys(IReadOnlyList<StudioObjectRead> reads)
        {
            string? platform = null;
            var models = new HashSet<string>(StringComparer.Ordinal);
            var first = true;
            foreach (var read in reads)
            {
                var current = read.Versions.FirstOrDefault(version => version.Kind == StudioVersionKinds.Platform)?.Version;
                if (current is not null && platform is not null && current != platform)
                    yield return new("platform", read.AtUtc, $"Platform deploy {Short(platform)} to {Short(current)}", null, false);
                platform = current ?? platform;
                foreach (var model in read.Versions.Where(version => version.Kind == StudioVersionKinds.Model))
                    if (models.Add(model.Version) && !first)
                        yield return new("model", read.AtUtc, $"Model {model.Version} first used", null, false);
                first = false;
            }
        }

        private async Task<TeamFigureRun> TeamAsync(string teamId, CancellationToken ct)
        {
            if (_teams.TryGetValue(teamId, out var known)) return known;
            var run = await owner._evaluation.RefreshAsync(StudioVersionIdentity.TeamScopeOf(teamId)!, ct);
            _teams[teamId] = run;
            return run;
        }

        private StudioDecisionRecord[] MemberDecisions(IReadOnlyList<string> members)
        {
            _memberDecisions ??= owner._decisions.TeamMemberDecisionRecords().Where(TeamFigures.IsTeamDecision).ToArray();
            var wanted = members.ToHashSet(StringComparer.Ordinal);
            return _memberDecisions.Where(record => record.Places.TeamMemberIds.Any(wanted.Contains)
                || record.Deciders.Any(decider => decider.Kind == "team-member"
                    && wanted.Contains(StudioDecisionContext.MemberKey(decider.Identity)))).ToArray();
        }

        /// <summary>Later errors of decisions not read in this pass yet; the card scan runs once per batch.</summary>
        private void Signals(IReadOnlyList<StudioDecisionRecord> records)
        {
            var missing = records.Where(record => !_signals.ContainsKey(record.Id)).ToArray();
            if (missing.Length == 0) return;
            var found = owner._evaluation.CardSignals(missing);
            foreach (var record in missing) _signals[record.Id] = found.GetValueOrDefault(record.Id);
        }

        /// <summary>The priced cost of a team member run from its occurrence receipt; unknown for other runs.</summary>
        private double? Cost(string run)
        {
            if (run.Split(':', 3) is not ["team-member", var workspace, var key]) return null;
            if (!_receipts.TryGetValue(workspace, out var receipts))
            {
                receipts = owner._scheduling.Receipts(workspace).GroupBy(receipt => receipt.Key, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
                _receipts[workspace] = receipts;
            }
            if (!receipts.TryGetValue(key, out var receipt)
                || receipt.State is not (TeamMemberOccurrenceStates.Completed or TeamMemberOccurrenceStates.Failed)) return null;
            return receipt.CostUsd ?? (receipt.UsageMetered == false || receipt.Tokens == 0
                ? null : TeamMemberStatsProjection.Price(receipt, owner._pricing));
        }

        /// <summary>The card a coding, review or brief-check run worked on, from its run identity.</summary>
        private static IReadOnlyList<string> RunCards(string run) => run.Split(':') is [var kind, _, var card, _]
            && kind is "coding" or "review" or "brief-check" ? [card] : [];

        private StudioDataSnapshot Snapshot() => _snapshot ??= owner._data.ReadSnapshot(refreshRemote: false);

        private static string Short(string version) => version.Length > 12 ? version[..12] : version;

        private static TimeSpan Max(TimeSpan first, TimeSpan second) => first > second ? first : second;
    }
}

/// <summary>Measures open change windows every hour; a window closes on the first tick after it reaches both limits.</summary>
internal sealed class ChangeEffectWorker(ChangeEffectService effects, TimeProvider clock, ILogger<ChangeEffectWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await effects.RefreshAsync(stoppingToken); }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Change effects could not be measured.");
            }
        }
    }
}
