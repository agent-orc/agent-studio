using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Configuration of <c>agent-host studio-watch</c> (AGT-5350). The watcher runs
/// on a host other than the Studio server, so it can report an outage that
/// takes the board, its alarms and its messages down together.
/// </summary>
public sealed record StudioWatchOptions
{
    public const int DefaultIntervalSeconds = 60;
    public const int DefaultTimeoutSeconds = 10;
    public const int DefaultFailureThreshold = 5;
    public const string DefaultStateFile = "/var/lib/agent-runner/studio-watch/state.json";
    public const string DefaultLogFile = "/var/lib/agent-runner/studio-watch/outages.log";

    public required Uri HealthUrl { get; init; }
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(DefaultIntervalSeconds);
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(DefaultTimeoutSeconds);
    public int FailureThreshold { get; init; } = DefaultFailureThreshold;
    public required string StateFile { get; init; }
    public required string LogFile { get; init; }
    /// <summary>Optional message address. Without it only the log channel is written.</summary>
    public Uri? WebhookUrl { get; init; }
    public required string WatcherHost { get; init; }
    /// <summary>Hand closed outages over to Studio with the runner credential of this host.</summary>
    public bool Handover { get; init; } = true;
    public bool Once { get; init; }

    public static StudioWatchOptions Parse(IReadOnlyList<string> args, IReadOnlyDictionary<string, string?> environment)
    {
        var once = false;
        foreach (var arg in args)
        {
            if (arg == "--once") once = true;
            else throw new ArgumentException($"studio-watch does not accept '{arg}'.");
        }

        string? Env(string key) => environment.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
        int Positive(string key, int fallback)
        {
            if (Env(key) is not { } raw) return fallback;
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
                ? value
                : throw new ArgumentException($"{key} must be a positive whole number.");
        }

        var healthText = Env("STUDIO_WATCH_HEALTH_URL")
            ?? (Env("RUNNER_SERVER_URL") is { } server ? server.TrimEnd('/') + "/healthz" : null)
            ?? throw new ArgumentException("Set STUDIO_WATCH_HEALTH_URL (or RUNNER_SERVER_URL) to the public health route of Studio.");
        if (!Uri.TryCreate(healthText, UriKind.Absolute, out var healthUrl) || healthUrl.Scheme is not ("http" or "https"))
            throw new ArgumentException("STUDIO_WATCH_HEALTH_URL must be an absolute http or https URL.");
        Uri? webhook = null;
        if (Env("STUDIO_WATCH_WEBHOOK_URL") is { } webhookText
            && (!Uri.TryCreate(webhookText, UriKind.Absolute, out webhook) || webhook.Scheme is not ("http" or "https")))
            throw new ArgumentException("STUDIO_WATCH_WEBHOOK_URL must be an absolute http or https URL.");
        var handover = Env("STUDIO_WATCH_HANDOVER") is not { } handoverText
            || !string.Equals(handoverText, "false", StringComparison.OrdinalIgnoreCase);

        return new StudioWatchOptions
        {
            HealthUrl = healthUrl,
            Interval = TimeSpan.FromSeconds(Positive("STUDIO_WATCH_INTERVAL_SECONDS", DefaultIntervalSeconds)),
            Timeout = TimeSpan.FromSeconds(Positive("STUDIO_WATCH_TIMEOUT_SECONDS", DefaultTimeoutSeconds)),
            FailureThreshold = Positive("STUDIO_WATCH_FAILURE_THRESHOLD", DefaultFailureThreshold),
            StateFile = Env("STUDIO_WATCH_STATE_FILE") ?? DefaultStateFile,
            LogFile = Env("STUDIO_WATCH_LOG_FILE") ?? DefaultLogFile,
            WebhookUrl = webhook,
            WatcherHost = Env("STUDIO_WATCH_HOST") ?? Env("RUNNER_HOSTNAME") ?? Environment.MachineName,
            Handover = handover,
            Once = once,
        };
    }
}

