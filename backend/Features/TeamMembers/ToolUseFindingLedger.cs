using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Projects;
using AgentStudio.Shared;

namespace AgentStudio.TeamMembers;

public sealed record ToolUseFix(string Commit, DateTime AtUtc);
public sealed record ToolUseComparison(string CardKey, string FixCommit, DateTime FixedAt,
    ToolUseMeasurement? Before, ToolUseMeasurement? After, string State);

public sealed record ToolUseFinding(string FindingId, string Class, string Family, string Metric,
    DateTime FirstSeen, string Scope, IReadOnlyList<string> ItemIds, string? CardKey = null,
    string? FixCommit = null, DateTime? FixedAt = null, ToolUseMeasurement? Before = null,
    ToolUseMeasurement? After = null, string State = "new", string? AlertItemId = null)
{
    public IReadOnlyList<ToolUseComparison> EarlierFixes { get; init; } = [];

    private const string MissingBaseline = "missing-baseline";
    internal bool AwaitingMeasurement => State is "fix-landed" or MissingBaseline;
    internal ToolUseFindingKey Key => new(FindingId, Class, Family, Metric);
    [System.Text.Json.Serialization.JsonIgnore]
    public ToolUseFindingSummary Summary => new(FindingId, Class, Family, Metric,
        Before?.Share, After?.Share, State, State == "not-improved" && AlertItemId is null);

    internal IEnumerable<ToolUseFindingSummary> WeeklySummaries()
    {
        yield return Summary;
        // The warden publishes one alert per finding. A successful follow-up in the same
        // fold must not hide the missed target that just moved into history.
        if (State == "improved" && AlertItemId is null && After is not null &&
            EarlierFixes.LastOrDefault(f => f.After?.Until == After.Until && f.State == "not-improved") is { } missed)
            yield return new(FindingId, Class, Family, Metric, missed.Before?.Share, missed.After?.Share, missed.State, true);
    }

    internal ToolUseFinding Link(string itemId, bool proposal)
    {
        if (ItemIds.Contains(itemId)) return this;
        var linked = this with { ItemIds = [.. ItemIds, itemId] };
        if (AwaitingMeasurement) return linked;
        if (proposal || State == "closed") return linked.StartNext(proposal ? "proposed" : "new");
        return linked;
    }

    internal ToolUseFinding StartNext(string state)
    {
        if (FixedAt is not { } fixedAt)
            return State is "new" or "closed" ? this with { State = state } : this;

        var outcome = State;
        if (Before is not null && After is not null)
            outcome = ToolUseMeasurementPolicy.Verdict(Key, Before, After);
        else if (State != MissingBaseline)
            return this;
        var prior = new ToolUseComparison(CardKey!, FixCommit!, fixedAt, Before, After, outcome);
        return this with
        {
            State = state, CardKey = null, FixCommit = null, FixedAt = null,
            Before = null, After = null, AlertItemId = null, EarlierFixes = [.. EarlierFixes, prior],
        };
    }

    internal ToolUseFinding Land(string card, ToolUseFix fix) =>
        this with { CardKey = card, FixCommit = fix.Commit, FixedAt = fix.AtUtc, State = "fix-landed" };

    internal ToolUseFinding MeasureFixes(DateTime end, IReadOnlyList<(string Card, ToolUseFix Fix)> landed,
        Func<DateTime, DateTime, IReadOnlyList<ToolUseDigest>> read)
    {
        var measured = Measure(end, read);
        // Keep sparse weeks eligible for retry. Only commit the chain through the last verdict.
        var candidate = measured;
        foreach (var (card, fix) in landed)
        {
            if (card == CardKey) continue;
            var next = candidate.StartNext("proposed");
            if (next == candidate) continue;
            candidate = next.Land(card, fix).Measure(end, read);
            if (candidate.After is not null) measured = candidate;
        }
        return measured;
    }

    public ToolUseFinding Measure(DateTime end, Func<DateTime, DateTime, IReadOnlyList<ToolUseDigest>> read)
    {
        if (!AwaitingMeasurement || FixedAt is not { } fix || fix > end) return this;
        var result = MeasurePeriod(fix, Before, end, null, read);
        return this with { Before = result.Before, After = result.After, State = result.State };
    }

    internal ToolUseFinding RetryEarlierFixes(DateTime end, Func<DateTime, DateTime, IReadOnlyList<ToolUseDigest>> read)
    {
        ToolUseComparison[]? updated = null;
        for (var i = 0; i < EarlierFixes.Count; i++)
        {
            var prior = EarlierFixes[i];
            if (prior.State != MissingBaseline) continue;
            var nextFix = i + 1 < EarlierFixes.Count ? EarlierFixes[i + 1].FixedAt : FixedAt;
            var result = MeasurePeriod(prior.FixedAt, prior.Before, end, nextFix, read);
            if (result.After is null) continue;
            updated ??= EarlierFixes.ToArray();
            updated[i] = prior with { Before = result.Before, After = result.After, State = result.State };
        }
        return updated is null ? this : this with { EarlierFixes = updated };
    }

    private (ToolUseMeasurement? Before, ToolUseMeasurement? After, string State) MeasurePeriod(
        DateTime fix, ToolUseMeasurement? before, DateTime end, DateTime? nextFix,
        Func<DateTime, DateTime, IReadOnlyList<ToolUseDigest>> read)
    {
        before ??= ToolUseMeasurementPolicy.Measure(Key, fix.AddDays(-7), fix, read(fix.AddDays(-7), fix));
        if (before is null) return (null, null, MissingBaseline);

        // Anchor to the investigation boundary, even when a refresh missed one or more folds.
        for (var weeks = (end - fix).Days / 7; weeks > 0; weeks--)
        {
            var start = end.AddDays(-7 * weeks);
            if (start >= nextFix) break;
            var until = start.AddDays(7);
            var after = ToolUseMeasurementPolicy.Measure(Key, start, until, read(start, until));
            if (after is not { Attempts: >= 20 }) continue;
            return (before, after, ToolUseMeasurementPolicy.Verdict(Key, before, after));
        }
        return (before, null, "fix-landed");
    }
}

