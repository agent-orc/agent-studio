using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Tasks;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

/// <summary>
/// End-to-end coverage for the AGT-2703 conditional board read. The board poll
/// is the largest response this API produces (~1.9 MB measured), and an
/// unchanged board re-sent all of it every two seconds. What is pinned here:
/// <list type="bullet">
///   <item>an unchanged board answers <c>304</c> with an empty body;</item>
///   <item>a changed board answers <c>200</c> under a new tag;</item>
///   <item>the same board under a different request variant never reuses a
///   tag, so an opted-out client cannot be served the opted-in payload;</item>
///   <item><c>includeLegacyReviewLane=false</c> drops the duplicated
///   auto-review lane while the default request keeps the pre-ADR-0025
///   contract;</item>
///   <item>the list read (<c>GET /api/tasks/</c>) validates the same way.</item>
/// </list>
/// </summary>
public sealed class BoardConditionalReadTests : IClassFixture<BoardConditionalReadTests.Host>
{
    internal const string ProjectName = "board-etag-test";

    private readonly Host _host;
    private readonly string _watchPath;
    private readonly ITestOutputHelper _output;

    public BoardConditionalReadTests(Host host, ITestOutputHelper output)
    {
        _host = host;
        _host.Reset();
        _watchPath = host.WatchPath(ProjectName);
        _output = output;
    }

    /// <summary>
    /// The one project this class reads, in the host's own workspace. The
    /// workspace is the <c>TaskRepository</c> as much as the watch path's
    /// parent: left unset it resolves to the machine-wide LocalAppData
    /// <c>project-settings.json</c>, which every other host in the run that
    /// does not isolate also reads and writes. The board ETag folds
    /// <c>ProjectSettingsService.Version</c> and the settings themselves reach
    /// the response through the lane sort and the live-status projection, so a
    /// shared settings file makes this class's results depend on what ran
    /// beside it.
    /// </summary>
    public sealed class Host() : BoardTestHost("atp-board-etag-tests-", ProjectName)
    {
        private Action? _beforeRefresh;

        internal void SetRefreshGate(Action? gate) => Volatile.Write(ref _beforeRefresh, gate);

        protected override void ConfigureServices(IServiceCollection services)
        {
            services.AddHostedService(provider => provider.GetRequiredService<GitStateIndexService>());
            services.AddSingleton(provider =>
            {
                var scanner = provider.GetRequiredService<TaskScannerService>();
                return new TaskIndexCache(
                    scanner,
                    provider.GetRequiredService<ILogger<TaskIndexCache>>(),
                    provider.GetRequiredService<IConfiguration>(),
                    scanner.ScanAllJobsRaw,
                    beforeRefreshGenerationCapture: () => Volatile.Read(ref _beforeRefresh)?.Invoke(),
                    timeProvider: provider.GetRequiredService<TimeProvider>(),
                    incremental: true);
            });
        }

        protected override IEnumerable<KeyValuePair<string, string?>> Settings() => ClockSettings;
    }

    /// <summary>
    /// The two recurring background clocks, pushed past the lifetime of a
    /// test. Both re-publish an input the validator folds in even when the
    /// board did not move: the task index bumps its generation on every safety
    /// rescan, including one that found nothing changed, and the Git-state
    /// sweep can start another index run. A conditional pair whose two reads
    /// straddle either boundary then answers 200 for a board that stood still -
    /// measured directly: with the safety TTL at 1 s the second read sees
    /// generation 3 where the first saw 2. These tests run for tens of seconds
    /// under a loaded suite, which is long enough to reach the 30 s default.
    /// What this class pins is the validator, not those timers -
    /// ChangedBoard_AnswersTwoHundredUnderANewTag drives the index explicitly
    /// instead of waiting for one - so they are moved out of the way rather
    /// than raced with.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string?> ClockSettings = new Dictionary<string, string?>
    {
        ["TaskIndexCache:SafetyTtlSeconds"] = "3600",
        ["GitStateIndex:SweepIntervalSeconds"] = "3600",
        // This fixture intentionally has no Git repository. Its
        // unavailable state is terminal for this validator test.
        ["GitStateIndex:MaxRetries"] = "0",
    };

