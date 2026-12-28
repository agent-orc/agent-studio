using System.Collections.Concurrent;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Deploy;

/// <summary>
/// The one product-state read (AGT-4785) for cards, documents and repository
/// paths. A background refresh publishes, per project someone asked about,
/// the delivery facts and a commit-keyed path history; a read only filters
/// and projects them, so it never starts Git and never asks per row.
/// </summary>
public sealed class ProductStateService(DeployService deploy, StudioReleasesService studio, GitService git,
    ProjectSettingsService settings, TaskScannerService scanner, ProjectDocsService docs, TimeProvider clock,
    ILogger<ProductStateService> logger)
{
    /// <summary>A project nobody asked about for this long leaves the refresh set and memory.</summary>
    internal static readonly TimeSpan IdleEviction = TimeSpan.FromHours(1);
    internal const int MaxProjects = 16;
    /// <summary>History window of one full path read; older changes read as unknown.</summary>
    internal const int HistoryLimit = 50_000;
    internal const int ReleaseLimit = 200;
    private const int ReachabilityLimit = 200_000;

    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ProductVersionFacts> _versions = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);

    private sealed class Slot
    {
        public readonly object Gate = new();
        public readonly PathHistoryBuilder Paths = new();
        public readonly HashSet<string> Unreadable = new(StringComparer.OrdinalIgnoreCase);
        public ProductStateFacts? Facts;
        /// <summary>Why the last refresh failed; a project without facts answers unavailable with it.</summary>
        public string? Failure;
        public DateTime LastRequestedUtc;
    }

    /// <param name="includeReleases">Lists every deploy release with its product version (the mapping).</param>
    public ProductStateResponse Read(string project, IReadOnlyList<string> cards, IReadOnlyList<string> documents,
        IReadOnlyList<string> paths, bool includeReleases = false)
    {
        var slot = Want(project);
        var facts = Volatile.Read(ref slot.Facts);
        if (facts is null)
            return Volatile.Read(ref slot.Failure) is { } failure
                ? new ProductStateResponse(project, ProductStateAvailability.Unavailable, failure,
                    null, null, null, [], [], [], [], [])
                : new ProductStateResponse(project, ProductStateAvailability.Warming,
                    "Delivery facts are warming up. The background refresh reads them within seconds.",
                    null, null, null, [], [], [], [], []);
        var tasks = cards.Count + documents.Count == 0 ? [] : scanner.ScanAllJobsWithArchive()
            .Where(task => string.Equals(task.ProjectName, project, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var byKey = tasks.Where(task => !string.IsNullOrWhiteSpace(task.Key))
            .GroupBy(task => task.Key!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var cardEntries = cards.Select(key =>
            ProductStateProjection.Card(facts, key, byKey.GetValueOrDefault(key) is { } task
                ? new ProductCardFact(task.Key!, task.Title, task.State, task.Dossier?.Environments ?? [])
                : null)).ToArray();
        var published = documents.Count == 0 ? [] : docs.GetPublishedWikiWorkbenches(project);
        var documentEntries = documents.Select(reference =>
        {
            var item = published.FirstOrDefault(candidate => candidate.Valid && Matches(candidate, reference));
            if (item is null)
                return new ProductStateEntry(reference, ProductStateProjection.DocumentKind, ProductStates.Unknown,
                    null, false, [], []);
            var cardList = DossierCardsService.Project(project, item, tasks, task => SpawnedTaskLedger.Read(task.FolderPath));
            var members = cardList.Cards
                .Select(card => new ProductCardFact(card.Key, card.Title, card.Lane, card.Environments))
                .Concat(PlannedSlices(item, cardList)).ToArray();
            var descriptor = DescriptorPath(item.EntryPath);
            var files = descriptor is not null && facts.Paths?.Changes(descriptor).Count > 0
                ? new[] { item.EntryPath, descriptor } : new[] { item.EntryPath };
            return ProductStateProjection.Document(facts, reference, item.Key, item.Title, item.EntryPath, members, files);
        }).ToArray();
        var pathEntries = paths.Select(path => ProductStateProjection.File(facts, path)).ToArray();
        return new ProductStateResponse(project,
            facts.Detail is null ? ProductStateAvailability.Complete : ProductStateAvailability.Partial, facts.Detail,
            facts.ComputedAtUtc, facts.Branch, facts.Tip, facts.Environments,
            includeReleases
                ? facts.Releases.Select(item => item.Release).OrderByDescending(item => item.CreatedAtUtc)
                    .ThenByDescending(item => item.Id, StringComparer.Ordinal).ToArray()
                : [],
            cardEntries, documentEntries, pathEntries);
    }

    /// <summary>The published environments of every deployed card; null while the project's facts are not there yet.</summary>
    internal IReadOnlyDictionary<string, CardDeploymentView>? CardViews(string project) => Volatile.Read(ref Want(project).Facts)?.CardViews;

    /// <summary>Projects asked about recently; the worker refreshes these.</summary>
    internal IReadOnlyList<string> Wanted()
    {
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var (name, slot) in _slots)
            if (now - slot.LastRequestedUtc > IdleEviction) _slots.TryRemove(name, out _);
        return _slots.Keys.ToArray();
    }

    internal Task<bool> WaitForRequestAsync(TimeSpan timeout, CancellationToken cancellationToken)
        => _signal.WaitAsync(timeout, cancellationToken);

    /// <summary>Reads Git and the deploy records of one project and publishes its facts.</summary>
    public void Refresh(string project)
    {
        var slot = _slots.GetOrAdd(project, _ => new Slot { LastRequestedUtc = clock.GetUtcNow().UtcDateTime });
        lock (slot.Gate)
        {
            var problems = new List<string>();
            var repo = git.ResolveRepoRootForProject(project);
            string? branch = null, tip = null;
            if (repo is not null)
            {
                branch = git.ResolveIntegrationReadRef(repo, settings.Get(project).IntegrationBranch);
                tip = string.IsNullOrWhiteSpace(branch) ? null : git.GetBranchTip(repo, branch);
            }
            if (repo is null || tip is null) problems.Add("The integration branch is unavailable.");
            else if (!string.Equals(slot.Paths.Tip, tip, StringComparison.OrdinalIgnoreCase))
            {
                slot.Unreadable.Clear();
                var previous = slot.Paths.Tip;
                var advance = previous is not null && git.TryIsAncestor(repo, previous, tip) == true;
                var commits = advance ? git.ListPathChanges(repo, tip, previous) : ListHistory(repo, tip);
                if (commits is null) problems.Add("The path history of the integration branch could not be read.");
                else if (advance) slot.Paths.Advance(tip, commits);
                else slot.Paths.Reset(tip, commits);
            }

            // The cap keeps the newest releases; the order is stated here, not inherited from the reader.
            var releases = (deploy.Releases(project) ?? [])
                .OrderByDescending(release => release.CreatedAtUtc)
                .ThenByDescending(release => release.Id, StringComparer.Ordinal)
                .Take(ReleaseLimit).ToArray();
            if (repo is not null && slot.Paths.Tip is not null)
            {
                foreach (var commit in releases.Select(release => release.CommitSha)
                             .Distinct(StringComparer.OrdinalIgnoreCase)
                             .Where(commit => !slot.Paths.HasReachable(commit) && !slot.Unreadable.Contains(commit)))
                {
                    var reachable = git.ListRevisions(repo, commit, null, ReachabilityLimit);
                    // An empty or truncated walk cannot support a negative answer.
                    if (reachable.Count == 0 || reachable.Count >= ReachabilityLimit) slot.Unreadable.Add(commit);
                    else slot.Paths.AddReachable(commit, reachable);
                }
                if (slot.Unreadable.Count > 0)
                    problems.Add($"The history of {slot.Unreadable.Count} release commit(s) is not in the repository.");
            }
            // A commit the reachability walk could not read is not asked for its version again until the tip moves.
            var productReleases = releases.ToDictionary(release => release.Id,
                release => ToProduct(repo, release, slot.Unreadable), StringComparer.Ordinal);

            var environments = (deploy.Status(project) ?? [])
                .Where(status => status.Environment.Kind != EnvironmentKinds.Preview && status.Tenant is null)
                .OrderBy(status => status.Environment.Order)
                .Select(status => new ProductEnvironment(status.Environment.Id, status.Environment.Name,
                    status.Environment.Kind, status.Environment.Order,
                    status.CurrentRelease is { } current
                        ? productReleases.GetValueOrDefault(current.Id) ?? ToProduct(repo, current, slot.Unreadable) : null,
                    status.CurrentRelease is null ? null
                        : status.Instance?.LiveSinceUtc ?? EnvironmentStatusProjection.LastSucceeded(
                            deploy.Deployments(project, status.Environment.Id) ?? [])?.FinishedAtUtc))
                .ToArray();
            var cardViews = (deploy.Cards(project) ?? [])
                .GroupBy(view => view.CardKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var studioCards = studio.IsSource(project) && studio.View is { } view
                ? view.CardStates : new Dictionary<string, StudioCardLiveState>();
            var facts = new ProductStateFacts(project, clock.GetUtcNow().UtcDateTime, branch, tip ?? slot.Paths.Tip,
                environments,
                releases.Select(release => new ProductReleaseFact(productReleases[release.Id], release.CardKeys)).ToArray(),
                cardViews, studioCards,
                environments.Any(item => item.Id == InstanceDeployService.EnvironmentId) ? InstanceDeployService.EnvironmentId : null,
                slot.Paths.Tip is null ? null : slot.Paths.Snapshot(),
                problems.Count == 0 ? null : string.Join(" ", problems));
            Volatile.Write(ref slot.Facts, facts);
            Volatile.Write(ref slot.Failure, null);
        }
    }

    /// <summary>Refreshes every wanted project; one failure leaves the others and the last facts in place.</summary>
    internal void RefreshWanted()
    {
        foreach (var project in Wanted())
        {
            try { Refresh(project); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The last facts stay; a project without any reads as unavailable until a refresh succeeds.
                if (_slots.TryGetValue(project, out var slot))
                    Volatile.Write(ref slot.Failure, "Delivery facts could not be read. The background refresh retries every minute.");
                logger.LogWarning(exception, "Product state of {Project} could not be refreshed", project);
            }
        }
    }

    private Slot Want(string project)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (!_slots.ContainsKey(project) && _slots.Count >= MaxProjects)
        {
            var oldest = _slots.MinBy(item => item.Value.LastRequestedUtc);
            _slots.TryRemove(oldest.Key, out _);
        }
        var slot = _slots.GetOrAdd(project, _ => new Slot());
        var first = slot.LastRequestedUtc == default;
        slot.LastRequestedUtc = now;
        if (first) _signal.Release();
        return slot;
    }

    private IReadOnlyList<Git.PathChangeCommit>? ListHistory(string repo, string tip)
    {
        var window = git.ListRevisions(repo, tip, null, HistoryLimit + 1);
        // A repository longer than the window reads only its newest commits.
        return window.Count > HistoryLimit ? git.ListPathChanges(repo, tip, window[^1]) : git.ListPathChanges(repo, tip, null);
    }

    private ProductRelease ToProduct(string? repo, Release release, IReadOnlySet<string> unreadable)
    {
        ProductVersionFacts? version = null;
        if (repo is not null && !unreadable.Contains(release.CommitSha)
            && !_versions.TryGetValue(release.CommitSha, out version))
        {
            version = git.ReadProductVersion(repo, release.CommitSha);
            if (version is not null) _versions[release.CommitSha] = version;
        }
        return new ProductRelease(release.Id, release.Version, release.CommitSha, release.CreatedAtUtc,
            version?.Version, version?.Tag, version?.CommitsAfterTag);
    }

    /// <summary>
    /// Implementation slices of an open document that have no card yet: planned
    /// cards that carry the environments their slice names. A documented or
    /// archived document left its uncut slices behind on purpose.
    /// </summary>
    internal static IEnumerable<ProductCardFact> PlannedSlices(WorkbenchListItem item, DossierCardList cards)
    {
        if (item.Status is "documented" or "archived") return [];
        var cut = cards.Cards.Where(card => card.ImplementationIndex is not null)
            .Select(card => card.ImplementationIndex!.Value).ToHashSet();
        return item.ImplementationTasks.Select((slice, index) => (Slice: slice, Index: index))
            .Where(pair => !cut.Contains(pair.Index))
            .Select(pair => new ProductCardFact(pair.Slice.Id ?? $"slice-{pair.Index + 1}", pair.Slice.Title,
                TaskStates.Backlog, pair.Slice.Environments));
    }

    private static bool Matches(WorkbenchListItem item, string reference)
        => string.Equals(item.Id, reference, StringComparison.Ordinal)
            || item.Key is not null && string.Equals(item.Key, reference, StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.EntryPath, PathHistoryIndex.Normalize(reference), StringComparison.Ordinal);

    /// <summary>The descriptor beside a canonical Dossier entry page.</summary>
    internal static string? DescriptorPath(string entryPath)
    {
        var folder = Path.GetDirectoryName(PathHistoryIndex.Normalize(entryPath))?.Replace('\\', '/');
        return string.IsNullOrEmpty(folder) ? null : folder + "/workbench.json";
    }
}

/// <summary>Refreshes the projects that were asked about: at once on a first request, else every minute.</summary>
public sealed class ProductStateWorker(ProductStateService service) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            service.RefreshWanted();
            try { await service.WaitForRequestAsync(Interval, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }
}
