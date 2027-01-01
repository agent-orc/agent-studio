using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

public sealed partial class TaskIntegrationStatusService
{
    private readonly DeliveryCardCache<CardStatusMemo> _cardStatuses = new(static card => new CardStatusMemo(card));
    private int _cardComputationCount;
    internal int CardComputationCount => Volatile.Read(ref _cardComputationCount);

    private sealed class CardStatusMemo
    {
        private readonly string _folder;
        private UnlinkedCard? _unlinked;
        public CardStatus? Status;

        public CardStatusMemo(TaskInfo card)
        {
            _folder = TaskListGitProjectionCache.NormalizePath(card.FolderPath);
            SidecarFileGeneration.TrackDeliveryInput(Path.Combine(_folder, "task.json"));
            SidecarFileGeneration.TrackDeliveryInput(ReviewSubjectStore.PathFor(_folder));
            SidecarFileGeneration.TrackDeliveryInput(IntegrationVerificationStore.PathFor(_folder));
            SidecarFileGeneration.TrackDeliveryInput(Path.Combine(_folder, PipelineExecutionLog.FileName));
        }

        public long ReadFolderVersion() => SidecarFileGeneration.FolderVersion(_folder);

        public ConflictPublication? ReadLinkedPublication(
            IntegrationConflictOwnership owner, TaskInfo job, string branch, long version)
        {
            var unlinked = Volatile.Read(ref _unlinked);
            if (unlinked?.Version == version) return null;

            // A linked card or a repair can read evidence from another folder.
            if (owner.HasPublicationLink(job)) return owner.ReadPublication(job, branch);
            Volatile.Write(ref _unlinked, new UnlinkedCard(version));
            return null;
        }
    }

    private sealed record UnlinkedCard(long Version);

    private readonly record struct CardInput(long FolderVersion, string? Root, string Branch,
        string? Origin, string? RepositoryVersion, ConflictPublication? Publication);

    private sealed record CardStatus(CardInput Input, CardIntegrationWork Work, RepoIntegration[] Reaches,
        TaskIntegrationStatus Result, VerificationEvidenceStage EvidenceStage, string? SharedEvidence)
    {
        public HumanReviewProjection? Projection;
        public FullCheckProjection? FullCheck;

        public bool MatchesReach(IReadOnlyDictionary<RepoBranchKey, RepoIntegration> current)
        {
            for (var i = 0; i < Work.Keys.Length; i++)
                if (!ReferenceEquals(Reaches[i], current[Work.Keys[i]])) return false;
            return true;
        }
    }

    private sealed record HumanReviewProjection(TaskIntegrationStatus Status,
        PostMergeAcceptanceEvidence? PostMerge, BatchGateRunRecord? Pending, DateTimeOffset BuiltAt, DateTimeOffset ExpiresAt);

    private TaskIntegrationStatus ProjectionStatus(TaskInfo job, CardStatus cached, VerificationEvidenceReads evidence)
    {
        var status = cached.Result;
        if (status.Status != IntegrationStatuses.Integrated
            || status.Verification is not { State: IntegrationVerificationStates.Unverified, Sha: { } tip } verification
            || !ReviewSubjectStore.IsValidResultSha(tip)
            || VerifyDefinitionPolicy.DescribesMissingDefinition(verification.Reason)) return status;

        var postMerge = evidence.PostMerge(job.ProjectName);
        var pending = cached.Input.Root is { } root && postMerge?.PendingWindow?.TipSha != tip
            ? evidence.PendingBatch(root, tip, job.ProjectName, status.IntegrationBranch) : null;
        var last = Volatile.Read(ref cached.Projection);
        var now = _clock.GetUtcNow();
        if (last is not null && last.PostMerge == postMerge && last.Pending == pending
            && now >= last.BuiltAt && now < last.ExpiresAt)
            return last.Status;

        var expiresAt = DateTimeOffset.MaxValue;
        var projected = WithAcceptanceReason(job, status, evidence, expires =>
        {
            if (expires < expiresAt) expiresAt = expires;
        });
        Volatile.Write(ref cached.Projection, new(projected, postMerge, pending, now, expiresAt));
        return projected;
    }

    private sealed record FullCheckProjection(PostMergeAcceptanceEvidence Evidence, TaskFullCheck? Check);

