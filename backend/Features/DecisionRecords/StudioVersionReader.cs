using System.Globalization;
using System.Text.RegularExpressions;
using AgentStudio.Instructions;
using AgentStudio.Prompts;
using AgentStudio.Runtime;
using AgentStudio.Shared;
using AgentStudio.TeamMembers;

namespace AgentStudio.DecisionRecords;

/// <summary>One version of an object: its identifier, sequential number and date when known.</summary>
public sealed record StudioVersionPoint(string Version, int? Number, DateTime? AtUtc);

/// <summary>A version set entry with the version then and the current version today.</summary>
public sealed record StudioVersionComparison(string Kind, string Id, StudioVersionPoint Then,
    StudioVersionPoint? Today, bool Changed, int? Between, bool Retained);

/// <summary>The content of one version, or the answer that its content is not retained.</summary>
public sealed record StudioVersionContent(string Kind, string Id, string Version, bool Retained,
    string? Content, int? Number, DateTime? AtUtc, string? Reason = null);

/// <summary>One row of an object's version history: a version, its change record, or both (AGT-4976).</summary>
public sealed record StudioVersionHistoryEntry(string? Version, int? Number, DateTime? AtUtc, StudioChangeEntry? Change);

/// <summary>The version history of one object, newest first, with the current version.</summary>
public sealed record StudioVersionHistory(string Kind, string Id, string? Current, IReadOnlyList<StudioVersionHistoryEntry> Entries);

/// <summary>
/// Opens listed versions (AGT-4975, Do steps 4 to 6) from stored facts: the content a capture
/// kept from Git for repository files, the kept revision for database objects, and "not
/// retained" for model and platform. A read request never starts Git.
/// </summary>
public sealed partial class StudioVersionReader(IServiceProvider services, StudioDecisionStore store)
{
    public const string NotRetained = "not-retained";

    private sealed record History(IReadOnlyList<StudioVersionPoint> Points, string? Current);

    public IReadOnlyList<StudioVersionComparison> Compare(IReadOnlyList<StudioDecisionVersion> versions)
    {
        var histories = new Dictionary<(string, string), History>();
        return versions.Select(entry =>
        {
            var key = (entry.Kind, entry.Id);
            if (!histories.TryGetValue(key, out var history)) histories[key] = history = ReadHistory(entry.Kind, entry.Id);
            var then = Point(history, entry.Version);
            var today = history.Current is { } current ? Point(history, current) : null;
            var changed = today is not null && today.Version != entry.Version;
            int? between = changed && then.Number is { } from && today!.Number is { } to ? to - from : null;
            return new StudioVersionComparison(entry.Kind, entry.Id, then, today, changed, between,
                StudioVersionKinds.HasContent(entry.Kind) && Retained(entry.Kind, entry.Id, entry.Version));
        }).ToArray();
    }

