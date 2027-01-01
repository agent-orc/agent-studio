using AgentStudio.Git;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Contract of <see cref="GitCommandRunner"/>: how it builds a Git command,
/// which budget it passes, and that cancellation and the
/// stdout/stderr/exit-code result reach the caller unchanged.
/// </summary>
public sealed class GitCommandRunnerTests : IDisposable
{
    private readonly GitServiceTestBuilder _builder = new();

    public void Dispose() => _builder.Dispose();

    [Fact]
    public void Argument_list_is_passed_verbatim_with_stdin_environment_and_cancellation()
    {
        var transport = new ScriptedGitCommandTransport(_ => ScriptedGitCommandTransport.Exit(3, "out\n", "err\n"),
            passThrough: false);
        var runner = new GitCommandRunner(null, transport);
        using var cancellation = new CancellationTokenSource();

        var (output, error, code) = runner.RunGitArgs("/work tree", ["commit", "-F", "-", "--", "a file.txt"],
            stdin: "message", environment: new Dictionary<string, string?>
            {
                ["GIT_AUTHOR_NAME"] = "Studio",
                ["GIT_DIR"] = null,
            }, cancellation.Token);

        var call = Assert.Single(transport.Calls);
        Assert.Equal("git", call.StartInfo.FileName);
        Assert.Equal(["commit", "-F", "-", "--", "a file.txt"], call.StartInfo.ArgumentList);
        Assert.Equal("/work tree", call.WorkingDirectory);
        Assert.Equal("message", call.Stdin);
        Assert.True(call.StartInfo.RedirectStandardInput);
        Assert.True(call.StartInfo.RedirectStandardOutput);
        Assert.True(call.StartInfo.RedirectStandardError);
        Assert.False(call.StartInfo.UseShellExecute);
        Assert.Equal("Studio", call.Environment("GIT_AUTHOR_NAME"));
        Assert.False(call.StartInfo.Environment.ContainsKey("GIT_DIR"));
        Assert.Equal(GitCommandRunner.DefaultTimeout, call.Timeout);
        Assert.Equal(cancellation.Token, call.CancellationToken);
        Assert.Equal(("out\n", "err\n", 3), (output, error, code));
    }

    [Fact]
    public void Readonly_command_disables_optional_locks_and_keeps_the_argument_string()
    {
        var transport = new ScriptedGitCommandTransport(_ => ScriptedGitCommandTransport.Ok(), passThrough: false);
        var runner = new GitCommandRunner(null, transport);

        runner.RunGitReadonly("/repo", "status --porcelain=v1 -z");
        runner.RunGit("/repo", "status --porcelain=v1 -z");

        var calls = transport.Calls;
        Assert.Equal("0", calls[0].Environment("GIT_OPTIONAL_LOCKS"));
        Assert.Null(calls[1].Environment("GIT_OPTIONAL_LOCKS"));
        Assert.All(calls, call =>
        {
            Assert.Equal("status --porcelain=v1 -z", call.StartInfo.Arguments);
            Assert.Equal(["status", "--porcelain=v1", "-z"], call.Arguments);
            Assert.False(call.StartInfo.RedirectStandardInput);
            Assert.False(call.CancellationToken.CanBeCanceled);
        });
    }

    [Fact]
    public void Failure_kind_is_reported_as_the_exit_code_and_standard_error_of_the_tuple()
    {
        var transport = new ScriptedGitCommandTransport(_ => ScriptedGitCommandTransport.Cancelled(), passThrough: false);
        var runner = new GitCommandRunner(null, transport);

        Assert.Equal(("", "git operation cancelled", -1), runner.RunGitArgs("/repo", ["fetch", "origin"]));
    }

    [Theory]
    [InlineData(null, null, 30, 300)]
    [InlineData("45", "600", 45, 600)]
    [InlineData("0", "5", 1, 30)]
    [InlineData("5000", "99999", 900, 3600)]
    public void Configured_integration_budgets_are_clamped(
        string? commandSeconds, string? catchUpSeconds, int expectedCommand, int expectedCatchUp)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GitNetwork:IntegrationCommandTimeoutSeconds"] = commandSeconds,
            ["GitNetwork:IntegrationFetchCatchUpTimeoutSeconds"] = catchUpSeconds,
        }).Build();
        var runner = new GitCommandRunner(config, new ScriptedGitCommandTransport());

        Assert.Equal(TimeSpan.FromSeconds(expectedCommand), runner.IntegrationCommandTimeout);
        Assert.Equal(TimeSpan.FromSeconds(expectedCatchUp), runner.IntegrationFetchCatchUpTimeout);
    }

    [Fact]
    public void Production_transport_reports_a_cancelled_command_without_throwing()
    {
        var repo = _builder.CreateRepository();
        var runner = new GitCommandRunner(null, GitProcessBoundaryTransport.Instance);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = runner.Run(GitCommandRunner.CreateStartInfo(repo, ["rev-parse", "HEAD"]), stdin: null,
            GitCommandRunner.DefaultTimeout, cancellation.Token);

        Assert.Equal(GitProcessFailureKind.Cancelled, result.FailureKind);
        Assert.False(result.Success);
    }

    [Fact]
    public void Production_transport_returns_stdout_stderr_and_exit_code_of_real_git()
    {
        var repo = _builder.CreateRepository();
        var runner = new GitCommandRunner(null, GitProcessBoundaryTransport.Instance);

        var head = runner.RunGitArgs(repo, ["rev-parse", "--abbrev-ref", "HEAD"]);
        var missing = runner.RunGitArgs(repo, ["rev-parse", "--verify", "refs/heads/absent"]);

        Assert.Equal(("main\n", "", 0), head);
        Assert.Equal(128, missing.Code);
        Assert.Contains("fatal", missing.Err);
        Assert.Equal("", missing.Out);
    }
}
