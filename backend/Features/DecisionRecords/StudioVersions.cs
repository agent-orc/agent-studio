using AgentStudio.TeamMembers;

namespace AgentStudio.DecisionRecords;

/// <summary>
/// The kinds of a version set entry (owner decision E53, AGT-4975). Every run and every
/// decision record names the versions of what shaped it as one list of these entries.
/// </summary>
public static class StudioVersionKinds
{
    public const string Team = "team";
    public const string TeamMember = "team-member";
    public const string OwnerPreference = "owner-preference";
    public const string Rule = "rule";
    public const string AgentRole = "agent-role";
    public const string Goal = "goal";
    public const string Prompt = "prompt";
    public const string Skill = "skill";
    /// <summary>AGT-5768: the per-candidate receipt of a team member session's session-kind skill selection.</summary>
    public const string SkillSession = "skill-session";
    public const string AgentDoc = "agent-doc";
    public const string Charter = "charter";
    public const string Document = "document";
    public const string Model = "model";
    public const string Platform = "platform";

    public static readonly IReadOnlyList<string> All =
        [Team, TeamMember, OwnerPreference, Rule, AgentRole, Goal, Prompt, Skill, SkillSession, AgentDoc, Charter, Document, Model, Platform];

    /// <summary>Model and platform show their recorded identifier; their content is never kept.</summary>
    public static bool HasContent(string kind) => kind is not (Model or Platform);
}

/// <summary>Stable run identities that link a decider entry to its stored version set.</summary>
public static class StudioRunIds
{
    public static string TeamMember(string workspace, string occurrenceKey) => $"team-member:{workspace}:{occurrenceKey}";
    public static string Coding(string project, string job, string run) => $"coding:{project}:{job}:{run}";
    public static string Review(string project, string job, string attempt) => $"review:{project}:{job}:{attempt}";
    public static string Engine(string occurrence) => "engine:" + occurrence;
    public static string BriefCheck(string project, string card, string revision) => $"brief-check:{project}:{card}:{revision}";
}

/// <summary>
/// The one version identity every writer uses (Do step 1): which identifier names a
/// version of each kind, and which entry a read source contributes.
/// </summary>
public static class StudioVersionIdentity
{
    /// <summary>Team file in the data repository; the version is the commit of that file.</summary>
    internal static StudioDecisionVersion Team(TeamScope scope, string fileVersion) =>
        new(StudioVersionKinds.Team, TeamId(scope), fileVersion);

    internal static string TeamId(TeamScope scope) =>
        scope.ProjectId is null ? scope.WorkspaceId : scope.WorkspaceId + ":" + scope.ProjectId;

    internal static TeamScope? TeamScopeOf(string id) => id.Split(':') switch
    {
        [var workspace] when workspace.Length > 0 => new(workspace),
        [var workspace, var project] when workspace.Length > 0 && project.Length > 0 => new(workspace, project),
        _ => null,
    };

    /// <summary>Team member settings live in the Studio database; the version is their revision number.</summary>
    internal static StudioDecisionVersion TeamMember(string instanceId, int revision) =>
        new(StudioVersionKinds.TeamMember, instanceId, revision.ToString(System.Globalization.CultureInfo.InvariantCulture));

    internal static StudioDecisionVersion OwnerPreference(string workspace, string instanceId, string fileVersion) =>
        new(StudioVersionKinds.OwnerPreference, workspace + ":" + instanceId, fileVersion);

    internal static string? OwnerPreferencePath(string id) => id.Split(':') is [var workspace, var instance]
        && workspace.Length > 0 && instance.Length > 0 ? TeamMemberNotesData.WorkspacePreferences(workspace, instance) : null;

    internal static StudioDecisionVersion AgentRole(string roleId, string descriptorRevision) =>
        new(StudioVersionKinds.AgentRole, roleId, descriptorRevision);

    internal static StudioDecisionVersion Goal(string projectId, string key, string revision) =>
        new(StudioVersionKinds.Goal, projectId + ":" + key, revision);

    internal static StudioDecisionVersion Prompt(string name, string version) =>
        new(StudioVersionKinds.Prompt, name, version);

    /// <summary>Skill, agent doc or charter: the commit of the file the instructions catalog resolves.</summary>
    internal static StudioDecisionVersion Instruction(string kind, string catalogId, string commit) =>
        new(kind, catalogId, commit);

    internal static StudioDecisionVersion Model(string? provider, string model, string? thinking) =>
        new(StudioVersionKinds.Model, model,
            string.Join(':', new[] { provider, model, thinking }.Where(part => !string.IsNullOrWhiteSpace(part))));

    internal static StudioDecisionVersion Platform(string commit) => new(StudioVersionKinds.Platform, "studio", commit);

    /// <summary>
    /// The entry a read source contributes. Rules and goals keep their kind; every other
    /// source with a revision is a document read at that revision.
    /// </summary>
    internal static StudioDecisionVersion? FromSource(StudioDecisionSource source)
    {
        if (string.IsNullOrWhiteSpace(source.Revision)) return null;
        var id = source.Key ?? source.Ref;
        return source.Kind switch
        {
            "rule" or "platform-rule" => new(StudioVersionKinds.Rule, id, source.Revision),
            "prompt" => new(StudioVersionKinds.Prompt, source.Ref, source.Revision),
            // A goal read source carries its grounds digest; the goal revision comes from the run capture.
            "goal" => null,
            _ => new(StudioVersionKinds.Document, source.Project is { Length: > 0 } project && source.Key is null
                ? project + ":" + id : id, source.Revision),
        };
    }

    /// <summary>The model settings a decider actually used.</summary>
    internal static StudioDecisionVersion? FromDecider(StudioDecisionDecider decider) =>
        decider.Model is { Length: > 0 } model ? Model(null, model, decider.ThinkingLevel) : null;

    /// <summary>
    /// Union in first-seen order. The same kind and id with two versions keeps both entries.
    /// </summary>
    public static IReadOnlyList<StudioDecisionVersion> Union(params IEnumerable<StudioDecisionVersion>?[] sets)
    {
        var seen = new HashSet<(string Kind, string Id, string Version)>();
        var result = new List<StudioDecisionVersion>();
        foreach (var set in sets)
            foreach (var entry in set ?? [])
                if (entry is { Kind.Length: > 0, Id.Length: > 0, Version.Length: > 0 } && seen.Add((entry.Kind, entry.Id, entry.Version)))
                    result.Add(entry);
        return result;
    }
}

/// <summary>References to the launch inputs of one coding attempt. Paths are relative to its card folder.</summary>
public sealed record StudioCodingInput(string BriefPath, string BriefVersion, string Mode, string? BaseCommit,
    string? SkillSelectionId, IReadOnlyList<StudioDecisionVersion> SkillDigests, string? PlatformRulesVersion,
    string? Cli, string? Model, string? ThinkingLevel);

public sealed record StudioRunVersionsResponse(string Run, IReadOnlyList<StudioDecisionVersion> Versions,
    StudioCodingInput? CodingInput);
