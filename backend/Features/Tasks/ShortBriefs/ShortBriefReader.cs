using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AgentStudio.Tasks;

/// <summary>
/// AGT-5865: reads the sections of a brief in the form of the card-writing guide. A brief whose
/// lines already meet every rule of a short brief needs no model. The list of acceptance
/// conditions is also the measure for the answer of the model.
/// </summary>
internal static class ShortBriefReader
{
    private static readonly MarkdownPipeline Markdown =
        new MarkdownPipelineBuilder().UsePipeTables().UseTaskLists().Build();
    private static readonly string[] AcceptanceNames = ["Acceptance", "Acceptance criteria", "Done when", "Success criteria"];
    private static readonly Regex NothingListed = new(@"^(?:none|nothing)(?: recorded)?\.?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>One list entry, table row or paragraph. <c>Plain</c> is false when it holds code, a picture or a block of its own.</summary>
    private sealed record Entry(string Text, bool Plain, IReadOnlyList<Entry> Nested);

    /// <summary><c>Whole</c> is false when the section has text beside its entries.</summary>
    private sealed record Section(IReadOnlyList<Entry> Entries, bool Whole);

    /// <summary>The acceptance conditions in their order: entries of the first list level and table rows, else paragraphs.</summary>
    internal static IReadOnlyList<string> Conditions(string brief) =>
        Find(Markdig.Markdown.Parse(brief, Markdown), AcceptanceNames)?.Entries.Select(entry => entry.Text).ToArray() ?? [];

    /// <summary>The short brief in the words of the brief, or null when a section is missing or one line breaks a rule.</summary>
    internal static ShortBrief? Read(string brief, IReadOnlySet<string> knownKeys)
    {
        var document = Markdig.Markdown.Parse(brief, Markdown);
        if (Find(document, "Goal") is not { Whole: true, Entries.Count: > 0 } goal
            || Find(document, "Do") is not { Whole: true } built
            || Find(document, "Not in this card") is not { Whole: true } leftOut
            || Find(document, AcceptanceNames) is not { Whole: true } accepted) return null;

        var entries = new[] { goal, built, leftOut, accepted }.SelectMany(section => section.Entries).ToArray();
        if (entries.Any(entry => !Meets(entry))) return null;
        var exclusions = leftOut.Entries.Select(entry => Exclusion(entry.Text, knownKeys)).ToArray();
        if (exclusions.Any(item => item is null)) return null;

        var result = new ShortBrief(string.Join(' ', goal.Entries.Select(entry => entry.Text)),
            built.Entries.Select(entry => entry.Text).ToArray(),
            accepted.Entries.Select(entry => entry.Text).ToArray(), exclusions!);
        return result.Problem(brief, accepted.Entries.Count, knownKeys) is null ? result : null;
    }

    // A nested entry stays in the full version, but it is a line of the brief and has to meet the rules too.
    private static bool Meets(Entry entry) => entry.Plain
        && entry.Nested.All(nested => Meets(nested) && nested.Text.Length <= ShortBrief.LineLimit && !ShortBrief.NamesCode(nested.Text));

    /// <summary>Takes the card key and its quoted title off the line. Null when the line names a card Studio does not know, or several.</summary>
    private static ShortBriefExclusion? Exclusion(string text, IReadOnlySet<string> knownKeys)
    {
        var keys = ShortBrief.CardKey.Matches(text).Select(match => match.Value).Distinct().ToArray();
        if (keys.Length == 0) return new(text, null);
        if (keys.Length > 1 || !knownKeys.Contains(keys[0])) return null;
        var line = Regex.Replace(text, $@"\s*[:,(]*\s*{Regex.Escape(keys[0])}\)?(?:\s*\([""“][^""”]*[""”]\))?\)?\.?\s*$", "");
        return new(line.Length == 0 ? text : line, keys[0]);
    }

    private static Section? Find(MarkdownDocument document, params string[] names)
    {
        var start = -1;
        var level = 0;
        for (var index = 0; index < document.Count && start < 0; index++)
            if (document[index] is HeadingBlock heading
                && names.Contains(Text(heading.Inline).Text.TrimEnd(':'), StringComparer.OrdinalIgnoreCase))
                (start, level) = (index + 1, heading.Level);
        if (start < 0) return null;

        var blocks = document.Skip(start).TakeWhile(block => block is not HeadingBlock next || next.Level > level).ToArray();
        var entries = blocks.SelectMany(Entries).ToArray();
        var paragraphs = blocks.OfType<ParagraphBlock>().ToArray();
        if (entries.Length == 0) entries = paragraphs.Select(Paragraph).ToArray();
        else if (paragraphs.Length > 0) return new(entries, false);
        var whole = blocks.All(block => block is ListBlock or Table or ParagraphBlock or LinkReferenceDefinitionGroup);
        return new(entries.Where(entry => !NothingListed.IsMatch(entry.Text)).ToArray(), whole);
    }

    private static IEnumerable<Entry> Entries(Block block) => block switch
    {
        ListBlock list => list.OfType<ListItemBlock>().Select(Item),
        Table table => table.OfType<TableRow>().Where(row => !row.IsHeader).Select(Row),
        _ => [],
    };

    private static Entry Item(ListItemBlock item)
    {
        var texts = item.OfType<ParagraphBlock>().Select(Paragraph).ToArray();
        return new(string.Join(' ', texts.Select(text => text.Text)),
            texts.Length == 1 && texts[0].Plain && item.All(block => block is ParagraphBlock or ListBlock),
            item.OfType<ListBlock>().SelectMany(Entries).ToArray());
    }

    private static Entry Row(TableRow row)
    {
        var cells = row.OfType<TableCell>().Select(cell => cell.OfType<ParagraphBlock>().Select(Paragraph).ToArray()).ToArray();
        var texts = cells.Select(cell => string.Join(' ', cell.Select(part => part.Text))).Where(text => text.Length > 0).ToArray();
        // The first column names the condition, the others say more about it.
        var text = texts.Length < 2 ? string.Concat(texts) : $"{texts[0].TrimEnd('.', ':')}: {string.Join(", ", texts.Skip(1))}";
        return new(text, cells.All(cell => cell.All(part => part.Plain)), []);
    }

    private static Entry Paragraph(ParagraphBlock paragraph)
    {
        var (text, plain) = Text(paragraph.Inline);
        return new(text, plain, []);
    }

    private static (string Text, bool Plain) Text(ContainerInline? inline)
    {
        var text = new StringBuilder();
        var plain = true;
        Append(inline);
        return (ShortBrief.Clean(text.ToString()), plain);

        void Append(ContainerInline? container)
        {
            foreach (var part in container ?? Enumerable.Empty<Inline>())
                switch (part)
                {
                    case LiteralInline literal: text.Append(literal.Content.AsSpan()); break;
                    case HtmlEntityInline entity: text.Append(entity.Transcoded.AsSpan()); break;
                    case LineBreakInline: text.Append(' '); break;
                    case TaskList: break;
                    case CodeInline code: text.Append(code.Content); plain = false; break;
                    case AutolinkInline link: text.Append(link.Url); plain = false; break;
                    case ContainerInline nested: plain &= nested is not LinkInline { IsImage: true }; Append(nested); break;
                    default: plain = false; break;
                }
        }
    }
}
