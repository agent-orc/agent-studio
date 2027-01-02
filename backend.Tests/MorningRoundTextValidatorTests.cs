using AgentStudio.MorningRound;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the validator has no clock; the dates are facts and text of the session.
/// <summary>AGT-5543: every refusal of a round text, and what a member may write.</summary>
public sealed class MorningRoundTextValidatorTests
{
    private static readonly RoundSource Report = new(RoundSourceKinds.Report, "report-7");

    internal static readonly RoundFact[] Facts =
    [
        new("bugs.open", RoundSourceKinds.Figure, "bugs", "12", RoundFactForms.Number),
        new("deploy.day", RoundSourceKinds.Deploy, "deploy-83", "2026-11-02", RoundFactForms.Date),
        new("deploy.time", RoundSourceKinds.Deploy, "deploy-83", "07:12", RoundFactForms.Time),
        new("deploy.version", RoundSourceKinds.Deploy, "deploy-83", "3.2", RoundFactForms.Version),
        new("build.version", RoundSourceKinds.Deploy, "deploy-84", "42", RoundFactForms.Version),
        new("report.last", RoundSourceKinds.Report, "report-7", "", RoundFactForms.Text),
        new("card.export", RoundSourceKinds.Card, "AGT-12", "", RoundFactForms.Text),
    ];

    internal static RoundTextV1 Valid() => new()
    {
        InstanceId = "quality-lead-agt", RoleId = "quality-lead", Date = new DateOnly(2026, 12, 28), OccurrenceKey = "round-1",
        Greeting = "Good morning.", Bubble = "The backups are not proven.",
        Say = "{f:bugs.open} bugs are open.", Mark = RoundMarks.Proven, Sources = [new(RoundSourceKinds.Figure, "bugs")],
        Details = ["AGT-12 waits for a decision."],
        Questions =
        [
            new("Which bug is the worst?", "The export in AGT-12.", RoundMarks.Derived) { Sources = [new(RoundSourceKinds.Card, "AGT-12")] },
            new("Does the quality drop?", "I do not know.", RoundMarks.Unknown),
        ],
        DecisionNotes = [new("DR-2041", "B", "The export stays out.")],
        Objection = new("release-manager-agt", "The restore has no proof.") { Sources = [Report] },
    };

    [Fact]
    public void A_valid_text_passes_and_names_the_facts_it_uses()
    {
        var check = RoundTextValidator.Check(Valid() with { Details = ["AGT-12 went live with 3.2 on 2 November."] }, Facts);
        Assert.Empty(check.Refusals);
        // Card facts are read live, so the round keeps none of them.
        Assert.Equal(["bugs.open", "deploy.day", "deploy.version"], check.UsedFacts.Select(fact => fact.Id));
        Assert.Equal("12", check.UsedFacts[0].Value);
    }

    private static readonly RoundReport Written = new("The export is late", new("AGT-12 failed.", "The host was full.", "I repeat it.", "I do not know the size."));

    [Fact]
    public void A_text_may_carry_a_report_and_spoken_texts()
    {
        // AGT-5544: both are optional, so a text without them stays valid.
        Assert.Null(Valid().Report);
        Assert.Null(Valid().Spoken);
        var full = Valid() with { Report = Written with { Title = new('a', 90) }, Spoken = [new('a', 120), new('a', 300), "{f:deploy.version} is live.", "Good."] };
        var check = RoundTextValidator.Check(full, Facts);
        Assert.Empty(check.Refusals);
        Assert.Contains("deploy.version", check.UsedFacts.Select(fact => fact.Id));
    }

