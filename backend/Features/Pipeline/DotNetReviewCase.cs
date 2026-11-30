using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AgentStudio.Pipeline;

/// <summary>Source estimate of xUnit cases. Runtime data sources count as one row per attribute.</summary>
internal sealed record DotNetReviewCase(string Class, string Method, int Rows, int DynamicSources,
    IReadOnlyList<string?> Categories)
{
    internal string Name { get; } = Class + "." + Method;

    internal static IReadOnlyList<DotNetReviewCase> Read(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
        var cases = new List<DotNetReviewCase>();
        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            if (method.Parent is not ClassDeclarationSyntax type
                || type.Modifiers.Any(SyntaxKind.AbstractKeyword) || !method.Modifiers.Any(SyntaxKind.PublicKeyword))
                continue;
            var attributes = method.AttributeLists.SelectMany(list => list.Attributes).ToArray();
            if (!attributes.Any(attribute => AttributeName(attribute) is "Fact" or "SkippableFact" or "Theory" or "SkippableTheory"))
                continue;
            var owners = type.AncestorsAndSelf().Reverse().Select(node => node switch
            {
                BaseNamespaceDeclarationSyntax ns => ns.Name.ToString(),
                TypeDeclarationSyntax owner => owner.Identifier.ValueText,
                _ => null,
            }).OfType<string>();
            var inline = attributes.Count(attribute => AttributeName(attribute) == "InlineData");
            var dynamic = attributes.Count(attribute => AttributeName(attribute) is "MemberData" or "ClassData");
            cases.Add(new(string.Join('.', owners), method.Identifier.ValueText, Math.Max(1, inline + dynamic),
                dynamic, ReadCategories(type.AttributeLists).Concat(ReadCategories(method.AttributeLists)).ToArray()));
        }
        return cases;
    }

    private static string AttributeName(AttributeSyntax attribute)
    {
        var name = attribute.Name.GetLastToken().ValueText;
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
    }

    private static IEnumerable<string?> ReadCategories(SyntaxList<AttributeListSyntax> lists)
    {
        foreach (var attribute in lists.SelectMany(list => list.Attributes))
        {
            if (AttributeName(attribute) != "Trait" || attribute.ArgumentList?.Arguments is not [var key, var value])
                continue;
            if (key.Expression is LiteralExpressionSyntax { Token.Value: string name } && name != "Category")
                continue;
            // A nonliteral key or Category value needs semantic binding against the project.
            yield return key.Expression is LiteralExpressionSyntax { Token.Value: "Category" }
                && value.Expression is LiteralExpressionSyntax { Token.Value: string category } ? category : null;
        }
    }
}
