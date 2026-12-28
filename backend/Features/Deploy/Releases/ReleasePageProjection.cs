namespace AgentStudio.Deploy;

/// <summary>States of the change lists on a release page (AGT-4788).</summary>
public static class ReleasePageChangeStates
{
    public const string Ready = "ready";
    /// <summary>The comparison of the two release commits is running; read again shortly.</summary>
    public const string Pending = "pending";
    public const string Unavailable = "unavailable";
    /// <summary>The release has no earlier release to compare with.</summary>
    public const string FirstRelease = "first-release";
}

public sealed record ReleasePageRef(string ReleaseId, string Version, string CommitSha, string Channel,
    DateTime CreatedAtUtc);

/// <param name="SinceUtc">When the release went live there; null when no run or report says it.</param>
public sealed record ReleasePageEnvironment(string EnvironmentId, string Name, string Kind, DateTime? SinceUtc);

/// <summary>One card of the release with its release note (an edited note, else the card title).</summary>
public sealed record ReleasePageCard(string Key, string Title, string Note, bool Maintenance, bool Edited);

/// <summary>
/// The plan a card belongs to: its primary Dossier. <see cref="DossierPath"/>
/// is the Dossier's entry document; both are null for cards without a plan.
/// </summary>
public sealed record ReleasePagePlan(string? DossierPath, string? DossierId, string Title,
    IReadOnlyList<ReleasePageCard> Cards);

/// <summary>A card's plan as the board records it.</summary>
public sealed record ReleaseCardPlan(string DossierPath, string? DossierId, string Title);

public sealed record ReleasePageChanges(string State, string? Reason, IReadOnlyList<ReleaseChangedPath> Documents,
    IReadOnlyList<ReleaseChangedPath> Instructions, IReadOnlyList<ReleaseTeamMemberRevision> TeamMembers);

/// <summary>
/// What shipped in one release: where it is live, its cards grouped by plan
/// with their notes, and the documents, instructions and team members that
/// changed since the previous release. <see cref="Preview"/> is true until
/// the release succeeded in Production, as for the release notes.
/// </summary>
public sealed record ReleasePageView(ReleasePageRef Release, ReleasePageRef? Previous, bool Preview,
    IReadOnlyList<ReleasePageEnvironment> LiveIn, IReadOnlyList<ReleasePagePlan> Plans, ReleasePageChanges Changes);

public sealed record ReleasePageListItem(ReleasePageRef Release, int CardCount,
    IReadOnlyList<ReleasePageEnvironment> LiveIn);

/// <summary>Builds release pages from the release record and its read facts. Pure.</summary>
public static class ReleasePageProjection
{
    public const string WithoutPlanTitle = "Without a plan";

    public static ReleasePageRef Ref(Release release)
        => new(release.Id, release.Version, release.CommitSha, release.Channel, release.CreatedAtUtc);

    /// <summary>
    /// The release a page compares with: the newest earlier release of the same
    /// channel and record kind at another commit. Instance releases (AGT-3879)
    /// compare only with instance releases. A quick release (AGT-5567) is no
    /// step of the normal line, so nothing compares with it.
    /// </summary>
    public static Release? Previous(IReadOnlyList<Release> releases, Release release)
        => releases.Where(item => item.Id != release.Id
                && string.Equals(item.Channel, release.Channel, StringComparison.Ordinal)
                && IsInstance(item) == IsInstance(release) && item.Quick is null
                && !string.Equals(item.CommitSha, release.CommitSha, StringComparison.OrdinalIgnoreCase)
                && (item.CreatedAtUtc < release.CreatedAtUtc
                    || item.CreatedAtUtc == release.CreatedAtUtc && string.CompareOrdinal(item.Id, release.Id) < 0))
            .OrderByDescending(item => item.CreatedAtUtc).ThenByDescending(item => item.Id, StringComparer.Ordinal)
            .FirstOrDefault();

    /// <summary>The release with this id, else the newest release with this version.</summary>
    public static Release? Find(IReadOnlyList<Release> releases, string versionOrId)
        => releases.FirstOrDefault(item => item.Id == versionOrId)
            ?? releases.Where(item => string.Equals(item.Version, versionOrId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.CreatedAtUtc).ThenByDescending(item => item.Id, StringComparer.Ordinal)
                .FirstOrDefault();

    /// <summary>Environments whose current release is this one, in lifecycle order.</summary>
    public static IReadOnlyList<ReleasePageEnvironment> LiveIn(IEnumerable<EnvironmentStatus> statuses, string releaseId)
        => statuses.Where(item => item.Environment.Kind != EnvironmentKinds.Preview
                && item.CurrentRelease?.Id == releaseId)
            .OrderBy(item => item.Environment.Order)
            .Select(item => new ReleasePageEnvironment(item.Environment.Id, item.Environment.Name, item.Environment.Kind,
                item.Instance?.LiveSinceUtc
                ?? (item.CurrentDeployment?.ReleaseId == releaseId ? item.CurrentDeployment.FinishedAtUtc : null)))
            .ToArray();

    /// <summary>
    /// Cards grouped by plan. Plans sort by title and the cards without a plan
    /// come last; inside a plan product notes come before maintenance notes,
    /// each by card key.
    /// </summary>
    public static IReadOnlyList<ReleasePagePlan> Plans(ReleaseNotesResponse notes,
        IReadOnlyDictionary<string, string> titles, IReadOnlyDictionary<string, ReleaseCardPlan> plans)
    {
        var cards = notes.Notes.Select(note => (Plan: plans.GetValueOrDefault(note.CardKey), Card: new ReleasePageCard(
            note.CardKey,
            titles.TryGetValue(note.CardKey, out var title) && !string.IsNullOrWhiteSpace(title) ? title.Trim() : note.CardKey,
            note.Text, note.Maintenance, note.Edited))).ToArray();
        static IReadOnlyList<ReleasePageCard> Ordered(IEnumerable<ReleasePageCard> group)
            => group.OrderBy(card => card.Maintenance).ThenBy(card => card.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        var planned = cards.Where(item => item.Plan is not null)
            .GroupBy(item => item.Plan!.DossierPath, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ReleasePagePlan(group.First().Plan!.DossierPath, group.First().Plan!.DossierId,
                group.First().Plan!.Title, Ordered(group.Select(item => item.Card))))
            .OrderBy(plan => plan.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(plan => plan.DossierPath, StringComparer.Ordinal);
        var unplanned = cards.Where(item => item.Plan is null).Select(item => item.Card).ToArray();
        return unplanned.Length == 0 ? planned.ToArray()
            : planned.Append(new ReleasePagePlan(null, null, WithoutPlanTitle, Ordered(unplanned))).ToArray();
    }

    public static ReleasePageChanges Changes(ReleaseChangeSet? changes, string state, string? reason)
        => changes is null
            ? new ReleasePageChanges(state, reason, [], [], [])
            : new ReleasePageChanges(ReleasePageChangeStates.Ready, null,
                changes.Paths.Where(item => item.Group == ReleaseChangeGroups.Document).ToArray(),
                changes.Paths.Where(item => item.Group == ReleaseChangeGroups.Instruction).ToArray(),
                changes.TeamMembers);

    private static bool IsInstance(Release release)
        => release.Id.StartsWith(InstanceDeployService.ReleaseIdPrefix, StringComparison.Ordinal);
}
