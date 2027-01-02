using AgentStudio.Git;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5863: the pure parts behind the Tests tab: declarations, added lines and rounds.</summary>
public sealed class CardTestsReadTests
{
    private static readonly DateTime T0 = new(2026, 12, 28, 4, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("backend.Tests/CartTests.cs", CardTestKinds.Server)]
    [InlineData("backend/Features/Cart/Cart.cs", null)]
    [InlineData("frontend/src/app/cart.spec.ts", CardTestKinds.Interface)]
    [InlineData("frontend/e2e/cart.spec.ts", CardTestKinds.Browser)]
    [InlineData("frontend/e2e/helpers/cart.ts", null)]
    [InlineData("scripts/cart.test.mjs", CardTestKinds.Scripts)]
    [InlineData("scripts/agent-check.test.py", CardTestKinds.Scripts)]
    [InlineData("deploy/tests/test_cart.py", CardTestKinds.Scripts)]
    [InlineData("deploy/tests/helper.py", null)]
    public void Each_path_has_one_kind_or_none(string path, string? kind) => Assert.Equal(kind, TestDeclarations.KindOf(path));

    [Fact]
    public void Server_tests_are_facts_and_theories_and_a_theory_counts_once()
    {
        const string source = """"
            public class CartTests
            {
                [Fact]
                public void Adds_one_item() { }

                [Theory]
                [InlineData(1)]
                [InlineData(2)]
                [InlineData(3)]
                public async Task Adds_many_items(int count) { }

                [SkippableFact, Trait("Category", "MachineBound")] public void Needs_a_host() { }

                // [Fact] public void In_a_comment() { }
                private const string Sample = """
                    [Fact]
                    public void In_a_string() { }
                    """;
                public void Helper() { }
            }
            """";

        Assert.Equal([new("Adds_one_item", 4), new("Adds_many_items", 10), new("Needs_a_host", 12)],
            TestDeclarations.Read("a.Tests/CartTests.cs", source));
    }

    [Fact]
    public void Script_tests_are_it_and_test_calls_outside_strings_and_comments()
    {
        const string source = """
            import { test } from '@playwright/test';
            test.describe('a group', () => {
              test.beforeEach(async () => {});
              it('adds an item', () => { expect(/it\('no'/.test('x')).toBe(true); });
              it.each([
                ['one', 1],
              ])('adds %s', (name) => {});
              it.each<[string, () => void]>([['a', run]])("typed 'table'", () => {});
              test.skip(process.env.CI === '1', 'not a declaration');
              test.skip('waits for a fix', async () => {});
              test(`on ${width} px`, async () => { await test.step('a step', run); });
              test('a long ' +
                'title', () => {});
              test(scenario.name, async () => {});
              // it('in a comment', () => {});
              const sample = `it('in a template', () => {})`;
              test.setTimeout(1000);
              /* it('in a block', () => {}); */
              const half = total / 2; it('after a division', () => {}); const rest = 1 / 2;
            });
            """;

        Assert.Equal([new("adds an item", 4), new("adds %s", 7), new("typed 'table'", 8), new("waits for a fix", 10),
            new("on ${width} px", 11), new("a long title", 12), new("scenario.name", 14), new("after a division", 19)],
            TestDeclarations.Read("a.spec.ts", source));
    }

    [Fact]
    public void Python_tests_are_test_functions_outside_strings()
    {
        const string source = "class CartTest:\n    def test_adds(self):\n        pass\n\n    async def test_waits(self):\n"
            + "        text = '''\ndef test_in_a_string():\n'''\n    def helper(self): pass\n    # def test_comment():\n"
            + "def test_last() -> None: pass\n";

        Assert.Equal([new("test_adds", 2), new("test_waits", 5), new("test_last", 11)],
            TestDeclarations.Read("test_cart.py", source));
    }

    [Fact]
    public void Added_lines_follow_later_commits_and_renames_and_ignore_restored_lines()
    {
        var lines = new CardAddedLines();
        lines.Apply(Change("M", "a.spec.ts"), "@@ -1,3 +1,3 @@\n-it('old', f);\n+it('mine', f);\n keep\n-it('gone', f);\n+it('renamed', f);\n");
        // Two lines above push the card's tests down, and the removed original comes back.
        lines.Apply(Change("M", "a.spec.ts"), "@@ -0,0 +1,2 @@\n+first\n+it('old', f);\n");
        lines.Apply(Change("R090", "b.spec.ts", "a.spec.ts"), "@@ -3,1 +3,1 @@\n-it('mine', f);\n+it('mine, better', f);\n");
        const string head = "first\nit('old', f);\nit('mine, better', f);\nkeep\nit('renamed', f);\n";

        var added = lines.NewTests("b.spec.ts", head, TestDeclarations.Read("b.spec.ts", head));

        Assert.Equal(["mine, better", "renamed"], added.Select(test => test.Name).Order());
        Assert.Equal(["b.spec.ts"], lines.Paths);
    }