/// <summary>The outcome of one health check.</summary>
public sealed record StudioCheckResult(bool Healthy, string? Symptom, string? Detail)
{
    public static StudioCheckResult Ok { get; } = new(true, null, null);

    /// <summary>Studio is about to replace its own server (AGT-5539).</summary>
    public bool PlannedSwitch { get; init; }
}

/// <summary>A message about an outage that still has channels to reach.</summary>
public sealed record StudioOutageNotice(string Event, StudioOutageRecord Outage, DateTimeOffset CreatedAt, List<string> Channels)
{
    public const string Opened = "studio-outage-opened";
    public const string Closed = "studio-outage-closed";

    public string Text => Event == Opened
        ? $"Studio outage: {Outage.HealthUrl} has not answered since {Outage.StartedAt:yyyy-MM-dd HH:mm}Z " +
          $"({string.Join(", ", Outage.Symptoms)}). Seen by {Outage.WatcherHost}."
        : $"Studio is back: {Outage.HealthUrl} answers again since {Outage.EndedAt:yyyy-MM-dd HH:mm}Z " +
          $"after {StudioOutageTracker.FormatDuration(Outage)}. Seen by {Outage.WatcherHost}.";
}

/// <summary>Durable watcher state, written after every change.</summary>
public sealed class StudioWatchState
{
    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? StreakStartedAt { get; set; }
    public List<string> StreakSymptoms { get; set; } = [];
    public string? StreakLastDetail { get; set; }
    /// <summary>The last successful check, if Studio announced a planned switch in it.</summary>
    public DateTimeOffset? PlannedSwitchSeenAt { get; set; }
    public StudioOutageRecord? Open { get; set; }
    public List<StudioOutageNotice> PendingNotices { get; set; } = [];
    public List<StudioOutageRecord> PendingHandovers { get; set; } = [];
}

/// <summary>
/// Pure outage rules: a streak of <see cref="StudioWatchOptions.FailureThreshold"/>
/// failed checks opens one outage that starts at the first failure of the
/// streak; the first successful check closes it. Opening and closing each
/// queue one notice for every channel; closing also queues the handover.
/// After a planned switch was announced no outage opens for <see cref="PlannedSwitchPause"/>.
/// </summary>
public static class StudioOutageTracker
{
    /// <summary>Counted from the last successful check, so a longer switch always opens an outage.</summary>
    public static readonly TimeSpan PlannedSwitchPause = TimeSpan.FromMinutes(10);

    /// <param name="newOutageId">Id the outage gets if this check opens one; the caller supplies it so the rules stay deterministic.</param>
    public static void Observe(StudioWatchState state, StudioCheckResult result, DateTimeOffset now,
        StudioWatchOptions options, IReadOnlyList<string> channels, string newOutageId)
    {
        if (result.Healthy)
        {
            state.PlannedSwitchSeenAt = result.PlannedSwitch ? now : null;
            if (state.Open is { } open)
            {
                var closed = open with { EndedAt = now };
                state.Open = null;
                state.PendingNotices.Add(new StudioOutageNotice(StudioOutageNotice.Closed, closed, now, [.. channels]));
                if (options.Handover) state.PendingHandovers.Add(closed);
            }
            state.ConsecutiveFailures = 0;
            state.StreakStartedAt = null;
            state.StreakSymptoms = [];
            state.StreakLastDetail = null;
            return;
        }

        state.StreakStartedAt ??= now;
        state.ConsecutiveFailures++;
        if (result.Symptom is { } symptom && !state.StreakSymptoms.Contains(symptom, StringComparer.Ordinal))
            state.StreakSymptoms.Add(symptom);
        state.StreakLastDetail = result.Detail ?? result.Symptom;

        if (state.Open is { } current)
        {
            state.Open = current with
            {
                FailedChecks = state.ConsecutiveFailures,
                Symptoms = [.. state.StreakSymptoms],
                LastDetail = state.StreakLastDetail,
            };
            return;
        }
        if (state.ConsecutiveFailures < options.FailureThreshold
            || now - state.PlannedSwitchSeenAt < PlannedSwitchPause) return;

        var opened = new StudioOutageRecord(
            newOutageId,
            options.WatcherHost,
            options.HealthUrl.ToString(),
            state.StreakStartedAt.Value,
            now,
            null,
            state.ConsecutiveFailures,
            [.. state.StreakSymptoms],
            state.StreakLastDetail);
        state.Open = opened;
        state.PendingNotices.Add(new StudioOutageNotice(StudioOutageNotice.Opened, opened, now, [.. channels]));
    }