    private HttpClient CreateClient()
    {
        var client = _host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    /// <summary>
    /// Blocks until the host's background index work has settled, so a
    /// conditional pair taken afterwards measures the validator rather than
    /// boot scheduling.
    ///
    /// <para>The <c>GitStateIndexService</c> runs a "startup" pass per
    /// repository as soon as the host is up, publishing first the
    /// mid-refresh marker and then the snapshot. Both are folded into the
    /// board validator by <c>BoardReadSignatureSource</c> - correctly, since
    /// the response carries <c>gitStateAt</c> and <c>stale</c> - so a read
    /// taken while that pass is still in flight is a read of a board that is
    /// still moving, and the next one cannot validate against it. Measured:
    /// holding the pass back past the first read takes the projection
    /// generation from 0 to 2 between two reads of an unchanged board, and
    /// the second answers 200. On an idle host the pass finishes about a
    /// second before the first request, which is the entire margin a loaded
    /// suite erases.</para>
    ///
    /// <para>The wait is on what the product publishes, not on a sleep: the
    /// indexer's own per-repository status (<see
    /// cref="GitStateIndexService.GetRepositoryStatuses"/>, the same surface
    /// the Admin git-telemetry page reads) plus the generation counters the
    /// validator itself folds in. Quiescence is "every repository has a
    /// snapshot and none is refreshing, and no generation moved across a quiet
    /// window".</para>
    /// </summary>
    internal static async Task WaitForBoardQuiescenceAsync(IServiceProvider services)
    {
        var indexer = services.GetRequiredService<GitStateIndexService>();
        var scanner = services.GetRequiredService<TaskScannerService>();
        var gitProjection = services.GetRequiredService<TaskListGitProjectionCache>();
        var sidecars = services.GetRequiredService<TaskSidecarGeneration>();
        var settings = services.GetRequiredService<ProjectSettingsService>();

        (long Tasks, long Git, long Sidecars, long Settings) Generations()
            => (scanner.SnapshotGeneration, gitProjection.Generation, sidecars.Generation, settings.Version);

        // Long enough to survive a fully saturated host, short enough that a
        // genuinely stuck indexer fails the test instead of hanging the run.
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(2);
        var quietWindow = TimeSpan.FromSeconds(1);

        var settledSince = (DateTime?)null;
        var lastGenerations = Generations();
        while (true)
        {
            var statuses = indexer.GetRepositoryStatuses();
            var indexed = statuses.Count > 0
                && statuses.All(status => !status.Refreshing
                    && (status.GitStateAt is not null
                        || status.ReasonCode == "repository-unavailable"));
            var generations = Generations();

            if (indexed && generations == lastGenerations)
            {
                settledSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - settledSince >= quietWindow) return;
            }
            else
            {
                settledSince = null;
                lastGenerations = generations;
            }

            if (DateTime.UtcNow > deadline)
                throw new TimeoutException(
                    "The board did not reach a quiescent state: "
                    + $"repositories=[{string.Join(";", statuses.Select(s => $"{s.ProjectName}:indexed={s.GitStateAt is not null}:refreshing={s.Refreshing}"))}] "
                    + $"generations={generations}");

            await Task.Delay(25);
        }
    }

