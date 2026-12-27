using System.Net;
using System.Net.Http.Json;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The card-writing guide (AGT-4726): one rule block for authoring task
/// launches, team member and one-shot author prompts and the read endpoint, with an
/// optional project addition appended after the platform default.
/// </summary>
public sealed class CardWritingGuideTests : IDisposable
{
    private const string Heading = "### Writing a card";
    private readonly string _root = Directory.CreateTempSubdirectory("card-writing-guide-").FullName;

    private string Repository => Path.Combine(_root, "repository");

    [Theory]
    [InlineData(TaskModes.Concept, true)]
    [InlineData(TaskModes.Planning, true)]
    [InlineData(TaskModes.Coding, false)]
    [InlineData(TaskModes.Research, false)]
    public void Launch_prompt_contains_the_guide_once_only_for_authoring_modes(string mode, bool authoring)
    {
        foreach (var cli in new[] { CliTypes.Claude, CliTypes.Codex })
        {
            var launch = Prepare(mode, cli, "## Goal\n\nShape the next slices.");
            Assert.Equal(authoring ? 1 : 0, Count(launch.LaunchPrompt, Heading));
            var receipt = Assert.Single(launch.Report.RuleBlocks, rule => rule.Id == CardWritingGuide.Id);
            Assert.Equal(authoring ? "included" : "skipped", receipt.Decision);
            Assert.Equal("platform-default", receipt.Source);
        }
    }

    [Fact]
    public void Launch_prompt_appends_the_project_addition_after_the_default()
    {
        WriteAddition("1.2.0", "#### Studio specifics\n\nName the Studio area of every slice.");
        var launch = Prepare(TaskModes.Concept, CliTypes.Claude, "Write the Dossier.");

        Assert.Equal(1, Count(launch.LaunchPrompt, Heading));
        Assert.Equal(1, Count(launch.LaunchPrompt, "Name the Studio area of every slice."));
        Assert.True(launch.LaunchPrompt.IndexOf("#### Checklist", StringComparison.Ordinal)
            < launch.LaunchPrompt.IndexOf("#### Studio specifics", StringComparison.Ordinal));
        var receipts = launch.Report.RuleBlocks.Where(rule => rule.Id == CardWritingGuide.Id).ToArray();
        Assert.Equal(2, receipts.Length);
        Assert.Equal(("1.1.0+project.1.2.0", "platform-default", "included"),
            (receipts[0].Version, receipts[0].Source, receipts[0].Decision));
        Assert.Equal(("1.2.0", "project", "included", PromptRuleCatalogue.ProjectAddition),
            (receipts[1].Version, receipts[1].Source, receipts[1].Decision, receipts[1].Reason));
        Assert.DoesNotContain(launch.Report.RuleWarnings, warning => warning.Code == "duplicate-id");

        var coding = Prepare(TaskModes.Coding, CliTypes.Claude, "Change the parser.");
        Assert.DoesNotContain("Name the Studio area of every slice.", coding.LaunchPrompt);
    }

    [Fact]
    public void Read_returns_the_default_alone_and_with_the_addition_and_tracks_changes()
    {
        var platform = CardWritingGuide.Read(PromptRuleCatalogue.Default, PromptRuleCatalogue.ReadCheckout(Repository));
        Assert.Equal(("1.1.0", "1.1.0", null, null),
            (platform.Version, platform.PlatformVersion, platform.ProjectVersion, platform.ProjectSourcePath));
        Assert.Equal("Writing a card", platform.Heading);
        Assert.Contains("#### Rules", platform.Markdown);
        Assert.StartsWith("1. Does the summary", platform.ChecklistMarkdown);
        Assert.DoesNotContain("####", platform.ChecklistMarkdown);
        Assert.Matches("^[a-f0-9]{64}$", platform.Hash);

        WriteAddition("1.0.0", "Name the Studio area of every slice.");
        var first = CardWritingGuide.Read(PromptRuleCatalogue.Default, PromptRuleCatalogue.ReadCheckout(Repository));
        Assert.Equal(("1.1.0+project.1.0.0", "1.0.0", ".agent-studio/prompt-rules/card-writing-guide.md"),
            (first.Version, first.ProjectVersion, first.ProjectSourcePath));
        Assert.StartsWith(platform.Markdown, first.Markdown, StringComparison.Ordinal);
        Assert.EndsWith("Name the Studio area of every slice.", first.Markdown, StringComparison.Ordinal);
        Assert.NotEqual(platform.Hash, first.Hash);

        WriteAddition("1.1.0", "Name the Studio area and the owning team member of every slice.");
        var second = CardWritingGuide.Read(PromptRuleCatalogue.Default, PromptRuleCatalogue.ReadCheckout(Repository));
        Assert.Equal("1.1.0+project.1.1.0", second.Version);
        Assert.NotEqual(first.Hash, second.Hash);
        Assert.Equal(second.Hash, CardWritingGuide.Read(PromptRuleCatalogue.Default, PromptRuleCatalogue.ReadCheckout(Repository)).Hash);
    }

