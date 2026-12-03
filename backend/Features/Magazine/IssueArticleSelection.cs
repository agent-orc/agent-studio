using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Magazine;

/// <summary>One accepted report revision chosen for a weekly issue.</summary>
public sealed record SelectedReportArticle(string Scope, string Slug, MagazineRevision Revision,
    MagazineReportingWindow? ReportingWindow)
{
    /// <summary>The pinned citation <c>scope/slug@revision</c>.</summary>
    public string Reference => Scope + "/" + Slug + "@" + Revision.Revision;
    public int? LeadImportance => Revision.Items.Count == 0 ? null : Revision.Items.Max(item => item.Importance);
}

/// <summary>
/// Chooses the accepted workspace report revisions of one weekly edition: the
/// latest eligible revision per slug accepted in (previous cutoff, cutoff],
/// ordered by lead finding, earliest publication and reference, unscored last.
/// </summary>
public static class IssueArticleSelection
{
    public static IReadOnlyList<SelectedReportArticle> Select(
        IReadOnlyList<(MagazineArticleHead Head, IReadOnlyList<MagazineRevision> Revisions)> snapshot,
        string scope, DateTime previousCutoffUtc, DateTime cutoffUtc)
    {
        var selected = new List<SelectedReportArticle>();
        foreach (var (head, revisions) in snapshot)
        {
            if (head.ArchivedAt is not null || !string.Equals(head.Scope, scope, StringComparison.Ordinal)) continue;
            var choice = revisions
                .Where(revision => revision.At > previousCutoffUtc && revision.At <= cutoffUtc)
                .Select(revision => (Revision: revision, Receipt: Acceptance(head, revision)))
                .Where(entry => entry.Receipt is not null)
                .OrderByDescending(entry => entry.Revision.Revision)
                .FirstOrDefault();
            if (choice.Revision is null) continue;
            selected.Add(new SelectedReportArticle(head.Scope, head.Slug, choice.Revision,
                choice.Receipt!.ReportingWindow));
        }
        return selected
            .OrderBy(article => article.LeadImportance is null)
            .ThenByDescending(article => article.LeadImportance ?? 0)
            .ThenBy(article => article.Revision.At)
            .ThenBy(article => article.Reference, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>The published acceptance receipt of a revision, written with it or matched to it later.</summary>
    private static MagazinePublication? Acceptance(MagazineArticleHead head, MagazineRevision revision)
        => revision.Publication is { Status: "published" } own ? own
            : head.ResearchDeliveries.Values
                .Where(receipt => receipt.Status == "published" && receipt.Revision == revision.Revision)
                .OrderBy(receipt => receipt.DeliveryId, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>Namespaced, stable story identity for an article-local item ID.</summary>
    public static string StoryId(string scope, string slug, string itemId) => "art:" + scope + "/" + slug + "#" + itemId;
}
