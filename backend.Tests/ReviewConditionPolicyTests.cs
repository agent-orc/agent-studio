using System.Text.Json;
using AgentStudio.Review;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5870: the list of acceptance conditions in the answer of the requirement-fit aspect, and its check.</summary>
public sealed class ReviewConditionPolicyTests
{
    private static readonly string[] Texts = ["Every member shows its look.", "The page stays short."];
    private const string Prompt = "Start the line with " + ReviewConditionPolicy.LinePrefix;

    private static readonly ReviewVerdictDto Verdict = new(ReviewConditionPolicy.Aspect, "pass", "RemoteAspectVerdict", "Done.");

    private const string Reply = """
        I checked both.
        REVIEW_CONDITION {"number":2,"state":"partly","proof":"Only the wide page is shown.","kind":"none","reference":"none"}
        REVIEW_CONDITION {"number":1,"state":"Proven","proof":"The test reads every look.","kind":"test","reference":"a/LookTests.cs::Shows_each_look"}
        [[ASPECT_VERDICT: status=pass; summary=Done]]
        """;

    private static ReviewVerdictDto Read(string reply = Reply, string? prompt = Prompt) => ReviewConditionPolicy.ReadReply(Verdict, reply, prompt);

    [Fact]
    public void A_valid_list_keeps_the_answers_in_the_order_of_the_brief()
    {
        var asked = new List<string>();
        var items = ReviewConditionPolicy.Check(Read(), Texts, answer => { asked.Add(answer.Reference!); return null; }).Conditions!;

        Assert.Equal([(1, "proven", Texts[0], "test"), (2, "partly", Texts[1], null)],
            items.Select(item => (item.Number, item.State, item.Text!, item.Kind)));
        Assert.All(items, item => Assert.Null(item.Reason));
        Assert.Equal(["a/LookTests.cs::Shows_each_look"], asked);
    }

    [Fact]
    public void A_list_with_another_number_of_entries_makes_every_condition_open()
    {
        foreach (var (texts, answered) in new[] { (Texts.Append("A third one.").ToArray(), "2 conditions"), (Texts[..1], "2 conditions") })
        {
            var items = ReviewConditionPolicy.Check(Read(), texts, _ => null).Conditions!;
            Assert.Equal(texts, items.Select(item => item.Text));
            Assert.All(items, item => Assert.Equal(("open", $"The review answered {answered}, but the brief has {texts.Length}."), (item.State, item.Reason)));
        }
        Assert.All(ReviewConditionPolicy.Check(Read("No list."), Texts, _ => null).Conditions!, item => Assert.Equal("open", item.State));
    }

    [Theory]
    [InlineData("""{"number":1,"state":"proven","kind":"test","reference":"a::b"}""", "The review named no proof.")]
    [InlineData("""{"number":1,"state":"proven","proof":"It works."}""", "The review named no proof.")]
    [InlineData("""{"number":1,"state":"proven","proof":"none","kind":"none","reference":"none"}""", "The review named no proof.")]
    [InlineData("""{"number":1,"state":"fine","proof":"x","kind":"file","reference":"a"}""", "The review gave no known state.")]
    [InlineData("""{"number":1,"proof":"x","kind":"file","reference":"a"}""", "The review gave no known state.")]
    [InlineData("""{"number":1,"state":"proven","proof":"x","kind":"file","reference":"gone"}""", "gone")]
    [InlineData("""{"number":1,"state":"partly","proof":"x","kind":"file","reference":"gone"}""", "gone")]
    public void An_entry_without_a_proof_that_exists_is_open_with_the_reason(string line, string reason)
    {
        var item = Assert.Single(ReviewConditionPolicy.Check(Read("REVIEW_CONDITION " + line), Texts[..1],
            answer => answer.Reference == "gone" ? "gone" : null).Conditions!);

        Assert.Equal(("open", reason), (item.State, item.Reason));
    }

    [Fact]
    public void A_long_proof_is_cut_and_a_repeated_line_corrects_the_first()
    {
        var reply = "REVIEW_CONDITION {\"number\":1,\"state\":\"open\"}\nREVIEW_CONDITION {\"number\":1,\"state\":\"proven\",\"proof\":\""
            + new string('a', 200) + "\",\"kind\":\"file\",\"reference\":\"a\"}";
        var item = Assert.Single(ReviewConditionPolicy.Check(Read(reply), Texts[..1], _ => null).Conditions!);

        Assert.Equal(("proven", ReviewConditionPolicy.ProofLimit), (item.State, item.Proof!.Length));
    }

