using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentStudio.MorningRound;

/// <summary>Why a round text is refused.</summary>
public static class RoundTextRefusals
{
    public const string UnsupportedVersion = "unsupported-version";
    /// <summary>An identifier is missing or carries a tag character.</summary>
    public const string InvalidId = "invalid-id";
    public const string MissingText = "missing-text";
    public const string TextTooLong = "text-too-long";
    /// <summary>Too many or too few details, questions, decision notes or spoken texts.</summary>
    public const string WrongCount = "wrong-count";
    /// <summary>The text contains <c>&lt;</c> or <c>&gt;</c>.</summary>
    public const string Markup = "markup";
    /// <summary>A digit that is neither a placeholder nor a date, time, version or card key of the facts.</summary>
    public const string TypedNumber = "typed-number";
    public const string MalformedPlaceholder = "malformed-placeholder";
    public const string UnknownFact = "unknown-fact";
    /// <summary>The placeholder names a card or another fact without a value.</summary>
    public const string FactWithoutValue = "fact-without-value";
    public const string UnknownMark = "unknown-mark";
    public const string MissingSource = "missing-source";
    public const string UnknownSource = "unknown-source";
    public const string SelfObjection = "self-objection";
    /// <summary>The objection names nobody who wrote a text in this round.</summary>
    public const string UnknownMember = "unknown-member";
}

/// <summary>One refusal: its code, the field as in the JSON of the text, and a sentence the session can act on.</summary>
public sealed record RoundTextRefusal(string Code, string Field, string Message);

/// <summary>The refusals of a text, and the facts it uses. A text without refusals may be stored.</summary>
public sealed record RoundTextCheck(IReadOnlyList<RoundTextRefusal> Refusals, IReadOnlyList<RoundFact> UsedFacts);

/// <summary>Checks a round text against the facts its session was given. Pure: no I/O, no clock.</summary>
public static class RoundTextValidator
{
    public const int GreetingLimit = 120;
    public const int BubbleLimit = 110;
    public const int SayLimit = 160;
    public const int DetailLimit = 240;
    public const int QuestionLimit = 160;
    public const int AnswerLimit = 400;
    public const int ConsequenceLimit = 240;
    public const int ObjectionLimit = 240;
    public const int ReportTitleLimit = 90;
    public const int ReportPartLimit = 500;
    public const int FirstSpokenLimit = 120;
    public const int SpokenLimit = 300;
    public const int MaxSpoken = 4;
    public const int MaxDetails = 4;
    public const int MinQuestions = 2;
    public const int MaxQuestions = 4;
    public const int MaxDecisionNotes = 10;

    public static RoundTextCheck Check(RoundTextV1 text, IReadOnlyList<RoundFact> facts) => new RoundTextPass(facts).Run(text);

    /// <summary>Checks an objection that is written after the texts; <paramref name="authors"/> are the members with a text.</summary>
    public static RoundTextCheck CheckObjection(RoundObjection objection, string instanceId, IReadOnlyList<string> authors,
        IReadOnlyList<RoundFact> facts) => new RoundTextPass(facts).RunObjection(objection, instanceId, authors);
}

/// <summary>One check of one text.</summary>
internal sealed partial class RoundTextPass
{
    private static readonly string[] DateFormats =
        ["yyyy-MM-dd", "d MMMM yyyy", "d MMMM", "d MMM yyyy", "d MMM", "MMMM d, yyyy", "MMMM d", "MMM d, yyyy", "MMM d"];

    private readonly List<RoundTextRefusal> _refusals = [];
    private readonly HashSet<RoundFact> _used = [];
    private readonly Dictionary<string, RoundFact> _facts;
    private readonly HashSet<(string Kind, string Ref)> _sources;
    /// <summary>What a member may write out, with the fact it comes from.</summary>
    private readonly Dictionary<string, RoundFact> _literals = new(StringComparer.Ordinal);
    private readonly Regex? _literalPattern;

    internal RoundTextPass(IReadOnlyList<RoundFact> facts)
    {
        _facts = facts.ToDictionary(fact => fact.Id, StringComparer.Ordinal);
        _sources = facts.Where(fact => RoundSourceKinds.IsKnown(fact.Kind)).Select(fact => (fact.Kind, fact.Ref)).ToHashSet();
        foreach (var fact in facts)
            foreach (var literal in Literals(fact))
                // A bare number stays a number, whatever the fact calls it.
                if (!literal.All(char.IsDigit)) _literals.TryAdd(literal, fact);
        if (_literals.Count == 0) return;
        // Whole tokens only: 3.2 is neither part of 13.2 nor of 3.25 or 3.2.1.
        _literalPattern = new Regex(@"(?<![\p{L}\p{N}-])(?<!\p{N}[.,:/])(?:"
            + string.Join('|', _literals.Keys.OrderByDescending(literal => literal.Length).Select(Regex.Escape))
            + @")(?![\p{L}\p{N}])(?![.,:/-]\p{N})", RegexOptions.CultureInvariant);
    }

