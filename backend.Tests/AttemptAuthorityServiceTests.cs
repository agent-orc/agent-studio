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

public sealed class AttemptAuthorityServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "attempt-authority-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;

    public AttemptAuthorityServiceTests(ITestOutputHelper output) => _output = output;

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
        AgentStudio.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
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
    public void Deferred_review_claim_waits_across_hosts_and_restart_before_a_new_fence()
    {
        var now = DateTime.UnixEpoch;
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(
            review.AttemptId,
            "reviewer",
            "host",
            60,
            "v1-review-claim:reviewer:instance-a:" + review.AttemptId,
            "instance-a").ReviewAttempt!;

        Assert.True(service.DeferReviewClaim(review.AttemptId, "reviewer", "instance-a"));
        var deferred = service.GetReview(review.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Pending, deferred.State);
        Assert.Null(deferred.Lease);

        Assert.Equal(AttemptWriteStatus.InvalidState,
            service.ClaimReview(review.AttemptId, "other", "host-b", 60, "another-claim").Status);
        service = NewService(() => now);
        Assert.Equal(AttemptWriteStatus.InvalidState,
            service.ClaimReview(review.AttemptId, "third", "host-c", 60, "restart-claim").Status);
        service = NewService(() => now);
        Assert.Equal(AttemptWriteStatus.NotFound,
            service.ClaimNextReview("other", "host-b", "instance-b", 60).Status);
        Assert.Equal(AttemptWriteStatus.InvalidState,
            service.ClaimReview(review.AttemptId, "other", "host-b", 60, "other").Status);
        now = now.AddMinutes(1);
        var reclaimed = service.ClaimReview(
            review.AttemptId,
            "reviewer",
            "host",
            60,
            "v1-review-claim:reviewer:instance-a:" + review.AttemptId,
            "instance-a").ReviewAttempt!;
        Assert.Equal(review.AttemptId, reclaimed.AttemptId);
        Assert.True(reclaimed.LastFence > claimed.LastFence);
    }

    [Fact]
    public void Terminal_custody_survives_expiry_and_projection_interruption()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var authority = NewService(() => now);
        var run = authority.AcquireRun("AGT-1", "PROJ-1", null, "runner-a", "host-a", 60, "claim").RunAttempt!;
        var write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "reserve-completion");
        now = now.AddMinutes(5);
        Assert.Equal(AttemptWriteStatus.StaleFence, authority.RenewRun(
            write with { Fence = write.Fence + 1 }, "runner-a", 60, run.Lease!.LeaseId,
            expectedTaskKey: run.TaskKey, finalizing: true).Status);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.RenewRun(
            write, "runner-a", 60, run.Lease!.LeaseId,
            expectedTaskKey: run.TaskKey, finalizing: true).Status);

        now = now.AddMinutes(5);
        authority = NewService(() => now);
        Assert.True(authority.GetRun(run.AttemptId)!.CompletionPending);
        Assert.Equal(AttemptWriteStatus.InvalidState,
            authority.AcquireRun(run.TaskKey, run.RepositoryId, null, "runner-b", "host-b", 60, "replacement").Status);
        Assert.True(new RunLeaseService(Microsoft.Extensions.Logging.Abstractions.NullLogger<RunLeaseService>.Instance,
            authority, () => now).IsCompletionPending(run.TaskKey));
        var completion = new SettleRunAttemptRequest
        {
            Write = write with { IdempotencyKey = "completion" },
            Outcome = "done",
            ResultSha = new string('a', 40),
            ExecutorId = "runner-a",
            LeaseId = run.Lease.LeaseId,
            ExpectedTaskKey = run.TaskKey,
            RequiresCompletionReceipt = true,
        };
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleRun(completion).Status);

        authority = NewService(() => now);
        Assert.Equal(AttemptWriteStatus.InvalidState,
            authority.AcquireRun(run.TaskKey, run.RepositoryId, null, "runner-b", "host-b", 60, "replacement").Status);
        Assert.Equal(AttemptWriteStatus.Duplicate, authority.SettleRun(completion).Status);
        var receipt = new RemoteRunCompletionResponse(run.TaskKey, "done", TaskStates.AutoReview, RunAttemptId: run.AttemptId);
        authority.RecordRemoteCompletionReceipt(run.AttemptId, receipt);
        authority = NewService(() => now);
        Assert.Equal(receipt, authority.SettleRun(completion).RunAttempt?.CompletionReceipt);
        Assert.False(authority.GetRun(run.AttemptId)!.CompletionPending);

        var next = authority.AcquireRun(run.TaskKey, run.RepositoryId, null, "runner-b", "host-b", 60, "replacement").RunAttempt!;
        var nextWrite = new AttemptWriteReference(next.AttemptId, next.LastFence, next.AuthorityEpoch, "next-finalization");
        Assert.Equal(AttemptWriteStatus.Accepted, authority.RenewRun(
            nextWrite, "runner-b", 60, next.Lease!.LeaseId, expectedTaskKey: next.TaskKey, finalizing: true).Status);
        Assert.True(authority.RevokeRunForOperatorMove(next.TaskKey, next.AttemptId, "Operator revoked the attempt."));
        Assert.Equal(AttemptWriteStatus.Accepted,
            authority.AcquireRun(run.TaskKey, run.RepositoryId, null, "runner-c", "host-c", 60, "after-revoke").Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Failed_completion_receipt_write_keeps_custody_until_a_durable_retry(bool useJournal)
    {
        if (OperatingSystem.IsWindows()) return;

        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var authority = NewService(() => now, writer: useJournal ? null : new ControllableAtomicJsonFileWriter());
        var run = authority.AcquireRun("AGT-1", "PROJ-1", null, "runner-a", "host-a", 60, "claim").RunAttempt!;
        var completion = new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "completion"),
            Outcome = "done",
            ResultSha = new string('a', 40),
            ExecutorId = "runner-a",
            LeaseId = run.Lease!.LeaseId,
            ExpectedTaskKey = run.TaskKey,
            RequiresCompletionReceipt = true,
        };
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleRun(completion).Status);
        authority.CheckpointForMigration();

        var receipt = new RemoteRunCompletionResponse(run.TaskKey, "done", TaskStates.AutoReview, RunAttemptId: run.AttemptId);
        using (AtomicJsonFileWriter.OverrideDirectoryOperationsForTests(_ => 42, _ =>
        {
            Marshal.SetLastPInvokeError(5);
            return -1;
        }, _ => { }))
        {
            for (var retry = 0; retry < 2; retry++)
            {
                Assert.Throws<DirectoryDurabilityException>(() =>
                    authority.RecordRemoteCompletionReceipt(run.AttemptId, receipt));
                var replay = authority.SettleRun(completion);
                Assert.Equal(AttemptWriteStatus.Duplicate, replay.Status);
                Assert.Null(replay.RunAttempt!.CompletionReceipt);
                Assert.True(replay.RunAttempt.CompletionPending);
            }
        }

        authority.RecordRemoteCompletionReceipt(run.AttemptId, receipt);
        var restarted = NewService(() => now).SettleRun(completion);
        Assert.Equal(AttemptWriteStatus.Duplicate, restarted.Status);
        Assert.Equal(receipt, restarted.RunAttempt!.CompletionReceipt);
        Assert.False(restarted.RunAttempt.CompletionPending);
    }

    [Fact]
    public void Refusing_executors_yield_to_a_capable_peer_after_the_shared_cooldown()
    {
        var now = DateTime.UnixEpoch;
        var service = NewService(() => now);
        var sha = new string('a', 40);
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "coding-host", 60, "run").RunAttempt!;
        SettleRunWithEnvelope(service, run, sha, "complete");
        var review = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            run.TaskKey, "PROJ-1", sha, run.AttemptId, "requirements", "policy", [], "review")).ReviewAttempt!;
        AttemptWriteResult Poll(string executor, string instance) =>
            service.ClaimNextReview(executor, "shared-host", instance, 120);

        foreach (var executor in new[] { "first", "second" })
        {
            var claim = Poll(executor, "original");
            Assert.Equal(AttemptWriteStatus.Accepted, claim.Status);
            Assert.True(service.DeferReviewClaim(review.AttemptId, executor, "original",
                claim.ReviewAttempt!.LastFence));
            Assert.Equal(AttemptWriteStatus.NotFound, Poll("capable", "ready").Status);
            now = now.AddSeconds(5);
        }

        service = NewService(() => now);
        foreach (var executor in new[] { "first", "second" })
        {
            Assert.Equal(AttemptWriteStatus.NotFound, Poll(executor, "restarted").Status);
            Assert.Equal(AttemptWriteStatus.InvalidState,
                service.ClaimReview(review.AttemptId, executor, "shared-host", 120, "direct").Status);
        }
        var accepted = Poll("capable", "ready");
        Assert.Equal(AttemptWriteStatus.Accepted, accepted.Status);
        Assert.Equal(review.AttemptId, accepted.ReviewAttempt!.AttemptId);
    }

    [Fact]
    public void Completion_replay_stays_duplicate_after_the_key_bound_trims_a_long_run()
    {
        // AGT-4774: AGT-4745 shipped logs every few seconds. The trim kept the
        // last keys in HashSet order, a reused free slot put the settle key
        // first, and every completion replay failed as "no longer has write
        // authority" while the completion stayed pending.
        var now = new DateTime(2026, 12, 6, 22, 10, 49, DateTimeKind.Utc);
        var service = NewService(() => now);
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner-a", "host-a", 600, "claim-1").RunAttempt!;
        AttemptWriteReference Write(string key) => new(run.AttemptId, run.LastFence, run.AuthorityEpoch, key);
        for (var index = 0; index < 60; index++)
            Assert.True(service.AcceptRunWrite(Write($"log-{index}")).Accepted);
        var completion = new SettleRunAttemptRequest
        {
            Write = Write("completion:done"),
            Outcome = "failed",
            ExecutorId = "runner-a",
            RequiresCompletionReceipt = true,
        };

        Assert.Equal(AttemptWriteStatus.Accepted, service.SettleRun(completion).Status);
        var pending = service.GetTaskProjection("AGT-1").CurrentRunAttempt!;
        Assert.True(pending.CompletionPending);
        Assert.Equal(now, pending.CompletionPendingSince);
        Assert.Equal(AttemptWriteStatus.Duplicate, service.SettleRun(completion).Status);
        for (var index = 60; index < 120; index++)
            service.ReleaseRun(Write($"cleanup-{index}"), "runner-a");
        Assert.Equal(AttemptWriteStatus.Duplicate, service.SettleRun(completion).Status);
        Assert.Equal(AttemptWriteStatus.Duplicate, NewService(() => now).SettleRun(completion).Status);
    }

    [Fact]
    public void Restart_preserves_attempt_lease_expiry_fence_epoch_and_review_subject()
    {
        var now = new DateTime(2026, 7, 20, 10, 0, 0, DateTimeKind.Utc);
        var first = NewService(() => now);
        var run = first.AcquireRun("AGT-1", "PROJ-1", null, "runner-a", "host-a", 120, "claim-1");
        Assert.Equal(AttemptWriteStatus.Accepted, run.Status);
        var settled = first.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.RunAttempt!.AttemptId,
                run.RunAttempt.LastFence,
                run.RunAttempt.AuthorityEpoch,
                "completion-1"),
            Outcome = "done",
            ResultSha = "589c462f",
        });
        Assert.Equal(AttemptWriteStatus.Accepted, settled.Status);
        var cleanupReference = new AttemptWriteReference(
            run.RunAttempt.AttemptId, run.RunAttempt.LastFence, run.RunAttempt.AuthorityEpoch, "cleanup-1");
        Assert.Equal(AttemptWriteStatus.Accepted, first.ReleaseRun(cleanupReference, "runner-a").Status);
        Assert.Equal(AttemptWriteStatus.Duplicate, first.ReleaseRun(cleanupReference, "runner-a").Status);
        var review = first.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "589c462f", run.RunAttempt.AttemptId,
            "requirements-hash", "policy-hash", ["artifact:abc"], "review-create-1"));
        var reviewLease = first.ClaimReview(
            review.ReviewAttempt!.AttemptId, "reviewer", "review-host", 120, "review-claim-1").ReviewAttempt!;

        var restarted = NewService(() => now.AddSeconds(30));
        var projection = restarted.GetTaskProjection("agt-1");

        Assert.Equal(run.RunAttempt.AttemptId, projection.CurrentRunAttempt!.AttemptId);
        Assert.Equal(run.RunAttempt.LastFence, projection.CurrentRunAttempt.LastFence);
        Assert.Equal(run.RunAttempt.AuthorityEpoch, projection.AuthorityEpoch);
        Assert.Equal(AttemptLifecycleState.Completed, projection.CurrentRunAttempt.State);
        Assert.Equal("runner-a", projection.CurrentRunAttempt.Lease!.ExecutorId);
        Assert.Equal("host-a", projection.CurrentRunAttempt.Lease.HostId);
        Assert.Equal("589c462f", projection.CurrentReviewSubject!.ExpectedResultSha);
        Assert.Equal("host-a", projection.CurrentReviewSubject.CodingHostId);
        Assert.Equal(review.ReviewAttempt!.AttemptId, projection.CurrentReviewAttempt!.AttemptId);
        Assert.Equal(reviewLease.LastFence, projection.CurrentReviewAttempt.LastFence);
        Assert.Equal(reviewLease.Lease!.ExpiresAt, projection.CurrentReviewAttempt.Lease!.ExpiresAt);
        Assert.Equal(AttemptWriteStatus.Duplicate, restarted.ClaimReview(
            review.ReviewAttempt.AttemptId, "reviewer", "review-host", 120, "review-claim-1").Status);

        var next = restarted.AcquireRun(
            "agt-1", "PROJ-1", run.RunAttempt.AttemptId, "runner-b", "host-b", 120, "claim-2").RunAttempt!;
        Assert.True(next.LastFence > reviewLease.LastFence);
    }

    [Fact]
    public void Registration_re_adopts_expired_coding_and_review_leases_without_changing_fences()
    {
        var now = new DateTime(2026, 8, 11, 20, 0, 0, DateTimeKind.Utc);
        var first = NewService(() => now);
        var run = first.AcquireRun(
            "AGT-1", "PROJ-1", null, "coding-runner", "host-a", 30, "coding-claim",
            clientId: "coding-runner", leaseInstanceId: "coding-instance").RunAttempt!;
        var completed = first.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId, run.LastFence, run.AuthorityEpoch, "coding-complete"),
            Outcome = "done",
            ResultSha = "sha-a",
        });
        Assert.True(completed.Accepted);
        var review = first.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", run.AttemptId,
            "requirements", "policy", [], "review-create")).ReviewAttempt!;
        var claimedReview = first.ClaimReview(
            review.AttemptId,
            "review-runner",
            "host-a",
            30,
            "review-claim",
            "review-instance").ReviewAttempt!;

        var coding = first.AcquireRun(
            "AGT-2", "PROJ-1", null, "coding-runner", "host-a", 30, "coding-claim-2",
            clientId: "coding-runner", leaseInstanceId: "coding-instance").RunAttempt!;
        now = now.AddMinutes(2);
        var restarted = NewService(() => now);

        var codingAdoption = Assert.Single(restarted.ReAdoptRunnerAttempts(
            "coding-runner",
            "host-a",
            "coding-instance",
            [new AgentStudio.TaskServer.Contracts.RunnerActiveAttempt(
                AgentStudio.TaskServer.Contracts.RunnerAttemptKinds.Coding,
                coding.AttemptId,
                coding.TaskKey,
                coding.Lease!.LeaseId,
                coding.LastFence,
                coding.AuthorityEpoch,
                "coding-instance")],
            120));
        var reviewAdoption = Assert.Single(restarted.ReAdoptRunnerAttempts(
            "review-runner",
            "host-a",
            "replacement-instance",
            [new AgentStudio.TaskServer.Contracts.RunnerActiveAttempt(
                AgentStudio.TaskServer.Contracts.RunnerAttemptKinds.Review,
                claimedReview.AttemptId,
                claimedReview.TaskKey,
                claimedReview.Lease!.LeaseId,
                claimedReview.LastFence,
                claimedReview.AuthorityEpoch,
                "review-instance")],
            120));

        Assert.Equal("adopted", codingAdoption.Status);
        Assert.Equal("adopted", reviewAdoption.Status);
        Assert.Equal(coding.LastFence, restarted.GetRun(coding.AttemptId)!.LastFence);
        Assert.Equal(claimedReview.LastFence, restarted.GetReview(claimedReview.AttemptId)!.LastFence);
        Assert.True(restarted.GetRun(coding.AttemptId)!.Lease!.ExpiresAt > now);
        Assert.True(restarted.GetReview(claimedReview.AttemptId)!.Lease!.ExpiresAt > now);

        Assert.Equal(AttemptWriteStatus.Accepted, restarted.SettleReview(
            new SettleReviewAttemptRequest(
                new AttemptWriteReference(
                    claimedReview.AttemptId,
                    claimedReview.LastFence,
                    claimedReview.AuthorityEpoch,
                    "report-after-restart"),
                "sha-a",
                ReviewTerminalOutcome.Pass)).Status);
        Assert.Equal(AttemptWriteStatus.Accepted, restarted.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                coding.AttemptId,
                coding.LastFence,
                coding.AuthorityEpoch,
                "coding-report-after-restart"),
            Outcome = "done",
            ResultSha = "sha-b",
        }).Status);
    }

    [Fact]
    public void Registration_cannot_re_adopt_a_stale_fence_or_wrong_lease_instance()
    {
        var now = new DateTime(2026, 8, 11, 20, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(
            review.AttemptId,
            "review-runner",
            "host-a",
            30,
            "review-claim",
            "review-instance").ReviewAttempt!;
        var coding = service.AcquireRun(
            "AGT-2", "PROJ-1", null, "coding-runner", "host-a", 30, "coding-claim",
            clientId: "coding-runner", leaseInstanceId: "coding-instance").RunAttempt!;
        now = now.AddMinutes(2);

        var staleFence = Assert.Single(service.ReAdoptRunnerAttempts(
            "review-runner",
            "host-a",
            "review-instance",
            [new AgentStudio.TaskServer.Contracts.RunnerActiveAttempt(
                AgentStudio.TaskServer.Contracts.RunnerAttemptKinds.Review,
                claimed.AttemptId,
                claimed.TaskKey,
                claimed.Lease!.LeaseId,
                claimed.LastFence + 1,
                claimed.AuthorityEpoch,
                "review-instance")],
            120));
        var wrongLeaseInstance = Assert.Single(service.ReAdoptRunnerAttempts(
            "review-runner",
            "host-a",
            "replacement-instance",
            [new AgentStudio.TaskServer.Contracts.RunnerActiveAttempt(
                AgentStudio.TaskServer.Contracts.RunnerAttemptKinds.Review,
                claimed.AttemptId,
                claimed.TaskKey,
                claimed.Lease!.LeaseId,
                claimed.LastFence,
                claimed.AuthorityEpoch,
                "wrong-lease-instance")],
            120));
        var wrongCodingLeaseInstance = Assert.Single(service.ReAdoptRunnerAttempts(
            "coding-runner",
            "host-a",
            "replacement-instance",
            [new AgentStudio.TaskServer.Contracts.RunnerActiveAttempt(
                AgentStudio.TaskServer.Contracts.RunnerAttemptKinds.Coding,
                coding.AttemptId,
                coding.TaskKey,
                coding.Lease!.LeaseId,
                coding.LastFence,
                coding.AuthorityEpoch,
                "wrong-lease-instance")],
            120));

        Assert.Equal("stale-authority", staleFence.Status);
        Assert.Equal("stale-authority", wrongLeaseInstance.Status);
        Assert.Equal("stale-authority", wrongCodingLeaseInstance.Status);
        Assert.True(service.GetReview(claimed.AttemptId)!.Lease!.ExpiresAt <= now);
        Assert.True(service.GetRun(coding.AttemptId)!.Lease!.ExpiresAt <= now);
    }

    [Fact]
    public void Takeover_raises_persisted_fence_and_rejects_stale_or_duplicate_writes_deterministically()
    {
        var now = new DateTime(2026, 7, 20, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var a = service.AcquireRun("AGT-1", "PROJ-1", null, "runner-a", "host-a", 30, "claim-a").RunAttempt!;
        now = now.AddSeconds(31);
        var b = service.AcquireRun("AGT-1", "PROJ-1", a.AttemptId, "runner-b", "host-b", 30, "claim-b").RunAttempt!;

        var stale = service.AcceptRunWrite(new AttemptWriteReference(a.AttemptId, a.LastFence, a.AuthorityEpoch, "log-a"));
        var accepted = service.AcceptRunWrite(new AttemptWriteReference(b.AttemptId, b.LastFence, b.AuthorityEpoch, "log-b"));
        var duplicate = service.AcceptRunWrite(new AttemptWriteReference(b.AttemptId, b.LastFence, b.AuthorityEpoch, "log-b"));

        Assert.True(b.LastFence > a.LastFence);
        Assert.Equal(AttemptWriteStatus.Superseded, stale.Status);
        Assert.Equal(AttemptWriteStatus.Accepted, accepted.Status);
        Assert.Equal(AttemptWriteStatus.Duplicate, duplicate.Status);
    }

    [Fact]
    public void Replayed_acquire_after_takeover_cannot_restore_superseded_authority()
    {
        var now = new DateTime(2026, 7, 20, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var first = service.AcquireRun(
            "AGT-1", "PROJ-1", null, "runner-a", "host-a", 30, "claim-a").RunAttempt!;
        now = now.AddSeconds(31);
        var replacement = service.AcquireRun(
            "AGT-1", "PROJ-1", first.AttemptId, "runner-b", "host-b", 30, "claim-b");

        var replay = service.AcquireRun(
            "AGT-1", "PROJ-1", null, "runner-a", "host-a", 30, "claim-a");

        Assert.Equal(AttemptWriteStatus.Accepted, replacement.Status);
        Assert.Equal(AttemptWriteStatus.Superseded, replay.Status);
        Assert.Equal(first.AttemptId, replay.AttemptId);
        Assert.Equal(replacement.AttemptId, service.GetTaskProjection("AGT-1").CurrentRunAttempt!.AttemptId);
    }

    [Fact]
    public void Live_run_cannot_be_renewed_by_reacquiring_with_only_the_same_executor_identity()
    {
        var now = new DateTime(2026, 7, 21, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var first = service.AcquireRun(
            "AGT-1", "PROJ-1", null, "runner-a", "host-a", 30, "claim-a").RunAttempt!;
        var originalExpiry = first.Lease!.ExpiresAt;
        now = now.AddSeconds(10);

        var reacquire = service.AcquireRun(
            "AGT-1", "PROJ-1", null, "runner-a", "host-a", 120, "claim-b");

        Assert.Equal(AttemptWriteStatus.InvalidState, reacquire.Status);
        Assert.Equal(first.AttemptId, reacquire.AttemptId);
        Assert.Equal(originalExpiry, service.GetRun(first.AttemptId)!.Lease!.ExpiresAt);
    }

    [Fact]
    public void Infrastructure_retry_creates_new_review_attempt_for_same_subject_without_new_run()
    {
        var service = NewService();
        var (run, firstReview) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(firstReview.AttemptId, "reviewer-a", "host-a", 60, "claim-review-a").ReviewAttempt!;
        var renewed = service.RenewReview(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "renew-review-a"),
            "reviewer-a", 120).ReviewAttempt!;
        Assert.True(renewed.Lease!.ExpiresAt >= claimed.Lease!.ExpiresAt);
        var failed = service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(renewed.AttemptId, renewed.LastFence, renewed.AuthorityEpoch, "settle-review-a"),
            "sha-a", ReviewTerminalOutcome.InfrastructureFailure, "worker-lost", "partition"));
        Assert.Equal(AttemptWriteStatus.Accepted, failed.Status);

        var retry = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", run.AttemptId, "req", "policy", [],
            "review-create-b", firstReview.AttemptId));
        var projection = service.GetTaskProjection("AGT-1");

        Assert.Equal(firstReview.Subject.SubjectId, retry.ReviewAttempt!.Subject.SubjectId);
        Assert.Equal(firstReview.AttemptId, retry.ReviewAttempt.SourceReviewAttemptId);
        Assert.Single(projection.RunAttempts);
        Assert.Equal(2, projection.ReviewAttempts.Count);
    }

    [Fact]
    public void Preparation_failure_retry_uses_rebuilt_plan_for_the_current_source()
    {
        var service = NewService();
        var run = service.AcquireRun(
            "AGT-1", "PROJ-1", null, "runner", "host", 60, "run-create").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId, run.LastFence, run.AuthorityEpoch, "run-complete"),
            Outcome = "done",
            ResultSha = "sha-a",
        });
        var stalePlan = new AgentStudio.TaskServer.Contracts.ReviewPlanDto(
            [], [], Preparation:
            [
                new AgentStudio.TaskServer.Contracts.ReviewPreparationCommandDto(
                    "prepare-1", "bash", ["-lc", "npm ci"], "stale-salvage"),
            ]);
        var firstReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", run.AttemptId, "req", "policy", [],
            "review-create-a", Plan: stalePlan)).ReviewAttempt!;
        var claimed = service.ClaimReview(
            firstReview.AttemptId, "reviewer", "host", 60, "review-claim").ReviewAttempt!;
        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(
                claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "review-settle"),
            "sha-a",
            ReviewTerminalOutcome.InfrastructureFailure,
            "PreparationFailed",
            "preparation directory is missing"));
        var rebuiltPlan = new AgentStudio.TaskServer.Contracts.ReviewPlanDto([], []);

        var retry = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", run.AttemptId, "req", "policy", [],
            "review-create-b", firstReview.AttemptId, Plan: rebuiltPlan)).ReviewAttempt!;

        Assert.Same(rebuiltPlan, retry.Subject.Plan);
        Assert.Empty(retry.Subject.Plan!.Preparation ?? []);
        Assert.NotEqual(firstReview.Subject.Plan, retry.Subject.Plan);
    }

    /// <summary>
    /// AGT-2827: a project build-profile or pipeline-step edit must reach a
    /// ReviewAttempt that is still queued (Pending, unclaimed) - the incident
    /// this closes had a corrected build profile never take effect because the
    /// queued attempt's plan had already been frozen at creation.
    /// </summary>
    [Fact]
    public void ReplanPendingReview_rewrites_a_still_queued_attempts_plan()
    {
        var service = NewService();
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 60, "run-create").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "run-complete"),
            Outcome = "done",
            ResultSha = "sha-a",
        });
        var stalePlan = new AgentStudio.TaskServer.Contracts.ReviewPlanDto(
            [], [], BuildProfileFingerprint: "stale-profile");
        var review = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", run.AttemptId, "req", "policy", [],
            "review-create-a", Plan: stalePlan)).ReviewAttempt!;
        Assert.Equal(AttemptLifecycleState.Pending, review.State);
        Assert.Contains(review.AttemptId, service.ListPendingReviewAttempts().Select(r => r.AttemptId));

        var freshPlan = new AgentStudio.TaskServer.Contracts.ReviewPlanDto(
            [], [], BuildProfileFingerprint: "corrected-profile");
        var replanned = service.ReplanPendingReview(review.AttemptId, freshPlan);

        Assert.Equal(AttemptWriteStatus.Accepted, replanned.Status);
        Assert.Same(freshPlan, replanned.ReviewAttempt!.Subject.Plan);
        Assert.Same(freshPlan, service.GetReview(review.AttemptId)!.Subject.Plan);
    }

    [Fact]
    public void ReplanPendingReview_leaves_a_claimed_attempts_frozen_plan_untouched()
    {
        var service = NewService();
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(review.AttemptId, "reviewer", "host", 60, "review-claim").ReviewAttempt!;
        Assert.Equal(AttemptLifecycleState.Leased, claimed.State);
        Assert.DoesNotContain(claimed.AttemptId, service.ListPendingReviewAttempts().Select(r => r.AttemptId));

        var freshPlan = new AgentStudio.TaskServer.Contracts.ReviewPlanDto(
            [], [], BuildProfileFingerprint: "corrected-profile");
        var result = service.ReplanPendingReview(claimed.AttemptId, freshPlan);

        Assert.Equal(AttemptWriteStatus.InvalidState, result.Status);
        Assert.NotSame(freshPlan, service.GetReview(claimed.AttemptId)!.Subject.Plan);
    }

    [Fact]
    public void Living_process_reclaim_of_its_own_dead_lease_keeps_answering_LeaseExpired()
    {
        var now = new DateTime(2026, 7, 28, 0, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var first = service.ClaimReview(
            review.AttemptId, "reviewer", "host", 30, "claim-crash").ReviewAttempt!;

        // Same delivery key = the claiming PROCESS is still alive (a restart
        // changes the instance id and thus the key) and its executor may still
        // be running. Minting a fresh fence here would double-execute the
        // review and discard the first run as StaleFence, so the claim keeps
        // bouncing with LeaseExpired; the daemon's in-flight dedup skips it.
        // A genuine crash takeover arrives with a NEW key and is covered by
        // Review_takeover_on_same_attempt_rejects_old_claim_and_renewal_replays.
        now = now.AddSeconds(31);
        var reclaimed = service.ClaimReview(review.AttemptId, "reviewer", "host", 30, "claim-crash");

        Assert.Equal(AttemptWriteStatus.LeaseExpired, reclaimed.Status);
        Assert.Equal(first.LastFence, reclaimed.ReviewAttempt!.LastFence);

        var takeover = service.ClaimReview(review.AttemptId, "reviewer", "host", 30, "claim-after-restart");
        Assert.Equal(AttemptWriteStatus.Accepted, takeover.Status);
        Assert.True(takeover.ReviewAttempt!.LastFence > first.LastFence);
    }

    [Fact]
    public void Review_takeover_on_same_attempt_rejects_old_claim_and_renewal_replays()
    {
        var now = new DateTime(2026, 7, 20, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var first = service.ClaimReview(
            review.AttemptId, "reviewer", "host", 30, "claim-first").ReviewAttempt!;
        var renew = new AttemptWriteReference(
            first.AttemptId, first.LastFence, first.AuthorityEpoch, "renew-first");
        Assert.Equal(AttemptWriteStatus.Accepted, service.RenewReview(renew, "reviewer", 30).Status);
        Assert.Equal(AttemptWriteStatus.Duplicate,
            service.ClaimReview(review.AttemptId, "reviewer", "host", 30, "claim-first").Status);

        now = now.AddSeconds(31);
        var takeover = service.ClaimReview(
            review.AttemptId, "reviewer", "host", 30, "claim-second").ReviewAttempt!;
        var oldClaim = service.ClaimReview(
            review.AttemptId, "reviewer", "host", 30, "claim-first");
        var oldRenew = service.RenewReview(renew, "reviewer", 30);

        Assert.True(takeover.LastFence > first.LastFence);
        Assert.Equal(AttemptWriteStatus.StaleFence, oldClaim.Status);
        Assert.Equal(AttemptWriteStatus.StaleFence, oldRenew.Status);
    }

    [Fact]
    public void New_result_supersedes_old_review_and_late_report_is_retained_but_cannot_settle()
    {
        var service = NewService();
        var (_, oldReview) = CompletedRunWithReview(service, "sha-a");
        var oldClaim = service.ClaimReview(oldReview.AttemptId, "reviewer-a", "host-a", 60, "claim-old").ReviewAttempt!;
        var oldRenewWrite = new AttemptWriteReference(
            oldClaim.AttemptId, oldClaim.LastFence, oldClaim.AuthorityEpoch, "renew-old");
        Assert.Equal(AttemptWriteStatus.Accepted,
            service.RenewReview(oldRenewWrite, "reviewer-a", 60).Status);

        var runB = service.AcquireRun("AGT-1", "PROJ-1", oldReview.SourceRunAttemptId, "runner-b", "host-b", 60, "run-b").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                runB.AttemptId,
                runB.LastFence,
                runB.AuthorityEpoch,
                "complete-b"),
            Outcome = "done",
            ResultSha = "sha-b",
        });

        var replayedClaim = service.ClaimReview(
            oldReview.AttemptId, "reviewer-a", "host-a", 60, "claim-old");
        var replayedRenew = service.RenewReview(oldRenewWrite, "reviewer-a", 60);

        var replayedOldCompletion = service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                oldReview.SourceRunAttemptId,
                oldClaim.LastFence - 1,
                oldClaim.AuthorityEpoch,
                "run-complete"),
            Outcome = "done",
            ResultSha = "sha-a",
        });

        service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-b", runB.AttemptId, "req", "policy", [], "review-b"));

        var late = service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(oldClaim.AttemptId, oldClaim.LastFence, oldClaim.AuthorityEpoch, "late-a"),
            "sha-a", ReviewTerminalOutcome.Pass));
        var lateCreate = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", oldReview.SourceRunAttemptId,
            "req", "policy", [], "late-review-a"));
        var projection = service.GetTaskProjection("AGT-1");

        Assert.Equal(AttemptWriteStatus.Superseded, late.Status);
        Assert.Equal(AttemptWriteStatus.Superseded, replayedOldCompletion.Status);
        Assert.Equal(AttemptWriteStatus.Superseded, lateCreate.Status);
        Assert.Equal(AttemptWriteStatus.Superseded, replayedClaim.Status);
        Assert.Equal(AttemptWriteStatus.Superseded, replayedRenew.Status);
        var historical = Assert.Single(projection.ReviewAttempts, x => x.AttemptId == oldReview.AttemptId);
        Assert.Equal(AttemptLifecycleState.Superseded, historical.State);
        var retainedReport = Assert.Single(historical.Reports);
        Assert.Equal("late-a", retainedReport.IdempotencyKey);
        Assert.Equal("sha-a", retainedReport.MaterializedResultSha);
        Assert.Equal(ReviewTerminalOutcome.Pass, retainedReport.Outcome);
        Assert.Equal(AttemptWriteStatus.Superseded, retainedReport.AuthorityStatus);
        Assert.Equal("sha-b", projection.CurrentReviewSubject!.ExpectedResultSha);
    }

    [Fact]
    public void Replayed_review_settlement_is_superseded_after_a_new_subject_becomes_current()
    {
        var service = NewService();
        var (_, reviewA) = CompletedRunWithReview(service, "sha-a");
        var claimA = service.ClaimReview(
            reviewA.AttemptId, "reviewer-a", "host-a", 60, "claim-a").ReviewAttempt!;
        var settlement = new SettleReviewAttemptRequest(
            new AttemptWriteReference(
                claimA.AttemptId, claimA.LastFence, claimA.AuthorityEpoch, "settle-a"),
            "sha-a",
            ReviewTerminalOutcome.Pass);
        Assert.Equal(AttemptWriteStatus.Accepted, service.SettleReview(settlement).Status);

        var runB = service.AcquireRun(
            "AGT-1", "PROJ-1", reviewA.SourceRunAttemptId,
            "runner-b", "host-b", 60, "run-b").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                runB.AttemptId,
                runB.LastFence,
                runB.AuthorityEpoch,
                "complete-b"),
            Outcome = "done",
            ResultSha = "sha-b",
        });
        service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-b", runB.AttemptId,
            "req", "policy", [], "review-b"));

        var replay = service.SettleReview(settlement);

        Assert.Equal(AttemptWriteStatus.Superseded, replay.Status);
        Assert.Equal(reviewA.AttemptId, replay.AttemptId);
        Assert.Equal("sha-b", service.GetTaskProjection("AGT-1").CurrentReviewSubject!.ExpectedResultSha);
    }

    [Fact]
    public void Daemon_generations_cannot_reuse_one_report_key_for_different_terminal_results()
    {
        var service = NewService();
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(
            review.AttemptId,
            "reviewer",
            "review-host",
            60,
            "claim-generation-one").ReviewAttempt!;
        var write = new AttemptWriteReference(
            claimed.AttemptId,
            claimed.LastFence,
            claimed.AuthorityEpoch,
            $"review-report:{claimed.AttemptId}:{claimed.LastFence}");

        var first = service.SettleReview(new SettleReviewAttemptRequest(
            write,
            "sha-a",
            ReviewTerminalOutcome.Pass,
            Reason: "generation one completed the adopted worker"));
        var conflicting = service.SettleReview(new SettleReviewAttemptRequest(
            write,
            "sha-a",
            ReviewTerminalOutcome.ProductFailure,
            Reason: "generation two tried a different terminal payload"));

        Assert.Equal(AttemptWriteStatus.Accepted, first.Status);
        Assert.Equal(AttemptWriteStatus.Invalid, conflicting.Status);
        Assert.Contains("different terminal payload", conflicting.Message, StringComparison.Ordinal);
        var terminal = service.GetReview(review.AttemptId)!;
        Assert.Equal(ReviewTerminalOutcome.Pass, terminal.Outcome);
        Assert.Single(terminal.Reports);
    }

    [Fact]
    public void Idempotency_keys_are_scoped_by_task_and_cannot_alias_another_attempt()
    {
        var service = NewService();

        var first = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 60, "same-key");
        var second = service.AcquireRun("AGT-2", "PROJ-1", null, "runner", "host", 60, "same-key");

        Assert.Equal(AttemptWriteStatus.Accepted, first.Status);
        Assert.Equal(AttemptWriteStatus.Accepted, second.Status);
        Assert.NotEqual(first.AttemptId, second.AttemptId);
        Assert.Equal("AGT-2", second.RunAttempt!.TaskKey);

        var write = new AttemptWriteReference(
            first.AttemptId, first.RunAttempt!.LastFence, first.RunAttempt.AuthorityEpoch, "same-key");
        Assert.Equal(AttemptWriteStatus.Accepted, service.AcceptRunWrite(write).Status);
        Assert.Equal(AttemptWriteStatus.Duplicate, service.AcceptRunWrite(write).Status);
    }

    [Fact]
    public void Real_remote_completion_subject_fails_closed_when_materialized_sha_differs()
    {
        var service = NewService();
        var (_, review) = CompletedRunWithReview(service, "589c462f");
        var claimed = service.ClaimReview(review.AttemptId, "reviewer", "review-host", 60, "review-claim").ReviewAttempt!;

        var mismatch = service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "review-result"),
            "61306343", ReviewTerminalOutcome.Pass));

        Assert.Equal(AttemptWriteStatus.SubjectMismatch, mismatch.Status);
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, mismatch.ReviewAttempt!.Outcome);
        Assert.Equal("immutable-result-mismatch", mismatch.ReviewAttempt.FailureClassification);
        Assert.NotEqual(AttemptLifecycleState.Completed, mismatch.ReviewAttempt.State);
    }

    [Fact]
    public void Authority_epoch_rotation_drains_active_attempts_and_uses_the_new_epoch_for_new_claims()
    {
        var service = NewService();
        var activeRun = service.AcquireRun(
            "AGT-RUN", "PROJ-1", null, "runner-a", "host-a", 60, "run-a").RunAttempt!;
        var reviewSource = service.AcquireRun(
            "AGT-REVIEW", "PROJ-1", null, "runner-b", "host-b", 60, "review-source").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                reviewSource.AttemptId,
                reviewSource.LastFence,
                reviewSource.AuthorityEpoch,
                "review-source-complete"),
            Outcome = "done",
            ResultSha = "sha-review",
        });
        var activeReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-REVIEW",
            "PROJ-1",
            "sha-review",
            reviewSource.AttemptId,
            "requirements",
            "policy",
            [],
            "review-create")).ReviewAttempt!;
        activeReview = service.ClaimReview(
            activeReview.AttemptId,
            "reviewer-a",
            "review-host-a",
            60,
            "review-claim").ReviewAttempt!;

        var pendingSource = service.AcquireRun(
            "AGT-PENDING-REVIEW", "PROJ-1", null, "runner-c", "host-c", 60, "pending-source").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                pendingSource.AttemptId,
                pendingSource.LastFence,
                pendingSource.AuthorityEpoch,
                "pending-source-complete"),
            Outcome = "done",
            ResultSha = "sha-pending",
        });
        var pendingReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-PENDING-REVIEW",
            "PROJ-1",
            "sha-pending",
            pendingSource.AttemptId,
            "requirements",
            "policy",
            [],
            "pending-review-create")).ReviewAttempt!;

        var epoch = service.RotateAuthorityEpoch("planned credential rotation");

        Assert.Equal(activeRun.AuthorityEpoch + 1, epoch);
        Assert.Equal(activeRun.AuthorityEpoch, service.GetRun(activeRun.AttemptId)!.AuthorityEpoch);
        Assert.Equal(activeReview.AuthorityEpoch, service.GetReview(activeReview.AttemptId)!.AuthorityEpoch);
        Assert.Equal(AttemptLifecycleState.Leased, service.GetRun(activeRun.AttemptId)!.State);
        Assert.Equal(AttemptLifecycleState.Leased, service.GetReview(activeReview.AttemptId)!.State);
        var leases = new RunLeaseService(
            NullLogger<RunLeaseService>.Instance,
            service);
        Assert.Equal("Held", leases.Peek(activeRun.TaskKey).Outcome);
        Assert.True(leases.IsCurrent(
            activeRun.TaskKey,
            activeRun.Lease!.LeaseId,
            activeRun.LastFence,
            activeRun.Lease.ExecutorId));
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            service.RenewRun(
                new AttemptWriteReference(
                    activeRun.AttemptId,
                    activeRun.LastFence,
                    activeRun.AuthorityEpoch,
                    "run-renew-after-rotation"),
                "runner-a",
                60).Status);
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            service.RenewReview(
                new AttemptWriteReference(
                    activeReview.AttemptId,
                    activeReview.LastFence,
                    activeReview.AuthorityEpoch,
                    "review-renew-after-rotation"),
                "reviewer-a",
                60).Status);

        var blockedRunClaim = service.AcquireRun(
            "AGT-RUN", "PROJ-1", activeRun.AttemptId, "runner-d", "host-d", 60, "run-after-rotation");
        var blockedReviewClaim = service.ClaimReview(
            activeReview.AttemptId,
            "reviewer-b",
            "review-host-b",
            60,
            "review-claim-after-rotation");
        Assert.Equal(AttemptWriteStatus.InvalidState, blockedRunClaim.Status);
        Assert.Equal(AttemptWriteStatus.InvalidState, blockedReviewClaim.Status);

        var freshRun = service.AcquireRun(
            "AGT-FRESH", "PROJ-1", null, "runner-d", "host-d", 60, "fresh-run").RunAttempt!;
        var freshReviewClaim = service.ClaimReview(
            pendingReview.AttemptId,
            "reviewer-b",
            "review-host-b",
            60,
            "pending-review-claim").ReviewAttempt!;
        Assert.Equal(epoch, freshRun.AuthorityEpoch);
        Assert.Equal(epoch, freshReviewClaim.AuthorityEpoch);

        var completedRun = service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                activeRun.AttemptId,
                activeRun.LastFence,
                activeRun.AuthorityEpoch,
                "run-complete-after-rotation"),
            Outcome = "done",
            ResultSha = "sha-run",
        });
        var completedReview = service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(
                activeReview.AttemptId,
                activeReview.LastFence,
                activeReview.AuthorityEpoch,
                "review-complete-after-rotation"),
            "sha-review",
            ReviewTerminalOutcome.Pass));

        Assert.Equal(AttemptWriteStatus.Accepted, completedRun.Status);
        Assert.Equal(AttemptWriteStatus.Accepted, completedReview.Status);
        Assert.Equal(AttemptLifecycleState.Completed, completedRun.RunAttempt!.State);
        Assert.Equal(AttemptLifecycleState.Completed, completedReview.ReviewAttempt!.State);
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            service.ReleaseRun(
                new AttemptWriteReference(
                    activeRun.AttemptId,
                    activeRun.LastFence,
                    activeRun.AuthorityEpoch,
                    "run-release-after-rotation"),
                "runner-a").Status);
        Assert.Equal(
            AttemptWriteStatus.AuthorityEpochMismatch,
            service.AcceptRunWrite(new AttemptWriteReference(
                freshRun.AttemptId,
                freshRun.LastFence,
                activeRun.AuthorityEpoch,
                "forged-old-epoch")).Status);
    }

    [Fact]
    public void Restart_preserves_draining_run_and_review_epochs_until_the_active_attempts_settle()
    {
        var now = new DateTime(2026, 7, 31, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var draining = service.AcquireRun(
            "AGT-DRAINING", "PROJ-1", null, "runner-a", "host-a", 60, "run-a").RunAttempt!;
        var reviewSource = service.AcquireRun(
            "AGT-DRAINING-REVIEW", "PROJ-1", null, "runner-b", "host-b", 60, "review-source").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                reviewSource.AttemptId,
                reviewSource.LastFence,
                reviewSource.AuthorityEpoch,
                "review-source-complete"),
            Outcome = "done",
            ResultSha = "sha-review",
        });
        var drainingReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-DRAINING-REVIEW",
            "PROJ-1",
            "sha-review",
            reviewSource.AttemptId,
            "requirements",
            "policy",
            [],
            "review-create")).ReviewAttempt!;
        drainingReview = service.ClaimReview(
            drainingReview.AttemptId,
            "reviewer-a",
            "review-host-a",
            60,
            "review-claim").ReviewAttempt!;
        var currentEpoch = service.RotateAuthorityEpoch("planned restart");

        var restarted = NewService(() => now);

        Assert.Equal(currentEpoch, restarted.AuthorityEpoch);
        Assert.Equal(AttemptLifecycleState.Leased, restarted.GetRun(draining.AttemptId)!.State);
        Assert.Equal(AttemptLifecycleState.Leased, restarted.GetReview(drainingReview.AttemptId)!.State);
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            restarted.RenewRun(
                new AttemptWriteReference(
                    draining.AttemptId,
                    draining.LastFence,
                    draining.AuthorityEpoch,
                    "renew-after-restart"),
                "runner-a",
                60).Status);
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            restarted.SettleRun(new SettleRunAttemptRequest
            {
                Write = new AttemptWriteReference(
                    draining.AttemptId,
                    draining.LastFence,
                    draining.AuthorityEpoch,
                    "settle-after-restart"),
                Outcome = "done",
                ResultSha = "sha-drained",
            }).Status);
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            restarted.RenewReview(
                new AttemptWriteReference(
                    drainingReview.AttemptId,
                    drainingReview.LastFence,
                    drainingReview.AuthorityEpoch,
                    "review-renew-after-restart"),
                "reviewer-a",
                60).Status);
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            restarted.SettleReview(new SettleReviewAttemptRequest(
                new AttemptWriteReference(
                    drainingReview.AttemptId,
                    drainingReview.LastFence,
                    drainingReview.AuthorityEpoch,
                    "review-settle-after-restart"),
                "sha-review",
                ReviewTerminalOutcome.Pass)).Status);

        var fresh = restarted.AcquireRun(
            "AGT-FRESH", "PROJ-1", null, "runner-b", "host-b", 60, "run-b").RunAttempt!;
        Assert.Equal(currentEpoch, fresh.AuthorityEpoch);
    }

    [Fact]
    public void Expired_draining_lease_is_superseded_by_a_current_epoch_claim()
    {
        var now = new DateTime(2026, 7, 31, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var draining = service.AcquireRun(
            "AGT-DRAINING", "PROJ-1", null, "runner-a", "host-a", 30, "run-a").RunAttempt!;
        var currentEpoch = service.RotateAuthorityEpoch("planned rotation");
        now = now.AddSeconds(31);

        var replacement = service.AcquireRun(
            "AGT-DRAINING",
            "PROJ-1",
            draining.AttemptId,
            "runner-b",
            "host-b",
            30,
            "run-b").RunAttempt!;

        var superseded = service.GetRun(draining.AttemptId)!;
        Assert.Equal(currentEpoch, replacement.AuthorityEpoch);
        Assert.True(replacement.LastFence > draining.LastFence);
        Assert.Equal(AttemptLifecycleState.Superseded, superseded.State);
        Assert.Equal(
            "draining authority epoch lease expired and a new executor took authority",
            superseded.TerminalReason);
    }

    [Fact]
    public void Failed_side_effect_does_not_consume_delivery_and_attempt_cannot_write_to_another_task()
    {
        var service = NewService();
        var run = service.AcquireRun(
            "AGT-1", "PROJ-1", null, "runner-a", "host-a", 60, "run-a").RunAttempt!;
        var write = new AttemptWriteReference(
            run.AttemptId, run.LastFence, run.AuthorityEpoch, "log-batch-1");
        var calls = 0;

        Assert.Throws<IOException>(() => service.ExecuteRunWrite(
            write,
            "log",
            "AGT-1",
            () =>
            {
                calls++;
                throw new IOException("disk unavailable");
            }));

        var retried = service.ExecuteRunWrite(write, "log", "AGT-1", () => calls++);
        var duplicate = service.ExecuteRunWrite(write, "log", "AGT-1", () => calls++);
        var wrongTask = service.ExecuteRunWrite(
            write with { IdempotencyKey = "wrong-task" }, "log", "AGT-2", () => calls++);

        Assert.Equal(AttemptWriteStatus.Accepted, retried.Status);
        Assert.Equal(AttemptWriteStatus.Duplicate, duplicate.Status);
        Assert.Equal(AttemptWriteStatus.SubjectMismatch, wrongTask.Status);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Review_writes_require_complete_fenced_idempotency_identity()
    {
        var service = NewService();
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(
            review.AttemptId, "reviewer", "review-host", 60, "review-claim").ReviewAttempt!;

        var missingKey = service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(
                claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, string.Empty),
            "sha-a",
            ReviewTerminalOutcome.Pass));
        var missingFence = service.RenewReview(
            new AttemptWriteReference(
                claimed.AttemptId, 0, claimed.AuthorityEpoch, "review-renew"),
            "reviewer",
            60);

        Assert.Equal(AttemptWriteStatus.Invalid, missingKey.Status);
        Assert.Equal(AttemptWriteStatus.Invalid, missingFence.Status);
        Assert.Equal(AttemptLifecycleState.Leased, service.GetReview(claimed.AttemptId)!.State);
    }

    [Fact]
    public void Disk_full_recovery_does_not_spend_card_infrastructure_retry_budget()
    {
        var service = NewService();
        var (_, current) = CompletedRunWithReview(service, "sha-a");
        for (var number = 0; number < 4; number++)
        {
            var claimed = service.ClaimReview(current.AttemptId, "reviewer", "host", 60,
                $"claim-disk-{number}").ReviewAttempt!;
            Assert.True(service.SettleReview(new SettleReviewAttemptRequest(
                new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch,
                    $"disk-{number}"), "sha-a", ReviewTerminalOutcome.InfrastructureFailure, "DiskFull")).Accepted);
            Assert.True(service.HasReviewInfrastructureRetryBudget(claimed.AttemptId));
            Assert.True(service.ScheduleReviewInfrastructureRetry(claimed.AttemptId, "DiskFull").Accepted);
            current = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
                claimed.TaskKey, claimed.RepositoryId, claimed.Subject.ExpectedResultSha,
                claimed.SourceRunAttemptId, claimed.Subject.TaskRequirementsHash,
                claimed.Subject.ReviewPolicyHash, claimed.Subject.EvidenceDigestInputs,
                $"disk-retry-{number}", claimed.AttemptId)).ReviewAttempt!;
            service.ClearScheduledReviewInfrastructureRetry(claimed.AttemptId);
        }
        Assert.True(service.HasReviewInfrastructureRetryBudget(current.AttemptId));
    }

    [Fact]
    public void Review_infrastructure_retry_budget_allows_exactly_two_linked_retries()
    {
        var service = NewService();
        var (_, initial) = CompletedRunWithReview(service, "sha-a");
        var current = initial;

        for (var retryNumber = 1;
             retryNumber <= AttemptAuthorityService.ReviewInfrastructureRetryBudget;
             retryNumber++)
        {
            var claimed = service.ClaimReview(
                current.AttemptId,
                "reviewer",
                "review-host",
                60,
                $"claim-{retryNumber}").ReviewAttempt!;
            var settled = service.SettleReview(new SettleReviewAttemptRequest(
                new AttemptWriteReference(
                    claimed.AttemptId,
                    claimed.LastFence,
                    claimed.AuthorityEpoch,
                    $"infra-{retryNumber}"),
                "sha-a",
                ReviewTerminalOutcome.InfrastructureFailure,
                "SnapshotUnavailable"));

            Assert.True(settled.Accepted);
            Assert.True(service.HasReviewInfrastructureRetryBudget(claimed.AttemptId));
            current = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
                claimed.TaskKey,
                claimed.RepositoryId,
                claimed.Subject.ExpectedResultSha,
                claimed.SourceRunAttemptId,
                claimed.Subject.TaskRequirementsHash,
                claimed.Subject.ReviewPolicyHash,
                claimed.Subject.EvidenceDigestInputs,
                $"retry-{retryNumber}",
                claimed.AttemptId)).ReviewAttempt!;
        }

        var finalClaim = service.ClaimReview(
            current.AttemptId,
            "reviewer",
            "review-host",
            60,
            "claim-terminal").ReviewAttempt!;
        var final = service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(
                finalClaim.AttemptId,
                finalClaim.LastFence,
                finalClaim.AuthorityEpoch,
                "infra-terminal"),
            "sha-a",
            ReviewTerminalOutcome.InfrastructureFailure,
            "SnapshotUnavailable"));

        Assert.True(final.Accepted);
        Assert.False(service.HasReviewInfrastructureRetryBudget(finalClaim.AttemptId));
        Assert.Equal(
            AttemptAuthorityService.ReviewInfrastructureRetryBudget + 1,
            service.GetTaskProjection("AGT-1").ReviewAttempts.Count);
    }

    /// <summary>
    /// AGT-2841: a ReviewInfra outcome (a fake AspectTimeout here, standing in
    /// for the aspect model call that timed out on AGT-2836) must not mint its
    /// successor in the same instant as the failure report - that was the
    /// symptom (16:56, an operator had to POST /move to get a new attempt 18
    /// minutes later). Scheduling instead records a due time one backoff step
    /// in the future and leaves no successor claimable until that time passes.
    /// </summary>
    [Fact]
    public void Schedule_review_infrastructure_retry_defers_the_successor_by_one_backoff_step()
    {
        var now = new DateTime(2026, 9, 15, 16, 56, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, initial) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(
            initial.AttemptId, "reviewer", "review-host", 60, "claim-1").ReviewAttempt!;
        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "infra-1"),
            "sha-a",
            ReviewTerminalOutcome.InfrastructureFailure,
            "AspectTimeout"));

        var schedule = service.ScheduleReviewInfrastructureRetry(
            claimed.AttemptId, "AspectTimeout: one aspect model call timed out.");

        Assert.Equal(AttemptWriteStatus.Accepted, schedule.Status);
        Assert.Equal(1, schedule.RetryNumber);
        Assert.Equal(AttemptAuthorityService.ReviewInfrastructureRetryBudget, schedule.RetryBudget);
        Assert.Equal(AttemptAuthorityService.ReviewInfrastructureRetryBackoff[0], schedule.Delay);
        Assert.Equal(now.Add(AttemptAuthorityService.ReviewInfrastructureRetryBackoff[0]), schedule.DueAtUtc);
        Assert.Contains("AspectTimeout", schedule.Reason);

        // Not due yet: no successor to claim.
        Assert.Empty(service.DueReviewInfrastructureRetries());
        Assert.Equal(AttemptWriteStatus.NotFound, service.ClaimNextReview("r", "h", "i", 60).Status);

        // A few seconds short of the backoff: still not due.
        now = now.Add(AttemptAuthorityService.ReviewInfrastructureRetryBackoff[0]).AddSeconds(-1);
        Assert.Empty(service.DueReviewInfrastructureRetries());

        // Past the backoff: due, and only now does a successor exist to claim.
        now = now.AddSeconds(2);
        var due = Assert.Single(service.DueReviewInfrastructureRetries());
        Assert.Equal(claimed.AttemptId, due.AttemptId);
        Assert.Equal(1, due.RetryNumber);
        Assert.Equal("AGT-1", due.TaskKey);

        var successor = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            claimed.TaskKey, claimed.RepositoryId, claimed.Subject.ExpectedResultSha,
            claimed.SourceRunAttemptId, claimed.Subject.TaskRequirementsHash,
            claimed.Subject.ReviewPolicyHash, claimed.Subject.EvidenceDigestInputs,
            "review-infra-retry:" + claimed.AttemptId, claimed.AttemptId)).ReviewAttempt!;
        service.ClearScheduledReviewInfrastructureRetry(claimed.AttemptId);

        Assert.Equal(AttemptLifecycleState.Pending, successor.State);
        Assert.Equal(claimed.AttemptId, successor.SourceReviewAttemptId);
        // The failed attempt's own schedule is gone; it never surfaces again.
        Assert.Empty(service.DueReviewInfrastructureRetries());
    }

    /// <summary>
    /// The three configured backoff steps (1, 3, 9 minutes) apply to
    /// successive retries in one chain, and no fourth retry is ever scheduled -
    /// the fourth ReviewInfra outcome must park the card instead (verified at
    /// the endpoint level by
    /// <c>Monolith_v1_review_plane_exhausts_three_infrastructure_retries_to_escalated</c>).
    /// </summary>
    [Fact]
    public void Schedule_review_infrastructure_retry_uses_widening_backoff_and_stops_at_the_cap()
    {
        var now = new DateTime(2026, 9, 15, 12, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, initial) = CompletedRunWithReview(service, "sha-a");
        var current = initial;

        for (var retryNumber = 1;
             retryNumber <= AttemptAuthorityService.ReviewInfrastructureRetryBudget;
             retryNumber++)
        {
            var claimed = service.ClaimReview(
                current.AttemptId, "reviewer", "review-host", 60, $"claim-{retryNumber}").ReviewAttempt!;
            service.SettleReview(new SettleReviewAttemptRequest(
                new AttemptWriteReference(
                    claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, $"infra-{retryNumber}"),
                "sha-a",
                ReviewTerminalOutcome.InfrastructureFailure,
                "AspectTimeout"));

            var schedule = service.ScheduleReviewInfrastructureRetry(claimed.AttemptId, "AspectTimeout");
            Assert.Equal(AttemptWriteStatus.Accepted, schedule.Status);
            Assert.Equal(retryNumber, schedule.RetryNumber);
            Assert.Equal(
                AttemptAuthorityService.ReviewInfrastructureRetryBackoff[retryNumber - 1],
                schedule.Delay);

            now = schedule.DueAtUtc!.Value.AddSeconds(1);
            var due = Assert.Single(service.DueReviewInfrastructureRetries());
            current = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
                claimed.TaskKey, claimed.RepositoryId, claimed.Subject.ExpectedResultSha,
                claimed.SourceRunAttemptId, claimed.Subject.TaskRequirementsHash,
                claimed.Subject.ReviewPolicyHash, claimed.Subject.EvidenceDigestInputs,
                $"retry-{retryNumber}", claimed.AttemptId)).ReviewAttempt!;
            service.ClearScheduledReviewInfrastructureRetry(due.AttemptId);
        }

        var finalClaim = service.ClaimReview(
            current.AttemptId, "reviewer", "review-host", 60, "claim-terminal").ReviewAttempt!;
        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(
                finalClaim.AttemptId, finalClaim.LastFence, finalClaim.AuthorityEpoch, "infra-terminal"),
            "sha-a",
            ReviewTerminalOutcome.InfrastructureFailure,
            "AspectTimeout"));

        // Budget is spent: no fourth retry can be scheduled.
        var exhausted = service.ScheduleReviewInfrastructureRetry(finalClaim.AttemptId, "AspectTimeout");
        Assert.Equal(AttemptWriteStatus.InvalidState, exhausted.Status);
        Assert.False(exhausted.Accepted);
        Assert.Empty(service.DueReviewInfrastructureRetries());
    }

    [Fact]
    public void Legacy_review_subject_without_result_envelope_is_terminalized_once()
    {
        var now = new DateTime(2026, 7, 25, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, legacy) = CompletedRunWithReview(service, "sha-a");

        // A fresh envelope-less subject is inside the terminalization grace (the
        // completion ingest may still be in flight); only one that stayed
        // envelope-less past it is evidence of a pre-plane completion.
        Assert.Empty(service.TerminalizeLegacyReviewSubjectsWithoutResultEnvelope());
        now = now.AddMinutes(16);

        var first = Assert.Single(
            service.TerminalizeLegacyReviewSubjectsWithoutResultEnvelope());
        var terminalAt = first.TerminalAt;
        now = now.AddMinutes(5);
        var second = Assert.Single(
            service.TerminalizeLegacyReviewSubjectsWithoutResultEnvelope());

        Assert.Equal(legacy.AttemptId, first.AttemptId);
        Assert.Equal(AttemptLifecycleState.Failed, first.State);
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, first.Outcome);
        Assert.Equal("SnapshotUnavailable", first.FailureClassification);
        Assert.Equal(
            AttemptAuthorityService.UnmaterializableReviewSubjectReason,
            first.TerminalReason);
        Assert.Equal(terminalAt, second.TerminalAt);
        Assert.DoesNotContain(
            service.GetTaskProjection("AGT-1").ReviewAttempts,
            attempt => attempt.State == AttemptLifecycleState.Pending);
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

    [Fact]
    public void Startup_migration_archives_terminal_history_beyond_count_and_keeps_current_and_nonterminal_records()
    {
        var now = new DateTime(2026, 7, 1, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now, terminalRetentionCount: 1);
        var oldRun = service.AcquireRun(
            "AGT-1", "PROJ-1", null, "runner-a", "host-a", 60, "old-run-create").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                oldRun.AttemptId,
                oldRun.LastFence,
                oldRun.AuthorityEpoch,
                "old-run-settle"),
            Outcome = "done",
            ResultSha = "sha-old",
        });
        var oldReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1",
            "PROJ-1",
            "sha-old",
            oldRun.AttemptId,
            "req",
            "policy",
            [],
            "old-review-create")).ReviewAttempt!;
        var oldClaim = service.ClaimReview(
            oldReview.AttemptId,
            "reviewer",
            "review-host",
            60,
            "old-review-claim").ReviewAttempt!;
        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(
                oldClaim.AttemptId,
                oldClaim.LastFence,
                oldClaim.AuthorityEpoch,
                "old-review-settle"),
            "sha-old",
            ReviewTerminalOutcome.InfrastructureFailure,
            "SnapshotUnavailable"));

        now = now.AddMinutes(1);
        var currentRun = service.AcquireRun(
            "AGT-1",
            "PROJ-1",
            oldRun.AttemptId,
            "runner-b",
            "host-b",
            60,
            "current-run-create").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                currentRun.AttemptId,
                currentRun.LastFence,
                currentRun.AuthorityEpoch,
                "current-run-settle"),
            Outcome = "done",
            ResultSha = "sha-current",
        });
        var currentReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1",
            "PROJ-1",
            "sha-current",
            currentRun.AttemptId,
            "req",
            "policy",
            [],
            "current-review-create")).ReviewAttempt!;
        var nonterminalRun = service.AcquireRun(
            "AGT-2",
            "PROJ-1",
            null,
            "runner-c",
            "host-c",
            60,
            "nonterminal-run-create").RunAttempt!;

        var livePath = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        var legacyJson = JsonNode.Parse(File.ReadAllText(livePath))!.AsObject();
        legacyJson["schemaVersion"] = 3;
        File.WriteAllText(livePath, legacyJson.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
        }));

        now = now.AddHours(1);
        var legacyLiveJson = File.ReadAllText(livePath);
        var failingWriter = new ControllableAtomicJsonFileWriter
        {
            ShouldFail = (path, _) => string.Equals(
                path,
                livePath,
                StringComparison.OrdinalIgnoreCase),
        };
        Assert.Throws<IOException>(() => NewService(() => now, failingWriter, terminalRetentionCount: 1));
        Assert.Equal(legacyLiveJson, File.ReadAllText(livePath));

        var restarted = NewService(() => now, terminalRetentionCount: 1);
        var archivePath = Assert.Single(
            Directory.GetFiles(
                Path.GetDirectoryName(livePath)!,
                "attempt-authority.archive-*.json"));
        using var liveDocument = JsonDocument.Parse(File.ReadAllText(livePath));
        using var archiveDocument = JsonDocument.Parse(File.ReadAllText(archivePath));

        var liveRunIds = liveDocument.RootElement
            .GetProperty("runAttempts")
            .EnumerateArray()
            .Select(record => record.GetProperty("attemptId").GetString())
            .ToList();
        var liveReviewIds = liveDocument.RootElement
            .GetProperty("reviewAttempts")
            .EnumerateArray()
            .Select(record => record.GetProperty("attemptId").GetString())
            .ToList();
        var archivedRun = Assert.Single(
            archiveDocument.RootElement.GetProperty("runAttempts").EnumerateArray());
        var archivedReview = Assert.Single(
            archiveDocument.RootElement.GetProperty("reviewAttempts").EnumerateArray());

        Assert.DoesNotContain(oldRun.AttemptId, liveRunIds);
        Assert.DoesNotContain(oldReview.AttemptId, liveReviewIds);
        Assert.Contains(currentRun.AttemptId, liveRunIds);
        Assert.Contains(nonterminalRun.AttemptId, liveRunIds);
        Assert.Contains(currentReview.AttemptId, liveReviewIds);
        Assert.Equal(oldRun.AttemptId, archivedRun.GetProperty("attemptId").GetString());
        Assert.Equal(oldReview.AttemptId, archivedReview.GetProperty("attemptId").GetString());
        Assert.Contains(
            "settle:old-run-settle",
            archivedRun.GetProperty("idempotencyKeys").EnumerateArray().Select(key => key.GetString()));
        Assert.Contains(
            "settle:old-review-settle",
            archivedReview.GetProperty("idempotencyKeys").EnumerateArray().Select(key => key.GetString()));

        var liveProjection = restarted.GetTaskProjection("AGT-1");
        var historicalProjection = restarted.GetTaskProjection("AGT-1", includeArchived: true);
        Assert.Single(liveProjection.RunAttempts);
        Assert.Single(liveProjection.ReviewAttempts);
        Assert.Equal(2, historicalProjection.RunAttempts.Count);
        Assert.Equal(2, historicalProjection.ReviewAttempts.Count);
        Assert.Equal(oldRun.AttemptId, restarted.GetRun(oldRun.AttemptId)!.AttemptId);
        Assert.Equal(oldReview.AttemptId, restarted.GetReview(oldReview.AttemptId)!.AttemptId);

        var liveAfterMigration = File.ReadAllText(livePath);
        var archiveAfterMigration = File.ReadAllText(archivePath);
        _ = NewService(() => now.AddHours(1), terminalRetentionCount: 1);
        Assert.Equal(liveAfterMigration, File.ReadAllText(livePath));
        Assert.Equal(archiveAfterMigration, File.ReadAllText(archivePath));

        var sameDayWriter = new ControllableAtomicJsonFileWriter();
        var sameDayService = NewService(() => now.AddHours(2), sameDayWriter, terminalRetentionCount: 1);
        sameDayService.AcquireRun(
            "AGT-3",
            "PROJ-1",
            null,
            "runner-d",
            "host-d",
            60,
            "same-day-run-create");
        Assert.Equal(0, sameDayWriter.WritesFor(archivePath));
        Assert.Equal(1, sameDayWriter.WritesFor(livePath));
    }

    [Fact]
    public void Startup_migration_shrinks_representative_young_terminal_snapshot()
    {
        // Atomic writes remain; this test measures snapshot/journal shape, not power-loss durability.
        AgentStudio.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
        const int runCount = 273;
        const int reviewCount = 11_700;
        const int retentionCount = 2_000;
        var now = new DateTime(2026, 7, 28, 2, 0, 0, DateTimeKind.Utc);
        var padding = new string('x', 1_400);
        var runs = Enumerable.Range(0, runCount)
            .Select(index => new
            {
                attemptId = $"run-{index:D5}",
                taskKey = $"AGT-{index:D5}",
                repositoryId = "PROJ-002",
                state = AttemptLifecycleState.Completed,
                lastFence = 1,
                authorityEpoch = 1,
                createdAt = now.AddHours(-2).AddTicks(index),
                terminalAt = now.AddHours(-1).AddTicks(index),
                terminalOutcome = "done",
                idempotencyKeys = new[] { $"acquire:run-create-{index}", $"settle:run-settle-{index}" },
            })
            .ToList();
        var reviews = Enumerable.Range(0, reviewCount)
            .Select(index => new
            {
                attemptId = $"review-{index:D5}",
                taskKey = $"AGT-{index % runCount:D5}",
                repositoryId = "PROJ-002",
                sourceRunAttemptId = $"run-{index % runCount:D5}",
                state = AttemptLifecycleState.Failed,
                lastFence = 2,
                authorityEpoch = 1,
                createdAt = now.AddMinutes(-30).AddTicks(index),
                terminalAt = now.AddMinutes(-20).AddTicks(index),
                outcome = ReviewTerminalOutcome.InfrastructureFailure,
                failureClassification = "SnapshotUnavailable",
                terminalReason = padding,
                idempotencyKeys = new[] { $"create:review-create-{index}", $"settle:review-settle-{index}" },
                reports = new[]
                {
                    new
                    {
                        idempotencyKey = $"review-settle-{index}",
                        fence = 2,
                        authorityEpoch = 1,
                        materializedResultSha = "0123456789abcdef",
                        outcome = ReviewTerminalOutcome.InfrastructureFailure,
                        failureClassification = "SnapshotUnavailable",
                        reason = padding,
                        authorityStatus = AttemptWriteStatus.Accepted,
                        receivedAt = now.AddMinutes(-20).AddTicks(index),
                    },
                },
            })
            .ToList();
        var livePath = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(livePath)!);
        File.WriteAllText(
            livePath,
            JsonSerializer.Serialize(
                new
                {
                    schemaVersion = 3,
                    authorityEpoch = 1,
                    runAttempts = runs,
                    reviewAttempts = reviews,
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        var beforeBytes = new FileInfo(livePath).Length;

        _ = NewService(() => now, terminalRetentionCount: retentionCount);

        var afterBytes = new FileInfo(livePath).Length;
        var archivePath = Assert.Single(
            Directory.GetFiles(
                Path.GetDirectoryName(livePath)!,
                "attempt-authority.archive-*.json"));
        using var liveDocument = JsonDocument.Parse(File.ReadAllText(livePath));
        using var archiveDocument = JsonDocument.Parse(File.ReadAllText(archivePath));
        var liveReviews = liveDocument.RootElement.GetProperty("reviewAttempts").EnumerateArray().ToList();
        var archivedReviews = archiveDocument.RootElement.GetProperty("reviewAttempts").EnumerateArray().ToList();

        Assert.Equal(runCount, liveDocument.RootElement.GetProperty("runAttempts").GetArrayLength());
        Assert.Equal(retentionCount, liveReviews.Count);
        Assert.Equal(reviewCount - retentionCount, archivedReviews.Count);
        Assert.True(afterBytes < beforeBytes / 4, $"Expected at least a 75% reduction, got {beforeBytes} -> {afterBytes} bytes.");
        Assert.Contains(
            "settle:review-settle-0",
            archivedReviews[0].GetProperty("idempotencyKeys").EnumerateArray().Select(key => key.GetString()));
        Console.WriteLine(
            $"Representative attempt-authority live size: {beforeBytes} -> {afterBytes} bytes; "
            + $"reviews: {reviewCount} -> {liveReviews.Count}; archived: {archivedReviews.Count}.");

        _ = NewService(() => now, terminalRetentionCount: AttemptAuthorityService.DefaultTerminalRetentionCount);
        var boundedBytes = new FileInfo(livePath).Length;
        Assert.True(boundedBytes < 10_000_000,
            $"Expected the default hot snapshot below 10 MB, got {boundedBytes} bytes.");
        Console.WriteLine($"Default hot snapshot: {beforeBytes} -> {boundedBytes} bytes.");
    }

    [Fact]
    public void Startup_and_live_projection_do_not_load_archives()
    {
        var service = NewService();
        var run = service.AcquireRun(
            "AGT-1",
            "PROJ-1",
            null,
            "runner",
            "host",
            60,
            "run-create").RunAttempt!;
        var livePath = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        var archivePath = Path.Combine(
            Path.GetDirectoryName(livePath)!,
            "attempt-authority.archive-2026-07-01.json");
        File.WriteAllText(archivePath, "{ invalid archive");

        var restarted = NewService();
        var liveProjection = restarted.GetTaskProjection("AGT-1");

        Assert.Equal(run.AttemptId, liveProjection.CurrentRunAttempt!.AttemptId);
        Assert.Null(restarted.GetRun("run-archived"));
        Assert.Null(restarted.GetReview("review-archived"));
        Assert.Equal(run.AttemptId,
            restarted.GetTaskProjection("AGT-1", includeArchived: true).CurrentRunAttempt!.AttemptId);
    }

    [Fact]
    public void Settlement_compaction_quarantines_a_damaged_hourly_shard_and_never_loads_older_archives()
    {
        var now = new DateTime(2026, 7, 28, 3, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now, terminalRetentionCount: 1);
        var first = service.AcquireRun(
            "AGT-1",
            "PROJ-1",
            null,
            "runner-a",
            "host-a",
            60,
            "first-run-create").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                first.AttemptId,
                first.LastFence,
                first.AuthorityEpoch,
                "first-run-settle"),
            Outcome = "done",
            ResultSha = "sha-first",
        });

        now = now.AddMinutes(1);
        var second = service.AcquireRun(
            "AGT-1",
            "PROJ-1",
            first.AttemptId,
            "runner-b",
            "host-b",
            60,
            "second-run-create").RunAttempt!;
        var livePath = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        var metadata = Path.GetDirectoryName(livePath)!;
        var legacyDailyPath = Path.Combine(metadata, "attempt-authority.archive-2026-07-28.json");
        File.WriteAllText(legacyDailyPath, "{ older archive");
        var archivePath = Path.Combine(metadata, "attempt-authority.archive-2026-07-28-03.json");
        File.WriteAllText(archivePath, "{ interrupted archive");

        var settled = service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                second.AttemptId,
                second.LastFence,
                second.AuthorityEpoch,
                "second-run-settle"),
            Outcome = "done",
            ResultSha = "sha-second",
        });

        Assert.Equal(AttemptWriteStatus.Accepted, settled.Status);
        Assert.Equal(first.AttemptId, service.GetRun(first.AttemptId)!.AttemptId);
        Assert.Equal(second.AttemptId, service.GetRun(second.AttemptId)!.AttemptId);
        Assert.Equal("{ older archive", File.ReadAllText(legacyDailyPath));
        Assert.Equal(
            "{ interrupted archive",
            File.ReadAllText(Assert.Single(Directory.GetFiles(
                metadata, "attempt-authority.archive-2026-07-28-03.json.corrupt-*"))));
        using var archiveDocument = JsonDocument.Parse(File.ReadAllText(archivePath));
        var archivedRun = Assert.Single(
            archiveDocument.RootElement.GetProperty("runAttempts").EnumerateArray());
        Assert.Equal(first.AttemptId, archivedRun.GetProperty("attemptId").GetString());
        Assert.Contains(
            "settle:first-run-settle",
            archivedRun.GetProperty("idempotencyKeys").EnumerateArray().Select(key => key.GetString()));
    }

    [Fact]
    public void Routine_compaction_batches_archived_attempts_into_one_shard_per_hour()
    {
        var now = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now, terminalRetentionCount: 1);
        var metadata = Path.Combine(_root, ".metadata");
        string[] Shards() => Directory.GetFiles(metadata, "attempt-authority.archive-*.json")
            .Select(path => Path.GetFileName(path)!)
            .Order(StringComparer.Ordinal)
            .ToArray();
        string[] ArchivedRunIds(string shard)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(metadata, shard)));
            return document.RootElement.GetProperty("runAttempts").EnumerateArray()
                .Select(run => run.GetProperty("attemptId").GetString()!)
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
        string SettledRun(string taskKey, string? previousAttemptId)
        {
            now = now.AddMinutes(1);
            var run = service.AcquireRun(
                taskKey, "PROJ-1", previousAttemptId, "runner", "host", 300, $"{taskKey}-{now:HHmm}-create").RunAttempt!;
            now = now.AddMinutes(1);
            Assert.Equal(AttemptWriteStatus.Accepted, service.SettleRun(new SettleRunAttemptRequest
            {
                Write = new AttemptWriteReference(
                    run.AttemptId, run.LastFence, run.AuthorityEpoch, $"{taskKey}-{now:HHmm}-settle"),
                Outcome = "done",
                ResultSha = "sha-" + taskKey,
            }).Status);
            return run.AttemptId;
        }
        // A second run of the same card turns the first into unprotected
        // terminal history that compaction may archive.
        string SupersededRun(string taskKey)
        {
            var superseded = SettledRun(taskKey, null);
            SettledRun(taskKey, superseded);
            return superseded;
        }

        var first = SupersededRun("AGT-1");
        Assert.Equal(["attempt-authority.archive-2026-07-28-10.json"], Shards());

        // Inside the hour a single archivable attempt waits in the hot store.
        var deferred = SupersededRun("AGT-2");
        Assert.NotNull(service.GetRun(deferred));
        Assert.Equal([first], ArchivedRunIds("attempt-authority.archive-2026-07-28-10.json"));

        // More than one retention window of archivable attempts compacts early
        // and merges into the same hourly shard instead of a new file.
        var burst = SupersededRun("AGT-3");
        Assert.Equal(deferred, service.GetRun(deferred)!.AttemptId);
        Assert.Equal(["attempt-authority.archive-2026-07-28-10.json"], Shards());
        Assert.Equal(
            new[] { first, deferred, burst }.Order(StringComparer.Ordinal),
            ArchivedRunIds("attempt-authority.archive-2026-07-28-10.json"));

        now = now.AddHours(1);
        var nextHour = SupersededRun("AGT-4");
        Assert.Equal(
            ["attempt-authority.archive-2026-07-28-10.json", "attempt-authority.archive-2026-07-28-11.json"],
            Shards());
        Assert.Equal([nextHour], ArchivedRunIds("attempt-authority.archive-2026-07-28-11.json"));
        Assert.Single(service.GetTaskProjection("AGT-2").RunAttempts);
        Assert.Equal(2, service.GetTaskProjection("AGT-2", includeArchived: true).RunAttempts.Count);
        Assert.Equal(2, NewService(() => now, terminalRetentionCount: 1)
            .GetTaskProjection("AGT-2", includeArchived: true).RunAttempts.Count);
    }

    [Fact]
    public void History_reads_load_only_the_shards_of_the_task_and_delivery_refs_come_from_the_index()
    {
        var now = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);
        var metadata = Path.Combine(_root, ".metadata");
        Directory.CreateDirectory(metadata);
        var shaA = new string('a', 40);
        var shaB = new string('b', 40);
        string Shard(string hour, string taskKey, string sha)
        {
            var path = Path.Combine(metadata, $"attempt-authority.archive-2026-07-28-{hour}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                archivedAt = now,
                runAttempts = new[]
                {
                    new
                    {
                        attemptId = "run-" + taskKey,
                        taskKey,
                        repositoryId = "PROJ-1",
                        state = AttemptLifecycleState.Completed,
                        createdAt = now.AddHours(-30),
                        terminalAt = now.AddHours(-29),
                        resultEnvelope = new
                        {
                            repositoryId = "PROJ-1",
                            sourceRunAttemptId = "run-" + taskKey,
                            baseSha = sha,
                            resultSha = sha,
                            immutableRemoteRef = $"refs/heads/agent-studio/results/run-{taskKey}/fence-1/{sha}",
                            artifactManifestDigest = "manifest",
                        },
                    },
                },
                reviewAttempts = Array.Empty<object>(),
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            return path;
        }
        var shardA = Shard("08", "AGT-A", shaA);
        var shardB = Shard("09", "AGT-B", shaB);
        var service = NewService(() => now);

        Assert.Single(service.GetTaskProjection("AGT-A", includeArchived: true).RunAttempts);
        File.WriteAllText(shardB, "{ damaged after indexing");

        Assert.Single(service.GetTaskProjection("AGT-A", includeArchived: true).RunAttempts);
        Assert.Throws<InvalidDataException>(() => service.GetTaskProjection("AGT-B", includeArchived: true));
        File.WriteAllText(shardA, "{ damaged after indexing");
        var refs = service.GetIndexedDeliveryRefs(["AGT-A", "AGT-B"], includeArchived: true);
        Assert.Equal(
            [shaA, shaB],
            refs.Select(item => item.ResultSha).Order(StringComparer.Ordinal));
        Assert.Empty(service.GetIndexedDeliveryRefs(["AGT-A", "AGT-B"], includeArchived: false));
    }

    private (RunAttemptDto Run, ReviewAttemptDto Review) CompletedRunWithReview(AttemptAuthorityService service, string sha)
    {
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 60, "run-create").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId,
                run.LastFence,
                run.AuthorityEpoch,
                "run-complete"),
            Outcome = "done",
            ResultSha = sha,
        });
        var review = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", sha, run.AttemptId, "req", "policy", [], "review-create")).ReviewAttempt!;
        return (service.GetRun(run.AttemptId)!, review);
    }

    /// <summary>
    /// AGT-2762: a stale leased attempt at the queue head used to make
    /// ClaimNextReview answer LeaseExpired to the poller, which looped the
    /// daemon into a full re-registration instead of claiming the next
    /// queued task. It must instead requeue the stale attempt as a successor
    /// (linked, plan-less, classification LeaseExpired) and hand out the next
    /// claimable attempt in the same call.
    /// </summary>
    [Fact]
    public void ClaimNextReview_requeues_a_stale_lease_at_the_queue_head_and_hands_out_the_next_claimable_attempt()
    {
        var now = new DateTime(2026, 9, 8, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);

        var staleSource = service.AcquireRun(
            "AGT-STALE", "PROJ-1", null, "runner-a", "host-a", 60, "stale-run").RunAttempt!;
        SettleRunWithEnvelope(service, staleSource, new string('a', 40), "stale-run-complete");
        var staleReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-STALE", "PROJ-1", new string('a', 40), staleSource.AttemptId,
            "requirements", "policy", [], "stale-review-create")).ReviewAttempt!;
        staleReview = service.ClaimReview(
            staleReview.AttemptId, "reviewer-a", "review-host-a", 60, "stale-claim").ReviewAttempt!;

        now = now.AddSeconds(5);
        var freshSource = service.AcquireRun(
            "AGT-FRESH", "PROJ-1", null, "runner-b", "host-b", 60, "fresh-run").RunAttempt!;
        SettleRunWithEnvelope(service, freshSource, new string('b', 40), "fresh-run-complete");
        var freshReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-FRESH", "PROJ-1", new string('b', 40), freshSource.AttemptId,
            "requirements", "policy", [], "fresh-review-create")).ReviewAttempt!;

        // The stale lease expires; the fresh attempt is still unleased and
        // queued behind it (older CreatedAt).
        now = now.AddMinutes(2);

        var claimed = service.ClaimNextReview("reviewer-b", "review-host-b", "instance-b", 60);

        Assert.Equal(AttemptWriteStatus.Accepted, claimed.Status);
        Assert.Equal(freshReview.AttemptId, claimed.ReviewAttempt!.AttemptId);

        var requeued = service.GetReview(staleReview.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Failed, requeued.State);
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, requeued.Outcome);
        Assert.Equal("LeaseExpired", requeued.FailureClassification);

        var projection = service.GetTaskProjection("AGT-STALE");
        var successor = projection.CurrentReviewAttempt!;
        Assert.NotEqual(staleReview.AttemptId, successor.AttemptId);
        Assert.Equal(AttemptLifecycleState.Pending, successor.State);
        Assert.Null(successor.Subject.Plan);
    }

    [Fact]
    public async Task ClaimNextReview_bounds_renewed_worker_losses_across_restart_and_concurrent_polls()
    {
        var now = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (run, initial) = CreateReviewForLeaseRecovery(service);

        AttemptWriteResult Poll(string instance) =>
            service.ClaimNextReview("reviewer", "review-host", instance, 60);
        AttemptWriteReference Write(ReviewAttemptDto attempt, string key) =>
            new(attempt.AttemptId, attempt.LastFence, attempt.AuthorityEpoch, key);
        ReviewAttemptDto LoseWorker(ReviewAttemptDto attempt)
        {
            now = now.AddSeconds(30);
            var renewed = service.RenewReview(Write(attempt, "heartbeat"), "reviewer", 60);
            Assert.Equal(AttemptWriteStatus.Accepted, renewed.Status);
            now = now.AddSeconds(61);
            return renewed.ReviewAttempt!;
        }

        var initialLease = LoseWorker(Poll("first").ReviewAttempt!);
        Assert.Equal(initial.AttemptId, initialLease.AttemptId);
        var firstClaims = await Task.WhenAll(Task.Run(() => Poll("second")), Task.Run(() => Poll("other")));
        var firstSuccessor = Assert.Single(firstClaims.Where(claim => claim.Accepted)).ReviewAttempt!;
        Assert.Equal(initial.AttemptId, firstSuccessor.SourceReviewAttemptId);
        Assert.Equal(initial.Subject.SubjectId, firstSuccessor.Subject.SubjectId);
        Assert.Null(firstSuccessor.Subject.Plan);

        var firstSuccessorLease = LoseWorker(firstSuccessor);
        Assert.Equal(AttemptWriteStatus.NotFound, Poll("early").Status);
        var delayed = service.GetTaskProjection(initial.TaskKey).CurrentReviewAttempt!;
        Assert.Equal(firstSuccessor.AttemptId, delayed.SourceReviewAttemptId);
        Assert.Equal(AttemptLifecycleState.Pending, delayed.State);

        service = NewService(() => now);
        Assert.Equal(AttemptWriteStatus.NotFound, Poll("early-after-restart").Status);
        Assert.Equal(AttemptWriteStatus.InvalidState,
            service.ClaimReview(delayed.AttemptId, "reviewer", "review-host", 60, "direct-claim").Status);
        var due = now + AttemptAuthorityService.ReviewInfrastructureRetryBackoff[1];
        var backoff = service.ReadBoardReviewActivity()[initial.TaskKey].LeaseExpiryRecovery!;
        Assert.Equal(due, backoff.NextEligibleAt);
        Assert.Equal(firstSuccessorLease.Lease!.LastHeartbeat, backoff.LastHeartbeatAt);
        Assert.Equal("review authority", backoff.Owner);
        Assert.Null(service.ReadReviewQueue()[initial.TaskKey].Position);
        now = due;
        var laterClaims = await Task.WhenAll(Task.Run(() => Poll("last")), Task.Run(() => Poll("other")));
        var last = Assert.Single(laterClaims.Where(claim => claim.Accepted)).ReviewAttempt!;
        Assert.Equal(delayed.AttemptId, last.AttemptId);

        var lost = LoseWorker(last);
        Assert.Equal(AttemptWriteStatus.NotFound, Poll("over-budget").Status);
        service = NewService(() => now);
        Assert.Equal(AttemptWriteStatus.NotFound, Poll("over-budget-after-restart").Status);
        Assert.Equal(AttemptWriteStatus.InvalidState, service.SettleReview(new SettleReviewAttemptRequest(
            Write(lost, "late"), initial.Subject.ExpectedResultSha, ReviewTerminalOutcome.Pass)).Status);
        Assert.Equal(AttemptWriteStatus.Superseded, service.SettleReview(new SettleReviewAttemptRequest(
            Write(initialLease, "late"), initial.Subject.ExpectedResultSha, ReviewTerminalOutcome.Pass)).Status);
        Assert.Equal(AttemptWriteStatus.InvalidState,
            service.ScheduleReviewInfrastructureRetry(last.AttemptId, "retry").Status);
        Assert.Equal(AttemptWriteStatus.InvalidState, service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            initial.TaskKey, initial.RepositoryId, initial.Subject.ExpectedResultSha, run.AttemptId,
            "updated-requirements", "policy", [], "recreate")).Status);
        var projection = service.GetTaskProjection(initial.TaskKey, includeArchived: true);
        Assert.Equal(last.AttemptId, projection.CurrentReviewAttempt!.AttemptId);
        Assert.Equal(3, projection.ReviewAttempts.Count);
        var held = projection.CurrentReviewAttempt.LeaseExpiryRecovery!;
        Assert.Equal("reviewer", held.ExecutorId);
        Assert.Equal("review-host", held.HostId);
        Assert.Equal(lost.Lease!.LastHeartbeat, held.LastHeartbeatAt);
        Assert.Equal(new[] { initial.AttemptId, firstSuccessor.AttemptId, last.AttemptId }, held.AttemptChain.ToArray());
        Assert.Equal("operator", held.Owner);
        Assert.Null(held.NextEligibleAt);
        var boardReview = service.ReadBoardReviewActivity()[initial.TaskKey];
        var cardQueue = TaskLiveStatusProjection.ReviewQueueFor(true, boardReview, null, null, null, now)!;
        Assert.Equal(TaskLiveQueueStates.Stalled, cardQueue.State);
        Assert.Contains("Last successful heartbeat at", cardQueue.Reason);
        Assert.Contains("Owner is operator", cardQueue.Reason);
        Assert.Contains(firstSuccessor.AttemptId, cardQueue.Reason);

        var replacementRun = service.AcquireRun(run.TaskKey, run.RepositoryId,
            run.AttemptId, "runner", "coding-host", 60, "replacement-run").RunAttempt!;
        SettleRunWithEnvelope(service, replacementRun, initial.Subject.ExpectedResultSha, "replacement-settle");
        var replacement = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            run.TaskKey, run.RepositoryId, initial.Subject.ExpectedResultSha, replacementRun.AttemptId,
            "requirements", "policy", [], "replacement-review")).ReviewAttempt!;
        Assert.Null(replacement.LeaseExpiryRecovery);
        Assert.Equal(replacement.AttemptId, Poll("replacement").AttemptId);
    }

    [Fact]
    public void ClaimNextReview_failed_recovery_write_keeps_old_lease_until_retry_commits()
    {
        var now = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        var writer = new BoardSnapshotWriter();
        var service = NewService(() => now, writer: writer);
        var (_, initial) = CreateReviewForLeaseRecovery(service);
        Assert.Equal(initial.AttemptId,
            service.ClaimNextReview("reviewer", "review-host", "first", 60).AttemptId);
        now = now.AddSeconds(61);
        writer.Fail = true;

        Assert.Throws<IOException>(() =>
            service.ClaimNextReview("reviewer", "review-host", "recovery", 60));
        Assert.Equal(AttemptLifecycleState.Leased, service.GetReview(initial.AttemptId)!.State);
        Assert.Null(service.ReadBoardReviewActivity()[initial.TaskKey].LeaseExpiryRecovery);

        writer.Fail = false;
        service = NewService(() => now, writer: writer);
        var successor = service.ClaimNextReview("reviewer", "review-host", "recovery", 60).ReviewAttempt!;
        Assert.Equal(initial.AttemptId, successor.SourceReviewAttemptId);
        Assert.Equal(2, service.GetTaskProjection(initial.TaskKey).ReviewAttempts.Count);
    }

    [Fact]
    public void ClaimNextReview_deferred_reservation_does_not_spend_recovery_budget()
    {
        var now = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, initial) = CreateReviewForLeaseRecovery(service);
        for (var index = 0; index < 4; index++)
        {
            var reserved = service.ClaimNextReview("reviewer", "review-host", "instance", 60);
            Assert.Equal(initial.AttemptId, reserved.ReviewAttempt!.AttemptId);
            Assert.True(service.DeferReviewClaim(initial.AttemptId, "reviewer", "instance"));
            now = now.AddMinutes(2);
        }

        service = NewService(() => now);
        Assert.Equal(initial.AttemptId,
            service.ClaimNextReview("reviewer", "review-host", "instance", 60).AttemptId);
        now = now.AddMinutes(2);
        var successor = service.ClaimNextReview("reviewer", "review-host", "replacement", 60).ReviewAttempt!;
        Assert.Equal(initial.AttemptId, successor.SourceReviewAttemptId);
        Assert.Null(successor.LeaseExpiryRecovery!.LastHeartbeatAt);
        Assert.Equal(1, successor.LeaseExpiryRecovery.RetrySlotsSpent);
        Assert.Equal(AttemptWriteStatus.Accepted, service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(successor.AttemptId, successor.LastFence, successor.AuthorityEpoch, "pass"),
            initial.Subject.ExpectedResultSha, ReviewTerminalOutcome.Pass)).Status);
        Assert.Equal(2, service.GetTaskProjection(initial.TaskKey).ReviewAttempts.Count);
    }

    private static (RunAttemptDto Run, ReviewAttemptDto Review) CreateReviewForLeaseRecovery(
        AttemptAuthorityService service)
    {
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "coding-host", 60, "run").RunAttempt!;
        var sha = new string('a', 40);
        SettleRunWithEnvelope(service, run, sha, "settle");
        var review = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            run.TaskKey, run.RepositoryId, sha, run.AttemptId, "requirements", "policy", [], "review",
            Plan: new AgentStudio.TaskServer.Contracts.ReviewPlanDto([], []))).ReviewAttempt!;
        return (run, review);
    }

    [Fact]
    public void Quota_deferred_review_yields_queue_until_cooldown_expires()
    {
        var now = new DateTime(2026, 10, 22, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        foreach (var key in new[] { "AGT-ONE", "AGT-TWO" })
        {
            var run = service.AcquireRun(key, "PROJ-1", null, "runner", "host", 60,
                "run-" + key).RunAttempt!;
            SettleRunWithEnvelope(service, run, new string(key == "AGT-ONE" ? 'a' : 'b', 40),
                "complete-" + key);
            service.CreateReviewAttempt(new CreateReviewAttemptRequest(key, "PROJ-1",
                new string(key == "AGT-ONE" ? 'a' : 'b', 40), run.AttemptId,
                "requirements", "policy", [], "review-" + key));
            now = now.AddSeconds(1);
        }
        var first = service.ClaimNextReview("reviewer", "review-host", "instance", 60);
        Assert.Equal("AGT-ONE", first.ReviewAttempt!.TaskKey);
        Assert.True(service.DeferReviewClaim(first.ReviewAttempt.AttemptId,
            "reviewer", "instance"));
        var second = service.ClaimNextReview("reviewer", "review-host", "instance", 60);
        Assert.Equal("AGT-TWO", second.ReviewAttempt!.TaskKey);
        now = now.AddMinutes(1);
        var resumed = service.ClaimNextReview("reviewer", "review-host", "instance", 60);
        Assert.Equal("AGT-ONE", resumed.ReviewAttempt!.TaskKey);
    }

    [Fact]
    public void Urgent_review_claims_before_older_normal_review_and_survives_restart()
    {
        var now = new DateTime(2026, 10, 11, 10, 0, 0, DateTimeKind.Utc);
        var first = NewService(() => now);
        ReviewAttemptDto Create(string taskKey, char digit)
        {
            var run = first.AcquireRun(taskKey, "PROJ-1", null, "runner", "host", 60,
                $"run-{taskKey}").RunAttempt!;
            var sha = new string(digit, 40);
            SettleRunWithEnvelope(first, run, sha, $"settle-{taskKey}");
            return first.CreateReviewAttempt(new CreateReviewAttemptRequest(
                taskKey, "PROJ-1", sha, run.AttemptId, "requirements", "policy", [],
                $"review-{taskKey}")).ReviewAttempt!;
        }

        var older = Create("AGT-OLDER", 'a');
        now = now.AddMinutes(1);
        var newer = Create("AGT-NEWER", 'b');
        Assert.False(first.SetReviewPriority("AGT-NEWER", "high"));
        Assert.False(first.SetReviewPriority("AGT-NEWER", "urgent", () => false));
        Assert.True(first.SetReviewPriority("AGT-NEWER", "urgent"));
        Assert.Equal(1, first.ReadReviewQueue()["AGT-NEWER"].Position);
        Assert.Equal("AGT-NEWER", first.ReadReviewClaimActivity().OldestPendingTaskKey);
        Assert.Equal(older.CreatedAt, first.ReadReviewClaimActivity().OldestPendingCreatedAt);

        var restarted = NewService(() => now);
        Assert.Equal("urgent", restarted.ReadReviewQueue()["AGT-NEWER"].Priority);
        Assert.Equal(1, restarted.ReadReviewQueue()["AGT-NEWER"].Position);
        Assert.Equal(newer.AttemptId,
            restarted.ClaimNextReview("reviewer", "review-host", "instance", 60).ReviewAttempt!.AttemptId);
        Assert.Equal(older.AttemptId,
            restarted.ClaimNextReview("reviewer", "review-host", "instance", 60).ReviewAttempt!.AttemptId);
    }

    [Fact]
    public void Review_priority_set_before_attempt_creation_is_applied_after_restart()
    {
        var first = NewService();
        Assert.True(first.SetReviewPriority("AGT-LATER", "urgent"));
        var restarted = NewService();
        var run = restarted.AcquireRun("AGT-LATER", "PROJ-1", null, "runner", "host", 60,
            "run-later").RunAttempt!;
        var sha = new string('c', 40);
        SettleRunWithEnvelope(restarted, run, sha, "settle-later");
        restarted.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-LATER", "PROJ-1", sha, run.AttemptId,
            "requirements", "policy", [], "review-later"));

        Assert.Equal("urgent", restarted.ReadReviewQueue()["AGT-LATER"].Priority);
        Assert.Equal("AGT-LATER",
            restarted.ClaimNextReview("reviewer", "review-host", "instance", 60).ReviewAttempt!.TaskKey);
    }

    [Fact]
    public void Review_priority_follows_infrastructure_retry_and_clears_after_verdict()
    {
        var service = NewService();
        var (run, first) = CompletedRunWithReview(service, "sha-a");
        Assert.True(service.SetReviewPriority("AGT-1", "urgent"));
        var claimed = service.ClaimReview(first.AttemptId, "reviewer", "host", 60, "claim-first").ReviewAttempt!;
        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "infra-failure"),
            "sha-a", ReviewTerminalOutcome.InfrastructureFailure));
        var retry = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", run.AttemptId, "req", "policy", [],
            "retry-review", first.AttemptId)).ReviewAttempt!;
        Assert.Equal("urgent", service.ReadReviewQueue()["AGT-1"].Priority);
        Assert.True(service.SetReviewPriority("AGT-1", "normal"));
        Assert.Equal("normal", service.ReadReviewQueue()["AGT-1"].Priority);
        var leased = service.ClaimReview(retry.AttemptId, "reviewer", "host", 60, "claim-retry").ReviewAttempt!;
        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(leased.AttemptId, leased.LastFence, leased.AuthorityEpoch, "pass-review"),
            "sha-a", ReviewTerminalOutcome.Pass));
        Assert.Equal("normal", service.ReadReviewQueue()["AGT-1"].Priority);
        Assert.Equal("normal", NewService().ReadReviewQueue()["AGT-1"].Priority);
    }

    /// <summary>
    /// When nothing else is queued, ClaimNextReview's own successor becomes
    /// the next claimable attempt instead of returning NotFound.
    /// </summary>
    [Fact]
    public void ClaimNextReview_hands_out_its_own_requeued_successor_when_nothing_else_is_queued()
    {
        var now = new DateTime(2026, 9, 8, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var run = service.AcquireRun("AGT-ONLY", "PROJ-1", null, "runner-a", "host-a", 60, "only-run").RunAttempt!;
        SettleRunWithEnvelope(service, run, new string('c', 40), "only-run-complete");
        var review = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-ONLY", "PROJ-1", new string('c', 40), run.AttemptId,
            "requirements", "policy", [], "only-review-create")).ReviewAttempt!;
        service.ClaimReview(review.AttemptId, "reviewer-a", "review-host-a", 60, "only-claim");

        now = now.AddMinutes(2);
        var claimed = service.ClaimNextReview("reviewer-b", "review-host-b", "instance-b", 60);

        Assert.Equal(AttemptWriteStatus.Accepted, claimed.Status);
        Assert.NotEqual(review.AttemptId, claimed.ReviewAttempt!.AttemptId);
        Assert.Equal(review.AttemptId, claimed.ReviewAttempt.SourceReviewAttemptId);
    }

    private static void SettleRunWithEnvelope(
        AttemptAuthorityService service, RunAttemptDto run, string resultSha, string idempotencyKey)
    {
        var envelope = new AgentStudio.TaskServer.Contracts.ImmutableResultEnvelope(
            run.RepositoryId, run.AttemptId,
            new string('0', 40), resultSha,
            "refs/agent-studio/results/" + run.AttemptId, null,
            new string('1', 64));
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, idempotencyKey),
            Outcome = "done",
            ResultSha = resultSha,
            ResultEnvelope = envelope,
            ResultEnvelopeDigest = AgentStudio.TaskServer.Contracts.ResultEnvelopeDigest.Compute(envelope),
        });
    }

    [Fact]
    public void AuthorityMutations_UseStructuredAtomicWrites_AndRemainDurable()
    {
        var writer = new StructuredOnlyWriter();
        var service = NewService(writer: writer);
        var run = service.AcquireRun("AGT-stream", "PROJ-1", null, "runner-a", "host-a", 120, "claim-stream");

        Assert.Equal(AttemptWriteStatus.Accepted, run.Status);
        Assert.Equal(AttemptWriteStatus.Accepted, service.RenewRun(
            new AttemptWriteReference(run.RunAttempt!.AttemptId, run.RunAttempt.LastFence,
                run.RunAttempt.AuthorityEpoch, "renew-stream"), "runner-a", 120).Status);
        var restarted = NewService(writer: writer);
        Assert.True(writer.StructuredWrites >= 2);
        Assert.Equal(run.RunAttempt!.AttemptId,
            restarted.GetTaskProjection("AGT-stream").CurrentRunAttempt!.AttemptId);
        Assert.Equal(AttemptWriteStatus.Duplicate,
            restarted.AcquireRun("AGT-stream", "PROJ-1", null, "runner-a", "host-a", 120, "claim-stream").Status);
    }

    [Fact]
    public async Task BoardReviewSnapshot_remains_readable_while_authority_write_is_blocked()
    {
        var writer = new BoardSnapshotWriter();
        var service = NewService(writer: writer);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        writer.BeforeWrite = () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Test did not release the authority writer.");
        };
        var mutation = Task.Factory.StartNew(
            () => service.ClaimReview(review.AttemptId, "reviewer", "host", 60, "claim-review"),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<System.Collections.Immutable.ImmutableDictionary<string, BoardReviewActivity>>? read = null;
        Task<IReadOnlyDictionary<string, ReviewQueueEntry>>? queueRead = null;
        var completedBeforeRelease = false;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "Authority writer did not enter.");
            read = Task.Factory.StartNew(service.ReadBoardReviewActivity,
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            queueRead = Task.Factory.StartNew(service.ReadReviewQueue,
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var bothReads = Task.WhenAll(read, queueRead);
            completedBeforeRelease = await Task.WhenAny(bothReads, Task.Delay(TimeSpan.FromSeconds(3))) == bothReads;
        }
        finally
        {
            release.Set();
            await mutation.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var duringWrite = await read!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(completedBeforeRelease, "A board read waited for the authority persistence lock.");
        Assert.Equal(AttemptLifecycleState.Pending, duringWrite["AGT-1"].State);
        Assert.True((await queueRead!).ContainsKey("AGT-1"));
        Assert.Equal(AttemptLifecycleState.Leased, service.ReadBoardReviewActivity()["AGT-1"].State);
    }

    [Fact]
    public async Task BoardRunLeaseReads_StayBoundedDuringAClaimWriteBurst()
    {
        var now = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc);
        var writer = new BoardSnapshotWriter();
        var service = NewService(() => now, writer: writer);
        var lease = new RunLeaseService(NullLogger<RunLeaseService>.Instance, service, () => now);
        var first = service.AcquireRun("AGT-BOARD", "PROJ-1", null, "runner", "host", 120, "first");
        Assert.Equal(AttemptWriteStatus.Accepted, first.Status);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        writer.BeforeWrite = () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Test did not release the authority writer.");
        };
        var claim = Task.Factory.StartNew(
            () => service.AcquireRun("AGT-OTHER", "PROJ-1", null, "runner", "host", 120, "second"),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<RunLeaseInspection>? reads = null;
        var completedBeforeRelease = false;
        var elapsed = new System.Diagnostics.Stopwatch();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            elapsed.Start();
            reads = Task.Factory.StartNew(() =>
            {
                RunLeaseInspection result = default;
                for (var i = 0; i < 1000; i++)
                    result = lease.InspectBoard("AGT-BOARD");
                return result;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            completedBeforeRelease = await Task.WhenAny(reads, Task.Delay(TimeSpan.FromSeconds(2))) == reads;
            elapsed.Stop();
        }
        finally
        {
            release.Set();
            await claim.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(completedBeforeRelease, "Card lease reads waited for an authority claim write.");
        _output.WriteLine($"1000 board lease reads during blocked claim: {elapsed.Elapsed.TotalMilliseconds:0.###} ms");
        Assert.Equal("active", (await reads!).State);
        Assert.Equal("AGT-BOARD", (await reads).Lease?.TaskKey);
        Assert.Equal("active", lease.InspectBoard("AGT-OTHER").State);
    }

    [Fact]
    public void BoardReviewSnapshot_does_not_publish_a_write_that_fails()
    {
        var writer = new BoardSnapshotWriter();
        var service = NewService(writer: writer);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var committed = service.ReadBoardReviewActivity();
        BoardReviewActivity? observedDuringWrite = null;
        writer.BeforeWrite = () => observedDuringWrite = service.ReadBoardReviewActivity()["AGT-1"];
        writer.Fail = true;

        Assert.Throws<IOException>(() =>
            service.ClaimReview(review.AttemptId, "reviewer", "host", 60, "claim-review"));

        Assert.Equal(AttemptLifecycleState.Pending, observedDuringWrite!.Value.State);
        Assert.Same(committed, service.ReadBoardReviewActivity());
        Assert.Equal(AttemptLifecycleState.Pending, service.GetReview(review.AttemptId)!.State);
        Assert.Equal(AttemptLifecycleState.Pending, NewService().ReadBoardReviewActivity()["AGT-1"].State);
    }

    [Fact]
    public void BoardReviewSnapshot_tracks_committed_lease_changes_without_mutating_previous_reads()
    {
        var now = new DateTime(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var pending = service.ReadBoardReviewActivity();
        var claimed = service.ClaimReview(review.AttemptId, "reviewer", "host", 60, "claim-review").ReviewAttempt!;
        var leased = service.ReadBoardReviewActivity();
        now = now.AddSeconds(20);
        var renewed = service.RenewReview(new AttemptWriteReference(
            claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "renew-review"),
            "reviewer", 120).ReviewAttempt!;

        Assert.Equal(AttemptLifecycleState.Pending, pending["AGT-1"].State);
        Assert.Null(pending["AGT-1"].LeaseExpiresAt);
        Assert.Equal(claimed.Lease!.ExpiresAt, leased["agt-1"].LeaseExpiresAt);
        Assert.Null(pending["AGT-1"].ExecutorId);
        Assert.Null(pending["AGT-1"].AcquiredAt);
        Assert.Equal("reviewer", leased["AGT-1"].ExecutorId);
        Assert.Equal(claimed.Lease.AcquiredAt, leased["AGT-1"].AcquiredAt);
        Assert.Equal(renewed.Lease!.ExpiresAt, service.ReadBoardReviewActivity()["AGT-1"].LeaseExpiresAt);
        Assert.Equal(renewed.Lease.ExpiresAt, NewService(() => now).ReadBoardReviewActivity()["agt-1"].LeaseExpiresAt);
        Assert.False(service.ReadBoardReviewActivity().ContainsKey("AGT-UNKNOWN"));

        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(renewed.AttemptId, renewed.LastFence, renewed.AuthorityEpoch, "settle-review"),
            "sha-a", ReviewTerminalOutcome.Pass));
        Assert.Equal(AttemptLifecycleState.Completed, service.ReadBoardReviewActivity()["AGT-1"].State);
        Assert.Equal(AttemptLifecycleState.Leased, leased["AGT-1"].State);
    }

    // AGT-3094: a failed review must tell the board its outcome and whether a
    // retry is scheduled, without the authority lock.
    [Fact]
    public void BoardReviewSnapshot_carries_the_terminal_outcome_and_the_scheduled_retry()
    {
        var now = new DateTime(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(review.AttemptId, "kori-review", "host", 60, "claim-review").ReviewAttempt!;
        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "settle-review"),
            "sha-a", ReviewTerminalOutcome.InfrastructureFailure, "DiagnosisMissing"));
        var failed = service.ReadBoardReviewActivity()["AGT-1"];

        var schedule = service.ScheduleReviewInfrastructureRetry(claimed.AttemptId, "DiagnosisMissing");
        var scheduled = service.ReadBoardReviewActivity()["AGT-1"];

        Assert.Equal(AttemptLifecycleState.Failed, failed.State);
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, failed.Outcome);
        Assert.Null(failed.PendingInfrastructureRetryAt);
        Assert.Equal(AttemptWriteStatus.Accepted, schedule.Status);
        Assert.Equal(now + schedule.Delay, scheduled.PendingInfrastructureRetryAt);
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, scheduled.Outcome);
        Assert.True(service.ReadBoardAuthoritySnapshot().KnownTaskKeys.Contains("agt-1"));
    }

    // AGT-3094: a task with only a run attempt is known to the authority (it is
    // no legacy card), but it has no review to queue.
    [Fact]
    public void BoardAuthoritySnapshot_knows_a_task_with_only_a_run_attempt()
    {
        var service = NewService();
        service.AcquireRun("AGT-RUN-ONLY", "PROJ-1", null, "runner", "host", 60, "run-only");

        var snapshot = service.ReadBoardAuthoritySnapshot();

        Assert.Contains("AGT-RUN-ONLY", snapshot.KnownTaskKeys);
        Assert.False(snapshot.KnownTaskKeys.Contains("AGT-UNKNOWN"));
        Assert.False(service.GetTaskProjection("AGT-RUN-ONLY").LegacyTask);
        Assert.False(snapshot.Reviews.ContainsKey("AGT-RUN-ONLY"));
        Assert.False(service.ReadReviewQueue().ContainsKey("AGT-RUN-ONLY"));
    }

    [Fact]
    public void BoardReviewSnapshot_uses_current_review_pointer_and_supports_in_memory_authority()
    {
        var service = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var (oldRun, oldReview) = CompletedRunWithReview(service, "sha-a");
        var oldClaim = service.ClaimReview(oldReview.AttemptId, "reviewer", "host", 60, "claim-old").ReviewAttempt!;
        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(oldClaim.AttemptId, oldClaim.LastFence, oldClaim.AuthorityEpoch, "settle-old"),
            "sha-a", ReviewTerminalOutcome.Pass));
        var next = service.AcquireRun("AGT-1", "PROJ-1", oldRun.AttemptId,
            "runner", "host", 60, "run-next").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(next.AttemptId, next.LastFence, next.AuthorityEpoch, "complete-next"),
            Outcome = "done",
            ResultSha = "sha-b",
        });
        var current = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-b", next.AttemptId, "req", "policy", [], "review-next")).ReviewAttempt!;

        Assert.NotEqual(oldReview.AttemptId, current.AttemptId);
        var snapshot = service.ReadBoardReviewActivity();
        Assert.Single(snapshot);
        Assert.Equal(AttemptLifecycleState.Pending, snapshot["agt-1"].State);
        Assert.Null(snapshot["agt-1"].LeaseExpiresAt);
    }

    private sealed class BoardSnapshotWriter : IAtomicJsonFileWriter
    {
        private readonly IAtomicJsonFileWriter _inner = new AtomicJsonFileWriter();
        public Action? BeforeWrite { get; set; }
        public bool Fail { get; set; }

        public void Write(string path, string content) => _inner.Write(path, content);

        public void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null)
        {
            BeforeWrite?.Invoke();
            if (Fail) throw new IOException("Simulated authority persistence failure.");
            _inner.WriteJson(path, value, options);
        }
    }

    private sealed class StructuredOnlyWriter : IAtomicJsonFileWriter
    {
        public int StructuredWrites { get; private set; }

        public void Write(string path, string content)
            => throw new InvalidOperationException("Authority persistence must not materialize the complete JSON string.");

        public void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null)
        {
            StructuredWrites++;
            IAtomicJsonFileWriter writer = new AtomicJsonFileWriter();
            writer.WriteJson(path, value, options);
        }
    }

    private sealed class JournalTruncationLogger(Action capture) : ILogger<AttemptAuthorityService>
    {
        private bool _captured;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (_captured || (!message.StartsWith("attempt-authority-journal-recovered ", StringComparison.Ordinal)
                && !message.StartsWith("attempt-authority-journal-tail-truncated ", StringComparison.Ordinal)))
                return;
            _captured = true;
            capture();
        }
    }

    private AttemptAuthorityService NewService(
        Func<DateTime>? now = null,
        IAtomicJsonFileWriter? writer = null,
        int? terminalRetentionCount = null,
        ILogger<AttemptAuthorityService>? logger = null,
        string? repository = null)
    {
        repository ??= _root;
        Directory.CreateDirectory(repository);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = repository,
            ["AttemptAuthority:TerminalRetentionCount"] = terminalRetentionCount?.ToString(),
        }).Build();
        return new AttemptAuthorityService(
            config,
            logger ?? NullLogger<AttemptAuthorityService>.Instance,
            now,
            writer);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
