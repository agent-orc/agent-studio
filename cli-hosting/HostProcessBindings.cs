namespace AgentStudio.CliHosting;

/// <summary>Finds live Linux processes that reference any of the supplied directory trees.</summary>
public static class HostProcessBindings
{
    // A child can exec with a clean environment and keep its cwd, file descriptors
    // or mapped files. Scan procfs once per batch.
    private static readonly string[] BindingVariables =
        ["NUGET_PACKAGES", "NPM_CONFIG_CACHE", "PLAYWRIGHT_BROWSERS_PATH", "CODEX_HOME", "CLAUDE_CONFIG_DIR"];
    public static HashSet<string> Find(string[] candidates)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        if (!OperatingSystem.IsLinux()) return referenced;
        // argv and environ can use the configured spelling. Kernel links use the physical path.
        var spellings = new List<(string Prefix, string Root)>();
        foreach (var root in candidates)
        {
            var physical = PhysicalPath.ResolveDirectory(root);
            if (physical is null)
            {
                referenced.Add(root); // Retry when we can check the physical path.
                continue;
            }
            spellings.Add((root, root));
            if (physical != root) spellings.Add((physical, root));
        }
        if (spellings.Count == 0) return referenced;
        // Skip parsing large maps that contain no candidate directory.
        var parents = spellings.Select(s => Path.GetDirectoryName(s.Prefix)!).Distinct().ToArray();
        foreach (var process in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(process), out _)) continue;
            foreach (var path in ProcessPaths(process, parents))
            {
                foreach (var (prefix, root) in spellings)
                {
                    if (path.StartsWith(prefix, StringComparison.Ordinal)
                        && (path.Length == prefix.Length || path[prefix.Length] == '/'))
                        referenced.Add(root);
                }
                if (referenced.Count == candidates.Length) return referenced;
            }
        }
        return referenced;
    }

    private static IEnumerable<string> ProcessPaths(string process, string[] parents)
    {
        foreach (var supplied in ProcessSuppliedPaths(process))
        {
            yield return Path.GetFullPath(supplied);
            foreach (var entry in Traverse(supplied)) yield return entry;
        }

        if (new DirectoryInfo(Path.Combine(process, "cwd")).LinkTarget is { } cwd) yield return cwd;
        if (new FileInfo(Path.Combine(process, "exe")).LinkTarget is { } exe) yield return exe;
        string[] descriptors;
        try { descriptors = Directory.GetFileSystemEntries(Path.Combine(process, "fd")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { descriptors = []; }
        foreach (var descriptor in descriptors)
            if (new FileInfo(descriptor).LinkTarget is { } target) yield return target;

        // A loader can close the descriptor once it has mapped the file.
        var maps = ReadProcFile(process, "maps");
        if (!parents.Any(maps.Contains)) yield break;
        using var lines = new StringReader(maps);
        while (lines.ReadLine() is { } line)
        {
            var start = line.IndexOf('/');
            if (start >= 0) yield return line[start..];
        }
    }

    private static IEnumerable<string> ProcessSuppliedPaths(string process)
    {
        foreach (var entry in ReadProcFile(process, "environ").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = entry.IndexOf('=');
            if (split > 0 && BindingVariables.Contains(entry[..split], StringComparer.OrdinalIgnoreCase)
                && Path.IsPathFullyQualified(entry[(split + 1)..]))
                yield return entry[(split + 1)..];
        }

        // Some tools receive a path as an argument and open it later.
        foreach (var argument in ReadProcFile(process, "cmdline").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var value = argument.StartsWith('-') ? argument[(argument.IndexOf('=') + 1)..] : argument;
            if (Path.IsPathFullyQualified(value)) yield return value;
        }
    }

    private static IEnumerable<string> Traverse(string path)
    {
        // The binding depends on every directory it crosses, even when a
        // symlink leads back out or the final cache directory does not exist yet.
        const int linuxSymlinkLimit = 40;
        var directory = "/";
        var links = 0;
        while (path.Length > 0)
        {
            path = path.TrimStart('/');
            var separator = path.IndexOf('/');
            var component = separator < 0 ? path : path[..separator];
            path = separator < 0 ? "" : path[(separator + 1)..];
            if (component is "" or ".") continue;
            if (component == "..")
            {
                directory = Path.GetDirectoryName(directory) ?? "/";
                continue;
            }

            var entry = Path.Combine(directory, component);
            yield return entry;
            if (new FileInfo(entry).LinkTarget is { } target)
            {
                if (++links > linuxSymlinkLimit) yield break;
                if (target.StartsWith('/')) directory = "/";
                path = path.Length == 0 ? target : target + "/" + path;
                continue;
            }

            if (path.Length > 0 && !Directory.Exists(entry)) yield break;
            directory = entry;
        }
    }

    private static string ReadProcFile(string process, string name)
    {
        try { return File.ReadAllText(Path.Combine(process, name)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return string.Empty; }
    }
}
