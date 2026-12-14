using System.Globalization;
using Microsoft.Data.Sqlite;

namespace AgentStudio.DecisionRecords;

/// <summary>
/// AGT-4980: the events the Organisation department works on in its next run (owner decision
/// E23). A new change or team-change record queues <c>change</c> in the transaction that writes
/// the record; a window that closes queues <c>window-closed</c> in the transaction that keeps the
/// closed effect. Each team's department marks an event done in the transaction that writes its
/// step, so a repeated run never writes a second expectation or verdict.
/// </summary>
public sealed partial class StudioDecisionStore
{
    private static void QueueWatch(SqliteConnection connection, SqliteTransaction transaction, string decision,
        string kind, DateTime at)
    {
        using var queue = Command(connection, transaction, """
            INSERT INTO change_watch_events (decision, kind, queued_at) VALUES ($decision, $kind, $at)
            ON CONFLICT(decision, kind) DO NOTHING
            """, ("$decision", decision), ("$kind", kind), ("$at", at.ToString("O", CultureInfo.InvariantCulture)));
        queue.ExecuteNonQuery();
    }

    /// <summary>Events the team's department has not handled, change events first, oldest first.</summary>
    internal IReadOnlyList<ChangeWatchEvent> PendingWatchEvents(string team, DateTime since)
    {
        if (_path is null || !File.Exists(_path)) return [];
        using var connection = Open();
        using var query = Command(connection, null, """
            SELECT e.decision, e.kind, e.queued_at FROM change_watch_events e
            WHERE NOT EXISTS (SELECT 1 FROM change_watch_done d
                WHERE d.decision = e.decision AND d.kind = e.kind AND d.team = $team)
            """, ("$team", team));
        using var reader = query.ExecuteReader();
        var rows = new List<ChangeWatchEvent>();
        while (reader.Read())
        {
            var at = DateTime.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            if (at >= since) rows.Add(new(reader.GetString(0), reader.GetString(1), at));
        }
        return rows.OrderBy(row => row.Kind == StudioChangeWatch.ChangeEvent ? 0 : 1).ThenBy(row => row.QueuedAtUtc).ToArray();
    }

    /// <summary>The queued events of one record, for tests and the change record page.</summary>
    internal IReadOnlyList<string> WatchEvents(string decision)
    {
        if (_path is null || !File.Exists(_path)) return [];
        using var connection = Open();
        using var query = Command(connection, null,
            "SELECT kind FROM change_watch_events WHERE decision = $decision ORDER BY kind", ("$decision", decision));
        using var reader = query.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetString(0));
        return rows;
    }

    /// <summary>
    /// Marks an event done for one team and, in the same transaction, writes the department's
    /// step on the change record and the revert proposal it names. A proposal already written for
    /// the change (by another team's department or an interrupted run) is reused. Returns the
    /// proposal's ID, or null.
    /// </summary>
    internal string? FinishWatch(ChangeWatchEvent watched, string team, string outcome, StudioDecisionStep? step = null,
        StudioDecisionWrite? proposal = null)
    {
        using var writing = Writing();
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var proposalId = proposal is null ? null : Write(connection, transaction, proposal);
        if (step is not null)
        {
            if (proposalId is not null && step.Verdict is { } verdict)
                step = step with { Verdict = verdict with { RevertProposalId = proposalId } };
            AddStep(connection, transaction, watched.DecisionId, step.Kind + ":" + team, step);
        }
        using var done = Command(connection, transaction, """
            INSERT INTO change_watch_done (decision, kind, team, outcome) VALUES ($decision, $kind, $team, $outcome)
            ON CONFLICT(decision, kind, team) DO NOTHING
            """, ("$decision", watched.DecisionId), ("$kind", watched.Kind), ("$team", team), ("$outcome", outcome));
        done.ExecuteNonQuery();
        transaction.Commit();
        return proposalId;
    }

    /// <summary>The change records the team's department wrote an expected effect for.</summary>
    internal IReadOnlyList<StudioDecisionRecord> WatchedChanges(string team) =>
        ReadWhere("""
            EXISTS (SELECT 1 FROM change_watch_done w WHERE w.decision = d.id AND w.team = $key
                AND w.kind = 'change' AND w.outcome = 'expected')
            """, team);

    /// <summary>Every revert proposal of the Organisation departments, newest first.</summary>
    internal IReadOnlyList<StudioDecisionRecord> RevertProposals() =>
        ReadWhere("d.source LIKE $key", StudioChangeWatch.RevertProposalKind + ":%");

    /// <summary>
    /// The addressee's answer to an open revert proposal. <paramref name="apply"/> runs inside the
    /// transaction, so a failed undo leaves the proposal open; change records it writes drain after
    /// the commit. False when the proposal was already decided.
    /// </summary>
    internal bool DecideRevert(StudioDecisionRecord record, StudioDecisionStep step, Action? apply = null)
    {
        using var writing = Writing();
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var decided = Command(connection, transaction,
            "SELECT 1 FROM decision_steps WHERE id = $id AND operation = $operation",
            ("$id", record.Id), ("$operation", StudioChangeWatch.RevertDecisionKind));
        if (decided.ExecuteScalar() is not null) return false;
        apply?.Invoke();
        AddStep(connection, transaction, record.Id, StudioChangeWatch.RevertDecisionKind, step);
        transaction.Commit();
        return true;
    }
}
