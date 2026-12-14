using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Tags;

public sealed record TagMaintenanceItem(string Project, string Kind, string Id, string Title,
    string[] Tags, string Text, bool Active, bool TerminologySource = false)
{
    internal AutoTagContentSource? AutoTagSource { get; init; }
    internal AgentStudio.TaskServer.Contracts.OneShotLedgerContext? Creation { get; init; }
}
/// <summary>An inventory entry the capture could not read: an invalid Dossier or an unavailable inventory.</summary>
public sealed record TagMaintenanceUnreadableItem(string Project, string Kind, string Id, string Error);
public sealed record TagMaintenanceSnapshot(List<TagRegistryEntry> Registry, List<string> AreaIds,
    Dictionary<string, List<GlossaryTerm>> Glossaries, List<TagMaintenanceItem> Items,
    List<TagMaintenanceUnreadableItem>? Unreadable = null)
{
    public List<TagMaintenanceUnreadableItem> Unreadable { get; init; } = Unreadable ?? [];
    /// <summary>Projects without a repository checkout: cards only, no Dossier, wiki or glossary inventory.</summary>
    public List<string> WithoutCheckout { get; init; } = [];
    /// <summary>Usage counts cover every item only when nothing in the inventory was unreadable.</summary>
    public bool UsageComplete => Unreadable.Count == 0;
}
public sealed record TagMaintenanceProposal
{
    public string Kind { get; init; } = "";
    public string Source { get; init; } = "";
    public string Target { get; init; } = "";
    public string Label { get; init; } = "";
    public string Reason { get; init; } = "";
    public List<string> Evidence { get; init; } = [];
    public string Area { get; init; } = "";
    public List<GlossaryTerm> Terms { get; init; } = [];
}
public sealed record TagMaintenanceChange(string Kind, string Project, string Id, string Before, string After);
public sealed record TagMaintenanceDecision
{
    public string Id { get; init; } = "";
    public string CardId { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionId { get; set; }
    public TagMaintenanceProposal Proposal { get; init; } = new();
    public List<TagMaintenanceChange> Changes { get; init; } = [];
    public string Status { get; set; } = "pending";
    public string? Error { get; set; }
}
public sealed record TagMaintenanceRun
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset StartedAt { get; init; }
    public string Status { get; set; } = "running";
    public string Model { get; set; } = "";
    public string ThinkingLevel { get; init; } = "high";
    public int ItemsReviewed { get; set; }
    public int EligibleItems { get; set; }
    public int TextOffset { get; set; }
    public int ExcerptLimit { get; init; } = 4000;
    public Dictionary<string, int> GlobalUsage { get; set; } = [];
    /// <summary>Null, like <see cref="Unreadable"/>, when the run failed before the inventory capture finished.</summary>
    public bool? UsageComplete { get; set; }
    public List<TagMaintenanceUnreadableItem>? Unreadable { get; set; }
    public List<string>? ProjectsWithoutCheckout { get; set; }
    public int RetireProposalsSuppressed { get; set; }
    /// <summary>Why synthesis was skipped although the run reported, or null when it ran.</summary>
    public string? SynthesisSkipped { get; set; }
    public string? Error { get; set; }
    public List<string> Decisions { get; init; } = [];
    public TagGoldenSetReport GoldenSet { get; set; } = new();
}
public sealed record TagMaintenanceAudit(DateTimeOffset At, string DecisionId, string Actor,
    string Outcome, string Detail);
public sealed record TagMaintenanceState
{
    public List<TagMaintenanceRun> Runs { get; init; } = [];
    /// <summary>Rotation offset over eligible items; survives trimming of the run history.</summary>
    public int? ItemsReviewedTotal { get; set; }
    public List<TagMaintenanceDecision> Decisions { get; init; } = [];
    public List<TagMaintenanceAudit> Audit { get; init; } = [];
}

