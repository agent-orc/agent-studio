using System.Threading.Channels;
using AgentStudio.Cli;
using AgentStudio.Review;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5502: the pace of the short version worker, run as a hosted service on a fake clock.</summary>
public sealed class CardShortVersionWorkerTests(TaskMutationServiceTests.Host host)
    : IClassFixture<TaskMutationServiceTests.Host>
{
    private const string Text = "People can now read the card.";

    [Fact]
    public async Task Failures_end_the_round_and_lengthen_the_pause_up_to_an_hour()
    {
        CreateCards();
        await using var run = await Run.StartAsync(host, (_, _) => ScriptedOneShot.Answer(false));
        var calls = 0;
        foreach (var minutes in new[] { 4, 8, 16, 32, 60, 60 })
        {
            Assert.Equal(TimeSpan.FromMinutes(minutes), await run.Clock.NextPauseAsync());
            Assert.Equal(++calls, run.Model.Requests.Count);
            run.Clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
            Assert.Equal(calls, run.Model.Requests.Count);
            run.Clock.Advance(TimeSpan.FromSeconds(1));
        }
        await run.Clock.NextPauseAsync();
        Assert.Contains("doubles the pause", Assert.Single(run.Log));
    }

    [Fact]
    public async Task A_call_that_throws_counts_as_a_failure()
    {
        CreateCards();
        await using var run = await Run.StartAsync(host, (_, _) => throw new TaskCanceledException("Injected."));
        Assert.Equal(TimeSpan.FromMinutes(4), await run.Clock.NextPauseAsync());
        Assert.Single(run.Model.Requests);
    }

    [Fact]
    public async Task A_success_after_failures_restores_the_normal_pause()
    {
        CreateCards();
        await using var run = await Run.StartAsync(host, (_, call) => ScriptedOneShot.Answer(call > 2, Form(Text)));
        foreach (var minutes in new[] { 4, 8, 2, 2 })
        {
            var pause = await run.Clock.NextPauseAsync();
            Assert.Equal(TimeSpan.FromMinutes(minutes), pause);
            run.Clock.Advance(pause);
        }
        Assert.Collection(run.Log, line => Assert.Contains("doubles the pause", line),
            line => Assert.Contains("succeed again", line));
    }

    [Fact]
    public async Task One_card_that_always_fails_does_not_hold_back_the_others()
    {
        var cards = CreateCards();
        string? bad = null;
        await using var run = await Run.StartAsync(host, (request, _) =>
            ScriptedOneShot.Answer(request.JobId != (bad ??= request.JobId), Form(Text)));
        run.Clock.Advance(await run.Clock.NextPauseAsync());
        Assert.Equal(TimeSpan.FromMinutes(4), await run.Clock.NextPauseAsync());
        var scanner = host.Services.GetRequiredService<TaskScannerService>();
        Assert.All(cards.Where(card => card.Id != bad),
            card => Assert.Equal(Text, scanner.FindJob(card.Id, host.WatchPath)!.ShortVersion));
        Assert.Equal(2, run.Model.Requests.Count(request => request.JobId == bad));
        Assert.Equal(bad, run.Model.Requests.Last().JobId);
    }

    [Theory]
    [InlineData("quota")]
    [InlineData("host")]
    [InlineData("host-expired")]
    public async Task A_deferred_call_ends_the_round_and_keeps_the_pause(string kind)
    {
        CreateCards();
        var failed = ScriptedOneShot.Answer(false);
        var deferred = kind switch
        {
            "quota" => failed with { QuotaDeferred = true },
            "host" => failed with { HostWaiting = true },
            _ => failed with { Error = "waiting for a host with model-acceptance:claude" },
        };
        await using var run = await Run.StartAsync(host, (_, call) => call == 3 ? failed : deferred);
        foreach (var (minutes, calls) in new[] { (2, 1), (2, 2), (4, 3), (4, 4) })
        {
            var pause = await run.Clock.NextPauseAsync();
            Assert.Equal(TimeSpan.FromMinutes(minutes), pause);
            Assert.Equal(calls, run.Model.Requests.Count);
            run.Clock.Advance(pause);
        }
    }

    [Fact]
    public async Task A_blocked_provider_defers_before_the_model_is_called()
    {
        CreateCards();
        var health = host.Services.GetRequiredService<ProviderRoutingHealth>();
        for (var failure = 0; failure < 5; failure++) health.Observe("claude", ProviderCallCauses.SignInRejected);
        try
        {
            await using var run = await Run.StartAsync(host, (_, _) => ScriptedOneShot.Answer(true, Form(Text)),
                host.Services.GetRequiredService<IModelSelectionService>());
            Assert.Equal(CardShortVersionWorker.NormalPause, await run.Clock.NextPauseAsync());
            Assert.Empty(run.Model.Requests);
        }
        finally
        {
            health.Observe("claude", ProviderCallCauses.Completed);
        }
    }

    private const string AsksForText =
        "Your request is a summary task. Please provide the text for me to summarize, or tell me what you'd like me to do with this material.";

    [Theory]
    [InlineData(AsksForText)]
    [InlineData("I don’t see any card content. Please share the text and I’ll write a short version.")]
    [InlineData("This message appears to be a summary request. Let me know how you would like me to continue.")]
    public void A_reply_that_addresses_the_caller_is_refused(string text)
    {
        var answer = CardShortVersion.ReadReply(Form(text));
        Assert.Equal(ShortVersionOutcome.Failed, answer.Outcome);
        Assert.True(answer.Refused);
        Assert.Null(answer.Text);
    }

    [Theory]
    [InlineData("A lost server is back in 4 minutes.")]
    [InlineData("People can see what changed before they open the full card.")]
    [InlineData("Build receipts are easy to find. Review the result and decide whether to accept it.")]
    [InlineData("Cards no longer show replies that ask for text. Your request is answered within a minute.")]
    [InlineData("The start page is ready. Please provide the text for the welcome message.")]
    [InlineData("I messaggi sono visibili. Controlla la ricevuta.")]
    public void A_real_short_version_passes(string text)
    {
        var answer = CardShortVersion.ReadReply(Form(text));
        Assert.Equal(new ShortVersionAnswer(ShortVersionOutcome.Generated, text), answer);
    }

    [Theory]
    [InlineData(AsksForText)]
    [InlineData("")]
    [InlineData("{\"shortVersion\":\"\",\"cannotSummarize\":true}")]
    [InlineData("{\"shortVersion\":null,\"cannotSummarize\":false}")]
    [InlineData("{shortVersion}")]
    [InlineData("{\"shortVersion\":\"Broken \\ud800 text.\",\"cannotSummarize\":false}")]
    public void A_reply_without_a_usable_form_is_refused(string reply)
        => Assert.True(CardShortVersion.ReadReply(reply).Refused);

    [Fact]
    public async Task A_refused_reply_keeps_the_earlier_text_and_is_tried_again_later()
    {
        var card = CreateCards()[0];
        var scanner = host.Services.GetRequiredService<TaskScannerService>();
        TaskInfo Read() => scanner.FindJob(card.Id, host.WatchPath)!;
        Publish(Read(), Text);
        File.WriteAllText(Path.Combine(card.FolderPath, "status.md"), "Changed result.");
        var asked = false;
        await using var run = await Run.StartAsync(host, (request, _) =>
        {
            var refuse = request.JobId == card.Id && !asked;
            asked |= refuse;
            return ScriptedOneShot.Answer(true, Form(refuse ? AsksForText : "People can now read the new result."));
        });
        var pause = await run.Clock.NextPauseAsync();
        Assert.Equal(TimeSpan.FromMinutes(4), pause);
        Assert.Equal(card.Id, run.Model.Requests.Last().JobId);
        Assert.Equal(Text, Read().ShortVersion);
        Assert.True(Read().ShortVersionGenerated);
        Assert.Contains("addresses the caller", Assert.Single(run.Log));

        run.Clock.Advance(pause);
        Assert.Equal(CardShortVersionWorker.NormalPause, await run.Clock.NextPauseAsync());
        Assert.Equal("People can now read the new result.", Read().ShortVersion);
    }

    [Fact]
    public async Task A_stored_refused_text_is_made_again_unless_a_person_wrote_it()
    {
        var cards = CreateCards();
        var scanner = host.Services.GetRequiredService<TaskScannerService>();
        TaskInfo Read(int index) => scanner.FindJob(cards[index].Id, host.WatchPath)!;
        Publish(Read(0), AsksForText);
        Assert.Contains("Your request is a summary task", File.ReadAllText(Path.Combine(cards[0].FolderPath, "task.json")));
        host.Mutations.WriteShortVersion(cards[1].Id, AsksForText, host.WatchPath);
        Assert.Null(Read(0).ShortVersion);

        await using var run = await Run.StartAsync(host, (_, _) => ScriptedOneShot.Answer(true, Form(Text)));
        await run.Clock.NextPauseAsync();

        Assert.Equal(Text, Read(0).ShortVersion);
        Assert.DoesNotContain("Your request is a summary task", File.ReadAllText(Path.Combine(cards[0].FolderPath, "task.json")));
        Assert.Equal(AsksForText, Read(1).ShortVersion);
        Assert.False(Read(1).ShortVersionGenerated);
        Assert.DoesNotContain(run.Model.Requests, request => request.JobId == cards[1].Id);
    }

    private static string Form(string text) =>
        System.Text.Json.JsonSerializer.Serialize(new { shortVersion = text, cannotSummarize = false });

    /// <summary>Stores a generated text for the current input, as a round before the reply check did.</summary>
    private void Publish(TaskInfo card, string text)
    {
        var language = CardShortVersion.Language(host.Services.GetRequiredService<IConfiguration>());
        host.Mutations.PublishShortVersion(card, language, CardShortVersion.Digest(CardShortVersion.Input(card, language)), text);
    }

    private List<TaskInfo> CreateCards() => [host.CreateCard(), host.CreateCard(), host.CreateCard()];

    internal sealed class Run : ILogger<CardShortVersionWorker>, IAsyncDisposable
    {
        private CardShortVersionWorker? _worker;
        public PauseClock Clock { get; } = new();
        public List<string> Log { get; } = [];
        public ShortBriefRequests Requests { get; } = new();
        public required ScriptedOneShot Model { get; init; }

        public static async Task<Run> StartAsync(TaskMutationServiceTests.Host host,
            Func<CliOneShotRequest, int, CliOneShotResult> answer, IModelSelectionService? selection = null,
            string? language = null)
        {
            var calls = 0;
            var run = new Run { Model = new ScriptedOneShot(request => answer(request, ++calls)) };
            var config = host.Services.GetRequiredService<IConfiguration>();
            if (language is not null)
                config = new ConfigurationBuilder().AddConfiguration(config)
                    .AddInMemoryCollection([new("Cards:ReaderLanguage", language)]).Build();
            var summaries = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config,
                host.Services.GetRequiredService<RuntimePromptService>(),
                oneShotRegistry: new CliOneShotRegistry([run.Model], modelSelection: selection));
            run._worker = new CardShortVersionWorker(host.Services.GetRequiredService<TaskScannerService>(),
                host.Mutations, summaries, run.Requests, config, run.Clock, run);
            await run._worker.StartAsync(CancellationToken.None);
            return run;
        }

        public async ValueTask DisposeAsync()
        {
            await _worker!.StopAsync(CancellationToken.None);
            _worker.Dispose();
        }

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        bool ILogger.IsEnabled(LogLevel logLevel) => true;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Log.Add(formatter(state, exception));
    }
}

/// <summary>A fake clock that reports each delay once its timer is armed, so advancing cannot race it.</summary>
internal sealed class PauseClock : FakeTimeProvider
{
    private readonly Channel<TimeSpan> _pauses = Channel.CreateUnbounded<TimeSpan>();

    public Task<TimeSpan> NextPauseAsync() => _pauses.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        _pauses.Writer.TryWrite(dueTime);
        return timer;
    }
}

/// <summary>A Claude one-shot whose answers the test decides.</summary>
internal sealed class ScriptedOneShot(Func<CliOneShotRequest, CliOneShotResult> answer) : ICliOneShot
{
    public string CliType => CliTypes.Claude;
    public List<CliOneShotRequest> Requests { get; } = [];

    public Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        return Task.FromResult(answer(request));
    }

    public static CliOneShotResult Answer(bool ok, string text = "ok", string error = "Injected failure.")
    {
        var at = DateTime.UnixEpoch;
        return CliOneShotResult.SpawnFailure(error, at, at) with
        {
            Ok = ok, ExitCode = ok ? 0 : 1, ParsedText = ok ? text : "", Error = ok ? null : error,
        };
    }
}
