using System.Text.RegularExpressions;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace AgentStudio.Docs;

/// <summary>
/// The shared resolver for Dossier items named in card text (AGT-4756). Card
/// prompts, summaries and results name slices (<c>ES-3</c>) and decisions
/// (<c>ES-D12</c>) of a Dossier as plain text. The index maps each Dossier
/// prefix of one project to its Dossier, and each slice to the card created
/// for it, so the UI can turn the text into links. A prefix two Dossiers share,
/// or one that is also a card key prefix, is never mapped.
/// </summary>
public sealed class DossierItemReferenceService(
    ProjectDocsService docs,
    TaskScannerService scanner,
    ProjectRegistry projects)
{
    public DossierItemReferenceIndex? Index(string projectName)
    {
        var all = docs.GetWikiWorkbenchCatalogue(projectName, includeHistory: true);
        if (all == null) return null;
        var tasks = scanner.ScanAllJobsWithArchiveForBackgroundIndex();
        var reserved = projects.List().Select(project => project.ShortCode)
            .Concat(tasks.Select(task => DossierItemReferenceIndexBuilder.KeyPrefix(task.Key)))
            .Where(prefix => !string.IsNullOrWhiteSpace(prefix))
            .Select(prefix => prefix!);
        return DossierItemReferenceIndexBuilder.Build(projectName, all.Items, tasks,
            task => SpawnedTaskLedger.Read(task.FolderPath), reserved);
    }

    /// <summary>Decisions of one Dossier, or null when the Dossier or its document is missing.</summary>
    public IReadOnlyList<DossierDecisionReference>? Decisions(string projectName, string id)
    {
        var item = docs.GetWikiWorkbenchCatalogue(projectName, includeHistory: true)?.Items
            .FirstOrDefault(candidate => candidate.Valid && candidate.Id == id);
        if (item == null) return null;
        var html = docs.ReadWikiWorkbenchHtml(projectName, item);
        return html == null ? null : DossierDecisionReferenceReader.Read(html, item);
    }
}

public sealed record DossierItemReferenceIndex(
    string ProjectName,
    IReadOnlyList<DossierItemDossier> Dossiers,
    IReadOnlyDictionary<string, string> Prefixes,
    IReadOnlyList<string> AmbiguousPrefixes);

/// <summary>One Dossier of the project, with the slice prefixes its descriptor uses.</summary>
public sealed record DossierItemDossier(
    string Id,
    string? Key,
    string Title,
    string Status,
    string EntryPath,
    string[] Prefixes,
    IReadOnlyList<DossierItemSlice> Slices);

/// <summary>One <c>implementationTasks</c> entry and the card created for it, if any.</summary>
public sealed record DossierItemSlice(string Id, int Index, string Title, DossierItemCard? Card);

public sealed record DossierItemCard(string Key, string Id, string WatchPath, string Title, string State);

/// <summary>
/// One decision in a Dossier document. <see cref="Anchor"/> is the element id
/// the Dossier view scrolls to; <see cref="ChosenOption"/> names the operator's
/// pick, else the option the document records or recommends.
/// </summary>
public sealed record DossierDecisionReference(
    string Code,
    string? Prefix,
    int Number,
    string Label,
    string? Anchor,
    string Status,
    string? ChosenOption,
    string? ChosenBy);

