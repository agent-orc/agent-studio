using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private static bool IsReservedAuthorCheckLog(ArtifactIngestRequest request)
    {
        const string pathPrefix = "results/agent-check/";
        const string pathSuffix = "/full.log";
        const string idSuffix = "_log";
        const int checkIdLength = 35;
        return IsLogArtifactId(request.ArtifactId) || IsLogArtifactId(request.IdempotencyKey)
            || (request.Name is { } name && name.Length == pathPrefix.Length + checkIdLength + pathSuffix.Length
                && name.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(pathSuffix, StringComparison.OrdinalIgnoreCase)
                && IsAuthorCheckId(name.AsSpan(pathPrefix.Length, checkIdLength)));

        static bool IsLogArtifactId(string? value) => value is not null && value.Length == checkIdLength + idSuffix.Length
            && value.EndsWith(idSuffix, StringComparison.OrdinalIgnoreCase)
            && IsAuthorCheckId(value.AsSpan(0, checkIdLength));

        static bool IsAuthorCheckId(ReadOnlySpan<char> value) =>
            value.StartsWith("ac_", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(value[3..], "N", out _);
    }

    public async Task<ArtifactContentDto?> GetArtifactContentAsync(
        string runId,
        string artifactId,
        CancellationToken ct,
        bool includeAuthorCheckLogs = true)
    {
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT a.id, a.run_id, a.name, a.media_type, a.sha256, a.content, a.size_bytes,
                   a.archived, t.id, t.task_key, a.source_path, a.pointer_only, a.object_stored
              FROM artifacts a
              JOIN runs r ON r.id = a.run_id
              JOIN tasks t ON t.id = r.task_id
             WHERE a.run_id = $run AND a.id = $artifact
               AND ($includeChecks = 1 OR NOT EXISTS (
                   SELECT 1 FROM author_checks c WHERE c.log_artifact_id = a.id));
            """, ("$run", runId), ("$artifact", artifactId), ("$includeChecks", includeAuthorCheckLogs ? 1 : 0));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        if (reader.GetInt64(7) != 0)
            throw new ArtifactArchivedException(reader.GetString(0), reader.GetString(8), reader.GetString(9));
        var content = ReadArtifactBytes(reader[5], reader.GetInt64(12) != 0, reader.GetString(4));
        return new ArtifactContentDto(
            reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4), Convert.ToBase64String(content),
            reader.GetInt64(6),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.GetInt64(11) != 0);
    }
}
