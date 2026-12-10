using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.Runtime;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4805, the 7 December 2026 incident: a planned restart of the review
/// service handed three running reviews to the replacement instance. Studio kept
/// listing their leases under the old instance without a release identity, and
/// every runtime asset publication was refused until those reviews ended. The
/// adopting registration records the adopter and the worker release on the lease,
/// so the reader cohort resolves the worker by a known release.
/// </summary>
public sealed class StudioRuntimeReadersAdoptionTests : IDisposable
{
    internal const string Runner = "runner_bac5bc1c3a9743bf9582f5763d8011e5";
    internal const string Host = "agent-runner-01-review";
    internal const string OldInstance = "agent-studio-runner:353354";
    internal const string NewInstance = "agent-studio-runner:1949834";
    internal const string Revision = "a01bcc72c5f0e4d3b2a1908f7e6d5c4b3a291807";
    internal const string OlderRevision = "6759fe303b2c4d5e6f708192a3b4c5d6e7f80912";
    internal static readonly Contract.RunnerReleaseIdentityDto Current =
        new("20261207T0822Z-v0.9.5-a01bcc72c", "0.9.5", Revision[..9]);
    internal static readonly Contract.RunnerReleaseIdentityDto Older =
        new("20261204T1011Z-v0.9.4-6759fe303", "unknown", OlderRevision[..9]);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "runtime-readers-adoption-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 7, 12, 57, 0, TimeSpan.Zero));

    [Fact]
    public void Restart_with_an_adopted_review_resolves_the_worker_through_the_adopters_release()
    {
        var fixture = AdoptedReviewFixture.Create(_root, _clock, workerRelease: Current);

        var lease = Assert.Single(fixture.Authority.ListActiveReviewAttempts(includeExpired: true)).Lease!;
        Assert.Equal(OldInstance, lease.ClientId);
        Assert.Equal(NewInstance, lease.AdoptedByInstanceId);
        Assert.Equal(Current, lease.WorkerRelease);

        var runners = fixture.Readers.ReadLocal().Readers
            .Where(reader => reader.Role == Contract.RuntimeReaderRoles.Runner).ToArray();
        var adopter = Assert.Single(runners);
        Assert.Equal(Runner + "/" + NewInstance, adopter.Instance);
        Assert.Equal(Current.ReleaseId, adopter.Release);
        Assert.Equal(Current.Commit, adopter.Revision);
    }

    [Fact]
    public void An_adopted_worker_of_an_older_release_is_a_reader_of_that_release()
    {
        var fixture = AdoptedReviewFixture.Create(_root, _clock, workerRelease: Older);

        var runners = fixture.Readers.ReadLocal().Readers
            .Where(reader => reader.Role == Contract.RuntimeReaderRoles.Runner)
            .ToDictionary(reader => reader.Instance);
        Assert.Equal(2, runners.Count);
        Assert.Equal(Current.ReleaseId, runners[Runner + "/" + NewInstance].Release);
        var worker = runners[Runner + "/" + OldInstance];
        Assert.Equal(Older.ReleaseId, worker.Release);
        Assert.Equal(Older.Commit, worker.Revision);
        Assert.Equal(["review-worker"], worker.Capabilities);
    }

    [Fact]
    public void A_lease_of_a_gone_instance_without_an_adopter_stays_an_unknown_reader()
    {
        var fixture = AdoptedReviewFixture.Create(_root, _clock, workerRelease: null, adopt: false);

        var unknown = Assert.Single(fixture.Readers.ReadLocal().Readers,
            reader => reader.Instance == Runner + "/" + OldInstance);
        Assert.Null(unknown.Release);
        Assert.Null(unknown.Revision);
    }

