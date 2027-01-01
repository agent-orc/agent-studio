using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Projects;
using AgentStudio.Shared;

namespace AgentStudio.TeamMembers;

public sealed record ToolUseFix(string Commit, DateTime AtUtc);
public sealed record ToolUseComparison(string CardKey, string FixCommit, DateTime FixedAt,
    ToolUseMeasurement Before, ToolUseMeasurement After, string State);

public sealed record ToolUseFinding(string FindingId, string Class, string Family, string Metric,
    DateTime FirstSeen, string Scope, IReadOnlyList<string> ItemIds, string? CardKey = null,
    string? FixCommit = null, DateTime? FixedAt = null, ToolUseMeasurement? Before = null,
    ToolUseMeasurement? After = null, string State = "new", string? AlertItemId = null)
{
    public IReadOnlyList<ToolUseComparison> EarlierFixes { get; init; } = [];

    internal ToolUseFindingKey Key => new(FindingId, Class, Family, Metric);
    [System.Text.Json.Serialization.JsonIgnore]
    public ToolUseFindingSummary Summary => new(FindingId, Class, Family, Metric,
        Before?.Share, After?.Share, State, State == "not-improved" && AlertItemId is null);

    internal ToolUseFinding Link(string itemId, bool proposal)
    {
        if (ItemIds.Contains(itemId)) return this;
        var linked = this with { ItemIds = [.. ItemIds, itemId] };
        if (proposal || State == "closed") return linked.StartNext(proposal ? "proposed" : "new");
        return linked;
    }

    internal ToolUseFinding StartNext(string state)
    {
        if (After is null || Before is null || FixedAt is null)
            return State is "new" or "closed" ? this with { State = state } : this;

        var prior = new ToolUseComparison(CardKey!, FixCommit!, FixedAt.Value, Before, After,
            ToolUseMeasurementPolicy.Verdict(Key, Before, After));
        return this with
        {
            State = state, CardKey = null, FixCommit = null, FixedAt = null,
            Before = null, After = null, AlertItemId = null, EarlierFixes = [.. EarlierFixes, prior],
        };
    }

    public ToolUseFinding Measure(DateTime end, Func<DateTime, DateTime, IReadOnlyList<ToolUseDigest>> read)
    {
        if (State != "fix-landed" || FixedAt is not { } fix || fix > end) return this;
        var before = Before ?? ToolUseMeasurementPolicy.Measure(Key, fix.AddDays(-7), fix, read(fix.AddDays(-7), fix));
        var start = end.AddDays(-7);
        if (before is null || start < fix) return this with { Before = before };
        var after = ToolUseMeasurementPolicy.Measure(Key, start, end, read(start, end));
        if (after is not { Attempts: >= 20 }) return this with { Before = before };
        return this with { Before = before, After = after, State = ToolUseMeasurementPolicy.Verdict(Key, before, after) };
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
        foreach (var row in Read(workspace, scope).Where(r => r.State != "closed"))
        {
            var linked = items.Where(i => row.ItemIds.Contains(i.Id)).ToArray();
            // A proposal can be promoted while the current fix is still awaiting its first full week.
            var pending = linked.Where(i => i.PromotedTaskKey is { } card &&
                (row.After is null || card != row.CardKey) &&
                !row.EarlierFixes.Any(fix => fix.CardKey == card)).ToArray();
            var next = row.After is not null && pending.Length > 0 ? row.StartNext("proposed") : row;
            if (linked.Length == row.ItemIds.Count &&
                linked.Any(i => i.Kind == TeamMemberItemKinds.Finding && i.State == TeamMemberProposalLifecycle.Resolved)
                && linked.All(i => !TeamMemberItemStates.IsDecidable(i.State)) && next.State != "fix-landed"
                && (next.State != "proposed" || pending.Length == 0))
            {
                Change(workspace, scope, row.FindingId, current =>
                    current is not null && current.State == row.State && current.ItemIds.SequenceEqual(row.ItemIds)
                        ? current with { State = "closed" } : current!);
                continue;
            }
            if (next.State is not ("proposed" or "fix-landed")) continue;
            if (next.FixCommit is null)
            {
                foreach (var proposal in pending.OrderByDescending(i => i.CreatedAtUtc))
                {
                    var card = proposal.PromotedTaskKey!;
                    next = next with { CardKey = next.CardKey ?? card };
                    if (integrated(card) is not { } fix) continue;
                    next = next with { CardKey = card, FixCommit = fix.Commit, FixedAt = fix.AtUtc, State = "fix-landed" };
                    break;
                }
            }
            if (next != row)
                Change(workspace, scope, row.FindingId, current => current is not null &&
                    current.State == row.State && current.FixCommit == row.FixCommit
                    ? next with { ItemIds = current.ItemIds } : current!);
            if (weekEnd is not { } end || next.State != "fix-landed") continue;
            var measured = next.Measure(end, read);
            if (measured != next)
                Change(workspace, scope, row.FindingId, current => current is { State: "fix-landed" } &&
                    current.FixCommit == measured.FixCommit ? measured with { ItemIds = current.ItemIds } : current!);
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
