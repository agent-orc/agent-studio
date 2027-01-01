using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5789: how many heavy Codex runs may share one sign-in is a stored setting - one
/// optional value for all hosts and optional overrides for named hosts - that the next
/// poll of every runner on that host picks up without a restart.
/// </summary>
public sealed class CodexRunsPerSignInEndpointsTests : IDisposable
{
    private const string QuotaPath = CodexRunsPerSignInEndpoints.Path;
    private const string KnownHost = "forge-7";
    private readonly string _workspace = Path.Combine(
        System.IO.Path.GetTempPath(), "atp-codex-rps-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    // ── The store ──

    [Fact]
    public void A_fresh_policy_has_no_choice_for_any_host()
    {
        var policy = NewPolicy();
        Assert.Null(CodexRunsPerSignInSetting.GlobalOf(policy.Get()));
        Assert.Null(CodexRunsPerSignInSetting.Of(policy.Get(), KnownHost));
    }

    [Fact]
    public void A_value_for_all_hosts_applies_to_a_host_without_its_own_override()
    {
        var policy = NewPolicy();
        policy.SetCodexRunsPerSignIn(0, 5, new Dictionary<string, int>(), _ => { });
        Assert.Equal(5, CodexRunsPerSignInSetting.GlobalOf(policy.Get()));
        Assert.Equal(5, CodexRunsPerSignInSetting.Of(policy.Get(), KnownHost));
    }

    [Fact]
    public void A_host_override_wins_over_the_all_hosts_value()
    {
        var policy = NewPolicy();
        policy.SetCodexRunsPerSignIn(0, 5, new Dictionary<string, int> { [KnownHost] = 2 }, _ => { });
        Assert.Equal(2, CodexRunsPerSignInSetting.Of(policy.Get(), KnownHost));
        Assert.Equal(5, CodexRunsPerSignInSetting.Of(policy.Get(), "other-host"));
    }

    [Fact]
    public void Clearing_back_to_recommended_removes_the_choice()
    {
        var policy = NewPolicy();
        policy.SetCodexRunsPerSignIn(0, 5, new Dictionary<string, int> { [KnownHost] = 2 }, _ => { });
        var version = policy.Get().CodexRunsPerSignIn.Version;
        policy.SetCodexRunsPerSignIn(version, null, new Dictionary<string, int>(), _ => { });
        Assert.Null(CodexRunsPerSignInSetting.GlobalOf(policy.Get()));
        Assert.Null(CodexRunsPerSignInSetting.Of(policy.Get(), KnownHost));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void Out_of_range_limits_are_refused_for_all_hosts_and_for_one_host(int outOfRange)
    {
        var policy = NewPolicy();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            policy.SetCodexRunsPerSignIn(0, outOfRange, new Dictionary<string, int>(), _ => { }));
        Assert.Throws<ArgumentOutOfRangeException>(() => policy.SetCodexRunsPerSignIn(
            0, null, new Dictionary<string, int> { [KnownHost] = outOfRange }, _ => { }));
        Assert.Null(CodexRunsPerSignInSetting.GlobalOf(policy.Get()));
    }

    [Fact]
    public void A_stale_version_is_refused_and_changes_nothing()
    {
        var policy = NewPolicy();
        policy.SetCodexRunsPerSignIn(0, 5, new Dictionary<string, int>(), _ => { });
        var conflict = Assert.Throws<CodexRunsPerSignInVersionConflictException>(() =>
            policy.SetCodexRunsPerSignIn(0, 4, new Dictionary<string, int>(), _ => { }));
        Assert.Equal(1, conflict.CurrentVersion);
        Assert.Equal(5, CodexRunsPerSignInSetting.GlobalOf(policy.Get()));
    }

    [Fact]
    public void A_change_without_its_audit_record_is_taken_back()
    {
        var policy = NewPolicy();
        policy.SetCodexRunsPerSignIn(0, 5, new Dictionary<string, int>(), previous => Assert.Null(previous.Limit));

        Assert.Throws<IOException>(() => policy.SetCodexRunsPerSignIn(
            1, 4, new Dictionary<string, int>(), _ => throw new IOException("audit is full")));

        Assert.Equal(5, CodexRunsPerSignInSetting.GlobalOf(policy.Get()));
        Assert.Equal(5, CodexRunsPerSignInSetting.GlobalOf(NewPolicy().Get()));
    }

    [Fact]
    public void Saving_the_same_values_again_writes_nothing()
    {
        var policy = NewPolicy();
        policy.SetCodexRunsPerSignIn(0, 5, new Dictionary<string, int> { [KnownHost] = 2 }, _ => { });
        var version = policy.Get().CodexRunsPerSignIn.Version;
        var audited = false;

        policy.SetCodexRunsPerSignIn(version, 5, new Dictionary<string, int> { [KnownHost] = 2 }, _ => audited = true);

        Assert.False(audited);
        Assert.Equal(version, policy.Get().CodexRunsPerSignIn.Version);
    }

    // ── The route ──

    [Fact]
    public async Task The_route_shows_no_choice_and_an_offline_host_before_anything_is_advertised()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

        var view = await GetViewAsync(http);

        Assert.Equal((null, 3, 1, 6, true), (view.Limit, view.Recommended, view.MinLimit, view.MaxLimit, view.CanChange));
        Assert.Empty(view.Hosts);
    }

