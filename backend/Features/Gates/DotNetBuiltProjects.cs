using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AgentStudio.Gates;

/// <summary>
/// The .NET projects that the declared build commands of a verify plan build
/// (AGT-4988): the projects of each <c>dotnet build</c> solution or project
/// target and their <c>ProjectReference</c> closure. A synthesized test
/// command for a project outside this set cannot rely on <c>--no-build</c>.
/// When a declared <c>dotnet</c> build target cannot be read, the set is
/// unknown and every project counts as built, which keeps the inherited
/// command as it was. Build commands that do not start with <c>dotnet</c>
/// build no .NET project here.
/// </summary>
internal sealed partial record DotNetBuiltProjects
{
    /// <summary>Every project counts as built.</summary>
    internal static readonly DotNetBuiltProjects Unknown = new();

    private static readonly string[] BuildVerbs = ["build", "msbuild", "publish"];
    private static readonly string[] ValueOptions = ["-c", "--configuration", "-f", "--framework", "-o",
        "--output", "-r", "--runtime", "-v", "--verbosity", "-a", "--arch", "--os", "-s", "--source",
        "--version-suffix", "-p", "--property"];

    /// <summary>Repository-relative project paths with forward slashes; null when unknown.</summary>
    internal IReadOnlySet<string>? Projects { get; private init; }

    internal bool Builds(string project)
        => Projects is null || Projects.Contains(Normalize(project));

    internal static DotNetBuiltProjects Read(string repositoryPath, VerifyPlan plan)
    {
        var root = Path.GetFullPath(repositoryPath);
        var listed = new List<string>();
        foreach (var command in plan.Commands.Where(command => command.Kind == VerifyCommandKind.Build))
        {
            var tokens = Token().Matches(command.Command).Select(match => match.Value.Trim('"', '\'')).ToList();
            if (tokens.Count == 0 || !string.Equals(tokens[0], "dotnet", StringComparison.OrdinalIgnoreCase)) continue;
            if (tokens.Count < 2 || !BuildVerbs.Contains(tokens[1], StringComparer.OrdinalIgnoreCase)) continue;
            if (tokens.Any(token => token is "&&" or "||" or ";" or "|")) return Unknown;
            var directory = Path.Combine(root, command.WorkingSubdir);
            var targets = new List<string>();
            for (var index = 2; index < tokens.Count; index++)
            {
                var token = tokens[index];
                if (ValueOptions.Contains(token, StringComparer.OrdinalIgnoreCase)) { index++; continue; }
                if (token.StartsWith('-') || token.StartsWith('/')) continue;
                targets.Add(Path.GetFullPath(Path.Combine(directory, token)));
            }
            if (targets.Count == 0) targets.Add(Path.GetFullPath(directory));
            foreach (var target in targets)
            {
                var file = Directory.Exists(target) ? DiscoveredTarget(target) : target;
                if (file is null || !File.Exists(file) || ProjectsOf(file) is not { } projects) return Unknown;
                listed.AddRange(projects);
            }
        }

        var built = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(listed);
        while (pending.TryPop(out var project))
        {
            if (!built.Add(Normalize(Path.GetRelativePath(root, project)))) continue;
            if (!File.Exists(project)) continue;
            foreach (var reference in TestSelectionPlanner.ProjectReferenceEntries(project, root))
                pending.Push(Path.GetFullPath(reference.Path));
        }
        return new DotNetBuiltProjects { Projects = built };
    }

    /// <summary>What a bare <c>dotnet build</c> picks in a folder: its one solution, else its one project.</summary>
    internal static string? DiscoveredTarget(string directory)
    {
        var solutions = Directory.EnumerateFiles(directory)
            .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".sln" or ".slnx").ToArray();
        if (solutions.Length > 0) return solutions.Length == 1 ? solutions[0] : null;
        var projects = Directory.EnumerateFiles(directory, "*.*proj").ToArray();
        return projects.Length == 1 ? projects[0] : null;
    }

    /// <summary>Full paths of the projects a solution lists, or the project itself; null when unreadable.</summary>
    internal static IReadOnlyList<string>? ProjectsOf(string file)
    {
        var directory = Path.GetDirectoryName(file)!;
        try
        {
            switch (Path.GetExtension(file).ToLowerInvariant())
            {
                case ".sln":
                    return File.ReadLines(file).Select(line => SolutionProject().Match(line))
                        .Where(match => match.Success)
                        .Select(match => match.Groups["path"].Value.Replace('\\', '/'))
                        .Where(path => path.EndsWith("proj", StringComparison.OrdinalIgnoreCase))
                        .Select(path => Path.GetFullPath(Path.Combine(directory, path))).ToList();
                case ".slnx":
                    return XDocument.Load(file).Descendants()
                        .Where(element => element.Name.LocalName == "Project")
                        .Select(element => element.Attribute("Path")?.Value)
                        .OfType<string>()
                        .Select(path => Path.GetFullPath(Path.Combine(directory, path.Replace('\\', '/')))).ToList();
                default:
                    return file.EndsWith("proj", StringComparison.OrdinalIgnoreCase) ? [file] : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            SilentCatch.Note(ex, "DotNetBuiltProjects: solution inventory");
            return null;
        }
    }

    private static string Normalize(string path)
    {
        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        return normalized.TrimEnd('/');
    }

    [GeneratedRegex("\"[^\"]*\"|'[^']*'|\\S+", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    [GeneratedRegex("^Project\\(\"[^\"]*\"\\)\\s*=\\s*\"[^\"]*\"\\s*,\\s*\"(?<path>[^\"]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex SolutionProject();
}