    /// <summary>
    /// Returns once <paramref name="route"/> has actually stopped moving: two
    /// back-to-back reads answer with the same validator.
    ///
    /// <para><see cref="WaitForBoardQuiescenceAsync"/> pins the two recurring
    /// clocks and the Git-state startup pass, which is what a *loaded* host
    /// used to lose. It cannot pin the last input: boot writes inside the watch
    /// path (the registry file, the rebuilt layout index, the log directory)
    /// reach the task index through the FileSystemWatcher's debounced path, and
    /// under load that delivery arrives after the generation counters have
    /// already looked still. Measured here: one run in ten of
    /// <c>ListRead_ValidatesTheSameWay</c> still answered 200 to the second read
    /// with the quiescence wait alone.</para>
    ///
    /// <para>So the board's own validator is the thing waited on. This does not
    /// soften what the class pins: the assertion afterwards is still a single
    /// conditional pair that must answer 304. A validator that changed on every
    /// read of an unchanged board - the regression these tests exist to catch -
    /// never produces two equal tags, so this wait times out and fails the test
    /// rather than papering over it.</para>
    /// </summary>
    internal static async Task WaitForSettledValidatorAsync(HttpClient client, string route)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(2);
        var previous = (await GetAsync(client, route)).ETag;
        while (true)
        {
            var current = (await GetAsync(client, route)).ETag;
            if (!string.IsNullOrWhiteSpace(current) && current == previous) return;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException(
                    $"The validator for {route} never settled: last two tags were "
                    + $"'{previous}' and '{current}'.");
            previous = current;
            await Task.Delay(25);
        }
    }

    private void Seed(string slug, string title, string state, string? key = null)
        => Seed(_watchPath, slug, title, state, key);

    internal static void Seed(string watchPath, string slug, string title, string state, string? key = null)
    {
        var dir = Path.Combine(watchPath, state, slug);
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, "task.json"),
            key is null
                ? JsonSerializer.Serialize(new { id = slug, title, state, order = 1, agent = "claude" })
                : JsonSerializer.Serialize(new { id = slug, key, title, state, order = 1, agent = "claude" }));
    }

    internal static async Task<(HttpStatusCode Status, string? ETag, string Body)> GetAsync(
        HttpClient client, string url, string? ifNoneMatch = null, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (ifNoneMatch is not null) request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        using var response = await client.SendAsync(request, cancellationToken);
        return (response.StatusCode, response.Headers.ETag?.ToString(),
            await response.Content.ReadAsStringAsync(cancellationToken));
    }

    [Fact]
    public async Task UnchangedBoard_AnswersNotModifiedWithAnEmptyBody()
    {
        Seed("t-1", "First task", TaskStates.Ready);
        using var client = CreateClient();
        await WaitForBoardQuiescenceAsync(_host.Services);
        await WaitForSettledValidatorAsync(client, "/api/tasks/grouped");

        var first = await GetAsync(client, "/api/tasks/grouped");
        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.False(string.IsNullOrWhiteSpace(first.ETag));
        Assert.Contains("t-1", first.Body, StringComparison.Ordinal);

        var second = await GetAsync(client, "/api/tasks/grouped", first.ETag);

        Assert.Equal(HttpStatusCode.NotModified, second.Status);
        Assert.Equal(string.Empty, second.Body);
        // The validator is re-stated so the client can keep polling conditionally.
        Assert.Equal(first.ETag, second.ETag);
    }

    /// <summary>
    /// Two reads of a board on which no task changed return the same tag and
    /// the same bytes, even when a no-op index rescan lands between them and
    /// the read-time clock has moved. The parked card and the held Ready card
    /// are the two shapes that used to carry a seconds counter (parked age,
    /// pickup-hold age), which made every rebuilt body differ.
    /// </summary>
    [Fact]
    public async Task UnchangedBoard_KeepsItsTagAndBytesAcrossANoOpRescan()
    {
        var parked = Path.Combine(_watchPath, TaskStates.Escalated, "t-parked");
        Directory.CreateDirectory(parked);
        File.WriteAllText(Path.Combine(parked, "task.json"), JsonSerializer.Serialize(new
        {
            id = "t-parked", key = "BET-1", title = "Parked for a decision", state = TaskStates.Escalated,
            order = 1, agent = "claude",
        }));
        ParkedBlockerMarker.Write(parked, new ParkedBlockerRecord
        {
            BlockerType = "operator-decision",
            Lane = TaskStates.Escalated,
            // Any fixed instant in the past; the card must not age it per read.
            ParkedAt = new FakeTimeProvider().GetUtcNow().UtcDateTime,
            Reason = "Waiting for the operator.",
            Condition = new ParkedBlockerCondition { Kind = "manual", Description = "Only a person can clear this park." },
        });
        var waiting = Path.Combine(_watchPath, TaskStates.Ready, "t-waiting");
        Directory.CreateDirectory(waiting);
        File.WriteAllText(Path.Combine(waiting, "task.json"), JsonSerializer.Serialize(new
        {
            id = "t-waiting", key = "BET-2", title = "Waits on the parked card", state = TaskStates.Ready,
            order = 1, agent = "claude", references = new { dependsOn = new[] { "BET-1" } },
        }));
        using var client = CreateClient();
        await WaitForBoardQuiescenceAsync(_host.Services);
        await WaitForSettledValidatorAsync(client, "/api/tasks/grouped");

        var first = await GetAsync(client, "/api/tasks/grouped");
        Assert.Contains("\"parkedBlocker\"", first.Body, StringComparison.Ordinal);
        Assert.Contains("\"pickupHold\"", first.Body, StringComparison.Ordinal);

        // Let the old per-read counters tick over, then publish a new index
        // generation for a board that did not change.
        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        _host.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();

        var validated = await GetAsync(client, "/api/tasks/grouped", first.ETag);
        var reread = await GetAsync(client, "/api/tasks/grouped");

        Assert.Equal(HttpStatusCode.NotModified, validated.Status);
        Assert.Equal(first.ETag, validated.ETag);
        Assert.Equal(HttpStatusCode.OK, reread.Status);
        Assert.Equal(first.ETag, reread.ETag);
        Assert.Equal(first.Body, reread.Body);
    }

    [Fact]
    public async Task ChangedBoard_AnswersTwoHundredUnderANewTag()
    {
        Seed("t-1", "First task", TaskStates.Ready);
        using var client = CreateClient();
        await WaitForBoardQuiescenceAsync(_host.Services);
        await WaitForSettledValidatorAsync(client, "/api/tasks/grouped");

        var before = await GetAsync(client, "/api/tasks/grouped");

        Seed("t-2", "Second task", TaskStates.Ready);
        // Stand in for the watcher event the FileSystemWatcher would deliver, so
        // the assertion is about the validator rather than about debounce timing.
        var scanner = _host.Services.GetRequiredService<TaskScannerService>();
        Assert.Equal(2, _host.Services.GetRequiredService<TaskIndexCache>().ForceRefresh());
        Assert.Contains(scanner.ScanAllJobs(), task => task.Id == "t-2");

        var after = await GetAsync(client, "/api/tasks/grouped", before.ETag);

        Assert.Equal(HttpStatusCode.OK, after.Status);
        Assert.NotEqual(before.ETag, after.ETag);
        Assert.Contains("t-2", after.Body, StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-3094: a claim files its lease under the card key, not under the
    /// composite scanner key. Once the board looks the lease up by that key, a
    /// lease change has to move the tag. The card sits in Ready so the
    /// Progress clock tick cannot be what moved it.
    /// </summary>
    [Fact]
    public async Task RunLeaseOnAKeyedCard_AnswersTwoHundredUnderANewTag()
    {
        Seed("t-keyed", "Keyed task", TaskStates.Ready, key: "AGT-ETAG-RUN");
        using var client = CreateClient();
        await WaitForBoardQuiescenceAsync(_host.Services);
        await WaitForSettledValidatorAsync(client, "/api/tasks/grouped");

        var before = await GetAsync(client, "/api/tasks/grouped");
        var acquired = _host.Services.GetRequiredService<RunLeaseService>().TryAcquire(
            new RunLeaseAcquireRequest(
                "AGT-ETAG-RUN", "agent-runner-etag", "agent-runner-etag", "linux-host", 4321, "remote"));
        var after = await GetAsync(client, "/api/tasks/grouped", before.ETag);

        Assert.NotNull(acquired.Lease);
        Assert.Equal(HttpStatusCode.OK, after.Status);
        Assert.NotEqual(before.ETag, after.ETag);
        Assert.Contains("agent-runner-etag", after.Body, StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-3094: the Auto Review queue line names the review's lease holder or
    /// its terminal outcome. A review that fails without its queue position
    /// moving still has to move the tag.
    /// </summary>
    [Fact]
    public async Task ReviewAttemptFailing_AnswersTwoHundredUnderANewTag()
    {
        const string key = "AGT-ETAG-REVIEW";
        Seed("t-review-keyed", "Keyed review", TaskStates.AutoReview, key: key);
        using var client = CreateClient();
        var authority = _host.Services.GetRequiredService<AttemptAuthorityService>();
        var run = authority.AcquireRun(key, "PROJ-1", null, "runner", "host", 60, "etag-run-create").RunAttempt!;
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "etag-run-complete"),
            Outcome = "done",
            ResultSha = "sha-etag",
        });
        var review = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            key, "PROJ-1", "sha-etag", run.AttemptId, "req", "policy", [], "etag-review-create")).ReviewAttempt!;
        var leased = authority.ClaimReview(
            review.AttemptId, "kori-review", "review-host", 600, "etag-review-claim").ReviewAttempt!;
        await WaitForBoardQuiescenceAsync(_host.Services);
        await WaitForSettledValidatorAsync(client, "/api/tasks/grouped");

        var before = await GetAsync(client, "/api/tasks/grouped");
        var failed = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(leased.AttemptId, leased.LastFence, leased.AuthorityEpoch, "etag-review-settle"),
            "sha-etag", ReviewTerminalOutcome.InfrastructureFailure, "DiagnosisMissing"));
        var after = await GetAsync(client, "/api/tasks/grouped", before.ETag);

        Assert.Contains("kori-review", before.Body, StringComparison.Ordinal);
        Assert.Equal(AttemptWriteStatus.Accepted, failed.Status);
        Assert.Equal(HttpStatusCode.OK, after.Status);
        Assert.NotEqual(before.ETag, after.ETag);
        Assert.Contains("infrastructureFailure", after.Body, StringComparison.Ordinal);

        // AGT-3690: the scheduled retry turns the line into a named loss with
        // the retry number, under a new tag.
        Assert.True(authority.ScheduleReviewInfrastructureRetry(leased.AttemptId, "ExecutorRestarted").Accepted);
        var scheduled = await GetAsync(client, "/api/tasks/grouped", after.ETag);
        Assert.Equal(HttpStatusCode.OK, scheduled.Status);
        Assert.NotEqual(after.ETag, scheduled.ETag);
        Assert.Contains("retry-scheduled", scheduled.Body, StringComparison.Ordinal);
        Assert.Contains("Automatic retry 1 of 2", scheduled.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IntegrationHoldChange_AnswersTwoHundredUnderANewTag()
    {
        const string id = "held-delivery";
        Seed(id, "Held delivery", TaskStates.AutoReview);
        using var client = CreateClient();
        var board = _host.Services.GetRequiredService<DeliveryIntegrationQueueBoard>();
        var since = DateTimeOffset.UnixEpoch;
        var hold = new ObservedConflictHold("reserving-card", "develop", since, null, ["shared.cs"])
        {
            CardKey = "AGT-4099",
            HeldSinceUtc = since,
        };
        try
        {
            var row = new DeliveryIntegrationQueueRow(id, DeliveryIntegrationQueueBoard.Waiting, since);
            board.Publish(ProjectName, [row]);
            await WaitForBoardQuiescenceAsync(_host.Services);
            await WaitForSettledValidatorAsync(client, "/api/tasks/grouped");
            var before = await GetAsync(client, "/api/tasks/grouped");

            board.Publish(ProjectName, [row with { Holds = [hold] }]);
            var held = await GetAsync(client, "/api/tasks/grouped", before.ETag);
            Assert.Equal(HttpStatusCode.OK, held.Status);
            Assert.NotEqual(before.ETag, held.ETag);
            Assert.Contains("held by the conflict recovery of AGT-4099 for shared.cs", held.Body, StringComparison.Ordinal);

            board.Publish(ProjectName, [row with { Holds = [hold with { ConflictPaths = ["other.cs"] }] }]);
            var changed = await GetAsync(client, "/api/tasks/grouped", held.ETag);
            Assert.Equal(HttpStatusCode.OK, changed.Status);
            Assert.NotEqual(held.ETag, changed.ETag);
            Assert.Contains("held by the conflict recovery of AGT-4099 for other.cs", changed.Body, StringComparison.Ordinal);
        }
        finally
        {
            board.Clear(ProjectName);
        }
    }

    [Fact]
    public async Task RequestVariantsDoNotShareATag()
    {
        Seed("t-1", "First task", TaskStates.AutoReview);
        using var client = CreateClient();
        await WaitForBoardQuiescenceAsync(_host.Services);

        var standard = await GetAsync(client, "/api/tasks/grouped");
        var withoutAlias = await GetAsync(client, "/api/tasks/grouped?includeLegacyReviewLane=false");
        var withFixtures = await GetAsync(client, "/api/tasks/grouped?includeFixtures=true");

        Assert.NotEqual(standard.ETag, withoutAlias.ETag);
        Assert.NotEqual(standard.ETag, withFixtures.ETag);

        // Holding one variant's tag must never validate another variant.
        var crossVariant = await GetAsync(
            client, "/api/tasks/grouped?includeLegacyReviewLane=false", standard.ETag);
        Assert.Equal(HttpStatusCode.OK, crossVariant.Status);
    }

    [Fact]
    public async Task LegacyReviewAlias_IsServedByDefaultAndDroppedOnOptOut()
    {
        Seed("t-review", "Awaiting auto review", TaskStates.AutoReview);
        using var client = CreateClient();

        using var standard = JsonDocument.Parse((await GetAsync(client, "/api/tasks/grouped")).Body);
        var standardRoot = standard.RootElement;
        Assert.Equal(1, standardRoot.GetProperty("autoReview").GetArrayLength());
        // Pre-ADR-0025 clients still get the populated alias, byte for byte.
        Assert.Equal(1, standardRoot.GetProperty("review").GetArrayLength());

        using var optedOut = JsonDocument.Parse(
            (await GetAsync(client, "/api/tasks/grouped?includeLegacyReviewLane=false")).Body);
        var optedOutRoot = optedOut.RootElement;
        Assert.Equal(1, optedOutRoot.GetProperty("autoReview").GetArrayLength());
        // The key stays so the payload still parses; the duplicated lane is gone.
        Assert.Equal(0, optedOutRoot.GetProperty("review").GetArrayLength());
    }

    /// <summary>
    /// What the opt-out is worth, asserted on structure rather than on a
    /// comparison of two responses' byte totals.
    ///
    /// <para>Comparing <c>standard.Body.Length</c> against
    /// <c>optedOut.Body.Length</c> looks like the direct measurement, but the
    /// two numbers come from two board reads and therefore from two board
    /// states. Several ETag inputs move with no file changing - the git
    /// projection publishes its first index asynchronously, and on this
    /// 25-card auto-review board the post-processing queue positions folded in
    /// per card shift as the background worker drains them. Under a loaded
    /// full-suite run that lands between the reads, and the size comparison
    /// then measures scheduling instead of the payload. The duplicated lane is
    /// measured inside a single response instead, where nothing can move it.</para>
    /// </summary>
    [Fact]
    public async Task OptingOutOfTheLegacyAlias_RemovesASecondCopyOfTheAutoReviewLane()
    {
        // The duplicated lane is a share of the response proportional to how
        // many cards sit in auto-review, which on a review-heavy board is the
        // largest lane there is.
        const int cards = 25;
        for (var i = 0; i < cards; i++)
            Seed($"t-review-{i}", $"Awaiting auto review {i}", TaskStates.AutoReview);
        using var client = CreateClient();
        await WaitForBoardQuiescenceAsync(_host.Services);
        await WaitForSettledValidatorAsync(client, "/api/tasks/grouped");

        var standard = await GetAsync(client, "/api/tasks/grouped");
        var optedOut = await GetAsync(client, "/api/tasks/grouped?includeLegacyReviewLane=false");
        var validated = await GetAsync(client, "/api/tasks/grouped", standard.ETag);

        using var standardDoc = JsonDocument.Parse(standard.Body);
        using var optedOutDoc = JsonDocument.Parse(optedOut.Body);
        var standardAutoReview = standardDoc.RootElement.GetProperty("autoReview");
        var standardAlias = standardDoc.RootElement.GetProperty("review");

        // The default request keeps the pre-ADR-0025 contract: the alias is
        // populated, and it carries the auto-review lane a second time.
        Assert.Equal(cards, standardAutoReview.GetArrayLength());
        Assert.Equal(cards, standardAlias.GetArrayLength());
        // Byte for byte the same lane, which is what makes it pure overhead.
        Assert.Equal(standardAutoReview.GetRawText(), standardAlias.GetRawText());

        // The opt-out keeps the key - an older client still parses the payload -
        // and stops paying for the duplicate.
        Assert.Equal(cards, optedOutDoc.RootElement.GetProperty("autoReview").GetArrayLength());
        Assert.Equal(0, optedOutDoc.RootElement.GetProperty("review").GetArrayLength());

        var aliasBytes = standardAlias.GetRawText().Length;
        _output.WriteLine($"grouped-payload-bytes legacyAlias={standard.Body.Length} "
            + $"optedOut={optedOut.Body.Length} aliasLane={aliasBytes} "
            + $"validated={validated.Body.Length} validatedStatus={validated.Status} cards={cards}");

        // "Measurably smaller" stated against the one response it was measured
        // in: on a review-heavy board the alias is not a rounding error, it is
        // a large fraction of everything sent. Both sides come from
        // standard.Body, so no concurrent board movement can affect the ratio.
        Assert.True(
            aliasBytes > standard.Body.Length / 4,
            $"expected the alias lane to be a large share of the response, "
            + $"got {aliasBytes} of {standard.Body.Length} bytes");

        // The validated poll is the real saving. Whether it can validate at all
        // depends on those same background inputs, so the invariant asserted
        // here is the protocol one, which holds either way; that an idle board
        // does validate is pinned by UnchangedBoard_AnswersNotModifiedWithAnEmptyBody.
        if (validated.Status == HttpStatusCode.NotModified)
            Assert.Equal(0, validated.Body.Length);
        else
            Assert.Equal(HttpStatusCode.OK, validated.Status);
    }

    [Fact]
    public async Task ListRead_ValidatesTheSameWay()
    {
        Seed("t-1", "First task", TaskStates.Ready);
        using var client = CreateClient();
        await WaitForBoardQuiescenceAsync(_host.Services);
        await WaitForSettledValidatorAsync(client, "/api/tasks/");

        var first = await GetAsync(client, "/api/tasks/");
        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.False(string.IsNullOrWhiteSpace(first.ETag));

        var second = await GetAsync(client, "/api/tasks/", first.ETag);

        Assert.Equal(HttpStatusCode.NotModified, second.Status);
        Assert.Equal(string.Empty, second.Body);
    }

    internal const string Grouped = "/api/tasks/grouped";

    /// <summary>
    /// The validator folds the request's pinned generation, so a publish that
    /// lands after the read took its snapshot cannot label the older body with
    /// the newer generation.
    /// </summary>
    [Fact]
    public async Task GroupedTag_NamesThePinnedGeneration_WhenAPublishLandsMidRequest()
    {
        Seed("t-1", "First task", TaskStates.Ready);
        using var client = CreateClient();
        await WaitForBoardQuiescenceAsync(_host.Services);
        _ = await GetAsync(client, Grouped);
        var services = _host.Services;
        var scanner = services.GetRequiredService<TaskScannerService>();
        var cache = services.GetRequiredService<TaskIndexCache>();

        var publication = await scanner.AcquireBoardReadAsync(DefaultClientIdentity.Id, CancellationToken.None);
        Assert.NotNull(publication);
        cache.ForceRefresh();
        Assert.True(cache.Generation > publication.Generation);

        string token;
        using (scanner.PinBoardRead(publication))
        {
            var jobs = scanner.ScanAllJobs();
            token = services.GetRequiredService<BoardReadSignatureSource>().Compose(
                "tasks/grouped",
                "variant",
                jobs,
                services.GetRequiredService<TaskListGitProjectionCache>().ReadFreshness(jobs),
                services.GetRequiredService<CliRouter>(),
                services.GetRequiredService<AgentStudio.Runner.TaskRunnerService>());
        }

        var tasksPart = Assert.Single(token.Split('\u001f'), part => part.StartsWith("tasks=", StringComparison.Ordinal));
        Assert.Equal("tasks=" + publication.Generation.ToString(CultureInfo.InvariantCulture), tasksPart);
    }

    /// <summary>
    /// A reorder is published in the background. The board stays responsive
    /// while the index refresh runs and eventually returns the new order.
    /// </summary>
    [Fact]
    public async Task WritersOwnReorder_EventuallyAppearsWithoutBlockingGroupedReads()
    {
        Seed("t-a", "Task A", TaskStates.Ready);
        Seed("t-b", "Task B", TaskStates.Ready);
        using var client = CreateClient();
        await WaitForBoardQuiescenceAsync(_host.Services);

        var initialOrder = await ReadReadyOrderAsync();
        Assert.Equal(new[] { "t-a", "t-b" }, initialOrder.Order());
        var order = initialOrder.Reverse().ToArray();
        var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hangGuard = TimeSpan.FromMinutes(1);
        using var deadline = new CancellationTokenSource(hangGuard);
        Task<TaskIndexPublication>? publication = null;
        _host.SetRefreshGate(() =>
        {
            refreshEntered.TrySetResult();
            releaseRefresh.Task.GetAwaiter().GetResult();
        });
        try
        {
            using var reorder = await client.PostAsJsonAsync("/api/tasks/reorder", new
            {
                jobs = order.Select(id => new { jobId = id, watchPath = _watchPath }),
            }, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, reorder.StatusCode);

            publication = _host.Index.WaitForCurrentMutationPublicationAsync(deadline.Token);
            await refreshEntered.Task.WaitAsync(deadline.Token);
            Assert.Equal(initialOrder, await ReadReadyOrderAsync(deadline.Token));
            Assert.False(publication.IsCompleted, "The reorder published while the refresh was held.");
        }
        finally
        {
            var refresh = _host.Index.RefreshInFlight;
            _host.SetRefreshGate(null);
            releaseRefresh.SetResult();
            if (refresh is not null)
                await refresh.WaitAsync(hangGuard);
        }

        await publication;
        Assert.Equal(order, await ReadReadyOrderAsync(deadline.Token));

        async Task<string[]> ReadReadyOrderAsync(CancellationToken cancellationToken = default)
        {
            var board = await GetAsync(client, Grouped, cancellationToken: cancellationToken);
            Assert.Equal(HttpStatusCode.OK, board.Status);
            using var document = JsonDocument.Parse(board.Body);
            return document.RootElement.GetProperty("ready").EnumerateArray()
                .Select(card => card.GetProperty("id").GetString()!)
                .ToArray();
        }
    }

    [Fact]
    public async Task GitStateHeadersSurviveANotModifiedAnswer()
    {
        Seed("t-1", "First task", TaskStates.Ready);
        using var client = CreateClient();
        await WaitForBoardQuiescenceAsync(_host.Services);
        await WaitForSettledValidatorAsync(client, "/api/tasks/grouped");

        var first = await GetAsync(client, "/api/tasks/grouped");

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/tasks/grouped");
        request.Headers.TryAddWithoutValidation("If-None-Match", first.ETag);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
        // The board reads freshness from headers, not from the body, so a
        // validated response still has to carry it.
        Assert.True(response.Headers.Contains("X-Git-State-Stale"));
    }
}

