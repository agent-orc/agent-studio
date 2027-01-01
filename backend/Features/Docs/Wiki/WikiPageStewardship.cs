using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentStudio.Docs;

/// <summary>
/// The five document kinds (Owner decisions E1 and E16 of 07.12.2026). The
/// Wiki shows the same values the document board uses; a page without one of
/// these is unset.
/// </summary>
public static class WikiDocumentKinds
{
    public const string Plan = "plan";
    public const string Decision = "decision";
    public const string Research = "research";
    public const string Guide = "guide";
    public const string Story = "story";

    public static readonly IReadOnlyList<string> All = [Plan, Decision, Research, Guide, Story];

    /// <summary>
    /// The kind of a Dossier descriptor: one of the five, or <c>goal</c>. A page sidecar and a
    /// folder rule cannot set <c>goal</c>, because only a Dossier names the goal it belongs to (AGT-5554).
    /// </summary>
    public static string? OfDossier(string? kind) => kind == GoalDocumentPolicy.Kind ? kind : Normalize(kind);

    /// <summary>The kind in canonical form, or null when the value is not one of the five.</summary>
    public static string? Normalize(string? kind)
    {
        var value = kind?.Trim().ToLowerInvariant();
        return value != null && All.Contains(value) ? value : null;
    }
}

/// <summary>Where a page's kind or owner was resolved from, as named in the API.</summary>
public static class WikiStewardshipSources
{
    /// <summary>The <c>kind</c>, <c>owner</c> or <c>contributors</c> field of the page's <c>.meta.json</c> sidecar.</summary>
    public const string Sidecar = "sidecar";
    /// <summary>The Dossier descriptor (<c>workbench.json</c>) whose entry page this is.</summary>
    public const string Dossier = "dossier";
    /// <summary>A path rule of <see cref="WikiPageRules"/>.</summary>
    public const string FolderRule = "folder-rule";
    /// <summary>The default owner of <see cref="WikiPageRules"/>.</summary>
    public const string Default = "default";
}

/// <summary>
/// Kind, owner and contributors of one Wiki page (Owner decision E16,
/// AGT-4786). <see cref="Kind"/> is null when no source sets one; the owner
/// is null only when the project has no page rules and no sidecar names one.
/// </summary>
public sealed record WikiPageStewardship(
    string? Kind,
    string? KindSource,
    string? Owner,
    string? OwnerSource,
    IReadOnlyList<string> Contributors)
{
    /// <summary>Display title of the owner team member; null when the team member is unknown.</summary>
    public string? OwnerTitle { get; init; }
}

/// <summary>
/// The owner and kind rules of a project Wiki, read from
/// <c>docs/app/wiki-page-rules.json</c> in the project repository (AGT-4786).
/// A rule names a path pattern relative to <c>docs/</c>: segments separated by
/// <c>/</c>, where <c>*</c> stands for one segment. A rule applies to every
/// page at or below the path; the rule with the most segments wins, and the
/// earlier rule wins between two of the same length. Pages no owner rule
/// matches take <c>defaultOwner</c>; pages no kind rule matches stay unset.
/// The file fails open: a missing or unreadable file means no rules.
/// </summary>
public sealed class WikiPageRules
{
    /// <summary>The rules file, relative to the Wiki root (<c>docs/</c>).</summary>
    public const string RelativePath = "app/wiki-page-rules.json";

    /// <summary>The rules file, relative to the repository root.</summary>
    public const string RepositoryPath = WikiProducerTargets.AppRoot + "wiki-page-rules.json";

    public static readonly WikiPageRules Empty = new([], [], null);

    private readonly IReadOnlyList<Rule> _owners;
    private readonly IReadOnlyList<Rule> _kinds;

    private WikiPageRules(IReadOnlyList<Rule> owners, IReadOnlyList<Rule> kinds, string? defaultOwner)
    {
        _owners = owners;
        _kinds = kinds;
        DefaultOwner = defaultOwner;
    }

    public string? DefaultOwner { get; }

    /// <summary>Every team member id the rules name, the default included.</summary>
    public IEnumerable<string> NamedOwners => _owners.Select(rule => rule.Value)
        .Append(DefaultOwner).OfType<string>().Distinct(StringComparer.Ordinal);