    /// <summary>
    /// AGT-5490: adds the newest green full check whose commit contains the
    /// delivery. It is a fact beside the verification verdict and never changes
    /// it, so a card the policy leaves to the Owner stays there.
    /// </summary>
    private TaskIntegrationStatus WithFullCheck(TaskInfo job, CardStatus cached, TaskIntegrationStatus status,
        VerificationEvidenceReads evidence)
    {
        if (status is not { Status: IntegrationStatuses.Integrated, ContainingPublishedTip: { } tip }
            || cached.Work.PrimaryKey?.Root is not { } root
            || evidence.PostMerge(job.ProjectName) is not { FullChecks.Count: > 0 } postMerge) return status;
        var known = Volatile.Read(ref cached.FullCheck);
        if (known is null || !ReferenceEquals(known.Evidence, postMerge))
        {
            var delivery = DeliveryContainmentPolicy.FullDeliverySha(status, CurrentReviewSubject(job)?.ResultSha ?? status.Sha);
            if (!ReviewSubjectStore.IsValidResultSha(delivery)) return status;
            try
            {
                var graph = VerificationGraph(root, tip);
                known = new(postMerge, postMerge.FullChecks.FirstOrDefault(check =>
                    DeliveryContainmentPolicy.TreeContainsDelivery(status, delivery!, graph.IsAncestor, check.TipSha)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Unknown is not a green check: the card then says nothing about one.
                SilentCatch.Note(ex, "TaskIntegrationStatusService: full check containment could not be read");
                return status;
            }
            Volatile.Write(ref cached.FullCheck, known);
        }
        return known.Check is { } check ? status with { FullCheck = check } : status;
    }

    private enum VerificationEvidenceStage { None, External, Published, PostMerge, BatchBase, BatchPublication, Unreadable }

    private sealed partial class VerificationEvidenceReads
    {

        private readonly Dictionary<(string Path, string Project, string Branch, string? Root, VerificationEvidenceStage Stage),
            string> _versions = new();
        private readonly Dictionary<string, BatchGatePublication?> _publications = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Batch, string Run), BatchGateRunVerdict?> _verdicts = new();

        private readonly Dictionary<string, bool> _evidenceFiles = new(FileSystemPathComparer.Instance);
        private readonly Dictionary<(string Project, string Root), string> _profiles = new();

        public bool Exists(string path)
            => _evidenceFiles.TryGetValue(path, out var exists) ? exists : _evidenceFiles[path] = File.Exists(path);

        public string Profile(string project, string root)
        {
            var key = (project, root);
            return _profiles.TryGetValue(key, out var digest) ? digest
                : _profiles[key] = BatchGatePilotService.GateProfile(owner._settings.Get(project).BuildProfile, root);
        }

        public BatchGatePublication? Publication(string id)
            => _publications.TryGetValue(id, out var found) ? found : _publications[id] = owner._batchGates.ReadPublication(id);

        public BatchGateRunVerdict? Verdict(string id, string run)
            => _verdicts.TryGetValue((id, run), out var found) ? found
                : _verdicts[(id, run)] = owner._batchGates.ReadVerdict(id, run);

        public string? Version(TaskInfo job, string branch, string? root, VerificationEvidenceStage stage)
        {
            if (stage is VerificationEvidenceStage.None or VerificationEvidenceStage.Unreadable) return null;
            var key = (job.WatchPath, job.ProjectName, branch, root, stage);
            if (_versions.TryGetValue(key, out var version)) return version;

            try
            {
                var fields = new List<string?> { JsonSerializer.Serialize(External(job.WatchPath)) };
                if (stage >= VerificationEvidenceStage.Published)
                    fields.Add(JsonSerializer.Serialize(Published(job.WatchPath)));
                if (stage >= VerificationEvidenceStage.PostMerge)
                    fields.Add(JsonSerializer.Serialize(PostMerge(job.ProjectName)));
                if (stage >= VerificationEvidenceStage.BatchBase)
                {
                    var verdicts = BaseVerdicts(job.ProjectName);
                    fields.Add(JsonSerializer.Serialize(verdicts.Select(record => new
                    {
                        Record = record,
                        EvidenceExists = Exists(record.EvidencePath),
                    })));
                    if (root is not null && verdicts.Count > 0)
                        fields.Add(Profile(job.ProjectName, root));
                }
                if (stage >= VerificationEvidenceStage.BatchPublication)
                {
                    foreach (var manifest in Manifests)
                    {
                        if (manifest.Scope.Project != job.ProjectName
                            || !IntegrationVerificationProjection.SameBranch(manifest.Scope.IntegrationBranch, branch)
                            || Publication(manifest.BatchId) is not { } publication) continue;
                        var verdict = Verdict(manifest.BatchId, publication.BatchRunId);
                        fields.Add(JsonSerializer.Serialize(new
                        {
                            manifest.BatchId, manifest.MembershipDigest, manifest.BaseSha, Publication = publication,
                            Verdict = verdict, EvidenceExists = verdict is not null && Exists(verdict.EvidencePath),
                        }));
                    }
                }
                version = CanonicalFields.Sha256Hex(fields.ToArray());
            }
            catch (OperationCanceledException) when (GitProcessBudget.Token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                SilentCatch.Note(ex, "Integration status cache: read shared evidence inputs");
                return null;
            }
            return _versions[key] = version;
        }
    }
}
