using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Runner;

/// <summary>The displayed reply text and the question it carried, if any.</summary>
public sealed record ParsedChatQuestion(string Text, ChatQuestion? Question);

/// <summary>
/// Reads the CH-9 question contract from the final agent message: one fenced
/// block per reply,
/// <code>
/// ```studio-question
/// {"id": "deploy-target", "question": "Where should it run?",
///  "options": [{"id": "staging", "label": "Staging", "detail": "...", "recommended": true}, ...],
///  "allowOther": true}
/// ```
/// </code>
/// A valid block leaves the displayed text and becomes the turn's question.
/// A malformed block (invalid JSON, a missing field, fewer than 2 or more
/// than 6 options, duplicate option ids) stays in the text as it was
/// written, so the person still reads the question and the turn completes.
/// Only the first block of a reply is a question; later blocks stay text.
/// </summary>
public static class ChatQuestionParser
{
    public const int MinOptions = 2;
    public const int MaxOptions = 6;
    internal const int MaxIdLength = 80;
    internal const int MaxQuestionLength = 2000;
    internal const int MaxLabelLength = 200;
    internal const int MaxDetailLength = 500;
    internal const int MaxAnswerTextLength = 4000;

    private static readonly Regex Block = new(
        @"^[ \t]*```[ \t]*studio-question[ \t]*\r?\n(?<body>.*?)^[ \t]*```[ \t]*$\r?\n?",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ExtraBlankLines = new(@"\n{3,}", RegexOptions.CultureInvariant);

    public static ParsedChatQuestion Parse(string? reply)
    {
        if (string.IsNullOrEmpty(reply) || !reply.Contains("studio-question", StringComparison.Ordinal))
            return new(reply ?? "", null);
        var match = Block.Match(reply);
        if (!match.Success) return new(reply, null);
        var question = ParseBody(match.Groups["body"].Value);
        if (question is null) return new(reply, null);
        var text = reply.Remove(match.Index, match.Length);
        return new(Tidy(text), question);
    }

    /// <summary>
    /// Shape check of an answer sent with a user message. Returns the
    /// normalized answer, or the reason it is refused.
    /// </summary>
    public static (ChatQuestionAnswer? Answer, string? Error) NormalizeAnswer(ChatQuestionAnswer? answer)
    {
        if (answer is null) return (null, null);
        var questionId = answer.QuestionId?.Trim();
        if (!IsId(questionId))
            return (null, "The answer needs the id of the question it answers.");
        var optionId = string.IsNullOrWhiteSpace(answer.OptionId) ? null : answer.OptionId.Trim();
        var text = string.IsNullOrWhiteSpace(answer.Text) ? null : answer.Text.Trim();
        if ((optionId is null) == (text is null))
            return (null, "An answer carries either an option id or a free-text answer.");
        if (optionId is not null && !IsId(optionId))
            return (null, "The option id of the answer is not valid.");
        if (text is not null && text.Length > MaxAnswerTextLength)
            return (null, $"A free-text answer may hold at most {MaxAnswerTextLength} characters.");
        return (new ChatQuestionAnswer(questionId!, optionId, text), null);
    }

    private static ChatQuestion? ParseBody(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var id = String(root, "id");
            var question = String(root, "question");
            if (!IsId(id) || string.IsNullOrEmpty(question) || question.Length > MaxQuestionLength) return null;
            if (!root.TryGetProperty("options", out var optionsValue) || optionsValue.ValueKind != JsonValueKind.Array)
                return null;
            var count = optionsValue.GetArrayLength();
            if (count is < MinOptions or > MaxOptions) return null;

            var options = new List<ChatQuestionOption>(count);
            var recommendedSeen = false;
            foreach (var item in optionsValue.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return null;
                var optionId = String(item, "id");
                var label = String(item, "label");
                if (!IsId(optionId) || string.IsNullOrEmpty(label) || label.Length > MaxLabelLength) return null;
                if (options.Any(option => option.Id == optionId)) return null;
                var detail = String(item, "detail");
                if (detail is { Length: > MaxDetailLength }) detail = detail[..MaxDetailLength].TrimEnd() + "...";
                // Only the first recommended option counts, as in the library.
                var recommended = Bool(item, "recommended") && !recommendedSeen;
                recommendedSeen |= recommended;
                options.Add(new ChatQuestionOption(optionId!, label, string.IsNullOrEmpty(detail) ? null : detail, recommended));
            }
            return new ChatQuestion(id!, question, options, Bool(root, "allowOther"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsId(string? value)
        => !string.IsNullOrEmpty(value) && value.Length <= MaxIdLength && !value.Any(char.IsControl);

    private static string? String(JsonElement item, string key)
        => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;

    private static bool Bool(JsonElement item, string key)
        => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;

    private static string Tidy(string text)
        => ExtraBlankLines.Replace(text.Replace("\r\n", "\n", StringComparison.Ordinal), "\n\n").Trim();
}
