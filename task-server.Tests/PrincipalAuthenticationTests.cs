using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.Security;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace TaskServer.Tests;

public abstract class PrincipalAuthenticationTestBase(InitializedStoreFixture fixture) : IClassFixture<InitializedStoreFixture>
{
    private protected readonly InitializedStoreFixture _fixture = fixture;

    private protected const string StudioToken = "studio-principal-token-000000000000000000000001";

    private protected const string EngineToken = "engine-principal-token-000000000000000000000001";

    /// <summary>An authenticated read every principal may make; a runner reads no Studio data (SM-9).</summary>
    private protected const string RunnerProbePath = "/api/v1/artifact-limits";

    private protected static async Task<IssuedPrincipalCredential> CreateAsync(
        HttpClient manager,
        string principalId,
        string kind,
        IReadOnlyList<string>? scopes,
        string? runnerId)
    {
        var response = await manager.PostAsJsonAsync(
            "/api/v1/management/principals",
            new CreatePrincipalRequest(principalId, kind, scopes, runnerId));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<IssuedPrincipalCredential>())!;
    }

    private protected static PrincipalFactory Factory(string path, TimeProvider? clock = null)
        => new(path, new Dictionary<string, string?>
        {
            ["AUTH"] = "bearer",
            ["STUDIO_AUTH_TOKEN"] = StudioToken,
            ["ENGINE_AUTH_TOKEN"] = EngineToken,
        }, clock);

    private protected static HttpClient Client(PrincipalFactory factory, string? credential)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(
            TaskServerProtocol.HeaderName,
            TaskServerProtocol.Current.ToString());
        if (credential is not null)
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", credential);
        return client;
    }

    // A constrained parameter needs a matching value, or the route never matches and answers 404.
    private protected static string Materialize(string route)
        => Regex.Replace(route, "\\{[^}]+\\}", parameter => parameter.Value switch
        {
            var value when value.EndsWith(":guid}", StringComparison.Ordinal) => Guid.Empty.ToString(),
            var value when value.EndsWith(":int}", StringComparison.Ordinal)
                || value.EndsWith(":long}", StringComparison.Ordinal) => "1",
            _ => "test-id",
        });

    internal sealed class PrincipalFactory(
        string dataDirectory,
        IReadOnlyDictionary<string, string?> overrides,
        TimeProvider? clock)
        : InitializedTaskServerFactory(dataDirectory)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                var values = new Dictionary<string, string?>
                {
                    ["TaskServer:DataDirectory"] = DataDirectory,
                    ["TaskServer:ListenUrl"] = string.Empty,
                };
                foreach (var (key, value) in overrides)
                    values[key] = value;
                configuration.AddInMemoryCollection(values);
            });
            if (clock is not null)
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton(clock);
                });
        }
    }

    public sealed class ScopeFixture : IAsyncLifetime
    {
        private readonly TempDirectory _data = InitializedStoreFixture.CreateInitializedDirectory();
        internal PrincipalFactory Server { get; }

        public ScopeFixture() => Server = Factory(_data.Path);

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try { await Server.DisposeAsync(); }
            finally { _data.Dispose(); }
        }
    }

}

public sealed class PrincipalAuthenticationTests(InitializedStoreFixture fixture, PrincipalAuthenticationTestBase.ScopeFixture scope)
    : PrincipalAuthenticationTestBase(fixture), IClassFixture<PrincipalAuthenticationTestBase.ScopeFixture>
{
    [Theory]
    [InlineData(null)]
    [InlineData("wrong-secret-000000000000000000000000000000")]
    public async Task Missing_or_wrong_secret_returns_401(string? token)
    {
        var factory = scope.Server;
        using var client = Client(factory, token);
        client.DefaultRequestHeaders.Add("X-Client-Id", "identity-hint-only");

        var response = await client.GetAsync("/api/v1/workspaces");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Operations_principal_is_limited_to_permit_introspection()
    {
        var factory = scope.Server;
        using var studio = Client(factory, StudioToken);
        var issued = await CreateAsync(studio, "operations-a", TaskServerPrincipalKinds.Operations, null, null);
        using var operations = Client(factory, issued.Credential);
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Get, "/api/v1/workspaces"),
            (HttpMethod.Post, "/api/v1/operations/permits"),
            (HttpMethod.Post, "/api/v1/runners/runner-a/claims"),
        })
        {
            using var request = new HttpRequestMessage(method, path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            Assert.Equal(HttpStatusCode.Forbidden, (await operations.SendAsync(request)).StatusCode);
        }
        var probe = new AgentStudio.Operations.Contracts.PermitIntrospectionRequest("unknown", "edge", "actor",
            new("task", "run", 1), "host.inspect", 1, "digest", "host-a", "operations-server", "correlation", DateTimeOffset.UtcNow);
        var response = await operations.PostAsJsonAsync("/api/v1/operations/permits/introspect", probe);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False((await response.Content.ReadFromJsonAsync<AgentStudio.Operations.Contracts.PermitIntrospectionResponse>())!.Active);
        Assert.Equal(HttpStatusCode.Forbidden, (await studio.PostAsJsonAsync("/api/v1/operations/permits/introspect", probe)).StatusCode);
    }

    [Fact]
    public async Task Representative_route_for_every_scope_rejects_a_wrong_scope()
    {
        var factory = scope.Server;
        using var manager = Client(factory, StudioToken);
        var runnerRead = await CreateAsync(
            manager,
            "runner-read",
            TaskServerPrincipalKinds.Runner,
            [TaskServerScopes.TasksRead],
            "runner-read");
        var runnerWrite = await CreateAsync(
            manager,
            "runner-write",
            TaskServerPrincipalKinds.Runner,
            [TaskServerScopes.RunsWrite],
            "runner-write");
        using var readOnlyRunner = Client(factory, runnerRead.Credential);
        using var writeOnlyRunner = Client(factory, runnerWrite.Credential);
        using var studio = Client(factory, StudioToken);
        using var engine = Client(factory, EngineToken);

        var checks = new[]
        {
            (writeOnlyRunner, HttpMethod.Get, "/api/v1/workspaces", TaskServerScopes.TasksRead),
            (readOnlyRunner, HttpMethod.Post, "/api/v1/workspaces", TaskServerScopes.TasksWrite),
            (studio, HttpMethod.Post, "/api/v1/runners/runner-a/claims", TaskServerScopes.RunsClaim),
            (engine, HttpMethod.Post, "/api/v1/runners/runner-a/claims", TaskServerScopes.RunsClaim),
            (studio, HttpMethod.Put, "/api/v1/runners/runner-a", TaskServerScopes.RunsWrite),
            (studio, HttpMethod.Post, "/api/v1/runners/runner-a/review-claims", TaskServerScopes.ReviewsClaim),
            (studio, HttpMethod.Post, "/api/v1/reviews/attempts/attempt-a/report", TaskServerScopes.ReviewsWrite),
            (studio, HttpMethod.Post, "/api/v1/orchestration/claims", TaskServerScopes.OrchestrationClaim),
            (studio, HttpMethod.Post, "/api/v1/orchestration/runs/run-a/stages/complete", TaskServerScopes.OrchestrationWrite),
            (studio, HttpMethod.Post, "/api/v1/steering/projects/project-a/tasks/task-a/actions", TaskServerScopes.OrchestrationWrite),
            (studio, HttpMethod.Post, "/api/v1/runs/run-a/events", TaskServerScopes.EventsWrite),
            (readOnlyRunner, HttpMethod.Get, "/api/v1/management/status", TaskServerScopes.Management),
        };

        foreach (var (client, method, path, scope) in checks)
        {
            using var request = new HttpRequestMessage(method, path)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
            var response = await client.SendAsync(request);
            Assert.True(
                response.StatusCode == HttpStatusCode.Forbidden,
                $"Expected {scope} to reject the wrong principal, got {(int)response.StatusCode} for {method} {path}.");
        }
    }
}

