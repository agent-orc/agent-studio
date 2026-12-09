using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Deploy;

/// <summary>A release with the cards it brought (immutable release card delta).</summary>
public sealed record ProductReleaseFact(ProductRelease Release, IReadOnlyList<string> CardKeys);

/// <summary>What the board knows about a card: lane and the environments its Dossier slice plans.</summary>
public sealed record ProductCardFact(string Key, string? Title, string Lane, IReadOnlyList<string> PlannedEnvironments);

/// <summary>
/// The published delivery facts of one project. <see cref="CardViews"/> is the
/// <see cref="CardDeploymentProjection"/> output (instance overlay included),
/// <see cref="StudioCards"/> the ancestry live state of the Studio's own source
/// project (<see cref="StudioReleaseProjection"/>), <see cref="Paths"/> the
/// path history of the integration tip.
/// </summary>
public sealed record ProductStateFacts(string Project, DateTime ComputedAtUtc, string? Branch, string? Tip,
    IReadOnlyList<ProductEnvironment> Environments, IReadOnlyList<ProductReleaseFact> Releases,
    IReadOnlyDictionary<string, CardDeploymentView> CardViews,
    IReadOnlyDictionary<string, StudioCardLiveState> StudioCards, string? InstanceEnvironmentId,
    PathHistoryIndex? Paths, string? Detail = null);

/// <summary>Derives product states from <see cref="ProductStateFacts"/>. Pure: no Git, no store.</summary>
public static class ProductStateProjection
{
    public const string CardKind = "card";
    public const string FileKind = "file";
    public const string DocumentKind = "document";

    public static ProductStateEntry Card(ProductStateFacts facts, string key, ProductCardFact? task)
    {
        var view = facts.CardViews.GetValueOrDefault(key);
        var studio = facts.StudioCards.GetValueOrDefault(key);
        var planned = task?.PlannedEnvironments ?? [];
        var releaseById = facts.Releases.ToDictionary(item => item.Release.Id, item => item.Release, StringComparer.Ordinal);
        var environments = facts.Environments.Select(environment =>
        {
            var badge = view?.Environments.FirstOrDefault(item => item.EnvironmentId == environment.Id);
            var state = EnvironmentState(badge?.State);
            var release = badge?.ReleaseId is { } id ? releaseById.GetValueOrDefault(id) : null;
            var since = badge?.AtUtc;
            // The Studio's own project: ancestry against the running revision decides live (studio-releases.md).
            if (environment.Id == facts.InstanceEnvironmentId && studio?.State == "live" && state != ProductEnvironmentStates.Live)
            {
                state = ProductEnvironmentStates.Live;
                release = environment.CurrentRelease;
                since = studio.SinceUtc ?? environment.LiveSinceUtc;
            }
            return new ProductEnvironmentState(environment.Id, environment.Name, environment.Kind, state, release,
                state == ProductEnvironmentStates.NotDeployed ? null : since,
                planned.Any(name => Names(environment, name)));
        }).ToArray();
        var released = facts.Releases.OrderBy(item => item.Release.CreatedAtUtc)
            .ThenBy(item => item.Release.Id, StringComparer.Ordinal)
            .FirstOrDefault(item => item.CardKeys.Contains(key, StringComparer.OrdinalIgnoreCase))?.Release
            ?? environments.Where(item => item.State == ProductEnvironmentStates.Live && item.Release is not null)
                .Select(item => item.Release!).MinBy(item => item.CreatedAtUtc);
        var integrated = view is not null || studio?.State is "live" or "integrated-not-live";
        var state = environments.Any(item => item.State == ProductEnvironmentStates.Live) ? ProductStates.Live
            : released is not null ? ProductStates.Released
            : integrated ? ProductStates.OnDevelop
            : task is null ? ProductStates.Unknown
            : task.Lane is TaskStates.Completed or TaskStates.Archive ? ProductStates.NoDelivery
            : ProductStates.Planned;
        return new ProductStateEntry(key, CardKind, state,
            ProductStates.Rank(state) >= ProductStates.Rank(ProductStates.Released) ? released : null, false,
            environments, PlannedNotDeployed(facts.Environments, environments, planned))
        {
            Title = task?.Title,
        };
    }

