using System.Text.Json;
using Xunit;
using Places = AgentStudio.Tests.Architecture.RepositoryReadingTestScanner.Places;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// Keeps backend.Tests/Architecture/agent-check-guard-readers.json complete. The author check runs
/// only the guard classes recorded there when a change lies in frontend/, in
/// docs/ or in Markdown files of the repository root, so a reader that the
/// record misses would first turn red on develop.
/// </summary>
[Trait("Category", "Guard")]
public sealed class GuardReaderRecordTests
{
    private const string RecordFile = "backend.Tests/Architecture/agent-check-guard-readers.json";

    private static readonly (Places Place, string Key)[] Keys =
    [
        (Places.Frontend, "frontend"), (Places.Docs, "docs"), (Places.Root, "root"), (Places.Undetermined, "undetermined"),
    ];

    [Fact]
    public void Record_names_every_guard_class_that_reads_the_frontend_the_documents_or_the_root()
    {
        var record = ReadRecord(File.ReadAllText(Path.Combine(CSharpSourceScanner.RepoRoot(), RecordFile)));
        var violations = ArchitectureTestSelectionGuardTests.ScannedProjects.Value
            .SelectMany(project => Violations(project.Key, project.Value, record)).ToList();
        violations.AddRange(record.Select(entry => entry.Project).Distinct()
            .Except(ArchitectureTestSelectionGuardTests.TestProjects).Select(project => $"remove the unknown project {project}"));

        Assert.True(violations.Count == 0,
            $"{RecordFile} must name the guard classes that read these places (rule: docs/areas/gates-and-review/guide.md):\n  "
            + string.Join("\n  ", violations.Order(StringComparer.Ordinal)));
    }

