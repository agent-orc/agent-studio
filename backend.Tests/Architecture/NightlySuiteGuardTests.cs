using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// AGT-5505: tests with <c>Category=MachineBound</c> run in no card check and no
/// merge check. A test project that has such tests without <c>Measurement=true</c>
/// needs a suite with the category <c>nightly</c> in <c>.agent-studio/project.yml</c>,
/// otherwise nothing runs them.
/// </summary>
public sealed class NightlySuiteGuardTests
{
    [Fact]
    [Trait("Category", "Guard")]
    public void Every_project_with_machine_bound_tests_has_a_nightly_suite()
    {
        var root = RepositoryRoot.Find();
        var read = ProjectDefinitionReader.ReadWorkspace(root);
        Assert.True(read.IsValid, string.Join("; ", read.Issues.Select(issue => issue.Message)));

        var violations = NightlySuiteGuard.Violations(root, read.Definition!.TestSuites);

        Assert.True(violations.Count == 0, string.Join("\n", violations));
    }

    [Theory]
    [InlineData("""public class T { [Fact, Trait("Category", "MachineBound")] public void A() { } }""", true)]
    [InlineData("""[Trait("Category", "MachineBound")] public class T { [Theory] public void A(int x) { } }""", true)]
    [InlineData("""
        [Trait("Category", "MachineBound")] public partial class T { }
        public partial class T { [Fact, Trait("Measurement", "true")] public void A() { } [Fact] public void B() { } }
        """, true)]
    [InlineData("""
        [Trait("Category", "MachineBound")] public abstract class Proof { }
        public class T : Proof { [Fact] public void A() { } }
        """, true)]
    [InlineData("""public class T { [Fact] public void A() { } }""", false)]
    [InlineData("""public class T { [Fact, Trait("Category", "MachineBound"), Trait("Measurement", "true")] public void A() { } }""", false)]
    [InlineData("""[Trait("Measurement", "true")] public class T { [Fact, Trait("Category", "MachineBound")] public void A() { } }""", false)]
    [InlineData("""
        public class T
        {
            // [Fact, Trait("Category", "MachineBound")] public void Old() { }
            [Fact] public void A() => Use("[Fact, Trait(\"Category\", \"MachineBound\")]");
        }
        """, false)]
    public void Only_machine_bound_tests_that_measure_nothing_need_a_nightly_suite(string source, bool needed)
    {
        const string project = "sample.Tests/Sample.Tests.csproj";
        var root = Directory.CreateTempSubdirectory("nightly-suite-").FullName;
        try
        {
            void Write(string path, string text)
            {
                var full = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }
            Write(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("sample.Tests/Cases/Cases.cs", source);
            Write("sample.Tests/obj/Generated.cs", """public class G { [Fact, Trait("Category", "MachineBound")] public void A() { } }""");
            IReadOnlyList<string> Check(string category, string filter)
                => NightlySuiteGuard.Violations(root, [new("sample", category, 60, $"dotnet test {project} --no-build --filter {filter}")]);

            Assert.Empty(Check("nightly", $"\"{NightlySuiteGuard.Filter}\""));
            // A suite of another category, or one that runs only some of the tests, does not cover the project.
            string[] uncovered = needed ? [project] : [];
            Assert.Equal(uncovered, Check("machine-bound", $"\"{NightlySuiteGuard.Filter}\"").Select(line => line.Split(' ')[0]));
            Assert.Equal(uncovered, Check("nightly", "\"Category=MachineBound&FullyQualifiedName~Other\"").Select(line => line.Split(' ')[0]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

internal static class NightlySuiteGuard
{
    internal const string Filter = "Category=MachineBound&Measurement!=true";

    /// <summary>One line per project below <paramref name="root"/> whose machine-bound tests no nightly suite runs.</summary>
    public static IReadOnlyList<string> Violations(string root, IReadOnlyList<ProjectTestSuite> suites)
    {
        var files = SourceFiles(new DirectoryInfo(root)).ToLookup(file => Path.GetExtension(file), StringComparer.Ordinal);
        var projects = files[".csproj"].ToDictionary(file => Path.GetDirectoryName(file)!, file => file, StringComparer.Ordinal);
        return files[".cs"].GroupBy(file => Owner(file, projects), StringComparer.Ordinal)
            .Where(group => group.Key is not null && HasNightlyTest(group.ToArray()))
            .Select(group => Path.GetRelativePath(root, group.Key!).Replace('\\', '/'))
            .Where(project => !suites.Any(suite => suite.Category == ProjectTestSuiteCategories.Nightly
                && suite.Command.StartsWith($"dotnet test {project} ", StringComparison.Ordinal)
                && suite.Command.Contains($"--filter \"{Filter}\"", StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)
            .Select(project => $"{project} has MachineBound tests without Measurement=true but no suite with the category "
                + $"nightly. Add one to .agent-studio/project.yml with --filter \"{Filter}\".")
            .ToArray();
    }

    private static IEnumerable<string> SourceFiles(DirectoryInfo directory)
        => directory.EnumerateFiles("*.cs").Concat(directory.EnumerateFiles("*.csproj")).Select(file => file.FullName)
            .Concat(directory.EnumerateDirectories()
                .Where(child => child.LinkTarget is null && child.Name is not ("bin" or "obj" or "node_modules") && !child.Name.StartsWith('.'))
                .SelectMany(SourceFiles));

    private static string? Owner(string file, IReadOnlyDictionary<string, string> projects)
    {
        for (var folder = Path.GetDirectoryName(file); folder is not null; folder = Path.GetDirectoryName(folder))
            if (projects.TryGetValue(folder, out var project)) return project;
        return null;
    }

    private static bool HasNightlyTest(IReadOnlyList<string> files)
    {
        var sources = files.Select(CSharpSourceScanner.Read).ToArray();
        var marked = sources.Where(source => source.Contains("\"MachineBound\"", StringComparison.Ordinal)).ToArray();
        // One test is enough. A class without other parts and base types is decided by its own file,
        // so most projects need no parse of all their sources.
        return marked.Any(source => HasNightlyTest([source], complete: false))
            || marked.Length > 0 && HasNightlyTest(sources, complete: true);
    }

    private static bool HasNightlyTest(string[] sources, bool complete)
    {
        var types = sources.AsParallel().WithDegreeOfParallelism(Math.Min(4, Environment.ProcessorCount))
            .SelectMany(source => CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
            .ToLookup(type => type.Identifier.ValueText, StringComparer.Ordinal);
        return types.SelectMany(type => type).Where(type => complete
            || type.BaseList is null && !type.Modifiers.Any(SyntaxKind.PartialKeyword)).Any(type =>
        {
            // A trait on any part of the class or on a base class applies to every test of the class.
            var inherited = Traits(type, types, []).ToArray();
            return type.Members.OfType<MethodDeclarationSyntax>().Where(IsTest).Any(method =>
            {
                var traits = Traits(method).Concat(inherited).ToArray();
                return traits.Contains(("Category", "MachineBound")) && !traits.Contains(("Measurement", "true"));
            });
        });
    }

    private static IEnumerable<(string, string)> Traits(TypeDeclarationSyntax type,
        ILookup<string, TypeDeclarationSyntax> types, HashSet<string> visited)
        => !visited.Add(type.Identifier.ValueText) ? [] : types[type.Identifier.ValueText].SelectMany(part => Traits(part)
            .Concat((part.BaseList?.Types ?? []).SelectMany(parent => types[Name(parent.Type)].Take(1))
                .Where(parent => parent is not InterfaceDeclarationSyntax)
                .SelectMany(parent => Traits(parent, types, visited))));

    private static IEnumerable<(string, string)> Traits(MemberDeclarationSyntax member) => member.AttributeLists
        .SelectMany(list => list.Attributes).Where(attribute => Name(attribute.Name) is "Trait" or "TraitAttribute")
        .Select(attribute => attribute.ArgumentList?.Arguments.Select(argument =>
            (argument.Expression as LiteralExpressionSyntax)?.Token.ValueText ?? "").ToArray())
        .Where(arguments => arguments is { Length: 2 }).Select(arguments => (arguments![0], arguments[1]));

    private static bool IsTest(MethodDeclarationSyntax method) => method.AttributeLists.SelectMany(list => list.Attributes)
        .Select(attribute => Name(attribute.Name)).Any(name => name.EndsWith("Fact", StringComparison.Ordinal)
            || name.EndsWith("Theory", StringComparison.Ordinal));

    private static string Name(TypeSyntax type) => type switch
    {
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax qualified => qualified.Name.Identifier.ValueText,
        _ => "",
    };
}
