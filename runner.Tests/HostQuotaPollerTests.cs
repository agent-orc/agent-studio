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
