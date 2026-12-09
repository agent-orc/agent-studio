using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-4822: a coding claim on a card branch whose own definition is invalid
/// runs with the integration target's valid definition, opens its prompt with
/// the repair, and otherwise releases as <c>card-definition-invalid</c>, not as
/// a runner environment failure.
/// </summary>
public sealed class CardDefinitionRepairRoundTests : IDisposable
{
    private const string InvalidCard = """
        schemaVersion: 1
        stack: [shell]
        commands:
          build: []
        """;

    private const string ValidTarget = """
        schemaVersion: 1
        stack: [shell]
        commands:
          prepare: .agent-studio/prepare
        """;

    private const string TargetSha = "89abcdef0123456789abcdef0123456789abcdef";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "card-definition-round-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Invalid_card_definition_is_prepared_with_the_target_definition_read_on_demand()
    {
        var workspace = Workspace(InvalidCard);
        var reads = 0;

        var result = await Prepare(workspace, _ =>
        {
            reads++;
            return Task.FromResult<ProjectDefinitionTarget?>(
                new("refs/heads/develop", TargetSha, ValidTarget, path => path == ProjectPreparationPaths.Script));
        });

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(1, reads);
        Assert.True(File.Exists(Path.Combine(workspace.RepoPath, "prepared")));
        Assert.True(result.DefinitionFallback!.Applied);
        Assert.False(RemoteTaskRunner.IsCardDefinitionRefusal(result));
        ProjectPreparationExecutor.ReleaseRunRoot(result);
    }

    [Fact]
    public async Task A_valid_card_definition_never_reads_the_target()
    {
        var workspace = Workspace(ValidTarget);

        var result = await Prepare(workspace, _ => throw new InvalidOperationException("target read"));

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Null(result.DefinitionFallback);
        ProjectPreparationExecutor.ReleaseRunRoot(result);
    }

