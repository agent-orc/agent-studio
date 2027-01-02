extern alias Runner;

using AgentStudio.Secrets;
using AgentStudio.Benchmarks;
using AgentStudio.Bus;
using AgentStudio.Registry;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts.RunnerWire;
using System.Buffers.Text;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Projects;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AgentStudio.Tests;

public sealed class WorkloadIdentityEndpointTests : IDisposable
{
    private const string IssuePath = "/api/runner/workload-identity/token";
    private const string Issuer = "https://issuer.example/oidc";
    private const string DiscoveryPath = "/oidc/.well-known/openid-configuration";
    private const string JwksPath = "/oidc/jwks.json";
    private const string Project = "identity-fixture";
    private const string Card = "WI-101";
    private const string Audience = "urn:fixture:cloud";
    private const string Target = "cloud";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "workload-identity-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
    private string Workspace => Path.Combine(_root, "workspace");
    private string ProjectPath => Path.Combine(Workspace, "projects", Project);
    private string KeyFile => Path.Combine(_root, "private", "issuer.json");

    [Fact]
    public async Task Model_provider_mode_and_fresh_identity_are_bound_to_the_coding_lease()
    {
        SeedCard();
        using var factory = Factory(ssh: new()
        {
            [$"WorkloadIdentity:Targets:{Target}:Kind"] = "openai",
            [$"WorkloadIdentity:Targets:{Target}:Project"] = Project,
            [$"WorkloadIdentity:Targets:{Target}:Environment"] = "prod",
            [$"WorkloadIdentity:Targets:{Target}:AttemptAuthMode"] = "federated",
            [$"WorkloadIdentity:Targets:{Target}:IssuerId"] = "issuer-fixture",
            [$"WorkloadIdentity:Targets:{Target}:ServiceAccountId"] = "service-fixture",
            [$"WorkloadIdentity:Targets:{Target}:TokenEndpoint"] = "https://provider.test/token",
            [$"WorkloadIdentity:Targets:{Target}:ApiBaseUrl"] = "https://provider.test/v1"
        });
        using var client = Client(factory);
        var (runner, bearer) = Enroll(factory, "coding-host");
        var (_, foreignBearer) = Enroll(factory, "other-host");
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        var lease = leases.TryAcquire(new(Card, runner, runner, runner, 100, "remote", RequestedTtlSeconds: 60)).Lease!;
        var workload = new { kind = "task-run", taskKey = Card, lease.AttemptId, lease.LeaseId };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var config = await client.PostAsJsonAsync("/api/runner/workload-identity/provider/openai", new { workload });
        Assert.Equal(HttpStatusCode.OK, config.StatusCode);
        var metadata = await config.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("federated", metadata.GetProperty("mode").GetString());
        Assert.Equal(Target, metadata.GetProperty("target").GetString());
        Assert.Equal(Audience, metadata.GetProperty("audience").GetString());
        Assert.False(metadata.TryGetProperty("token", out _));
        using var fallback = await client.PostAsJsonAsync("/api/runner/workload-identity/provider/anthropic", new { workload });
        Assert.Equal("default", (await fallback.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mode").GetString());
        client.DefaultRequestHeaders.Authorization = null;
        var first = new JwtSecurityTokenHandler().ReadJwtToken(await Issue(client, bearer, workload));
        var second = new JwtSecurityTokenHandler().ReadJwtToken(await Issue(client, bearer, workload));
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal([Audience], second.Audiences);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(10).UtcDateTime, second.ValidTo);
        await ExpectRefusal(client, foreignBearer, workload, "workload-identity-denied");
        var released = leases.Release(new RunLeaseReleaseRequest(Card, lease.LeaseId, lease.FencingToken, runner));
        Assert.Equal("Released", released.Outcome);
        await ExpectRefusal(client, bearer, workload, "workload-lease-invalid");
    }

    [Fact]
    public async Task Hosted_app_only_resolves_its_own_environment_bindings_and_issuance_follows_placement()
    {
        var declarationsPath = Path.Combine(ProjectPath, "docs", "deployments", "environments");
        Directory.CreateDirectory(declarationsPath);
        using var factory = Factory(publicHost: "studio.example");
        using var client = Client(factory);
        var (host, bearer) = Enroll(factory, "app-host", [RunnerScopes.Deploy]);
        var (_, otherHost) = Enroll(factory, "other-host", [RunnerScopes.Deploy]);
        var environments = factory.Services.GetRequiredService<ProjectEnvironmentService>();
        var bindings = factory.Services.GetRequiredService<ProjectSecretBindings>();
        var provider = factory.Services.GetRequiredService<ISecretProvider>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var artifact = "registry.example/app@sha256:" + new string('a', 64);
        var statePath = Path.Combine(Workspace, "deployments", Project + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        var state = new ProjectEnvironmentService.State();
        void WriteDeclaration(string environment, string name, bool enabled)
            => File.WriteAllText(Path.Combine(declarationsPath, environment + ".json"), JsonSerializer.Serialize(new
            {
                id = environment, name = environment, kind = "other", targetHostId = host, address = "https://app.example",
                template = "container", destination = "edge", secretRefs = new[] { name }, runtimeIdentity = enabled
            }));
        WriteDeclaration("one", "FIRST_SECRET", true);
        WriteDeclaration("two", "SECOND_SECRET", true);
        WriteDeclaration("legacy", "OLD_SECRET", false);
        foreach (var declaration in environments.Declarations(Project)!)
        {
            state.Jobs.Add(new DeployJob(Guid.NewGuid().ToString("N"), Project, declaration.Id, host, artifact,
                "container", "edge", null, declaration.SecretRefs, declaration.ContainerPort, null, "queued", now,
                Hosting: declaration.Hosting, EnvironmentKind: declaration.Kind));
        }
        File.WriteAllText(statePath, JsonSerializer.Serialize(state, JsonSerializerOptions.Web));

        var firstValue = Guid.NewGuid().ToString("N");
        var scope = bindings.Scope(Project, "one");
        var reference = new SecretReference(scope, "FIRST_SECRET");
        await provider.PutAsync(scope, reference.Name, firstValue, SecretActor.Human("fixture-owner"));
        bindings.Bind(Project, "one", reference.Name, reference.ToString(), "fixture-owner", null);

        using var recipient = RSA.Create(2048);
        var issue = new HostedAppIdentityRequest(Project, "one", artifact,
            Convert.ToBase64String(recipient.ExportSubjectPublicKeyInfo()));
        using var beforePlacement = await PostApp(client, HostedAppIdentityProtocol.IssuePath, bearer, issue);
        Assert.Equal(HttpStatusCode.Forbidden, beforePlacement.StatusCode);

        var specs = environments.DesiredState(host).Environments;
        var first = Assert.Single(specs, spec => spec.EnvironmentId == "one");
        Assert.True(first.RuntimeIdentity);
        Assert.Empty(first.SecretRefs);
        Assert.Equal(["OLD_SECRET"], Assert.Single(specs, spec => spec.EnvironmentId == "legacy").SecretRefs);
        using var foreignIssue = await PostApp(client, HostedAppIdentityProtocol.IssuePath, otherHost, issue);
        Assert.Equal(HttpStatusCode.Forbidden, foreignIssue.StatusCode);
        using var legacyIssue = await PostApp(client, HostedAppIdentityProtocol.IssuePath, bearer, issue with { Environment = "legacy" });
        Assert.Equal(HttpStatusCode.Forbidden, legacyIssue.StatusCode);

        using var firstIssue = await PostApp(client, HostedAppIdentityProtocol.IssuePath, bearer, issue);
        Assert.Equal(HttpStatusCode.OK, firstIssue.StatusCode);
        Assert.True(firstIssue.Headers.CacheControl?.NoStore);
        var envelope = (await firstIssue.Content.ReadFromJsonAsync<HostedAppIdentityEnvelope>())!;
        var token = envelope.Open(recipient);
        Assert.False((await firstIssue.Content.ReadAsStringAsync()).Contains(token, StringComparison.Ordinal));
        using var wrongRecipient = RSA.Create(2048);
        Assert.ThrowsAny<CryptographicException>(() => envelope.Open(wrongRecipient));
        var jwks = await client.GetStringAsync(JwksPath);
        var jwt = Verify(token, jwks, "studio:app-secrets");
        Assert.Equal($"spiffe://studio.example/app/{IssuerProject(factory)}/one/app", jwt.Subject);
        Assert.Equal(_clock.GetUtcNow().AddHours(24).UtcDateTime, jwt.ValidTo);
        Assert.Equal(["studio:app-secrets"], jwt.Audiences);

        var read = new { name = reference.Name };
        using var resolved = await PostApp(client, HostedAppIdentityProtocol.ResolvePath, token, read);
        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        Assert.True(resolved.Headers.CacheControl?.NoStore);
        using var value = await resolved.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.True(firstValue == value!.RootElement.GetProperty("value").GetString());
        const string databaseAudience = "urn:fixture:database";
        factory.Services.GetRequiredService<IConfiguration>()[$"WorkloadIdentity:Apps:{IssuerProject(factory)}:two:Audience"] =
            databaseAudience;
        var secondScope = bindings.Scope(Project, "two");
        var secondReference = new SecretReference(secondScope, "SECOND_SECRET");
        await provider.PutAsync(secondScope, secondReference.Name, Guid.NewGuid().ToString("N"), SecretActor.Human("fixture-owner"));
        bindings.Bind(Project, "two", secondReference.Name, secondReference.ToString(), "fixture-owner", null);
        using var secondIssue = await PostApp(client, HostedAppIdentityProtocol.IssuePath, bearer, issue with { Environment = "two" });
        var secondToken = (await secondIssue.Content.ReadFromJsonAsync<HostedAppIdentityEnvelope>())!.Open(recipient);
        Assert.Equal([databaseAudience], Verify(secondToken, jwks, databaseAudience).Audiences);
        using var federatedRead = await PostApp(client, HostedAppIdentityProtocol.ResolvePath, secondToken, new { name = secondReference.Name });
        Assert.Equal(HttpStatusCode.OK, federatedRead.StatusCode);
        using var foreignRead = await PostApp(client, HostedAppIdentityProtocol.ResolvePath, secondToken, read);
        Assert.Equal(HttpStatusCode.Forbidden, foreignRead.StatusCode);
        using var runnerRead = await PostApp(client, HostedAppIdentityProtocol.ResolvePath, bearer, read);
        Assert.Equal(HttpStatusCode.Unauthorized, runnerRead.StatusCode);
        var tampered = token[..(token.LastIndexOf('.') + 1)] + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(256));
        using var tamperedRead = await PostApp(client, HostedAppIdentityProtocol.ResolvePath, tampered, read);
        Assert.Equal(HttpStatusCode.Unauthorized, tamperedRead.StatusCode);
        using var deployRead = await PostApp(client, SecretEndpoints.ResolvePath, bearer, new
        {
            reference = reference.ToString(), purpose = "deploy:one",
            workload = new { kind = "deploy-job", project = Project, first.JobId, first.LeaseToken }
        });
        Assert.Equal(HttpStatusCode.Forbidden, deployRead.StatusCode);

        Assert.True(environments.Report(Project, first.JobId!, new(first.LeaseToken!, true, "health-ok")));
        _clock.Advance(TimeSpan.FromHours(12));
        using var runnerClient = Client(factory);
        runnerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        var renewedToken = await new Runner::AgentRunner.RunTargets.RunTargetClient(runnerClient, host)
            .IssueAsync(Project, "one", artifact, CancellationToken.None);
        Assert.NotNull(renewedToken);
        _clock.Advance(TimeSpan.FromHours(12));
        using var expired = await PostApp(client, HostedAppIdentityProtocol.ResolvePath, token, read);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        using var stillCurrent = await PostApp(client, HostedAppIdentityProtocol.ResolvePath, renewedToken, read);
        Assert.Equal(HttpStatusCode.OK, stillCurrent.StatusCode);

        WriteDeclaration("one", "FIRST_SECRET", false);
        using var removed = await PostApp(client, HostedAppIdentityProtocol.ResolvePath, renewedToken, read);
        Assert.Equal(HttpStatusCode.Unauthorized, removed.StatusCode);
        using var removedIssue = await PostApp(client, HostedAppIdentityProtocol.IssuePath, bearer, issue);
        Assert.Equal(HttpStatusCode.Forbidden, removedIssue.StatusCode);
        Assert.DoesNotContain(factory.Services.GetRequiredService<ControlPlaneAuditLog>().Read(1, 100),
            entry => entry.Raw.Contains(token, StringComparison.Ordinal) || entry.Raw.Contains(firstValue, StringComparison.Ordinal));
        var secretAudit = JsonSerializer.Serialize(factory.Services.GetRequiredService<SecretAuditLog>().Read(null, 100));
        Assert.False(secretAudit.Contains(token, StringComparison.Ordinal) || secretAudit.Contains(firstValue, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Benchmark_deploys_resolve_the_same_run_usage_reader_without_manual_bindings()
    {
        var id = Guid.NewGuid();
        var name = $"bench-{id:N}";
        var path = Path.Combine(Workspace, "projects", name);
        var declarationsPath = Path.Combine(path, "docs", "deployments", "environments");
        Directory.CreateDirectory(declarationsPath);
        GitServiceTestBuilder.RunFixtureGit(path, "init", "-b", "main");
        var usageLog = new UsageReaderLog();
        using var factory = Factory(publicHost: "studio.example", extra: new()
        {
            ["WatchPaths:0:Name"] = name, ["WatchPaths:0:Path"] = path,
            ["WatchPaths:0:RootPath"] = path, ["WatchPaths:0:RepositoryPath"] = path,
        }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<ILogger<BenchUsageReader>>(usageLog)));
        using var client = Client(factory);
        var services = factory.Services;
        var registry = services.GetRequiredService<ProjectRegistry>();
        var project = registry.EnsureProjectForStorage(path, name, DefaultWorkspace.Id, _clock);
        var security = services.GetRequiredService<AccessSecurityStore>();
        var enrolled = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest("bench-host", [RunnerScopes.Deploy], null, null, [project.Id])).Code);
        var host = enrolled.Runner.Id;
        const string sponsor = "fixture-sponsor";
        var now = _clock.GetUtcNow();
        var run = new BenchRun(id, new("kit", "main", "v1", new string('a', 64)), "commit", "static-web",
            new("pilot", "team", new Dictionary<string, BenchMemberSettings>()), 1000, 6, name,
            BenchRunStates.Running, now, now, ProjectId: project.Id, Phases: BenchPhasePolicy.Create(), BaseDomain: "example.com")
        { UsageReaderSponsorId = sponsor, StudioHostname = "studio.example" };
        var store = services.GetRequiredService<BenchRunStore>();
        store.Write(run with { State = BenchRunStates.Created, StartedAt = null });
        var usage = services.GetRequiredService<BenchUsageReader>();
        await usage.IssueAsync(run, default);
        store.Write(run);
        var issued = Assert.Single(security.ListUsageReaderTokens());
        Assert.Equal(now.AddHours(6).AddDays(7).UtcDateTime, issued.ExpiresAt);
        Assert.Equal(sponsor, issued.CreatedBy);

        void Declare(string environment, string kind, string domain, bool secret, bool identity)
        {
            File.WriteAllText(Path.Combine(declarationsPath, environment + ".json"), JsonSerializer.Serialize(new
            {
                id = environment, name = environment, kind, targetHostId = host, address = "https://" + domain,
                template = "container", destination = "edge", healthUrl = "https://" + domain + "/health", domains = new[] { domain },
                secretRefs = secret ? new[] { BenchUsageReader.SecretName } : Array.Empty<string>(), runtimeIdentity = identity,
            }));
        }
        var stageDomain = name + ".example.com";
        var versionDomain = name + "-v1.example.com";
        Declare("team-stage", "stage", stageDomain, true, true);
        Declare("team-version", "other", versionDomain, true, false);
        Declare("unrelated", "other", "other.example.com", true, true);
        Declare("no-secret", "other", name + "-v2.example.com", false, true);
        services.GetRequiredService<ProjectSettingsService>().SetRunTargetDomainSuffixes(name,
            [stageDomain, versionDomain, "other.example.com", name + "-v2.example.com"]);
        var environments = services.GetRequiredService<ProjectEnvironmentService>();
        var artifact = "registry.example/app@sha256:" + new string('a', 64);
        var state = new ProjectEnvironmentService.State();
        foreach (var declaration in environments.Declarations(name)!)
            state.Jobs.Add(new DeployJob(Guid.NewGuid().ToString("N"), name, declaration.Id, host, artifact,
                "container", "edge", null, declaration.SecretRefs, declaration.ContainerPort, null, "queued", now.UtcDateTime,
                Hosting: declaration.Hosting, EnvironmentKind: declaration.Kind));
        var stateDirectory = Directory.CreateDirectory(Path.Combine(Workspace, "deployments"));
        File.WriteAllText(Path.Combine(stateDirectory.FullName, name + ".json"), JsonSerializer.Serialize(state, JsonSerializerOptions.Web));

        using var hostClient = Client(factory);
        hostClient.DefaultRequestHeaders.Authorization = new("Bearer", enrolled.Secret);
        var desired = await hostClient.GetFromJsonAsync<RunTargetDesiredState>($"/api/deploy/run-targets/{host}/desired-state");
        Assert.NotNull(desired);
        var stage = Assert.Single(desired.Environments, spec => spec.EnvironmentId == "team-stage");
        var version = Assert.Single(desired.Environments, spec => spec.EnvironmentId == "team-version");
        Assert.NotNull(stage.JobId);
        Assert.NotNull(version.JobId);
        var bindings = services.GetRequiredService<ProjectSecretBindings>();
        var stageBinding = Assert.Single(bindings.List(project.Id, stage.EnvironmentId));
        var versionBinding = Assert.Single(bindings.List(project.Id, version.EnvironmentId));
        Assert.Equal(sponsor, stageBinding.ApprovedBy);
        Assert.Equal(sponsor, versionBinding.ApprovedBy);
        Assert.Equal($"secret://{project.Id}/team-version/{BenchUsageReader.SecretName}", versionBinding.Reference);
        Assert.Empty(bindings.List(project.Id, "unrelated"));
        Assert.Empty(bindings.List(project.Id, "no-secret"));

        // The leased deploy job and runtime-identity app resolve through the existing secret endpoints.
        using var deployRead = await PostApp(client, SecretEndpoints.ResolvePath, enrolled.Secret, new
        {
            reference = versionBinding.Reference, purpose = "deploy:version",
            workload = new { kind = "deploy-job", project = name, version.JobId, version.LeaseToken }
        });
        Assert.Equal(HttpStatusCode.OK, deployRead.StatusCode);
        var secret = (await deployRead.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("value").GetString()!;
        using var recipient = RSA.Create(2048);
        using var appIssue = await PostApp(client, HostedAppIdentityProtocol.IssuePath, enrolled.Secret,
            new HostedAppIdentityRequest(name, stage.EnvironmentId, artifact, Convert.ToBase64String(recipient.ExportSubjectPublicKeyInfo())));
        Assert.Equal(HttpStatusCode.OK, appIssue.StatusCode);
        var appToken = (await appIssue.Content.ReadFromJsonAsync<HostedAppIdentityEnvelope>())!.Open(recipient);
        using var appRead = await PostApp(client, HostedAppIdentityProtocol.ResolvePath, appToken, new { name = BenchUsageReader.SecretName });
        Assert.Equal(HttpStatusCode.OK, appRead.StatusCode);
        Assert.True(secret == (await appRead.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("value").GetString());
        Assert.True(environments.Report(name, stage.JobId!, new(stage.LeaseToken!, true, "health-ok")));
        Assert.True(environments.Report(name, version.JobId!, new(version.LeaseToken!, true, "health-ok")));

        await services.GetRequiredService<AgentMessageBusStore>().AppendAsync(Workspace, new AgentMessage
        {
            Id = Guid.NewGuid().ToString("N"), CreatedAt = project.CreatedAt.AddSeconds(1), ParticipantId = "agent:codex", Role = "actor",
            Kind = "token-usage", Project = name, JobId = "fixture", Topic = "token",
            Tokens = new AgentMessageTokens(Input: 100, Output: 20, Model: "gpt-5.6-sol"),
        });
        services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        using var app = Client(factory);
        app.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        var url = $"/api/projects/{project.Id}/token-usage/by-phase";
        using var read = await app.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var row = Assert.Single((await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("rows").EnumerateArray());
        Assert.Equal(100, row.GetProperty("inputTokens").GetInt64());
        var other = registry.EnsureProjectForStorage(Directory.CreateDirectory(Path.Combine(Workspace, "other")).FullName,
            "other-project", DefaultWorkspace.Id, _clock);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.GetAsync($"/api/projects/{other.Id}/token-usage/by-phase")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.GetAsync($"/api/projects/{project.Id}/token-usage/summary")).StatusCode);
        Assert.Single(security.ListUsageReaderTokens());
        var source = new SecretReference(SecretScope.Workspace, SecretAccessPolicy.BenchUsageReaderPrefix + id.ToString("N"));
        await Assert.ThrowsAsync<SecretAccessDeniedException>(() => services.GetRequiredService<ISecretProvider>().GetForWorkloadAsync(
            source, new SecretWorkload(SecretWorkload.DeployJob, host, project.Id, stage.EnvironmentId, [source.Name]), "deploy:stage"));
        Assert.DoesNotContain(secret, File.ReadAllText(Path.Combine(store.RunDirectory(id), "run.json")));
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(desired));
        foreach (var phase in run.Phases!)
        {
            var instructions = BenchPhaseEffects.DeploymentInstructions(run, phase);
            Assert.Contains("STUDIO_USAGE_TOKEN", instructions);
            Assert.Contains("STUDIO_USAGE_URL", instructions);
            Assert.Contains("https://studio.example" + url, instructions);
            Assert.DoesNotContain(secret, instructions);
        }
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(services.GetRequiredService<SecretAuditLog>().Read(null, 100)));
        Assert.DoesNotContain(services.GetRequiredService<ControlPlaneAuditLog>().Read(1, 100), entry => entry.Raw.Contains(secret, StringComparison.Ordinal));
        Assert.Contains(usageLog.Messages, message => message.Contains("Issued benchmark usage reader", StringComparison.Ordinal));
        Assert.Equal(2, usageLog.Messages.Count(message => message.Contains("Bound benchmark usage reader", StringComparison.Ordinal)));
        Assert.All(usageLog.Messages, message => Assert.False(message.Contains(secret, StringComparison.Ordinal)));

        store.Write(run with { State = BenchRunStates.Finished });
        await services.GetRequiredService<BenchRunService>().SweepAsync(default);
        Assert.Equal(HttpStatusCode.OK, (await app.GetAsync(url)).StatusCode);
        _clock.Advance(TimeSpan.FromHours(6).Add(TimeSpan.FromDays(7)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task Interrupted_benchmark_setup_revokes_the_token_even_before_the_value_is_stored()
    {
        using var factory = Factory();
        var services = factory.Services;
        var id = Guid.NewGuid();
        var now = _clock.GetUtcNow();
        var run = new BenchRun(id, new("kit", "main", "v1", new string('a', 64)), "commit", "static-web",
            new("pilot", "team", new Dictionary<string, BenchMemberSettings>()), 1000, 6, $"bench-{id:N}",
            BenchRunStates.Created, now, ProjectId: "fixture-project") { UsageReaderSponsorId = "fixture-sponsor" };
        var store = services.GetRequiredService<BenchRunStore>();
        store.Write(run);
        var security = services.GetRequiredService<AccessSecurityStore>();
        var (_, secret) = security.CreateUsageReaderToken(run.ProjectId!, run.ProjectName, now.AddDays(7).UtcDateTime, run.UsageReaderSponsorId, id);
        Assert.NotNull(security.AuthenticateUsageReader(secret));
        await services.GetRequiredService<BenchRunService>().SweepAsync(default);
        Assert.Equal(BenchRunStates.Failed, store.Read(id)!.State);
        Assert.Equal("bench-setup-interrupted", store.Read(id)!.Failure);
        Assert.Null(security.AuthenticateUsageReader(secret));
        Assert.NotNull(Assert.Single(security.ListUsageReaderTokens()).RevokedAt);
        Assert.Throws<SecurityOperationException>(() => security.CreateUsageReaderToken(run.ProjectId!, run.ProjectName,
            now.AddDays(7).UtcDateTime, run.UsageReaderSponsorId, id));
        Assert.DoesNotContain(secret, File.ReadAllText(Path.Combine(store.RunDirectory(id), "run.json")));
    }

    private sealed class UsageReaderLog : ILogger<BenchUsageReader>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private static async Task<HttpResponseMessage> PostApp(HttpClient client, string path, string bearer, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Host_certificate_can_authenticate_to_the_workload_issuer_and_is_revoked_with_its_runner()
    {
        using var factory = Factory(publicHost: "studio.example");
        using var client = Client(factory);
        var (runner, bearer) = Enroll(factory, "coding-host");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/runner/host-certificate")
        {
            Content = JsonContent.Create(new { signingRequest = csr }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var issued = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        using var json = await issued.Content.ReadFromJsonAsync<JsonDocument>();
        using var leaf = X509Certificate2.CreateFromPem(json!.RootElement.GetProperty("certificate").GetString()!);
        Assert.Contains($"spiffe://studio.example/host/{runner}", leaf.Extensions["2.5.29.17"]!.Format(false));
        Assert.False(leaf.HasPrivateKey);

        using var authenticated = new HttpClient(factory.Server.CreateHandler(context =>
            context.Connection.ClientCertificate = leaf)) { BaseAddress = client.BaseAddress };
        using var identity = await authenticated.GetAsync("/api/auth/runner");
        identity.EnsureSuccessStatusCode();
        using var result = await identity.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(runner, result!.RootElement.GetProperty("id").GetString());

        var workload = new { target = Target, audience = Audience, workload = new { kind = "host" } };
        using var accepted = await authenticated.PostAsJsonAsync(IssuePath, workload);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        Assert.Equal("certificate", security.ListRunners().Single().AuthenticationMode);
        security.RevokeRunner(runner);
        using var revoked = await authenticated.PostAsJsonAsync(IssuePath, workload);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task Coding_lease_issues_verifiable_identity_and_each_refusal_is_audited()
    {
        SeedCard();
        using var factory = Factory(publicHost: "studio.example");
        using var client = Client(factory);
        var (runner, bearer) = Enroll(factory, "coding-host");
        var (_, foreignBearer) = Enroll(factory, "other-host");
        var lease = factory.Services.GetRequiredService<RunLeaseService>().TryAcquire(
            new(Card, runner, runner, runner, 100, "remote", RequestedTtlSeconds: 60)).Lease!;
        Assert.NotNull(lease);
        var workload = new { kind = "task-run", taskKey = Card, lease.AttemptId, lease.LeaseId };

        var token = await Issue(client, bearer, workload);
        var project = IssuerProject(factory);
        var subject = $"spiffe://studio.example/run/{project}/{Card}/{lease.AttemptId}";
        var jwt = Verify(token, await client.GetStringAsync(JwksPath));
        Assert.Equal(subject, jwt.Subject);
        Assert.Equal([Audience], jwt.Audiences);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(10).UtcDateTime, jwt.ValidTo);
        Assert.Equal(project, Claim(jwt, "studio_project"));
        Assert.Equal(Card, Claim(jwt, "studio_card"));
        Assert.Equal(lease.AttemptId, Claim(jwt, "studio_run"));
        Assert.NotEmpty(jwt.Id);
        var second = await Issue(client, bearer, workload);
        Assert.NotEqual(jwt.Id, new JwtSecurityTokenHandler().ReadJwtToken(second).Id);

        await ExpectRefusal(client, foreignBearer, workload, "workload-identity-denied");
        await ExpectRefusal(client, bearer, workload with { AttemptId = "different-attempt" }, "workload-lease-invalid");
        await ExpectRefusal(client, bearer, workload, "audience-denied", audience: token);
        await ExpectRefusal(client, bearer, workload, "audience-denied", target: "other");
        await ExpectRefusal(client, null, workload, "runner-authentication-required", HttpStatusCode.Unauthorized);
        _clock.SetUtcNow(new DateTimeOffset(lease.ExpiresAt));
        await ExpectRefusal(client, bearer, workload, "workload-lease-invalid");

        var audit = factory.Services.GetRequiredService<ControlPlaneAuditLog>();
        var entries = audit.Read(1, 100).Where(entry => entry.Operation == "workload-identity-issue").ToArray();
        Assert.Equal(8, entries.Length);
        Assert.Equal(["issued", "issued", "refused", "refused", "refused", "refused", "refused", "refused"],
            entries.Select(entry => entry.Outcome));
        Assert.Equal(subject, entries[0].Target);
        Assert.True(audit.VerifyChain().Ok);
        var details = entries[0].Details!.Value;
        Assert.Equal(Audience, details.GetProperty("audience").GetString());
        Assert.Equal(lease.LeaseId, details.GetProperty("leaseId").GetString());
        Assert.Equal(new DateTimeOffset(jwt.ValidTo), details.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal(jwt.Header.Kid, details.GetProperty("keyId").GetString());
        Assert.True(entries.All(entry => !entry.Raw.Contains(token, StringComparison.Ordinal)
            && !entry.Raw.Contains(second, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Review_attempt_requires_its_own_live_lease()
    {
        SeedCard();
        using var factory = Factory();
        using var client = Client(factory);
        var (runner, bearer) = Enroll(factory, "review-host");
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var run = authority.AcquireRun(Card, Project, null, runner, runner, 60, "coding").RunAttempt!;
        var sha = new string('a', 40);
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "completed"),
            Outcome = "done",
            ResultSha = sha
        });
        var review = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            Card, Project, sha, run.AttemptId, "req", "policy", [], "review")).ReviewAttempt!;
        var claimed = authority.ClaimReview(review.AttemptId, runner, runner, 60, "claimed").ReviewAttempt!;
        var workload = new { kind = "review-attempt", taskKey = Card, claimed.AttemptId, claimed.Lease!.LeaseId };
        var jwt = Verify(await Issue(client, bearer, workload), await client.GetStringAsync(JwksPath));
        Assert.Equal($"spiffe://inst-fixture.agent-studio.internal/run/{IssuerProject(factory)}/{Card}/{review.AttemptId}", jwt.Subject);
        Assert.Equal(review.AttemptId, Claim(jwt, "studio_run"));
        await ExpectRefusal(client, bearer, workload with { LeaseId = run.Lease!.LeaseId }, "workload-lease-invalid");
        _clock.SetUtcNow(new DateTimeOffset(claimed.Lease!.ExpiresAt));
        await ExpectRefusal(client, bearer, workload, "workload-lease-invalid");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Production_needs_a_matching_persisted_approval_and_deploy_host(bool federated)
    {
        const string prefix = "WorkloadIdentity:Targets:" + Target + ":";
        var config = federated ? new Dictionary<string, string?>
        {
            [prefix + "CredentialMode"] = "federated",
            [prefix + "Kind"] = "kubernetes",
            [prefix + "Project"] = Project,
            [prefix + "Environment"] = "prod",
            [prefix + "ClusterUrl"] = "https://cluster.test",
            [prefix + "Namespace"] = "apps",
            [prefix + "Deployment"] = "workload",
            [prefix + "Container"] = "web",
            [prefix + "DeployAudience"] = Audience,
            [prefix + "Audiences:1"] = "urn:fixture:alternate",
            ["WorkloadIdentity:Targets:other:Audiences:1"] = Audience
        } : null;
        using var factory = Factory(extra: config);
        using var client = Client(factory);
        var (host, bearer) = Enroll(factory, "deploy-host", [RunnerScopes.Deploy]);
        var (_, other) = Enroll(factory, "different-host", [RunnerScopes.Deploy]);
        var now = _clock.GetUtcNow().UtcDateTime;
        var job = new DeployJob("job-fixture", Project, "prod", host, "artifact", "container", "fixture", null,
            [], 0, null, "claimed", now, now, Guid.NewGuid().ToString("N"), Claims: 1, EnvironmentKind: "production")
        {
            FederationTarget = federated ? DeployFederationSettings.Read(factory.Services
                .GetRequiredService<IConfiguration>().GetSection(prefix.TrimEnd(':'))) : null
        };
        var directory = Directory.CreateDirectory(Path.Combine(Workspace, "deployments"));
        File.WriteAllText(Path.Combine(directory.FullName, $"{Project}.json"),
            JsonSerializer.Serialize(new { jobs = new[] { job } }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var workload = new { kind = "deploy-job", project = Project, jobId = job.Id, job.LeaseToken };

        await ExpectRefusal(client, bearer, workload, "production-approval-required");
        var deploy = factory.Services.GetRequiredService<DeployStore>();
        var approval = new DeploymentRecord
        {
            Id = "deploy-fixture", JobId = job.Id, EnvironmentId = job.EnvironmentId, ReleaseId = "release-fixture",
            State = DeploymentStates.Queued, Trigger = DeploymentTriggers.Deploy, DeployStep = DeployStepNames.PublishStatic,
            RequestedBy = "human:fixture-owner", ApprovedBy = "human:fixture-owner", ApprovedAtUtc = now,
            IncidentCardId = Card
        };
        deploy.SaveDeployments(Project, [approval with { JobId = "other-job" }]);
        await ExpectRefusal(client, bearer, workload, "production-approval-required");
        deploy.SaveDeployments(Project, [approval]);
        await ExpectRefusal(client, other, workload, "workload-identity-denied");
        if (federated)
        {
            await ExpectRefusal(client, bearer, workload, "target-workload-mismatch", audience: "urn:fixture:alternate");
            await ExpectRefusal(client, bearer, workload, "target-workload-mismatch", target: "other");
            await ExpectRefusal(client, bearer, new { kind = "host" }, "target-workload-mismatch");
        }
        var token = await Issue(client, bearer, workload);
        var jwt = Verify(token, await client.GetStringAsync(JwksPath));
        Assert.Equal($"spiffe://inst-fixture.agent-studio.internal/deploy/{Project}/prod", jwt.Subject);
        Assert.Equal("prod", Claim(jwt, "studio_environment"));
        Assert.Equal(approval.ReleaseId, Claim(jwt, "studio_release"));
        Assert.Equal(Card, Claim(jwt, "studio_card"));
        Assert.Equal(job.Id, Claim(jwt, "studio_run"));
        Assert.Equal(approval.ApprovedBy, Claim(jwt, "studio_approval"));
        var audit = factory.Services.GetRequiredService<ControlPlaneAuditLog>();
        var issued = Assert.Single(audit.Read(1, 100), entry =>
            entry.Operation == "workload-identity-issue" && entry.Outcome == "issued");
        Assert.Equal(job.Id, issued.Details!.Value.GetProperty("jobId").GetString());
        Assert.True(!issued.Raw.Contains(job.LeaseToken!, StringComparison.Ordinal));
        _clock.Advance(ProjectEnvironmentService.LeaseDuration);
        await ExpectRefusal(client, bearer, workload, "workload-lease-invalid");
    }

    [Fact]
    public async Task Deploy_ssh_certificate_refuses_unauthenticated_and_foreign_leases()
    {
        using var factory = Factory();
        using var client = Client(factory);
        var (host, bearer) = Enroll(factory, "deploy-host", [RunnerScopes.Deploy]);
        var (_, other) = Enroll(factory, "different-host", [RunnerScopes.Deploy]);
        var now = _clock.GetUtcNow().UtcDateTime;
        var job = new DeployJob("ssh-job", Project, "prod", host, "artifact", "ssh-v2", "fixture", null,
            [], 0, null, "claimed", now, now, Guid.NewGuid().ToString("N"), EnvironmentKind: "production");
        var directory = Directory.CreateDirectory(Path.Combine(Workspace, "deployments"));
        File.WriteAllText(Path.Combine(directory.FullName, $"{Project}.json"),
            JsonSerializer.Serialize(new { jobs = new[] { job } }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        foreach (var (credential, status, code) in new[]
        {
            ((string?)null, HttpStatusCode.Unauthorized, "runner-authentication-required"),
            (other, HttpStatusCode.Forbidden, "workload-identity-denied"),
            (bearer, HttpStatusCode.Forbidden, "production-approval-required")
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/runner/workload-identity/ssh-certificate")
            {
                Content = JsonContent.Create(new { project = Project, jobId = job.Id, job.LeaseToken, publicKey = "fixture" })
            };
            if (credential is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            using var response = await client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            using var body = await response.Content.ReadFromJsonAsync<JsonDocument>();
            Assert.Equal(code, body!.RootElement.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task Deploy_ssh_certificate_uses_the_configured_login_and_audits_the_signature()
    {
        var ca = Path.Combine(_root, "ssh-ca");
        var userKey = Path.Combine(_root, "job-key");
        var hostKey = Path.Combine(_root, "host-key");
        var tokenFile = Path.Combine(_root, "operations-token");
        Directory.CreateDirectory(_root);
        foreach (var path in new[] { ca, userKey, hostKey })
        {
            var result = await Runner::AgentRunner.ProcessRunner.RunAsync(
                "ssh-keygen", ["-q", "-t", "ed25519", "-N", "", "-f", path]);
            Assert.Equal(0, result.ExitCode);
        }
        File.WriteAllText(tokenFile, Guid.NewGuid().ToString("N"));
        using var factory = Factory(ssh: new Dictionary<string, string?>
        {
            ["HostCertificates:CaPrivateKeyFile"] = ca,
            ["HostCertificates:StateDirectory"] = Path.Combine(_root, "ssh-state"),
            ["Operations:ServiceTokenFile"] = tokenFile,
            ["Operations:Url"] = "https://operations.example.test",
            ["DeploySsh:Targets:deploy-host:CredentialMode"] = "certificate",
            ["DeploySsh:Targets:deploy-host:Login"] = "deploy-fixture",
            ["DeploySsh:Targets:deploy-host:HostPublicKey"] = File.ReadAllText(hostKey + ".pub"),
        });
        using var client = Client(factory);
        var (_, bearer) = Enroll(factory, "deploy-host", [RunnerScopes.Deploy]);
        var now = _clock.GetUtcNow().UtcDateTime;
        var job = new DeployJob("ssh-job", Project, "stage", "deploy-host", "artifact", "ssh-v2", "fixture", null,
            [], 0, null, "claimed", now, now, Guid.NewGuid().ToString("N"), EnvironmentKind: "stage")
        {
            SshCredentialMode = "certificate",
            SshSteps = [new ProjectDeployStep("container", "app", "deploy-host", null, null, null, [], ["staging"])],
        };
        var directory = Directory.CreateDirectory(Path.Combine(Workspace, "deployments"));
        File.WriteAllText(Path.Combine(directory.FullName, $"{Project}.json"),
            JsonSerializer.Serialize(new { jobs = new[] { job } }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        var request = new SshDeployCertificateRequest(Project, job.Id, job.LeaseToken, File.ReadAllText(userKey + ".pub"));
        using var response = await client.PostAsJsonAsync(SshDeployCredentials.IssuePath, request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var issued = (await response.Content.ReadFromJsonAsync<SshDeployCertificate>())!;
        Assert.Equal("deploy-fixture", issued.Login);
        Assert.Equal("deploy-host", issued.Address);
        Assert.StartsWith($"deploy:{job.Id}:", issued.KeyId);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(5), issued.ExpiresAt);
        Assert.True(issued.TrustHostCertificate);
        Assert.StartsWith("ssh-ed25519 ", issued.HostTrustKey);

        var audit = factory.Services.GetRequiredService<ControlPlaneAuditLog>();
        var entry = Assert.Single(audit.Read(1, 100), item => item.Operation == "deploy-ssh-certificate-issue");
        Assert.Equal("issued", entry.Outcome);
        var details = entry.Details!.Value;
        Assert.Equal(job.Id, details.GetProperty("jobId").GetString());
        Assert.Equal(issued.Login, details.GetProperty("principal").GetString());
        Assert.Equal(issued.KeyId, details.GetProperty("keyId").GetString());
        Assert.Equal(issued.ExpiresAt, details.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.True(audit.VerifyChain().Ok);
        Assert.False(entry.Raw.Contains(issued.Certificate.Trim(), StringComparison.Ordinal));
        Assert.False(entry.Raw.Contains(job.LeaseToken!, StringComparison.Ordinal));

        _clock.Advance(ProjectEnvironmentService.LeaseDuration);
        using var expired = await client.PostAsJsonAsync(SshDeployCredentials.IssuePath, request);
        Assert.Equal(HttpStatusCode.Forbidden, expired.StatusCode);
        using var error = await expired.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal("workload-lease-invalid", error!.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Discovery_rotation_and_restart_publish_public_keys_only()
    {
        string bearer;
        string host;
        string firstKey;
        string subject;
        using (var factory = Factory(installationId: null))
        using (var client = Client(factory))
        {
            (host, bearer) = Enroll(factory, "enrolled-host");
            using var discovery = await client.GetFromJsonAsync<JsonDocument>(DiscoveryPath);
            Assert.Equal(Issuer, discovery!.RootElement.GetProperty("issuer").GetString());
            Assert.Equal(Issuer + "/jwks.json", discovery.RootElement.GetProperty("jwks_uri").GetString());
            firstKey = Assert.Single(Keys(await client.GetStringAsync(JwksPath)));
            var first = Verify(await Issue(client, bearer, new { kind = "host" }), await client.GetStringAsync(JwksPath));
            subject = first.Subject;
            Assert.StartsWith("spiffe://inst-", subject);
            Assert.EndsWith($".agent-studio.internal/host/{host}", subject);
            Assert.Equal(firstKey, first.Header.Kid);
        }

        Assert.True(File.Exists(KeyFile));
        Assert.Empty(Directory.GetFiles(Workspace, Path.GetFileName(KeyFile), SearchOption.AllDirectories));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(KeyFile));

        _clock.Advance(TimeSpan.FromDays(89));
        using var restarted = Factory(installationId: null);
        using var restartedClient = Client(restarted);
        var both = await restartedClient.GetStringAsync(JwksPath);
        var next = Assert.Single(Keys(both), kid => kid != firstKey);
        Assert.Contains(firstKey, Keys(both));

        _clock.Advance(TimeSpan.FromDays(1) - TimeSpan.FromSeconds(1));
        var oldToken = await Issue(restartedClient, bearer, new { kind = "host" });
        var old = Verify(oldToken, both);
        Assert.Equal(firstKey, old.Header.Kid);
        Assert.Equal(subject, old.Subject);
        _clock.Advance(TimeSpan.FromSeconds(1));
        var rotated = await Issue(restartedClient, bearer, new { kind = "host" });
        var duringOverlap = await restartedClient.GetStringAsync(JwksPath);
        Assert.Equal(next, Verify(rotated, duringOverlap).Header.Kid);
        Assert.Equal(firstKey, Verify(oldToken, duringOverlap).Header.Kid);

        _clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        Assert.Equal(next, Assert.Single(Keys(await restartedClient.GetStringAsync(JwksPath))));

        // If Studio misses the staging window, the overdue rotation still waits a day.
        _clock.Advance(TimeSpan.FromDays(91));
        var afterDowntime = await Issue(restartedClient, bearer, new { kind = "host" });
        var overdueKeys = await restartedClient.GetStringAsync(JwksPath);
        Assert.Equal(2, Keys(overdueKeys).Length);
        Assert.Equal(next, Verify(afterDowntime, overdueKeys).Header.Kid);
    }

    [Fact]
    public async Task Static_export_matches_discovery_and_jwks_on_rotation_and_restart()
    {
        var publishRoot = Path.Combine(_root, "public");
        using var factory = Factory(publicationDirectory: publishRoot);
        using var client = Client(factory);
        var (_, bearer) = Enroll(factory, "enrolled-host");
        var first = Assert.Single(Keys(await client.GetStringAsync(JwksPath)));
        var discoveryFile = Path.Combine(publishRoot, DiscoveryPath.TrimStart('/'));
        var jwksFile = Path.Combine(publishRoot, JwksPath.TrimStart('/'));
        Assert.Equal(await client.GetStringAsync(DiscoveryPath), File.ReadAllText(discoveryFile));
        Assert.Equal(first, Assert.Single(Keys(File.ReadAllText(jwksFile))));

        _clock.Advance(TimeSpan.FromDays(89));
        File.Delete(jwksFile);
        Directory.CreateDirectory(jwksFile);
        using var unavailable = await client.GetAsync(JwksPath);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);

        _clock.Advance(TimeSpan.FromDays(5));
        Directory.Delete(jwksFile);
        using var restarted = Factory(publicationDirectory: publishRoot);
        using var restartedClient = Client(restarted);
        var staged = Keys(await restartedClient.GetStringAsync(JwksPath));
        var next = Assert.Single(staged, kid => kid != first);
        Assert.Equal(staged, Keys(File.ReadAllText(jwksFile)));
        var signer = restarted.Services.GetRequiredService<FileWorkloadSigner>();
        Assert.Equal(next, Assert.Single(signer.PendingInlineRefreshes()));
        var rotation = ActivatorUtilities.CreateInstance<WorkloadKeyRotation>(restarted.Services);
        rotation.PublishInlineRefreshNotices();
        rotation.PublishInlineRefreshNotices();
        Assert.Empty(signer.PendingInlineRefreshes());
        using var activityHost = Factory(local: true);
        using var activityClient = Client(activityHost);
        using var feed = await activityClient.GetFromJsonAsync<JsonDocument>("/api/runner/orchestrator-feed");
        var warning = Assert.Single(feed!.RootElement.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("topic").GetString() == WorkloadKeyRotation.InlineRefreshTopic);
        Assert.Equal("alert", warning.GetProperty("kind").GetString());
        Assert.Contains("upload it to targets configured with inline keys", warning.GetProperty("summary").GetString());
        Assert.Contains(next, warning.GetProperty("reasoning").GetString());
        Assert.Equal(first, new JwtSecurityTokenHandler().ReadJwtToken(
            await Issue(restartedClient, bearer, new { kind = "host" })).Header.Kid);

        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(next, new JwtSecurityTokenHandler().ReadJwtToken(
            await Issue(restartedClient, bearer, new { kind = "host" })).Header.Kid);
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(next, Assert.Single(Keys(await restartedClient.GetStringAsync(JwksPath))));
        Assert.Equal(next, Assert.Single(Keys(File.ReadAllText(jwksFile))));
    }

    [Fact]
    public async Task Setup_route_exports_exact_project_environment_binding_and_inline_keys()
    {
        SeedCard();
        using var remote = new ProbeTarget();
        using var factory = Factory(publicHost: "studio.example", probe: remote, local: true, extra: new()
        {
            ["WorkloadIdentity:Targets:stored:Project"] = Project,
            ["WorkloadIdentity:Targets:stored:Environment"] = "stage",
            ["WorkloadIdentity:Targets:stored:Kind"] = "aws",
            ["WorkloadIdentity:Targets:stored:Audiences:0"] = Audience
        });
        using var client = Client(factory);
        _ = Enroll(factory, "fixture-host");
        var project = IssuerProject(factory);
        using var response = await client.GetAsync($"/api/projects/{project}/workload-identity/targets");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var row = Assert.Single(body.RootElement.EnumerateArray(), entry =>
            entry.GetProperty("id").GetString() == Target && entry.GetProperty("audience").GetString() == Audience);
        Assert.Equal(Issuer, row.GetProperty("issuer").GetString());
        Assert.Equal("prod", row.GetProperty("environment").GetString());
        Assert.Equal($"spiffe://studio.example/deploy/{project}/prod", row.GetProperty("subject").GetString());
        Assert.True(row.GetProperty("probeConfigured").GetBoolean());
        var fallback = Assert.Single(body.RootElement.EnumerateArray(), entry => entry.GetProperty("id").GetString() == "stored");
        Assert.Equal("stored-secret", fallback.GetProperty("credentialMode").GetString());
        Assert.Equal("long-lived", fallback.GetProperty("credentialLifetime").GetString());
        var inline = Assert.Single(row.GetProperty("setup").EnumerateArray(),
            block => block.GetProperty("label").GetString() == "Inline JWKS");
        Assert.Equal(await client.GetStringAsync(JwksPath), inline.GetProperty("text").GetString());
        Assert.Null(remote.Assertion);
    }

    [Fact]
    public async Task Publication_cannot_expose_the_signing_custody_directory()
    {
        using var factory = Factory(publicationDirectory: Path.GetDirectoryName(KeyFile));
        using var client = Client(factory);
        var (_, bearer) = Enroll(factory, "enrolled-host");
        await ExpectRefusal(client, bearer, new { kind = "host" }, "issuer-unavailable", HttpStatusCode.ServiceUnavailable);
        Assert.False(File.Exists(KeyFile));
    }

    [Fact]
    public async Task Probe_refuses_missing_runner_credentials_without_returning_a_token()
    {
        using var factory = Factory();
        using var client = Client(factory);
        using var response = await client.PostAsJsonAsync("/api/runner/workload-identity/probe",
            new { target = Target, audience = Audience, workload = new { kind = "host" } });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("runner-authentication-required", body.RootElement.GetProperty("error").GetString());
        Assert.False(body.RootElement.TryGetProperty("token", out _));
    }

    [Fact]
    public async Task Probe_reuses_production_approval_and_never_returns_either_assertion_or_access_token()
    {
        using var remote = new ProbeTarget();
        using var factory = Factory(publicHost: "studio.example", probe: remote);
        using var client = Client(factory);
        var (host, bearer) = Enroll(factory, "deploy-probe", [RunnerScopes.Deploy]);
        var now = _clock.GetUtcNow().UtcDateTime;
        var job = new DeployJob("job-fixture", Project, "prod", host, "artifact", "static", "fixture", null,
            [], 0, null, "claimed", now, now, Guid.NewGuid().ToString("N"), Claims: 1, EnvironmentKind: "production");
        var directory = Directory.CreateDirectory(Path.Combine(Workspace, "deployments"));
        File.WriteAllText(Path.Combine(directory.FullName, $"{Project}.json"),
            JsonSerializer.Serialize(new { jobs = new[] { job } }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var workload = new { kind = "deploy-job", project = Project, jobId = job.Id, job.LeaseToken };

        async Task<(HttpStatusCode Status, string Body)> Probe(string target = Target)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/runner/workload-identity/probe")
                { Content = JsonContent.Create(new { target, audience = Audience, workload }) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await client.SendAsync(request);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        Assert.Equal((HttpStatusCode.Forbidden, """{"error":"production-approval-required"}"""), await Probe());
        Assert.Null(remote.Assertion);
        var deploy = factory.Services.GetRequiredService<DeployStore>();
        deploy.SaveDeployments(Project, [new DeploymentRecord
        {
            Id = "deploy-fixture", JobId = job.Id, EnvironmentId = job.EnvironmentId, ReleaseId = "release-fixture",
            State = DeploymentStates.Queued, Trigger = DeploymentTriggers.Deploy, DeployStep = DeployStepNames.PublishStatic,
            RequestedBy = "human:fixture-owner", ApprovedBy = "human:fixture-owner", ApprovedAtUtc = now
        }]);
        Assert.Equal((HttpStatusCode.Forbidden, """{"error":"target-workload-mismatch"}"""), await Probe("other"));
        Assert.Null(remote.Assertion);

        Assert.Equal((HttpStatusCode.OK, """{"accepted":true,"reason":"accepted","targetStatus":200}"""), await Probe());
        var assertion = Assert.IsType<string>(remote.Assertion);
        var jwt = Verify(assertion, await client.GetStringAsync(JwksPath));
        Assert.Equal($"spiffe://studio.example/deploy/{Project}/prod", jwt.Subject);
        Assert.Equal([Audience], jwt.Audiences);
        Assert.Equal("human:fixture-owner", Claim(jwt, "studio_approval"));

        remote.Refuse = true;
        Assert.Equal((HttpStatusCode.OK, """{"accepted":false,"reason":"invalid_grant","targetStatus":400}"""), await Probe());
        var audit = factory.Services.GetRequiredService<ControlPlaneAuditLog>();
        Assert.All(audit.Read(1, 100), entry =>
        {
            Assert.DoesNotContain(assertion, entry.Raw);
            Assert.DoesNotContain(remote.Assertion!, entry.Raw);
            Assert.DoesNotContain(remote.AccessToken, entry.Raw);
            Assert.DoesNotContain(job.LeaseToken!, entry.Raw);
        });
    }

    private sealed class ProbeTarget : HttpMessageHandler
    {
        public string AccessToken { get; } = Guid.NewGuid().ToString("N") + "." + Guid.NewGuid().ToString("N");
        public string? Assertion { get; private set; }
        public bool Refuse { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/oauth/token", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assertion = body.RootElement.GetProperty("subject_token").GetString();
            Assert.Equal("issuer-fixture", body.RootElement.GetProperty("identity_provider_id").GetString());
            Assert.Equal("service-fixture", body.RootElement.GetProperty("service_account_id").GetString());
            return Refuse
                ? new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new
                    { error = "invalid_grant", error_description = Assertion + AccessToken }) }
                : new(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = AccessToken }) };
        }
    }

    [Fact]
    public async Task Signer_refuses_custody_inside_the_workspace()
    {
        var path = Path.Combine(Workspace, "issuer.json");
        using var factory = Factory(keyFile: path);
        using var client = Client(factory);
        var (_, bearer) = Enroll(factory, "enrolled-host");
        await ExpectRefusal(client, bearer, new { kind = "host" }, "issuer-unavailable", HttpStatusCode.ServiceUnavailable);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Audit_write_failure_withholds_the_signed_token_and_retry_audits_once()
    {
        var blockedAuditPath = Path.Combine(_root, "blocked-audit");
        Directory.CreateDirectory(_root);
        File.WriteAllText(blockedAuditPath, "fixture");
        using var factory = Factory(auditPath: blockedAuditPath);
        using var client = Client(factory);
        var (_, bearer) = Enroll(factory, "enrolled-host");
        await ExpectRefusal(client, bearer, new { kind = "host" }, "audit-unavailable", HttpStatusCode.ServiceUnavailable);

        File.Delete(blockedAuditPath);
        _ = await Issue(client, bearer, new { kind = "host" });
        var audit = factory.Services.GetRequiredService<ControlPlaneAuditLog>();
        Assert.Equal("issued", Assert.Single(audit.Read(1, 100)).Outcome);
        Assert.True(audit.VerifyChain().Ok);
    }

    private WebApplicationFactory<Program> Factory(string? publicHost = null, string? keyFile = null,
        string? installationId = "fixture", string? auditPath = null, string? publicationDirectory = null,
        ProbeTarget? probe = null, bool local = false, Dictionary<string, string?>? ssh = null,
        Dictionary<string, string?>? extra = null)
        => new TestHostFactory { SharedStateRoot = Path.Combine(_root, "state") }.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = Workspace,
                ["Security:Profile"] = local ? "local" : "networked",
                ["Security:RunnerCredentialLifetimeDays"] = "365",
                ["AllowedHosts"] = "studio.test",
                ["Secrets:KeyFile"] = Path.Combine(_root, "private", "secrets.kek"),
                ["Secrets:KeyEnvironmentVariable"] = "WORKLOAD_IT_KEK_" + Guid.NewGuid().ToString("N"),
                ["WorkloadIdentity:IssuerUrl"] = Issuer,
                ["WorkloadIdentity:PublicHostName"] = publicHost,
                ["WorkloadIdentity:InstallationId"] = installationId,
                ["WorkloadIdentity:KeyFile"] = keyFile ?? KeyFile,
                ["HostCertificates:AuthorityFile"] = Path.Combine(_root, "private", "host-ca.pem"),
                ["WorkloadIdentity:PublicationDirectory"] = publicationDirectory,
                [$"WorkloadIdentity:Targets:{Target}:Audiences:0"] = Audience,
                ["WorkloadIdentity:Targets:other:Audiences:0"] = "urn:fixture:other"
            }));
            if (probe is not null)
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [$"WorkloadIdentity:Targets:{Target}:Kind"] = "openai",
                    [$"WorkloadIdentity:Targets:{Target}:InlineJwks"] = "true",
                    [$"WorkloadIdentity:Targets:{Target}:Project"] = Project,
                    [$"WorkloadIdentity:Targets:{Target}:Environment"] = "prod",
                    [$"WorkloadIdentity:Targets:{Target}:IssuerId"] = "issuer-fixture",
                    [$"WorkloadIdentity:Targets:{Target}:ServiceAccountId"] = "service-fixture",
                    ["WorkloadIdentity:Targets:other:Kind"] = "openai",
                    ["WorkloadIdentity:Targets:other:Project"] = Project,
                    ["WorkloadIdentity:Targets:other:Environment"] = "stage",
                    ["WorkloadIdentity:Targets:other:IssuerId"] = "issuer-fixture",
                    ["WorkloadIdentity:Targets:other:ServiceAccountId"] = "service-fixture",
                    ["WorkloadIdentity:Targets:other:Audiences:1"] = Audience
                }));
            if (ssh is not null) builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(ssh));
            if (extra is not null) builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(extra));
            if (Directory.Exists(ProjectPath))
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["WatchPaths:0:Name"] = Project,
                    ["WatchPaths:0:Path"] = ProjectPath,
                    ["WatchPaths:0:RootPath"] = ProjectPath,
                    ["WatchPaths:0:RepositoryPath"] = ProjectPath
                }));
            builder.ConfigureTestServices(services =>
            {
                if (ssh is not null)
                    services.AddHttpClient("operations-server").ConfigurePrimaryHttpMessageHandler(() => new RevocationReceiver());
                TestHostFactory.RemoveBackgroundHostedServices(services);
                if (probe is not null)
                    services.AddHttpClient(WorkloadProbeExchange.ClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => probe);
                services.RemoveAll<AccessSecurityStore>();
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider));
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                services.RemoveAll<AttemptAuthorityService>();
                services.AddSingleton(provider => new AttemptAuthorityService(
                    provider.GetRequiredService<IConfiguration>(), provider.GetRequiredService<ILogger<AttemptAuthorityService>>(),
                    () => _clock.GetUtcNow().UtcDateTime));
                services.RemoveAll<RunLeaseService>();
                services.AddSingleton(provider => new RunLeaseService(provider.GetRequiredService<ILogger<RunLeaseService>>(),
                    provider.GetRequiredService<AttemptAuthorityService>(), () => _clock.GetUtcNow().UtcDateTime));
                if (auditPath is not null)
                {
                    services.RemoveAll<ControlPlaneAuditLog>();
                    services.AddSingleton(new ControlPlaneAuditLog(auditPath, _clock));
                }
            });
        });

    private sealed class RevocationReceiver : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
    }

    private void SeedCard()
    {
        var taskPath = Path.Combine(ProjectPath, "3-progress", Card);
        Directory.CreateDirectory(taskPath);
        File.WriteAllText(Path.Combine(taskPath, "task.json"), JsonSerializer.Serialize(new
        {
            id = Card, title = "Workload identity fixture", state = "3-progress", order = 1, agent = "codex", kind = "task"
        }));
        File.WriteAllText(Path.Combine(taskPath, "prompt.md"), "Verify workload identity.");
    }

    private static string IssuerProject(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>().FindByIdOrDisplayName(Project)?.Id ?? Project;

    private static HttpClient Client(WebApplicationFactory<Program> factory)
        => factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"), HandleCookies = false, AllowAutoRedirect = false
        });

    private static (string Id, string Secret) Enroll(WebApplicationFactory<Program> factory, string name, string[]? scopes = null)
    {
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        factory.Services.GetRequiredService<IKeyEncryptionKeySource>().Load(createIfMissing: true);
        var granted = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(name, scopes, null, null, [Project])).Code);
        return (granted.Runner.Id, granted.Secret);
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, string? bearer, object workload, string? audience,
        string target)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, IssuePath)
        {
            Content = JsonContent.Create(new { target, audience, workload })
        };
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await client.SendAsync(request);
    }

    private static async Task<string> Issue(HttpClient client, string bearer, object workload)
    {
        using var response = await Send(client, bearer, workload, Audience, Target);
        using var json = await response.Content.ReadFromJsonAsync<JsonDocument>();
        if (response.StatusCode != HttpStatusCode.OK)
        {
            var reason = json!.RootElement.GetProperty("error").GetString();
            Assert.Fail($"Issuance returned {response.StatusCode} ({reason}).");
        }
        Assert.True(response.Headers.CacheControl?.NoStore);
        return json!.RootElement.GetProperty("token").GetString()!;
    }

    private static async Task ExpectRefusal(HttpClient client, string? bearer, object workload, string reason,
        HttpStatusCode status = HttpStatusCode.Forbidden, string? audience = Audience, string target = Target)
    {
        using var response = await Send(client, bearer, workload, audience, target);
        Assert.Equal(status, response.StatusCode);
        using var json = await response.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(reason, json!.RootElement.GetProperty("error").GetString());
        Assert.False(json.RootElement.TryGetProperty("token", out _));
    }

    private JwtSecurityToken Verify(string token, string jwks, string audience = Audience)
    {
        var handler = new JwtSecurityTokenHandler();
        var now = _clock.GetUtcNow().UtcDateTime;
        handler.ValidateToken(token, new TokenValidationParameters
        {
            ValidIssuer = Issuer,
            ValidAudience = audience,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            IssuerSigningKeys = new JsonWebKeySet(jwks).GetSigningKeys(),
            ValidateIssuerSigningKey = true,
            LifetimeValidator = (start, end, _, _) => (start is null || start <= now) && end > now
        }, out var validated);
        return Assert.IsType<JwtSecurityToken>(validated);
    }

    private static string? Claim(JwtSecurityToken jwt, string name)
        => jwt.Claims.SingleOrDefault(claim => claim.Type == name)?.Value;

    private static string[] Keys(string json)
    {
        using var jwks = JsonDocument.Parse(json);
        return jwks.RootElement.GetProperty("keys").EnumerateArray().Select(key =>
        {
            Assert.Equal(new[] { "alg", "e", "kid", "kty", "n", "use" },
                key.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            return key.GetProperty("kid").GetString()!;
        }).ToArray();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
