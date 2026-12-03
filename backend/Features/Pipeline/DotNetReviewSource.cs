using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AgentStudio.Pipeline;

/// <summary>Conservative evidence for removing a VSTest substring from an affected command.</summary>
internal sealed class DotNetReviewSource(string source)
{
    // Parse only pinned sources that a selected name could match. Keep the small
    // proof in the index so subsequent plans need not retain whole syntax trees.
    private readonly Lazy<IReadOnlyList<DotNetReviewCase.ClassCases>> _caseDeclarations = new(() => DotNetReviewCase.Read(source));
    internal IReadOnlyList<DotNetReviewCase.ClassCases> CaseDeclarations => _caseDeclarations.Value;

    private readonly Lazy<ExclusionProof?> _proof = new(() => ReadProof(source));
    private readonly string _searchText = source.Contains("\\u", StringComparison.OrdinalIgnoreCase)
        ? IdentifierEscape.Replace(source, match => int.TryParse(match.Value.AsSpan(2),
            System.Globalization.NumberStyles.HexNumber, null, out var scalar) && System.Text.Rune.IsValid(scalar)
                ? char.ConvertFromUtf32(scalar) : match.Value)
        : source;
    private static readonly Regex IdentifierEscape = new(@"\\(?:u[0-9a-fA-F]{4}|U[0-9a-fA-F]{8})");

    internal static IEnumerable<string> BuildInputPaths(string project)
    {
        yield return project;
        var directory = project;
        do
        {
            directory = Path.GetDirectoryName(directory)?.Replace('\\', '/') ?? "";
            var prefix = directory.Length == 0 ? "" : directory + "/";
            yield return prefix + "Directory.Build.props";
            yield return prefix + "Directory.Build.targets";
        } while (directory.Length > 0);
    }

    // Linked sources and explicit imports can add cases outside the indexed directory.
    internal static bool UsesProjectDirectory(string[] inputs, IReadOnlyDictionary<string, string?> files)
    {
        if (files.GetValueOrDefault(inputs[0]) is null) return false;
        foreach (var path in inputs)
        {
            if (!files.TryGetValue(path, out var xml)) return false;
            if (xml is null) continue;
            try
            {
                var project = XElement.Parse(xml);
                if (path == inputs[0] && (string?)project.Attribute("Sdk") != "Microsoft.NET.Sdk"
                    || project.Descendants().Any(element => element.Name.LocalName is "Import" or "Compile" or "UsingTask"))
                    return false;
            }
            catch (XmlException ex)
            {
                SilentCatch.Note(ex, "Remote review: could not determine the test project's compile inputs");
                return false;
            }
        }
        return true;
    }

    internal bool MayMatch(string selector) => _searchText.Contains(selector, StringComparison.OrdinalIgnoreCase);

    internal bool WhollyExcluded(string selector, IReadOnlySet<string> categories, string[] excludedNames)
    {
        if (_proof.Value is not { } proof || !selector.Equals(proof.ClassName, StringComparison.OrdinalIgnoreCase)
            || proof.InheritableMethods.Any(name => name.Contains(selector, StringComparison.OrdinalIgnoreCase))) return false;
        if (excludedNames.Any(name => proof.NamespacePrefix.Contains(name, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (proof.HasNestedTypes) return false;
        return excludedNames.Any(name => (proof.NamespacePrefix + proof.ClassName + ".").Contains(name,
                StringComparison.OrdinalIgnoreCase))
            || proof.ClassCategories.Any(categories.Contains)
            || proof.MethodCategories is { Length: > 0 } methods && methods.All(traits => traits.Any(categories.Contains));
    }

    private sealed record ExclusionProof(string NamespacePrefix, string ClassName, bool HasNestedTypes,
        string[] InheritableMethods, string[] ClassCategories, string[][]? MethodCategories);

    private static ExclusionProof? ReadProof(string text)
    {
        var root = CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot();
        if (root.ContainsDiagnostics || root.DescendantTrivia().Any(trivia => trivia.IsKind(SyntaxKind.IfDirectiveTrivia)))
            return null;
        var members = root.Members;
        var prefix = "";
        while (members is [BaseNamespaceDeclarationSyntax ns])
        {
            prefix += ns.Name + ".";
            members = ns.Members;
        }
        if (members is not [ClassDeclarationSyntax type] || type.TypeParameterList is not null) return null;
        var inheritableMethods = type.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(method => method.AttributeLists.Count > 0
                && method.Parent is TypeDeclarationSyntax owner && !owner.Modifiers.Any(SyntaxKind.SealedKeyword))
            .Select(method => method.Identifier.ValueText).ToArray();

        // A base or another partial declaration can supply tests absent here.
        // Every attributed method is a possible test, including custom facts.
        var canProveMethods = !type.Modifiers.Any(SyntaxKind.PartialKeyword)
            && (type.BaseList is null || type.BaseList.Types.All(baseType =>
                baseType.Type.ToString() is "IDisposable" or "System.IDisposable" or "IAsyncDisposable" or "System.IAsyncDisposable"));
        var methods = canProveMethods ? type.Members.OfType<MethodDeclarationSyntax>()
            .Where(method => method.AttributeLists.Count > 0).Select(method => Categories(method.AttributeLists)).ToArray() : null;
        return new(prefix, type.Identifier.ValueText, type.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Any(),
            inheritableMethods, Categories(type.AttributeLists), methods);
    }

    internal static string[] Categories(SyntaxList<AttributeListSyntax> attributes)
        => attributes.Where(list => list.Target is null).SelectMany(list => list.Attributes)
            .Where(attribute => attribute.Name.ToString() is "Trait" or "TraitAttribute" or "Xunit.Trait" or "Xunit.TraitAttribute")
            .Where(attribute => attribute.ArgumentList?.Arguments is
                [{ Expression: LiteralExpressionSyntax { Token.Value: "Category" } },
                 { Expression: LiteralExpressionSyntax { Token.Value: string } }])
            .Select(attribute => attribute.ArgumentList!.Arguments[1].Expression.GetFirstToken().ValueText).ToArray();
}
