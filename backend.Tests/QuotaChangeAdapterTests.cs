using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Operator;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Projects;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class QuotaChangeAdapterTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 27, 6, 45, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = new(2026, 11, 27, 21, 52, 0, TimeSpan.Zero);
    private static readonly string Account = ProviderAccountDigest.Create("codex", "quota-fixture");
    private static readonly string OtherAccount = ProviderAccountDigest.Create("codex", "second-fixture");
    private const string Owner = "owner";
    private const string PathPrefix = "/api/cli/quota/changes";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"quota-changes-{Guid.NewGuid():N}");
    private readonly Clock _clock = new(Start);
    private readonly FakePolicy _policy = new();
    private readonly Evidence _evidence = new();
    private readonly IConfiguration _config;
    private readonly ModelSelectionLedger _ledger;
    private readonly QuotaChangeAdapter _adapter;

    public QuotaChangeAdapterTests()
    {
        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
        _ledger = new(_config, _clock);
        _adapter = new(_policy, _evidence, _ledger, _clock);
        Observe();
    }

    [Fact]
    public void Reserve_and_cap_need_distinct_current_acknowledgements_and_obey_limits()
    {
        var reserve = _adapter.Preview(Input("reserve", 0), Owner);
        var cap = _adapter.Preview(Input("cap", 99), Owner);
        Assert.Equal("installation", reserve.Plan.Scope);
        Assert.Equal(10, reserve.Plan.Baseline.Points);
        Assert.Equal(0, reserve.Plan.Requested.Points);
        Assert.Equal(85, reserve.Plan.Before.RegularWorkCapPercent);
        Assert.Equal(95, reserve.Plan.After.RegularWorkCapPercent);
        Assert.Equal("subscription-window", cap.Plan.Scope);
        Assert.Equal(10, _policy.Get().ShortStepReservePoints);

        Refuses("exact-acknowledgement-required", () => _adapter.Acknowledge(reserve.Plan.Id, new(cap.ApprovalDigest), Owner));
        var applied = Acknowledge(reserve);
        Assert.Equal(1, applied.Request.Applied!.PolicyRevision);
        Assert.Equal(0, _policy.Get().ShortStepReservePoints);
        Assert.Equal(95, _policy.Get().CapFor("codex", "Weekly", Account));
        Assert.Equal(applied, Acknowledge(reserve));

        Refuses("policy-revision-changed", () => Acknowledge(cap));
        Refuses("overlapping-quota-change-active", () => _adapter.Preview(Input("cap", 99), Owner));
        Refuses("invalid-quota-setting", () => _adapter.Preview(Input("reserve", 51), Owner));
        Refuses("invalid-quota-setting", () => _adapter.Preview(Input("cap", 101), Owner));
        Refuses("invalid-quota-setting", () => _adapter.Preview(Input("cap", 0), Owner));
        Refuses("invalid-quota-setting", () => _adapter.Preview(Input("reserve", 0) with { UseBy = Start.AddHours(1) }, Owner));
        Refuses("unsupported-quota-field", () => _adapter.Preview(Input("unpaced", null), Owner));
        Assert.Equal(1, _policy.Get().Revision);
    }

    [Fact]
    public void Independently_acknowledged_restore_is_idempotent_and_reports_observed_starts()
    {
        var original = _adapter.Preview(Input("reserve", 0), Owner);
        Acknowledge(original);
        Refuses("quota-restore-not-due", () => _adapter.PreviewRestore(original.Plan.Id, Restore(), Owner));
        _clock.At = Start.AddMinutes(2);
        foreach (var subscription in new[] { Account, OtherAccount })
        {
            var selection = new ModelSelectionEvent
            {
                Kind = "selected", Consumer = "coding", At = _clock.At.AddSeconds(-1),
                From = new("codex", null, null), To = new("codex", null, null),
                AccountQuota = new(new("codex", subscription, "binding"), null, null),
            };
            _ledger.Append(selection);
            _ledger.RecordCodingStart(selection.Id, _clock.At.UtcDateTime);
            _ledger.RecordCodingStart(selection.Id, _clock.At.UtcDateTime);
        }
        _clock.At = original.Plan.Deadline;
        Observe();

        var pending = Assert.Single(_adapter.RestoreRequests());
        Assert.Equal($"quota-restore:{original.Plan.Id:N}", pending.Name);
        Assert.Equal("quota-restore-confirmation-required", pending.Reason);
        var beforeRestore = _adapter.Read(original.Plan.Id);
        Assert.Equal(3, beforeRestore.PlannedStarts);
        Assert.Equal(1, beforeRestore.ObservedStarts);
        Assert.Equal("codex", beforeRestore.Request.Plan.Window.Provider);
        Assert.Equal(Reset, beforeRestore.Request.Plan.Window.ResetAt);

        var restoration = _adapter.PreviewRestore(original.Plan.Id, Restore(), Owner).Request;
        Assert.Equal(original.Plan.Id, restoration.Plan.Restores);
        Assert.Equal(0, restoration.Plan.Baseline.Points);
        Assert.Equal(10, restoration.Plan.Requested.Points);
        Assert.Equal(1, restoration.Plan.PolicyRevision);
        Refuses("exact-acknowledgement-required", () =>
            _adapter.Acknowledge(restoration.Plan.Id, new(original.ApprovalDigest), Owner));
        Assert.Equal(0, _policy.Get().ShortStepReservePoints);

        var restored = Acknowledge(restoration);
        Assert.Equal(restored, Acknowledge(restoration));
        Assert.Equal(2, _policy.Get().Revision);
        Assert.Equal(10, _policy.Get().ShortStepReservePoints);
        Assert.Equal(restoration.Plan.Id, _adapter.Read(original.Plan.Id).RestoredBy);
        Assert.Empty(_adapter.RestoreRequests());
    }

    [Fact]
    public void Reserve_past_its_deadline_still_fences_a_cap_until_restored()
    {
        var reserve = _adapter.Preview(Input("reserve", 0), Owner);
        Acknowledge(reserve);
        _clock.At = reserve.Plan.Deadline.AddMinutes(1);
        Observe();
        var later = Input("cap", 99) with { Deadline = _clock.At.AddMinutes(5) };
        Refuses("overlapping-quota-change-active", () => _adapter.Preview(later, Owner));
        Assert.Equal(95, _policy.Get().CapFor("codex", "Weekly", Account, Reset));

        var restoration = _adapter.PreviewRestore(reserve.Plan.Id, Restore(), Owner).Request;
        Acknowledge(restoration);
        Assert.Equal(10, _policy.Get().ShortStepReservePoints);
        var cap = _adapter.Preview(later with { RequestId = Guid.NewGuid() }, Owner);
        Assert.Equal(3, Acknowledge(cap).Request.Applied!.PolicyRevision);
    }

    [Fact]
    public void Unrelated_settings_edit_keeps_the_reserve_fence_and_its_restore()
    {
        var reserve = _adapter.Preview(Input("reserve", 0), Owner);
        Acknowledge(reserve);
        _policy.Transact(policy => (ModelSelectionPolicyStore.WithCap(policy, "claude", "5h", null, 90, null)
            with { Revision = policy.Revision + 1 }, true));
        Refuses("overlapping-quota-change-active", () => _adapter.Preview(Input("cap", 99), Owner));

        _clock.At = reserve.Plan.Deadline;
        Observe();
        var restoration = _adapter.PreviewRestore(reserve.Plan.Id, Restore(), Owner).Request;
        Assert.Equal(reserve.Plan.Id, restoration.Plan.Restores);
        Acknowledge(restoration);
        Assert.Equal(10, _policy.Get().ShortStepReservePoints);
        Assert.Empty(_adapter.RestoreRequests());
    }

    [Fact]
    public void Subscription_cap_applies_only_to_its_approved_window()
    {
        var cap = _adapter.Preview(Input("cap", 99), Owner);
        Acknowledge(cap);
        Assert.Equal(99, _policy.Get().CapFor("codex", "Weekly", Account, Reset));
        Assert.Equal(95, _policy.Get().CapFor("codex", "Weekly", Account, Reset.AddDays(7)));
        Assert.Equal(95, _policy.Get().CapFor("codex", "Weekly", Account));

        _clock.At = Reset;
        Observe(Reset.AddDays(7));
        var reserve = _adapter.Preview(Input("reserve", 0) with { Window = new("codex", Account, "Weekly", Reset.AddDays(7)),
            Deadline = Reset.AddMinutes(5) }, Owner);
        Assert.Equal(2, Acknowledge(reserve).Request.Applied!.PolicyRevision);
    }

    [Fact]
    public void Unrestorable_reserve_stops_fencing_but_keeps_its_named_restore_request()
    {
        var reserve = _adapter.Preview(Input("reserve", 0), Owner);
        Acknowledge(reserve);
        _clock.At = Reset;
        Observe(Reset.AddDays(7));
        var next = Input("reserve", 10) with { Window = new("codex", Account, "Weekly", Reset.AddDays(7)),
            Deadline = Reset.AddMinutes(5) };
        Assert.Equal(2, Acknowledge(_adapter.Preview(next, Owner)).Request.Applied!.PolicyRevision);
        Assert.Equal(10, _policy.Get().ShortStepReservePoints);
        var pending = Assert.Single(_adapter.RestoreRequests());
        Assert.Equal(reserve.Plan.Id, pending.ChangeId);
        Assert.Contains(pending.Reason, new[] { "quota-window-changed", "policy-revision-changed" });
    }

    [Theory]
    [InlineData("quota-window-changed")]
    [InlineData("policy-revision-changed")]
    [InlineData("fresh-quota-evidence-required")]
    [InlineData("quota-evidence-changed")]
    public void A_pending_restore_cannot_overwrite_a_reset_new_instruction_or_changed_evidence(string refusal)
    {
        var original = _adapter.Preview(Input("reserve", 0), Owner);
        Acknowledge(original);
        _clock.At = original.Plan.Deadline;
        Observe();
        var restoration = _adapter.PreviewRestore(original.Plan.Id, Restore(), Owner).Request;
        switch (refusal)
        {
            case "quota-window-changed":
                _clock.At = Reset;
                Observe(Reset.AddDays(7));
                break;
            case "policy-revision-changed":
                _policy.Transact(policy => (policy with { ShortStepReservePoints = 4, Revision = 2 }, true));
                break;
            case "fresh-quota-evidence-required":
                _clock.At = _clock.At.AddMinutes(11);
                break;
            case "quota-evidence-changed":
                _clock.At = _clock.At.AddSeconds(1);
                Observe();
                break;
        }
        var result = Acknowledge(restoration);
        Assert.Equal(original.Plan.Id, result.Request.Plan.Id);
        Assert.Equal(refusal, result.RestoreRequest?.Reason);
        Assert.Equal(refusal, _adapter.Read(restoration.Plan.Id).Request.Refusal?.Reason);
        Assert.Equal(refusal == "policy-revision-changed" ? 4 : 0, _policy.Get().ShortStepReservePoints);
    }

    [Fact]
    public void Fresh_use_by_target_uses_existing_math_and_strict_cap()
    {
        var request = Input("pace-target", null) with { UseBy = Start.AddMinutes(4) };
        var first = _adapter.Preview(request, Owner);
        var plan = first.Plan;
        Assert.Equal("provider-window", plan.Scope);
        Assert.Equal("useBy", plan.After.Pace.Mode);
        Assert.Equal(request.UseBy, plan.After.Pace.UseBy);
        Assert.Equal(SelectionQuotaMath.Project(_evidence.Report.Snapshots[0].Windows[0], Start.UtcDateTime,
            85, plan.After.Pace)?.AllowedPct, plan.After.AllowedPercent);
        Assert.False(plan.After.StrictCapReached);
        Assert.True(plan.After.RegularWorkCapReached);
        _clock.At = Start.AddSeconds(1);
        Observe();
        Refuses("quota-evidence-changed", () => Acknowledge(first));
        Acknowledge(_adapter.Preview(request with { RequestId = Guid.NewGuid() }, Owner));
        Assert.Equal(plan.After.Pace, _policy.Get().PaceFor("codex", "Weekly"));

        _evidence.Report.Snapshots.Add(_evidence.Report.Snapshots[0] with { SubscriptionKey = OtherAccount });
        _clock.At = plan.Deadline;
        Refuses("fresh-quota-evidence-required", () => _adapter.Preview(request with
            { RequestId = Guid.NewGuid(), UseBy = Start.AddMinutes(8), Deadline = Start.AddMinutes(9) }, Owner));
    }

    [Fact]
    public void Account_cap_is_durable_and_an_uncertain_response_replays_the_same_revision()
    {
        var writer = new FailingWriter();
        ModelSelectionPolicyStore OpenPolicy() => new(_config,
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, _config),
            new LoggingModelSelectionLedger(NullLogger<LoggingModelSelectionLedger>.Instance, _config), writer);

        var policy = OpenPolicy();
        var caps = new CliQuotaCapsService(NullLogger<CliQuotaCapsService>.Instance, _config, policy);
        var adapter = new QuotaChangeAdapter(policy, _evidence, _ledger, _clock);
        var change = adapter.Preview(Input("cap", 90), Owner);
        Assert.Equal(95, caps.GetCap("codex", "Weekly", Account));
        writer.Failure = "before";
        Assert.Throws<IOException>(() => adapter.Acknowledge(change.Plan.Id, new(change.ApprovalDigest), Owner));
        Assert.Equal(0, policy.Get().Revision);
        Assert.Equal(95, caps.GetCap("codex", "Weekly", Account));
        writer.Failure = "after";
        Assert.Throws<DirectoryDurabilityException>(() => adapter.Acknowledge(change.Plan.Id, new(change.ApprovalDigest), Owner));

        var reloaded = OpenPolicy();
        var reopened = new QuotaChangeAdapter(reloaded, _evidence, _ledger, _clock);
        Assert.Equal(1, reopened.Acknowledge(change.Plan.Id, new(change.ApprovalDigest), Owner).Request.Applied!.PolicyRevision);
        var snapshot = _evidence.Report.Snapshots[0];
        Assert.Equal(90, caps.GetCap("codex", "Weekly", Account, Reset.UtcDateTime));
        Assert.True(caps.Evaluate(snapshot).Blocked);
        Assert.False(caps.Evaluate(snapshot with { SubscriptionKey = OtherAccount }).Blocked);
        Assert.False(caps.Evaluate(snapshot with { Windows =
            [snapshot.Windows[0] with { ResetAt = Reset.AddDays(7).UtcDateTime }] }).Blocked);
        Assert.Equal(10, reloaded.Get().ShortStepReservePoints);
        Assert.DoesNotContain("quotaChanges", JsonSerializer.Serialize(reloaded.Get(), new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        _clock.At = change.Plan.Deadline;
        Observe();
        var restore = reopened.PreviewRestore(change.Plan.Id, Restore(), Owner).Request;
        reopened.Acknowledge(restore.Plan.Id, new(restore.ApprovalDigest), Owner);
        Assert.Null(reloaded.Get().ConfiguredCap("codex", "Weekly", Account));
        Assert.Equal(95, reloaded.Get().CapFor("codex", "Weekly", Account));
    }

    [Fact]
    public async Task Cli_route_rejects_non_local_authority_and_combined_fields_then_runs_exact_confirmation()
    {
        var peer = new Peer { Address = IPAddress.Parse("192.0.2.1") };
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Test")
            .ConfigureAppConfiguration((_, configuration) => configuration.AddConfiguration(_config)
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Security:Profile"] = SecurityProfiles.Local }))
            .ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(peer);
                services.RemoveAll<QuotaChangeAdapter>();
                services.AddSingleton(_adapter);
            }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var input = Input("reserve", 0);
        using var unauthorized = await client.PostAsJsonAsync(PathPrefix, input);
        Assert.Equal(HttpStatusCode.Forbidden, unauthorized.StatusCode);

        peer.Address = IPAddress.Loopback;
        using var combined = await client.PostAsJsonAsync(PathPrefix, new
        {
            input.RequestId, input.Field, input.Window, input.Points, input.Deadline, input.Reason, capPercent = 99
        });
        Assert.Equal(HttpStatusCode.BadRequest, combined.StatusCode);
        using var preview = await client.PostAsJsonAsync(PathPrefix, input);
        preview.EnsureSuccessStatusCode();
        var request = (await preview.Content.ReadFromJsonAsync<QuotaChangeRecord>())!;
        Assert.Equal(10, _policy.Get().ShortStepReservePoints);
        using var acknowledged = await client.PostAsJsonAsync($"{PathPrefix}/{request.Plan.Id}/acknowledge",
            new QuotaChangeAcknowledgement(request.ApprovalDigest));
        acknowledged.EnsureSuccessStatusCode();
        Assert.Equal(0, _policy.Get().ShortStepReservePoints);
        Assert.Equal("local-installation-operator",
            (await acknowledged.Content.ReadFromJsonAsync<QuotaChangeReceipt>())!.Request.Applied!.AcknowledgedBy);
    }

    private QuotaChangeReceipt Acknowledge(QuotaChangeRecord record) =>
        _adapter.Acknowledge(record.Plan.Id, new(record.ApprovalDigest), Owner);

    private static QuotaChangeInput Input(string field, int? points) => new(Guid.NewGuid(), field,
        new("codex", Account, "Weekly", Reset), points, null, Start.AddMinutes(5), "Overnight spend request", 3);
    private static QuotaRestoreInput Restore() => new(Guid.NewGuid(), "Restore the confirmed baseline");

    private void Observe(DateTimeOffset? reset = null) => _evidence.Report = new()
    {
        At = _clock.At.UtcDateTime, TtlSeconds = 600, Snapshots =
        [
            new() { CliType = "codex", SubscriptionKey = Account, Source = "host /status", FetchedAt = _clock.At.UtcDateTime,
                Windows = [new() { Label = "Weekly", UsedPct = 94, ResetAt = (reset ?? Reset).UtcDateTime }] },
        ],
    };

    private static void Refuses(string reason, Action operation) =>
        Assert.Equal(reason, Assert.Throws<OperatorAdmissionException>(operation).Code);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class Clock(DateTimeOffset at) : TimeProvider
    {
        internal DateTimeOffset At { get; set; } = at;
        public override DateTimeOffset GetUtcNow() => At;
    }

    private sealed class FakePolicy : IQuotaChangePolicyStore
    {
        private ModelSelectionPolicy _current = new();
        private readonly object _gate = new();
        public ModelSelectionPolicy Get()
        {
            lock (_gate) return _current;
        }

        public T Transact<T>(Func<ModelSelectionPolicy, (ModelSelectionPolicy? Update, T Result)> change)
        {
            lock (_gate)
            {
                var (update, result) = change(_current);
                if (update is not null) _current = update;
                return result;
            }
        }
    }

    private sealed class Evidence : IQuotaChangeEvidence
    {
        internal QuotaReport Report { get; set; } = new();
        public T WithReport<T>(Func<QuotaReport, T> action) => action(Report);
    }

    private sealed class FailingWriter : IAtomicJsonFileWriter
    {
        internal string? Failure { get; set; }
        public void Write(string path, string content)
        {
            var failure = Failure;
            Failure = null;
            if (failure == "before") throw new IOException("Fixture failed before rename.");
            new AtomicJsonFileWriter().Write(path, content);
            if (failure == "after") throw new DirectoryDurabilityException(path, System.IO.Path.GetDirectoryName(path)!, "fsync", 5);
        }
    }

    private sealed class Peer : IStartupFilter
    {
        internal IPAddress Address { get; set; } = IPAddress.Loopback;
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, continuation) =>
            {
                context.Connection.RemoteIpAddress = Address;
                return continuation(context);
            });
            next(app);
        };
    }
}
