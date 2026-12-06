using System.Collections.Concurrent;
using AgentStudio.Pipeline;
using AgentStudio.Shared;

namespace AgentStudio.Git;

public partial class GitService
{
    private static readonly TimeSpan PublicationPollInterval = TimeSpan.FromSeconds(5);

    private sealed class PublicationObservation
    {
        internal DateTimeOffset NextFetch;
        internal string? LocalTip;
        internal (long Length, long Ticks) Config;
        internal string? PublishedTip;
    }

    private readonly ConcurrentDictionary<(string CommonDirectory, string Branch), PublicationObservation>
        _publicationObservations = new();
    private readonly GenerationSingleFlightCache<bool?> _observedContainment = new(maxEntries: 8192);

    internal readonly record struct PublishedTipObservation(string? Tip, bool Fetched);

    /// <summary>Shares a recent fetch between polls and identifies a fetch made by this pass.</summary>
    internal PublishedTipObservation ObservePublishedIntegrationTip(string root, string branch, CancellationToken ct = default,
        TimeProvider? timeProvider = null)
    {
        if (!GitRefFiles.IsPlainRefName($"refs/remotes/origin/{branch}")
            || GitRefFiles.CommonDirectory(root) is not { } common)
            return new(FetchPublishedIntegrationTip(root, branch, ct), Fetched: true);

        var observation = _publicationObservations.GetOrAdd((common, branch), _ => new());
        lock (observation)
        {
            ct.ThrowIfCancellationRequested();
            var trackingRef = $"refs/remotes/origin/{branch}";
            var state = GitRefFiles.TryResolve(root, trackingRef, out var localTip);
            var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
            var configPath = Path.Combine(common, "config");
            var config = FileStamp(configPath);
            if (state != GitRefFileAnswer.Unknown && now < observation.NextFetch && config == observation.Config
                && string.Equals(localTip, observation.LocalTip, StringComparison.Ordinal))
                return new(observation.PublishedTip, Fetched: false);

            var published = FetchPublishedIntegrationTip(root, branch, ct);
            var tracked = GitRefFiles.TryResolve(root, trackingRef, out var after);
            // Reuse the success only when Git and the local tracking file agree.
            // A failed observation can be retried at the next polling interval.
            observation.NextFetch = tracked != GitRefFileAnswer.Unknown
                && (published is null || string.Equals(published, after, StringComparison.Ordinal))
                ? now + PublicationPollInterval : default;
            observation.Config = config;
            observation.LocalTip = after;
            observation.PublishedTip = published;
            return new(published, Fetched: true);
        }
    }

    internal string? FetchPublishedIntegrationTip(string root, string branch, CancellationToken ct = default)
    {
        var fetched = FetchIntegrationBranch(root, branch, ct);
        return fetched.Success && fetched.Outcome != IntegrationBranchSyncOutcome.NoRemote
            ? GetBranchTip(root, $"refs/remotes/origin/{branch}") : null;
    }

    internal bool IsObservedDeliveryPublished(string root, string delivery, string tip, bool exactCommit = false)
    {
        if (!ReviewSubjectStore.IsValidResultSha(delivery) || !ReviewSubjectStore.IsValidResultSha(tip))
            return false;
        var common = GitRefFiles.CommonDirectory(root);
        bool? Read() => exactCommit ? TryIsAncestor(root, delivery, tip) : TryIsDeliveryPublished(root, delivery, tip);
        // Shallow history and worktree-specific grafts can change ancestry at fixed SHAs.
        if (common is null || File.Exists(Path.Combine(common, "shallow"))
            || File.Exists(Path.Combine(common, "info", "grafts"))
            || Directory.Exists(Path.Combine(common, "refs", "replace")))
            return Read() == true;
        GitProcessBudget.Token.ThrowIfCancellationRequested();
        // A packed-ref rewrite can install or remove a replacement without
        // changing either SHA. Local merge-driver config also affects merge-tree.
        var packed = FileStamp(Path.Combine(common, "packed-refs"));
        var config = FileStamp(Path.Combine(common, "config"));
        return _observedContainment.GetOrCreateVersioned(
            $"{common}\0{delivery}\0{exactCommit}", $"{tip}:{packed}:{config}",
            value => value.HasValue ? TimeSpan.FromMinutes(10) : TimeSpan.Zero,
            Read) == true;
    }

    private static (long Length, long Ticks) FileStamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? (file.Length, file.LastWriteTimeUtc.Ticks) : default;
    }
}
