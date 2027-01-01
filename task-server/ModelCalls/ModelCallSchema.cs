namespace AgentStudio.TaskServer;

internal static partial class ModelCallSchema
{
    internal const int Version = 7;

    public const string AddPricingFacts = """
        ALTER TABLE model_call_revision ADD COLUMN pricing_facts TEXT;
        ALTER TABLE model_call_revision ADD COLUMN catalog_revision TEXT;
        ALTER TABLE model_call_revision ADD COLUMN current_price_revision INTEGER;
        """;

    // AGT-4986: rows written before the team member names use the earlier spelling.
    // Each statement matches only rows that still carry it, so a second run changes nothing.
    // Replay and payload hashes keep the earlier spelling and stay valid.
    public const string TeamMemberNames = """
        UPDATE OR IGNORE model_call_backfill SET source = 'team-member' WHERE source = 'persona';
        UPDATE one_shot_execution SET source_json = json_set(source_json, '$.Step', 'team-member')
         WHERE json_extract(source_json, '$.Step') = 'persona';
        UPDATE one_shot_execution SET source_json = json_set(source_json, '$.Invocation.Kind', 'team-member')
         WHERE json_extract(source_json, '$.Invocation.Kind') = 'persona';
        UPDATE one_shot_execution SET source_json = json_remove(json_set(source_json, '$.Invocation.TeamMember',
                json_extract(source_json, '$.Invocation.Persona')), '$.Invocation.Persona')
         WHERE json_type(source_json, '$.Invocation.Persona') IS NOT NULL;
        """;

