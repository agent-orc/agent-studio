using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Diagnostics;
using AgentStudio.Host;
using AgentStudio.Security;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4739: on a real host the counter keys each request by the template the
/// router selected (also behind the v1 alias and on the local v1 adapters),
/// the resolver used by the audit import and the marks agrees with the router,
/// and the Owner's report lists unused routes with their studio-op and alias marks.
/// </summary>
[Trait("Category", "Guard")]
public sealed class RouteUsageHostTests : IDisposable
{
    private const string Password = "correct horse battery staple!";
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "route-usage-host-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Live_requests_count_under_the_template_the_router_selected()
    {
        using var factory = BuildFactory();
        using var client = CreateClient(factory);
        var store = factory.Services.GetRequiredService<RouteUsageStore>();
        var resolver = factory.Services.GetRequiredService<RouteTemplateResolver>();

        // The v1 alias rewrites the board read onto the legacy handler.
        Assert.True((await client.GetAsync("/api/v1/studio/board")).IsSuccessStatusCode);
        // A local v1 adapter keeps its own versioned template.
        Assert.True((await client.GetAsync("/api/v1/protocol")).IsSuccessStatusCode);
        var paths = new (string Method, string Path)[]
        {
            ("GET", "/api/tasks/AGT-17"),
            ("POST", "/api/tasks/AGT-17/move"),
            ("GET", "/api/projects/PROJ/batch-gate/state"),
            ("GET", "/api/clients/AGT-17/drain-status"),
            ("GET", "/api/operator/capacity"),
        };
        foreach (var (method, path) in paths)
            using (await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path))) { }

        var routes = store.Snapshot().Routes;
        var board = Assert.Single(routes, record => record.Template == "/api/tasks/grouped");
        Assert.Equal((1L, 1L, RouteUsageCallerClasses.Unauthenticated), (board.Counts.Total, board.Counts.ViaAlias, board.CallerClass));
        Assert.Contains(routes, record => record.Template == "/api/v1/protocol" && record.Counts.ViaAlias == 0);
        Assert.Equal("/api/tasks/grouped", resolver.Resolve("GET", "/api/tasks/grouped"));
        Assert.Equal("/api/v1/protocol", resolver.Resolve("GET", "/api/v1/protocol"));
        // Complex segments and catch-all parameters resolve without a request.
        Assert.Equal("/api/orchestrator/context/task:{projectId}/{taskKey}",
            resolver.Resolve("GET", "/api/orchestrator/context/task:PROJ/AGT-17"));
        Assert.Equal("/api/projects/{projectName}/wiki/files/{**relPath}",
            resolver.Resolve("GET", "/api/projects/PROJ/wiki/files/docs/a.md"));
        foreach (var (method, path) in paths)
        {
            var template = resolver.Resolve(method, path);
            Assert.NotNull(template);
            Assert.DoesNotContain("AGT-17", template, StringComparison.Ordinal);
            Assert.Contains(routes, record => record.Method == method && record.Template == template);
        }
        Assert.DoesNotContain(routes, record => record.Template.Contains("AGT-17", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Latency_reports_both_windows_and_uses_the_same_route_inventory_and_permission_as_stalls()
    {
        using var factory = BuildFactory();
        using var client = CreateClient(factory);
        var resolver = factory.Services.GetRequiredService<RouteTemplateResolver>();
        Assert.Contains(new RouteDefinition("GET", ApiLatencyEndpoints.Route), resolver.Routes());
        Assert.Equal(RoutePermissionCatalog.Resolve("GET", ApiStallEndpoints.Route),
            RoutePermissionCatalog.Resolve("GET", ApiLatencyEndpoints.Route));

        using var first = await client.GetAsync("/api/v1/studio/board");
        first.EnsureSuccessStatusCode();
        _clock.Advance(TimeSpan.FromHours(1));
        using var second = await client.GetAsync("/api/v1/studio/board");
        second.EnsureSuccessStatusCode();
        using var unknown = await client.GetAsync("/api/unknown-for-latency/private-id");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        using var response = await client.GetAsync(ApiLatencyEndpoints.Route);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var report = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(_clock.GetUtcNow(), report.GetProperty("asOfUtc").GetDateTimeOffset());
        CheckWindow("lastHour", 1);
        CheckWindow("last24Hours", 2);

        var warnings = report.GetProperty("warnings").EnumerateArray().ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.Equal((2000, 10), (warnings[0].GetProperty("thresholdMs").GetInt32(), warnings[0].GetProperty("minimumCount").GetInt32()));
        Assert.Equal((5000, 3), (warnings[1].GetProperty("thresholdMs").GetInt32(), warnings[1].GetProperty("minimumCount").GetInt32()));
        Assert.All(warnings, row => Assert.Equal("ok", row.GetProperty("status").GetString()));

        var usage = factory.Services.GetRequiredService<RouteUsageStore>().Snapshot();
        Assert.Contains(usage.Routes, row => row.Method == "GET" && row.Template == ApiLatencyEndpoints.Route);

        void CheckWindow(string name, int count)
        {
            var rows = report.GetProperty(name).EnumerateArray().ToArray();
            var board = Assert.Single(rows, row => row.GetProperty("route").GetString() == "/api/tasks/grouped");
            Assert.Equal("GET", board.GetProperty("method").GetString());
            Assert.Equal(count, board.GetProperty("count").GetInt32());
            Assert.True(board.GetProperty("maxMs").GetDouble() >= board.GetProperty("p95Ms").GetDouble());
            Assert.True(board.GetProperty("p95Ms").GetDouble() >= board.GetProperty("p50Ms").GetDouble());
            Assert.Contains(rows, row => row.GetProperty("route").GetString() == "unmatched");
            Assert.DoesNotContain(rows, row => row.GetProperty("route").GetString()!.Contains("private-id", StringComparison.Ordinal));
            var scores = rows.Select(row => row.GetProperty("p95Ms").GetDouble() * row.GetProperty("count").GetInt64()).ToArray();
            Assert.Equal(scores.OrderDescending(), scores);
        }
    }

    [Fact]
    public void The_audit_import_maps_paths_with_ids_to_their_templates()
    {
        using var factory = BuildFactory();
        var resolver = factory.Services.GetRequiredService<RouteTemplateResolver>();
        var store = factory.Services.GetRequiredService<RouteUsageStore>();
        var audit = factory.Services.GetRequiredService<ControlPlaneAuditLog>();
        var start = new DateTime(2026, 11, 4, 8, 0, 0, DateTimeKind.Utc);
        audit.Append(new(ControlPlaneAuditStreams.ApiToken, "service-account:sa_1", "POST /api/tasks/AGT-412/move", "204", At: start));
        audit.Append(new(ControlPlaneAuditStreams.OperatorAgent, "operator-agent:oa_1/session:s1",
            "GET /api/projects/Agent Studio/batch-gate/state", "200", At: start.AddDays(3)));
        audit.Append(new(ControlPlaneAuditStreams.ServiceAccount, "service-account:sa_2", "GET /api/tasks", "200", At: start.AddDays(4)));
        audit.Append(new(ControlPlaneAuditStreams.ApiToken, "service-account:sa_1", "GET /api/not-a-route/AGT-9", "404", At: start.AddDays(5)));
        audit.Append(new(ControlPlaneAuditStreams.Iam, "usr_1", "group.create", "ok", At: start.AddDays(6)));
        // After the counter started: the live middleware counted it, the seed must not.
        audit.Append(new(ControlPlaneAuditStreams.ApiToken, "service-account:sa_1", "GET /api/tasks/AGT-413", "200",
            At: store.CountingSince.AddMinutes(1)));

        var (info, calls) = RouteUsageAuditSeed.Read(audit.FilePath, resolver, store.CountingSince, _clock.GetUtcNow().UtcDateTime);

        Assert.Equal((4L, 3L, 1L, (DateTime?)start), (info.Entries, info.Matched, info.Unmatched, info.EarliestAt));
        var move = resolver.Resolve("POST", "/api/tasks/X/move");
        Assert.NotNull(move);
        Assert.Contains("{", move, StringComparison.Ordinal);
        Assert.Contains(calls, call => call.Method == "POST" && call.Template == move
            && call.CallerClass == RouteUsageCallerClasses.Token && call.Status == 204 && call.At == start);
        Assert.Contains(calls, call => call.Template == "/api/projects/{projectName}/batch-gate/state"
            && call.CallerClass == RouteUsageCallerClasses.OperatorTool);
        Assert.DoesNotContain(calls, call => call.Template.Contains("AGT-", StringComparison.Ordinal));

        // The service applies the same import once and persists it.
        var service = ActivatorUtilities.CreateInstance<RouteUsageService>(factory.Services);
        service.Seed();
        service.Seed();
        var reloaded = new RouteUsageStore(factory.Services.GetRequiredService<IConfiguration>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RouteUsageStore>.Instance, _clock);
        Assert.Equal(3L, reloaded.Seed?.Matched);
        Assert.Equal(3, reloaded.Snapshot().Routes.Sum(record => record.Counts.Total));
        Assert.Equal(start, reloaded.Snapshot().Routes.Min(record => record.Counts.FirstSeenAt));
    }

    [Fact]
    public async Task The_owner_report_lists_unused_routes_with_their_marks()
    {
        using var factory = BuildFactory();
        using var anonymous = CreateClient(factory);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(RouteUsageEndpoints.ReportPath)).StatusCode);
        using var owner = await OwnerClient(factory);
        Assert.True((await owner.GetAsync("/api/v1/studio/board")).IsSuccessStatusCode);

        var report = await owner.GetFromJsonAsync<JsonElement>(RouteUsageEndpoints.ReportPath);
        var rows = report.GetProperty("routes").EnumerateArray().ToList();
        var board = Row(rows, "GET", "/api/tasks/grouped");
        Assert.True(board.GetProperty("v1Alias").GetBoolean());
        Assert.True(board.GetProperty("studioOp").GetBoolean());
        Assert.Equal(1, board.GetProperty("classes").GetProperty(RouteUsageCallerClasses.Browser).GetProperty("count").GetInt64());
        Assert.False(board.GetProperty("unused").GetBoolean());
        var drain = Row(rows, "POST", "/api/clients/{id}/drain");
        Assert.True(drain.GetProperty("unused").GetBoolean());
        Assert.True(drain.GetProperty("studioOp").GetBoolean());
        Assert.True(rows.Count > 500);
        Assert.Contains(rows, row => row.GetProperty("unused").GetBoolean()
            && !row.GetProperty("studioOp").GetBoolean() && !row.GetProperty("v1Alias").GetBoolean());
        var summary = report.GetProperty("summary");
        Assert.Equal(summary.GetProperty("unused").GetInt32(),
            summary.GetProperty("unusedStudioOp").GetInt32() + summary.GetProperty("unusedV1Alias").GetInt32()
            + summary.GetProperty("unusedUnmarked").GetInt32()
            - rows.Count(row => row.GetProperty("unused").GetBoolean() && row.GetProperty("studioOp").GetBoolean() && row.GetProperty("v1Alias").GetBoolean()));

        var unusedOnly = await owner.GetFromJsonAsync<JsonElement>(RouteUsageEndpoints.ReportPath + "?unusedOnly=true");
        Assert.All(unusedOnly.GetProperty("routes").EnumerateArray(), row => Assert.True(row.GetProperty("unused").GetBoolean()));

        var csv = await owner.GetAsync(RouteUsageEndpoints.CsvPath);
        Assert.Equal("text/csv", csv.Content.Headers.ContentType?.MediaType);
        var lines = (await csv.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("method,template,registered,studio_op,v1_alias,unused,total,via_alias,last_seen_at,browser,runner,operator-tool,token,unauthenticated",
            lines[0], StringComparison.Ordinal);
        Assert.Contains(lines, line => line.StartsWith("GET,/api/tasks/grouped,true,true,true,false,", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_mark_resolves_to_a_registered_route()
    {
        using var factory = BuildFactory();
        var resolver = factory.Services.GetRequiredService<RouteTemplateResolver>();
        foreach (var (method, path) in RouteUsageMarks.StudioOpRoutes)
            Assert.True(resolver.Resolve(method, path) is not null, $"studio-op route {method} {path} has no route.");
        foreach (var (method, path) in RouteUsageMarks.V1AliasShapes)
        {
            var legacy = StudioV1LegacyRouteAlias.Resolve(method, path);
            Assert.True(legacy is not null, $"{method} {path} is not an alias shape.");
            Assert.True(resolver.Resolve(method, legacy.Value.Path) is not null, $"{method} {legacy.Value.Path} has no route.");
        }
    }

    [Fact]
    public void The_studio_op_marks_match_the_documented_list_and_cover_its_command_tables()
    {
        using var factory = BuildFactory();
        var resolver = factory.Services.GetRequiredService<RouteTemplateResolver>();
        var docs = Path.Combine(RepositoryRoot.Find(), "docs", "operations");
        var marked = RouteUsageMarks.StudioOpRoutes
            .Select(route => (route.Method, resolver.Resolve(route.Method, route.Path)!))
            .ToHashSet();

        // The documented list in route-usage.md and the marks are the same set.
        var usage = File.ReadAllText(Path.Combine(docs, "route-usage.md"));
        var section = Regex.Match(usage, @"(?ms)^## Routes named by studio-op\n(.*?)^## ");
        Assert.True(section.Success, "route-usage.md has no 'Routes named by studio-op' section.");
        var listed = new HashSet<(string, string)>();
        foreach (var (method, path) in NamedRoutes(section.Groups[1].Value))
        {
            var template = resolver.Resolve(method, path);
            Assert.True(template is not null, $"route-usage.md names {method} {path}, which has no route.");
            listed.Add((method, template));
        }
        Assert.Empty(listed.Except(marked));
        Assert.Empty(marked.Except(listed));

        // Every route a studio-op command table row names in full is marked. Rows that
        // abbreviate a route (a collection path for an id route) do not resolve and are skipped.
        var tableRows = File.ReadLines(Path.Combine(docs, "setup", "studio-op.md")).Where(line => line.StartsWith('|'));
        var fromTables = NamedRoutes(string.Join('\n', tableRows))
            .Select(route => (route.Method, Template: resolver.Resolve(route.Method, route.Path)))
            .Where(route => route.Template is not null)
            .Select(route => (route.Method, route.Template!))
            .ToHashSet();
        Assert.NotEmpty(fromTables);
        Assert.Empty(fromTables.Except(marked));
    }

    private static IEnumerable<(string Method, string Path)> NamedRoutes(string text)
    {
        foreach (Match match in Regex.Matches(text, @"\b((?:GET|POST|PUT|DELETE)(?:/(?:GET|POST|PUT|DELETE))*) (/api/[^\s`,|?]+)"))
            foreach (var method in match.Groups[1].Value.Split('/'))
                // Placeholders such as {p} or {id} stand for an id; a GUID satisfies every route constraint they meet.
                yield return (method, Regex.Replace(match.Groups[2].Value, @"\{[^}]+\}", "00000000-0000-0000-0000-000000000001"));
    }

    private static JsonElement Row(List<JsonElement> rows, string method, string template)
        => Assert.Single(rows, row => row.GetProperty("method").GetString() == method
            && row.GetProperty("template").GetString() == template);

    private static async Task<HttpClient> OwnerClient(WebApplicationFactory<Program> factory)
    {
        var client = CreateClient(factory);
        (await client.PostAsJsonAsync("/api/auth/bootstrap", new { username = "local.owner", password = Password, displayName = "Local Owner" }))
            .EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/auth/login", new { username = "local.owner", password = Password })).EnsureSuccessStatusCode();
        return client;
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    private WebApplicationFactory<Program> BuildFactory()
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
            });
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["Security:Profile"] = "local",
                ["TaskServer:BaseUrl"] = string.Empty,
            }));
        });

    public void Dispose()
    {
        if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true);
    }
}