    [Fact]
    public void An_incomplete_patch_leaves_the_new_tests_unknown_unless_the_card_created_the_file()
    {
        var lines = new CardAddedLines();
        lines.Apply(Change("M", "old.spec.ts"), null);
        lines.Apply(Change("A", "new.spec.ts"), null);
        const string head = "it('a', f);\n";

        Assert.False(lines.IsComplete("old.spec.ts"));
        Assert.True(lines.IsComplete("new.spec.ts"));
        Assert.Single(lines.NewTests("new.spec.ts", head, TestDeclarations.Read("new.spec.ts", head)));
    }

    [Fact]
    public void A_round_counts_checks_and_marks_a_test_that_passed_in_the_repeats()
    {
        var round = CardTestRounds.FromReport("rev_1", RunTimeBreakdownTests.Report(ReviewOutcomeKinds.Pass,
            Command("prepare", "preparation", 0, 1), Command("verify-1", "verification", 1, 7) with { InitialFailures = ["Cart.Flaky"] },
            Command("verify-1", "clean-repeat", 0, 9) with { WorkspaceRole = "clean-repeat", InitialFailures = [] },
            Command("verify-1", "baseline", 1, 9) with { WorkspaceRole = "baseline" },
            Command("verify-2", "verification", 0, 10), Command("aspect", "verification", 0, 12) with { ExecutionKind = ReviewCommandKinds.AgentAspect }), T0);

        Assert.Equal((CardCheckResults.Passed, 2, 0), (round.Result, round.Passed, round.Failed));
        Assert.Equal(("kori-docker", 12 * 60d), (round.Machine, round.DurationSeconds));
        Assert.Equal(new CardFailedCheck("Cart.Flaky", "dotnet test", CardRepeatResults.Passed), Assert.Single(round.FailedChecks));
    }

    [Fact]
    public void Red_on_the_branch_and_a_stopped_round_are_no_failure_of_this_card()
    {
        var red = Command("verify-1", "verification", 1, 7) with
        {
            PreExistingFailures = ["Other.Broken"],
            Diagnosis = new(IntegrationBranchRedFinding.Classification, 1, []),
        };
        var elsewhere = CardTestRounds.FromReport("rev_1", RunTimeBreakdownTests.Report(ReviewOutcomeKinds.IntegrationBranchDefect, red), T0);
        var stopped = CardTestRounds.FromReport("rev_2", RunTimeBreakdownTests.Report(ReviewOutcomeKinds.ReviewInfra), T0);
        var lint = CardTestRounds.FromReport("rev_3", RunTimeBreakdownTests.Report(ReviewOutcomeKinds.ProductFailure,
            Command("lint", "verification", 2, 1)), T0);

        Assert.Equal(CardCheckResults.RedElsewhere, elsewhere.Result);
        Assert.Equal(new CardFailedCheck("Other.Broken", "dotnet test", CardRepeatResults.NotRepeated), Assert.Single(elsewhere.FailedChecks));
        Assert.Equal((CardCheckResults.CouldNotRun, null), (stopped.Result, stopped.DurationSeconds));
        Assert.Equal(CardCheckResults.TestFailed, lint.Result);
        Assert.Equal("dotnet test", Assert.Single(lint.FailedChecks).Name);
    }

    [Theory]
    [InlineData("AGT-1", CardCheckResults.TestFailed)]
    [InlineData("AGT-2", CardCheckResults.RedElsewhere)]
    [InlineData(null, CardCheckResults.TestFailed)]
    public void A_red_check_after_the_merge_names_another_card_only_when_it_is_attributed(string? culprit, string expected)
    {
        var run = new PostMergeRunRecord("run", "demo", "window", new string('a', 40), null, null, null, 1, ["a", "b"],
            [new("a", 0, false), new("b", 1, false, FailedTests: ["X.Fails", "X.Flaky"], FlakyTests: ["X.Flaky"], Retried: true)],
            "red", T0, T0.AddMinutes(3), Failure: new("f", ["X.Fails"], "", [], [], null, false, false, AttributedTaskId: culprit))
            { ExecutionHost = "host-1" };

        var check = CardTestRounds.FromPostMerge(run, "develop", null, id => id == "AGT-1");

        Assert.Equal((expected, 1, 1, "host-1", 180d), (check.Result, check.Passed, check.Failed, check.Machine, check.DurationSeconds));
        Assert.Equal([new("X.Fails", "b", CardRepeatResults.Failed), new("X.Flaky", "b", CardRepeatResults.Passed)], check.FailedChecks);
    }

    private static GitCommitFileFact Change(string status, string path, string? old = null) => new(status, path, old, 1, 1, false);

    private static ReviewCommandEvidenceDto Command(string step, string phase, int exit, int endMinute)
        => RunTimeBreakdownTests.Command(step, phase, ReviewCommandKinds.Tool, "dotnet", ["test"], T0, T0.AddMinutes(endMinute), exit);
}