    public static TheoryData<string, string, RoundTextV1> Refused()
    {
        var question = Valid().Questions[0];
        RoundTextV1 First(RoundQuestion changed) => Valid() with { Questions = [changed, question] };
        return new()
        {
            { RoundTextRefusals.UnsupportedVersion, "schemaVersion", Valid() with { SchemaVersion = 2 } },
            { RoundTextRefusals.InvalidId, "instanceId", Valid() with { InstanceId = "" } },
            { RoundTextRefusals.InvalidId, "roleId", Valid() with { RoleId = " " } },
            { RoundTextRefusals.InvalidId, "occurrenceKey", Valid() with { OccurrenceKey = null! } },
            { RoundTextRefusals.InvalidId, "decisionNotes[0].optionId", Valid() with { DecisionNotes = [new("DR-2041", "<b>", "It stays.")] } },
            { RoundTextRefusals.MissingText, "greeting", Valid() with { Greeting = null! } },
            { RoundTextRefusals.MissingText, "details[0]", Valid() with { Details = [null!] } },
            { RoundTextRefusals.MissingText, "questions[0]", First(null!) },
            { RoundTextRefusals.MissingText, "decisionNotes[0]", Valid() with { DecisionNotes = [null!] } },
            { RoundTextRefusals.TextTooLong, "greeting", Valid() with { Greeting = new('a', 121) } },
            { RoundTextRefusals.TextTooLong, "bubble", Valid() with { Bubble = new('a', 111) } },
            { RoundTextRefusals.TextTooLong, "say", Valid() with { Say = new('a', 161) } },
            { RoundTextRefusals.TextTooLong, "details[0]", Valid() with { Details = [new('a', 241)] } },
            { RoundTextRefusals.TextTooLong, "questions[0].question", First(question with { Question = new('a', 161) }) },
            { RoundTextRefusals.TextTooLong, "questions[0].answer", First(question with { Answer = new('a', 401) }) },
            { RoundTextRefusals.TextTooLong, "decisionNotes[0].consequence", Valid() with { DecisionNotes = [new("a", "b", new('a', 241))] } },
            { RoundTextRefusals.TextTooLong, "report.title", Valid() with { Report = Written with { Title = new('a', 91) } } },
            { RoundTextRefusals.TextTooLong, "report.parts.unknown", Valid() with { Report = Written with { Parts = Written.Parts with { Unknown = new('a', 501) } } } },
            { RoundTextRefusals.TypedNumber, "report.parts.reason", Valid() with { Report = Written with { Parts = Written.Parts with { Reason = "It took 3 hours." } } } },
            { RoundTextRefusals.MissingText, "report.parts", Valid() with { Report = Written with { Parts = null! } } },
            { RoundTextRefusals.TextTooLong, "spoken[0]", Valid() with { Spoken = [new('a', 121)] } },
            { RoundTextRefusals.TextTooLong, "spoken[1]", Valid() with { Spoken = ["Good.", new('a', 301)] } },
            { RoundTextRefusals.WrongCount, "spoken", Valid() with { Spoken = [] } },
            { RoundTextRefusals.WrongCount, "spoken", Valid() with { Spoken = ["a", "b", "c", "d", "e"] } },
            { RoundTextRefusals.TextTooLong, "objection.text", Valid() with { Objection = new("other", new('a', 241)) { Sources = [Report] } } },
            { RoundTextRefusals.WrongCount, "details", Valid() with { Details = ["a", "b", "c", "d", "e"] } },
            { RoundTextRefusals.WrongCount, "questions", Valid() with { Questions = [question] } },
            { RoundTextRefusals.WrongCount, "questions", Valid() with { Questions = [question, question, question, question, question] } },
            { RoundTextRefusals.WrongCount, "decisionNotes",
                Valid() with { DecisionNotes = Enumerable.Repeat(new RoundDecisionNote("a", "b", "c"), 11).ToArray() } },
            { RoundTextRefusals.Markup, "say", Valid() with { Say = "This is <b>bold." } },
            { RoundTextRefusals.Markup, "bubble", Valid() with { Bubble = "More > less." } },
            { RoundTextRefusals.TypedNumber, "say", Valid() with { Say = "There are 12 open bugs." } },
            { RoundTextRefusals.MalformedPlaceholder, "say", Valid() with { Say = "{f:} bugs are open." } },
            { RoundTextRefusals.UnknownFact, "say", Valid() with { Say = "{f:bugs.closed} bugs are closed." } },
            { RoundTextRefusals.FactWithoutValue, "say", Valid() with { Say = "{f:card.export} waits." } },
            { RoundTextRefusals.FactWithoutValue, "bubble", Valid() with { Bubble = "{f:report.last} says so." } },
            { RoundTextRefusals.UnknownMark, "mark", Valid() with { Mark = "sure" } },
            { RoundTextRefusals.UnknownMark, "questions[0].mark", First(question with { Mark = null! }) },
            { RoundTextRefusals.MissingSource, "sources", Valid() with { Sources = [] } },
            { RoundTextRefusals.MissingSource, "sources", Valid() with { Mark = RoundMarks.Derived, Sources = null! } },
            { RoundTextRefusals.MissingSource, "questions[0].sources", First(question with { Sources = [] }) },
            { RoundTextRefusals.MissingSource, "objection.sources", Valid() with { Objection = new("other", "No proof.") } },
            { RoundTextRefusals.UnknownSource, "sources[0]", Valid() with { Sources = [new(RoundSourceKinds.Card, "AGT-13")] } },
            { RoundTextRefusals.UnknownSource, "sources[0]", Valid() with { Sources = [new(RoundSourceKinds.Goal, "AGT-12")] } },
            { RoundTextRefusals.UnknownSource, "sources[0]", Valid() with { Sources = [null!] } },
            { RoundTextRefusals.UnknownSource, "questions[1].sources[0]", Valid() with { Questions =
                [question, Valid().Questions[1] with { Sources = [new(RoundSourceKinds.Report, "report-8")] }] } },
            { RoundTextRefusals.SelfObjection, "objection.toInstanceId",
                Valid() with { Objection = new("quality-lead-agt", "No proof.") { Sources = [Report] } } },
        };
    }

