using System.Text.RegularExpressions;
using AgentStudio.Tags;

namespace AgentStudio.Tags;

internal static partial class AutoTagCatalogue
{
    internal sealed record Projection(TagRegistryEntry[] Registry, Dictionary<string, GlossaryTerm[]> Glossaries)
    {
        public string Encode(TagMaintenanceItem item, string body) => TagMaintenancePolicy.Encode(new
        {
            item = new { item.Kind, item.Id, item.Title, body },
            registry = Registry.Select(t => new { t.Id, t.Label, t.Description, t.Kind }),
            glossaries = Glossaries,
        });
    }

    public static Projection Full(IEnumerable<TagRegistryEntry> registry, TagMaintenanceSnapshot snapshot) =>
        new(registry.Where(tag => tag.Id != TagRegistryService.WaitForOwner).OrderBy(tag => tag.Id, StringComparer.Ordinal).ToArray(),
            snapshot.Glossaries.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(pair => pair.Key, pair => pair.Value.Take(20).ToArray(), StringComparer.Ordinal));

    // Compare whole words and phrases, treating punctuation and tag-id hyphens as separators.
    public static (Projection? Shortlist, Dictionary<string, GlossaryTerm[]> Terms) Match(
        Projection full, IReadOnlySet<string> areas, string title, string body)
    {
        var normalized = Normalize(title + " " + body);
        bool Matches(string value)
        {
            var term = Normalize(value);
            return term.Length > 2 && normalized.Contains(term, StringComparison.Ordinal);
        }

        var terms = full.Glossaries
            .Where(pair => areas.Contains(pair.Key))
            .Select(pair => (pair.Key, Terms: pair.Value.Where(term =>
                Matches(term.Term) || term.Synonyms.Any(Matches)).ToArray()))
            .Where(pair => pair.Terms.Length > 0)
            .ToDictionary(pair => pair.Key, pair => pair.Terms, StringComparer.Ordinal);
        bool ExactTag(TagRegistryEntry tag) => Matches(tag.Id) || Matches(tag.Label);
        var rankedAreas = full.Registry.Where(tag => areas.Contains(tag.Id))
            .Select(tag => (tag.Id, Score: (ExactTag(tag) ? 3 : 0) + (terms.GetValueOrDefault(tag.Id)?.Length ?? 0)))
            .ToArray();
        // Isolated glossary hits often describe neighboring areas. Require an exact area
        // match or three corroborating glossary hits before excluding other areas.
        if (!rankedAreas.Any(area => area.Score >= 3)) return (null, terms);
        var selectedAreas = rankedAreas.Where(area => area.Score > 0).Select(area => area.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (selectedAreas.Count == areas.Count) return (null, terms);

        // Default facets are inferred from meaning and occur across areas. Custom
        // tags join the shortlist when their id or label matches the item.
        return (new(full.Registry.Where(tag => areas.Contains(tag.Id) ? selectedAreas.Contains(tag.Id)
            : TagRegistryService.IsSeeded(tag.Id) || ExactTag(tag)).ToArray(), terms), terms);
    }

    private static string Normalize(string text) => " " + Separators().Replace(text.ToLowerInvariant(), " ").Trim() + " ";

    [GeneratedRegex(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Separators();
}
