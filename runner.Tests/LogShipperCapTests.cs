using AgentRunner;
using AgentStudio.TestSupport;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// A Task Server outage is exactly when the log buffer is at risk of unbounded
/// growth: every failed flush re-queues its batch while the live run keeps
/// producing output. This pins the hard cap so a backlog sheds oldest-first
/// instead of turning a transient outage into a memory blow-up.
/// </summary>
public class LogShipperCapTests
{
    private static LogShipper NewShipper(out System.Collections.Generic.List<string> diag)
    {
        var messages = new System.Collections.Generic.List<string>();
        diag = messages;
        using var http = new HttpClient { BaseAddress = new Uri("http://task-server-unused") };
        var client = new TaskServerClient(http, "runner-under-test");
        var lease = new RunLeaseInfoDto(
            "AGT-1", "runner-under-test", "runner", "host", 1, "backend",
            "lease-1", 1, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(2));
        return new LogShipper(client, "AGT-1", lease, messages.Add);
    }

    [Fact]
    public void Pending_buffer_is_capped_and_drops_oldest_when_the_backlog_grows()
    {
        var shipper = NewShipper(out _);

        for (var i = 0; i < 25_000; i++)
            shipper.Add("stdout", $"line-{i}");

        Assert.True(shipper.PendingCount <= 20_000,
            $"pending buffer exceeded its cap: {shipper.PendingCount}");
        Assert.True(shipper.DroppedCount >= 5_000,
            $"expected the overflow to be dropped, dropped {shipper.DroppedCount}");
        Assert.Equal(25_000, shipper.PendingCount + shipper.DroppedCount);
    }

    [Fact]
    public void Output_within_the_cap_is_fully_retained()
    {
        var shipper = NewShipper(out _);

        for (var i = 0; i < 100; i++)
            shipper.Add("stdout", $"line-{i}");

        Assert.Equal(100, shipper.PendingCount);
        Assert.Equal(0, shipper.DroppedCount);
    }

    [Fact]
    public async Task Oversized_command_frame_is_shipped_as_parseable_bounded_json()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-under-test");
        var lease = new RunLeaseInfoDto(
            "AGT-1", "runner-under-test", "runner", "host", 1, "backend",
            "lease-1", 1, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(2));
        var shipper = new LogShipper(client, "AGT-1", lease, _ => { });
        var command = "rg -n \"needle\" .";
        var frame = JsonSerializer.Serialize(new
        {
            type = "item.completed",
            item = new
            {
                id = "item_13",
                type = "command_execution",
                command,
                aggregated_output = new string('x', 100 * 1024),
                exit_code = 0,
                status = "completed",
            },
        });

        shipper.Add("stdout", frame);
        Assert.True(await shipper.FlushAsync(CancellationToken.None));

