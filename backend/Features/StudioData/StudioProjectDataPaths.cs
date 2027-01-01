using System.Text.Json;
using AgentStudio.Goals;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.StudioData;

/// <summary>
/// Goals and rules for agents in the installation data repository (AGT-4983): one folder
/// per project, and the legacy project repository paths they migrate from.
/// </summary>
internal static class StudioProjectDataPaths
{
    internal const string LegacyGoalFolder = GoalService.Folder;
    internal const string LegacyRuleFolder = RuntimeAssetContracts.PromptRuleFolder;
    internal static readonly string[] LegacyFolders = [LegacyGoalFolder, LegacyRuleFolder];

    internal static string Project(string workspace, string project) =>
        $"workspaces/{StudioDataRepository.Segment(workspace)}/projects/{StudioDataRepository.Segment(project)}";

    internal static string GoalFolder(string workspace, string project) => Project(workspace, project) + "/goals";

    internal static string RuleFolder(string workspace, string project) => Project(workspace, project) + "/rules";

    internal static string Goal(string workspace, string project, string key) =>
        GoalFolder(workspace, project) + "/" + StudioDataRepository.Segment(key) + ".json";

    internal static string Rule(string workspace, string project, string id) =>
        RuleFolder(workspace, project) + "/" + StudioDataRepository.Segment(id) + ".md";

    internal static string Receipt(string workspace, string project) =>
        $"installation/migrations/goals-and-rules/{StudioDataRepository.Segment(workspace)}/{StudioDataRepository.Segment(project)}.json";

    internal static string LegacyRule(string id) => $"{LegacyRuleFolder}/{id}.md";

    /// <summary>The data repository path for a legacy goal or rule file, or null for another path.</summary>
    internal static string? Target(string legacyPath, string workspace, string project) => legacyPath.Split('/') switch
    {
        ["docs", "goals", var name] when name.EndsWith(".json", StringComparison.Ordinal) && GoalContracts.IsKey(name[..^5]) =>
            Goal(workspace, project, name[..^5]),
        [".agent-studio", "prompt-rules", var name] when name.EndsWith(".md", StringComparison.Ordinal) && name.Length > 3 =>
            Rule(workspace, project, name[..^3]),
        _ => null,
    };

    /// <summary>The goal key of a data repository goal path.</summary>
    internal static string? GoalKey(string path) =>
        path.Split('/') is ["workspaces", _, "projects", _, "goals", var name] && name.EndsWith(".json", StringComparison.Ordinal)
            ? name[..^5] : null;

    /// <summary>The rule id of a data repository rule path.</summary>
    internal static string? RuleId(string path) =>
        path.Split('/') is ["workspaces", _, "projects", _, "rules", var name] && name.EndsWith(".md", StringComparison.Ordinal)
            ? name[..^3] : null;

    /// <summary>The project id of a data repository rule path, or null for any other id.</summary>
    internal static string? RuleProject(string path) =>
        path.Split('/') is ["workspaces", _, "projects", var project, "rules", _] && RuleId(path) is not null ? project : null;

    /// <summary>
    /// The migration receipt: legacy path to the Git object ID that was copied. An empty
    /// receipt records a project that had nothing to copy.
    /// </summary>
    internal static Dictionary<string, string> ReadReceipt(string content)
    {
        Dictionary<string, string>? entries;
        try { entries = JsonSerializer.Deserialize<Dictionary<string, string>>(content); }
        catch (JsonException error) { throw new InvalidDataException("The goals and rules migration receipt is invalid.", error); }
        if (entries is null || !entries.All(pair => Target(pair.Key, "w", "p") is not null
            && pair.Value is { Length: 40 or 64 } id && id.All(Uri.IsHexDigit)))
            throw new InvalidDataException("The goals and rules migration receipt has an invalid path or Git object ID.");
        return entries;
    }

    /// <summary>The validation error of a goal or rule file at a data repository path, or null.</summary>
    internal static string? FileError(string path, string content)
    {
        if (GoalKey(path) is { } key)
            return GoalContracts.IsKey(key) ? GoalContracts.FileError(content, key) : "A goal file name is its goal key.";
        if (RuleId(path) is { } id) return PromptRuleCatalogue.DataFileError(id, content);
        return "The path is not a goal or rule file.";
    }
}

/// <summary>Goal files: the goal schema of <see cref="GoalContracts"/>.</summary>
internal sealed class GoalDataValidator : IStudioDataValidator
{
    public bool Matches(string path) => StudioProjectDataPaths.GoalKey(path) is not null;
    public bool Versioned => true;
    public string? Error(string path, string content) => StudioProjectDataPaths.FileError(path, content);
}

/// <summary>Rule files for agents: Markdown within the existing rule file size limit.</summary>
internal sealed class RuleDataValidator : IStudioDataValidator
{
    public bool Matches(string path) => StudioProjectDataPaths.RuleId(path) is not null;
    public bool Versioned => true;
    public string? Error(string path, string content) => StudioProjectDataPaths.FileError(path, content);
}

internal sealed class GoalsAndRulesMigrationValidator : IStudioDataValidator
{
    public bool Immutable => true;
    public bool Matches(string path) => path.Split('/') is ["installation", "migrations", "goals-and-rules", _, _];

    public string? Error(string path, string content)
    {
        try { StudioProjectDataPaths.ReadReceipt(content); return null; }
        catch (InvalidDataException error) { return error.Message; }
    }
}
