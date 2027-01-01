using System.Net;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5350: the Studio outage watch against a fake Studio server, a fake
/// webhook and a controlled clock.
/// </summary>
public sealed class StudioOutageWatchTests : IDisposable
{
    // clock-independent: the fake clock starts at the outage of 22 December 2026.
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 11, 44, 0, TimeSpan.Zero);
    private readonly string _root = Directory.CreateTempSubdirectory("studio-watch-").FullName;
    private readonly FakeTimeProvider _clock = new(Start);
    private readonly FakeServer _studio = new();
    private readonly FakeServer _webhook = new();

    [Fact]
    public async Task Outage_opens_after_five_failed_checks_sends_one_message_and_closes_with_one_message()
    {
        var watcher = Watcher(Options(webhook: true));
        _studio.Respond = _ => throw new HttpRequestException("Connection refused");

        for (var check = 1; check <= 4; check++) await TickAsync(watcher);
        Assert.Null(watcher.State.Open);
        Assert.Empty(_webhook.Requests);

        await TickAsync(watcher);
        var opened = Assert.Single(_webhook.Requests);
        Assert.Equal(StudioOutageNotice.Opened, opened.GetProperty("event").GetString());
        Assert.Equal(Start, opened.GetProperty("outage").GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal([StudioOutageSymptoms.NoConnection],
            opened.GetProperty("outage").GetProperty("symptoms").EnumerateArray().Select(item => item.GetString()).ToArray());

        _studio.Respond = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);
        for (var check = 0; check < 3; check++) await TickAsync(watcher);
        Assert.Single(_webhook.Requests);

        _studio.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK);
        await TickAsync(watcher);
        await TickAsync(watcher);

        Assert.Equal([StudioOutageNotice.Opened, StudioOutageNotice.Closed],
            _webhook.Requests.Select(request => request.GetProperty("event").GetString()).ToArray());
        var closed = _webhook.Requests[1].GetProperty("outage");
        Assert.Equal(Start, closed.GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal(Start.AddMinutes(8), closed.GetProperty("endedAt").GetDateTimeOffset());
        Assert.Equal(["no-connection", "http-502"],
            closed.GetProperty("symptoms").EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.Equal(2, File.ReadAllLines(LogFile).Length);
        Assert.Null(watcher.State.Open);
        Assert.Empty(watcher.State.PendingNotices);
    }

    [Fact]
    public async Task A_single_failed_check_sends_nothing()
    {
        var watcher = Watcher(Options(webhook: true));
        _studio.Respond = _ => throw new TaskCanceledException("slow");
        var failed = await TickAsync(watcher);
        Assert.Equal(StudioOutageSymptoms.Timeout, failed.Symptom);

        _studio.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK);
        await TickAsync(watcher);

        Assert.Empty(_webhook.Requests);
        Assert.False(File.Exists(LogFile));
        Assert.Equal(0, watcher.State.ConsecutiveFailures);
        Assert.Empty(watcher.State.PendingHandovers);
    }

    [Fact]
    public async Task Without_an_address_the_watcher_logs_and_does_not_fail()
    {
        var options = StudioWatchOptions.Parse([], new Dictionary<string, string?>
        {
            ["RUNNER_SERVER_URL"] = "https://studio.example/",
            ["STUDIO_WATCH_STATE_FILE"] = StateFile,
            ["STUDIO_WATCH_LOG_FILE"] = LogFile,
            ["STUDIO_WATCH_HANDOVER"] = "false",
        });
        Assert.Null(options.WebhookUrl);
        Assert.Equal(new Uri("https://studio.example/healthz"), options.HealthUrl);
        var watcher = new StudioOutageWatcher(options, new HttpClient(_studio),
            [new FileLogStudioOutageChannel(options.LogFile)], handover: null, _clock, _ => { });

        _studio.Respond = _ => throw new HttpRequestException("Name or service not known");
        for (var check = 0; check < 5; check++) await TickAsync(watcher);
        _studio.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK);
        await TickAsync(watcher);

        var lines = File.ReadAllLines(LogFile).Select(line => JsonDocument.Parse(line).RootElement).ToList();
        Assert.Equal([StudioOutageNotice.Opened, StudioOutageNotice.Closed], lines.Select(line => line.GetProperty("event").GetString()).ToArray());
        Assert.Contains("Studio is back", lines[1].GetProperty("text").GetString());
        Assert.Empty(watcher.State.PendingNotices);
        Assert.Empty(watcher.State.PendingHandovers);
    }

    [Fact]
    public async Task Outage_record_is_handed_over_after_Studio_is_back_exactly_once()
    {
        var handovers = new FakeServer();
        var acceptHandover = false;
        handovers.Respond = _ => new HttpResponseMessage(acceptHandover ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable);
        var studioApi = new HttpClient(handovers) { BaseAddress = new Uri("https://studio.example") };
        var watcher = Watcher(Options(webhook: false), new StudioOutageHttpHandover(studioApi, "kori"));

        _studio.Respond = _ => throw new HttpRequestException("Connection refused");
        for (var check = 0; check < 6; check++) await TickAsync(watcher);
        Assert.Empty(handovers.Requests);

        // Studio answers its health route before the API accepts records: the record stays queued.
        _studio.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK);
        await TickAsync(watcher);
        Assert.Single(handovers.Requests);
        Assert.Single(watcher.State.PendingHandovers);

        acceptHandover = true;
        await TickAsync(watcher);
        await TickAsync(watcher);
        await TickAsync(watcher);

        Assert.Equal(2, handovers.Requests.Count);
        Assert.All(handovers.Paths, path => Assert.Equal(HostRecoveryRoutes.StudioOutages("kori"), path));
        var record = handovers.Requests[1];
        Assert.Equal(Start, record.GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal(Start.AddMinutes(6), record.GetProperty("endedAt").GetDateTimeOffset());
        Assert.Equal(handovers.Requests[0].GetProperty("id").GetString(), record.GetProperty("id").GetString());
        Assert.Empty(watcher.State.PendingHandovers);
    }

    [Fact]
    public async Task A_restarted_watcher_keeps_the_open_outage_and_sends_no_second_opening_message()
    {
        var options = Options(webhook: true);
        var first = Watcher(options);
        _studio.Respond = _ => throw new HttpRequestException("Connection refused");
        for (var check = 0; check < 5; check++) await TickAsync(first);
        Assert.Single(_webhook.Requests);

        var restarted = Watcher(options);
        Assert.NotNull(restarted.State.Open);
        await TickAsync(restarted);
        Assert.Single(_webhook.Requests);

        _studio.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK);
        await TickAsync(restarted);
        Assert.Equal(2, _webhook.Requests.Count);
        Assert.Equal(first.State.Open!.Id, _webhook.Requests[1].GetProperty("outage").GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_failing_webhook_is_retried_until_it_takes_the_message()
    {
        var watcher = Watcher(Options(webhook: true));
        var webhookUp = false;
        _webhook.Respond = _ => new HttpResponseMessage(webhookUp ? HttpStatusCode.NoContent : HttpStatusCode.InternalServerError);
        _studio.Respond = _ => throw new HttpRequestException("Connection refused");
        for (var check = 0; check < 5; check++) await TickAsync(watcher);
        Assert.Single(watcher.State.PendingNotices);
        Assert.Single(File.ReadAllLines(LogFile));

        webhookUp = true;
        await TickAsync(watcher);
        Assert.Empty(watcher.State.PendingNotices);
        Assert.Equal(2, _webhook.Requests.Count);
        Assert.Single(File.ReadAllLines(LogFile));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(9, false)]
    [InlineData(11, true)]
    public async Task A_planned_switch_pauses_the_alarm_for_at_most_ten_minutes(int minutes, bool alarm)
    {
        var watcher = Watcher(Options(webhook: true));
        _studio.Respond = _ => Announced();
        await TickAsync(watcher);

        // The switch starts directly after a check, and every check of its minutes fails.
        _studio.Respond = _ => throw new HttpRequestException("Connection refused");
        for (var check = 0; check < minutes; check++)
        {
            // The pause survives a restart of the watcher.
            if (check == 3) watcher = Watcher(Options(webhook: true));
            await TickAsync(watcher);
        }
        Assert.Equal(alarm, watcher.State.Open is not null);

        _studio.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK);
        await TickAsync(watcher);
        Assert.Equal(alarm ? [StudioOutageNotice.Opened, StudioOutageNotice.Closed] : [],
            _webhook.Requests.Select(request => request.GetProperty("event").GetString()).ToArray());
        if (alarm)
            Assert.Equal(Start.AddMinutes(1), _webhook.Requests[0].GetProperty("outage").GetProperty("startedAt").GetDateTimeOffset());
        Assert.Null(watcher.State.PlannedSwitchSeenAt);
    }

    [Fact]
    public async Task After_the_switch_the_alarm_works_as_usual()
    {
        var watcher = Watcher(Options(webhook: true));
        _studio.Respond = _ => Announced();
        await TickAsync(watcher);
        _studio.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK);
        await TickAsync(watcher);

        _studio.Respond = _ => throw new HttpRequestException("Connection refused");
        for (var check = 0; check < 5; check++) await TickAsync(watcher);
        Assert.Single(_webhook.Requests);
    }

    private static HttpResponseMessage Announced()
        => new(HttpStatusCode.OK) { Headers = { { HostRecoveryRoutes.PlannedSwitchHeader, "true" } } };

    [Fact]
    public async Task An_unreadable_state_file_is_kept_aside_and_the_watcher_starts_empty()
    {
        await File.WriteAllTextAsync(StateFile, "{ not json");
        var watcher = Watcher(Options(webhook: false));

        Assert.Null(watcher.State.Open);
        Assert.Equal("{ not json", await File.ReadAllTextAsync(StateFile + ".unreadable"));
        await TickAsync(watcher);
        Assert.True(File.Exists(StateFile));
    }

    private string StateFile => Path.Combine(_root, "state.json");
    private string LogFile => Path.Combine(_root, "outages.log");

    private StudioWatchOptions Options(bool webhook) => new()
    {
        HealthUrl = new Uri("https://studio.example/healthz"),
        StateFile = StateFile,
        LogFile = LogFile,
        WebhookUrl = webhook ? new Uri("https://hooks.example/studio") : null,
        WatcherHost = "kori",
    };

    private StudioOutageWatcher Watcher(StudioWatchOptions options, IStudioOutageHandover? handover = null)
    {
        var channels = new List<IStudioOutageChannel> { new FileLogStudioOutageChannel(options.LogFile) };
        if (options.WebhookUrl is { } address) channels.Add(new WebhookStudioOutageChannel(new HttpClient(_webhook), address));
        return new StudioOutageWatcher(options with { Handover = handover is not null }, new HttpClient(_studio), channels,
            handover, _clock, _ => { });
    }

    private async Task<StudioCheckResult> TickAsync(StudioOutageWatcher watcher)
    {
        var result = await watcher.TickAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(1));
        return result;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Answers every request through <see cref="Respond"/> and keeps the JSON bodies it received.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);
        public List<JsonElement> Requests { get; } = [];
        public List<string> Paths { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                Requests.Add(JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
                Paths.Add(request.RequestUri!.AbsolutePath);
            }
            return Respond(request);
        }
    }
}
