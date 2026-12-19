using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4822: a coding run on a card checkout whose own
/// <c>.agent-studio/project.yml</c> is invalid is prepared with the integration
/// target's valid definition, so the agent round that repairs the file can run.
/// An invalid target keeps the refusal, and a compatibility issue keeps its own
/// platform-first refusal.
/// </summary>
public sealed class CardDefinitionFallbackPreparationTests : IDisposable
{
    private const string InvalidCard = """
        schemaVersion: 1
        stack: [shell]
        commands:
          build: []
          test: []
          lint: []
        """;

    private const string ValidTarget = """
        schemaVersion: 1
        stack: [shell]
        commands:
          prepare: .agent-studio/prepare
          build: []
          test: []
          lint: []
        """;

    private const string TargetSha = "0123456789abcdef0123456789abcdef01234567";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "card-definition-" + Guid.NewGuid().ToString("N"));
    private string Workspace => Path.Combine(_root, "repo");
    private string Marker => Path.Combine(Workspace, "prepared");

    public CardDefinitionFallbackPreparationTests()
    {
        Directory.CreateDirectory(Path.Combine(Workspace, ".agent-studio"));
        File.WriteAllText(Path.Combine(Workspace, ".agent-studio", "prepare"), """
            #!/bin/sh
            set -eu
            printf ready > prepared
            """);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Invalid_card_definition_with_a_valid_target_runs_with_the_target_definition()
    {
        WriteCard(InvalidCard);
        var log = new List<string>();

        var result = await PrepareAsync(Target(ValidTarget), log.Add);

        Assert.True(result.Succeeded, result.FailureReason ?? result.Output);
        Assert.Equal("ready", File.ReadAllText(Marker));
        var fallback = Assert.IsType<ProjectDefinitionFallback>(result.DefinitionFallback);
        Assert.True(fallback.Applied);
        Assert.Equal("refs/heads/develop", fallback.TargetRef);
        Assert.Equal(TargetSha, fallback.TargetSha);
        Assert.Contains(fallback.CardIssues, issue => issue.Code == "prepare-path-invalid");
        Assert.StartsWith(ProjectDefinitionIssueText.InvalidPrefix, fallback.CardIssueText);
        Assert.Contains("[prepare-path-invalid]", fallback.CardIssueText);
        Assert.Contains(log, line => line.StartsWith("project-definition-fallback", StringComparison.Ordinal)
                                     && line.Contains(TargetSha, StringComparison.Ordinal));
        ProjectPreparationExecutor.ReleaseRunRoot(result);
    }

    [Fact]
    public async Task Invalid_card_and_invalid_target_definition_keep_the_refusal()
    {
        WriteCard(InvalidCard);

        var result = await PrepareAsync(Target(InvalidCard), log: null);

        Assert.False(result.Succeeded);
        Assert.Equal(PreparationFailureKind.Definition, result.FailureKind);
        Assert.Equal("definition:invalid", result.FailureSignature);
        Assert.Contains("[prepare-path-invalid]", result.FailureReason);
        Assert.False(File.Exists(Marker));
        var fallback = Assert.IsType<ProjectDefinitionFallback>(result.DefinitionFallback);
        Assert.False(fallback.Applied);
        Assert.Contains(fallback.TargetIssues, issue => issue.Code == "prepare-path-invalid");
    }

    [Fact]
    public async Task A_target_definition_missing_its_own_prepare_script_at_its_commit_is_not_valid()
    {
        WriteCard(InvalidCard);

        var result = await PrepareAsync(
            new ProjectDefinitionTarget("refs/heads/develop", TargetSha, ValidTarget, _ => false), log: null);

        Assert.False(result.Succeeded);
        Assert.False(File.Exists(Marker));
        Assert.Contains(result.DefinitionFallback!.TargetIssues, issue => issue.Code == "prepare-script-missing");
    }

    [Fact]
    public async Task A_compatibility_issue_on_the_card_keeps_its_platform_first_refusal()
    {
        WriteCard(ValidTarget + "\nfutureStageResources: []\n");

        var result = await PrepareAsync(Target(ValidTarget), log: null);

        Assert.False(result.Succeeded);
        Assert.Null(result.DefinitionFallback);
        Assert.StartsWith(ProjectDefinitionIssueText.Incompatibility, result.FailureReason);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task Without_an_offered_target_the_refusal_is_unchanged()
    {
        WriteCard(InvalidCard);

        var result = await PrepareAsync(integrationTarget: null, log: null);

        Assert.False(result.Succeeded);
        Assert.Equal("definition:invalid", result.FailureSignature);
        Assert.Null(result.DefinitionFallback);
    }

    private static ProjectDefinitionTarget Target(string yaml)
        => new("refs/heads/develop", TargetSha, yaml, path => path == ProjectPreparationPaths.Script);

    private void WriteCard(string yaml)
        => File.WriteAllText(Path.Combine(Workspace, ".agent-studio", "project.yml"), yaml);

    private Task<ProjectPreparationResult> PrepareAsync(ProjectDefinitionTarget? integrationTarget, Action<string>? log)
        => ProjectPreparationExecutor.RunAsync(
            Workspace, Path.Combine(_root, "cache"), Path.Combine(_root, "manifest.json"), "card-sha", log,
            TimeSpan.FromMinutes(1), CancellationToken.None, integrationTarget: integrationTarget);
}
