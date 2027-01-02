namespace AgentStudio.Git;

/// <summary>
/// What a card changes against its base, for the Code tab. With
/// <see cref="IsNet"/> the change is one tree diff <see cref="BaseSha"/>..
/// <see cref="HeadSha"/>; otherwise no single base exists and the change is
/// the sum of <see cref="Commits"/>, which never holds a merge.
/// </summary>
internal sealed record GitCardChange(
    string? BaseSha, string HeadSha, bool IsNet, IReadOnlyList<string> Commits, TaskIntegrationRecord? Landed = null)
{
    /// <summary>
    /// The most commits in a row the base search follows that the card does not
    /// list. Each can cost one producer pass, so the search stays short.
    /// </summary>
    private const int MaxUnlistedSteps = 3;

    /// <summary>
    /// The change of the card, from commit parents alone. A join of develop
    /// into the card starts the base at the joined develop commit, so the
    /// files of other cards stay out however often the card joined. Null for a
    /// card without commits, and while a commit the search needs is unknown
    /// (then <paramref name="misses"/> names it).
    /// </summary>
    internal static GitCardChange? Resolve(TaskInfo info, IReadOnlyList<string> activeShas,
        GitRepositoryFactCatalog catalog, ICollection<GitFactWork> misses)
    {
        var owned = Owned(info, activeShas);
        if (LandedRecord(info, owned) is { } record)
        {
            var landed = Identity(record.IntegrationSha!, catalog, misses);
            if (landed is { } commit) return new(commit.FirstParent, commit.Sha, true, [commit.Sha], record);
            if (misses.Count > 0) return null;
        }

        var commits = new List<GitCommitIdentity>();
        foreach (var sha in owned)
            if (Identity(sha, catalog, misses) is { } commit && commits.All(known => known.Sha != commit.Sha))
                commits.Add(commit);
        if (misses.Count > 0 || commits.Count == 0) return null;

        var (found, baseSha) = Base(commits, catalog, misses);
        if (misses.Count > 0) return null;
        var head = commits[^1];
        if (found) return new(baseSha, head.Sha, true, commits.Select(commit => commit.Sha).ToList());

        var own = commits.Where(commit => !commit.IsMerge).ToList();
        if (own.Count == 0) own = [head];
        return new(null, head.Sha, false, own.Select(commit => commit.Sha).ToList());
    }

    /// <summary>
    /// The repair record that landed the current delivery: written for the
    /// newest commit of the card, so a later round of the card is not hidden
    /// behind an older landing.
    /// </summary>
    internal static TaskIntegrationRecord? LandedRecord(TaskInfo info)
        => LandedRecord(info, Owned(info, []));

    private static TaskIntegrationRecord? LandedRecord(TaskInfo info, IReadOnlyList<string> owned)
        => info.IntegrationRecords
            .Where(record => record.IsSupersedingRepair && GitCardFactJoins.IsSha(record.IntegrationSha)
                && (owned.Count == 0 || SameSha(record.SourceSha, owned[^1])
                    || record.CommitShas.Any(sha => SameSha(sha, owned[^1]))))
            .MaxBy(record => record.RecordedAtUtc);

    /// <summary>The object that holds this change: the commit's own object when the base is its parent.</summary>
    internal GitFactWork DiffWork(GitRepositoryFactCatalog catalog)
        => !IsNet ? new GitAggregateDiffWork(Commits)
            : IsOneCommit(catalog) ? new GitCommitDiffWork(HeadSha) : new GitRangeDiffWork(BaseSha!, HeadSha);

    internal GitDiffObjectKey DiffKey(string repoId, GitRepositoryFactCatalog catalog)
        => !IsNet ? GitDiffObjectKey.Aggregate(repoId, Commits)
            : IsOneCommit(catalog) ? GitDiffObjectKey.Commit(repoId, catalog.ResolveCommit(HeadSha)!.Value)
            : GitDiffObjectKey.Range(repoId, BaseSha!, HeadSha);

    private bool IsOneCommit(GitRepositoryFactCatalog catalog)
        => BaseSha is null || SameSha(catalog.ResolveCommit(HeadSha)?.FirstParent, BaseSha);

    /// <summary>
    /// Walks the first parents from the newest commit. The base is the develop
    /// side of the newest join, or the parent of the oldest commit when every
    /// commit of the card lies on that line. Anything else has no single base.
    /// </summary>
    private static (bool Found, string? BaseSha) Base(IReadOnlyList<GitCommitIdentity> commits,
        GitRepositoryFactCatalog catalog, ICollection<GitFactWork> misses)
    {
        var owned = commits.ToDictionary(commit => commit.Sha, StringComparer.OrdinalIgnoreCase);
        var unseen = new HashSet<string>(owned.Keys, StringComparer.OrdinalIgnoreCase);
        var current = commits[^1];
        while (true)
        {
            unseen.Remove(current.Sha);
            if (current.IsMerge)
            {
                // A merge of the card into develop has develop as its first parent.
                var landing = owned.ContainsKey(current.SecondParent!) || unseen.Count == 0
                    || !LeadsBack(current.FirstParent!, owned, catalog, misses);
                return (true, landing && !owned.ContainsKey(current.FirstParent!) ? current.FirstParent : current.SecondParent);
            }
            if (current.FirstParent is null) return (unseen.Count == 0, null);
            if (owned.TryGetValue(current.FirstParent, out var next))
            {
                current = next;
                continue;
            }
            if (unseen.Count == 0) return (true, current.FirstParent);
            // A join the card does not list, as long as it leads back to the card.
            return Identity(current.FirstParent, catalog, misses) is { IsMerge: true } join
                && !owned.ContainsKey(join.SecondParent!)
                && LeadsBack(join.FirstParent!, owned, catalog, misses)
                    ? (true, join.SecondParent) : (false, null);
        }
    }

    /// <summary>True when the first parents reach a commit of the card within a few steps.</summary>
    private static bool LeadsBack(string sha, Dictionary<string, GitCommitIdentity> owned,
        GitRepositoryFactCatalog catalog, ICollection<GitFactWork> misses)
    {
        for (var step = 0; step < MaxUnlistedSteps; step++)
        {
            if (owned.ContainsKey(sha)) return true;
            if (Identity(sha, catalog, misses)?.FirstParent is not { } parent) return false;
            sha = parent;
        }
        return owned.ContainsKey(sha);
    }

    /// <summary>The card's own commits, oldest first. The run ranges also list develop, so the chain wins.</summary>
    private static IReadOnlyList<string> Owned(TaskInfo info, IReadOnlyList<string> activeShas)
    {
        var chain = info.Commits.Count > 0 ? info.Commits : info.Commit is null ? [] : [info.Commit];
        var active = chain.Where(commit => !TaskCommitSupersession.IsSuperseded(commit)).ToList();
        // A card whose whole chain was replaced still shows its last delivery.
        if (active.Count == 0 && chain.Count > 0) active = [chain[^1]];
        var shas = active.Select(commit => commit.Sha)
            .Where(sha => !string.IsNullOrWhiteSpace(sha) && GitCardFactJoins.IsShaOrRef(sha))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return shas.Count > 0 ? shas : activeShas.Reverse().ToList();
    }

    private static GitCommitIdentity? Identity(string sha, GitRepositoryFactCatalog catalog, ICollection<GitFactWork> misses)
    {
        // Commit() also answers a commit the store holds and this process has not seen.
        if (catalog.ResolveCommit(sha) is { } known) return known;
        if (catalog.Commit(sha) is { } fact) return GitCommitIdentity.From(fact);
        if (!catalog.IsMissing(sha)) misses.Add(new GitCommitWork(sha));
        return null;
    }

    private static bool SameSha(string? left, string? right)
        => left is { Length: >= 7 } && right is { Length: >= 7 }
           && (left.StartsWith(right, StringComparison.OrdinalIgnoreCase) || right.StartsWith(left, StringComparison.OrdinalIgnoreCase));
}
