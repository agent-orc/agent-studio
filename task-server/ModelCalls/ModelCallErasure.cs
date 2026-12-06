using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore
{
    internal async Task<ModelCallProjectErasure> EraseProjectAsync(
        ProjectDto project, ModelCallProjectErasure request, CancellationToken ct)
    {
        if (request.BeforeMs <= 0 || request.BeforeMs > clock.GetUtcNow().ToUnixTimeMilliseconds())
            throw new ArgumentException("Supply an erasure boundary in the past.");

        await writer.WaitAsync(ct);
        try
        {
            await using var connection = await OpenAsync(ct);
            await using (var privacy = Command(connection, null, "PRAGMA secure_delete = ON;"))
                await privacy.ExecuteNonQueryAsync(ct);
            using var transaction = connection.BeginTransaction();
            // The erasure fence, all dependent rows and the acknowledgement share one commit.
            await using var erase = Command(connection, transaction, """
                INSERT INTO model_call_project_erasure VALUES ($workspace, $project, $until)
                ON CONFLICT DO UPDATE SET before_ms = MAX(before_ms, excluded.before_ms);
                CREATE TEMP TABLE expiry_calls AS
                    SELECT id, workspace_id, project_id, fingerprint FROM model_call
                     WHERE workspace_id = $workspace AND project_id = $project AND happened_at_ms < $until;
                """ + DeleteCalls + """
                CREATE TEMP TABLE expiry_streams AS
                    SELECT id FROM codex_call_stream WHERE workspace_id = $workspace AND project_id = $project
                      AND started_ms < $until AND NOT EXISTS (SELECT 1 FROM codex_live_call WHERE stream_id = codex_call_stream.id);
                CREATE TEMP TABLE expiry_invocations AS
                    SELECT id FROM one_shot_execution WHERE workspace_id = $workspace AND project_id = $project
                      AND finished_ms < $until;
                """ + DeleteSources + """
                DELETE FROM model_call_backfill WHERE workspace_id = $workspace AND project_id = $project AND at_ms < $until;
                DELETE FROM coverage_receipt WHERE workspace_id = $workspace AND project_id = $project AND from_ms < $until;
                DELETE FROM model_call_stream_seal WHERE workspace_id = $workspace AND project_id = $project;
                DELETE FROM model_call_alias_seal WHERE workspace_id = $workspace AND project_id = $project;
                DELETE FROM model_call_daily_coverage WHERE workspace_id = $workspace AND project_id = $project AND day_ms < $until;
                DELETE FROM model_call_daily WHERE workspace_id = $workspace AND project_id = $project AND day_ms < $until;
                DELETE FROM model_call_rollup_repair WHERE workspace_id = $workspace AND project_id = $project AND day_ms < $until;
                DELETE FROM model_call_card_lifecycle WHERE workspace_id = $workspace AND project_id = $project;
                DROP TABLE expiry_calls;
                DROP TABLE expiry_streams;
                DROP TABLE expiry_invocations;
                """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId), ("$until", request.BeforeMs));
            await erase.ExecuteNonQueryAsync(ct);
            transaction.Commit();
            return request;
        }
        finally { writer.Release(); }
    }
}
