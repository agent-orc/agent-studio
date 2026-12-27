using System.Net;
using System.Net.Http.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

public sealed class HostQuotaPollerTests
{
    [Fact]
    public async Task RetriesAtTheRefreshWindowWhileTheOtherProviderIsBusy()
    {
        var observedAt = new DateTimeOffset(2026, 12, 10, 13, 23, 18, TimeSpan.Zero);
        var opensAt = observedAt.AddSeconds(450);
        var clock = new FakeTimeProvider(opensAt.AddSeconds(-12));
        using var stop = new CancellationTokenSource();
        using var handler = new ClaimHandler(clock, opensAt);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://task-server.test") };
        using var client = new TaskServerClient(http, "host-a", usesDurableTaskServer: true);
        var options = new RunnerOptions
        {
            ServerUrl = http.BaseAddress.AbsoluteUri, RunnerId = "host-a", RunnerName = "host-a",
            Hostname = "host-a", BackendName = "test", WorkDir = Path.GetTempPath(), BaseBranch = "main"
        };
        var poll = new HostQuotaPoller(client, options, _ => { }, clock).PollAsync(stop.Token);
        try
        {
            Assert.Equal(1, handler.CodexClaims);
            clock.Advance(TimeSpan.FromSeconds(11));
            Assert.Equal(1, handler.CodexClaims);

            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(opensAt, await handler.CodexRetry.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await stop.CancelAsync();
            await poll;
        }
    }

    private const string InitLine =
        """{"type":"system","subtype":"init","claude_code_version":"2.1.354"}""";

    [Fact]
    public async Task AnAnswerWithWindowsIsReportedOnceWithoutATerminal()
    {
        var run = await RunClaudeAsync((_, _) => Task.FromResult(new ProcessResult(0,
            InitLine + "\n" + ClaudeUsageMessageTests.RecordedLine, "")));

        var report = Assert.Single(run.Reports);
        Assert.Null(report.Error);
        Assert.Null(report.Plan);
        Assert.Equal("2.1.354", report.CliVersion);
        Assert.Equal(Start.UtcDateTime, report.ObservedAt);
        Assert.Equal(new HostQuotaWindowDto("Weekly (all models)", 20,
            new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc), null), Assert.Single(report.Windows));
        Assert.Equal("host quota claude (CLI 2.1.354): week 20 %", Assert.Single(run.Log));
        Assert.False(run.TerminalStarted);
        Assert.Equal(["claude-haiku-5-5"], run.Models);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutWindowsOrWithoutAClaudeModelTheTerminalIsRead(bool configured)
    {
        if (OperatingSystem.IsWindows()) return;
        var run = await RunClaudeAsync((_, _) => Task.FromResult(new ProcessResult(0, InitLine, "")),
            configured ? null : ["gpt-6-sol"]);

        var report = Assert.Single(run.Reports);
        Assert.True(run.TerminalStarted);
        Assert.Null(report.Error);
        Assert.Equal([12d, 27d], report.Windows.Select(window => window.UsedPct!.Value));
        Assert.Equal(configured ? 1 : 0, run.Models.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedRequestWithoutWindowsIsReportedAsFailed(bool throws)
    {
        var run = await RunClaudeAsync((_, _) => throws
            ? throw new IOException("private detail")
            : Task.FromResult(new ProcessResult(1, InitLine, "private detail")));

        var report = Assert.Single(run.Reports);
        Assert.Equal("The usage request got no answer.", report.Error);
        Assert.Empty(report.Windows);
        Assert.False(run.TerminalStarted);
        Assert.EndsWith("): The usage request got no answer.", Assert.Single(run.Log));
    }

    [Fact]
    public async Task ARequestRefusedAtTheLimitIsAGoodReading()
    {
        var run = await RunClaudeAsync((_, _) => Task.FromResult(new ProcessResult(1,
            ClaudeUsageMessageTests.Line("""{"seven_day":{"utilization":1}}"""), "limit reached")));

        var report = Assert.Single(run.Reports);
        Assert.Null(report.Error);
        Assert.Equal(100, Assert.Single(report.Windows).UsedPct);
        Assert.False(run.TerminalStarted);
    }

    [Fact]
    public async Task ABusyHostLockIsTriedAgainWithinTheLimit()
    {
        var calls = 0;
        var run = await RunClaudeAsync((_, _) => Task.FromResult(++calls < 3
            ? new ProcessResult(1, "", ProviderRealRequestHostFlight.InProgress)
            : new ProcessResult(0, ClaudeUsageMessageTests.RecordedLine, "")), advance: HostQuotaPoller.BusyRetry);

        Assert.Equal(3, calls);
        var report = Assert.Single(run.Reports);
        Assert.Null(report.Error);
        Assert.Equal(Start.UtcDateTime + 2 * HostQuotaPoller.BusyRetry, report.ObservedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheRequestEndsAtItsLimit(bool busy)
    {
        var run = await RunClaudeAsync(async (_, ct) =>
        {
            if (!busy) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new ProcessResult(1, "", ProviderRealRequestHostFlight.InProgress);
        }, advance: TimeSpan.FromSeconds(1));

        var report = Assert.Single(run.Reports);
        Assert.Equal(HostQuotaPoller.NoUsageAnswer, report.Error);
        Assert.Equal(Start.UtcDateTime + HostQuotaPoller.UsageRequestLimit, report.ObservedAt);
        Assert.False(run.TerminalStarted);
    }

    [Theory]
    [InlineData("claude-sonnet-5-6", "claude-opus-5-6", "claude-sonnet-5-6")]
    [InlineData("claude-opus-5-6", "claude-opus-5-6", "claude-fable-5-2")]
    public async Task WithoutHaikuTheFirstSonnetAndThenTheFirstModelIsUsed(string expected, params string[] configured)
    {
        var run = await RunClaudeAsync((_, _) => Task.FromResult(
            new ProcessResult(0, ClaudeUsageMessageTests.RecordedLine, "")), configured);
        Assert.Equal([expected], run.Models);
    }

    private static readonly DateTimeOffset Start = new(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);

    private sealed record ClaudeRun(IReadOnlyList<HostQuotaReportRequest> Reports, IReadOnlyList<string> Log,
        IReadOnlyList<string> Models, bool TerminalStarted);

    /// <summary>Runs one granted Claude probe to its report and the poller to its end.</summary>
    private static async Task<ClaudeRun> RunClaudeAsync(
        Func<string, CancellationToken, Task<ProcessResult>> request, string[]? configured = null, TimeSpan? advance = null)
    {
        var directory = Directory.CreateTempSubdirectory("quota-poller-test-");
        try
        {
            var started = Path.Combine(directory.FullName, "started");
            var binary = Path.Combine(directory.FullName, "claude");
            await File.WriteAllTextAsync(binary, $$"""
                #!/bin/sh
                : > '{{started}}'
                stty raw -echo
                printf '%s\r\n' 'Claude Code v2.1.354' '? for shortcuts'
                dd bs=1 count=7 >/dev/null 2>&1
                printf '%s\r\n' 'Current session 12% used' 'Current week (all models) 27% used'
                sleep 2
                """);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            var clock = new FakeTimeProvider(Start);
            var models = new List<string>();
            var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var probe = new RunnerModelAcceptanceProbe();
            probe.Configure((provider, model, ct) =>
            {
                Assert.Equal("claude", provider);
                models.Add(model);
                return request(model, ct);
            }, _ => "host-login");
            probe.UseConfiguredModels((configured ?? ["claude-opus-5-6", "claude-sonnet-5-6", "claude-haiku-5-5"])
                .Select(model => new ConfiguredModelRouteDto(model.StartsWith("claude") ? "claude" : "codex", model)));
            using var handler = new ClaudeProbeHandler();
            using var http = new HttpClient(handler) { BaseAddress = new Uri("https://task-server.test") };
            using var client = new TaskServerClient(http, "host-a", usesDurableTaskServer: true);
            var options = new RunnerOptions
            {
                ServerUrl = http.BaseAddress.AbsoluteUri, RunnerId = "host-a", RunnerName = "host-a",
                Hostname = "host-a", BackendName = "test", WorkDir = directory.FullName, BaseBranch = "main",
                ClaudeCliBin = binary
            };
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var poll = new HostQuotaPoller(client, options, log.Enqueue, clock, probe).PollAsync(stop.Token);
            while (!handler.Reported && !stop.IsCancellationRequested)
            {
                await Task.Delay(20);
                if (advance is { } step && !handler.Reported) clock.Advance(step);
            }
            // The next claim gets no answer from the server, which ends the poller.
            while (!poll.IsCompleted)
            {
                clock.Advance(TimeSpan.FromSeconds(30));
                await Task.Delay(20);
            }
            await poll;
            Assert.False(stop.IsCancellationRequested);
            return new(handler.Reports.ToArray(), log.ToArray(), models, File.Exists(started));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class ClaudeProbeHandler : HttpMessageHandler
    {
        private int _claims;
        public System.Collections.Concurrent.ConcurrentQueue<HostQuotaReportRequest> Reports { get; } = new();
        public bool Reported => !Reports.IsEmpty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/quota/report", StringComparison.Ordinal))
            {
                Reports.Enqueue((await request.Content!.ReadFromJsonAsync<HostQuotaReportRequest>(ct))!);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { }) };
            }
            var claim = await request.Content!.ReadFromJsonAsync<HostQuotaClaimRequest>(ct);
            return claim!.Provider == "claude" && Interlocked.Increment(ref _claims) == 1
                ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new HostQuotaClaimResponse(true, "probe-1", null, null)) }
                : new(HttpStatusCode.NotFound);
        }
    }

    private sealed class ClaimHandler(TimeProvider clock, DateTimeOffset opensAt) : HttpMessageHandler
    {
        private int _codexClaims;
        public int CodexClaims => Volatile.Read(ref _codexClaims);
        public TaskCompletionSource<DateTimeOffset> CodexRetry { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var claim = await request.Content!.ReadFromJsonAsync<HostQuotaClaimRequest>(ct);
            if (claim!.Provider == "claude") await Task.Delay(Timeout.InfiniteTimeSpan, ct);

            if (Interlocked.Increment(ref _codexClaims) == 1)
            {
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new HostQuotaClaimResponse(
                    false, null, opensAt.UtcDateTime, "Subscription reading is fresh.")) };
            }
            CodexRetry.TrySetResult(clock.GetUtcNow());
            return new(HttpStatusCode.NotFound);
        }
    }
}
