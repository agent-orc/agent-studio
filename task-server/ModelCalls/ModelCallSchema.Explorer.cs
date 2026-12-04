namespace AgentStudio.TaskServer;

internal static partial class ModelCallSchema
{
    // Bump in the same transaction as the facts exposed by a project snapshot.
    // Immutable provenance and stream context arrive with their call rows.
    internal static string AddExplorer => """
        CREATE TABLE model_call_explorer_revision (
            workspace_id TEXT NOT NULL, project_id TEXT NOT NULL, revision INTEGER NOT NULL,
            PRIMARY KEY (workspace_id, project_id)
        ) WITHOUT ROWID;
        INSERT INTO model_call_explorer_revision
        SELECT workspace_id, project_id, 1 FROM model_call GROUP BY workspace_id, project_id
        UNION
        SELECT workspace_id, project_id, 1 FROM one_shot_execution GROUP BY workspace_id, project_id;
        """ + RevisionTriggers("model_call", "NEW.workspace_id, NEW.project_id", "OLD.workspace_id, OLD.project_id")
            + RevisionTriggers("one_shot_execution", "NEW.workspace_id, NEW.project_id", "OLD.workspace_id, OLD.project_id")
            + RevisionTrigger("model_call_revision", "UPDATE", Owner("NEW"))
            + RevisionTrigger("codex_live_call", "UPDATE", Owner("NEW"))
            + RevisionTrigger("model_call_alias", "INSERT", Owner("NEW"))
            + RevisionTrigger("model_call_provenance", "INSERT", """
                SELECT stream.workspace_id, stream.project_id, 1 FROM codex_call_stream stream
                WHERE stream.id = NEW.stream_id
                  AND EXISTS (SELECT 1 FROM codex_live_call live WHERE live.stream_id = stream.id)
                """);

    private static string Owner(string row) =>
        $"SELECT workspace_id, project_id, 1 FROM model_call WHERE id = {row}.call_id";

    private static string RevisionTriggers(string table, string current, string old) =>
        RevisionTrigger(table, "INSERT", $"VALUES ({current}, 1)") +
        RevisionTrigger(table, "UPDATE", $"VALUES ({current}, 1)") +
        RevisionTrigger(table, "DELETE", $"VALUES ({old}, 1)");

    private static string RevisionTrigger(string table, string action, string scope) => $"""
        CREATE TRIGGER explorer_{table}_{action} AFTER {action} ON {table}
        BEGIN
            INSERT INTO model_call_explorer_revision (workspace_id, project_id, revision) {scope}
            ON CONFLICT (workspace_id, project_id) DO UPDATE SET revision = revision + 1;
        END;
        """;
}
