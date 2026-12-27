namespace AgentStudio.DecisionRecords;

public sealed partial class StudioDecisionStore
{
    /// <summary>Records whose source starts with these identity parts, oldest first, with their source.</summary>
    internal IReadOnlyList<(string Id, string Source)> FindBySourcePrefix(string kind, string identity)
    {
        if (_path is null || !File.Exists(_path)) return [];
        // The JSON identity array without its end, so the next part follows.
        var prefix = StudioDecisionWriter.Source(kind, identity)[..^1] + ",";
        using var connection = Open();
        using var query = Command(connection, null,
            "SELECT id, source FROM decisions WHERE source >= $from AND source < $to ORDER BY rowid",
            ("$from", prefix), ("$to", prefix[..^1] + "-"));
        using var reader = query.ExecuteReader();
        var rows = new List<(string, string)>();
        while (reader.Read()) rows.Add((reader.GetString(0), reader.GetString(1)));
        return rows;
    }
}
