using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Operator;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Tasks;
using AgentStudio.Watcher;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5480: on 2026-12-27 two machines lost their Claude sign-in while the
/// cards only waited, and nobody was asked for three hours. The tests drive
/// the real registry, intervention pass and phone list with the reports a
/// runner sends to this server: a signal, without the newer health fields.
/// </summary>
public sealed class ProviderSignInRequestTests : IDisposable
{
    private const string Runner1 = "agent-runner-01";
    private const string Kori = "kori-1";
    private static readonly DateTime At = new(2026, 12, 27, 8, 50, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sign-in-request-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(At));
    private readonly WebApplicationFactory<Program> _factory;
    private long _generation;

    private string Cards => Path.Combine(_root, "tasks");
    private V1ReviewExecutorRegistry Registry => _factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
    private StallInterventionStore Store => _factory.Services.GetRequiredService<StallInterventionStore>();

    public ProviderSignInRequestTests()
    {
        var repository = Path.Combine(_root, "repository");
        Directory.CreateDirectory(repository);
        Directory.CreateDirectory(Cards);
        _factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = "local",
                ["AllowedHosts"] = "studio.test",
                ["Secrets:KeyFile"] = _root + ".kek",
                ["WatchPaths:0:Name"] = "alpha",
                ["WatchPaths:0:Path"] = Cards,
                ["WatchPaths:0:RootPath"] = repository,
                ["WatchPaths:0:RepositoryPath"] = repository,
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            });
        });
        _factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(Cards, "alpha", DefaultWorkspace.Id);
    }

    [Fact]
    public async Task A_waiting_coding_host_asks_the_owner_once_on_the_list_the_phone_reads()
    {
        WriteReadyCard("ALPHA-1", "claude");
        WriteReadyCard("ALPHA-2", "claude");
        WriteReadyCard("ALPHA-3", "codex");
        Register(Runner1);

        for (var minute = 0; minute < 3; minute++) await Minute((Runner1, "sign-in-expired"));
        Assert.Empty(Store.All());
        await Minute((Runner1, "sign-in-expired"));

        var request = Assert.Single(Store.All());
        Assert.Equal(StallInterventionStatuses.Proposed, request.Status);
        Assert.True(request.DecidedAtUtc - At <= TimeSpan.FromMinutes(5));
        await Minute((Runner1, "sign-in-expired"));
        Assert.Equal(request.Id, Assert.Single(Store.All()).Id);

        using var http = Client();
        var item = Assert.Single(await Brief(http));
        Assert.Equal("Sign in to Claude again on agent-runner-01", (string?)item["title"]);
        Assert.Equal("The Owner has to sign in to Claude again on agent-runner-01 (since 2026-12-27 08:50 UTC). "
            + "2 waiting cards need Claude.", (string?)item["shortText"]);
        Assert.Equal("questions", (string?)item["group"]);
        using var response = await http.PostAsJsonAsync("/api/operator/attention/detail", new DecisionDeskQuery(
            (string)item["occurrenceId"]!, (string)item["subjectKind"]!, (string)item["subjectKey"]!, null, View: "brief"));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        Assert.Equal("/workspace/settings/environment?host=agent-runner-01-host",
            (string?)JsonNode.Parse(body)!["evidence"]![0]!["href"]);
        // The report's own detail can name a credential file; nothing of it reaches the Owner's text.
        Assert.DoesNotContain("report-detail", body + File.ReadAllText(
            Directory.GetFiles(Path.Combine(_root, ".watcher", "interventions")).Single()));
    }

    [Fact]
    public async Task Without_a_waiting_card_the_request_says_zero_and_follows_the_number()
    {
        Register(Runner1);
        for (var minute = 0; minute < 4; minute++) await Minute((Runner1, "credential_invalid"));
        Assert.EndsWith("0 waiting cards need Claude.", Assert.Single(Store.All()).Proposal);

        WriteReadyCard("ALPHA-1", "claude");
        await Minute((Runner1, "credential_invalid"));
        Assert.EndsWith("1 waiting card needs Claude.", Assert.Single(Store.All()).Proposal);
    }

    [Fact]
    public async Task Two_hosts_share_a_request_that_closes_when_both_are_signed_in_again()
    {
        Register(Runner1);
        Register(Kori);
        for (var minute = 0; minute < 5; minute++) await Minute((Runner1, "sign-in-expired"), (Kori, "ok"));
        for (var minute = 0; minute < 4; minute++) await Minute((Runner1, "sign-in-expired"), (Kori, "sign-in-expired"));

        var shared = Assert.Single(Store.All());
        Assert.Equal([Runner1, Kori], shared.SignInHosts.Select(host => host.Name));
        Assert.Contains("agent-runner-01 (since 2026-12-27 08:50 UTC) and kori-1 (since 2026-12-27 08:55 UTC)", shared.Proposal);

        for (var minute = 0; minute < 3; minute++) await Minute((Runner1, "ok"), (Kori, "sign-in-expired"));
        Assert.Equal(StallInterventionStatuses.Proposed, Assert.Single(Store.All()).Status);

        // The first valid report may come from a runner that has not checked yet.
        await Minute((Runner1, "ok"), (Kori, "ok"));
        Assert.Equal(StallInterventionStatuses.Proposed, Assert.Single(Store.All()).Status);
        await Minute((Runner1, "ok"), (Kori, "ok"));
        var closed = Assert.Single(Store.All());
        Assert.Equal((StallInterventionStatuses.Superseded, "sign-in works again"), (closed.Status, closed.Outcome));
        using (var http = Client()) Assert.Empty(await Brief(http));

        for (var minute = 0; minute < 4; minute++) await Minute((Runner1, "sign-in-expired"), (Kori, "ok"));
        var again = Assert.Single(Store.All(), item => item.Status == StallInterventionStatuses.Proposed);
        Assert.NotEqual(closed.Id, again.Id);
        Assert.Equal([Runner1], again.SignInHosts.Select(host => host.Name));
    }

    [Fact]
    public async Task One_failed_check_a_rate_limit_and_a_missing_capability_ask_nobody()
    {
        Register(Runner1);
        Register(Kori);
        await Minute((Runner1, "sign-in-expired"), (Kori, "rate-limited"));
        for (var minute = 0; minute < 5; minute++) await Minute((Runner1, "ok"), (Kori, "rate-limited"));
        for (var minute = 0; minute < 5; minute++) await Minute((Runner1, null), (Kori, "rate-limited"));

        Assert.Empty(Store.All());
        Assert.DoesNotContain(Signals(), signal => signal.FingerprintKey.StartsWith("operational:provider-auth-invalid", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_host_that_codes_and_reviews_gives_one_fact_and_no_second_proposal()
    {
        Register(Runner1);
        Register("agent-runner-01-review", host: Runner1 + "-host", review: true);
        for (var minute = 0; minute < 4; minute++)
            await Minute((Runner1, "sign-in-expired"), ("agent-runner-01-review", "sign-in-expired"));

        var signal = Assert.Single(Signals(), item => item.FingerprintKey.StartsWith("operational:provider-auth-invalid", StringComparison.Ordinal));
        Assert.Equal("host:agent-runner-01-host:claude", signal.Subject);
        Assert.Equal(At, signal.SinceUtc);
        // The Owner is asked already, so the finding drafts no repair card.
        Assert.True(signal.RepairOwned);

        new WatcherCaseEngine(_factory.Services.GetRequiredService<WatcherCaseStore>(),
                _factory.Services.GetRequiredService<WatcherSuppressionStore>())
            .Ingest(_root, [signal], "sweep-1", new WatcherOptions(), _clock.GetUtcNow().UtcDateTime);
        await Minute((Runner1, "sign-in-expired"), ("agent-runner-01-review", "sign-in-expired"));
        Assert.Equal([Runner1], Assert.Single(Store.All()).SignInHosts.Select(host => host.Name));
    }

    [Fact]
    public async Task A_runner_restart_keeps_the_time_and_the_open_request()
    {
        Register(Runner1);
        for (var minute = 0; minute < 2; minute++) await Minute((Runner1, "sign-in-expired"));
        Register(Runner1, instance: "2");
        for (var minute = 0; minute < 2; minute++) await Minute((Runner1, "sign-in-expired"));
        Assert.Equal(At, Assert.Single(Assert.Single(Store.All()).SignInHosts).SinceUtc);

        // A silent machine is not signed in again.
        _clock.Advance(TimeSpan.FromHours(1));
        await Pass();
        Assert.Equal(StallInterventionStatuses.Proposed, Assert.Single(Store.All()).Status);
        Assert.Equal(0, Store.Prune(_clock.GetUtcNow().UtcDateTime + StallInterventionStore.Retention * 2));
    }

    [Fact]
    public async Task A_late_host_joins_the_open_request_also_after_a_failed_write()
    {
        Register(Runner1);
        Register(Kori);
        for (var minute = 0; minute < 5; minute++) await Minute((Runner1, "sign-in-expired"), (Kori, "ok"));
        var open = Assert.Single(Store.All());

        // A directory in the place of the temporary file makes every write of this record fail.
        var blocked = Path.Combine(_root, ".watcher", "interventions", open.Id + ".json.tmp");
        Directory.CreateDirectory(blocked);
        for (var minute = 0; minute < 5; minute++) await Minute((Runner1, "sign-in-expired"), (Kori, "sign-in-expired"));
        Assert.Equal([Runner1], Assert.Single(Store.All()).SignInHosts.Select(host => host.Name));

        Directory.Delete(blocked);
        await Minute((Runner1, "sign-in-expired"), (Kori, "sign-in-expired"));
        var joined = Assert.Single(Store.All());
        Assert.Equal((open.Id, 2), (joined.Id, joined.SignInHosts.Count));
        Assert.Contains("agent-runner-01 (since 2026-12-27 08:50 UTC) and kori-1 (since 2026-12-27 08:55 UTC)", joined.Proposal);
    }

    [Fact]
    public async Task Mode_off_opens_no_request_and_still_closes_an_open_one()
    {
        var configuration = _factory.Services.GetRequiredService<IConfiguration>();
        Register(Runner1);
        configuration["StallIntervention:Mode"] = StallInterventionModes.Off;
        for (var minute = 0; minute < 5; minute++) await Minute((Runner1, "sign-in-expired"));
        Assert.Empty(Store.All());

        configuration["StallIntervention:Mode"] = StallInterventionModes.Observe;
        await Minute((Runner1, "sign-in-expired"));
        Assert.Equal(StallInterventionStatuses.Proposed, Assert.Single(Store.All()).Status);
        configuration["StallIntervention:Mode"] = StallInterventionModes.Off;
        for (var minute = 0; minute < 2; minute++) await Minute((Runner1, "ok"));
        Assert.Equal(StallInterventionStatuses.Superseded, Assert.Single(Store.All()).Status);
    }

    [Fact]
    public void A_record_and_an_occurrence_from_before_load_without_a_sign_in_request()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var record = JsonSerializer.Deserialize<StallInterventionRecord>("{\"id\":\"si-old\",\"writeKey\":\"k\",\"subject\":\"host:a:claude\","
            + "\"kind\":\"provider-auth-invalid\",\"host\":\"a\",\"action\":\"propose-provider-login\",\"autonomy\":\"A2\","
            + "\"disposition\":\"Propose\",\"reasonCode\":\"coding-host-login\",\"status\":\"proposed\"}", web)!;
        Assert.False(record.OpenSignInRequest);

        // The engine decides on the serialized facts, so the machines must survive the round trip.
        var facts = new StallInterventionFacts(StallInterventionTriggers.Stall, StallKinds.ProviderAuthInvalid, "provider:claude:a",
            At, At, [], new(), [], SignIn: new("claude", [new("a", "Machine a", At)], 2));
        var plan = StallInterventionPolicy.Decide(JsonSerializer.Deserialize<StallInterventionFacts>(JsonSerializer.Serialize(facts, web), web)!);
        Assert.Equal("a", Assert.Single(plan.SignInHosts!).HostId);
        Assert.EndsWith("2 waiting cards need Claude.", plan.Proposal);
    }

    private readonly Dictionary<string, string> _instances = [];

    private void Register(string runner, string? host = null, bool review = false, string instance = "1")
    {
        _instances[runner] = $"{runner}:{instance}";
        Registry.Register(runner, new Contract.RegisterRunnerRequest(runner, host ?? runner + "-host", _instances[runner], "1.0.0",
            Contract.TaskServerProtocol.Current,
            [review ? Contract.ReviewCapabilities.ReviewExecutor : Contract.ReviewCapabilities.CodingExecutor, "provider-auth:claude"]));
    }

    /// <summary>One minute of the fleet: every runner reports, then the intervention pass runs.</summary>
    private async Task Minute(params (string Runner, string? Signal)[] reports)
    {
        foreach (var (runner, signal) in reports)
        {
            var capabilities = new List<Contract.AdvertisedCapabilityDto>
            {
                new(runner.EndsWith("review", StringComparison.Ordinal) ? Contract.CapabilityProtocol.ReviewExecutor
                    : Contract.CapabilityProtocol.CodingExecutor, "executor"),
            };
            if (signal is not null)
                capabilities.Add(new("provider-auth:claude", "provider-auth", signal switch
                {
                    "ok" => "ready", "rate-limited" => "limited", _ => "unavailable",
                }, Detail: "report-detail", Signal: signal));
            Registry.AdvertiseCapabilities(runner, new Contract.CapabilityAdvertisementRequest(runner, _instances[runner],
                Contract.CapabilityProtocol.CurrentSchemaVersion, _clock.GetUtcNow().UtcDateTime, 180, ++_generation, capabilities));
        }
        await Pass();
        _clock.Advance(TimeSpan.FromMinutes(1));
    }

    private async Task Pass() => await _factory.Services.GetRequiredService<StallInterventionService>().RunOnceAsync();

    private IReadOnlyList<WatcherSignalObservation> Signals()
    {
        // The last report of the loop is one minute old, as between two real reports.
        return _factory.Services.GetServices<IWatcherSignalProbe>().OfType<OperationalStallProbe>().Single()
            .Collect(_root, _clock.GetUtcNow().UtcDateTime);
    }

    private HttpClient Client() => _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://studio.test"), HandleCookies = false,
    });

    private static async Task<IReadOnlyList<JsonNode>> Brief(HttpClient http)
    {
        var answer = await http.GetFromJsonAsync<JsonNode>("/api/operator/attention/brief");
        return answer!["items"]!.AsArray().OfType<JsonNode>()
            .Where(item => ((string)item["occurrenceId"]!).StartsWith(OperatorDecisionTypes.ProviderSignInRequired + "|", StringComparison.Ordinal))
            .ToArray();
    }

    private void WriteReadyCard(string key, string cli)
    {
        var folder = Path.Combine(Cards, TaskStates.Ready, key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), new JsonObject
        {
            ["id"] = key, ["key"] = key, ["title"] = key, ["state"] = TaskStates.Ready, ["mode"] = "coding", ["cliType"] = cli,
            ["enteredLaneAt"] = At, ["createdAt"] = At,
        }.ToJsonString());
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Wait.");
        _factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
    }

    public void Dispose()
    {
        _factory.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        if (File.Exists(_root + ".kek")) File.Delete(_root + ".kek");
    }
}