    [Fact]
    public void A_review_without_the_list_stays_without_it()
    {
        var older = Read("No list.", "An older prompt.");

        Assert.Same(Verdict, older);
        Assert.Same(older, ReviewConditionPolicy.Check(older, Texts, _ => throw new InvalidOperationException("no lookup")));
        Assert.DoesNotContain("conditions", JsonSerializer.Serialize(older, JsonSerializerOptions.Web));
        var other = Verdict with { Aspect = "code-quality" };
        Assert.Same(other, ReviewConditionPolicy.ReadReply(other, Reply, Prompt));
    }

    [Fact]
    public void Carried_answers_keep_their_reason_and_lose_a_proof_that_is_gone()
    {
        var first = ReviewConditionPolicy.Check(Read(), Texts, _ => null) with { CarriedOverFrom = "rev_1" };

        Assert.Equal(first.Conditions, ReviewConditionPolicy.Check(first, Texts, _ => null).Conditions);
        Assert.Equal("gone", ReviewConditionPolicy.Check(first, Texts, _ => "gone").Conditions![0].Reason);
        Assert.Null(ReviewConditionPolicy.Check(first, ["Another brief.", Texts[1]], _ => null).Conditions);
    }

    /// <summary>The lookup in <c>results/</c>, in the status report and, without a repository, in the commit.</summary>
    [Theory]
    [InlineData("picture", "results/page.png", null)]
    [InlineData("file", "results/page.png", null)]
    [InlineData("picture", "results/gone.png", "The proof could not be looked up: the reviewed commit is unknown.")]
    [InlineData("picture", "results/../prompt.md", "The named proof is not a picture.")]
    [InlineData("file", "results/../prompt.md", "The proof could not be looked up: the reviewed commit is unknown.")]
    [InlineData("command", "dotnet test", null)]
    [InlineData("command", "npm run lint", "The named command is not among the commands that ran.")]
    [InlineData("test", "LookTests.cs", "The review named no test file.")]
    [InlineData("opinion", "mine", "The review gave no known kind of proof.")]
    public void A_proof_is_looked_up_by_its_kind(string kind, string reference, string? reason)
    {
        using var folder = new AgentStudio.TestSupport.TempWorkspace("conditions");
        Directory.CreateDirectory(folder.Combine("results"));
        File.WriteAllText(folder.Combine("prompt.md"), "# Look\n\n## Acceptance\n\n- Every member shows its look.\n");
        File.WriteAllText(folder.Combine("results/page.png"), "picture");
        File.WriteAllText(folder.Combine("results/status.md"), "I ran `dotnet test` and it passed.");
        var inputs = new AspectRunInputs("project", "card", "Look", folder.Path, "", "", "", "");

        var answer = Verdict with { Conditions = [new(1, "proven", "It is there.", kind, reference)] };
        var item = Assert.Single(ReviewConditionCheck.Apply(answer, inputs).Conditions!);

        Assert.Equal((reason is null ? "proven" : "open", reason), (item.State, item.Reason));
        Assert.Equal("1. Every member shows its look.", ReviewConditionCheck.Numbered(inputs));
    }

    private static CardReviewVerdicts Round(int number, string commit, ReviewVerdictDto? verdict)
        => new(number, "rev_" + number, DateTimeOffset.UnixEpoch.AddHours(number), commit, "Pass", null, null, verdict is null ? [] : [verdict]);

    [Fact]
    public void A_round_that_skipped_the_aspect_keeps_the_answers_for_the_same_brief_and_delivery()
    {
        var answered = ReviewConditionPolicy.Check(Read(), Texts, _ => null);

        Assert.Equal(1, CardConditionStore.Answer([Round(1, "a", answered), Round(2, "a", null)], Texts)!.Value.Round.Number);
        Assert.Null(CardConditionStore.Answer([Round(1, "a", answered), Round(2, "b", null)], Texts));
        Assert.Null(CardConditionStore.Answer([Round(1, "a", answered)], ["Another brief."]));
        Assert.Null(CardConditionStore.Answer([Round(1, "a", answered), Round(2, "a", Verdict)], Texts));
        Assert.Null(CardConditionStore.Answer([], Texts));
    }
}
