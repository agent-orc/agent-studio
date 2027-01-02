using System.Xml.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace AgentStudio.Tests.Architecture;

public sealed class ArchitectureTestSelectionGuardTests
{
    internal static readonly string[] TestProjects = ["backend.Tests", "runner.Tests", "task-server.Tests",
        "orchestrator-engine.Tests", "backend.Isolated.Tests"];

    /// <summary>The scanned test methods of each test project, shared by the guards that ask for them.</summary>
    internal static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyList<RepositoryReadingTestScanner.TestMethod>>> ScannedProjects = new(() =>
    {
        var root = CSharpSourceScanner.RepoRoot();
        return TestProjects.ToDictionary(project => project, project => RepositoryReadingTestScanner.Scan(
            CSharpSourceScanner.SourceFiles(root, project).Concat(LinkedSources(root, project)).Select(CSharpSourceScanner.Read)));
    });

    /// <summary>
    /// Repository readers that stay out of the guard filter because they would
    /// push the time it adds above 90 seconds (AGT-5582): "project: Class.Method"
    /// and the measured seconds. Empty since the first measurement: marking every
    /// reader added 57 seconds over all five projects.
    /// </summary>
    private static readonly Dictionary<string, double> TooSlowForTheGuardFilter = new(StringComparer.Ordinal);

    [Fact]
    [Trait("Category", "Guard")]
    public void Architecture_tests_are_selected_by_the_review_filter()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var violations = TestProjects
            .SelectMany(project => CSharpSourceScanner.SourceFiles(root, project + "/Architecture"))
            .SelectMany(file => FindUnselectedTests(CSharpSourceScanner.Read(file))
                .Select(test => $"{CSharpSourceScanner.Relative(root, file)}: {test}"))
            .ToArray();

