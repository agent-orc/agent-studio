using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace AgentStudio.Tests.Architecture;

[Trait("Category", "Guard")]
public sealed class DockerDocsContextGuardTests
{
    [Fact]
    public void Project_docs_resources_are_in_the_docker_context()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var patterns = File.ReadAllLines(Path.Combine(root, ".dockerignore"))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#') && line != ".")
            .Select(line => (Include: line.StartsWith('!'), Pattern: Glob(line.TrimStart('!').Trim('/'))))
            .ToArray();
        var excluded = new List<string>();

        foreach (var project in new[] { "backend/OrchestratorApi.csproj", "task-server/TaskServer.csproj" })
        {
            var items = XDocument.Load(Path.Combine(root, project)).Descendants()
                .Where(item => item.Name.LocalName is "EmbeddedResource" or "Content")
                .SelectMany(item => ((string?)item.Attribute("Include") ?? "").Split(';'))
                .Select(include => include.Trim().Replace('\\', '/'))
                .Where(include => include.StartsWith("../docs/", StringComparison.Ordinal));

            foreach (var item in items)
            {
                var path = item[3..];
                var resourcePattern = Glob(path);
                var files = path.Contains('*') || path.Contains('?')
                    ? Directory.EnumerateFiles(Path.Combine(root, "docs"), "*", SearchOption.AllDirectories)
                        .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
                        .Where(file => resourcePattern.IsMatch(file))
                    : new[] { path };

                foreach (var file in files)
                {
                    var included = true;
                    foreach (var (include, pattern) in patterns)
                    {
                        // Docker also applies a directory match to its descendants.
                        for (var candidate = file; candidate.Length > 0; candidate = Parent(candidate))
                        {
                            if (!pattern.IsMatch(candidate))
                                continue;
                            included = include;
                            break;
                        }
                    }

                    if (!included)
                        excluded.Add($"{project}: {file} is excluded by .dockerignore");
                }
            }
        }

        Assert.True(excluded.Count == 0, string.Join(Environment.NewLine, excluded));
    }

    private static string Parent(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";

    // Docker's ** crosses directory separators, while * and ? stay within a segment.
    private static Regex Glob(string pattern)
    {
        var regex = Regex.Replace(Regex.Escape(pattern), @"\\\*\\\*/|\\\*\\\*|\\\*|\\\?", match => match.Value switch
        {
            @"\*\*/" => "(?:.*/)?",
            @"\*\*" => ".*",
            @"\*" => "[^/]*",
            _ => "[^/]"
        });
        return new Regex("\\A" + regex + "\\z", RegexOptions.CultureInvariant);
    }
}
