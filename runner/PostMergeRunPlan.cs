using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

public sealed record PostMergeWindowDecision(bool Close, string Reason);

/// <summary>Pure T3 admission and command selection for one fetched develop tip.</summary>
public static class PostMergeRunPlan
{
    private const string ChecksPath = RuntimeAssetContracts.MergeWindowChecksPath;
    private static readonly JsonSerializerOptions ChecksJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed record Check(string[] Paths, string[] Suites);

    public const int DefaultMaxMerges = 6;
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(30);

    public static PostMergeWindowDecision Window(int merges, DateTimeOffset? oldest,
        DateTimeOffset now, int maxMerges, TimeSpan maxAge)
    {
        if (merges >= maxMerges) return new(true, $"{merges} merges reached the {maxMerges}-merge limit");
        if (oldest is not null && now - oldest >= maxAge)
            return new(true, $"oldest merge reached the {maxAge.TotalMinutes:0}-minute limit");
        return new(false, oldest is null ? "no pending merges" : "window remains open");
    }

    public static bool IsGlobalInput(string path) => ProjectTestSelectionPolicy.IsGlobalInput(path);

    public static IReadOnlyList<string> SelectAffected(ProjectExecutionDefinition definition,
        IReadOnlyList<string> paths)
    {
        var selection = ProjectTestSelectionPolicy.Select(definition, paths);
        return Suites(definition, ProjectTestSuiteCategories.Routine)
            .Where(suite => selection.Suites.Contains(suite.Id)).Select(suite => suite.Command).ToArray();
    }

    public static IReadOnlyList<string> Build(ProjectExecutionDefinition definition,
        string kind, IReadOnlyList<string> changedPaths, string? windowSuites = null)
        => Plan(definition, kind, changedPaths, windowSuites, []).Commands;

    internal static IReadOnlyList<ProjectTestSuite> ReadChecks(string checkout,
        ProjectExecutionDefinition definition, IReadOnlyList<string> changedPaths)
    {
        var path = Path.Combine(checkout, ChecksPath);
        Check[] checks;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            RuntimeAssetContracts.MergeWindowChecks.ValidateJsonObject(document.RootElement, "checks");
            checks = document.RootElement.TryGetProperty("checks", out var rows)
                && rows.ValueKind == JsonValueKind.Array
                ? rows.Deserialize<Check[]>(ChecksJson)!
                : throw new InvalidDataException($"{ChecksPath} requires a checks array.");
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }

