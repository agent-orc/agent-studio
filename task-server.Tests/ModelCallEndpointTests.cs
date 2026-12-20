using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using AgentStudio.TestSupport;
using Xunit;

namespace TaskServer.Tests;

public abstract partial class ModelCallEndpointTestBase
{
    private protected static HttpClient Client(WebApplicationFactory<Program> factory, string? credential)
    {
        var client = StudioTestClient.Create(factory);
        if (credential is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return client;
    }

    private protected static async Task<string> ProvisionImporterAsync(HttpClient owner)
    {
        using var issued = await owner.PostAsJsonAsync("/api/v1/management/principals",
            new CreatePrincipalRequest("ledger-importer", TaskServerPrincipalKinds.Studio,
                [TaskServerScopes.Management, TaskServerScopes.ModelCallsImport]));
        issued.EnsureSuccessStatusCode();
        return (await issued.Content.ReadFromJsonAsync<IssuedPrincipalCredential>())!.Credential!;
    }

    private protected static async Task PostAsync<T>(HttpClient client, string path, T payload)
    {
        using var response = await client.PostAsJsonAsync(path, payload);
        response.EnsureSuccessStatusCode();
    }

    private protected static async Task<HistoricalModelCallAck> ImportAsync(
        HttpClient client, string path, HistoricalModelCallBatch batch)
    {
        using var response = await client.PostAsJsonAsync(path, batch);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<HistoricalModelCallAck>())!;
    }

    private protected sealed class Factory(string data, string credential, string engineCredential, TimeProvider? clock, string? ownerCode = null)
        : InitializedTaskServerFactory(data)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            if (clock is not null)
                builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(clock));
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskServer:DataDirectory"] = DataDirectory,
                ["TaskServer:RetentionSchedulerEnabled"] = "false",
                ["AUTH"] = "bearer",
                ["OWNER_BOOTSTRAP_CODE"] = ownerCode,
                ["STUDIO_AUTH_TOKEN"] = credential,
                ["ENGINE_AUTH_TOKEN"] = engineCredential,
            }));
        }
    }
}

