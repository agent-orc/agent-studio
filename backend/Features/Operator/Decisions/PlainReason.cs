using System.Text.RegularExpressions;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

/// <summary>
/// AGT-5405: a stored reason as one or two sentences for a person who does not know
/// the code. The stored reason stays unchanged and is shown under "Technical details".
/// </summary>
internal static partial class PlainReason
{
    internal const string None = "No reason was given.";
    internal const int Limit = 240;
    private const char Removed = '\uE000';

    /// <summary>The plain text of a stored reason. The known codes and messages are in <see cref="PlainReasonCatalog"/>.</summary>
    internal static string Of(string? reason)
    {
        var text = (reason ?? "").Trim();
        var category = Category().Match(text);
        if (category.Success) text = text[category.Length..];
        if (text.Length == 0) return category.Success ? OfCode(category.Groups[1].Value) : None;

        if (PlainReasonCatalog.Messages.FirstOrDefault(message => message.Matches(text)) is { } known) return known.Sentence;
        var lead = Lead().Match(text);
        text = text[lead.Length..];
        var named = NamedCode().Match(text);
        if (named.Success && (lead.Success || IsCode(named.Groups["code"].Value)))
        {
            // "code: what happened" keeps the words of the agent; the code alone gets its sentence.
            var rest = Of(named.Groups["rest"].Value);
            return rest == None ? OfCode(named.Groups["code"].Value) : rest;
        }

        var plain = DecisionShortText.Sentences(Clean(text), 2);
        if (!plain.Any(char.IsLetterOrDigit)) return None;
        return DecisionShortText.Cut(lead.Success ? char.ToUpperInvariant(plain[0]) + plain[1..] : plain, Limit);
    }

    /// <summary>
    /// The text of a finished card: its short version, else the first sentence of its
    /// summary, else its title. The limit of stored reasons does not apply here.
    /// </summary>
    internal static string OfCard(TaskInfo card)
    {
        if (CardShortVersion.Normalize(card.ShortVersion) is { } written) return written;
        var summary = DecisionShortText.Sentences(DecisionShortText.Body(card.Summary), 1);
        return summary.Length > 0 ? summary : DecisionShortText.Plain(card.Title) is { Length: > 0 } title ? title : card.Title;
    }

    /// <summary>
    /// What is missing for the acceptance of a finished card, as one sentence. A card in
    /// Human Review counts as parked for a person even without a question, so that class
    /// alone says nothing; the completion checks then name the gap.
    /// </summary>
    internal static string? Missing(TaskInfo card, AcceptanceCandidate? candidate)
        => candidate is not { Status: "waiting" } ? null
            // Every check passes, but no verified publication contains the work yet.
            : candidate.Disposition == AcceptanceReadinessClasses.Ready
                ? PlainReasonCatalog.Missing(AcceptanceReadinessClasses.IntegratedUnverified)
            : candidate.Disposition == AcceptanceReadinessClasses.OwnerDecision
                && string.IsNullOrWhiteSpace(card.ParkedBlocker?.Decision?.Question)
                ? PlainReasonCatalog.Missing(candidate.CompletionReadiness)
                : PlainReasonCatalog.Missing(candidate.Disposition);

    /// <summary>Why the completion checks refuse the card.</summary>
    internal static string Refusal(CompletionAdmissionPreview admission, string? mode)
    {
        var readiness = AcceptanceReadinessPolicy.Classify(new(admission, mode, Park: null)).Readiness;
        return readiness == AcceptanceReadinessClasses.Blocked ? PlainReasonCatalog.Codes[admission.Stage]
            : PlainReasonCatalog.Missing(readiness) ?? PlainReasonCatalog.Codes[admission.Stage];
    }

    /// <summary>The text of a finished card with the sentence that names the gap behind it.</summary>
    internal static string Join(string text, string? missing)
        => missing is null ? text : (text.Length > 0 && ".!?…。！？".Contains(text[^1]) ? text : text + ".") + " " + missing;

    private static string OfCode(string code) => PlainReasonCatalog.Find(code)
        ?? DecisionShortText.Cut($"The agent could not continue and named the reason: {code.Replace('-', ' ').Replace('_', ' ')}", Limit - 1).TrimEnd('.') + ".";

    private static bool IsCode(string text) => text.IndexOfAny(['-', '_']) > 0 || PlainReasonCatalog.Find(text) is not null;

