using System.Collections.Concurrent;
using AgentStudio.Security;

namespace AgentStudio.Git;

public sealed record ManagedRepositoryMutationResult(
    bool Success,
    bool Changed,
    bool DidCommit,
    string? CommitSha,
    bool PushQueued,
    string? Error,
    bool PreflightBlocked = false,
    bool PreconditionFailed = false)
{
    public static ManagedRepositoryMutationResult Failed(string error, bool preflightBlocked = false) =>
        new(false, false, false, null, false, error, preflightBlocked);
}

/// <summary>
/// Commit boundary for backend-owned writes to tracked project-repository
/// files. The write and its path-scoped commit share one repository gate. A
/// commit failure restores the bounded paths to HEAD, so the backend never
/// strands its own uncommitted mutation in an integration checkout. A commit
/// that will be pushed first fast-forwards the checked-out branch to its
/// published tip under the project's ref lease (AGT-4759), so it lands on top
/// of origin instead of on a branch that card integrations left behind.
/// </summary>
public sealed class ManagedRepositoryMutationService
{
    public const string ManagedWriteTrailer = "Agent-Studio-Operation: managed-write";
    public const string ConceptAcceptancePrefix = "concept-accepted-";
    public const string ConceptAcceptanceTrailer = "Agent-Studio-Operation: concept-accepted";
    public const string DocumentKeyOperationId = "workbench-key-discovery";
    public const string DocumentKeyCommitTrailer = "Agent-Studio-Operation: workbench-key-discovery";
    /// <summary>Operation ids of Dossier decision-receipt writes start with this (AGT-3703).</summary>
    public const string DecisionReceiptOperationPrefix = "workbench-decision-";
    public const string DecisionReceiptCommitTrailer = "Agent-Studio-Operation: workbench-decision";
    private static readonly ConcurrentDictionary<string, object> RepositoryGates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly TimeSpan PublishedTipLeaseWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PublishedTipFetchBudget = TimeSpan.FromSeconds(60);

    private readonly GitService _git;
    private readonly ProjectSettingsService? _settings;
    private readonly WorkspaceArtifactPushQueue? _pushQueue;
    private readonly ILogger<ManagedRepositoryMutationService>? _logger;
    private readonly RefMutationLeaseService? _refLeases;
    private readonly IConfiguration? _configuration;

    public ManagedRepositoryMutationService(
        GitService git,
        ProjectSettingsService? settings = null,
        WorkspaceArtifactPushQueue? pushQueue = null,
        ILogger<ManagedRepositoryMutationService>? logger = null,
        RefMutationLeaseService? refLeases = null,
        IConfiguration? configuration = null)
    {
        _git = git;
        _settings = settings;
        _pushQueue = pushQueue;
        _logger = logger;
        _refLeases = refLeases;
        _configuration = configuration;
    }

    /// <param name="precondition">
    /// Runs inside the repository gate before <paramref name="write"/>; a non-null
    /// reason refuses the mutation with <see cref="ManagedRepositoryMutationResult.PreconditionFailed"/>.
    /// </param>
    /// <param name="recoverDirtyPath">
    /// Optional proof that an already-dirty target belongs to an interrupted
    /// invocation. Runs under the repository gate before the write.
    /// </param>
    public ManagedRepositoryMutationResult Execute(
        string projectName,
        string repositoryRoot,
        string operationId,
        string commitMessage,
        IReadOnlyCollection<string> repositoryRelativePaths,
        Action write,
        bool requireCleanCheckoutAndPush = false,
        Func<string?>? precondition = null,
        Func<string, bool>? recoverDirtyPath = null)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (string.IsNullOrWhiteSpace(repositoryRoot) || !Directory.Exists(repositoryRoot))
            return ManagedRepositoryMutationResult.Failed("Project repository does not exist.", requireCleanCheckoutAndPush);