    [Fact]
    public void Guard_fires_on_an_unrecorded_reader_and_on_a_class_without_guard_tests()
    {
        const string fixture = """
            namespace AgentStudio.Tests.Architecture;

            public class Recorded { [Fact] public void Reads() => File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "docs", "guide.md")); }
            public class Missing { [Fact] public void Reads() => File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "frontend", "package.json")); }
            public class Unclear { [Fact] public void Reads() => Product.Scan(RepositoryRoot.Find()); }
            public class Elsewhere { [Fact] public void Reads() => File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "deploy", "policy.json")); }
            """;
        var record = ReadRecord("""{ "frontend": {}, "docs": { "x.Tests": ["Recorded", "Removed"] }, "root": {}, "undetermined": {} }""");

        Assert.Equal(["""add "Missing" to "frontend" of "x.Tests" """.Trim(), """add "Unclear" to "undetermined" of "x.Tests" """.Trim(),
            """remove "Removed" of "x.Tests": it has no guard test"""],
            Violations("x.Tests", RepositoryReadingTestScanner.Scan([fixture]), record).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("""File.ReadAllText(Path.Combine(Root(), "frontend/package.json"))""", Places.Frontend)]
    [InlineData("""File.ReadAllText($"{Root()}/docs/guide.md")""", Places.Docs)]
    [InlineData("""File.ReadAllText(Path.Combine(Root(), "AGENTS.md"))""", Places.Root)]
    [InlineData("""File.ReadAllText(Path.Combine(Root(), "backend", "AGENTS.md"))""", Places.None)]
    [InlineData("""{ var root = Root(); foreach (var file in new[] { "docs/a.md", "README.md" }) Read(root, file); }""", Places.Docs | Places.Root)]
    [InlineData("""Folders.Select(folder => Path.Combine(Root(), folder)).ToArray()""", Places.Frontend | Places.Docs)]
    [InlineData("""ReadBelowRoot("docs/guide.md")""", Places.Docs)]
    [InlineData("""ReadBelowRoot(Product.Location)""", Places.Undetermined)]
    [InlineData("""new[] { "docs/a.md" }.Select(ReadBelowRoot).ToArray()""", Places.Undetermined)]
    [InlineData("""Directory.GetFiles(Root(), "*.md")""", Places.Undetermined)]
    [InlineData("""Directory.EnumerateDirectories(Root())""", Places.Undetermined)]
    [InlineData("""Directory.EnumerateDirectories(Root(), "*.Tests").Select(Path.GetFileName).Select(folder => Path.Combine(Root(), folder)).ToArray()""", Places.None)]
    [InlineData("""Directory.EnumerateDirectories(Root()).SelectMany(folder => Directory.EnumerateFiles(folder, "*.csproj")).ToArray()""", Places.None)]
    [InlineData("""Directory.EnumerateDirectories(Root()).SelectMany(folder => Directory.EnumerateFiles(folder, "*.html")).ToArray()""", Places.Undetermined)]
    [InlineData("""new[] { "docs/README.md" }.Select(Path.GetFileName).Select(name => Path.Combine(Root(), name)).ToArray()""", Places.Undetermined)]
    [InlineData("""Start(Root(), "ls-files")""", Places.Undetermined)]
    [InlineData("""Process.Start(new ProcessStartInfo("git") { WorkingDirectory = Root() })""", Places.Undetermined)]
    [InlineData("""File.ReadAllText(Path.Combine(Root(), "backend", "..", "docs", "a.md"))""", Places.Undetermined)]
    [InlineData("""File.ReadAllText(Path.Combine(Root(), "backend/../docs/a.md"))""", Places.Undetermined)]
    [InlineData("""File.ReadAllText(Path.Combine(MarkedRoot(), "backend", "a.cs"))""", Places.Root)]
    [InlineData("""File.ReadAllText(Path.Combine(DocumentFolder(), "a.md"))""", Places.Undetermined)]
    public void Scan_resolves_the_place_of_a_read_or_reports_it_as_undetermined(string body, object expected)
    {
        var fixture = $$"""
            public class Readers
            {
                private static readonly string[] Folders = ["frontend", "docs"];

                [Fact]
                public void Test() {{(body.StartsWith('{') ? body : $"=> {body};")}}

                private static string Root() => RepositoryRoot.Find();
                private static string Read(string root, string path) => File.ReadAllText(Path.Combine(root, path));
                private static string ReadBelowRoot(string path) => Read(Root(), path);
                private static void Start(string folder, string command) => Process.Start(new ProcessStartInfo(command) { WorkingDirectory = folder });
                private static string MarkedRoot([CallerFilePath] string source = "")
                {
                    var current = Path.GetDirectoryName(source);
                    while (!File.Exists(Path.Combine(current, "AGENTS.md"))) current = Path.GetDirectoryName(current);
                    return current;
                }
                private static string DocumentFolder([CallerFilePath] string source = "")
                {
                    var current = Path.GetDirectoryName(source);
                    while (!Directory.Exists(Path.Combine(current, "docs"))) current = Path.GetDirectoryName(current);
                    return Path.Combine(current, "docs");
                }
            }
            """;

        Assert.Equal((Places)expected, Assert.Single(RepositoryReadingTestScanner.Scan([fixture])).Places);
    }

    [Theory]
    [InlineData("""Read(root, "docs/a.md"); Read(root, "frontend/b.ts");""", Places.Docs | Places.Frontend)]
    [InlineData("""Read(root, "backend/a.cs"); Nested(root, "README.md"); Nested(root, "docs/a.md");""", Places.Root | Places.Docs)]
    [InlineData("""Read(root, "backend/a.cs"); Read(root, Product.Location);""", Places.Undetermined)]
    [InlineData("""Read(root, "backend/a.cs"); Product.Scan(root);""", Places.Undetermined)]
    [InlineData("""Read(root, "docs/a.md"); Again(root, "backend");""", Places.Docs | Places.Undetermined)]
    [InlineData("""Replace(root, "docs/a.md");""", Places.Docs)]
    [InlineData("""Inherited(root);""", Places.Undetermined)]
    public void Scan_follows_every_nested_helper_call_that_receives_the_root(string helperBody, object expected)
    {
        var fixture = $$"""
            public abstract class Readers
            {
                [Fact]
                public void Test() => Helper(RepositoryRoot.Find());

                private static void Helper(string root) { {{helperBody}} }
                private static void Nested(string folder, string path) => Read(folder, path);
                private static void Replace(string folder, string path) => Read(folder, path);
                private static void Again(string folder, string path) { Read(folder, path); Again(folder, "docs"); }
                protected abstract void Inherited(string folder);
                private static string Read(string folder, string path) => File.ReadAllText(Path.Combine(folder, path));
            }
            """;

        Assert.Equal((Places)expected, Assert.Single(RepositoryReadingTestScanner.Scan([fixture])).Places);
    }

    [Fact]
    public void Scan_reports_an_inherited_reader_in_the_classes_that_run_it()
    {
        const string fixture = """
            public abstract class Contract
            {
                [Fact]
                public void Reads() => File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "docs", "guide.md"));
            }
            public class First : Contract { }
            public class Outer { public class Second : Contract { } }
            """;

        Assert.Equal(["First", "Outer+Second"], Assert.Single(RepositoryReadingTestScanner.Scan([fixture])).Classes.Order(StringComparer.Ordinal));
    }

    private static IEnumerable<string> Violations(string project, IReadOnlyList<RepositoryReadingTestScanner.TestMethod> tests,
        IReadOnlyList<(string Key, string Project, string Class)> record)
    {
        var guards = tests.Where(test => (test.HasGuard || test.InArchitectureNamespace) && !test.IsMachineBound).ToArray();
        var recorded = record.Where(entry => entry.Project == project).ToArray();
        foreach (var (place, key) in Keys)
            foreach (var reader in guards.Where(test => test.ReadsRepository && test.Places.HasFlag(place))
                         .SelectMany(test => test.Classes).Distinct().Where(name => !recorded.Contains((key, project, name))))
                yield return $"add \"{reader}\" to \"{key}\" of \"{project}\"";

        foreach (var stale in recorded.Select(entry => entry.Class).Distinct().Except(guards.SelectMany(test => test.Classes)))
            yield return $"remove \"{stale}\" of \"{project}\": it has no guard test";
    }

    private static IReadOnlyList<(string Key, string Project, string Class)> ReadRecord(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Keys.SelectMany(entry => document.RootElement.GetProperty(entry.Key).EnumerateObject()
            .SelectMany(project => project.Value.EnumerateArray().Select(name => (entry.Key, project.Name, name.GetString()!)))).ToArray();
    }
}