    public static ProductStateEntry File(ProductStateFacts facts, string path)
    {
        var subject = PathHistoryIndex.Normalize(path);
        var index = facts.Paths;
        var changes = index?.Changes(subject) ?? [];
        if (index is null || changes.Count == 0)
            return new ProductStateEntry(subject, FileKind, ProductStates.Unknown, null, false,
                facts.Environments.Select(environment => new ProductEnvironmentState(environment.Id, environment.Name,
                    environment.Kind, ProductEnvironmentStates.Unknown, null, null, false)).ToArray(), []);
        bool? ContainsLatest(string commit)
        {
            foreach (var change in changes)
            {
                var contained = index.Contains(commit, change);
                if (contained != true) return contained;
            }
            return true;
        }
        bool? ContainsAny(string commit)
        {
            foreach (var change in changes)
            {
                var contained = index.Contains(commit, change);
                if (contained != false) return contained;
            }
            return false;
        }
        var ordered = facts.Releases.Select(item => item.Release).OrderBy(item => item.CreatedAtUtc)
            .ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        var earliestLatest = ordered.FirstOrDefault(release => ContainsLatest(release.CommitSha) == true);
        var newestAny = ordered.LastOrDefault(release => ContainsAny(release.CommitSha) == true);
        var environments = facts.Environments.Select(environment =>
        {
            var current = environment.CurrentRelease;
            var latest = current is null ? false : ContainsLatest(current.CommitSha);
            var any = current is null || latest != false ? latest : ContainsAny(current.CommitSha);
            var state = current is null ? ProductEnvironmentStates.NotDeployed
                : latest is null || any is null ? ProductEnvironmentStates.Unknown
                : latest == true ? ProductEnvironmentStates.Live
                : any == true ? ProductEnvironmentStates.Older
                : ProductEnvironmentStates.NotDeployed;
            var runs = state is ProductEnvironmentStates.Live or ProductEnvironmentStates.Older;
            return new ProductEnvironmentState(environment.Id, environment.Name, environment.Kind, state,
                runs ? current : null, runs ? environment.LiveSinceUtc : null, false);
        }).ToArray();
        var live = environments.FirstOrDefault(item => item.State == ProductEnvironmentStates.Live);
        var state = live is not null ? ProductStates.Live
            : earliestLatest is not null ? ProductStates.Released
            : ProductStates.OnDevelop;
        var changed = state == ProductStates.OnDevelop
            && (newestAny is not null || environments.Any(item => item.State == ProductEnvironmentStates.Older));
        var release = state == ProductStates.OnDevelop
            ? changed ? newestAny ?? environments.FirstOrDefault(item => item.State == ProductEnvironmentStates.Older)?.Release : null
            : earliestLatest ?? live?.Release;
        return new ProductStateEntry(subject, FileKind, state, release, changed, environments, [])
        {
            LastChange = index.Change(changes[0]),
        };
    }

    /// <param name="cards">The document's cards with the environments their slices plan.</param>
    /// <param name="files">The document's own files: its page and its <c>workbench.json</c>.</param>
    public static ProductStateEntry Document(ProductStateFacts facts, string subject, string? key, string? title,
        string entryPath, IReadOnlyList<ProductCardFact> cards, IReadOnlyList<string> files)
    {
        var cardStates = cards.Select(card => Card(facts, card.Key, card)).ToArray();
        var fileStates = files.Select(path => File(facts, path)).ToArray();
        var counts = new ProductStateCounts(
            cardStates.Count(item => item.State == ProductStates.Planned),
            cardStates.Count(item => item.State == ProductStates.OnDevelop),
            cardStates.Count(item => item.State == ProductStates.Released),
            cardStates.Count(item => item.State == ProductStates.Live),
            cardStates.Count(item => item.State == ProductStates.NoDelivery),
            cardStates.Count(item => item.State == ProductStates.Unknown));
        var counted = cardStates.Where(item => ProductStates.Rank(item.State) >= 0).ToArray();
        var summary = counted.Length > 0 ? Aggregate(facts, counted, cards: true)
            : Aggregate(facts, fileStates.Where(item => item.State != ProductStates.Unknown).ToArray(), cards: false);
        return summary with
        {
            Subject = subject,
            Kind = DocumentKind,
            Title = title,
            Key = key,
            EntryPath = entryPath,
            PlannedNotDeployed = cardStates.SelectMany(item => item.PlannedNotDeployed)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            Counts = counts,
            Cards = cardStates,
            Files = fileStates,
        };
    }

