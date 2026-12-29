using System.Globalization;
using System.Text.Json;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

/// <summary>One earlier look and voice of a team: the drawing style and the presentation of each listed member.</summary>
internal sealed record TeamPresentationVersion(string Version, DateTime AtUtc, string Person,
    TeamPresentationStyle? Style, IReadOnlyDictionary<string, TeamMemberPresentation> Members);

/// <summary>The changes of look and voice in the history of a team file (AGT-5550), newest first.</summary>
internal static class TeamPresentationHistory
{
    internal const int MaxVersions = 10;
    /// <summary>So many commits of the team file are looked through; most of them change something else.</summary>
    internal const int MaxCommits = 200;
    private const char Separator = '\u001f';

    internal sealed record Response(IReadOnlyList<TeamPresentationVersion> Versions);

    internal sealed record Commit(string Sha, DateTime AtUtc, string Person);

    internal static Response Read(StudioDataRepository data, TeamScope scope)
    {
        if (data.ReadSnapshot(refreshRemote: true).CommitSha is not { } head) return new([]);
        // One commit more than the window tells whether the file is older than it.
        var log = StudioDataGit.Run(data.Root, ["--literal-pathspecs", "log", $"-{MaxCommits + 1}", "--format=%H%x1f%aI%x1f%an", head, "--", scope.Path]);
        var commits = log.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split(Separator, 3))
            .Select(parts => new Commit(parts[0], DateTimeOffset.Parse(parts[1], CultureInfo.InvariantCulture).UtcDateTime, parts[2])).ToArray();
        return new(Latest(commits, commit => Parse(data.ReadAt(commit.Sha, scope.Path))));
    }

    /// <summary>The newest versions of the window. <paramref name="read"/> is called for the commits they need and for no other.</summary>
    internal static IReadOnlyList<TeamPresentationVersion> Latest(IReadOnlyList<Commit> newestFirst, Func<Commit, TeamDefinition?> read)
    {
        var whole = newestFirst.Count <= MaxCommits;
        return [.. Changes(newestFirst.Take(MaxCommits).Select(commit => (commit, read(commit))), whole).Take(MaxVersions)];
    }

    /// <summary>
    /// The commits that set or changed look and voice. A commit without any of the fields leaves nothing to
    /// return to, and one whose file is not a valid team (<c>null</c>) never applied, so both are left out.
    /// Without the <paramref name="whole"/> history nobody knows whether the oldest commit made the change or only
    /// kept it, so its look is left out as well.
    /// </summary>
    internal static IEnumerable<TeamPresentationVersion> Changes(
        IEnumerable<(Commit Commit, TeamDefinition? Team)> newestFirst, bool whole = true)
    {
        (Commit Commit, TeamDefinition Team)? newer = null;
        foreach (var (commit, team) in newestFirst)
        {
            if (team is null) continue;
            if (newer is { } entry && !TeamPresentationPolicy.Keeps(team, entry.Team) && Version(entry) is { } version) yield return version;
            newer = (commit, team);
        }
        if (whole && newer is { } first && Version(first) is { } oldest) yield return oldest;
    }

    private static TeamPresentationVersion? Version((Commit Commit, TeamDefinition Team) entry)
    {
        var members = (entry.Team.MemberSettings ?? new Dictionary<string, TeamMemberSettings>())
            .Where(row => row.Value?.Presentation is not null && entry.Team.Members.Contains(row.Key, StringComparer.Ordinal))
            .ToDictionary(row => row.Key, row => row.Value.Presentation!, StringComparer.Ordinal);
        return entry.Team.PresentationStyle is null && members.Count == 0 ? null
            : new(entry.Commit.Sha, entry.Commit.AtUtc, entry.Commit.Person, entry.Team.PresentationStyle, members);
    }

    /// <summary>A deleted file is a team without look and voice; a hand commit that Studio refused is null.</summary>
    private static TeamDefinition? Parse(string? content)
    {
        if (content is null) return new(1, [], [], []);
        try
        {
            var team = TeamDefinition.Parse(content);
            return TeamPresentationPolicy.CheckLimits(team).Any(TeamDefinitionValidator.IsError) ? null : team;
        }
        catch (JsonException) { return null; }
    }
}