/// <summary>One atomic snapshot per workspace. Never serve a cached result after an uncertain write.</summary>
public sealed class ToolUseFindingLedger(string root, IAtomicJsonFileWriter writer)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();

    private string FileFor(string workspace)
    {
        if (!TeamMemberSlug.Pattern().IsMatch(workspace)) throw new ArgumentException("Invalid workspace id.");
        return Path.Combine(root, workspace + ".json");
    }

    public IReadOnlyList<ToolUseFinding> Read(string workspace, string scope)
    {
        lock (_gate) return Load(workspace).Where(row => row.Scope == scope).ToArray();
    }

    private List<ToolUseFinding> Load(string workspace)
    {
        var path = FileFor(workspace);
        try
        {
            return JsonSerializer.Deserialize<List<ToolUseFinding>>(File.ReadAllText(path), Json)
                ?? throw new JsonException("Missing tool-use findings.");
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    public void Publish(string workspace, string scope, ToolUseFindingKey key, string itemId, string kind, DateTime now,
        bool alert = false)
    {
        Change(workspace, scope, key.FindingId, current =>
        {
            var row = current ?? new ToolUseFinding(key.FindingId, key.Class, key.Family, key.Metric, now, scope, []);
            if (row.Key != key) throw new InvalidDataException("Tool-use finding id collision.");
            var linked = row.Link(itemId, kind == TeamMemberItemKinds.Proposal);
            return alert ? linked with { AlertItemId = itemId } : linked;
        });
    }

    public void Refresh(string workspace, string scope, IReadOnlyList<TeamMemberItemV1> items,
        Func<string, ToolUseFix?> integrated, DateTime? weekEnd,
        Func<DateTime, DateTime, IReadOnlyList<ToolUseDigest>> read)
    {
        // Card lookup and log backfill run outside the write gate. Merge concurrent item links on save.
        foreach (var stored in Read(workspace, scope).Where(r => r.State != "closed"))
        {
            var row = weekEnd is { } boundary ? stored.RetryEarlierFixes(boundary, read) : stored;
            if (row != stored)
                Change(workspace, scope, row.FindingId, current => current is not null && current.State != "closed" &&
                    current.FixCommit == stored.FixCommit && current.EarlierFixes.SequenceEqual(stored.EarlierFixes)
                    ? current with { EarlierFixes = row.EarlierFixes } : current!);
            var linked = items.Where(i => row.ItemIds.Contains(i.Id)).ToArray();
            // A proposal can be promoted while the current fix is still awaiting its first full week.
            var pending = linked.OrderByDescending(i => i.CreatedAtUtc)
                .Select(i => i.PromotedTaskKey).OfType<string>().Distinct()
                .Where(card => (row.FixCommit is null || card != row.CardKey) &&
                    !row.EarlierFixes.Any(fix => fix.CardKey == card)).ToArray();
            var next = row.After is not null && pending.Length > 0 ? row.StartNext("proposed") : row;
            if (linked.Length == row.ItemIds.Count &&
                linked.Any(i => i.Kind == TeamMemberItemKinds.Finding && i.State == TeamMemberProposalLifecycle.Resolved)
                && linked.All(i => !TeamMemberItemStates.IsDecidable(i.State)) && !next.AwaitingMeasurement
                && (next.State != "proposed" || pending.Length == 0))
            {
                Change(workspace, scope, row.FindingId, current =>
                    current is not null && current.State == row.State && current.ItemIds.SequenceEqual(row.ItemIds)
                        ? current with { State = "closed" } : current!);
                continue;
            }
            if (next.State != "proposed" && !next.AwaitingMeasurement) continue;
            var landed = new List<(string Card, ToolUseFix Fix)>();
            foreach (var card in pending)
                if (integrated(card) is { } fix) landed.Add((card, fix));
            landed.Sort((a, b) => a.Fix.AtUtc.CompareTo(b.Fix.AtUtc));
            if (next.FixCommit is null && pending.Length > 0)
            {
                next = landed.Count == 0
                    ? next with { CardKey = next.CardKey ?? pending[0] }
                    : next.Land(landed[0].Card, landed[0].Fix);
            }
            if (next != row)
                Change(workspace, scope, row.FindingId, current => current is not null &&
                    current.State == row.State && current.FixCommit == row.FixCommit
                    ? next with { ItemIds = current.ItemIds } : current!);
            if (weekEnd is not { } end || !next.AwaitingMeasurement) continue;
            var measured = next.MeasureFixes(end, landed, read);
            if (measured != next)
                Change(workspace, scope, row.FindingId, current => current is { AwaitingMeasurement: true } &&
                    current.FixCommit == next.FixCommit ? measured with { ItemIds = current.ItemIds } : current!);
        }
    }

    private void Change(string workspace, string scope, string id, Func<ToolUseFinding?, ToolUseFinding> update)
    {
        lock (_gate)
        {
            var rows = Load(workspace);
            var prior = rows.SingleOrDefault(r => r.Scope == scope && r.FindingId == id);
            var next = update(prior);
            if (prior == next) return;
            if (prior is null) rows.Add(next);
            else rows[rows.IndexOf(prior)] = next;
            writer.WriteJson(FileFor(workspace), rows, Json);
        }
    }
}