public static partial class DossierItemReferenceIndexBuilder
{
    public static DossierItemReferenceIndex Build(
        string projectName,
        IReadOnlyList<WorkbenchListItem> dossiers,
        IReadOnlyList<TaskInfo> tasks,
        Func<TaskInfo, IReadOnlyList<SpawnedTaskRecord>> spawns,
        IEnumerable<string> reservedPrefixes)
    {
        var reserved = reservedPrefixes.Select(prefix => prefix.Trim().ToUpperInvariant())
            .ToHashSet(StringComparer.Ordinal);
        var membership = new DossierMembership(tasks, spawns);
        var entries = new List<(DossierItemDossier Dossier, bool Current)>();
        foreach (var item in dossiers.Where(item => item.Valid))
        {
            var prefixes = item.ImplementationTasks
                .Select(slice => SlicePrefix(slice.Id))
                .Where(prefix => prefix != null && !reserved.Contains(prefix))
                .Select(prefix => prefix!)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var slices = prefixes.Length == 0
                ? []
                : Slices(item, membership.Members(projectName, item));
            entries.Add((new DossierItemDossier(item.Id, item.Key, item.Title, item.Status, item.EntryPath,
                prefixes, slices), IsCurrent(item.Status)));
        }

        // A current Dossier owns its prefix. A prefix only history Dossiers
        // use still resolves, so an old card keeps its links.
        var prefixMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguous = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var prefix in entries.SelectMany(entry => entry.Dossier.Prefixes).Distinct(StringComparer.Ordinal))
        {
            var owners = entries.Where(entry => entry.Dossier.Prefixes.Contains(prefix)).ToArray();
            var current = owners.Where(entry => entry.Current).ToArray();
            var candidates = current.Length > 0 ? current : owners;
            if (candidates.Length == 1) prefixMap[prefix] = candidates[0].Dossier.Id;
            else ambiguous.Add(prefix);
        }
        return new DossierItemReferenceIndex(projectName,
            entries.Select(entry => entry.Dossier).ToArray(), prefixMap, ambiguous.ToArray());
    }

    /// <summary>The letters before the dash of a card key such as <c>AGT-4019</c>.</summary>
    public static string? KeyPrefix(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var match = CardKeyPattern().Match(key.Trim());
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static string? SlicePrefix(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var match = SliceIdPattern().Match(id.Trim());
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static IReadOnlyList<DossierItemSlice> Slices(WorkbenchListItem item, IReadOnlyList<DossierMember> members)
    {
        var slices = new List<DossierItemSlice>();
        for (var index = 0; index < item.ImplementationTasks.Count; index++)
        {
            var slice = item.ImplementationTasks[index];
            if (SlicePrefix(slice.Id) == null) continue;
            var cards = members.Where(member => member.ImplementationIndex == index)
                .Select(member => member.Task).ToArray();
            // The implementation card wins over a decision card cut for the same
            // slice; among equals the newest card is the one still being worked.
            var implementation = cards.Where(task => task.Kind != TaskKinds.Decision).ToArray();
            var card = (implementation.Length > 0 ? implementation : cards).LastOrDefault();
            slices.Add(new DossierItemSlice(slice.Id!.Trim().ToUpperInvariant(), index, slice.Title,
                card == null ? null : new DossierItemCard(card.Key ?? card.Id, card.Id, card.WatchPath,
                    card.Title, card.State)));
        }
        return slices;
    }

    private static bool IsCurrent(string status) => status is "draft" or "active" or "decision-pending" or "decided";

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9]{0,5})-\d+$")]
    private static partial Regex SliceIdPattern();

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9]{1,5})-\d+$")]
    private static partial Regex CardKeyPattern();
}

/// <summary>
/// Reads the decisions of a Dossier document. Dossiers write decisions in a few
/// shapes: structured decision points (<c>data-decision-id</c> with options),
/// <c>.decision</c> blocks whose heading starts with the code
/// (<c>ES-D12 · Operator-role API tokens</c>), and anchors such as
/// <c>id="d12"</c> or <c>id="decision-FO-D1"</c>. A block without a
/// recognisable <c>D&lt;number&gt;</c> code is not a linkable decision.
/// </summary>
public static partial class DossierDecisionReferenceReader
{
    private const int MaxLabelLength = 160;

    public static IReadOnlyList<DossierDecisionReference> Read(string html, WorkbenchListItem dossier)
    {
        var document = new HtmlParser().ParseDocument(html);
        var responses = dossier.RecordedResponses
            .Where(response => !string.IsNullOrWhiteSpace(response.DecisionId))
            .GroupBy(response => response.DecisionId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var decided = dossier.Status is "decided" or "documented" or "archived";
        var entries = new Dictionary<string, DocumentDecisionEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in dossier.DecisionEntries ?? [])
        {
            entries.TryAdd(entry.Id, entry);
            if (entry.DecisionId is { } alias) entries.TryAdd(alias, entry);
        }
        var accepted = new List<IElement>();
        var result = new List<DossierDecisionReference>();
        var seen = new HashSet<(string?, int)>();
        foreach (var block in document.QuerySelectorAll("[data-decision-id], .decision, [id]"))
        {
            if (!IsDecisionBlock(block) || accepted.Any(parent => parent.Contains(block))) continue;
            var heading = block.QuerySelector("h1, h2, h3, h4, h5, h6")?.TextContent;
            var code = new[]
                {
                    block.GetAttribute("data-decision-label"), block.GetAttribute("data-decision-id"),
                    heading, block.Id,
                }
                .Select(ParseCode)
                .FirstOrDefault(parsed => parsed != null);
            if (code == null) continue;
            accepted.Add(block);
            if (!seen.Add((code.Value.Prefix, code.Value.Number))) continue;
            var label = Clean(block.GetAttribute("data-decision-label") ?? heading ?? code.Value.Code);
            var (chosen, chosenBy) = Chosen(block, responses);
            var status = Status(block, heading, chosenBy == "operator", decided);
            if (entries.TryGetValue(code.Value.Code, out var structured)
                || entries.TryGetValue(block.GetAttribute("data-decision-id") ?? "", out structured))
            {
                status = structured.Status;
                var option = status switch
                {
                    "assumed" => structured.AssumedOption,
                    "decided" or "superseded" => structured.SelectedOption,
                    _ => structured.Recommended,
                };
                chosen = option is null ? null : structured.Options.GetValueOrDefault(option, option);
                chosenBy = option is null ? null : status switch
                {
                    "assumed" => "implementation",
                    "open" => "recommendation",
                    _ => structured.ConfirmedBy is null ? "document" : "operator",
                };
            }
            result.Add(new DossierDecisionReference(code.Value.Code, code.Value.Prefix, code.Value.Number,
                label, string.IsNullOrWhiteSpace(block.Id) ? null : block.Id,
                status, chosen, chosenBy));
        }
        return result;
    }

