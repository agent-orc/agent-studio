using System.Text.RegularExpressions;
using AgentStudio.Git;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AgentStudio.Deploy;

/// <param name="Reasons">Why the change is refused, in plain words; empty when it is allowed.</param>
public sealed record QuickChangeVerdict(IReadOnlyList<string> Reasons)
{
    public bool Allowed => Reasons.Count == 0;
}

/// <summary>
/// AGT-5565: whether the changed files of a delivery may go live as a quick
/// change. The Owner can allow a few server files for the running Studio. An unknown or
/// empty list, a removed or moved file and every path the rule does not know
/// are refused, so a new kind of file never slips through.
/// </summary>
public static partial class QuickChangePolicy
{
    public static bool IsServer(string path) => path.StartsWith("backend/Features/", StringComparison.Ordinal)
        && path.EndsWith(".cs", StringComparison.Ordinal);

    public static bool UsesServer(IReadOnlyList<GitPathChange>? changes)
        => changes?.Any(change => IsServer(change.Path)) == true;

    public const int MaxFiles = 5;

    public static readonly IReadOnlyList<string> InterfaceFolders =
        ["frontend/src/", "src/app/", "src/assets/", "public/"];

    public static readonly IReadOnlyList<string> AllowedEndings =
        [".html", ".scss", ".css", ".ts", ".svg", ".png", ".webp", ".md"];

    /// <summary>Areas a quick change never touches: sign-in, rights, deletion and stored data.</summary>
    public static readonly IReadOnlyList<string> ExcludedWords =
    [
        "auth", "login", "sign-in", "signin", "security", "permission", "iam", "role",
        "delete", "deletion", "retention", "migration",
    ];