/// <summary>Pure proposal validation and the exact writes shown to the operator.</summary>
public static partial class TagMaintenancePolicy
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string Encode<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static string Fingerprint(string value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>
    /// Classification text of a Dossier: the recorded decision, the descriptor summary, and the page's
    /// readable text. Dossier pages open with a long inline stylesheet, so the raw HTML would fill the
    /// classifier's bounded excerpt with CSS and leave only the title as evidence (AGT-4763).
    /// </summary>
    public static string DossierText(string? summary, object? decision, string html)
    {
        var parts = new List<string>();
        if (decision != null) parts.Add(Encode(decision));
        if (!string.IsNullOrWhiteSpace(summary)) parts.Add(summary.Trim());
        parts.Add(ReadableHtml(html));
        return string.Join("\n", parts);
    }

    /// <summary>Visible text of an HTML page: head, styles, scripts, inline SVG, templates, and comments removed.</summary>
    public static string ReadableHtml(string html)
    {
        var body = InvisibleHtml().Replace(html, " ");
        body = System.Net.WebUtility.HtmlDecode(HtmlTag().Replace(body, " "));
        return Whitespace().Replace(body, " ").Trim();
    }

    [GeneratedRegex(@"<!--.*?-->|<(head|style|script|svg|template|noscript)\b[^>]*>.*?</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex InvisibleHtml();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    public static bool Due(TagMaintenanceState state, DateTimeOffset now, TimeSpan interval,
        TimeSpan retryDelay)
    {
        var successful = state.Runs.Where(run => run.Status == "reported")
            .OrderByDescending(run => run.StartedAt).FirstOrDefault();
        var failedSinceSuccess = state.Runs.Where(run => run.Status == "failed"
                && (successful == null || run.StartedAt > successful.StartedAt))
            .OrderByDescending(run => run.StartedAt).FirstOrDefault();
        if (failedSinceSuccess != null) return now - failedSinceSuccess.StartedAt >= retryDelay;
        return successful == null || now - successful.StartedAt >= interval;
    }

    /// <summary>
    /// Keeps the newest <paramref name="limit"/> runs. The latest successful run is always kept so the
    /// cadence stays anchored while repeated failures are trimmed.
    /// </summary>
    public static void TrimRuns(TagMaintenanceState state, int limit)
    {
        if (limit < 2) throw new ArgumentOutOfRangeException(nameof(limit));
        if (state.Runs.Count <= limit) return;
        var ordered = state.Runs.OrderByDescending(run => run.StartedAt).ToList();
        var keep = ordered.Take(limit).ToList();
        var anchor = ordered.FirstOrDefault(run => run.Status == "reported");
        if (anchor != null && !keep.Contains(anchor, ReferenceEqualityComparer.Instance)) keep[^1] = anchor;
        state.Runs.RemoveAll(run => !keep.Contains(run, ReferenceEqualityComparer.Instance));
    }

    public static List<TagMaintenanceChange> Plan(string project, TagMaintenanceSnapshot snapshot,
        TagMaintenanceProposal proposal)
    {
        if (proposal.Kind is not ("retire" or "merge" or "add" or "glossary"))
            throw new ArgumentException("Unknown proposal kind.");
        if (string.IsNullOrWhiteSpace(proposal.Reason) || proposal.Evidence.Count == 0)
            throw new ArgumentException("A proposal needs a reason and source evidence.");
        if (!snapshot.Glossaries.TryGetValue(proposal.Area, out var terms))
            throw new ArgumentException("A proposal must name an existing area glossary.");
        var evidence = snapshot.Items.Where(item => item.Project == project
            && proposal.Evidence.Contains(item.Kind + ":" + item.Id)).ToArray();
        if (proposal.Evidence.Any(reference => !evidence.Any(item => item.Kind + ":" + item.Id == reference)
                && !snapshot.Registry.Any(tag => "registry:" + tag.Id == reference)))
            throw new ArgumentException("Proposal evidence must identify an inventoried source.");
        if (proposal.Kind == "add" && evidence.Count(item => item.Active) < 3)
            throw new ArgumentException("A new tag needs at least three distinct active source items.");
        if (proposal.Kind == "glossary" && !evidence.Any(item => item.TerminologySource && item.Active))
            throw new ArgumentException("Glossary proposals need a Dossier decision or ADR source.");
        if (terms.Any(term => !proposal.Terms.Any(next => next.Term == term.Term)
                && !string.Equals(term.Term, proposal.Source, StringComparison.OrdinalIgnoreCase)
                && !snapshot.Registry.Any(tag => tag.Id == proposal.Source
                    && string.Equals(term.Term, tag.Label, StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("A proposal cannot remove unrelated glossary terms.");
        var validation = AreaGlossaryDocument.ValidateTerms(proposal.Terms);
        if (validation != null) throw new ArgumentException(validation);
        var normalizedTerms = AreaGlossaryDocument.Parse(AreaGlossaryDocument.Render(
            new AreaDefinition { Id = proposal.Area, Label = proposal.Area }, proposal.Terms));
        var result = new List<TagMaintenanceChange>();
        var source = snapshot.Registry.SingleOrDefault(tag => tag.Id == proposal.Source);
        if (proposal.Kind is "retire" or "merge")
        {
            if (source == null || snapshot.AreaIds.Contains(proposal.Source)
                || proposal.Source is "orchestrator-moved" or "outcome-silent-finish")
                throw new ArgumentException("Area ids and platform provenance tags cannot be retired or merged.");
            var uses = snapshot.Items.Where(item => item.Tags.Contains(proposal.Source)).ToList();
            if (proposal.Kind == "retire" && !snapshot.UsageComplete)
                throw new ArgumentException("Retirement requires complete usage counts; the inventory has unreadable items.");
            if (proposal.Kind == "retire" && uses.Count != 0)
                throw new ArgumentException("Retirement requires zero uses, including history and other projects.");
            if (proposal.Kind == "merge")
            {
                if (proposal.Source == proposal.Target || !snapshot.Registry.Any(tag => tag.Id == proposal.Target))
                    throw new ArgumentException("A merge needs a different existing target.");
                // The workspace registry is shared. A project decision cannot approve writes elsewhere.
                if (uses.Any(item => item.Project != project))
                    throw new ArgumentException("Merge affects another project; a project-scoped decision cannot apply it.");
                result.AddRange(uses.Select(item => new TagMaintenanceChange(item.Kind, item.Project, item.Id,
                    Encode(item.Tags), Encode(Rewrite(item.Tags, proposal.Source, proposal.Target)))));
            }
        }
        if (proposal.Kind == "add")
        {
            if (!AreaTaxonomy.IsValidId(proposal.Target) || proposal.Target.Length > 32
                || snapshot.Registry.Any(tag => tag.Id == proposal.Target)
                || snapshot.AreaIds.Contains(proposal.Target) || string.IsNullOrWhiteSpace(proposal.Label))
                throw new ArgumentException("A new facet needs a unique valid id and label.");
            result.Add(new("registry", project, proposal.Target, "null", Encode(new TagRegistryEntry
            {
                Id = proposal.Target, Label = proposal.Label.Trim(), Description = proposal.Reason.Trim(), Kind = TagKinds.Facet,
            })));
        }
        // Glossary lists are complete replacements, displayed verbatim in the decision card.
        if (Encode(terms) != Encode(normalizedTerms))
            result.Add(new("glossary", project, proposal.Area, Encode(terms), Encode(normalizedTerms)));
        if (proposal.Kind is "retire" or "merge")
            result.Add(new("registry", project, proposal.Source, Encode(source), "null"));
        if (result.Count == 0) throw new ArgumentException("The proposal has no changes.");
        return result;
    }

    public static string[] Rewrite(IEnumerable<string> tags, string source, string target) =>
        tags.Select(tag => tag == source ? target : tag).Distinct(StringComparer.Ordinal).ToArray();

    public const int MaxCardTitleLength = 240;

    /// <summary>Card title per proposal kind; an added tag shows its Label, never the model's Source.</summary>
    public static string CardTitle(TagMaintenanceProposal proposal)
    {
        var source = Collapse(proposal.Source);
        var target = Collapse(proposal.Target);
        var detail = proposal.Kind switch
        {
            "add" => Collapse(proposal.Label) is { Length: > 0 } label
                ? $"add tag \"{label}\" ({target})" : $"add tag {target}",
            "merge" => $"merge {source} into {target}",
            "retire" => $"retire {(source.Length > 0 ? source : target)}",
            "glossary" => $"glossary terms for {(Collapse(proposal.Area) is { Length: > 0 } area ? area : target)}",
            _ => $"{Collapse(proposal.Kind)} {string.Join(' ', new[] { source, target }.Where(v => v.Length > 0))}",
        };
        var title = Collapse("Tag maintenance: " + detail);
        return title.Length <= MaxCardTitleLength ? title : title[..(MaxCardTitleLength - 1)].TrimEnd() + "…";
    }

    private static string Collapse(string? value) =>
        string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The decision card in the shared <see cref="AgentStudio.Tasks.CardBrief"/> form.</summary>
    public static AgentStudio.Tasks.CardBrief Card(string project, TagMaintenanceDecision decision) => new(
        Summary: $"Tag maintenance decision {decision.Id} proposes a {decision.Proposal.Kind} change in project {project}. "
            + "The operator chooses keep or apply; moving or running this card does not approve it. "
            + "Apply changes only the exact changes listed in this card.",
        Goal: $"Record the operator's choice, keep or apply, for tag maintenance decision {decision.Id} ({decision.Proposal.Kind}).",
        Why: $"""
            Project: {project}. Decision: {decision.Id}.
            {decision.Proposal.Reason}

            Evidence: {string.Join(", ", decision.Proposal.Evidence)}

            ### Options and consequences

            - Keep: reject this proposal. Registry, tags and glossary remain as they are.
            - Apply: explicitly approve the exact changes below. Facet registry changes are workspace-wide;
              tag and glossary rewrites are limited to this project. Saved filters using a removed id need updating.
              Area ids and platform provenance tags are protected. Stale data blocks application.

            ### Exact changes (before and after)

            ```json
            {JsonSerializer.Serialize(decision.Changes, new JsonSerializerOptions(Json) { WriteIndented = true })}
            ```
            """,
        Do: $"""
            This is a prose decision card pending W54. Moving or running this card does not approve it.
            Submit POST /api/projects/{Uri.EscapeDataString(project)}/tag-maintenance/decisions/{decision.Id}
            with JSON {Encode(new { option = "apply" })} or {Encode(new { option = "keep" })} and the operator's X-Client-Id.
            Only submit apply after an explicit operator choice. The response and maintenance report contain the audit.
            """,
        NotInThisCard: "Any change beyond the exact changes listed under Why, and updates to saved filters that use a removed id.",
        Acceptance: "- The decision endpoint returned the operator's choice and the maintenance report records it.");
}
