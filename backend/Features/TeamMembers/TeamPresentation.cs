using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentStudio.TeamMembers;

/// <summary>
/// The one drawing style of a team (AGT-5549), <c>presentationStyle</c> in the team file.
/// Every presentation record keeps the fields it does not know, so a file written by a
/// later Studio version survives a round trip; the check reports them as a warning.
/// </summary>
internal sealed record TeamPresentationStyle(string Set,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TeamPeopleStyle? People = null)
{
    internal static readonly string[] Sets = ["flowers", "birds", "animals", "toys", "patterns", "people"];

    [JsonExtensionData] public Dictionary<string, JsonElement>? Unknown { get; init; }
}

/// <summary>Names and sliders (0 to 100) of the drawn people.</summary>
internal sealed record TeamPeopleStyle(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Family = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Palette = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Background = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Stroke = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Round = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Colour = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Contrast = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Detail = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Rough = null)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Unknown { get; init; }
}

/// <summary>
/// How one member looks and sounds (AGT-5549). It changes pictures and wording only;
/// rights, tools and facts never depend on it.
/// </summary>
internal sealed record TeamMemberPresentation(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Line = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TeamMemberTone? Tone = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Habit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Voice = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TeamMemberAnswerLength? AnswerLength = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Portrait = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Recipe = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TeamMemberSpeech? Speech = null)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Unknown { get; init; }
}

/// <summary>The tone sliders, 0 to 100 each. The model gets <see cref="TeamMemberPresentation.Voice"/>, not these.</summary>
internal sealed record TeamMemberTone(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Warmth = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Directness = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Scepticism = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Humour = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Length = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Formality = null)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Unknown { get; init; }
}

/// <summary>
/// Answer length per place, 1 (one line) to 4 (full). An empty round leaves the length to the round; an empty
/// report, as in every file written before AGT-5611, counts as <see cref="DefaultReport"/>.
/// </summary>
internal sealed record TeamMemberAnswerLength(int Chat, int Alert,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Round = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Report = null)
{
    internal const int DefaultReport = 4;

    [JsonExtensionData] public Dictionary<string, JsonElement>? Unknown { get; init; }
}

/// <summary>The spoken voice and its speed in the morning round. Studio stores the pitch and does not use it.</summary>
internal sealed record TeamMemberSpeech(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Voice = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? Rate = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? Pitch = null)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Unknown { get; init; }
}

/// <summary>The pure rules for the presentation fields of a team file.</summary>
internal static class TeamPresentationPolicy
{
    internal const int MaxStyleName = 40, MaxLine = 90, MaxHabit = 160, MaxVoice = 240, MaxSpeechVoice = 100, MaxRecipeBytes = 2048;

    /// <summary>The configuration key of the installation setting that lets Studio write these fields.</summary>
    internal const string WriteSetting = "TeamPresentation:Write";