    public static string FormatDuration(StudioOutageRecord outage)
    {
        var duration = (outage.EndedAt ?? outage.DetectedAt) - outage.StartedAt;
        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours} h {duration.Minutes} min"
            : $"{Math.Max(0, (int)duration.TotalMinutes)} min";
    }
}

/// <summary>A replaceable message channel for outage notices.</summary>
public interface IStudioOutageChannel
{
    string Name { get; }
    Task SendAsync(StudioOutageNotice notice, CancellationToken ct);
}

/// <summary>Appends one JSON line per notice. Always configured.</summary>
public sealed class FileLogStudioOutageChannel(string path) : IStudioOutageChannel
{
    public const string ChannelName = "log";
    public string Name => ChannelName;

    public async Task SendAsync(StudioOutageNotice notice, CancellationToken ct)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
        var line = JsonSerializer.Serialize(StudioWatchJson.Payload(notice), StudioWatchJson.Options);
        await File.AppendAllTextAsync(path, line + "\n", ct);
    }
}

/// <summary>Posts one JSON document per notice; a field <c>text</c> carries the readable message.</summary>
public sealed class WebhookStudioOutageChannel(HttpClient http, Uri address) : IStudioOutageChannel
{
    public const string ChannelName = "webhook";
    public string Name => ChannelName;

    public async Task SendAsync(StudioOutageNotice notice, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(address, StudioWatchJson.Payload(notice), StudioWatchJson.Options, ct);
        response.EnsureSuccessStatusCode();
    }
}

/// <summary>Hands a closed outage over to Studio.</summary>
public interface IStudioOutageHandover
{
    /// <returns><c>true</c> once Studio holds the record, <c>false</c> to retry later.</returns>
    Task<StudioOutageHandoverResult> HandOverAsync(StudioOutageRecord outage, CancellationToken ct);
}

public enum StudioOutageHandoverResult { Delivered, Retry, Rejected }

/// <summary>The runner credential of this host posts the record to its own runner route.</summary>
public sealed class StudioOutageHttpHandover(HttpClient http, string runnerId) : IStudioOutageHandover
{
    public async Task<StudioOutageHandoverResult> HandOverAsync(StudioOutageRecord outage, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(HostRecoveryRoutes.StudioOutages(runnerId), outage, StudioWatchJson.Options, ct);
        var status = (int)response.StatusCode;
        if (response.IsSuccessStatusCode) return StudioOutageHandoverResult.Delivered;
        // A malformed record never succeeds; everything else may be a Studio still starting up.
        return status is 400 or 422 ? StudioOutageHandoverResult.Rejected : StudioOutageHandoverResult.Retry;
    }
}

internal static class StudioWatchJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static object Payload(StudioOutageNotice notice) => new
    {
        @event = notice.Event,
        text = notice.Text,
        at = notice.CreatedAt,
        outage = notice.Outage,
    };
}

/// <summary>
/// One watcher tick checks the health route, applies <see cref="StudioOutageTracker"/>,
/// delivers queued notices and, while Studio answers, hands closed outages over.
/// The state file is written after each step, so a restarted watcher keeps an
/// open outage open and does not send its message twice.
/// </summary>
public sealed class StudioOutageWatcher
{
    /// <summary>A notice no channel could deliver for a day is dropped from the queue; the log keeps a line.</summary>
    public static readonly TimeSpan NoticeRetention = TimeSpan.FromDays(1);

    private readonly StudioWatchOptions _options;
    private readonly HttpClient _health;
    private readonly IReadOnlyList<IStudioOutageChannel> _channels;
    private readonly IStudioOutageHandover? _handover;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log;
    private readonly StudioWatchState _state;

