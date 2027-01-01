using System.Text.Json.Serialization;

namespace AgentStudio.Runner;

/// <summary>
/// A structured question the model asked in a fenced <c>studio-question</c>
/// block (CH-9). It is stored on the reply turn and rendered as the
/// coding-agent-chat <c>question.options</c> block: 2 to 6 option buttons,
/// at most one recommended, and a free-text Other field when
/// <see cref="AllowOther"/> is set.
/// </summary>
public sealed record ChatQuestion(
    string Id,
    string Question,
    IReadOnlyList<ChatQuestionOption> Options,
    bool AllowOther);

/// <summary>One answer button of a <see cref="ChatQuestion"/>.</summary>
public sealed record ChatQuestionOption(
    string Id,
    string Label,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail,
    bool Recommended);

/// <summary>
/// The person's answer to a <see cref="ChatQuestion"/>, sent with the next
/// user message and stored on that user turn: either an option id or the
/// free text of the Other field.
/// </summary>
public sealed record ChatQuestionAnswer(
    string QuestionId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OptionId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text);
