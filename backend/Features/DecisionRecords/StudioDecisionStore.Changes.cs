using System.Globalization;
using System.Text.Json;
using AgentStudio.Shared;
using Microsoft.Data.Sqlite;

namespace AgentStudio.DecisionRecords;

/// <summary>A change record as an object's version history and the magazine list it (AGT-4976).</summary>
public sealed record StudioChangeEntry(string DecisionId, string Kind, string Question, DateTime AtUtc,
    string ActorKind, string Actor, string? Reason, StudioChange? Change, string? ProjectId,
    decimal? WeeklyCostChangeUsd = null)
{
    /// <summary>The measured effect after the change (AGT-4978); absent until the first measurement.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioChangeEffectSummary? Effect { get; init; }
}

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

    private sealed record QueuedChange(long Seq, string Kind, string Id, string Version, string? Before, DateTime At,
        StudioChangeActor Actor, bool Revert);

    /// <summary>
    /// Queues a change when a watched object gets a new current version: a version newer than
    /// its last recorded one, or an already kept version that a Studio save or a read of the
    /// current version makes current again (a reset or revert). The head of each object holds
    /// its current version, so a repeated read of it queues nothing. A Studio save that finds
    /// the version already queued by a read still names its actor while the change waits.
    /// </summary>
    private void QueueChange(SqliteConnection connection, SqliteTransaction transaction, string kind, string id,
        string version, int number, DateTime at, bool inserted, StudioChangeActor? actor, bool current)
    {
        if (!StudioChanges.Watched(kind, id)) return;
        // A Studio save that showed its consequences stores them on its record (AGT-4977).
        if (actor is { ConsequencesShown: null } && ShownPreview(connection, transaction, kind, id, at) is { } shown)
            actor = actor with { ConsequencesShown = shown };
        var head = Head(connection, transaction, kind, id);
        string before;
        if (inserted)
        {
            using var previous = Command(connection, transaction, """
                SELECT version, number FROM object_versions WHERE kind = $kind AND id = $id AND version <> $version
                ORDER BY number DESC, at DESC LIMIT 1
                """, ("$kind", kind), ("$id", id), ("$version", version));
            using (var reader = previous.ExecuteReader())
            {
                // The first version of an object is its creation, not a change.
                if (!reader.Read())
                {
                    SetHead(connection, transaction, kind, id, version);
                    return;
                }
                // An older version kept later is a backfill and leaves the current version.
                if (reader.GetInt32(1) >= number) return;
                before = head ?? reader.GetString(0);
            }
        }
        else
        {
            // Versions kept before heads existed: the newest number is the current one.
            head ??= NewestVersion(connection, transaction, kind, id);
            if (head == version)
            {
                if (actor is not null) Attribute(connection, transaction, kind, id, version, actor);
                return;
            }
            // An older version read again, for example by a run pinned to it, is no change.
            if (head is null || actor is null && !current) return;
            before = head;
        }
        using var queue = Command(connection, transaction, """
            INSERT INTO object_changes (kind, id, version, before, at, actor, revert)
            VALUES ($kind, $id, $version, $before, $at, $actor, $revert)
            """, ("$kind", kind), ("$id", id), ("$version", version), ("$before", before),
            ("$at", at.ToString("O", CultureInfo.InvariantCulture)),
            ("$actor", Serialize(actor ?? DefaultActor(kind))), ("$revert", inserted ? 0 : 1));
        queue.ExecuteNonQuery();
        SetHead(connection, transaction, kind, id, version);
        _changesPending = true;
    }

    private static void Attribute(SqliteConnection connection, SqliteTransaction transaction, string kind, string id,
        string version, StudioChangeActor actor)
    {
        using var attribute = Command(connection, transaction, """
            UPDATE object_changes SET actor = $actor WHERE seq = (SELECT MAX(seq) FROM object_changes
            WHERE kind = $kind AND id = $id AND version = $version AND recorded = 0)
            """, ("$actor", Serialize(actor)), ("$kind", kind), ("$id", id), ("$version", version));
        attribute.ExecuteNonQuery();
    }

    private static string? Head(SqliteConnection connection, SqliteTransaction? transaction, string kind, string id)
    {
        using var query = Command(connection, transaction, "SELECT version FROM object_heads WHERE kind = $kind AND id = $id",
            ("$kind", kind), ("$id", id));
        return query.ExecuteScalar() as string;
    }

    private static string? NewestVersion(SqliteConnection connection, SqliteTransaction? transaction, string kind, string id)
    {
        using var query = Command(connection, transaction, """
            SELECT version FROM object_versions WHERE kind = $kind AND id = $id ORDER BY number DESC, at DESC LIMIT 1
            """, ("$kind", kind), ("$id", id));
        return query.ExecuteScalar() as string;
    }

    private static void SetHead(SqliteConnection connection, SqliteTransaction transaction, string kind, string id,
        string version)
    {
        using var upsert = Command(connection, transaction, """
            INSERT INTO object_heads (kind, id, version) VALUES ($kind, $id, $version)
            ON CONFLICT(kind, id) DO UPDATE SET version = excluded.version
            """, ("$kind", kind), ("$id", id), ("$version", version));
        upsert.ExecuteNonQuery();
    }

    internal string? CurrentVersion(string kind, string id)
    {
        if (_versionsPath is null || !File.Exists(_versionsPath)) return null;
        using var connection = OpenVersions();
        return Head(connection, null, kind, id) ?? NewestVersion(connection, null, kind, id);
    }

    /// <summary>True when this version is kept and is the object's current version.</summary>
    internal bool IsCurrentVersion(string kind, string id, string version)
    {
        return KeptVersion(kind, id, version) is not null && CurrentVersion(kind, id) == version;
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
                // Advance past deferred team changes too. They get another turn on the next drain.
                long after = 0;
                while (_changesPending)
                {
                    _changesPending = false;
                    if (!File.Exists(_versionsPath)) return;
                    var batch = QueuedChanges(after);
                    foreach (var change in batch)
                        if (RecordChange(change)) MarkRecorded(change);
                        else deferred = true;
                    if (batch.Count == ChangeBatchSize)
                    {
                        after = batch[^1].Seq;
                        _changesPending = true;
                    }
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

    private const int ChangeBatchSize = 200;

    private IReadOnlyList<QueuedChange> QueuedChanges(long after)
    {
        using var connection = OpenVersions();
        using var query = Command(connection, null, """
            SELECT seq, kind, id, version, before, at, actor, revert FROM object_changes
            WHERE recorded = 0 AND seq > $after ORDER BY seq LIMIT $limit
            """, ("$after", after), ("$limit", ChangeBatchSize));
        using var reader = query.ExecuteReader();
        var rows = new List<QueuedChange>();
        while (reader.Read())
            rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                DateTime.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                JsonSerializer.Deserialize<StudioChangeActor>(reader.GetString(6), Json)!, reader.GetInt64(7) == 1));
        return rows;
    }

    private void MarkRecorded(QueuedChange change)
    {
        using var connection = OpenVersions();
        using var update = Command(connection, null, """
            UPDATE object_changes SET recorded = 1 WHERE seq = $seq
            """, ("$seq", change.Seq));
        update.ExecuteNonQuery();
    }

    /// <summary>True when the change is recorded or claimed; false defers it to a later drain.</summary>
    private bool RecordChange(QueuedChange queued)
    {
        var (seq, kind, id, version, before, at, actor, revert) = queued;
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
            with { Change = change, ConsequencesShown = actor.ConsequencesShown };
        var places = kind switch
        {
            StudioVersionKinds.TeamMember => new StudioDecisionPlaces { TeamMemberIds = [id] },
            StudioVersionKinds.OwnerPreference when id.Split(':') is [_, var instance] =>
                new StudioDecisionPlaces { TeamMemberIds = [instance] },
            _ => new StudioDecisionPlaces(),
        };
        // A version made current again has a record already; its revert gets its own source.
        var source = revert
            ? StudioDecisionWriter.Source(StudioChanges.Kind, kind, id, version, seq.ToString(CultureInfo.InvariantCulture))
            : StudioDecisionWriter.Source(StudioChanges.Kind, kind, id, version);
        Create(source, ChangeProject(kind, id),
            $"Change {StudioChanges.Label(kind)} {id}", [new("apply", "Applied")], places, step);
        return true;
    }

    internal static string? ChangeProject(string kind, string id) => kind switch
    {
        StudioVersionKinds.Goal => id.Split(':', 2) is [var project, _] ? project : null,
        StudioVersionKinds.Team => StudioVersionIdentity.TeamScopeOf(id)?.ProjectId,
        StudioVersionKinds.Rule => AgentStudio.StudioData.StudioProjectDataPaths.RuleProject(id),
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
            SELECT decision FROM change_claims WHERE kind = $kind AND id = $id AND version = $version LIMIT 1
            """, ("$kind", kind), ("$id", id), ("$version", version));
        return query.ExecuteScalar() as string;
    }

    private static void Claim(SqliteConnection connection, SqliteTransaction transaction, string decision, StudioDecisionStep step)
    {
        if (step.Change is not { AfterVersion: { Length: > 0 } version } change) return;
        using var claim = Command(connection, transaction, """
            INSERT INTO change_claims (kind, id, version, decision) VALUES ($kind, $id, $version, $decision)
            ON CONFLICT(kind, id, version, decision) DO NOTHING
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
        return WithEffects(records.Select(Entry).OfType<StudioChangeEntry>().OrderByDescending(entry => entry.AtUtc));
    }

    /// <summary>Every change and team-change record in a window, newest first.</summary>
    internal IReadOnlyList<StudioChangeEntry> Changes(DateTime after, DateTime through) =>
        WithEffects(ReadWhere("d.source LIKE $key", StudioChanges.Kind + ":%").Concat(TeamDecisions())
            .Select(Entry).OfType<StudioChangeEntry>()
            .Where(entry => entry.AtUtc >= after && entry.AtUtc < through)
            .OrderByDescending(entry => entry.AtUtc));

    private StudioChangeEntry[] WithEffects(IEnumerable<StudioChangeEntry> entries)
    {
        var rows = entries.ToArray();
        if (rows.Length == 0) return rows;
        var effects = EffectSummaries();
        return rows.Select(entry => effects.TryGetValue(entry.DecisionId, out var effect) ? entry with { Effect = effect } : entry)
            .ToArray();
    }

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