    public StudioOutageWatcher(StudioWatchOptions options, HttpClient health, IReadOnlyList<IStudioOutageChannel> channels,
        IStudioOutageHandover? handover, TimeProvider clock, Action<string> log)
    {
        _options = options;
        _health = health;
        _channels = channels;
        _handover = options.Handover ? handover : null;
        _clock = clock;
        _log = log;
        _state = LoadState();
    }

    public StudioWatchState State => _state;

    public async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.Interval, _clock);
        do
        {
            try { await TickAsync(ct); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                _log($"studio-watch tick failed: {error.GetType().Name}: {error.Message}");
            }
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    public async Task<StudioCheckResult> TickAsync(CancellationToken ct)
    {
        var result = await CheckAsync(ct);
        var wasOpen = _state.Open is not null;
        StudioOutageTracker.Observe(_state, result, _clock.GetUtcNow(), _options,
            _channels.Select(channel => channel.Name).ToList(), Guid.NewGuid().ToString("N"));
        SaveState();
        if (!wasOpen && _state.Open is { } opened)
            _log($"studio-watch outage {opened.Id} opened: {string.Join(", ", opened.Symptoms)} since {opened.StartedAt:O}");
        else if (wasOpen && _state.Open is null)
            _log("studio-watch outage closed: Studio answers again");

        await DeliverNoticesAsync(ct);
        if (result.Healthy) await HandOverAsync(ct);
        return result;
    }

    private async Task<StudioCheckResult> CheckAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_options.Timeout);
        try
        {
            using var response = await _health.GetAsync(_options.HealthUrl, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            return response.IsSuccessStatusCode
                ? StudioCheckResult.Ok with { PlannedSwitch = response.Headers.Contains(HostRecoveryRoutes.PlannedSwitchHeader) }
                : new StudioCheckResult(false, StudioOutageSymptoms.HttpStatus((int)response.StatusCode),
                    $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".Trim());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new StudioCheckResult(false, StudioOutageSymptoms.Timeout,
                $"no answer within {_options.Timeout.TotalSeconds:0} s");
        }
        catch (HttpRequestException error)
        {
            return new StudioCheckResult(false, StudioOutageSymptoms.NoConnection, error.Message);
        }
    }

    private async Task DeliverNoticesAsync(CancellationToken ct)
    {
        if (_state.PendingNotices.Count == 0) return;
        var now = _clock.GetUtcNow();
        foreach (var notice in _state.PendingNotices.ToList())
        {
            foreach (var name in notice.Channels.ToList())
            {
                var channel = _channels.FirstOrDefault(candidate => candidate.Name == name);
                if (channel is null) { notice.Channels.Remove(name); continue; }
                try
                {
                    await channel.SendAsync(notice, ct);
                    notice.Channels.Remove(name);
                }
                catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException
                    or OperationCanceledException && !ct.IsCancellationRequested)
                {
                    _log($"studio-watch {name} channel failed for {notice.Event} {notice.Outage.Id}: {error.Message}; retrying next check");
                }
            }
            if (notice.Channels.Count == 0) _state.PendingNotices.Remove(notice);
            else if (now - notice.CreatedAt > NoticeRetention)
            {
                _log($"studio-watch dropped {notice.Event} {notice.Outage.Id}: undelivered on {string.Join(", ", notice.Channels)} for a day");
                _state.PendingNotices.Remove(notice);
            }
        }
        SaveState();
    }

    private async Task HandOverAsync(CancellationToken ct)
    {
        if (_handover is null || _state.PendingHandovers.Count == 0) return;
        foreach (var outage in _state.PendingHandovers.ToList())
        {
            StudioOutageHandoverResult result;
            try { result = await _handover.HandOverAsync(outage, ct); }
            catch (Exception error) when (error is HttpRequestException
                or OperationCanceledException && !ct.IsCancellationRequested)
            {
                _log($"studio-watch handover of {outage.Id} failed: {error.Message}; retrying next check");
                return;
            }
            if (result == StudioOutageHandoverResult.Retry)
            {
                _log($"studio-watch handover of {outage.Id} not accepted yet; retrying next check");
                return;
            }
            if (result == StudioOutageHandoverResult.Rejected)
                _log($"studio-watch handover of {outage.Id} was rejected by Studio; the log keeps the record");
            _state.PendingHandovers.Remove(outage);
            SaveState();
        }
    }

    private StudioWatchState LoadState()
    {
        if (!File.Exists(_options.StateFile)) return new StudioWatchState();
        try
        {
            return JsonSerializer.Deserialize<StudioWatchState>(File.ReadAllText(_options.StateFile), StudioWatchJson.Options)
                   ?? new StudioWatchState();
        }
        catch (JsonException error)
        {
            // Keep the unreadable file: it may hold an open outage an operator wants to read.
            _log($"studio-watch state {_options.StateFile} is unreadable ({error.Message}); kept as .unreadable, starting with an empty state");
            File.Move(_options.StateFile, _options.StateFile + ".unreadable", overwrite: true);
            return new StudioWatchState();
        }
    }

    private void SaveState()
    {
        if (Path.GetDirectoryName(Path.GetFullPath(_options.StateFile)) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);
        var temp = _options.StateFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_state, StudioWatchJson.Options));
        File.Move(temp, _options.StateFile, overwrite: true);
    }
}

