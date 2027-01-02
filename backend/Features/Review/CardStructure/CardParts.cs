using AgentStudio.CodeQuality;
using AgentStudio.CodeQualityMetrics;

namespace AgentStudio.Review;

/// <summary>
/// Groups the changed product files of a card by feature and counts how these
/// features use each other in the measurement. Product files and features follow
/// the rules of the measurement (<see cref="RepositoryFiles"/>). Pure.
/// </summary>
internal static class CardParts
{
    internal static bool IsProduct(string path)
        => (RepositoryFiles.IsMeasuredCode(path) || RepositoryFiles.IsLineCountOnly(path)) && !RepositoryFiles.IsTestFile(path);

    private static string AreaOf(string path)
        => path.EndsWith(".cs", StringComparison.Ordinal) ? CardPartAreas.Server : CardPartAreas.Interface;

    /// <summary>A feature of the same name can exist in both areas and below several top folders.</summary>
    private static string PartOf(string path)
        => $"{AreaOf(path)}/{RepositoryFiles.TopLevelPartKey(path)}/{RepositoryFiles.FeatureOf(path)}";

    internal static CardStructureResponse Build(IReadOnlyList<TaskChangeFile> changed, CodeQualityRecord? latest, CoverageUpload? coverage)
    {
        var measurement = latest?.Measurement is { State: RepositoryState.Measured } measured ? measured : null;
        var product = changed.Where(file => IsProduct(file.Path)).ToList();
        var metrics = measurement?.Files.ToLookup(file => file.Path, StringComparer.Ordinal);
        var covered = coverage?.Files.ToLookup(file => file.Path, StringComparer.Ordinal);

        var files = product.Select(file =>
        {
            var deleted = file.Status.StartsWith('D');
            var metric = deleted ? null : metrics?[file.Path].FirstOrDefault();
            var lines = deleted ? null : covered?[file.Path].FirstOrDefault()?.Counts?.Lines;
            return new CardPartFile(file.Path, PartOf(file.Path), deleted, RepositoryFiles.IsMeasuredCode(file.Path),
                lines?.Covered, lines?.Total, metric?.Branches, metric?.Changes, metric?.UsedBy.Count);
        }).OrderByDescending(file => file.Lines - file.CoveredLines ?? -1).ThenBy(file => file.Path, StringComparer.Ordinal).ToList();

        var parts = Parts(product, files);
        return CardStructureResponse.Empty(CardTestDeliveryStates.Ready) with
        {
            Measurement = measurement is null ? null : new(measurement.Commit, latest!.RecordedAtUtc, false),
            Coverage = coverage is null ? null : new(coverage.Commit, coverage.MeasuredAtUtc, false),
            Parts = parts,
            Links = Links(parts, measurement?.Files ?? []),
            Files = files,
            OtherFiles = changed.Count - product.Count,
        };
    }

    private static List<CardPart> Parts(List<TaskChangeFile> product, List<CardPartFile> files)
    {
        var lines = files.Where(file => file.Lines > 0).ToLookup(file => file.Part, StringComparer.Ordinal);
        var parts = product.GroupBy(file => PartOf(file.Path), StringComparer.Ordinal).Select(group =>
        {
            var first = group.First().Path;
            return new CardPart(group.Key, RepositoryFiles.PartLabel(RepositoryFiles.FeatureOf(first)), AreaOf(first),
                group.Count(), group.Sum(file => file.Added), group.Sum(file => file.Removed),
                lines.Contains(group.Key) ? lines[group.Key].Sum(file => file.CoveredLines) : null,
                lines.Contains(group.Key) ? lines[group.Key].Sum(file => file.Lines) : null);
        }).ToList();
        // Two features with one name in the same area also say their top folder.
        var shared = parts.GroupBy(part => (part.Area, part.Name.ToUpperInvariant())).Where(group => group.Count() > 1)
            .SelectMany(group => group).Select(part => part.Id).ToHashSet(StringComparer.Ordinal);
        return parts.Select(part => shared.Contains(part.Id) ? part with { Name = $"{part.Name} ({part.Id.Split('/')[1]})" } : part)
            .OrderBy(part => part.Area, StringComparer.Ordinal).ThenByDescending(part => part.Added + part.Removed)
            .ThenBy(part => part.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Every use of a product file of one part by a product file of another, changed by the card or not.</summary>
    private static List<CardPartLink> Links(List<CardPart> parts, IReadOnlyList<FileMetrics> files)
    {
        var known = parts.Select(part => part.Id).ToHashSet(StringComparer.Ordinal);
        var partOf = files.Where(file => !file.IsTestFile).Select(file => (file.Path, Part: PartOf(file.Path)))
            .Where(file => known.Contains(file.Part))
            .DistinctBy(file => file.Path, StringComparer.Ordinal)
            .ToDictionary(file => file.Path, file => file.Part, StringComparer.Ordinal);
        return files.Where(file => partOf.ContainsKey(file.Path))
            .SelectMany(file => file.Uses.Where(partOf.ContainsKey).Select(used => (From: partOf[file.Path], To: partOf[used])))
            .Where(use => use.From != use.To).GroupBy(use => use)
            .Select(group => new CardPartLink(group.Key.From, group.Key.To, group.Count()))
            .OrderByDescending(link => link.Uses).ThenBy(link => link.From, StringComparer.Ordinal)
            .ThenBy(link => link.To, StringComparer.Ordinal).ToList();
    }
}
