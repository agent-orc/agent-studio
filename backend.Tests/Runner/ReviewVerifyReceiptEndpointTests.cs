using System.Net;
using System.Net.Http.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Runner;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4753: review verification receipts on the Task Server. Only a
/// registered review executor holding the attempt's live, fenced lease reads
/// or writes them; a coding agent cannot, and neither can the executor that
/// coded the reviewed delivery.
/// </summary>
public sealed class ReviewVerifyReceiptEndpointTests : IDisposable
{
    private const string Repository = "example/repository";
    private static readonly string Tree = new('e', 40);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "review-verify-receipts-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero));
    private int _sequence;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task A_review_executor_publishes_green_results_and_a_later_review_reads_them()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var first = await ClaimAsync(http, authority, "reviewer-a", "instance-a");

        var published = await PublishAsync(http, first, Result("build", 0), Result("lint", 1));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        // The red lint has no green receipt to contradict, so it is not kept.
        Assert.Equal(new Contract.ReviewVerifyReceiptPublishResponse(1, 0),
            await published.Content.ReadFromJsonAsync<Contract.ReviewVerifyReceiptPublishResponse>());

        // A later review of the same tree, on another host, finds the build.
        _clock.Advance(TimeSpan.FromHours(3));
        var second = await ClaimAsync(http, authority, "reviewer-b", "instance-b");
        var receipts = await LookupAsync(http, second, Key("build"), Key("lint"), Key("test"));