/// <summary>Entry point of <c>agent-host studio-watch</c>.</summary>
public static class StudioWatchCommand
{
    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextWriter error, CancellationToken ct)
    {
        StudioWatchOptions options;
        try
        {
            var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value, StringComparer.Ordinal);
            options = StudioWatchOptions.Parse(args, environment);
        }
        catch (ArgumentException exception)
        {
            await error.WriteLineAsync(exception.Message);
            return 2;
        }

        RunnerOptions? runner = null;
        if (options.Handover)
        {
            try { runner = RunnerOptions.Parse([]).Options; }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException
                or UnauthorizedAccessException)
            {
                await error.WriteLineAsync($"studio-watch: no runner credential ({exception.Message}); outages are not handed over to Studio.");
            }
        }

        // The runner transport carries the TLS pin and credential of this host. It
        // is used for the health check only on the runner's own Studio origin, so
        // the credential never reaches another address.
        var sameOrigin = runner is not null
            && Uri.Compare(new Uri(runner.ServerUrl), options.HealthUrl, UriComponents.SchemeAndServer,
                UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
        using var health = sameOrigin
            ? new HttpClient(TaskServerClient.CreateServiceHandler(runner!))
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        health.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
        using var studio = runner is null ? null
            : new HttpClient(TaskServerClient.CreateServiceHandler(runner))
            {
                BaseAddress = new Uri(runner.ServerUrl), Timeout = TimeSpan.FromSeconds(30),
            };
        using var webhookHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        var channels = new List<IStudioOutageChannel> { new FileLogStudioOutageChannel(options.LogFile) };
        if (options.WebhookUrl is { } webhook) channels.Add(new WebhookStudioOutageChannel(webhookHttp, webhook));
        else await error.WriteLineAsync($"studio-watch: STUDIO_WATCH_WEBHOOK_URL is not set; outages are written to {options.LogFile} only.");

        var watcher = new StudioOutageWatcher(options, health, channels,
            studio is null ? null : new StudioOutageHttpHandover(studio, runner!.RunnerId),
            TimeProvider.System, line => error.WriteLine(line));
        await error.WriteLineAsync($"studio-watch: checking {options.HealthUrl} every {options.Interval.TotalSeconds:0} s; " +
            $"an outage opens after {options.FailureThreshold} failed checks in a row.");
        if (options.Once)
        {
            var result = await watcher.TickAsync(ct);
            await error.WriteLineAsync(result.Healthy ? "studio-watch: Studio answers." : $"studio-watch: check failed: {result.Detail}");
            return 0;
        }
        try { await watcher.RunAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        return 0;
    }
}
