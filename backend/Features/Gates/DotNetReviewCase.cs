using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AgentStudio.Gates;

/// <summary>Source estimate of xUnit cases. Runtime data sources count as one row per attribute.</summary>
internal sealed record DotNetReviewCase(string Class, string Method, int Rows, int DynamicSources,
    IReadOnlyList<string?> Categories)
{
    internal string Name { get; } = Class + "." + Method;

    internal sealed record ClassCases(string Owner, string Name, string? PartialType, string?[] Categories,
        List<DotNetReviewCase> Cases, string[] Bases, bool Abstract, bool StartsHost);

    internal static IReadOnlyList<DotNetReviewCase> ReadProject(IEnumerable<ClassCases> declarations)
    {
        var classes = declarations.ToArray();
        var partialCategories = classes.Where(type => type.PartialType is not null && type.Categories.Length > 0)
            .ToLookup(type => type.PartialType!, StringComparer.Ordinal);
        var cases = new List<DotNetReviewCase>();
        foreach (var type in classes)
        {
            if (type.Cases.Count == 0 || type.Abstract) continue;
            var categories = type.PartialType is { } key
                ? partialCategories[key].SelectMany(part => part.Categories).Distinct().ToArray()
                : type.Categories;
            cases.AddRange(categories.Length == 0 ? type.Cases
                : type.Cases.Select(test => test with { Categories = [.. categories, .. test.Categories] }));
        }
        return cases;
    }

    internal static IReadOnlyList<ClassCases> Read(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
        var declarations = new List<ClassCases>();
        foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            var categories = ReadCategories(type.AttributeLists).ToArray();
            var partial = type.Modifiers.Any(SyntaxKind.PartialKeyword);
            var methods = type.Members.OfType<MethodDeclarationSyntax>()
                .Where(method => method.Modifiers.Any(SyntaxKind.PublicKeyword) && method.AttributeLists.Count > 0)
                .ToArray();

            var owners = type.AncestorsAndSelf().Reverse().ToArray();
            var className = string.Join('.', owners.Select(node => node switch
            {
                BaseNamespaceDeclarationSyntax ns => ns.Name.ToString(),
                TypeDeclarationSyntax owner => owner.Identifier.ValueText,
                _ => null,
            }).OfType<string>());
            var cases = new List<DotNetReviewCase>();
            foreach (var method in methods)
            {
                var attributes = method.AttributeLists.SelectMany(list => list.Attributes).ToArray();
                if (!attributes.Any(attribute => AttributeName(attribute) is "Fact" or "SkippableFact" or "Theory" or "SkippableTheory"))
                    continue;
                var inline = attributes.Count(attribute => AttributeName(attribute) == "InlineData");
                var dynamic = attributes.Count(attribute => AttributeName(attribute) is "MemberData" or "ClassData");
                cases.Add(new(className, method.Identifier.ValueText, Math.Max(1, inline + dynamic),
                    dynamic, ReadCategories(method.AttributeLists).ToArray()));
            }
            var bases = type.BaseList?.Types.Select(item => item.Type switch
            {
                QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
                SimpleNameSyntax simple => simple.Identifier.ValueText,
                _ => item.Type.GetLastToken().ValueText,
            }).ToArray() ?? [];
            var startsHost = type.DescendantTokens(node => node == type || node is not TypeDeclarationSyntax)
                .Any(token => token.ValueText is
                    "WebApplicationFactory" or "TestHostFactory" or "TestServer" or "WithWebHostBuilder"
                    or "UseTestServer" or "CreateDefaultBuilder" or "UseKestrel");
            var types = owners.OfType<TypeDeclarationSyntax>().Select(owner => owner.Identifier.ValueText).ToArray();
            declarations.Add(new(types[0], string.Join('.', types), partial ? PartialTypeKey(owners) : null, categories, cases,
                bases, type.Modifiers.Any(SyntaxKind.AbstractKeyword), startsHost));
        }
        return declarations;
    }

    // Keep namespace segments distinct from nested types and include generic arity.
    private static string PartialTypeKey(SyntaxNode[] owners)
    {
        var namespaces = owners.OfType<BaseNamespaceDeclarationSyntax>()
            .Select(ns => string.Concat(ns.Name.DescendantTokens().Select(token => token.ValueText)));
        var types = owners.OfType<TypeDeclarationSyntax>()
            .Select(type => type.TypeParameterList is { } parameters
                ? $"{type.Identifier.ValueText}`{parameters.Parameters.Count}" : type.Identifier.ValueText);
        return string.Join('.', namespaces.Append(string.Join('+', types)));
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
            if (key.NameColon?.Name.Identifier.ValueText == "value" || value.NameColon?.Name.Identifier.ValueText == "name")
                (key, value) = (value, key);
            if (key.Expression is LiteralExpressionSyntax { Token.Value: string name } && name != "Category")
                continue;
            // A nonliteral key or Category value needs semantic binding against the project.
            yield return key.Expression is LiteralExpressionSyntax { Token.Value: "Category" }
                && value.Expression is LiteralExpressionSyntax { Token.Value: string category } ? category : null;
        }
    }
}
