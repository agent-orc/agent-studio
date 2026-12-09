using System.Text;
using System.Text.RegularExpressions;

namespace AgentStudio.Docs.Dossier;

/// <summary>How the Studio renders a Dossier entrypoint.</summary>
public static class DossierEntryFormats
{
    public const string Html = "html";
    public const string Markdown = "markdown";

    public static bool IsKnown(string? format) => format is Html or Markdown;

    /// <summary>The entrypoint file name a page of this format is stored as.</summary>
    public static string EntryFile(string format) => format == Markdown ? "index.md" : "index.html";
}

/// <summary>
/// The limits a published Dossier page must meet (AGT-4761): at most 2 MiB of
/// UTF-8, and no script or stylesheet loaded from another host. The Studio
/// renders an HTML page in its existing sandboxed frame (opaque origin, deny-by-
/// default CSP), so this check refuses what the frame would only block
/// silently; it is not the security boundary itself.
/// </summary>
public static partial class DossierPagePolicy
{
    public const int MaxPageBytes = 2 * 1024 * 1024;

    public sealed record Refusal(string Code, string Message);

    /// <summary>Null when the page may be stored, otherwise the refusal.</summary>
    public static Refusal? Check(string? format, string? content)
    {
        if (!DossierEntryFormats.IsKnown(format))
            return new("invalid-format", "The page format is html or markdown.");
        if (string.IsNullOrWhiteSpace(content))
            return new("page-empty", "The page has no content.");
        var bytes = Encoding.UTF8.GetByteCount(content);
        if (bytes > MaxPageBytes)
            return new("page-too-large", $"The page has {bytes} bytes; a Dossier page holds at most {MaxPageBytes} bytes (2 MiB).");
        string? resource;
        try { resource = RemoteResource(content); }
        catch (RegexMatchTimeoutException)
        {
            return new("page-unscannable", "The page could not be checked for remote scripts and stylesheets in time.");
        }
        return resource is null ? null : new("remote-resource",
            $"The page loads {resource} from another host. Inline the script or stylesheet, or link to it as a plain anchor.");
    }

    /// <summary>A short description of the first script or stylesheet loaded from another host, or null.</summary>
    internal static string? RemoteResource(string content)
    {
        foreach (Match tag in ScriptTag().Matches(content))
        {
            if (Attribute(tag.Groups["attrs"].Value, "src") is { } src && IsRemote(src)) return $"the script {src}";
            if (RemoteImport().Match(tag.Groups["body"].Value) is { Success: true } import)
                return $"the module {import.Groups["url"].Value}";
        }
        foreach (Match tag in LinkTag().Matches(content))
        {
            var rel = Attribute(tag.Value, "rel")?.ToLowerInvariant() ?? "";
            if (!(rel.Contains("stylesheet") || rel.Contains("preload") || rel.Contains("modulepreload") || rel.Contains("import")))
                continue;
            if (Attribute(tag.Value, "href") is { } href && IsRemote(href)) return $"the stylesheet {href}";
        }
        if (CssImport().Match(content) is { Success: true } css) return $"the stylesheet {css.Groups["url"].Value}";
        return null;
    }

    private static bool IsRemote(string url)
    {
        var value = url.Trim();
        return value.StartsWith("//", StringComparison.Ordinal)
            || value.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https:", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Attribute(string tag, string name)
    {
        var match = Regex.Match(tag, $@"\b{name}\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return match.Success ? match.Groups["v"].Value : null;
    }

    [GeneratedRegex(@"<script\b(?<attrs>[^>]*)>(?<body>[\s\S]*?)(?:</script\s*>|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex ScriptTag();

    [GeneratedRegex(@"<link\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex LinkTag();

    [GeneratedRegex(@"\bimport\b[^;'""]*?\(?\s*[""'](?<url>(?:https?:)?//[^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex RemoteImport();

    [GeneratedRegex(@"@import\s+(?:url\(\s*)?[""']?(?<url>(?:https?:)?//[^""')\s;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex CssImport();
}