    private static bool IsDecisionBlock(IElement element) =>
        element.HasAttribute("data-decision-id")
        || element.ClassList.Contains("decision")
        || (!string.IsNullOrWhiteSpace(element.Id) && DecisionAnchorPattern().IsMatch(element.Id));

    private static (string Code, string? Prefix, int Number)? ParseCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = DecisionCodePattern().Match(value);
        if (!match.Success || !int.TryParse(match.Groups[2].Value, out var number)) return null;
        var prefix = match.Groups[1].Success ? match.Groups[1].Value.ToUpperInvariant() : null;
        return (prefix == null ? $"D{number}" : $"{prefix}-D{number}", prefix, number);
    }

    private static string Status(IElement block, string? heading, bool operatorChoice, bool dossierDecided)
    {
        var declared = block.GetAttribute("data-decision-status")?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(declared)) return declared;
        if (block.ClassList.Contains("superseded")
            || (heading?.Contains("superseded", StringComparison.OrdinalIgnoreCase) ?? false))
            return "superseded";
        return operatorChoice || dossierDecided ? "decided" : "open";
    }

    private static (string? Option, string? By) Chosen(IElement block,
        IReadOnlyDictionary<string, WorkbenchDecisionResponse> responses)
    {
        var decisionId = block.GetAttribute("data-decision-id")?.Trim();
        if (decisionId != null && responses.TryGetValue(decisionId, out var response)
            && response.IsAnswered)
            return response.OwnAnswer ? (response.Comment!.Trim(), "operator") : (string.Join(", ", response.SelectedOptionIds.Select(id => OptionLabel(block, id))), "operator");
        var selected = block.GetAttribute("data-selected-option-id")?.Trim();
        if (!string.IsNullOrEmpty(selected)) return (OptionLabel(block, selected), "document");
        var recommended = block.QuerySelectorAll("[data-option-id]").FirstOrDefault(option =>
            option.QuerySelector("input[checked]") != null
            || (option.GetAttribute("data-option-label")?.Contains("recommended", StringComparison.OrdinalIgnoreCase) ?? false));
        if (recommended != null)
            return (OptionLabel(block, recommended.GetAttribute("data-option-id")!), "recommendation");
        // Text nodes are joined with spaces: a heading and the next paragraph
        // must not run together into one word.
        var text = RecommendationPattern().Match(string.Join(' ', block.Descendants<IText>().Select(node => node.Data)));
        return text.Success ? ($"Option {text.Groups[1].Value}", "recommendation") : (null, null);
    }

    private static string OptionLabel(IElement block, string optionId)
    {
        var option = block.QuerySelectorAll("[data-option-id]")
            .FirstOrDefault(candidate => candidate.GetAttribute("data-option-id") == optionId);
        var label = option?.GetAttribute("data-option-label") ?? option?.TextContent;
        return string.IsNullOrWhiteSpace(label) ? optionId : Clean(label);
    }

    private static string Clean(string value)
    {
        var text = WhitespacePattern().Replace(value, " ").Trim();
        return text.Length <= MaxLabelLength ? text : text[..(MaxLabelLength - 1)].TrimEnd() + "…";
    }

    /// <summary><c>d12</c>, <c>d1-test-placement</c>, <c>decision-FO-D1</c>, <c>sm-d3</c>.</summary>
    [GeneratedRegex(@"^(?:decision-)?(?:[a-z][a-z0-9]{0,5}-)?d\d+(?:$|-)", RegexOptions.IgnoreCase)]
    private static partial Regex DecisionAnchorPattern();

    [GeneratedRegex(@"^\s*(?:decision-)?(?:([A-Za-z][A-Za-z0-9]{0,5})-)?[Dd](\d+)(?![0-9])")]
    private static partial Regex DecisionCodePattern();

    [GeneratedRegex(@"\bRecommend(?:ed|ation)?\b\s*:?\s*(?:option\s+)?([A-Z](?:-?[A-Z0-9]{1,3})?)\b")]
    private static partial Regex RecommendationPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();
}
