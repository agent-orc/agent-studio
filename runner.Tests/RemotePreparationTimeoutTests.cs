using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-4997 (inventory PRE-46): remote coding checkout preparation uses the
/// project's declared <c>preparation.timeoutSeconds</c>, bounded by the host
/// upper limit, and 20 minutes when nothing is declared. The cases run the real
/// <see cref="RemoteTaskRunner.RunProjectPreparationAsync"/> path.
/// </summary>
public sealed class RemotePreparationTimeoutTests : IDisposable
{
    private const string Head = """
        schemaVersion: 1
        stack: [shell]
        commands:
          prepare: .agent-studio/prepare
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "remote-prepare-timeout-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Remote_preparation_without_a_declaration_keeps_twenty_minutes()
    {
        var log = new List<string>();

        var result = await Prepare(Workspace(Head), log.Add);

        Assert.True(result.Succeeded, result.FailureReason ?? result.Output);
        Assert.Equal(TimeSpan.FromMinutes(20), result.Timeout);
        Assert.Contains(log, line => line.StartsWith("project-prepare started", StringComparison.Ordinal)
                                     && line.EndsWith("timeout=1200s", StringComparison.Ordinal));
        ProjectPreparationExecutor.ReleaseRunRoot(result);
    }

    [Fact]
    public async Task Remote_preparation_applies_the_declared_timeout()
    {
        var workspace = Workspace(Head + "\npreparation:\n  timeoutSeconds: 1\n", "#!/bin/sh\nsleep 30\n");

        var result = await Prepare(workspace);

        Assert.False(result.Succeeded);
        Assert.Equal(TimeSpan.FromSeconds(1), result.Timeout);
        Assert.Equal(PreparationFailureKind.Timeout, result.FailureKind);
        Assert.Equal("prepare:timeout", result.FailureSignature);
    }

    [Fact]
    public async Task Remote_preparation_clamps_a_declared_timeout_above_the_host_limit()
    {
        var result = await Prepare(Workspace(Head + "\npreparation:\n  timeoutSeconds: 86400\n"));

        Assert.True(result.Succeeded, result.FailureReason ?? result.Output);
        Assert.Equal(TimeSpan.FromHours(2), result.Timeout);
        ProjectPreparationExecutor.ReleaseRunRoot(result);
    }

    [Fact]
    public async Task Remote_preparation_with_the_target_fallback_applies_the_target_declaration()
    {
        var workspace = Workspace("schemaVersion: 1\nstack: [shell]\ncommands:\n  build: []\n");

        var result = await Prepare(workspace, readTarget: _ => Task.FromResult<ProjectDefinitionTarget?>(new(
            "refs/heads/develop", "89abcdef0123456789abcdef0123456789abcdef",
            Head + "\npreparation:\n  timeoutSeconds: 900\n", path => path == ProjectPreparationPaths.Script)));

        Assert.True(result.Succeeded, result.FailureReason ?? result.Output);
        Assert.True(result.DefinitionFallback!.Applied);
        Assert.Equal(TimeSpan.FromMinutes(15), result.Timeout);
        ProjectPreparationExecutor.ReleaseRunRoot(result);
    }

    private GitWorkspace Workspace(string definition, string script = "#!/bin/sh\nset -eu\ntouch prepared\n")
    {
        var options = RunnerOptionsFixture.WithSlots(1, 1, workDir: _root);
        var workspace = new GitWorkspace(options, "prepare-timeout", _ => { });
        var config = Path.Combine(workspace.RepoPath, ".agent-studio");
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "project.yml"), definition);
        File.WriteAllText(Path.Combine(config, "prepare"), script);
        return workspace;
    }

    private async Task<ProjectPreparationResult> Prepare(GitWorkspace workspace, Action<string>? log = null,
        Func<CancellationToken, Task<ProjectDefinitionTarget?>>? readTarget = null)
        => Assert.IsType<ProjectPreparationResult>(await RemoteTaskRunner.RunProjectPreparationAsync(
            workspace, false, Path.Combine(_root, "results"), null, log ?? (_ => { }), CancellationToken.None,
            readIntegrationTarget: readTarget));
}