    /// <summary>The content of one version. Null when the kind or version is unknown.</summary>
    public StudioVersionContent? Content(string kind, string id, string version)
    {
        if (!StudioVersionKinds.All.Contains(kind) || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version))
            return null;
        var point = Point(ReadHistory(kind, id), version);
        if (!StudioVersionKinds.HasContent(kind))
            return new(kind, id, version, false, null, point.Number, point.AtUtc, NotRetained);
        var content = ReadContent(kind, id, version);
        return content is null
            ? new(kind, id, version, false, null, point.Number, point.AtUtc, NotRetained)
            : new(kind, id, version, true, content, point.Number, point.AtUtc);
    }

    /// <summary>
    /// AGT-4976: the versions of one object, newest first, each with the change record that
    /// produced it. A change record whose version was never kept, such as a hire or a
    /// retirement, is its own row. Reads stored facts only.
    /// </summary>
    public StudioVersionHistory? VersionHistory(string kind, string id)
    {
        if (!StudioVersionKinds.All.Contains(kind) || string.IsNullOrWhiteSpace(id)) return null;
        var history = ReadHistory(kind, id);
        var changes = store.ChangeHistory(kind, id).ToList();
        var rows = new List<StudioVersionHistoryEntry>();
        foreach (var point in history.Points)
        {
            // The record that made the version came from an older one; a record that made a kept
            // version current again (a reset or revert) is its own row.
            var change = changes.LastOrDefault(entry => entry.Change?.AfterVersion == point.Version
                && entry.Change.ObjectKind == kind && !Reverted(history, entry.Change, point));
            if (change is not null) changes.Remove(change);
            rows.Add(new(point.Version, point.Number, point.AtUtc, change));
        }
        rows.AddRange(changes.Select(change => new StudioVersionHistoryEntry(
            change.Change?.ObjectKind == kind ? change.Change.AfterVersion : null, null, change.AtUtc, change)));
        return new(kind, id, history.Current, rows
            .OrderByDescending(row => row.Change?.AtUtc ?? row.AtUtc ?? DateTime.MinValue)
            .ThenByDescending(row => row.Number ?? 0).ToArray());
    }

    private static bool Reverted(History history, StudioChange change, StudioVersionPoint point) =>
        change.BeforeVersion is { } before && Point(history, before).Number is { } from && point.Number is { } to
        && from >= to;

    private static StudioVersionPoint Point(History history, string version) =>
        history.Points.FirstOrDefault(point => point.Version == version) ?? new(version, null, null);

    private bool Retained(string kind, string id, string version) => ReadContent(kind, id, version) is not null;

    /// <summary>Every kept version holds its content; the request never starts Git.</summary>
    private string? ReadContent(string kind, string id, string version) => kind switch
    {
        StudioVersionKinds.Team or StudioVersionKinds.OwnerPreference when DataPath(kind, id) is null => null,
        StudioVersionKinds.AgentDoc or StudioVersionKinds.Charter when InstructionPath(kind, id) is null => null,
        _ => store.KeptVersion(kind, id, version)?.Content,
    };

    private History ReadHistory(string kind, string id)
    {
        try
        {
            return kind switch
            {
                StudioVersionKinds.Skill when RoleSkillValidator.IsId(id) => KeptHistory(kind, id),
                StudioVersionKinds.Skill or StudioVersionKinds.AgentDoc or StudioVersionKinds.Charter =>
                    InstructionPath(kind, id) is { } path ? Latest(InstructionHistory(path)) : new([], null),
                StudioVersionKinds.Rule when id == AgentStudio.TaskServer.Contracts.DesignReviewReferences.RulesPath =>
                    KeptHistory(kind, id),
                StudioVersionKinds.Platform => new([], services.GetService<BuildIdentity>()?.Commit),
                StudioVersionKinds.Model or StudioVersionKinds.Document or StudioVersionKinds.Rule => new([], null),
                _ => KeptHistory(kind, id),
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            SilentCatch.Warn(ex, "A version history could not be read.");
            return new([], null);
        }
    }

    private static History Latest(IReadOnlyList<StudioVersionPoint> points) =>
        new(points, points.MaxBy(point => point.Number)?.Version);

    /// <summary>The instructions catalog lists the commits of an instruction file, newest first.</summary>
    private IReadOnlyList<StudioVersionPoint> InstructionHistory(string path)
    {
        var commits = services.GetService<InstructionHistoryService>()?.Current?.For(path) ?? [];
        return commits.Select((commit, index) =>
            new StudioVersionPoint(commit.Sha, commits.Count - index, commit.CommittedAt.UtcDateTime)).ToArray();
    }

    /// <summary>
    /// Kept versions with their numbers: commit order for repository files, capture order for
    /// database objects. Today is the current catalogue or prompt version where one exists, else
    /// the newest kept version, which the fact producer and every run capture keep current.
    /// </summary>
    private History KeptHistory(string kind, string id)
    {
        var points = store.KeptVersions(kind, id).Select(row => new StudioVersionPoint(row.Version, row.Number, row.AtUtc)).ToArray();
        var current = kind switch
        {
            StudioVersionKinds.Skill => store.CurrentVersion(kind, id),
            StudioVersionKinds.AgentRole => services.GetService<TeamMemberCatalogue>()?.Find(id)?.Descriptor.Revision,
            StudioVersionKinds.Prompt when !id.StartsWith(StudioVersionCapture.TeamMemberPrompt + ":", StringComparison.Ordinal) =>
                services.GetService<RuntimePromptService>()?.TryGetEffectiveVersion(id),
            _ => null,
        };
        return new(points, current ?? points.MaxBy(point => point.Number)?.Version);
    }

    internal static string? DataPath(string kind, string id) => kind switch
    {
        StudioVersionKinds.Team => StudioVersionIdentity.TeamScopeOf(id) is { } scope && SafeSegments(id) ? scope.Path : null,
        StudioVersionKinds.OwnerPreference => SafeSegments(id) ? StudioVersionIdentity.OwnerPreferencePath(id) : null,
        _ => null,
    };

    internal static string? InstructionPath(string kind, string id)
    {
        if (kind == StudioVersionKinds.Charter)
            return id.StartsWith("charter:", StringComparison.Ordinal) && SafeId().IsMatch(id["charter:".Length..])
                ? StudioVersionCapture.CharterPath(id["charter:".Length..]) : null;
        var prefix = kind + ":";
        if (!id.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var path = id[prefix.Length..];
        return path.Length > 0 && !path.StartsWith('/') && !path.Split('/').Any(segment => segment is "" or "." or "..")
            ? path : null;
    }

    private static bool SafeSegments(string id) => id.Split(':').All(segment => SafeId().IsMatch(segment));

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,159}$")]
    private static partial Regex SafeId();
}
