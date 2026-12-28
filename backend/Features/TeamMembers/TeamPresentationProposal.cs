using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentStudio.DecisionRecords;

namespace AgentStudio.TeamMembers;

/// <summary>One changed value of a member's own presentation, as the Owner reads it. Null means no value.</summary>
internal sealed record TeamPresentationValueChange(string Field, string Label, string? Before, string? After);

/// <summary>What the member last proposed for itself and how the Owner decided, for its next grounds.</summary>
internal sealed record TeamPresentationProposalGround(string Id, string Kind, string Status, DateTime AtUtc,
    JsonElement Change, string? Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? NoNewProposalBefore);

/// <summary>
/// The pure rules for a change a member proposes for its own line, tone, habit and answer length
/// (AGT-5580, Owner decision of 28 December 2026). The Owner decides every one of them.
/// </summary>
internal static partial class TeamPresentationProposal
{
    internal const string Kind = "member.presentation.set";
    internal const int MaxReason = 500;
    internal static readonly TimeSpan PauseAfterRejection = TimeSpan.FromDays(14);

    // The lengths the page "Look and voice" suggests for a member without any.
    private const int SuggestedChat = 3, SuggestedAlert = 2;

    // A field outside these records is refused, also inside tone and answerLength.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
    };

    private static readonly (string Field, string Label, string Low, string High, Func<TeamMemberTone, int?> Value)[] Sliders =
    [
        ("warmth", "Warmth", "cool", "warm", tone => tone.Warmth),
        ("directness", "Directness", "careful", "direct", tone => tone.Directness),
        ("scepticism", "Scepticism", "trusting", "sceptical", tone => tone.Scepticism),
        ("humour", "Humour", "serious", "dry humour", tone => tone.Humour),
        ("length", "Length", "brief", "detailed", tone => tone.Length),
        ("formality", "Formality", "casual", "formal", tone => tone.Formality),
    ];

    private static readonly string[] Lengths = ["One line", "Short", "Normal", "Full"];

    internal sealed record Request(string? Reason = null, string? Line = null, ToneRequest? Tone = null, string? Habit = null,
        LengthRequest? AnswerLength = null);

    internal sealed record ToneRequest(int? Warmth = null, int? Directness = null, int? Scepticism = null, int? Humour = null,
        int? Length = null, int? Formality = null);

    internal sealed record LengthRequest(int? Chat = null, int? Alert = null, int? Round = null);

    /// <summary>Reads the arguments of a proposal; throws <see cref="JsonException"/> on any field a member may not propose.</summary>
    internal static Request Parse(JsonElement args) =>
        args.Deserialize<Request>(Json) ?? throw new JsonException("Name the values to change.");

    /// <summary>
    /// The presentation with the proposed values. A field the proposal leaves out stays as it is, and so does
    /// every field a member cannot propose. The style text follows a change of tone or habit.
    /// </summary>
    internal static TeamMemberPresentation Apply(TeamMemberPresentation current, Request request)
    {
        var tone = request.Tone is { } asked && asked != new ToneRequest()
            ? (current.Tone ?? new()) with
            {
                Warmth = asked.Warmth ?? current.Tone?.Warmth,
                Directness = asked.Directness ?? current.Tone?.Directness,
                Scepticism = asked.Scepticism ?? current.Tone?.Scepticism,
                Humour = asked.Humour ?? current.Tone?.Humour,
                Length = asked.Length ?? current.Tone?.Length,
                Formality = asked.Formality ?? current.Tone?.Formality,
            }
            : current.Tone;
        var length = request.AnswerLength is { } places && places != new LengthRequest()
            ? (current.AnswerLength ?? new(SuggestedChat, SuggestedAlert)) with
            {
                Chat = places.Chat ?? current.AnswerLength?.Chat ?? SuggestedChat,
                Alert = places.Alert ?? current.AnswerLength?.Alert ?? SuggestedAlert,
                Round = places.Round ?? current.AnswerLength?.Round,
            }
            : current.AnswerLength;
        var next = current with
        {
            Line = request.Line?.Trim() ?? current.Line,
            Tone = tone,
            Habit = request.Habit?.Trim() ?? current.Habit,
            AnswerLength = length,
        };
        var restyled = next.Habit != current.Habit || Sliders.Any(slider => Slider(next, slider.Value) != Slider(current, slider.Value));
        return restyled ? next with { Voice = StyleText(next.Tone, next.Habit) is { Length: > 0 } text ? text : null } : next;
    }

    /// <summary>The values that differ, in the order of the page "Look and voice"; the style text comes last.</summary>
    internal static IReadOnlyList<TeamPresentationValueChange> Changes(TeamMemberPresentation before, TeamMemberPresentation after)
    {
        var rows = new List<TeamPresentationValueChange> { new("line", "Line", before.Line, after.Line) };
        rows.AddRange(Sliders.Select(slider => new TeamPresentationValueChange("tone." + slider.Field, slider.Label,
            Describe(Slider(before, slider.Value), slider.Low, slider.High),
            Describe(Slider(after, slider.Value), slider.Low, slider.High))));
        rows.Add(new("habit", "Habit", before.Habit, after.Habit));
        rows.Add(new("answerLength.chat", "Answers in the chat", Length(before.AnswerLength?.Chat), Length(after.AnswerLength?.Chat)));
        rows.Add(new("answerLength.alert", "Alerts", Length(before.AnswerLength?.Alert), Length(after.AnswerLength?.Alert)));
        rows.Add(new("answerLength.round", "Morning round", Length(before.AnswerLength?.Round), Length(after.AnswerLength?.Round)));
        rows.Add(new("voice", "Style text", before.Voice, after.Voice));
        return rows.Where(row => row.Before != row.After).ToArray();
    }

    /// <summary>
    /// "Tone: &lt;words&gt;. Habit: &lt;habit&gt;." without the parts that are empty. The same rule as
    /// <c>presentationStyleText</c> of the page; both run the cases in <c>testdata/presentation-style-text.json</c>.
    /// </summary>
    internal static string StyleText(TeamMemberTone? tone, string? habit)
    {
        var words = Sliders.Select(slider => Word(tone is null ? null : slider.Value(tone), slider.Low, slider.High))
            .OfType<string>().ToArray();
        var sentence = End().Replace(Blank().Replace(habit ?? "", " ").Trim(), "");
        string[] parts =
        [
            words.Length > 0 ? $"Tone: {string.Join(", ", words)}." : "",
            sentence.Length > 0 ? $"Habit: {sentence}{(sentence[^1] is '!' or '?' ? "" : ".")}" : "",
        ];
        return string.Join(' ', parts.Where(part => part.Length > 0));
    }

    /// <summary>One open proposal per member, and none for 14 days after a rejection.</summary>
    internal static bool MayPropose(IEnumerable<StudioDecisionRecord> ofMember, DateTime now) =>
        ofMember.All(record => record.Status != StudioDecisionStatuses.Open && !(PauseEnd(record) > now));

    internal static TeamPresentationProposalGround Ground(StudioDecisionRecord record)
    {
        var first = record.Timeline[0];
        var last = record.EffectiveStep;
        var status = record.Status == StudioDecisionStatuses.Open ? "open" : record.Choice switch
        {
            "approve" => "approved",
            "reject" => "rejected",
            _ => "not-applied",
        };
        return new(record.Id, Kind, status, last.AtUtc, first.ChatProposal!.Args, first.Reasons,
            ReferenceEquals(first, last) ? null : last.Reasons, PauseEnd(record));
    }

    private static DateTime? PauseEnd(StudioDecisionRecord record) =>
        record.Status != StudioDecisionStatuses.Open && record.Choice == "reject" ? record.EffectiveStep.AtUtc + PauseAfterRejection : null;

    private static int? Slider(TeamMemberPresentation presentation, Func<TeamMemberTone, int?> value) =>
        presentation.Tone is { } tone ? value(tone) : null;

    private static string? Word(int? value, string low, string high) => value switch { <= 34 => low, >= 66 => high, _ => null };

    private static string? Describe(int? value, string low, string high) =>
        value is not { } number ? null
            : number.ToString(CultureInfo.InvariantCulture) + (Word(number, low, high) is { } word ? $" ({word})" : "");

    private static string? Length(int? value) => value is >= 1 and <= 4 ? Lengths[value.Value - 1] : value?.ToString(CultureInfo.InvariantCulture);

    // \uFEFF counts as a blank in the browser and not in .NET.
    [GeneratedRegex(@"[\s\p{Cc}\uFEFF]+")] private static partial Regex Blank();

    [GeneratedRegex(@"[\s.]+$")] private static partial Regex End();
}
