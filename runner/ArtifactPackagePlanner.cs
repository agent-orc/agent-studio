using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Groups result files into upload requests: many small files together, a large file alone (AGT-5484).</summary>
public static class ArtifactPackagePlanner
{
    /// <summary>
    /// Keeps the order of <paramref name="files"/> inside the packages. A server
    /// that does not advertise a file count takes one file per request.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<ArtifactTransferCandidate>> Plan(
        IReadOnlyList<ArtifactTransferCandidate> files,
        ArtifactTransferLimitsResponse limits,
        long largestPackagedFile)
    {
        var maxFiles = Math.Clamp(limits.MaxFilesPerRequest ?? 1, 1, ArtifactPackageProtocol.MaxFiles);
        // Base64 with JSON escaping expands the content by up to 1.5. Half of the
        // request budget leaves room for that and for the paths.
        var maxBytes = Math.Min(ArtifactPackageProtocol.MaxContentBytes, limits.MaxRequestBodyBytes / 2);
        var packages = new List<IReadOnlyList<ArtifactTransferCandidate>>();
        var open = new List<ArtifactTransferCandidate>();
        long openBytes = 0;
        foreach (var file in files)
        {
            if (maxFiles == 1 || file.SizeBytes > Math.Min(maxBytes, largestPackagedFile))
            {
                packages.Add([file]);
                continue;
            }
            if (open.Count == maxFiles || openBytes + file.SizeBytes > maxBytes)
            {
                packages.Add(open);
                open = [];
                openBytes = 0;
            }
            open.Add(file);
            openBytes += file.SizeBytes;
        }
        if (open.Count > 0) packages.Add(open);
        return packages;
    }
}
