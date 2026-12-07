using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentStudio.DependencyMap;

/// <summary>One target project of the cut.</summary>
internal sealed record ProjectRule
{
    /// <summary>Folder name under the tests root and suffix of the assembly name.</summary>
    public required string Name { get; init; }

    /// <summary>Main areas whose files go to this project.</summary>
    public IReadOnlyList<string> Areas { get; init; } = [];

    /// <summary>Receives files whose main area is unclear.</summary>
    public bool Fallback { get; init; }

    /// <summary>Receives Architecture files and Category=Guard tests.</summary>
    public bool Guards { get; init; }

    /// <summary>Receives test helpers that files of several projects use.</summary>
    public bool Support { get; init; }

    /// <summary>Why the cut groups these areas; recorded in the summary.</summary>
    public string? Why { get; init; }
}

/// <summary>A manual placement that wins over the computed main area.</summary>
internal sealed record Pin(string Path, string Project, string Reason);

/// <summary>
/// The cut: which project each area goes to and how the planner decides.
/// Read from a JSON file such as <c>tools/dependency-map/backend-tests-split.json</c>.
/// </summary>
internal sealed record SplitConfig
{
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Repository-relative solution that the tool loads.</summary>
    public string Solution { get; init; } = "agent-taskboard.sln";

    /// <summary>Repository-relative folder that holds the test projects to split.</summary>
    public required string TestsRoot { get; init; }

    /// <summary>
    /// Assembly and project file name with <c>{0}</c> for the project name, for
    /// example <c>OrchestratorApi.{0}.Tests</c>: repository tooling recognises a
    /// test project by its <c>.Tests</c> suffix.
    /// </summary>
    public required string ProjectName { get; init; }

    /// <summary>Minimum share of the main area among feature-area references.</summary>
    public double Threshold { get; init; } = 0.5;

    /// <summary>Folders whose first sub-folder names an area (<c>backend/Features/Runner/</c> is Runner).</summary>
    public IReadOnlyList<string> FeatureRoots { get; init; } = [];

    /// <summary>
    /// Feature folders whose sub-folders are areas of their own:
    /// <c>backend/Features/Pipeline/</c> makes <c>backend/Features/Pipeline/BatchGate/X.cs</c>
    /// the area <c>Pipeline.BatchGate</c>; its root files stay <c>Pipeline</c>.
    /// </summary>
    public IReadOnlyList<string> SubAreaRoots { get; init; } = [];

    /// <summary>Production project folder whose other sub-folders and root files are areas of their own.</summary>
    public string? ProductionRoot { get; init; }

    /// <summary>
    /// Areas that most files use in passing (shared kernel, host, contracts).
    /// They decide a file's main area only when it uses no feature area.
    /// </summary>
    public IReadOnlyList<string> GenericAreas { get; init; } = [];

    public IReadOnlyList<ProjectRule> Projects { get; init; } = [];

    /// <summary>
    /// Sources that every project compiles through the shared build props, such
    /// as module initializers. They stay where they are; what they use goes to
    /// the support project, which every project references.
    /// </summary>
    public IReadOnlyList<string> Shared { get; init; } = [];

    public IReadOnlyList<Pin> Pins { get; init; } = [];

    [JsonIgnore]
    public ProjectRule FallbackProject => Projects.Single(project => project.Fallback);

    [JsonIgnore]
    public ProjectRule GuardsProject => Projects.Single(project => project.Guards);

    [JsonIgnore]
    public ProjectRule SupportProject => Projects.Single(project => project.Support);

    public string ProjectFile(string project)
        => $"{TestsRoot}/{project}/{AssemblyName(project)}.csproj";

    public string AssemblyName(string project) => string.Format(CultureInfo.InvariantCulture, ProjectName, project);

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static SplitConfig Load(string path)
    {
        var config = JsonSerializer.Deserialize<SplitConfig>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException($"{path} is empty");
        config.Validate();
        return config;
    }

    public void Validate()
    {
        if (SchemaVersion != 1)
            throw new InvalidDataException($"Unsupported split config schema {SchemaVersion}");
        if (!ProjectName.Contains("{0}", StringComparison.Ordinal))
            throw new InvalidDataException("projectName needs {0} for the project name");
        if (Threshold is <= 0 or > 1)
            throw new InvalidDataException("threshold must be above 0 and at most 1");
        foreach (var (flag, count) in new[]
                 {
                     ("fallback", Projects.Count(project => project.Fallback)),
                     ("guards", Projects.Count(project => project.Guards)),
                     ("support", Projects.Count(project => project.Support)),
                 })
        {
            if (count != 1) throw new InvalidDataException($"Exactly one project must set {flag}; found {count}");
        }
        var duplicate = Projects.GroupBy(project => project.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null) throw new InvalidDataException($"Project {duplicate.Key} is listed twice");
        var area = Projects.SelectMany(project => project.Areas.Select(name => (name, project.Name)))
            .GroupBy(entry => entry.name, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        if (area is not null)
            throw new InvalidDataException($"Area {area.Key} maps to {string.Join(" and ", area.Select(entry => entry.Name))}");
        var unknown = Pins.FirstOrDefault(pin => !Projects.Any(project => project.Name == pin.Project));
        if (unknown is not null) throw new InvalidDataException($"Pin {unknown.Path} names unknown project {unknown.Project}");
    }

    /// <summary>The project for <paramref name="area"/>, or null when the cut does not name it.</summary>
    public ProjectRule? ProjectForArea(string area)
        => Projects.FirstOrDefault(project => project.Areas.Contains(area, StringComparer.Ordinal));
}
