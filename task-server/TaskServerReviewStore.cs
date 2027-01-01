using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;
using TaskStates = AgentStudio.Shared.TaskStates;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private static readonly JsonSerializerOptions ReviewJson = new(JsonSerializerDefaults.Web);

    /// <summary>Rows read per page when selecting a review claim candidate.</summary>
    private const int ClaimCandidatePageSize = 32;

    /// <summary>AGT-2987: last time each unclaimable attempt was logged; one line per attempt per hour.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _unclaimableReviewLoggedAt =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Wire token for the distinct terminal of a review whose only failing gate
    /// was already red on the integration branch (AGT-2819).
    /// </summary>
    private const string IntegrationBranchDefectOutcome = "IntegrationBranchDefect";

    internal async Task ApplyReviewMigrationAsync(SqliteConnection connection, CancellationToken ct)
    {
        await AddColumnIfMissingAsync(connection, "result_handoffs", "repository_url", "TEXT", ct);
        await AddColumnIfMissingAsync(connection, "runs", "result_sha", "TEXT", ct);
        await AddColumnIfMissingAsync(connection, "runs", "repository_id", "TEXT", ct);
        await AddColumnIfMissingAsync(connection, "runs", "repository_url", "TEXT", ct);
        await AddColumnIfMissingAsync(connection, "runs", "result_ref", "TEXT", ct);
        await AddColumnIfMissingAsync(connection, "runs", "source_bundle_artifact_id", "TEXT", ct);
        await AddColumnIfMissingAsync(connection, "runs", "source_bundle_sha256", "TEXT", ct);
        await AddColumnIfMissingAsync(connection, "runs", "coding_host_id", "TEXT", ct);
        // SM-11: the authenticated principal that claimed the coding attempt.
        await AddColumnIfMissingAsync(connection, "runs", "claim_principal_id", "TEXT", ct);
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS review_subjects(
                id TEXT PRIMARY KEY,
                task_id TEXT NOT NULL REFERENCES tasks(id),
                source_run_id TEXT NOT NULL REFERENCES runs(id),
                repository_id TEXT NOT NULL,
                repository_url TEXT,
                expected_result_sha TEXT NOT NULL,
                result_ref TEXT,
                source_bundle_artifact_id TEXT,
                source_bundle_sha256 TEXT,
                coding_host_id TEXT,
                review_policy_hash TEXT NOT NULL,
                plan_json TEXT NOT NULL,
                idempotency_key TEXT NOT NULL UNIQUE,
                created_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS review_fence_counters(
                subject_id TEXT PRIMARY KEY REFERENCES review_subjects(id),
                last_fence INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS review_attempts(
                id TEXT PRIMARY KEY,
                subject_id TEXT NOT NULL REFERENCES review_subjects(id),
                task_id TEXT NOT NULL REFERENCES tasks(id),
                attempt_number INTEGER NOT NULL,
                status TEXT NOT NULL,
                executor_id TEXT,
                instance_id TEXT,
                host_id TEXT,
                lease_id TEXT,
                fence INTEGER NOT NULL DEFAULT 0,
                acquired_at TEXT,
                expires_at TEXT,
                report_id TEXT,
                report_json TEXT,
                report_sha256 TEXT,
                report_idempotency_key TEXT UNIQUE,
                outcome TEXT,
                failure_classification TEXT,
                summary TEXT,
                reported_at TEXT,
                cleanup_idempotency_key TEXT UNIQUE,
                cleaned_at TEXT,
                port_base INTEGER,
                resource_namespace TEXT,
                created_at TEXT NOT NULL,
                UNIQUE(subject_id, attempt_number)
            );
            CREATE TABLE IF NOT EXISTS review_diagnosis_grades(
                attempt_id TEXT PRIMARY KEY REFERENCES review_attempts(id),
                task_id TEXT NOT NULL REFERENCES tasks(id),
                result_sha TEXT NOT NULL,
                grade_json TEXT NOT NULL,
                terminal_state TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_review_diagnosis_grades_result
                ON review_diagnosis_grades(task_id, result_sha);
            CREATE TABLE IF NOT EXISTS model_call_review_claims(
                lease_id TEXT PRIMARY KEY,
                attempt_id TEXT NOT NULL REFERENCES review_attempts(id) ON DELETE CASCADE,
                executor_id TEXT NOT NULL,
                principal_id TEXT NOT NULL,
                instance_id TEXT NOT NULL,
                host_id TEXT NOT NULL,
                fence INTEGER NOT NULL,
                acquired_at TEXT NOT NULL,
                provenance_json TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS model_call_coding_causes(
                run_id TEXT PRIMARY KEY REFERENCES runs(id) ON DELETE CASCADE,
                trigger_json TEXT NOT NULL,
                conflict_json TEXT
            );
            CREATE TABLE IF NOT EXISTS review_deliveries(
                delivery_key TEXT PRIMARY KEY,
                attempt_id TEXT NOT NULL REFERENCES review_attempts(id),
                operation TEXT NOT NULL,
                payload_sha256 TEXT NOT NULL,
                response_json TEXT,
                created_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS runner_review_restarts(
                runner_id TEXT PRIMARY KEY REFERENCES runners(id) ON DELETE CASCADE,
                instance_id TEXT NOT NULL,
                restarted_at TEXT NOT NULL,
                reviews_lost INTEGER NOT NULL CHECK(reviews_lost >= 0)
            );
            CREATE INDEX IF NOT EXISTS ix_review_attempts_status_created
                ON review_attempts(status, created_at);
            CREATE INDEX IF NOT EXISTS ix_review_attempts_subject
                ON review_attempts(subject_id, attempt_number);
            CREATE INDEX IF NOT EXISTS ix_review_attempts_task
                ON review_attempts(task_id);
            """, ct);
        await AddColumnIfMissingAsync(connection, "review_attempts", "capability_blocked_since", "TEXT", ct);
        await AddColumnIfMissingAsync(connection, "review_attempts", "missing_capabilities_json", "TEXT", ct);
        await AddColumnIfMissingAsync(connection, "review_attempts", "port_base", "INTEGER", ct);
        await AddColumnIfMissingAsync(connection, "review_attempts", "resource_namespace", "TEXT", ct);
        await AddColumnIfMissingAsync(connection, "review_deliveries", "response_json", "TEXT", ct);
        await ExecuteAsync(connection, """
            UPDATE review_subjects
               SET coding_host_id = (
                   SELECT COALESCE(r.coding_host_id, runner.host_id)
                     FROM runs r LEFT JOIN runners runner ON runner.id = r.runner_id
                    WHERE r.id = review_subjects.source_run_id)
             WHERE coding_host_id IS NULL;
            """, ct);
        await BackfillReviewResourceNamespacesAsync(connection, ct);
    }

    private static async Task BackfillReviewResourceNamespacesAsync(
        SqliteConnection connection,
        CancellationToken ct)
    {
        var missing = new List<(string AttemptId, long Fence)>();
        await using (var command = Command(connection, """
            SELECT id, fence
              FROM review_attempts
             WHERE lease_id IS NOT NULL
               AND fence > 0
               AND (resource_namespace IS NULL OR trim(resource_namespace) = '');
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                missing.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        foreach (var attempt in missing)
        {
            await ExecuteAsync(
                connection,
                "UPDATE review_attempts SET resource_namespace = $namespace WHERE id = $attempt;",
                ct,
                ("$namespace", ResourceNamespace(attempt.AttemptId, attempt.Fence)),
                ("$attempt", attempt.AttemptId));
        }
    }

    public async Task<ReviewSubjectDto> CreateReviewSubjectAsync(
        CreateReviewSubjectRequest request,
        string actorId,
        CancellationToken ct)
    {
        RequireWritable();
        request = request with
        {
            Plan = ReviewLibraryStepPolicy.Seal(
                ReviewPlanResourcePolicy.Apply(request.Plan), request.ExpectedResultSha),
        };
        ValidateReviewSubjectRequest(request);
        ReviewSubjectDto? result = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var replay = await ReadReviewSubjectByIdempotencyAsync(
                connection, transaction, request.IdempotencyKey, ct);
            if (replay is not null)
            {
                ValidateReviewSubjectReplay(replay, request);
                result = replay;
                return;
            }

            await using (var command = Command(connection, """
                SELECT r.task_id, r.status, r.result_sha, r.repository_id, r.repository_url,
                       r.result_ref, r.source_bundle_artifact_id, r.source_bundle_sha256, t.state,
                       COALESCE(r.coding_host_id, runner.host_id)
                  FROM runs r
                  JOIN tasks t ON t.id = r.task_id
                  LEFT JOIN runners runner ON runner.id = r.runner_id
                 WHERE r.id = $run;
                """, transaction, ("$run", request.SourceRunId)))
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) throw new KeyNotFoundException("Source coding run was not found.");
                if (!string.Equals(reader.GetString(0), request.TaskId, StringComparison.Ordinal))
                    throw new TaskServerConflictException("review-subject-mismatch", "Source run belongs to a different task.");
                if (reader.GetString(1) is "running" or "process-unknown")
                    throw new TaskServerConflictException("coding-attempt-not-terminal", "Source coding attempt is not terminal.");
                if (!string.Equals(reader.IsDBNull(2) ? null : reader.GetString(2), request.ExpectedResultSha, StringComparison.OrdinalIgnoreCase))
                    throw new TaskServerConflictException("result-sha-mismatch", "Expected review SHA does not match the fenced coding result.");
                if (!string.Equals(reader.IsDBNull(3) ? null : reader.GetString(3), request.RepositoryId, StringComparison.Ordinal))
                    throw new TaskServerConflictException("repository-mismatch", "Review repository identity does not match the fenced coding result.");
                if (!string.Equals(reader.GetString(8), "4-auto-review", StringComparison.Ordinal))
                    throw new TaskServerConflictException("task-not-auto-review", "Review subjects can only be created in Auto Review.");
                ValidateOptionalSourceField(reader, 4, request.RepositoryUrl, "repository URL");
                ValidateOptionalSourceField(reader, 5, request.ResultRef, "result ref");
                ValidateOptionalSourceField(reader, 6, request.SourceBundleArtifactId, "source bundle artifact");
                ValidateOptionalSourceField(reader, 7, request.SourceBundleSha256, "source bundle digest");
                var codingHost = reader.IsDBNull(9) ? null : reader.GetString(9);
                if (codingHost is not null && request.CodingHostId is not null
                    && !string.Equals(codingHost, request.CodingHostId, StringComparison.Ordinal))
                    throw new TaskServerConflictException("coding-host-mismatch", "Review coding host does not match the source run executor host.");
                request = request with { CodingHostId = codingHost ?? request.CodingHostId };
            }

            if (request.Plan.BriefSha256 is { } briefHash)
            {
                var currentBriefHash = await CurrentBriefHashAsync(
                    connection, transaction, request.TaskId, ct);
                if (!string.Equals(briefHash, currentBriefHash, StringComparison.OrdinalIgnoreCase))
                    throw new TaskServerConflictException(
                        "concept-brief-changed",
                        $"The concept review plan targets authored brief version {briefHash}, but the current brief is {currentBriefHash ?? "missing"}.");
            }

            result = await InsertReviewSubjectAsync(connection, transaction, request, actorId, ct);
        }, ct);
        return result!;
    }

    /// <summary>
    /// Inserts one validated review subject and its first queued attempt. The
    /// caller owns validation against the fenced coding result.
    /// </summary>
    private async Task<ReviewSubjectDto> InsertReviewSubjectAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CreateReviewSubjectRequest request,
        string actorId,
        CancellationToken ct)
    {
        var subjectId = $"rsub_{Guid.NewGuid():N}";
        var attemptId = $"rat_{Guid.NewGuid():N}";
        var now = UtcNow;
        // AGT-3408: a repository GitHub reports as private is never planned as public.
        if (!request.Plan.PrivateRepository && ReportedRepositoryPrivate?.Invoke(request.RepositoryUrl) == true)
            request = request with { Plan = request.Plan with { PrivateRepository = true } };
        var planJson = JsonSerializer.Serialize(request.Plan, ReviewJson);
        await ExecuteAsync(connection, """
            INSERT INTO review_subjects(
                id, task_id, source_run_id, repository_id, repository_url,
                expected_result_sha, result_ref, source_bundle_artifact_id,
                source_bundle_sha256, coding_host_id, review_policy_hash,
                plan_json, idempotency_key, created_at)
            VALUES (
                $id, $task, $run, $repository, $url, $sha, $ref, $bundle,
                $bundleSha, $codingHost, $policy, $plan, $key, $now);
            INSERT INTO review_attempts(
                id, subject_id, task_id, attempt_number, status, created_at)
            VALUES ($attempt, $id, $task, 1, 'queued', $now);
            """, ct, transaction,
            ("$id", subjectId), ("$task", request.TaskId), ("$run", request.SourceRunId),
            ("$repository", request.RepositoryId), ("$url", request.RepositoryUrl),
            ("$sha", request.ExpectedResultSha.ToLowerInvariant()), ("$ref", request.ResultRef),
            ("$bundle", request.SourceBundleArtifactId), ("$bundleSha", request.SourceBundleSha256),
            ("$codingHost", request.CodingHostId), ("$policy", request.ReviewPolicyHash),
            ("$plan", planJson), ("$key", request.IdempotencyKey), ("$now", Iso(now)),
            ("$attempt", attemptId));
        await AuditAsync(connection, transaction, actorId, "review.subject-created", "review-subject", subjectId,
            JsonSerializer.Serialize(new
            {
                request.TaskId,
                request.SourceRunId,
                request.RepositoryId,
                request.ExpectedResultSha,
                attemptId,
            }), ct);
        return new ReviewSubjectDto(
            subjectId, request.TaskId, request.SourceRunId, request.RepositoryId,
            request.RepositoryUrl, request.ExpectedResultSha.ToLowerInvariant(), request.ResultRef,
            request.SourceBundleArtifactId, request.SourceBundleSha256, request.CodingHostId,
            request.ReviewPolicyHash, request.Plan, now);
    }

    public async Task<ReviewClaimResponse> ClaimReviewAsync(
        ReviewClaimRequest request,
        string actorId,
        CancellationToken ct,
        string? claimantPrincipalId = null)
    {
        RequireAdmission();
        ReviewClaimResponse? response = null;
        // Every unclaimable attempt, not only the ones the response names.
        IReadOnlyList<ReviewUnclaimableAttemptDto> unclaimableToLog = [];
        if (request.AvailableSlots > 0) await StartWorkspaceQuotaRefreshAsync(QuotaClaimKind.Review, actorId, ct);
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var executor = await WithProvenReviewReadCapabilitiesAsync(
                connection,
                transaction,
                await ReadReviewExecutorAsync(connection, transaction, request.ExecutorId, request.InstanceId, ct),
                request.ExecutorId,
                request.InstanceId,
                ct);
            await SupersedeUnclaimableReviewAttemptsAsync(
                connection,
                transaction,
                actorId,
                "claim-guard",
                taskId: null,
                ct);
            var capabilityAdmission = await EvaluateCapabilityAdmissionAsync(
                connection,
                transaction,
                request.ExecutorId,
                executor.HostId,
                request.RequiredCapabilities,
                ct);
            if (!capabilityAdmission.Eligible)
            {
                response = ReviewClaimEmptyResponses.Empty(
                    ReviewClaimEmptyReasons.CapabilityAdmission,
                    capabilityAdmission.Message ?? "Review executor capability admission is closed.")
                    with { AdmissionReason = capabilityAdmission.Reason };
                return;
            }
            if (request.AvailableSlots <= 0)
            {
                response = ReviewClaimEmptyResponses.Empty(
                    ReviewClaimEmptyReasons.NoAvailableSlot,
                    "Review executor has no available slot.");
                return;
            }
            var capacity = await ReadPhysicalCapacityAsync(connection, transaction, executor.HostId, ct);
            var occupied = await ReadHostReservationsAsync(connection, transaction, capacity?.HostId ?? executor.HostId,
                capacity?.PhysicalReservation is not null, ct);
            var reservation = await EvaluateHostReservationAsync(connection, transaction, executor.HostId, request.ExecutorId,
                ReservationRole.Review, request.RuntimeCapacityAppliedVersion, capacity, occupied, ct,
                physicalLaunchReady: request.PhysicalLaunchReady);
            if (!reservation.Admission.Admitted)
            {
                response = ReviewClaimEmptyResponses.Empty(
                    ReviewClaimEmptyReasons.CapabilityAdmission,
                    reservation.Admission.Message ?? "Review host capacity admission is closed.")
                    with
                    {
                        AdmissionReason = reservation.Admission.Reason,
                        RuntimeCapacity = CapacityForRoleHost(capacity, executor.HostId),
                    };
                return;
            }
            if (!await AuthorCheckHostHasRoomAsync(connection, transaction, executor.HostId, ct))
            {
                response = ReviewClaimEmptyResponses.Empty(ReviewClaimEmptyReasons.NoAvailableSlot,
                    "The physical host has no free review slot.");
                return;
            }
            if (RequiresHostProjectPolicy
                && await ReadHostProjectPolicyAsync(connection, transaction, executor.HostId, ct) is null)
            {
                response = ReviewClaimEmptyResponses.Empty(
                    ReviewClaimEmptyReasons.CapabilityAdmission,
                    HostProjectPolicyMissingMessage(executor.HostId))
                    with { AdmissionReason = HostProjectPolicyMissingReason };
                return;
            }

            ReviewAttemptDto? attempt = null;
            ReviewSubjectDto? subject = null;
            string? selectedQuotaWarning = null;
            string? selectedQuotaProject = null;
            string? capabilityBlock = null;
            string? capabilityBlockReason = null;
            var candidates = new List<(ReviewAttemptDto Attempt, ReviewSubjectDto Subject)>();
            var unclaimable = new List<ReviewUnclaimableAttemptDto>();
            string? hostWaitReason = null;
            string? hostWaitMessage = null;
            var coderExcluded = false;
            // Read one page at a time so a claimable attempt cannot be hidden
            // behind a page of plans this executor cannot run.
            async Task<int> ScanCandidatesAsync(int offset)
            {
                var rows = 0;
                await using var command = Command(connection, """
                    SELECT a.id, a.subject_id, a.task_id, a.attempt_number, a.status,
                           a.executor_id, a.host_id, a.fence, a.created_at, a.reported_at,
                           a.cleaned_at, a.outcome, a.failure_classification,
                           s.source_run_id, s.repository_id, s.repository_url,
                           s.expected_result_sha, s.result_ref, s.source_bundle_artifact_id,
                           s.source_bundle_sha256, s.coding_host_id, s.review_policy_hash,
                           s.plan_json, s.created_at
                      FROM review_attempts a
                      JOIN review_subjects s ON s.id = a.subject_id
                      JOIN tasks t ON t.id = a.task_id
                     WHERE (
                             a.status = 'queued'
                             OR a.status = 'process-unknown'
                             OR (a.status = 'leased' AND a.expires_at <= $now)
                           )
                       AND t.state = '4-auto-review'
                       AND (
                           ($requirePolicy = 0 AND NOT EXISTS (
                               SELECT 1 FROM host_project_policies policy
                                WHERE policy.host_id = $host))
                           OR EXISTS (
                               SELECT 1 FROM host_project_policies policy
                                WHERE policy.host_id = $host
                                  AND policy.allow_all_projects = 1)
                           OR EXISTS (
                               SELECT 1 FROM host_allowed_projects allowed
                                WHERE allowed.host_id = $host
                                  AND allowed.project_id = t.project_id))
                     ORDER BY a.created_at, a.attempt_number, a.id
                     LIMIT $limit OFFSET $offset;
                    """, transaction, ("$now", Iso(UtcNow)),
                    ("$limit", ClaimCandidatePageSize), ("$offset", offset),
                    ("$host", executor.HostId), ("$requirePolicy", RequiresHostProjectPolicy ? 1 : 0));
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    rows++;
                    var candidateAttempt = ReadReviewAttempt(reader);
                    var candidateSubject = ReadReviewSubjectFromClaim(reader);
                    var missing = MissingSubjectCapabilities(executor, candidateSubject);
                    if (missing.Count == 0)
                        candidates.Add((candidateAttempt, candidateSubject));
                    else
                        unclaimable.Add(new ReviewUnclaimableAttemptDto(
                            candidateAttempt.AttemptId,
                            candidateAttempt.TaskId,
                            candidateAttempt.CreatedAt,
                            missing));
                }
                return rows;
            }
            var offset = 0;
            while (true)
            {
                candidates.Clear();
                var scannedRows = await ScanCandidatesAsync(offset);
                foreach (var candidate in candidates)
                {
                    if (candidate.Attempt.Status != "queued" && candidate.Attempt.HostId is { } previousHost
                        && PhysicalHostReservationPolicy.HoldsUnsettledReview(candidate.Attempt.Status,
                            (await ReadPhysicalCapacityAsync(connection, transaction, previousHost, ct))?.PhysicalReservation is not null))
                        continue; // Only fenced reclaim may reuse an unsettled physical reservation.
                    // SM-11: never hand a delivery's review to the principal that coded it.
                    var coding = await ReadDeliveryCodingPrincipalAsync(
                        connection, transaction, candidate.Subject.SourceRunId, ct);
                    if (!ReviewPrincipalSeparationPolicy.Decide(coding,
                            new ReviewVerdictReporter(request.ExecutorId, claimantPrincipalId, null)).Accepted)
                    {
                        coderExcluded = true;
                        continue;
                    }
                    var quotaProjectName = QuotaAdmissionOn
                        ? await ScalarAsync(connection,
                            "SELECT p.name FROM tasks t JOIN projects p ON p.id = t.project_id WHERE t.id = $task LIMIT 1;",
                            ct, transaction, ("$task", candidate.Attempt.TaskId)) as string
                        : null;
                    var quota = CachedWorkspaceQuota(quotaProjectName, "Review card " + candidate.Attempt.TaskId, candidate.Attempt.TaskId);
                    if (!quota.Allowed)
                    {
                        capabilityBlock = quota.Message ?? "Workspace quota reached.";
                        capabilityBlockReason = "workspace-quota";
                        continue;
                    }
                    if (await CheckoutRetryFailedOnHostAsync(connection, transaction, candidate.Attempt, executor.HostId, ct))
                    {
                        hostWaitReason = ReviewClaimEmptyReasons.CheckoutRetryDifferentHostRequired;
                        hostWaitMessage = $"Review retry needs a different host after a checkout read failure on '{executor.HostId}'.";
                        continue;
                    }
                    var routing = await RouteReviewAsync(connection, transaction, candidate.Subject,
                        candidate.Attempt.AttemptId, request.ExecutorId, executor.Capabilities, ct);
                    if (routing.Subject is null)
                    {
                        capabilityBlock = routing.Reason;
                        capabilityBlockReason = routing.ReasonCode ?? "model-route-wait";
                        continue;
                    }
                    var candidateRequirements = RequiredReviewCapabilities(
                        request.RequiredCapabilities,
                        routing.Subject);
                    var candidateAdmission = await EvaluateCapabilityAdmissionAsync(
                        connection,
                        transaction,
                        request.ExecutorId,
                        executor.HostId,
                        candidateRequirements,
                        ct);
                    if (!candidateAdmission.Eligible)
                    {
                        capabilityBlock = candidateAdmission.Message;
                        capabilityBlockReason = candidateAdmission.Reason;
                        continue;
                    }
                    if (string.Equals(candidate.Subject.CodingHostId, executor.HostId, StringComparison.Ordinal))
                    {
                        var otherIdle = !candidate.Subject.Plan.RequireDifferentHostFailureDomain
                            && await HasIdleEligibleDifferentReviewHostAsync(
                                connection, transaction, request, candidate.Attempt, candidate.Subject, executor.HostId, ct);
                        var placement = ReviewHostPlacementPolicy.Decide(
                            candidate.Subject.CodingHostId, executor.HostId,
                            candidate.Subject.Plan.RequireDifferentHostFailureDomain, otherIdle);
                        if (placement == ReviewHostPlacementDecision.WaitForRequiredHost)
                        {
                            hostWaitReason = ReviewClaimEmptyReasons.DifferentHostRequired;
                            hostWaitMessage = $"Review waits for an eligible executor on a host other than coding host '{executor.HostId}' because this project requires host separation.";
                            continue;
                        }
                        if (placement == ReviewHostPlacementDecision.YieldToOtherHost)
                        {
                            if (hostWaitReason is null)
                            {
                                hostWaitReason = ReviewClaimEmptyReasons.DifferentHostPreferred;
                                hostWaitMessage = $"Review is reserved for an idle eligible executor on a host other than coding host '{executor.HostId}'.";
                            }
                            continue;
                        }
                    }
                    attempt = candidate.Attempt;
                    subject = routing.Subject;
                    selectedQuotaWarning = quota.MeterUnavailable ? quota.Message : null;
                    selectedQuotaProject = quotaProjectName;
                    capabilityAdmission = candidateAdmission;
                    break;
                }
                if (attempt is not null || scannedRows < ClaimCandidatePageSize)
                    break;
                offset += scannedRows;
            }

            if (attempt is null || subject is null)
            {
                // AGT-2987: a subject the registered capabilities cannot serve
                // used to be skipped without a word. Name it instead.
                if (capabilityBlock is null) unclaimableToLog = unclaimable;
                response = hostWaitReason == ReviewClaimEmptyReasons.DifferentHostRequired
                    ? ReviewClaimEmptyResponses.Empty(hostWaitReason, hostWaitMessage!)
                    : coderExcluded && capabilityBlock is null && hostWaitReason is null && unclaimable.Count == 0
                    ? ReviewClaimEmptyResponses.Empty(ReviewClaimEmptyReasons.CodingPrincipalExcluded,
                        "Every queued review subject was coded by this principal; another review principal must claim it.")
                    : capabilityBlock is not null
                    ? ReviewClaimEmptyResponses.Empty(ReviewClaimEmptyReasons.CapabilityAdmission, capabilityBlock)
                        with { AdmissionReason = capabilityBlockReason }
                    : hostWaitReason is not null && unclaimable.Count == 0
                        ? ReviewClaimEmptyResponses.Empty(hostWaitReason, hostWaitMessage!)
                    : ReviewClaimEmptyResponses.ForQueue(
                        unclaimable,
                        ReviewClaimEmptyReasons.QueueEmpty,
                        "No eligible immutable review subject is queued for this host failure domain.");
                return;
            }

            var fence = Convert.ToInt64(await ScalarAsync(connection, """
                SELECT last_fence FROM review_fence_counters WHERE subject_id = $subject;
                """, ct, transaction, ("$subject", subject.SubjectId)) ?? 0L, CultureInfo.InvariantCulture) + 1;
            var leaseId = $"rls_{Guid.NewGuid():N}";
            var acquired = UtcNow;
            var expires = acquired.AddSeconds(NormalizeTtl(request.RequestedTtlSeconds));
            var portCursor = Convert.ToInt32(
                await ScalarAsync(connection, "SELECT value FROM meta WHERE key = 'review_port_cursor';", ct, transaction)
                    ?? 23992,
                CultureInfo.InvariantCulture);
            var portBase = portCursor >= 59992 ? 24000 : portCursor + 8;
            var resourceNamespace = ResourceNamespace(attempt.AttemptId, fence);
            await SetMetaAsync(connection, transaction, "review_port_cursor",
                portBase.ToString(CultureInfo.InvariantCulture), ct);
            await ExecuteAsync(connection, """
                INSERT INTO review_fence_counters(subject_id, last_fence)
                VALUES ($subject, $fence)
                ON CONFLICT(subject_id) DO UPDATE SET last_fence = excluded.last_fence;
                UPDATE review_attempts
                   SET status = 'leased', executor_id = $executor, instance_id = $instance,
                       host_id = $host, lease_id = $lease, fence = $fence,
                       acquired_at = $acquired, expires_at = $expires, port_base = $portBase,
                       resource_namespace = $resourceNamespace,
                       required_capabilities_json = $requiredCapabilities,
                       canary_capabilities_json = $canaryCapabilities,
                       reservation_half_cores = $reservationCharge, reservation_version = $reservationVersion
                 WHERE id = $attempt;
                UPDATE runners SET last_seen_at = $acquired WHERE id = $executor;
                """, ct, transaction,
                ("$subject", subject.SubjectId), ("$fence", fence), ("$executor", request.ExecutorId),
                ("$instance", request.InstanceId), ("$host", executor.HostId), ("$lease", leaseId),
                ("$acquired", Iso(acquired)), ("$expires", Iso(expires)),
                ("$portBase", portBase), ("$resourceNamespace", resourceNamespace),
                ("$attempt", attempt.AttemptId),
                ("$reservationCharge", reservation.Grant?.HalfCores),
                ("$reservationVersion", reservation.Grant?.AllocationVersion),
                ("$requiredCapabilities", JsonSerializer.Serialize(capabilityAdmission.Required)),
                ("$canaryCapabilities", JsonSerializer.Serialize(capabilityAdmission.Canaries)));
            await ReserveCanariesAsync(
                connection,
                transaction,
                request.ExecutorId,
                capabilityAdmission.Canaries,
                attempt.AttemptId,
                ct);
            await SavePhysicalLaunchGrantAsync(connection, transaction, attempt.AttemptId, reservation.Grant, ct);
            await StoreModelRouteAssignmentsAsync(connection, transaction, attempt.TaskId, attempt.AttemptId,
                request.ExecutorId, executor.HostId, subject.Plan.Commands
                    .Where(command => ReviewCommandKinds.IsAgent(command.ExecutionKind))
                    .Select(command => (command.ModelSelection, (string?)command.StepId, (string?)command.Aspect)), ct);
            var claimedAttempt = attempt with
            {
                Status = "leased",
                ExecutorId = request.ExecutorId,
                HostId = executor.HostId,
                Fence = fence,
            };
            var lease = new ReviewLeaseDto(
                leaseId, attempt.AttemptId, subject.SubjectId, request.ExecutorId,
                request.InstanceId, executor.HostId, fence, acquired, expires, "active",
                resourceNamespace, portBase);
            await AuditAsync(connection, transaction, actorId, "review.claimed", "review-attempt", attempt.AttemptId,
                JsonSerializer.Serialize(new
                {
                    subject.SubjectId,
                    subject.ExpectedResultSha,
                    request.ExecutorId,
                    request.InstanceId,
                    executor.HostId,
                    fence,
                    resourceNamespace,
                    QueueMs = (long)(acquired - attempt.CreatedAt).TotalMilliseconds,
                }), ct);
            var quotaCardNotice = selectedQuotaProject is null ? null : ConsumeQuotaCardNotice(selectedQuotaProject);
            if (quotaCardNotice is not null)
                await AppendLifecycleEventAsync(connection, transaction, subject.SourceRunId,
                    attempt.TaskId, 0, "quota.meter-unavailable", new { message = quotaCardNotice }, ct);
            var openFindings = (await ReadPreviousFindingRoundAsync(connection, transaction, subject.TaskId, ct))?.OpenFindings;
            var modelCallProject = await SaveReviewModelCallClaimAsync(connection, transaction,
                subject, lease, attempt.AttemptNumber, claimantPrincipalId, openFindings, ct);
            if (subject.Plan.Commands.Any(command => command.Aspect is "visual-review" or "visual"))
            {
                var design = await ReadCardDesignAsync(connection, transaction, subject.TaskId, ct);
                var key = design is null ? null : await ScalarAsync(connection,
                    "SELECT task_key FROM tasks WHERE id = $task;", ct, transaction, ("$task", subject.TaskId)) as string;
                subject = subject with
                {
                    Plan = subject.Plan with { DesignReference = design is null ? null : design with { TaskKey = key } },
                };
            }
            response = new ReviewClaimResponse(
                "claimed",
                claimedAttempt,
                subject with
                {
                    DeliveryRange = await ReadDeliveryRangeAsync(connection, transaction, subject, ct),
                    OpenFindings = openFindings,
                    ModelCallProjectId = modelCallProject,
                },
                lease,
                Message: selectedQuotaWarning,
                RequiredCapabilities: capabilityAdmission.Required,
                CanaryCapabilities: capabilityAdmission.Canaries, PhysicalGrant: reservation.Grant);
        }, ct);
        LogUnclaimableReviews(request.ExecutorId, unclaimableToLog);
        return response!;
    }

    private static async Task<bool> CheckoutRetryFailedOnHostAsync(
        SqliteConnection connection, SqliteTransaction transaction, ReviewAttemptDto attempt,
        string hostId, CancellationToken ct)
    {
        if (attempt.AttemptNumber <= 1) return false;
        await using var command = Command(connection, """
            SELECT failure_classification, host_id FROM review_attempts
             WHERE subject_id = $subject AND attempt_number < $number AND host_id = $host;
            """, transaction, ("$subject", attempt.SubjectId), ("$number", attempt.AttemptNumber), ("$host", hostId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (!reader.IsDBNull(0) && TaskServerTransitionAdapter.ReviewCheckoutFailedOnHost(reader.GetString(0), reader.GetString(1), hostId))
                return true;
        return false;
    }

    private async Task<bool> HasIdleEligibleDifferentReviewHostAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReviewClaimRequest request,
        ReviewAttemptDto attempt,
        ReviewSubjectDto subject,
        string codingHostId,
        CancellationToken ct)
    {
        var alternatives = new List<(string RunnerId, string HostId, string InstanceId, IReadOnlySet<string> Capabilities)>();
        await using (var command = Command(connection, """
            SELECT id, host_id, capabilities_json, instance_id
              FROM runners
             WHERE status = 'active'
               AND host_id <> $host
               AND last_seen_at > $fresh
               AND COALESCE(effective_max_parallelism, role_max_parallelism, 1) > (
                   SELECT COUNT(*) FROM review_attempts a
                    WHERE a.executor_id = runners.id
                      AND (a.status = 'process-unknown'
                           OR (a.status = 'leased' AND a.expires_at > $now)))
             ORDER BY id;
            """, transaction, ("$host", codingHostId),
            ("$fresh", Iso(UtcNow.AddMinutes(-2))), ("$now", Iso(UtcNow))))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var capabilities = (JsonSerializer.Deserialize<string[]>(reader.GetString(2), ReviewJson) ?? [])
                    .ToHashSet(StringComparer.Ordinal);
                if (capabilities.Contains(ReviewCapabilities.ReviewExecutor)
                    && !capabilities.Contains(ReviewCapabilities.CodingExecutor))
                    alternatives.Add((reader.GetString(0), reader.GetString(1), reader.GetString(3), capabilities));
            }
        }
        foreach (var other in alternatives)
        {
            // AGT-3077: judge the alternative by its proven read keys, like its
            // own claim would; yielding to a host that skips the review strands it.
            var otherExecutor = await WithProvenReviewReadCapabilitiesAsync(
                connection, transaction, new ReviewExecutorRow(other.HostId, other.Capabilities),
                other.RunnerId, other.InstanceId, ct);
            if (MissingSubjectCapabilities(otherExecutor, subject).Count > 0
                || await CheckoutRetryFailedOnHostAsync(connection, transaction, attempt, other.HostId, ct))
                continue;
            if (subject.Plan.Commands.Any(command =>
                    !ReviewCheckoutReadPolicy.Allows(command, command.CliType ?? command.FileName, otherExecutor.Capabilities)))
                continue;
            var requirements = RequiredReviewCapabilities(request.RequiredCapabilities, subject);
            var admission = await EvaluateCapabilityAdmissionAsync(
                connection, transaction, other.RunnerId, other.HostId, requirements, ct);
            if (!admission.Eligible) continue;
            var appliedVersion = await ScalarAsync(connection, """
                SELECT runtime_capacity_applied_version FROM runners WHERE id = $id;
                """, ct, transaction, ("$id", other.RunnerId)) as long?;
            var reservation = await EvaluateReviewReservationAsync(
                connection, transaction, other.HostId, other.RunnerId, appliedVersion, ct);
            if (reservation.Admission.Admitted) return true;
        }
        return false;
    }

    /// <summary>
    /// Logs every unclaimable attempt once per hour. Takes the full list the
    /// claim scan found: the response names at most
    /// <see cref="ReviewClaimEmptyResponses.MaxNamedAttempts"/> attempts, and
    /// logging only those would leave the rest of a large backlog silent.
    /// </summary>
    private void LogUnclaimableReviews(string executorId, IReadOnlyList<ReviewUnclaimableAttemptDto> attempts)
    {
        if (attempts.Count == 0) return;
        var now = UtcNow;
        foreach (var attempt in attempts)
        {
            if (!TryReserveUnclaimableReviewLog(attempt.AttemptId, now))
                continue;
            _logger?.LogWarning(
                "review-claim-unclaimable reason={Reason} attempt={AttemptId} task={TaskKey} "
                + "executor={ExecutorId} missing={MissingCapabilities} pendingSince={PendingSince:O}",
                ReviewClaimEmptyReasons.UnclaimablePlanRequirements,
                attempt.AttemptId,
                attempt.TaskKey,
                executorId,
                string.Join(",", attempt.MissingCapabilities),
                attempt.CreatedAt);
        }
    }

    private bool TryReserveUnclaimableReviewLog(string attemptId, DateTime now)
    {
        while (true)
        {
            if (!_unclaimableReviewLoggedAt.TryGetValue(attemptId, out var last))
            {
                if (_unclaimableReviewLoggedAt.TryAdd(attemptId, now)) return true;
                continue;
            }
            if (now - last < TimeSpan.FromHours(1)) return false;
            if (_unclaimableReviewLoggedAt.TryUpdate(attemptId, now, last)) return true;
        }
    }

    private async Task<int> SupersedeUnclaimableReviewAttemptsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string actorId,
        string source,
        string? taskId,
        CancellationToken ct)
    {
        var stale = new List<(string AttemptId, string TaskId, string? State)>();
        await using (var command = Command(connection, """
            SELECT a.id, a.task_id, t.state
              FROM review_attempts a
              LEFT JOIN tasks t ON t.id = a.task_id
             WHERE a.status IN ('queued', 'leased', 'process-unknown')
               AND (t.id IS NULL OR t.state <> '4-auto-review')
               AND ($task IS NULL OR a.task_id = $task)
             ORDER BY a.created_at, a.attempt_number;
            """, transaction, ("$task", taskId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                stale.Add((
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
        }

        var superseded = 0;
        foreach (var item in stale)
        {
            var lane = item.State ?? "missing";
            var reason =
                $"Task is in lane '{lane}', not '4-auto-review'; open ReviewAttempt authority was superseded by {source}.";
            var affected = await ExecuteAsync(connection, """
                UPDATE review_attempts
                   SET status = 'superseded',
                       outcome = 'Superseded',
                       summary = $reason,
                       reported_at = COALESCE(reported_at, $now)
                 WHERE id = $attempt
                   AND status IN ('queued', 'leased', 'process-unknown');
                """, ct, transaction,
                ("$reason", reason),
                ("$now", Iso(UtcNow)),
                ("$attempt", item.AttemptId));
            if (affected == 0) continue;

            superseded += affected;
            await AuditAsync(
                connection,
                transaction,
                actorId,
                "review.superseded",
                "review-attempt",
                item.AttemptId,
                JsonSerializer.Serialize(new
                {
                    item.TaskId,
                    lane,
                    source,
                    authority = "Superseded",
                    reason,
                }),
                ct);
        }

        return superseded;
    }

    private static IReadOnlyList<string>? RequiredReviewCapabilities(
        IReadOnlyList<string>? requested,
        ReviewSubjectDto subject)
    {
        // Protocol-v2 callers did not advertise health. Keep their empty claim
        // compatible; protocol-v3 capability-aware callers send the base set
        // and receive subject-derived requirements additively.
        if (requested is null || requested.Count == 0) return requested;
        var requirements = new HashSet<string>(requested, StringComparer.Ordinal)
        {
            CapabilityProtocol.ReviewExecutor,
            CapabilityProtocol.RepositoryAccess,
        };
        if (!string.IsNullOrWhiteSpace(subject.RepositoryUrl))
        {
            requirements.Add(CapabilityProtocol.GitFetch);
            requirements.Add(ReviewCapabilities.GitMaterialization);
            if (ReviewRepositoryAccessPolicy.RequiredCapability(subject.Plan, subject.RepositoryUrl) is { } read)
                requirements.Add(read);
        }
        if (!string.IsNullOrWhiteSpace(subject.SourceBundleArtifactId))
            requirements.Add(ReviewCapabilities.SourceBundleMaterialization);
        if (subject.Plan.RequiresVisualReview)
            requirements.Add(CapabilityProtocol.Vision);
        if (subject.Plan.Commands.Any(command => command.CompareToBaseline))
            requirements.Add(ReviewCapabilities.BaselineComparison);
        if (subject.Plan.Preparation is { Count: > 0 })
            requirements.Add(ReviewCapabilities.DependencyPreparation);
        foreach (var capability in ReviewLibraryStepPolicy.ExecutionCapabilities(subject.Plan))
            requirements.Add(capability);
        if (subject.Plan.RequiredAspects.Any(aspect =>
                aspect is "completion" or "requirements" or "code-quality" or "documentation" or "evidence"))
            requirements.Add(ReviewCapabilities.SemanticReview);
        foreach (var command in subject.Plan.Commands.Where(command =>
                     ReviewCommandKinds.IsAgent(command.ExecutionKind)))
        {
            requirements.Add(ReviewCapabilities.SemanticReview);
            if (!string.IsNullOrWhiteSpace(command.CliType))
            {
                requirements.Add(CapabilityProtocol.CliExecution(command.CliType));
                requirements.Add(CapabilityProtocol.ProviderAuthentication(command.CliType));
            }
        }
        return requirements.Order(StringComparer.Ordinal).ToArray();
    }

    public async Task<ReviewLeaseDto> RenewReviewLeaseAsync(
        string attemptId,
        ReviewLeaseRenewRequest request,
        string actorId,
        CancellationToken ct)
    {
        if (!request.HasValidCodexCounts())
            throw new ArgumentException("Codex counts must be non-negative and waiting steps must be part of the total.");
        // Draining stops new claims, but an already fenced review must retain
        // authority long enough to finish, report, and clean up.
        RequireWritable();
        ReviewLeaseDto? result = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var attempt = await ReadReviewAuthorityAsync(connection, transaction, attemptId, ct);
            ValidateReviewAuthority(attempt, request.ExecutorId, request.InstanceId, request.LeaseId, request.Fence, requireLeased: true);
            var payloadHash = HashJson(request);
            if (await DeliveryExistsAsync(connection, transaction, attemptId, "renew", request.IdempotencyKey, payloadHash, ct))
            {
                result = ToReviewLease(attempt);
                return;
            }
            if (attempt.ExpiresAt <= UtcNow)
                throw new TaskServerConflictException("review-lease-expired", "Review lease expired and its evidence is fenced off.");
            var requestedExpiry = UtcNow.AddSeconds(NormalizeTtl(request.RequestedTtlSeconds));
            var expires = attempt.ExpiresAt is { } currentExpiry
                          && currentExpiry > requestedExpiry
                ? currentExpiry
                : requestedExpiry;
            await ExecuteAsync(connection, "UPDATE review_attempts SET expires_at = $expires WHERE id = $attempt;",
                ct, transaction, ("$expires", Iso(expires)), ("$attempt", attemptId));
            await RecordDeliveryAsync(connection, transaction, attemptId, "renew", request.IdempotencyKey, payloadHash, ct);
            result = ToReviewLease(attempt with { ExpiresAt = expires });
            await AuditAsync(connection, transaction, actorId, "review.lease-renewed", "review-attempt", attemptId,
                JsonSerializer.Serialize(new { request.Fence, expires }), ct);
        }, ct);
        return result!;
    }

    /// <summary>
    /// Re-fences one review attempt for a replacement instance of the executor
    /// that owns its detached worker. This is a continuity operation, not a
    /// queue claim: the previous lease identity must still match exactly, and a
    /// live leased attempt can never be taken over.
    /// </summary>
    public async Task<ReviewClaimResponse> ReClaimReviewAsync(
        string attemptId,
        ReviewReClaimRequest request,
        string actorId,
        CancellationToken ct,
        string? claimantPrincipalId = null)
    {
        // Draining closes new queue claims, but must still allow an adopted
        // worker to repair authority and finish its already-running review.
        RequireWritable();
        ValidateReviewReClaimRequest(attemptId, request);
        ReviewClaimResponse? result = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var payloadHash = HashJson(request);
            var replay = await ReadReviewReClaimDeliveryAsync(
                connection,
                transaction,
                attemptId,
                request.IdempotencyKey,
                payloadHash,
                ct);
            if (replay is not null)
            {
                result = replay;
                return;
            }

            // A committed delivery belongs to the authenticated executor, not
            // to whichever daemon generation is registered now. Exact replay
            // is therefore resolved above before instance freshness. Any new
            // mutation still has to prove that its instance is current here.
            var executor = await ReadReviewExecutorAsync(
                connection, transaction, request.ExecutorId, request.InstanceId, ct);

            var attempt = await ReadReviewAuthorityAsync(connection, transaction, attemptId, ct);
            if (!string.Equals(attempt.ExecutorId, request.ExecutorId, StringComparison.Ordinal)
                || !string.Equals(attempt.HostId, executor.HostId, StringComparison.Ordinal)
                || !string.Equals(attempt.LeaseId, request.PreviousLeaseId, StringComparison.Ordinal)
                || attempt.Fence != request.PreviousFence)
            {
                throw new TaskServerConflictException(
                    "stale-review-fence",
                    "Review executor, host, previous lease, or previous fence does not match current authority.");
            }
            if (attempt.LeaseId is null
                || attempt.AcquiredAt is null
                || attempt.ExpiresAt is null
                || string.IsNullOrWhiteSpace(attempt.ResourceNamespace)
                || attempt.PortBase <= 0
                || attempt.PortBase > ushort.MaxValue - 7)
            {
                throw new TaskServerConflictException(
                    "review-isolation-authority-missing",
                    "Review reclaim requires the handed-off lease and its persisted physical isolation authority.");
            }

            var now = UtcNow;
            if (string.Equals(attempt.Status, "leased", StringComparison.Ordinal)
                && attempt.ExpiresAt > now)
            {
                throw new TaskServerConflictException(
                    "review-lease-active",
                    "An unexpired live review lease cannot be re-claimed.");
            }
            if (!string.Equals(attempt.Status, "process-unknown", StringComparison.Ordinal)
                && !string.Equals(attempt.Status, "leased", StringComparison.Ordinal))
            {
                throw new TaskServerConflictException(
                    "review-reclaim-not-eligible",
                    $"Review attempt status is '{attempt.Status}' and cannot be re-claimed.");
            }

            var subject = await ReadReviewSubjectAsync(
                              connection, transaction, attempt.SubjectId, ct)
                          ?? throw new KeyNotFoundException("Review subject was not found.");
            await EnsureReviewSubjectCurrentAsync(connection, transaction, subject, ct);
            var lastFence = Convert.ToInt64(await ScalarAsync(connection, """
                SELECT last_fence FROM review_fence_counters WHERE subject_id = $subject;
                """, ct, transaction, ("$subject", attempt.SubjectId)) ?? 0L, CultureInfo.InvariantCulture);
            var fence = Math.Max(lastFence, attempt.Fence) + 1;
            var leaseId = $"rls_{Guid.NewGuid():N}";
            var expires = now.AddSeconds(request.RequestedTtlSeconds);
            await ExecuteAsync(connection, """
                INSERT INTO review_fence_counters(subject_id, last_fence)
                VALUES ($subject, $fence)
                ON CONFLICT(subject_id) DO UPDATE SET last_fence = excluded.last_fence;
                UPDATE review_attempts
                   SET status = 'leased', executor_id = $executor, instance_id = $instance,
                       host_id = $host, lease_id = $lease, fence = $fence,
                       acquired_at = $acquired, expires_at = $expires
                 WHERE id = $attempt;
                UPDATE runners SET last_seen_at = $acquired WHERE id = $executor;
                """, ct, transaction,
                ("$subject", attempt.SubjectId), ("$fence", fence),
                ("$executor", request.ExecutorId), ("$instance", request.InstanceId),
                ("$host", executor.HostId), ("$lease", leaseId),
                ("$acquired", Iso(now)), ("$expires", Iso(expires)),
                ("$attempt", attempt.AttemptId));

            var reclaimed = attempt with
            {
                Status = "leased",
                ExecutorId = request.ExecutorId,
                InstanceId = request.InstanceId,
                HostId = executor.HostId,
                LeaseId = leaseId,
                Fence = fence,
                AcquiredAt = now,
                ExpiresAt = expires,
            };
            var grant = await ReadPhysicalLaunchGrantAsync(connection, transaction, attemptId, ct);
            grant ??= reclaimed.ReservationVersion is { } allocation && reclaimed.ReservationHalfCores is { } charge
                ? new PhysicalHostGrant(await ResolvePhysicalHostIdAsync(connection, transaction, executor.HostId, ct),
                    allocation, charge)
                : null;
            var lease = ToReviewLease(reclaimed);
            await SaveReviewModelCallClaimAsync(connection, transaction, subject, lease,
                attempt.AttemptNumber, claimantPrincipalId, null, ct, previousLeaseId: attempt.LeaseId);
            result = new ReviewClaimResponse(
                "claimed",
                ToReviewAttempt(reclaimed),
                Lease: lease, PhysicalGrant: grant);
            var responseJson = JsonSerializer.Serialize(result, ReviewJson);
            await RecordDeliveryAsync(
                connection,
                transaction,
                attemptId,
                "reclaim",
                request.IdempotencyKey,
                payloadHash,
                ct,
                responseJson);
            await AuditAsync(
                connection,
                transaction,
                actorId,
                "review.re-claimed",
                "review-attempt",
                attemptId,
                JsonSerializer.Serialize(new
                {
                    request.ExecutorId,
                    request.InstanceId,
                    previousFence = request.PreviousFence,
                    fence,
                    reclaimed.ResourceNamespace,
                    reclaimed.PortBase,
                }),
                ct);
        }, ct);
        return result!;
    }

    private static async Task<ReviewDeliveryRange?> ReadDeliveryRangeAsync(
        SqliteConnection connection, SqliteTransaction transaction, ReviewSubjectDto subject, CancellationToken ct)
    {
        if (!await IsReviewSubjectCurrentAsync(connection, transaction, subject, ct)) return null;
        await using (var command = Command(connection, """
            SELECT a.id, json_extract(a.report_json, '$.workspace') FROM review_attempts a
              JOIN review_subjects s ON s.id = a.subject_id
             WHERE s.task_id = $task AND s.source_run_id = $run AND s.repository_id = $repository
               AND s.expected_result_sha = $sha AND s.result_ref IS $ref AND s.source_bundle_sha256 IS $bundle
               AND a.outcome IN ('Pass','ProductFailure','IntegrationBranchDefect')
               AND a.report_id IS NOT NULL AND json_type(a.report_json, '$.workspace') = 'object'
             ORDER BY a.reported_at, a.rowid;
            """, transaction, ("$task", subject.TaskId), ("$run", subject.SourceRunId),
            ("$repository", subject.RepositoryId), ("$sha", subject.ExpectedResultSha),
            ("$ref", subject.ResultRef), ("$bundle", subject.SourceBundleSha256)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                if (JsonSerializer.Deserialize<ReviewWorkspaceProofDto>(reader.GetString(1), ReviewJson) is { } workspace
                    && ReviewDeliveryRange.FromReviewedWorkspace(subject, reader.GetString(0), workspace) is { } range)
                    return range;
        }
        var handoff = await ReadResultHandoffAsync(connection, transaction, subject.SourceRunId, ct);
        return ReviewDeliveryRange.FromHandoff(subject, handoff?.Envelope);
    }

    private static async Task<ReviewFindingRound?> ReadPreviousFindingRoundAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string taskId, CancellationToken ct)
    {
        var json = await ScalarAsync(connection, """
            SELECT json_extract(report_json, '$.findingRound') FROM review_attempts
             WHERE task_id = $task AND json_type(report_json, '$.findingRound') = 'object'
             ORDER BY reported_at DESC, rowid DESC LIMIT 1;
            """, ct, transaction, ("$task", taskId));
        return json is string value ? JsonSerializer.Deserialize<ReviewFindingRound>(value, ReviewJson) : null;
    }

    public async Task<ReviewReportDto> ReportReviewAsync(
        string attemptId,
        ReviewReportRequest request,
        string actorId,
        CancellationToken ct,
        TaskServerPrincipal? reporter = null)
    {
        RequireWritable();
        ReviewReportDto? result = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var attempt = await ReadReviewAuthorityAsync(connection, transaction, attemptId, ct);
            var subject = await ReadReviewSubjectAsync(connection, transaction, attempt.SubjectId, ct)
                ?? throw new KeyNotFoundException("Review subject was not found.");
            var missingRange = ReviewDeliveryRange.MissingFromContainedReview(request);
            request = ReviewVerdictCitationPolicy.NormalizeReport(
                request,
                subject.Plan.Commands
                    .Where(command => ReviewCommandKinds.IsAgent(command.ExecutionKind))
                    .Select(command => command.Aspect), subject.Plan);
            request = TaskServerTransitionAdapter.ReviewMeasurements(request, subject.Plan,
                replayInfrastructureOutcome: attempt.ReportIdempotencyKey == request.IdempotencyKey
                    && attempt.Outcome == ReviewOutcomeKinds.ReviewInfra
                    && attempt.FailureClassification == ReviewRequiredTestPolicy.Incomplete);
            var payloadJson = JsonSerializer.Serialize(request, ReviewJson);
            var payloadHash = Hash(payloadJson);
            if (!string.IsNullOrWhiteSpace(attempt.ReportIdempotencyKey))
            {
                if (!string.Equals(attempt.ReportIdempotencyKey, request.IdempotencyKey, StringComparison.Ordinal)
                    || !string.Equals(attempt.ReportSha256, payloadHash, StringComparison.Ordinal))
                    throw new TaskServerConflictException("idempotency-conflict", "Review report key is bound to a different payload.");
                result = ToReviewReport(attempt);
                return;
            }

            ValidateReviewAuthority(attempt, request.ExecutorId, request.InstanceId, request.LeaseId, request.Fence, requireLeased: true);
            if (attempt.ExpiresAt <= UtcNow)
                throw new TaskServerConflictException("review-lease-expired", "Review lease expired and its report is fenced off.");
            // SM-11: a verdict counts only from a review principal other than the delivery's coding principal.
            var separation = ReviewPrincipalSeparationPolicy.Decide(
                await ReadDeliveryCodingPrincipalAsync(connection, transaction, subject.SourceRunId, ct),
                new ReviewVerdictReporter(attempt.ExecutorId ?? request.ExecutorId, reporter?.PrincipalId, reporter?.Kind));
            if (!separation.Accepted)
                throw new TaskServerConflictException(separation.Code!, separation.Message!);
            await EnsureReviewSubjectCurrentAsync(connection, transaction, subject, ct);
            if (subject.Plan.Commands.Any(command => command.LibraryStep is not null)
                && ReviewLibraryStepPolicy.FirstMismatch(
                    subject.Plan, request.Commands, request.Outcome) is { } mismatch)
                throw new TaskServerConflictException(
                    "review-step-digest-mismatch",
                    "Review command evidence does not match the leased library step digest.",
                    mismatch);
            // After the idempotency check: the payload hash binds the submission, and
            // a replay returns the stored result without reading the brief again.
            request = ReviewContentClaimPolicy.CheckReport(request,
                await CurrentBriefTextAsync(connection, transaction, subject.TaskId, ct) is { } brief
                    ? ReviewFindingRoundPrompt.WithoutAppendedFindings(brief) : null,
                (aspect, _) => ReviewContentClaimPolicy.AttachedFile(request, aspect));
            var classified = ClassifyReviewReport(subject, request, attempt, missingRange);
            var settledReport = request;
            if (ConceptRemoteReviewPolicy.AppliesTo(subject.Plan))
            {
                var currentBriefHash = await CurrentBriefHashAsync(
                    connection, transaction, subject.TaskId, ct);
                settledReport = ConceptRemoteReviewPolicy.Enforce(
                    subject.Plan, subject.Plan.BriefSha256, currentBriefHash,
                    request with
                    {
                        Outcome = classified.Outcome,
                        FailureClassification = classified.Classification,
                    });
                classified = (settledReport.Outcome, settledReport.FailureClassification);
            }
            settledReport = ReviewFindingIdentity.Record(settledReport, subject.TaskId,
                await ReadPreviousFindingRoundAsync(connection, transaction, subject.TaskId, ct), classified.Outcome);
            if (_reviewPricing is not null)
                settledReport = AgentStudio.Tokens.ReviewSettlementPricing.WithMeasuredCost(settledReport, _reviewPricing);
            var received = UtcNow;
            var repeatedDiagnosis = classified is ("ReviewInfra", ReviewDiagnosisRepeatPolicy.Classification)
                ? await RecordReviewDiagnosisGradeAsync(connection, transaction, subject, attemptId, settledReport, ct)
                : null;
            if (repeatedDiagnosis is not null)
                settledReport = settledReport with { Summary = repeatedDiagnosis.Summary };
            var storedJson = JsonSerializer.Serialize(settledReport, ReviewJson);
            await CompleteModelRouteAssignmentsAsync(connection, transaction, attemptId, (assignment, aspect) =>
            {
                var evidence = request.Commands.FirstOrDefault(command => command.StepId == assignment.StepId
                    && command.Aspect == aspect && command.Phase == "verification" && command.WorkspaceRole == "candidate"
                    && command.ExitCode is not null && command.VerifyReusedFromAttemptId is null
                    && string.Equals(command.CliType ?? command.FileName, assignment.Route.CliType, StringComparison.OrdinalIgnoreCase));
                return evidence is null ? null : ProviderOutagePolicy.ForReview(evidence);
            }, ct);
            await RecordUnprovenFlakeFailuresAsync(
                connection, transaction, request, attemptId, subject.TaskId, received, ct);
            var reportId = $"rrpt_{Guid.NewGuid():N}";
            var checkoutRetryExhausted = TaskServerTransitionAdapter.ReviewCheckoutRetryExhausted(classified.Classification, attempt.AttemptNumber);
            var retry = string.Equals(classified.Outcome, "ReviewInfra", StringComparison.Ordinal)
                && !checkoutRetryExhausted && repeatedDiagnosis is null;
            var taskState = repeatedDiagnosis?.TaskState
                ?? (checkoutRetryExhausted ? TaskStates.Escalated : TaskStates.AutoReview);
            if (repeatedDiagnosis is { TaskState: TaskStates.Ready })
                await QueueReviewDiagnosisFixAsync(connection, transaction, subject, attemptId,
                    repeatedDiagnosis.Summary, actorId, received, ct);
            await ExecuteAsync(connection, """
                UPDATE review_attempts
                   SET status = 'reported', report_id = $report, report_json = $json,
                       report_sha256 = $hash, report_idempotency_key = $key,
                       outcome = $outcome, failure_classification = $classification,
                       summary = $summary, reported_at = $now
                 WHERE id = $attempt;
                UPDATE tasks
                   SET state = $state, version = version + 1, updated_at = $now
                 WHERE id = $task;
                """, ct, transaction,
                ("$report", reportId), ("$json", storedJson), ("$hash", payloadHash),
                ("$key", request.IdempotencyKey), ("$outcome", classified.Outcome),
                ("$classification", classified.Classification), ("$summary", settledReport.Summary),
                ("$now", Iso(received)), ("$attempt", attemptId), ("$state", taskState),
                ("$task", attempt.TaskId));
            if (retry)
                await InsertReviewRetryAsync(connection, transaction, attempt, received, ct);
            if (!string.Equals(classified.Outcome, "ReviewInfra", StringComparison.Ordinal))
            {
                await ResolveCanarySuccessAsync(
                    connection,
                    transaction,
                    request.ExecutorId,
                    attemptId,
                    "review canary reported an authoritative non-infrastructure outcome",
                    ct);
            }
            await AuditAsync(connection, transaction, actorId, "review.reported", "review-attempt", attemptId,
                JsonSerializer.Serialize(new
                {
                    subject.SubjectId,
                    subject.RepositoryId,
                    subject.ExpectedResultSha,
                    request.Workspace.ActualHead,
                    request.Workspace.TreeHash,
                    request.Workspace.DirtyBefore,
                    request.Workspace.DirtyAfter,
                    classified.Outcome,
                    classified.Classification,
                    reportId,
                    payloadHash,
                    retry,
                    repeatedDiagnosis,
                }), ct);
            result = new ReviewReportDto(
                reportId, attemptId, attempt.SubjectId, classified.Outcome,
                classified.Classification, settledReport.Summary,
                payloadHash, received, retry, taskState);
        }, ct);
        await PublishPendingModelRouteExecutionsAsync(attemptId, CancellationToken.None);
        return result!;
    }

    private static async Task<ReviewDiagnosisRepeatDecision?> RecordReviewDiagnosisGradeAsync(
        SqliteConnection connection, SqliteTransaction transaction, ReviewSubjectDto subject,
        string attemptId, ReviewReportRequest report, CancellationToken ct)
    {
        var grade = ReviewDiagnosisRepeatPolicy.Capture(attemptId, report, subject.Plan);
        var sha = subject.ExpectedResultSha.ToLowerInvariant();
        var previous = new List<ReviewDiagnosisGrade>();
        await using (var command = Command(connection, """
            SELECT grade_json FROM review_diagnosis_grades
             WHERE task_id = $task AND result_sha = $sha
             ORDER BY rowid DESC;
            """, transaction, ("$task", subject.TaskId), ("$sha", sha)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                previous.Add(JsonSerializer.Deserialize<ReviewDiagnosisGrade>(reader.GetString(0), ReviewJson)!);

        var decision = ReviewDiagnosisRepeatPolicy.Decide(grade, previous);
        await ExecuteAsync(connection, """
            INSERT INTO review_diagnosis_grades(attempt_id, task_id, result_sha, grade_json, terminal_state)
            VALUES ($attempt, $task, $sha, $grade, $state);
            """, ct, transaction, ("$attempt", attemptId), ("$task", subject.TaskId), ("$sha", sha),
            ("$grade", JsonSerializer.Serialize(grade, ReviewJson)), ("$state", decision?.TaskState));
        return decision;
    }

    private async Task QueueReviewDiagnosisFixAsync(SqliteConnection connection, SqliteTransaction transaction,
        ReviewSubjectDto subject, string attemptId, string summary, string actorId, DateTime now, CancellationToken ct)
    {
        string projectId;
        long taskVersion;
        await using (var command = Command(connection, "SELECT project_id, version FROM tasks WHERE id = $task;",
            transaction, ("$task", subject.TaskId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new KeyNotFoundException("Review task was not found.");
            projectId = reader.GetString(0);
            taskVersion = reader.GetInt64(1);
        }

        if (!string.IsNullOrWhiteSpace(subject.ResultRef))
            await SaveReviewFixBaseAsync(connection, transaction, subject.TaskId, subject.SourceRunId,
                subject.ResultRef, subject.ExpectedResultSha, ct);
        var commandId = $"review-diagnosis:{attemptId}";
        var prompt = new ContinuationIntentRequest(1, commandId, taskVersion, summary, null, null, null,
            "continue", FixRoundContinuationReason);
        var trigger = new ModelCallTrigger(ModelCallCause.BlockingFinding, commandId, attemptId, subject.SubjectId,
            DeliverySha: subject.ExpectedResultSha);
        var round = await QueueReviewContinuationAsync(connection, transaction, projectId, subject.TaskId,
            prompt, trigger, actorId, now, ct);
        if (round is not null)
            await AuditAsync(connection, transaction, actorId, "continuation.accepted", "task", subject.TaskId,
                JsonSerializer.Serialize(new { CommandId = commandId, round, prompt.Reason, attemptId }), ct);
    }

    /// <summary>The runner and the claiming principal of a delivery's coding attempt.</summary>
    private static async Task<DeliveryCodingPrincipal> ReadDeliveryCodingPrincipalAsync(
        SqliteConnection connection, SqliteTransaction transaction, string sourceRunId, CancellationToken ct)
    {
        await using var command = Command(connection,
            "SELECT runner_id, claim_principal_id FROM runs WHERE id = $run;", transaction, ("$run", sourceRunId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new DeliveryCodingPrincipal(
                reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1))
            : new DeliveryCodingPrincipal(null, null);
    }

    public async Task<ReviewCleanupResponse> CleanupReviewAsync(
        string attemptId,
        ReviewCleanupRequest request,
        string actorId,
        CancellationToken ct)
    {
        RequireWritable();
        ReviewCleanupResponse? result = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var attempt = await ReadReviewAuthorityAsync(connection, transaction, attemptId, ct);
            var payloadHash = HashJson(request);
            if (await DeliveryExistsAsync(connection, transaction, attemptId, "cleanup", request.IdempotencyKey, payloadHash, ct))
            {
                result = new ReviewCleanupResponse(
                    "duplicate", attemptId, attempt.CleanedAt ?? UtcNow,
                    string.Equals(attempt.Outcome, "ReviewInfra", StringComparison.Ordinal)
                    && attempt.DiagnosisTerminalState is null
                    && !TaskServerTransitionAdapter.ReviewCheckoutRetryExhausted(attempt.FailureClassification, attempt.AttemptNumber));
                return;
            }
            var grant = await ReadPhysicalLaunchGrantAsync(connection, transaction, attemptId, ct);
            ValidateReviewAuthority(attempt, request.ExecutorId, request.InstanceId, request.LeaseId, request.Fence,
                requireLeased: false, allowProcessUnknown: PhysicalHostReservationPolicy.MayConfirmUnknownReviewCleanup(
                    attempt.Status, grant, request.WorkspaceRemoved));
            if (!request.WorkspaceRemoved)
            {
                var failedAt = UtcNow;
                var classification = request.FailureClassification ?? "WorkspaceCleanupFailed";
                var preserveGrade = attempt.FailureClassification == ReviewCheckoutReadPolicy.FailureClassification
                    || attempt.DiagnosisTerminalState is not null;
                var retryCleanup = attempt.DiagnosisTerminalState is null
                    && !TaskServerTransitionAdapter.ReviewCheckoutRetryExhausted(attempt.FailureClassification, attempt.AttemptNumber);
                await ExecuteAsync(connection, """
                    UPDATE review_attempts
                       SET status = 'cleanup-failed', outcome = 'ReviewInfra',
                           failure_classification = $classification,
                           cleanup_idempotency_key = $key, cleaned_at = $now
                     WHERE id = $attempt;
                    UPDATE tasks
                       SET state = '4-auto-review', version = version + 1, updated_at = $now
                     WHERE id = $task AND $preserveGrade = 0;
                    """, ct, transaction,
                    ("$classification", preserveGrade ? attempt.FailureClassification : classification),
                    ("$preserveGrade", preserveGrade ? 1 : 0), ("$key", request.IdempotencyKey),
                    ("$now", Iso(failedAt)), ("$attempt", attemptId), ("$task", attempt.TaskId));
                if (retryCleanup)
                    await InsertReviewRetryAsync(connection, transaction, attempt, failedAt, ct);
                await RecordDeliveryAsync(connection, transaction, attemptId, "cleanup", request.IdempotencyKey, payloadHash, ct);
                await AuditAsync(connection, transaction, actorId, "review.cleanup-failed", "review-attempt", attemptId,
                    JsonSerializer.Serialize(new { classification, request.WorkspaceRemoved }), ct);
                result = new ReviewCleanupResponse("cleanup-failed", attemptId, failedAt, retryCleanup);
                return;
            }

            var now = UtcNow;
            var retry = false;
            if (string.IsNullOrWhiteSpace(attempt.ReportId))
            {
                retry = true;
                await ExecuteAsync(connection, """
                    UPDATE review_attempts
                       SET outcome = 'ReviewInfra',
                           failure_classification = $classification,
                           reported_at = $now
                     WHERE id = $attempt;
                    UPDATE tasks
                       SET state = '4-auto-review', version = version + 1, updated_at = $now
                     WHERE id = $task;
                    """, ct, transaction,
                    ("$classification", request.FailureClassification ?? "CleanupWithoutReport"),
                    ("$now", Iso(now)), ("$attempt", attemptId), ("$task", attempt.TaskId));
                await InsertReviewRetryAsync(connection, transaction, attempt, now, ct);
            }
            await ExecuteAsync(connection, """
                UPDATE review_attempts
                   SET status = 'cleaned', cleanup_idempotency_key = $key, cleaned_at = $now
                 WHERE id = $attempt;
                """, ct, transaction, ("$key", request.IdempotencyKey), ("$now", Iso(now)), ("$attempt", attemptId));
            await RecordDeliveryAsync(connection, transaction, attemptId, "cleanup", request.IdempotencyKey, payloadHash, ct);
            if (!string.IsNullOrWhiteSpace(attempt.ReportId)
                && !string.Equals(attempt.Outcome, "ReviewInfra", StringComparison.Ordinal))
            {
                await QueueReviewOrchestrationAsync(
                    connection, transaction, attempt, actorId, ct);
            }
            await AuditAsync(connection, transaction, actorId, "review.cleaned", "review-attempt", attemptId,
                JsonSerializer.Serialize(new { request.WorkspaceRemoved, retry, request.FailureClassification }), ct);
            result = new ReviewCleanupResponse("cleaned", attemptId, now, retry);
        }, ct);
        return result!;
    }

    public async Task<ReviewSubjectDto?> GetReviewSubjectAsync(string subjectId, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        var subject = await ReadReviewSubjectAsync(connection, transaction, subjectId, ct);
        return subject is null ? null : subject with
        {
            OpenFindings = (await ReadPreviousFindingRoundAsync(connection, transaction, subject.TaskId, ct))?.OpenFindings,
        };
    }

    public async Task<ReviewAttemptDto?> GetReviewAttemptAsync(string attemptId, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT id, subject_id, task_id, attempt_number, status, executor_id,
                   host_id, fence, created_at, reported_at, cleaned_at, outcome,
                   failure_classification, execution_choice_json
              FROM review_attempts WHERE id = $attempt;
            """, ("$attempt", attemptId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? ReadReviewAttempt(reader) with { Execution = ReadExecutionChoice(reader, 13) }
            : null;
    }

    private static void ValidateReviewSubjectRequest(CreateReviewSubjectRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.TaskId)
            || string.IsNullOrWhiteSpace(request.SourceRunId)
            || string.IsNullOrWhiteSpace(request.RepositoryId)
            || string.IsNullOrWhiteSpace(request.ReviewPolicyHash)
            || string.IsNullOrWhiteSpace(request.IdempotencyKey))
            throw new ArgumentException("Task, coding run, repository, policy, and idempotency identities are required.");
        if (!ValidDigest(request.ExpectedResultSha, 40, 64))
            throw new ArgumentException("Expected result SHA must be a full hexadecimal commit or content digest.");
        if (string.IsNullOrWhiteSpace(request.RepositoryUrl)
            && string.IsNullOrWhiteSpace(request.SourceBundleArtifactId))
            throw new ArgumentException("An immutable repository source or source bundle is required.");
        if (string.IsNullOrWhiteSpace(request.RepositoryUrl)
            && (string.IsNullOrWhiteSpace(request.SourceBundleArtifactId)
                || !ValidDigest(request.SourceBundleSha256, 64)))
            throw new ArgumentException("A source bundle review subject requires its SHA-256 content digest.");
        if (request.Plan.Commands.Count == 0 || request.Plan.RequiredAspects.Count == 0)
            throw new ArgumentException("Review plan commands and required aspects are required.");
        if (!ReviewLibraryStepPolicy.ValidPlan(request.Plan, request.ExpectedResultSha))
            throw new ArgumentException("Review library step digest or subject is invalid.");
        var commandIds = request.Plan.Commands.Select(command => command.StepId).ToHashSet(StringComparer.Ordinal);
        var preparationIds = (request.Plan.Preparation ?? [])
            .Select(command => command.StepId)
            .ToHashSet(StringComparer.Ordinal);
        if (commandIds.Count != request.Plan.Commands.Count
            || preparationIds.Count != (request.Plan.Preparation?.Count ?? 0)
            || commandIds.Overlaps(preparationIds))
            throw new ArgumentException("Review command step ids must be unique.");
        if (request.Plan.Commands.Any(command =>
                command.CompareToBaseline || ReviewCommandKinds.IsAgent(command.ExecutionKind))
            && string.IsNullOrWhiteSpace(request.Plan.IntegrationRef))
            throw new ArgumentException(
                "A baseline-compared or semantic review plan requires an integration ref.");
        if (request.Plan.Commands.Any(command =>
                ReviewCommandKinds.IsAgent(command.ExecutionKind)
                && (string.IsNullOrWhiteSpace(command.Prompt)
                    || string.IsNullOrWhiteSpace(command.CliType)
                    || string.IsNullOrWhiteSpace(command.Model))))
        {
            throw new ArgumentException(
                "An agent review command requires a prompt, CLI type, and model in the frozen plan.");
        }
        if (request.Plan.RequiresVisualReview
            && !request.Plan.RequiredAspects.Contains("visual", StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("A visual review plan must require the visual aspect.");
    }

    private void ValidateReviewReClaimRequest(
        string attemptId,
        ReviewReClaimRequest request)
    {
        if (string.IsNullOrWhiteSpace(attemptId)
            || string.IsNullOrWhiteSpace(request.ExecutorId)
            || string.IsNullOrWhiteSpace(request.InstanceId)
            || string.IsNullOrWhiteSpace(request.PreviousLeaseId)
            || string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            throw new ArgumentException(
                "Attempt, executor, instance, previous lease, and idempotency identities are required.");
        }
        if (request.PreviousFence <= 0)
            throw new ArgumentException("Previous review fence must be positive.");
        if (request.RequestedTtlSeconds < _options.MinimumLeaseSeconds
            || request.RequestedTtlSeconds > _options.MaximumLeaseSeconds)
        {
            throw new ArgumentException(
                $"Review lease TTL must be between {_options.MinimumLeaseSeconds} and {_options.MaximumLeaseSeconds} seconds.");
        }
    }

    private static (string Outcome, string? Classification) ClassifyReviewReport(
        ReviewSubjectDto subject,
        ReviewReportRequest request,
        ReviewAuthorityRow attempt,
        bool missingRange)
    {
        var resourceNamespace = attempt.ResourceNamespace;
        if (!string.Equals(request.Workspace.ResourceNamespace, resourceNamespace, StringComparison.Ordinal)
            || !string.Equals(request.Environment.ExecutorId, attempt.ExecutorId, StringComparison.Ordinal)
            || !string.Equals(request.Environment.InstanceId, attempt.InstanceId, StringComparison.Ordinal)
            || !string.Equals(request.Environment.HostId, attempt.HostId, StringComparison.Ordinal)
            || !request.Environment.Isolation.TryGetValue("workspace", out var workspace)
            || !WorkspaceMatchesNamespace(workspace, resourceNamespace)
            || !string.Equals(Hash(workspace), request.Workspace.WorkspaceIdentity, StringComparison.Ordinal)
            || !request.Environment.Isolation.TryGetValue("cache", out var cache)
            || !IsContainedPath(workspace, cache)
            || !request.Environment.Isolation.TryGetValue("temp", out var temp)
            || !IsReviewTempPath(workspace, temp)
            || string.Equals(cache, temp, StringComparison.Ordinal)
            || !request.Environment.Isolation.TryGetValue("containers", out var containers)
            || !string.Equals(containers, resourceNamespace, StringComparison.Ordinal)
            || !request.Environment.Isolation.TryGetValue("databases", out var databases)
            || !string.Equals(databases, resourceNamespace, StringComparison.Ordinal)
            || !request.Environment.Isolation.TryGetValue("ports", out var ports)
            || !string.Equals(
                ports,
                $"{attempt.PortBase}-{attempt.PortBase + 7}",
                StringComparison.Ordinal)
            || !request.Environment.Isolation.TryGetValue("credentials", out var credentials)
            || !string.Equals(credentials, "review-read-only", StringComparison.Ordinal))
            return ("ReviewInfra", "ContainmentMismatch");
        if (!request.Environment.Toolchain.ContainsKey("runtime")
            || !request.Environment.Toolchain.ContainsKey("git")
            || subject.Plan.Commands.Select(command => command.StepId)
                .Concat((subject.Plan.Preparation ?? []).Select(command => command.StepId))
                .Any(stepId =>
                    !request.Environment.Toolchain.ContainsKey($"command:{stepId}")))
            return ("ReviewInfra", "ToolchainIdentityMissing");
        if (request.Commands.Any(command =>
                !string.Equals(command.ExecutionLocation, "remote", StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(command.ExecutorId)
                    && !string.Equals(command.ExecutorId, attempt.ExecutorId, StringComparison.Ordinal))
                || (!string.IsNullOrWhiteSpace(command.HostId)
                    && !string.Equals(command.HostId, attempt.HostId, StringComparison.Ordinal))
                || (!string.IsNullOrWhiteSpace(command.AttemptId)
                    && !string.Equals(command.AttemptId, attempt.AttemptId, StringComparison.Ordinal))))
            return ("ReviewInfra", "CommandAttributionMismatch");
        // AGT-5336: the runner settles an attempt whose own report was refused
        // for good, or never delivered, with a report that carries no evidence.
        if (string.Equals(request.Outcome, "ReviewInfra", StringComparison.Ordinal)
            && request.FailureClassification is "SnapshotUnavailable" or "SourceBundleDigestMismatch"
                or "ReportRejected" or "ReportDeliveryExhausted")
            return ("ReviewInfra", request.FailureClassification);
        if (!string.Equals(subject.RepositoryId, request.Workspace.RepositoryId, StringComparison.Ordinal))
            return ("ReviewInfra", "RepositoryMismatch");
        if (!string.Equals(subject.ExpectedResultSha, request.Workspace.ExpectedResultSha, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(subject.ExpectedResultSha, request.Workspace.ActualHead, StringComparison.OrdinalIgnoreCase))
            return ("ReviewInfra", "ShaMismatch");
        if (request.Workspace.DirtyBefore) return ("ReviewInfra", "DirtyBefore");
        if (request.Workspace.DirtyAfter) return ("ReviewInfra", "MutatedAfter");
        if (string.IsNullOrWhiteSpace(request.Workspace.TreeHash))
            return ("ReviewInfra", "TreeHashMissing");
        if (request.Outcome == ReviewOutcomeKinds.DeliveryMergeConflict)
            return ReviewTargetMergeConflictDto.IsValid(request, subject.Plan)
                ? (ReviewOutcomeKinds.DeliveryMergeConflict, null)
                : ("ReviewInfra", "InvalidTargetMergeConflictEvidence");
        if (ReviewOutcomeKinds.IsPlanSkewReport(request, subject.Plan))
            return (ReviewOutcomeKinds.DeliveryPredatesReviewPlan,
                ReviewOutcomeKinds.DeliveryPredatesReviewPlan);
        if (string.Equals(request.Outcome, "ReviewInfra", StringComparison.Ordinal)
            && request.FailureClassification is "ToolUnavailable" or "ProjectPreparationFailed" or ReviewModelConfigurationPolicy.Classification)
            return ("ReviewInfra", request.FailureClassification);
        if (request.Commands.Any(command =>
                !string.Equals(command.ExpectedResultSha, subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase)
                || (command.WorkspaceRole.StartsWith("baseline", StringComparison.Ordinal)
                    ? string.IsNullOrWhiteSpace(command.BaselineSha)
                      || !string.Equals(command.HeadBefore, command.BaselineSha, StringComparison.OrdinalIgnoreCase)
                      || string.IsNullOrWhiteSpace(command.TreeBefore)
                    : !string.Equals(command.HeadBefore, subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase)
                      || (IsTargetMergeRole(command.WorkspaceRole)
                          ? string.IsNullOrWhiteSpace(subject.Plan.IntegrationRef)
                            || !ValidDigest(command.TreeBefore, 40, 64)
                            || !ValidDigest(command.BaselineSha, 40, 64)
                            || (request.Workspace.IntegrationTipSha is not null
                                && !string.Equals(command.BaselineSha, request.Workspace.IntegrationTipSha, StringComparison.OrdinalIgnoreCase))
                            || request.Commands.Any(other => other.StepId == command.StepId
                                && IsTargetMergeRole(other.WorkspaceRole)
                                && (!string.Equals(other.BaselineSha, command.BaselineSha, StringComparison.OrdinalIgnoreCase)
                                    || !string.Equals(other.TreeBefore, command.TreeBefore, StringComparison.OrdinalIgnoreCase)))
                          : !string.Equals(command.TreeBefore, request.Workspace.TreeHash, StringComparison.OrdinalIgnoreCase)))))
            return ("ReviewInfra", "CommandSubjectMismatch");
        // The lease and immutable checkout already match. A Codex attempt
        // stopped during checkout access cannot supply a complete review.
        if (ReviewCheckoutReadPolicy.IsFailure(request))
        {
            var attemptedCodexAspect = request.Commands.Any(command =>
                command is { Phase: "verification", WorkspaceRole: "candidate" }
                && ReviewCommandKinds.IsAgent(command.ExecutionKind)
                && string.Equals(command.CliType ?? command.FileName, "codex", StringComparison.OrdinalIgnoreCase)
                && subject.Plan.Commands.Any(planned => planned.StepId == command.StepId
                    && planned.Aspect == command.Aspect && ReviewCommandKinds.IsAgent(planned.ExecutionKind)));
            return ("ReviewInfra", attemptedCodexAspect
                ? ReviewCheckoutReadPolicy.FailureClassification
                : "IncompleteCommandEvidence");
        }
        if (ReviewToolchainFailurePolicy.IsUnavailable(request.Commands, request.Artifacts))
            return ("ReviewInfra", "ToolUnavailable");
        if (string.Equals(request.Outcome, "ReviewInfra", StringComparison.Ordinal)
            && request.FailureClassification is "PreparationFailed")
            return ClassifyPreparationFailure(subject, request);
        var candidateSteps = request.Commands
            .Where(command => command.Phase == "verification" && command.WorkspaceRole == "candidate")
            .Select(command => command.StepId)
            .ToHashSet(StringComparer.Ordinal);
        // The runner records the failed read, then stops the aspect run with an empty verdict list.
        var stoppedForMaterial = request.Outcome == "ReviewInfra"
            && request.FailureClassification == ConceptRemoteReviewPolicy.MaterialUnavailable
            && subject.Plan.Commands.Any(command => command.Aspect == "concept-fit"
                && ReviewCommandKinds.IsAgent(command.ExecutionKind) && candidateSteps.Contains(command.StepId));
        var verdictAspects = request.Verdicts.Select(verdict => verdict.Aspect).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!stoppedForMaterial && subject.Plan.RequiredAspects.Any(aspect => !verdictAspects.Contains(aspect)
                && !(missingRange && subject.Plan.Commands.Any(command =>
                    command.Aspect == aspect && ReviewCommandKinds.IsAgent(command.ExecutionKind)))))
            return ("ReviewInfra", "IncompleteReviewReport");
        var commandKeys = request.Commands
            .Select(command => $"{command.Phase}\0{command.WorkspaceRole}\0{command.StepId}")
            .ToHashSet(StringComparer.Ordinal);
        if (commandKeys.Count != request.Commands.Count)
            return ("ReviewInfra", "DuplicateCommandEvidence");
        if (subject.Plan.Commands.Any(command => command.Required && !candidateSteps.Contains(command.StepId)
                && !((missingRange || stoppedForMaterial) && ReviewCommandKinds.IsAgent(command.ExecutionKind))))
            return ("ReviewInfra", "IncompleteCommandEvidence");
        if (ReviewLibraryStepPolicy.MissingPreparationStep(subject.Plan, request.Commands) is not null)
            return ("ReviewInfra", "IncompletePreparationEvidence");
        foreach (var command in request.Commands)
        {
            var planned = subject.Plan.Commands.SingleOrDefault(item =>
                string.Equals(item.StepId, command.StepId, StringComparison.Ordinal));
            var plannedPreparation = (subject.Plan.Preparation ?? []).SingleOrDefault(item =>
                string.Equals(item.StepId, command.StepId, StringComparison.Ordinal));
            if (!CommandMatchesPlan(command, planned, plannedPreparation))
                return ("ReviewInfra", "CommandPlanMismatch");
            if (!ReviewRepeatFilterPolicy.IsValid(command, request.Commands))
                return ("ReviewInfra", "CommandPlanMismatch");
            if (planned?.CompareToBaseline == true
                && command.WorkspaceRole == "candidate"
                && command.BaselineSha is not null
                && (!ValidDigest(command.BaselineSha, 40, 64)
                    || command.NewFailures is null
                    || command.PreExistingFailures is null
                    // AGT-2819: attribution needs the merge base's own exit
                    // status. A report that measured a baseline but withheld it
                    // is incomplete evidence, not a product finding.
                    || command.BaselineExitCode is null or < 0
                    || (command.NewFailures.Count > 0 && !command.RetryPerformed)
                    || (command.FlakyQuarantinedFailures is { Count: > 0 }
                        && (!command.RetryPerformed
                            || command.FlakyQuarantinedFailures.Any(command.NewFailures.Contains)))))
                return ("ReviewInfra", "BaselineEvidenceInvalid");
        }
        if (request.Artifacts.Any(artifact => !ValidArtifact(artifact)))
            return ("ReviewInfra", "ArtifactEvidenceInvalid");
        if (request.Commands.Any(command =>
                command.FinishedAt < command.StartedAt
                || !ValidDigest(command.StdoutSha256, 64)
                || !ValidDigest(command.StderrSha256, 64)))
            return ("ReviewInfra", "CommandEvidenceInvalid");
        var artifactDigests = request.Artifacts
            .Select(artifact => artifact.Sha256)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (request.Commands.Any(command =>
                !artifactDigests.Contains(command.StdoutSha256)
                || !artifactDigests.Contains(command.StderrSha256)))
            return ("ReviewInfra", "ArtifactEvidenceIncomplete");
        if (request.Commands.Any(command => command.Signal is not null || command.ExitCode is null or < 0))
            return ("ReviewInfra", "CommandTerminated");
        if (request.Verdicts.Any(verdict =>
                verdict.Status is not ("pass" or "concerns" or "block" or "fail")))
            return ("ReviewInfra", "InvalidAspectVerdict");
        var failedDeterministic = request.Commands
            .Where(command => command.Phase == "verification"
                              && command.WorkspaceRole == "candidate"
                              && command.ExitCode != 0
                              && !TestQuarantinePolicy.CoversReviewFailure(command)
                              && !ReviewCommandKinds.IsAgent(command.ExecutionKind))
            .ToArray();
        foreach (var failed in failedDeterministic)
        {
            // The request arrives after ReviewReportDiagnosisPolicy.Normalize has
            // rewritten the worker's outcome, so a pre-diagnosis worker is kept by
            // the classification Normalize set, not derived again (AGT-3089).
            if (failed.Diagnosis is null)
                return string.Equals(
                           request.FailureClassification,
                           ReviewReportDiagnosisPolicy.DiagnosisContractUnsupported,
                           StringComparison.Ordinal)
                       || ReviewReportDiagnosisPolicy.IsDiagnosisContractUnsupported(request)
                    ? ("ReviewInfra", ReviewReportDiagnosisPolicy.DiagnosisContractUnsupported)
                    : ("ReviewInfra", "DiagnosisMissing");
            if (string.IsNullOrWhiteSpace(failed.BaselineSha) || failed.BaselineExitCode is null)
                return ("ReviewInfra", "BaselineEvidenceMissing");
            var clean = ReviewRepeatFilterPolicy.DecidingRepeat(failed, request.Commands);
            var precedingBuild = failed.Arguments.Any(argument =>
                    argument.Contains("--no-build", StringComparison.Ordinal))
                ? subject.Plan.Commands.TakeWhile(step => step.StepId != failed.StepId)
                    .LastOrDefault(step => Path.GetFileName(step.FileName) is "dotnet" or "sh" or "bash" or "dash"
                        && step.Arguments.Any(argument => argument.Contains("dotnet build", StringComparison.Ordinal)
                            || argument == "build"))
                : null;
            if (clean is null && failed.Diagnosis.Classification == IntegrationBranchDefectOutcome
                && failed.BaselineExitCode is > 0 && precedingBuild is not null
                && request.Commands.Any(command => command.StepId == precedingBuild.StepId
                    && command.Phase == "verification"
                    && command.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)
                    && command.BaselineSha == failed.BaselineSha
                    && command.ExitCode is > 0))
                continue;
            if (clean is null && failed.Arguments.Any(argument =>
                    argument.Contains("--no-build", StringComparison.Ordinal)))
            {
                clean = request.Commands.FirstOrDefault(command =>
                    command.StepId == precedingBuild?.StepId
                    && command.Phase == "clean-repeat"
                    && command.WorkspaceRole == "clean-repeat"
                    && command.ExitCode is > 0);
            }
            if (clean is null)
                return ("ReviewInfra", "CleanRepeatMissing");
            if (failed.Diagnosis.ChargesCard
                && ((failed.BaselineExitCode != 0
                     && !ReviewReportDiagnosisPolicy.HasNewTestFailures(failed, subject.Plan))
                    || clean.ExitCode == 0
                    || failed.Diagnosis.Confidence <= 0))
                return ("ReviewInfra", ReviewDiagnosisRepeatPolicy.Classification);
        }
        // AGT-2819: a failing verification command is attributed before it is
        // graded. Only a failure the merge base did not already have charges the
        // card; a step that is red on the integration branch too is reported as
        // that branch's defect, with its own terminal and its own alert.
        var attributions = request.Commands
            .Where(command => command.Phase == "verification" && command.WorkspaceRole == "candidate")
            .Select(command => (
                command.StepId,
                Owner: command.Diagnosis is { } diagnosis
                    ? ReviewUnattributedTestFailurePolicy.IsNonBlocking(diagnosis)
                        ? ReviewFailureOwner.Tolerated
                        : diagnosis.ChargesCard
                        ? ReviewFailureOwner.Delivery
                        : command.BaselineExitCode != 0
                            ? ReviewFailureOwner.IntegrationBranch
                            : ReviewFailureOwner.Tolerated
                    : ReviewFailureAttributionPolicy.Failed(command)
                        ? ReviewFailureOwner.Tolerated
                        : ReviewFailureOwner.None))
            .ToArray();
        var hasConceptFit = subject.Plan.Commands.Any(command =>
            ReviewCommandKinds.IsAgent(command.ExecutionKind)
            && string.Equals(command.Aspect, "concept-fit", StringComparison.OrdinalIgnoreCase));
        if (attributions.Any(item => item.Owner == ReviewFailureOwner.Delivery)
            || ReviewGradingPolicy.Grade(request.Verdicts
                .Where(verdict => verdict.Diagnosis?.ChargesCard == true
                                  || (hasConceptFit
                                      && string.Equals(verdict.Aspect, "concept-fit", StringComparison.OrdinalIgnoreCase)
                                      && verdict.Diagnosis?.ChargesCard is null))
                .Select(verdict => verdict.Status))
                == ReviewGrade.ProductFailure)
            return ("ProductFailure", request.FailureClassification ?? "ReviewFinding");
        if (string.Equals(request.Outcome, "ReviewInfra", StringComparison.Ordinal))
            return ("ReviewInfra", string.IsNullOrWhiteSpace(request.FailureClassification)
                ? "UnclassifiedReviewInfrastructure"
                : request.FailureClassification);
        var branchDefects = attributions
            .Where(item => item.Owner == ReviewFailureOwner.IntegrationBranch)
            .Select(item => item.StepId)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (string.Equals(request.Outcome, "Pass", StringComparison.Ordinal)
            || string.Equals(request.Outcome, "ProductFailure", StringComparison.Ordinal)
            || string.Equals(request.Outcome, IntegrationBranchDefectOutcome, StringComparison.Ordinal))
        {
            return branchDefects.Length > 0
                ? (IntegrationBranchDefectOutcome, IntegrationBranchDefectOutcome)
                : ("Pass", request.FailureClassification);
        }
        return ("ReviewInfra", "InvalidReviewOutcome");
    }

    private static (string Outcome, string? Classification) ClassifyPreparationFailure(
        ReviewSubjectDto subject,
        ReviewReportRequest request)
    {
        var preparation = request.Commands
            .Where(command => command.Phase == "preparation")
            .ToArray();
        var failed = preparation.LastOrDefault(command =>
            command.ExitCode != 0 || command.Signal is not null);
        if (failed is null)
            return ("ReviewInfra", "IncompletePreparationEvidence");
        var planned = (subject.Plan.Preparation ?? []).SingleOrDefault(command =>
            string.Equals(command.StepId, failed.StepId, StringComparison.Ordinal));
        if (!CommandMatchesPlan(
                failed,
                plannedCommand: null,
                plannedPreparation: planned))
            return ("ReviewInfra", "CommandPlanMismatch");
        if (failed.Budget is null
            || failed.Budget.LimitMs <= 0
            || failed.Budget.ConsumedMs < 0)
            return ("ReviewInfra", "CommandBudgetEvidenceInvalid");
        if ((!HasUnabridgedArtifact(request.Artifacts, failed.StdoutSha256)
             || !HasUnabridgedArtifact(request.Artifacts, failed.StderrSha256))
            && (!request.ArtifactsReduced
                || !ValidDigest(failed.StdoutSha256, 64)
                || !ValidDigest(failed.StderrSha256, 64)
                || !request.Artifacts.Any(artifact =>
                    ValidArtifact(artifact)
                    && string.Equals(artifact.Sha256, failed.StdoutSha256, StringComparison.OrdinalIgnoreCase))
                || !request.Artifacts.Any(artifact =>
                    ValidArtifact(artifact)
                    && string.Equals(artifact.Sha256, failed.StderrSha256, StringComparison.OrdinalIgnoreCase))))
            return ("ReviewInfra", "ArtifactEvidenceIncomplete");
        return ("ReviewInfra", "PreparationFailed");
    }

    private static bool CommandMatchesPlan(
        ReviewCommandEvidenceDto command,
        ReviewCommandDto? plannedCommand,
        ReviewPreparationCommandDto? plannedPreparation)
    {
        var candidateReportRetry = command.WorkspaceRole.StartsWith(
            ReviewRepeatFilterPolicy.CandidateReportRetryRolePrefix, StringComparison.Ordinal);
        if (command.Phase == "preparation")
        {
            return plannedPreparation is not null
                   && string.Equals(command.Aspect, "preparation", StringComparison.Ordinal)
                   && string.Equals(plannedPreparation.FileName, command.FileName, StringComparison.Ordinal)
                   && plannedPreparation.Arguments.SequenceEqual(command.Arguments, StringComparer.Ordinal)
                   && (command.WorkspaceRole == "candidate"
                       || command.WorkspaceRole is "clean-repeat" or ReviewRepeatFilterPolicy.ConfirmationRole
                       || candidateReportRetry
                       || command.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)
                       || IsTargetMergeRole(command.WorkspaceRole));
        }
        var targetMerge = IsTargetMergeRole(command.WorkspaceRole);
        return (targetMerge ? command.Phase == "target-merge" : command.Phase is "verification" or "clean-repeat")
               && plannedCommand is not null
               && (!targetMerge || !ReviewCommandKinds.IsAgent(plannedCommand.ExecutionKind))
               && string.Equals(plannedCommand.Aspect, command.Aspect, StringComparison.Ordinal)
               && string.Equals(plannedCommand.FileName, command.FileName, StringComparison.Ordinal)
               && plannedCommand.Arguments.SequenceEqual(command.Arguments, StringComparer.Ordinal)
               && string.Equals(plannedCommand.ExecutionKind, command.ExecutionKind, StringComparison.OrdinalIgnoreCase)
               && (!ReviewCommandKinds.IsAgent(plannedCommand.ExecutionKind)
                   || (string.Equals(plannedCommand.Model, command.Model, StringComparison.Ordinal)
                       && string.Equals(plannedCommand.ThinkingLevel, command.ThinkingLevel, StringComparison.Ordinal)))
               && (command.WorkspaceRole == "candidate"
                   || (command.WorkspaceRole == "candidate-report-first" && command.Phase == "verification"
                       && !ReviewCommandKinds.IsAgent(plannedCommand.ExecutionKind))
                   || command.WorkspaceRole == "clean-repeat"
                   || (command.WorkspaceRole == ReviewRepeatFilterPolicy.ConfirmationRole && command.Phase == "clean-repeat"
                       && !ReviewCommandKinds.IsAgent(plannedCommand.ExecutionKind))
                   || (candidateReportRetry && command.Phase == "clean-repeat"
                       && !ReviewCommandKinds.IsAgent(plannedCommand.ExecutionKind))
                   || command.WorkspaceRole.StartsWith("baseline-", StringComparison.Ordinal)
                   || targetMerge);
    }

    private static bool IsTargetMergeRole(string role)
        => role is "target-merge" or "target-merge-repeat";

    private static bool ValidArtifact(ReviewArtifactEvidenceDto artifact)
    {
        if (!ValidDigest(artifact.Sha256, 64) || artifact.SizeBytes < 0) return false;
        if (artifact.ContentBase64 is null) return true;
        try
        {
            var bytes = Convert.FromBase64String(artifact.ContentBase64);
            return bytes.LongLength == artifact.SizeBytes
                   && string.Equals(
                       Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                       artifact.Sha256,
                       StringComparison.OrdinalIgnoreCase);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool HasUnabridgedArtifact(
        IReadOnlyList<ReviewArtifactEvidenceDto> artifacts,
        string digest)
        => artifacts.Any(artifact =>
            string.Equals(artifact.Sha256, digest, StringComparison.OrdinalIgnoreCase)
            && artifact.ContentBase64 is not null
            && ValidArtifact(artifact));

    private async Task<string?> CurrentBriefHashAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        CancellationToken ct)
    {
        // Follow-up rounds append to prompt.md without changing the authored
        // brief. The mirrored metadata is the same version used by completion.
        await using (var versionCommand = Command(connection, """
            SELECT content_base64, object_stored, sha256 FROM task_files
             WHERE task_id = $task AND path = '.metadata/brief-version';
            """, transaction, ("$task", taskId)))
        await using (var versionReader = await versionCommand.ExecuteReaderAsync(ct))
        {
            if (await versionReader.ReadAsync(ct))
            {
                var version = Encoding.UTF8.GetString(ReadTaskContent(
                    versionReader.GetString(0), versionReader.GetInt64(1) != 0,
                    versionReader.IsDBNull(2) ? null : versionReader.GetString(2))).Trim();
                if (!string.IsNullOrWhiteSpace(version)) return version;
            }
        }
        return await CurrentBriefTextAsync(connection, transaction, taskId, ct) is { } brief ? Hash(brief) : null;
    }

    private async Task<CardDesignReference?> ReadCardDesignAsync(
        SqliteConnection connection, SqliteTransaction transaction, string taskId, CancellationToken ct)
    {
        var brief = await CurrentBriefTextAsync(connection, transaction, taskId, ct)
            ?? await ScalarAsync(connection, "SELECT body FROM tasks WHERE id = $task;", ct,
                transaction, ("$task", taskId)) as string;
        return CardDesignReference.Parse(brief);
    }

    private async Task<string?> CurrentBriefTextAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        CancellationToken ct)
    {
        string? encoded = null;
        var objectStored = false;
        string? sha256 = null;
        await using (var command = Command(connection, """
            SELECT content_base64, object_stored, sha256 FROM task_files
             WHERE task_id = $task AND path = 'prompt.md';
            """, transaction, ("$task", taskId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                encoded = reader.GetString(0);
                objectStored = reader.GetInt64(1) != 0;
                sha256 = reader.IsDBNull(2) ? null : reader.GetString(2);
            }
        }
        if (string.IsNullOrWhiteSpace(encoded) && !objectStored) return null;
        try
        {
            return Encoding.UTF8.GetString(ReadTaskContent(encoded ?? string.Empty, objectStored, sha256))
                .TrimStart('\uFEFF');
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private async Task InsertReviewRetryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReviewAuthorityRow attempt,
        DateTime now,
        CancellationToken ct)
    {
        var exists = Convert.ToInt64(await ScalarAsync(connection, """
            SELECT count(*) FROM review_attempts
             WHERE subject_id = $subject AND attempt_number > $number;
            """, ct, transaction, ("$subject", attempt.SubjectId), ("$number", attempt.AttemptNumber)) ?? 0L,
            CultureInfo.InvariantCulture);
        if (exists > 0) return;
        await ExecuteAsync(connection, """
            INSERT INTO review_attempts(
                id, subject_id, task_id, attempt_number, status, created_at)
            VALUES ($id, $subject, $task, $number, 'queued', $now);
            """, ct, transaction,
            ("$id", $"rat_{Guid.NewGuid():N}"), ("$subject", attempt.SubjectId),
            ("$task", attempt.TaskId), ("$number", attempt.AttemptNumber + 1), ("$now", Iso(now)));
        await RenewReviewRepositoryVisibilityAsync(connection, transaction, attempt.SubjectId, ct);
    }

    /// <summary>
    /// AGT-3408: GitHub's private flag for a repository URL, as the connected
    /// App's installations report it; null when no adopted installation lists it.
    /// </summary>
    public Func<string?, bool?>? ReportedRepositoryPrivate { get; set; }

    /// <summary>
    /// AGT-3408: every attempt of a subject shares its sealed plan, so a retry
    /// would keep the visibility of the failed attempt after the setting was
    /// corrected. The successor takes the current visibility instead: the
    /// registration's setting combined with what GitHub reports.
    /// </summary>
    private async Task RenewReviewRepositoryVisibilityAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string subjectId,
        CancellationToken ct)
    {
        string planJson;
        string? repositoryUrl;
        string? registered;
        await using (var command = Command(connection, """
            SELECT s.plan_json, s.repository_url, r.repository_visibility
              FROM review_subjects s
              JOIN tasks t ON t.id = s.task_id
              LEFT JOIN project_repositories r ON r.project_id = t.project_id
             WHERE s.id = $subject;
            """, transaction, ("$subject", subjectId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return;
            planJson = reader.GetString(0);
            repositoryUrl = reader.IsDBNull(1) ? null : reader.GetString(1);
            registered = reader.IsDBNull(2) ? null : reader.GetString(2);
        }
        var plan = JsonSerializer.Deserialize<ReviewPlanDto>(planJson, ReviewJson)
                   ?? throw new InvalidOperationException("Stored review plan is invalid.");
        var current = ReviewRepositoryAccessPolicy.CurrentPrivateRepository(
            plan.PrivateRepository, registered, ReportedRepositoryPrivate?.Invoke(repositoryUrl));
        if (current == plan.PrivateRepository) return;
        await ExecuteAsync(connection, "UPDATE review_subjects SET plan_json = $plan WHERE id = $subject;", ct,
            transaction, ("$plan", JsonSerializer.Serialize(plan with { PrivateRepository = current }, ReviewJson)),
            ("$subject", subjectId));
        await AuditAsync(connection, transaction, "task-server", "review.subject-visibility-renewed", "review-subject",
            subjectId, JsonSerializer.Serialize(new { privateRepository = current }), ct);
    }

    private static async Task EnsureReviewSubjectCurrentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReviewSubjectDto subject,
        CancellationToken ct)
    {
        if (!await IsReviewSubjectCurrentAsync(connection, transaction, subject, ct))
            throw new TaskServerConflictException(
                "review-subject-not-current",
                "Review evidence is bound to a result that no longer owns the task's Auto Review lifecycle.");
    }

    private static async Task<bool> IsReviewSubjectCurrentAsync(
        SqliteConnection connection, SqliteTransaction transaction, ReviewSubjectDto subject, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT t.state,
                   (
                       SELECT r.id
                         FROM runs r
                        WHERE r.task_id = t.id
                          AND r.result_sha IS NOT NULL
                        ORDER BY coalesce(r.finished_at, r.created_at) DESC, r.rowid DESC
                        LIMIT 1
                   )
              FROM tasks t
             WHERE t.id = $task;
            """, transaction, ("$task", subject.TaskId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new KeyNotFoundException("Review task was not found.");
        var state = reader.GetString(0);
        var latestResultRun = reader.IsDBNull(1) ? null : reader.GetString(1);
        return state == "4-auto-review" && latestResultRun == subject.SourceRunId;
    }

    private static async Task AddColumnIfMissingAsync(
        SqliteConnection connection,
        string table,
        string column,
        string type,
        CancellationToken ct)
    {
        await using var command = Command(connection, $"PRAGMA table_info({table});");
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return;
        await reader.DisposeAsync();
        await ExecuteAsync(connection, $"ALTER TABLE {table} ADD COLUMN {column} {type};", ct);
    }

    private static void ValidateOptionalSourceField(SqliteDataReader reader, int ordinal, string? expected, string name)
    {
        var actual = reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new TaskServerConflictException("review-source-mismatch", $"Review {name} does not match the fenced coding result.");
    }

    private static async Task<ReviewSubjectDto?> ReadReviewSubjectByIdempotencyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string key,
        CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT id, task_id, source_run_id, repository_id, repository_url,
                   expected_result_sha, result_ref, source_bundle_artifact_id,
                   source_bundle_sha256, coding_host_id, review_policy_hash,
                   plan_json, created_at
              FROM review_subjects WHERE idempotency_key = $key;
            """, transaction, ("$key", key));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadReviewSubject(reader) : null;
    }

    private static async Task<ReviewSubjectDto?> ReadReviewSubjectAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string subjectId,
        CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT id, task_id, source_run_id, repository_id, repository_url,
                   expected_result_sha, result_ref, source_bundle_artifact_id,
                   source_bundle_sha256, coding_host_id, review_policy_hash,
                   plan_json, created_at
              FROM review_subjects WHERE id = $id;
            """, transaction, ("$id", subjectId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadReviewSubject(reader) : null;
    }

    private static ReviewSubjectDto ReadReviewSubject(SqliteDataReader reader)
        => new(
            reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9), reader.GetString(10),
            JsonSerializer.Deserialize<ReviewPlanDto>(reader.GetString(11), ReviewJson)
                ?? throw new InvalidOperationException("Stored review plan is invalid."),
            Parse(reader.GetString(12)));

    private static ReviewSubjectDto ReadReviewSubjectFromClaim(SqliteDataReader reader)
        => new(
            reader.GetString(1), reader.GetString(2), reader.GetString(13), reader.GetString(14),
            reader.IsDBNull(15) ? null : reader.GetString(15), reader.GetString(16),
            reader.IsDBNull(17) ? null : reader.GetString(17),
            reader.IsDBNull(18) ? null : reader.GetString(18),
            reader.IsDBNull(19) ? null : reader.GetString(19),
            reader.IsDBNull(20) ? null : reader.GetString(20), reader.GetString(21),
            JsonSerializer.Deserialize<ReviewPlanDto>(reader.GetString(22), ReviewJson)
                ?? throw new InvalidOperationException("Stored review plan is invalid."),
            Parse(reader.GetString(23)));

    private static ReviewAttemptDto ReadReviewAttempt(SqliteDataReader reader)
        => new(
            reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
            reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt64(7),
            Parse(reader.GetString(8)), reader.IsDBNull(9) ? null : Parse(reader.GetString(9)),
            reader.IsDBNull(10) ? null : Parse(reader.GetString(10)),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetString(12));

    private static async Task<ReviewExecutorRow> ReadReviewExecutorAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string executorId,
        string instanceId,
        CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT host_id, instance_id, capabilities_json, status
              FROM runners WHERE id = $id;
            """, transaction, ("$id", executorId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new KeyNotFoundException("Review executor is not registered.");
        if (!string.Equals(reader.GetString(1), instanceId, StringComparison.Ordinal))
            throw new TaskServerConflictException("runner-instance-stale", "Review executor instance id is not current.");
        if (!string.Equals(reader.GetString(3), "active", StringComparison.Ordinal))
            throw new TaskServerConflictException("runner-not-active", "Review executor is not active.");
        var capabilities = JsonSerializer.Deserialize<string[]>(reader.GetString(2), ReviewJson) ?? [];
        if (!capabilities.Contains(ReviewCapabilities.ReviewExecutor, StringComparer.Ordinal))
            throw new TaskServerConflictException("review-capability-required", "Runner did not advertise the Remote Review Executor capability.");
        if (capabilities.Contains(ReviewCapabilities.CodingExecutor, StringComparer.Ordinal))
            throw new TaskServerConflictException(
                "review-capability-required",
                "A coding service identity cannot claim separately fenced review work.");
        return new ReviewExecutorRow(
            reader.GetString(0),
            capabilities.ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// Repository credentials require registration and a fresh read proof.
    /// The Codex checkout capability comes from the current instance's sandbox
    /// probe and is held if execution subsequently disproves it.
    /// </summary>
    private async Task<ReviewExecutorRow> WithProvenReviewReadCapabilitiesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReviewExecutorRow executor,
        string executorId,
        string instanceId,
        CancellationToken ct)
    {
        var proven = new HashSet<string>(StringComparer.Ordinal);
        var now = UtcNow;
        await using (var command = Command(connection, """
            SELECT capability_key, fresh_until, health_state FROM runner_capabilities
             WHERE runner_id = $id AND advertised_instance_id = $instance
               AND advertised_status = 'ready'
               AND (capability_key = $checkout OR capability_key LIKE $repositoryPrefix);
            """, transaction, ("$id", executorId), ("$instance", instanceId),
            ("$checkout", ReviewCapabilities.CodexCheckoutRead),
            ("$repositoryPrefix", ReviewRepositoryAccessPolicy.ReadCapabilityPrefix + "%")))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                if (NeedsReadProof(reader.GetString(0)) && Parse(reader.GetString(1)) > now
                    && (reader.GetString(0) != ReviewCapabilities.CodexCheckoutRead
                        || reader.GetString(2) == CapabilityHealthStates.Healthy))
                    proven.Add(reader.GetString(0));
        }
        return executor with
        {
            Capabilities = executor.Capabilities
                .Where(key => !NeedsReadProof(key) || proven.Contains(key))
                .Concat(proven.Where(key => key == ReviewCapabilities.CodexCheckoutRead))
                .ToHashSet(StringComparer.Ordinal),
        };
    }

    private static bool NeedsReadProof(string key)
        => key == ReviewCapabilities.CodexCheckoutRead || key.StartsWith(ReviewRepositoryAccessPolicy.ReadCapabilityPrefix, StringComparison.Ordinal);

    private static async Task<ReviewAuthorityRow> ReadReviewAuthorityAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string attemptId,
        CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT id, subject_id, task_id, attempt_number, status, executor_id,
                   instance_id, host_id, lease_id, fence, acquired_at, expires_at,
                   report_id, report_sha256, report_idempotency_key, outcome,
                   failure_classification, summary, reported_at, cleaned_at, port_base,
                   resource_namespace, created_at, reservation_half_cores, reservation_version,
                   (SELECT terminal_state FROM review_diagnosis_grades WHERE attempt_id = $attempt)
              FROM review_attempts WHERE id = $attempt;
            """, transaction, ("$attempt", attemptId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new KeyNotFoundException("Review attempt was not found.");
        return new ReviewAuthorityRow(
            reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
            reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetInt64(9),
            reader.IsDBNull(10) ? null : Parse(reader.GetString(10)),
            reader.IsDBNull(11) ? null : Parse(reader.GetString(11)),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetString(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.IsDBNull(16) ? null : reader.GetString(16),
            reader.IsDBNull(17) ? null : reader.GetString(17),
            reader.IsDBNull(18) ? null : Parse(reader.GetString(18)),
            reader.IsDBNull(19) ? null : Parse(reader.GetString(19)),
            reader.IsDBNull(20) ? 0 : reader.GetInt32(20),
            reader.IsDBNull(21)
                ? ResourceNamespace(reader.GetString(0), reader.GetInt64(9))
                : reader.GetString(21),
            Parse(reader.GetString(22)), reader.IsDBNull(23) ? null : reader.GetInt32(23),
            reader.IsDBNull(24) ? null : reader.GetInt64(24),
            reader.IsDBNull(25) ? null : reader.GetString(25));
    }

    private static void ValidateReviewAuthority(
        ReviewAuthorityRow attempt,
        string executorId,
        string instanceId,
        string leaseId,
        long fence,
        bool requireLeased,
        bool allowProcessUnknown = false)
    {
        if (!string.Equals(attempt.ExecutorId, executorId, StringComparison.Ordinal)
            || !string.Equals(attempt.InstanceId, instanceId, StringComparison.Ordinal)
            || !string.Equals(attempt.LeaseId, leaseId, StringComparison.Ordinal)
            || attempt.Fence != fence)
            throw new TaskServerConflictException("stale-review-fence", "Review lease, executor instance, or fence is stale.");
        if (requireLeased && !string.Equals(attempt.Status, "leased", StringComparison.Ordinal))
            throw new TaskServerConflictException("review-lease-not-active", $"Review attempt status is '{attempt.Status}'.");
        if (!requireLeased && !allowProcessUnknown && attempt.Status is not ("leased" or "reported"))
            throw new TaskServerConflictException("review-cleanup-not-current", $"Review attempt status is '{attempt.Status}'.");
    }

    private static ReviewLeaseDto ToReviewLease(ReviewAuthorityRow row)
        => new(
            row.LeaseId!, row.AttemptId, row.SubjectId, row.ExecutorId!, row.InstanceId!,
            row.HostId!, row.Fence, row.AcquiredAt!.Value, row.ExpiresAt!.Value,
            row.Status == "leased" ? "active" : row.Status, row.ResourceNamespace,
            row.PortBase);

    private static ReviewAttemptDto ToReviewAttempt(ReviewAuthorityRow row)
        => new(
            row.AttemptId,
            row.SubjectId,
            row.TaskId,
            row.AttemptNumber,
            row.Status,
            row.ExecutorId,
            row.HostId,
            row.Fence,
            row.CreatedAt,
            row.ReportedAt,
            row.CleanedAt,
            row.Outcome,
            row.FailureClassification);

    private static ReviewReportDto ToReviewReport(ReviewAuthorityRow row)
    {
        var checkoutExhausted = TaskServerTransitionAdapter.ReviewCheckoutRetryExhausted(row.FailureClassification, row.AttemptNumber);
        return new(
            row.ReportId!, row.AttemptId, row.SubjectId, row.Outcome!,
            row.FailureClassification, row.Summary, row.ReportSha256!, row.ReportedAt!.Value,
            string.Equals(row.Outcome, "ReviewInfra", StringComparison.Ordinal)
                && !checkoutExhausted && row.DiagnosisTerminalState is null,
            row.DiagnosisTerminalState ?? (checkoutExhausted ? TaskStates.Escalated : TaskStates.AutoReview));
    }

    private async Task QueueReviewOrchestrationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReviewAuthorityRow attempt,
        string actorId,
        CancellationToken ct)
    {
        string? projectId = null;
        string? reportJson = null;
        string? taskState = null;
        string? latestResultRunId = null;
        await using (var command = Command(connection, """
            SELECT task.project_id,
                   review.report_json,
                   task.state,
                   (
                       SELECT run.id
                         FROM runs run
                        WHERE run.task_id = task.id
                          AND run.result_sha IS NOT NULL
                        ORDER BY coalesce(run.finished_at, run.created_at) DESC, run.rowid DESC
                        LIMIT 1
                   )
              FROM review_attempts review
              JOIN tasks task ON task.id = review.task_id
             WHERE review.id = $attempt;
            """, transaction, ("$attempt", attempt.AttemptId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                projectId = reader.GetString(0);
                reportJson = reader.IsDBNull(1) ? null : reader.GetString(1);
                taskState = reader.GetString(2);
                latestResultRunId = reader.IsDBNull(3) ? null : reader.GetString(3);
            }
        }
        if (string.IsNullOrWhiteSpace(projectId)
            || string.IsNullOrWhiteSpace(reportJson)
            || string.IsNullOrWhiteSpace(attempt.Outcome)
            || string.IsNullOrWhiteSpace(attempt.ReportSha256))
        {
            throw new TaskServerConflictException(
                "review-report-incomplete",
                "A cleaned review needs a complete stored report before orchestration can start.");
        }

        var report = JsonSerializer.Deserialize<ReviewReportRequest>(reportJson, ReviewJson)
                     ?? throw new TaskServerConflictException(
                         "review-report-incomplete",
                         "The stored review report cannot be read for orchestration.");
        var subject = await ReadReviewSubjectAsync(connection, transaction, attempt.SubjectId, ct)
                      ?? throw new KeyNotFoundException("Review subject was not found.");
        if (!string.Equals(taskState, "4-auto-review", StringComparison.Ordinal)
            || !string.Equals(latestResultRunId, subject.SourceRunId, StringComparison.Ordinal))
        {
            await AuditAsync(
                connection,
                transaction,
                actorId,
                "review.orchestration-superseded",
                "review-attempt",
                attempt.AttemptId,
                JsonSerializer.Serialize(new
                {
                    taskState,
                    subject.SourceRunId,
                    latestResultRunId,
                }),
                ct);
            return;
        }
        var gates = report.Commands.Select(command =>
        {
            var planned = subject.Plan.Commands.Single(item =>
                string.Equals(item.StepId, command.StepId, StringComparison.Ordinal));
            var owner = ReviewFailureAttributionPolicy.Attribute(planned, command);
            return owner switch
            {
                ReviewFailureOwner.Delivery => new ReviewOrchestrationGateDto(
                    command.StepId,
                    command.Aspect,
                    "failed",
                    attempt.FailureClassification ?? "ReviewCommandFailed"),
                // AGT-2819: red here and red on the merge base. The gate is not
                // green, and saying "passed" would hide the branch defect.
                ReviewFailureOwner.IntegrationBranch => new ReviewOrchestrationGateDto(
                    command.StepId,
                    command.Aspect,
                    "integration-branch-defect",
                    IntegrationBranchDefectOutcome),
                _ => new ReviewOrchestrationGateDto(
                    command.StepId,
                    command.Aspect,
                    "passed",
                    null),
            };
        }).ToArray();
        var payload = new ReviewOrchestrationPayloadDto(
            subject.SourceRunId,
            subject.SubjectId,
            attempt.AttemptId,
            subject.ExpectedResultSha,
            subject.ReviewPolicyHash,
            attempt.ReportSha256,
            attempt.Outcome,
            attempt.FailureClassification,
            attempt.Summary,
            report.Verdicts,
            gates,
            subject.ResultRef,
            subject.Plan);
        await CreateOrchestrationRunCoreAsync(
            connection,
            transaction,
            projectId,
            new CreateOrchestrationRunRequest(
                attempt.TaskId,
                JsonSerializer.Serialize(payload, ReviewJson),
                $"review-orchestration:{attempt.AttemptId}"),
            actorId,
            ct);
    }

    private static async Task<bool> DeliveryExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string attemptId,
        string operation,
        string idempotencyKey,
        string payloadHash,
        CancellationToken ct)
    {
        var deliveryKey = $"{operation}:{attemptId}:{idempotencyKey}";
        await using var command = Command(connection, """
            SELECT attempt_id, operation, payload_sha256
              FROM review_deliveries WHERE delivery_key = $key;
            """, transaction, ("$key", deliveryKey));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return false;
        if (!string.Equals(reader.GetString(0), attemptId, StringComparison.Ordinal)
            || !string.Equals(reader.GetString(1), operation, StringComparison.Ordinal)
            || !string.Equals(reader.GetString(2), payloadHash, StringComparison.Ordinal))
            throw new TaskServerConflictException("idempotency-conflict", "Review delivery key is bound to a different payload.");
        return true;
    }

    private static async Task<ReviewClaimResponse?> ReadReviewReClaimDeliveryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string attemptId,
        string idempotencyKey,
        string payloadHash,
        CancellationToken ct)
    {
        var deliveryKey = $"reclaim:{attemptId}:{idempotencyKey}";
        await using var command = Command(connection, """
            SELECT attempt_id, operation, payload_sha256, response_json
              FROM review_deliveries WHERE delivery_key = $key;
            """, transaction, ("$key", deliveryKey));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        if (!string.Equals(reader.GetString(0), attemptId, StringComparison.Ordinal)
            || !string.Equals(reader.GetString(1), "reclaim", StringComparison.Ordinal)
            || !string.Equals(reader.GetString(2), payloadHash, StringComparison.Ordinal))
        {
            throw new TaskServerConflictException(
                "idempotency-conflict",
                "Review reclaim idempotency key is bound to a different payload.");
        }
        if (reader.IsDBNull(3))
            throw new InvalidOperationException("Stored review reclaim delivery has no durable response.");
        return JsonSerializer.Deserialize<ReviewClaimResponse>(reader.GetString(3), ReviewJson)
               ?? throw new InvalidOperationException("Stored review reclaim response is invalid.");
    }

    private async Task RecordDeliveryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string attemptId,
        string operation,
        string idempotencyKey,
        string payloadHash,
        CancellationToken ct,
        string? responseJson = null)
        => await ExecuteAsync(connection, """
            INSERT INTO review_deliveries(
                delivery_key, attempt_id, operation, payload_sha256, response_json, created_at)
            VALUES ($key, $attempt, $operation, $hash, $response, $now);
            """, ct, transaction,
            ("$key", $"{operation}:{attemptId}:{idempotencyKey}"), ("$attempt", attemptId),
            ("$operation", operation), ("$hash", payloadHash), ("$response", responseJson),
            ("$now", Iso(UtcNow)));

    private static void ValidateReviewSubjectReplay(
        ReviewSubjectDto existing,
        CreateReviewSubjectRequest request)
    {
        if (!string.Equals(existing.TaskId, request.TaskId, StringComparison.Ordinal)
            || !string.Equals(existing.SourceRunId, request.SourceRunId, StringComparison.Ordinal)
            || !string.Equals(existing.RepositoryId, request.RepositoryId, StringComparison.Ordinal)
            || !string.Equals(existing.ExpectedResultSha, request.ExpectedResultSha, StringComparison.OrdinalIgnoreCase)
            || (request.CodingHostId is not null
                && !string.Equals(existing.CodingHostId, request.CodingHostId, StringComparison.Ordinal))
            || !string.Equals(existing.ReviewPolicyHash, request.ReviewPolicyHash, StringComparison.Ordinal)
            || HashJson(existing.Plan) != HashJson(request.Plan))
            throw new TaskServerConflictException("idempotency-conflict", "Review subject idempotency key is bound to different immutable facts.");
    }

    private static bool ValidDigest(string? value, params int[] lengths)
        => value is not null
           && lengths.Contains(value.Length)
           && value.All(Uri.IsHexDigit);

    private static string HashJson<T>(T value)
        => Hash(JsonSerializer.Serialize(value, ReviewJson));

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool IsContainedPath(string root, string path)
    {
        var normalizedRoot = NormalizeReportedPath(root);
        var normalizedPath = NormalizeReportedPath(path);
        return normalizedRoot is not null
               && normalizedPath is not null
               && normalizedPath.StartsWith(normalizedRoot + "/", StringComparison.Ordinal);
    }

    private static bool IsReviewTempPath(string workspace, string temp)
    {
        if (IsContainedPath(workspace, temp)) return true;
        var normalized = NormalizeReportedPath(temp);
        var expected = $"/{ReviewTemporaryDirectory.Name(workspace)}/{ReviewTemporaryDirectory.Candidate}";
        return normalized is not null && normalized.EndsWith(expected, StringComparison.Ordinal);
    }

    private static bool WorkspaceMatchesNamespace(string workspace, string resourceNamespace)
    {
        var normalized = NormalizeReportedPath(workspace);
        return normalized is not null
               && string.Equals(
                   normalized.Split('/')[^1],
                   resourceNamespace,
                   StringComparison.Ordinal);
    }

    private static string? NormalizeReportedPath(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0')) return null;
        var segments = value.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
            return null;
        return string.Join('/', segments);
    }

    private static string ResourceNamespace(string attemptId, long fence)
        => "review-" + new string(attemptId.ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray())
           + "-f" + fence.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Registered capabilities <paramref name="subject"/> needs and
    /// <paramref name="executor"/> lacks; empty when the executor can serve it.
    /// </summary>
    private IReadOnlyList<string> MissingSubjectCapabilities(ReviewExecutorRow executor, ReviewSubjectDto subject)
    {
        var missing = new List<string>(ReviewLibraryStepPolicy.MissingCapabilities(subject.Plan, executor.Capabilities, routePending: _modelRouteAdmission is not null));
        void Require(bool needed, string key)
        {
            if (needed && !executor.Capabilities.Contains(key) && !missing.Contains(key)) missing.Add(key);
        }
        Require(!string.IsNullOrWhiteSpace(subject.RepositoryUrl), ReviewCapabilities.GitMaterialization);
        // AGT-3077: a private repository is claimable only with a scoped read credential.
        foreach (var key in ReviewRepositoryAccessPolicy.MissingCapabilities(
                     subject.Plan, subject.RepositoryUrl, executor.Capabilities))
            Require(true, key);
        Require(!string.IsNullOrWhiteSpace(subject.SourceBundleArtifactId),
            ReviewCapabilities.SourceBundleMaterialization);
        Require(subject.Plan.RequiresVisualReview, ReviewCapabilities.VisionReview);
        Require(subject.Plan.Commands.Any(command => command.CompareToBaseline), ReviewCapabilities.BaselineComparison);
        Require(subject.Plan.Preparation is { Count: > 0 }, ReviewCapabilities.DependencyPreparation);
        Require(subject.Plan.RequiredAspects.Any(aspect =>
                aspect is "completion" or "requirements" or "code-quality" or "documentation" or "evidence"),
            ReviewCapabilities.SemanticReview);
        foreach (var command in subject.Plan.Commands.Where(command =>
                     ReviewCommandKinds.IsAgent(command.ExecutionKind)))
        {
            Require(true, ReviewCapabilities.SemanticReview);
            if (string.IsNullOrWhiteSpace(command.CliType)
                || _modelRouteAdmission is not null && command.ModelSelection is null) continue;
            Require(true, CapabilityProtocol.CliExecution(command.CliType));
            Require(true, CapabilityProtocol.ProviderAuthentication(command.CliType));
        }
        return missing.Order(StringComparer.Ordinal).ToArray();
    }

    private sealed record ReviewExecutorRow(string HostId, IReadOnlySet<string> Capabilities);

    private sealed record ReviewAuthorityRow(
        string AttemptId,
        string SubjectId,
        string TaskId,
        int AttemptNumber,
        string Status,
        string? ExecutorId,
        string? InstanceId,
        string? HostId,
        string? LeaseId,
        long Fence,
        DateTime? AcquiredAt,
        DateTime? ExpiresAt,
        string? ReportId,
        string? ReportSha256,
        string? ReportIdempotencyKey,
        string? Outcome,
        string? FailureClassification,
        string? Summary,
        DateTime? ReportedAt,
        DateTime? CleanedAt,
        int PortBase,
        string ResourceNamespace,
        DateTime CreatedAt,
        int? ReservationHalfCores,
        long? ReservationVersion,
        string? DiagnosisTerminalState);
}
