using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class IntegrationConflictOwnershipTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "conflict-owner-" + Guid.NewGuid().ToString("N"));
    private readonly IConfiguration _configuration;
    private readonly TaskScannerService _scanner;
    private readonly TaskInfo _original;
    private readonly TaskInfo _repair;
    private readonly ReviewSubjectRecord _delivery;

    private static readonly DateTime FixedTime = DateTime.UnixEpoch;

    private static string Sha(char digit) => new(digit, 40);

    public IntegrationConflictOwnershipTests()
    {
        _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "Fixture", ["WatchPaths:0:Path"] = _root,
            ["WatchPaths:0:RootPath"] = _root,
        }).Build();
        _scanner = new TaskScannerService(_configuration, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, _configuration));
        _original = Card("AGT-4364", null);
        _repair = Card("AGT-4489", IntegrationConflictOwnership.SourceFor(_original, "develop"));
        _delivery = new ReviewSubjectRecord
        {
            TaskKey = _original.TaskKey, RunAttemptId = "reviewed-run", AttemptChainId = "reviewed-chain",
            ResultSha = Sha('a'), ImmutableResultRef = "refs/heads/results/original",
        };
    }

    [Theory]
    [InlineData(TaskStates.Completed, "completed")]
    [InlineData(TaskStates.Archive, "archived")]
    [InlineData(TaskStates.HumanReview, "integrated")]
    [InlineData(TaskStates.HumanReview, "accepted")]
    [InlineData(TaskStates.Ready, "delivery-superseded")]
    public void Next_claim_releases_a_settled_repair_owner(string lane, string reason)
    {
        Link(_delivery, Sha('b'));
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority,
            utcNow: null, new IntegrationConflictOwnership(_scanner));
        var repairLease = Claim(leases, _repair).Lease!;
        Assert.Contains(_repair.Id, leases.ConflictHold(_original, "develop"));
        var resolution = SeedRecordedResolution(_original, repairLease);
        ReviewSubjectStore.Write(_repair.FolderPath, _delivery with
        {
            TaskKey = _repair.TaskKey, RunAttemptId = resolution.AttemptId,
            ImmutableResultRef = resolution.Ref, ResultSha = resolution.CommitSha,
        });
        TaskJsonFile.UpdateFieldOrThrow(_repair.FolderPath, "state", lane);
        if (reason == "integrated")
            IntegrationVerificationStore.Write(_repair.FolderPath, new IntegrationVerificationRecord
            {
                State = IntegrationVerificationStates.Verified, IntegrationBranch = "develop",
                Sha = Sha('e'), DeliveryShas = [resolution.CommitSha],
            });
        if (reason == "accepted")
            TaskJsonFile.UpdateFieldOrThrow(_repair.FolderPath, "integrationRecords", new[]
            {
                new TaskIntegrationRecord
                {
                    Id = "operator-acceptance-fixture", AcceptedAtUtc = FixedTime,
                    Classification = IntegrationRecordClasses.IntegratedVerified, IntegrationBranch = "develop",
                    SourceSha = resolution.CommitSha, IntegrationSha = Sha('e'),
                },
            });
        if (reason == "delivery-superseded")
            ReviewSubjectStore.Write(_repair.FolderPath, _delivery with
            {
                TaskKey = _repair.TaskKey, RunAttemptId = "replacement", ResultSha = Sha('d'),
            });

        var restarted = new IntegrationConflictOwnership(_scanner);
        leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, utcNow: null, restarted);
        Assert.Null(leases.ConflictHold(_original, "develop"));
        Assert.Null(restarted.Owned(_repair, repairLease.AttemptId!, repairLease.FencingToken, "develop"));
        var claim = Claim(leases, _original);
        Assert.True(claim.Granted, claim.Message);
        Assert.Null(restarted.Owned(_original, claim.Lease!.AttemptId!, claim.Lease.FencingToken, "develop")?.Conflict.Resolution);
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var release = Assert.Single(timeline.ReadAll(_original.FolderPath),
            row => row.Kind == TimelineEventKinds.IntegrationConflictOwnerReleased);
        Assert.Equal(_repair.Id, release.Details!["ownerCardId"]);
        Assert.Equal(reason, release.Details["reason"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Next_claim_retries_an_interrupted_release_audit_once(bool published)
    {
        Link(_delivery, Sha('b'));
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var ownership = new IntegrationConflictOwnership(_scanner);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, utcNow: null, ownership);
        var claim = Claim(leases, _repair);
        Assert.True(claim.Granted);
        var auditPath = TaskPaths.TimelineLog(_original.FolderPath);
        Directory.CreateDirectory(auditPath);
        if (published)
        {
            var lease = claim.Lease!;
            var resolution = SeedRecordedResolution(_original, lease);
            var conflict = ownership.Owned(_repair, lease.AttemptId!, lease.FencingToken, "develop")!.Value.Conflict;
            var publication = new ConflictPublication(resolution.CommitSha, "gate", "Exact tree passed.");
            Assert.True(ownership.Approve(_repair, conflict, publication));
            Assert.True(ownership.Confirm(_repair, conflict, publication));
            Assert.Equal(publication, ownership.ReadPublication(_original, "develop"));
        }
        else
        {
            TaskJsonFile.UpdateFieldOrThrow(_repair.FolderPath, "state", TaskStates.Completed);
        }

        Assert.Contains("Retry the claim", leases.ConflictHold(_original, "develop"));
        Directory.Delete(auditPath);
        var restarted = new IntegrationConflictOwnership(_scanner);
        var first = restarted.ClaimHold(_original, "develop");
        if (published) Assert.Contains("was published", first);
        else Assert.Null(first);
        Assert.Equal(first, restarted.ClaimHold(_original, "develop"));
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        Assert.Single(timeline.ReadAll(_original.FolderPath),
            row => row.Kind == TimelineEventKinds.IntegrationConflictOwnerReleased);
    }

    [Theory]
    [InlineData(TaskStates.Ready)]
    [InlineData(TaskStates.Progress)]
    public void Source_recovery_takes_over_from_a_retired_repair_attempt(string sourceLane)
    {
        Link(_delivery, Sha('b'));
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var ownership = new IntegrationConflictOwnership(_scanner);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, utcNow: null, ownership);
        var repairLease = Claim(leases, _repair).Lease!;
        var retiredResolution = SeedRecordedResolution(_original, repairLease);
        Assert.True(ContinuationBaseStore.Save(_repair.FolderPath, retiredResolution));
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        timeline.Append(_original.FolderPath, TimelineEventKinds.LaneChanged, TimelineActors.System,
            "Integration recovery", details: new()
            {
                ["from"] = TaskStates.AutoReview, ["to"] = TaskStates.Ready,
                [LaneChangeCauses.DetailKey] = LaneChangeCauses.IntegrationRecovery,
            });
        TaskJsonFile.UpdateFieldOrThrow(_original.FolderPath, "state", sourceLane);
        Assert.Contains(_repair.Id, leases.ConflictHold(_original, "develop"));
        leases.Release(new RunLeaseReleaseRequest(repairLease.TaskKey, repairLease.LeaseId,
            repairLease.FencingToken, repairLease.RunnerId, repairLease.AttemptId, repairLease.AuthorityEpoch,
            "retire-repair-attempt"));

        var repairHold = leases.ConflictHold(_repair, "develop");
        Assert.Contains(_original.Id, repairHold);
        Assert.Contains("its own integration recovery round", repairHold);
        Assert.Equal(repairHold, Claim(leases, _repair).Message);
        Assert.Null(leases.ConflictHold(_original, "develop"));
        Assert.True(Claim(leases, _original).Granted);
        var release = Assert.Single(timeline.ReadAll(_original.FolderPath),
            row => row.Kind == TimelineEventKinds.IntegrationConflictOwnerReleased);
        Assert.Equal("source-recovery-active", release.Details!["reason"]);
    }

    [Fact]
    public void Publication_confirmed_during_acquire_still_refuses_a_second_run()
    {
        Link(_delivery, Sha('b'));
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var ownership = new IntegrationConflictOwnership(_scanner);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, utcNow: null, ownership);
        var earlier = Claim(leases, _original).Lease!;
        var resolution = SeedRecordedResolution(_original, earlier);
        var conflict = ownership.Owned(_original, earlier.AttemptId!, earlier.FencingToken, "develop")!.Value.Conflict;
        var publication = new ConflictPublication(resolution.CommitSha, "gate", "Exact tree passed.");
        Assert.True(ownership.Approve(_original, conflict, publication));
        leases.Release(new RunLeaseReleaseRequest(earlier.TaskKey, earlier.LeaseId, earlier.FencingToken,
            earlier.RunnerId, earlier.AttemptId, earlier.AuthorityEpoch, "retire-publication-attempt"));

        var result = leases.GuardClaim(_original, "develop", () =>
        {
            Assert.True(ownership.Confirm(_original, conflict, publication));
            return AcquireLease(leases, _original);
        });

        Assert.False(result.Granted);
        Assert.Contains("was published", result.Message);
        Assert.Equal("Free", leases.Peek(_original.TaskKey).Outcome);
        Assert.Equal(publication, ownership.ReadPublication(_original, "develop"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Linkless_repair_publication_scans_once_and_prefers_a_later_link(
        bool originalFound, bool invalidQuarantine)
    {
        Card("AGT-4490", null);
        Card("AGT-4491", null);
        TaskJsonFile.UpdateFieldOrThrow(_original.FolderPath, "state", TaskStates.Archive);
        _configuration["TaskIndexCache:ReaderDiagnostics"] = "true";
        using var index = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance,
            _configuration, _scanner.ScanAllJobsRaw);
        _scanner.SetIndexCache(index);
        ReviewSubjectStore.Write(_repair.FolderPath, _delivery with { TaskKey = _repair.TaskKey });
        var ownership = new IntegrationConflictOwnership(_scanner);
        if (invalidQuarantine)
        {
            var path = Path.Combine(_original.FolderPath, IntegrationConflictOwnership.QuarantineFile);
            File.WriteAllText(path, "{");
            Assert.Null(ownership.ReadPublication(_repair, "develop"));
            File.Delete(path);
        }
        var publication = new ConflictPublication(Sha('c'), "gate-legacy", "Exact tree passed.");
        if (originalFound) RecordPublication();

        var expected = originalFound ? publication : null;
        Assert.Equal(expected, ownership.ReadPublication(_repair, "develop"));
        Assert.Equal(expected, new IntegrationConflictOwnership(_scanner).ReadPublication(_repair, "develop"));
        Assert.Equal(1, index.Work!.Snapshot()["project-filter"].Calls);
        Assert.Equal(originalFound ? _original.Id : null, ownership.RepairedSource(_repair)?.Id);

        if (!originalFound)
        {
            RecordPublication();
            Assert.Null(ownership.ReadPublication(_repair, "develop"));
        }
        IntegrationConflictOwnership.LinkRepair(_repair, _original);

        Assert.Equal(publication, ownership.ReadPublication(_repair, "develop"));
        Assert.Equal(1, index.Work!.Snapshot()["project-filter"].Calls);

        void RecordPublication()
        {
            Link(_delivery, Sha('b'));
            var path = Assert.Single(Directory.GetFiles(_original.FolderPath, "integration-conflict-ownership-*.json"));
            var record = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            record["publication"] = JsonSerializer.SerializeToNode(publication, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            File.WriteAllText(path, record.ToJsonString());
        }
    }

    [Fact]
    public void Missing_quarantine_and_original_link_return_no_original_without_throwing()
    {
        var quarantinePath = Path.Combine(_original.FolderPath, IntegrationConflictOwnership.QuarantineFile);
        var linkPath = Path.Combine(_repair.FolderPath, "integration-conflict-ownership.original.json");
        var thread = Environment.CurrentManagedThreadId;
        var missingFileExceptions = 0;
        void ObserveException(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (Environment.CurrentManagedThreadId == thread
                && args.Exception is FileNotFoundException missing
                && (missing.FileName == quarantinePath || missing.FileName == linkPath))
                missingFileExceptions++;
        }

        AppDomain.CurrentDomain.FirstChanceException += ObserveException;
        try
        {
            Assert.Null(new IntegrationConflictOwnership(_scanner).RepairedSource(_repair));
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= ObserveException;
        }

        Assert.Equal(0, missingFileExceptions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void First_runner_claim_owns_the_original_and_its_explicit_repair(bool repairFirst)
    {
        Link(_delivery, Sha('b'));
        var first = repairFirst ? _repair : _original;
        var second = repairFirst ? _original : _repair;
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority,
            utcNow: null, new IntegrationConflictOwnership(_scanner));

        var firstClaim = Claim(leases, first);
        Assert.True(firstClaim.Granted);
        Assert.False(Claim(leases, second).Granted);
        Assert.Null(authority.GetTaskProjection(second.TaskKey).CurrentRunAttempt);
        var start = firstClaim.Lease!;
        Assert.True(leases.GuardClaim(first, "develop", () => firstClaim).Granted);
        Assert.NotNull(new IntegrationConflictOwnership(_scanner).Owned(first,
            start.AttemptId!, start.FencingToken, "develop"));
        Assert.Equal(TaskStates.Ready, _scanner.FindJob(second.Id, _root)!.State);
    }

    [Fact]
    public void Repair_registration_keeps_the_original_claim_admitted_before_the_link()
    {
        var tip = Sha('b');
        var ownership = new IntegrationConflictOwnership(_scanner);
        Assert.Null(ownership.QueueHold(_original, _delivery, "develop",
            new IntegrationConflictReport
            {
                IntegrationTipSha = tip, DeliverySha = _delivery.ResultSha, ConflictedFiles = ["shared.txt"],
            }, git: null));
        Pin(_original, _delivery);
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, utcNow: null, ownership);
        var original = Claim(leases, _original);
        Assert.True(original.Granted);

        Link(_delivery, tip);
        IntegrationConflictOwnership.LinkRepair(_repair, _original);
        var restarted = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority,
            utcNow: null, new IntegrationConflictOwnership(_scanner));
        Assert.False(Claim(restarted, _repair).Granted);
        Assert.Null(authority.GetTaskProjection(_repair.TaskKey).CurrentRunAttempt);
        Assert.NotNull(new IntegrationConflictOwnership(_scanner).Owned(_original,
            original.Lease!.AttemptId!, original.Lease.FencingToken, "develop"));
    }

    [Fact]
    public void Selected_conflict_does_not_hold_a_new_review_subject_with_the_old_pin()
    {
        Link(_delivery, Sha('b'));
        var ownership = new IntegrationConflictOwnership(_scanner);
        ReviewSubjectStore.Write(_original.FolderPath, _delivery);
        Assert.Null(ownership.QueueHold(_original, _delivery, "develop", report: null, git: null));
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, utcNow: null, ownership);
        Assert.True(Claim(leases, _repair).Granted);
        Assert.Contains("owned by card", ownership.ClaimHold(_original, "develop"));

        ReviewSubjectStore.Write(_original.FolderPath, _delivery with
        {
            RunAttemptId = "new-delivery", ResultSha = Sha('d'),
        });
        Assert.Equal(_delivery.ResultSha, ContinuationBaseStore.Read(_original.FolderPath)?.CommitSha);
        Assert.Null(ownership.ClaimHold(_original, "develop"));
        var claim = Claim(leases, _original);
        Assert.True(claim.Granted);
        Assert.Null(ownership.Owned(_original, claim.Lease!.AttemptId!, claim.Lease.FencingToken, "develop"));
    }

    [Fact]
    public void Claim_hold_names_the_fenced_resolution_wait_before_any_lease_is_taken()
    {
        // AGT-4815 replay of 8 December: AGT-4791 owned its own conflict, which
        // waited for its fenced resolution. Only the guarded acquire saw that,
        // after it had taken a lease, so every claim spent its key and ended empty.
        Link(_delivery, Sha('b'));
        var ownership = new IntegrationConflictOwnership(_scanner);
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, utcNow: null, ownership);
        var earlier = Claim(leases, _original).Lease!;
        leases.Release(new RunLeaseReleaseRequest(earlier.TaskKey, earlier.LeaseId, earlier.FencingToken,
            earlier.RunnerId, earlier.AttemptId, earlier.AuthorityEpoch, "earlier-release"));
        Assert.Equal("Free", leases.Peek(_original.TaskKey).Outcome);
        // The retired owner's own card may claim again.
        Assert.Null(leases.ConflictHold(_original, "develop"));

        RecordPublicationCandidate(_original);

        Assert.Equal(IntegrationConflictOwnership.FencedResolutionHold, leases.ConflictHold(_original, "develop"));
        Assert.Equal(earlier.AttemptId, authority.GetTaskProjection(_original.TaskKey).CurrentRunAttempt?.AttemptId);
        // The guarded acquire keeps the same answer.
        var guarded = Claim(leases, _original);
        Assert.False(guarded.Granted);
        Assert.Equal(IntegrationConflictOwnership.FencedResolutionHold, guarded.Message);
    }

    /// <summary>An approved, not yet published candidate on the card's conflict record.</summary>
    internal static void RecordPublicationCandidate(TaskInfo original)
    {
        var path = Assert.Single(Directory.GetFiles(original.FolderPath, "integration-conflict-ownership-*.json")
            .Where(file => file.EndsWith(".json", StringComparison.Ordinal)));
        var record = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        record["candidate"] = new JsonObject
        {
            ["sha"] = new string('c', 40), ["gateId"] = "gate-approved", ["reason"] = "Exact tree passed.",
        };
        File.WriteAllText(path, record.ToJsonString());
    }

    [Fact]
    public void Claim_hold_names_the_saved_sha_and_the_recorded_resolution_sha_and_ref()
    {
        Link(_delivery, Sha('b'));
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority,
            utcNow: null, new IntegrationConflictOwnership(_scanner));
        var earlier = Claim(leases, _repair).Lease!;
        leases.Release(new RunLeaseReleaseRequest(earlier.TaskKey, earlier.LeaseId, earlier.FencingToken,
            earlier.RunnerId, earlier.AttemptId, earlier.AuthorityEpoch, "earlier-release"));
        var resolution = SeedRecordedResolution(_original, earlier);

        Assert.Equal("The linked integration conflict is waiting for its fenced resolution: "
            + $"the saved base aaaaaaaaa does not match the recorded resolution ccccccccc ({resolution.Ref}).",
            leases.ConflictHold(_repair, "develop"));
        Assert.Equal(earlier.AttemptId, authority.GetTaskProjection(_repair.TaskKey).CurrentRunAttempt?.AttemptId);
    }

    internal static ContinuationBaseRecord SeedRecordedResolution(TaskInfo original, RunLeaseInfoDto lease)
    {
        var sha = Sha('c');
        var resolution = new ContinuationBaseRecord(
            FencedGitRefs.ImmutableResult(lease.AttemptId!, lease.FencingToken, sha), sha,
            ContinueRoundBasePolicy.Reason, lease.AttemptId!, FixedTime, RetainUntilIntegrated: true);
        var path = Assert.Single(Directory.GetFiles(original.FolderPath, "integration-conflict-ownership-*.json"));
        var record = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        record["resolution"] = JsonSerializer.SerializeToNode(resolution, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllText(path, record.ToJsonString());
        return resolution;
    }

    [Fact, Trait("Category", "MachineBound")]
    public void Supersession_during_claim_releases_the_lease_for_the_stale_record()
    {
        var (delivery, target) = CreateConflict();
        Link(delivery, target);
        var ownership = new IntegrationConflictOwnership(_scanner);
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, utcNow: null, ownership);
        var report = ChangeConflictTip();
        var git = new GitService(NullLogger<GitService>.Instance, _scanner, _configuration);
        var claim = leases.GuardClaim(_repair, "develop", () =>
        {
            var acquired = AcquireLease(leases, _repair);
            Assert.True(acquired.Granted);
            Assert.Null(ownership.QueueHold(_original, delivery, "develop", report, git));
            return acquired;
        });

        Assert.False(claim.Granted);
        Assert.Equal("Free", leases.Peek(_repair.TaskKey).Outcome);
        Assert.Null(ownership.ForDelivery(_repair, "develop")!.Owner);
        Assert.Equal(report.IntegrationTipSha, ownership.ForDelivery(_repair, "develop")!.TargetTip);
        Assert.True(Claim(leases, _original).Granted);
        Assert.False(Claim(leases, _repair).Granted);
    }

    [Fact, Trait("Category", "MachineBound")]
    public void Supersession_preserves_the_owner_and_rejects_its_old_resolution_and_gate_approval()
    {
        var (delivery, target) = CreateConflict();
        Link(delivery, target);
        var ownership = new IntegrationConflictOwnership(_scanner);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance,
            new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance), utcNow: null, ownership);
        var lease = Claim(leases, _repair).Lease!;
        var resolution = ResolveConflict(lease);
        var git = new GitService(NullLogger<GitService>.Instance, _scanner, _configuration);
        Assert.True(ownership.RecordVerifiedResolution(_repair, lease.FencingToken, "develop", resolution, git, _root));
        var oldConflict = ownership.Owned(_repair, resolution.AttemptId, lease.FencingToken, "develop")!.Value.Conflict;
        var approval = new ConflictPublication(resolution.CommitSha, "gate-old", "Exact tree passed.");
        Assert.True(ownership.Approve(_repair, oldConflict, approval));

        Git(_root, $"reset --hard {target}");
        var report = ChangeConflictTip();
        Assert.Contains("owned by card", ownership.QueueHold(_original, delivery, "develop", report, git));

        var successor = ownership.Owned(_repair, resolution.AttemptId, lease.FencingToken, "develop")!.Value.Conflict;
        Assert.Equal(report.IntegrationTipSha, successor.TargetTip);
        Assert.Equal(oldConflict.Owner, successor.Owner);
        Assert.Null(successor.Resolution);
        Assert.Null(successor.Candidate);
        Assert.False(ownership.Approve(_repair, oldConflict, approval));
        Assert.False(ownership.Confirm(_repair, oldConflict, approval));
        Assert.False(Claim(leases, _original).Granted);
    }

    [SkippableFact, Trait("Category", "MachineBound")]
    public void Interrupted_supersession_stays_on_the_predecessor_and_retry_copies_its_current_owner()
    {
        Skip.If(OperatingSystem.IsWindows(), "Directory flush fault injection requires Unix.");
        var (delivery, target) = CreateConflict();
        Link(delivery, target);
        var ownership = new IntegrationConflictOwnership(_scanner);
        var report = ChangeConflictTip();
        var git = new GitService(NullLogger<GitService>.Instance, _scanner, _configuration);
        using (AtomicJsonFileWriter.OverrideDirectoryOperationsForTests(_ => 1, _ => -1, _ => { }))
        {
            Assert.Contains("could not be prepared", ownership.QueueHold(_original, delivery, "develop", report, git));
        }
        var reopened = new IntegrationConflictOwnership(_scanner);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance,
            new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance), utcNow: null, reopened);
        var lease = Claim(leases, _repair).Lease!;
        Assert.Equal(target, reopened.Owned(_repair, lease.AttemptId!, lease.FencingToken, "develop")?.Conflict.TargetTip);
        Assert.Contains("owned by card", reopened.QueueHold(_original, delivery, "develop", report, git));

        var successor = reopened.Owned(_repair, lease.AttemptId!, lease.FencingToken, "develop")!.Value.Conflict;
        Assert.Equal(report.IntegrationTipSha, successor.TargetTip);
        Assert.Equal(successor.Id, reopened.ForDelivery(_original, "develop")!.Id);
        Assert.False(Claim(leases, _original).Granted);
    }

    [Theory, Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Linked_resolution_with_no_matching_gate_cannot_enqueue_a_push(bool useFence)
    {
        var (delivery, target) = CreateConflict();
        Link(delivery, target);
        var ownership = new IntegrationConflictOwnership(_scanner);
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, utcNow: null, ownership);
        var lease = Claim(leases, _repair).Lease!;
        var resolution = ResolveConflict(lease);
        var git = new GitService(NullLogger<GitService>.Instance, _scanner, _configuration);
        Assert.True(ownership.RecordVerifiedResolution(_repair, lease.FencingToken, "develop", resolution, git, _root));
        ReviewSubjectStore.Write(_repair.FolderPath, delivery with
        {
            TaskKey = _repair.TaskKey, RunAttemptId = resolution.AttemptId, FencingToken = lease.FencingToken,
            ImmutableResultRef = resolution.Ref, ResultSha = resolution.CommitSha,
        });
        Assert.Equal(resolution, ownership.ForDelivery(_repair, "develop")?.Resolution);
        Git(_root, $"push origin HEAD:{resolution.Ref}");
        Git(_root, $"reset --hard {target}");
        var queue = new IntegrationPushQueue();
        var runner = new MergeIntoDevelopRunner(git,
            new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance),
            NullLogger<MergeIntoDevelopRunner>.Instance, taskScanner: _scanner, pushQueue: queue);

        var result = await runner.RunAsync("Fixture", _repair.Id, _repair.FolderPath, _root,
            "develop", CancellationToken.None, publicationFence: useFence ? publish => { publish(); return true; } : null,
            reviewedResultSha: resolution.CommitSha);

        Assert.True(result.FailureCode == AcceptedIntegrationFailureCodes.IntegrationError,
            $"Unexpected integration result {result.Outcome} ({result.FailureCode}): {result.Error}");
        Assert.Contains("gate approval", result.Error);
        Assert.False(queue.Reader.TryRead(out _));
        Assert.Equal(target, Git(_root, "rev-parse origin/develop"));
        Assert.Null(ownership.ForDelivery(_repair, "develop")!.Candidate);
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task Fast_resolution_of_a_document_conflict_keeps_the_gate_its_publication_needs()
    {
        var (delivery, target) = CreateConflict("docs/shared.md");
        Link(delivery, target);
        var ownership = new IntegrationConflictOwnership(_scanner);
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, utcNow: null, ownership);
        var lease = Claim(leases, _repair).Lease!;
        var resolution = ResolveConflict(lease, "docs/shared.md");
        var git = new GitService(NullLogger<GitService>.Instance, _scanner, _configuration);
        Assert.True(ownership.RecordVerifiedResolution(_repair, lease.FencingToken, "develop", resolution, git, _root));
        ReviewSubjectStore.Write(_repair.FolderPath, delivery with
        {
            TaskKey = _repair.TaskKey, RunAttemptId = resolution.AttemptId, FencingToken = lease.FencingToken,
            ImmutableResultRef = resolution.Ref, ResultSha = resolution.CommitSha,
        });
        Git(_root, $"push origin HEAD:{resolution.Ref}");
        Git(_root, $"reset --hard {target}");
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, _configuration);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        settings.SetTestingStrategy("Fixture", TestingStrategies.Fast);
        var runner = new MergeIntoDevelopRunner(git,
            new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance),
            NullLogger<MergeIntoDevelopRunner>.Instance, taskScanner: _scanner, pushQueue: new IntegrationPushQueue(),
            projectSettings: settings, preDevelopBuildGate: new PreDevelopBuildGate(new RepairGate()),
            postMergeMode: new PostMergeModeService());

        var result = await runner.RunAsync("Fixture", _repair.Id, _repair.FolderPath, _root,
            "develop", CancellationToken.None, publicationFence: publish => { publish(); return true; },
            reviewedResultSha: resolution.CommitSha);

        Assert.True(result.Outcome.IsSuccessfulIntegration(), result.Error);
        Assert.Null(result.GateSkipReason);
        var conflict = ownership.ForDelivery(_repair, "develop")!;
        Assert.Equal("repair-gate", (conflict.Publication ?? conflict.Candidate)?.GateId);
    }

    [Theory, Trait("Category", "MachineBound")]
    [InlineData(true, TaskStates.Ready, false)]
    [InlineData(true, TaskStates.Backlog, false)]
    [InlineData(true, TaskStates.Escalated, false)]
    [InlineData(false, TaskStates.Ready, false)]
    [InlineData(true, TaskStates.Ready, true)]
    public async Task Published_repair_settles_original_only_when_result_contains_recorded_resolution(
        bool containsResolution, string originalLane, bool netChange)
    {
        var (delivery, target) = CreateConflict();
        Link(delivery, target);
        // Moving a recovery round to Ready invalidates its active review subject.
        if (originalLane != TaskStates.Ready)
            ReviewSubjectStore.Write(_original.FolderPath, delivery);
        var ownership = new IntegrationConflictOwnership(_scanner);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance,
            new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance), utcNow: null, ownership);
        var lease = Claim(leases, _repair).Lease!;
        var resolution = ResolveConflict(lease);
        var git = new GitService(NullLogger<GitService>.Instance, _scanner, _configuration);
        Assert.True(ownership.RecordVerifiedResolution(_repair, lease.FencingToken, "develop", resolution, git, _root));
        leases.Release(new RunLeaseReleaseRequest(lease.TaskKey, lease.LeaseId, lease.FencingToken,
            lease.RunnerId, lease.AttemptId, lease.AuthorityEpoch, "resolution-release"));
        Assert.True(ContinuationBaseStore.Save(_repair.FolderPath, resolution));
        var redeliveryLease = Claim(leases, _repair).Lease!;
        Assert.NotEqual(lease.AttemptId, redeliveryLease.AttemptId);
        Git(_root, $"reset --hard {(containsResolution ? resolution.CommitSha : target)}");
        File.WriteAllText(Path.Combine(_root, "follow-up.txt"), "Follow-up delivery.");
        Git(_root, "add follow-up.txt");
        Git(_root, "commit -m follow-up");
        var resultSha = Git(_root, "rev-parse HEAD");
        const string resultRef = "refs/heads/results/redelivery";
        var redelivery = new ContinuationBaseRecord(resultRef, resultSha, "continue-round-result",
            redeliveryLease.AttemptId!, FixedTime, RetainUntilIntegrated: true);
        Assert.True(ownership.RecordVerifiedResolution(_repair, redeliveryLease.FencingToken,
            "develop", redelivery, git, _root));
        Assert.Equal(resolution, ownership.Owned(_repair, redeliveryLease.AttemptId!,
            redeliveryLease.FencingToken, "develop")?.Conflict.Resolution);
        ReviewSubjectStore.Write(_repair.FolderPath, delivery with
        {
            TaskKey = _repair.TaskKey, RunAttemptId = redeliveryLease.AttemptId!, FencingToken = redeliveryLease.FencingToken,
            ImmutableResultRef = resultRef, ResultSha = resultSha,
        });
        var repairTaskPath = Path.Combine(_repair.FolderPath, "task.json");
        var repairTask = JsonNode.Parse(File.ReadAllText(repairTaskPath))!.AsObject();
        repairTask["commits"] = JsonSerializer.SerializeToNode(new[]
        {
            new TaskCommitInfo { Sha = resultSha, RunAttemptId = redeliveryLease.AttemptId, ResultSha = resultSha, Branch = resultRef },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllText(repairTaskPath, repairTask.ToJsonString());
        Git(_root, $"push origin HEAD:{resultRef}");
        Git(_root, $"reset --hard {target}");
        if (netChange)
        {
            File.WriteAllText(Path.Combine(_root, "develop-only.txt"), "Develop moved on.");
            Git(_root, "add develop-only.txt");
            Git(_root, "commit -m advance-develop");
            Git(_root, "push origin develop");
        }

        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, _configuration);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var log = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var status = new TaskIntegrationStatusService(git, settings, log,
            NullLogger<TaskIntegrationStatusService>.Instance, conflicts: ownership);
        var mutations = new TaskMutationService(_scanner,
            new ClientIdentityStore(_configuration, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(_configuration, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance), NullLogger<TaskMutationService>.Instance);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var states = new TaskStateMachine(_scanner, NullLogger<TaskStateMachine>.Instance,
            timeline: timeline, integrationStatus: status);
        Assert.Equal(MoveJobStatus.Success, states.MoveJob(_original.Id, originalLane, _root).Status);
        Assert.NotNull(mutations.SavePendingIntent(_original.Id, ContinueModes.Continue,
            "Recover the integration.", "integration-conflict", null, _root));
        Assert.Contains("owned by card", leases.ConflictHold(_original, "develop"));
        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: new IntegrationPushQueue(), projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(new RepairGate()),
            taskMutations: mutations, taskScanner: _scanner, taskStates: states,
            refMutationLeases: new RefMutationLeaseService(), batchReservations: new BatchIntegrationReservationService());

        var integration = await runner.RunAsync("Fixture", _repair.Id, _repair.FolderPath, _root, "develop",
            CancellationToken.None, publicationFence: publish => { publish(); return true; }, reviewedResultSha: resultSha);

        Assert.True(integration.Outcome.IsSuccessfulIntegration(), integration.Error);
        Assert.Equal(integration.MergedSha, Git(_root, "rev-parse origin/develop"));
        if (netChange)
        {
            Assert.Equal(resultSha, git.GetNetChangeSource(_root, integration.MergedSha!));
            Assert.Equal(false, git.TryIsAncestor(_root, resolution.CommitSha, integration.MergedSha!));
            Assert.Equal(false, git.TryIsAncestor(_root, delivery.ResultSha, integration.MergedSha!));
            Assert.Equal("target\ndelivery", Git(_root, "show origin/develop:shared.txt"));
        }
        var original = _scanner.FindJob(_original.Id, _root)!;
        var publication = ownership.ReadPublication(original, "develop");
        Assert.Equal(originalLane == TaskStates.Ready ? null : delivery, ReviewSubjectStore.Read(original.FolderPath));
        if (!containsResolution)
        {
            Assert.Null(publication);
            Assert.Null(ownership.Owned(_repair, redeliveryLease.AttemptId!,
                redeliveryLease.FencingToken, "develop")?.Conflict.Candidate);
            Assert.Equal(originalLane, original.State);
            Assert.NotNull(original.PendingIntent);
            return;
        }

        Assert.NotNull(publication);
        Assert.Equal(integration.MergedSha, publication.Sha);
        Assert.Equal("repair-gate", publication.GateId);
        Assert.Equal(TaskStates.HumanReview, original.State);
        Assert.Null(original.PendingIntent);
        Assert.Null(original.CompletionClaim);
        Assert.DoesNotContain(_scanner.ScanAutomationJobsWithArchive(_root),
            card => card.Id == original.Id && card.State == TaskStates.Ready);
        var hold = leases.ConflictHold(original, "develop");
        Assert.Contains(publication.Sha, hold);
        Assert.Contains("Human Review", hold);
        var moved = Assert.Single(timeline.ReadAll(original.FolderPath), entry =>
            entry.Kind == TimelineEventKinds.LaneChanged && entry.Details?["to"] == TaskStates.HumanReview);
        Assert.Contains(_repair.Key, moved.Details!["reason"]);
        Assert.Contains(publication.Sha, moved.Details["reason"]);
        Assert.Contains(delivery.ResultSha, moved.Details["reason"]);

        var replay = await runner.RunAsync("Fixture", _repair.Id, _repair.FolderPath, _root, "develop",
            CancellationToken.None, publicationFence: publish => { publish(); return true; }, reviewedResultSha: resultSha);
        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, replay.Outcome);
        Assert.Equal(publication.Sha, replay.ContainmentSha);
        Assert.Single(timeline.ReadAll(original.FolderPath), entry =>
            entry.Kind == TimelineEventKinds.LaneChanged && entry.Details?["to"] == TaskStates.HumanReview);
    }

    private sealed class RepairGate : IBuildTestGateRunner
    {
        public Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request, IReadOnlyList<string>? changedFiles,
            BuildProfile? profile, PostStepMode mode, TimeSpan timeout, CancellationToken ct)
            => Task.FromResult(new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 10, "", "Repair gate passed.", true, false)
            {
                GateId = "repair-gate", ExpectedSha = request.ExpectedSha, TestedSha = request.ExpectedSha,
            });
    }

    [Theory, Trait("Category", "MachineBound")]
    [InlineData(null)]
    [InlineData(BuildTestGateVerdict.NotApplicable)]
    [InlineData(BuildTestGateVerdict.Ok)]
    public async Task Shared_receipt_for_a_contained_resolution_requires_a_passing_gate(BuildTestGateVerdict? verdict)
    {
        var (delivery, target) = CreateConflict();
        Link(delivery, target);
        var ownership = new IntegrationConflictOwnership(_scanner);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance,
            new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance), utcNow: null, ownership);
        var lease = Claim(leases, _repair).Lease!;
        var resolution = ResolveConflict(lease);
        var git = new GitService(NullLogger<GitService>.Instance, _scanner, _configuration);
        Assert.True(ownership.RecordVerifiedResolution(_repair, lease.FencingToken, "develop", resolution, git, _root));
        ReviewSubjectStore.Write(_repair.FolderPath, delivery with
        {
            TaskKey = _repair.TaskKey, RunAttemptId = resolution.AttemptId, FencingToken = lease.FencingToken,
            ImmutableResultRef = resolution.Ref, ResultSha = resolution.CommitSha,
        });
        Git(_root, $"push origin develop HEAD:{resolution.Ref}");
        if (verdict is { } recorded)
        {
            IntegrationGateReceipts.Record(_repair.FolderPath, IntegrationGateJournal.PreDevelopBuildGateStep,
                new BuildTestGateResult(recorded, 0, 10, "", "Fixture gate.", true, false)
                {
                    ExpectedSha = resolution.CommitSha, TestedSha = resolution.CommitSha,
                }, timeline: null);
        }
        else
        {
            var taskPath = Path.Combine(_repair.FolderPath, "task.json");
            var task = JsonNode.Parse(File.ReadAllText(taskPath))!.AsObject();
            task["integrationRecords"] = JsonSerializer.SerializeToNode(new[]
            {
                new TaskIntegrationRecord
                {
                    Id = "historical-verification", Classification = IntegrationRecordClasses.IntegratedVerified,
                    IntegrationBranch = "develop", IntegrationSha = resolution.CommitSha,
                },
            });
            File.WriteAllText(taskPath, task.ToJsonString());
        }
        var runner = new MergeIntoDevelopRunner(git,
            new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance),
            NullLogger<MergeIntoDevelopRunner>.Instance, taskScanner: _scanner);

        var result = await runner.RunAsync("Fixture", _repair.Id, _repair.FolderPath, _root,
            "develop", CancellationToken.None, reviewedResultSha: resolution.CommitSha);

        Assert.Equal(resolution.CommitSha, result.ContainmentSha);
        var projection = IntegrationVerificationStore.Read(_repair.FolderPath)!;
        Assert.Equal(IntegrationVerificationStates.Verified, projection.State);
        Assert.Equal(verdict?.ToString(), projection.GateVerdict);
        var shared = ownership.ReadPublication(_original, "develop");
        Assert.Equal(shared, ownership.ReadPublication(_repair, "develop"));
        Assert.Equal(verdict == BuildTestGateVerdict.Ok ? resolution.CommitSha : null, shared?.Sha);
    }

    private (ReviewSubjectRecord Delivery, string Target) CreateConflict(string path = "shared.txt")
    {
        var origin = Path.Combine(_root, "remote.git");
        Git(_root, $"init --bare \"{origin}\"");
        Git(_root, "init -b develop");
        Git(_root, "config user.email conflict@example.test");
        Git(_root, "config user.name Conflict");
        Git(_root, "commit --allow-empty -m initial");
        Git(_root, "checkout -b delivery");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, path))!);
        File.WriteAllText(Path.Combine(_root, path), "delivery\n");
        Git(_root, $"add {path}");
        Git(_root, "commit -m delivery");
        var delivery = _delivery with { ResultSha = Git(_root, "rev-parse HEAD") };
        Git(_root, "checkout develop");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, path))!);
        File.WriteAllText(Path.Combine(_root, path), "target\n");
        Git(_root, $"add {path}");
        Git(_root, "commit -m target");
        var target = Git(_root, "rev-parse HEAD");
        Git(_root, $"remote add origin \"{origin}\"");
        Git(_root, "push origin develop");
        return (delivery, target);
    }

    private ContinuationBaseRecord ResolveConflict(RunLeaseInfoDto lease, string path = "shared.txt")
    {
        Git(_root, "merge --no-commit --no-ff --strategy=ours delivery");
        File.WriteAllText(Path.Combine(_root, path), "target\ndelivery\n");
        Git(_root, $"add {path}");
        Git(_root, "commit -m resolved");
        return new ContinuationBaseRecord("refs/heads/results/repair", Git(_root, "rev-parse HEAD"),
            "continue-round-result", lease.AttemptId!, FixedTime, RetainUntilIntegrated: true);
    }

    private IntegrationConflictReport ChangeConflictTip()
    {
        File.AppendAllText(Path.Combine(_root, "shared.txt"), "new target edit\n");
        Git(_root, "add shared.txt");
        Git(_root, "commit -m changed-hunk");
        return new IntegrationConflictReport
        {
            IntegrationTipSha = Git(_root, "rev-parse HEAD"), ConflictedFiles = ["shared.txt"],
        };
    }

    [Theory, Trait("Category", "MachineBound")]
    [InlineData("shared.txt")]
    [InlineData("new-conflict.txt")]
    public async Task Restart_after_resolution_and_after_push_reconciles_the_same_receipt_on_both_cards(string changedPath)
    {
        var (delivery, target) = CreateConflict();
        Link(delivery, target);

        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var owner = new IntegrationConflictOwnership(_scanner);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, utcNow: null, owner);
        var lease = Claim(leases, _repair).Lease!;
        var resolution = ResolveConflict(lease);
        var resolutionSha = resolution.CommitSha;
        Assert.Null(owner.Owned(_repair, resolution.AttemptId, lease.FencingToken + 1, "develop"));
        var git = new GitService(NullLogger<GitService>.Instance, _scanner, _configuration);
        Assert.True(owner.RecordVerifiedResolution(_repair, lease.FencingToken, "develop", resolution, git, _root));

        var afterResolutionRestart = new IntegrationConflictOwnership(_scanner);
        var durable = afterResolutionRestart.Owned(_repair, resolution.AttemptId, lease.FencingToken, "develop")!.Value.Conflict;
        Assert.Equal(resolution, durable.Resolution);
        var approval = new ConflictPublication(resolutionSha, "gate-4364", "Exact tree passed.");
        Assert.True(afterResolutionRestart.Approve(_repair, durable, approval));
        Git(_root, "push origin develop");
        Assert.Null(afterResolutionRestart.ReadPublication(_original, "develop"));

        var runner = new MergeIntoDevelopRunner(git, new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance),
            NullLogger<MergeIntoDevelopRunner>.Instance, taskScanner: _scanner);
        var result = await runner.RunAsync("Fixture", _original.Id, _original.FolderPath, _root,
            "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, result.Outcome);
        Assert.Equal(approval.Sha, result.ContainmentSha);
        var afterPushRestart = new IntegrationConflictOwnership(_scanner);
        Assert.Equal(approval, afterPushRestart.ReadPublication(_original, "develop"));
        Assert.Equal(approval, afterPushRestart.ReadPublication(_repair, "develop"));
        Assert.Equal(resolutionSha, Git(_root, "rev-parse origin/develop"));
        var replay = await runner.RunAsync("Fixture", _repair.Id, _repair.FolderPath, _root,
            "develop", CancellationToken.None);
        Assert.Equal(approval.Sha, replay.ContainmentSha);
        Assert.False(Claim(leases, _original).Granted);
        Assert.False(Claim(leases, _repair).Granted);

        // An unrelated target change keeps the receipt. A change on a reported conflict path opens a distinct claim.
        var unrelated = Path.Combine(_root, "unrelated.txt");
        File.WriteAllText(unrelated, "unrelated\n");
        Git(_root, "add unrelated.txt");
        Git(_root, "commit -m unrelated");
        var unrelatedTip = Git(_root, "rev-parse HEAD");
        Assert.Contains("published", afterPushRestart.QueueHold(_original, delivery, "develop",
            new IntegrationConflictReport { IntegrationTipSha = unrelatedTip, ConflictedFiles = ["shared.txt"] }, git));
        File.AppendAllText(Path.Combine(_root, changedPath), "new target edit\n");
        Git(_root, $"add {changedPath}");
        Git(_root, "commit -m changed-hunk");
        var changedTip = Git(_root, "rev-parse HEAD");
        var supersededReplay = await runner.RunAsync("Fixture", _original.Id, _original.FolderPath, _root,
            "develop", CancellationToken.None, publicationFence: confirm =>
            {
                Assert.Null(afterPushRestart.QueueHold(_original, delivery, "develop",
                    new IntegrationConflictReport { IntegrationTipSha = changedTip, ConflictedFiles = [changedPath] }, git));
                confirm();
                return true;
            });
        Assert.Equal(AcceptedIntegrationFailureCodes.StaleAttempt, supersededReplay.FailureCode);
        Assert.Null(afterPushRestart.ReadPublication(_original, "develop"));
        // The repair follows the same newer conflict instead of the older receipt.
        Assert.Null(afterPushRestart.ReadPublication(_repair, "develop"));
        var newClaim = Claim(leases, _original);
        Assert.True(newClaim.Granted);
        Assert.False(Claim(leases, _repair).Granted);
        var newLease = newClaim.Lease!;
        var newResolution = ResolveConflict(newLease, changedPath);
        Assert.True(afterPushRestart.RecordVerifiedResolution(_original, newLease.FencingToken, "develop",
            newResolution, git, _root));
        var newConflict = afterPushRestart.Owned(_original, newResolution.AttemptId, newLease.FencingToken, "develop")!.Value.Conflict;
        Assert.Equal(changedTip, newConflict.TargetTip);
        Assert.Equal(newResolution, newConflict.Resolution);
        var newApproval = new ConflictPublication(newResolution.CommitSha, "gate-successor", "New tree passed.");
        Assert.True(afterPushRestart.Approve(_original, newConflict, newApproval));
        Git(_root, "push origin develop");
        Assert.True(afterPushRestart.Confirm(_original, newConflict, newApproval));
        Assert.Equal(newApproval, afterPushRestart.ReadPublication(_original, "develop"));
        Assert.Equal(newApproval, afterPushRestart.ReadPublication(_repair, "develop"));

        ReviewSubjectStore.Write(_original.FolderPath, delivery with { RunAttemptId = "new-delivery", ResultSha = Sha('d') });
        Assert.Null(afterPushRestart.ReadPublication(_original, "develop"));
    }

    private RunLeaseResponse Claim(RunLeaseService leases, TaskInfo card)
        => leases.GuardClaim(card, "develop", () => AcquireLease(leases, card));

    private static RunLeaseResponse AcquireLease(RunLeaseService leases, TaskInfo card)
        => leases.TryAcquire(new RunLeaseAcquireRequest(
            card.TaskKey, "runner", "Runner", "host", 1, "backend", 120, "repository"));

    private void Link(ReviewSubjectRecord delivery, string tip)
    {
        IntegrationConflictOwnership.WriteQuarantine(_original, new QuarantinedIntegrationDelivery(
            1, "repair-recorded", delivery, MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Conflict)
                with { PreviousIntegrationSha = tip }, "develop", ["shared.txt"], _repair.Id,
            _repair.CreationSource!, null));
        // The v1 quarantine also locates the original without a repair sidecar.
        foreach (var card in new[] { _original, _repair })
            Pin(card, delivery);
    }

    private static void Pin(TaskInfo card, ReviewSubjectRecord delivery)
        => Assert.True(ContinuationBaseStore.Save(card.FolderPath, new ContinuationBaseRecord(
            delivery.ImmutableResultRef!, delivery.ResultSha, "continue-round-result",
            delivery.RunAttemptId, FixedTime, RetainUntilIntegrated: true)));

    private TaskInfo Card(string id, string? source)
    {
        var folder = TaskStorageLayout.JobDir(_root, 4364, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key = id, title = id, state = TaskStates.Ready, creationSource = source,
        }));
        return new TaskInfo
        {
            Id = id, Key = id, TaskKey = TaskIdentity.CreateKey(_root, id), FolderPath = folder, WatchPath = _root, ProjectName = "Fixture",
            State = TaskStates.Ready, CreationSource = source,
        };
    }

    private static string Git(string path, string args)
    {
        using var process = Process.Start(new ProcessStartInfo("git", args)
        {
            WorkingDirectory = path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(10_000));
        Assert.True(process.ExitCode == 0, $"git {args}\n{output}\n{error}");
        return output.Trim();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
