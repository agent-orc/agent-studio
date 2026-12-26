using System.Collections.Concurrent;
using AgentStudio.Security;

namespace AgentStudio.Git;

internal sealed record ServerCheckoutWarning(
    string Project, string Repository, string Branch, string Reason,
    int? LocalCommits, DateTimeOffset? OldestLocalCommit)
{
    internal DateTimeOffset ObservedAt { get; init; }

    internal string Describe(DateTimeOffset now)
    {
        var count = LocalCommits?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        var age = OldestLocalCommit is { } oldest
            ? $"{Math.Max(0, Math.Floor((now - oldest).TotalMinutes)):F0} minutes"
            : LocalCommits == 0 ? "none" : "unknown";
        return $"Checkout {Repository} cannot follow origin/{Branch}. Local commits: {count}. Oldest local commit: {age}. {Reason}";
    }
}

public sealed class ServerCheckoutFollower(
    GitService git,
    TaskScannerService scanner,
    ProjectSettingsService settings,
    RefMutationLeaseService leases,
    IConfiguration configuration,
    ILogger<ServerCheckoutFollower> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<(string Root, string Branch), ServerCheckoutWarning> _warnings = new();
    internal IReadOnlyList<ServerCheckoutWarning> Warnings() => _warnings.Values
        .OrderBy(item => item.Repository, StringComparer.Ordinal).ThenBy(item => item.Branch, StringComparer.Ordinal)
        .ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!SecurityProfiles.IsNetworked(configuration)) return;
        using var timer = new PeriodicTimer(SweepInterval);
        do
        {
            try { await SweepAsync(stoppingToken).ConfigureAwait(false); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "server-checkout-sweep-failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    internal async Task SweepAsync(CancellationToken ct)
    {
        var observed = new HashSet<(string Root, string Branch)>();
        foreach (var entry in scanner.GetWatchPaths())
        {
            ct.ThrowIfCancellationRequested();
            if (git.ResolveRepoRootForWatchPath(entry.Path) is not { } root
                || !IntegrationWorktreeProvider.HasUsableCheckout(root) || !git.HasOriginRemote(root))
                continue;
            var branch = git.ResolveDossierIntegrationBranch(root, settings.Get(entry.Name).IntegrationBranch);
            if (observed.Add((root, branch)))
                await FollowAsync(entry.Name, root, branch, ct).ConfigureAwait(false);
        }
        foreach (var key in _warnings.Keys.Where(key => !observed.Contains(key)))
            Clear(key);
    }

    internal async Task FollowAsync(string project, string root, string branch, CancellationToken ct)
    {
        var key = (root, branch);
        var now = DateTimeOffset.UtcNow;
        ServerCheckoutWarning? warning;
        try
        {
            using var fetchBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fetchBudget.CancelAfter(TimeSpan.FromSeconds(30));
            var damage = git.RepairCheckoutIntegrity(root, fetchBudget.Token);
            if (damage is not null)
            {
                _warnings.AddOrUpdate(key, new ServerCheckoutWarning(project, root, branch, damage, null, null)
                    { ObservedAt = now }, (_, previous) => new ServerCheckoutWarning(project, root, branch, damage, null, null)
                    { ObservedAt = previous.ObservedAt });
                return;
            }
            var fetch = git.FetchIntegrationBranch(root, branch, fetchBudget.Token);
            ct.ThrowIfCancellationRequested();
            var fetchError = fetch.Success && fetch.Outcome != IntegrationBranchSyncOutcome.NoRemote
                ? null : fetch.Error ?? $"Origin/{branch} is unavailable.";

            using var admission = CancellationTokenSource.CreateLinkedTokenSource(ct);
            admission.CancelAfter(TimeSpan.FromSeconds(2));
            RefMutationLeaseService.Lease? lease = null;
            try
            {
                if (fetchError is null)
                    lease = await leases.AcquireAsync(project, root, branch, admission.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && ex is OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "server-checkout-follow lease unavailable repo={Repo} branch={Branch}", root, branch);
            }
            using (lease)
                warning = git.FollowObservedServerCheckout(project, root, branch, fetchError, lease is not null, now);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "server-checkout-follow-failed repo={Repo} branch={Branch}", root, branch);
            warning = new ServerCheckoutWarning(project, root, branch, "The checkout could not be inspected.", null, null);
        }

        if (warning is null)
        {
            Clear(key);
            return;
        }
        _warnings.AddOrUpdate(key, warning with { ObservedAt = now },
            (_, previous) => warning with { ObservedAt = previous.ObservedAt });
    }

    private void Clear((string Root, string Branch) key)
        => _warnings.TryRemove(key, out _);
}
