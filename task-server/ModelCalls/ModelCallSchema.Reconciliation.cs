namespace AgentStudio.TaskServer;

internal static partial class ModelCallSchema
{
    internal const string AddReconciliation = """
        CREATE INDEX ix_model_call_expiry ON model_call(happened_at_ms, id);
        CREATE INDEX ix_model_call_import_fingerprint ON model_call_import(fingerprint);
        CREATE INDEX ix_model_call_import_ref ON model_call(workspace_id, project_id, fingerprint);
        CREATE INDEX ix_model_call_invocation_ref ON one_shot_call_source(execution_id);
        CREATE INDEX ix_model_call_invocation_expiry ON one_shot_execution(finished_ms, id);
        CREATE INDEX ix_model_call_stream_expiry ON codex_call_stream(observed_ms, id);

        ALTER TABLE model_call ADD COLUMN shadowed_in_rollup INTEGER NOT NULL DEFAULT 0;
        CREATE TABLE model_call_seal (
            singleton INTEGER PRIMARY KEY CHECK(singleton = 1),
            before_ms INTEGER NOT NULL
        );
        INSERT INTO model_call_seal VALUES (1, 0);
        CREATE TABLE model_call_stream_seal (
            id TEXT NOT NULL PRIMARY KEY, workspace_id TEXT NOT NULL, project_id TEXT NOT NULL,
            manifest_hash TEXT NOT NULL, through_sequence INTEGER NOT NULL, expires_ms INTEGER NOT NULL
        ) WITHOUT ROWID;
        CREATE INDEX ix_model_call_stream_seal_expiry ON model_call_stream_seal(expires_ms);
        CREATE TABLE model_call_project_erasure (
            workspace_id TEXT NOT NULL, project_id TEXT NOT NULL, before_ms INTEGER NOT NULL,
            PRIMARY KEY(workspace_id, project_id)
        ) WITHOUT ROWID;
        CREATE TABLE model_call_alias_seal (
            workspace_id TEXT NOT NULL, project_id TEXT NOT NULL, alias TEXT NOT NULL,
            expires_ms INTEGER NOT NULL,
            PRIMARY KEY(workspace_id, project_id, alias)
        ) WITHOUT ROWID;
        CREATE INDEX ix_model_call_alias_seal_expiry ON model_call_alias_seal(expires_ms);
        CREATE TABLE model_call_daily (
            workspace_id TEXT NOT NULL, project_id TEXT NOT NULL, day_ms INTEGER NOT NULL,
            card_class TEXT NOT NULL, host_role TEXT NOT NULL, model TEXT NOT NULL, level TEXT NOT NULL,
            step TEXT NOT NULL, cause TEXT NOT NULL, kind TEXT NOT NULL, coverage TEXT NOT NULL,
            responses INTEGER NOT NULL, known_tokens INTEGER NOT NULL, missing_usage INTEGER NOT NULL,
            priced_responses INTEGER NOT NULL, unpriced_tokens INTEGER NOT NULL, usd_nanos INTEGER NOT NULL,
            PRIMARY KEY(workspace_id, project_id, day_ms, card_class, host_role, model, level, step, cause, kind, coverage)
        ) WITHOUT ROWID;
        CREATE TABLE model_call_daily_coverage (
            workspace_id TEXT NOT NULL, project_id TEXT NOT NULL, day_ms INTEGER NOT NULL,
            family TEXT NOT NULL, granularity TEXT NOT NULL, facts INTEGER NOT NULL,
            PRIMARY KEY(workspace_id, project_id, day_ms, family, granularity)
        ) WITHOUT ROWID;
        CREATE TABLE model_call_review_run_watermark (
            singleton INTEGER PRIMARY KEY CHECK(singleton = 1), number INTEGER NOT NULL
        );
        INSERT INTO model_call_review_run_watermark SELECT 1, COALESCE(MAX(number), 0) FROM model_call_review_run;
        CREATE TABLE model_call_card_lifecycle (
            workspace_id TEXT NOT NULL, project_id TEXT NOT NULL, task_id TEXT NOT NULL,
            responses INTEGER NOT NULL, known_tokens INTEGER NOT NULL, missing_usage INTEGER NOT NULL,
            priced_responses INTEGER NOT NULL, unpriced_tokens INTEGER NOT NULL, usd_nanos INTEGER NOT NULL,
            PRIMARY KEY(workspace_id, project_id, task_id)
        ) WITHOUT ROWID;
        CREATE TABLE model_call_rollup_repair (
            workspace_id TEXT NOT NULL, project_id TEXT NOT NULL, day_ms INTEGER NOT NULL,
            revision INTEGER PRIMARY KEY,
            repair_id TEXT NOT NULL, bucket_hash TEXT NOT NULL, catalog_revision TEXT NOT NULL,
            previous_priced INTEGER NOT NULL, previous_unpriced_tokens INTEGER NOT NULL, previous_usd_nanos INTEGER NOT NULL,
            priced INTEGER NOT NULL, unpriced_tokens INTEGER NOT NULL, usd_nanos INTEGER NOT NULL,
            repair_hash TEXT NOT NULL,
            UNIQUE(workspace_id, project_id, day_ms, repair_id)
        );
        CREATE TABLE model_call_backfill (
            workspace_id TEXT NOT NULL, project_id TEXT NOT NULL, source TEXT NOT NULL, source_key TEXT NOT NULL,
            at_ms INTEGER NOT NULL, model TEXT, partition_key TEXT, evidence TEXT NOT NULL,
            unit TEXT NOT NULL, fresh INTEGER, cached INTEGER, cache_write INTEGER, output INTEGER, reported_total INTEGER,
            payload_hash TEXT NOT NULL,
            PRIMARY KEY(workspace_id, project_id, source, source_key)
        ) WITHOUT ROWID;
        CREATE INDEX ix_model_call_backfill_time ON model_call_backfill(workspace_id, project_id, at_ms);
        CREATE INDEX ix_model_call_backfill_partition
            ON model_call_backfill(workspace_id, project_id, partition_key, at_ms) WHERE partition_key IS NOT NULL;
        CREATE INDEX ix_model_call_backfill_expiry ON model_call_backfill(at_ms);
        """;
}