    [Fact]
    public void Invalid_addition_leaves_the_default_alone_with_a_warning()
    {
        // An addition inherits heading and selectors; declaring its own is rejected.
        var folder = Directory.CreateDirectory(Path.Combine(Repository, RuntimeAssetContracts.PromptRuleFolder));
        File.WriteAllText(Path.Combine(folder.FullName, "card-writing-guide.md"),
            "---\n{\"schemaVersion\":1,\"id\":\"card-writing-guide\",\"version\":\"1.0.0\",\"heading\":\"Replace\"}\n---\nReplaced.\n");

        var guide = CardWritingGuide.Read(PromptRuleCatalogue.Default, PromptRuleCatalogue.ReadCheckout(Repository));
        Assert.Equal("1.1.0", guide.Version);
        Assert.DoesNotContain("Replaced.", guide.Markdown);
        Assert.Contains(guide.Warnings, warning => warning.Code == "invalid-project-rule");

        var launch = Prepare(TaskModes.Concept, CliTypes.Claude, "Write the Dossier.");
        Assert.Equal(1, Count(launch.LaunchPrompt, Heading));
        Assert.Contains(launch.Report.RuleBlocks, rule => rule is
            { Id: CardWritingGuide.Id, Source: "project", Decision: "skipped", Reason: "invalid-project-rule" });
    }

    [Fact]
    public void Oversized_addition_is_skipped_and_the_default_still_applies()
    {
        WriteAddition("1.0.0", new string('x', 11_000));
        var launch = Prepare(TaskModes.Concept, CliTypes.Claude, "Write the Dossier.");

        Assert.Equal(1, Count(launch.LaunchPrompt, Heading));
        Assert.DoesNotContain(new string('x', 100), launch.LaunchPrompt);
        Assert.Contains(launch.Report.RuleBlocks, rule => rule is
            { Id: CardWritingGuide.Id, Source: "platform-default", Version: "1.1.0", Decision: "included" });
        Assert.Contains(launch.Report.RuleBlocks, rule => rule is
            { Id: CardWritingGuide.Id, Source: "project", Decision: "skipped", Reason: "rule-character-limit" });
        Assert.Contains(launch.Report.RuleWarnings, warning => warning is
            { Code: "rule-character-limit", SourcePath: ".agent-studio/prompt-rules/card-writing-guide.md" });
    }

    [Fact]
    public void Author_render_contains_the_guide_once_with_the_project_addition()
    {
        Assert.Equal(1, Count(CardWritingGuide.Render(PromptRuleCatalogue.Default, null), Heading));
        WriteAddition("1.0.0", "Name the Studio area of every slice.");
        var rendered = CardWritingGuide.Render(PromptRuleCatalogue.Default, PromptRuleCatalogue.ReadCheckout(Repository));
        Assert.Equal(1, Count(rendered, Heading));
        Assert.Contains("Name the Studio area of every slice.", rendered);
        Assert.Contains("shortVersion", rendered);
        Assert.Contains("280 characters", rendered);
        // Coding-only and launch-only rules do not declare the author role.
        Assert.DoesNotContain("### Waiting for builds and tests", rendered);
    }

    [Fact]
    public async Task Endpoint_returns_the_effective_guide_of_a_project()
    {
        var storage = Path.Combine(_root, "workspace", "demo");
        Directory.CreateDirectory(storage);
        Directory.CreateDirectory(Path.Combine(Repository, ".git"));
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:Profile"] = "local",
                ["TaskRepository"] = Path.Combine(_root, "workspace"),
                ["WatchPaths:0:Name"] = "Demo",
                ["WatchPaths:0:Path"] = storage,
                ["WatchPaths:0:RootPath"] = Repository,
                ["WatchPaths:0:RepositoryPath"] = Repository,
            }));
            builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        var platform = await client.GetFromJsonAsync<CardWritingGuideResponse>("/api/projects/Demo/card-writing-guide");
        Assert.Equal(("1.1.0", null), (platform!.Version, platform.ProjectVersion));

        WriteAddition("2.0.0", "Name the Studio area of every slice.");
        var extended = await client.GetFromJsonAsync<CardWritingGuideResponse>("/api/projects/Demo/card-writing-guide");
        Assert.Equal(("1.1.0+project.2.0.0", "2.0.0"), (extended!.Version, extended.ProjectVersion));
        Assert.NotEqual(platform.Hash, extended.Hash);
        Assert.EndsWith("Name the Studio area of every slice.", extended.Markdown, StringComparison.Ordinal);

        using var unknown = await client.GetAsync("/api/projects/Unknown/card-writing-guide");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    private PromptEnrichmentPreparation Prepare(string mode, string cli, string brief)
    {
        var task = new TaskInfo
        {
            Id = "guide-" + Guid.NewGuid().ToString("N"),
            ProjectName = "Guide project",
            FolderPath = Path.Combine(_root, "tasks", Guid.NewGuid().ToString("N")),
            Mode = mode,
            State = TaskStates.Ready,
        };
        return new PromptEnrichmentService(TokenTestServices.Pricing(), NullLogger<PromptEnrichmentService>.Instance)
            .Prepare(task, brief, null, enabledOverride: false, repositoryRootOverride: Repository, launchCli: cli);
    }

    private void WriteAddition(string version, string body)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Repository, RuntimeAssetContracts.PromptRuleFolder));
        File.WriteAllText(Path.Combine(folder.FullName, "card-writing-guide.md"),
            $"---\n{{\"schemaVersion\":1,\"id\":\"card-writing-guide\",\"version\":\"{version}\"}}\n---\n{body}\n");
    }

    private static int Count(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
