using System.Globalization;
using System.Text.Json;
using AgentStudio.Shared;
using Microsoft.Data.Sqlite;

namespace AgentStudio.DecisionRecords;

/// <summary>A change record as an object's version history and the magazine list it (AGT-4976).</summary>
public sealed record StudioChangeEntry(string DecisionId, string Kind, string Question, DateTime AtUtc,
    string ActorKind, string Actor, string? Reason, StudioChange? Change, string? ProjectId,
    decimal? WeeklyCostChangeUsd = null);

/// <summary>
/// AGT-4976: every deliberate new version of a watched object writes exactly one decision
/// record. The version store queues the change in the same transaction that keeps the new
/// version (an outbox), and a drain writes the record into the decision database once no
/// decision transaction of this call is open. A <c>team-change</c> record of AGT-4971 claims
/// its team version, so the drain never writes a second record for it.
/// </summary>
public sealed partial class StudioDecisionStore
{
    /// <summary>An unfinished team change holds its team detection back at most this long.</summary>
    internal static readonly TimeSpan TeamIntentWait = TimeSpan.FromMinutes(10);

    private readonly AsyncLocal<int> _writing = new();
    private readonly object _drainGate = new();
    // Leftovers from an earlier process drain on the first call.
    private volatile bool _changesPending = true;

    private sealed record QueuedChange(string Kind, string Id, string Version, string? Before, DateTime At,
        StudioChangeActor Actor);

    /// <summary>
    /// Queues a change when a watched object gets a version newer than its last recorded one.
    /// A Studio save that finds the version already kept by a read still names its actor
    /// while the change waits for the drain.
    /// </summary>
    private void QueueChange(SqliteConnection connection, SqliteTransaction transaction, string kind, string id,
        string version, int number, DateTime at, bool inserted, StudioChangeActor? actor)
    {
        if (!StudioChanges.Watched(kind, id)) return;
        if (!inserted)
        {
            if (actor is null) return;
            using var attribute = Command(connection, transaction, """
                UPDATE object_changes SET actor = $actor WHERE kind = $kind AND id = $id AND version = $version AND recorded = 0
                """, ("$actor", Serialize(actor)), ("$kind", kind), ("$id", id), ("$version", version));
            attribute.ExecuteNonQuery();
            return;
        }
        using var previous = Command(connection, transaction, """
            SELECT version, number FROM object_versions WHERE kind = $kind AND id = $id AND version <> $version
            ORDER BY number DESC, at DESC LIMIT 1
            """, ("$kind", kind), ("$id", id), ("$version", version));
        string? before;
        using (var reader = previous.ExecuteReader())
        {
            // The first version of an object is its creation, not a change; an older
            // version kept later is a backfill.
            if (!reader.Read() || reader.GetInt32(1) >= number) return;
            before = reader.GetString(0);
        }
        using var queue = Command(connection, transaction, """
            INSERT INTO object_changes (kind, id, version, before, at, actor) VALUES ($kind, $id, $version, $before, $at, $actor)
            ON CONFLICT(kind, id, version) DO NOTHING
            """, ("$kind", kind), ("$id", id), ("$version", version), ("$before", before),
            ("$at", at.ToString("O", CultureInfo.InvariantCulture)),
            ("$actor", Serialize(actor ?? DefaultActor(kind))));
        queue.ExecuteNonQuery();
        _changesPending = true;
    }

    /// <summary>Database settings change only through Studio code; repository files also by commit or deploy.</summary>
    private static StudioChangeActor DefaultActor(string kind) => kind == StudioVersionKinds.TeamMember
        ? new(StudioChangeActorKinds.Engine, StudioChangeActorKinds.Engine)
        : StudioChangeActor.Outside();

    /// <summary>
    /// Marks a decision database write of this call, so a version kept inside its link
    /// callback drains after the write commits instead of waiting on the held database.
    /// </summary>
    private WriteScope Writing() => new(this);

    private readonly struct WriteScope : IDisposable
    {
        private readonly StudioDecisionStore _store;

        internal WriteScope(StudioDecisionStore store)
        {
            _store = store;
            store._writing.Value++;
        }

        public void Dispose()
        {
            if (--_store._writing.Value == 0) _store.DrainChanges();
        }
    }

