using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace AgentStudio.Tests.Architecture;

public sealed class ArchitectureTestSelectionGuardTests
{
    [Fact]
    public void Architecture_tests_are_selected_by_the_review_filter()
    {
        var root = CSharpSourceScanner.RepoRoot();
        string[] testProjects = ["backend.Tests", "runner.Tests", "task-server.Tests",
            "orchestrator-engine.Tests", "backend.Isolated.Tests"];
        var violations = testProjects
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

    private static IEnumerable<string> FindUnselectedTests(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            var name = string.Join(".", type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
                .Reverse().Select(declaration => declaration.Name.ToString()));
            if ((name + ".").Contains(".Architecture.", StringComparison.OrdinalIgnoreCase)
                || HasGuardTrait(type.AttributeLists.SelectMany(list => list.Attributes)))
                continue;

            foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
            {
                var attributes = method.AttributeLists.SelectMany(list => list.Attributes).ToArray();
                if (attributes.Any(attribute => AttributeName(attribute) is
                        "Fact" or "Theory" or "SkippableFact" or "SkippableTheory")
                    && !HasGuardTrait(attributes))
                    yield return $"{type.Identifier.ValueText}.{method.Identifier.ValueText}";
            }
        }
    }

    private static bool HasGuardTrait(IEnumerable<AttributeSyntax> attributes)
        => attributes.Any(attribute => AttributeName(attribute) == "Trait"
            && attribute.ArgumentList?.Arguments is { Count: 2 } arguments
            && arguments[0].Expression is LiteralExpressionSyntax category
            && category.Token.ValueText == "Category"
            && arguments[1].Expression is LiteralExpressionSyntax value
            && value.Token.ValueText == "Guard");

    private static string AttributeName(AttributeSyntax attribute)
        => attribute.Name.ToString().Split('.').Last().Replace("Attribute", "", StringComparison.Ordinal);
}