public sealed class PrincipalQuotaAuthenticationTests(InitializedStoreFixture fixture) : PrincipalAuthenticationTestBase(fixture)
{
    [Fact]
    public async Task Host_quota_routes_require_matching_runner_write_principal()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 1, 22, 0, 0, TimeSpan.Zero));
        await using var factory = Factory(temp.Path, clock);
        using var manager = Client(factory, StudioToken);
        var writer = await CreateAsync(manager, "quota-writer", TaskServerPrincipalKinds.Runner,
            [TaskServerScopes.RunsWrite], "quota-writer");
        var reader = await CreateAsync(manager, "quota-reader", TaskServerPrincipalKinds.Runner,
            [TaskServerScopes.TasksRead], "quota-reader");
        using var runner = Client(factory, writer.Credential);
        using var readOnly = Client(factory, reader.Credential);
        var claim = new HostQuotaClaimRequest("instance", "codex",
            new string('a', 64));
        var claimPath = "/api/v1/runners/quota-writer/quota/claim";
        Assert.Equal(HttpStatusCode.Forbidden,
            (await manager.PostAsJsonAsync(claimPath, claim)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await readOnly.PostAsJsonAsync(claimPath, claim)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await runner.PostAsJsonAsync("/api/v1/runners/another/quota/claim", claim)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await runner.PostAsJsonAsync(claimPath, claim)).StatusCode);

        var report = new HostQuotaReportRequest("instance", "codex", claim.SubscriptionKey,
            "unclaimed", clock.GetUtcNow().UtcDateTime, null, null, [], null);
        var reportPath = "/api/v1/runners/quota-writer/quota/report";
        Assert.Equal(HttpStatusCode.Forbidden,
            (await manager.PutAsJsonAsync(reportPath, report)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await readOnly.PutAsJsonAsync(reportPath, report)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await runner.PutAsJsonAsync(reportPath, report)).StatusCode);
    }

    [Fact]
    public async Task Healthy_runner_claims_and_reports_parsed_quota_for_studio_read()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 1, 22, 0, 0, TimeSpan.Zero));
        await using var factory = Factory(temp.Path, clock);
        using var studio = Client(factory, StudioToken);
        var issued = await CreateAsync(studio, "quota-host", TaskServerPrincipalKinds.Runner,
            [TaskServerScopes.RunsWrite], "quota-host");
        using var runner = Client(factory, issued.Credential);
        var store = factory.Services.GetRequiredService<TaskServerStore>();
        await store.RegisterRunnerAsync("quota-host", new RegisterRunnerRequest(
            "quota-host", "host-a", "instance-a", "1.0", TaskServerProtocol.Current,
            [ReviewCapabilities.CodingExecutor]), "quota-host", default);
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(
            "quota-host", "instance-a", CapabilityProtocol.CurrentSchemaVersion,
            clock.GetUtcNow().UtcDateTime, 180, 1,
            [new AdvertisedCapabilityDto(CapabilityProtocol.CodingExecutor, "executor"),
             new AdvertisedCapabilityDto("provider-auth:codex", "provider-auth")]),
            "quota-host", default);
        var digest = new string('a', 64);
        var claimResponse = await runner.PostAsJsonAsync(
            "/api/v1/runners/quota-host/quota/claim",
            new HostQuotaClaimRequest("instance-a", "codex", digest));
        claimResponse.EnsureSuccessStatusCode();
        var claim = (await claimResponse.Content.ReadFromJsonAsync<HostQuotaClaimResponse>())!;
        Assert.True(claim.Granted);
        var observed = clock.GetUtcNow().UtcDateTime;
        var reportResponse = await runner.PutAsJsonAsync(
            "/api/v1/runners/quota-host/quota/report",
            new HostQuotaReportRequest("instance-a", "codex", digest, claim.ProbeId!,
                observed, "0.150.0", "Plus", [new("Weekly", 18, null, null)], null));
        reportResponse.EnsureSuccessStatusCode();
        var readings = await studio.GetFromJsonAsync<HostQuotaReadingDto[]>("/api/v1/quota/readings");
        var reading = Assert.Single(readings!);
        Assert.Equal(observed, reading.ObservedAt);
        Assert.Equal(18, Assert.Single(reading.Windows).UsedPct);
        Assert.Equal(ProviderAccountDigest.Create("codex", null), reading.SubscriptionKey);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await runner.GetAsync("/api/v1/quota/readings")).StatusCode);
    }

    [Fact]
    public async Task Quota_claims_share_canonical_accounts_and_owner_confirmation_resolves_aliases()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 1, 22, 0, 0, TimeSpan.Zero));
        await using var factory = Factory(temp.Path, clock);
        using var studio = Client(factory, StudioToken);
        var store = factory.Services.GetRequiredService<TaskServerStore>();
        using var first = await RegisterAsync("coding-a", "host-a", ReviewCapabilities.CodingExecutor);
        using var second = await RegisterAsync("review-b", "host-b", ReviewCapabilities.ReviewExecutor);
        using var third = await RegisterAsync("coding-c", "host-c", ReviewCapabilities.CodingExecutor);
        var digest = ProviderAccountDigest.Create("codex", "fixture-account-a");
        var other = ProviderAccountDigest.Create("codex", "fixture-account-b");
        var alias = ProviderAccountDigest.Create("codex", "fixture-alias-b");
        var fallback = ProviderAccountDigest.Create("codex", null);
        var generation = "native-cli-store:100";

        var primary = await ClaimAsync(first, "coding-a", digest, new(digest, generation));
        Assert.True(primary.Granted);
        var reportResponse = await first.PutAsJsonAsync("/api/v1/runners/coding-a/quota/report",
            new HostQuotaReportRequest("coding-a-instance", "codex", digest, primary.ProbeId!,
                clock.GetUtcNow().UtcDateTime, null, null, [new("Weekly", 18, null, null)], null));
        reportResponse.EnsureSuccessStatusCode();
        var shared = await ClaimAsync(second, "review-b", digest, new(digest, generation));
        Assert.Equal(primary.SubscriptionKey, shared.Reading?.SubscriptionKey);
        Assert.False(shared.Granted);

        var refreshed = await ClaimAsync(first, "coding-a", digest, new(digest, "native-cli-store:200"));
        Assert.Equal(digest, refreshed.Reading?.SubscriptionKey);

        var unresolved = await ClaimAsync(third, "coding-c", other, new(alias, generation, IsAlias: true));
        var unidentified = await ClaimAsync(second, "review-b", digest, new(null, generation));
        Assert.True(unresolved.Granted);
        Assert.False(unidentified.Granted);
        Assert.Equal(fallback, unresolved.SubscriptionKey);
        Assert.Equal(fallback, unidentified.SubscriptionKey);

        var bindings = (await studio.GetFromJsonAsync<ProviderAccountBindingDto[]>("/api/v1/management/provider-account-bindings"))!;
        Assert.Equal("native-cli-store:200", bindings.Single(binding => binding.RunnerId == "coding-a").Generation);
        var pending = bindings.Single(binding => binding.RunnerId == "coding-c");
        Assert.Equal("host-c", pending.HostId);
        Assert.Equal(alias, pending.ObservedAccountDigest);
        Assert.Equal("unknown", pending.Confidence);
        var confirmationPath = "/api/v1/management/provider-account-bindings/coding-c/codex";
        var selection = new ConfirmProviderAccountRequest(pending.Revision, other);
        studio.DefaultRequestHeaders.Add(CredentialViewProtocol.ActingRoleHeader, StudioUserRoles.Owner);
        Assert.Equal(HttpStatusCode.Unauthorized, (await studio.PutAsJsonAsync(confirmationPath, selection)).StatusCode);

        var owner = await store.BootstrapStudioAuthAsync(
            new StudioBootstrapRequest("owner", "fixture pass phrase " + Guid.NewGuid().ToString("N")), false, default);
        studio.DefaultRequestHeaders.Add("X-Studio-Session-Token", owner.SessionToken);
        var factor = await store.BeginStudioTotpAsync(owner.SessionToken, default);
        await store.ConfirmStudioTotpAsync(owner.SessionToken,
            SecondFactorCodes.CurrentTotp(factor, clock.GetUtcNow().UtcDateTime), default);
        Assert.Equal(HttpStatusCode.Unauthorized, (await studio.PutAsJsonAsync(confirmationPath, selection)).StatusCode);
        clock.Advance(TimeSpan.FromSeconds(30));
        await store.VerifyStudioStepUpAsync(owner.SessionToken,
            SecondFactorCodes.CurrentTotp(factor, clock.GetUtcNow().UtcDateTime), default);
        Assert.Equal(HttpStatusCode.Conflict, (await studio.PutAsJsonAsync(confirmationPath,
            selection with { Revision = Guid.NewGuid().ToString("N") })).StatusCode);
        var confirmedResponse = await studio.PutAsJsonAsync(confirmationPath, selection);
        confirmedResponse.EnsureSuccessStatusCode();
        var confirmed = await confirmedResponse.Content.ReadFromJsonAsync<ProviderAccountBindingDto>();
        Assert.Equal("owner-confirmed", confirmed?.Confidence);
        Assert.Equal(other, confirmed?.SubscriptionKey);
        var distinct = await ClaimAsync(third, "coding-c", fallback,
            new(alias, "native-cli-store:300", IsAlias: true));
        Assert.True(distinct.Granted);
        Assert.Equal(other, distinct.SubscriptionKey);
        Assert.NotEqual(primary.SubscriptionKey, distinct.SubscriptionKey);
        var missingAlias = await ClaimAsync(third, "coding-c", fallback, new(null, "native-cli-store:400"));
        Assert.Equal(other, missingAlias.SubscriptionKey);
        var recoveredAlias = await ClaimAsync(third, "coding-c", fallback, new(alias, "native-cli-store:400", IsAlias: true));
        Assert.Equal(other, recoveredAlias.SubscriptionKey);
        Assert.Empty((await studio.GetFromJsonAsync<CredentialViewDto>("/api/v1/management/credential-view"))!.AccountNotices!);

        var unknown = bindings.Single(binding => binding.RunnerId == "review-b");
        var unidentifiedPath = "/api/v1/management/provider-account-bindings/review-b/codex";
        var identify = new ConfirmProviderAccountRequest(unknown.Revision, digest);
        Assert.Equal(HttpStatusCode.Unauthorized, (await studio.PutAsJsonAsync(unidentifiedPath, identify)).StatusCode);
        clock.Advance(TimeSpan.FromSeconds(30));
        await store.VerifyStudioStepUpAsync(owner.SessionToken,
            SecondFactorCodes.CurrentTotp(factor, clock.GetUtcNow().UtcDateTime), default);
        (await studio.PutAsJsonAsync(unidentifiedPath, identify)).EnsureSuccessStatusCode();
        Assert.Equal(digest, (await ClaimAsync(second, "review-b", fallback, new(null, generation))).Reading?.SubscriptionKey);
        var uncheckedRefresh = await ClaimAsync(second, "review-b", fallback, new(null, "native-cli-store:500"));
        Assert.Equal(digest, uncheckedRefresh.SubscriptionKey);
        Assert.Equal(digest, uncheckedRefresh.Reading?.SubscriptionKey);
        var view = await studio.GetFromJsonAsync<CredentialViewDto>("/api/v1/management/credential-view");
        Assert.Equal(new CredentialAccountNoticeDto("host-b", "review-b", "codex", "recheck-unavailable"),
            Assert.Single(view!.AccountNotices!));

        async Task<HttpClient> RegisterAsync(string id, string host, string capability)
        {
            var issued = await CreateAsync(studio, id, TaskServerPrincipalKinds.Runner, [TaskServerScopes.RunsWrite], id);
            await store.RegisterRunnerAsync(id, new(id, host, id + "-instance", "1.0", TaskServerProtocol.Current,
                [capability]), id, default);
            await store.AdvertiseCapabilitiesAsync(new(id, id + "-instance", CapabilityProtocol.CurrentSchemaVersion,
                clock.GetUtcNow().UtcDateTime, 180, 1,
                [new(capability, "executor"), new("provider-auth:codex", "provider-auth")]), id, default);
            return Client(factory, issued.Credential);
        }

        static async Task<HostQuotaClaimResponse> ClaimAsync(HttpClient client, string id, string key,
            ProviderAccountObservation account)
        {
            using var response = await client.PostAsJsonAsync($"/api/v1/runners/{id}/quota/claim",
                new HostQuotaClaimRequest(id + "-instance", "codex", key, account));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<HostQuotaClaimResponse>())!;
        }
    }
}

