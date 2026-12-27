using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class PromptRuleBlockTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("prompt-rule-blocks-").FullName;

    [Theory]
    [InlineData(CliTypes.Codex, TaskModes.Coding, true, true)]
    [InlineData(CliTypes.Claude, TaskModes.Coding, false, true)]
    [InlineData(CliTypes.Codex, TaskModes.Research, true, false)]
    [InlineData(CliTypes.Claude, TaskModes.Research, false, false)]
    public void Prepare_launch_selects_mandatory_rules_after_the_brief(
        string cli, string mode, bool hasCodexRule, bool hasCodingRule)
    {
        const string brief = "## Summary\n\nExplain the change.\n\n## Brief\n\nImplement the task.";
        var result = Prepare(brief, cli, mode, enabled: false);
        Assert.StartsWith(brief, result.LaunchPrompt, StringComparison.Ordinal);
        Assert.Contains("### Waiting for builds and tests", result.LaunchPrompt);
        Assert.Equal(hasCodexRule, result.LaunchPrompt.Contains("### Waiting inside the tool script", StringComparison.Ordinal));
        Assert.Equal(hasCodingRule, result.LaunchPrompt.Contains("### Check your own diff before you deliver", StringComparison.Ordinal));
        Assert.Equal(PromptEnrichmentStatuses.Enriched, result.Report.Status);
        Assert.Equal(IntakeRunner.MaxOptionalEnrichmentBlocks, result.Report.Policy.OptionalBlockLimit);
        Assert.Equal(IntakeRunner.MaxEnrichmentEstimatedTokens, result.Report.Policy.TokenBudget);
        Assert.Equal(PromptRuleCatalogue.CharacterLimit, result.Report.Policy.RuleCharacterLimit);
        Assert.Equal(4, result.Report.RuleBlocks.Count);
        Assert.All(result.Report.RuleBlocks, receipt =>
        {
            var expectedVersion = receipt.Id == CardWritingGuide.Id ? "1.1.0" : "1.0.0";
            Assert.Equal(expectedVersion, receipt.Version);
            Assert.Equal("platform-default", receipt.Source);
            Assert.Matches("^[a-f0-9]{64}$", receipt.DigestSha256!);
        });
    }

    [Fact]
    public void Prepare_launch_recognizes_legacy_heading_and_preserves_a_heading_inside_a_fence()
    {
        const string brief = """
            ## Check your own diff before you deliver (operator rule, 28 November 2026)

            The legacy section already has the project guard instruction.

            ```markdown
            ## Waiting for builds and tests
            ```
            """;
        WriteProjectRule("test-guard", "Legacy project addendum.", legacyHeading: "Check your own diff before you deliver");
        var result = Prepare(brief, CliTypes.Codex, TaskModes.Coding);
        Assert.Contains("### Waiting for builds and tests", result.ContextMarkdown);
        Assert.DoesNotContain("### Check your own diff before you deliver", result.ContextMarkdown);
        Assert.DoesNotContain("Legacy project addendum.", result.ContextMarkdown);
        Assert.Equal(new[] { "self-check-before-delivery", "test-guard" }, result.Report.RuleBlocks
            .Where(rule => rule.Decision == "skipped" && rule.Reason == "already-in-brief")
            .Select(rule => rule.Id));
    }

    [Fact]
    public void Prepare_launch_audits_malformed_projects_and_reserves_platform_ids()
    {
        WriteProjectRule("broken", "Bad mode.", mode: "invalid");
        WriteProjectRule("wait-for-builds", "This would replace the default.");
        WriteProjectRule("example-guard", "Run the project guard.");
        var result = Prepare("Deliver the change.", CliTypes.Codex, TaskModes.Coding);
        Assert.Contains("Run the project guard.", result.LaunchPrompt);
        Assert.DoesNotContain("This would replace the default.", result.LaunchPrompt);
        Assert.DoesNotContain("Bad mode.", result.LaunchPrompt);

        var persisted = Assert.IsType<PromptEnrichmentReport>(PromptEnrichmentService.ReadReport(TaskFolder));
        Assert.Contains(persisted.RuleBlocks, rule => rule is
            { Id: "example-guard", Version: "2.0.0", Source: "project", Decision: "included" });
        Assert.Contains(persisted.RuleBlocks, rule => rule is
            { Id: "broken", Source: "project", Decision: "skipped", Reason: "invalid-project-rule" });
        Assert.Contains(persisted.RuleWarnings, warning => warning.Code == "invalid-project-rule");
        Assert.Contains(persisted.RuleWarnings, warning => warning.Code == "duplicate-id");
    }

    [Fact]
    public void Prepare_launch_preserves_optional_selection_when_the_separate_rule_budget_fills()
    {
        WriteProjectRule("large-project-rule", new string('x', PromptRuleCatalogue.CharacterLimit));
        var task = NewTask(TaskModes.Coding);
        var service = NewService();
        const string brief = "Change the frontend card styling.";
        File.WriteAllText(Path.Combine(_root, "AGENTS.md"), "# Instructions");
        var quality = Directory.CreateDirectory(Path.Combine(_root, "docs", "quality"));
        var guides = Enumerable.Range(1, 3).Select(index =>
        {
            var id = $"frontend-{index}";
            File.WriteAllText(Path.Combine(quality.FullName, $"{id}.md"), $"# {id}");
            return new ProjectStyleGuide(id, id, $"quality/{id}.md", id, "Polish the interface.",
                "1", new StyleGuideAppliesTo(["*"], ["angular"], ["frontend"]));
        }).ToArray();

        var baseline = service.Prepare(task, brief, null, repositoryRootOverride: _root, guidesOverride: guides);
        var launch = service.Prepare(task, brief, null, repositoryRootOverride: _root, guidesOverride: guides,
            launchCli: CliTypes.Codex);

        Assert.Equal(2, launch.Report.AppendedBlocks.Count(block => block.Tier == "optional"));

        Assert.Equal(
            baseline.Report.Candidates.Select(candidate => (candidate.Id, candidate.Decision, candidate.Reason)),
            launch.Report.Candidates.Select(candidate => (candidate.Id, candidate.Decision, candidate.Reason)));
        Assert.Contains(launch.Report.RuleBlocks, rule => rule is
            { Id: "large-project-rule", Decision: "skipped", Reason: "rule-character-limit" });
    }

    [Fact]
    public void Prepare_launch_keeps_each_report_in_pipeline_run_history()
    {
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var service = NewService(pipeline);
        var task = NewTask(TaskModes.Coding);
        service.Prepare(task, "First brief.", null, launchCli: CliTypes.Claude);
        service.Prepare(task, "Second brief.", null, launchCli: CliTypes.Codex);

        var step = Assert.Single(pipeline.Read(TaskFolder)!.Steps,
            row => row.StepId == PipelineCatalogue.PromptEnrichmentStepId);
        var earlier = Assert.Single(step.EarlierRuns!);
        var firstReport = PromptEnrichmentService.ReadReport(Path.GetDirectoryName(Path.Combine(TaskFolder, earlier.EvidenceRef!))!);
        var secondReport = PromptEnrichmentService.ReadReport(Path.GetDirectoryName(Path.Combine(TaskFolder, step.EvidenceRef!))!);
        Assert.Contains(firstReport!.RuleBlocks, rule => rule is { Id: "codex-wait-loop", Decision: "skipped" });
        Assert.Contains(secondReport!.RuleBlocks, rule => rule is { Id: "codex-wait-loop", Decision: "included" });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid embedded metadata")]
    public void Startup_loader_rejects_missing_or_malformed_platform_rules(string? contents)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            PromptRuleCatalogue.LoadPlatform(_ => contents is null
                ? null
                : new MemoryStream(System.Text.Encoding.UTF8.GetBytes(contents))));
        Assert.Contains("Could not load platform prompt rule 'wait-for-builds'", error.Message);
    }

    private string TaskFolder => Path.Combine(_root, "task");

    private TaskInfo NewTask(string mode) => new()
    {
        Id = "rule-test",
        ProjectName = "Rule test project",
        FolderPath = TaskFolder,
        Mode = mode,
        State = TaskStates.Ready,
    };

    private static PromptEnrichmentService NewService(PipelineExecutionLog? pipeline = null) =>
        new(TokenTestServices.Pricing(), NullLogger<PromptEnrichmentService>.Instance, pipelineLog: pipeline);

    private PromptEnrichmentPreparation Prepare(string brief, string cli, string mode, bool enabled = true) =>
        NewService().Prepare(NewTask(mode), brief, null, enabledOverride: enabled,
            repositoryRootOverride: _root, launchCli: cli);

    private void WriteProjectRule(string id, string body, string mode = "*", string? legacyHeading = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, RuntimeAssetContracts.PromptRuleFolder));
        var metadata = System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id,
            version = "2.0.0",
            heading = $"Project check for {id}",
            legacyHeading,
            appliesTo = new { cli = new[] { "*" }, mode = new[] { mode } },
        });
        File.WriteAllText(Path.Combine(folder.FullName, id + ".md"), $"---\n{metadata}\n---\n{body}\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