    private static readonly HashSet<string> PackageFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "package.json", "package-lock.json", "npm-shrinkwrap.json", "yarn.lock", "pnpm-lock.yaml",
        "pnpm-workspace.yaml", "bun.lock", "bun.lockb", "deno.lock", "packages.lock.json",
    };

    /// <param name="changes">The changed paths with their status; null when they could not be read.</param>
    public static QuickChangeVerdict Evaluate(IReadOnlyList<GitPathChange>? changes,
        string scope = QuickScopes.Interface, Func<string, QuickFileEdit?>? changedLines = null,
        Func<IReadOnlyList<string>?>? routeSources = null)
    {
        if (changes is null) return new(["Studio could not read which files the change touches."]);
        if (changes.Count == 0) return new(["The change touches no file."]);
        var reasons = new List<string>();
        if (changes.Count > MaxFiles)
            reasons.Add($"The change touches {changes.Count} files; a quick change may touch at most {MaxFiles}.");
        // Interface changes and files without methods need no repository-wide lookup.
        var handlers = new Lazy<HashSet<string>?>(() => RouteHandlers(routeSources?.Invoke()));
        reasons.AddRange(changes.Select(change => Refusal(change, scope, changedLines, handlers)).OfType<string>());
        return new(reasons);
    }

    private static string? Refusal(GitPathChange change, string scope,
        Func<string, QuickFileEdit?>? changedLines, Lazy<HashSet<string>?> handlers)
    {
        var path = change.Path;
        if (change.Status == "D") return $"{path} is deleted; a quick change only adds or edits files.";
        if (change.Status == "R")
            return $"{change.OldPath} is renamed to {path}; a quick change only adds or edits files.";
        if (change.Status is not ("A" or "M")) return $"{path} has a kind of change Studio does not know.";

        var segments = path.Split('/');
        if (segments.Any(segment => segment.StartsWith('.')))
            return $"{path} is in a folder or file whose name starts with a dot.";
        if (PackageFiles.Contains(segments[^1])
            || segments[^1].EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            return $"{path} is a package or lock file.";
        var server = IsServer(path);
        if (segments.Any(segment => segment is ".." or "") || path.Contains('\\') || path.Any(char.IsControl))
            return $"{path} is not a regular path.";
        if (server)
        {
            if (scope != QuickScopes.InterfaceAndServer) return $"{path} is outside the interface folders.";
            if (segments[2] is "Security" or "Deploy" or "Git"
                || segments.Any(segment => segment.Equals("Packages", StringComparison.OrdinalIgnoreCase)))
                return $"{path} is in a protected server folder.";
            if (StoredFiles.Contains(path) || segments[^1].Contains("Store", StringComparison.OrdinalIgnoreCase))
                return $"{path} stores data.";
            var edit = changedLines?.Invoke(path);
            if (edit is null || edit.ChangedLines.Length == 0 || edit.ChangedLines.Contains('\0'))
                return $"Studio could not read the changed lines of {path}.";
            if (RouteRefusal(path, edit, handlers) is { } refusal) return refusal;
            var lines = edit.ChangedLines;
            if (Regex.IsMatch(lines, """(?:^[+-]|[=(,:])\s*[$@]*"/""", RegexOptions.Multiline))
                return $"{path} changes a possible route path.";
            if (Regex.IsMatch(lines, @"\b(?:JsonSerializer|DurableFile|WriteAllText|WriteAllBytes|WriteJson|JsonFile|SaveChanges|Authorize|RequireAuthorization|AllowAnonymous|Delete\w*)\b"))
                return $"{path} touches rights, deletion or stored data.";
        }
        else
        {
            if (!InterfaceFolders.Any(folder => path.StartsWith(folder, StringComparison.Ordinal)))
                return $"{path} is outside the interface folders.";
            if (!AllowedEndings.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                return $"{path} is not a kind of file a quick change may touch.";
        }
        var word = ExcludedWords.FirstOrDefault(word =>
            segments.Any(segment => segment.Contains(word, StringComparison.OrdinalIgnoreCase)));
        return word is null ? null : $"{path} belongs to an excluded area (\"{word}\").";
    }

    [GeneratedRegex(@"\bMap(?:Get|Post|Put|Delete|Patch|Methods|Group|Controllers|ControllerRoute|Hub|Fallback|HealthChecks|Route|[A-Z]\w*Endpoints|[A-Z]\w*Routes)?\b")]
    private static partial Regex RouteName();

    private static string? RouteRefusal(string path, QuickFileEdit edit, Lazy<HashSet<string>?> handlers)
    {
        foreach (var source in new[] { edit.Before, edit.After })
        {
            if (Inspect(source) is not { } root)
                return $"Studio could not check {path} for routes.";
            if (Mappings(root).Any() || root.DescendantNodes().OfType<AttributeSyntax>().Any(IsRouteAttribute))
                return $"{path} maps routes.";
            foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                if (handlers.Value is not { } names)
                    return $"Studio could not check the route handlers of {path}.";
                if (names.Contains(method.Identifier.ValueText))
                    return $"{path} declares a route handler named {method.Identifier.ValueText}.";
            }
        }
        return null;
    }

    private static SyntaxNode? Inspect(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        return root.ContainsDiagnostics || root.DescendantTrivia().Any(item => item.IsKind(SyntaxKind.DisabledTextTrivia))
            ? null : root;
    }

    private static bool IsRouteAttribute(AttributeSyntax attribute)
    {
        var name = attribute.Name.GetLastToken().ValueText;
        return name is "Route" or "RouteAttribute" or "AcceptVerbs" or "AcceptVerbsAttribute"
            || name.StartsWith("Http", StringComparison.Ordinal);
    }

    private static IEnumerable<InvocationExpressionSyntax> Mappings(SyntaxNode root)
    {
        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var name = call.Expression switch
            {
                MemberAccessExpressionSyntax member => member.Name,
                MemberBindingExpressionSyntax binding => binding.Name,
                SimpleNameSyntax simple => simple,
                _ => null,
            };
            if (name is not null && RouteName().IsMatch(name.Identifier.ValueText)) yield return call;
        }
    }

    // A name match covers qualified method groups, overloads and static imports.
    // Keep every candidate in the arguments when the binding is ambiguous.
    private static HashSet<string>? RouteHandlers(IReadOnlyList<string>? sources)
    {
        if (sources is null) return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            if (Inspect(source) is not { } root) return null;
            foreach (var mapping in Mappings(root))
                foreach (var name in mapping.ArgumentList.DescendantNodes().OfType<SimpleNameSyntax>())
                    names.Add(name.Identifier.ValueText);
        }
        return names;
    }
}