public sealed class PrincipalRunnerAuthenticationTests(InitializedStoreFixture fixture, PrincipalAuthenticationTestBase.ScopeFixture scope)
    : PrincipalAuthenticationTestBase(fixture), IClassFixture<PrincipalAuthenticationTestBase.ScopeFixture>
{
    [Fact]
    public async Task Runner_without_subscription_scope_cannot_connect_to_hub()
    {
        var factory = scope.Server;
        using var anonymous = factory.CreateClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.PostAsync(
                "/hubs/events/negotiate?negotiateVersion=1",
                null)).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await anonymous.PostAsync(
                $"/hubs/events/negotiate?negotiateVersion=1&access_token={Uri.EscapeDataString(StudioToken)}",
                null)).StatusCode);
        using var manager = Client(factory, StudioToken);
        var runner = await CreateAsync(
            manager,
            "runner-hub",
            TaskServerPrincipalKinds.Runner,
            [TaskServerScopes.TasksRead, TaskServerScopes.RunsWrite],
            "runner-hub");
        using var compromised = Client(factory, runner.Credential);

        var response = await compromised.PostAsync(
            "/hubs/events/negotiate?negotiateVersion=1",
            null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Compromised_runner_is_forbidden_from_every_studio_and_management_mutation()
    {
        var factory = scope.Server;
        using var manager = Client(factory, StudioToken);
        var runner = await CreateAsync(
            manager,
            "runner-compromised",
            TaskServerPrincipalKinds.Runner,
            [TaskServerScopes.TasksRead, TaskServerScopes.RunsWrite],
            "runner-compromised");
        using var compromised = Client(factory, runner.Credential);
        var source = factory.Services.GetRequiredService<EndpointDataSource>();
        var protectedMutations = source.Endpoints
            .OfType<RouteEndpoint>()
            .Select(endpoint => new
            {
                Endpoint = endpoint,
                Scope = endpoint.Metadata.GetOrderedMetadata<TaskServerScopeMetadata>()
                    .LastOrDefault()?.Scope,
                Methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [],
            })
            .Where(item => item.Scope is TaskServerScopes.TasksWrite or TaskServerScopes.Management)
            .SelectMany(item => item.Methods
                .Where(method => !HttpMethods.IsGet(method))
                .Select(method => (Method: method, Path: Materialize(item.Endpoint.RoutePattern.RawText!))))
            .ToArray();
        Assert.NotEmpty(protectedMutations);

        foreach (var (method, path) in protectedMutations)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
            var response = await compromised.SendAsync(request);
            Assert.True(
                response.StatusCode == HttpStatusCode.Forbidden,
                $"Compromised Runner reached {method} {path}: {(int)response.StatusCode}.");
        }
    }

    [Fact]
    public async Task Runner_principal_is_bound_to_its_runner_id()
    {
        var factory = scope.Server;
        using var manager = Client(factory, StudioToken);
        var runner = await CreateAsync(
            manager,
            "runner-bound",
            TaskServerPrincipalKinds.Runner,
            [TaskServerScopes.TasksRead, TaskServerScopes.RunsWrite],
            "runner-bound");
        using var bound = Client(factory, runner.Credential);

        var response = await bound.PutAsJsonAsync(
            "/api/v1/runners/someone-else",
            new RegisterRunnerRequest(
                "someone-else", "host", "instance", "1.0.0", TaskServerProtocol.Current));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}

