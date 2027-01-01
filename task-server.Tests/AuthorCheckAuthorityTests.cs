using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

public sealed class AuthorCheckAuthorityTests
{
    private static readonly byte[] Bundle = "bounded-source"u8.ToArray();
    private const string RepositoryUrl = "https://github.com/example/author-check.git";

    [Theory]
    [InlineData(120000, 90000, "remote")]
    [InlineData(119999, 89000, "insufficient-benefit")]
    [InlineData(120000, 90001, "insufficient-benefit")]
    public async Task Routes_only_with_matching_recent_pairs_and_live_capacity(long localMs, long remoteMs, string outcome)
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, clock) = await StartAsync(directory.Path);
        ApprovePlan(settings, directory.Path);
        var profile = await store.GetAuthorCheckProfileAsync(parent, "coding-principal", default);
        var now = clock.GetUtcNow().UtcDateTime;
        var plan = AuthorCheckProtocol.PlanDigest(profile.PlanRevision!, "build");
        var digest = AuthorCheckProtocol.ProfileDigest(profile);
        var probe = new AuthorCheckRouteRequest(parent, "build", Guid.NewGuid(), profile.PlanRevision!, "warm", false);
        Task<AuthorCheckRoute> RouteAsync(AuthorCheckRouteRequest value)
            => store.RouteAuthorCheckAsync(value, "coding-principal", default);

        Assert.Equal("measured-routing-disabled", (await RouteAsync(probe)).Reason);
        settings.MeasuredRoutingEnabled = true;
        Assert.Equal("protected-latency-unconfirmed", (await RouteAsync(probe)).Reason);
        settings.ProtectedLatencyVerifiedAt = now;
        Assert.Equal("load-unknown", (await RouteAsync(probe)).Reason);
        foreach (var (runner, instance) in new[] { ("coding", "coding-instance"), ("post", "post-instance") })
            await store.AdvertiseCapabilitiesAsync(new(runner, instance, CapabilityProtocol.CurrentSchemaVersion,
                now, 300, 1, [new(CapabilityProtocol.Disk, "foundation", "ready")], Telemetry: new(now, 12, 1, 1, 1, null, null, null, null, null, null, 8, 0)),
                "test", default);
        settings.TimingPairs = Enumerable.Range(0, 10).Select(index => new AuthorCheckTimingPair(
            now.AddDays(-7).AddSeconds(-index), plan, digest, "low", "low", "warm",
            new string('c', 40), localMs, remoteMs, 100, 50)).ToList();
        Assert.Equal("insufficient-timing", (await RouteAsync(probe)).Reason);
        settings.TimingPairs = settings.TimingPairs.Select(pair => pair with
        {
            ObservedAt = pair.ObservedAt.AddDays(1),
        }).ToList();
        Assert.Equal("insufficient-timing", (await RouteAsync(probe with { CacheBand = "cold" })).Reason);
        Assert.Equal("insufficient-timing", (await RouteAsync(probe with { Name = "test" })).Reason);

        if (outcome == "remote")
            Assert.Equal("capacity-unavailable", (await RouteAsync(probe)).Reason);
        request = request with { AcceptAuthorCheckPlans = true };
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
        await ClaimAsync(store, request);
        var route = await RouteAsync(probe);
        Assert.Equal(outcome, route.Reason);
        Assert.Equal(outcome == "remote", route.Profile is not null);
        if (outcome != "remote") return;

        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 1, 0), "coordinator", default);
        Assert.Equal("capacity-unavailable", (await RouteAsync(probe)).Reason);
        clock.Advance(TimeSpan.FromSeconds(25));
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
        Assert.Equal("capacity-unavailable", (await RouteAsync(probe)).Reason);
        await ClaimAsync(store, request);
        Assert.Equal("remote", (await RouteAsync(probe)).Reason);
        clock.Advance(TimeSpan.FromSeconds(25));
        await ClaimAsync(store, request);
        Assert.Equal("capacity-unavailable", (await RouteAsync(probe)).Reason);
        Assert.Equal("explicit-local", (await RouteAsync(probe with { LocalOnly = true })).Reason);
        Assert.Equal("retry-unconfirmed", (await RouteAsync(probe with
        {
            LocalOnly = true, RetryRequestId = Guid.NewGuid(),
        })).Reason);
        Assert.DoesNotContain(await store.ListAuditAsync(0, default), entry => entry.Action == "author-check.enqueued");
        var submission = Named(parent, profile, "build", null, null);
        var pending = await SendAsync(store, submission);
        var retry = probe with { LocalOnly = true, RetryRequestId = submission.RequestId };
        Assert.Equal("retry-unconfirmed", (await RouteAsync(retry)).Reason);
        await AdvanceParentAsync(store, parent, clock, TimeSpan.FromSeconds(90));
        Assert.Equal("unavailable", (await store.ReadAuthorCheckAsync(pending.CheckId, parent, "coding-principal", default)).Status);
        Assert.Equal("explicit-local", (await RouteAsync(retry)).Reason);
    }

    [Fact]
    public async Task Rejects_stale_parent_and_wrong_digest_then_claims_concurrent_replay_once()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, claimRequest, task, clock) = await StartAsync(directory.Path);
        var submission = Submit(parent, settings.Base);
        using var staleStream = new MemoryStream(Bundle);
        await Assert.ThrowsAsync<TaskServerConflictException>(() => store.SubmitAuthorCheckAsync(
            submission with { Parent = parent with { Fence = parent.Fence - 1 } }, "coding-principal", staleStream, default));
        Assert.Equal(0, staleStream.Position);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SubmitAuthorCheckAsync(
            submission with { Snapshot = submission.Snapshot with { Sha256 = new string('0', 64) } },
            "coding-principal", new MemoryStream(Bundle), default));
        var duplicate = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => store.SubmitAuthorCheckAsync(
            submission, "coding-principal", new MemoryStream(Bundle), default)));
        Assert.Equal(duplicate[0], duplicate[1]);
        Assert.Equal("queued", duplicate[0].Status);
        Assert.Equal("empty", (await ClaimAsync(store, claimRequest)).Status);
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 1, 1), "coordinator", default);
        Assert.Equal("empty", (await ClaimAsync(store, claimRequest)).Status);
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 1), "coordinator", default);
        var claims = await Task.WhenAll(ClaimAsync(store, claimRequest), ClaimAsync(store, claimRequest));
        var claim = Assert.Single(claims.Where(item => item.Status == "claimed"));
        Assert.Equal(submission.Snapshot, claim.AuthorCheck!.Snapshot);
        var lease = claim.Lease!;
        var authority = new PostWorkAuthority(lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, lease.AuthorityEpoch);
        var upload = new ArtifactIngestRequest("ordinary-id", "results/agent-check/build-local.log", "text/plain",
            Convert.ToBase64String(Bundle), submission.Snapshot.Sha256, "ordinary-key", parent.Fence,
            RunnerId: parent.RunnerId, InstanceId: parent.InstanceId, LeaseId: parent.LeaseId);
        var reservedId = duplicate[0].CheckId + "_log";
        foreach (var reserved in new[]
        {
            upload with { Name = $"results/agent-check/{duplicate[0].CheckId}/full.log" },
            upload with { ArtifactId = reservedId },
            upload with { IdempotencyKey = reservedId },
        })
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.IngestArtifactAsync(parent.RunId, reserved, parent.RunnerId, default));
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ReadAuthorCheckSourceAsync(lease.AttemptId, new(authority, new string('0', 64)), default));
        Assert.Equal(Bundle, await store.ReadAuthorCheckSourceAsync(lease.AttemptId, new(authority, claim.SourceGrant!), default));
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.SettleAuthorCheckAsync(lease.AttemptId, new(authority with { Fence = 0 }, "passed", 0, 20, [], 0, false), default));
        Assert.Empty(await store.ListArtifactsAsync(parent.RunId, default));
        var report = new AuthorCheckSettlement(authority, "failed", 1, 20, "error CS1002\n"u8.ToArray(), 0, false);
        var receipt = await store.SettleAuthorCheckAsync(lease.AttemptId, report, default);
        Assert.Equal(1, receipt.ExitCode);
        var replayedReport = await store.SettleAuthorCheckAsync(lease.AttemptId, report, default);
        Assert.Equal(receipt.CheckId, replayedReport.CheckId);
        Assert.Equal(receipt.Diagnostics!.ToArray(), replayedReport.Diagnostics!.ToArray());
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.SettleAuthorCheckAsync(lease.AttemptId, report with { ExitCode = 2 }, default));
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ReadAuthorCheckSourceAsync(lease.AttemptId, new(authority, claim.SourceGrant!), default));
        Assert.Contains("error CS1002", receipt.Diagnostics!);
        var artifact = Assert.Single(await store.ListArtifactsAsync(parent.RunId, default));
        Assert.Equal(receipt.LogPath, artifact.Name);
        await Assert.ThrowsAsync<ArgumentException>(() => store.IngestArtifactAsync(parent.RunId, upload with
        {
            Name = artifact.Name, ArtifactId = artifact.ArtifactId, IdempotencyKey = artifact.IdempotencyKey,
            Sha256 = artifact.Sha256, ContentBase64 = Convert.ToBase64String(report.Log),
        }, parent.RunnerId, default));
        Assert.Null(await store.GetArtifactContentAsync(parent.RunId, artifact.ArtifactId, default, includeAuthorCheckLogs: false));
        var cardLog = await store.GetTaskResultContentAsync(settings.ProjectId, task, receipt.LogPath!, default);
        Assert.Equal(report.Log, Convert.FromBase64String(cardLog!.ContentBase64));
        Assert.Empty(await store.ListArtifactsAsync(parent.RunId, default, includeAuthorCheckLogs: false));
        Assert.Null(await store.GetPostWorkSubjectAsync(receipt.CheckId, default));
        Assert.False((await store.BeginBackendPassAsync(new(receipt.CheckId, "backend", "pass", 60), "backend", default)).Admitted);
        Assert.Equal(receipt.CheckId, (await store.ReadAuthorCheckAsync(receipt.CheckId, parent, "coding-principal", default)).CheckId);
        var reused = await store.SubmitAuthorCheckAsync(submission with { RequestId = Guid.NewGuid() },
            "coding-principal", new MemoryStream(Bundle), default);
        Assert.Equal(receipt.CheckId, reused.CheckId);

        await store.SweepAuthorChecksAsync(default);
        Assert.Empty(Directory.GetFiles(Path.Combine(directory.Path, "author-check-source")));
        await using var db = new SqliteConnection($"Data Source={store.DatabasePath}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT (SELECT count(*) FROM author_checks WHERE source_grant IS NOT NULL)
                 + (SELECT count(*) FROM review_attempts) + (SELECT count(*) FROM gate_attempts)
                 + (SELECT count(*) FROM integration_commands)
                 + (SELECT count(*) FROM runs WHERE result_sha IS NOT NULL)
                 + (SELECT count(*) FROM tasks WHERE id = $task AND state <> '3-progress');
            """;
        command.Parameters.AddWithValue("$task", task);
        Assert.Equal(0L, await command.ExecuteScalarAsync());

        // Simulate a receipt written before artifact provenance was stored separately.
        command.CommandText = "UPDATE author_checks SET log_artifact_id = NULL;";
        await command.ExecuteNonQueryAsync();
        var reopened = await ReopenAsync(directory.Path, settings, clock);
        Assert.Empty(await reopened.ListArtifactsAsync(parent.RunId, default, includeAuthorCheckLogs: false));
        Assert.Null(await reopened.GetArtifactContentAsync(parent.RunId, artifact.ArtifactId, default, includeAuthorCheckLogs: false));
        Assert.Equal(cardLog, await reopened.GetTaskResultContentAsync(settings.ProjectId, task, receipt.LogPath!, default));
    }

    [Theory]
    [InlineData(true, "passed", 0, true)]
    [InlineData(true, "failed", 1, true)]
    [InlineData(true, "unavailable", null, false)]
    [InlineData(false, "passed", 0, false)]
    public async Task Settlement_attributes_only_the_original_completed_replacement_after_upload_replay(
        bool replacesLocal, string status, int? exitCode, bool expectedReplacement)
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, _) = await StartAsync(directory.Path);
        ApprovePlan(settings, directory.Path);
        var profile = await store.GetAuthorCheckProfileAsync(parent, "coding-principal", default);
        var submission = Named(parent, profile, "build") with { ReplacesLocal = replacesLocal };
        await SendAsync(store, submission); // The caller may lose this response after commit.

        var replay = await store.SubmitAuthorCheckAsync(submission, "coding-principal", Stream.Null, default);
        Assert.Equal("replayed", replay.SubmissionDisposition);
        Assert.False(replay.ReplacedLocal);
        var duplicate = await SendAsync(store, submission with { RequestId = Guid.NewGuid(), ReplacesLocal = true });
        Assert.Equal("deduplicated", duplicate.SubmissionDisposition);
        Assert.Equal(replay.CheckId, duplicate.CheckId);

        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
        var claim = await ClaimAsync(store, request with { AcceptAuthorCheckPlans = true });
        var attemptId = claim.Lease!.AttemptId;
        AuthorCheckStepResult[] steps = status switch
        {
            "passed" => claim.AuthorCheck!.Plan!.Steps.Select(step => new AuthorCheckStepResult(step.Id, 0)).ToArray(),
            "failed" => [new(claim.AuthorCheck!.Plan!.Steps[0].Id, exitCode)],
            _ => [],
        };
        var report = new AuthorCheckSettlement(Authority(claim), status, exitCode, 20, [], 0, false, steps);
        Assert.Equal(expectedReplacement, (await store.SettleAuthorCheckAsync(attemptId, report, default)).ReplacedLocal);
        Assert.Equal(expectedReplacement, (await store.SettleAuthorCheckAsync(attemptId, report, default)).ReplacedLocal);
        Assert.Equal(expectedReplacement, (await ReceiptAsync(store, parent, submission.RequestId.ToString("N"))).ReplacedLocal);

        var audit = await store.ListAuditAsync(0, default);
        Assert.Single(audit, row => row.Action == "author-check.enqueued");
        var settled = Assert.Single(audit, row => row.Action == "author-check.settled");
        using var detail = JsonDocument.Parse(settled.DetailJson);
        Assert.Equal(replay.CheckId, detail.RootElement.GetProperty("checkId").GetString());
        Assert.Equal(expectedReplacement,
            detail.RootElement.TryGetProperty("replacedLocal", out var attributed) && attributed.GetBoolean());
    }

    [Fact]
    public async Task Failed_settlement_sanitizes_the_artifact_receipt_and_audit_from_raw_worker_output()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, task, _) = await StartAsync(directory.Path);
        var command = new AuthorCheckCommandEvidence(new("command-release", Guid.NewGuid()), new string('b', 64));
        var submission = Submit(parent, settings.Base) with { CommandEvidence = command };
        var queued = await SendAsync(store, submission);
        Assert.Equal(command, queued.CommandEvidence);
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
        var claim = await ClaimAsync(store, request);
        var token = $"api.{Guid.NewGuid():N}.{Guid.NewGuid():N}";
        var label = "RSA " + "PRIVATE" + " KEY";
        var keyBody = Guid.NewGuid().ToString("N");
        var log = Encoding.UTF8.GetBytes($"error CS1002 {token}\n-----BEGIN {label}-----\n{keyBody}\n-----END {label}-----\nbuild finished ✓\n");
        var binary = new HostBinaryIdentity("executor-release", Guid.NewGuid());
        var report = new AuthorCheckSettlement(Authority(claim), "failed", 1, 20, log, 37, false, ExecutionBinary: binary);
        var receipt = await store.SettleAuthorCheckAsync(claim.Lease!.AttemptId, report, default);

        var safe = "error CS1002 [REDACTED_CREDENTIAL]\n[REDACTED_CREDENTIAL]\nbuild finished ✓\n"u8.ToArray();
        var artifact = Assert.Single(await store.ListArtifactsAsync(parent.RunId, default));
        var content = await store.GetTaskResultContentAsync(settings.ProjectId, task, receipt.LogPath!, default);
        Assert.Equal(safe, Convert.FromBase64String(content!.ContentBase64));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(safe)), artifact.Sha256);
        Assert.Equal(safe.Length, artifact.SizeBytes);
        Assert.Equal(safe.Length, receipt.LogBytes);
        Assert.Equal(37, receipt.OmittedLogBytes);
        Assert.True(receipt.LogRedacted);

        var replay = await store.SettleAuthorCheckAsync(claim.Lease.AttemptId, report, default);
        Assert.Equal(command, replay.CommandEvidence);
        Assert.Equal(binary, replay.ExecutionBinary);
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.SettleAuthorCheckAsync(claim.Lease.AttemptId, report with { ExecutionBinary = null }, default));
        var audit = Assert.Single(await store.ListAuditAsync(0, default), row => row.Action == "author-check.settled");
        foreach (var detail in new[] { JsonSerializer.Serialize(receipt), JsonSerializer.Serialize(replay), audit.DetailJson })
        {
            Assert.Contains("error CS1002 [REDACTED_CREDENTIAL]", detail);
            Assert.DoesNotContain(token, detail);
            Assert.DoesNotContain(keyBody, detail);
            Assert.DoesNotContain(label, detail);
        }
    }

    [Fact]
    public async Task Settlement_withholds_the_whole_log_when_a_mask_exceeds_the_byte_budget()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, task, _) = await StartAsync(directory.Path);
        await SendAsync(store, Submit(parent, settings.Base));
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
        var claim = await ClaimAsync(store, request);
        var marker = string.Join('.', "rnr", "x", "y");
        var text = new string('.', AuthorCheckProtocol.LogLimit - marker.Length - 1) + marker + "\n";
        var receipt = await store.SettleAuthorCheckAsync(claim.Lease!.AttemptId,
            new(Authority(claim), "failed", 1, 20, Encoding.UTF8.GetBytes(text), 71, false), default);

        var content = await store.GetTaskResultContentAsync(settings.ProjectId, task, receipt.LogPath!, default);
        var safe = "[log withheld after redaction exceeded the retention limit]\n"u8.ToArray();
        Assert.Equal(safe.Length, receipt.LogBytes);
        Assert.Equal(safe, Convert.FromBase64String(content!.ContentBase64));
        Assert.Equal(71L + AuthorCheckProtocol.LogLimit, receipt.OmittedLogBytes);
        Assert.True(receipt.LogRedacted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pilot_request_replays_after_named_plans_are_enabled(bool settleBeforeApproval)
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, _) = await StartAsync(directory.Path);
        var submission = Submit(parent, settings.Base);
        var queued = await SubmitAsync(submission);
        AuthorCheckReceipt? settled = null;
        if (settleBeforeApproval)
        {
            await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
            var lease = (await ClaimAsync(store, request)).Lease!;
            var authority = new PostWorkAuthority(lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, lease.AuthorityEpoch);
            await store.SettleAuthorCheckAsync(lease.AttemptId,
                new(authority, "failed", 1, 20, "error CS1002\n"u8.ToArray(), 0, false), default);
            settled = await store.ReadAuthorCheckAsync(queued.CheckId, parent, "coding-principal", default);
        }

        ApprovePlan(settings, directory.Path);

        var replay = await SubmitAsync(submission);
        Assert.Equal(queued.CheckId, replay.CheckId);
        Assert.Equal(queued.PlanDigest, replay.PlanDigest);
        Assert.Equal(settleBeforeApproval ? "failed" : "canceled", replay.Status);
        if (settled is not null)
            Assert.Equivalent(settled, replay, strict: true);
        else
        {
            await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
            Assert.Equal("empty", (await ClaimAsync(store, request with { AcceptAuthorCheckPlans = true })).Status);
        }

        var changed = await Assert.ThrowsAsync<TaskServerConflictException>(() => SubmitAsync(submission with
        {
            Snapshot = submission.Snapshot with { Tree = new string('d', 40) },
        }));
        Assert.Equal("author-check-replay-conflict", changed.Code);
        var fresh = await Assert.ThrowsAsync<TaskServerConflictException>(() => SubmitAsync(submission with { RequestId = Guid.NewGuid() }));
        Assert.Equal("author-check-plan-pin", fresh.Code);
        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() => SubmitAsync(submission with
        {
            Parent = parent with { Fence = parent.Fence - 1 },
        }));
        Assert.Equal("stale-fence", stale.Code);
        using var corrupt = new MemoryStream(new byte[Bundle.Length]);
        Assert.Equal(queued.CheckId, (await store.SubmitAuthorCheckAsync(submission, "coding-principal", corrupt, default)).CheckId);
        Assert.Equal(0, corrupt.Position);

        Task<AuthorCheckReceipt> SubmitAsync(AuthorCheckSubmission input)
            => store.SubmitAuthorCheckAsync(input, "coding-principal", new MemoryStream(Bundle), default);
    }

    [Fact]
    public async Task Author_check_reserves_its_fixed_charge_against_the_parent_allocation()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, _) = await StartAsync(directory.Path);
        settings.HalfCores = 4;
        await store.SubmitAuthorCheckAsync(Submit(parent, settings.Base), "coding-principal",
            new MemoryStream(Bundle), default);
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);

        var profile = new PhysicalReservationProfile(11, 2, ["kori"], GateHalfCores: 6);
        var capacity = await store.UpdateRuntimeCapacitySettingsAsync("physical",
            new(4, 80, "balanced", 0, profile), "operator", default);
        Assert.Equal("empty", (await ClaimAsync(store, request with
        {
            RuntimeCapacityAppliedVersion = capacity.AllocationVersion,
        })).Status);

        var raised = await store.UpdateRuntimeCapacitySettingsAsync("physical",
            new(4, 80, "balanced", capacity.Version, profile with { CpuHalfCores = 12 }), "operator", default);
        Assert.Equal("empty", (await ClaimAsync(store, request with
        {
            RuntimeCapacityAppliedVersion = capacity.AllocationVersion,
        })).Status);
        var claim = await ClaimAsync(store, request with { RuntimeCapacityAppliedVersion = raised.AllocationVersion });
        Assert.Equal("claimed", claim.Status);
        Assert.Equal(4, claim.Lease!.GrantHalfCores);
        Assert.Equal(raised.AllocationVersion, claim.Lease.AllocationVersion);
        Assert.True(await store.ReleaseContainedAuthorCheckAsync(claim.Lease.AttemptId, Authority(claim), default));

        var next = await SendAsync(store, Submit(parent, settings.Base));
        var nextClaim = await ClaimAsync(store, request with { RuntimeCapacityAppliedVersion = raised.AllocationVersion });
        Assert.Equal("claimed", nextClaim.Status);
        Assert.Equal(next.CheckId, nextClaim.Lease!.SubjectId);
    }

    [Theory]
    [InlineData(9, 2, "empty")]
    [InlineData(10, 1, "empty")]
    [InlineData(10, 2, "claimed")]
    public async Task Physical_author_check_leaves_room_for_an_arriving_sibling_review(
        int cpuHalfCores, int sharedSlots, string checkStatus)
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, clock) = await StartAsync(directory.Path);
        settings.HalfCores = 4;
        var owner = await StudioFactorTestHelper.RegisterOwnerAsync(store, clock.GetUtcNow().UtcDateTime);
        var ownerToken = await owner.VerifyAsync(store, clock);
        await store.EnrolHostAsync("physical", new("linux", [new(HostRoles.Coding, "coder")],
            new(sharedSlots, 1, 0), 0), "operator", default, ownerToken);
        await RemoteReviewAuthorityTests.RegisterReviewerAsync(store, "review", "review-instance", "review-host");
        var capacity = await store.UpdateRuntimeCapacitySettingsAsync("physical", new(4, 80, "balanced", 0,
            new(cpuHalfCores, 2, ["kori", "review-host"], ReviewHalfCores: 4, GateHalfCores: 3)), "operator", default);
        await SendAsync(store, Submit(parent, settings.Base));
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);

        var check = await ClaimAsync(store, request with { RuntimeCapacityAppliedVersion = capacity.AllocationVersion });
        await RemoteReviewAuthorityTests.SeedReviewSubjectAsync(store, "Arriving protected review",
            registeredRepository: (settings.RepositoryId, RepositoryUrl));
        var review = await store.ClaimReviewAsync(new("review", "review-instance",
            RuntimeCapacityAppliedVersion: capacity.AllocationVersion), "review", default);

        Assert.Equal("claimed", review.Status);
        Assert.Equal(checkStatus, check.Status);
    }

    [Fact]
    public async Task Disabling_the_pilot_fences_a_live_child_and_reclaims_source()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, _) = await StartAsync(directory.Path);
        var queued = await store.SubmitAuthorCheckAsync(Submit(parent, settings.Base), "coding-principal",
            new MemoryStream(Bundle), default);
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 1), "coordinator", default);
        var lease = (await ClaimAsync(store, request)).Lease!;
        settings.Enabled = false;
        var authority = new PostWorkAuthority(lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, lease.AuthorityEpoch);
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.RenewPostWorkAsync(lease.AttemptId, new(authority, 30), default));
        settings.Enabled = true;
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.SettleAuthorCheckAsync(lease.AttemptId, new(authority, "passed", 0, 1, [], 0, false), default));
        Assert.Equal("canceled", (await store.ReadAuthorCheckAsync(queued.CheckId, parent, "coding-principal", default)).Status);
        Assert.True(await store.ReleaseContainedAuthorCheckAsync(lease.AttemptId, authority, default));
        Assert.True(await store.ReleaseContainedAuthorCheckAsync(lease.AttemptId, authority, default));
        await store.SweepAuthorChecksAsync(default);
        Assert.Empty(Directory.GetFiles(Path.Combine(directory.Path, "author-check-source")));
        Assert.Empty(await store.ListArtifactsAsync(parent.RunId, default));
        Assert.Equal("empty", (await ClaimAsync(store, request)).Status);
    }

    [Fact]
    public async Task Concurrent_names_coalesce_and_distinct_keys_share_the_rolling_card_quota()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, clock) = await StartAsync(directory.Path);
        settings.Plans.Add("verify", new("plan-1", [new("dotnet-restore", "test.sln"), new("dotnet-test", "test.sln")], 60));
        var first = Submit(parent, settings.Base) with { Name = "verify" };
        var equal = await Task.WhenAll(SendAsync(store, first), SendAsync(store, first with { RequestId = Guid.NewGuid() }));
        Assert.Equal(equal[0].CheckId, equal[1].CheckId);

        var distinct = first with { RequestId = Guid.NewGuid(), Name = "build" };
        var differentTree = distinct with
        {
            RequestId = Guid.NewGuid(), Snapshot = distinct.Snapshot with { Tree = new string('d', 40) },
        };
        var conflicts = await Task.WhenAll(new[] { distinct, differentTree }.Select(item =>
            Assert.ThrowsAsync<TaskServerConflictException>(() => SendAsync(store, item))));
        Assert.All(conflicts, conflict => Assert.Equal("author-check-quota", conflict.Code));

        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
        Assert.Equal("empty", (await ClaimAsync(store, request with { AcceptAuthorCheckPlans = true })).Status);
        var claim = await ClaimAsync(store, request with { AcceptAuthorCheckTypedPlans = true });
        Assert.Equal("verify", equal[0].Name);
        Assert.Equal("plan-1", claim.AuthorCheck!.Profile.TypedPlan!.Revision);
        Assert.Equal(clock.GetUtcNow().UtcDateTime.AddMinutes(1), claim.AuthorCheck.ExecutionDeadlineUtc);
        await store.SettleAuthorCheckAsync(claim.Lease!.AttemptId,
            new(Authority(claim), "passed", 0, 1, [], 0, false), default);

        await AdvanceParentAsync(store, parent, clock, TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.Equal(equal[0].CheckId, (await SendAsync(store, first with { RequestId = Guid.NewGuid() })).CheckId);
        await AdvanceParentAsync(store, parent, clock, TimeSpan.FromSeconds(1));
        var second = await SendAsync(store, first with { RequestId = Guid.NewGuid() });
        Assert.NotEqual(equal[0].CheckId, second.CheckId);

        await AdvanceParentAsync(store, parent, clock, TimeSpan.FromSeconds(90));
        Assert.Equal("unavailable", (await ReceiptAsync(store, parent, second.CheckId)).Status);
        var capped = await Assert.ThrowsAsync<TaskServerConflictException>(() => SendAsync(store, distinct));
        Assert.Equal("author-check-quota", capped.Code);

        await AdvanceParentAsync(store, parent, clock, TimeSpan.FromHours(1) - TimeSpan.FromMinutes(6.5));
        Assert.NotEqual(second.CheckId, (await SendAsync(store, distinct)).CheckId);
    }

    [Fact]
    public async Task Expired_child_retains_the_grant_across_restart_until_contained_or_hard_expired()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, clock) = await StartAsync(directory.Path);
        var submission = Submit(parent, settings.Base);
        var queued = await SendAsync(store, submission);
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 1), "coordinator", default);
        var claim = await ClaimAsync(store, request);
        var lease = claim.Lease!;
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal("unavailable", (await ReceiptAsync(store, parent, queued.CheckId)).Status);
        using var noBody = new MemoryStream();
        Assert.Equal("unavailable", (await store.SubmitAuthorCheckAsync(submission, "coding-principal", noBody, default)).Status);
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ReadAuthorCheckSourceAsync(lease.AttemptId, new(Authority(claim), claim.SourceGrant!), default));
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.SettleAuthorCheckAsync(lease.AttemptId, new(Authority(claim), "passed", 0, 1, [], 0, false), default));
        Assert.Equal("author-check-containment-pending", (await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            SendAsync(store, submission with { RequestId = Guid.NewGuid() }))).Code);
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ReleaseContainedAuthorCheckAsync(lease.AttemptId, Authority(claim) with { AuthorityEpoch = 0 }, default));
        store = await ReopenAsync(directory.Path, settings, clock);
        await Assert.ThrowsAsync<TaskServerConflictException>(() => ReceiptAsync(store, parent, queued.CheckId));
        await store.SweepAuthorChecksAsync(default);
        Assert.DoesNotContain(await store.ListAuditAsync(0, default), item =>
            item.Action == "author-check.grant-expired" && item.DetailJson.Contains(lease.AttemptId));
        clock.Advance(TimeSpan.FromSeconds(605));
        var orphan = Path.Combine(directory.Path, "author-check-source", "ac_orphan.bundle");
        await File.WriteAllBytesAsync(orphan, Bundle);
        await store.SweepAuthorChecksAsync(default);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(orphan)!));
        Assert.Contains(await store.ListAuditAsync(0, default), item =>
            item.Action == "author-check.grant-expired" && item.DetailJson.Contains(lease.AttemptId));
        Assert.Empty(await store.ListArtifactsAsync(parent.RunId, default));
    }

    [Fact]
    public async Task Parent_settlement_fences_child_and_containment_releases_without_late_artifacts()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, _) = await StartAsync(directory.Path);
        var queued = await SendAsync(store, Submit(parent, settings.Base));
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
        var claim = await ClaimAsync(store, request);
        var lease = claim.Lease!;
        await store.CompleteRunAsync(parent.RunId, new(parent.RunnerId, parent.InstanceId, parent.LeaseId, parent.Fence,
            "failure", "Parent ended", IdempotencyKey: "parent-completion", Sequence: 1), "coding", default);
        await Assert.ThrowsAsync<TaskServerConflictException>(() => ReceiptAsync(store, parent, queued.CheckId));
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ReadAuthorCheckSourceAsync(lease.AttemptId, new(Authority(claim), claim.SourceGrant!), default));
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.SettleAuthorCheckAsync(lease.AttemptId, new(Authority(claim), "passed", 0, 1, [], 0, false), default));
        Assert.True(await store.ReleaseContainedAuthorCheckAsync(lease.AttemptId, Authority(claim), default));
        await store.SweepAuthorChecksAsync(default);
        Assert.Empty(Directory.GetFiles(Path.Combine(directory.Path, "author-check-source")));
        Assert.Empty(await store.ListArtifactsAsync(parent.RunId, default));
        Assert.Contains(await store.ListAuditAsync(0, default), item =>
            item.Action == "author-check.contained" && item.DetailJson.Contains(lease.AttemptId));
    }

    [Fact]
    public async Task Three_review_adapters_and_bridge_share_the_check_budget_and_keep_new_protected_work_moving()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, clock) = await StartAsync(directory.Path);
        for (var index = 1; index <= 3; index++)
            await RemoteReviewAuthorityTests.RegisterReviewerAsync(store, $"review-{index}", "review-instance", "kori");
        Task<ReviewClaimResponse> Review(int index) =>
            store.ClaimReviewAsync(new($"review-{index}", "review-instance"), $"review-{index}", default);

        await SendAsync(store, Submit(parent, settings.Base));
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 1), "coordinator", default);
        await RemoteReviewAuthorityTests.SeedReviewSubjectAsync(store, "First protected review",
            registeredRepository: (settings.RepositoryId, RepositoryUrl));
        Assert.Equal("empty", (await ClaimAsync(store, request)).Status);
        Assert.Equal("claimed", (await Review(1)).Status);

        clock.Advance(TimeSpan.FromSeconds(25));
        Assert.Equal("empty", (await ClaimAsync(store, request)).Status);
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 1), "coordinator", default);
        Assert.Equal("empty", (await ClaimAsync(store, request with { RuntimeCapacityAppliedVersion = 0 })).Status);
        var check = await ClaimAsync(store, request);
        Assert.Equal("claimed", check.Status);
        var grant = Assert.Single(await store.ListAuditAsync(0, default),
            item => item.Action == "author-check.claimed");
        using var grantEvidence = System.Text.Json.JsonDocument.Parse(grant.DetailJson);
        Assert.Equal(2, grantEvidence.RootElement.GetProperty("occupied").GetInt32());
        Assert.Equal(4, grantEvidence.RootElement.GetProperty("limit").GetInt32());
        Assert.Equal(1, grantEvidence.RootElement.GetProperty("bridgeSlots").GetInt32());
        Assert.Equal(request.RuntimeCapacityAppliedVersion, grantEvidence.RootElement.GetProperty("allocationVersion").GetInt64());

        await RemoteReviewAuthorityTests.SeedReviewSubjectAsync(store, "New protected review",
            registeredRepository: (settings.RepositoryId, RepositoryUrl));
        await RemoteReviewAuthorityTests.SeedReviewSubjectAsync(store, "Overflow protected review",
            registeredRepository: (settings.RepositoryId, RepositoryUrl));
        // The bridge can consume its reserved slot concurrently with the new review.
        var dispatch = store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 1, 1, 1), "coordinator", default);
        Assert.Equal("claimed", (await Review(2)).Status);
        await dispatch;
        Assert.Equal("empty", (await Review(3)).Status);
        Assert.True(await store.ReleaseContainedAuthorCheckAsync(check.Lease!.AttemptId, Authority(check), default));
        Assert.Equal("claimed", (await Review(3)).Status);
    }

    [Fact]
    public async Task Pilot_project_quota_includes_canceled_checks_and_claim_skips_an_ineligible_predecessor()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, _) = await StartAsync(directory.Path);
        var pending = await SendAsync(store, Submit(parent, settings.Base));
        var sourceCapacity = (await store.GetRuntimeCapacitySettingsAsync(settings.SourceHostId, default))!;
        await store.UpdateRuntimeCapacitySettingsAsync(settings.SourceHostId,
            new(8, 80, "balanced", sourceCapacity.Version), "operator", default);
        for (var index = 2; index <= 4; index++)
        {
            var next = await NextParentAsync(store, settings, index);
            var queued = await SendAsync(store, Submit(next, settings.Base));
            await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
            if (index != 2) continue;
            var claim = await ClaimAsync(store, request);
            Assert.Equal(queued.CheckId, claim.Lease!.SubjectId);
            Assert.True(await store.ReleaseContainedAuthorCheckAsync(claim.Lease.AttemptId, Authority(claim), default));
        }
        Assert.Equal("canceled", (await ReceiptAsync(store, parent, pending.CheckId)).Status);
        var fifth = await NextParentAsync(store, settings, 5);
        Assert.Equal("author-check-quota", (await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            SendAsync(store, Submit(fifth, settings.Base)))).Code);
    }

    [Fact]
    public async Task Execution_budget_applies_from_claim_and_timed_out_receipts_do_not_cache()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, clock) = await StartAsync(directory.Path);
        settings.TimeoutSeconds = 12;
        var submission = Submit(parent, settings.Base);
        var queued = await SendAsync(store, submission);
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
        var claim = await ClaimAsync(store, request);
        clock.Advance(TimeSpan.FromSeconds(12));
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ReadAuthorCheckSourceAsync(claim.Lease!.AttemptId, new(Authority(claim), claim.SourceGrant!), default));
        var timedOut = await store.SettleAuthorCheckAsync(claim.Lease!.AttemptId,
            new(Authority(claim), "timed-out", null, 12000, "Partial output"u8.ToArray(), 0, false), default);
        Assert.Equal("timed-out", timedOut.Status);
        Assert.NotEqual(queued.CheckId, (await SendAsync(store, submission with { RequestId = Guid.NewGuid() })).CheckId);
    }

    private static async Task<AuthorCheckParent> NextParentAsync(TaskServerStore store, AuthorCheckPilotOptions settings, int index)
    {
        var runner = $"coding-{index}";
        await store.CreateTaskAsync(settings.ProjectId, new CreateTaskRequest(runner, "work", "2-ready"), "test", default);
        await store.RegisterRunnerAsync(runner, new(runner, settings.SourceHostId, runner, "1", TaskServerProtocol.Current,
            [ReviewCapabilities.CodingExecutor]), "test", default);
        await store.RecordProjectRepositoryProbeAsync(settings.ProjectId, runner,
            new(RepositoryUrl, RepositoryUrl, true, true, false), default);
        var claim = await store.ClaimAsync(new(runner, runner), runner, default, "coding-principal");
        Assert.Equal("claimed", claim.Status);
        settings.RunId = claim.Run!.RunId;
        return new(settings.RunId, runner, runner, claim.Lease!.LeaseId, claim.Lease.Fence);
    }

    [Fact]
    public async Task Concurrent_exact_retries_do_not_exhaust_submission_quota_during_upload()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, _, _, _) = await StartAsync(directory.Path);
        var submission = Submit(parent, settings.Base);
        using var body = new PausedUpload();
        var first = store.SubmitAuthorCheckAsync(submission, "coding-principal", body, default);
        await body.Started.WaitAsync(TimeSpan.FromSeconds(5));
        var retries = Enumerable.Range(0, 12).Select(_ => new MemoryStream(Bundle)).ToArray();
        Task<AuthorCheckReceipt>[] pending;
        try
        {
            pending = retries.Select(retry => store.SubmitAuthorCheckAsync(submission, "coding-principal", retry, default)).ToArray();
        }
        finally
        {
            body.Release();
        }

        var receipt = await first;
        Assert.All(await Task.WhenAll(pending), result => Assert.Equal(receipt, result));
        foreach (var retry in retries)
        {
            Assert.Equal(0, retry.Position);
            retry.Dispose();
        }
        var another = await SendAsync(store, submission with { RequestId = Guid.NewGuid() });
        Assert.Equal(receipt.CheckId, another.CheckId);

        for (var index = 0; index < 4; index++)
            await Assert.ThrowsAsync<ArgumentException>(() => SendAsync(store, submission with
            {
                RequestId = Guid.NewGuid(),
                Snapshot = submission.Snapshot with { Sha256 = new string('0', 64) },
            }));
        for (var index = 0; index < 2; index++)
        {
            var cappedUpload = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
                SendAsync(store, submission with { RequestId = Guid.NewGuid() }));
            Assert.Equal("author-check-rate-limit", cappedUpload.Code);
            Assert.Contains("upload rate limit", cappedUpload.Message);
        }
        var cappedSubmit = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            SendAsync(store, submission with { RequestId = Guid.NewGuid() }));
        Assert.Equal("author-check-rate-limit", cappedSubmit.Code);
        Assert.Contains("submit rate limit", cappedSubmit.Message);
        Assert.Equal(receipt, await store.SubmitAuthorCheckAsync(submission, "coding-principal", Stream.Null, default));
    }

    [Fact]
    public async Task Upload_throttle_survives_restart_and_same_id_reconnect_reads_no_body()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, _, _, clock) = await StartAsync(directory.Path);
        var accepted = Submit(parent, settings.Base);
        var receipt = await SendAsync(store, accepted);
        for (var index = 0; index < 5; index++)
            await Assert.ThrowsAsync<ArgumentException>(() => SendAsync(store, Submit(parent, settings.Base) with
            {
                Snapshot = accepted.Snapshot with { Sha256 = new string('0', 64) },
            }));
        using var blocked = new MemoryStream(Bundle);
        Assert.Equal(receipt.CheckId, (await store.SubmitAuthorCheckAsync(accepted, "coding-principal", blocked, default)).CheckId);
        Assert.Equal(0, blocked.Position);
        store = await ReopenAsync(directory.Path, settings, clock);
        settings.SourceHostId = "replacement-source";
        var freshParent = await NextParentAsync(store, settings, 2);
        var limit = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.SubmitAuthorCheckAsync(Submit(freshParent, settings.Base), "coding-principal", blocked, default));
        Assert.Equal("author-check-rate-limit", limit.Code);
        Assert.Equal(0, blocked.Position);
    }

    private static Task<AuthorCheckReceipt> SendAsync(TaskServerStore store, AuthorCheckSubmission request)
        => store.SubmitAuthorCheckAsync(request, "coding-principal", new MemoryStream(Bundle), default);

    private sealed class PausedUpload() : MemoryStream(Bundle)
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Started => _started.Task;
        public void Release() => _released.SetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await _released.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private static Task<AuthorCheckReceipt> ReceiptAsync(TaskServerStore store, AuthorCheckParent parent, string id)
        => store.ReadAuthorCheckAsync(id, parent, "coding-principal", default);

    private static PostWorkAuthority Authority(PostWorkClaimResponse claim)
    {
        var lease = claim.Lease!;
        return new(lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, lease.AuthorityEpoch);
    }

    private static async Task<TaskServerStore> ReopenAsync(
        string path, AuthorCheckPilotOptions settings, ManualTimeProvider clock)
    {
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = path, AuthorCheck = settings }), clock);
        await store.InitializeAsync();
        return store;
    }

    private static async Task AdvanceParentAsync(TaskServerStore store, AuthorCheckParent parent,
        ManualTimeProvider clock, TimeSpan elapsed)
    {
        while (elapsed > TimeSpan.Zero)
        {
            var interval = elapsed > TimeSpan.FromSeconds(55) ? TimeSpan.FromSeconds(55) : elapsed;
            clock.Advance(interval);
            await store.RenewLeaseAsync(parent.RunId, new(parent.RunnerId, parent.InstanceId, parent.LeaseId,
                parent.Fence), "coding", default);
            elapsed -= interval;
        }
    }

    [Theory]
    [InlineData("plan", "passed")]
    [InlineData("filter", "failed")]
    [InlineData("timeout", "passed")]
    [InlineData("profile", "failed")]
    public async Task Named_receipts_reuse_only_the_same_execution_and_leave_release_records_untouched(string change, string status)
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, task, _) = await StartAsync(directory.Path);
        ApprovePlan(settings, directory.Path);
        var profile = (await store.GetAuthorCheckProfileAsync(parent, "coding-principal", default));
        var first = Named(parent, profile, "test", "Sample.Tests.Checks", 60);
        var queued = await SubmitAsync(first);
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
        Assert.Equal("empty", (await ClaimAsync(store, request)).Status);
        var claim = await ClaimAsync(store, request with { AcceptAuthorCheckPlans = true });
        var plan = claim.AuthorCheck!.Plan!;
        Assert.Equal(first.Selection!.PlanDigest, claim.AuthorCheck.PlanDigest);
        Assert.Equal(first.Selection.TestClass, plan.TestClass);
        Assert.Equal(["prepare", "build-1", "test-1"], plan.Steps.Select(s => s.Id));
        Assert.Equal("Sample.Tests/Tests.csproj", plan.Steps[^1].TestProject);
        var lease = claim.Lease!;
        var authority = new PostWorkAuthority(lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, lease.AuthorityEpoch);
        var exit = status == "passed" ? 0 : 1;
        var steps = new AuthorCheckStepResult[] { new("prepare", 0), new("build-1", 0), new("test-1", exit, exit == 0 ? true : null) };
        var receipt = await store.SettleAuthorCheckAsync(lease.AttemptId,
            new(authority, status, exit, 20, "Error: sample test failure\n"u8.ToArray(), 0, false, steps), default);
        Assert.Equal(queued.CheckId, receipt.CheckId);
        Assert.Equal("advisory", receipt.Purpose);
        Assert.Equal(parent.RunId, receipt.RunId);
        Assert.Equal($"results/agent-check/{receipt.CheckId}/full.log", receipt.LogPath);
        Assert.Equal(steps, receipt.Steps);
        Assert.Equal(first.Selection.ProfileDigest, receipt.ProfileDigest);
        Assert.Equal(60, receipt.TimeoutSeconds);
        Assert.Equal(receipt.CheckId, (await SubmitAsync(first with { RequestId = Guid.NewGuid() })).CheckId);

        if (change == "plan") ApprovePlan(settings, directory.Path, "\n# Revised plan\n");
        if (change == "profile") settings.MemoryMiB += 1024;
        Assert.Equal(receipt.CheckId, (await SubmitAsync(first)).CheckId);
        var updated = await store.GetAuthorCheckProfileAsync(parent, "coding-principal", default);
        var distinct = Named(parent, updated, "test", change == "filter" ? "Sample.Tests.OtherChecks" : "Sample.Tests.Checks",
            change == "timeout" ? 30 : 60);
        Assert.NotEqual(receipt.CheckId, (await SubmitAsync(distinct)).CheckId);
        Assert.Equal((change == "plan"), first.Selection.PlanDigest != distinct.Selection!.PlanDigest);
        Assert.Equal((change == "profile"), first.Selection.ProfileDigest != distinct.Selection.ProfileDigest);

        await using var db = new SqliteConnection($"Data Source={store.DatabasePath}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT (SELECT count(*) FROM review_attempts) + (SELECT count(*) FROM gate_attempts)
                 + (SELECT count(*) FROM runs WHERE result_sha IS NOT NULL)
                 + (SELECT count(*) FROM tasks WHERE id = $task AND state <> '3-progress');
            """;
        command.Parameters.AddWithValue("$task", task);
        Assert.Equal(0L, await command.ExecuteScalarAsync());

        Task<AuthorCheckReceipt> SubmitAsync(AuthorCheckSubmission submission)
            => store.SubmitAuthorCheckAsync(submission, "coding-principal", new MemoryStream(Bundle), default);
    }

    [Theory]
    [InlineData("passed")]
    [InlineData("failed")]
    [InlineData("timed-out")]
    [InlineData("unavailable")]
    public async Task Named_settlement_rejects_inconsistent_evidence_atomically_and_accepts_a_corrected_report(string status)
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, _) = await StartAsync(directory.Path);
        ApprovePlan(settings, directory.Path);
        var profile = await store.GetAuthorCheckProfileAsync(parent, "coding-principal", default);
        var submission = Named(parent, profile, "test", "Sample.Tests.Checks");
        var queued = await store.SubmitAuthorCheckAsync(submission, "coding-principal", new MemoryStream(Bundle), default);
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
        var claim = await ClaimAsync(store, request with { AcceptAuthorCheckPlans = true });
        var attemptId = claim.Lease!.AttemptId;
        var authority = Authority(claim);

        // The claim must still settle from the stored plan when the approved
        // definition's bytes are unavailable on disk.
        File.Delete(settings.ProjectDefinitionPath!);

        var prepare = new AuthorCheckStepResult("prepare", 0);
        var build = new AuthorCheckStepResult("build-1", 0);
        var test = new AuthorCheckStepResult("test-1", 0, true);
        var success = new AuthorCheckSettlement(authority, "passed", 0, 20, "sample output"u8.ToArray(), 0, false);
        AuthorCheckStepResult[]?[] invalidSteps =
        [
            null, [], [prepare, test], [prepare, prepare, test], [build, prepare, test],
            [prepare, build], [prepare, build, test with { ExitCode = null, TestsMatched = null }],
            [prepare, build, test with { ExitCode = 1, TestsMatched = null }],
            [prepare, build, test with { TestsMatched = false }],
            [prepare with { TestsMatched = true }, build, test with { TestsMatched = false }],
            [prepare, build, test, new("test-2", 0)],
        ];
        foreach (var steps in invalidSteps)
            await RejectAsync(success with { Steps = steps });
        await RejectAsync(success with { Status = "failed", ExitCode = 2, Steps = [prepare with { ExitCode = 1 }] });
        await RejectAsync(success with { Status = "timed-out", ExitCode = 124, Steps = [prepare with { ExitCode = null }, build] });

        var corrected = status switch
        {
            "passed" => success with { Steps = [prepare, build, test] },
            "failed" => success with { Status = status, ExitCode = 7, Steps = [prepare, build with { ExitCode = 7 }] },
            "timed-out" => success with { Status = status, ExitCode = 124, Steps = [prepare, build with { ExitCode = null }] },
            _ => success with { Status = status, ExitCode = null, Steps = [] },
        };
        var receipt = await store.SettleAuthorCheckAsync(attemptId, corrected, default);
        Assert.Equal(status, receipt.Status);
        Assert.Equal(corrected.Steps, receipt.Steps);
        Assert.Equal(receipt.CheckId, (await store.SettleAuthorCheckAsync(attemptId, corrected, default)).CheckId);
        Assert.Equal(receipt.LogPath, Assert.Single(await store.ListArtifactsAsync(parent.RunId, default)).Name);

        async Task RejectAsync(AuthorCheckSettlement report)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => store.SettleAuthorCheckAsync(attemptId, report, default));
            Assert.Empty(await store.ListArtifactsAsync(parent.RunId, default));
            var receipt = await store.ReadAuthorCheckAsync(queued.CheckId, parent, "coding-principal", default);
            Assert.Equal("running", receipt.Status);
            Assert.Null(receipt.LogPath);
            Assert.Equal(Bundle, await store.ReadAuthorCheckSourceAsync(attemptId, new(authority, claim.SourceGrant!), default));
        }
    }

    [Fact]
    public async Task Preexisting_named_claim_uses_the_pinned_revision_and_incomplete_receipts_do_not_reuse()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, request, _, _) = await StartAsync(directory.Path);
        ApprovePlan(settings, directory.Path);
        var profile = await store.GetAuthorCheckProfileAsync(parent, "coding-principal", default);
        var submission = Named(parent, profile, "build");
        var queued = await SubmitAsync(submission);
        await store.ObserveAuthorCheckProtectedWorkAsync(new("kori", 0, 0, 0), "coordinator", default);
        var claim = await ClaimAsync(store, request with { AcceptAuthorCheckPlans = true });
        var attemptId = claim.Lease!.AttemptId;
        var report = new AuthorCheckSettlement(Authority(claim), "passed", 0, 20, [], 0, false,
            [new("prepare", 0), new("build-1", 0)]);

        await using var db = new SqliteConnection($"Data Source={store.DatabasePath}");
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = "UPDATE author_checks SET claimed_plan_json = NULL WHERE id = $id;";
        command.Parameters.AddWithValue("$id", queued.CheckId);
        await command.ExecuteNonQueryAsync();
        File.AppendAllText(settings.ProjectDefinitionPath!, "\n# Unapproved edit");
        var conflict = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.SettleAuthorCheckAsync(attemptId, report, default));
        Assert.Equal("author-check-plan-unavailable", conflict.Code);
        Assert.Empty(await store.ListArtifactsAsync(parent.RunId, default));
        ApprovePlan(settings, directory.Path);
        Assert.Equal("passed", (await store.SettleAuthorCheckAsync(attemptId, report, default)).Status);

        command.CommandText = "UPDATE author_checks SET receipt_json = json_remove(receipt_json, '$.steps') WHERE id = $id;";
        await command.ExecuteNonQueryAsync();
        var replay = await SubmitAsync(submission);
        Assert.Equal(queued.CheckId, replay.CheckId);
        Assert.Null(replay.Steps);
        var fresh = await SubmitAsync(submission with { RequestId = Guid.NewGuid() });
        Assert.NotEqual(queued.CheckId, fresh.CheckId);
        Assert.Equal("queued", fresh.Status);

        Task<AuthorCheckReceipt> SubmitAsync(AuthorCheckSubmission input)
            => store.SubmitAuthorCheckAsync(input, "coding-principal", new MemoryStream(Bundle), default);
    }

    [Fact]
    public async Task Approved_host_copy_reports_unknown_requirements_before_reading_the_bundle()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, _, _, _) = await StartAsync(directory.Path);
        ApprovePlan(settings, directory.Path, "\nrequiredCapabilities: [future.executor]\n");
        var profile = await store.GetAuthorCheckProfileAsync(parent, "coding-principal", default);
        using var body = new MemoryStream(Bundle);
        var error = await Assert.ThrowsAsync<TaskServerConflictException>(() => store.SubmitAuthorCheckAsync(
            Named(parent, profile, "build"), "coding-principal", body, default));
        Assert.Equal("author-check-plan-unavailable", error.Code);
        Assert.Contains("requiredCapabilities[0]", error.Message);
        Assert.Contains("future.executor", error.Message);
        Assert.Equal(0, body.Position);
    }

    [Fact]
    public async Task Rejects_unapproved_inputs_before_reading_a_bundle()
    {
        using var directory = new TempDirectory();
        var (store, settings, parent, _, _, _) = await StartAsync(directory.Path);
        settings.TimeoutSeconds = 90;
        ApprovePlan(settings, directory.Path);
        var profile = await store.GetAuthorCheckProfileAsync(parent, "coding-principal", default);
        foreach (var input in new[]
        {
            Named(parent, profile, "dotnet build"),
            Named(parent, profile, "test", "FullyQualifiedName~Sample.Tests"),
            Named(parent, profile, "test", "Sample.Tests --environment=OTHER"),
            Named(parent, profile, "lint", "Sample.Tests.Class"),
            Named(parent, profile, "build", timeout: 91),
        })
        {
            using var body = new MemoryStream(Bundle);
            await Assert.ThrowsAsync<ArgumentException>(() => store.SubmitAuthorCheckAsync(input, "coding-principal", body, default));
            Assert.Equal(0, body.Position);
        }
        var pinned = Named(parent, profile, "build");
        using var unread = new MemoryStream(Bundle);
        await Assert.ThrowsAsync<TaskServerConflictException>(() => store.SubmitAuthorCheckAsync(
            pinned with { Selection = pinned.Selection! with { ProfileDigest = new string('0', 64) } }, "coding-principal", unread, default));
        File.AppendAllText(settings.ProjectDefinitionPath!, "\n# Unapproved edit");
        await Assert.ThrowsAsync<TaskServerConflictException>(() => store.SubmitAuthorCheckAsync(pinned, "coding-principal", unread, default));
        Assert.Equal(0, unread.Position);

        var json = JsonSerializer.Serialize(pinned);
        foreach (var field in new[] { "Argv", "Environment" })
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<AuthorCheckSubmission>(
                json.Insert(1, $"\"{field}\":[],")));
    }

    private static AuthorCheckSubmission Named(AuthorCheckParent parent, AuthorCheckProfile profile, string name,
        string? testClass = null, int? timeout = null)
        => Submit(parent, profile.Base) with
        {
            Name = name,
            Selection = new(AuthorCheckProtocol.PlanDigest(profile.PlanRevision!, name), AuthorCheckProtocol.ProfileDigest(profile),
                testClass is null ? null : new(testClass), timeout),
        };

    private static void ApprovePlan(AuthorCheckPilotOptions settings, string directory, string suffix = "")
    {
        var bytes = Encoding.UTF8.GetBytes("""
            schemaVersion: 1
            stack: [dotnet, node]
            commands:
              prepare: .agent-studio/prepare
              build:
                - dotnet build test.sln --no-restore
              test:
                - dotnet test Sample.Tests/Tests.csproj --no-build --filter Category!=MachineBound
                - bash scripts/npm-frontend.sh run test:ci
              lint:
                - bash scripts/npm-frontend.sh run lint
            """ + suffix);
        settings.ProjectDefinitionPath = Path.Combine(directory, "approved.yml");
        File.WriteAllBytes(settings.ProjectDefinitionPath, bytes);
        settings.ProjectDefinitionSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static Task<PostWorkClaimResponse> ClaimAsync(TaskServerStore store, PostWorkClaimRequest request)
        => store.ClaimPostWorkAsync(request, "post", default, boundExecutor: true);

    private static AuthorCheckSubmission Submit(AuthorCheckParent parent, string prerequisite)
        => new(parent, Guid.NewGuid(), "build", new(prerequisite, new string('b', 40), new string('c', 40),
            Convert.ToHexStringLower(SHA256.HashData(Bundle)), Bundle.Length));

    private static async Task<(TaskServerStore Store, AuthorCheckPilotOptions Settings,
        AuthorCheckParent Parent, PostWorkClaimRequest ClaimRequest, string Task, ManualTimeProvider Clock)> StartAsync(string path)
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 14, 0, 0, TimeSpan.Zero));
        var settings = new AuthorCheckPilotOptions
        {
            Enabled = true, ExecutorId = "post", ExecutorHostId = "kori", ProtectedWorkPrincipalId = "coordinator",
            Base = new string('a', 40), Image = "prewarmed@sha256:" + new string('e', 64), Solution = "test.sln",
        };
        InitializedStoreFixture.SeedNewDatabase(path);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions
        {
            DataDirectory = path, AuthorCheck = settings,
        }), clock);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(new CreateWorkspaceRequest("Workspace"), "test", default);
        var project = await store.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Project", "PROJ"), "test", default);
        var registration = await store.RegisterProjectRepositoryAsync(new(project.ProjectId, workspace.WorkspaceId,
            project.Name, project.TaskKeyPrefix, RepositoryUrl, "develop"), "test", default);
        await store.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("Task", "work", "2-ready"), "test", default);
        await store.RegisterRunnerAsync("coding", new RegisterRunnerRequest("coding", settings.SourceHostId,
            "coding-instance", "1.0", TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]), "test", default);
        await store.RegisterRunnerAsync("post", new RegisterRunnerRequest("post", "kori", "post-instance", "1.0",
            TaskServerProtocol.Current, [PostWorkCapabilities.Executor, AuthorCheckProtocol.Kind], BootstrapMaxParallelism: 4),
            "test", default);
        foreach (var runner in new[] { "coding", "post" })
            await store.RecordProjectRepositoryProbeAsync(project.ProjectId, runner,
                new ProjectRepositoryProbeRequest(RepositoryUrl, RepositoryUrl, true, true, false), default);
        await store.UpdateHostProjectPolicyAsync("kori", new(false, [project.ProjectId], 0), "test", default);
        await store.UpsertHostPlacementAsync("kori", new("post", "post-instance", ["post"], "linux", "x64",
            ["container"], [settings.Image], [], [project.ProjectId], [], 0), "test", default);
        var claim = await store.ClaimAsync(new ClaimRequest("coding", "coding-instance"), "coding", default, "coding-principal");
        Assert.Equal("claimed", claim.Status);
        settings.RunId = claim.Run!.RunId;
        settings.ProjectId = project.ProjectId;
        settings.RepositoryId = registration.Registration.RepositoryId;
        var parent = new AuthorCheckParent(settings.RunId, "coding", "coding-instance", claim.Lease!.LeaseId, claim.Lease.Fence);
        var capacity = await store.UpdateRuntimeCapacitySettingsAsync("kori", new(4, 80, "balanced", 0), "operator", default);
        return (store, settings, parent, new("post", "post-instance", 30, capacity.AllocationVersion, true,
            settings.Image, 10L * 1024 * 1024 * 1024), claim.Task!.TaskId, clock);
    }
}