        Assert.True(violations.Length == 0,
            "Architecture tests must use an Architecture namespace or Category=Guard trait:\n  "
            + string.Join("\n  ", violations));
    }

    [Fact]
    public void Guard_fires_on_deliberately_unselected_tests()
    {
        const string fixture = """
            namespace AgentStudio.Tests;

            public class MissingGuard
            {
                [Fact]
                public void Missed() { }

                [Theory, Trait("Category", "Guard")]
                public void Selected() { }
            }

            [Trait("Category", "Guard")]
            public class MarkedGuard
            {
                [Fact]
                public void Selected() { }
            }

            public class Helper { }
            """;

        Assert.Equal(["MissingGuard.Missed"], FindUnselectedTests(fixture));
    }

    [Fact]
    public void Guard_accepts_architecture_namespaces()
    {
        const string fixture = """
            namespace AgentStudio.Tests
            {
                namespace Architecture
                {
                    public class Included
                    {
                        [Fact]
                        public void Selected() { }
                    }
                }
            }
            """;

        Assert.Empty(FindUnselectedTests(fixture));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Tests_that_read_repository_files_carry_the_guard_trait()
    {
        var unmarked = ScannedProjects.Value.SelectMany(project => Unmarked(project.Value)
            .Select(test => $"{project.Key}: {test}")).ToArray();

        var violations = unmarked.Where(test => !TooSlowForTheGuardFilter.ContainsKey(test)).ToArray();
        Assert.True(violations.Length == 0,
            "These tests read repository files outside their fixtures and miss the trait Category=Guard "
            + "(rule: docs/areas/gates-and-review/guide.md):\n  " + string.Join("\n  ", violations));
        Assert.Empty(TooSlowForTheGuardFilter.Keys.Except(unmarked));
    }

    [Fact]
    public void Guard_fires_on_an_unmarked_test_that_reads_the_repository_root()
    {
        const string helpers = """
            internal static class Files
            {
                public static string Policy => File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "deploy", "policy.json"));
            }

            public abstract class HostTests
            {
                protected HostTests() => File.Copy(Path.Combine(RepositoryRoot.Find(), "AGENTS.md"), "copy");
            }
            """;
        const string fixture = """
            public class Readers
            {
                private readonly string _guide;
                private static readonly string Captures = Path.Combine(Root(), "testdata", "captures");

                public Readers() => _guide = Path.Combine(Root(), "docs", "guide.md");

                [Fact]
                public void Unmarked() { var root = RepositoryRoot.Find(); File.ReadAllText(Path.Combine(root, "AGENTS.md")); }

                [Fact]
                public void Through_a_field() => File.ReadAllText(_guide);

                [Fact]
                public void Through_another_class() => Assert.NotEmpty(Files.Policy);

                [Fact]
                [Trait("Category", "Guard")]
                public void Marked() => File.ReadAllText(Path.Combine(Root(), "AGENTS.md"));

                [Fact, Trait("Category", "MachineBound")]
                public void Machine_bound() => File.ReadAllText(Path.Combine(Root(), "AGENTS.md"));

                [Fact]
                public void Own_fixture()
                {
                    File.ReadAllText(Path.Combine(Root(), "backend.Tests", "Fixtures", "sample.json"));
                    File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "sample.json"));
                    Directory.GetFiles(Captures);
                }

                private static string Root([CallerFilePath] string source = "")
                {
                    var current = Path.GetDirectoryName(source);
                    while (!File.Exists(Path.Combine(current, "agent-taskboard.sln"))) current = Path.GetDirectoryName(current);
                    return current;
                }
            }

            public class Inherited : HostTests
            {
                [Theory]
                public void Reads_in_the_constructor(int value) { }
            }
            """;

        Assert.Equal(["Readers.Unmarked", "Readers.Through_a_field", "Readers.Through_another_class",
            "Inherited.Reads_in_the_constructor"], FindUnmarkedRepositoryReaders([helpers, fixture]));
    }

    private static IEnumerable<string> FindUnmarkedRepositoryReaders(IEnumerable<string> sources)
        => Unmarked(RepositoryReadingTestScanner.Scan(sources));

    private static IEnumerable<string> Unmarked(IEnumerable<RepositoryReadingTestScanner.TestMethod> tests)
        => tests.Where(test => test.ReadsRepository && !test.HasGuard && !test.IsMachineBound).Select(test => test.Name);

    /// <summary>Sources outside the folder of a test project that its project files compile into it.</summary>
    private static IEnumerable<string> LinkedSources(string root, string project)
        => Directory.EnumerateFiles(Path.Combine(root, project), "*.csproj", SearchOption.AllDirectories)
            .SelectMany(file => XDocument.Load(file).Descendants("Compile").Select(item => item.Attribute("Include")?.Value)
                .Where(include => include?.StartsWith("..", StringComparison.Ordinal) == true)
                .Select(include => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, include!.Replace('\\', '/')))))
            .Where(file => !file.StartsWith(Path.Combine(root, project) + Path.DirectorySeparatorChar, StringComparison.Ordinal));

    private static IEnumerable<string> FindUnselectedTests(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            var name = string.Join(".", type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
                .Reverse().Select(declaration => declaration.Name.ToString()));
            if ((name + ".").Contains(".Architecture.", StringComparison.OrdinalIgnoreCase)
                || HasCategoryTrait(type.AttributeLists.SelectMany(list => list.Attributes), "Guard"))
                continue;

            foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
            {
                var attributes = method.AttributeLists.SelectMany(list => list.Attributes).ToArray();
                if (attributes.Any(IsTestAttribute) && !HasCategoryTrait(attributes, "Guard"))
                    yield return $"{type.Identifier.ValueText}.{method.Identifier.ValueText}";
            }
        }
    }

    internal static bool IsTestAttribute(AttributeSyntax attribute)
        => AttributeName(attribute) is "Fact" or "Theory" or "SkippableFact" or "SkippableTheory";

    internal static bool HasCategoryTrait(IEnumerable<AttributeSyntax> attributes, string expected)
        => attributes.Any(attribute => AttributeName(attribute) == "Trait"
            && attribute.ArgumentList?.Arguments is { Count: 2 } arguments
            && arguments[0].Expression is LiteralExpressionSyntax category
            && category.Token.ValueText == "Category"
            && arguments[1].Expression is LiteralExpressionSyntax value
            && value.Token.ValueText == expected);

    private static string AttributeName(AttributeSyntax attribute)
        => attribute.Name.ToString().Split('.').Last().Replace("Attribute", "", StringComparison.Ordinal);
}
