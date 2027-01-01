using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using AgentStudio.Bus;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class UsageCockpitEndpointTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "usage-cockpit-http-" + Guid.NewGuid().ToString("N"));

    [Fact]
    // clock-independent: this scenario uses dates only as request inputs, with no receipt or wall-clock comparison.
    public async Task Routing_comparison_validates_period_and_serves_priced_model_options()
    {
        Directory.CreateDirectory(_root);
        using var factory = BuildFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var at = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var invalid = await client.PostAsJsonAsync("/api/token-pricing/what-if", new RoutingWhatIfRequest(at, at, "coding", "claude-sonnet-5"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var valid = await client.PostAsJsonAsync("/api/token-pricing/what-if", new RoutingWhatIfRequest(at, at.AddDays(7), "coding", "claude-sonnet-5"));
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        var body = await valid.Content.ReadFromJsonAsync<RoutingWhatIfResult>();
        Assert.Equal(0, body!.Receipts);
        Assert.Null(body.SavingUsd);
        var models = await client.GetFromJsonAsync<JsonElement>("/api/token-pricing/route-models");
        Assert.Contains(models.GetProperty("models").EnumerateArray(), model => model.GetProperty("model").GetString() == "claude-sonnet-5"
            && model.GetProperty("price").GetProperty("inputPerMillion").GetDecimal() > 0);
    }

    [Fact]
    public async Task Owner_saved_workspace_and_project_usd_budgets_reach_footer_contract()
    {
        Directory.CreateDirectory(_root);
        using var factory = BuildFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var projectPath = Path.Combine(_root, "budget-project");
        Directory.CreateDirectory(projectPath);
        var project = factory.Services.GetRequiredService<ProjectRegistry>()
            .EnsureProjectForStorage(projectPath, "Budget project", DefaultWorkspace.Id);
        var workspaceUrl = $"/api/workspaces/{DefaultWorkspace.Id}/quota";
        var projectUrl = $"/api/workspaces/{DefaultWorkspace.Id}/projects/{project.Id}/quota";
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(workspaceUrl, new { weeklyBudgetUsd = 100 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(projectUrl, new { weeklyBudgetUsd = 25 })).StatusCode);
        var response = await client.GetFromJsonAsync<JsonElement>("/api/usage/cockpit");
        var cost = response.GetProperty("cost");
        Assert.Equal(100, cost.GetProperty("weeklyBudgetUsd").GetDecimal());
        Assert.Equal(0, cost.GetProperty("budgetWeekSpentUsd").GetDecimal());
        Assert.Equal(DayOfWeek.Monday, cost.GetProperty("budgetWeekEndUtc").GetDateTime().DayOfWeek);
        var child = Assert.Single(cost.GetProperty("projects").EnumerateArray(), p => p.GetProperty("projectId").GetString() == project.Id);
        Assert.Equal(25, child.GetProperty("weeklyBudgetUsd").GetDecimal());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(projectUrl, new { weeklyBudgetUsd = -1 })).StatusCode);
    }

    [Fact]
    public async Task Empty_and_bus_only_ledgers_are_valid_and_bus_failure_is_isolated()
    {
        Directory.CreateDirectory(_root);
        using var factory = BuildFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test")
        });
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var emptyPath = Path.Combine(_root, "empty-project");
        var busPath = Path.Combine(_root, "bus-project");
        Directory.CreateDirectory(emptyPath);
        Directory.CreateDirectory(busPath);
        var empty = registry.EnsureProjectForStorage(emptyPath, "Empty", DefaultWorkspace.Id);
        var busOnly = registry.EnsureProjectForStorage(busPath, "Bus Only", DefaultWorkspace.Id);
        var now = DateTime.UtcNow;
        var usage = new OrchestratorTokenUsage
        {
            Model = "gpt-5.6-sol", InputTokens = 600, CacheReadTokens = 400,
            InputIncludesCached = true, UsageNormalization = "openai-input-includes-cached-v1"
        };
        var bridge = new AgentMessageBusBridge(factory.Services.GetRequiredService<AgentMessageBusStore>(),
            factory.Services.GetRequiredService<IConfiguration>(), NullLogger<AgentMessageBusBridge>.Instance);
        await bridge.EmitTokenUsageAsync(busOnly.DisplayName, "active",
            AgentMessageBusBridge.ParticipantForCli("codex"), "task-token-receipt", usage, now);

        var response = await client.GetAsync("/api/usage/cockpit");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(DefaultWorkspace.Id, body.GetProperty("workspaceId").GetString());
        Assert.Equal("complete", body.GetProperty("sources").GetProperty("cost").GetProperty("status").GetString());
        var cost = body.GetProperty("cost");
        var children = cost.GetProperty("projects").EnumerateArray().ToArray();
        var emptyChild = children.Single(child => child.GetProperty("projectId").GetString() == empty.Id);
        var busChild = children.Single(child => child.GetProperty("projectId").GetString() == busOnly.Id);
        Assert.Equal("complete", emptyChild.GetProperty("coverage").GetProperty("status").GetString());
        Assert.Equal(0m, emptyChild.GetProperty("todayUsd").GetDecimal());
        Assert.Equal(0m, emptyChild.GetProperty("weekUsd").GetDecimal());
        Assert.Equal(JsonValueKind.Null, emptyChild.GetProperty("latestReceiptAt").ValueKind);
        Assert.Equal("complete", busChild.GetProperty("coverage").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, busChild.GetProperty("latestReceiptAt").ValueKind);
        var expected = TokenTestServices.Pricing().Estimate("gpt-5.6-sol", 600, 0, 400, 0, now).Total;
        Assert.Equal(expected, busChild.GetProperty("todayUsd").GetDecimal());
        Assert.Equal(expected, cost.GetProperty("todayUsd").GetDecimal());
        Assert.Equal(children.Sum(child => child.GetProperty("weekUsd").GetDecimal()),
            cost.GetProperty("weekUsd").GetDecimal());

        // The registry retains its workspace; the bus dependency now has no
        // configured root. Its failure must leave quota, runs, and slots readable.
        factory.Services.GetRequiredService<IConfiguration>()["TaskRepository"] = "";
        var degradedResponse = await client.GetAsync("/api/usage/cockpit");
        Assert.Equal(HttpStatusCode.OK, degradedResponse.StatusCode);
        var degraded = await degradedResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("partial", degraded.GetProperty("sources").GetProperty("cost").GetProperty("status").GetString());
        Assert.Equal("complete", degraded.GetProperty("sources").GetProperty("quota").GetProperty("status").GetString());
        Assert.Equal("complete", degraded.GetProperty("sources").GetProperty("runs").GetProperty("status").GetString());
        Assert.Equal("unavailable", degraded.GetProperty("cost").GetProperty("projects")
            .EnumerateArray().Single(child => child.GetProperty("projectId").ValueKind == JsonValueKind.Null)
            .GetProperty("coverage").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Array, degraded.GetProperty("clis").ValueKind);
        Assert.Equal(JsonValueKind.Array, degraded.GetProperty("runs").ValueKind);
        Assert.Equal(3, degraded.GetProperty("slots").GetArrayLength());
    }

    [Fact]
    public async Task Networked_route_requires_a_session_and_denies_a_workspace_without_visible_projects()
    {
        Directory.CreateDirectory(_root);
        using var factory = BuildFactory(networked: true);
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"), HandleCookies = false
        });
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync("/api/usage/cockpit")).StatusCode);

        var access = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = access.Bootstrap(new BootstrapRequest("cockpit.owner", "correct horse battery staple!", null));
        var user = access.CreateUser(new CreateUserRequest("cockpit.scoped", "Scoped",
            StudioRoles.Operator, ["PROJ-999"], "temporary scoped phrase!"));
        var login = access.Login(user.User.Username, user.TemporaryPassword, "cockpit|127.0.0.1");
        access.ChangePassword(new HumanPrincipal(login.User,
            access.AuthenticateSession(login.SessionToken)!.Session),
            new ChangePasswordRequest(user.TemporaryPassword, "new scoped password phrase!"));
        var projectPath = Path.Combine(_root, "visible-only-to-owner");
        Directory.CreateDirectory(projectPath);
        factory.Services.GetRequiredService<ProjectRegistry>()
            .EnsureProjectForStorage(projectPath, "Owner Project", DefaultWorkspace.Id);
        using var ownerRequest = new HttpRequestMessage(HttpMethod.Get, "/api/usage/cockpit");
        ownerRequest.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={owner.SessionToken}");
        Assert.Equal(HttpStatusCode.OK, (await anonymous.SendAsync(ownerRequest)).StatusCode);
        using var scopedRequest = new HttpRequestMessage(HttpMethod.Get, "/api/usage/cockpit");
        scopedRequest.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={login.SessionToken}");
        Assert.Equal(HttpStatusCode.Forbidden,
            (await anonymous.SendAsync(scopedRequest)).StatusCode);
    }

    [Fact]
    public async Task Usage_reader_is_project_scoped_read_only_and_revocable()
    {
        Directory.CreateDirectory(_root);
        using var factory = BuildFactory(networked: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"), HandleCookies = false
        });
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var path = Directory.CreateDirectory(Path.Combine(_root, "reader-project")).FullName;
        var project = registry.EnsureProjectForStorage(path, "Reader project", DefaultWorkspace.Id);
        var other = registry.EnsureProjectForStorage(
            Directory.CreateDirectory(Path.Combine(_root, "other-project")).FullName, "Other project", DefaultWorkspace.Id);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("reader.owner", "correct horse battery staple!", null));
        using var issue = new HttpRequestMessage(HttpMethod.Post, "/api/usage-reader-tokens")
        {
            Content = JsonContent.Create(new { project = project.Id, name = "app" })
        };
        issue.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={owner.SessionToken}");
        issue.Headers.Add("X-CSRF-Token", owner.CsrfToken);
        issue.Headers.Add("Origin", "https://studio.test");
        issue.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var issued = await client.SendAsync(issue);
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        var created = (await issued.Content.ReadFromJsonAsync<CreatedUsageReaderTokenResponse>())!;
        var (token, secret) = (created.Token, created.Secret);
        var folder = Directory.CreateDirectory(Path.Combine(path, TaskStates.Backlog, "usage-card")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "usage-card", title = "Build", tags = new[] { "phase-build" }
        }));
        factory.Services.GetRequiredService<TaskIndexCache>().Invalidate();
        var bridge = new AgentMessageBusBridge(factory.Services.GetRequiredService<AgentMessageBusStore>(),
            factory.Services.GetRequiredService<IConfiguration>(), NullLogger<AgentMessageBusBridge>.Instance);
        await bridge.EmitTokenUsageAsync(project.DisplayName, "usage-card", "team-member:developer", "coding",
            new OrchestratorTokenUsage { Model = "gpt-5.6-sol", InputIncludesCached = false, InputTokens = 100, OutputTokens = 20,
                CacheReadTokens = 30, CacheCreationTokens = 10 });
        await bridge.EmitTokenUsageAsync(project.DisplayName, "old-card", "team-member:developer", "coding",
            new OrchestratorTokenUsage { Model = "gpt-5.6-sol", InputTokens = 999 },
            createdAt: project.CreatedAt.AddDays(-1));
        var url = $"/api/projects/{project.Id}/token-usage/by-phase";

        async Task<HttpResponseMessage> Send(HttpMethod method, string target, string? bearer)
        {
            using var request = new HttpRequestMessage(method, target);
            if (bearer is not null) request.Headers.Authorization = new("Bearer", bearer);
            else request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={owner.SessionToken}");
            return await client.SendAsync(request);
        }

        using var own = await Send(HttpMethod.Get, url, secret);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        var row = Assert.Single((await own.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("rows").EnumerateArray());
        Assert.Equal("phase-build", row.GetProperty("phaseTag").GetString());
        Assert.Equal("team-member:developer", row.GetProperty("teamMember").GetString());
        Assert.Equal(100, row.GetProperty("inputTokens").GetInt64());
        Assert.Equal(20, row.GetProperty("outputTokens").GetInt64());
        Assert.Equal(30, row.GetProperty("cacheReadTokens").GetInt64());
        Assert.Equal(10, row.GetProperty("cacheWriteTokens").GetInt64());
        Assert.True(row.GetProperty("costUsd").GetDecimal() > 0);
        Assert.Equal(0, row.GetProperty("unpricedCalls").GetInt32());
        using var byName = await Send(HttpMethod.Get, "/api/projects/Reader%20project/token-usage/by-phase", secret);
        Assert.Equal(HttpStatusCode.OK, byName.StatusCode);
        using var foreign = await Send(HttpMethod.Get, $"/api/projects/{other.Id}/token-usage/by-phase", secret);
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        foreach (var route in new[] { "/api/auth/status", "/api/usage-reader-tokens", "/healthz",
                     $"/api/projects/{project.Id}/token-usage/summary", "/api/v1/tasks", "/" })
        {
            using var denied = await Send(HttpMethod.Get, route, secret);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch, HttpMethod.Head })
        {
            using var denied = await Send(method, url, secret);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        using var session = await Send(HttpMethod.Get, url, null);
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        registry.Rename(other.Id, "Former project");
        registry.Rename(other.Id, "Other renamed");
        registry.Rename(project.Id, "Former project");
        using var ambiguous = await Send(HttpMethod.Get, url, secret);
        Assert.Equal(HttpStatusCode.Forbidden, ambiguous.StatusCode);
        using var revoke = new HttpRequestMessage(HttpMethod.Delete, $"/api/usage-reader-tokens/{token.Id}");
        revoke.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={owner.SessionToken}");
        revoke.Headers.Add("X-CSRF-Token", owner.CsrfToken);
        revoke.Headers.Add("Origin", "https://studio.test");
        revoke.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var revokedResponse = await client.SendAsync(revoke);
        Assert.Equal(HttpStatusCode.NoContent, revokedResponse.StatusCode);
        using var revoked = await Send(HttpMethod.Get, url, secret);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task Unchanged_projects_skip_merging_until_the_week_rolls_over()
    {
        var clock = new FixtureClock(new DateTime(2026, 12, 13, 23, 59, 0, DateTimeKind.Utc));
        var merges = new Dictionary<string, int>();
        using var factory = BuildFactory(clock: clock, cache: CountingCache(merges));
        using var client = CreateLocalClient(factory);
        var firstProject = CreateProject(factory, "First");
        var secondProject = CreateProject(factory, "Second");
        var store = factory.Services.GetRequiredService<AgentMessageBusStore>();
        await store.AppendAsync(_root, TokenMessage(1, clock.Now.AddMinutes(2), tags: ["project:" + firstProject.Id]));
        await store.AppendAsync(_root, TokenMessage(2, clock.Now.AddMinutes(2), tags: ["project:" + secondProject.Id]));

        var first = await client.GetByteArrayAsync("/api/usage/cockpit");
        Assert.All(merges, pair => Assert.Equal(1, pair.Value));
        Assert.Equal(2, merges.Count);
        var repeat = await client.GetByteArrayAsync("/api/usage/cockpit");
        Assert.True(first.AsSpan().SequenceEqual(repeat));
        Assert.All(merges, pair => Assert.Equal(1, pair.Value));

        clock.Now = clock.Now.AddMinutes(2);
        var rolled = await client.GetFromJsonAsync<JsonElement>("/api/usage/cockpit");
        Assert.Equal(clock.Now.Date, rolled.GetProperty("calendar").GetProperty("weekStartUtc").GetDateTime());
        Assert.Equal(clock.Now, rolled.GetProperty("cost").GetProperty("coverage").GetProperty("observedAt").GetDateTime());
        Assert.All(merges, pair => Assert.Equal(2, pair.Value));
    }

    [Fact]
    public Task Project_ledger_append_rebuilds_only_the_affected_project() => CheckWrite("ledger");

    [Fact]
    public Task New_receipt_rebuilds_only_the_affected_project() => CheckWrite("receipt");

    [Fact]
    public Task Changed_receipt_rebuilds_only_the_affected_project() => CheckWrite("receipt-update");

    [Fact]
    public Task Workspace_bus_append_rebuilds_only_the_affected_project() => CheckWrite("bus");

    private async Task CheckWrite(string kind)
    {
        var now = new DateTime(2026, 12, 10, 19, 39, 0, DateTimeKind.Utc);
        var merges = new Dictionary<string, int>();
        using var factory = BuildFactory(clock: new FixtureClock(now), cache: CountingCache(merges));
        using var client = CreateLocalClient(factory);
        var project = CreateProject(factory, "Changed");
        var other = CreateProject(factory, "Unchanged");
        var store = factory.Services.GetRequiredService<AgentMessageBusStore>();
        await store.AppendAsync(_root, TokenMessage(1, now.AddMinutes(-3), tags: ["project:" + project.Id]));
        await store.AppendAsync(_root, TokenMessage(2, now.AddMinutes(-3), tags: ["project:" + other.Id]));
        var folder = Path.Combine(project.StorageLocation, TaskStates.Archive, "receipt-task");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "task.json"), """{"id":"receipt-task"}""");
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();

        void WriteReceipt(int input, DateTime at)
        {
            Assert.True(mutations.SetTokenReceiptEntriesOnFolder(folder, "agent:codex",
                [new TaskTokenCall
                {
                    Ts = at, InputTokens = input, OutputTokens = 20, Model = "gpt-5.6-sol",
                    InputIncludesCached = false, UsageNormalization = "openai-input-includes-cached-v1",
                }]));
        }

        if (kind == "receipt-update") WriteReceipt(100, now.AddMinutes(-2));
        var first = await client.GetFromJsonAsync<JsonElement>("/api/usage/cockpit");
        if (kind == "ledger")
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "task.json"), """{"id":"receipt-task","title":"Edited"}""");
            var metadataOnly = await client.GetFromJsonAsync<JsonElement>("/api/usage/cockpit");
            Assert.Equal(first.GetRawText(), metadataOnly.GetRawText());
            Assert.Equal(1, merges[project.Id]);
        }
        var at = now.AddMinutes(-1);
        switch (kind)
        {
            case "ledger":
                await store.AppendAsync(_root, TokenMessage(3, at, project.DisplayName));
                break;
            case "bus":
                await store.AppendAsync(_root, TokenMessage(3, at, tags: ["project:" + project.Id]));
                break;
            default:
                WriteReceipt(1000, at);
                break;
        }

        var second = await client.GetFromJsonAsync<JsonElement>("/api/usage/cockpit");
        var changed = ProjectCost(second, project.Id);
        var prices = TokenTestServices.Pricing();
        var delta = prices.Estimate("gpt-5.6-sol", 1000, 20, 0, 0, at).Total;
        if (kind == "receipt-update")
            delta -= prices.Estimate("gpt-5.6-sol", 100, 20, 0, 0, now.AddMinutes(-2)).Total;
        Assert.Equal(ProjectCost(first, project.Id).GetProperty("weekUsd").GetDecimal() + delta,
            changed.GetProperty("weekUsd").GetDecimal());
        if (kind is "receipt" or "receipt-update")
            Assert.Equal(at, changed.GetProperty("latestReceiptAt").GetDateTime());
        Assert.Equal(ProjectCost(first, other.Id).GetRawText(), ProjectCost(second, other.Id).GetRawText());
        Assert.Equal(kind == "bus" ? 3 : 2, merges[project.Id]);
        Assert.Equal(1, merges[other.Id]);
    }

    private static JsonElement ProjectCost(JsonElement response, string projectId)
        => response.GetProperty("cost").GetProperty("projects").EnumerateArray()
            .Single(child => child.GetProperty("projectId").GetString() == projectId);

    private static UsageCostInputCache CountingCache(Dictionary<string, int> merges)
        => new((bus, project, entries) =>
        {
            // Count attributed workspace rows processed by the merge.
            merges[project] = merges.GetValueOrDefault(project) + (bus.ByProject.GetValueOrDefault(project)?.Count ?? 0);
            return bus.MergeInto(project, entries);
        });

    [Fact]
    public async Task Large_ledger_returns_the_same_cockpit_bytes_on_repeat()
    {
        const int historicalCount = 25_000;
        const int workspaceCount = 24;
        var now = new DateTime(2026, 12, 10, 19, 39, 0, DateTimeKind.Utc);
        Directory.CreateDirectory(_root);
        using var factory = BuildFactory(clock: new FixtureClock(now));
        using var client = CreateLocalClient(factory);
        var project = CreateProject(factory, "Agent Studio");
        var store = factory.Services.GetRequiredService<AgentMessageBusStore>();
        var historicalDay = now.Date.AddDays(-28);
        var path = AgentMessageBusPaths.DayFile(_root, project.DisplayName, historicalDay);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (var file = File.CreateText(path))
        {
            for (var index = 0; index < historicalCount; index++)
                await file.WriteLineAsync(JsonSerializer.Serialize(
                    TokenMessage(index, historicalDay.AddSeconds(index), project.DisplayName), AgentMessageBusStore.SerializerOptions));
        }
        for (var index = 0; index < workspaceCount; index++)
            await store.AppendAsync(_root, TokenMessage(index, now.AddMinutes(-index - 1), tags: ["project:" + project.Id]));
        await store.AppendAsync(_root, TokenMessage(workspaceCount, now.AddMinutes(-1)));
        var snapshot = factory.Services.GetRequiredService<ProjectTokenLedger>()
            .LoadSnapshot(project.DisplayName, project.StorageLocation);
        Assert.Equal(historicalCount, snapshot.Entries.Count);
        Assert.Equal(workspaceCount + 1, store.Query(_root, AgentMessageBusPaths.WorkspaceScope,
            new AgentMessageQuery(Kind: "token-usage", Since: now.Date.AddDays(-3))).Count);

        var first = await client.GetByteArrayAsync("/api/usage/cockpit");
        // The serialized cost includes the TokenEconomy 0.6.0 pricing version.
        Assert.Equal("2c750c3b3c0e1dd554d786f9a92dc48b37dfa1880f5f634d8a29c13182187f9e",
            Convert.ToHexStringLower(SHA256.HashData(first)));
        var output = Environment.GetEnvironmentVariable("COCKPIT_MEASUREMENT_DIR");
        var measurements = new List<string>();
        for (var index = 0; index < (output is null ? 1 : 15); index++)
        {
            var startBytes = GC.GetTotalAllocatedBytes(precise: true);
            var timer = Stopwatch.StartNew();
            var repeat = await client.GetByteArrayAsync("/api/usage/cockpit");
            timer.Stop();
            var bytes = GC.GetTotalAllocatedBytes(precise: true) - startBytes;
            Assert.True(first.AsSpan().SequenceEqual(repeat));
            measurements.Add(FormattableString.Invariant($"{timer.Elapsed.TotalMilliseconds:F3} ms, {bytes} bytes"));
        }

        if (output is not null)
        {
            Directory.CreateDirectory(output);
            await File.WriteAllBytesAsync(Path.Combine(output, "cockpit.json"), first);
            await File.WriteAllLinesAsync(Path.Combine(output, "requests.txt"), measurements);
            await File.WriteAllTextAsync(Path.Combine(output, "sha256.txt"),
                Convert.ToHexStringLower(SHA256.HashData(first)));
        }
    }

    [Fact]
    public async Task Warm_project_summary_route_returns_old_data_within_two_seconds_during_refresh()
    {
        var clock = new FixtureClock(new DateTime(2026, 12, 19, 13, 30, 0, DateTimeKind.Utc));
        var aggregator = DispatchProxy.Create<ITokenAggregator, SummaryProxy>();
        var proxy = (SummaryProxy)(object)aggregator;
        var first = new ProjectTokenUsageSummary
        {
            Project = "Studio", HasData = true, LifetimeTotalTokens = 100,
            FetchedAt = clock.Now.ToString("o"),
            Freshness = new ProjectTokenDataFreshness { AsOf = clock.Now.AddHours(-1).ToString("o"), Sources = ["task-token-receipts"] },
        };
        var refresh = new TaskCompletionSource<ProjectTokenUsageSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        proxy.Load = () =>
        {
            if (Interlocked.Increment(ref calls) == 1) return first;
            refreshStarted.TrySetResult();
            return refresh.Task.GetAwaiter().GetResult();
        };
        using var factory = BuildFactory(clock: clock).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ITokenAggregator>();
                services.AddSingleton(aggregator);
            }));
        using var client = CreateLocalClient(factory);
        CreateProject(factory, "Studio");
        const string url = "/api/projects/Studio/token-usage/summary";
        var initial = await client.GetFromJsonAsync<ProjectTokenUsageSummary>(url);
        Assert.Equal(first.LifetimeTotalTokens, initial!.LifetimeTotalTokens);
        clock.Now = clock.Now.AddSeconds(31);
        try
        {
            var responses = await Task.WhenAll(
                client.GetFromJsonAsync<ProjectTokenUsageSummary>(url),
                client.GetFromJsonAsync<ProjectTokenUsageSummary>("/api/projects/studio/token-usage/summary"))
                .WaitAsync(TimeSpan.FromSeconds(2));
            await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, calls);
            Assert.All(responses, response =>
            {
                Assert.Equal(first.LifetimeTotalTokens, response!.LifetimeTotalTokens);
                Assert.Equal(first.FetchedAt, response.FetchedAt);
                Assert.Equal(first.Freshness.AsOf, response.Freshness.AsOf);
                Assert.Equal(first.Freshness.Sources, response.Freshness.Sources);
                Assert.Contains("refresh is running", response.Freshness.Warning);
            });
        }
        finally { refresh.TrySetResult(first with { LifetimeTotalTokens = 200 }); }
    }

    public class SummaryProxy : DispatchProxy
    {
        public Func<ProjectTokenUsageSummary> Load { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == nameof(ITokenAggregator.ProjectSummary)
                ? Load() : throw new NotSupportedException(targetMethod?.Name);
    }

    private HttpClient CreateLocalClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    private ProjectRecord CreateProject(WebApplicationFactory<Program> factory, string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(path, name, DefaultWorkspace.Id);
    }

    private static AgentMessage TokenMessage(int index, DateTime at, string? project = null, string[]? tags = null)
        => new()
        {
            Id = Guid.CreateVersion7(new DateTimeOffset(at)).ToString(),
            CreatedAt = at,
            Project = project,
            JobId = $"usage-{index}",
            ParticipantId = "agent-codex",
            Role = "evidence",
            Kind = "token-usage",
            Topic = "task-token-receipt",
            Summary = "Recorded token usage",
            Tags = tags,
            Tokens = new AgentMessageTokens(Input: 1000, Output: 20, Model: "gpt-5.6-sol",
                InputIncludesCached: false, UsageNormalization: "openai-input-includes-cached-v1")
        };

    private sealed class FixtureClock(DateTime now) : TimeProvider
    {
        public DateTime Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private WebApplicationFactory<Program> BuildFactory(bool networked = false, TimeProvider? clock = null,
        UsageCostInputCache? cache = null)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _root,
                    ["Security:Profile"] = networked ? "networked" : "local",
                    ["AllowedHosts"] = "studio.test",
                    ["Logging:BackendFile:LogDirectory"] = Path.Combine(_root, "logs")
                }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                if (clock is not null) services.AddSingleton(clock);
                if (cache is not null) services.AddSingleton(cache);
            });
        });

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
