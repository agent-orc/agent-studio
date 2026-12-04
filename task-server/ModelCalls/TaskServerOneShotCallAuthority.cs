using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

internal sealed record OneShotCallAuthority(string Workspace, string Project, string? Task, string? Card,
    long ClaimedAtMs, long DeadlineMs, OneShotCallSource Source);

internal sealed record OneShotCreationLink(string CreationId, string TaskId, string Card);

public sealed partial class TaskServerStore
{
    private const string OneShotLedgerTables = """
        CREATE TABLE IF NOT EXISTS one_shot_call_context(
            job_id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL, project_id TEXT NOT NULL,
            task_id TEXT, card TEXT, actor_id TEXT NOT NULL, prompt_hash TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS one_shot_call_claim(
            job_id TEXT NOT NULL, token_hash TEXT NOT NULL, runner_id TEXT NOT NULL, instance_id TEXT NOT NULL,
            principal_id TEXT NOT NULL, authority_json TEXT NOT NULL, expires_at TEXT NOT NULL,
            PRIMARY KEY(job_id, token_hash)
        );
        CREATE INDEX IF NOT EXISTS ix_one_shot_call_claim_expiry ON one_shot_call_claim(expires_at);
        CREATE TABLE IF NOT EXISTS one_shot_prompt_key(
            workspace_id TEXT PRIMARY KEY, secret BLOB NOT NULL
        );
        CREATE TABLE IF NOT EXISTS one_shot_creation_link(
            project_id TEXT NOT NULL, creation_id TEXT NOT NULL, task_id TEXT NOT NULL, card TEXT NOT NULL,
            PRIMARY KEY(project_id, creation_id)
        );
        """;

    internal static string? CreationId(string? value) => value is null ? null
        : Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty
            ? id.ToString("N") : throw new ArgumentException("The creation correlation must be a nonempty UUID.");