        var paths = repositoryRelativePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizePath)
            .Distinct(PathComparer)
            .OrderBy(path => path, PathComparer)
            .ToArray();
        if (paths.Length == 0)
            return ManagedRepositoryMutationResult.Failed("No repository paths were supplied for the mutation.");

        var root = Path.GetFullPath(repositoryRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        lock (RepositoryGate(root))
        {
            var before = _git.GetStatusForRepoRoot(root);
            if (before.IsRepo && before.Error != null)
                return ManagedRepositoryMutationResult.Failed(
                    $"Project repository status could not be read: {before.Error}", requireCleanCheckoutAndPush);
            if (requireCleanCheckoutAndPush)
            {
                if (!before.IsRepo)
                    return ManagedRepositoryMutationResult.Failed("Project checkout is not a git repository.", true);
                if (before.Files.Count > 0)
                    return ManagedRepositoryMutationResult.Failed(
                        $"Project checkout has pre-existing changes: {string.Join(", ", before.Files.Select(file => file.Path))}.", true);
                if (_pushQueue == null)
                    return ManagedRepositoryMutationResult.Failed("Repository push queue is unavailable.", true);
                if (string.IsNullOrWhiteSpace(before.Branch) || before.Branch == "HEAD")
                    return ManagedRepositoryMutationResult.Failed("Project checkout has no writable branch.", true);
                if (_git.RepositoryWriteLockReason(root, before.Branch) is { } lockReason)
                    return ManagedRepositoryMutationResult.Failed(lockReason, true);
                if (_settings != null && AutoPushStrategies.Normalize(_settings.Get(projectName).AutoPushStrategy)
                    == AutoPushStrategies.Never)
                    return ManagedRepositoryMutationResult.Failed("Project auto-push is disabled.", true);
            }
            if (before.IsRepo)
            {
                var alreadyDirty = RepositoryStatusPathPolicy.CoveredPaths(
                    before.Files.Select(file => file.Path), paths, PathComparer);
                var foreignChanges = recoverDirtyPath is null ? alreadyDirty :
                    alreadyDirty.Where(path => !recoverDirtyPath(path)).ToArray();
                if (foreignChanges.Count > 0)
                {
                    return ManagedRepositoryMutationResult.Failed(
                        $"Refusing to overwrite pre-existing changes: {string.Join(", ", foreignChanges)}.");
                }
            }

            var pushRequest = before.IsRepo
                ? PushRequest(projectName, root, operationId, before.Branch, requireCleanCheckoutAndPush)
                : null;
            if (pushRequest != null
                && SyncToPublishedTip(projectName, root, pushRequest.TargetBranch, paths, operationId) is { } stale)
                return ManagedRepositoryMutationResult.Failed(stale) with { PreconditionFailed = true };

            // Compare-and-write: the caller's check of the current file state runs
            // under the same gate as the write, so no other managed write lands between.
            if (precondition?.Invoke() is { } refusal)
                return ManagedRepositoryMutationResult.Failed(refusal) with { PreconditionFailed = true };

            try
            {
                write();
            }
            catch (Exception ex)
            {
                if (before.IsRepo) RestoreAfterFailure(root, paths, operationId);
                return ManagedRepositoryMutationResult.Failed(ex.Message);
            }

            // Non-git fixtures and local exported docs still use the same write
            // services, but there is no versioned mutation to record there.
            if (!before.IsRepo)
                return new ManagedRepositoryMutationResult(true, true, false, null, false, null);

            var afterWrite = _git.GetStatusForRepoRoot(root);
            if (!afterWrite.IsRepo || afterWrite.Error != null)
            {
                var cleanup = RestoreAfterFailure(root, paths, operationId);
                var suffix = cleanup.Success ? string.Empty : $" Cleanup also failed: {cleanup.Error}";
                return ManagedRepositoryMutationResult.Failed(
                    $"Project repository status became unavailable after the write: {afterWrite.Error ?? "not a git repository"}.{suffix}".Trim());
            }
            var changed = RepositoryStatusPathPolicy.CoveredPaths(
                afterWrite.Files.Select(file => file.Path), paths, PathComparer).Where(path =>
                    Path.Exists(Path.Combine(root, path)) || _git.FileExistsAtCommit(root, "HEAD", path)).ToArray();
            if (changed.Length == 0)
                return new ManagedRepositoryMutationResult(true, false, false, null, false, null);

            var intent = pushRequest == null ? null : _pushQueue!.Prepare(pushRequest);
            if (pushRequest != null && intent == null)
            {
                var cleanup = RestoreAfterFailure(root, paths, operationId);
                var suffix = cleanup.Success ? string.Empty : $" Cleanup also failed: {cleanup.Error}";
                return ManagedRepositoryMutationResult.Failed(
                    $"Managed repository push obligation could not be persisted before commit.{suffix}");
            }
            var recordedMessage = operationId == DocumentKeyOperationId
                ? $"{commitMessage}\n\n{DocumentKeyCommitTrailer}"
                : operationId.StartsWith(DecisionReceiptOperationPrefix, StringComparison.Ordinal)
                    ? $"{commitMessage}\n\n{DecisionReceiptCommitTrailer}"
                    : operationId.StartsWith(ConceptAcceptancePrefix, StringComparison.Ordinal)
                        ? $"{commitMessage}\n\n{ConceptAcceptanceTrailer}"
                        : $"{commitMessage}\n\n{ManagedWriteTrailer}";
            if (intent != null) recordedMessage += $"\n\n{intent.Marker}";
            var commit = _git.CommitPaths(root, recordedMessage, changed);
            if (!commit.Success || string.IsNullOrWhiteSpace(commit.Sha))
            {
                // Retain the intent on an ambiguous Git failure: a commit may
                // have landed before its process outcome or SHA read was lost.
                var cleanup = RestoreAfterFailure(root, paths, operationId);
                var suffix = cleanup.Success ? string.Empty : $" Cleanup also failed: {cleanup.Error}";
                return ManagedRepositoryMutationResult.Failed(
                    $"Managed repository commit failed: {commit.Error ?? "unknown git error"}.{suffix}".Trim());
            }

            var fullSha = _git.ReadHeadShaAt(root) ?? commit.Sha!;
            var pushQueued = pushRequest != null && _pushQueue!.Enqueue(pushRequest with { Sha = fullSha });
            if (pushQueued && intent != null) CompleteIntent(intent);
            var pushError = pushRequest != null && !pushQueued
                ? "Managed repository commit exists locally, but its exact-SHA push obligation could not be persisted. The durable intent remains for recovery."
                : null;
            _logger?.LogInformation(
                "managed-repository-mutation committed project={Project} operation={Operation} sha={Sha} paths={Paths} pushQueued={PushQueued}",
                projectName, operationId, fullSha, string.Join(",", paths), pushQueued);
            return new ManagedRepositoryMutationResult(
                pushError == null, true, true, fullSha, pushQueued, pushError);
        }
    }

    private WorkspaceArtifactPushRequest? PushRequest(string projectName, string repositoryRoot, string operationId,
        string? knownBranch, bool required)
    {
        if (_pushQueue == null) return null;

        // Live Dossier writes have their own publication obligation. Task
        // auto-push preferences govern coding deliveries and other artifacts.
        if (DossierPublicationPolicy.IsDossierWrite(operationId)
            && _configuration is not null && SecurityProfiles.IsNetworked(_configuration)
            && _git.HasOriginRemote(repositoryRoot))
            return new WorkspaceArtifactPushRequest(repositoryRoot, operationId,
                _git.ResolveDossierIntegrationBranch(repositoryRoot, _settings?.Get(projectName).IntegrationBranch),
                Project: projectName);

        var strategy = AutoPushStrategies.AlwaysImmediate;
        if (_settings != null && !required)
        {
            try { strategy = AutoPushStrategies.Normalize(_settings.Get(projectName).AutoPushStrategy); }
            catch (Exception ex)
            {
                SilentCatch.Note(ex, "ManagedRepositoryMutationService: project auto-push settings defaulted to immediate.");
            }
        }
        if (strategy == AutoPushStrategies.Never) return null;

        var branch = knownBranch ?? _git.ReadCurrentBranchAt(repositoryRoot);
        if (string.IsNullOrWhiteSpace(branch) || branch == "HEAD")
        {
            _logger?.LogWarning(
                "managed-repository-mutation push skipped because HEAD is detached project={Project} operation={Operation}",
                projectName, operationId);
            return null;
        }

        return new WorkspaceArtifactPushRequest(
            repositoryRoot,
            operationId,
            TargetBranch: branch,
            Project: projectName);
    }

    /// <summary>
    /// Fast-forwards the checked-out branch to origin under the project's ref
    /// lease. A failed or skipped sync leaves the commit on the local branch;
    /// the push worker then replays it onto origin. Returns a refusal when the
    /// fast-forward changed one of <paramref name="paths"/>: the caller built
    /// its write from the older content and must read it again.
    /// </summary>
    private string? SyncToPublishedTip(string projectName, string root, string branch,
        IReadOnlyCollection<string> paths, string operationId)
    {
        RefMutationLeaseService.Lease? lease = null;
        try
        {
            if (_refLeases != null)
            {
                using var admission = new CancellationTokenSource(PublishedTipLeaseWait);
                lease = _refLeases.AcquireAsync(projectName, _git.RepositoryToplevel(root), branch, admission.Token)
                    .GetAwaiter().GetResult();
            }
            using var fetchBudget = new CancellationTokenSource(PublishedTipFetchBudget);
            var sync = _git.FastForwardCheckoutToPublished(root, branch, paths, fetchBudget.Token);
            if (!sync.Success)
            {
                _logger?.LogWarning(
                    "managed-repository-mutation published-tip sync skipped project={Project} operation={Operation} branch={Branch} reason={Reason}",
                    projectName, operationId, branch, sync.Error);
                return null;
            }
            if (sync.Moved)
                _logger?.LogInformation(
                    "managed-repository-mutation fast-forwarded project={Project} operation={Operation} branch={Branch} from={From} to={To}",
                    projectName, operationId, branch, sync.PreviousTip, sync.PublishedTip);
            return sync.ChangedPaths.Count == 0
                ? null
                : $"The checkout moved to the published {branch}, which changed {string.Join(", ", sync.ChangedPaths)}. Read the current content and retry the write.";
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            // RepositoryHoldException is an IOException: a handoff owns the ref.
            _logger?.LogWarning(ex,
                "managed-repository-mutation published-tip sync skipped project={Project} operation={Operation} branch={Branch}",
                projectName, operationId, branch);
            return null;
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private void CompleteIntent(WorkspaceArtifactPushIntent intent)
    {
        try { _pushQueue!.CompleteIntent(intent); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A retained intent is safe: replay identifies its exact marked commit
            // and checks origin containment before acknowledging it again.
            _logger?.LogWarning(ex, "managed-repository-mutation intent cleanup deferred repo={Repo}", intent.Request.RepositoryRoot);
        }
    }

    private GitWorktreeResult RestoreAfterFailure(
        string repositoryRoot,
        IReadOnlyCollection<string> paths,
        string operationId)
    {
        var restored = _git.RestorePathsToHead(repositoryRoot, paths);
        if (!restored.Success)
        {
            _logger?.LogError(
                "managed-repository-mutation cleanup failed operation={Operation} repo={Repo} paths={Paths} error={Error}",
                operationId, repositoryRoot, string.Join(",", paths), restored.Error);
        }
        return restored;
    }

    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim().TrimStart('/');

    internal static object RepositoryGate(string root) => RepositoryGates.GetOrAdd(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), static _ => new object());

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
}
