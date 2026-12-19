using System.Text.RegularExpressions;
using Xunit;

namespace AgentStudio.Tests.Architecture;

[Trait("Category", "Guard")]
public sealed class TeamMemberNamingGuardTests
{
    // Match the old domain term and identifier segments without matching
    // unrelated words such as "personal", "personality" and "impersonate".
    private static readonly Regex OldName = new(
        @"(?<![A-Za-z])personas?(?![a-z])|Personas?(?![a-z])|PERSONAS?(?![A-Z])",
        RegexOptions.CultureInvariant);

    private static readonly string[] Roots =
    [
        ".agent-studio", "backend", "backend.Tests", "backend.Isolated.Tests", "cli-hosting",
        "contracts", "docs/app", "frontend", "operations-agent", "operations-server",
        "operations-server.Tests", "orchestration-decisions", "orchestrator-engine",
        "orchestrator-engine.Tests", "prompts", "runner", "runner.Tests", "scenarios", "scripts",
        "setup", "setup.Tests", "studio-bff", "task-server", "task-server.Tests", "tools",
    ];

    private static readonly HashSet<string> ExcludedDirectories =
        ["bin", "obj", "node_modules", ".angular", ".git", "dist", "coverage", "test-results", "playwright-report"];

    private static readonly HashSet<string> Extensions =
        [".cs", ".csproj", ".ts", ".js", ".mjs", ".cjs", ".html", ".json", ".scss", ".css",
         ".md", ".py", ".sh", ".bash", ".sql", ".tsv", ".yml", ".yaml", ".patch"];

    private const string Inventory = "backend.Tests/Architecture/Fixtures/team-member-name-compatibility.tsv";
    private const string ThisTest = "backend.Tests/Guards/Architecture/TeamMemberNamingGuardTests.cs";

    [Fact]
    public void The_old_name_appears_only_at_reviewed_compatibility_sites()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var expected = File.ReadLines(Path.Combine(root, Inventory))
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToList();
        var unexpected = new List<string>();

        foreach (var file in Roots.SelectMany(directory => Files(Path.Combine(root, directory))))
        {
            var path = CSharpSourceScanner.Relative(root, file);
            if (path is Inventory or ThisTest) continue;
            if (OldName.IsMatch(path)) Check(path, "<file path>", 0);
            if (!Extensions.Contains(Path.GetExtension(file)) || Path.GetFileName(file) is "package-lock.json") continue;

            var lineNumber = 0;
            foreach (var line in File.ReadLines(file))
            {
                lineNumber++;
                if (OldName.IsMatch(line)) Check(path, line.Trim(), lineNumber);
            }
        }

        Assert.True(unexpected.Count == 0 && expected.Count == 0,
            "Unexpected old names:\n" + string.Join('\n', unexpected) +
            "\nUnused compatibility entries:\n" + string.Join('\n', expected));

        void Check(string path, string line, int lineNumber)
        {
            if (!expected.Remove(path + "\t" + line))
                unexpected.Add($"{path}:{lineNumber}: {line}");
        }
    }

    private static IEnumerable<string> Files(string directory)
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var file in Directory.EnumerateFiles(directory)) yield return file;
        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (ExcludedDirectories.Contains(Path.GetFileName(child)) ||
                (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
            foreach (var file in Files(child)) yield return file;
        }
    }
}
