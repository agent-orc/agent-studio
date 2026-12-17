namespace AgentStudio.Telemetry;

public sealed record CollectorNamespaceCountResponse(string Cluster, string Namespace, long Count);

public sealed partial class TelemetryStore
{
    // At the root, outside the per-project databases and their retention sweep.
    private string CollectorCountsPath => Path.Combine(Root, "collector-counts.sqlite");

    internal IReadOnlyList<CollectorNamespaceCountResponse> ReadCollectorCounts()
    {
        lock (_writeGate)
        {
            using var connection = Open(CollectorCountsPath, create: false, collectorCounts: true);
            if (connection is null) return [];
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT cluster, namespace, point_count FROM unmapped_namespaces ORDER BY cluster, namespace";
            using var reader = command.ExecuteReader();
            var counts = new List<CollectorNamespaceCountResponse>();
            while (reader.Read()) counts.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
            return counts;
        }
    }

    internal void WriteCollectorCounts(string cluster, IReadOnlyDictionary<string, int> counts, string? batchId)
    {
        lock (_writeGate)
        {
            var path = CollectorCountsPath;
            using var connection = Open(path, create: true, collectorCounts: true)!;
            using var transaction = connection.BeginTransaction();
            if (batchId is null || Execute(connection, transaction,
                "INSERT OR IGNORE INTO ingest_commits (id) VALUES ($id)", ("$id", batchId)) != 0)
            {
                foreach (var (ns, count) in counts)
                    Execute(connection, transaction, """
                        INSERT INTO unmapped_namespaces(cluster, namespace, point_count) VALUES ($cluster, $namespace, $count)
                        ON CONFLICT(cluster, namespace) DO UPDATE SET point_count = point_count + excluded.point_count
                        """, ("$cluster", cluster), ("$namespace", ns), ("$count", count));
            }
            transaction.Commit();
            if (batchId is not null) _durability.FlushParentDirectory(path);
        }
    }

    internal void ForgetCollectorCountsBatch(string batchId)
    {
        lock (_writeGate)
        {
            using var connection = Open(CollectorCountsPath, create: false, collectorCounts: true);
            if (connection is not null)
                Execute(connection, null, "DELETE FROM ingest_commits WHERE id = $id", ("$id", batchId));
        }
    }
}
