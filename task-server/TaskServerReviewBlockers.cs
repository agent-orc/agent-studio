using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.OrchestrationDecisions;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    internal async Task<IReadOnlyList<HostModelAcceptanceDto>> ListHostModelAcceptanceAsync(
        string provider, string? model, string? project, string? executor, bool visual, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(provider)) throw new ArgumentException("A provider is required.");
        var projectId = project is null ? null : (await RequireProjectAsync(project, ct)).ProjectId;
        var hosts = await ListRunnerCapabilitySnapshotsAsync(ct);
        var now = UtcNow;
        await using var connection = await OpenReadyAsync(ct);
        var registered = executor is null ? null : await ReadReviewBlockerRegistrationsAsync(connection, null, ct);
        return hosts.Where(host => executor is null || registered!.TryGetValue((host.RunnerId, host.InstanceId), out var keys)
            && HostModelAcceptance.Eligible(host, executor,
                now, projectId, projectId is not null && RequiresHostProjectPolicy, visual, keys))
            .Select(host => HostModelAcceptance.Project(host, provider, model, now)).ToArray();
    }

    internal async Task<IReadOnlyList<ReviewCapabilityBlockerDto>> ListReviewCapabilityBlockersAsync(
        string project, CancellationToken ct)
    {
        var projectId = (await RequireProjectAsync(project, ct)).ProjectId;
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT a.id, t.task_key, a.capability_blocked_since, a.missing_capabilities_json, f.task_type
              FROM review_attempts a JOIN tasks t ON t.id = a.task_id
              LEFT JOIN task_studio_fields f ON f.task_id = t.id
             WHERE t.project_id = $project AND t.state = '4-auto-review'
               AND a.status = 'queued' AND a.capability_blocked_since <= $cutoff
               AND NOT EXISTS (SELECT 1 FROM review_attempts newer
                  WHERE newer.task_id = a.task_id AND newer.rowid > a.rowid)
             ORDER BY a.capability_blocked_since, a.id;
            """, ("$project", projectId), ("$cutoff", Iso(UtcNow - ReviewCapabilityBlockerAge)));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var blockers = new List<ReviewCapabilityBlockerDto>();
        while (await reader.ReadAsync(ct))
            blockers.Add(ReviewCapabilityBlockerPolicy.Describe(reader.GetString(0), reader.GetString(1),
                Parse(reader.GetString(2)), JsonSerializer.Deserialize<string[]>(reader.GetString(3))!)
                with { TaskType = reader.IsDBNull(4) ? null : reader.GetString(4) });
        return blockers;
    }

    private TimeSpan ReviewCapabilityBlockerAge => TimeSpan.FromMinutes(Math.Max(1, _options.ReviewCapabilityBlockerMinutes));

    internal async Task ObserveReviewCapabilityBlockersAsync(CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        var candidates = new List<(string AttemptId, string SubjectId, string ProjectId, string? Since, string? Missing)>();
        await using (var command = Command(connection, """
            SELECT a.id, a.subject_id, t.project_id, a.capability_blocked_since, a.missing_capabilities_json
              FROM review_attempts a JOIN tasks t ON t.id = a.task_id
             WHERE a.status = 'queued' AND t.state = '4-auto-review'
               AND NOT EXISTS (SELECT 1 FROM review_attempts newer
                  WHERE newer.task_id = a.task_id AND newer.rowid > a.rowid);
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                candidates.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        if (candidates.Count == 0) return;

        var hosts = await ListRunnerCapabilitySnapshotsAsync(ct);
        var now = UtcNow;
        var changes = new List<(string AttemptId, string? Since, string? Missing)>();
        await using (var read = connection.BeginTransaction(deferred: true))
        {
            var registered = await ReadReviewBlockerRegistrationsAsync(connection, read, ct);
            foreach (var candidate in candidates)
            {
                var subject = await ReadReviewSubjectAsync(connection, read, candidate.SubjectId, ct);
                if (subject is null) continue;
                var missing = await MissingFleetReviewCapabilitiesAsync(connection, read, candidate.ProjectId, subject, hosts, registered, now, ct);
                var json = missing.Count == 0 ? null : JsonSerializer.Serialize(missing);
                if (json != candidate.Missing)
                    changes.Add((candidate.AttemptId, json is null ? null : candidate.Since ?? Iso(now), json));
            }
        }
        if (changes.Count == 0) return;
        RequireWritable();
        await InWriteTransactionAsync(async (db, transaction) =>
        {
            foreach (var change in changes)
                await ExecuteAsync(db, """
                    UPDATE review_attempts
                       SET capability_blocked_since = $since, missing_capabilities_json = $missing
                     WHERE id = $attempt AND status = 'queued';
                    """, ct, transaction, ("$attempt", change.AttemptId), ("$since", change.Since), ("$missing", change.Missing));
        }, ct);
    }

    private static async Task<Dictionary<(string Runner, string Instance), IReadOnlySet<string>>> ReadReviewBlockerRegistrationsAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT id, instance_id, capabilities_json FROM runners WHERE status = 'active';
            """, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var registrations = new Dictionary<(string, string), IReadOnlySet<string>>();
        while (await reader.ReadAsync(ct))
            registrations.Add((reader.GetString(0), reader.GetString(1)),
                (JsonSerializer.Deserialize<string[]>(reader.GetString(2), ReviewJson) ?? []).ToHashSet(StringComparer.Ordinal));
        return registrations;
    }

    private async Task<IReadOnlyList<string>> MissingFleetReviewCapabilitiesAsync(SqliteConnection connection,
        SqliteTransaction transaction, string projectId, ReviewSubjectDto subject,
        IReadOnlyList<RunnerCapabilitySnapshotDto> hosts,
        IReadOnlyDictionary<(string Runner, string Instance), IReadOnlySet<string>> registered, DateTime now, CancellationToken ct)
    {
        var refusals = new List<IReadOnlyList<string>>();
        foreach (var host in hosts)
        {
            if (!registered.TryGetValue((host.RunnerId, host.InstanceId), out var keys)
                || !HostModelAcceptance.Eligible(host, CapabilityProtocol.ReviewExecutor, now,
                    projectId, RequiresHostProjectPolicy, registered: keys)
                || subject.Plan.RequireDifferentHostFailureDomain && subject.CodingHostId == host.HostId)
                continue;
            var executor = await WithProvenReviewReadCapabilitiesAsync(connection, transaction,
                new ReviewExecutorRow(host.HostId, keys), host.RunnerId, host.InstanceId, ct);
            var missing = MissingSubjectCapabilities(executor, subject);
            if (missing.Count == 0)
            {
                var advertisedModels = host.Capabilities.Where(capability =>
                    capability.Key.StartsWith("model-acceptance:", StringComparison.Ordinal)).ToArray();
                if (advertisedModels.Length > 0 || _modelRouteAdmission is not null)
                    missing = HostModelAcceptance.ModelKeys(subject.Plan)
                        .Where(key => !advertisedModels.Any(cap => cap.Key == key
                            && cap.FreshUntil > now && cap.AdvertisedStatus == "ready")).ToArray();
            }
            refusals.Add(missing);
        }
        return ReviewCapabilityBlockerPolicy.MissingFromEveryHost(refusals);
    }

    internal async Task<ReviewAttemptDto> ReplanBlockedReviewAsync(
        string project, string attemptId, ReplanBlockedReviewRequest request, string actor, CancellationToken ct)
    {
        RequireWritable();
        var projectId = (await RequireProjectAsync(project, ct)).ProjectId;
        var hosts = await ListRunnerCapabilitySnapshotsAsync(ct);
        ReviewAttemptDto? replacement = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var attempt = await ReadReviewAuthorityAsync(connection, transaction, attemptId, ct);
            var subject = await ReadReviewSubjectAsync(connection, transaction, attempt.SubjectId, ct)
                ?? throw new KeyNotFoundException("Review subject was not found.");
            var blockedSince = await ScalarAsync(connection, """
                SELECT a.capability_blocked_since
                  FROM review_attempts a JOIN tasks t ON t.id = a.task_id
                 WHERE a.id = $attempt AND a.status = 'queued' AND t.project_id = $project
                   AND t.state = '4-auto-review'
                   AND NOT EXISTS (SELECT 1 FROM review_attempts newer
                      WHERE newer.task_id = a.task_id AND newer.rowid > a.rowid)
                   AND NOT EXISTS (SELECT 1 FROM runs newer JOIN runs source ON source.id = $run
                      WHERE newer.task_id = a.task_id AND newer.rowid > source.rowid);
                """, ct, transaction, ("$attempt", attemptId), ("$project", projectId), ("$run", subject.SourceRunId)) as string;
            var now = UtcNow;
            if (blockedSince is null || Parse(blockedSince) > now - ReviewCapabilityBlockerAge)
                throw new TaskServerConflictException("review-blocker-changed", "The review is no longer blocked or the delivery changed.");

            var registered = await ReadReviewBlockerRegistrationsAsync(connection, transaction, ct);
            var missing = await MissingFleetReviewCapabilitiesAsync(connection, transaction, projectId, subject, hosts, registered, now, ct);
            if (missing.Count == 0)
                throw new TaskServerConflictException("review-blocker-changed", "An eligible host can now claim the review.");
            var reason = ReviewCapabilityBlockerPolicy.Reason(missing);
            var template = await ReadProjectReviewPlanAsync(connection, transaction, projectId, ct);
            if (request.Plan is null && template is null)
                throw new TaskServerConflictException("review-routes-unavailable", "The current review routes could not be resolved.");
            var plan = template is null ? subject.Plan
                : ReviewCapabilityBlockerPolicy.ApplyCurrentRoutes(subject.Plan, template.Plan);
            if (request.Plan is { } currentRoutes)
                plan = ReviewCapabilityBlockerPolicy.ApplyCurrentRoutes(plan, currentRoutes);
            var create = new CreateReviewSubjectRequest(subject.TaskId, subject.SourceRunId, subject.RepositoryId,
                subject.RepositoryUrl, subject.ExpectedResultSha, subject.ResultRef, subject.SourceBundleArtifactId,
                subject.SourceBundleSha256, subject.CodingHostId, subject.ReviewPolicyHash,
                ReviewLibraryStepPolicy.Seal(ReviewPlanResourcePolicy.Apply(plan), subject.ExpectedResultSha),
                $"blocked-review-replan:{attemptId}");
            ValidateReviewSubjectRequest(create);

            await ExecuteAsync(connection, """
                UPDATE review_attempts SET status = 'superseded', outcome = 'Superseded',
                       summary = $reason, reported_at = $now
                 WHERE id = $attempt;
                """, ct, transaction, ("$attempt", attemptId), ("$reason", reason), ("$now", Iso(now)));
            var created = await InsertReviewSubjectAsync(connection, transaction, create, actor, ct);
            var replacementId = (string)(await ScalarAsync(connection,
                "SELECT id FROM review_attempts WHERE subject_id = $subject;", ct, transaction, ("$subject", created.SubjectId)))!;
            replacement = ToReviewAttempt(await ReadReviewAuthorityAsync(connection, transaction, replacementId, ct));
            await AuditAsync(connection, transaction, actor, "review.superseded", "review-attempt", attemptId,
                JsonSerializer.Serialize(new { reason, replacementId }), ct);
        }, ct);
        return replacement!;
    }
}
