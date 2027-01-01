using System.Text;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// One delivered file at the reviewed commit. Both values are null when the
/// commit does not contain the file; <paramref name="Problem"/> says why it could not be read.
/// </summary>
public sealed record ReviewContentFile(string? Text, string? Problem = null);

/// <summary>
/// Checks a block that claims missing or different content. The reviewer names
/// the exact text of the brief and the file that should contain it, and report
/// admission searches that file before the verdict can stop a card.
/// </summary>
public static class ReviewContentClaimPolicy
{
    public const string BlockRefuted = "block-refuted";
    /// <summary>Marker classification with which a reviewer declares a content claim.</summary>
    public const string MissingContent = "missing-content";
    public const int MaximumFileBytes = 1024 * 1024;

    private const int MaximumQuotedCharacters = 160;

    private static readonly string[] OtherReasons = ["wrong-behavior", "security", "failed-command", "other"];

    // A reviewer that declares no reason is asked once when the text reads like a content claim.
    private static readonly Regex ContentGap = new(
        @"\b(?:missing|absent|omit(?:s|ted)?|lack(?:s|ing)?|undocumented|differs?\s+from"
        + @"|not\s+(?:documented|mentioned|listed|named|published|described|included|present)"
        + @"|(?:does|do|did)\s+not\s+(?:contain|include|mention|list|name|document|describe|publish|state)"
        + @"|must\s+(?:contain|include|mention|list|name|document|describe|publish|state))\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex OtherGap = new(
        @"\b(?:security|vulnerab\w*|injection|authoriz\w*|authentic\w*|credentials?|secrets?|crash\w*|throws?|exceptions?"
        + @"|exit\s+code|fail(?:s|ed|ure)?|wrong|incorrect|race|deadlock"
        // Absent code is an unmet requirement. No text search can confirm or refute it.
        + @"|implementation|unimplemented|not\s+implement(?:ed)?)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static bool AppliesTo(string? aspect)
        => string.Equals(aspect, ContentVerdictPolicy.RequirementFit, StringComparison.OrdinalIgnoreCase)
           || string.Equals(aspect, "documentation-impact", StringComparison.OrdinalIgnoreCase);

    public static bool IsRefuted(string? classification)
        => string.Equals(classification, BlockRefuted, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a block whose reason is missing or different content.</summary>
    public static bool ClaimsContent(ReviewVerdictDto verdict)
    {
        if (!AppliesTo(verdict.Aspect) || verdict.CarriedOverFrom is not null
            || !ReviewGradingPolicy.IsBlockingToken(verdict.Status))
            return false;
        // The parser appends "; malformed: ..." to a declared classification.
        var declared = (verdict.Classification ?? string.Empty).Split(';')[0].Trim();
        if (OtherReasons.Contains(declared, StringComparer.OrdinalIgnoreCase)) return false;
        if (string.Equals(declared, MissingContent, StringComparison.OrdinalIgnoreCase)
            || verdict.Expected is { Count: > 0 })
            return true;
        var text = $"{verdict.Summary}\n{verdict.Missing}";
        return ContentGap.IsMatch(text) && !OtherGap.IsMatch(text);
    }

    /// <summary>True when a cited content block has to be repeated because nobody can check it as it is.</summary>
    public static bool NeedsItems(ReviewVerdictDto verdict)
        => ClaimsContent(verdict) && ReviewVerdictCitationPolicy.HasCitation(verdict)
           && (verdict.Expected is not { Count: > 0 } || FilePath(verdict) is null);

    /// <summary>Appended to the prompt of the one repetition that asks for the items.</summary>
    public static string RepetitionRequest(ReviewVerdictDto verdict) => $$"""


        ## Repeat this aspect: name the missing text

        An earlier pass of this aspect returned `block` for missing or different content without naming the exact
        text and the file. That claim cannot be checked. Review the aspect again. Open the file and search for each
        text before you block.

        - If text of the brief is really missing, return `block` with `classification=missing-content`,
          `expected` as a JSON array of up to 10 exact quotes from the brief, and `expected_in` as the one
          repository path that should contain them.
        - If the text is there, do not block for it.
        - If you block for another reason, set `classification` to `wrong-behavior`, `security`,
          `failed-command` or `other`. Use `other` for a gap that the brief does not spell out, such as a
          changed public contract without its document update.

        [[ASPECT_VERDICT: status=<pass|concerns|block>; summary=<one short sentence>; evidence_checked=<files or diff sections checked>; missing=<exact gap, or none>; classification=<reason of a block, or none>; expected=["<exact text>"]; expected_in=<path>]]

        """ + ReviewFindingRoundPrompt.RenderData([$"Summary: {verdict.Summary}", $"Missing: {verdict.Missing}"]);

    /// <summary>
    /// The verdict after the one repetition. <paramref name="repeated"/> is null
    /// when its reply held no usable verdict and therefore named no item.
    /// </summary>
    public static ReviewVerdictDto SettleRepetition(ReviewVerdictDto first, ReviewVerdictDto? repeated)
    {
        var verdict = repeated ?? first;
        if (repeated is not null && (!ClaimsContent(repeated) || repeated.Expected is { Count: > 0 }))
            return repeated;
        return verdict with
        {
            Status = "concerns",
            Classification = ReviewVerdictCitationPolicy.BlockWithoutCitation,
            Summary = $"{verdict.Summary} (Block downgraded because the reviewer claimed missing content and, "
                + "asked again, did not name the expected text.)",
        };
    }

    /// <summary>The file a block has to be checked against, or null when the check does not apply.</summary>
    public static string? FileToCheck(ReviewVerdictDto verdict)
        => ClaimsContent(verdict) && verdict.Expected is { Count: > 0 } ? FilePath(verdict) : null;

    /// <summary>
    /// Settles the content claims of one report. <paramref name="read"/> receives the
    /// aspect and the path and returns that file at the reviewed commit. A null
    /// <paramref name="brief"/> means it is unavailable, and no item is ignored.
    /// </summary>
    public static ReviewReportRequest CheckReport(
        ReviewReportRequest request, string? brief, Func<string, string, ReviewContentFile> read)
    {
        var verdicts = request.Verdicts.Select(verdict => Check(verdict, brief, path => read(verdict.Aspect, path))).ToArray();
        return ReviewVerdictCitationPolicy.SettleDowngrade(request, verdicts,
            verdicts.Where((verdict, index) => !ReferenceEquals(verdict, request.Verdicts[index])
                && IsRefuted(verdict.Classification)).FirstOrDefault());
    }

    public static ReviewVerdictDto Check(
        ReviewVerdictDto verdict, string? brief, Func<string, ReviewContentFile> read)
    {
        if (!ClaimsContent(verdict) || verdict.Expected is not { Count: > 0 } items) return verdict;

        var briefText = brief is null ? null : new ComparableText(brief);
        var claimed = items.Where(item => briefText?.Contains(item) != false).ToArray();
        var ignored = items.Except(claimed, StringComparer.Ordinal).ToArray();
        var path = FilePath(verdict);
        var file = claimed.Length == 0 ? new ReviewContentFile(null)
            : path is null ? new ReviewContentFile(null, "the reviewer named no file") : read(path);
        var delivered = file.Text is null ? null : new ComparableText(file.Text);
        var found = new List<string>();
        var missing = new List<string>();
        foreach (var item in claimed)
        {
            if (delivered?.FindLine(item) is { } line) found.Add($"{Quote(item)} is in {path} at line {line}.");
            else missing.Add(item);
        }
        var ignoredNote = ignored.Length == 0 ? null
            : $"Ignored because the brief does not contain it: {string.Join(", ", ignored.Select(Quote))}.";

        if (missing.Count == 0)
        {
            var refutation = string.Join(" ", ignoredNote is null ? found : found.Append(ignoredNote));
            return verdict with
            {
                Status = "concerns",
                Classification = BlockRefuted,
                Summary = $"{verdict.Summary} (Block refuted. The reviewer claimed as missing: {verdict.Missing} {refutation})",
                Missing = "none",
                Diagnosis = new DeliveryFailureDiagnosisResult(DeliveryFailureDiagnosis.Concern, 1, [refutation]),
            };
        }

        var names = string.Join(", ", missing.Select(Quote));
        var finding = file.Problem is { } problem
            ? $"The reviewer claims as missing from {path ?? "the delivery"}: {names}. Studio could not check it: {problem}."
            : file.Text is null
                ? $"The delivery has no file {path}. Missing: {names}."
                : $"Missing from {path}: {names}.";
        return verdict with
        {
            Summary = ignoredNote is null ? finding : $"{finding} {ignoredNote}",
            Missing = names,
            Expected = missing,
        };
    }

    public static string FileArtifactName(string aspect) => $"review-expected-in-{aspect.ToLowerInvariant()}.txt";

    /// <summary>The delivered file as the executor attached it, for a server without the repository.</summary>
    public static ReviewContentFile AttachedFile(ReviewReportRequest report, string aspect)
    {
        var name = FileArtifactName(aspect);
        var artifact = report.Artifacts.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.Ordinal));
        if (artifact?.ContentBase64 is null)
            return new(null, "the review report does not contain the file");
        try
        {
            var bytes = Convert.FromBase64String(artifact.ContentBase64);
            return string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
                    artifact.Sha256, StringComparison.OrdinalIgnoreCase)
                ? new(Encoding.UTF8.GetString(bytes))
                : new(null, "the attached file does not match its digest");
        }
        catch (FormatException)
        {
            return new(null, "the attached file is not readable");
        }
    }

    private static string? FilePath(ReviewVerdictDto verdict)
    {
        if (!ReviewVerdictCitationPolicy.Meaningful(verdict.ExpectedIn)) return null;
        var path = verdict.ExpectedIn!.Trim().Trim('`', '"', '\'').Replace('\\', '/');
        path = Regex.Replace(path, @"(?::\d+(?:-\d+)?|#.*)$", string.Empty);
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        return path.Length == 0 ? null : path;
    }

    private static string Quote(string item)
        => $"\"{(item.Length <= MaximumQuotedCharacters ? item : item[..MaximumQuotedCharacters] + "...")}\"";

    /// <summary>Text without white space, quotation marks and Markdown emphasis, with its source positions.</summary>
    private sealed class ComparableText
    {
        private const string QuotationMarks = "\"'`\u2018\u2019\u201A\u201C\u201D\u201E\u00AB\u00BB\u2039\u203A";
        private readonly string _source;
        private readonly string _text;
        private readonly int[] _positions;

        public ComparableText(string source)
        {
            _source = source;
            var text = new StringBuilder(source.Length);
            var positions = new List<int>(source.Length);
            for (var index = 0; index < source.Length; index++)
            {
                var value = source[index];
                if (char.IsWhiteSpace(value) || value is '*' or '\uFEFF' || QuotationMarks.Contains(value)
                    || value == '_' && !(Letter(index - 1) && Letter(index + 1)))
                    continue;
                text.Append(value);
                positions.Add(index);
            }
            _text = text.ToString();
            _positions = [.. positions];

            // An underscore inside a name is text; at the edge of a word it is emphasis.
            bool Letter(int at) => at >= 0 && at < source.Length && char.IsLetterOrDigit(source[at]);
        }

        public bool Contains(string item)
            => new ComparableText(item)._text is { Length: > 0 } wanted && _text.Contains(wanted, StringComparison.Ordinal);

        /// <summary>
        /// The first line with <paramref name="item"/> as a complete text. A part of a
        /// longer word is no proof: <c>cost</c> does not occur in <c>costs</c> or <c>cost-center</c>.
        /// </summary>
        public int? FindLine(string item)
        {
            var wanted = new ComparableText(item)._text;
            if (wanted.Length == 0) return null;
            for (var at = _text.IndexOf(wanted, StringComparison.Ordinal); at >= 0;
                 at = _text.IndexOf(wanted, at + 1, StringComparison.Ordinal))
            {
                if (Continues(at - 1, at, -1) || Continues(at + wanted.Length, at + wanted.Length - 1, 1)) continue;
                return _source.AsSpan(0, _positions[at]).Count('\n') + 1;
            }
            return null;
        }

        /// <summary>Whether the word at the edge of a match goes on outside it.</summary>
        private bool Continues(int outside, int edge, int step)
        {
            if (!Word(edge) || !Adjacent(outside, edge)) return false;
            return Word(outside) || _text[outside] == '-' && Adjacent(outside + step, outside) && Word(outside + step);
        }

        private bool Adjacent(int first, int second)
            => first >= 0 && first < _text.Length && Math.Abs(_positions[first] - _positions[second]) == 1;

        private bool Word(int at) => char.IsLetterOrDigit(_text[at]) || _text[at] == '_';
    }
}
