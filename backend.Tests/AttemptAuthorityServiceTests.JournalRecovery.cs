using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;

using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

public sealed partial class AttemptAuthorityServiceTests
{
    [Fact]
    public void ClaimRouteSurvivesRestartBeforeTheSessionStartIsLogged()
    {
        var service = NewService();
        var route = new AgentStudio.TaskServer.Contracts.SelectionRoute("claude", ModelIds.ClaudeOpus56, null);
        var acquired = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 60, "claim",
            admittedRoute: route, routeOrigin: new(new("codex", ModelIds.Gpt62Sol, "high"), true));
        Assert.Equal(AttemptWriteStatus.Accepted, acquired.Status);

        var restarted = NewService();
        var replay = restarted.ReplayRunAcquire("runner", "claim", out var recovered);
        Assert.Equal(AttemptWriteStatus.Duplicate, replay.Status);
        Assert.Equal(acquired.AttemptId, replay.AttemptId);
        Assert.Equal(route, recovered);
        var origin = Assert.IsType<AgentStudio.TaskServer.Contracts.SessionRouteOrigin>(replay.RunAttempt?.RouteOrigin);
        Assert.True(origin.IsFallback);
        Assert.Equal(ModelIds.Gpt62Sol, origin.CardRoute.Model);
        Assert.Equal(AttemptWriteStatus.NotFound, restarted.ReplayRunAcquire("other", "claim", out var other).Status);
        Assert.Null(other);
    }

    [Fact]
    public void No_op_persist_writes_no_journal_entry_and_renewal_patches_one_record()
    {
        var now = new DateTime(2026, 10, 16, 8, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 60, "create").RunAttempt!;
        var journal = Path.Combine(_root, AttemptAuthorityService.RelativePath) + ".journal";
        Assert.False(File.Exists(journal));

        Assert.True(service.SetReviewPriority("AGT-1", "normal"));
        Assert.False(File.Exists(journal));

        now = now.AddSeconds(1);
        Assert.Equal(AttemptWriteStatus.Accepted, service.RenewRun(
            new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "renew"),
            "runner", 60).Status);
        using var stream = File.OpenRead(journal);
        var header = new byte[36];
        stream.ReadExactly(header);
        var payload = new byte[BitConverter.ToInt32(header, 0)];
        stream.ReadExactly(payload);
        Assert.Equal(stream.Length, stream.Position);
        using var delta = JsonDocument.Parse(payload);
        Assert.Empty(delta.RootElement.GetProperty("changedRuns").EnumerateArray());
        Assert.Empty(delta.RootElement.GetProperty("changedReviews").EnumerateArray());
        Assert.Single(delta.RootElement.GetProperty("runPatches").EnumerateArray());
        Assert.Empty(delta.RootElement.GetProperty("reviewPatches").EnumerateArray());
    }

    [Fact]
    public void Schema6_backup_and_offline_downgrade_restore_inline_subjects()
    {
        var now = new DateTime(2026, 10, 16, 8, 0, 0, DateTimeKind.Utc);
        var path = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var subject = new
        {
            subjectId = "subject-1", repositoryId = "PROJ-1", expectedResultSha = "result-1",
            sourceRunAttemptId = "run-1", taskRequirementsHash = "requirements",
            reviewPolicyHash = "policy", evidenceDigestInputs = new[] { "evidence-1" }, createdAt = now,
        };
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            schemaVersion = 6, authorityEpoch = 1,
            runAttempts = Array.Empty<object>(),
            reviewAttempts = new[] { new
            {
                attemptId = "review-1", taskKey = "AGT-1", repositoryId = "PROJ-1",
                sourceRunAttemptId = "run-1", subject, state = AttemptLifecycleState.Pending,
                authorityEpoch = 1, createdAt = now,
            } },
            currentRunByTask = new Dictionary<string, string> { ["AGT-OLD"] = "run-archived" },
            currentReviewByTask = new Dictionary<string, string> { ["AGT-OLD"] = "review-archived" },
            currentSubjectByTask = new Dictionary<string, object> { ["AGT-1"] = subject },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var service = NewService(() => now);
        var backupPath = Path.Combine(Path.GetDirectoryName(path)!, "attempt-authority.schema6-backup.json");
        var backup = File.ReadAllText(backupPath);
        var oldBackup = JsonSerializer.Deserialize<Schema6AuthorityModel>(backup,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal("subject-1", Assert.Single(oldBackup.ReviewAttempts).Subject.SubjectId);
        Assert.Equal("subject-1", oldBackup.CurrentSubjectByTask["AGT-1"].SubjectId);
        Assert.Equal(7, JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("schemaVersion").GetInt32());
        using var compact = JsonDocument.Parse(File.ReadAllText(path));
        var digest = compact.RootElement.GetProperty("reviewAttempts")[0]
            .GetProperty("subject").GetProperty("digest").GetString();
        var archivePath = Path.Combine(Path.GetDirectoryName(path)!,
            "attempt-authority.archive-2026-10-16-08.json");
        File.WriteAllText(archivePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 2, archivedAt = now,
            runAttempts = new[] { new
            {
                attemptId = "run-archived", taskKey = "AGT-OLD", repositoryId = "PROJ-1",
                state = AttemptLifecycleState.Completed, authorityEpoch = 1, createdAt = now,
            } },
            reviewAttempts = new[] { new
            {
                attemptId = "review-archived", taskKey = "AGT-OLD", repositoryId = "PROJ-1",
                sourceRunAttemptId = "run-1", subject = new { digest },
                state = AttemptLifecycleState.Completed, authorityEpoch = 1, createdAt = now,
            } },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        // The backup is immutable even after the compact store changes.
        service.SetReviewPriority("AGT-1", "urgent");
        _ = NewService(() => now);
        Assert.Equal(backup, File.ReadAllText(backupPath));

        AttemptAuthorityService.DowngradeToSchema6(_root);
        var downgraded = JsonSerializer.Deserialize<Schema6AuthorityModel>(File.ReadAllText(path),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(6, downgraded.SchemaVersion);
        Assert.Equal("subject-1", Assert.Single(downgraded.ReviewAttempts,
            review => review.AttemptId == "review-1").Subject.SubjectId);
        Assert.Equal("subject-1", downgraded.CurrentSubjectByTask["AGT-1"].SubjectId);
        // A schema-6 projection searches only the live lists for current ids.
        Assert.Contains(downgraded.RunAttempts,
            run => run.AttemptId == downgraded.CurrentRunByTask["AGT-OLD"]);
        Assert.Contains(downgraded.ReviewAttempts,
            review => review.AttemptId == downgraded.CurrentReviewByTask["AGT-OLD"]
                && review.Subject.SubjectId == "subject-1");
        using var archive = JsonDocument.Parse(File.ReadAllText(archivePath));
        Assert.Equal(1, archive.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("subject-1", archive.RootElement.GetProperty("reviewAttempts")[0]
            .GetProperty("subject").GetProperty("subjectId").GetString());
        Assert.False(File.Exists(path + ".journal"));
        Assert.Equal(backup, File.ReadAllText(backupPath));
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("primary")]
    [InlineData("backup")]
    [InlineData("journal")]
    [InlineData("journal-backup")]
    public void Interrupted_downgrade_recovers_every_committed_journal_entry_from_backup(string interruptedAfter)
    {
        var now = new DateTime(2026, 10, 16, 8, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var path = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        var first = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 60, "first").RunAttempt!;
        var second = service.AcquireRun("AGT-2", "PROJ-1", null, "runner", "host", 60, "second").RunAttempt!;
        service.CheckpointForMigration();
        var third = service.AcquireRun("AGT-3", "PROJ-1", null, "runner", "host", 60, "third").RunAttempt!;
        Assert.True(File.Exists(path + ".bak"));
        Assert.True(File.Exists(path + ".journal.bak"));
        Assert.True(File.Exists(path + ".journal"));
        var archivePath = Path.Combine(Path.GetDirectoryName(path)!,
            "attempt-authority.archive-2026-10-16-08.json");
        File.WriteAllText(archivePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 2, archivedAt = now,
            runAttempts = Array.Empty<object>(), reviewAttempts = Array.Empty<object>(),
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Assert.Throws<IOException>(() => AttemptAuthorityService.DowngradeToSchema6(
            _root, () => now, step =>
            {
                if (step == interruptedAfter) throw new IOException("Simulated downgrade crash.");
            }));

        // A damaged primary forces recovery through the backup and whatever
        // journals had not yet been moved aside at this interruption point.
        File.WriteAllText(path, File.ReadAllText(path) + "corrupt-tail");
        var recovered = NewService(() => now);
        Assert.Equal(path + ".bak", recovered.RecoverySource);
        Assert.NotNull(recovered.GetRun(first.AttemptId));
        Assert.NotNull(recovered.GetRun(second.AttemptId));
        Assert.NotNull(recovered.GetRun(third.AttemptId));
    }

    [Fact]
    public void Failed_terminal_compaction_allows_a_later_sweep_to_terminalize_open_attempts()
    {
        var now = new DateTime(2026, 10, 16, 8, 0, 0, DateTimeKind.Utc);
        var writer = new BoardSnapshotWriter();
        var service = NewService(() => now, writer);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var run = service.AcquireRun("AGT-2", "PROJ-1", null, "runner", "host", 60, "open-run").RunAttempt!;
        writer.Fail = true;

        Assert.Throws<IOException>(() => service.CompactTerminalTasks(["AGT-1", "AGT-2"]));
        Assert.Equal(AttemptLifecycleState.Leased, service.GetRun(run.AttemptId)!.State);
        Assert.Equal(AttemptLifecycleState.Pending, service.GetReview(review.AttemptId)!.State);

        writer.Fail = false;
        service.CompactTerminalTasks(["AGT-1", "AGT-2"]);
        Assert.Equal(AttemptLifecycleState.Superseded, service.GetRun(run.AttemptId)!.State);
        Assert.Equal(AttemptLifecycleState.Superseded, service.GetReview(review.AttemptId)!.State);
        Assert.Equal(AttemptLifecycleState.Superseded, NewService(() => now).GetRun(run.AttemptId)!.State);
        Assert.Equal(AttemptLifecycleState.Superseded, NewService(() => now).GetReview(review.AttemptId)!.State);
    }

    private sealed class Schema6AuthorityModel
    {
        public int SchemaVersion { get; set; }
        public List<Schema6RunModel> RunAttempts { get; set; } = [];
        public List<Schema6ReviewModel> ReviewAttempts { get; set; } = [];
        public Dictionary<string, string> CurrentRunByTask { get; set; } = [];
        public Dictionary<string, string> CurrentReviewByTask { get; set; } = [];
        public Dictionary<string, Schema6SubjectModel> CurrentSubjectByTask { get; set; } = [];
    }

    private sealed class Schema6RunModel
    {
        public string AttemptId { get; set; } = string.Empty;
    }

    private sealed class Schema6ReviewModel
    {
        public string AttemptId { get; set; } = string.Empty;
        public Schema6SubjectModel Subject { get; set; } = new();
    }

    private sealed class Schema6SubjectModel
    {
        public string SubjectId { get; set; } = string.Empty;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Recovery_from_schema6_backup_preserves_immutable_migration_snapshot(bool corruptPrimary)
    {
        var now = new DateTime(2026, 10, 16, 8, 0, 0, DateTimeKind.Utc);
        var path = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var schema6 = JsonSerializer.Serialize(new
        {
            schemaVersion = 6, authorityEpoch = 1,
            runAttempts = Array.Empty<object>(),
            reviewAttempts = new[] { new
            {
                attemptId = "review-recovered", taskKey = "AGT-1", repositoryId = "PROJ-1",
                sourceRunAttemptId = "run-1", state = AttemptLifecycleState.Pending,
                authorityEpoch = 1, createdAt = now,
                subject = new { subjectId = "subject-recovered", repositoryId = "PROJ-1",
                    expectedResultSha = "result-1", sourceRunAttemptId = "run-1",
                    taskRequirementsHash = "requirements", reviewPolicyHash = "policy",
                    evidenceDigestInputs = new[] { "evidence-1" }, createdAt = now },
            } },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllText(path + ".bak", schema6);
        if (corruptPrimary) File.WriteAllText(path, schema6 + "corrupt-tail");

        var recovered = NewService(() => now);
        Assert.Equal(path + ".bak", recovered.RecoverySource);
        var migrationBackupPath = Path.Combine(Path.GetDirectoryName(path)!,
            "attempt-authority.schema6-backup.json");
        var migrationBackup = File.ReadAllText(migrationBackupPath);
        var oldReader = JsonSerializer.Deserialize<Schema6AuthorityModel>(migrationBackup,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(6, oldReader.SchemaVersion);
        Assert.Equal("subject-recovered", Assert.Single(oldReader.ReviewAttempts).Subject.SubjectId);
        Assert.Equal(7, JsonDocument.Parse(File.ReadAllText(path)).RootElement
            .GetProperty("schemaVersion").GetInt32());
        _ = NewService(() => now);
        Assert.Equal(migrationBackup, File.ReadAllText(migrationBackupPath));
    }

    [Fact]
    public async Task Subject_migration_and_sixty_renewals_stay_within_disk_and_board_budgets()
    {
        // Atomic writes remain; this test measures snapshot/journal shape, not power-loss durability.
        AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
        var now = new DateTime(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);
        var path = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var evidence = Enumerable.Range(0, 80).Select(index => $"evidence-{index:D2}-" + new string('x', 960)).ToArray();
        var subjects = Enumerable.Range(0, 200).ToDictionary(
            index => $"AGT-{index:D4}",
            index => new
            {
                subjectId = $"subject-{index:D4}", repositoryId = "PROJ-002",
                expectedResultSha = $"result-{index:D4}", sourceRunAttemptId = $"run-{index:D4}",
                taskRequirementsHash = "requirements", reviewPolicyHash = "policy",
                evidenceDigestInputs = evidence, createdAt = now,
            });
        var runs = Enumerable.Range(0, 200).Select(index => new
        {
            attemptId = $"run-{index:D4}", taskKey = $"AGT-{index:D4}", repositoryId = "PROJ-002",
            state = AttemptLifecycleState.Completed, lastFence = 1, authorityEpoch = 1,
            createdAt = now, terminalAt = now,
            idempotencyKeys = Enumerable.Range(0, 80).Select(key => $"write:{index}-{key}").ToArray(),
        }).ToArray();
        var reviews = Enumerable.Range(0, 200).Select(index => new
        {
            attemptId = $"review-{index:D4}", taskKey = $"AGT-{index:D4}", repositoryId = "PROJ-002",
            sourceRunAttemptId = $"run-{index:D4}", subject = subjects[$"AGT-{index:D4}"],
            state = AttemptLifecycleState.Completed, lastFence = 2, authorityEpoch = 1,
            createdAt = now, terminalAt = now,
            idempotencyKeys = Enumerable.Range(0, 80).Select(key => $"renew:{index}-{key}").ToArray(),
        }).ToArray();
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            schemaVersion = 6, authorityEpoch = 1, runAttempts = runs, reviewAttempts = reviews,
            currentSubjectByTask = subjects,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        var before = new FileInfo(path).Length;

        var service = NewService(() => now, terminalRetentionCount: 500);
        var after = new FileInfo(path).Length;
        Assert.True(after < 5_000_000, $"400 attempt snapshot is {after} bytes.");
        using (var snapshot = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.All(snapshot.RootElement.GetProperty("runAttempts").EnumerateArray(),
                run => Assert.True(run.GetProperty("idempotencyKeys").GetArrayLength() <= 40));
            Assert.All(snapshot.RootElement.GetProperty("reviewAttempts").EnumerateArray(),
                review => Assert.True(review.GetProperty("idempotencyKeys").GetArrayLength() <= 40));
            Assert.Equal(64, snapshot.RootElement.GetProperty("currentSubjectByTask")
                .GetProperty("AGT-0000").GetProperty("digest").GetString()!.Length);
        }
        Assert.Equal("subject-0000", service.GetTaskProjection("AGT-0000").CurrentReviewSubject!.SubjectId);
        var active = service.AcquireRun("AGT-ACTIVE", "PROJ-002", null, "runner", "host", 60, "active").RunAttempt!;
        var journal = path + ".journal";
        var start = new FileInfo(journal).Length;
        now = now.AddSeconds(1);
        var first = service.RenewRun(new AttemptWriteReference(active.AttemptId, active.LastFence,
            active.AuthorityEpoch, "renew-0"), "runner", 60);
        Assert.Equal(AttemptWriteStatus.Accepted, first.Status);
        var firstBytes = new FileInfo(journal).Length - start;
        Assert.True(firstBytes < 4_000, $"One lease renewal wrote {firstBytes} bytes.");
        using (var stream = File.OpenRead(journal))
        {
            stream.Position = start;
            var header = new byte[36];
            stream.ReadExactly(header);
            var payload = new byte[BitConverter.ToInt32(header, 0)];
            stream.ReadExactly(payload);
            using var delta = JsonDocument.Parse(payload);
            var patch = Assert.Single(delta.RootElement.GetProperty("runPatches").EnumerateArray());
            Assert.Equal(active.AttemptId, patch.GetProperty("attemptId").GetString());
            Assert.True(patch.GetProperty("fields").TryGetProperty("lease", out _));
            Assert.Empty(delta.RootElement.GetProperty("changedRuns").EnumerateArray());
        }

        using var stopReads = new CancellationTokenSource();
        using var readerStarted = new ManualResetEventSlim();
        var maxReadMilliseconds = 0.0;
        var readCount = 0;
        var readTask = Task.Run(() =>
        {
            readerStarted.Set();
            while (!stopReads.IsCancellationRequested)
            {
                var timer = Stopwatch.StartNew();
                _ = service.ReadBoardReviewActivity();
                timer.Stop();
                maxReadMilliseconds = Math.Max(maxReadMilliseconds, timer.Elapsed.TotalMilliseconds);
                readCount++;
                Thread.Yield();
            }
        });
        readerStarted.Wait();
        var mutationStart = new FileInfo(journal).Length;
        for (var index = 1; index <= 60; index++)
        {
            now = now.AddSeconds(1);
            Assert.Equal(AttemptWriteStatus.Accepted, service.RenewRun(
                new AttemptWriteReference(active.AttemptId, active.LastFence, active.AuthorityEpoch,
                    $"renew-{index}"), "runner", 60).Status);
        }
        stopReads.Cancel();
        await readTask;
        var mutationBytes = new FileInfo(journal).Length - mutationStart;
        Assert.True(readCount > 0);
        Assert.True(maxReadMilliseconds < 1_000, $"Concurrent board read took {maxReadMilliseconds:F1} ms.");
        var restarted = NewService(() => now, terminalRetentionCount: 500);
        Assert.Equal(now.AddSeconds(60), restarted.GetRun(active.AttemptId)!.Lease!.ExpiresAt);
        Assert.Equal("subject-0199", restarted.GetTaskProjection("AGT-0199").CurrentReviewSubject!.SubjectId);
        Console.WriteLine($"Authority budget: snapshot {before} -> {after} bytes; "
            + $"renewal {firstBytes} bytes; 60 renewals {mutationBytes} bytes; "
            + $"maximum concurrent board read {maxReadMilliseconds:F1} ms across {readCount} reads.");
    }

    [Fact]
    public void Completed_card_orphan_is_terminalized_and_archived_with_current_projection()
    {
        var now = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var run = service.AcquireRun("AGT-1", "PROJ-002", null, "runner", "host", 60, "create").RunAttempt!;

        service.CompactTerminalTasks(["AGT-1"]);

        var archivePath = Assert.Single(Directory.GetFiles(
            Path.Combine(_root, ".metadata"), "attempt-authority.archive-*.json"));
        Assert.Contains(run.AttemptId, File.ReadAllText(archivePath));
        var restarted = NewService(() => now);
        var projection = restarted.GetTaskProjection("AGT-1");
        Assert.Equal(AttemptLifecycleState.Superseded, projection.CurrentRunAttempt!.State);
        Assert.Contains("completed or archived lane", projection.CurrentRunAttempt.TerminalReason);
        Assert.False(projection.LegacyTask);
        Assert.Single(restarted.GetTaskProjection("AGT-1", includeArchived: true).RunAttempts);
    }

    [Fact]
    public void Live_projection_lists_each_attempt_once_when_only_the_current_review_is_archived()
    {
        var now = new DateTime(2026, 10, 17, 9, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 60, "run-create").RunAttempt!;
        SettleRunWithEnvelope(service, run, new string('c', 40), "run-complete");
        var review = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", new string('c', 40), run.AttemptId,
            "requirements", "policy", [], "review-create")).ReviewAttempt!;
        var claimed = service.ClaimReview(review.AttemptId, "reviewer", "review-host", 60,
            "review-claim").ReviewAttempt!;
        Assert.True(service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch,
                "review-settle"),
            new string('c', 40), ReviewTerminalOutcome.Pass)).Accepted);

        // A completed card keeps its enveloped run for the 30-day result
        // handoff window, while its settled current review moves to the archive.
        service.CompactTerminalTasks(["AGT-1"]);

        foreach (var projection in new[] { service.GetTaskProjection("AGT-1"),
                     NewService(() => now).GetTaskProjection("AGT-1") })
        {
            Assert.Equal(run.AttemptId, Assert.Single(projection.RunAttempts).AttemptId);
            Assert.Equal(review.AttemptId, Assert.Single(projection.ReviewAttempts).AttemptId);
            Assert.Equal(run.AttemptId, projection.CurrentRunAttempt!.AttemptId);
            Assert.Equal(review.AttemptId, projection.CurrentReviewAttempt!.AttemptId);
        }
    }

    [Fact]
    public void Hourly_archive_merge_externalizes_legacy_inline_review_subject()
    {
        var now = new DateTime(2026, 10, 15, 13, 0, 0, DateTimeKind.Utc);
        var archivePath = Path.Combine(_root, ".metadata", $"attempt-authority.archive-{now:yyyy-MM-dd-HH}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        File.WriteAllText(archivePath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1, archivedAt = now, runAttempts = Array.Empty<object>(),
            reviewAttempts = new[]
            {
                new
                {
                    attemptId = "review-old", taskKey = "AGT-OLD", repositoryId = "PROJ-002",
                    sourceRunAttemptId = "run-old", state = AttemptLifecycleState.Completed,
                    createdAt = now, terminalAt = now,
                    subject = new
                    {
                        subjectId = "subject-old", repositoryId = "PROJ-002",
                        expectedResultSha = "result-old", sourceRunAttemptId = "run-old",
                        evidenceDigestInputs = new[] { new string('e', 16_000) }, createdAt = now,
                    },
                },
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var service = NewService(() => now);
        _ = service.AcquireRun("AGT-NEW", "PROJ-002", null, "runner", "host", 60, "create");
        service.CompactTerminalTasks(["AGT-NEW"]);

        using var merged = JsonDocument.Parse(File.ReadAllText(archivePath));
        var subject = merged.RootElement.GetProperty("reviewAttempts")[0].GetProperty("subject");
        Assert.Equal(64, subject.GetProperty("digest").GetString()!.Length);
        Assert.False(subject.TryGetProperty("evidenceDigestInputs", out _));
        Assert.Equal("subject-old", Assert.Single(service.GetTaskProjection("AGT-OLD", true).ReviewAttempts)
            .Subject.SubjectId);
    }

    [Fact]
    public void Corrupt_primary_recovers_backup_with_higher_fence_and_epoch()
    {
        var now = new DateTime(2026, 10, 12, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var first = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 30, "first").RunAttempt!;
        var path = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        var writer = AtomicJsonFileWriter.KeepingLastGoodBackup();
        var original = File.ReadAllText(path);
        writer.Write(path, original); // create the last-good backup
        var damaged = JsonNode.Parse(original)!;
        damaged["lastFenceByTask"]!["AGT-1"] = first.LastFence + 7;
        File.WriteAllText(path, damaged.ToJsonString() + new string('\0', 4096));

        var recovered = NewService(() => now.AddMinutes(1));
        Assert.Equal(path + ".bak", recovered.RecoverySource);
        Assert.True(recovered.AuthorityEpoch > first.AuthorityEpoch);
        Assert.True(recovered.CurrentFence("AGT-1") >= first.LastFence + 7);
        Assert.True(recovered.AcquireRun("AGT-1", "PROJ-1", first.AttemptId, "runner-2", "host", 30, "next")
            .RunAttempt!.LastFence > first.LastFence + 7);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "attempt-authority.json.corrupt-*.json"));
    }

    [Fact]
    public void Corrupt_checkpoint_replays_previous_journal_segment_from_backup()
    {
        var now = new DateTime(2026, 10, 12, 10, 0, 0, DateTimeKind.Utc);
        var path = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{"schemaVersion":6,"authorityEpoch":1,"lastFenceByTask":{},"runAttempts":[],"reviewAttempts":[]}""");
        var service = NewService(() => now);
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 60, "acquire").RunAttempt!;
        service.CheckpointForMigration();
        Assert.True(new FileInfo(path + ".journal.bak").Length > 0);
        File.WriteAllText(path, """{"schemaVersion":6,"authorityEpoch":1}""" + new string('\0', 4096));

        var recovered = NewService(() => now);
        Assert.Equal(run.AttemptId, recovered.GetRun(run.AttemptId)!.AttemptId);
        Assert.True(recovered.AuthorityEpoch > run.AuthorityEpoch);
        Assert.True(recovered.CurrentFence("AGT-1") > run.LastFence);
    }

    [Fact]
    public void Torn_journal_tail_keeps_valid_prefix_and_fences_old_lease()
    {
        var now = new DateTime(2026, 10, 12, 10, 0, 0, DateTimeKind.Utc);
        var path = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{"schemaVersion":6,"authorityEpoch":1,"lastFenceByTask":{},"runAttempts":[],"reviewAttempts":[]}""");
        var service = NewService(() => now);
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 60, "acquire").RunAttempt!;
        File.AppendAllText(path + ".journal", "torn tail");

        var recovered = NewService(() => now.AddSeconds(1));
        Assert.Equal(path + ".journal", recovered.RecoverySource);
        Assert.Equal(AttemptLifecycleState.Superseded, recovered.GetRun(run.AttemptId)!.State);
        Assert.True(recovered.CurrentFence("AGT-1") > run.LastFence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Restart_after_tail_truncation_preserves_recovery_fences(bool damageBackupJournal)
    {
        var now = new DateTime(2026, 10, 12, 10, 0, 0, DateTimeKind.Utc);
        var path = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {"schemaVersion":7,"authorityEpoch":1,"lastFenceByTask":{"AGT-HISTORY":8000000000}}
            """);
        var service = NewService(() => now);
        var run = service.AcquireRun("AGT-RUN", "PROJ-1", null, "runner", "host", 120, "run").RunAttempt!;
        var source = service.AcquireRun("AGT-REVIEW", "PROJ-1", null, "runner", "host", 120, "source").RunAttempt!;
        Assert.Equal(AttemptWriteStatus.Accepted, service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(source.AttemptId, source.LastFence, source.AuthorityEpoch, "settle"),
            Outcome = "done",
            ResultSha = "result",
        }).Status);
        var journal = path + ".journal";
        if (damageBackupJournal)
        {
            service.CheckpointForMigration();
            journal += ".bak";
        }
        var review = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-REVIEW", "PROJ-1", "result", source.AttemptId, "requirements", "policy", [], "review")).ReviewAttempt!;
        review = service.ClaimReview(review.AttemptId, "reviewer", "host", 120, "claim").ReviewAttempt!;
        var validLength = new FileInfo(journal).Length;
        File.AppendAllText(journal, "torn tail");
        var originalSnapshot = File.ReadAllText(path);
        var crashRoot = Path.Combine(_root, "interrupted");
        var crashPath = Path.Combine(crashRoot, AttemptAuthorityService.RelativePath);
        var logger = new JournalTruncationLogger(() =>
        {
            Assert.Equal(validLength, new FileInfo(journal).Length);
            Assert.Equal(originalSnapshot, File.ReadAllText(path));
            var metadata = Path.GetDirectoryName(path)!;
            foreach (var file in Directory.EnumerateFiles(metadata, "*", SearchOption.AllDirectories))
            {
                var copy = Path.Combine(Path.GetDirectoryName(crashPath)!, Path.GetRelativePath(metadata, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                using var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var to = File.Create(copy);
                from.CopyTo(to);
            }
        });
        now = now.AddSeconds(1);
        var uninterrupted = NewService(() => now, logger: logger);
        Assert.True(File.Exists(crashPath));
        Assert.True(run.Lease!.ExpiresAt > now);
        Assert.True(review.Lease!.ExpiresAt > now);

        var recovered = NewService(() => now, repository: crashRoot);
        AssertFenced(recovered, run.AuthorityEpoch + 1);
        AssertFenced(uninterrupted, recovered.AuthorityEpoch);
        AssertFenced(NewService(() => now, repository: crashRoot), recovered.AuthorityEpoch);

        // The fallback must preserve the recovery too once the intent is retired.
        File.Delete(crashPath);
        AssertFenced(NewService(() => now, repository: crashRoot), recovered.AuthorityEpoch + 1);

        void AssertFenced(AttemptAuthorityService authority, long epoch)
        {
            var recoveredRun = authority.GetRun(run.AttemptId)!;
            var recoveredReview = authority.GetReview(review.AttemptId)!;
            Assert.Equal(AttemptLifecycleState.Superseded, recoveredRun.State);
            Assert.Equal(AttemptLifecycleState.Superseded, recoveredReview.State);
            Assert.Null(recoveredRun.Lease);
            Assert.Null(recoveredReview.Lease);
            Assert.Equal(epoch, authority.AuthorityEpoch);
            Assert.Equal(epoch * 1_000_000_000L, authority.CurrentFence("AGT-RUN"));
            Assert.Equal(epoch * 1_000_000_000L, authority.CurrentFence("AGT-REVIEW"));
            Assert.Equal(8_000_000_000L, authority.CurrentFence("AGT-HISTORY"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_recovery_intent_after_torn_append_discards_the_uncommitted_lease(bool retainIntent)
    {
        if (OperatingSystem.IsWindows()) return;

        var now = new DateTime(2026, 10, 12, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var run = service.AcquireRun("AGT-LIVE", "PROJ-1", null, "runner", "host", 120, "live").RunAttempt!;
        var (_, pendingReview) = CompletedRunWithReview(service, "result");
        var review = service.ClaimReview(pendingReview.AttemptId, "reviewer", "host", 120, "claim").ReviewAttempt!;
        service.CheckpointForMigration();
        var path = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        var journal = path + ".journal";
        var intent = path + ".journal-recovery.json";
        Assert.False(File.Exists(journal));

        var flushes = 0;
        using (AtomicJsonFileWriter.OverrideDirectoryOperationsForTests(_ => 42, _ =>
        {
            if (flushes++ == 0)
            {
                // Leave a short frame at the active path when append rollback
                // truncates the original file through its still-open handle.
                File.Move(journal, journal + ".interrupted");
                File.WriteAllBytes(journal, [0x01]);
            }
            else if (!retainIntent)
            {
                File.Delete(intent);
            }
            Marshal.SetLastPInvokeError(5);
            return -1;
        }, _ => { }))
        {
            var failure = Assert.Throws<DirectoryDurabilityException>(() => Acquire());
            Assert.Equal(intent, failure.FilePath);
            Assert.Equal(2, flushes);
        }

        Assert.Equal(1, new FileInfo(journal).Length);
        Assert.Equal(retainIntent, File.Exists(intent));
        Assert.Null(service.GetTaskProjection("AGT-NEW").CurrentRunAttempt);
        Assert.Equal(0, service.CurrentFence("AGT-NEW"));
        AssertFenced(service);
        Assert.Throws<IOException>(() => Acquire());
        Assert.False(File.Exists(intent));
        Assert.Null(service.GetTaskProjection("AGT-NEW").CurrentRunAttempt);
        AssertFenced(NewService(() => now));
        var acquired = Acquire();
        Assert.Equal(AttemptWriteStatus.Accepted, acquired.Status);
        Assert.Equal(acquired.AttemptId, NewService(() => now).GetTaskProjection("AGT-NEW").CurrentRunAttempt!.AttemptId);

        AttemptWriteResult Acquire() =>
            service.AcquireRun("AGT-NEW", "PROJ-1", null, "runner", "host", 120, "new");

        void AssertFenced(AttemptAuthorityService authority)
        {
            var epoch = run.AuthorityEpoch + 1;
            Assert.Equal(epoch, authority.AuthorityEpoch);
            Assert.Equal(epoch * 1_000_000_000L, authority.CurrentFence(run.TaskKey));
            Assert.Equal(epoch * 1_000_000_000L, authority.CurrentFence(review.TaskKey));
            var recoveredRun = authority.GetRun(run.AttemptId)!;
            var recoveredReview = authority.GetReview(review.AttemptId)!;
            Assert.Equal(AttemptLifecycleState.Superseded, recoveredRun.State);
            Assert.Equal(AttemptLifecycleState.Superseded, recoveredReview.State);
            Assert.Null(recoveredRun.Lease);
            Assert.Null(recoveredReview.Lease);
            Assert.False(authority.ReadBoardAuthoritySnapshot().Runs!.ContainsKey(run.TaskKey));
            Assert.Null(authority.ReadBoardReviewActivity()[review.TaskKey].LeaseExpiresAt);
        }
    }

    [Fact]
    public void Renewal_appends_a_small_durable_delta_instead_of_rewriting_a_large_snapshot()
    {
        var now = new DateTime(2026, 10, 12, 10, 0, 0, DateTimeKind.Utc);
        var path = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var padding = new string('x', 2_000);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            schemaVersion = 6,
            authorityEpoch = 1,
            runAttempts = Enumerable.Range(0, 200).Select(i => new
            {
                attemptId = $"historical-{i}", taskKey = $"AGT-{i + 100}", repositoryId = "PROJ-1",
                state = AttemptLifecycleState.Pending, createdAt = now,
                terminalReason = padding,
            }).ToArray(),
        }));
        var service = NewService(() => now);
        var acquired = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 60, "acquire");
        Assert.Equal(AttemptWriteStatus.Accepted, acquired.Status);
        var run = acquired.RunAttempt!;
        var beforeJournal = File.Exists(path + ".journal") ? new FileInfo(path + ".journal").Length : 0;
        Assert.Equal(AttemptWriteStatus.Accepted, service.RenewRun(
            new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "renew"),
            "runner", 60).Status);
        var renewalBytes = new FileInfo(path + ".journal").Length - beforeJournal;
        Assert.True(renewalBytes < new FileInfo(path).Length / 10,
            $"snapshot={new FileInfo(path).Length} renewal={renewalBytes}");
        Assert.NotNull(NewService(() => now).GetRun(run.AttemptId));
        Console.WriteLine($"Attempt authority renewal: baseline full rewrite {new FileInfo(path).Length} bytes; journal {renewalBytes} bytes.");
    }

    [Fact]
    public void Startup_removes_only_stale_authority_temp_files()
    {
        var now = new DateTime(2026, 10, 12, 10, 0, 0, DateTimeKind.Utc);
        var directory = Path.Combine(_root, ".metadata");
        Directory.CreateDirectory(directory);
        var stale = Path.Combine(directory, "attempt-authority.json.old.tmp");
        var fresh = Path.Combine(directory, "attempt-authority.json.new.tmp");
        File.WriteAllText(stale, "old");
        File.WriteAllText(fresh, "new");
        File.SetLastWriteTimeUtc(stale, now.AddHours(-2));
        File.SetLastWriteTimeUtc(fresh, now);
        _ = NewService(() => now);
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void Persistence_failure_rolls_memory_back_to_last_durable_fence_and_attempt()
    {
        var now = new DateTime(2026, 7, 21, 10, 0, 0, DateTimeKind.Utc);
        var writer = new ControllableAtomicJsonFileWriter();
        var service = NewService(() => now, writer);
        var first = service.AcquireRun(
            "AGT-1", "PROJ-1", null, "runner-a", "host-a", 30, "run-a").RunAttempt!;
        now = now.AddSeconds(31);
        writer.ShouldFail = (_, writeNumber) => writeNumber == 2;

        Assert.Throws<IOException>(() => service.AcquireRun(
            "AGT-1", "PROJ-1", first.AttemptId, "runner-b", "host-b", 30, "run-b"));

        var afterFailure = service.GetTaskProjection("AGT-1");
        Assert.Equal(first.AuthorityEpoch, afterFailure.AuthorityEpoch);
        Assert.Equal(first.AttemptId, afterFailure.CurrentRunAttempt!.AttemptId);
        Assert.Equal(AttemptLifecycleState.Leased, afterFailure.CurrentRunAttempt.State);

        writer.ShouldFail = null;
        var restarted = NewService(() => now);
        var durable = restarted.GetTaskProjection("AGT-1");
        Assert.Equal(afterFailure.AuthorityEpoch, durable.AuthorityEpoch);
        Assert.Equal(afterFailure.CurrentRunAttempt.AttemptId, durable.CurrentRunAttempt!.AttemptId);
        Assert.Equal(afterFailure.CurrentRunAttempt.LastFence, durable.CurrentRunAttempt.LastFence);

        var takeover = service.AcquireRun(
            "AGT-1", "PROJ-1", first.AttemptId, "runner-b", "host-b", 30, "run-b").RunAttempt!;
        Assert.Equal(first.LastFence + 1, takeover.LastFence);
    }
}
