using System.Text.RegularExpressions;
using AgentStudio.Runner;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

internal static partial class DecisionDeskBrief
{
    public static DeskBriefEvidence Read(TaskInfo card, CompletionContentFacts? content,
        Func<string, string> taskUrl)
    {
        var folder = card.FolderPath;
        var prompt = ReadOptional(() => BoundedFileRead.ReadAllTextOrNull(
            Path.Combine(folder, "prompt.md"), BoundedFileRead.EvidenceTextBytes));
        var currentVersion = ReadOptional(() => BriefVersionStore.ReadCurrent(folder));
        var difference = ReadOptional(() => BriefVersionStore.ReadDifference(folder));
        var promptLink = new OperatorEvidenceLink("Authored prompt", taskUrl("files/prompt.md"));
        var differenceLink = new OperatorEvidenceLink("Brief difference", taskUrl("brief-difference"));
        var authored = AuthoredPortion(prompt);
        var hasDifference = difference is not null && SameVersion(difference.ToVersion, currentVersion);
        var current = hasDifference ? difference!.After
            : currentVersion is null || MatchesPromptVersion(prompt, authored, currentVersion) ? authored : null;
        var deliveryVersion = content?.DeliveryBriefVersion;
        var reviewVersion = content?.ReviewBriefVersion;
        var changed = hasDifference || deliveryVersion is not null && !SameVersion(deliveryVersion, currentVersion);

        if (!changed)
            return new(currentVersion, deliveryVersion, reviewVersion, Summarize(current, promptLink), null, null);

        var original = hasDifference && (deliveryVersion is null || SameVersion(deliveryVersion, difference!.FromVersion))
            ? Summarize(AuthoredPortion(difference!.Before), differenceLink)
            : Summarize(MatchesPromptVersion(prompt, authored, deliveryVersion) ? authored : null, promptLink);
        return new(currentVersion, deliveryVersion, reviewVersion, original,
            Summarize(AuthoredPortion(current), hasDifference ? differenceLink : promptLink),
            difference is null ? null : differenceLink);
    }

    private static DeskBrief Summarize(string? markdown, OperatorEvidenceLink source)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        List<string>? lines = null;
        foreach (var raw in (markdown ?? "").Split('\n'))
        {
            var heading = Heading().Match(raw);
            if (heading.Success)
            {
                lines = [];
                sections.TryAdd(heading.Groups[1].Value.Trim(), lines);
            }
            else if (lines is not null && !string.IsNullOrWhiteSpace(raw))
            {
                lines.Add(raw.Trim());
            }
        }

        DeskBriefLine Line(params string[] headings)
        {
            var first = headings.SelectMany(heading => sections.GetValueOrDefault(heading) ?? []).FirstOrDefault();
            if (first is null) return new(null, null);
            var sentence = SentenceEnd().Split(ListMarker().Replace(first, ""), 2)[0].Trim();
            if (sentence.Length == 0) return new(null, null);
            if (sentence.Length > 240) sentence = sentence[..237].TrimEnd() + "...";
            else if (sentence[^1] is not ('.' or '!' or '?')) sentence += ".";
            return new(sentence, source);
        }

        var goal = Line("Goal", "Why", "Objective", "Purpose");
        var output = Line("Expected output", "Wanted", "Deliverables", "Deliverable", "Output");
        var acceptance = Line("Acceptance", "Acceptance criteria", "Done when", "Success criteria");
        var found = new[] { goal, output, acceptance }.Count(line => line.Sentence is not null);
        return new(found == 3 ? "complete" : string.IsNullOrWhiteSpace(markdown) ? "unavailable" : "incomplete",
            goal, output, acceptance);
    }

    private static string? AuthoredPortion(string? markdown)
    {
        if (markdown is null) return null;
        var suffix = GeneratedSuffix().Match(markdown);
        return suffix.Success ? markdown[..suffix.Index] : markdown;
    }

    private static bool MatchesPromptVersion(string? prompt, string? authored, string? version)
    {
        if (prompt is null || authored is null || string.IsNullOrWhiteSpace(version)) return false;
        if (SameVersion(RunDispositionPolicy.BriefVersion(prompt), version)) return true;
        if (authored == prompt) return false;
        // The continuation writer prepends a newline when the original has no trailing newline.
        return SameVersion(RunDispositionPolicy.BriefVersion(authored), version)
            || authored.EndsWith('\n') && SameVersion(RunDispositionPolicy.BriefVersion(authored[..^1]), version);
    }

    private static bool SameVersion(string? left, string? right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static T? ReadOptional<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            SilentCatch.Note(ex, "Decision desk evidence could not be read");
            return null;
        }
    }

    [GeneratedRegex(@"(?m)^#{1,6}[ \t]+([^\r\n]+)")]
    private static partial Regex Heading();

    [GeneratedRegex(@"(?<=\p{L}[.!?])[ \t]+(?=[\p{Lu}`])")]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"^(?:[-*+] |\d+[.)] )(?:\[[ xX]\] )?")]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"(?m)\r?\n\r?\n---\r?\n\r?\n## (?:Continuous Session Note - |Prompt enrichment\r?\n)")]
    private static partial Regex GeneratedSuffix();
}