        var suites = definition.TestSuites.Where(suite => suite.Category is
            ProjectTestSuiteCategories.Routine or ProjectTestSuiteCategories.MergeWindow)
            .ToDictionary(suite => suite.Id, StringComparer.Ordinal);
        var selected = new List<ProjectTestSuite>();
        foreach (var check in checks)
        {
            if (check?.Paths is not { Length: > 0 } paths || paths.Any(path => string.IsNullOrWhiteSpace(path)
                    || path.StartsWith('/') || path.Contains('\\') || path.Split('/').Contains(".."))
                || check.Suites is not { Length: > 0 } ids
                || ids.Any(id => id is null || !suites.ContainsKey(id)))
                throw new InvalidDataException($"{ChecksPath} requires safe paths and declared routine or merge-window suite IDs.");

            if (changedPaths.Any(changed => paths.Any(prefix => ProjectTestSelectionPolicy.Matches(changed, prefix))))
                selected.AddRange(ids.Select(id => suites[id]));
        }
        return selected.DistinctBy(suite => suite.Id).ToArray();
    }

    internal static (IReadOnlyList<string> Commands, ReviewSuiteSelectionDto Selection) Plan(
        ProjectExecutionDefinition definition, string kind, IReadOnlyList<string> changedPaths, string? windowSuites,
        IReadOnlyList<ProjectTestSuite> checks, PostMergeQuarantineCheckRequest? request = null)
    {
        var full = kind == "nightly" || windowSuites == PostMergeWindowSuiteModes.Routine;
        var selection = ProjectTestSelectionPolicy.Select(definition, changedPaths, full);
        var commands = new List<string>();
        // A configured affected plan derives preparation from selected ecosystems
        // at execution time. The repository prepare script installs every ecosystem.
        if ((selection.Full || definition.TestSelection.Count == 0) && !string.IsNullOrWhiteSpace(definition.Commands.Prepare))
            commands.Add(definition.Commands.Prepare);
        if (!selection.Full) commands.AddRange(selection.Prepare);
        commands.AddRange(selection.Build.Select(index => definition.Commands.Build[index]));
        // Run checks against the pinned tree before an unrelated failure can end the window.
        commands.AddRange(checks.Select(suite => suite.Command));
        commands.AddRange(selection.Lint.Select(index => definition.Commands.Lint[index]));
        var routine = Suites(definition, ProjectTestSuiteCategories.Routine);
        if (selection.Full && kind != "nightly")
            commands.AddRange(Suites(definition, ProjectTestSuiteCategories.Base).Select(suite => suite.Command));
        if (routine.Count == 0)
            commands.Add("echo 'No routine test suites are configured' >&2; exit 2");
        else commands.AddRange(routine.Where(suite => selection.Suites.Contains(suite.Id)).Select(suite => suite.Command));
        if (selection.Full) commands.AddRange(definition.Commands.Test);
        var nightly = Suites(definition, ProjectTestSuiteCategories.Nightly)
            .Where(suite => kind == "nightly" || kind == "window" && request?.NightlySuiteIds.Contains(suite.Id) == true)
            .ToArray();
        commands.AddRange(nightly.Select(suite => suite.Command));
        var checkedIds = checks.Select(suite => suite.Id).ToArray();
        IReadOnlyList<string> reasons = checks.Count == 0 ? selection.Reasons
            : [.. selection.Reasons, $"Changed paths select merge-window checks: {string.Join(", ", checkedIds)}."];
        return (commands.Distinct(StringComparer.Ordinal).ToArray(),
            new(checkedIds.Union(selection.Suites).Union(nightly.Select(suite => suite.Id)).ToArray(), selection.OmittedSuites.Except(checkedIds).ToArray(), reasons));
    }

    /// <summary>
    /// Whether a command still runs after <paramref name="failed"/> commands. A red test does not
    /// hide the nightly suites; a failed prepare, build or lint stops the run, as does any red
    /// command for the commands that are not nightly suites.
    /// </summary>
    internal static bool RunsAfter(ProjectExecutionDefinition definition, IReadOnlyList<string> failed, string command)
        => failed.Count == 0
            || Suites(definition, ProjectTestSuiteCategories.Nightly).Any(suite => suite.Command == command)
                && !failed.Any(item => item == definition.Commands.Prepare
                    || definition.Commands.Build.Contains(item) || definition.Commands.Lint.Contains(item));

    /// <summary>
    /// Nightly runs shard a .NET suite across free slots. A nightly suite may start real processes
    /// that collide, so it stays in one process unless the project declares shards.
    /// </summary>
    internal static bool MayShard(string kind, ProjectTestSuite? suite, string command, int freeSlots)
        => kind == "nightly" && suite is not null && freeSlots > 1
            && (suite.Category != ProjectTestSuiteCategories.Nightly || suite.Shards is not null)
            && command.Contains("dotnet test ", StringComparison.Ordinal)
            && command.Contains("--no-build", StringComparison.Ordinal);

    /// <summary>
    /// The last tip on which the failed suite is known green. Only an earlier green receipt
    /// that attempted the nightly suite counts, including a requested quarantine check.
    /// </summary>
    internal static string? LastGreen(PostMergeProjectState state, ProjectExecutionDefinition definition, string? suiteId)
        => definition.TestSuites.Any(suite => suite.Id == suiteId && suite.Category == ProjectTestSuiteCategories.Nightly)
            ? state.Runs.LastOrDefault(run => run.Status == "green"
                && run.SuiteSelection?.AttemptedSuites.Contains(suiteId!, StringComparer.Ordinal) == true)?.TipSha
            : state.LastGreenSha;

    private static IReadOnlyList<ProjectTestSuite> Suites(ProjectExecutionDefinition definition, string category)
        => definition.TestSuites.Where(suite => suite.Category == category).ToArray();
}