    private static string Clean(string text)
    {
        // A link to a file says nothing without the file. A link to a page or a card keeps its text.
        var plain = Link().Replace(text, link => FileTarget(link.Groups["target"].Value) ? Removed.ToString() : link.Groups["text"].Value);
        plain = Path().Replace(plain, Removed.ToString());
        plain = Id().Replace(plain, Removed.ToString());
        plain = IsoTime().Replace(plain, "$1 $2 UTC");
        string before;
        do
        {
            before = plain;
            plain = Wrapped().Replace(plain, Removed.ToString());
            plain = Joined().Replace(plain, Removed.ToString());
        } while (plain != before);
        plain = Dangling().Replace(plain, "");
        plain = plain.Replace(Removed.ToString(), "", StringComparison.Ordinal);
        plain = EmptyBrackets().Replace(plain, "");
        return Punctuation().Replace(DecisionShortText.Plain(plain), "$1").TrimStart('.', ',', ';', ':', ' ');
    }

    private static bool FileTarget(string target)
        => !WebTarget().IsMatch(target) && !CardTarget().IsMatch(target);

    [GeneratedRegex(@"^\[([a-z][a-z0-9]*(?:[-_][a-z0-9]+)*)\](?!\()\s*", RegexOptions.IgnoreCase)]
    private static partial Regex Category();

    /// <summary>The words Studio puts in front of what the agent reported.</summary>
    [GeneratedRegex(@"^(?:The remote agent reported a blocker|The remote agent requires operator input|Agent emitted \[\[TASK_[A-Z_]+\]\])\s*:\s*")]
    private static partial Regex Lead();

    // "code: what happened" or the code alone.
    [GeneratedRegex(@"^(?<code>[a-z][a-z0-9]*(?:[-_][a-z0-9]+)*)(?:\s*:\s+(?<rest>.+)|\.?\s*)$", RegexOptions.Singleline)]
    private static partial Regex NamedCode();

    [GeneratedRegex(@"!?\[(?<text>[^\]]*)\]\(\s*<?(?<target>[^)>\s]*)[^)]*\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"^(?!file:)(?:[a-z][a-z0-9+.-]+://|mailto:)", RegexOptions.IgnoreCase)]
    private static partial Regex WebTarget();

    [GeneratedRegex(@"^(?:/?#|/tasks/|/api/tasks/|(?:task:|card:)?[A-Z][A-Z0-9]*-\d+$)")]
    private static partial Regex CardTarget();

    // Absolute, home, relative with a file name or a typical path character, and Windows. "and/or" and 24/12/2026 stay.
    [GeneratedRegex(@"(?<![\w/:.])(?:[A-Za-z]:\\[^\s""'<>|,;()\[\]`]+|(?:~|\.{1,2})?/[\w.@+-]+(?:/[\w.@+-]+)+/?|(?:~|\.{1,2})/[\w.@+-]+|(?:[\w.@+-]+/)+[\w@+-]*\.[A-Za-z][A-Za-z0-9]{0,7}\b(?!/)|(?=[\w.@+/-]*[A-Za-z])(?=[\w.@+/-]*[._-])[\w.@+-]+(?:/[\w.@+-]+){2,}/?)(?<!\.)(?::\d+(?:[-:]\d+)?)?")]
    private static partial Regex Path();

    [GeneratedRegex(@"\b(?:[a-z][a-z-]*_[0-9a-f]{16,}|sha256:[0-9a-f]+|[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}|(?!ed25519\b)(?=[0-9a-f]*[0-9])(?=[0-9a-f]*[a-f])[0-9a-f]{7,64}|[0-9a-f]{40})\b")]
    private static partial Regex Id();

    [GeneratedRegex(@"\b(\d{4}-\d{2}-\d{2})T(\d{2}:\d{2})(?::\d{2}(?:\.\d+)?)?(?:Z|\+00:00)")]
    private static partial Regex IsoTime();

    [GeneratedRegex("[(\\[{\"'`“”‘’*_]\\s*\uE000\\s*[)\\]}\"'`“”‘’*_]")]
    private static partial Regex Wrapped();

    [GeneratedRegex("\uE000(?:\\s*(?:[,;]|\\band\\b|\\bund\\b)?\\s*\uE000)+")]
    private static partial Regex Joined();

    // "failed at commit <id>." becomes "failed."
    [GeneratedRegex("(?:\\s+|(?<=[(\\[]))(?:at|in|under|from|into|on|see|to|of|by|with|for)(?:\\s+(?:the\\s+)?(?:commit|run|review|attempt|batch|file|path))?\\s*\uE000(?=\\s*(?:[.,;:!?)\\]]|$))", RegexOptions.IgnoreCase)]
    private static partial Regex Dangling();

    [GeneratedRegex(@"\s*(?:\(\s*[,;:]*\s*\)|\[\s*[,;:]*\s*\])")]
    private static partial Regex EmptyBrackets();

    [GeneratedRegex(@"[ ,;:]+([.,;:!?])(?=\s|$)")]
    private static partial Regex Punctuation();
}
