using System.Text.Json;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

/// <summary>One change of the look and voice of a team: the drawing style and what each listed member had after it.</summary>
internal sealed record TeamLookVersion(string Version, DateTime AtUtc, string Author, TeamPresentationStyle? PresentationStyle,
    IReadOnlyDictionary<string, TeamMemberPresentation> Members);

/// <summary>The last changes of the look and voice of a team (AGT-5550), read from the commits of its team file.</summary>
internal sealed record TeamLookHistory(IReadOnlyList<TeamLookVersion> Versions)
{
    internal const int MaxVersions = 10;
    /// <summary>How far back one read goes; other edits of the team touch the same file.</summary>
    private const int MaxCommits = 200;

    internal static TeamLookHistory Read(StudioDataRepository data, TeamScope scope)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: false);
        if (snapshot.CommitSha is not { } sha) return new([]);
        var commits = data.FileCommits(scope.Path, sha, MaxCommits);
        // One commit more than the limit would show whether the oldest one changed anything.
        return new(Changes(commits.Select(commit => (commit, Parse(data.ReadAt(commit.Sha, scope.Path)))),
            complete: commits.Count < MaxCommits).Take(MaxVersions).ToArray());
    }

    /// <summary>The commits, newest first, that changed the look or voice of a member the team still listed after them.</summary>
    internal static IEnumerable<TeamLookVersion> Changes(IEnumerable<(StudioDataCommit Commit, TeamDefinition? Team)> commits, bool complete)
    {
        (StudioDataCommit Commit, TeamDefinition Team)? newer = null;
        foreach (var (commit, team) in commits)
        {
            // A version this Studio cannot read is passed over; the change then belongs to the next one it can read.
            if (team is null) continue;
            if (newer is { } later && !TeamPresentationPolicy.Keeps(team, later.Team)) yield return Version(later.Commit, later.Team);
            newer = (commit, team);
        }
        if (complete && newer is { } first && TeamPresentationPolicy.Adds(null, first.Team)) yield return Version(first.Commit, first.Team);
    }

    private static TeamLookVersion Version(StudioDataCommit commit, TeamDefinition team) =>
        new(commit.Sha, commit.AtUtc, commit.Author, team.PresentationStyle,
            TeamPresentationPolicy.Presentations(team).ToDictionary(entry => entry.Member, entry => entry.Presentation, StringComparer.Ordinal));

    private static TeamDefinition? Parse(string? content)
    {
        if (content is null) return null;
        try { return TeamDefinition.Parse(content); }
        catch (JsonException) { return null; }
    }
}