        var shipped = Assert.Single(Assert.IsType<LogIngestRequest>(handler.Request).Lines).Text;
        Assert.True(shipped.Length <= 64 * 1024, $"shipped line was {shipped.Length} chars");
        using var parsed = JsonDocument.Parse(shipped);
        var item = parsed.RootElement.GetProperty("item");
        Assert.Equal("item_13", item.GetProperty("id").GetString());
        Assert.Equal("command_execution", item.GetProperty("type").GetString());
        Assert.Equal(command, item.GetProperty("command").GetString());
        Assert.Contains("payload cut at the 64 KiB log line cap", item.GetProperty("aggregated_output").GetString());
        Assert.True(item.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Oversized_plain_text_keeps_the_plain_truncation_marker()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-under-test");
        var lease = new RunLeaseInfoDto(
            "AGT-1", "runner-under-test", "runner", "host", 1, "backend",
            "lease-1", 1, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(2));
        var shipper = new LogShipper(client, "AGT-1", lease, _ => { });

        shipper.Add("stdout", new string('x', 100 * 1024));
        Assert.True(await shipper.FlushAsync(CancellationToken.None));

        var shipped = Assert.Single(Assert.IsType<LogIngestRequest>(handler.Request).Lines).Text;
        Assert.EndsWith(" [runner: event payload truncated]", shipped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Log_batch_stays_below_proxy_body_limit_and_leaves_remaining_lines_queued()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-under-test");
        var lease = new RunLeaseInfoDto(
            "AGT-1", "runner-under-test", "runner", "host", 1, "backend",
            "lease-1", 1, DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(2));
        var shipper = new LogShipper(client, "AGT-1", lease, _ => { });
        for (var index = 0; index < 40; index++) shipper.Add("stdout", new string('x', 60_000));

        Assert.True(await shipper.FlushAsync(CancellationToken.None));
        var request = Assert.IsType<LogIngestRequest>(handler.Request);
        Assert.True(request.Lines.Sum(line => line.Text.Length) <= 1_000_000);
        Assert.True(shipper.PendingCount > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconnect_is_reported_once_when_its_replay_fails_or_a_second_flush_runs(bool secondFlush)
    {
        using var temp = new TempWorkspace("log-shipper");
        var outbox = DurableRunOutbox.Open(
            temp.Path, new RunOutboxAuthority("run-1", "AGT-1", "runner-under-test", "instance-1", "lease-1", 1));
        var reconnectSending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reachable = false;
        var reconnectSends = 0;
        using var http = new HttpClient(new OutboxHandler(async body =>
        {
            if (!reachable) throw new HttpRequestException("offline");
            if (!body.Contains("transport reconnected", StringComparison.Ordinal)
                || Interlocked.Increment(ref reconnectSends) != 1) return;
            if (!secondFlush) throw new HttpRequestException("offline again");
            reconnectSending.SetResult();
            await release.Task;
        })) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-under-test");
        var lease = new RunLeaseInfoDto(
            "AGT-1", "runner-under-test", "runner", "host", 1, "backend",
            "lease-1", 1, DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(2));
        var shipper = new LogShipper(client, "AGT-1", lease, _ => { }, outbox);

        shipper.Add("stdout", "written while offline");
        Assert.False(await shipper.FlushAsync(CancellationToken.None));
        reachable = true;
        var flush = shipper.FlushAsync(CancellationToken.None);
        if (secondFlush)
        {
            await reconnectSending.Task;
            Assert.True(await shipper.FlushAsync(CancellationToken.None));
            release.SetResult();
        }
        Assert.Equal(secondFlush, await flush);
        Assert.True(await shipper.FlushAsync(CancellationToken.None));

        Assert.Empty(outbox.Pending);
        Assert.Single(outbox.Items, item => item.PayloadJson.Contains("transport disconnected", StringComparison.Ordinal));
        Assert.Single(outbox.Items, item => item.PayloadJson.Contains("transport reconnected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Replay_pauses_between_items_when_renewal_loses_connectivity()
    {
        using var temp = new TempWorkspace("log-shipper");
        var outbox = DurableRunOutbox.Open(
            temp.Path, new RunOutboxAuthority("run-1", "AGT-1", "runner-under-test", "instance-1", "lease-1", 1));
        var lease = new RunLeaseInfoDto(
            "AGT-1", "runner-under-test", "runner", "host", 1, "backend",
            "lease-1", 1, DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(2));
        var authority = DurableLeaseAuthority.Open(temp.Path, lease.ExpiresAt, TimeSpan.FromSeconds(10), true, () => DateTime.UnixEpoch);
        var sends = 0;
        using var http = new HttpClient(new OutboxHandler(_ =>
        {
            if (++sends == 1) authority.MarkUncertain("renewal connection lost");
            return Task.CompletedTask;
        })) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-under-test");
        var shipper = new LogShipper(client, lease.TaskKey, lease, _ => { }, outbox, authority);
        shipper.Add("stdout", "first");
        shipper.Add("stdout", "second");

        Assert.False(await shipper.FlushAsync(default));
        Assert.Equal(1, sends);
        Assert.Equal(2, Assert.Single(outbox.Pending).Sequence);
        authority.Confirm(lease.ExpiresAt, "renewed");
        Assert.True(await shipper.FlushAsync(default));
        Assert.Equal(2, sends);
        Assert.Empty(outbox.Pending);
    }

    [Fact]
    public async Task Shutdown_delivers_the_tail_of_a_multi_batch_log()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-under-test");
        var lease = new RunLeaseInfoDto(
            "AGT-1", "runner-under-test", "runner", "host", 1, "backend",
            "lease-1", 1, DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(2));
        var shipper = new LogShipper(client, lease.TaskKey, lease, _ => { });
        for (var i = 0; i < 40; i++) shipper.Add("stdout", new string('x', 60_000));
        shipper.Add("stdout", "last line");

        await shipper.RunAsync(TimeSpan.FromSeconds(5), new CancellationToken(canceled: true));

        Assert.Equal(0, shipper.PendingCount);
        Assert.Equal("last line", Assert.IsType<LogIngestRequest>(handler.Request).Lines.Last().Text);
    }

    private sealed class OutboxHandler(Func<string, Task> onSend) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await onSend(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public LogIngestRequest? Request { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Request = JsonSerializer.Deserialize<LogIngestRequest>(body, Json);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new LogIngestResponse("AGT-1", 1), Json),
                    Encoding.UTF8,
                    "application/json"),
            };
        }
    }
}
