using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentStudio.Operator;
using AgentStudio.Review;
using AgentStudio.Tests.Architecture;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5490: the server's acceptance hint equals the accept policy of
/// <c>studio-op</c>. <c>tools/studio-op/test/accept-policy.test.mjs</c> runs the
/// same fixture file, so the two cannot drift apart unseen.
/// </summary>
[Trait("Category", "Guard")]
public sealed class AcceptanceHintPolicyTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly JsonArray Cases = JsonNode.Parse(File.ReadAllText(Path.Combine(CSharpSourceScanner.RepoRoot(),
        "tools", "studio-op", "test", "accept-policy-fixtures.json")))!["cases"]!.AsArray();

    public static TheoryData<string> Names() => new(Cases.Select(entry => entry!["name"]!.GetValue<string>()));

    [Theory]
    [MemberData(nameof(Names))]
    public void Hint_equals_the_accept_policy_of_studio_op(string name)
    {
        var (entry, card, hint) = Read(name);
        var actual = JsonSerializer.SerializeToNode(new
        {
            hint.Acceptable,
            Reasons = hint.Reasons.Select(reason => new { reason.Code, reason.Detail }),
            hint.Evidence,
        }, Json);

        Assert.True(JsonNode.DeepEquals(entry["expected"], actual), actual!.ToJsonString());
        Assert.All(hint.Reasons, reason =>
        {
            Assert.NotEmpty(reason.Facts);
            Assert.Equal(reason.Detail, string.Join(' ', reason.Facts.Select(fact => fact.Detail)));
        });
        Assert.Equal(card.State == TaskStates.HumanReview, hint.Reasons.All(reason => reason.Code != AcceptanceHintCodes.NotInHumanReview));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Row_says_in_one_sentence_why_the_card_waits(string name)
    {
        var (entry, card, hint) = Read(name);
        var row = OwnerAcceptancePolicy.Describe(card, new(hint, Integrated(), null), "PROJ-002");

        Assert.Equal((string?)entry["ownerSentence"], row?.Sentence);
        if (row is null) return;
        Assert.Equal(hint.Reasons.Select(reason => reason.Code), row.Codes);
        // Only a card with an open question cannot be selected.
        Assert.Equal(row.Sentence != OwnerAcceptancePolicy.OpenQuestion, row.Selectable);
        Assert.Null(row.LaterCheck);
    }

    [Fact]
    public void Fixtures_cover_every_reason_code()
        => Assert.Equal(
            [AcceptanceHintCodes.DecisionCard, AcceptanceHintCodes.DecisionOpen, AcceptanceHintCodes.EvidenceDisputed,
             AcceptanceHintCodes.EvidenceMissing, AcceptanceHintCodes.EvidenceRed, AcceptanceHintCodes.NotInHumanReview],
            Cases.SelectMany(entry => entry!["expected"]!["reasons"]!.AsArray())
                .Select(reason => reason!["code"]!.GetValue<string>()).Distinct().Order(StringComparer.Ordinal));

    /// <summary>A list skips the read of the docs-only class only where the class cannot change the answer.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void Evidence_class_is_needed_wherever_it_could_change_the_answer(string name)
    {
        var entry = Cases.Single(item => item!["name"]!.GetValue<string>() == name)!;
        var card = entry["card"].Deserialize<TaskInfo>(Json)!;
        var projection = entry["projection"].Deserialize<ReviewProjectionView>(Json);
        var without = AcceptanceHintPolicy.Evaluate(card, projection is null ? null : projection with { AcceptanceEvidence = null });
        var docsOnly = AcceptanceHintPolicy.Evaluate(card, projection is null ? null : projection with
        {
            AcceptanceEvidence = new(DocsOnlyAcceptancePolicy.EvidenceClass, true, "docs", projection.Attempts.FirstOrDefault()?.AttemptId, null),
        });

        var changes = !without.Reasons.Select(reason => reason.Detail).SequenceEqual(docsOnly.Reasons.Select(reason => reason.Detail));
        Assert.Equal(changes, AcceptanceHintPolicy.NeedsEvidenceClass(without));
    }

    [Theory]
    [InlineData(IntegrationStatuses.Pending)]
    [InlineData(IntegrationStatuses.MergedLocally)]
    [InlineData(IntegrationStatuses.NotApplicable)]
    [InlineData(null)]
    public void Card_without_an_integrated_delivery_is_not_in_the_group(string? status)
    {
        var (_, card, hint) = Read("product failure");
        var integration = status is null ? null : new TaskIntegrationStatus { Status = status };
        Assert.Null(OwnerAcceptancePolicy.Describe(card, new(hint, integration, null), "PROJ-002"));
    }

    [Fact]
    public void Card_that_waits_for_its_concept_review_keeps_its_own_group()
    {
        var (_, card, hint) = Read("build and tests not proven");
        var concept = JsonSerializer.Deserialize<ConceptReviewMarker>("{}", Json);
        Assert.Null(OwnerAcceptancePolicy.Describe(card with { ConceptReview = concept }, new(hint, Integrated(), null), "PROJ-002"));
    }

    // clock-independent: both times are record data; the policy compares them with each other only.
    [Theory]
    [InlineData("product failure", 1, true)]
    [InlineData("product failure", 0, false)]
    [InlineData("product failure", -1, false)]
    // A review without a recorded time cannot be older than the check.
    [InlineData("product failure", null, false)]
    [InlineData("no review attempt", null, true)]
    public void Green_full_check_counts_only_when_it_ended_after_the_review(string name, int? minutes, bool shown)
    {
        var reviewed = new DateTime(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);
        var check = new TaskFullCheck("t3 run", new string('b', 40), new DateTimeOffset(reviewed).AddMinutes(minutes ?? 0));
        var (_, card, hint) = Read(name);
        var row = OwnerAcceptancePolicy.Describe(card,
            new(hint, Integrated() with { FullCheck = check }, minutes is null ? null : reviewed), "PROJ-002")!;

        Assert.Equal(shown, row.LaterCheck is not null);
        if (!shown) return;
        Assert.Equal("A later full check with this change was green.", row.LaterCheck!.Sentence);
        Assert.Equal("/projects/PROJ-002/deploy?view=operations&afterMergeRun=t3%20run", row.LaterCheck.Href);
    }

    [Fact]
    public void Short_version_is_the_cards_own_text_and_never_repeats_the_title()
    {
        var (_, card, hint) = Read("product failure");
        string? Short(TaskInfo subject) => OwnerAcceptancePolicy.Describe(subject, new(hint, Integrated(), null), "PROJ-002")!.ShortVersion;
        card = card with { Title = "Restore path" };
        Assert.Null(Short(card));
        Assert.Equal("The restore works.", Short(card with { Summary = "The **restore** works." }));
        Assert.Equal("Restores take four minutes.", Short(card with { Summary = "Other.", ShortVersion = "Restores take four minutes." }));
    }

    private static TaskIntegrationStatus Integrated() => new() { Status = IntegrationStatuses.Integrated };

    private static (JsonNode Entry, TaskInfo Card, ReviewAcceptanceHint Hint) Read(string name)
    {
        var entry = Cases.Single(item => item!["name"]!.GetValue<string>() == name)!;
        var card = entry["card"].Deserialize<TaskInfo>(Json)!;
        return (entry, card, AcceptanceHintPolicy.Evaluate(card, entry["projection"].Deserialize<ReviewProjectionView>(Json)));
    }
}
