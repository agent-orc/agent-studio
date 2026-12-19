namespace AgentStudio.Tags;

/// <summary>File identity for an automatic scan. Missing files have a distinct stamp.</summary>
internal readonly record struct AutoTagFileStamp(string Path, long Length, DateTime WriteTimeUtc)
{
    internal static AutoTagFileStamp Read(string path)
    {
        var file = new FileInfo(path);
        return new(path, file.Exists ? file.Length : -1, file.LastWriteTimeUtc);
    }
}

internal sealed record AutoTagContentSource(AutoTagFileStamp Stamp, Func<string?> Read, string? Metadata = null);

// Memo entries are process-local evidence. The persisted budget and prior results still decide
// whether a matching stamp can skip work. A cold scan verifies existing records normally.
internal sealed record AutomaticScanMemo(string Version, Dictionary<string, CandidateMemo> Candidates);
internal sealed record CandidateMemo(AutoTagFileStamp Stamp, string? Metadata, string Title,
    string? Fingerprint = null, AutoTagRoute? RequestedRoute = null, string? ContentFingerprint = null,
    AutoTagRoute? AdmissionRoute = null, string? SettledDigest = null, string? CappedText = null)
{
    public bool Matches(TagMaintenanceItem item) => item.AutoTagSource is { } source
        && source.Stamp == Stamp && source.Metadata == Metadata && item.Title == Title;
}