    public const string Create = """
        CREATE TABLE IF NOT EXISTS model_call_import (
            workspace_id TEXT NOT NULL,
            project_id TEXT NOT NULL,
            fingerprint TEXT NOT NULL,
            first_received_ms INTEGER NOT NULL,
            actor_id TEXT NOT NULL,
            PRIMARY KEY (workspace_id, project_id, fingerprint)
        );
        CREATE TABLE IF NOT EXISTS model_call (
            id TEXT NOT NULL PRIMARY KEY,
            workspace_id TEXT NOT NULL,
            project_id TEXT NOT NULL,
            fingerprint TEXT NOT NULL,
            task_id TEXT NOT NULL,
            card TEXT NOT NULL,
            run INTEGER NOT NULL,
            ordinal INTEGER NOT NULL,
            happened_at_ms INTEGER NOT NULL,
            current_revision INTEGER NOT NULL,
            UNIQUE (workspace_id, project_id, fingerprint, card, run, ordinal),
            FOREIGN KEY (workspace_id, project_id, fingerprint)
                REFERENCES model_call_import (workspace_id, project_id, fingerprint)
        );
        CREATE INDEX IF NOT EXISTS ix_model_call_scope_time
            ON model_call (workspace_id, project_id, happened_at_ms, id);
        CREATE INDEX IF NOT EXISTS ix_model_call_card_run_time
            ON model_call (workspace_id, project_id, card, run, happened_at_ms, id);
        CREATE TABLE IF NOT EXISTS model_call_revision (
            call_id TEXT NOT NULL REFERENCES model_call (id),
            revision INTEGER NOT NULL,
            received_ms INTEGER NOT NULL,
            kind TEXT NOT NULL,
            model TEXT,
            reasoning_level TEXT,
            service_tier TEXT,
            prompt_tokens INTEGER,
            fresh_input INTEGER,
            cached_input INTEGER,
            output INTEGER,
            reasoning INTEGER,
            total_tokens INTEGER,
            price_status TEXT NOT NULL,
            usd_nanos INTEGER,
            price_evidence TEXT,
            PRIMARY KEY (call_id, revision)
        );
        CREATE TABLE IF NOT EXISTS model_call_price_repair (
            call_id TEXT NOT NULL,
            usage_revision INTEGER NOT NULL,
            price_revision INTEGER NOT NULL CHECK (price_revision > 1),
            received_ms INTEGER NOT NULL,
            actor_id TEXT NOT NULL,
            catalog_revision TEXT NOT NULL,
            price_status TEXT NOT NULL,
            usd_nanos INTEGER,
            price_evidence TEXT,
            PRIMARY KEY (call_id, usage_revision, price_revision),
            FOREIGN KEY (call_id, usage_revision) REFERENCES model_call_revision (call_id, revision)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS model_call_alias (
            workspace_id TEXT NOT NULL,
            project_id TEXT NOT NULL,
            provider TEXT NOT NULL,
            response_alias TEXT NOT NULL,
            call_id TEXT NOT NULL UNIQUE REFERENCES model_call (id),
            PRIMARY KEY (workspace_id, project_id, provider, response_alias)
        );
        CREATE TABLE IF NOT EXISTS codex_call_stream (
            id TEXT PRIMARY KEY,
            workspace_id TEXT NOT NULL,
            project_id TEXT NOT NULL,
            run_id TEXT NOT NULL,
            host_id TEXT NOT NULL,
            runner_id TEXT NOT NULL,
            manifest_hash TEXT NOT NULL,
            cli_version TEXT,
            cgroup_ref TEXT,
            started_ms INTEGER NOT NULL,
            received_ms INTEGER NOT NULL,
            through_sequence INTEGER NOT NULL DEFAULT 0,
            quarantined INTEGER NOT NULL DEFAULT 0,
            observed_ms INTEGER NOT NULL DEFAULT 0,
            last_source_ms INTEGER,
            rejected_frames INTEGER NOT NULL DEFAULT 0,
            gap_from_ms INTEGER,
            gap_until_ms INTEGER,
            state TEXT NOT NULL DEFAULT 'open'
        );
        CREATE INDEX IF NOT EXISTS ix_codex_stream_scope_time
            ON codex_call_stream (workspace_id, project_id, started_ms);
        CREATE INDEX IF NOT EXISTS ix_codex_stream_scope_run
            ON codex_call_stream (workspace_id, project_id, run_id);
        CREATE TABLE IF NOT EXISTS codex_call_delivery (
            stream_id TEXT NOT NULL REFERENCES codex_call_stream (id),
            sequence INTEGER NOT NULL,
            event_hash TEXT NOT NULL,
            disposition TEXT NOT NULL,
            PRIMARY KEY (stream_id, sequence)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS codex_call_conflict (
            stream_id TEXT NOT NULL REFERENCES codex_call_stream (id),
            sequence INTEGER NOT NULL,
            event_hash TEXT NOT NULL,
            PRIMARY KEY (stream_id, sequence, event_hash)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS model_call_provenance (
            stream_id TEXT PRIMARY KEY REFERENCES codex_call_stream(id),
            provenance_json TEXT NOT NULL
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS model_call_review_run (
            number INTEGER PRIMARY KEY,
            attempt_id TEXT NOT NULL UNIQUE
        );
        CREATE TABLE IF NOT EXISTS codex_live_call (
            call_id TEXT PRIMARY KEY REFERENCES model_call (id),
            stream_id TEXT NOT NULL REFERENCES codex_call_stream (id),
            fence INTEGER NOT NULL,
            session_ref TEXT NOT NULL,
            classification_reason TEXT NOT NULL,
            usage_hash TEXT NOT NULL,
            response_alias TEXT,
            historical_id TEXT UNIQUE REFERENCES model_call (id)
        );
        CREATE INDEX IF NOT EXISTS ix_codex_live_stream ON codex_live_call (stream_id);
        CREATE TABLE IF NOT EXISTS model_call_wait_evidence (
            call_id TEXT NOT NULL,
            revision INTEGER NOT NULL,
            operation TEXT NOT NULL,
            observed_step_digest TEXT NOT NULL,
            evidence_revision_digest TEXT NOT NULL,
            PRIMARY KEY (call_id, revision),
            FOREIGN KEY (call_id, revision) REFERENCES model_call_revision (call_id, revision)
        );
        CREATE INDEX IF NOT EXISTS ix_model_call_wait_match
            ON model_call_wait_evidence (observed_step_digest, evidence_revision_digest, operation);
        CREATE TABLE IF NOT EXISTS coverage_receipt (
            workspace_id TEXT NOT NULL,
            project_id TEXT NOT NULL,
            source TEXT NOT NULL,
            receipt_key TEXT NOT NULL,
            task_id TEXT,
            run_id TEXT,
            from_ms INTEGER NOT NULL,
            until_ms INTEGER NOT NULL,
            granularity TEXT NOT NULL,
            fresh_input INTEGER,
            cached_input INTEGER,
            cache_write INTEGER,
            output INTEGER,
            PRIMARY KEY (workspace_id, project_id, source, receipt_key),
            CHECK (until_ms > from_ms)
        );
        CREATE TABLE IF NOT EXISTS one_shot_execution (
            id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL, project_id TEXT NOT NULL,
            task_id TEXT, card TEXT, creation_id TEXT, finished_ms INTEGER NOT NULL,
            source_json TEXT NOT NULL, delivery_hash TEXT NOT NULL,
            granularity TEXT NOT NULL, turn_usage_json TEXT, observed_responses INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_one_shot_execution_scope
            ON one_shot_execution(workspace_id, project_id, finished_ms, id);
        CREATE INDEX IF NOT EXISTS ix_one_shot_pending_creation
            ON one_shot_execution(project_id, creation_id) WHERE task_id IS NULL;
        CREATE TABLE IF NOT EXISTS one_shot_call_source (
            call_id TEXT PRIMARY KEY REFERENCES model_call(id),
            execution_id TEXT NOT NULL REFERENCES one_shot_execution(id),
            response_hash TEXT NOT NULL
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS one_shot_call_conflict (
            execution_id TEXT NOT NULL REFERENCES one_shot_execution(id),
            delivery_hash TEXT NOT NULL,
            PRIMARY KEY(execution_id, delivery_hash)
        ) WITHOUT ROWID;
        """;
}