    private async Task RecordOneShotContextAsync(SqliteConnection connection, SqliteTransaction transaction,
        string jobId, OneShotJobRequest request, string actor, CancellationToken ct)
    {
        if (request.Ledger is not { } context) return;
        var workspace = context.Workspace;
        string? project = null, task = null, card = null;
        if (context.Project is { } projectIdentity)
        {
            await using var find = Command(connection, $"""
                SELECT id, workspace_id FROM projects WHERE id = {ProjectIdentityToIdSql};
                """, transaction, ("$project", projectIdentity));
            await using var row = await find.ExecuteReaderAsync(ct);
            if (await row.ReadAsync(ct))
            {
                project = row.GetString(0);
                if (workspace is not null && workspace != row.GetString(1))
                    throw new ArgumentException("The project does not belong to the supplied workspace.");
                workspace = row.GetString(1);
            }
        }
        if (project is null && workspace is not null && await ScalarAsync(connection,
            "SELECT id FROM workspaces WHERE id = $workspace;", ct, transaction, ("$workspace", workspace)) is null)
            throw new ArgumentException("The one-shot workspace was not found.");

        if (workspace is null)
            workspace = await ScalarAsync(connection, """
                SELECT CASE WHEN COUNT(*) = 1 THEN MIN(id) END FROM workspaces;
                """, ct, transaction) as string;

        if (project is not null && context.Task is { } identity)
        {
            await using var find = Command(connection, """
                SELECT id, task_key FROM tasks WHERE project_id = $project AND (id = $task OR task_key = upper($task))
                ORDER BY CASE WHEN id = $task THEN 0 ELSE 1 END LIMIT 1;
                """, transaction, ("$project", project), ("$task", identity));
            await using var row = await find.ExecuteReaderAsync(ct);
            if (await row.ReadAsync(ct))
            {
                task = row.GetString(0);
                card = row.GetString(1);
            }
        }

        // Preserve unresolved work at the scope the server can verify.
        workspace ??= "";
        await ExecuteAsync(connection, """
            INSERT INTO one_shot_prompt_key(workspace_id, secret) VALUES ($workspace, $secret)
            ON CONFLICT(workspace_id) DO NOTHING;
            """, ct, transaction, ("$workspace", workspace), ("$secret", RandomNumberGenerator.GetBytes(32)));
        var key = (byte[])(await ScalarAsync(connection,
            "SELECT secret FROM one_shot_prompt_key WHERE workspace_id = $workspace;", ct, transaction,
            ("$workspace", workspace)))!;
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new { request.Prompt, request.Images });
        var hash = Convert.ToHexStringLower(HMACSHA256.HashData(key, manifest));
        await ExecuteAsync(connection, """
            INSERT INTO one_shot_call_context(job_id, workspace_id, project_id, task_id, card, actor_id, prompt_hash)
            VALUES ($job, $workspace, $project, $task, $card, $actor, $hash);
            """, ct, transaction, ("$job", jobId), ("$workspace", workspace), ("$project", project ?? ""),
            ("$task", task), ("$card", card), ("$actor", context.Actor ?? actor), ("$hash", $"launch-hmac-v1:{hash}"));
    }

    private async Task<bool> RecordOneShotClaimAsync(SqliteConnection connection, SqliteTransaction transaction,
        string job, string token, OneShotJobClaimRequest claim, OneShotJobRequest request, string principal,
        DateTime claimedAt, CancellationToken ct)
    {
        if (request.Ledger is not { } context) return false;
        OneShotCallAuthority authority;
        var deadline = claimedAt.AddSeconds(request.TimeoutSeconds + 20);
        static long Milliseconds(DateTime instant) => new DateTimeOffset(instant).ToUnixTimeMilliseconds();
        await using (var find = Command(connection, """
            SELECT c.workspace_id, c.project_id, c.task_id, c.card, c.actor_id, c.prompt_hash, r.host_id
              FROM one_shot_call_context c JOIN runners r ON r.id = $runner WHERE c.job_id = $job;
            """, transaction, ("$runner", claim.RunnerId), ("$job", job)))
        await using (var row = await find.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct)) return false;
            authority = new(row.GetString(0), row.GetString(1), row.IsDBNull(2) ? null : row.GetString(2),
                row.IsDBNull(3) ? null : row.GetString(3), Milliseconds(claimedAt), Milliseconds(deadline),
                new(job, claim.RunnerId, row.GetString(6), request.Cli, request.Model, request.ThinkingLevel,
                    context.Step, context.Consumer, row.GetString(4), row.GetString(5), context.Template,
                    CreationId(context.CreationId), "unknown", context.CardClass, context.CardMode,
                    context.Invocation is { } invocation ? invocation with
                    {
                        Workspace = row.GetString(0),
                        Project = row.GetString(1),
                        Task = row.IsDBNull(2) ? null : row.GetString(2),
                        Actor = row.GetString(4),
                    } : null));
        }
        await ExecuteAsync(connection, """
            INSERT INTO one_shot_call_claim(job_id, token_hash, runner_id, instance_id, principal_id, authority_json, expires_at)
            VALUES ($job, $token, $runner, $instance, $principal, $authority, $expires);
            """, ct, transaction, ("$job", job), ("$token", OneShotTokenHash(token)), ("$runner", claim.RunnerId),
            ("$instance", claim.InstanceId), ("$principal", principal),
            ("$authority", JsonSerializer.Serialize(authority)), ("$expires", Iso(deadline.AddDays(180))));
        return true;
    }

    internal async Task<OneShotCallAuthority?> AuthorizeOneShotLedgerAsync(OneShotLedgerDelivery delivery,
        string principal, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        var json = await ScalarAsync(connection, """
            SELECT authority_json FROM one_shot_call_claim
             WHERE job_id = $job AND token_hash = $token AND runner_id = $runner AND instance_id = $instance
               AND principal_id = $principal AND expires_at >= $now;
            """, ct, ("$job", delivery.JobId), ("$token", OneShotTokenHash(delivery.ClaimToken)),
            ("$runner", delivery.RunnerId), ("$instance", delivery.InstanceId),
            ("$principal", principal), ("$now", Iso(UtcNow))) as string;
        return json is null ? null : JsonSerializer.Deserialize<OneShotCallAuthority>(json);
    }

    internal static string OneShotTokenHash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal async Task<IReadOnlyList<OneShotCreationLink>> ReadOneShotCreationLinksAsync(string project,
        IReadOnlyList<string> correlations, CancellationToken ct)
    {
        var links = new List<OneShotCreationLink>();
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT creation_id, task_id, card FROM one_shot_creation_link
             WHERE project_id = $project AND creation_id IN (SELECT value FROM json_each($ids));
            """, ("$project", project), ("$ids", JsonSerializer.Serialize(correlations)));
        await using var rows = await command.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
            links.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2)));
        return links;
    }
}
