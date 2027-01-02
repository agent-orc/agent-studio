using AgentRunner;
using Xunit;

namespace AgentRunner.Tests;

public sealed class RemoteEnvironmentPreparationRetryTests
{
    [Theory]
    [InlineData(true, false, false, false, false, true)]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(true, true, false, false, false, false)]
    [InlineData(true, false, true, false, false, false)]
    [InlineData(true, false, false, true, false, false)]
    [InlineData(true, false, false, false, true, false)]
    public void Unexpected_failure_spends_the_budget_only_during_an_active_start(
        bool preparing, bool leaseLost, bool stopRequested, bool shuttingDown, bool daemonStopping, bool expected)
        => Assert.Equal(expected, RemoteTaskRunner.ShouldReportPreparationFailure(
            preparing, leaseLost, stopRequested, shuttingDown, daemonStopping));

    // clock-independent: the timestamp is only a non-null process-start marker for a pure classification rule.
    [Theory]
    [InlineData(true, false, "claimed", null, false, true)]
    [InlineData(true, false, "launching", null, false, false)]
    [InlineData(true, false, "running", 42, true, false)]
    [InlineData(true, true, "claimed", null, false, false)]
    [InlineData(false, false, "claimed", null, false, false)]
    public void Only_a_durable_prelaunch_salvage_failure_uses_the_typed_release(
        bool durable, bool reattach, string phase, int? processId,
        bool processStarted, bool expected)
    {
        Assert.Equal(expected, RemoteTaskRunner.ShouldReleasePrelaunchSalvageFailure(
            durable, reattach, phase, processId,
            processStarted ? new DateTime(2026, 9, 27, 8, 0, 0, DateTimeKind.Utc) : null));
    }

    [Fact]
    public void Prelaunch_salvage_release_keeps_a_stable_fingerprint_when_branch_changes()
    {
        var first = new WorktreeSalvageException("/work/task", "salvage/run-1",
            new InvalidOperationException("fatal: permission denied"));
        var second = new WorktreeSalvageException("/work/task", "salvage/run-2",
            new InvalidOperationException("fatal: permission denied"));

        var one = RemoteTaskRunner.PrelaunchSalvageRelease(first, "runner-01");
        var two = RemoteTaskRunner.PrelaunchSalvageRelease(second, "runner-01");

        Assert.Equal("runner-salvage-failed", one.Outcome);
        Assert.Equal(one.Detail, two.Detail);
        Assert.Contains("fatal: permission denied", one.Detail);
        Assert.DoesNotContain("salvage/run-1", one.Detail);
    }

    [Fact]
    public void Disk_full_salvage_release_has_infrastructure_cause()
    {
        var failure = new WorktreeSalvageException("/work/task", "salvage/run-1",
            new IOException("index.lock write error. Out of diskspace"));
        var result = RemoteTaskRunner.PrelaunchSalvageRelease(failure, "runner-01");
        Assert.Equal("host-disk-full", result.Outcome);
        Assert.Contains("Out of diskspace", result.Detail);
    }

    [Fact]
    public void Disk_full_gate_write_has_a_distinct_infrastructure_class()
    {
        Assert.True(RunnerDiskWriteFailure.IsDiskFull(new IOException("No space left on device")));
        Assert.Equal("DiskFull", AgentStudio.TaskServer.Contracts.GateFailureClasses.DiskFull);
    }

    [Fact]
    public async Task Clone_or_worktree_failure_retries_three_times_then_escalates()
    {
        var attempts = 0;
        var logs = new List<string>();

        var failure = await Assert.ThrowsAsync<RemoteEnvironmentPreparationException>(() =>
            RemoteTaskRunner.RetryEnvironmentPreparationAsync<string>(
                _ =>
                {
                    attempts++;
                    throw new InvalidOperationException("clone authentication failed");
                },
                logs.Add,
                CancellationToken.None,
                (_, _) => Task.CompletedTask));

        Assert.Equal(RemoteTaskRunner.MaxEnvironmentPreparationAttempts, attempts);
        Assert.Equal(RemoteTaskRunner.MaxEnvironmentPreparationAttempts, failure.Attempts);
        Assert.Equal(RemoteTaskRunner.MaxEnvironmentPreparationAttempts, logs.Count);
        Assert.All(logs, line => Assert.Contains("remote-environment-preparation-failed", line));
    }

    [Theory]
    [InlineData(ContinuationBaseUnavailableException.Missing)]
    [InlineData(ContinuationBaseUnavailableException.Moved)]
    [InlineData(ContinuationBaseUnavailableException.Incomplete)]
    [InlineData(ContinuationBaseUnavailableException.Unreadable)]
    public async Task Unavailable_review_base_is_returned_without_retry_or_delay(string reason)
    {
        var attempts = 0;
        var delays = 0;
        var expected = new ContinuationBaseUnavailableException(reason, "refs/heads/result", new string('a', 40), null);
        var actual = await Assert.ThrowsAsync<ContinuationBaseUnavailableException>(() =>
            RemoteTaskRunner.RetryEnvironmentPreparationAsync<string>(
                _ => { attempts++; throw expected; }, _ => { }, CancellationToken.None,
                (_, _) => { delays++; return Task.CompletedTask; }));
        Assert.Same(expected, actual);
        Assert.Equal(1, attempts);
        Assert.Equal(0, delays);
    }

    [Fact]
    public async Task Failure_names_the_deadline_of_the_first_attempt_and_the_last_error()
    {
        var attempts = 0;
        var failure = await Assert.ThrowsAsync<RemoteEnvironmentPreparationException>(() =>
            RemoteTaskRunner.RetryEnvironmentPreparationAsync<string>(
                _ => throw (++attempts == 1
                    ? new RunnerGitTimeoutException(RunnerGitOperation.Local, "worktree", TimeSpan.FromSeconds(45))
                    : new InvalidOperationException("git add --all failed (128): index.lock: File exists.")),
                _ => { },
                CancellationToken.None,
                (_, _) => Task.CompletedTask));

        Assert.Contains("runner-git-timeout", failure.Message);
        Assert.Contains("index.lock: File exists.", failure.Message);
        var detail = RemoteTaskRunner.PreparationFailureDetail(failure);
        Assert.StartsWith("environment preparation failed: runner-git-timeout: Local operation 'worktree'", detail);
        Assert.Contains("last error: environment preparation failed: git add --all failed", detail);
    }

    [Fact]
    public void Repository_preparation_failure_keeps_its_prefix_before_the_first_cause()
    {
        var last = new InvalidOperationException("Repository preparation failed while inspecting the worktree.");
        var detail = RemoteTaskRunner.PreparationFailureDetail(new RemoteEnvironmentPreparationException(
            3, new InvalidOperationException("git fetch origin failed"), last));

        Assert.StartsWith(last.Message, detail);
        Assert.EndsWith("first cause: fetch failed: git fetch origin failed", detail);
        Assert.Equal(last.Message, RemoteTaskRunner.PreparationFailureDetail(last));
    }

    [Fact]
    public async Task Successful_retry_returns_without_consuming_remaining_attempts()
    {
        var attempts = 0;

        var result = await RemoteTaskRunner.RetryEnvironmentPreparationAsync(
            _ =>
            {
                attempts++;
                if (attempts < 2)
                    throw new InvalidOperationException("transient fetch failure");
                return Task.FromResult("develop");
            },
            _ => { },
            CancellationToken.None,
            (_, _) => Task.CompletedTask);

        Assert.Equal("develop", result);
        Assert.Equal(2, attempts);
    }
}
