namespace AgentStudio.TaskServer.Contracts;

/// <summary>Selection shared by sealed review planning and the review executor.</summary>
public static class VisualReviewEvidence
{
    /// <summary>Largest single picture the review transfers and opens.</summary>
    public const long MaximumImageBytes = 2L * 1024 * 1024;

    public static bool IsFrontendVisualChange(IEnumerable<string> paths) => paths.Any(path =>
    {
        var normalized = path.Replace('\\', '/');
        return normalized.StartsWith("frontend/", StringComparison.OrdinalIgnoreCase)
            && (normalized.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                || normalized.EndsWith(".scss", StringComparison.OrdinalIgnoreCase)
                || normalized.EndsWith(".css", StringComparison.OrdinalIgnoreCase));
    });

    /// <summary>
    /// Selects screenshot candidates by extension only. Older uploaders sent
    /// <c>.webp</c> as <c>application/octet-stream</c>, so the declared media
    /// type is not trusted; the review bundle proves each candidate with its
    /// image header before use.
    /// </summary>
    public static bool IsScreenshot(ArtifactDto artifact) => IsScreenshot(artifact.Name);

    public static bool IsScreenshot(string name) =>
        name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase);

    public const int MaximumImages = 12;

    public static string? ImageMediaType(byte[] bytes, string name)
    {
        if (bytes.LongLength > MaximumImageBytes) return null;
        var header = AgentStudio.Shared.ImageHeaderReader.Read(bytes);
        if (header is null || (long)header.Width * header.Height > 80_000_000) return null;
        return (Path.GetExtension(name).ToLowerInvariant(), header.Format) switch
        {
            (".png", "png") => "image/png",
            (".jpg" or ".jpeg", "jpeg") => "image/jpeg",
            (".webp", "webp") => "image/webp",
            _ => null,
        };
    }

    public static string OmissionNote(IReadOnlyList<string> names) =>
        $"Screenshots omitted from this review: {System.Text.Json.JsonSerializer.Serialize(names)}";

    internal static bool IsBaselineMarker(string token) =>
        token.Equals("before", StringComparison.OrdinalIgnoreCase)
        || token.Equals("baseline", StringComparison.OrdinalIgnoreCase)
        || token.Equals("initial", StringComparison.OrdinalIgnoreCase);

    public static bool IsAfterScreenshot(string name) =>
        (Path.ChangeExtension(name.Replace('\\', '/'), null) ?? name)
            .Split(['/', '-', '_', '.']).All(token => !IsBaselineMarker(token));

    /// <summary>
    /// Turns a verdict on a frontend change without a readable screenshot into a
    /// concern. A <paramref name="transferError"/> names the transfer as the
    /// cause, so the card is not blamed for screenshots it delivered.
    /// </summary>
    public static ReviewVerdictDto EnforceMissingScreenshots(ReviewVerdictDto verdict,
        IEnumerable<string> changedPaths, bool hasReadableScreenshot, string? transferError = null)
    {
        var changed = changedPaths.Where(path => IsFrontendVisualChange([path])).ToArray();
        if (hasReadableScreenshot || changed.Length == 0
            || string.Equals(verdict.Status, "block", StringComparison.OrdinalIgnoreCase))
            return verdict;
        if (!string.IsNullOrWhiteSpace(transferError))
            return verdict with
            {
                Status = "concerns",
                Classification = "visual-evidence-transfer-failed",
                Summary = "The delivered screenshots could not be loaded from the server: "
                    + transferError.Trim().TrimEnd('.') + ".",
                EvidenceChecked = string.Join(", ", changed),
                Missing = "none for the card; the transfer of the screenshots has to work.",
            };
        return verdict with
        {
            Status = "concerns",
            Classification = "missing-visual-evidence",
            Summary = "Frontend template or style changed without readable screenshot evidence.",
            EvidenceChecked = string.Join(", ", changed),
            Missing = "Delivered after screenshots under results/ for the changed frontend surface.",
        };
    }
}
