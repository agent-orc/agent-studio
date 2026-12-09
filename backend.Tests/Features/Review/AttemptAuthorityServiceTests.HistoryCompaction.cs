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
        AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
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
}