public sealed class ModelCallHistoricalEndpointTests : ModelCallEndpointTestBase
{
    [Fact]
    public async Task Operator_session_requires_the_canonical_project_grant_for_import_query_and_detail()
    {
        using var data = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N");
        var bootstrapCode = Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero));
        await using var factory = new Factory(data.Path, credential, Guid.NewGuid().ToString("N"), clock, bootstrapCode);
        using var owner = Client(factory, credential);
        await PostAsync(owner, "/api/v1/studio/auth/bootstrap",
            new StudioBootstrapRequest("owner", "owner password for ledger", BootstrapCode: bootstrapCode));
        await StudioFactorTestHelper.EnrollTotpAsync(owner, clock.GetUtcNow().UtcDateTime);
        await PostAsync(owner, "/api/v1/workspaces", new CreateWorkspaceRequest("Workspace", "workspace"));
        await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("workspace", "Assigned", "AGT", "project-a"));
        await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("workspace", "Foreign", "OTH", "project-b"));
        await PostAsync(owner, "/api/v1/projects/project-a/tasks", new CreateTaskRequest("Assigned card", TaskKey: "AGT-1"));
        await PostAsync(owner, "/api/v1/projects/project-b/tasks", new CreateTaskRequest("Foreign card", TaskKey: "OTH-1"));

        using var invite = await owner.PostAsJsonAsync("/api/v1/studio/auth/invitations",
            new StudioInviteUserRequest("operator", StudioUserRoles.Operator, ["project-a"]));
        invite.EnsureSuccessStatusCode();
        var token = (await invite.Content.ReadFromJsonAsync<StudioInviteResult>())!.SignInLink.Split('=', 2)[1];
        using var scoped = Client(factory, credential);
        await PostAsync(scoped, "/api/v1/studio/auth/invite/accept",
            new StudioAcceptInvitationRequest(token, "operator password for ledger"));
        await StudioFactorTestHelper.EnrollTotpAsync(scoped, clock.GetUtcNow().UtcDateTime);

        var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var call = new HistoricalModelCall("AGT-1", 1, 1, at, 1, "work", null, null, 12, 0, 3, null);
        var batch = new HistoricalModelCallBatch(new string('b', 64), [call]);
        var query = $"query?fromMs={at}&untilMs={at + 1}&card=AGT-1&run=1";
        Assert.Equal(1, (await ImportAsync(scoped, "/api/v1/management/model-calls/ASSIGNED/historical-import", batch)).Inserted);
        var window = await scoped.GetFromJsonAsync<ModelCallWindow>($"/api/v1/projects/Assigned/model-calls/{query}");
        var id = Assert.Single(window!.Responses).Id;
        Assert.Equal(HttpStatusCode.OK, (await scoped.GetAsync($"/api/v1/projects/project-a/model-calls/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scoped.GetAsync($"/api/v1/projects/Foreign/model-calls/{query}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scoped.GetAsync($"/api/v1/projects/project-b/model-calls/{id}")).StatusCode);

        foreach (var view in new[] { "pipeline", "lifecycle" })
        {
            var standing = $"{view}?fromMs={at}&untilMs={at + 1}&card=AGT-1";
            Assert.Equal(HttpStatusCode.OK, (await scoped.GetAsync($"/api/v1/projects/Assigned/model-calls/{standing}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await scoped.GetAsync($"/api/v1/projects/Foreign/model-calls/{standing}")).StatusCode);
        }

        const string foreignImport = "/api/v1/management/model-calls/Foreign/historical-import";
        foreach (var card in new[] { "OTH-1", "OTH-999" })
        {
            using var denied = await scoped.PostAsJsonAsync(foreignImport, batch with { Calls = [call with { Card = card }] });
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Equal("project-scope-denied", (await denied.Content.ReadFromJsonAsync<ApiError>())!.Code);
        }
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(data.Path, "model-calls.sqlite"), Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        connection.Open();
        using var counts = connection.CreateCommand();
        counts.CommandText = """
            SELECT (SELECT COUNT(*) FROM model_call_import WHERE project_id = 'project-b'),
                   (SELECT COUNT(*) FROM model_call WHERE project_id = 'project-b'),
                   (SELECT COUNT(*) FROM model_call_revision r JOIN model_call c ON c.id = r.call_id
                     WHERE c.project_id = 'project-b')
            """;
        using var rows = counts.ExecuteReader();
        Assert.True(rows.Read());
        Assert.Equal((0L, 0L, 0L), (rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2)));
    }

    [Fact]
    public async Task Studio_short_context_listings_do_not_price_long_context_requests()
    {
        using var directory = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var after = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(after.AddDays(1));
        var at = after.ToUnixTimeMilliseconds();
        var beforeRelease = new DateTimeOffset(2026, 11, 16, 23, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var batch = new HistoricalModelCallBatch(new string('c', 64), [
            new("AGT-1", 1, 1, at, 1, "work", "gpt-6.2-sol", "medium", 272_000, 200_000, 1_000, null, ServiceTier: "standard"),
            new("AGT-1", 1, 2, at, 1, "work", "gpt-6.2-sol", "medium", 272_001, 200_000, 1_000, null, ServiceTier: "standard"),
            new("AGT-1", 1, 3, at, 1, "work", "gpt-6.2-astra", "high", 300_000, 0, 1_000, null),
            new("AGT-1", 1, 4, beforeRelease, 1, "work", "gpt-6.2-sol", "medium", 1_000, 0, 100, null, ServiceTier: "standard"),
            new("AGT-1", 1, 5, at, 1, "work", "gpt-6.1-sol", "medium", 272_001, 200_000, 1_000, null, ServiceTier: "standard"),
            new("AGT-1", 1, 6, at, 1, "work", "gpt-6-sol", "medium", 272_001, 200_000, 1_000, null, ServiceTier: "standard"),
        ]);
        const string project = "long-context-project";
        await using var factory = new Factory(directory.Path, credential, Guid.NewGuid().ToString("N"), clock);
        using var owner = Client(factory, credential);
        await PostAsync(owner, "/api/v1/workspaces", new CreateWorkspaceRequest("Ledger", "ledger-workspace"));
        await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("ledger-workspace", "Ledger", "AGT", project));
        await PostAsync(owner, $"/api/v1/projects/{project}/tasks", new CreateTaskRequest("Coding card", TaskKey: "AGT-1"));
        using var importer = Client(factory, await ProvisionImporterAsync(owner));
        await ImportAsync(importer, $"/api/v1/management/model-calls/{project}/historical-import", batch);

        var window = (await owner.GetFromJsonAsync<ModelCallWindow>(
            $"/api/v1/projects/{project}/model-calls/query?fromMs={beforeRelease}&untilMs={at + 1}&card=AGT-1&run=1"))!;
        var rows = window.Responses.OrderBy(row => row.Ordinal).ToArray();
        // GPT-6.1 Sol and GPT-6 Sol calls carry request size, so they resolve at the published long-context tier.
        Assert.Equal(new[] { "priced", "unsupported-long-context", "unknown-service-tier", "NoPriceForDate",
                "priced", "priced" },
            rows.Select(row => row.PriceStatus));
        Assert.Equal(3, window.Totals.PricedCalls);
        Assert.Equal(272_001, (await owner.GetFromJsonAsync<ModelCallDetail>(
            $"/api/v1/projects/{project}/model-calls/{rows[4].Id}"))!.Price!.PromptTierMinTokens);
        var shortContext = (await owner.GetFromJsonAsync<ModelCallDetail>(
            $"/api/v1/projects/{project}/model-calls/{rows[0].Id}"))!;
        // 72,000 fresh x $2 + 200,000 cached x $0.10 + 1,000 output x $10 per MTok.
        Assert.Equal(0.144m + 0.02m + 0.01m, shortContext.ListUsd);
        var longContext = (await owner.GetFromJsonAsync<ModelCallDetail>(
            $"/api/v1/projects/{project}/model-calls/{rows[1].Id}"))!;
        Assert.Null(longContext.ListUsd);
    }

    [Fact]
    public async Task Historical_import_is_scoped_replayable_revisable_and_durable()
    {
        using var directory = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var engineCredential = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var start = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start.AddDays(1));
        var at = start.ToUnixTimeMilliseconds();
        var batch = new HistoricalModelCallBatch(new string('a', 64), [
            new("AGT-1", 1, 1, at, 1, "work", "gpt-5", "high", 1000, 500, 100, null, new string('b', 64), "standard"),
            new("AGT-1", 1, 2, at, 1, "wait", null, null, 2000, 0, 200, null),
            new("AGT-1", 2, 1, at + 1, 1, "status", null, null, null, null, null, null),
            new("AGT-1", 2, 2, at + 1, 1, "work", "gpt-5", null, 100, 30, null, 12, ServiceTier: "standard"),
            new("AGT-1", 2, 3, at + 1, 1, "work", "gpt-5", null, 200, null, 50, 20, ServiceTier: "standard"),
            new("AGT-1", 2, 4, at + 1, 1, "work", "gpt-5", null, null, 17, null, 7, ServiceTier: "standard"),
            new("AGT-1", 2, 5, at + 1, 1, "work", "gpt-5", null, null, null, 5, null, ServiceTier: "standard"),
            new("AGT-1", 2, 6, at + 1, 1, "work", "gpt-5", null, null, null, 0, null, ServiceTier: "standard"),
            new("AGT-1", 2, 7, at + 1, 1, "work", "gpt-5", null, 11, null, null, null, ServiceTier: "standard"),
            new("AGT-1", 2, 8, at + 1, 1, "work", "gpt-5", null, null, null, null, 9, ServiceTier: "standard"),
            new("AGT-1", 2, 9, at + 1, 1, "work", "gpt-5", null, null, null, null, 0, ServiceTier: "standard"),
        ]);
        const string project = "ledger-project";
        const string other = "other-project";
        const string import = $"/api/v1/management/model-calls/{project}/historical-import";
        const string reads = $"/api/v1/projects/{project}/model-calls";
        var window = $"fromMs={at}&untilMs={at + 2}";
        var run = $"{reads}/query?{window}&card=AGT-1&run=1";
        var partialRun = $"{reads}/query?{window}&card=AGT-1&run=2";

        string id;
        string partialId;
        string importerCredential;
        await using (var factory = new Factory(directory.Path, credential, engineCredential, clock))
        {
            using var owner = Client(factory, credential);
            using var engine = Client(factory, engineCredential);
            using var anonymous = Client(factory, null);
            using var viewer = Client(factory, credential);
            viewer.DefaultRequestHeaders.Add(CredentialViewProtocol.ActingRoleHeader, StudioUserRoles.Viewer);
            await PostAsync(owner, "/api/v1/workspaces", new CreateWorkspaceRequest("Ledger", "ledger-workspace"));
            await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("ledger-workspace", "Ledger", "AGT", project));
            await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("ledger-workspace", "Other", "OTH", other));
            await PostAsync(owner, $"/api/v1/projects/{project}/tasks", new CreateTaskRequest("Coding card", TaskKey: "AGT-1"));

            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(import, batch)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await engine.PostAsJsonAsync(import, batch)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync(import, batch)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await engine.GetAsync(run)).StatusCode);

            Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync(import, batch)).StatusCode);
            importerCredential = await ProvisionImporterAsync(owner);
            using var importer = Client(factory, importerCredential);
            var ack = await ImportAsync(importer, import, batch);
            Assert.Equal(new HistoricalModelCallAck(11, 0, 0, 1), ack);
            var first = (await owner.GetFromJsonAsync<ModelCallWindow>(run))!;
            id = first.Responses.Single(row => row.Ordinal == 1).Id;
            Assert.Equal(2, first.Totals.Calls);
            Assert.Equal(3300, first.Totals.Tokens);
            Assert.Equal(1, first.Totals.PricedCalls);
            Assert.Equal(2200, first.Totals.UnpricedTokens);
            Assert.NotNull(first.Totals.ListUsd);
            var aggregate = (await owner.GetFromJsonAsync<ModelCallWindow>($"{reads}/query?{window}"))!;
            Assert.Equal(11, aggregate.Totals.Calls);
            Assert.Equal(8, aggregate.Totals.MissingUsage);
            Assert.Equal(1, aggregate.Totals.StatusChecks);
            var card = Assert.Single(aggregate.Groups);
            Assert.Equal("AGT-1", card.Key);
            Assert.Equal(aggregate.Totals, card.Totals);
            var partial = (await owner.GetFromJsonAsync<ModelCallWindow>(partialRun))!;
            Assert.Equal(new ModelCallTotals(9, 411, 0, 1, 70, 47, 83, 0, 411, 8, null, 211, 8), partial.Totals);
            Assert.Equal(first.Totals.Tokens + partial.Totals.Tokens, aggregate.Totals.Tokens);
            Assert.Equal(first.Totals.UnpricedTokens + partial.Totals.UnpricedTokens, aggregate.Totals.UnpricedTokens);
            var runs = (await owner.GetFromJsonAsync<ModelCallWindow>($"{reads}/query?{window}&card=AGT-1"))!;
            Assert.Equal(partial.Totals, runs.Groups.Single(group => group.Key == "2").Totals);
            var rows = partial.Responses.OrderBy(row => row.Ordinal).ToArray();
            Assert.Equal(new long?[] { null, 112, 250, 24, 5, 0, 11, 9, 0 }, rows.Select(row => row.KnownTokens));
            Assert.Equal(new long?[] { null, null, 250, null, null, null, null, null, null }, rows.Select(row => row.Tokens));
            Assert.Equal("incomplete-usage", rows[1].PriceStatus);
            Assert.Equal("missing-cache-split", rows[2].PriceStatus);
            partialId = rows[1].Id;
            var reasoningOnly = (await owner.GetFromJsonAsync<ModelCallDetail>($"{reads}/{rows[7].Id}"))!;
            Assert.Equal(9, reasoningOnly.Reasoning);
            Assert.Null(reasoningOnly.Output);
            Assert.Null(reasoningOnly.ListUsd);
            Assert.Equal("incomplete-usage", reasoningOnly.PriceStatus);
            var otherReads = $"/api/v1/projects/{other}/model-calls";
            Assert.Equal(0, (await owner.GetFromJsonAsync<ModelCallWindow>($"{otherReads}/query?{window}"))!.Totals.Calls);
            Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{otherReads}/{id}")).StatusCode);
            Assert.True(File.Exists(Path.Combine(directory.Path, "model-calls.sqlite")));
        }

        await using (var restarted = new Factory(directory.Path, credential, engineCredential, clock))
        {
            using var owner = Client(restarted, credential);
            using var importer = Client(restarted, importerCredential);
            Assert.Equal(new HistoricalModelCallAck(0, 0, 11, 0), await ImportAsync(importer, import, batch));
            var beforePartial = (await owner.GetFromJsonAsync<ModelCallWindow>(partialRun))!;
            Assert.Equal(411, beforePartial.Totals.UnpricedTokens);
            var detail = (await owner.GetFromJsonAsync<ModelCallDetail>($"{reads}/{id}"))!;
            Assert.True(detail.HasResponseAlias);
            Assert.Equal("codex-response-record", detail.UsageBasis);
            Assert.Equal(500, detail.FreshInput);
            Assert.NotNull(detail.Price);
            Assert.Contains("/tasks/", detail.SourceCardUrl);

            var corrected = batch.Calls[0] with { Revision = 2, Output = 101 };
            var bad = batch.Calls[1] with { Revision = 2, Ordinal = 9 };
            Assert.Equal(HttpStatusCode.Conflict, (await importer.PostAsJsonAsync(import, batch with { Calls = [corrected, bad] })).StatusCode);
            Assert.Equal(1, (await owner.GetFromJsonAsync<ModelCallDetail>($"{reads}/{id}"))!.UsageRevision);
            Assert.Equal(new HistoricalModelCallAck(0, 1, 0, 0),
                await ImportAsync(importer, import, batch with { Calls = [corrected] }));
            var completed = batch.Calls.Single(call => call.Run == 2 && call.Ordinal == 2) with { Revision = 2, Output = 40 };
            Assert.Equal(new HistoricalModelCallAck(0, 1, 0, 0),
                await ImportAsync(importer, import, batch with { Calls = [completed] }));
            Assert.Equal(new HistoricalModelCallAck(0, 0, 11, 0), await ImportAsync(importer, import, batch));
            var after = (await owner.GetFromJsonAsync<ModelCallWindow>(run))!;
            Assert.Equal(id, after.Responses.Single(row => row.Ordinal == 1).Id);
            Assert.Equal(2, after.Totals.Calls);
            Assert.Equal(3301, after.Totals.Tokens);
            var afterPartial = (await owner.GetFromJsonAsync<ModelCallWindow>(partialRun))!;
            Assert.Equal(9, afterPartial.Totals.Calls);
            Assert.Equal(439, afterPartial.Totals.Tokens);
            Assert.Equal(299, afterPartial.Totals.UnpricedTokens);
            Assert.Equal(7, afterPartial.Totals.MissingUsage);
            Assert.Equal(1, afterPartial.Totals.PricedCalls);
            Assert.NotNull(afterPartial.Totals.ListUsd);
            var revised = afterPartial.Responses.Single(row => row.Ordinal == 2);
            Assert.Equal(partialId, revised.Id);
            Assert.Equal(140, revised.Tokens);
            Assert.Equal(140, revised.KnownTokens);
        }
    }

    [Fact]
    public async Task Wait_counts_require_exact_ordered_evidence_and_ignore_legacy_and_duplicate_exports()
    {
        using var directory = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var start = new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
        var at = start.ToUnixTimeMilliseconds();
        var clock = new ManualTimeProvider(start.AddMinutes(1));
        const string project = "ledger-project";
        const string import = $"/api/v1/management/model-calls/{project}/historical-import";
        var query = $"/api/v1/projects/{project}/model-calls/query?fromMs={at}&untilMs={at + 10}&waitCounts=true";
        var wait = new ModelCallWaitEvidence("log", new string('a', 64), new string('b', 64));
        await using var factory = new Factory(directory.Path, credential, Guid.NewGuid().ToString("N"), clock);
        using var owner = Client(factory, credential);
        await PostAsync(owner, "/api/v1/workspaces", new CreateWorkspaceRequest("Ledger", "ledger-workspace"));
        await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("ledger-workspace", "Ledger", "AGT", project));
        await PostAsync(owner, $"/api/v1/projects/{project}/tasks", new CreateTaskRequest("Card", TaskKey: "AGT-1"));
        await PostAsync(owner, $"/api/v1/projects/{project}/tasks", new CreateTaskRequest("Other card", TaskKey: "AGT-2"));
        using var importer = Client(factory, await ProvisionImporterAsync(owner));
        HistoricalModelCall Call(int ordinal, long offset, ModelCallWaitEvidence? evidence, string card = "AGT-1") =>
            new(card, 1, ordinal, at + offset, 1, "wait", null, null, 10, 0, 2, null,
                new string((char)('1' + ordinal), 64), WaitEvidence: evidence);
        var repeated = Call(2, 1, wait);
        var batch = new HistoricalModelCallBatch(new string('c', 64),
            [Call(1, -1, wait), repeated,
                Call(3, 1, wait with { Operation = "status" }), Call(4, 1, wait with { Operation = "status" }),
                Call(5, 2, wait with { EvidenceRevisionDigest = new string('d', 64) }),
                Call(6, 3, wait, "AGT-2"), Call(7, 4, null), Call(8, 10, wait)]);
        Assert.Equal(8, (await ImportAsync(importer, import, batch)).Inserted);
        Assert.Equal(8, (await ImportAsync(importer, import, batch)).Replayed);
        using (var duplicate = await importer.PostAsJsonAsync(import, batch with { Fingerprint = new string('e', 64), Calls = [repeated] }))
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var observed = (await owner.GetFromJsonAsync<ModelCallWindow>(query))!;
        Assert.Equal(6, observed.Totals.Calls);
        Assert.Equal(5, observed.WaitCounts!.ClassifiedWaits);
        Assert.Equal(1, observed.WaitCounts.RepeatedWaits);
        Assert.Equal(2, observed.WaitCounts.Evidence.Count);
        var detail = await owner.GetFromJsonAsync<ModelCallDetail>($"/api/v1/projects/{project}/model-calls/{observed.WaitCounts.Evidence[0]}");
        var prior = await owner.GetFromJsonAsync<ModelCallDetail>($"/api/v1/projects/{project}/model-calls/{observed.WaitCounts.Evidence[1]}");
        Assert.Equal(repeated.Ordinal, detail!.Ordinal);
        Assert.Equal(1, prior!.Ordinal);
        Assert.Equal(wait, detail.WaitEvidence);
        Assert.Equal(wait, prior.WaitEvidence);

        var corrected = repeated with { Revision = 2, WaitEvidence = null };
        Assert.Equal(1, (await ImportAsync(importer, import, batch with { Calls = [corrected] })).Revised);
        Assert.Equal(1, (await ImportAsync(importer, import, batch with { Calls = [repeated] })).Replayed);
        var after = (await owner.GetFromJsonAsync<ModelCallWindow>(query))!;
        Assert.Equal(4, after.WaitCounts!.ClassifiedWaits);
        Assert.Equal(0, after.WaitCounts.RepeatedWaits);
    }
}
