using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    internal async Task<ExecutionLeaseObservation> ReadExecutionLeasesAsync(CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        var now = UtcNow;
        await using var command = Command(connection, """
            SELECT 'coding', l.run_id, t.project_id, t.id, t.task_key,
                   l.runner_id, l.instance_id, r.host_id, l.acquired_at, l.expires_at
              FROM leases l
              JOIN tasks t ON t.id = l.task_id
              JOIN runners r ON r.id = l.runner_id AND r.instance_id = l.instance_id
             WHERE l.status = 'active' AND l.expires_at > $now
            UNION ALL
            SELECT 'review', a.id, t.project_id, t.id, t.task_key,
                   a.executor_id, a.instance_id, a.host_id, a.acquired_at, a.expires_at
              FROM review_attempts a
              JOIN tasks t ON t.id = a.task_id
             WHERE a.status = 'leased' AND a.expires_at > $now
               AND a.executor_id IS NOT NULL AND a.acquired_at IS NOT NULL
            ORDER BY 9 DESC, 2
            LIMIT $limit;
            """, ("$now", Iso(now)), ("$limit", ExecutionLeaseObservation.Limit + 1));
        var attempts = new List<ExecutionAttemptLease>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (attempts.Count == ExecutionLeaseObservation.Limit) return new(now, attempts, Truncated: true);
            attempts.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                Parse(reader.GetString(8)), Parse(reader.GetString(9))));
        }
        return new(now, attempts, Truncated: false);
    }
}
