using AgentStudio.Host;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// clock-independent: attempt readers all use the same explicitly injected clock.
namespace AgentStudio.Tests;

public sealed class ServingGenerationTests : IDisposable
{
    private readonly string _workspace = Directory.CreateTempSubdirectory("studio-serving-").FullName;
    private static readonly string FirstRelease = new('a', 40);
    private static readonly string SecondRelease = new('b', 40);

    private string StateRoot => Path.Combine(_workspace, "local-state");
    private string AttemptPath => Path.Combine(_workspace, AttemptAuthorityService.RelativePath);

    [Fact]
    public async Task Transfer_and_rollback_preserve_attempt_replay_and_increase_ref_fences()
    {
        var first = new ServingGeneration(_workspace, FirstRelease);
        var candidate = new ServingGeneration(_workspace, SecondRelease);
        var now = new DateTime(2026, 11, 29, 13, 0, 0, DateTimeKind.Utc);
        AttemptWriteReference pending;
        long refFence;
        using (first.Acquire(1, () => StateRoot))
        {
            var attempts = OpenAttempts(now);
            var run = attempts.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 120, "acquire").RunAttempt!;
            pending = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "finish");
            using var refs = await OpenRefLease();
            refFence = refs.Fence;

            var files = SnapshotFiles();
            Assert.Equal(new ServingGeneration.Readiness(1, 1, 2, SecondRelease),
                candidate.VerifyCandidate(StateRoot));
            Assert.Equal(files, SnapshotFiles());
            Assert.Throws<IOException>(() => candidate.Acquire(2, () => StateRoot));
        }

        using (candidate.Acquire(2, () => StateRoot))
        {
            var attempts = OpenAttempts(now.AddSeconds(1));
            Assert.Equal(AttemptWriteStatus.Accepted, attempts.RenewRun(
                pending with { IdempotencyKey = "renew" }, "runner", 120).Status);
            Assert.Equal(AttemptWriteStatus.Accepted, attempts.SettleRun(Completion()).Status);
            using var refs = await OpenRefLease();
            Assert.True(refs.Fence > refFence);
            refFence = refs.Fence;
        }

        // The old process can no longer start even when the current owner is down.
        Assert.Throws<InvalidDataException>(() => first.Acquire(1, () => StateRoot));
        using (candidate.Acquire(2, () => StateRoot))
            Assert.Equal(AttemptWriteStatus.Duplicate, OpenAttempts(now).SettleRun(Completion()).Status);

        Assert.Equal(3, first.VerifyCandidate(StateRoot).NextGeneration);
        using (first.Acquire(3, () => StateRoot))
        {
            Assert.Equal(AttemptWriteStatus.Duplicate, OpenAttempts(now).SettleRun(Completion()).Status);
            using var refs = await OpenRefLease();
            Assert.True(refs.Fence > refFence);
        }
        Assert.Throws<InvalidDataException>(() => candidate.Acquire(2, () => StateRoot));

        SettleRunAttemptRequest Completion() => new()
        {
            Write = pending,
            Outcome = "done",
            ResultSha = new string('c', 40),
        };
    }

    [Theory]
    [InlineData("attempt-authority.json", 8)]
    [InlineData("attempt-authority.json.bak", 8)]
    [InlineData("attempt-authority.archive-2026112913.json", 3)]
    public void Candidate_rejects_incompatible_schema_without_migrating_any_files(string file, int schema)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AttemptPath)!);
        File.WriteAllText(AttemptPath, """{"schemaVersion":6,"authorityEpoch":1}""");
        var candidate = new ServingGeneration(_workspace, SecondRelease);
        using (candidate.Acquire(1, () => StateRoot)) { }
        Assert.Equal(2, candidate.VerifyCandidate(StateRoot).NextGeneration);

        File.WriteAllText(Path.Combine(Path.GetDirectoryName(AttemptPath)!, file), $$"""{"schemaVersion":{{schema}}}""");
        var files = SnapshotFiles();
        Assert.Contains("schema", (Record.Exception(() => candidate.VerifyCandidate(StateRoot))
            ?? throw new InvalidOperationException("The candidate accepted an incompatible schema.")).ToString(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("schema", (Record.Exception(() => candidate.Acquire(2, () => StateRoot))
            ?? throw new InvalidOperationException("Activation accepted an incompatible schema.")).ToString(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(files, SnapshotFiles());
    }

    [Fact]
    public void Candidate_rejects_future_schema_with_incompatible_field_types_without_backup_recovery()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AttemptPath)!);
        File.WriteAllText(AttemptPath, """{"schemaVersion":6,"authorityEpoch":1}""");
        var candidate = new ServingGeneration(_workspace, SecondRelease);
        using (candidate.Acquire(1, () => StateRoot)) { }

        File.WriteAllText(AttemptPath, """{"schemaVersion":8,"authorityEpoch":"epoch-object","runAttempts":{}}""");
        File.WriteAllText(AttemptPath + ".bak", """{"schemaVersion":6,"authorityEpoch":1}""");
        var files = SnapshotFiles();
        Assert.Contains("schema 8", (Record.Exception(() => candidate.VerifyCandidate(StateRoot))
            ?? throw new InvalidOperationException("The candidate accepted an incompatible schema.")).ToString(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("schema 8", (Record.Exception(() => candidate.Acquire(2, () => StateRoot))
            ?? throw new InvalidOperationException("Activation accepted an incompatible schema.")).ToString(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(files, SnapshotFiles());
    }

    [Fact]
    public void Candidate_judges_the_last_duplicate_schema_version_like_the_serializer()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AttemptPath)!);
        File.WriteAllText(AttemptPath, """{"schemaVersion":6,"authorityEpoch":1}""");
        var candidate = new ServingGeneration(_workspace, SecondRelease);
        using (candidate.Acquire(1, () => StateRoot)) { }

        File.WriteAllText(AttemptPath,
            """{"schemaVersion":6,"schemaVersion":8,"authorityEpoch":"epoch-object","runAttempts":{}}""");
        File.WriteAllText(AttemptPath + ".bak", """{"schemaVersion":6,"authorityEpoch":1}""");
        var files = SnapshotFiles();
        Assert.Contains("schema 8", (Record.Exception(() => candidate.Acquire(2, () => StateRoot))
            ?? throw new InvalidOperationException("Activation accepted an incompatible schema.")).ToString(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(files, SnapshotFiles());
    }

    [Fact]
    public void Candidate_treats_a_fractional_schema_version_as_corruption_and_recovers_from_backup()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AttemptPath)!);
        File.WriteAllText(AttemptPath, """{"schemaVersion":6,"authorityEpoch":1}""");
        var candidate = new ServingGeneration(_workspace, SecondRelease);
        using (candidate.Acquire(1, () => StateRoot)) { }

        File.WriteAllText(AttemptPath, """{"schemaVersion":6.5,"authorityEpoch":1}""");
        File.WriteAllText(AttemptPath + ".bak", """{"schemaVersion":6,"authorityEpoch":1}""");
        Assert.Equal(2, candidate.VerifyCandidate(StateRoot).NextGeneration);
    }

    [Fact]
    public void Transfer_accepts_a_replayable_primary_with_an_unreadable_backup()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        var first = new ServingGeneration(_workspace, FirstRelease);
        var candidate = new ServingGeneration(_workspace, SecondRelease);
        var now = new DateTime(2026, 11, 29, 13, 0, 0, DateTimeKind.Utc);
        using (first.Acquire(1, () => StateRoot))
        {
            var attempts = OpenAttempts(now);
            attempts.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 120, "acquire");
            attempts.CheckpointForMigration();
        }
        Assert.True(File.Exists(AttemptPath + ".bak"));
        File.SetUnixFileMode(AttemptPath + ".bak", UnixFileMode.None);
        try
        {
            Assert.Equal(2, candidate.VerifyCandidate(StateRoot).NextGeneration);
            using (candidate.Acquire(2, () => StateRoot)) { }
        }
        finally
        {
            File.SetUnixFileMode(AttemptPath + ".bak", UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void Transfer_accepts_recoverable_snapshot_and_leaves_repair_to_the_new_owner()
    {
        var first = new ServingGeneration(_workspace, FirstRelease);
        var candidate = new ServingGeneration(_workspace, SecondRelease);
        var now = new DateTime(2026, 11, 29, 13, 0, 0, DateTimeKind.Utc);
        long previousFence;
        using (first.Acquire(1, () => StateRoot))
        {
            var attempts = OpenAttempts(now);
            var run = attempts.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 120, "acquire").RunAttempt!;
            previousFence = run.LastFence;
            attempts.CheckpointForMigration();
        }
        File.AppendAllText(AttemptPath, "corrupt-tail");

        var files = AttemptFiles();
        Assert.Equal(2, candidate.VerifyCandidate(StateRoot).NextGeneration);
        Assert.Equal(files, AttemptFiles());
        using (candidate.Acquire(2, () => StateRoot))
        {
            Assert.Equal(files, AttemptFiles());
            var recovered = OpenAttempts(now);
            Assert.Equal(AttemptPath + ".bak", recovered.RecoverySource);
            Assert.True(recovered.CurrentFence("AGT-1") > previousFence);
        }

        string[] AttemptFiles() => SnapshotFiles()
            .Where(file => file.StartsWith(AttemptPath, StringComparison.Ordinal)).ToArray();
    }

    [Fact]
    public void Transfer_accepts_a_replayable_primary_with_a_malformed_backup()
    {
        var first = new ServingGeneration(_workspace, FirstRelease);
        var candidate = new ServingGeneration(_workspace, SecondRelease);
        var now = new DateTime(2026, 11, 29, 13, 0, 0, DateTimeKind.Utc);
        RunAttemptDto journaledRun;
        using (first.Acquire(1, () => StateRoot))
        {
            var attempts = OpenAttempts(now);
            attempts.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 120, "acquire");
            attempts.CheckpointForMigration();
            journaledRun = attempts.AcquireRun("AGT-2", "PROJ-1", null, "runner", "host", 120, "acquire").RunAttempt!;
        }
        Assert.True(new FileInfo(AttemptPath + ".journal").Length > 0);
        File.WriteAllText(AttemptPath + ".bak", "{");

        var files = SnapshotFiles();
        Assert.Equal(2, candidate.VerifyCandidate(StateRoot).NextGeneration);
        Assert.Equal(files, SnapshotFiles());
        using (candidate.Acquire(2, () => StateRoot))
        {
            var attempts = OpenAttempts(now);
            Assert.Null(attempts.RecoverySource);
            Assert.Equal(journaledRun.LastFence, attempts.GetRun(journaledRun.AttemptId)?.LastFence);
            Assert.Equal("{", File.ReadAllText(AttemptPath + ".bak"));
        }
    }

    [Fact]
    public void Uncertain_publication_needs_a_durable_retry_and_never_reissues_the_old_grant()
    {
        if (OperatingSystem.IsWindows()) return;
        var first = new ServingGeneration(_workspace, FirstRelease);
        var next = new ServingGeneration(_workspace, SecondRelease);
        using (first.Acquire(1, () => StateRoot)) { }
        using (AtomicJsonFileWriter.OverrideDirectoryOperationsForTests(_ => 1, _ => -1, _ => { }))
            Assert.Throws<DirectoryDurabilityException>(() => next.Acquire(2, () => StateRoot));
        Assert.Throws<InvalidDataException>(() => first.Acquire(1, () => StateRoot));
        using (next.Acquire(2, () => StateRoot))
            Assert.Equal(2, next.VerifyCandidate(StateRoot).CurrentGeneration);
    }

    private AttemptAuthorityService OpenAttempts(DateTime now) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["TaskRepository"] = _workspace }).Build(),
            NullLogger<AttemptAuthorityService>.Instance, () => now);

    private Task<RefMutationLeaseService.Lease> OpenRefLease() =>
        new RefMutationLeaseService(Path.Combine(StateRoot, "agentstudio", "ref-mutation-leases"))
            .AcquireAsync("PROJ-1", "repo", "develop", CancellationToken.None);

    private string[] SnapshotFiles() => Directory.EnumerateFiles(_workspace, "*", SearchOption.AllDirectories)
        .Where(path => Path.GetFileName(path) is not ("writer.lock" or "lock"))
        .Order(StringComparer.Ordinal)
        .Select(path => path + ":" + Convert.ToBase64String(File.ReadAllBytes(path)))
        .ToArray();

    public void Dispose() => Directory.Delete(_workspace, recursive: true);
}
