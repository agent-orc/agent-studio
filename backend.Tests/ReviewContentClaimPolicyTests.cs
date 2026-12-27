using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ReviewContentClaimPolicyTests
{
    private const string Path = "docs/system/contracts/usage.md";
    private static readonly string[] Keys = Enumerable.Range(1, 16).Select(number => $"usage.key{number:00}").ToArray();
    private static readonly string Brief = "Document these keys:\n" + string.Join("\n", Keys.Select(key => $"- `{key}`"));

    [Fact]
    public void Sixteen_keys_in_the_named_file_refute_the_block_and_the_review_passes()
    {
        var claim = Block(Keys);
        var report = ReviewContentClaimPolicy.CheckReport(
            Report(claim, new("tests-and-evidence", "pass", "RemoteAspectVerdict", "Checked.")),
            Brief, (_, _) => new("# Usage\n\n" + string.Join("\n", Keys.Select(key => $"| **{key}** | text |"))));

        Assert.Equal(ReviewOutcomeKinds.Pass, report.Outcome);
        Assert.Equal(ReviewContentClaimPolicy.BlockRefuted, report.FailureClassification);
        var verdict = report.Verdicts[0];
        Assert.Equal("concerns", verdict.Status);
        Assert.Equal(ReviewContentClaimPolicy.BlockRefuted, verdict.Classification);
        Assert.Contains(claim.Summary, verdict.Summary);
        Assert.All(Keys, key => Assert.Contains($"\"{key}\" is in {Path} at line", verdict.Summary));
        Assert.Contains($"\"{Keys[0]}\" is in {Path} at line 3.", verdict.Summary);
    }

    [Fact]
    public void Refuted_block_does_not_hide_another_block()
    {
        var other = new ReviewVerdictDto("tests-and-evidence", "block", "RemoteAspectVerdict", "The test fails.",
            "backend.Tests/A.cs:1", "A passing test");

        var report = ReviewContentClaimPolicy.CheckReport(
            Report(Block(Keys[0]), other), Brief, (_, _) => new(Keys[0]));

        Assert.Equal(ReviewOutcomeKinds.ProductFailure, report.Outcome);
        Assert.Equal("concerns", report.Verdicts[0].Status);
        Assert.Same(other, report.Verdicts[1]);
    }

    [Fact]
    public void One_missing_item_of_three_stays_a_block_that_names_only_this_item()
    {
        var report = ReviewContentClaimPolicy.CheckReport(
            Report(Block(Keys[0], Keys[1], Keys[2])), Brief, (_, _) => new($"{Keys[0]}\n{Keys[2]}"));

        Assert.Equal(ReviewOutcomeKinds.ProductFailure, report.Outcome);
        var verdict = Assert.Single(report.Verdicts);
        Assert.Equal("block", verdict.Status);
        Assert.Equal([Keys[1]], verdict.Expected);
        Assert.Equal($"\"{Keys[1]}\"", verdict.Missing);
        Assert.Equal($"Missing from {Path}: \"{Keys[1]}\".", verdict.Summary);
    }

    [Fact]
    public void Item_that_the_brief_does_not_contain_cannot_keep_a_block()
    {
        var read = false;
        var alone = ReviewContentClaimPolicy.Check(Block("invented.key"), Brief, _ => { read = true; return new(null); });
        var beside = ReviewContentClaimPolicy.Check(Block("invented.key", Keys[0]), Brief, _ => new(""));

        Assert.False(read);
        Assert.Equal("concerns", alone.Status);
        Assert.Equal(ReviewContentClaimPolicy.BlockRefuted, alone.Classification);
        Assert.Contains("Ignored because the brief does not contain it: \"invented.key\".", alone.Summary);
        Assert.Equal("block", beside.Status);
        Assert.Equal([Keys[0]], beside.Expected);
        Assert.Contains("\"invented.key\"", beside.Summary);
    }

    [Theory]
    [InlineData("The server checks the claim", "The **server**\n  checks “the claim”", true)]
    [InlineData("'usage.read_tokens'", "| `usage.read_tokens` |", true)]
    [InlineData("exact words", "_exact words_", true)]
    [InlineData("cost", "costs", false)]
    [InlineData("cost", "cost-center", false)]
    [InlineData("cost", "total_cost", false)]
    [InlineData("cost", "low-cost, then cost.", true)]
    [InlineData("Usage", "usage", false)]
    public void Comparison_ignores_format_but_not_text(string item, string delivered, bool found)
    {
        var verdict = ReviewContentClaimPolicy.Check(Block(item), item, _ => new(delivered));

        Assert.Equal(found ? "concerns" : "block", verdict.Status);
    }

    [Theory]
    [InlineData("wrong-behavior")]
    [InlineData("security")]
    [InlineData("failed-command")]
    [InlineData("other")]
    [InlineData("wrong-behavior; malformed: duplicate-key")]
    public void Block_for_another_reason_is_not_checked(string classification)
    {
        var claim = Block(Keys[0]) with { Classification = classification };

        Assert.False(ReviewContentClaimPolicy.NeedsItems(claim with { Expected = null }));
        Assert.Same(claim, ReviewContentClaimPolicy.Check(claim, Brief, _ => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData("code-quality")]
    [InlineData("tests-and-evidence")]
    [InlineData("visual-review")]
    public void Other_aspects_are_not_checked(string aspect)
        => Assert.False(ReviewContentClaimPolicy.ClaimsContent(Block(Keys[0]) with { Aspect = aspect }));

    [Fact]
    public void Report_of_an_older_runner_is_unchanged()
    {
        var request = Report(Block() with { Classification = "RemoteAspectVerdict", ExpectedIn = null });

        var report = ReviewContentClaimPolicy.CheckReport(request, Brief, (_, _) => throw new InvalidOperationException());

        Assert.Equal(request.Outcome, report.Outcome);
        Assert.Equal(request.FailureClassification, report.FailureClassification);
        Assert.Same(request.Verdicts[0], report.Verdicts[0]);
        Assert.DoesNotContain("expected", System.Text.Json.JsonSerializer.Serialize(report.Verdicts[0]),
            StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("RemoteAspectVerdict", "The documentation does not mention the new key.", true)]
    [InlineData("missing-content", "Two values.", true)]
    [InlineData("RemoteAspectVerdict", "The missing check throws on an empty list.", false)]
    [InlineData("RemoteAspectVerdict", "The parser returns the first value twice.", false)]
    [InlineData("RemoteAspectVerdict", "The implementation required by criterion 2 is missing.", false)]
    [InlineData("RemoteAspectVerdict", "The missing retry is not implemented.", false)]
    public void Only_a_content_claim_without_items_needs_them(string classification, string summary, bool needs)
    {
        var verdict = Block() with { Classification = classification, Summary = summary, Missing = "Criterion 2" };

        Assert.Equal(needs, ReviewContentClaimPolicy.NeedsItems(verdict));
        Assert.False(ReviewContentClaimPolicy.NeedsItems(verdict with { EvidenceChecked = null }));
    }

    [Fact]
    public void Repetition_without_items_becomes_a_block_without_citation()
    {
        var first = Block();
        var named = Block(Keys[0]);
        var other = first with { Classification = "wrong-behavior" };

        foreach (var repeated in new[] { null, first })
        {
            var settled = ReviewContentClaimPolicy.SettleRepetition(first, repeated);
            Assert.Equal("concerns", settled.Status);
            Assert.Equal(ReviewVerdictCitationPolicy.BlockWithoutCitation, settled.Classification);
        }
        Assert.Same(named, ReviewContentClaimPolicy.SettleRepetition(first, named));
        Assert.Same(other, ReviewContentClaimPolicy.SettleRepetition(first, other));
    }

    [Fact]
    public void Unreadable_file_keeps_the_block_and_an_absent_file_confirms_it()
    {
        var unreadable = ReviewContentClaimPolicy.Check(Block(Keys[0]), Brief, _ => new(null, "git timed out"));
        var absent = ReviewContentClaimPolicy.Check(Block(Keys[0]), Brief, _ => new(null));

        Assert.Equal("block", unreadable.Status);
        Assert.Contains("Studio could not check it: git timed out.", unreadable.Summary);
        Assert.Equal("block", absent.Status);
        Assert.Contains($"The delivery has no file {Path}.", absent.Summary);
    }

    [Fact]
    public void Report_review_is_not_checked_because_its_report_is_not_in_a_commit()
    {
        var claim = Block(Keys[0]) with { Aspect = "requirement-fit", ExpectedIn = "results/report.html" };
        var inputs = new AgentStudio.Review.AspectRunInputs("project", "card", "Research", "no-card-folder", Brief, "", "", "");

        Assert.Same(claim, AgentStudio.Review.ReviewContentClaimCheck.Apply(claim, inputs with { IsReportReview = true }));
        Assert.Contains("Studio could not check it",
            AgentStudio.Review.ReviewContentClaimCheck.Apply(claim, inputs).Summary);
    }

    [Fact]
    public void Finding_that_an_earlier_round_appended_is_not_a_requirement_of_the_brief()
    {
        var finding = ReviewFindingRoundPrompt.RenderData(["Add `invented.key`."]);
        var continued = $"{Brief}\n\n{ReviewFindingRoundPrompt.ContinuationNoteHeading}today\n\n{finding}\n\nAlso add owner.key.";

        var brief = ReviewFindingRoundPrompt.WithoutAppendedFindings(continued);

        Assert.DoesNotContain("invented.key", brief);
        Assert.Contains(Keys[0], brief);
        Assert.Contains("owner.key", brief);
        // A follow-up card has the finding as its authored task.
        Assert.Contains("invented.key", ReviewFindingRoundPrompt.WithoutAppendedFindings(finding));
    }

    [Fact]
    public void Refuted_block_charges_no_round_and_asks_for_no_follow_up()
    {
        var refuted = ReviewContentClaimPolicy.Check(Block(Keys[0]), Brief, _ => new(Keys[0]));
        var findings = ReviewFollowUpFinding.FromVerdict(refuted).ToArray();

        Assert.Empty(ReviewRoundBudgetPolicy.CountedBlockingAspects([refuted]));
        Assert.All(findings, finding => Assert.False(ReviewFollowUpPolicy.IsActionableConcern(finding)));
        Assert.Equal(ReviewFollowUpAction.Accept, ReviewFollowUpPolicy.Decide(findings, 0, 1).Action);
    }

    [Theory]
    [InlineData("""expected=["a; b", "x]] y"]; expected_in=docs/a.md""")]
    [InlineData("""expected_in=docs/a.md; expected=["a; b","x]] y","a; b"]""")]
    [InlineData("expected=[\"a;\n> b\", \"x]] y\"];\n> expected_in=docs/a.md")]
    public void Marker_keeps_separators_inside_the_items(string fields)
    {
        var marker = AspectVerdictMarkerParser.ParseLast(
            $"> [[ASPECT_VERDICT: status=block; summary=Gap; evidence_checked=docs/a.md; missing=two texts; {fields}]]")!;

        Assert.Equal(["a; b", "x]] y"], marker.Expected);
        Assert.Equal("docs/a.md", marker.ExpectedIn);
        Assert.Equal("two texts", marker.Missing);
        Assert.False(marker.IsMalformed);
    }

    [Theory]
    [InlineData("expected=none; expected_in=none", null)]
    [InlineData("expected=[]; expected_in=none", null)]
    [InlineData("expected=usage.key01; expected_in=none", "usage.key01")]
    [InlineData("classification=none", null)]
    public void Marker_reads_absent_and_plain_items(string fields, string? item)
    {
        var marker = AspectVerdictMarkerParser.ParseLast($"[[ASPECT_VERDICT: status=pass; summary=Fine; {fields}]]")!;

        Assert.Equal(item is null ? null : [item], marker.Expected);
        Assert.Null(marker.ExpectedIn);
    }

    private static ReviewVerdictDto Block(params string[] items)
        => new("documentation-impact", "block", ReviewContentClaimPolicy.MissingContent,
            "The usage document does not list the keys.", $"{Path}:1", "The usage keys")
        {
            Expected = items.Length == 0 ? null : items,
            ExpectedIn = Path,
        };

    private static ReviewReportRequest Report(params ReviewVerdictDto[] verdicts)
        => new("executor", "instance", "lease", 1, "report", ReviewOutcomeKinds.ProductFailure, "ReviewFinding",
            "One aspect blocks.",
            new ReviewWorkspaceProofDto("repository", "sha", "sha", "tree", false, false, "workspace", "namespace"),
            new ReviewEnvironmentDto("host", "executor", "instance", "linux", "x64", "10.0",
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [], verdicts);
}