    /// <summary>
    /// The least advanced state of the parts. An environment is live for the
    /// document when every part runs there in its latest version.
    /// </summary>
    private static ProductStateEntry Aggregate(ProductStateFacts facts, IReadOnlyList<ProductStateEntry> parts, bool cards)
    {
        if (parts.Count == 0)
            return new ProductStateEntry("", DocumentKind, ProductStates.Unknown, null, false,
                facts.Environments.Select(environment => new ProductEnvironmentState(environment.Id, environment.Name,
                    environment.Kind, ProductEnvironmentStates.Unknown, null, null, false)).ToArray(), []);
        var state = parts.MinBy(item => ProductStates.Rank(item.State))!.State;
        var environments = facts.Environments.Select(environment =>
        {
            var entries = parts.Select(part => part.Environments.FirstOrDefault(item => item.EnvironmentId == environment.Id))
                .ToArray();
            var live = entries.Count(item => item?.State == ProductEnvironmentStates.Live);
            var runs = entries.Count(item => item?.State is ProductEnvironmentStates.Live or ProductEnvironmentStates.Older);
            var result = live == parts.Count ? ProductEnvironmentStates.Live
                : cards && live > 0 ? ProductEnvironmentStates.Partial
                : !cards && runs > 0 ? ProductEnvironmentStates.Older
                : entries.Any(item => item?.State == ProductEnvironmentStates.Unknown) ? ProductEnvironmentStates.Unknown
                : ProductEnvironmentStates.NotDeployed;
            return new ProductEnvironmentState(environment.Id, environment.Name, environment.Kind, result,
                runs > 0 ? environment.CurrentRelease : null,
                entries.Where(item => item?.State is ProductEnvironmentStates.Live or ProductEnvironmentStates.Older)
                    .Max(item => item!.SinceUtc),
                entries.Any(item => item?.Planned == true))
            {
                LiveCount = cards ? live : null,
                Total = cards ? parts.Count : null,
            };
        }).ToArray();
        var release = ProductStates.Rank(state) >= ProductStates.Rank(ProductStates.Released)
            ? parts.Select(item => item.Release).Where(item => item is not null).MaxBy(item => item!.CreatedAtUtc)
            : null;
        var changed = !cards && parts.Any(item => item.ChangedAfterRelease);
        if (changed && release is null)
            release = parts.Where(item => item.ChangedAfterRelease).Select(item => item.Release)
                .Where(item => item is not null).MaxBy(item => item!.CreatedAtUtc);
        return new ProductStateEntry("", DocumentKind, state, release, changed, environments, []);
    }

    private static string EnvironmentState(string? deploymentState) => deploymentState switch
    {
        DeploymentStates.Succeeded => ProductEnvironmentStates.Live,
        CardDeploymentProjection.RolledBack => ProductEnvironmentStates.RolledBack,
        DeploymentStates.Failed or CardDeploymentProjection.FailedRolledBack => ProductEnvironmentStates.Failed,
        DeploymentStates.Queued or DeploymentStates.Running or DeploymentStates.AwaitingApproval
            or DeploymentStates.WaitingForIntervention => ProductEnvironmentStates.Deploying,
        _ => ProductEnvironmentStates.NotDeployed,
    };

    /// <summary>"planned for X, not deployed yet" until the object is live in X.</summary>
    private static IReadOnlyList<string> PlannedNotDeployed(IReadOnlyList<ProductEnvironment> declared,
        IReadOnlyList<ProductEnvironmentState> environments, IReadOnlyList<string> planned)
        => planned.Where(name => !string.IsNullOrWhiteSpace(name)).Select(name =>
            {
                var environment = declared.FirstOrDefault(item => Names(item, name));
                var live = environment is not null && environments.Any(item =>
                    item.EnvironmentId == environment.Id && item.State == ProductEnvironmentStates.Live);
                return (Name: environment?.Name ?? name.Trim(), Live: live);
            })
            .Where(item => !item.Live).Select(item => item.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>A planned environment names a declared one by id, name, kind or a short kind alias.</summary>
    internal static bool Names(ProductEnvironment environment, string planned)
    {
        var name = planned.Trim();
        if (name.Length == 0) return false;
        var kind = name.ToLowerInvariant() switch
        {
            "prod" or "prd" or "live" => EnvironmentKinds.Production,
            "stage" or "stg" => EnvironmentKinds.Staging,
            _ => name,
        };
        return string.Equals(environment.Id, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(environment.Name, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(environment.Kind, kind, StringComparison.OrdinalIgnoreCase);
    }
}