public sealed class PrincipalRotationAuthenticationTests(InitializedStoreFixture fixture) : PrincipalAuthenticationTestBase(fixture)
{
    [Fact]
    public async Task Rotation_retires_old_credential_only_after_scoped_consumer_proof()
    {
        using var temp = _fixture.CreateDirectory();
        await using var factory = Factory(temp.Path);
        using var original = Client(factory, StudioToken);

        var firstRotation = await original.PostAsJsonAsync(
            "/api/v1/management/principals/bootstrap-studio/rotate",
            new RotatePrincipalRequest(60, "studio-rotation-1",
                [new PrincipalRotationConsumer("studio-edge", TaskServerScopes.Management)]));
        Assert.True(firstRotation.IsSuccessStatusCode, await firstRotation.Content.ReadAsStringAsync());
        var first = (await firstRotation.Content.ReadFromJsonAsync<IssuedPrincipalCredential>())!;
        Assert.Equal(HttpStatusCode.OK,
            (await original.GetAsync("/api/v1/management/status")).StatusCode);
        using var rotated = Client(factory, first.Credential);
        var preflight = await rotated.GetFromJsonAsync<PrincipalRotationReceipt>(
            "/api/v1/principal-rotations/studio-rotation-1");
        Assert.Equal("issued", preflight!.State);
        Assert.Equal(HttpStatusCode.Conflict,
            (await rotated.PostAsJsonAsync("/api/v1/principal-rotations/studio-rotation-1/ack",
                new PrincipalRotationAcknowledgement("studio-edge"))).StatusCode);
        (await rotated.PostAsync("/api/v1/principal-rotations/studio-rotation-1/delivered", null))
            .EnsureSuccessStatusCode();
        (await rotated.PostAsync("/api/v1/principal-rotations/studio-rotation-1/delivered", null))
            .EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict,
            (await rotated.PostAsJsonAsync("/api/v1/principal-rotations/studio-rotation-1/ack",
                new PrincipalRotationAcknowledgement("studio-edge"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await rotated.GetAsync("/api/v1/management/status")).StatusCode);
        var acknowledgement = await rotated.PostAsJsonAsync(
            "/api/v1/principal-rotations/studio-rotation-1/ack",
            new PrincipalRotationAcknowledgement("studio-edge"));
        acknowledgement.EnsureSuccessStatusCode();
        Assert.Equal("retired", (await acknowledgement.Content.ReadFromJsonAsync<PrincipalRotationReceipt>())!.State);
        var repeatedAck = await rotated.PostAsJsonAsync(
            "/api/v1/principal-rotations/studio-rotation-1/ack",
            new PrincipalRotationAcknowledgement("studio-edge"));
        repeatedAck.EnsureSuccessStatusCode();
        Assert.Equal("retired", (await repeatedAck.Content.ReadFromJsonAsync<PrincipalRotationReceipt>())!.State);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await original.GetAsync("/api/v1/management/status")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await rotated.GetAsync("/api/v1/management/status")).StatusCode);
    }

    [Fact]
    public async Task Rotation_retry_after_lost_delivery_never_issues_again_or_persists_plaintext()
    {
        using var temp = _fixture.CreateDirectory();
        await using var factory = Factory(temp.Path);
        using var manager = Client(factory, StudioToken);
        var path = "/api/v1/management/principals/bootstrap-engine/rotate";
        var request = new RotatePrincipalRequest(300, "rotation-engine-1",
            [new PrincipalRotationConsumer("engine", TaskServerScopes.TasksRead)]);

        var first = await manager.PostAsJsonAsync(path, request);
        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        var issued = (await first.Content.ReadFromJsonAsync<IssuedPrincipalCredential>())!;
        Assert.NotNull(issued.Credential);
        Assert.Equal(TaskServerPrincipalKinds.Engine, issued.Principal.Kind);
        Assert.Equal("bootstrap-engine", issued.Principal.PrincipalId);
        Assert.Contains(TaskServerScopes.OrchestrationClaim, issued.Principal.Scopes);
        var replay = await manager.PostAsJsonAsync(path, request);
        replay.EnsureSuccessStatusCode();
        var repeated = (await replay.Content.ReadFromJsonAsync<IssuedPrincipalCredential>())!;
        Assert.Equal(issued.Credential, repeated.Credential);
        Assert.Equal(issued.Rotation!.CredentialGeneration, repeated.Rotation!.CredentialGeneration);
        using var consumer = Client(factory, issued.Credential);
        (await consumer.PostAsync("/api/v1/principal-rotations/rotation-engine-1/delivered", null))
            .EnsureSuccessStatusCode();
        var afterDelivery = await manager.PostAsJsonAsync(path, request);
        afterDelivery.EnsureSuccessStatusCode();
        Assert.Null((await afterDelivery.Content.ReadFromJsonAsync<IssuedPrincipalCredential>())!.Credential);
        Assert.Equal(HttpStatusCode.Conflict,
            (await manager.PostAsJsonAsync(path,
                request with { OperationId = "rotation-engine-2" })).StatusCode);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(temp.Path, "task-server.db"));
        Assert.DoesNotContain(issued.Credential, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Coding_and_review_runner_bindings_keep_identity_and_scopes_through_rotation()
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-11-02T12:00:00Z"));
        await using var factory = Factory(temp.Path, clock);
        using var manager = Client(factory, StudioToken);
        var store = factory.Services.GetRequiredService<TaskServerStore>();
        var owner = await StudioFactorTestHelper.RegisterOwnerAsync(store, clock.GetUtcNow().UtcDateTime);
        manager.DefaultRequestHeaders.Add("X-Studio-Session-Token", await owner.VerifyAsync(store, clock));
        foreach (var (id, scopes) in new[]
        {
            ("runner-coding", new[] { TaskServerScopes.TasksRead, TaskServerScopes.RunsClaim, TaskServerScopes.RunsWrite }),
            ("runner-review", new[] { TaskServerScopes.TasksRead, TaskServerScopes.ReviewsClaim, TaskServerScopes.ReviewsWrite }),
        })
        {
            var original = await CreateAsync(manager, id, TaskServerPrincipalKinds.Runner, scopes, id);
            var operationId = id + "-rotation";
            var response = await manager.PostAsJsonAsync(
                $"/api/v1/management/principals/{id}/rotate",
                new RotatePrincipalRequest(60, operationId,
                    [new PrincipalRotationConsumer(id, TaskServerScopes.TasksRead)]));
            response.EnsureSuccessStatusCode();
            var issued = (await response.Content.ReadFromJsonAsync<IssuedPrincipalCredential>())!;
            Assert.Equal(original.Principal.PrincipalId, issued.Principal.PrincipalId);
            Assert.Equal(original.Principal.RunnerId, issued.Principal.RunnerId);
            Assert.Equal(original.Principal.Scopes, issued.Principal.Scopes);
            using var current = Client(factory, issued.Credential);
            (await current.PostAsync($"/api/v1/principal-rotations/{operationId}/delivered", null))
                .EnsureSuccessStatusCode();
            (await current.GetAsync(RunnerProbePath)).EnsureSuccessStatusCode();
            (await current.PostAsJsonAsync($"/api/v1/principal-rotations/{operationId}/ack",
                new PrincipalRotationAcknowledgement(id))).EnsureSuccessStatusCode();
            using var old = Client(factory, original.Credential);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await old.GetAsync(RunnerProbePath)).StatusCode);
        }
    }

    [Fact]
    public async Task Shared_principal_waits_for_each_consumer_scoped_proof_before_retirement()
    {
        using var temp = _fixture.CreateDirectory();
        await using var factory = Factory(temp.Path);
        using var manager = Client(factory, StudioToken);
        var original = await CreateAsync(manager, "studio-shared", TaskServerPrincipalKinds.Studio,
            [TaskServerScopes.Management], null);
        using var old = Client(factory, original.Credential);
        const string operation = "studio-edge-consumers-1";
        const string route = "/api/v1/management/principals/studio-shared/rotate";
        var rotation = await manager.PostAsJsonAsync(
            route,
            new RotatePrincipalRequest(60, operation,
            [new("edge-a", TaskServerScopes.Management),
             new("edge-b", TaskServerScopes.Management)], "edge-a"));
        rotation.EnsureSuccessStatusCode();
        var issued = (await rotation.Content.ReadFromJsonAsync<IssuedPrincipalCredential>())!;
        Assert.Equal("studio-shared", issued.Principal.PrincipalId);
        Assert.Equal("studio-shared", (await factory.Services.GetRequiredService<TaskServerStore>()
            .AuthenticatePrincipalAsync(issued.Credential!, default))!.PrincipalId);
        Assert.NotNull(issued.ConsumerProof);
        using (var forgedDelivery = Client(factory, issued.Credential))
        {
            forgedDelivery.DefaultRequestHeaders.Add("X-Principal-Consumer-Id", "edge-b");
            forgedDelivery.DefaultRequestHeaders.Add("X-Principal-Consumer-Proof", issued.ConsumerProof);
            Assert.Equal(HttpStatusCode.Conflict,
                (await forgedDelivery.PostAsync($"/api/v1/principal-rotations/{operation}/delivered", null)).StatusCode);
        }
        using var current = Client(factory, issued.Credential);
        current.DefaultRequestHeaders.Add("X-Principal-Consumer-Id", "edge-a");
        current.DefaultRequestHeaders.Add("X-Principal-Consumer-Proof", issued.ConsumerProof);
        (await current.PostAsync($"/api/v1/principal-rotations/{operation}/delivered", null))
            .EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict,
            (await current.PostAsJsonAsync(route, new RotatePrincipalRequest(60, operation,
                [new("edge-a", TaskServerScopes.Management),
                 new("edge-b", TaskServerScopes.Management)], "edge-b"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await current.PostAsJsonAsync($"/api/v1/principal-rotations/{operation}/ack",
                new PrincipalRotationAcknowledgement("edge-a"))).StatusCode);
        // A bearer and edge-a's proof cannot acknowledge edge-b, even after a
        // successful scoped request with a forged consumer id.
        current.DefaultRequestHeaders.Remove("X-Principal-Consumer-Id");
        current.DefaultRequestHeaders.Add("X-Principal-Consumer-Id", "edge-b");
        (await current.GetAsync("/api/v1/management/status")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict,
            (await current.PostAsJsonAsync($"/api/v1/principal-rotations/{operation}/ack",
                new PrincipalRotationAcknowledgement("edge-b"))).StatusCode);
        current.DefaultRequestHeaders.Remove("X-Principal-Consumer-Id");
        current.DefaultRequestHeaders.Add("X-Principal-Consumer-Id", "edge-a");
        (await current.GetAsync("/api/v1/management/status")).EnsureSuccessStatusCode();
        (await current.PostAsJsonAsync($"/api/v1/principal-rotations/{operation}/ack",
            new PrincipalRotationAcknowledgement("edge-a"))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await old.GetAsync("/api/v1/management/status")).StatusCode);

        var second = await manager.PostAsJsonAsync(
            route,
            new RotatePrincipalRequest(60, operation,
                [new("edge-a", TaskServerScopes.Management),
                 new("edge-b", TaskServerScopes.Management)], "edge-b"));
        second.EnsureSuccessStatusCode();
        var secondIssued = (await second.Content.ReadFromJsonAsync<IssuedPrincipalCredential>())!;
        Assert.Equal(issued.Credential, secondIssued.Credential);
        Assert.NotEqual(issued.ConsumerProof, secondIssued.ConsumerProof);
        Assert.DoesNotContain(secondIssued.ConsumerProof!,
            Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(temp.Path, "task-server.db"))),
            StringComparison.Ordinal);
        var secondReplay = await manager.PostAsJsonAsync(
            route,
            new RotatePrincipalRequest(60, operation,
                [new("edge-a", TaskServerScopes.Management),
                 new("edge-b", TaskServerScopes.Management)], "edge-b"));
        secondReplay.EnsureSuccessStatusCode();
        Assert.Equal(secondIssued.ConsumerProof,
            (await secondReplay.Content.ReadFromJsonAsync<IssuedPrincipalCredential>())!.ConsumerProof);
        using var secondConsumer = Client(factory, secondIssued.Credential);
        secondConsumer.DefaultRequestHeaders.Add("X-Principal-Consumer-Id", "edge-b");
        secondConsumer.DefaultRequestHeaders.Add("X-Principal-Consumer-Proof", secondIssued.ConsumerProof);
        (await secondConsumer.PostAsync($"/api/v1/principal-rotations/{operation}/delivered", null))
            .EnsureSuccessStatusCode();
        (await secondConsumer.GetAsync("/api/v1/management/status")).EnsureSuccessStatusCode();
        var final = await secondConsumer.PostAsJsonAsync($"/api/v1/principal-rotations/{operation}/ack",
            new PrincipalRotationAcknowledgement("edge-b"));
        final.EnsureSuccessStatusCode();
        Assert.Equal("retired", (await final.Content.ReadFromJsonAsync<PrincipalRotationReceipt>())!.State);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await old.GetAsync("/api/v1/management/status")).StatusCode);
    }
}

