using System.Globalization;
using System.Text;

namespace AgentStudio.Deploy;

/// <summary>
/// The CHANGELOG.md section of one release, generated from its release page
/// (Owner decision E18, AGT-4788). Hand-written sections stay as history;
/// from the first generated release on, a release's section is this text.
/// The marker line lets <c>scripts/release/changelog-section.sh</c> replace
/// a section it wrote before instead of adding a second one. Pure.
/// </summary>
public static class ReleaseChangelogSection
{
    public const string MarkerPrefix = "<!-- generated-release-section: ";

    public static string Marker(string version) => MarkerPrefix + version + " -->";

    public static string Render(ReleasePageView page)
    {
        var release = page.Release;
        var text = new StringBuilder();
        text.Append("## [").Append(release.Version).Append("] - ")
            .Append(release.CreatedAtUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append("\n\n");
        text.Append(Marker(release.Version)).Append("\n\n");
        text.Append("Generated from the release record: commit `").Append(Short(release.CommitSha))
            .Append("`, channel `").Append(release.Channel).Append('`');
        if (page.Previous is { } previous)
            text.Append(", compared with ").Append(previous.Version).Append(" (`").Append(Short(previous.CommitSha)).Append("`)");
        text.Append(". Edit release notes in the Studio, not here.\n");

        if (page.Plans.Count == 0) text.Append("\nNo cards are attributed to this release.\n");
        foreach (var plan in page.Plans)
        {
            text.Append("\n### ").Append(Inline(plan.Title)).Append("\n\n");
            if (plan.DossierPath is not null) text.Append("Plan: `").Append(plan.DossierPath).Append("`\n\n");
            foreach (var card in plan.Cards)
                text.Append("- ").Append(card.Maintenance ? "Maintenance: " : "").Append(Inline(card.Note))
                    .Append(" (").Append(card.Key).Append(")\n");
        }

        var changes = page.Changes;
        if (changes.State == ReleasePageChangeStates.FirstRelease)
        {
            text.Append("\nThis is the first release of its channel, so no documents, instructions or team members are compared.\n");
            return text.ToString();
        }
        if (changes.State != ReleasePageChangeStates.Ready)
        {
            text.Append("\nDocuments, instructions and team members: not compared (")
                .Append(Inline(changes.Reason ?? changes.State)).Append(").\n");
            return text.ToString();
        }
        Paths(text, "Documents and guides", changes.Documents);
        Paths(text, "Instructions", changes.Instructions);
        if (changes.TeamMembers.Count > 0)
        {
            text.Append("\n### Team members\n\n");
            foreach (var teamMember in changes.TeamMembers)
            {
                text.Append("- ").Append(Inline(teamMember.Title ?? teamMember.Id)).Append(" (`").Append(teamMember.Id).Append("`): ");
                text.Append(teamMember.Status switch
                {
                    "added" => "added at revision " + (teamMember.ToRevision ?? "unknown"),
                    "removed" => "removed at revision " + (teamMember.FromRevision ?? "unknown"),
                    _ when teamMember.FromRevision == teamMember.ToRevision =>
                        "changed without a new revision (" + (teamMember.ToRevision ?? "unknown") + ")",
                    _ => "revision " + (teamMember.FromRevision ?? "unknown") + " to " + (teamMember.ToRevision ?? "unknown"),
                });
                text.Append('\n');
            }
        }
        return text.ToString();
    }

    private static void Paths(StringBuilder text, string heading, IReadOnlyList<ReleaseChangedPath> paths)
    {
        if (paths.Count == 0) return;
        text.Append("\n### ").Append(heading).Append("\n\n");
        foreach (var path in paths)
        {
            var verb = path.Status switch
            {
                "added" => "Added", "removed" => "Removed", "renamed" => "Renamed", _ => "Changed",
            };
            text.Append("- ").Append(verb).Append(' ').Append(KindLabel(path.Kind)).Append(" `");
            if (path.Status == "renamed" && path.OldPath is not null)
                text.Append(path.OldPath).Append("` to `");
            text.Append(path.Path).Append("`\n");
        }
    }

    public static string KindLabel(string kind) => kind switch
    {
        ReleaseChangeKinds.CurrentState => "current state",
        ReleaseChangeKinds.AgentDoc => "agent doc",
        ReleaseChangeKinds.Dossier => "Dossier page",
        _ => kind,
    };

    private static string Short(string commit) => commit.Length > 9 ? commit[..9] : commit;

    /// <summary>One line of Markdown: line breaks would split a list item.</summary>
    private static string Inline(string value)
        => string.Join(' ', value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