    [Fact]
    public async Task Operator_read_lists_an_expired_lease_of_an_unregistered_instance_as_unresolved()
    {
        const string path = "/api/operator/runtime-compatibility/readers";
        var fixture = AdoptedReviewFixture.Create(_root, _clock, workerRelease: null, adopt: false);
        _clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Empty(fixture.Authority.ListActiveReviewAttempts());
        Assert.Single(fixture.Authority.ListActiveReviewAttempts(includeExpired: true));

        var catalogPath = Path.Combine(_root, "catalog.json");
        var row = new { role = "studio", release = "studio-test", revision = Revision, integrity = "verified",
            archive = "studio.zip", sha256 = new string('a', 64), entryPoint = "probe" };
        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new[] { row }));
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _root,
                    ["RuntimeCompatibility:ArtifactRoot"] = _root,
                }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.AddSingleton(fixture.Readers);
            });
        });
        using var client = factory.CreateClient();
        Assert.Equal(IamPermissions.WorkspaceOperate, RoutePermissionCatalog.Resolve("GET", path)?.Permission);

        var response = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.True(response.GetProperty("catalogReadable").GetBoolean());
        var readers = response.GetProperty("readers").EnumerateArray().ToArray();
        var expired = Assert.Single(readers, reader => reader.GetProperty("instance").GetString() == Runner + "/" + OldInstance);
        Assert.Equal("runner", expired.GetProperty("role").GetString());
        Assert.Equal("review-lease", expired.GetProperty("source").GetString());
        Assert.Null(expired.GetProperty("release").GetString());
        Assert.Null(expired.GetProperty("revision").GetString());
        Assert.Null(expired.GetProperty("integrity").GetString());
        Assert.False(expired.GetProperty("resolved").GetBoolean());
        Assert.True(StudioReader(response).GetProperty("resolved").GetBoolean());

        File.WriteAllText(catalogPath, JsonSerializer.Serialize(new[] { row, row }));
        var duplicate = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.True(duplicate.GetProperty("catalogReadable").GetBoolean());
        Assert.False(StudioReader(duplicate).GetProperty("resolved").GetBoolean());

        File.Delete(catalogPath);
        var missing = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.False(missing.GetProperty("catalogReadable").GetBoolean());
        Assert.False(StudioReader(missing).GetProperty("resolved").GetBoolean());

        static JsonElement StudioReader(JsonElement response)
            => Assert.Single(response.GetProperty("readers").EnumerateArray(),
                reader => reader.GetProperty("source").GetString() == "build");
    }

    [Fact]
    public void An_adopter_that_cannot_name_the_worker_release_leaves_the_worker_unknown()
    {
        var fixture = AdoptedReviewFixture.Create(_root, _clock, workerRelease: null);

        var lease = Assert.Single(fixture.Authority.ListActiveReviewAttempts(includeExpired: true)).Lease!;
        Assert.Equal(NewInstance, lease.AdoptedByInstanceId);
        Assert.Null(lease.WorkerRelease);
        var unknown = Assert.Single(fixture.Readers.ReadLocal().Readers,
            reader => reader.Instance == Runner + "/" + OldInstance);
        Assert.Null(unknown.Release);
    }

    [Fact]
    public void The_adoption_record_survives_a_Studio_restart()
    {
        var fixture = AdoptedReviewFixture.Create(_root, _clock, workerRelease: Older);

        var restarted = AdoptedReviewFixture.NewAuthority(_root, _clock);
        var lease = Assert.Single(restarted.ListActiveReviewAttempts(includeExpired: true)).Lease!;
        Assert.Equal(NewInstance, lease.AdoptedByInstanceId);
        Assert.Equal(Older, lease.WorkerRelease);
        Assert.Equal(fixture.Claimed.Lease!.LeaseId, lease.LeaseId);
    }

    [Fact]
    public void Re_registration_by_the_lease_owner_itself_records_no_adopter()
    {
        var fixture = AdoptedReviewFixture.Create(_root, _clock, workerRelease: Current, adopt: false);
        fixture.Registry.Register(Runner, AdoptedReviewFixture.Registration(OldInstance));

        Assert.Equal("adopted", Assert.Single(fixture.Authority.ReAdoptRunnerAttempts(
            Runner, Host, OldInstance, [fixture.Reported(Current)], 120)).Status);

        var lease = Assert.Single(fixture.Authority.ListActiveReviewAttempts(includeExpired: true)).Lease!;
        Assert.Null(lease.AdoptedByInstanceId);
        Assert.Equal(Current, lease.WorkerRelease);
        Assert.Single(fixture.Readers.ReadLocal().Readers, reader => reader.Role == Contract.RuntimeReaderRoles.Runner);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// A review claimed by <see cref="StudioRuntimeReadersAdoptionTests.OldInstance"/>,
/// handed off at a planned restart and reported by the replacement instance at
/// its registration, exactly as <c>V1ReviewPlaneEndpoints</c> does it.
/// </summary>
internal sealed record AdoptedReviewFixture(AttemptAuthorityService Authority, V1ReviewExecutorRegistry Registry,
    StudioRuntimeReaders Readers, ReviewAttemptDto Claimed)
{
    internal static BuildIdentity Studio { get; } = new(1, "agent-studio", "studio-test", "0.9.5",
        StudioRuntimeReadersAdoptionTests.Revision, false, null, "verified",
        new("runner", "0.9.5", "studio-test", StudioRuntimeReadersAdoptionTests.Revision, "verified"),
        new("chat", "0.9.5", "studio-test", StudioRuntimeReadersAdoptionTests.Revision, "verified"));

    internal static AdoptedReviewFixture Create(string root, FakeTimeProvider clock,
        Contract.RunnerReleaseIdentityDto? workerRelease, bool adopt = true)
    {
        var authority = NewAuthority(root, clock);
        var run = authority.AcquireRun("AGT-4791", "PROJ-002", null, "coder", "coding-host", 60, "run-create").RunAttempt!;
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "run-complete"),
            Outcome = "done",
            ResultSha = new string('a', 40),
        });
        var review = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-4791", "PROJ-002", new string('a', 40), run.AttemptId, "req", "policy", [], "review-create"))
            .ReviewAttempt!;
        var claimed = authority.ClaimReview(review.AttemptId, StudioRuntimeReadersAdoptionTests.Runner,
            StudioRuntimeReadersAdoptionTests.Host, 300, "claim-1", StudioRuntimeReadersAdoptionTests.OldInstance)
            .ReviewAttempt!;

        // The planned SIGTERM: the old instance is gone, the replacement registers.
        clock.Advance(TimeSpan.FromSeconds(80));
        var registry = new V1ReviewExecutorRegistry(clock);
        registry.Register(StudioRuntimeReadersAdoptionTests.Runner,
            Registration(StudioRuntimeReadersAdoptionTests.NewInstance));
        var fixture = new AdoptedReviewFixture(authority, registry, new StudioRuntimeReaders(Studio,
            new PublishedArtifactSha(null), registry, authority, new PullGateStore(Path.Combine(root, "pull"), clock),
            new ConfigurationBuilder().Build(), null!), claimed);
        if (adopt)
        {
            var adoption = Assert.Single(authority.ReAdoptRunnerAttempts(StudioRuntimeReadersAdoptionTests.Runner,
                StudioRuntimeReadersAdoptionTests.Host, StudioRuntimeReadersAdoptionTests.NewInstance,
                [fixture.Reported(workerRelease)], 120));
            Assert.Equal("adopted", adoption.Status);
        }
        return fixture;
    }

    internal Contract.RunnerActiveAttempt Reported(Contract.RunnerReleaseIdentityDto? workerRelease)
        => new(Contract.RunnerAttemptKinds.Review, Claimed.AttemptId, Claimed.TaskKey, Claimed.Lease!.LeaseId,
            Claimed.LastFence, Claimed.AuthorityEpoch, StudioRuntimeReadersAdoptionTests.OldInstance, workerRelease);

    internal static Contract.RegisterRunnerRequest Registration(string instance)
        => new("agent-runner-01-review", StudioRuntimeReadersAdoptionTests.Host, instance,
            StudioRuntimeReadersAdoptionTests.Current.ReleaseId, Contract.TaskServerProtocol.Current,
            [Contract.ReviewCapabilities.ReviewExecutor], Release: StudioRuntimeReadersAdoptionTests.Current);

    internal static AttemptAuthorityService NewAuthority(string root, TimeProvider clock)
    {
        Directory.CreateDirectory(root);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = root,
        }).Build();
        return new AttemptAuthorityService(configuration, NullLogger<AttemptAuthorityService>.Instance,
            () => clock.GetUtcNow().UtcDateTime);
    }
}