    internal RoundTextCheck Run(RoundTextV1 text)
    {
        if (text.SchemaVersion != RoundTextV1.CurrentSchemaVersion)
            Refuse(RoundTextRefusals.UnsupportedVersion, "schemaVersion", $"The schema version is {RoundTextV1.CurrentSchemaVersion}.");
        Id("instanceId", text.InstanceId);
        Id("roleId", text.RoleId);
        Id("occurrenceKey", text.OccurrenceKey);

        Text("greeting", text.Greeting, RoundTextValidator.GreetingLimit);
        Text("bubble", text.Bubble, RoundTextValidator.BubbleLimit);
        Text("say", text.Say, RoundTextValidator.SayLimit);
        Marked("", text.Mark, text.Sources);
        Count("details", text.Details.Count, 0, RoundTextValidator.MaxDetails);
        for (var index = 0; index < text.Details.Count; index++)
            Text($"details[{index}]", text.Details[index], RoundTextValidator.DetailLimit);

        Count("questions", text.Questions.Count, RoundTextValidator.MinQuestions, RoundTextValidator.MaxQuestions);
        for (var index = 0; index < text.Questions.Count; index++)
        {
            var field = $"questions[{index}]";
            if (text.Questions[index] is not { } question) { Missing(field); continue; }
            Text(field + ".question", question.Question, RoundTextValidator.QuestionLimit);
            Text(field + ".answer", question.Answer, RoundTextValidator.AnswerLimit);
            Marked(field + ".", question.Mark, question.Sources);
        }

        Count("decisionNotes", text.DecisionNotes.Count, 0, RoundTextValidator.MaxDecisionNotes);
        for (var index = 0; index < text.DecisionNotes.Count; index++)
        {
            var field = $"decisionNotes[{index}]";
            if (text.DecisionNotes[index] is not { } note) { Missing(field); continue; }
            Id(field + ".subjectKey", note.SubjectKey);
            Id(field + ".optionId", note.OptionId);
            Text(field + ".consequence", note.Consequence, RoundTextValidator.ConsequenceLimit);
        }

        if (text.Objection is { } objection) Objection(objection, text.InstanceId);
        if (text.Report is { } report)
        {
            Text("report.title", report.Title, RoundTextValidator.ReportTitleLimit);
            if (report.Parts is not { } parts) Missing("report.parts");
            else
            {
                Text("report.parts.happened", parts.Happened, RoundTextValidator.ReportPartLimit);
                Text("report.parts.reason", parts.Reason, RoundTextValidator.ReportPartLimit);
                Text("report.parts.next", parts.Next, RoundTextValidator.ReportPartLimit);
                Text("report.parts.unknown", parts.Unknown, RoundTextValidator.ReportPartLimit);
            }
        }

        if (text.Spoken is { } spoken)
        {
            Count("spoken", spoken.Count, 1, RoundTextValidator.MaxSpoken);
            for (var index = 0; index < spoken.Count; index++)
                Text($"spoken[{index}]", spoken[index], index == 0 ? RoundTextValidator.FirstSpokenLimit : RoundTextValidator.SpokenLimit);
        }
        return Result();
    }

    internal RoundTextCheck RunObjection(RoundObjection objection, string instanceId, IReadOnlyList<string> authors)
    {
        Objection(objection, instanceId);
        if (objection.ToInstanceId != instanceId && !authors.Contains(objection.ToInstanceId, StringComparer.Ordinal))
            Refuse(RoundTextRefusals.UnknownMember, "objection.toInstanceId", "No member with this id wrote a text in this round.");
        return Result();
    }

    private RoundTextCheck Result() => new(_refusals, _used.OrderBy(fact => fact.Id, StringComparer.Ordinal).ToArray());

    private void Objection(RoundObjection objection, string instanceId)
    {
        Id("objection.toInstanceId", objection.ToInstanceId);
        if (objection.ToInstanceId == instanceId)
            Refuse(RoundTextRefusals.SelfObjection, "objection.toInstanceId", "A member does not object to its own text.");
        Text("objection.text", objection.Text, RoundTextValidator.ObjectionLimit);
        Sources("objection.sources", objection.Sources, required: true);
    }