public sealed class PrincipalRecoveryAuthenticationTests(InitializedStoreFixture fixture) : PrincipalAuthenticationTestBase(fixture)
{
    [Fact]
    public async Task Recovery_requires_an_authenticated_separate_management_principal()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-10-01T00:00:00Z"));
        using var temp = _fixture.CreateDirectory();
        await using var factory = Factory(temp.Path, clock);
        using var manager = Client(factory, StudioToken);
        var recovery = await CreateAsync(manager, "recovery:operator", TaskServerPrincipalKinds.Studio,
            [TaskServerScopes.Management], null);
        var path = "/api/v1/management/principals/bootstrap-engine/rotate";
        var request = new RotatePrincipalRequest(1, "engine-recovery-first",
            [new PrincipalRotationConsumer("engine", TaskServerScopes.TasksRead)]);
        (await manager.PostAsJsonAsync(path, request)).EnsureSuccessStatusCode();
        clock.Advance(TimeSpan.FromSeconds(2));
        manager.DefaultRequestHeaders.Add("X-Actor-Id", "recovery:fake");
        var denied = await manager.PostAsJsonAsync(path,
            request with { OperationId = "engine-recovery-second" });
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        using var recoveryClient = Client(factory, recovery.Credential);
        var allowed = await recoveryClient.PostAsJsonAsync(path,
            request with { OperationId = "engine-recovery-second" });
        allowed.EnsureSuccessStatusCode();
        var receipt = (await allowed.Content.ReadFromJsonAsync<IssuedPrincipalCredential>())!.Rotation!;
        Assert.Equal("recovery:operator", receipt.ActorId);
    }

    [Fact]
    public async Task Revocation_takes_effect_without_restart_and_store_contains_no_plaintext_secret()
    {
        using var temp = _fixture.CreateDirectory();
        await using var factory = Factory(temp.Path);
        using var manager = Client(factory, StudioToken);
        var issued = await CreateAsync(
            manager,
            "runner-revoked",
            TaskServerPrincipalKinds.Runner,
            [TaskServerScopes.TasksRead, TaskServerScopes.RunsWrite],
            "runner-revoked");
        using var runner = Client(factory, issued.Credential);
        Assert.Equal(HttpStatusCode.OK,
            (await runner.GetAsync(RunnerProbePath)).StatusCode);
        var listed = await manager.GetFromJsonAsync<List<PrincipalDto>>(
            "/api/v1/management/principals");
        Assert.NotNull(Assert.Single(listed!, item => item.PrincipalId == "runner-revoked").LastSeenAt);

        var revocation = await manager.PostAsync(
            "/api/v1/management/principals/runner-revoked/revoke",
            null);
        revocation.EnsureSuccessStatusCode();
        Assert.NotNull((await revocation.Content.ReadFromJsonAsync<PrincipalDto>())!.RevokedAt);

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await runner.GetAsync(RunnerProbePath)).StatusCode);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(temp.Path, "task-server.db"));
        Assert.DoesNotContain(issued.Credential, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        await using var connection = new SqliteConnection(
            $"Data Source={Path.Combine(temp.Path, "task-server.db")};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT secret_hash FROM principal_credentials WHERE principal_id = 'runner-revoked';";
        var hash = Assert.IsType<string>(await command.ExecuteScalarAsync());
        Assert.Equal(64, hash.Length);
    }
}