    [Fact]
    public async Task A_value_for_all_hosts_and_an_override_appear_on_the_known_host()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await AdvertiseCodexHostAsync(factory, http, KnownHost, "ok", placesInUse: 1, placeLimit: 3);

        var first = await PutAsync(http, 5, new Dictionary<string, int?>(), 0);
        Assert.Equal((5, 1), (first.Limit, first.Version));
        var host = Assert.Single(first.Hosts);
        Assert.Equal((KnownHost, (int?)null, (int?)5, CodexRunsPerSignInEndpoints.SourceAll),
            (host.Hostname, host.Override, host.LimitInForce, host.Source));
        Assert.Equal("pending", host.State);
        Assert.Equal(5, host.RunsAtMost);

        var second = await PutAsync(http, 5, new Dictionary<string, int?> { [KnownHost] = 2 }, first.Version);
        host = Assert.Single(second.Hosts);
        Assert.Equal((2, 2, CodexRunsPerSignInEndpoints.SourceHost),
            (host.Override, host.LimitInForce, host.Source));
    }

    [Theory]
    [InlineData(5, 2, 5)]
    [InlineData(8, 1, 3)]
    [InlineData(null, 1, 3)]
    [InlineData(4, 0, 0)]
    public async Task The_host_ceiling_uses_reported_slots_and_only_valid_sign_ins(
        int? effectiveSlots, int validSignIns, int expectedRuns)
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await AdvertiseCodexHostAsync(factory, http, KnownHost, "ok", 0, 3,
            effectiveSlots: effectiveSlots, validSignIns: validSignIns);

        var host = Assert.Single((await GetViewAsync(http)).Hosts);
        Assert.Equal(effectiveSlots ?? 8, host.HostSlotsInForce);
        Assert.Equal(expectedRuns, host.RunsAtMost);
        Assert.Equal(validSignIns == 0 ? "pending" : "applied", host.State);
    }

    [Fact]
    public async Task The_quota_view_counts_all_runs_still_draining_after_a_limit_reduction()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await AdvertiseCodexHostAsync(factory, http, KnownHost, "busy", placesInUse: 5, placeLimit: 3);

        var host = Assert.Single((await GetViewAsync(http)).Hosts);
        Assert.Equal(3, host.LimitInForce);
        Assert.Equal(5, host.PlacesInUse);
    }

    [Fact]
    public async Task A_global_change_preserves_an_offline_override_until_the_caller_clears_it()
    {
        CodexRunsPerSignInResponse view;
        using (var online = BuildFactory())
        using (var client = online.CreateClient())
        {
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            await AdvertiseCodexHostAsync(online, client, KnownHost, "ok", 1, 3);
            await PutAsync(client, 4, new Dictionary<string, int?> { [KnownHost] = 2 }, 0);
            view = await GetViewAsync(client);
        }

        // Restart with the saved policy and an empty runner registry.
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var hosts = view.Hosts.ToDictionary(host => host.Hostname, host => host.Override);
        var saved = await PutAsync(http, 5, hosts, view.Version);
        Assert.Equal(5, saved.Limit);
        var offline = Assert.Single((await GetViewAsync(http)).Hosts);
        Assert.Equal((KnownHost, 2, "offline"), (offline.Hostname, offline.Override, offline.State));

        hosts[KnownHost] = null;
        var cleared = await PutAsync(http, 5, hosts, saved.Version);
        Assert.Empty(cleared.Hosts);
        using var refused = await http.PutAsJsonAsync(QuotaPath,
            new { limit = 6, hosts = new Dictionary<string, int?> { [KnownHost] = 2 }, version = cleared.Version });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(5, (await GetViewAsync(http)).Limit);
    }

    [Fact]
    public async Task Only_registered_coding_hosts_appear_offline_before_their_first_report()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await RegisterRunnerAsync(http, "coding-one", KnownHost, Contract.ReviewCapabilities.CodingExecutor);
        await RegisterRunnerAsync(http, "coding-two", KnownHost, Contract.ReviewCapabilities.CodingExecutor);
        await RegisterRunnerAsync(http, "review-one", "review-7", Contract.ReviewCapabilities.ReviewExecutor);

        var host = Assert.Single((await GetViewAsync(http)).Hosts);
        Assert.Equal((KnownHost, "offline"), (host.Hostname, host.State));
        Assert.Null(host.ValidSignIns);
        Assert.Null(host.PlacesInUse);
        Assert.Null(host.HostSlotsInForce);
        Assert.Null(host.RunsAtMost);
    }

    [Fact]
    public async Task A_global_change_accepts_all_listed_hosts_before_their_first_report()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await RegisterRunnerAsync(http, "coding-one", KnownHost, Contract.ReviewCapabilities.CodingExecutor);

        var view = await GetViewAsync(http);
        Assert.Equal(KnownHost, Assert.Single(view.Hosts).Hostname);
        var hosts = view.Hosts.ToDictionary(host => host.Hostname, host => host.Override);
        var saved = await PutAsync(http, 5, hosts, view.Version);

        Assert.Equal(5, saved.Limit);
        Assert.Null(Assert.Single(saved.Hosts).Override);
    }

    [Fact]
    public async Task A_registered_coding_host_can_have_an_override_before_its_first_report()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await RegisterRunnerAsync(http, "coding-one", KnownHost, Contract.ReviewCapabilities.CodingExecutor);

        await PutAsync(http, null, new Dictionary<string, int?> { [KnownHost] = 2 }, 0);

        var host = Assert.Single((await GetViewAsync(http)).Hosts);
        Assert.Equal((KnownHost, 2, "offline"), (host.Hostname, host.Override, host.State));
    }

    [Fact]
    public async Task An_unknown_host_is_refused_and_changes_nothing()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

        using var refused = await http.PutAsJsonAsync(QuotaPath,
            new { limit = (int?)null, hosts = new Dictionary<string, int?> { ["no-such-host"] = 2 }, version = 0 });

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Unknown host", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null((await GetViewAsync(http)).Limit);
    }

    [Theory]
    [InlineData("""{"limit":0,"version":0}""")]
    [InlineData("""{"limit":7,"version":0}""")]
    [InlineData("""{"limit":3.5,"version":0}""")]
    [InlineData("""{"version":0}""")]
    public async Task Invalid_bodies_are_refused_and_change_nothing(string body)
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

        using var refused = await http.PutAsync(QuotaPath, new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Null((await GetViewAsync(http)).Limit);
    }

    [Fact]
    public async Task An_omitted_version_is_refused_even_on_a_fresh_policy()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

        // The fresh policy's real version is 0, the same value an omitted "version" would bind
        // to by default - this must still be refused, not coincide and succeed.
        using var refused = await http.PutAsync(QuotaPath,
            new StringContent("""{"limit":5,"hosts":{}}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Null((await GetViewAsync(http)).Limit);
    }

    [Fact]
    public async Task An_incomplete_body_is_refused_and_does_not_erase_host_overrides()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await AdvertiseCodexHostAsync(factory, http, KnownHost, "ok", placesInUse: 1, placeLimit: 3);
        var first = await PutAsync(http, 5, new Dictionary<string, int?> { [KnownHost] = 2 }, 0);

        using var missingHosts = await http.PutAsync(QuotaPath, new StringContent(
            $$"""{"limit":5,"version":{{first.Version}}}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, missingHosts.StatusCode);

        using var missingVersion = await http.PutAsync(QuotaPath,
            new StringContent("""{"limit":5,"hosts":{}}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, missingVersion.StatusCode);

        var view = await GetViewAsync(http);
        Assert.Equal(5, view.Limit);
        var host = Assert.Single(view.Hosts);
        Assert.Equal(2, host.Override);
    }

    [Fact]
    public async Task A_stale_version_is_a_conflict_and_changes_nothing()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await PutAsync(http, 5, new Dictionary<string, int?>(), 0);

        using var refused = await http.PutAsJsonAsync(QuotaPath, new { limit = 4, hosts = new Dictionary<string, int?>(), version = 0 });

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(5, (await GetViewAsync(http)).Limit);
    }

    [Fact]
    public async Task Saving_the_same_value_again_writes_no_new_audit_entry()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var audit = factory.Services.GetRequiredService<ControlPlaneAuditLog>();

        var first = await PutAsync(http, 5, new Dictionary<string, int?>(), 0);
        Assert.Single(Audits(audit));

        var second = await PutAsync(http, 5, new Dictionary<string, int?>(), first.Version);

        Assert.Equal(first.Version, second.Version);
        Assert.Single(Audits(audit));
    }

    [Fact]
    public async Task Each_change_writes_exactly_one_audit_entry_with_the_previous_and_new_value()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var audit = factory.Services.GetRequiredService<ControlPlaneAuditLog>();

        var first = await PutAsync(http, 5, new Dictionary<string, int?>(), 0);
        await PutAsync(http, 4, new Dictionary<string, int?>(), first.Version);

        var entries = Audits(audit);
        Assert.Equal(2, entries.Count);
        Assert.Equal(JsonValueKind.Null, entries[1].Details!.Value.GetProperty("previous").GetProperty("limit").ValueKind);
        Assert.Equal(5, entries[1].Details.Value.GetProperty("limit").GetInt32());
        Assert.Equal(5, entries[0].Details!.Value.GetProperty("previous").GetProperty("limit").GetInt32());
        Assert.Equal(4, entries[0].Details.Value.GetProperty("limit").GetInt32());
    }

    [Fact]
    public async Task Only_a_principal_with_the_settings_write_right_changes_the_value()
    {
        using var factory = BuildFactory().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:Profile"] = "networked", ["AllowedHosts"] = "studio.test", ["PublicDemo:Enabled"] = "false",
            })));
        var options = new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false };
        using var owner = factory.CreateClient(options);
        using var viewer = factory.CreateClient(options);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var password = "correct horse " + Guid.NewGuid().ToString("N");
        var bootstrap = security.Bootstrap(new BootstrapRequest("owner", password, null));
        var login = security.Login("owner", password, "codex-runs-per-sign-in|test");
        owner.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={login.SessionToken}");
        owner.DefaultRequestHeaders.Add("X-CSRF-Token", login.CsrfToken);
        owner.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        viewer.DefaultRequestHeaders.Authorization = new("Bearer", security.CreateApiToken(
            new CreateApiTokenRequest("viewer", StudioRoles.Viewer, ["*"]), bootstrap.User.Id).Secret);
        var audit = factory.Services.GetRequiredService<ControlPlaneAuditLog>();

        using var denied = await viewer.PutAsJsonAsync(QuotaPath, new { limit = 5, hosts = new Dictionary<string, int?>(), version = 0 });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Empty(Audits(audit));
        var view = await GetViewAsync(viewer);
        Assert.False(view.CanChange);

        await PutAsync(owner, 5, new Dictionary<string, int?>(), 0);
        Assert.Contains(bootstrap.User.Id, Assert.Single(Audits(audit)).Actor, StringComparison.Ordinal);
    }

    // ── Helpers ──

    private static async Task<CodexRunsPerSignInResponse> GetViewAsync(HttpClient http)
        => (await http.GetFromJsonAsync<CodexRunsPerSignInResponse>(QuotaPath))!;

    private static async Task<CodexRunsPerSignInResponse> PutAsync(
        HttpClient http, int? limit, IReadOnlyDictionary<string, int?> hosts, long version)
    {
        using var response = await http.PutAsJsonAsync(QuotaPath, new { limit, hosts, version });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<CodexRunsPerSignInResponse>())!;
    }

    private static IReadOnlyList<ControlPlaneAuditEntry> Audits(ControlPlaneAuditLog audit)
        => audit.ReadNewest(entry => entry.Operation == "codex-runs-per-sign-in-set", 10);

    private static async Task RegisterRunnerAsync(HttpClient http, string runnerId, string hostname, string role)
    {
        (await http.PutAsJsonAsync($"/api/v1/runners/{runnerId}", new Contract.RegisterRunnerRequest(
            runnerId, hostname, "instance-1", "1.0.0", Contract.TaskServerProtocol.Current,
            [role, Contract.CapabilityProtocol.CodexRunsPerSignIn],
            BootstrapMaxParallelism: 8))).EnsureSuccessStatusCode();
    }

    private static async Task AdvertiseCodexHostAsync(
        WebApplicationFactory<Program> factory, HttpClient http, string hostname, string signal,
        int placesInUse, int placeLimit, string runnerId = "codex-rps-runner",
        int? effectiveSlots = null, int validSignIns = 1)
    {
        await RegisterRunnerAsync(http, runnerId, hostname, Contract.ReviewCapabilities.CodingExecutor);
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var telemetry = effectiveSlots is null ? null : new Contract.HostTelemetrySnapshotDto(
            now, null, null, null, null, null, null, null, null, null, null, 8, 0,
            Structure: new(now, runnerId, now.AddMinutes(3), hostname, "coding", null, [], null, [], null, [],
                SlotLimit: 8, EffectiveSlotLimit: effectiveSlots));
        (await http.PutAsJsonAsync($"/api/v1/runners/{runnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(runnerId, "instance-1", Contract.CapabilityProtocol.CurrentSchemaVersion,
                now, 180, now.Ticks,
                [
                    new(Contract.CapabilityProtocol.CliExecution(CliTypes.Codex), "cli-execution", "ready"),
                    .. Enumerable.Range(1, validSignIns).Select(id => new Contract.AdvertisedCapabilityDto(
                        $"codex-sign-in:{id}", "codex-sign-in", "ready", Identity: id.ToString(), Signal: signal,
                        CredentialHealth: signal == "signed-out" ? "invalid" : "valid",
                        PlacesInUse: placesInUse, PlaceLimit: placeLimit)),
                    new("codex-sign-in:9", "codex-sign-in", "ready", Identity: "9", Signal: "signed-out",
                        CredentialHealth: "invalid"),
                ], Telemetry: telemetry)))
            .EnsureSuccessStatusCode();
    }

    private ModelSelectionPolicyStore NewPolicy()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace,
        }).Build();
        return new(config, new ProjectSettingsService(
            NullLogger<ProjectSettingsService>.Instance, config), new NoLedger());
    }

    private WebApplicationFactory<Program> BuildFactory() => new TestHostFactory().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Test");
        builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace,
            [DemoQuotaSnapshots.ModeKey] = DemoQuotaSnapshots.EmptyFixtureMode,
            ["ReviewDecisionOrchestrator:Enabled"] = "false",
        }));
    });

    private sealed class NoLedger : IModelSelectionLedger
    {
        public void Record(Contract.SelectionLedgerEntry entry) { }
    }
}