    [Fact]
    public async Task Both_definitions_invalid_refuse_as_a_card_fault_naming_both()
    {
        var workspace = Workspace(InvalidCard);

        var result = await Prepare(workspace, _ => Task.FromResult<ProjectDefinitionTarget?>(
            new("refs/heads/develop", TargetSha, InvalidCard, _ => true)));

        Assert.False(result.Succeeded);
        Assert.False(File.Exists(Path.Combine(workspace.RepoPath, "prepared")));
        Assert.True(RemoteTaskRunner.IsCardDefinitionRefusal(result));
        var detail = RemoteTaskRunner.CardDefinitionRefusalDetail(result, "495a07522f");
        Assert.StartsWith("Card branch at 495a07522f: " + ProjectDefinitionIssueText.InvalidPrefix, detail);
        Assert.Contains("[prepare-path-invalid]", detail);
        Assert.Contains($"refs/heads/develop at {TargetSha} is invalid too", detail);
        Assert.DoesNotContain("runner environment", detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_unreadable_target_keeps_the_refusal_as_a_card_fault()
    {
        var workspace = Workspace(InvalidCard);

        var result = await Prepare(workspace, _ => Task.FromResult<ProjectDefinitionTarget?>(null));

        Assert.True(RemoteTaskRunner.IsCardDefinitionRefusal(result));
        Assert.Null(result.DefinitionFallback);
        Assert.Contains("No integration target definition was available",
            RemoteTaskRunner.CardDefinitionRefusalDetail(result, null));
    }

    [Fact]
    public async Task A_compatibility_refusal_is_not_a_card_definition_refusal()
    {
        var workspace = Workspace(ValidTarget + "\nfutureStageResources: []\n");

        var result = await Prepare(workspace, _ => throw new InvalidOperationException("target read"));

        Assert.False(result.Succeeded);
        Assert.False(RemoteTaskRunner.IsCardDefinitionRefusal(result));
    }

    [Fact]
    public void Repair_preface_opens_the_round_prompt_with_the_file_issue_text_and_both_shas()
    {
        var issues = new[]
        {
            new ProjectDefinitionIssue("stages[4]", "stage-invalid",
                "Each stage must bind a distinct command from its declared command list.", 254),
        };
        var fallback = new ProjectDefinitionFallback("refs/heads/develop", TargetSha, issues, []);

        var prompt = RemoteRunPrompt.CardDefinitionRepairPreface(fallback, "495a07522f")
                     + RemoteRunPrompt.Build("Split the backend tests.");

        Assert.StartsWith("## First: repair `.agent-studio/project.yml`", prompt);
        var issueText = ProjectDefinitionIssueText.RefusalReason(issues);
        Assert.Contains(issueText, prompt);
        Assert.True(prompt.IndexOf(issueText, StringComparison.Ordinal)
                    < prompt.IndexOf("Split the backend tests.", StringComparison.Ordinal));
        Assert.Contains("commit 495a07522f", prompt);
        Assert.Contains(TargetSha, prompt);

        var timeline = RemoteRunPrompt.CardDefinitionSubstitutionEvent(fallback, "495a07522f");
        Assert.Contains("cardSha=495a07522f", timeline);
        Assert.Contains($"targetSha={TargetSha}", timeline);
        Assert.Contains("stages[4] (line 254) [stage-invalid]", timeline);
    }

    [Fact]
    public async Task Target_definition_is_read_from_the_integration_tracking_ref_with_its_own_files()
    {
        var options = RunnerOptionsFixture.WithSlots(1, 1, workDir: _root);
        var workspace = new GitWorkspace(options, "card-definition", _ => { }, defaultBranch: "develop");
        var repo = workspace.RepoPath;
        Directory.CreateDirectory(Path.Combine(repo, ".agent-studio"));
        await Git(repo, "init", "-q");
        File.WriteAllText(Path.Combine(repo, ".agent-studio", "project.yml"), ValidTarget);
        File.WriteAllText(Path.Combine(repo, ".agent-studio", "prepare"), "#!/bin/sh\n");
        await Git(repo, "add", ".");
        await Git(repo, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", "target");
        var sha = (await Git(repo, "rev-parse", "HEAD")).Trim();
        await Git(repo, "update-ref", "refs/remotes/origin/develop", sha);
        File.WriteAllText(Path.Combine(repo, ".agent-studio", "project.yml"), InvalidCard);

        var target = await workspace.ReadIntegrationTargetDefinitionAsync(CancellationToken.None);

        Assert.NotNull(target);
        Assert.Equal("refs/heads/develop", target.Ref);
        Assert.Equal(sha, target.Sha);
        Assert.Contains("prepare: .agent-studio/prepare", target.Yaml);
        Assert.True(target.RepositoryFileExists!(ProjectPreparationPaths.Script));
        Assert.True(ProjectDefinitionReader.Parse(target.Yaml, target.RepositoryFileExists).IsValid);
    }

    private GitWorkspace Workspace(string definition)
    {
        var options = RunnerOptionsFixture.WithSlots(1, 1, workDir: _root);
        var workspace = new GitWorkspace(options, "card-definition", _ => { });
        var config = Path.Combine(workspace.RepoPath, ".agent-studio");
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "project.yml"), definition);
        File.WriteAllText(Path.Combine(config, "prepare"), "#!/bin/sh\nset -eu\ntouch prepared\n");
        return workspace;
    }

    private async Task<ProjectPreparationResult> Prepare(
        GitWorkspace workspace, Func<CancellationToken, Task<ProjectDefinitionTarget?>> readTarget)
        => Assert.IsType<ProjectPreparationResult>(await RemoteTaskRunner.RunProjectPreparationAsync(
            workspace, null, false, Path.Combine(_root, "results"), null, _ => { }, CancellationToken.None,
            readIntegrationTarget: readTarget));

    private static async Task<string> Git(string directory, params string[] arguments)
    {
        var result = await ProcessRunner.RunAsync("git", arguments, directory);
        Assert.True(result.Success, result.StdErr);
        return result.StdOut;
    }
}
