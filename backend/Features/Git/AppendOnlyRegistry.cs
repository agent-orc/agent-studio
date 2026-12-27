using System.Text.Json;

namespace AgentStudio.Git;

/// <summary>
/// Repository-owned opt-in for combining both sides of a conflict in one file:
/// either bounded additions between two markers, or a whole list file
/// (<see cref="WholeFile"/>, AGT-5429).
/// </summary>
internal sealed record AppendOnlyRegistry(
    string Path, string? StartMarker = null, string? EndMarker = null, string? WholeFile = null, string? Sorted = null)
{
    internal const string DirectoryPath = ".agent-studio/append-only-registries";
    private const string Additions = "additions";
    private const string Rows = "rows";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>True when the registration has exactly one of the two forms and only known values.</summary>
    internal bool IsValid => WholeFile is null
        ? Sorted is null && !string.IsNullOrWhiteSpace(StartMarker)
            && !string.IsNullOrWhiteSpace(EndMarker) && StartMarker != EndMarker
        : StartMarker is null && EndMarker is null
            && (WholeFile == Rows ? Order is not null : WholeFile == Additions && Sorted is null);

    private RowListOrder? Order => Sorted switch
    {
        null => RowListOrder.None,
        "ordinal" => RowListOrder.Ordinal,
        "ignore-case" => RowListOrder.IgnoreCase,
        _ => null,
    };

    internal static AppendOnlyRegistry? Find(string repo, string path)
    {
        var folder = System.IO.Path.Combine(repo, DirectoryPath);
        if (!Directory.Exists(folder)) return null;
        try
        {
            return Registered(Directory.EnumerateFiles(folder, "*.json").Select(File.ReadAllText))
                .GetValueOrDefault(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "Append-only registry could not be read.");
            return null;
        }
    }

    /// <summary>
    /// The registrations in force, by path. A path named by an invalid
    /// registration or by more than one is not registered; an unreadable
    /// registration names no path and leaves the others in force.
    /// </summary>
    internal static IReadOnlyDictionary<string, AppendOnlyRegistry> Registered(IEnumerable<string> registrations)
        => registrations.Select(Parse).OfType<AppendOnlyRegistry>()
            .Where(rule => !string.IsNullOrEmpty(rule.Path))
            .GroupBy(rule => rule.Path, StringComparer.Ordinal)
            .Where(rules => rules.Count() == 1 && rules.First().IsValid)
            .ToDictionary(rules => rules.Key, rules => rules.First(), StringComparer.Ordinal);

    private static AppendOnlyRegistry? Parse(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<AppendOnlyRegistry>(text.TrimStart('\uFEFF'), Json);
        }
        catch (JsonException ex)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "Append-only registration is not readable JSON.");
            return null;
        }
    }

    /// <summary>
    /// Combines the diff3 text of a conflicted file by the registered rule.
    /// A combined JSON file must still parse.
    /// </summary>
    internal AddAddUnionResult Resolve(string diff3Text)
    {
        var result = WholeFile switch
        {
            null => AddAddUnionResolution.ResolveWithin(Path, diff3Text, StartMarker!, EndMarker!),
            Additions => AddAddUnionResolution.Resolve(Path, diff3Text),
            _ => RowListResolution.Resolve(Path, diff3Text, Order!.Value),
        };
        if (!result.Resolved || !Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return result;
        try
        {
            using var parsed = JsonDocument.Parse(result.Content!);
            return result;
        }
        catch (JsonException ex)
        {
            return new AddAddUnionResult(false, null, [], $"{Path}: the combined file is not valid JSON: {ex.Message}");
        }
    }
}
