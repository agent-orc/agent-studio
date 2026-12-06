using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace AgentStudio.TaskServer;

public sealed class AuthorCheckPilotOptions
{
    public bool Enabled { get; set; }
    public string ProjectId { get; set; } = "";
    public string RepositoryId { get; set; } = "";
    public string RunId { get; set; } = "";
    public string SourceHostId { get; set; } = "agent-runner-01";
    public string ExecutorHostId { get; set; } = "";
    public string ExecutorId { get; set; } = "";
    public string ProtectedWorkPrincipalId { get; set; } = "";
    public string Base { get; set; } = "";
    public string Solution { get; set; } = "";
    public string Image { get; set; } = "";
    public int HalfCores { get; set; } = 2;
    public int MemoryMiB { get; set; } = 4096;
    public int TimeoutSeconds { get; set; } = AuthorCheckProtocol.DefaultExecutionSeconds;
    public bool MeasuredRoutingEnabled { get; set; }
    public DateTime? ProtectedLatencyVerifiedAt { get; set; }
    public List<AuthorCheckTimingPair> TimingPairs { get; set; } = [];
    public string? ProjectDefinitionPath { get; set; }
    public string? ProjectDefinitionSha256 { get; set; }
    public Dictionary<string, AuthorCheckTypedPlan> Plans { get; set; } = new(StringComparer.Ordinal);

    internal AuthorCheckProfile? Profile(string name = AuthorCheckProtocol.Name)
    {
        var pin = Image.Split("@sha256:", StringSplitOptions.None);
        if (!AuthorCheckProtocol.IsName(name)) return null;
        var hasProjectDefinition = ProjectDefinitionPath is not null || ProjectDefinitionSha256 is not null;
        AuthorCheckTypedPlan? plan = null;
        if (hasProjectDefinition)
        {
            if (!Path.IsPathFullyQualified(ProjectDefinitionPath ?? "")
                || !AuthorCheckProtocol.IsHex(ProjectDefinitionSha256, 64) || Plans.Count != 0)
                return null;
        }
        else if (!Plans.TryGetValue(name, out plan) && name != AuthorCheckProtocol.Name)
            return null;
        if (plan is not null && (string.IsNullOrWhiteSpace(plan.Revision) || plan.Revision.Length > 160
            || plan.TimeoutSeconds is <= 0 || plan.TimeoutSeconds > TimeoutSeconds
            || plan.Steps is not { Count: >= 1 and <= 8 } || !plan.Steps.All(ValidStep)))
            return null;
        return Enabled && new[] { ProjectId, RepositoryId, RunId, SourceHostId, ExecutorHostId, ExecutorId,
                ProtectedWorkPrincipalId }.All(value => !string.IsNullOrWhiteSpace(value))
            && SourceHostId != ExecutorHostId
            && AuthorCheckProtocol.IsHex(Base, 40)
            && AuthorCheckProtocol.IsTarget(Solution, ".sln")
            && pin.Length == 2 && pin[0].Length > 0 && AuthorCheckProtocol.IsHex(pin[1], 64)
            && HalfCores is >= 1 and <= 8 && MemoryMiB is >= 512 and <= 8192
            && TimeoutSeconds is >= 1 and <= 1200
            ? new(RepositoryId, Base, Solution, Image, plan?.TimeoutSeconds ?? TimeoutSeconds, HalfCores, MemoryMiB, ProjectDefinitionSha256, plan)
            : null;
    }

    private static bool ValidStep(AuthorCheckStep? step)
        => step is not null && step.Kind switch
        {
            "dotnet-restore" or "dotnet-build" or "dotnet-test" or "dotnet-format" =>
                AuthorCheckProtocol.IsTarget(step.Target, ".sln") || AuthorCheckProtocol.IsTarget(step.Target, ".csproj"),
            _ => false,
        };
}

public sealed partial class TaskServerStore
{
    private readonly SemaphoreSlim _authorCheckUpload = new(1);
    private readonly IOptionsMonitor<TaskServerOptions>? _authorCheckOptions;
    private AuthorCheckPilotOptions Pilot => _authorCheckOptions?.CurrentValue.AuthorCheck ?? _options.AuthorCheck;
    private string AuthorCheckSourceRoot => Path.Combine(DataDirectory, "author-check-source");
    private string SourcePath(string checkId) => Path.Combine(AuthorCheckSourceRoot, checkId + ".bundle");

    private sealed record CheckRow(
        string Id, AuthorCheckSubmission Submission, AuthorCheckProfile Profile, string ReuseKey,
        DateTime Enqueued, string? AttemptId, DateTime? Deadline, string? Grant,
        AuthorCheckReceipt? Receipt, DateTime? SettledAt, DateTime? ExecutionDeadline, AuthorCheckPlan? ClaimedPlan);

