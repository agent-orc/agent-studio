using System.Text.Json;
using AgentStudio.Dispatch;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class RunSkillSelectorTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("run-skill-selector-").FullName;

    [Theory]
    [InlineData("coding", "frontend/src/app/x.component.scss|backend/Features/Tasks/Y.cs", "studio/angular|studio/dotnet|studio/design")]
    [InlineData("coding", "backend/Features/Tasks/Y.cs|Root.cs", "studio/dotnet")]
    [InlineData("concept", "frontend/**", "studio/design")]
    [InlineData("research", "frontend/src/app/x.component.scss|backend/Features/Tasks/Y.cs", "")]
    [InlineData("planning", "backend/Features/Tasks/Y.cs", "")]
    [InlineData("coding", "some/frontend/x.scss|/frontend/x.scss|../frontend/x.scss", "")]
    public void Path_forecast_and_mode_choose_the_prompt_bundle(string mode, string paths, string expected)
    {
        var selection = RunSkillSelector.Select("T-1", mode, Forecast(paths.Split('|')), []);
        Assert.Equal(expected.Split('|', StringSplitOptions.RemoveEmptyEntries),
            selection.Receipt.Candidates.Where(entry => entry.Reason == RunSkillSelection.Included)
                .Select(entry => entry.SkillId));
        Assert.Equal(5, selection.Receipt.Candidates.Count);
        Assert.Equal(["studio/operator", "studio/task-api"], selection.Receipt.Candidates
            .Where(entry => entry.Reason == "not-in-role").Select(entry => entry.SkillId));
    }

    [Fact]
    public void Undeclared_packages_are_excluded_from_initial_selection_and_delivery_extension()
    {
        var paths = new[] { "tools/studio-op/tools-contract.mjs", "docs/system/domains/tasks.md" };
        var selection = RunSkillSelector.Select("T-1", "coding", Forecast(paths), []);

        foreach (var id in new[] { "studio/operator", "studio/task-api" })
        {
            var package = selection.Packages.Single(package => package.SkillId == id);
            Assert.True(RunSkillPolicy.Matches(package, "coding", paths));
            Assert.False(string.IsNullOrWhiteSpace(package.Text));
            Assert.Equal("not-in-role", selection.Receipt.Candidates.Single(entry => entry.SkillId == id).Reason);
        }
        Assert.Empty(selection.PromptText);
        Assert.Empty(RunSkillPolicy.Delivery(selection, paths));

        // The same delivery check still extends a declared skill discovered in the diff.
        var extension = Assert.Single(RunSkillPolicy.Delivery(selection, [.. paths, "backend/Features/Tasks/Y.cs"]));
        Assert.Equal(("studio/dotnet", RunSkillSelection.Extension), (extension.SkillId, extension.Reason));
    }

    [Fact]
    public void Brief_paths_and_forecast_produce_an_audited_prompt_in_platform_rule_order()
    {
        var task = Card();
        var store = CreateDispatchStore(task, @"backend\Features\Tasks\Y.cs");
        var service = new PromptEnrichmentService(TokenTestServices.Pricing(),
            NullLogger<PromptEnrichmentService>.Instance, dispatch: store);
        const string authored = "Change `frontend/src/app/x.component.scss`. Review the prose terms UI and Angular.";
        var prepared = service.Prepare(task, authored, null, launchCli: "codex");
        var selection = RunSkillSelector.Bind(task, prepared.Skills!, "attempt-1");

        Assert.StartsWith(prepared.SkillPlatformRules!.TrimEnd(), prepared.LaunchPrompt);
        Assert.Contains(selection.Packages.Single(skill => skill.SkillId == "studio/design").Text!, prepared.LaunchPrompt);
        Assert.True(prepared.LaunchPrompt.IndexOf("## Developer skills", StringComparison.Ordinal)
                    < prepared.LaunchPrompt.IndexOf(authored, StringComparison.Ordinal));
        var file = Assert.Single(Directory.GetFiles(Path.Combine(_folder, "results")));
        using var json = JsonDocument.Parse(File.ReadAllText(file));
        var receipt = json.RootElement;
        Assert.Equal("attempt-1", receipt.GetProperty("attemptId").GetString());
        Assert.Equal("AGT-TEST", receipt.GetProperty("taskKey").GetString());
        Assert.Equal("developer", receipt.GetProperty("roleId").GetString());
        Assert.NotEmpty(receipt.GetProperty("roleRevision").GetString()!);
        Assert.NotEmpty(receipt.GetProperty("forecastId").GetString()!);
        Assert.Equal("base", receipt.GetProperty("forecastBaseSha").GetString());
        Assert.Equal("cited", receipt.GetProperty("forecastConfidence").GetString());
        Assert.All(receipt.GetProperty("candidates").EnumerateArray(), entry =>
        {
            var id = entry.GetProperty("skillId").GetString();
            Assert.Equal(id is "studio/operator" or "studio/task-api" ? "not-in-role" : "included",
                entry.GetProperty("reason").GetString());
            Assert.Equal("1.0.0", entry.GetProperty("version").GetString());
            Assert.Equal(64, entry.GetProperty("contentDigest").GetString()!.Length);
            Assert.True(entry.GetProperty("tokenCount").GetInt32() > 0);
        });
    }

    [Fact]
    public void Fix_round_reuses_first_selection_after_forecast_and_brief_change()
    {
        var task = Card();
        var store = CreateDispatchStore(task, "backend/Tasks/Y.cs");
        var service = new PromptEnrichmentService(TokenTestServices.Pricing(),
            NullLogger<PromptEnrichmentService>.Instance, dispatch: store);
        var first = RunSkillSelector.Bind(task, service.Prepare(task, "Implement the task.", null,
            launchCli: "codex").Skills!, "initial");
        store.Write(task.ProjectName, task.TaskKey, Forecast(["frontend/src/app/x.component.scss"]));
        var fix = RunSkillSelector.Bind(task, service.Prepare(task, "Fix frontend/src/app/x.component.scss.",
            null, launchCli: "codex", rulesOnly: true).Skills!, "review-fix");
        Assert.Equal(first.Receipt.SelectionId, fix.Receipt.SelectionId);
        Assert.Equal("review-fix", fix.Receipt.AttemptId);
        Assert.Equal(first.PromptText, fix.PromptText);
        Assert.Equal(new[] { "excluded-trigger", "included", "excluded-trigger", "not-in-role", "not-in-role" },
            fix.Receipt.Candidates.Select(entry => entry.Reason));
    }

    [Fact]
    public void Required_skill_over_budget_is_refused_by_gateway()
    {
        var candidates = RunSkillPolicy.ApplyBudget([
            new("studio/angular", "1.0.0", "digest", 5999, RunSkillSelection.Included),
            new("studio/dotnet", "1.0.0", "digest", 2, RunSkillSelection.Included),
        ]);
        Assert.Equal("omitted-budget", candidates[1].Reason);
        Assert.Equal("skill-context-overflow", AiOperatorDecisionGateway.AdmitSkillContext(candidates));
    }

    private TaskInfo Card() => new()
    {
        Id = "skill-test", FolderPath = _folder, ProjectName = "Studio", Key = "AGT-TEST",
        TaskKey = "Studio::skill-test", Mode = "coding",
    };

    private DispatchStore CreateDispatchStore(TaskInfo task, string forecastPath)
    {
        var store = new DispatchStore(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Dispatch:StoragePath"] = Path.Combine(_folder, "dispatch") }).Build());
        store.Write(task.ProjectName, task.TaskKey, Forecast([forecastPath]));
        return store;
    }

    private static TouchForecastV1 Forecast(string[] paths) =>
        new([], paths, [], [], "cited", "index-revision") { IntegrationTip = "base" };

    public void Dispose() => TestTempRoot.TryDelete(_folder);
}