/// <summary>
/// The two <see cref="BoardConditionalReadTests"/> cases that replace a host
/// service - the task index's disk walk, the identity writer - so each builds
/// the host it needs. Both are machine-bound timing proofs.
/// </summary>
public sealed class BoardConditionalReadMachineBoundTests : IDisposable
{
    private const string ProjectName = BoardConditionalReadTests.ProjectName;

    private readonly string _workspace;
    private readonly string _watchPath;
    private readonly ITestOutputHelper _output;

    public BoardConditionalReadMachineBoundTests(ITestOutputHelper output)
    {
        _output = output;
        _workspace = Path.Combine(Path.GetTempPath(), "atp-board-etag-tests-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort temp cleanup; a retained temp folder must not fail a run.
        }
    }

    /// <summary>
    /// Isolates both stores this class reads, not just the watch path.
    /// <c>TaskRepository</c> matters as much as <c>WatchPaths</c> here: left
    /// unset it resolves to the machine-wide LocalAppData
    /// <c>project-settings.json</c>, which every other host in the run that
    /// does not isolate also reads and writes. The board ETag folds
    /// <c>ProjectSettingsService.Version</c> and the settings themselves reach
    /// the response through the lane sort and the live-status projection, so a
    /// shared settings file makes this class's results depend on what ran
    /// beside it. Pointing it at the per-test temp workspace, the way
    /// <c>MergeEndpointsIntegrationTests</c> does, removes that coupling.
    /// </summary>
    private WebApplicationFactory<Program> BuildFactory(
        Func<Func<List<TaskInfo>>, Func<List<TaskInfo>>>? wrapIndexScan = null,
        IAtomicJsonFileWriter? identityWriter = null) =>
        new TestHostFactory().WithWebHostBuilder(b =>
        {
            if (identityWriter is not null)
                b.ConfigureServices(services => services.AddSingleton(sp => new ClientIdentityStore(
                    sp.GetRequiredService<IConfiguration>(),
                    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ClientIdentityStore>>(),
                    identityWriter)));
            if (wrapIndexScan is not null)
            {
                // The host's task index with its disk walk wrapped, so a test
                // can hold a refresh open and see where it runs.
                b.ConfigureServices(services => services.AddSingleton(sp =>
                {
                    var scanner = sp.GetRequiredService<TaskScannerService>();
                    return new TaskIndexCache(
                        scanner,
                        sp.GetRequiredService<ILogger<TaskIndexCache>>(),
                        sp.GetRequiredService<IConfiguration>(),
                        wrapIndexScan(scanner.ScanAllJobsRaw));
                }));
            }
            // Test hosts start no product worker unless a test asks for it
            // (AGT-3862); the quiescence wait needs the Git state index and the
            // continue request needs the project's runner.
            b.ConfigureTestServices(services =>
            {
                services.AddHostedService(provider => provider.GetRequiredService<GitStateIndexService>());
                services.AddHostedService(provider => provider.GetRequiredService<TaskRunnerService>());
            });
            b.UseEnvironment("Test");
            b.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _workspace,
                    ["WatchPaths:0:Name"] = ProjectName,
                    ["WatchPaths:0:Path"] = _watchPath,
                    ["WatchPaths:0:RootPath"] = _watchPath,
                });
                cfg.AddInMemoryCollection(BoardConditionalReadTests.ClockSettings);
            });
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    private void Seed(string slug, string title, string state, string? key = null)
        => BoardConditionalReadTests.Seed(_watchPath, slug, title, state, key);

    private const string Grouped = BoardConditionalReadTests.Grouped;

    private static readonly AsyncLocal<string?> RequestFlow = new();

    private static Task<(HttpStatusCode Status, string? ETag, string Body)> GetAsync(HttpClient client, string url)
        => BoardConditionalReadTests.GetAsync(client, url);

    /// <summary>
    /// AGT-3088: with the index dirtied by an in-process write and its refresh
    /// held open, board reads neither wait for that refresh nor run one: ten
    /// concurrent reads return the published snapshot, and no read probes a quota-wait
    /// marker or builds a reference graph on its own flow.
    /// </summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Measurement", "true")]
    public async Task DirtyIndex_BoardReadsServeThePublishedSnapshot_WithoutRunningOrAwaitingTheRefresh()
    {
        Seed("t-1", "First task", TaskStates.Ready);
        Seed("t-continue", "Completed task", TaskStates.Completed);
        using var release = new ManualResetEventSlim(true);
        using var scanEntered = new ManualResetEventSlim();
        var requestFlowScans = 0;
        var totalScans = 0;
        var identityWriter = new ControllableAtomicJsonFileWriter();
        using var factory = BuildFactory(scan => () =>
        {
            Interlocked.Increment(ref totalScans);
            if (RequestFlow.Value is not null) Interlocked.Increment(ref requestFlowScans);
            scanEntered.Set();
            release.Wait(TimeSpan.FromSeconds(60));
            return scan();
        }, identityWriter: identityWriter);
        // Run requests on the test's execution context, so the flow-scoped
        // probes below see exactly what the request flow did.
        factory.Server.PreserveExecutionContext = true;
        using var client = CreateClient(factory);
        await BoardConditionalReadTests.WaitForBoardQuiescenceAsync(factory.Services);
        await BoardConditionalReadTests.WaitForSettledValidatorAsync(client, Grouped);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var scansBeforeBurst = Volatile.Read(ref totalScans);
        var identities = factory.Services.GetRequiredService<ClientIdentityStore>();
        var runner = identities.Register(new RegisterClientRequest
        {
            DisplayName = "burst-runner",
            Kind = ClientIdentityKinds.Service,
        });
        var identityPath = Path.Combine(_workspace, "identities", runner.Id + ".json");
        using var identityWriteEntered = new ManualResetEventSlim();
        using var releaseIdentityWrite = new ManualResetEventSlim();
        identityWriter.ShouldFail = (candidate, _) =>
        {
            if (candidate != identityPath) return false;
            identityWriteEntered.Set();
            if (!releaseIdentityWrite.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Test did not release the identity writer.");
            return false;
        };

        using var readyForContinue = new ManualResetEventSlim();
        using var continueFinished = new ManualResetEventSlim();
        Task? writes = null;
        try
        {
            // The held synchronous writer needs its own thread: board body
            // construction uses Task.Run and needs pool capacity.
            writes = Task.Factory.StartNew(() =>
            {
                for (var i = 0; i < 3; i++)
                {
                    File.WriteAllText(Path.Combine(_watchPath, TaskStates.Ready, "t-1", "status.md"), $"Follow-up {i}");
                    scanner.InvalidateCache();
                }
                var sidecarPath = Path.Combine(_watchPath, TaskStates.Ready, "t-1", "status.md");
                using (var sidecar = new StreamWriter(new FileStream(
                    sidecarPath, FileMode.Create, FileAccess.Write, FileShare.Read)))
                {
                    readyForContinue.Set();
                    if (!continueFinished.Wait(TimeSpan.FromSeconds(60)))
                        throw new TimeoutException("Continue did not finish during the held sidecar write.");
                    sidecar.Write("Follow-up 3");
                }
                scanner.InvalidateCache();
                for (var i = 2; i <= 9; i++)
                {
                    Seed($"t-{i}", $"Created task {i}", TaskStates.Ready);
                    scanner.InvalidateCache();
                }
                for (var i = 4; i < 7; i++)
                {
                    File.WriteAllText(Path.Combine(_watchPath, TaskStates.Ready, "t-1", "status.md"), $"Follow-up {i}");
                    scanner.InvalidateCache();
                }
                var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
                for (var i = 0; i < 7; i++)
                {
                    Assert.Equal(AttemptWriteStatus.Accepted, authority.AcquireRun(
                        $"t-{i + 2}", ProjectName, null, $"runner-{i}", "host", 120, $"claim-{i}").Status);
                }
                Assert.NotNull(identities.RecordRunnerActivity(
                    runner.Id, activeSlots: 1, availableSlots: 0, claimed: true));
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(readyForContinue.Wait(TimeSpan.FromSeconds(10)),
                "The burst did not reach the continue gate.");
            // The POST must pass identity middleware and finish its continue
            // operation while the sidecar write remains open.
            using (var response = await client.PostAsJsonAsync(
                $"/api/tasks/t-continue/continue?watchPath={Uri.EscapeDataString(_watchPath)}",
                new { prompt = "Continue this task after review." }).WaitAsync(TimeSpan.FromSeconds(30)))
            {
                Assert.False(writes.IsCompleted, "The burst finished before the continue operation.");
                Assert.True(response.StatusCode == HttpStatusCode.Accepted,
                    $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }
            release.Reset();
            scanEntered.Reset();
            continueFinished.Set();
            Assert.True(identityWriteEntered.Wait(TimeSpan.FromSeconds(10)),
                "The burst did not reach identity persistence.");
            // No product worker reads the index in this host (AGT-3862), so the
            // test starts the refresh that the reads below must not wait for.
            _ = factory.Services.GetRequiredService<TaskIndexCache>().QueueReconciliation();
            Assert.True(scanEntered.Wait(TimeSpan.FromSeconds(10)),
                "The held index refresh did not start.");
            Assert.False(writes.IsCompleted, "The identity writer did not remain held.");

            RequestFlow.Value = "board-request";
            using var markerReads = AgentStudio.Runner.QuotaWaitMarker.Reads.Observe();
            using var indexBuilds = TaskReferenceIndex.Builds.Observe();
            var boardBodies = factory.Services.GetRequiredService<BoardReadConcurrencyGate>();
            var buildsBeforeReads = boardBodies.Builds;

            var readTimer = System.Diagnostics.Stopwatch.StartNew();
            var reads = Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var response = await GetAsync(client, Grouped);
                timer.Stop();
                return (response, timer.Elapsed);
            }));
            Assert.Same(reads, await Task.WhenAny(reads, Task.Delay(TimeSpan.FromSeconds(10))));
            var responses = await reads;
            readTimer.Stop();
            Assert.False(writes.IsCompleted, "The identity write completed before the board reads.");
            Assert.True(boardBodies.Builds > buildsBeforeReads,
                "The board reads did not build a body while identity persistence was held.");
            Assert.All(responses, item =>
            {
                Assert.True(item.Elapsed < TimeSpan.FromSeconds(10),
                    "A grouped read waited for an identity write or index scan.");
                Assert.Equal(HttpStatusCode.OK, item.response.Status);
                Assert.Contains("t-1", item.response.Body, StringComparison.Ordinal);
                Assert.DoesNotContain("t-2", item.response.Body, StringComparison.Ordinal);
            });
            _output.WriteLine($"Continue completed during the held sidecar write; 10 grouped board reads while identity persistence and index refresh held after 8 creations, 7 sidecar writes, and 7 claims: {readTimer.Elapsed.TotalMilliseconds:0.###} ms total; slowest {responses.Max(item => item.Elapsed.TotalMilliseconds):0.###} ms");

            Assert.Equal(0, markerReads.Count);
            Assert.Equal(0, indexBuilds.Count);
            Assert.Equal(0, Volatile.Read(ref requestFlowScans));
        }
        finally
        {
            continueFinished.Set();
            releaseIdentityWrite.Set();
            RequestFlow.Value = null;
            release.Set();
            if (writes is not null) await writes.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.True(writes.IsCompletedSuccessfully, "The burst did not finish after releasing the identity writer.");

        // Once the background refresh publishes, the board catches up.
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (!(await GetAsync(client, Grouped)).Body.Contains("t-2", StringComparison.Ordinal))
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(60), "the background refresh never published");
            await Task.Delay(25);
        }
        if (factory.Services.GetRequiredService<TaskIndexCache>().RefreshInFlight is { } pendingRefresh)
            await pendingRefresh.WaitAsync(TimeSpan.FromSeconds(10));
        _output.WriteLine($"Full scans for burst: {Volatile.Read(ref totalScans) - scansBeforeBurst}");
        Assert.InRange(Volatile.Read(ref totalScans) - scansBeforeBurst, 1, 8);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Measurement", "true")]
    public async Task LeasedBoardRead_DoesNotWaitForIdentityPersistence()
    {
        Seed("t-1", "Leased task", TaskStates.Progress);
        var writer = new ControllableAtomicJsonFileWriter();
        using var factory = BuildFactory(identityWriter: writer);
        using var client = CreateClient(factory);
        await BoardConditionalReadTests.WaitForBoardQuiescenceAsync(factory.Services);
        var identities = factory.Services.GetRequiredService<ClientIdentityStore>();
        var runner = identities.Register(new RegisterClientRequest
        {
            DisplayName = "held-writer-runner",
            Kind = ClientIdentityKinds.Service,
        });
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        Assert.Equal(AttemptWriteStatus.Accepted, authority.AcquireRun(
            "t-1", ProjectName, null, runner.Id, "host", 120, "held-writer-claim", clientId: runner.Id).Status);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, Grouped)).Status);

        var path = Path.Combine(_workspace, "identities", runner.Id + ".json");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        writer.ShouldFail = (candidate, _) =>
        {
            if (candidate != path) return false;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return false;
        };
        var write = Task.Run(() => identities.RecordRunnerActivity(
            runner.Id, activeSlots: 1, availableSlots: 0, claimed: true));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "Identity write did not enter persistence.");
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var read = GetAsync(client, Grouped);
            Assert.Same(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(10))));
            var response = await read;
            timer.Stop();
            _output.WriteLine($"Leased grouped board read during identity persistence: {timer.Elapsed.TotalMilliseconds:0.###} ms");
            Assert.Equal(HttpStatusCode.OK, response.Status);
            Assert.Contains("t-1", response.Body, StringComparison.Ordinal);
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), "Board read waited for identity persistence.");
        }
        finally
        {
            release.Set();
            await write;
        }
    }
}
