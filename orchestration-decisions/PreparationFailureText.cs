using System.Text.RegularExpressions;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>
/// The text a preparation failure is fingerprinted with. Card keys, run ids,
/// commit SHAs and absolute paths become placeholders, so one host defect has
/// one identity on every card. The stored reason keeps the original text.
/// </summary>
public static partial class PreparationFailureText
{
    public static string Normalize(string? reason)
    {
        var text = QuotedPath().Replace(reason ?? string.Empty, "<path>");
        text = AbsolutePath().Replace(text, "<path>");
        text = CardKey().Replace(text, "<card>");
        text = FailureOutputNormalizer.StripVolatile(text);
        text = PrefixedId().Replace(text, "<id>");
        text = CommitSha().Replace(text, "<sha>");
        return Whitespace().Replace(text, " ").Trim().ToLowerInvariant();
    }

    // Quotes delimit a path that may contain spaces.
    [GeneratedRegex(@"(?<=(?<quote>['""`]))(?:/|[A-Za-z]:[\\/])(?:(?!\k<quote>)[^\r\n])+(?=\k<quote>)")]
    private static partial Regex QuotedPath();

    // The lookbehind keeps URLs and relative paths: their host or parent names the cause.
    [GeneratedRegex(@"(?<![\w.:/\\<>~-])(?:/(?=[\w.~-])|[A-Za-z]:[\\/])[^\s'""`:;,()\[\]<>]*")]
    private static partial Regex AbsolutePath();

    // Stable card keys are uppercase; "prepare-3" names a step, not a card.
    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Z][A-Z0-9]{1,9}-\d{1,8}(?![A-Za-z0-9])")]
    private static partial Regex CardKey();

    // Run, attempt and lease ids: a word prefix and at least eight hex characters.
    [GeneratedRegex(@"\b(?:[a-z]+[_-])+(?:[0-9a-f]{8,}|<id>)(?![0-9a-z])", RegexOptions.IgnoreCase)]
    private static partial Regex PrefixedId();

    // A digit is required so that words such as "defaced" stay.
    [GeneratedRegex(@"\b(?=[a-f]*[0-9])(?:(?=[0-9]*[a-f])[0-9a-f]{7,64}|[0-9]{40})\b", RegexOptions.IgnoreCase)]
    private static partial Regex CommitSha();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
