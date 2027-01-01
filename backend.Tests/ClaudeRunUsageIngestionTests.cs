using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using WireLine = AgentStudio.TaskServer.Contracts.RunnerWire.CliOutputLine;

namespace AgentStudio.Tests;

/// <summary>The log route takes the Claude usage from the <c>rate_limit_event</c> lines of a run.</summary>
public sealed class ClaudeRunUsageIngestionTests : IDisposable
{
    private const string TaskKey = "AGT-USAGE-1";
    private static readonly string Account = new('a', 64);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-run-usage-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero));
    private readonly FailingClock _quotaClock;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly string _runnerId;
    private readonly RunLeaseInfoDto _lease;

    public ClaudeRunUsageIngestionTests()
    {
        _quotaClock = new FailingClock(_clock);
        var project = Path.Combine(_root, "projects", "usage");
        var task = Path.Combine(project, "3-progress", TaskKey);
        Directory.CreateDirectory(task);
        Directory.CreateDirectory(Path.Combine(project, "2-ready"));
        File.WriteAllText(Path.Combine(task, "task.json"), JsonSerializer.Serialize(new
        {
            id = TaskKey, title = "Usage fixture", state = "3-progress", order = 1, agent = "claude", kind = "task",
        }));
        File.WriteAllText(Path.Combine(task, "prompt.md"), "Do the work.");

        _factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = "networked",
                ["AllowedHosts"] = "studio.test",
                ["WatchPaths:0:Name"] = "usage",
                ["WatchPaths:0:Path"] = project,
                ["WatchPaths:0:RootPath"] = project,
                ["WatchPaths:0:RepositoryPath"] = project,
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AccessSecurityStore>();
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider));
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                services.RemoveAll<QuotaService>();
                services.AddSingleton(provider => ActivatorUtilities.CreateInstance<QuotaService>(provider, _quotaClock));
            });
        });
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"), HandleCookies = false
        });
        var security = _factory.Services.GetRequiredService<AccessSecurityStore>();
        var runner = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("coder", null, null, null)).Code);
        _runnerId = runner.Runner.Id;
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", runner.Secret);
        _lease = _factory.Services.GetRequiredService<RunLeaseService>().TryAcquire(new RunLeaseAcquireRequest(
            TaskKey, _runnerId, "coder", "host", 1, "claude")).Lease!;
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;
    private QuotaService Quota => _factory.Services.GetRequiredService<QuotaService>();
    private HostQuotaCoordinator Coordinator => _factory.Services.GetRequiredService<HostQuotaCoordinator>();

    [Fact]
    public async Task ARunLineBecomesTheCurrentClaudeReading()
    {
        ClaimProbe();
        var at = Now.AddSeconds(-5);

        await Send(null, new(at.AddSeconds(-2), "stdout", Usage("0.1")), new(at, "stdout", Usage("0.2")),
            new(at.AddSeconds(1), "stdout", """{"type":"rate_limit_event","rate_limit_info":{"status":"allowed"}}"""),
            new(at.AddSeconds(2), "stderr", Usage("0.9")));

        var snapshot = Quota.GetRoutingEvidence("claude", Account).Snapshot!;
        Assert.Equal(at, snapshot.FetchedAt);
        var window = Assert.Single(snapshot.Windows);
        Assert.Equal(("Weekly (all models)", 20d), (window.Label, window.UsedPct));
        Assert.Equal(_runnerId, Assert.Single(Coordinator.Readings()).HostId);
    }

    [Theory]
    [InlineData("delivery-1")]
    [InlineData(null)]
    public async Task ARepeatedDeliveryStoresOneReading(string? idempotencyKey)
    {
        ClaimProbe();
        WireLine line = new(Now, "stdout", Usage("0.2"));

        await Send(idempotencyKey, line);
        _clock.Advance(TimeSpan.FromSeconds(30));
        var repeated = await Send(idempotencyKey, line);

        Assert.Equal(idempotencyKey is null ? null : "duplicate delivery", repeated.Message);
        Assert.Equal(line.Timestamp, Assert.Single(Coordinator.Readings()).ObservedAt);
        Assert.Single(_factory.Services.GetRequiredService<QuotaHistoryStore>().Read("claude", Now.AddHours(-1)));
    }

    [Fact]
    public async Task ARunnerWithoutAKnownKeyStoresNoReading()
    {
        var answer = await Send(null, new WireLine(Now, "stdout", Usage("0.2")));

        Assert.Equal(1, answer.Appended);
        Assert.Empty(Coordinator.Readings());
        Assert.Equal(QuotaRoutingEvidenceKind.Missing, Quota.GetRoutingEvidence("claude").Kind);
        var log = Assert.Single(Directory.GetFiles(_root, "cli-output.log", SearchOption.AllDirectories));
        Assert.Contains("rate_limit_event", File.ReadAllText(log), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALineWithoutWindowsChangesNothing()
    {
        ClaimProbe();
        var at = Now;
        await Send(null, new WireLine(at, "stdout", Usage("0.2")));
        _clock.Advance(TimeSpan.FromMinutes(1));

        await Send(null, new WireLine(Now, "stdout",
            """{"type":"rate_limit_event","rate_limit_info":{"status":"allowed"}}"""));

        Assert.Equal(at, Assert.Single(Coordinator.Readings()).ObservedAt);
        Assert.Equal(at, Quota.GetRoutingEvidence("claude", Account).Snapshot!.FetchedAt);
    }

    [Fact]
    public async Task AFailedImportKeepsTheAnswerAndTheLogAndTheNextLineCounts()
    {
        ClaimProbe();
        _quotaClock.Fails = true;
        var answer = await Send("delivery-1", new WireLine(Now, "stdout", Usage("0.2")));
        _quotaClock.Fails = false;

        Assert.Equal(1, answer.Appended);
        Assert.True(_quotaClock.Failures > 0);
        var log = Assert.Single(Directory.GetFiles(_root, "cli-output.log", SearchOption.AllDirectories));
        Assert.Contains("rate_limit_event", File.ReadAllText(log), StringComparison.Ordinal);
        Assert.Equal(QuotaRoutingEvidenceKind.Missing, Quota.GetRoutingEvidence("claude", Account).Kind);

        _clock.Advance(TimeSpan.FromSeconds(30));
        await Send("delivery-2", new WireLine(Now, "stdout", Usage("0.21")));
        Assert.Equal(21, Assert.Single(Quota.GetRoutingEvidence("claude", Account).Snapshot!.Windows).UsedPct);
    }

    private void ClaimProbe() => Assert.True(Coordinator.Claim(_runnerId, new("instance", "claude", Account),
        Now, true, new HashSet<string> { _runnerId }).Granted);

    private async Task<LogIngestResponse> Send(string? idempotencyKey, params WireLine[] lines)
    {
        using var response = await _client.PostAsJsonAsync("/api/runner/logs", new LogIngestRequest(
            TaskKey, [.. lines], _runnerId, _lease.LeaseId, _lease.FencingToken, _lease.AttemptId,
            _lease.FencingToken, _lease.AuthorityEpoch, idempotencyKey));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<LogIngestResponse>())!;
    }

    private static string Usage(string utilization)
        => """{"type":"rate_limit_event","rate_limit_info":{"unifiedWindows":{"seven_day":{"utilization":VALUE}}}}"""
            .Replace("VALUE", utilization, StringComparison.Ordinal);

    /// <summary>The clock of <see cref="QuotaService"/> only, so its import can fail after the log was stored.</summary>
    private sealed class FailingClock(TimeProvider inner) : TimeProvider
    {
        public bool Fails { get; set; }
        public int Failures { get; private set; }

        public override DateTimeOffset GetUtcNow()
        {
            if (!Fails) return inner.GetUtcNow();
            Failures++;
            throw new InvalidOperationException("Quota import failed.");
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
