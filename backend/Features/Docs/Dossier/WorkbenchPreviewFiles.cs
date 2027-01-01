using AgentStudio.Shared;

namespace AgentStudio.Docs;

/// <summary>One HTML file below a Dossier folder, as the Concept tab previews it (AGT-5027).</summary>
/// <param name="Path">Folder-relative path with forward slashes, the address the file route takes.</param>
/// <param name="RepoPath">Repository-relative path, for display.</param>
public record WorkbenchPreviewFile(string Path, string RepoPath, long Bytes);

/// <summary>Body of <c>GET /api/projects/{project}/workbenches/{id}/previews</c>.</summary>
public record WorkbenchPreviewList(string WorkbenchId, string Folder, List<WorkbenchPreviewFile> Items);

/// <summary>
/// AGT-5027: the HTML previews of a delivered Dossier. The Concept tab lists
/// every <c>.html</c> file below the Dossier folder and frames one file at a
/// time through a read-only route. Agent-written HTML is untrusted: the route
/// sends <see cref="ContentSecurityPolicy"/>, so the file runs on an opaque
/// origin even when it is opened in a tab of its own. Paths are normalised and
/// must stay inside the Dossier folder without a link or Git metadata.
/// </summary>
public static class WorkbenchPreviewFiles
{
    /// <summary>The sandbox the route sends: scripts run, never with the Studio origin.</summary>
    public const string ContentSecurityPolicy = "sandbox allow-scripts; form-action 'none'; frame-ancestors 'self'";

    internal const int MaxFiles = 200;
    private const int MaxDepth = 8;
    private const long MaxBytes = 20L * 1024 * 1024;

    private static readonly HashSet<string> HtmlExtensions = new(StringComparer.OrdinalIgnoreCase) { ".html", ".htm" };

    // A framed prototype loads its sibling styles, scripts and images by relative path.
    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".woff2"] = "font/woff2",
    };

    /// <summary>
    /// The Dossier folder: the folder named like the Dossier that holds its
    /// <c>workbench.json</c>, at or above the entry page; else the entry page's folder.
    /// </summary>
    public static string? FolderOf(string sourceRoot, WorkbenchListItem item)
    {
        if (!item.Valid || string.IsNullOrWhiteSpace(item.EntryPath) || Path.IsPathRooted(item.EntryPath)) return null;
        string root, entry;
        try
        {
            root = Path.GetFullPath(sourceRoot);
            entry = Path.GetFullPath(Path.Combine(root, item.EntryPath.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        if (!FilesystemPathBoundary.IsRegularFileUnder(root, entry)) return null;
        var entryFolder = Path.GetDirectoryName(entry)!;
        for (var folder = entryFolder; folder != null && folder.Length > root.Length; folder = Path.GetDirectoryName(folder))
        {
            if (string.Equals(Path.GetFileName(folder), item.Id, StringComparison.Ordinal)
                && File.Exists(Path.Combine(folder, "workbench.json")))
                return folder;
        }
        return entryFolder;
    }

    /// <summary>Every HTML file below the Dossier folder, the entry page first, then by path.</summary>
    public static WorkbenchPreviewList? List(string sourceRoot, WorkbenchListItem item)
    {
        var folder = FolderOf(sourceRoot, item);
        if (folder == null) return null;
        var root = Path.GetFullPath(sourceRoot);
        var entry = item.EntryPath.Replace('\\', '/');
        var items = new List<WorkbenchPreviewFile>();
        foreach (var file in Enumerate(folder, 0))
        {
            if (!HtmlExtensions.Contains(Path.GetExtension(file))) continue;
            if (Resolve(folder, Relative(folder, file)) == null) continue;
            long bytes;
            try { bytes = new FileInfo(file).Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            items.Add(new WorkbenchPreviewFile(Relative(folder, file), Relative(root, file), bytes));
            if (items.Count >= MaxFiles) break;
        }
        var ordered = items
            .OrderBy(file => string.Equals(file.RepoPath, entry, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new WorkbenchPreviewList(item.Id, Relative(root, folder), ordered);
    }

    /// <summary>
    /// The absolute path of one servable file below <paramref name="folder"/>, or
    /// null when the normalised path leaves the folder, passes a link or Git
    /// metadata, has a type the route does not serve, or is missing or too large.
    /// </summary>
    public static string? Resolve(string folder, string relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath)) return null;
        var rel = relPath.Replace('\\', '/').Trim();
        if (rel.StartsWith('/') || rel.Contains('\0') || Path.IsPathRooted(rel)) return null;
        if (rel.Split('/').Any(segment => segment is ".." or "")) return null;
        if (!ContentTypes.ContainsKey(Path.GetExtension(rel))) return null;
        string root, full;
        try
        {
            root = Path.GetFullPath(folder);
            full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        return FilesystemPathBoundary.CheckCheckoutFile(root, full, MaxBytes) == CheckoutFileStatus.Readable
            ? full
            : null;
    }

    /// <summary>The content type the route sends for a resolved file.</summary>
    public static string ContentTypeOf(string path) =>
        ContentTypes.TryGetValue(Path.GetExtension(path), out var type) ? type : "application/octet-stream";

    /// <summary>The sandbox and no-sniff headers of every response of the file route.</summary>
    public static void ApplyHeaders(IHeaderDictionary headers)
    {
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "no-store";
    }

    private static IEnumerable<string> Enumerate(string folder, int depth)
    {
        string[] files, folders;
        try
        {
            files = Directory.GetFiles(folder);
            folders = Directory.GetDirectories(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var file in files.Order(StringComparer.Ordinal)) yield return file;
        if (depth >= MaxDepth) yield break;
        foreach (var child in folders.Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(child);
            if (name.StartsWith('.') || name == "node_modules") continue;
            try
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var file in Enumerate(child, depth + 1)) yield return file;
        }
    }

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');
}