    /// <summary>
    /// Writes queued changes as decision records. A failure leaves the rest queued for the
    /// next drain; the fact producer drains every five minutes.
    /// </summary>
    internal void DrainChanges()
    {
        if (!_changesPending || _writing.Value > 0 || _versionsPath is null || _path is null) return;
        lock (_drainGate)
        {
            _writing.Value++;
            var deferred = false;
            try
            {
                while (_changesPending)
                {
                    _changesPending = false;
                    if (!File.Exists(_versionsPath)) return;
                    foreach (var change in QueuedChanges())
                        if (RecordChange(change)) MarkRecorded(change);
                        else deferred = true;
                }
                if (deferred) _changesPending = true;
            }
            catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or JsonException)
            {
                _changesPending = true;
                SilentCatch.Warn(ex, "A change record could not be written; the next drain retries.");
            }
            finally { _writing.Value--; }
        }
    }

    private IReadOnlyList<QueuedChange> QueuedChanges()
    {
        using var connection = OpenVersions();
        using var query = Command(connection, null, """
            SELECT kind, id, version, before, at, actor FROM object_changes WHERE recorded = 0 ORDER BY at LIMIT 200
            """);
        using var reader = query.ExecuteReader();
        var rows = new List<QueuedChange>();
        while (reader.Read())
            rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                DateTime.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                JsonSerializer.Deserialize<StudioChangeActor>(reader.GetString(5), Json)!));
        return rows;
    }

    private void MarkRecorded(QueuedChange change)
    {
        using var connection = OpenVersions();
        using var update = Command(connection, null, """
            UPDATE object_changes SET recorded = 1 WHERE kind = $kind AND id = $id AND version = $version
            """, ("$kind", change.Kind), ("$id", change.Id), ("$version", change.Version));
        update.ExecuteNonQuery();
    }

    /// <summary>True when the change is recorded or claimed; false defers it to a later drain.</summary>
    private bool RecordChange(QueuedChange queued)
    {
        var (kind, id, version, before, at, actor) = queued;
        if (kind == StudioVersionKinds.Team)
        {
            if (ClaimedBy(kind, id, version) is not null) return true;
            if (DateTime.UtcNow - at < TeamIntentWait && PendingTeamIntent(id)) return false;
        }
        var diff = actor.Diff ?? StudioChanges.Diff(before is null ? null : KeptVersion(kind, id, before)?.Content,
            KeptVersion(kind, id, version)?.Content);
        var change = new StudioChange(kind, id, before, version, actor.Kind, actor.Identity, diff)
            { CommitAuthor = actor.CommitAuthor };
        var reason = actor.Reason ?? actor.Kind switch
        {
            StudioChangeActorKinds.OutsideStudio => actor.CommitAuthor is { } author
                ? $"Changed outside the Studio by a commit of {author}." : "Changed outside the Studio.",
            StudioChangeActorKinds.Engine => "Changed by the Studio engine.",
            _ => "Saved a new version.",
        };
        var step = StudioDecisionWriter.Step(StudioChanges.Kind, at, "apply", reason, actor.Identity, actor.Kind)
            with { Change = change };
        var places = kind switch
        {
            StudioVersionKinds.TeamMember => new StudioDecisionPlaces { TeamMemberIds = [id] },
            StudioVersionKinds.OwnerPreference when id.Split(':') is [_, var instance] =>
                new StudioDecisionPlaces { TeamMemberIds = [instance] },
            _ => new StudioDecisionPlaces(),
        };
        Create(StudioDecisionWriter.Source(StudioChanges.Kind, kind, id, version), ChangeProject(kind, id),
            $"Change {StudioChanges.Label(kind)} {id}", [new("apply", "Applied")], places, step);
        return true;
    }

    internal static string? ChangeProject(string kind, string id) => kind switch
    {
        StudioVersionKinds.Goal => id.Split(':', 2) is [var project, _] ? project : null,
        StudioVersionKinds.Team => StudioVersionIdentity.TeamScopeOf(id)?.ProjectId,
        _ => null,
    };

    /// <summary>A team publication that prepared its record and has not finished it yet.</summary>
    private bool PendingTeamIntent(string teamId)
    {
        if (StudioVersionIdentity.TeamScopeOf(teamId) is not { } scope || !File.Exists(_path)) return false;
        using var connection = Open();
        using var query = Command(connection, null, """
            SELECT 1 FROM team_change_intents i
            WHERE NOT EXISTS (SELECT 1 FROM decisions d WHERE d.source = i.source)
            AND json_extract(i.body, '$.change.workspaceId') = $workspace
            AND COALESCE(json_extract(i.body, '$.change.projectId'), '') = $project
            AND json_extract(i.body, '$.change.action') <> 'retire'
            LIMIT 1
            """, ("$workspace", scope.WorkspaceId), ("$project", scope.ProjectId ?? ""));
        return query.ExecuteScalar() is not null;
    }

    /// <summary>The record that names this version as its after version, if any.</summary>
    internal string? ClaimedBy(string kind, string id, string version)
    {
        if (_path is null || !File.Exists(_path)) return null;
        using var connection = Open();
        using var query = Command(connection, null, """
            SELECT decision FROM change_claims WHERE kind = $kind AND id = $id AND version = $version
            """, ("$kind", kind), ("$id", id), ("$version", version));
        return query.ExecuteScalar() as string;
    }

    private static void Claim(SqliteConnection connection, SqliteTransaction transaction, string decision, StudioDecisionStep step)
    {
        if (step.Change is not { AfterVersion: { Length: > 0 } version } change) return;
        using var claim = Command(connection, transaction, """
            INSERT INTO change_claims (kind, id, version, decision) VALUES ($kind, $id, $version, $decision)
            ON CONFLICT(kind, id, version) DO NOTHING
            """, ("$kind", change.ObjectKind), ("$id", change.ObjectId), ("$version", version), ("$decision", decision));
        claim.ExecuteNonQuery();
    }

    /// <summary>Change and team-change records of one object, newest first.</summary>
    internal IReadOnlyList<StudioChangeEntry> ChangeHistory(string kind, string id)
    {
        var records = ReadWhere("""
            EXISTS (SELECT 1 FROM change_claims c WHERE c.decision = d.id AND c.kind || char(31) || c.id = $key)
            """, kind + "\u001f" + id).ToList();
        // Hires and retirements carry the member in their places; their team version is the team's history.
        if (kind == StudioVersionKinds.TeamMember)
            records.AddRange(TeamDecisions().Where(record => record.Timeline[0].TeamChange?.MemberId == id
                && records.All(known => known.Id != record.Id)));
        if (kind == StudioVersionKinds.Team)
            records.AddRange(TeamDecisions().Where(record => record.Timeline[0] is { TeamChange: { } team, Change: null }
                && StudioVersionIdentity.TeamId(new(team.WorkspaceId, team.ProjectId)) == id
                && records.All(known => known.Id != record.Id)));
        return records.Select(Entry).OfType<StudioChangeEntry>().OrderByDescending(entry => entry.AtUtc).ToArray();
    }

    /// <summary>Every change and team-change record in a window, newest first.</summary>
    internal IReadOnlyList<StudioChangeEntry> Changes(DateTime after, DateTime through) =>
        ReadWhere("d.source LIKE $key", StudioChanges.Kind + ":%").Concat(TeamDecisions())
            .Select(Entry).OfType<StudioChangeEntry>()
            .Where(entry => entry.AtUtc >= after && entry.AtUtc < through)
            .OrderByDescending(entry => entry.AtUtc).ToArray();

    internal static StudioChangeEntry? Entry(StudioDecisionRecord record)
    {
        var first = record.Timeline[0];
        if (first.Kind is not (StudioChanges.Kind or StudioChanges.TeamChangeKind)) return null;
        var decider = first.Deciders.FirstOrDefault();
        return new(record.Id, first.Kind, record.Question, first.AtUtc,
            first.Change?.ActorKind ?? decider?.Kind ?? StudioChangeActorKinds.Engine,
            first.Change?.Actor ?? decider?.Identity ?? "", first.Reasons, first.Change, record.Project,
            first.TeamChange?.WeeklyCostChangeUsd);
    }
}