    private static async Task ApplyAuthorCheckMigrationAsync(SqliteConnection connection, CancellationToken ct)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS author_checks(
                id TEXT PRIMARY KEY REFERENCES post_work_subjects(id),
                submission_json TEXT NOT NULL,
                profile_json TEXT NOT NULL,
                plan_digest TEXT NOT NULL,
                enqueued_at TEXT NOT NULL,
                attempt_id TEXT,
                deadline TEXT,
                source_grant TEXT,
                receipt_json TEXT,
                settled_at TEXT
            );
            CREATE TABLE IF NOT EXISTS author_check_requests(
                run_id TEXT NOT NULL,
                request_id TEXT NOT NULL,
                submission_json TEXT NOT NULL,
                check_id TEXT NOT NULL REFERENCES author_checks(id),
                PRIMARY KEY(run_id, request_id)
            );
            CREATE TABLE IF NOT EXISTS author_check_protected_work(
                host_id TEXT PRIMARY KEY,
                active INTEGER NOT NULL,
                queued INTEGER NOT NULL,
                observed_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS author_check_executor_poll(
                host_id TEXT PRIMARY KEY,
                request_json TEXT NOT NULL,
                observed_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS author_check_input_traffic(
                project_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                observed_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_author_check_input_traffic
                ON author_check_input_traffic(project_id, kind, observed_at);
            """, ct);
        await EnsureColumnAsync(connection, "author_checks", "execution_deadline", "TEXT", ct);
        await EnsureColumnAsync(connection, "author_checks", "bridge_slots", "INTEGER", ct);
        await EnsureColumnAsync(connection, "author_checks", "log_artifact_id", "TEXT", ct);
        await EnsureColumnAsync(connection, "author_checks", "claimed_plan_json", "TEXT", ct);
        await EnsureColumnAsync(connection, "author_check_protected_work", "bridge_slots", "INTEGER", ct);
        await EnsureColumnAsync(connection, "author_check_input_traffic", "request_key", "TEXT", ct);
        await ExecuteAsync(connection, """
            CREATE INDEX IF NOT EXISTS ix_author_checks_log_artifact ON author_checks(log_artifact_id)
                WHERE log_artifact_id IS NOT NULL;
            UPDATE author_checks SET log_artifact_id = id || '_log'
             WHERE log_artifact_id IS NULL AND json_extract(receipt_json, '$.logPath') IS NOT NULL;
            """, ct);
    }

    public async Task<AuthorCheckProfile> GetAuthorCheckProfileAsync(
        AuthorCheckParent parent, string principalId, CancellationToken ct)
    {
        RequireAdmission();
        AuthorCheckProfile? profile = null;
        await InWriteTransactionAsync(async (connection, tx) =>
        {
            var pilot = Pilot;
            await CheckParentAsync(connection, tx, parent, principalId, pilot, ct);
            profile = RequirePilot(pilot, parent);
        }, ct);
        return profile! with { CommandCapability = PortableScriptCapabilities.NamedAuthorCheck };
    }

    public async Task<AuthorCheckReceipt> SubmitAuthorCheckAsync(
        AuthorCheckSubmission submission, string principalId, Stream body, CancellationToken ct)
    {
        RequireAdmission();
        var source = submission.Snapshot;
        if (submission.RequestId == Guid.Empty || !AuthorCheckProtocol.IsName(submission.Name)
            || !AuthorCheckProtocol.IsHex(source.Commit, 40) || !AuthorCheckProtocol.IsHex(source.Tree, 40)
            || !AuthorCheckProtocol.IsHex(source.Sha256, 64) || source.Bytes is < 1 or > AuthorCheckProtocol.BundleLimit
            || submission.CommandEvidence is { } evidence && (evidence.Binary?.IsValid() != true
                || evidence.HelperSha256 is not null && !AuthorCheckProtocol.IsHex(evidence.HelperSha256, 64)))
            throw new ArgumentException("The author-check snapshot or name is invalid.");

        var requestJson = JsonSerializer.Serialize(submission, PostWorkJson);
        var requestId = submission.RequestId.ToString("N");
        var requestKey = Hash(Encoding.UTF8.GetBytes(requestJson));
        AuthorCheckReceipt? receipt = null;
        string? reuseKey = null;
        await InWriteTransactionAsync(async (connection, tx) =>
        {
            RequireAdmission();
            var pilot = Pilot;
            await CheckParentAsync(connection, tx, submission.Parent, principalId, pilot, ct);
            receipt = await ReplayAsync(connection, tx);
            if (receipt is not null) return;
            var profile = RequirePilot(pilot, submission.Parent, submission.Name);
            if (source.Base != profile.Base)
                throw new ArgumentException("The author-check source prerequisite differs from the approved prerequisite.");
            ResolvePlan(submission, profile, pilot);
            reuseKey = ReuseKey(submission, profile);
            await RecordAuthorCheckTrafficAsync(connection, tx, pilot.ProjectId, "submit",
                AuthorCheckPolicy.SubmissionMinuteLimit, ct, requestKey);
        }, ct);
        if (receipt is not null) return receipt;

        // The pilot permits one staged body. No staged bytes survive a Task Server
        // process restart unless the bundle has already been registered on disk.
        if (!await _authorCheckUpload.WaitAsync(TimeSpan.FromSeconds(5), ct))
            throw new TaskServerConflictException("author-check-upload-busy", "One author-check upload is already staged.");
        try
        {
            await InWriteTransactionAsync(async (connection, tx) =>
            {
                RequireAdmission();
                var pilot = Pilot;
                await CheckParentAsync(connection, tx, submission.Parent, principalId, pilot, ct);
                receipt = await ReplayAsync(connection, tx);
                if (receipt is null)
                    await RecordAuthorCheckTrafficAsync(connection, tx, pilot.ProjectId, "upload",
                        AuthorCheckPolicy.UploadMinuteLimit, ct);
            }, ct);
            if (receipt is not null) return receipt;

            using var upload = CancellationTokenSource.CreateLinkedTokenSource(ct);
            upload.CancelAfter(TimeSpan.FromSeconds(AuthorCheckProtocol.RegistrationSeconds));
            var bytes = new byte[source.Bytes];
            await body.ReadExactlyAsync(bytes, upload.Token);
            if (await body.ReadAsync(new byte[1], upload.Token) != 0 || Hash(bytes) != source.Sha256)
                throw new ArgumentException("The author-check bundle digest or size differs from its declaration.");
            await InWriteTransactionAsync(async (connection, tx) =>
            {
                RequireAdmission();
                var pilot = Pilot;
                var parent = await CheckParentAsync(connection, tx, submission.Parent, principalId, pilot, upload.Token);
                receipt = await ReplayAsync(connection, tx);
                if (receipt is not null) return;
                var current = RequirePilot(pilot, submission.Parent, submission.Name);
                if (ReuseKey(submission, current) != reuseKey)
                    throw new TaskServerConflictException("author-check-profile-changed", "The approved check plan changed.");
                var approvedPlan = ResolvePlan(submission, current, pilot);
                var now = UtcNow;
                var cardChecks = await ReadAuthorChecksAsync(connection, tx, """
                    SELECT a.id FROM author_checks a JOIN post_work_subjects p ON p.id = a.id
                     WHERE p.task_id = $card AND (a.enqueued_at > $hour OR a.receipt_json IS NULL
                        OR a.settled_at > $reuse OR EXISTS (
                            SELECT 1 FROM post_work_attempts w WHERE w.id = a.attempt_id AND w.state = 'live'))
                     ORDER BY a.enqueued_at, a.rowid;
                    """, upload.Token, ("$card", parent.TaskId), ("$hour", Iso(now.AddHours(-1))),
                    ("$reuse", Iso(now - AuthorCheckPolicy.ReceiptReuse)));
                for (var i = 0; i < cardChecks.Count; i++)
                    cardChecks[i] = await ReapCheckAsync(connection, tx, cardChecks[i], upload.Token);
                bool SameKey(CheckRow item) => item.Submission.Parent == submission.Parent
                    && item.Submission.Snapshot.Tree == source.Tree && item.ReuseKey == reuseKey
                    && item.Submission.CommandEvidence == submission.CommandEvidence;
                var matching = cardChecks.LastOrDefault(item => SameKey(item)
                    && (item.Receipt is not { } previous
                        || AuthorCheckPolicy.Reusable(previous.Status, item.SettledAt, now)
                        && (approvedPlan is null
                            || AuthorCheckPlanEvidence.IsConsistent(approvedPlan, previous.Status, previous.ExitCode, previous.Steps))));
                var checkId = matching?.Id ?? $"ac_{Guid.NewGuid():N}";
                if (matching is null)
                {
                    var held = await ScalarAsync(connection, """
                        SELECT 1 FROM author_checks a JOIN post_work_subjects p ON p.id = a.id
                         JOIN post_work_attempts w ON w.id = a.attempt_id
                         WHERE p.task_id = $card AND w.state = 'live' LIMIT 1;
                        """, upload.Token, tx, ("$card", parent.TaskId));
                    var projectCount = Convert.ToInt32(await ScalarAsync(connection, """
                        SELECT count(*) FROM author_checks a JOIN post_work_subjects p ON p.id = a.id
                         WHERE p.project_id = $project AND a.enqueued_at > $hour;
                        """, upload.Token, tx, ("$project", pilot.ProjectId), ("$hour", Iso(now.AddHours(-1)))));
                    var refusal = AuthorCheckPolicy.RefuseEnqueue(cardChecks.Any(item => item.Receipt is null),
                        held is not null, cardChecks.Count(item => item.Enqueued > now.AddHours(-1)), projectCount);
                    if (refusal is not null)
                        throw new TaskServerConflictException(refusal, "The card has a check in flight, awaiting cleanup, or at its rolling hourly limit.");
                    await PersistAuthorCheckSourceAsync(checkId, bytes, upload.Token);
                    // The upload can outlive a lease even while other writes are fenced by this transaction.
                    var latest = Pilot;
                    await CheckParentAsync(connection, tx, submission.Parent, principalId, latest, upload.Token);
                    RequireAdmission();
                    if (latest.ProjectId != pilot.ProjectId
                        || ReuseKey(submission, RequirePilot(latest, submission.Parent, submission.Name)) != reuseKey)
                        throw new TaskServerConflictException("author-check-profile-changed", "The approved check plan changed.");
                    await ExecuteAsync(connection, """
                        INSERT INTO post_work_subjects(id, idempotency_key, project_id, task_id, lane_entry_id,
                            source_run_id, subject_json, policy_digest, owner, state, cohort_phase,
                            shadow_status, shadow_reasons_json, created_at, updated_at)
                        VALUES ($id, $id, $project, $task, '', $run, $json, $plan, 'host', 'retired',
                            'author-check', 'excluded', '[]', $now, $now);
                        INSERT INTO author_checks(id, submission_json, profile_json, plan_digest, enqueued_at)
                        VALUES ($id, $submission, $profile, $key, $now);
                        """, upload.Token, tx, ("$id", checkId), ("$project", pilot.ProjectId), ("$task", parent.TaskId),
                        ("$run", parent.RunId), ("$json", JsonSerializer.Serialize(
                            new PostWorkImmutable([AuthorCheckProtocol.Kind], [], []), PostWorkJson)),
                        ("$plan", submission.Selection?.PlanDigest ?? reuseKey), ("$key", reuseKey),
                        ("$now", Iso(now)), ("$submission", requestJson),
                        ("$profile", JsonSerializer.Serialize(current, PostWorkJson)));
                    await AuditAsync(connection, tx, principalId, "author-check.enqueued", AuthorCheckProtocol.Kind,
                        checkId, JsonSerializer.Serialize(source, PostWorkJson),
                        upload.Token);
                }
                await ExecuteAsync(connection, """
                    INSERT INTO author_check_requests(run_id, request_id, submission_json, check_id)
                    VALUES ($run, $request, $submission, $id);
                    """, upload.Token, tx, ("$run", parent.RunId), ("$request", requestId),
                    ("$submission", requestJson), ("$id", checkId));
                receipt = ReceiptFor(matching ?? (await ReadCheckAsync(connection, tx, checkId, upload.Token))!);
                if (submission.Selection is not null)
                    receipt = receipt with { SubmissionDisposition = matching is null ? "enqueued" : "deduplicated" };
            }, upload.Token);
            return receipt!;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TaskServerConflictException("author-check-upload-expired", "The staged author-check input expired.");
        }
        finally { _authorCheckUpload.Release(); }

        async Task<AuthorCheckReceipt?> ReplayAsync(SqliteConnection connection, SqliteTransaction tx)
        {
            string id;
            string prior;
            await using (var command = Command(connection, """
                SELECT check_id, submission_json FROM author_check_requests WHERE run_id = $run AND request_id = $request;
                """, tx, ("$run", submission.Parent.RunId), ("$request", requestId)))
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) return null;
                id = reader.GetString(0);
                prior = reader.GetString(1);
            }
            if (JsonSerializer.Deserialize<AuthorCheckSubmission>(prior, PostWorkJson) != submission)
                throw new TaskServerConflictException("author-check-replay-conflict", "This request ID already names another submission.");
            var replay = ReceiptFor(await ReapCheckAsync(connection, tx, (await ReadCheckAsync(connection, tx, id, ct))!, ct));
            return submission.Selection is null ? replay : replay with { SubmissionDisposition = "replayed" };
        }
    }

    public async Task<AuthorCheckReceipt> ReadAuthorCheckAsync(
        string id, AuthorCheckParent parent, string principalId, CancellationToken ct)
    {
        RequireWritable();
        AuthorCheckReceipt? receipt = null;
        await InWriteTransactionAsync(async (connection, tx) =>
        {
            await CheckParentAsync(connection, tx, parent, principalId, Pilot, ct);
            if (Guid.TryParseExact(id, "N", out _))
                id = await ScalarAsync(connection, """
                    SELECT check_id FROM author_check_requests WHERE run_id = $run AND request_id = $id;
                    """, ct, tx, ("$run", parent.RunId), ("$id", id)) as string ?? "";
            var check = await ReadCheckAsync(connection, tx, id, ct);
            if (check is null || check.Submission.Parent != parent)
                throw new KeyNotFoundException("Author check was not found.");
            receipt = ReceiptFor(await ReapCheckAsync(connection, tx, check, ct));
        }, ct);
        return receipt!;
    }

    public async Task<bool> ObserveAuthorCheckProtectedWorkAsync(
        AuthorCheckProtectedWork facts, string principalId, CancellationToken ct)
    {
        var pilot = Pilot;
        if (pilot.Profile() is null || principalId != pilot.ProtectedWorkPrincipalId || facts.HostId != pilot.ExecutorHostId)
            throw new TaskServerConflictException("author-check-protected-work-host", "Protected work facts are outside the approved pilot.");
        if (facts.Active is < 0 or > 256 || facts.Queued < 0 || facts.BridgeSlots is < 0 or > 64
            || (facts.BridgeSlots == 0 && facts.Active != 0))
            throw new ArgumentException("Protected work counters are invalid.");
        await InWriteTransactionAsync(async (connection, tx) =>
            await ExecuteAsync(connection, """
                INSERT INTO author_check_protected_work(host_id, active, queued, observed_at, bridge_slots)
                VALUES ($host, $active, $queued, $now, $slots)
                ON CONFLICT(host_id) DO UPDATE SET active = excluded.active, queued = excluded.queued,
                    observed_at = excluded.observed_at, bridge_slots = excluded.bridge_slots;
                """, ct, tx, ("$host", facts.HostId), ("$active", facts.Active),
                ("$queued", facts.Queued), ("$now", Iso(UtcNow)), ("$slots", facts.BridgeSlots)), ct);
        return true;
    }

    private async Task<PostWorkClaimResponse?> ClaimAuthorCheckAsync(
        SqliteConnection connection, SqliteTransaction tx, PostWorkClaimRequest request, string hostId,
        HostPlacementAdvertisement? host, RuntimeCapacitySettingsDto? capacity, CancellationToken ct)
    {
        var pilot = Pilot;
        if (hostId != pilot.ExecutorHostId || request.ExecutorId != pilot.ExecutorId || pilot.Profile() is null)
            return null;
        var now = UtcNow;
        var candidates = await ReadAuthorChecksAsync(connection, tx, """
            SELECT a.id FROM author_checks a
             WHERE a.receipt_json IS NULL OR EXISTS (
                 SELECT 1 FROM post_work_attempts w WHERE w.id = a.attempt_id AND w.state = 'live')
             ORDER BY a.enqueued_at, a.rowid;
            """, ct);
        for (var i = 0; i < candidates.Count; i++)
            candidates[i] = await ReapCheckAsync(connection, tx, candidates[i], ct);

        var admission = await ReadAuthorCheckAdmissionAsync(connection, tx, request, hostId, host, capacity, pilot, ct);
        if (admission is null || capacity is null) return null;
        var (bridge, legacyBudget, reservations) = admission;
        var physical = capacity.PhysicalReservation;
        foreach (var check in candidates)
        {
            if (check.Receipt is not null || check.AttemptId is not null) continue;
            if (check.Submission.Selection is not null && !request.AcceptAuthorCheckPlans) continue;
            if (check.Profile.TypedPlan is not null && !request.AcceptAuthorCheckTypedPlans) continue;
            AuthorCheckPlan? plan;
            try { plan = ResolvePlan(check.Submission, check.Profile, pilot); }
            catch (Exception ex) when (ex is ArgumentException or TaskServerConflictException)
            {
                await CloseCheckAsync(connection, tx, check,
                    ReceiptFor(check) with { Status = "unavailable", Reason = ex.Message }, ct);
                continue;
            }
            if (!File.Exists(SourcePath(check.Id)))
            {
                await CloseCheckAsync(connection, tx, check,
                    ReceiptFor(check) with { Status = "unavailable", Reason = "The staged source is unavailable." }, ct);
                continue;
            }
            PhysicalHostGrant? physicalGrant = null;
            if (reservations is not null)
            {
                var reservation = await EvaluateHostReservationAsync(connection, tx, hostId, request.ExecutorId,
                    ReservationRole.AuthorCheck, request.RuntimeCapacityAppliedVersion, capacity, reservations,
                    ct, check.Profile.HalfCores, physicalLaunchReady: request.PhysicalLaunchReady);
                if (!reservation.Admission.Admitted) continue;
                physicalGrant = reservation.Grant;
            }
            var subject = (await ReadPostWorkSubjectAsync(connection, tx, "id", check.Id, ct))!;
            var lease = await AcquirePostWorkAttemptAsync(connection, tx, subject, PostWorkExecutorKinds.Host,
                request.ExecutorId, request.InstanceId, hostId, AuthorCheckProtocol.LeaseSeconds,
                physicalGrant?.AllocationVersion ?? capacity.AllocationVersion,
                physicalGrant?.HalfCores ?? check.Profile.HalfCores, now, ct, physicalGrant);
            var grant = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var executionDeadline = now.AddSeconds(plan?.TimeoutSeconds ?? check.Profile.TimeoutSeconds);
            var deadline = executionDeadline.AddSeconds(AuthorCheckProtocol.SettlementSeconds);
            await ExecuteAsync(connection, """
                UPDATE author_checks SET attempt_id = $attempt, deadline = $deadline, source_grant = $grant,
                    execution_deadline = $execution, bridge_slots = $bridge, claimed_plan_json = $plan WHERE id = $id;
                """, ct, tx, ("$attempt", lease.AttemptId), ("$deadline", Iso(deadline)), ("$grant", grant),
                ("$execution", Iso(executionDeadline)), ("$bridge", bridge.ReservedSlots), ("$id", check.Id),
                ("$plan", plan is null ? null : JsonSerializer.Serialize(plan, PostWorkJson)));
            await AuditAsync(connection, tx, request.ExecutorId, "author-check.claimed", AuthorCheckProtocol.Kind,
                check.Id, JsonSerializer.Serialize(new
                {
                    lease.AttemptId, lease.Fence, lease.AuthorityEpoch, lease.AllocationVersion, lease.GrantHalfCores,
                    hostId, check.Profile.MemoryMiB, deadline, executionDeadline,
                    Occupied = reservations is null ? legacyBudget.Occupied : reservations.HalfCores + physical!.BridgeGateHalfCores,
                    Limit = physical?.CpuHalfCores ?? legacyBudget.Limit,
                    BudgetUnit = physical is null ? "slots" : "half-cores",
                    BridgeSlots = bridge.ReservedSlots,
                }, PostWorkJson), ct);
            return new("claimed", subject, lease,
                AuthorCheck: new(check.Submission.Snapshot, check.Profile, ReceiptFor(check).PlanDigest, deadline, executionDeadline, plan, RecordExecutionBinary: true),
                SourceGrant: grant);
        }
        return null;
    }

    private sealed record AuthorCheckAdmission(BridgeDemand Bridge, (int Occupied, int Limit) LegacyBudget,
        HostReservationOccupancy? Reservations);

    private async Task<AuthorCheckAdmission?> ReadAuthorCheckAdmissionAsync(
        SqliteConnection connection, SqliteTransaction tx, PostWorkClaimRequest request, string hostId,
        HostPlacementAdvertisement? host, RuntimeCapacitySettingsDto? capacity, AuthorCheckPilotOptions pilot, CancellationToken ct)
    {
        var now = UtcNow;
        if (!request.AcceptAuthorCheck || pilot.Profile() is not { } profile || request.ExecutorId != pilot.ExecutorId
            || hostId != pilot.ExecutorHostId || host?.RunnerId != request.ExecutorId
            || host.InstanceId != request.InstanceId || capacity is null
            || request.AuthorCheckImage != profile.Image
            || request.AuthorCheckDiskFreeBytes is null or < 8L * 1024 * 1024 * 1024)
            return null;
        var projects = await ReadHostProjectPolicyAsync(connection, tx, hostId, ct);
        if (projects is null || !projects.AllowAllProjects && !projects.AllowedProjectIds.Contains(pilot.ProjectId))
            return null;

        var bridge = await ReadBridgeDemandAsync(connection, tx, hostId, ct);
        if (bridge is null) return null;
        var protectedQueued = await ScalarAsync(connection, """
            SELECT EXISTS (
                SELECT 1 FROM review_attempts a JOIN tasks t ON t.id = a.task_id
                 WHERE a.status = 'queued' AND t.state = '4-auto-review'
                   AND ($all = 1 OR t.project_id IN (SELECT value FROM json_each($projects))))
                OR EXISTS (
                    SELECT 1 FROM gate_attempts a JOIN gate_subjects s ON s.id = a.subject_id
                    LEFT JOIN tasks t ON t.id = s.task_id
                     WHERE a.state = 'queued' AND s.dispatch_deadline > $now
                       AND ($all = 1 OR coalesce(t.project_id, json_extract(s.subject_json, '$.projectId'))
                           IN (SELECT value FROM json_each($projects))));
            """, ct, tx, ("$now", Iso(now)), ("$all", projects.AllowAllProjects ? 1 : 0),
            ("$projects", JsonSerializer.Serialize(projects.AllowedProjectIds)));
        var held = await ScalarAsync(connection, """
            SELECT 1 FROM post_work_attempts w JOIN author_checks a ON a.attempt_id = w.id
             WHERE w.state = 'live' LIMIT 1;
            """, ct, tx);
        var physical = capacity.PhysicalReservation;
        if (physical is not null && bridge.ReservedSlots > 0 && physical.BridgeGateHalfCores == 0)
            return null;
        var legacyBudget = physical is null
            ? await ReadAuthorCheckHostBudgetAsync(connection, tx, hostId, bridge.ReservedSlots, ct)
            : default;
        var room = AuthorCheckPolicy.CanClaim(bridge.ObservedAt > now - AuthorCheckPolicy.CapacityFreshness,
            bridge.Queued != 0 || Convert.ToBoolean(protectedQueued), held is not null,
            physical is not null || AuthorCheckPolicy.HasGrantRoom(legacyBudget.Occupied, legacyBudget.Limit, reserved: 1));
        var placement = HostPlacementPolicy.Decide(host, "post", pilot.ProjectId,
            ["os:linux", "executor:container", "toolchain:" + profile.Image], now,
            capacity.AllocationVersion == request.RuntimeCapacityAppliedVersion, room);
        if (!placement.Eligible) return null;

        var reservations = physical is null
            ? null : await ReadHostReservationsAsync(connection, tx, capacity.HostId, true, ct);
        return new(bridge, legacyBudget, reservations);
    }

    private sealed record BridgeDemand(int ReservedSlots, int Queued, DateTime ObservedAt);

    private static async Task<BridgeDemand?> ReadBridgeDemandAsync(
        SqliteConnection connection, SqliteTransaction tx, string hostId, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT max(active, bridge_slots), queued, observed_at FROM author_check_protected_work
             WHERE host_id = $host AND bridge_slots IS NOT NULL;
            """, tx, ("$host", hostId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetInt32(0), reader.GetInt32(1), Parse(reader.GetString(2))) : null;
    }

    private async Task<(int Occupied, int Limit)> ReadAuthorCheckHostBudgetAsync(
        SqliteConnection connection, SqliteTransaction tx, string hostId, int bridgeSlots, CancellationToken ct)
    {
        var capacity = await ReadRuntimeCapacitySettingsAsync(connection, tx, hostId, ct);
        var enrolment = await ReadHostEnrolmentAsync(connection, tx, hostId, ct);
        var limit = capacity?.MaxParallelism ?? 0;
        if (enrolment is not null)
            limit = enrolment.Status == HostEnrolmentStatuses.Enrolled ? Math.Min(limit, enrolment.Envelope.TotalSlots) : 0;
        var occupied = await CountOccupiedHostSlotsAsync(connection, tx, hostId, ct);
        occupied += Convert.ToInt32(await ScalarAsync(connection, """
            SELECT (SELECT count(*) FROM review_attempts WHERE host_id = $host
                     AND status IN ('leased', 'process-unknown', 'reported'))
                 + (SELECT count(*) FROM gate_attempts WHERE host_id = $host
                     AND state IN ('claimed','materializing','running','reporting','cleaning'));
            """, ct, tx, ("$host", hostId)));
        return (occupied + bridgeSlots, limit);
    }

    // A running check keeps the legacy bridge slots even if the producer goes
    // offline. Profiled hosts charge the fixed bridge reserve in the CPU policy.
    private async Task<bool> AuthorCheckHostHasRoomAsync(
        SqliteConnection connection, SqliteTransaction tx, string hostId, CancellationToken ct, int reserved = 0)
    {
        await using var command = Command(connection, """
            SELECT coalesce(max(coalesce(a.bridge_slots, 0)), -1)
              FROM author_checks a JOIN post_work_attempts w ON a.attempt_id = w.id
             WHERE w.host_id = $host AND w.state = 'live';
            """, tx, ("$host", hostId));
        var held = Convert.ToInt32(await command.ExecuteScalarAsync(ct));
        if (held < 0 || (await ReadPhysicalCapacityAsync(connection, tx, hostId, ct))?.PhysicalReservation is not null)
            return true;
        var bridge = await ReadBridgeDemandAsync(connection, tx, hostId, ct);
        var budget = await ReadAuthorCheckHostBudgetAsync(connection, tx, hostId, Math.Max(held, bridge?.ReservedSlots ?? 0), ct);
        return AuthorCheckPolicy.HasGrantRoom(budget.Occupied, budget.Limit, reserved);
    }

    public async Task<byte[]> ReadAuthorCheckSourceAsync(
        string attemptId, AuthorCheckSourceGrant request, CancellationToken ct)
    {
        byte[]? bundle = null;
        var current = false;
        await InWriteTransactionAsync(async (connection, tx) =>
        {
            var (check, attempt) = await ReadOwnedAuthorCheckAsync(connection, tx, attemptId, request.Authority, ct);
            current = await CurrentAuthorCheckExpiryAsync(connection, tx, check, attempt, ct) is not null;
            if (!current) return;
            if (attempt.AcquiredAt.AddSeconds(AuthorCheckProtocol.LeaseSeconds) <= UtcNow
                || check.ExecutionDeadline <= UtcNow || check.Grant is null || !AuthorCheckProtocol.IsHex(request.Grant, 64) || !CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(check.Grant), Encoding.ASCII.GetBytes(request.Grant)))
                throw new TaskServerConflictException("author-check-source-grant", "The source grant is invalid or expired.");
            var file = SourcePath(check.Id);
            if (File.Exists(file))
            {
                await using var stream = File.OpenRead(file);
                if (stream.Length != check.Submission.Snapshot.Bytes)
                    throw new IOException("The registered author-check source length changed.");
                bundle = new byte[check.Submission.Snapshot.Bytes];
                await stream.ReadExactlyAsync(bundle, ct);
                if (Hash(bundle) != check.Submission.Snapshot.Sha256)
                    throw new IOException("The registered author-check source digest changed.");
                current = await CurrentAuthorCheckExpiryAsync(connection, tx, check, attempt, ct) is not null;
                if (!current) return;
                if (attempt.AcquiredAt.AddSeconds(AuthorCheckProtocol.LeaseSeconds) <= UtcNow
                    || check.ExecutionDeadline <= UtcNow)
                    throw new TaskServerConflictException("author-check-source-grant", "The source grant expired during the read.");
            }
        }, ct);
        if (!current) throw AuthorCheckInactive();
        return bundle ?? throw new KeyNotFoundException("Author-check source is unavailable.");
    }

    public async Task<AuthorCheckReceipt> SettleAuthorCheckAsync(
        string attemptId, AuthorCheckSettlement report, CancellationToken ct)
    {
        RequireWritable();
        if (report.Log is null || report.Log.Length > AuthorCheckProtocol.LogLimit || report.OmittedLogBytes < 0
            || report.ElapsedMs is < 0 or > AuthorCheckProtocol.WorkSeconds * 1000L
            || report.WorkerTiming is { } timing
                && (timing.DownloadMs < 0 || timing.MaterializationMs < 0 || timing.WorkloadCpuMicroseconds < 0
                    || (timing.DownloadMs ?? 0) > report.ElapsedMs - (timing.MaterializationMs ?? 0))
            || report.Status is not ("passed" or "failed" or "timed-out" or "unavailable")
            || report.Steps is { } steps && (steps.Count > AuthorCheckProtocol.MaxPlanSteps
                || steps.Any(step => step?.Id is not { Length: > 0 and <= 16 }
                    || !step.Id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-')
                    || step.ExitCode is < 0 or > 255))
            || report.ExecutionBinary is { } binary && !binary.IsValid()
            || (report.Status == "passed" && report.ExitCode != 0)
            || (report.Status == "failed" && report.ExitCode is null or 0))
            throw new ArgumentException("Author-check result is invalid.");
        AuthorCheckReceipt? result = null;
        // Replay identity covers the submitted report, including reports from older runners.
        var reportDigest = Hash(JsonSerializer.SerializeToUtf8Bytes(report, PostWorkJson));
        var legacyReportDigest = report.Steps is null && report.WorkerTiming is null && report.ExecutionBinary is null
            ? Hash(JsonSerializer.SerializeToUtf8Bytes(new
            {
                report.Authority, report.Status, report.ExitCode, report.ElapsedMs, report.Log,
                report.OmittedLogBytes, report.LogRedacted,
            }, PostWorkJson))
            : null;
        await InWriteTransactionAsync(async (connection, tx) =>
        {
            var (check, attempt) = await ReadOwnedAuthorCheckAsync(connection, tx, attemptId, report.Authority, ct);
            var pilot = Pilot;
            if (attempt.State == "reported" && attempt.ReportDigest is not null
                && (attempt.ReportDigest == reportDigest || attempt.ReportDigest == legacyReportDigest)
                && await AuthorCheckParentCurrentAsync(connection, tx, check, pilot, ct)
                && await AuthorCheckExecutorCurrentAsync(connection, tx, check, pilot, ct))
            {
                result = check.Receipt!;
                return;
            }
            if (await CurrentAuthorCheckExpiryAsync(connection, tx, check, attempt, ct) is null) return;
            // Claims made before the plan snapshot was stored can use the same
            // approved bytes, verified against the revision in the stored profile.
            var plan = check.ClaimedPlan ?? ResolvePlan(check.Submission, check.Profile, pilot);
            if (plan is not null && !AuthorCheckPlanEvidence.IsConsistent(plan, report.Status, report.ExitCode, report.Steps))
                throw new ArgumentException("Author-check step evidence does not match the approved plan and result.");
            var parent = check.Submission.Parent;
            var status = report.Status;
            var name = $"results/agent-check/{check.Id}/full.log";
            var artifactId = check.Id + "_log";
            var (log, omitted, redacted) = AuthorCheckLog.Sanitize(report.Log, report.OmittedLogBytes);
            var digest = Hash(log);
            var now = UtcNow;
            // This card artifact and the receipt commit in the same fenced transaction.
            await ExecuteAsync(connection, """
                INSERT INTO artifacts(id, run_id, name, media_type, sha256, content, size_bytes, idempotency_key,
                    fence, created_at)
                VALUES ($artifact, $run, $name, 'text/plain', $digest, $log, $bytes, $artifact, $fence, $now);
                """, ct, tx, ("$artifact", artifactId), ("$run", parent.RunId), ("$name", name),
                ("$digest", digest), ("$log", log), ("$bytes", log.Length),
                ("$fence", parent.Fence), ("$now", Iso(now)));
            var lines = Encoding.UTF8.GetString(log).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var diagnostics = status == "passed" ? [] : lines.Select(line => line.Trim()).Where(IsAuthorCheckDiagnostic)
                .Concat(lines.TakeLast(4).Select(line => line.Trim())).Distinct().Take(12).Select(line => Bound(line, 300)).ToArray();
            result = ReceiptFor(check) with
            {
                Status = status, HostId = attempt.HostId, ExitCode = report.ExitCode, ElapsedMs = report.ElapsedMs,
                QueueMs = (long)(attempt.AcquiredAt - check.Enqueued).TotalMilliseconds, LogPath = name,
                LogBytes = log.Length, OmittedLogBytes = omitted, Diagnostics = diagnostics,
                LogRedacted = report.LogRedacted || redacted, Steps = report.Steps, WorkerTiming = report.WorkerTiming,
                ExecutionBinary = report.ExecutionBinary,
                ReplacedLocal = check.Submission.ReplacesLocal && status is ("passed" or "failed"),
            };
            await CloseCheckAsync(connection, tx, check, result, ct, artifactId);
            await ExecuteAsync(connection, """
                UPDATE post_work_attempts SET state = 'reported', completed_at = $now, report_digest = $digest
                 WHERE id = $attempt;
                """, ct, tx, ("$now", Iso(now)), ("$digest", reportDigest), ("$attempt", attemptId));
            await AuditAsync(connection, tx, report.Authority.ExecutorId, "author-check.settled",
                AuthorCheckProtocol.Kind, check.Id, JsonSerializer.Serialize(result, PostWorkJson), ct);
        }, ct);
        return result ?? throw AuthorCheckInactive();
    }

    public async Task<bool> ReleaseContainedAuthorCheckAsync(
        string attemptId, PostWorkAuthority authority, CancellationToken ct)
    {
        RequireWritable();
        await InWriteTransactionAsync(async (connection, tx) =>
        {
            var (check, attempt) = await ReadOwnedAuthorCheckAsync(connection, tx, attemptId, authority, ct);
            if (attempt.State != "live") return;
            await ReapCheckAsync(connection, tx, check, ct, contained: true);
        }, ct);
        return true;
    }

    private async Task<(CheckRow Check, PostWorkLiveAttempt Attempt)> ReadOwnedAuthorCheckAsync(
        SqliteConnection connection, SqliteTransaction tx, string attemptId,
        PostWorkAuthority authority, CancellationToken ct)
    {
        var (attempt, subject) = await ReadFencedPostWorkAttemptAsync(connection, tx, attemptId, ct);
        var check = await ReadCheckAsync(connection, tx, subject.SubjectId, ct);
        if (check is null || check.AttemptId != attemptId || attempt.LeaseId != authority.LeaseId
            || attempt.ExecutorId != authority.ExecutorId || attempt.InstanceId != authority.InstanceId
            || attempt.Fence != authority.Fence || subject.LastFence != authority.Fence
            || attempt.AuthorityEpoch != authority.AuthorityEpoch)
            throw new TaskServerConflictException("author-check-claim", "The operation belongs to another author-check claim.");
        return (check, attempt);
    }

    private static TaskServerConflictException AuthorCheckInactive()
        => new("author-check-inactive", "The author check was canceled, expired, or already settled.");

    private async Task<DateTime?> CurrentAuthorCheckExpiryAsync(
        SqliteConnection connection, SqliteTransaction tx, CheckRow check, PostWorkLiveAttempt attempt,
        CancellationToken ct)
    {
        // Persist an observed revocation even if the operation is refused. A
        // later re-enable cannot restore a check whose approval was withdrawn.
        check = await ReapCheckAsync(connection, tx, check, ct);
        var now = UtcNow;
        if (check.Receipt is not null || attempt.State != "live" || attempt.ExpiresAt <= now
            || check.Deadline is not { } deadline || deadline <= now)
            return null;
        var renewal = now.AddSeconds(AuthorCheckProtocol.LeaseSeconds);
        return renewal < deadline ? renewal : deadline;
    }

    private async Task<bool> AuthorCheckParentCurrentAsync(
        SqliteConnection connection, SqliteTransaction tx, CheckRow check, AuthorCheckPilotOptions pilot, CancellationToken ct)
    {
        try
        {
            var approved = RequirePilot(pilot, check.Submission.Parent, check.Submission.Name);
            if (ReuseKey(check.Submission, approved) != check.ReuseKey) return false;
            await CheckParentAsync(connection, tx, check.Submission.Parent, null, pilot, ct);
            return true;
        }
        catch (Exception ex) when (ex is TaskServerConflictException or KeyNotFoundException) { return false; }
    }

    private async Task<bool> AuthorCheckExecutorCurrentAsync(
        SqliteConnection connection, SqliteTransaction tx, CheckRow check, AuthorCheckPilotOptions pilot, CancellationToken ct)
    {
        var current = await ScalarAsync(connection, """
            SELECT 1 FROM post_work_attempts a JOIN runners r ON r.id = a.executor_id
             WHERE a.id = $attempt AND r.id = $executor AND r.host_id = $host AND a.host_id = $host
               AND r.instance_id = a.instance_id AND r.status = 'active'
               AND EXISTS (SELECT 1 FROM json_each(r.capabilities_json) WHERE value = 'author-check');
            """, ct, tx, ("$attempt", check.AttemptId), ("$executor", pilot.ExecutorId), ("$host", pilot.ExecutorHostId));
        if (current is null) return false;
        var policy = await ReadHostProjectPolicyAsync(connection, tx, pilot.ExecutorHostId, ct);
        return policy is not null && (policy.AllowAllProjects || policy.AllowedProjectIds.Contains(pilot.ProjectId));
    }

    internal async Task SweepAuthorChecksAsync(CancellationToken ct)
    {
        if (!AuthorityReady) return;
        if (Mode is not (TaskServerMode.ReadOnly or TaskServerMode.Maintenance))
            await ReapOpenAuthorChecksAsync(ct);

        if (!Directory.Exists(AuthorCheckSourceRoot)) return;
        List<Exception> failures = [];
        foreach (var file in Directory.EnumerateFiles(AuthorCheckSourceRoot, "*.bundle"))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            try
            {
                await InWriteTransactionAsync(async (connection, tx) =>
                {
                    var check = await ReadCheckAsync(connection, tx, id, ct);
                    if (check is { Receipt: null } && check.Enqueued.AddSeconds(AuthorCheckProtocol.SourceRetentionSeconds) > UtcNow)
                        return;
                    File.Delete(file);
                }, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A damaged entry does not stop unrelated bundle cleanup.
                failures.Add(ex);
            }
        }
        if (failures.Count != 0) throw new AggregateException("Author-check source cleanup will retry.", failures);
    }

    private Task ReapOpenAuthorChecksAsync(CancellationToken ct)
        => InWriteTransactionAsync(async (connection, tx) =>
        {
            var open = await ReadAuthorChecksAsync(connection, tx, """
                SELECT a.id FROM author_checks a
                 WHERE a.receipt_json IS NULL OR EXISTS (
                    SELECT 1 FROM post_work_attempts p WHERE p.id = a.attempt_id AND p.state = 'live');
                """, ct);
            foreach (var check in open)
                await ReapCheckAsync(connection, tx, check, ct);
        }, ct);

    private async Task PersistAuthorCheckSourceAsync(string id, byte[] bytes, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(AuthorCheckSourceRoot);
        else
            Directory.CreateDirectory(AuthorCheckSourceRoot,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var file = new FileStream(SourcePath(id), FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await file.WriteAsync(bytes, ct);
        file.Flush(flushToDisk: true);
    }

    private async Task RecordAuthorCheckTrafficAsync(
        SqliteConnection connection, SqliteTransaction tx, string projectId, string kind, int limit,
        CancellationToken ct, string? requestKey = null)
    {
        var now = UtcNow;
        var minute = Iso(now.AddMinutes(-1));
        // Concurrent retries can arrive before registration creates the replay mapping.
        if (requestKey is not null && await ScalarAsync(connection, """
            SELECT 1 FROM author_check_input_traffic
             WHERE project_id = $project AND kind = $kind AND observed_at > $minute AND request_key = $key
             LIMIT 1;
            """, ct, tx, ("$project", projectId), ("$kind", kind), ("$minute", minute), ("$key", requestKey)) is not null)
            return;
        var count = Convert.ToInt32(await ScalarAsync(connection, """
            SELECT count(*) FROM author_check_input_traffic
             WHERE project_id = $project AND kind = $kind AND observed_at > $minute;
            """, ct, tx, ("$project", projectId), ("$kind", kind), ("$minute", minute)));
        if (count >= limit)
            throw new TaskServerConflictException("author-check-rate-limit", $"The author-check {kind} rate limit is reached.");
        await ExecuteAsync(connection, """
            DELETE FROM author_check_input_traffic WHERE observed_at <= $minute;
            INSERT INTO author_check_input_traffic(project_id, kind, observed_at, request_key)
            VALUES ($project, $kind, $now, $key);
            """, ct, tx, ("$project", projectId), ("$kind", kind), ("$now", Iso(now)), ("$minute", minute), ("$key", requestKey));
    }

    private static async Task<List<CheckRow>> ReadAuthorChecksAsync(
        SqliteConnection connection, SqliteTransaction tx, string sql, CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        var ids = new List<string>();
        await using (var command = Command(connection, sql, tx, parameters))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetString(0));
        var checks = new List<CheckRow>(ids.Count);
        foreach (var id in ids)
            checks.Add((await ReadCheckAsync(connection, tx, id, ct))!);
        return checks;
    }

    private async Task<CheckRow> ReapCheckAsync(
        SqliteConnection connection, SqliteTransaction tx, CheckRow check, CancellationToken ct, bool contained = false)
    {
        var now = UtcNow;
        var pilot = Pilot;
        var attempt = check.AttemptId is not null ? await ReadLivePostWorkAttemptAsync(connection, tx, check.Id, ct) : null;
        var decision = AuthorCheckPolicy.Reconcile(new(
            check.Receipt is not null || await AuthorCheckParentCurrentAsync(connection, tx, check, pilot, ct),
            check.Receipt is not null || attempt is null || await AuthorCheckExecutorCurrentAsync(connection, tx, check, pilot, ct),
            check.AttemptId is not null, attempt is not null && (attempt.ExpiresAt > now || attempt.ExpiresAt == check.Deadline),
            check.Receipt is not null, contained, check.Enqueued.AddSeconds(AuthorCheckProtocol.QueueSeconds),
            check.ExecutionDeadline ?? check.Deadline, check.Deadline, now));
        if (decision.Status is not null)
        {
            var receipt = ReceiptFor(check) with { Status = decision.Status, Reason = decision.Reason, HostId = attempt?.HostId };
            await CloseCheckAsync(connection, tx, check, receipt, ct);
            check = check with { Receipt = receipt, SettledAt = now };
        }
        if (attempt is not null && decision.ReleaseGrant)
        {
            await ExpirePostWorkAttemptsAsync(connection, tx, check.Id, "lost", ct);
            await AuditAsync(connection, tx, attempt.ExecutorId,
                contained ? "author-check.contained" : "author-check.grant-expired", AuthorCheckProtocol.Kind, check.Id,
                JsonSerializer.Serialize(new { attempt.AttemptId, attempt.Fence, attempt.HostId }, PostWorkJson), ct);
        }
        return check;
    }

    private Task CloseCheckAsync(
        SqliteConnection connection, SqliteTransaction tx, CheckRow check, AuthorCheckReceipt receipt,
        CancellationToken ct, string? logArtifactId = null)
        => ExecuteAsync(connection, """
            UPDATE author_checks
               SET receipt_json = $receipt, settled_at = $now, source_grant = NULL, log_artifact_id = $log
             WHERE id = $id;
            """, ct, tx, ("$receipt", JsonSerializer.Serialize(receipt, PostWorkJson)),
            ("$now", Iso(UtcNow)), ("$id", check.Id), ("$log", logArtifactId));

    private static string ReuseKey(AuthorCheckSubmission submission, AuthorCheckProfile profile)
    {
        if (submission.Selection is { } selection && profile.PlanRevision is { } revision)
            return AuthorCheckProtocol.ReuseKey(AuthorCheckProtocol.PlanDigest(revision, submission.Name),
                AuthorCheckProtocol.ProfileDigest(profile), selection.TestClass?.FullyQualifiedName,
                selection.TimeoutSeconds ?? Math.Min(profile.TimeoutSeconds, AuthorCheckProtocol.DefaultExecutionSeconds));

        var kind = profile.TypedPlan is null ? "dotnet-solution-build-v1" : $"author-check-plan-v1:{submission.Name}";
        return Hash(Encoding.UTF8.GetBytes(kind + "\n" + JsonSerializer.Serialize(profile, PostWorkJson)));
    }

    private static AuthorCheckProfile RequirePilot(AuthorCheckPilotOptions pilot, AuthorCheckParent parent,
        string name = AuthorCheckProtocol.Name)
        => parent.RunId == pilot.RunId && pilot.Profile(name) is { } profile
            ? profile : throw new TaskServerConflictException("author-check-disabled", "Remote author checks are disabled for this attempt.");

    private async Task<LeaseDto> CheckParentAsync(
        SqliteConnection connection, SqliteTransaction tx, AuthorCheckParent parent, string? principalId,
        AuthorCheckPilotOptions pilot, CancellationToken ct)
    {
        var lease = await ReadLeaseAsync(connection, tx, parent.RunId, ct)
            ?? throw new KeyNotFoundException("Parent coding attempt was not found.");
        ValidateLeaseReference(lease, parent.RunnerId, parent.InstanceId, parent.LeaseId, parent.Fence);
        await EnsureLeaseCurrentAsync(connection, tx, lease, ct);
        var valid = await ScalarAsync(connection, """
            SELECT 1 FROM runs r JOIN tasks t ON t.id = r.task_id JOIN runners h ON h.id = r.runner_id
             WHERE r.id = $run AND r.status = 'running' AND t.project_id = $project
               AND EXISTS (SELECT 1 FROM project_repositories p
                            WHERE p.project_id = t.project_id AND p.repository_id = $repository)
               AND h.host_id = $host AND h.instance_id = $instance
               AND h.status = 'active'
               AND r.claim_principal_id IS NOT NULL
               AND ($principal IS NULL OR r.claim_principal_id = $principal);
            """, ct, tx, ("$run", parent.RunId), ("$project", pilot.ProjectId), ("$repository", pilot.RepositoryId),
            ("$host", pilot.SourceHostId), ("$instance", parent.InstanceId), ("$principal", principalId));
        if (valid is null)
            throw new TaskServerConflictException("author-check-parent-authority", "The parent coding attempt does not match the pilot scope.");
        return lease;
    }

    private static async Task<CheckRow?> ReadCheckAsync(
        SqliteConnection connection, SqliteTransaction tx, string id, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT submission_json, profile_json, plan_digest, enqueued_at, attempt_id, deadline,
                source_grant, receipt_json, settled_at, execution_deadline, claimed_plan_json FROM author_checks WHERE id = $id;
            """, tx, ("$id", id));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        string? Read(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
        return new(id, JsonSerializer.Deserialize<AuthorCheckSubmission>(reader.GetString(0), PostWorkJson)!,
            JsonSerializer.Deserialize<AuthorCheckProfile>(reader.GetString(1), PostWorkJson)!, reader.GetString(2),
            Parse(reader.GetString(3)), Read(4), Read(5) is { } deadline ? Parse(deadline) : null,
            Read(6), Read(7) is { } receipt ? JsonSerializer.Deserialize<AuthorCheckReceipt>(receipt, PostWorkJson) : null,
            Read(8) is { } settled ? Parse(settled) : null, Read(9) is { } execution ? Parse(execution) : null,
            Read(10) is { } plan ? JsonSerializer.Deserialize<AuthorCheckPlan>(plan, PostWorkJson) : null);
    }

    private static AuthorCheckPlan? ResolvePlan(
        AuthorCheckSubmission submission, AuthorCheckProfile profile, AuthorCheckPilotOptions pilot)
    {
        var selection = submission.Selection;
        if (AuthorCheckProtocol.SelectionError(submission.Name, selection?.TestClass, selection?.TimeoutSeconds) is { } error)
            throw new ArgumentException(error);
        if (profile.PlanRevision is not { } revision)
        {
            if (selection is not null)
                throw new ArgumentException("A plan selection requires an approved project definition.");
            return null;
        }
        if (selection is null || selection.PlanDigest != AuthorCheckProtocol.PlanDigest(revision, submission.Name)
            || selection.ProfileDigest != AuthorCheckProtocol.ProfileDigest(profile))
            throw new TaskServerConflictException("author-check-plan-pin", "The approved author-check plan or execution profile changed.");
        return AuthorCheckPlanResolver.Resolve(pilot.ProjectDefinitionPath ?? "", profile, submission.Name, selection);
    }

    private static AuthorCheckReceipt ReceiptFor(CheckRow check)
    {
        if (check.Receipt is { } settled) return settled;
        var selection = check.Submission.Selection;
        return new(check.Id, check.AttemptId is null ? "queued" : "running",
            check.Submission.Snapshot.Tree, selection?.PlanDigest ?? check.ReuseKey, check.Submission.Snapshot.Bytes,
            Name: check.Submission.Name, RunId: check.Submission.Parent.RunId, ProfileDigest: selection?.ProfileDigest,
            TimeoutSeconds: selection is null ? null : selection.TimeoutSeconds
                ?? Math.Min(check.Profile.TimeoutSeconds, AuthorCheckProtocol.DefaultExecutionSeconds),
            TestClass: selection?.TestClass, ParentRunId: check.Submission.Parent.RunId, ParentFence: check.Submission.Parent.Fence,
            RepositoryId: check.Profile.RepositoryId, Commit: check.Submission.Snapshot.Commit,
            CommandEvidence: check.Submission.CommandEvidence);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static bool IsAuthorCheckDiagnostic(string line)
        => line.StartsWith("error", StringComparison.OrdinalIgnoreCase)
           || line.Contains(": error", StringComparison.OrdinalIgnoreCase)
           || line.StartsWith("failed", StringComparison.OrdinalIgnoreCase)
           || line.StartsWith("No tests matched", StringComparison.Ordinal)
           || line.StartsWith("Execution deadline reached", StringComparison.Ordinal);
}
