using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>Values of <see cref="ReviewConditionDto.State"/>.</summary>
public static class ReviewConditionStates
{
    public const string Proven = "proven";
    public const string Partly = "partly";
    public const string Open = "open";
}

/// <summary>Values of <see cref="ReviewConditionDto.Kind"/>: what <see cref="ReviewConditionDto.Reference"/> names.</summary>
public static class ReviewProofKinds
{
    /// <summary><c>path/to/file::name of the test</c>.</summary>
    public const string Test = "test";
    /// <summary>A repository path, or a path under <c>results/</c>.</summary>
    public const string File = "file";
    /// <summary>A picture, as a repository path or a path under <c>results/</c>.</summary>
    public const string Picture = "picture";
    /// <summary>A command that the review or the delivery ran.</summary>
    public const string Command = "command";
}

/// <param name="Number">1-based position under Acceptance in the brief.</param>
/// <param name="State">A <see cref="ReviewConditionStates"/> value.</param>
/// <param name="Proof">What proves the condition, or what is missing, in at most <see cref="ReviewConditionPolicy.ProofLimit"/> characters.</param>
public sealed record ReviewConditionDto(int Number, string State, string? Proof = null, string? Kind = null, string? Reference = null)
{
    /// <summary>The condition in the words of the brief. Studio fills it in when it admits the report.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }

    /// <summary>Why Studio set the entry to open, null when it kept the answer of the reviewer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }
}

/// <summary>
/// The list of conditions in the answer of the requirement-fit aspect (AGT-5870): one line per
/// acceptance condition, read from the same reply as the verdict, so it costs no model call. Pure.
/// The list never changes the verdict.
/// </summary>
public static class ReviewConditionPolicy
{
    public const string Aspect = "requirement-fit";
    /// <summary>Starts each line of the list. A prompt without it asks for no list.</summary>
    public const string LinePrefix = "REVIEW_CONDITION ";
    public const int ProofLimit = 120;
    private const int ReferenceLimit = 400;

    public static bool AppliesTo(string aspect) => string.Equals(aspect, Aspect, StringComparison.OrdinalIgnoreCase);

    /// <summary>Adds the list to the verdict. A reply without one yields an empty list when its prompt asked for it, else null.</summary>
    public static ReviewVerdictDto ReadReply(ReviewVerdictDto verdict, string output, string? prompt)
    {
        if (!AppliesTo(verdict.Aspect)) return verdict;
        // A reply that repeats a line corrects it.
        var entries = ReviewFindingIdentity.ReadLines<ReviewConditionDto>(output, LinePrefix)
            .GroupBy(entry => entry.Number).Select(group => group.Last() with { Text = null, Reason = null })
            .OrderBy(entry => entry.Number).ToArray();
        return entries.Length == 0 && prompt?.Contains(LinePrefix, StringComparison.Ordinal) != true
            ? verdict : verdict with { Conditions = entries };
    }

    /// <summary>
    /// Holds the answer against the conditions of the brief. <paramref name="problem"/> looks up a
    /// named reference in the delivery and returns why it does not count, or null when it exists.
    /// </summary>
    public static ReviewVerdictDto Check(
        ReviewVerdictDto verdict, IReadOnlyList<string> texts, Func<ReviewConditionDto, string?> problem)
    {
        if (verdict.Conditions is not { } answers) return verdict;
        if (verdict.CarriedOverFrom is not null)
        {
            // Carried answers belong to the brief they were given for; only their proofs are looked up again.
            return verdict with
            {
                Conditions = answers.Select(answer => answer.Text).SequenceEqual(texts)
                    ? answers.Select(answer => answer.Kind == ReviewProofKinds.Command ? answer : Settle(answer, answer.Text!, problem)).ToArray()
                    : null,
            };
        }
        if (answers.Count != texts.Count || answers.Where((answer, index) => answer.Number != index + 1).Any())
        {
            var reason = $"The review answered {Count(answers.Count)}, but the brief has {texts.Count}.";
            return verdict with
            {
                Conditions = texts.Select((text, index) =>
                    new ReviewConditionDto(index + 1, ReviewConditionStates.Open) { Text = text, Reason = reason }).ToArray(),
            };
        }
        return verdict with { Conditions = answers.Select((answer, index) => Settle(answer, texts[index], problem)).ToArray() };
    }

    private static ReviewConditionDto Settle(ReviewConditionDto answer, string text, Func<ReviewConditionDto, string?> problem)
    {
        var entry = answer with
        {
            Text = text,
            State = answer.State?.Trim().ToLowerInvariant() ?? "",
            Proof = Cut(answer.Proof, ProofLimit),
            Kind = Blank(answer.Kind)?.ToLowerInvariant(),
            Reference = Blank(answer.Reference),
        };
        if (entry.State == ReviewConditionStates.Open) return entry;
        var reason = entry.State is not (ReviewConditionStates.Proven or ReviewConditionStates.Partly)
            ? "The review gave no known state."
            : entry.State == ReviewConditionStates.Proven && (entry.Proof is null || entry.Reference is null)
                ? "The review named no proof."
            : entry.Reference is null ? null
            : entry.Reference.Length > ReferenceLimit ? "The named proof is too long to be looked up."
            : problem(entry);
        return reason is null ? entry : entry with { State = ReviewConditionStates.Open, Reason = reason };
    }

    private static string Count(int count) => count == 1 ? "1 condition" : $"{count} conditions";

    private static string? Cut(string? value, int limit)
        => Blank(value) is not { } text || text.Length <= limit ? Blank(value) : text[..(limit - 1)].TrimEnd() + "…";

    /// <summary>A reviewer writes <c>none</c> where it has nothing to name, as in the verdict line.</summary>
    private static string? Blank(string? value)
        => value?.Trim() is { Length: > 0 } text && !text.Equals("none", StringComparison.OrdinalIgnoreCase) ? text : null;
}