    /// <summary>Reads the rules of a Wiki root; <see cref="Empty"/> when the file is missing or invalid.</summary>
    public static WikiPageRules Load(string wikiDir)
    {
        var path = Path.Combine(wikiDir, RelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path)) return Empty;
        try
        {
            return Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException or InvalidOperationException or FormatException)
        {
            SilentCatch.Note(ex, "WikiPageRules: unreadable wiki page rules ignored.");
            return Empty;
        }
    }

    /// <summary>Parses a rules document; throws <see cref="InvalidDataException"/> for a malformed one.</summary>
    public static WikiPageRules Parse(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject root)
            throw new InvalidDataException("Wiki page rules must be a JSON object.");
        if (root["schemaVersion"]?.GetValue<int>() != 1)
            throw new InvalidDataException("Wiki page rules schemaVersion must be 1.");
        var owners = Rules(root["owners"], "owner", value => string.IsNullOrWhiteSpace(value) ? null : value.Trim());
        var kinds = Rules(root["kinds"], "kind", WikiDocumentKinds.Normalize);
        var fallback = root["defaultOwner"]?.GetValue<string>()?.Trim();
        return new WikiPageRules(owners, kinds, string.IsNullOrEmpty(fallback) ? null : fallback);
    }

    /// <summary>The owner a folder rule or the default gives the page, with its source.</summary>
    public (string? Owner, string? Source) OwnerFor(string relPath) =>
        Match(_owners, relPath) is { } owner
            ? (owner, WikiStewardshipSources.FolderRule)
            : DefaultOwner is { } fallback ? (fallback, WikiStewardshipSources.Default) : (null, null);

    /// <summary>The kind a folder rule gives the page; null when no rule applies.</summary>
    public string? KindFor(string relPath) => Match(_kinds, relPath);

    private static string? Match(IReadOnlyList<Rule> rules, string relPath)
    {
        var segments = relPath.Replace('\\', '/').Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        Rule? best = null;
        foreach (var rule in rules)
        {
            if (rule.Segments.Length > segments.Length) continue;
            if (best != null && rule.Segments.Length <= best.Segments.Length) continue;
            var matches = true;
            for (var i = 0; i < rule.Segments.Length && matches; i++)
                matches = rule.Segments[i] == "*"
                    || string.Equals(rule.Segments[i], segments[i], StringComparison.OrdinalIgnoreCase);
            if (matches) best = rule;
        }
        return best?.Value;
    }

    private static IReadOnlyList<Rule> Rules(JsonNode? node, string field, Func<string?, string?> normalize)
    {
        if (node == null) return [];
        if (node is not JsonArray array)
            throw new InvalidDataException($"Wiki page rules: the {field} rules must be an array.");
        var rules = new List<Rule>();
        foreach (var item in array)
        {
            if (item is not JsonObject rule)
                throw new InvalidDataException($"Wiki page rules: every {field} rule must be an object.");
            var path = rule["path"]?.GetValue<string>()?.Replace('\\', '/').Trim().Trim('/');
            var value = normalize(rule[field]?.GetValue<string>());
            if (string.IsNullOrEmpty(path) || value == null)
                throw new InvalidDataException($"Wiki page rules: a {field} rule needs a path and a valid {field}.");
            rules.Add(new Rule(path.Split('/', StringSplitOptions.RemoveEmptyEntries), value));
        }
        return rules;
    }

    private sealed record Rule(string[] Segments, string Value);
}

/// <summary>
/// Kind, owner and contributors a Dossier descriptor (<c>workbench.json</c>)
/// records for its entry page. Values the descriptor does not carry are null
/// or empty.
/// </summary>
public sealed record WikiDossierStewardship(string? Kind, string? Owner, IReadOnlyList<string> Contributors)
{
    public static WikiDossierStewardship Read(JsonElement descriptor) => new(
        WikiDocumentKinds.OfDossier(OptionalString(descriptor, "kind")),
        OptionalString(descriptor, "owner"),
        WikiPageStewardshipResolver.TeamMemberIds(descriptor.TryGetProperty("contributors", out var value) ? value : default));

    private static string? OptionalString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;
}

/// <summary>
/// Resolves kind, owner and contributors of a Wiki page. For a Dossier entry
/// page the descriptor wins, so the Wiki and the document board show the same
/// values; the sidecar fills what the descriptor leaves open. Every other page
/// reads its sidecar first. The folder rules fill what is still open: the
/// owner always (rule, else default), the kind only where a rule is clear.
/// </summary>
public sealed class WikiPageStewardshipResolver(
    WikiPageRules rules,
    Func<string, string?>? teamMemberTitle = null)
{
    public WikiPageRules Rules { get; } = rules;

    public WikiPageStewardship Resolve(string relPath, WikiTreeMetadata? sidecar, WikiDossierStewardship? dossier)
    {
        var (kind, kindSource) = First(
            (dossier?.Kind, WikiStewardshipSources.Dossier),
            (WikiDocumentKinds.Normalize(sidecar?.Kind), WikiStewardshipSources.Sidecar),
            (Rules.KindFor(relPath), WikiStewardshipSources.FolderRule));
        var (owner, ownerSource) = First(
            (dossier?.Owner, WikiStewardshipSources.Dossier),
            (sidecar?.Owner, WikiStewardshipSources.Sidecar),
            Rules.OwnerFor(relPath));
        var contributors = dossier?.Contributors is { Count: > 0 } fromDossier
            ? fromDossier
            : sidecar?.Contributors ?? [];
        return new WikiPageStewardship(kind, kindSource, owner, ownerSource, contributors)
        {
            OwnerTitle = owner == null ? null : teamMemberTitle?.Invoke(owner),
        };
    }

    /// <summary>Distinct, trimmed team member ids of a JSON string array; empty for anything else.</summary>
    public static IReadOnlyList<string> TeamMemberIds(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                .Select(item => item.GetString()!.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray()
            : [];

    private static (string? Value, string? Source) First(params (string? Value, string? Source)[] candidates)
    {
        foreach (var candidate in candidates)
            if (!string.IsNullOrWhiteSpace(candidate.Value)) return (candidate.Value.Trim(), candidate.Source);
        return (null, null);
    }
}
