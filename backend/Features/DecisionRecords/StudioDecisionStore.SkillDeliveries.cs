using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Shared;
using Microsoft.Data.Sqlite;

namespace AgentStudio.DecisionRecords;

internal sealed record SkillDeliveryEvent(string AttemptId, string TaskKey, string ProjectId, string Mode,
    string RoleId, string SkillId, string? Version, string? Digest, int? EstimatedTokens,
    string Event, string Reason, string Source, DateTimeOffset AtUtc);

internal sealed record SkillDeliveredCard(string ProjectId, string TaskKey, string? Version);

internal sealed record SkillDeliveryPage(IReadOnlyList<SkillDeliveryEvent> Events, int Page, int PageSize,
    long Total, long Delivered);

public sealed partial class StudioDecisionStore
{
    internal void RecordSkillReceipt(string projectId, RunSkillReceipt receipt, DateTimeOffset at)
    {
        var source = receipt.RecordedAt is null ? "imported" : "live";
        RecordSkillEvents(projectId, receipt, candidate => candidate.Reason switch
        {
            RunSkillSelection.Included or RunSkillSelection.RequiredBy => "selected",
            RunSkillSelection.Extension when source == "live"
                || !receipt.Candidates.Any(entry => entry.Reason == RunSkillSelection.OmittedBudget) => "extended",
            _ => "omitted",
        }, null, source, receipt.RecordedAt ?? at);
    }

    internal void RecordSkillEvidence(string projectId, RunSkillDeliveryEvidence evidence)
    {
        if (evidence.Receipt is null || evidence.Event is not ("delivered" or "failed")) return;
        RecordSkillEvents(projectId, evidence.Receipt, _ => evidence.Event, evidence.Reason, "live", evidence.At);
    }