        var receipt = Assert.Single(receipts);
        Assert.Equal(Key("build").Digest(), receipt.Key.Digest());
        Assert.Equal(first.AttemptId, receipt.AttemptId);
        Assert.Equal("reviewer-a", receipt.ExecutorId);
        Assert.Equal("host-reviewer-a", receipt.HostId);
        Assert.Equal(first.Subject.ExpectedResultSha, receipt.ResultSha);
        Assert.Equal(90_000, receipt.DurationMs);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddHours(-3).AddDays(14), receipt.ExpiresAt);
    }

    [Fact]
    public async Task Requests_without_a_live_review_lease_are_refused_and_store_nothing()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var review = await ClaimAsync(http, authority, "reviewer", "instance");
        var lease = review.Lease!;
        var coding = authority.GetRun(review.SourceRunAttemptId)!;

        // A coding agent holds its run lease, never a review lease.
        var codingAgent = await PublishAsync(http, review, new Contract.ReviewVerifyReceiptPublishRequest(
            coding.Lease?.ExecutorId ?? "coding-runner", "coding-instance", coding.Lease?.LeaseId ?? "run-lease",
            coding.LastFence, coding.AuthorityEpoch, [Result("build", 0)]));
        Assert.Equal(HttpStatusCode.Conflict, codingAgent.StatusCode);
        Assert.Equal("review-executor-not-registered", await CodeAsync(codingAgent));

        // The run attempt id is not a review attempt.
        var runAsReview = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{coding.AttemptId}/verify-receipts", Request(review, Result("build", 0)));
        Assert.Equal(HttpStatusCode.NotFound, runAsReview.StatusCode);

        var staleFence = await PublishAsync(http, review, Request(review, Result("build", 0)) with { Fence = lease.Fence - 1 });
        Assert.Equal("stale-review-authority", await CodeAsync(staleFence));
        var guessedLease = await PublishAsync(http, review, Request(review, Result("build", 0)) with { LeaseId = "guessed" });
        Assert.Equal("stale-review-authority", await CodeAsync(guessedLease));
        var otherRepository = await PublishAsync(http, review, Request(review,
            Result("build", 0) with { Key = Key("build") with { RepositoryId = "example/other" } }));
        Assert.Equal(HttpStatusCode.BadRequest, otherRepository.StatusCode);
        var lookupOtherRepository = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{review.AttemptId}/verify-receipts/lookup",
            LookupRequest(review, Key("build") with { RepositoryId = "example/other" }));
        Assert.Equal(HttpStatusCode.BadRequest, lookupOtherRepository.StatusCode);

        // The executor that coded the delivery cannot vouch for it either (SM-11).
        var selfReview = await ClaimAsync(http, authority, "coder-and-reviewer", "self-instance",
            codingExecutor: "coder-and-reviewer");
        var self = await PublishAsync(http, selfReview, Request(selfReview, Result("build", 0)));
        Assert.Equal(Contract.ReviewPrincipalSeparationPolicy.CoderCode, await CodeAsync(self));

        Assert.Empty(await LookupAsync(http, review, Key("build")));
        Assert.False(Directory.Exists(Path.Combine(_root, ReviewVerifyReceiptStore.RelativePath)));
    }

    [Fact]
    public async Task An_authenticated_runner_cannot_use_another_executors_review_lease()
    {
        var foreignRunner = new RunnerPrincipal("someone-else", "someone-else", "credential",
            new HashSet<string>(RunnerScopes.Minimum, StringComparer.Ordinal));
        using var factory = BuildFactory(foreignRunner);
        using var http = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var victim = await ClaimAsync(http, authority, "victim-reviewer", "victim-instance");

        var publish = await PublishAsync(http, victim, Request(victim, Result("build", 0)));
        var lookup = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{victim.AttemptId}/verify-receipts/lookup", LookupRequest(victim, Key("build")));

        Assert.Equal(HttpStatusCode.Unauthorized, publish.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, lookup.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(_root, ReviewVerifyReceiptStore.RelativePath)));
    }

    [Fact]
    public async Task A_red_run_keeps_the_green_receipt_and_is_recorded_as_a_conflict_once()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var green = await ClaimAsync(http, authority, "reviewer-a", "instance-a");
        Assert.Equal(HttpStatusCode.OK, (await PublishAsync(http, green, Result("build", 0))).StatusCode);
        // Repeating the same publish after a daemon restart changes nothing.
        Assert.Equal(HttpStatusCode.OK, (await PublishAsync(http, green, Result("build", 0))).StatusCode);

        _clock.Advance(TimeSpan.FromMinutes(30));
        var red = await ClaimAsync(http, authority, "reviewer-b", "instance-b");
        foreach (var _ in Enumerable.Range(0, 2))
        {
            var response = await PublishAsync(http, red, Result("build", 1));
            Assert.Equal(new Contract.ReviewVerifyReceiptPublishResponse(0, 1),
                await response.Content.ReadFromJsonAsync<Contract.ReviewVerifyReceiptPublishResponse>());
        }

        var receipt = Assert.Single(await LookupAsync(http, red, Key("build")));
        Assert.Equal(green.AttemptId, receipt.AttemptId);
        Assert.Equal(0, receipt.ExitCode);
        var conflict = Assert.Single(receipt.Conflicts!);
        Assert.Equal(red.AttemptId, conflict.AttemptId);
        Assert.Equal(1, conflict.ExitCode);
    }

    [Fact]
    public void Receipts_survive_a_restart_and_expire_after_the_configured_age()
    {
        var configuration = Configuration(maximumAgeDays: null);
        var writer = new ReviewVerifyReceiptStore(configuration, new AtomicJsonFileWriter(),
            NullLogger<ReviewVerifyReceiptStore>.Instance, _clock);
        Assert.Equal(TimeSpan.FromDays(14), writer.MaximumAge);
        writer.Publish(new ReviewVerifyReceiptWriter("review-1", Repository, new string('c', 40), "reviewer", "host"),
            [Result("build", 0)]);

        // A new store instance reads what the old one wrote.
        var restarted = new ReviewVerifyReceiptStore(configuration, new AtomicJsonFileWriter(),
            NullLogger<ReviewVerifyReceiptStore>.Instance, _clock);
        _clock.Advance(TimeSpan.FromDays(14));
        Assert.Single(restarted.Lookup([Key("build")]));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(restarted.Lookup([Key("build")]));

        var shortLived = new ReviewVerifyReceiptStore(Configuration(maximumAgeDays: "1"), new AtomicJsonFileWriter(),
            NullLogger<ReviewVerifyReceiptStore>.Instance, _clock);
        Assert.Equal(TimeSpan.FromDays(1), shortLived.MaximumAge);
        shortLived.Publish(new ReviewVerifyReceiptWriter("review-2", Repository, new string('c', 40), "reviewer", "host"),
            [Result("lint", 0)]);
        _clock.Advance(TimeSpan.FromHours(25));
        Assert.Empty(shortLived.Lookup([Key("lint")]));
    }

    private IConfiguration Configuration(string? maximumAgeDays)
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["ReviewVerifyReceipts:MaximumAgeDays"] = maximumAgeDays,
        }).Build();

    private static Contract.ReviewVerifyReceiptKeyDto Key(string stepId)
        => new(Repository, Tree, stepId, "command-" + stepId, "toolchain", "linux-x64");

    private Contract.ReviewVerifyResultDto Result(string stepId, int exitCode)
    {
        var finished = _clock.GetUtcNow().UtcDateTime;
        return new(Key(stepId), exitCode, finished.AddSeconds(-90), finished, 90_000, "out-" + stepId, "err-" + stepId);
    }

    private static Contract.ReviewVerifyReceiptPublishRequest Request(
        ReviewAttemptDto review, params Contract.ReviewVerifyResultDto[] results)
        => new(review.Lease!.ExecutorId, review.Lease.ClientId!, review.Lease.LeaseId, review.LastFence,
            review.AuthorityEpoch, results);

    private static Contract.ReviewVerifyReceiptLookupRequest LookupRequest(
        ReviewAttemptDto review, params Contract.ReviewVerifyReceiptKeyDto[] keys)
        => new(review.Lease!.ExecutorId, review.Lease.ClientId!, review.Lease.LeaseId, review.LastFence,
            review.AuthorityEpoch, keys);

    private static Task<HttpResponseMessage> PublishAsync(
        HttpClient http, ReviewAttemptDto review, params Contract.ReviewVerifyResultDto[] results)
        => PublishAsync(http, review, Request(review, results));

    private static Task<HttpResponseMessage> PublishAsync(
        HttpClient http, ReviewAttemptDto review, Contract.ReviewVerifyReceiptPublishRequest request)
        => http.PostAsJsonAsync($"/api/v1/reviews/attempts/{review.AttemptId}/verify-receipts", request);

    private static async Task<IReadOnlyList<Contract.ReviewVerifyReceiptDto>> LookupAsync(
        HttpClient http, ReviewAttemptDto review, params Contract.ReviewVerifyReceiptKeyDto[] keys)
    {
        var response = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{review.AttemptId}/verify-receipts/lookup", LookupRequest(review, keys));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Contract.ReviewVerifyReceiptLookupResponse>())!.Receipts;
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<Contract.ApiError>())?.Code;

    /// <summary>A delivery coded by <paramref name="codingExecutor"/>, its review claimed by a registered executor.</summary>
    private async Task<ReviewAttemptDto> ClaimAsync(
        HttpClient http,
        AttemptAuthorityService authority,
        string executorId,
        string instanceId,
        string codingExecutor = "coding-runner")
    {
        var sequence = ++_sequence;
        var sha = sequence.ToString("x").PadLeft(40, 'c');
        var taskKey = $"AGT-{4700 + sequence}";
        var run = authority.AcquireRun(taskKey, Repository, null, codingExecutor, "coding-host", 60,
            $"run-create-{sequence}").RunAttempt!;
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, $"run-settle-{sequence}"),
            Outcome = "done",
            ResultSha = sha,
        });
        var review = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, Repository, sha, run.AttemptId, "requirements", "policy", [], $"review-create-{sequence}")).ReviewAttempt!;
        var registration = await http.PutAsJsonAsync($"/api/v1/runners/{executorId}",
            new Contract.RegisterRunnerRequest(executorId, "host-" + executorId, instanceId, "test",
                Contract.TaskServerProtocol.Current, [Contract.ReviewCapabilities.ReviewExecutor]));
        registration.EnsureSuccessStatusCode();
        return authority.ClaimReview(review.AttemptId, executorId, "host-" + executorId, 300,
            $"review-claim-{sequence}", instanceId).ReviewAttempt!;
    }

    private WebApplicationFactory<Program> BuildFactory(RunnerPrincipal? principal = null)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _root,
                    ["ReviewDecisionOrchestrator:Enabled"] = "false",
                }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<AttemptAuthorityService>();
                services.AddSingleton(provider => new AttemptAuthorityService(
                    provider.GetRequiredService<IConfiguration>(),
                    provider.GetRequiredService<ILogger<AttemptAuthorityService>>(),
                    () => _clock.GetUtcNow().UtcDateTime,
                    provider.GetRequiredService<IAtomicJsonFileWriter>()));
                services.RemoveAll<ReviewVerifyReceiptStore>();
                services.AddSingleton(provider => new ReviewVerifyReceiptStore(
                    provider.GetRequiredService<IConfiguration>(),
                    provider.GetRequiredService<IAtomicJsonFileWriter>(),
                    provider.GetRequiredService<ILogger<ReviewVerifyReceiptStore>>(),
                    _clock));
                if (principal is not null)
                    services.AddSingleton<IStartupFilter>(new RunnerPrincipalInjection(principal, "/api/v1/reviews"));
            });
        });
}
