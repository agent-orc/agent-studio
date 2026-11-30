using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private string PendingWorkspacePushPath => Path.Combine(DataDirectory, "workspace-push.pending.json");
    private string WorkspacePushJournalPath => PendingWorkspacePushPath + ".tmp";
    private IReadOnlyList<GitHubWriteObservation>? _unstagedWorkspacePush;

    // Reserve the journal before Git can advance the remote. Replay reads the flushed file
    // directly, so publishing the evidence does not require another filesystem operation.
    internal FileStream ReserveWorkspacePushJournal()
        => new(WorkspacePushJournalPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);

    internal async Task StageWorkspacePushAsync(FileStream journal, IReadOnlyList<GitHubWriteObservation> observations)
    {
        try
        {
            JsonSerializer.Serialize(journal, observations);
            journal.Flush(flushToDisk: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The remote has already advanced. Retry through SQLite even during shutdown.
            _unstagedWorkspacePush = observations;
            await PersistWorkspacePushAsync(observations, CancellationToken.None);
            _unstagedWorkspacePush = null;
        }
    }

    internal async Task ReplayWorkspacePushAsync(CancellationToken ct)
    {
        if (_unstagedWorkspacePush is { } unstaged)
        {
            await PersistWorkspacePushAsync(unstaged, ct);
            _unstagedWorkspacePush = null;
        }

        await ReplayWorkspacePushFileAsync(PendingWorkspacePushPath, allowIncomplete: false, ct);
        if (File.Exists(WorkspacePushJournalPath))
            await ReplayWorkspacePushFileAsync(WorkspacePushJournalPath, allowIncomplete: true, ct);
    }

    private async Task ReplayWorkspacePushFileAsync(string pending, bool allowIncomplete, CancellationToken ct)
    {
        byte[] payload;
        try
        {
            payload = File.ReadAllBytes(pending);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        if (allowIncomplete && payload.Length == 0)
        {
            File.Delete(pending);
            return;
        }
        GitHubWriteObservation[] observations;
        try
        {
            observations = JsonSerializer.Deserialize<GitHubWriteObservation[]>(payload)
                ?? throw new InvalidDataException("Workspace push observations are missing.");
        }
        catch (JsonException) when (allowIncomplete)
        {
            // An interrupted serialization has no complete acknowledgement.
            File.Delete(pending);
            return;
        }
        await PersistWorkspacePushAsync(observations, ct);
        File.Delete(pending);
    }

    private async Task PersistWorkspacePushAsync(IReadOnlyList<GitHubWriteObservation> observations, CancellationToken ct)
    {
        await InWriteTransactionAsync((connection, transaction) =>
            RecordGitHubWritesAsync(connection, transaction, observations, ct), ct);
    }

    private static async Task RecordGitHubWritesAsync(SqliteConnection connection, SqliteTransaction transaction,
        IEnumerable<GitHubWriteObservation> observations, CancellationToken ct)
    {
        foreach (var observation in observations)
            await ExecuteAsync(connection, """
                INSERT INTO github_write_observations(caller, repository, transport, succeeded_at,
                    fetch_repository, fetch_transport, commits_to_publish)
                VALUES ($caller, $repository, $transport, $at, $fetch_repository, $fetch_transport, $commits)
                ON CONFLICT(caller, repository, transport) DO UPDATE SET
                    succeeded_at = excluded.succeeded_at, fetch_repository = excluded.fetch_repository,
                    fetch_transport = excluded.fetch_transport, commits_to_publish = excluded.commits_to_publish
                WHERE excluded.succeeded_at > github_write_observations.succeeded_at;
                """, ct, transaction, ("$caller", observation.Caller), ("$repository", observation.Target.Repository),
                ("$transport", observation.Target.Transport), ("$at", Iso(observation.SucceededAt.UtcDateTime)),
                ("$fetch_repository", observation.Fetch?.Repository), ("$fetch_transport", observation.Fetch?.Transport),
                ("$commits", observation.CommitsToPublish));
    }

    private async Task<GitHubOperationManifest> ReadGitHubWriteObservationsAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT caller, repository, transport, succeeded_at, fetch_repository, fetch_transport, commits_to_publish
              FROM github_write_observations ORDER BY caller, repository, transport;
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<GitHubWriteObservation>();
        while (await reader.ReadAsync(ct))
        {
            var fetch = reader.IsDBNull(4) ? null : new GitHubOperationTarget(reader.GetString(5), reader.GetString(4));
            result.Add(new(reader.GetString(0), new(reader.GetString(2), reader.GetString(1)),
                Parse(reader.GetString(3)), fetch, reader.IsDBNull(6) ? null : reader.GetInt32(6)));
        }
        return new([], [], result, new Dictionary<string, string>
        {
            ["workspace-export"] = string.IsNullOrWhiteSpace(_options.WorkspaceExportRoot) || !_options.WorkspaceExportPush
                ? "disabled" : "configured",
            ["task-server-ref-gc"] = !_options.ResultRefGcEnabled || _mode is TaskServerMode.ReadOnly or TaskServerMode.Maintenance
                ? "disabled" : "configured",
        }, []);
    }
}
