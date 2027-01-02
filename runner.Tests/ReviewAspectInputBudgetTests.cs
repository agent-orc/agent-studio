using System.Text;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class ReviewAspectInputBudgetTests
{
    [Fact]
    public async Task Tight_budget_shortens_long_excerpts_and_keeps_later_short_citations_in_order()
    {
        var claims = Enumerable.Range(1, 4).Select(index => new ReviewFindingClaim(
            "src/Parser.cs Read", "Keep rows", "Skipped row", $"src/Parser.cs:{index}")
            { Id = "rfi_" + index.ToString("x64") }).ToArray();
        var source = string.Join('\n', new string('a', 500), "short", new string('b', 500), "last");
        const int limit = 2380;
        var material = await ReviewFindingMaterial.BuildAsync(claims, (_, _) => Task.FromResult<string?>(source), default, limit);

        Assert.Contains("1: aaa", material[0].Text);
        Assert.Contains("...", material[0].Text);
        Assert.Contains("2: short", material[1].Text);
        Assert.Equal("Input limit", material[2].Reason);
        Assert.Contains("4: last", material[3].Text);
        var prompt = ReviewFindingMaterial.Prompt(material);
        Assert.Contains(claims[2].Id + " src/Parser.cs Read [excerpt omitted", prompt);
        Assert.True(prompt.Length <= limit);
    }

    [Fact]
    public async Task Earlier_locations_have_a_bounded_share_and_keep_every_omission_visible()
    {
        var claims = Enumerable.Range(1, 300).Select(index => new ReviewFindingClaim(
            "src/Parser.cs Read", "Keep rows", "Skipped row", "src/Parser.cs:20")
            { Id = "rfi_" + index.ToString("x64") }).ToArray();
        var source = string.Join('\n', Enumerable.Repeat(new string('x', 240), 40));
        var all = await ReviewFindingMaterial.BuildAsync(claims, (_, _) => Task.FromResult<string?>(source), default);
        var section = ReviewFindingMaterial.Prompt(all);
        Assert.True(section.Length <= ReviewAspectInputBudget.MaximumRecheckCharacters);
        var input = ReviewAspectInputBudget.Compose("Quality", new string('d', 800_000), "", "", 0, "", section);
        Assert.True(input.Prompt.Length <= ReviewAspectInputBudget.MaximumCharacters);
        Assert.Contains("20: xxx", all[0].Text);
        Assert.Equal("Input limit", all[^1].Reason);
        Assert.All(all, item => Assert.Contains(item.Text, input.Prompt));
        var reduced = await ReviewFindingMaterial.BuildAsync(claims[..50], (_, _) => Task.FromResult<string?>(source), default);
        Assert.All(reduced, item => Assert.Contains("20: xxx", item.Text));
        Assert.True(ReviewFindingMaterial.Prompt(reduced).Length <= ReviewAspectInputBudget.MaximumRecheckCharacters);
        var overflow = await ReviewFindingMaterial.BuildAsync(
            Enumerable.Range(1, 2000).Select(i => claims[0] with { Id = "rfi_" + i.ToString("x64") }).ToArray(),
            (_, _) => Task.FromResult<string?>(source), default);
        Assert.All(overflow, item => Assert.Equal("Input limit", item.Reason));
        Assert.True(ReviewFindingMaterial.Prompt(overflow).Length <= ReviewAspectInputBudget.MaximumRecheckCharacters);
        var deleted = await ReviewFindingMaterial.BuildAsync(claims[..1], (_, _) => Task.FromResult<string?>(null), default);
        Assert.Contains("File missing", Assert.Single(deleted).Text);
        Assert.Equal("Material missing", deleted[0].Reason);
    }

    [Fact]
    public void Complete_implementation_skill_block_survives_the_final_material_limit()
    {
        var block = "\n\n## Skills delivered to the implementation\n" + new string('s', 20_000);
        var authored = "Review context" + RemoteReviewWorkspace.SharedMaterialMarker
            + ReviewAspectInputBudget.InstructionsMarker + new string('i', 10_000);
        var result = ReviewAspectInputBudget.Compose(authored, new string('m', 790_000), "", "", 0, block);
        Assert.True(result.Prompt.Length <= ReviewAspectInputBudget.MaximumCharacters);
        Assert.Contains(block, result.Prompt);
        Assert.Contains("Final input", result.Report);
    }

    [Theory]
    [InlineData("visual-review")]
    [InlineData("code-quality")]
    public void Ag_t_3403_sized_delivery_fits_and_names_omitted_diff(string aspect)
    {
        var material = new StringBuilder("## Authoritative delivery review material\n### Changed-file list\n");
        material.AppendLine("- `frontend/src/app/status.component.html`");
        material.AppendLine("- `frontend/src/app/status.component.scss`");
        material.AppendLine("- `frontend/src/app/status.component.ts`");
        material.AppendLine("### Unified diff\n```diff");
        foreach (var (name, size) in new[]
                 {
                     ("frontend/src/app/status.component.ts", 500_000),
                     ("frontend/src/app/status.component.html", 300_000),
                     ("frontend/src/app/status.component.scss", 250_000),
                 })
        {
            material.Append("diff --git a/").Append(name).Append(" b/").AppendLine(name);
            material.Append('+').Append('x', size).AppendLine();
        }
        material.AppendLine("```");
        var original = "Review the delivery: " + new string('p', 21_000);
        Assert.True(original.Length + material.Length > 1_071_145);

        var result = ReviewAspectInputBudget.Compose(original, material.ToString(),
            aspect == "visual-review" ? "\n## Delivered screenshot files\n- after.png: /tmp/after.png\n" : "");

        Assert.True(result.Prompt.Length <= ReviewAspectInputBudget.MaximumCharacters);
        Assert.Contains("status.component.html", result.Prompt);
        Assert.Contains("status.component.scss", result.Prompt);
        Assert.Contains("status.component.ts", result.Report);
        Assert.Contains("diff characters omitted", result.Report);
        Assert.Contains("Review input omissions", result.Prompt);
    }

    [Theory]
    [InlineData("input_too_large", ReviewCliRefusalPolicy.InputTooLarge)]
    [InlineData("error: unexpected argument '--foo'", ReviewCliRefusalPolicy.ArgumentRejected)]
    [InlineData("turn/start failed: refused", ReviewCliRefusalPolicy.TurnRefused)]
    public void Pre_model_cli_refusals_have_review_infrastructure_causes(string error, string expected)
    {
        var command = new ReviewCommandDto("aspect-visual-review", "visual-review", "codex", [],
            ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Review", CliType: "codex");
        Assert.Equal(expected, ReviewCliRefusalPolicy.Classify(command,
            new ProcessResult(1, "", error)));
    }

    [Fact]
    public void Verdict_usage_and_model_reply_text_are_not_cli_refusals()
    {
        var command = new ReviewCommandDto("aspect-code-quality", "code-quality", "codex", [],
            ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Review", CliType: "codex");
        Assert.Null(ReviewCliRefusalPolicy.Classify(command,
            new ProcessResult(1, "[[ASPECT_VERDICT aspect=code-quality verdict=pass]]", "input_too_large")));
        Assert.Null(ReviewCliRefusalPolicy.Classify(command,
            new ProcessResult(1, "", "turn/start failed"), hasUsage: true));
        Assert.Null(ReviewCliRefusalPolicy.Classify(command,
            new ProcessResult(1, "input_too_large", "")));
    }

    [Fact]
    public void Dossier_has_its_own_budget_and_keeps_its_truncation_marker()
    {
        var dossier = "\n## Dossier excerpt\n" + new string('d', 65_000)
            + "\n[[DOSSIER_EXCERPT_TRUNCATED: shown 65000 of 80000 characters]]";
        var result = ReviewAspectInputBudget.Compose("Review", new string('m', 790_000), "", dossier, 36_000);
        Assert.True(result.Prompt.Length <= ReviewAspectInputBudget.MaximumCharacters);
        Assert.Contains("[[DOSSIER_EXCERPT_TRUNCATED:", result.Prompt);
        Assert.DoesNotContain("Screenshot section:", result.Report);
        Assert.Contains("Dossier excerpt:", result.Report);
        Assert.Contains(new string('d', 30_000), result.Prompt);
    }

    [Fact]
    public void Ag_t_3876_concept_fit_keeps_the_whole_dossier_snapshot_and_cuts_the_diff_instead()
    {
        // AGT-3876: index 94 KB, workbench 28 KB and a linked 66 KB Dossier
        // passed the 120,000-character context cut, which removed the middle.
        var snapshot = "### docs/topic/index.html\n" + new string('i', 94_000) + "INDEX-END\n"
            + "### docs/topic/workbench.json\n{\"implementationTasks\":[]}" + new string('w', 28_000) + "\n"
            + "### docs/operations/linked/index.html\n" + new string('l', 66_000) + "LINKED-END";
        var authored = "# Aspect review: concept fit\n## Current brief\n" + new string('b', 30_000)
            + "\n## Published Dossier\n\n" + ConceptDossierSnapshotSpan.Wrap(snapshot)
            + "\n\n## Review material\nRespond, then emit the verdict sentinel.";
        var material = "### Unified diff\n```diff\ndiff --git a/docs/topic/index.html b/docs/topic/index.html\n+"
            + new string('x', 94_000) + "\n```\n";

        var result = ReviewAspectInputBudget.Compose(authored, material, "");

        Assert.True(result.Prompt.Length <= ReviewAspectInputBudget.MaximumCharacters);
        Assert.Contains(ConceptDossierSnapshotSpan.Wrap(snapshot), result.Prompt);
        Assert.Contains("emit the verdict sentinel", result.Prompt);
        Assert.DoesNotContain("Authored context", result.Report);
        Assert.Contains("docs/topic/index.html: ", result.Report);
    }

    [Fact]
    public void Context_around_a_dossier_snapshot_is_bounded_without_cutting_the_snapshot()
    {
        var snapshot = ConceptDossierSnapshotSpan.Wrap(new string('s', 400_000) + "SNAPSHOT-END");
        var authored = "BRIEF-START" + new string('b', 200_000) + snapshot + new string('a', 50_000) + "INSTRUCTIONS-END";
        var material = "```diff\ndiff --git a/docs/t/index.html b/docs/t/index.html\n+" + new string('x', 300_000) + "\n```\n";

        var result = ReviewAspectInputBudget.Compose(authored, material, "");

        Assert.True(result.Prompt.Length <= ReviewAspectInputBudget.MaximumCharacters);
        Assert.Contains(snapshot, result.Prompt);
        Assert.Contains("BRIEF-START", result.Prompt);
        Assert.Contains("INSTRUCTIONS-END", result.Prompt);
        Assert.Contains("the snapshot is complete", result.Report);
        Assert.DoesNotContain("Final input:", result.Report);
    }

    [Fact]
    public void Prompt_without_a_snapshot_span_keeps_the_head_and_tail_context_cut()
    {
        var result = ReviewAspectInputBudget.Compose("HEAD" + new string('c', 200_000) + "TAIL", "", "");

        Assert.StartsWith("HEAD", result.Prompt);
        Assert.Contains("TAIL", result.Prompt);
        Assert.Contains("Authored context: 80008 characters omitted.", result.Report);
    }

    [Fact]
    public void Package_members_share_the_same_diff_budget_and_keep_each_members_file_list()
    {
        var material = new StringBuilder();
        for (var member = 1; member <= 4; member++)
        {
            var file = $"frontend/member-{member}.scss";
            material.Append("### Member ").Append(member).Append("\n- `").Append(file)
                .Append("`\n```diff\ndiff --git a/").Append(file).Append(" b/")
                .Append(file).Append("\n+").Append('x', 300_000).Append("\n```\n");
        }

        var result = ReviewAspectInputBudget.Compose("Package review", material.ToString(), "");

        Assert.True(result.Prompt.Length <= ReviewAspectInputBudget.MaximumCharacters);
        for (var member = 1; member <= 4; member++)
            Assert.Contains($"### Member {member}", result.Prompt);
        Assert.Contains("member-4.scss", result.Report);
        Assert.Equal(4, result.Prompt.Split("```diff", StringSplitOptions.None).Length - 1);
    }
}