    /// <summary>One line of 1 to <paramref name="limit"/> characters. A control character could break out of the line the text stands on, also in the member instructions.</summary>
    internal static bool IsLine(string value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(character => char.IsControl(character) || character is '\u2028' or '\u2029');

    /// <summary>Limits as errors, fields this version does not know as warnings.</summary>
    internal static IReadOnlyList<TeamDefinitionIssue> CheckLimits(TeamDefinition team)
    {
        var issues = new List<TeamDefinitionIssue>();
        if (team.PresentationStyle is { } style) CheckStyle(style, issues);
        foreach (var (member, settings) in Presentations(team)) CheckMember(member, settings, issues);
        return issues;
    }

    /// <summary>Portraits the team names that are not in the data repository.</summary>
    internal static IEnumerable<TeamDefinitionIssue> MissingPortraits(string workspaceId, TeamDefinition team,
        IReadOnlyDictionary<string, string> files) =>
        from entry in Presentations(team)
        let portrait = entry.Presentation.Portrait
        where portrait is not null && TeamPortrait.IsName(portrait) && !files.ContainsKey(TeamPortrait.PathFor(workspaceId, portrait))
        select new TeamDefinitionIssue("error", "portrait-not-stored",
            $"The portrait of team member '{entry.Member}' is not stored. Store the picture before you publish the team.", entry.Member);

    /// <summary>
    /// Whether <paramref name="draft"/> sets or changes a presentation field compared with the active team.
    /// A field that stays as it is, or is removed, adds nothing an older Studio version could fail on.
    /// </summary>
    internal static bool Adds(TeamDefinition? active, TeamDefinition draft) =>
        draft.PresentationStyle is not null && Text(draft.PresentationStyle) != Text(active?.PresentationStyle)
        || Presentations(draft).Any(entry => Text(entry.Presentation) != Text(Of(active, entry.Member)));

    /// <summary>Whether <paramref name="draft"/> also leaves the look of every member it lists as it is.</summary>
    internal static bool Keeps(TeamDefinition active, TeamDefinition draft) =>
        !Adds(active, draft) && Text(active.PresentationStyle) == Text(draft.PresentationStyle)
        && Presentations(active).Where(entry => draft.Members.Contains(entry.Member, StringComparer.Ordinal))
            .All(entry => Of(draft, entry.Member) is not null);

    private static TeamMemberPresentation? Of(TeamDefinition? team, string member) =>
        team?.MemberSettings?.GetValueOrDefault(member)?.Presentation;

    private static IEnumerable<(string Member, TeamMemberPresentation Presentation)> Presentations(TeamDefinition team) =>
        from entry in team.MemberSettings ?? new Dictionary<string, TeamMemberSettings>()
        where entry.Value?.Presentation is not null
        select (entry.Key, entry.Value.Presentation);

    private static string Text<T>(T value) => JsonSerializer.Serialize(value, TeamDefinition.Json);

    private static void CheckStyle(TeamPresentationStyle style, List<TeamDefinitionIssue> issues)
    {
        var check = new Check("presentation-style", "The presentation style", "presentationStyle", [], issues);
        if (!TeamPresentationStyle.Sets.Contains(style.Set, StringComparer.Ordinal))
            check.Refuse($"needs the set {string.Join(", ", TeamPresentationStyle.Sets[..^1])} or {TeamPresentationStyle.Sets[^1]}.");
        check.Unknown("", style.Unknown);
        if (style.People is not { } people) return;
        check.Text("people.family", people.Family, MaxStyleName);
        check.Text("people.palette", people.Palette, MaxStyleName);
        check.Text("people.background", people.Background, MaxStyleName);
        check.Slider("people.stroke", people.Stroke);
        check.Slider("people.round", people.Round);
        check.Slider("people.colour", people.Colour);
        check.Slider("people.contrast", people.Contrast);
        check.Slider("people.detail", people.Detail);
        check.Slider("people.rough", people.Rough);
        check.Unknown("people.", people.Unknown);
    }

    private static void CheckMember(string member, TeamMemberPresentation presentation, List<TeamDefinitionIssue> issues)
    {
        var check = new Check("member-presentation", $"The presentation of team member '{member}'",
            "presentation", [member], issues);
        check.Text("line", presentation.Line, MaxLine);
        check.Text("habit", presentation.Habit, MaxHabit);
        check.Text("voice", presentation.Voice, MaxVoice);
        check.Unknown("", presentation.Unknown);
        if (presentation.Portrait is { } portrait && !TeamPortrait.IsName(portrait))
            check.Refuse("needs the lowercase SHA-256 of the stored file as portrait.");
        if (presentation.Recipe is { } recipe && (recipe.ValueKind != JsonValueKind.Object
            || JsonSerializer.SerializeToUtf8Bytes(recipe, TeamDefinition.Json).Length > MaxRecipeBytes))
            check.Refuse($"needs a JSON object of at most {MaxRecipeBytes} bytes as recipe.");
        if (presentation.Tone is { } tone)
        {
            check.Slider("tone.warmth", tone.Warmth);
            check.Slider("tone.directness", tone.Directness);
            check.Slider("tone.scepticism", tone.Scepticism);
            check.Slider("tone.humour", tone.Humour);
            check.Slider("tone.length", tone.Length);
            check.Slider("tone.formality", tone.Formality);
            check.Unknown("tone.", tone.Unknown);
        }
        if (presentation.AnswerLength is { } length)
        {
            check.Range("answerLength.chat", length.Chat, 1, 4);
            check.Range("answerLength.alert", length.Alert, 1, 4);
            check.Range("answerLength.round", length.Round, 1, 4);
            check.Range("answerLength.report", length.Report, 1, 4);
            check.Unknown("answerLength.", length.Unknown);
        }
        if (presentation.Speech is { } speech)
        {
            check.Text("speech.voice", speech.Voice, MaxSpeechVoice);
            check.Range("speech.rate", speech.Rate, 0.5m, 2);
            check.Range("speech.pitch", speech.Pitch, 0.5m, 2);
            check.Unknown("speech.", speech.Unknown);
        }
    }

    private sealed record Check(string Code, string Subject, string Root, string[] Members, List<TeamDefinitionIssue> Issues)
    {
        internal void Refuse(string rule) => Issues.Add(new("error", Code, $"{Subject} {rule}", Members));

        internal void Text(string field, string? value, int limit)
        {
            if (value is not null && !IsLine(value, limit))
                Refuse($"needs one line of 1 to {limit} characters as {field}.");
        }

        internal void Slider(string field, int? value) => Range(field, value, 0, 100);

        internal void Range(string field, decimal? value, decimal from, decimal to)
        {
            if (value < from || value > to)
                Refuse(FormattableString.Invariant($"needs a value from {from} to {to} as {field}."));
        }

        internal void Unknown(string prefix, Dictionary<string, JsonElement>? fields)
        {
            foreach (var name in fields?.Keys ?? Enumerable.Empty<string>())
                Issues.Add(new("warning", "presentation-unknown-field",
                    $"{Subject} has the field '{Root}.{prefix}{name}', which this Studio version does not know. It is kept.", Members));
        }
    }
}

/// <summary>The places a member writes in, each with its own answer length.</summary>
public enum TeamMemberPlaceOfAnswer { Chat, Alert, Round, Report }

internal static class TeamMemberStyleNote
{
    internal const string Limits = "This note is about wording only. It changes no fact, number, right or mark.";

    /// <summary>The style text of a member and the answer length of the place; null when the member has neither.</summary>
    internal static string? For(TeamMemberPresentation? presentation, TeamMemberPlaceOfAnswer place)
    {
        var length = place switch
        {
            TeamMemberPlaceOfAnswer.Chat => presentation?.AnswerLength?.Chat,
            TeamMemberPlaceOfAnswer.Alert => presentation?.AnswerLength?.Alert,
            TeamMemberPlaceOfAnswer.Report => presentation?.AnswerLength is { } answer ? answer.Report ?? TeamMemberAnswerLength.DefaultReport : null,
            _ => presentation?.AnswerLength?.Round,
        };
        var size = length switch
        {
            1 => "Answer in one line.",
            2 => "Answer in two or three sentences.",
            3 => "Answer in a short text with the main reasons.",
            4 => "Answer in full.",
            _ => null,
        };
        if (presentation?.Voice is null && size is null) return null;
        var note = new StringBuilder("Wording:");
        if (presentation?.Voice is { } voice) note.Append(' ').Append(voice.Trim());
        if (size is not null) note.Append(' ').Append(size);
        return note.Append(' ').Append(Limits).ToString();
    }
}
