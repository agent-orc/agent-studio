using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5482: the shared limit is a stored setting that the next claim uses.</summary>
public sealed partial class ClaudeParallelCapTests
{
    private const string LimitPath = ClaudeParallelLimitEndpoints.Path;

    [Theory]
    [InlineData(RunnerId)]
    [InlineData(OtherRunnerId)]
    public void Without_a_stored_value_the_seventh_claim_waits_also_for_an_older_policy_file(string claimant)
    {
        _ = NewPolicy().Get();
        var file = Path.Combine(_workspace, "model-selection-policy.json");
        var json = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.True(json.Remove("claudeParallel"));
        File.WriteAllText(file, json.ToJsonString());

        var leases = Leases(NewPolicy());
        TakeSix(leases);

        var refused = Acquire(leases, "CAP-7", claimant, Claude);
        Assert.Equal(ClaudeParallelCap.Code, refused.Outcome);
        Assert.Contains("limit of 6 ", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void With_twelve_the_claims_seven_to_twelve_start_and_thirteen_waits_also_after_a_restart()
    {
        var policy = NewPolicy();
        var leases = Leases(policy);
        TakeSix(leases);
        Assert.False(leases.HasClaudeRoom(Claude));

        policy.SetClaudeParallelLimit(12, _ => { });

        Take(leases, 7, 12);
        var refused = Acquire(leases, "CAP-13", RunnerId, Claude);
        Assert.Equal(ClaudeParallelCap.Code, refused.Outcome);
        Assert.Contains("limit of 12 ", refused.Message, StringComparison.Ordinal);
        Assert.Contains("limit of 12 ", NewAuthority(NewPolicy()).ClaudeRefusal(Claude)!, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_shared_limit_a_claim_starts_beside_more_than_twelve_leases()
    {
        var policy = NewPolicy();
        policy.SetClaudeParallelLimit(null, _ => { });
        Take(Leases(policy), 1, 13);

        // The stored null survives a reload; it is not read as a missing value.
        Assert.True(Acquire(Leases(NewPolicy()), "CAP-14", RunnerId, Claude).Granted);
    }

    [Fact]
    public void Lowering_the_value_ends_no_lease_and_the_next_claim_waits_until_five_are_left()
    {
        var policy = NewPolicy();
        policy.SetClaudeParallelLimit(12, _ => { });
        var authority = NewAuthority(policy);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority);
        var held = Take(leases, 1, 10);

        policy.SetClaudeParallelLimit(6, _ => { });

        Assert.Equal(10, authority.ActiveClaudeAttempts());
        Assert.All(Enumerable.Range(1, 10), index =>
            Assert.Equal(AttemptLifecycleState.Leased, authority.GetTaskProjection($"CAP-{index}").CurrentRunAttempt!.State));
        for (var left = 10; left > 5; left--)
        {
            Assert.Equal(ClaudeParallelCap.Code, Acquire(leases, "CAP-NEXT", RunnerId, Claude).Outcome);
            Release(leases, held[left - 1]);
        }
        Assert.True(Acquire(leases, "CAP-NEXT", RunnerId, Claude).Granted);
    }

    [Fact]
    public void A_change_without_its_audit_record_is_taken_back()
    {
        var policy = NewPolicy();
        policy.SetClaudeParallelLimit(12, previous => Assert.Equal(6, previous));

        Assert.Throws<IOException>(() => policy.SetClaudeParallelLimit(null, _ => throw new IOException("audit is full")));

        Assert.Equal(12, ClaudeParallelSetting.Of(policy.Get()));
        Assert.Equal(12, ClaudeParallelSetting.Of(NewPolicy().Get()));
    }

    [Fact]
    public async Task A_review_follows_the_stored_value_and_names_a_changed_value_once()
    {
        SeedTask(TaskStates.AutoReview, "CAP-R1", CliTypes.Claude, ModelIds.ClaudeSonnet5, 1);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await AdvertiseReviewerAsync(factory, http);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        CreateReview(authority, "CAP-R1", CliTypes.Claude, ModelIds.ClaudeSonnet5, 'a');
        var held = Take(leases, 1, 6);

        await PutLimitAsync(http, 5);
        for (var poll = 0; poll < 3; poll++) await RefusedAsync();
        await PutLimitAsync(http, 4);
        for (var poll = 0; poll < 3; poll++) await RefusedAsync();

        var reasons = factory.Services.GetRequiredService<TimelineLog>()
            .ReadAll(CardFolder(TaskStates.AutoReview, "CAP-R1"))
            .Where(entry => entry.Kind == TimelineEventKinds.QuotaAdmissionDecision)
            .Select(entry => entry.Summary).ToArray();
        Assert.Equal([ClaudeParallelCap.Reason(5), ClaudeParallelCap.Reason(4)], reasons);

        await PutLimitAsync(http, 7);
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("claimed", (await ClaimReviewAsync(http)).Status);
        // The review took the seventh place, and a coding claim waits on the same value.
        Assert.Equal(7, authority.ActiveClaudeAttempts());
        Assert.False(leases.HasClaudeRoom(Claude));
        Assert.Equal(6, held.Count);

        async Task RefusedAsync()
        {
            Assert.Equal("empty", (await ClaimReviewAsync(http)).Status);
            _clock.Advance(TimeSpan.FromMinutes(1));
        }
    }

    [Fact]
    public async Task The_route_shows_the_value_and_count_refuses_other_values_and_audits_each_change_once()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        Take(factory.Services.GetRequiredService<RunLeaseService>(), 1, 2);
        var audit = factory.Services.GetRequiredService<ControlPlaneAuditLog>();

        Assert.Equal(new ClaudeParallelLimitResponse(6, 2, 6, 1, 40, true),
            await http.GetFromJsonAsync<ClaudeParallelLimitResponse>(LimitPath));
        Assert.Equal(12, (await PutLimitAsync(http, 12)).Limit);

        foreach (var body in new[] { """{"limit":0}""", """{"limit":41}""", """{"limit":"8"}""", """{"limit":6.5}""", "{}" })
        {
            using var refused = await http.PutAsync(LimitPath, new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("from 1 to 40", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Equal(12, (await http.GetFromJsonAsync<ClaudeParallelLimitResponse>(LimitPath))!.Limit);
        }

        Assert.Equal(12, (await PutLimitAsync(http, 12)).Limit);
        var entry = Assert.Single(LimitAudits(audit));
        Assert.Equal(6, entry.Details!.Value.GetProperty("previous").GetInt32());
        Assert.Equal(12, entry.Details.Value.GetProperty("limit").GetInt32());

        Assert.Null((await PutLimitAsync(http, null)).Limit);
        var off = LimitAudits(audit)[0];
        Assert.Equal(2, LimitAudits(audit).Count);
        Assert.Equal(12, off.Details!.Value.GetProperty("previous").GetInt32());
        Assert.Equal(JsonValueKind.Null, off.Details.Value.GetProperty("limit").ValueKind);
    }

    [Fact]
    public async Task Only_a_principal_with_the_usage_cap_right_changes_the_value()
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
        var login = security.Login("owner", password, "claude-limit|test");
        owner.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={login.SessionToken}");
        owner.DefaultRequestHeaders.Add("X-CSRF-Token", login.CsrfToken);
        owner.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        viewer.DefaultRequestHeaders.Authorization = new("Bearer", security.CreateApiToken(
            new CreateApiTokenRequest("viewer", StudioRoles.Viewer, ["*"]), bootstrap.User.Id).Secret);
        var audit = factory.Services.GetRequiredService<ControlPlaneAuditLog>();

        using var denied = await viewer.PutAsJsonAsync(LimitPath, new { limit = 12 });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Empty(LimitAudits(audit));
        var view = await viewer.GetFromJsonAsync<ClaudeParallelLimitResponse>(LimitPath);
        Assert.Equal((6, false), (view!.Limit, view.CanChange));

        await PutLimitAsync(owner, 12);
        Assert.Contains(bootstrap.User.Id, Assert.Single(LimitAudits(audit)).Actor, StringComparison.Ordinal);
    }

    private static async Task<ClaudeParallelLimitResponse> PutLimitAsync(HttpClient http, int? limit)
    {
        using var response = await http.PutAsJsonAsync(LimitPath, new { limit });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ClaudeParallelLimitResponse>())!;
    }

    private static IReadOnlyList<ControlPlaneAuditEntry> LimitAudits(ControlPlaneAuditLog audit)
        => audit.ReadNewest(entry => entry.Operation == "claude-parallel-limit-set", 10);

    private static List<RunLeaseResponse> Take(RunLeaseService leases, int from, int to)
        => [.. Enumerable.Range(from, to - from + 1).Select(index =>
        {
            var held = Acquire(leases, $"CAP-{index}", index % 2 == 0 ? RunnerId : OtherRunnerId, Claude);
            Assert.True(held.Granted, held.Message);
            return held;
        })];

    private RunLeaseService Leases(ModelSelectionPolicyStore policy)
        => new(NullLogger<RunLeaseService>.Instance, NewAuthority(policy));

    private ModelSelectionPolicyStore NewPolicy()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace,
        }).Build();
        return new(config, new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config),
            new NoLedger());
    }

    private sealed class NoLedger : IModelSelectionLedger
    {
        public void Record(AgentStudio.TaskServer.Contracts.SelectionLedgerEntry entry) { }
    }
}