    [Theory]
    [MemberData(nameof(Refused), DisableDiscoveryEnumeration = true)]
    public void A_refused_text_names_the_code_and_the_field(string code, string field, RoundTextV1 text)
    {
        var refusal = Assert.Single(RoundTextValidator.Check(text, Facts).Refusals);
        Assert.Equal((code, field), (refusal.Code, refusal.Field));
    }

    [Fact]
    public void Every_refusal_code_has_a_case()
    {
        var codes = typeof(RoundTextRefusals).GetFields().Select(field => (string)field.GetRawConstantValue()!);
        Assert.Empty(codes.Except(Refused().Select(row => (string)row[0])).Except([RoundTextRefusals.UnknownMember]));
    }

    [Fact]
    public void An_objection_names_another_author_and_a_source()
    {
        string[] Refusals(string to, params RoundSource[] sources) => [.. RoundTextValidator.CheckObjection(
            new(to, "{f:bugs.open} bugs are missing.") { Sources = sources }, "me", ["me", "other"], Facts).Refusals.Select(refusal => refusal.Code)];
        Assert.Empty(Refusals("other", Report));
        Assert.Equal([RoundTextRefusals.MissingSource], Refusals("other"));
        Assert.Equal([RoundTextRefusals.UnknownSource], Refusals("other", new RoundSource(RoundSourceKinds.Goal, "AGT-G9")));
        Assert.Equal([RoundTextRefusals.SelfObjection], Refusals("me", Report));
        Assert.Equal([RoundTextRefusals.UnknownMember], Refusals("nobody", Report));
    }

    [Theory]
    [InlineData("On 2026-11-02 at 07:12.")]
    [InlineData("On 2 November 2026 at 7:12, with v3.2.")]
    [InlineData("November 2, 2026: version 3.2.")]
    [InlineData("AGT-12, 2 Nov")]
    [InlineData("Build v42 is live.")]
    public void Dates_times_versions_and_card_keys_of_the_facts_are_written_out(string say) => Assert.Empty(Check(say));

    [Theory]
    [InlineData("On 3 November.")]
    [InlineData("On 12 November.")]
    [InlineData("On 2 November 2025.")]
    [InlineData("At 07:13.")]
    [InlineData("At 07:12:30.")]
    [InlineData("Version 13.2 is live.")]
    [InlineData("Version 3.2.1 is live.")]
    [InlineData("Version 3.25 is live.")]
    [InlineData("AGT-123 waits.")]
    [InlineData("AGT-13 waits.")]
    [InlineData("There are 42 builds.")]
    [InlineData("It is ½ done.")]
    [InlineData("It is x² now.")]
    [InlineData("There are ٣ bugs.")]
    [InlineData("{f:bugs.open}.5 bugs.")]
    [InlineData("{f:bugs.open}07:12 bugs.")]
    public void Any_other_digit_is_refused(string say) => Assert.Equal([RoundTextRefusals.TypedNumber], Check(say));

    [Fact]
    public void The_limit_counts_the_value_of_a_placeholder()
    {
        Assert.Empty(Check("{f:bugs.open}" + new string('a', RoundTextValidator.SayLimit - 2)));
        Assert.Equal([RoundTextRefusals.TextTooLong], Check("{f:bugs.open}" + new string('a', RoundTextValidator.SayLimit - 1)));
    }

    private static string[] Check(string say) =>
        [.. RoundTextValidator.Check(Valid() with { Say = say }, Facts).Refusals.Select(refusal => refusal.Code)];
}