public sealed class PrincipalRouteScopeTests(InitializedStoreFixture fixture, PrincipalAuthenticationTestBase.ScopeFixture scope)
    : PrincipalAuthenticationTestBase(fixture), IClassFixture<PrincipalAuthenticationTestBase.ScopeFixture>
{
    [Fact]
    public async Task Every_versioned_route_declares_a_scope()
    {
        var factory = scope.Server;
        _ = factory.CreateClient();
        var unscoped = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/api/v1", StringComparison.Ordinal) == true)
            // I05: installation identity and one-time enrolment exchange are
            // deliberately open; the enrolment code is the only credential.
            .Where(endpoint => endpoint.RoutePattern.RawText is not "/api/v1/protocol"
                               and not "/api/v1/protocol/compatibility"
                               and not "/api/v1/installation"
                               and not "/api/v1/enrolments/exchange")
            .Where(endpoint => endpoint.Metadata.GetOrderedMetadata<TaskServerScopeMetadata>().Count == 0)
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .ToArray();

        Assert.Empty(unscoped);
        var writeRoutesUsingReadScope = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/api/v1", StringComparison.Ordinal) == true)
            // Both protocol handshakes are POSTs that change no state; the
            // Studio attach only needs a readable, authenticated principal.
            // The savings scenario and the decision-cost report are read-only
            // ledger queries that carry their filter in the request body.
            .Where(endpoint => endpoint.RoutePattern.RawText is not "/api/v1/protocol/compatibility"
                               and not "/api/v1/protocol/attach"
                               and not "/api/v1/projects/{project}/model-calls/what-if"
                               and not "/api/v1/model-calls/decision-cost")
            .Where(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods
                .Any(method => !HttpMethods.IsGet(method)) == true)
            .Where(endpoint => endpoint.Metadata.GetOrderedMetadata<TaskServerScopeMetadata>()
                .LastOrDefault()?.Scope == TaskServerScopes.TasksRead)
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .ToArray();
        Assert.Empty(writeRoutesUsingReadScope);
        var hub = Assert.Single(
            factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
                .OfType<RouteEndpoint>(),
            endpoint => endpoint.RoutePattern.RawText == "/hubs/events/negotiate");
        Assert.Equal(
            TaskServerScopes.EventsSubscribe,
            hub.Metadata.GetOrderedMetadata<TaskServerScopeMetadata>().Last().Scope);
    }

    [Fact]
    public async Task Fingerprint_write_accepts_reporter_scopes_but_rejects_read_only_scope()
    {
        var factory = scope.Server;
        using var studio = Client(factory, StudioToken);
        var reviews = await CreateAsync(studio, "fingerprint-reviewer",
            TaskServerPrincipalKinds.Runner, [TaskServerScopes.ReviewsWrite], "fingerprint-reviewer");
        var runs = await CreateAsync(studio, "fingerprint-runner",
            TaskServerPrincipalKinds.Runner, [TaskServerScopes.RunsWrite], "fingerprint-runner");
        var reader = await CreateAsync(studio, "fingerprint-reader",
            TaskServerPrincipalKinds.Runner, [TaskServerScopes.TasksRead], "fingerprint-reader");
        using var reviewClient = Client(factory, reviews.Credential);
        using var runClient = Client(factory, runs.Credential);
        using var readClient = Client(factory, reader.Credential);
        var path = "/api/v1/failure-fingerprints";

        Assert.Equal(HttpStatusCode.Created, (await reviewClient.PostAsJsonAsync(path,
            new RecordFailureFingerprintRequest("test:one", "AGT-1", "host-a", "review", "report-1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await runClient.PostAsJsonAsync(path,
            new RecordFailureFingerprintRequest("test:one", "AGT-2", "host-b", "gate", "report-2"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await studio.PostAsJsonAsync(path,
            new RecordFailureFingerprintRequest("test:one", "AGT-3", "host-c", "gate", "report-3"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readClient.PostAsJsonAsync(path,
            new RecordFailureFingerprintRequest("test:one", "AGT-4", "host-d", "gate", "report-4"))).StatusCode);
        Assert.Equal(3, Assert.Single((await studio.GetFromJsonAsync<FailureFingerprintHistoryDto[]>(
            path + "?fingerprint=test%3Aone"))!).Count);
    }

    [Fact]
    public async Task Source_facts_reads_and_demands_need_tasks_read_and_publishing_needs_runs_write()
    {
        var factory = scope.Server;
        using var studio = Client(factory, StudioToken);
        var runs = await CreateAsync(studio, "source-producer",
            TaskServerPrincipalKinds.Runner, [TaskServerScopes.RunsWrite], "source-producer");
        var reader = await CreateAsync(studio, "source-reader",
            TaskServerPrincipalKinds.Runner, [TaskServerScopes.TasksRead], "source-reader");
        var reviewer = await CreateAsync(studio, "source-reviewer",
            TaskServerPrincipalKinds.Runner, [TaskServerScopes.ReviewsWrite], "source-reviewer");
        using var runClient = Client(factory, runs.Credential);
        using var readClient = Client(factory, reader.Credential);
        using var reviewClient = Client(factory, reviewer.Credential);
        var root = "/api/v1/source-facts/prj_scope";
        var sha = new string('a', 40);

        // SM-9: a runner reads source facts only of a repository of its bound projects.
        var unbound = await readClient.GetAsync($"{root}/diffs?base={sha}&head={new string('b', 40)}");
        Assert.Equal(HttpStatusCode.Forbidden, unbound.StatusCode);
        Assert.Contains("runner-project-not-bound", await unbound.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var missing = await studio.GetAsync($"{root}/diffs?base={sha}&head={new string('b', 40)}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("source-object-missing", await missing.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var demand = new SourceFactDemandRequest(SourceFactKinds.Diff, "scope-test", sha, new string('b', 40));
        Assert.Equal(HttpStatusCode.Forbidden, (await readClient.PostAsJsonAsync($"{root}/demands", demand)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await reviewClient.PostAsJsonAsync($"{root}/demands", demand)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await studio.PostAsJsonAsync($"{root}/demands", demand)).StatusCode);
        var read = new SourceReviewMaterialReadReport(sha, new string('b', 40), SourceReviewMaterialSources.Fallback, 12);
        Assert.Equal(HttpStatusCode.Forbidden, (await readClient.PostAsJsonAsync($"{root}/review-material/reads", read)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await reviewClient.PostAsJsonAsync($"{root}/review-material/reads", read)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readClient.PostAsJsonAsync($"{root}/producer/lease",
            new SourceProducerLeaseRequest("reader"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readClient.GetAsync($"{root}/demands")).StatusCode);

        var lease = await runClient.PostAsJsonAsync($"{root}/producer/lease", new SourceProducerLeaseRequest("producer:1"));
        Assert.Equal(HttpStatusCode.OK, lease.StatusCode);
        Assert.Single((await runClient.GetFromJsonAsync<SourceFactDemandDto[]>($"{root}/demands"))!);
        Assert.Equal(HttpStatusCode.OK,
            (await readClient.GetAsync("/api/v1/source-facts/review-material/timings")).StatusCode);
    }

    [Fact]
    public async Task Orchestrator_context_archive_routes_require_tasks_write()
    {
        var factory = scope.Server;
        using var studio = Client(factory, StudioToken);
        var reader = await CreateAsync(studio, "archive-reader",
            TaskServerPrincipalKinds.Runner, [TaskServerScopes.TasksRead], "archive-reader");
        using var readClient = Client(factory, reader.Credential);
        var body = new SetOrchestratorContextArchivedRequest("project:Missing", true);

        foreach (var path in new[]
                 {
                     "/api/v1/orchestrator-contexts/archive-state",
                     "/api/v1/studio/orchestrator/sessions/archive",
                 })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await readClient.PostAsJsonAsync(path, body)).StatusCode);
            // A write-scoped principal passes authorization and reaches the store.
            Assert.Equal(HttpStatusCode.NotFound, (await studio.PostAsJsonAsync(path, body)).StatusCode);
        }
    }
}
