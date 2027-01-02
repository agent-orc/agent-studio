using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5675: a runner takes only cards of projects its credential allows. When
/// no assigned live runner may work in a project, its Ready card says so.
/// </summary>
public sealed class RunnerBindingPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_runner_bound_to_one_of_its_two_projects_blocks_only_the_other()
    {
        var runner = Runner("hosting-01-coding", "Alpha");

        Assert.Null(Evaluate("Alpha", Assigned("hosting-01-coding"), runner));
        var block = Evaluate("Schulatlas", Assigned("hosting-01-coding"), runner);

        Assert.Equal(new RunnerBindingBlock.BlockedRunner("runner_hosting-01-coding", "hosting-01-coding"), Assert.Single(block!.Runners));
        Assert.Equal("hosting-01-coding is not allowed to work in Schulatlas. The Owner can add the project on the runner's access page.", block.Reason);
    }

    [Theory]
    [InlineData(RunnerProjectBinding.AllProjects)]
    [InlineData(null)]
    public void A_runner_for_all_projects_blocks_none(string? binding)
        => Assert.Null(Evaluate("Schulatlas", Assigned("coding"),
            Runner("coding") with { Projects = binding is null ? null : [binding] }));

    [Fact]
    public void One_allowed_runner_of_two_is_enough_and_two_refused_runners_are_both_named()
    {
        var any = Assigned("class:linux");

        Assert.Null(Evaluate("Beta", any, Runner("one", "Alpha"), Runner("two", "Beta")));
        var block = Evaluate("Beta", any, Runner("two", "Alpha"), Runner("one"));

        Assert.Equal(["one", "two"], block!.Runners.Select(runner => runner.Name));
        Assert.StartsWith("one and two are not allowed to work in Beta.", block.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_a_live_assigned_runner_of_an_automatic_remote_project_can_block()
    {
        Assert.Null(Evaluate("Beta", Assigned("coding")));
        Assert.Null(Evaluate("Beta", Assigned("another"), Runner("coding", "Alpha")));
        Assert.Null(Evaluate("Beta", Assigned("coding") with { PickupMode = PickupModes.Manual }, Runner("coding", "Alpha")));
        Assert.Null(Evaluate("Beta", Assigned(ExecutionLocations.Local), Runner("coding", "Alpha")));
        Assert.Null(RunnerBindingPolicy.Evaluate("Beta", Assigned("class:linux"), [Runner("mac", "Alpha")], null, (_, _) => false));
    }

    [Theory]
    [InlineData("running", 119, true)]
    [InlineData("running", 121, false)]
    [InlineData("stopped", 0, false)]
    public void A_runner_is_live_while_its_daemon_ran_in_the_last_two_minutes(string state, int ageSeconds, bool live)
        => Assert.Equal(live, RemoteRunnerLiveness.IsLive(new ClientIdentity
        {
            Id = "coding", DisplayName = "coding", Kind = ClientIdentityKind.Service,
            RunnerDaemonState = state, LastSeenAt = Now.AddSeconds(-ageSeconds),
        }, Now));

    private static RunnerBindingBlock? Evaluate(string project, ProjectSettings settings, params RunnerServiceIdentity[] live)
        => RunnerBindingPolicy.Evaluate(project, settings, live, null, (_, _) => true);

    private static ProjectSettings Assigned(string location) => new()
    {
        PickupMode = PickupModes.Auto,
        ExecutionLocation = location,
        RemoteExecutionEnabled = location != ExecutionLocations.Local,
    };

    private static RunnerServiceIdentity Runner(string name, params string[] projects) => new()
    {
        Id = "runner_" + name, Name = name, Projects = [.. projects], CreatedAt = Now,
    };
}

/// <summary>The same rule through a networked server: a real claim, the board, its tag and the starvation endpoint.</summary>
public sealed class RunnerBindingHoldEndpointsTests(RunnerBindingHoldEndpointsTests.Host host)
    : IClassFixture<RunnerBindingHoldEndpointsTests.Host>
{
    private const string Allowed = "bound-alpha";
    private const string Missing = "bound-beta";
    private const string Grouped = "/api/tasks/grouped";

    public sealed class Host() : BoardTestHost("atp-runner-binding-", Allowed, Missing)
    {
        protected override IEnumerable<KeyValuePair<string, string?>> Settings() => new Dictionary<string, string?>
        {
            ["Security:Profile"] = "networked",
            ["Secrets:KeyFile"] = Path.Combine(Root, "secrets.kek"),
            ["AllowedHosts"] = "studio.test",
        };

        protected override void ConfigureServices(IServiceCollection services)
            => services.AddSingleton(provider => LowCostPasswordHashes.Store(provider));
    }

    [Fact]
    public async Task The_card_of_a_missing_project_names_runner_and_project_until_the_owner_adds_it()
    {
        host.Reset();
        var store = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new BootstrapRequest("binding.owner", "correct horse battery staple!", null));
        var enrolled = store.EnrollRunner(store.CreateEnrollment(
            new RunnerEnrollmentRequest("hosting-01-coding", null, null, null, [Allowed])).Code);
        host.Services.GetRequiredService<AgentStudio.Clients.ClientIdentityStore>()
            .EnsureEnrolledRunner(enrolled.Runner.Id, enrolled.Runner.Name);
        var settings = host.Services.GetRequiredService<ProjectSettingsService>();
        foreach (var project in new[] { Allowed, Missing })
            settings.SetExecutionSettings(project, PickupModes.Auto, "hosting-01-coding", remoteExecutionEnabled: true);
        PickupHoldEndpointsTests.WriteJob(host.WatchPath(Missing), TaskStates.Ready, "card-beta", "BET-1");
        host.CreateClient().Dispose();

        using var runner = Client();
        runner.DefaultRequestHeaders.Authorization = new("Bearer", enrolled.Secret);
        using (var claim = await runner.PostAsJsonAsync("/api/runner/claim", new RunnerClaimRequest(
            enrolled.Runner.Id, enrolled.Runner.Name, "hosting-01", 1, "claude", ActiveSlots: 0)))
        {
            // The claim itself passes over the card; the display below explains that answer.
            Assert.True(claim.IsSuccessStatusCode, await claim.Content.ReadAsStringAsync());
            Assert.DoesNotContain("BET-1", await claim.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        PickupHoldEndpointsTests.WriteJob(host.WatchPath(Allowed), TaskStates.Ready, "card-alpha", "ALP-1");
        host.CreateClient().Dispose();

        using var board = Client();
        board.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={owner.SessionToken}");
        await BoardConditionalReadTests.WaitForSettledValidatorAsync(board, Grouped);
        var held = await BoardConditionalReadTests.GetAsync(board, Grouped);
        const string reason = "hosting-01-coding is not allowed to work in bound-beta. The Owner can add the project on the runner's access page.";
        using (var body = JsonDocument.Parse(held.Body))
        {
            var ready = body.RootElement.GetProperty("ready");
            Assert.False(HasHold(PickupHoldEndpointsTests.FindCard(ready, "card-alpha")));
            var card = PickupHoldEndpointsTests.FindCard(ready, "card-beta");
            var hold = card.GetProperty("pickupHold");
            Assert.Equal(PickupHoldMechanisms.RunnerProjectBinding, hold.GetProperty("mechanism").GetString());
            Assert.Equal(reason, hold.GetProperty("reason").GetString());
            Assert.Equal(reason, card.GetProperty("waitingReason").GetString());
            Assert.Equal(reason, card.TryGetProperty("plainReason", out var plain) ? plain.GetString() : reason);
            var action = Assert.Single(hold.GetProperty("resolutions").EnumerateArray()).GetProperty("action");
            Assert.Equal(RemedyRoutes.RunnerAccess, action.GetProperty("target").GetString());
            Assert.Equal(enrolled.Runner.Id, action.GetProperty("hostId").GetString());
        }
        using (var starvation = JsonDocument.Parse(await board.GetStringAsync("/api/runner/queue-starvation")))
        {
            var item = Assert.Single(starvation.RootElement.GetProperty("items").EnumerateArray(),
                item => item.GetProperty("projectName").GetString() == Missing);
            Assert.Equal(reason, item.GetProperty("blockReason").GetString());
        }

        store.UpdateRunnerProjects(enrolled.Runner.Id, [Allowed, Missing]);
        var released = await BoardConditionalReadTests.GetAsync(board, Grouped, held.ETag);

        Assert.Equal(HttpStatusCode.OK, released.Status);
        using var after = JsonDocument.Parse(released.Body);
        Assert.False(HasHold(PickupHoldEndpointsTests.FindCard(after.RootElement.GetProperty("ready"), "card-beta")));
        Assert.DoesNotContain("is not allowed to work in", released.Body, StringComparison.Ordinal);
    }

    private HttpClient Client()
    {
        var client = host.Factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        return client;
    }

    private static bool HasHold(JsonElement card)
        => card.TryGetProperty("pickupHold", out var hold) && hold.ValueKind != JsonValueKind.Null;
}