    private void Text(string field, string? text, int limit)
    {
        if (string.IsNullOrWhiteSpace(text)) { Missing(field); return; }
        if (HasTagCharacter(text)) Refuse(RoundTextRefusals.Markup, field, "The text contains < or >.");

        // The limit counts what the person reads, so a placeholder counts as its value.
        var length = text.Length;
        // A letter stands in for the placeholder: a literal that touches it is not a whole token.
        var rest = Placeholder().Replace(text, match =>
        {
            length += Use(field, match.Groups[1].Value) - match.Length;
            return "x";
        });
        if (length > limit) Refuse(RoundTextRefusals.TextTooLong, field, $"The text has {length} characters; the limit is {limit}.");
        if (rest.AsSpan().ContainsAny('{', '}'))
            Refuse(RoundTextRefusals.MalformedPlaceholder, field, "A placeholder is written {f:<fact id>}.");

        if (_literalPattern is not null)
            rest = _literalPattern.Replace(rest, match =>
            {
                var fact = _literals[match.Value];
                if (fact.Kind != RoundSourceKinds.Card) _used.Add(fact);
                return " ";
            });
        if (rest.EnumerateRunes().Any(IsNumber))
            Refuse(RoundTextRefusals.TypedNumber, field,
                "A number is written as {f:<fact id>}. Only a date, time, version or card key of the facts is written out.");
    }

    /// <summary>Marks the fact as used and returns the length of its value.</summary>
    private int Use(string field, string id)
    {
        if (!_facts.TryGetValue(id, out var fact))
            Refuse(RoundTextRefusals.UnknownFact, field, $"The session has no fact '{id}'.");
        else if (fact.Kind == RoundSourceKinds.Card || string.IsNullOrWhiteSpace(fact.Value))
            Refuse(RoundTextRefusals.FactWithoutValue, field, $"The fact '{id}' has no value to show.");
        else
        {
            _used.Add(fact);
            return fact.Value.Length;
        }
        return 0;
    }

    private void Marked(string prefix, string? mark, IReadOnlyList<RoundSource> sources)
    {
        if (!RoundMarks.IsKnown(mark))
            Refuse(RoundTextRefusals.UnknownMark, prefix + "mark", "A mark is proven, derived or unknown.");
        Sources(prefix + "sources", sources, required: mark is RoundMarks.Proven or RoundMarks.Derived);
    }

    private void Sources(string field, IReadOnlyList<RoundSource> sources, bool required)
    {
        if (required && sources.Count == 0) Refuse(RoundTextRefusals.MissingSource, field, "The text needs at least one source.");
        for (var index = 0; index < sources.Count; index++)
            if (sources[index] is not { } source || !_sources.Contains((source.Kind, source.Ref)))
                Refuse(RoundTextRefusals.UnknownSource, $"{field}[{index}]", "The source is not among the facts of the session.");
    }

    private void Id(string field, string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || HasTagCharacter(id))
            Refuse(RoundTextRefusals.InvalidId, field, "The identifier is missing or contains < or >.");
    }

    private void Count(string field, int count, int min, int max)
    {
        if (count < min || count > max) Refuse(RoundTextRefusals.WrongCount, field, $"{count} entries; allowed are {min} to {max}.");
    }

    private void Missing(string field) => Refuse(RoundTextRefusals.MissingText, field, "The text is missing.");

    private void Refuse(string code, string field, string message) => _refusals.Add(new(code, field, message));

    private static IEnumerable<string> Literals(RoundFact fact) => fact switch
    {
        { Kind: RoundSourceKinds.Card } => [fact.Ref],
        { Form: RoundFactForms.Date } when DateOnly.TryParseExact(fact.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) => DateFormats.Select(format => date.ToString(format, CultureInfo.InvariantCulture)),
        { Form: RoundFactForms.Time } when TimeOnly.TryParseExact(fact.Value, "HH:mm", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var time) => [fact.Value, time.ToString("H:mm", CultureInfo.InvariantCulture)],
        { Form: RoundFactForms.Version } when !string.IsNullOrWhiteSpace(fact.Value) =>
            [fact.Value.TrimStart('v'), "v" + fact.Value.TrimStart('v')],
        _ => [],
    };

    private static bool HasTagCharacter(string text) => text.AsSpan().ContainsAny('<', '>');

    private static bool IsNumber(Rune rune) => Rune.GetUnicodeCategory(rune)
        is UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;

    [GeneratedRegex(@"\{f:([A-Za-z0-9][A-Za-z0-9._-]*)\}", RegexOptions.CultureInvariant)]
    internal static partial Regex Placeholder();
}
