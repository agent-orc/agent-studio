using AgentStudio.Git;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// An integration rollback (<c>reset</c>, <c>clean</c>) gets the default budget
/// and, after a timeout, exactly one retry with a 120-second budget. The
/// commands run on the scripted transport of <see cref="GitServiceTestBuilder"/>.
/// </summary>
public sealed class GitServiceRollbackRetryTests : IDisposable
{
    private readonly GitServiceTestBuilder _builder = new();
    private readonly WarningLog _log = new();

    public void Dispose() => _builder.Dispose();

    [Fact]
    public void TimedOutRollback_RetriesExactlyOnceWithLongerBudget()
    {
        var worktree = _builder.CreateDirectory("integration");
        var git = Service(call => call.Timeout == GitCommandRunner.DefaultTimeout
            ? ScriptedGitCommandTransport.TimedOut()
            : ScriptedGitCommandTransport.Exit(0, "HEAD is now at abc1234\n", "warning: kept\n"));

        var (output, error, code) = git.RollbackGitArgs(worktree, "reset", "--hard", "abc1234");

        var calls = _builder.Transport.Calls;
        Assert.Equal([TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120)], calls.Select(call => call.Timeout));
        Assert.All(calls, call =>
        {
            Assert.Equal(["reset", "--hard", "abc1234"], call.Arguments);
            Assert.Equal(worktree, call.WorkingDirectory);
            Assert.Null(call.Stdin);
            Assert.False(call.StartInfo.RedirectStandardInput);
            Assert.False(call.CancellationToken.CanBeCanceled, "A rollback must not be cancellable.");
        });
        Assert.Equal(("HEAD is now at abc1234\n", "warning: kept\n", 0), (output, error, code));
        Assert.Single(_log.Warnings);
    }

    [Fact]
    public void FailedSecondRollback_DoesNotRetryAgain()
    {
        var worktree = _builder.CreateDirectory("integration");
        var git = Service(_ => ScriptedGitCommandTransport.TimedOut());

        var (output, error, code) = git.RollbackGitArgs(worktree, "clean", "-fd", "-e", "node_modules");

        Assert.Equal(2, _builder.Transport.Calls.Count);
        Assert.Equal(["clean", "-fd", "-e", "node_modules"], _builder.Transport.Calls[1].Arguments);
        Assert.Equal(("", "git operation timed out", -1), (output, error, code));
        Assert.Single(_log.Warnings);
    }

    [Fact]
    public void FailedRollbackWithoutTimeout_IsNotRetried()
    {
        var worktree = _builder.CreateDirectory("integration");
        var git = Service(_ => ScriptedGitCommandTransport.Exit(128, "", "fatal: bad revision\n"));

        var (output, error, code) = git.RollbackGitArgs(worktree, "reset", "--hard", "missing");

        var call = Assert.Single(_builder.Transport.Calls);
        Assert.Equal(TimeSpan.FromSeconds(30), call.Timeout);
        Assert.Equal(("", "fatal: bad revision\n", 128), (output, error, code));
        Assert.Empty(_log.Warnings);
    }

    [Fact]
    public void Rollback_runs_against_a_real_temporary_repository()
    {
        var repo = _builder.CreateRepository();
        var seed = GitServiceTestBuilder.RunFixtureGit(repo, "rev-parse", "HEAD").Trim();
        File.WriteAllText(Path.Combine(repo, "README.md"), "changed");
        var git = Service(script: null);

        var (_, error, code) = git.RollbackGitArgs(repo, "reset", "--hard", seed);

        Assert.True(code == 0, error);
        Assert.Equal("seed", File.ReadAllText(Path.Combine(repo, "README.md")));
        Assert.Equal("reset", Assert.Single(_builder.Transport.Calls).Command);
    }

    private GitService Service(Func<GitCommandCall, GitProcessResult?>? script)
    {
        if (script is not null) _builder.WithScript(script, passThrough: false);
        return _builder.WithLogger(_log).Build();
    }

    private sealed class WarningLog : ILogger<GitService>
    {
        private readonly Lock _gate = new();
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_gate) return [.. _warnings];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning) return;
            lock (_gate) _warnings.Add(formatter(state, exception));
        }
    }
}
