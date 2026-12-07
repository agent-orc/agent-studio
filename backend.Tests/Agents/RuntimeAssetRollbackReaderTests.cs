using AgentStudio.Prompts;
using AgentStudio.Projects;
using AgentStudio.Review;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class RuntimeAssetRollbackReaderTests
{
    [Fact]
    public void Retained_override_and_workspace_record_have_the_same_meaning_after_restart()
    {
        using var home = new TempWorkspace("runtime-asset-rollback");
        var fixtures = Path.Combine(RepositoryRoot.Find(), "backend.Tests/Fixtures/runtime-assets/rollback");
        var shipped = home.Directory("shipped");
        var overrides = home.Directory("overrides");
        const string prompt = RuntimePromptService.RunnerFreshStart;
        var defaultFile = Path.Combine(shipped, prompt);
        var overrideFile = Path.Combine(overrides, prompt);
        File.WriteAllText(defaultFile, "Original shipped prompt.");
        File.Copy(Path.Combine(fixtures, "prompt-override.md"), overrideFile);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = home.Path,
            ["WatchPaths:0:Name"] = "legacy-workspace",
            ["WatchPaths:0:Path"] = home.Path,
            ["PromptTemplates:RuntimePath"] = shipped,
            ["PromptTemplates:OverridePath"] = overrides,
        }).Build();

        RuntimePromptService OpenPrompts() => new(config, NullLogger<RuntimePromptService>.Instance);
        var values = new Dictionary<string, string?> { ["task_key"] = "legacy-card" };
        var running = OpenPrompts();
        var rendered = running.RenderUnrecorded(prompt, values);
        Assert.Equal("Installed override for legacy-card.", rendered.TrimEnd());
        var version = RuntimePromptService.ContentSha(File.ReadAllText(overrideFile));
        Assert.Equal(version, running.TryGetEffectiveVersion(prompt));

        File.WriteAllText(defaultFile, "Candidate shipped prompt.");
        File.Copy(Path.Combine(fixtures, "prompt-malformed.meta.json"), defaultFile + ".meta.json");
        var rolledOut = OpenPrompts();
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var metadata = new PromptReviewService(rolledOut, settings, NullLogger<PromptReviewService>.Instance);
        var review = metadata.GetSnapshot([prompt]).Reviews[prompt];
        Assert.Equal("needs-review", review!.Status);
        Assert.Equal("invalid-review-sidecar", Assert.Single(review.Findings).Code);
        Assert.Equal(rendered, rolledOut.RenderUnrecorded(prompt, values));

        File.WriteAllText(defaultFile, "Original shipped prompt.");
        File.Delete(overrideFile);
        Assert.Equal(rendered, running.RenderUnrecorded(prompt, values));
        Assert.Equal(rendered, rolledOut.RenderUnrecorded(prompt, values));
        Assert.Equal(version, rolledOut.TryGetEffectiveVersion(prompt));
        Assert.Equal("Original shipped prompt.", OpenPrompts().RenderUnrecorded(prompt, values));

        // A lane-folder record supplies state and a single sessionName. Neither
        // reader should rewrite it just to reconstruct the session chain.
        var record = Path.Combine(home.Directory(Path.Combine(TaskStates.Ready, "legacy-card")), "task.json");
        var original = File.ReadAllBytes(Path.Combine(fixtures, "legacy-task.json"));
        File.WriteAllBytes(record, original);
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var card = Assert.IsType<TaskInfo>(scanner.FindJob("legacy-card", home.Path));
        Assert.Equal("Legacy workspace card", card.Title);
        Assert.Equal(TaskStates.Ready, card.State);
        Assert.Equal("legacy-session", Assert.Single(card.SessionChain));
        Assert.Equal(original, File.ReadAllBytes(record));
    }
}