    private void RecordSkillEvents(string projectId, RunSkillReceipt receipt, Func<RunSkillCandidate, string> kind,
        string? reason, string source, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(receipt.AttemptId) || string.IsNullOrWhiteSpace(receipt.TaskKey)
            || string.IsNullOrWhiteSpace(receipt.RoleId) || string.IsNullOrWhiteSpace(receipt.Mode)
            || receipt.Candidates is null || receipt.Candidates.Any(candidate => candidate is null
                || string.IsNullOrWhiteSpace(candidate.SkillId) || string.IsNullOrWhiteSpace(candidate.Reason))) return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (source == "imported")
        {
            using var imported = Command(connection, transaction, """
                INSERT INTO skill_receipt_imports(project_id, attempt_id, revision)
                VALUES ($project, $attempt, $revision) ON CONFLICT DO NOTHING
                """, ("$project", projectId), ("$attempt", receipt.AttemptId), ("$revision", receipt.Revision));
            if (imported.ExecuteNonQuery() == 0) return;
        }
        foreach (var candidate in receipt.Candidates)
        {
            using var insert = Command(connection, transaction, """
                INSERT INTO skill_delivery_events
                    (attempt_id, task_key, project_id, mode, role_id, skill_id, version, digest,
                     estimated_tokens, event, reason, source, at_utc)
                VALUES ($attempt, $task, $project, $mode, $role, $skill, $version, $digest,
                    $tokens, $event, $reason, $source, $at)
                ON CONFLICT(attempt_id, skill_id, digest, event) DO NOTHING
                """, ("$attempt", receipt.AttemptId), ("$task", receipt.TaskKey), ("$project", projectId),
                ("$mode", receipt.Mode), ("$role", receipt.RoleId), ("$skill", candidate.SkillId),
                ("$version", candidate.Version), ("$digest", candidate.ContentDigest ?? ""),
                ("$tokens", candidate.TokenCount), ("$event", kind(candidate)),
                ("$reason", reason ?? candidate.Reason), ("$source", source), ("$at", at.UtcDateTime.ToString("O")));
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    internal void ImportSkillReceipts(TaskInfo task)
    {
        if (_path is null) return;
        var projectId = ProjectForStorage(task.WatchPath) ?? ResolveProject(task.ProjectName)?.Id;
        if (projectId is null) return;
        var directory = TaskPaths.ResultsDir(task.FolderPath);
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "skill-*.json").Order(StringComparer.Ordinal))
        {
            try
            {
                if (RunSkillSelection.IsReceiptFile(path)
                    && JsonSerializer.Deserialize<RunSkillReceipt>(File.ReadAllText(path), Json) is { } receipt)
                    RecordSkillReceipt(projectId, receipt, File.GetLastWriteTimeUtc(path));
                else if (Path.GetFileName(path).StartsWith("skill-delivery-", StringComparison.Ordinal)
                    && JsonSerializer.Deserialize<RunSkillDeliveryEvidence>(File.ReadAllText(path), Json) is { } evidence)
                    RecordSkillEvidence(projectId, evidence);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                SilentCatch.Warn(ex, "Skill delivery evidence could not be read.");
            }
        }
    }

    internal void TryImportSkillReceipts(TaskInfo task)
    {
        try { ImportSkillReceipts(task); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or InvalidOperationException)
        {
            SilentCatch.Warn(ex, "Skill delivery events could not be indexed; the background import retries.");
        }
    }

    internal IReadOnlyList<SkillDeliveredCard> SkillDeliveredCards(string skillId, IReadOnlyList<string> projectIds,
        DateTimeOffset? from, DateTimeOffset? to)
    {
        if (projectIds.Count == 0 || _path is null || !File.Exists(_path)) return [];
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT DISTINCT project_id, task_key, version
            FROM skill_delivery_events
            WHERE skill_id = $skill AND event IN ('delivered', 'extended')
                AND project_id IN (SELECT value FROM json_each($projects))
                AND ($from IS NULL OR at_utc >= $from)
                AND ($to IS NULL OR at_utc <= $to)
            """, ("$skill", skillId), ("$projects", Serialize(projectIds)),
            ("$from", from?.UtcDateTime.ToString("O")), ("$to", to?.UtcDateTime.ToString("O")));
        using var reader = command.ExecuteReader();
        var cards = new List<SkillDeliveredCard>();
        while (reader.Read())
            cards.Add(new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        return cards;
    }

    internal SkillDeliveryPage SkillDeliveries(string skillId, IReadOnlyList<string> projectIds,
        string? version, string? mode, DateTimeOffset? from, DateTimeOffset? to, int page, int pageSize)
    {
        if (projectIds.Count == 0 || _path is null || !File.Exists(_path)) return new([], page, pageSize, 0, 0);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        const string filter = """
            FROM skill_delivery_events WHERE skill_id = $skill
                AND project_id IN (SELECT value FROM json_each($projects))
                AND ($version IS NULL OR version = $version)
                AND ($mode IS NULL OR mode = $mode)
                AND ($from IS NULL OR at_utc >= $from)
                AND ($to IS NULL OR at_utc <= $to)
            """;
        SqliteCommand Query(string sql) => Command(connection, transaction, sql,
            ("$skill", skillId), ("$projects", Serialize(projectIds)), ("$version", version), ("$mode", mode),
            ("$from", from?.UtcDateTime.ToString("O")), ("$to", to?.UtcDateTime.ToString("O")));
        using var counts = Query("SELECT COUNT(*), COUNT(DISTINCT CASE WHEN event IN ('delivered', 'extended') THEN attempt_id END) " + filter);
        using var counter = counts.ExecuteReader();
        counter.Read();
        var total = counter.GetInt64(0);
        var delivered = counter.GetInt64(1);
        counter.Close();
        using var rows = Query("SELECT attempt_id, task_key, project_id, mode, role_id, skill_id, version, digest, estimated_tokens, event, reason, source, at_utc "
            + filter + " ORDER BY at_utc DESC, attempt_id, digest, event LIMIT $limit OFFSET $offset");
        rows.Parameters.AddWithValue("$limit", pageSize);
        rows.Parameters.AddWithValue("$offset", (long)(page - 1) * pageSize);
        using var reader = rows.ExecuteReader();
        var events = new List<SkillDeliveryEvent>();
        while (reader.Read())
            events.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetString(7) is { Length: > 0 } digest ? digest : null,
                reader.IsDBNull(8) ? null : reader.GetInt32(8), reader.GetString(9), reader.GetString(10),
                reader.GetString(11), DateTimeOffset.Parse(reader.GetString(12), System.Globalization.CultureInfo.InvariantCulture)));
        return new(events, page, pageSize, total, delivered);
    }
}
