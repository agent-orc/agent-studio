using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class DeployRecordEndpointTests : IDisposable
{
    private const string Route = "/api/operations/deploy-records";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "deploy-record-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new();
    private string HistoryPath => Path.Combine(_root, "deployments", "deploy-records.json");
    private DeployRecordReport Open => new()
    {
        Id = "server-update", StartedAtUtc = _clock.GetUtcNow(), ToCommit = new string('b', 40),
    };

    [Fact]
    public async Task Partial_rollout_and_recovery_evidence_round_trip_through_history()
    {
        var report = Open with
        {
            EndedAtUtc = Open.StartedAtUtc.AddSeconds(150), Outcome = "partial",
            Rollout = new("plan-64", "request-64", 150, "verified", "healthy", 30, "ownership-lost",
                new() { ["gate"] = Open.ToCommit }, [], "pending", null, null, null, null, null, "pending"),
        };
        await using var host = Factory();
        using var client = LocalClient(host);
        using var result = await client.PostAsJsonAsync(Route + "/import", new[] { report });
        result.EnsureSuccessStatusCode();
        var row = Assert.Single((await Page(client)).Items);
        Assert.Equal("partial", row.Outcome);
        Assert.Equal("ownership-lost", row.Rollout?.RollbackState);
        Assert.Equal(report.ToCommit, row.Rollout?.HostVersions?["gate"]);
        Assert.Equal("pending", row.Rollout?.FirstPostMergeReceipt);
    }

    [Fact]
    public async Task Server_only_deploy_keeps_its_kind_and_the_unchanged_versions_in_history()
    {
        await using var host = Factory();
        using var client = LocalClient(host);
        // The shape that studio-deploy --server-only sends.
        var report = new
        {
            id = "server-only", startedAtUtc = Open.StartedAtUtc, endedAtUtc = Open.StartedAtUtc.AddMinutes(10),
            fromCommit = new string('a', 40), toCommit = Open.ToCommit, outcome = "succeeded", kind = "server-only",
            unchangedVersions = new Dictionary<string, string> { ["frontend"] = new('a', 40), ["review-host"] = "unknown" },
        };
        using var saved = await client.PostAsJsonAsync(Route, report);
        saved.EnsureSuccessStatusCode();
        using var unknown = await client.PostAsJsonAsync(Route, Open with { Id = "other", Kind = "engine-only" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        var row = Assert.Single((await Page(client)).Items);
        Assert.Equal((DeployKinds.ServerOnly, report.fromCommit, report.toCommit), (row.Kind, row.FromCommit, row.ToCommit));
        Assert.Equal(report.unchangedVersions, row.UnchangedVersions);
    }

    [Fact]
    public async Task Only_workspace_operator_token_can_report_and_its_other_installation_writes_stay_forbidden()
    {
        await using var host = Factory(networked: true);
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("deploy-owner", "fixture password for deploys!", null));
        var reserve = RoutePermissionCatalog.Resolve("PUT", "/api/model-selection/policy/reserve")!.Permission;
        Assert.Equal(reserve, RoutePermissionCatalog.Resolve("POST", Route)!.Permission);
        Assert.Equal(reserve, RoutePermissionCatalog.Resolve("POST", Route + "/import")!.Permission);

        async Task Expect(HttpStatusCode status)
        {
            using var post = await client.PostAsJsonAsync(Route, Open);
            Assert.Equal(status, post.StatusCode);
            using var import = await client.PostAsJsonAsync(Route + "/import", new[] { Open });
            Assert.Equal(status, import.StatusCode);
        }
        string UseToken(string role, string project)
        {
            var (token, secret) = security.CreateApiToken(new(role, role, [project], null), owner.User.Id);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            return token.Id;
        }
        await Expect(HttpStatusCode.Unauthorized);
        UseToken(StudioRoles.Viewer, "*");
        await Expect(HttpStatusCode.Forbidden);
        UseToken(StudioRoles.Operator, "demo");
        await Expect(HttpStatusCode.Forbidden);
        using var scopedRead = await client.GetAsync(Route + "?project=demo");
        Assert.Equal(HttpStatusCode.Forbidden, scopedRead.StatusCode);
        var tokenId = UseToken(StudioRoles.Operator, "*");
        await Expect(HttpStatusCode.OK);
        using var reserveWrite = await client.PutAsJsonAsync("/api/model-selection/policy/reserve", new { points = 10 });
        Assert.Equal(HttpStatusCode.Forbidden, reserveWrite.StatusCode);
        var entries = host.Services.GetRequiredService<ControlPlaneAuditLog>()
            .ReadNewest(e => e.Stream == ControlPlaneAuditStreams.Operator && e.Operation.StartsWith("deploy-record."), 10);
        Assert.Equal(["requested", "reported"], entries.Where(e => e.Operation == "deploy-record.upsert")
            .OrderBy(e => e.Sequence).Select(e => e.Outcome));
        var replay = Assert.Single(entries, e => e.Operation == "deploy-record.import");
        Assert.Equal("reported", replay.Outcome);
        Assert.Equal(0, replay.Details!.Value.GetProperty("Imported").GetInt32());
        Assert.Equal(1, replay.Details.Value.GetProperty("Skipped").GetInt32());
        Assert.All(entries, e => Assert.Contains(tokenId, e.Actor));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_history_write_leaves_only_a_request_and_retry_reports_once(bool import)
    {
        await using var host = Factory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(sp => ActivatorUtilities.CreateInstance<DeployRecordStore>(sp,
                new FailOnceHistoryWriter(sp.GetRequiredService<IAtomicJsonFileWriter>())))));
        using var client = LocalClient(host);
        var report = Open;
        Task<HttpResponseMessage> Send() => import
            ? client.PostAsJsonAsync(Route + "/import", new[] { report })
            : client.PostAsJsonAsync(Route, report);
        var operation = import ? "deploy-record.import" : "deploy-record.upsert";
        var audit = host.Services.GetRequiredService<ControlPlaneAuditLog>();
        IEnumerable<string> Outcomes() => audit
            .ReadNewest(e => e.Stream == ControlPlaneAuditStreams.Operator && e.Operation == operation, 10)
            .OrderBy(e => e.Sequence).Select(e => e.Outcome);

        using var response = await Send();
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Empty((await Page(client)).Items);
        Assert.Equal(["requested"], Outcomes());

        using var retry = await Send();
        retry.EnsureSuccessStatusCode();
        if (import)
            Assert.Equal(new DeployRecordImport(1, 0), await retry.Content.ReadFromJsonAsync<DeployRecordImport>());
        Assert.Equal(report.Id, Assert.Single((await Page(client)).Items).Id);
        Assert.Equal(["requested", "requested", "reported"], Outcomes());
    }

    private sealed class FailOnceHistoryWriter(IAtomicJsonFileWriter writer) : IAtomicJsonFileWriter
    {
        private int _remainingFailures = 1;

        public void Write(string path, string content)
        {
            if (Interlocked.Exchange(ref _remainingFailures, 0) == 1)
                throw new IOException("Injected deploy history write failure.");
            writer.Write(path, content);
        }
    }

    [Fact]
    public async Task Open_record_crosses_two_hour_boundary_and_can_close_after_restart()
    {
        var open = Open;
        var step = new DeployRecordStep("build", open.StartedAtUtc, open.StartedAtUtc.AddMinutes(1), "succeeded");
        await using (var host = Factory())
        using (var client = LocalClient(host))
        {
            using var start = await client.PostAsJsonAsync(Route, open);
            start.EnsureSuccessStatusCode();
            using var update = await client.PostAsJsonAsync(Route, open with { Steps = [step] });
            update.EnsureSuccessStatusCode();
            _clock.Advance(TimeSpan.FromHours(2) - TimeSpan.FromSeconds(1));
            Assert.Equal("running", Assert.Single((await Page(client)).Items).Outcome);
            _clock.Advance(TimeSpan.FromSeconds(1));
            var unknown = Assert.Single((await Page(client)).Items);
            Assert.Equal("unknown-outcome", unknown.Outcome);
            Assert.Null(unknown.EndedAtUtc);
            Assert.Null(unknown.OutageSeconds);
            Assert.Null(unknown.CardsShipped);
            Assert.Equal(step, Assert.Single(unknown.Steps!));
        }
        await using var restarted = Factory();
        using var resumed = LocalClient(restarted);
        var closed = open with
        {
            EndedAtUtc = _clock.GetUtcNow(), Outcome = "rolled-back", OutageSeconds = 480, Steps = [step],
            ExternalAvailability = [new("server_switch", open.StartedAtUtc, open.StartedAtUtc.AddMinutes(2), 120, 0, 0)],
            HostConvergence = [new("server_switch", open.StartedAtUtc, open.StartedAtUtc.AddMinutes(2), 120)],
            Machines = ["host-a"], Components = ["api"], Version = "1.2", Note = "Previous API restored.",
        };
        using var finish = await resumed.PostAsJsonAsync(Route, closed);
        finish.EnsureSuccessStatusCode();
        using var delayedStart = await resumed.PostAsJsonAsync(Route, open);
        Assert.Equal(HttpStatusCode.Conflict, delayedStart.StatusCode);
        var row = Assert.Single((await Page(resumed)).Items);
        Assert.Equal("rolled-back", row.Outcome);
        Assert.Equal(480, row.OutageSeconds);
        // AGT-4548: client availability and host convergence are reported separately.
        Assert.Equal(closed.ExternalAvailability[0], Assert.Single(row.ExternalAvailability!));
        Assert.Equal(closed.HostConvergence[0], Assert.Single(row.HostConvergence!));
        Assert.Equal(closed.Note, row.Note);
        Assert.Equal(closed.Machines, row.Machines);
        Assert.Equal(closed.Components, row.Components);
        Assert.Equal(step, Assert.Single(row.Steps!));
        Assert.Null(row.CardsInRange);
        Assert.NotNull(row.CardRangeDetail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Submitted_notes_are_redacted_in_responses_and_on_disk_across_replays_and_restart(bool import)
    {
        var report = ReportWithNotes();
        await using (var host = Factory())
        using (var client = LocalClient(host))
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var response = import
                    ? await client.PostAsJsonAsync(Route + "/import", new[] { report })
                    : await client.PostAsJsonAsync(Route, report);
                response.EnsureSuccessStatusCode();
                if (import)
                    Assert.Equal(new DeployRecordImport(1 - attempt, attempt),
                        await response.Content.ReadFromJsonAsync<DeployRecordImport>());
                else
                    AssertRedactedNotes(report, (await response.Content.ReadFromJsonAsync<DeployRecord>())!);
                AssertRedactedNotes(report, Assert.Single((await Page(client)).Items));
                AssertRedactedNotes(report, Assert.Single(JsonSerializer.Deserialize<DeployRecord[]>(
                    await File.ReadAllTextAsync(HistoryPath), JsonSerializerOptions.Web)!));
            }
        }
        await using var restarted = Factory();
        using var resumed = LocalClient(restarted);
        AssertRedactedNotes(report, Assert.Single((await Page(resumed)).Items));
    }

    [Fact]
    public async Task History_masks_notes_in_existing_rows_and_the_next_write_persists_the_mask()
    {
        var report = ReportWithNotes();
        Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
        var original = JsonSerializer.Serialize(new[] { report }, JsonSerializerOptions.Web);
        await File.WriteAllTextAsync(HistoryPath, original);

        await using var host = Factory();
        using var client = LocalClient(host);
        AssertRedactedNotes(report, Assert.Single((await Page(client)).Items));
        Assert.Equal(original, await File.ReadAllTextAsync(HistoryPath));

        using var response = await client.PostAsJsonAsync(Route, Open with
        {
            Id = "next-deploy", StartedAtUtc = report.StartedAtUtc.AddHours(1),
        });
        response.EnsureSuccessStatusCode();
        var stored = JsonSerializer.Deserialize<DeployRecord[]>(await File.ReadAllTextAsync(HistoryPath), JsonSerializerOptions.Web)!;
        AssertRedactedNotes(report, Assert.Single(stored, row => row.Id == report.Id));
        var next = Assert.Single(stored, row => row.Id == "next-deploy");
        Assert.Null(next.Steps);
        Assert.Null(next.Note);
    }

    private DeployRecordReport ReportWithNotes()
    {
        var report = Open;
        var marker = "gh" + "p_" + Guid.NewGuid().ToString("N");
        return report with
        {
            EndedAtUtc = report.StartedAtUtc.AddMinutes(4),
            Outcome = "succeeded",
            Note = $"Retry after upstream timeout. Diagnostic used {marker} before reconnecting.",
            Steps =
            [
                new("probe", report.StartedAtUtc, report.StartedAtUtc.AddMinutes(1), "failed",
                    $"Probe timed out. password={Guid.NewGuid():N} elapsed=30s"),
                new("retry", Note: "Probe passed after reconnecting."),
                new("finish"),
            ],
        };
    }

    private static void AssertRedactedNotes(DeployRecordReport report, DeployRecord row)
    {
        Assert.Equal(report.Id, row.Id);
        Assert.Equal(report.ToCommit, row.ToCommit);
        Assert.Equal(report.StartedAtUtc, row.StartedAtUtc);
        Assert.Equal(report.EndedAtUtc, row.EndedAtUtc);
        Assert.Equal(report.Outcome, row.Outcome);
        Assert.Equal("Retry after upstream timeout. Diagnostic used [REDACTED_CREDENTIAL] before reconnecting.", row.Note);
        Assert.Equal(new[]
        {
            report.Steps![0] with { Note = "Probe timed out. password=[REDACTED] elapsed=30s" },
            report.Steps[1],
            report.Steps[2],
        }, row.Steps);
    }

    [Fact]
    public async Task Import_is_atomic_and_idempotent_across_ids_offsets_and_SHA_case_and_pages_newest_first()
    {
        await using var host = Factory();
        using var client = LocalClient(host);
        var first = Open;
        var second = first with { Id = "retry", StartedAtUtc = first.StartedAtUtc.AddMinutes(2) };
        var alias = first with
        {
            Id = "archive-line-1", ToCommit = first.ToCommit.ToUpperInvariant(),
            StartedAtUtc = first.StartedAtUtc.ToOffset(TimeSpan.FromHours(1)),
        };
        async Task<DeployRecordImport?> Import(params DeployRecordReport[] records)
        {
            using var result = await client.PostAsJsonAsync(Route + "/import", records);
            result.EnsureSuccessStatusCode();
            return await result.Content.ReadFromJsonAsync<DeployRecordImport>();
        }
        Assert.Equal(new DeployRecordImport(2, 1), await Import(first, second, alias));
        var audit = host.Services.GetRequiredService<ControlPlaneAuditLog>();
        var completed = Assert.Single(audit.ReadNewest(e => e.Stream == ControlPlaneAuditStreams.Operator
            && e.Operation == "deploy-record.import" && e.Outcome == "reported", 10));
        var details = completed.Details!.Value;
        Assert.Equal(2, details.GetProperty("Imported").GetInt32());
        Assert.Equal(1, details.GetProperty("Skipped").GetInt32());
        Assert.Equal([first.Id, second.Id], details.GetProperty("Ids").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(new DeployRecordImport(0, 3), await Import(alias, first, second));
        Assert.Equal(second.Id, Assert.Single((await Page(client, "?limit=1")).Items).Id);
        var tail = await Page(client, "?offset=1&limit=1");
        Assert.Equal(2, tail.Total);
        Assert.Equal(first.Id, Assert.Single(tail.Items).Id);
        var third = first with { Id = "third", StartedAtUtc = first.StartedAtUtc.AddHours(1) };
        using var conflict = await client.PostAsJsonAsync(Route + "/import", new[] { third, third with { Id = first.Id, ToCommit = new string('a', 40) } });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var invalid = await client.PostAsJsonAsync(Route + "/import", new[] { third, third with { OutageSeconds = -1 } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(2, (await Page(client)).Total);
    }

    [Fact]
    public async Task Invalid_reports_are_rejected_before_writing_history_or_audit()
    {
        await using var host = Factory();
        using var client = LocalClient(host);
        var row = Open;
        foreach (var invalid in new[]
        {
            row with { Id = "" }, row with { StartedAtUtc = default }, row with { ToCommit = "main" },
            row with { FromCommit = "bad" }, row with { Outcome = "succeeded" }, row with { EndedAtUtc = row.StartedAtUtc },
            row with { Outcome = "unknown-outcome" }, row with { OutageSeconds = -2 },
            row with { EndedAtUtc = row.StartedAtUtc.AddSeconds(-1), Outcome = "rolled-back" },
            row with { Steps = [null!] }, row with { Steps = [new("check", row.StartedAtUtc.AddSeconds(-1))] },
            row with { Machines = [" "] },
            row with { ExternalAvailability = [new("server_switch", row.StartedAtUtc, row.StartedAtUtc, 1, 2, 0)] },
            row with { ExternalAvailability = [new("", row.StartedAtUtc, row.StartedAtUtc, 1, 0, 0)] },
            row with { HostConvergence = [new("server_switch", row.StartedAtUtc, row.StartedAtUtc, -1)] },
        })
        {
            using var response = await client.PostAsJsonAsync(Route, invalid);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        using var badPage = await client.GetAsync(Route + "?offset=-1");
        Assert.Equal(HttpStatusCode.BadRequest, badPage.StatusCode);
        Assert.Empty((await Page(client)).Items);
        Assert.Empty(host.Services.GetRequiredService<ControlPlaneAuditLog>().ReadNewest(e => e.Operation.StartsWith("deploy-record."), 10));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Shipped_cards_come_from_distinct_integration_subjects_in_the_exact_repository_range()
    {
        using var repo = new CheckoutFileFixture("deploy-range");
        string Commit(string subject)
        {
            CheckoutFileFixture.Git(repo.Root, "commit", "--allow-empty", "-qm", subject);
            return CheckoutFileFixture.Git(repo.Root, "rev-parse", "HEAD").Trim();
        }
        var from = Commit("Integrate DEMO-1: baseline");
        Commit("Integrate DEMO-2: first delivery mentioning DEMO-8");
        Commit("docs: refer to DEMO-7");
        Commit("merge-recut(DEMO-2): retried delivery");
        Commit("merge(DEMO-3): other delivery");
        Commit("Integrate DEMO-5: third delivery");
        var to = Commit("Integrate DEMO-6: fourth delivery");
        Commit("Integrate DEMO-4: after target");
        await using var host = Factory(repository: repo.Root);
        using var client = LocalClient(host);
        var report = Open with { FromCommit = from, ToCommit = to, EndedAtUtc = _clock.GetUtcNow(), Outcome = "succeeded" };
        var projectRoute = "/api/projects/demo/deploy/records";
        report = report with { EnvironmentId = "stage" };
        using var post = await client.PostAsJsonAsync(projectRoute, report);
        post.EnsureSuccessStatusCode();
        var shipped = Assert.Single((await Page(client)).Items).CardsShipped;
        Assert.NotNull(shipped);
        Assert.Equal(["DEMO-2", "DEMO-3", "DEMO-5", "DEMO-6"], shipped);
        using var correction = await client.PostAsJsonAsync(projectRoute, report with { Note = "Corrected" });
        correction.EnsureSuccessStatusCode();
        var corrected = Assert.Single((await Page(client)).Items);
        Assert.Equal("Corrected", corrected.Note);
        Assert.Equal(shipped, corrected.CardsInRange);
        using var unknown = await client.PostAsJsonAsync(projectRoute, report with { FromCommit = new string('e', 40) });
        unknown.EnsureSuccessStatusCode();
        Assert.Null(Assert.Single((await Page(client)).Items).CardsShipped);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [Trait("Category", "MachineBound")]
    public async Task Net_change_cards_are_resolved_in_range_order(bool trailer, bool mergeTip)
    {
        using var repo = new CheckoutFileFixture("deploy-net-change");
        string Git(params string[] args) => CheckoutFileFixture.Git(repo.Root, args);
        string Commit(string message)
        {
            Git("commit", "--allow-empty", "-qm", message);
            return Git("rev-parse", "HEAD").Trim();
        }

        // A task trailer on develop must not be attributed to the delivery.
        var from = Commit("base\n\nAgent-Studio-Task: DEMO-1");
        Git("checkout", "-qb", "delivery");
        Commit("own work\n\nAgent-Studio-Task: DEMO-3");
        Git("checkout", "-q", "main");
        Commit("Integrate DEMO-2: normal delivery");
        Commit("develop work\n\nAgent-Studio-Task: DEMO-99");
        Git("checkout", "-q", "delivery");
        if (mergeTip) Git("merge", "--no-ff", "-m", "Merge develop", "main");
        var source = Git("rev-parse", "HEAD").Trim();
        Git("checkout", "-q", "main");
        var message = $"Integrate net change from {source[..8]}";
        if (trailer) message += $"\n\nAgent-Studio-Net-Change-Of: {source}";
        var to = Commit(message);

        await using var host = Factory(repository: repo.Root);
        using var client = LocalClient(host);
        var report = Open with { FromCommit = from, ToCommit = to, EndedAtUtc = _clock.GetUtcNow(), Outcome = "succeeded" };
        // Seed the exact legacy format, with the original incomplete card list.
        Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
        await File.WriteAllTextAsync(HistoryPath, JsonSerializer.Serialize(new[]
        {
            new { report.Id, report.StartedAtUtc, report.EndedAtUtc, report.FromCommit, report.ToCommit, report.Outcome, CardsInRange = new[] { "DEMO-2" } },
        }, JsonSerializerOptions.Web));
        using var response = await client.PostAsJsonAsync(Route, report);
        response.EnsureSuccessStatusCode();
        var row = Assert.Single((await Page(client)).Items);
        Assert.Equal(["DEMO-2", "DEMO-3"], row.CardsInRange);
        Assert.Equal(row.CardsInRange, row.CardsShipped);
        Assert.Null(row.CardRangeDetail);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Unresolvable_net_changes_keep_other_cards_and_retry_when_source_arrives()
    {
        using var repo = new CheckoutFileFixture("deploy-net-missing");
        using var sourceRepo = new CheckoutFileFixture("deploy-source");
        string Git(params string[] args) => CheckoutFileFixture.Git(repo.Root, args);
        string Commit(string message)
        {
            Git("commit", "--allow-empty", "-qm", message);
            return Git("rev-parse", "HEAD").Trim();
        }
        var from = Commit("base\n\nAgent-Studio-Task: DEMO-1");
        Git("checkout", "-qb", "unlabelled");
        var unlabelled = Commit("work without a card");
        Git("checkout", "-q", "main");
        Commit("Integrate DEMO-2: normal delivery");
        CheckoutFileFixture.Git(sourceRepo.Root, "fetch", repo.Root, from);
        CheckoutFileFixture.Git(sourceRepo.Root, "checkout", "-qb", "delivery", "FETCH_HEAD");
        CheckoutFileFixture.Git(sourceRepo.Root, "commit", "--allow-empty", "-qm", "work\n\nAgent-Studio-Task: DEMO-3");
        var source = CheckoutFileFixture.Git(sourceRepo.Root, "rev-parse", "HEAD").Trim();
        var missing = Commit($"Integrate net change from {source[..8]}\n\nAgent-Studio-Net-Change-Of: {source}");
        var noKey = Commit($"Integrate net change from {unlabelled[..8]}");
        var to = Commit("Integrate DEMO-4: later delivery");

        await using var host = Factory(repository: repo.Root);
        using var client = LocalClient(host);
        var report = Open with { FromCommit = from, ToCommit = to, EndedAtUtc = _clock.GetUtcNow(), Outcome = "succeeded" };
        using var response = await client.PostAsJsonAsync(Route, report);
        response.EnsureSuccessStatusCode();
        var row = Assert.Single((await Page(client)).Items);
        Assert.Equal(["DEMO-2", "DEMO-4"], row.CardsInRange);
        Assert.Contains("2 net change", row.CardRangeDetail);
        Assert.Contains(missing[..8], row.CardRangeDetail);
        Assert.Contains(noKey[..8], row.CardRangeDetail);

        Git("fetch", sourceRepo.Root, source);
        using var replay = await client.PostAsJsonAsync(Route, report);
        replay.EnsureSuccessStatusCode();
        row = Assert.Single((await Page(client)).Items);
        Assert.Equal(["DEMO-2", "DEMO-3", "DEMO-4"], row.CardsInRange);
        Assert.Contains("1 net change", row.CardRangeDetail);
        Assert.Contains(noKey[..8], row.CardRangeDetail);
        Assert.DoesNotContain(missing[..8], row.CardRangeDetail);
    }

    [Fact]
    public async Task Missing_running_version_warning_appears_after_thirty_minutes_and_clears()
    {
        var artifact = new AgentStudio.Runtime.ReleaseArtifactIdentity("fixture", "1.2", "fixture", Open.ToCommit, "fixture");
        var identity = new AgentStudio.Runtime.BuildIdentity(1, "Studio", "fixture", "1.2", Open.ToCommit,
            false, _clock.GetUtcNow(), "fixture", artifact, artifact);
        await using var host = Factory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<AgentStudio.Runtime.BuildIdentity>();
            services.AddSingleton(identity);
        }));
        using var client = LocalClient(host);
        Assert.Null((await Page(client)).MissingRecordVersion);
        _clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(identity.Version, (await Page(client)).MissingRecordVersion);
        using var response = await client.PostAsJsonAsync(Route, Open with
        {
            Version = identity.Version, Outcome = "succeeded", EndedAtUtc = _clock.GetUtcNow(),
        });
        response.EnsureSuccessStatusCode();
        Assert.Null((await Page(client)).MissingRecordVersion);
    }

    private static HttpClient LocalClient(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    private static async Task<DeployRecordPage> Page(HttpClient client, string query = "")
        => (await client.GetFromJsonAsync<DeployRecordPage>(Route + query))!;

    private WebApplicationFactory<Program> Factory(bool networked = false, string? repository = null)
    {
        var watch = Path.Combine(_root, "projects", "demo");
        Directory.CreateDirectory(watch);
        return new TestHostFactory { SharedStateRoot = Path.Combine(_root, "state") }.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root, ["Security:Profile"] = networked ? "networked" : "local",
                ["AllowedHosts"] = "*", ["WatchPaths:0:Name"] = "demo", ["WatchPaths:0:Path"] = watch,
                ["WatchPaths:0:RootPath"] = repository ?? watch, ["WatchPaths:0:RepositoryPath"] = repository ?? watch,
                ["InstanceDeploy:SourceProject"] = "demo",
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
            });
        });
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
