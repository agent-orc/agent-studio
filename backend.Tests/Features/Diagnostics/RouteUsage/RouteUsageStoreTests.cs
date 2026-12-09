using System.Text;
using AgentStudio.Diagnostics;
using AgentStudio.Host;
using AgentStudio.Security;
using AgentStudio.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4739: the route usage counter stores a route template, a method, a
/// caller class and a status class per call, survives a restart, and keeps
/// no identity, query value or body.
/// </summary>
public sealed class RouteUsageStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "route-usage-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));

    private string Folder => Path.Combine(_root, ".runtime", "route-usage");

    [Fact]
    public void Counts_survive_a_restart()
    {
        var first = new RouteUsageStore(Folder, _clock);
        first.Record("GET", "/api/tasks/{id}", RouteUsageCallerClasses.Browser, 200, viaAlias: false);
        first.Record("get", "/api/tasks/{id}", RouteUsageCallerClasses.Browser, 404, viaAlias: true);
        first.Record("POST", "/api/tasks/{id}/move", RouteUsageCallerClasses.Token, 204, viaAlias: false);
        Assert.True(first.Flush());

        _clock.Advance(TimeSpan.FromDays(1));
        var second = new RouteUsageStore(Folder, _clock);
        second.Record("GET", "/api/tasks/{id}", RouteUsageCallerClasses.Browser, 200, viaAlias: false);
        Assert.True(second.Flush());

        var snapshot = new RouteUsageStore(Folder, _clock).Snapshot();
        Assert.Equal(new DateTime(2026, 12, 6, 9, 0, 0, DateTimeKind.Utc), snapshot.CountingSince);
        var read = Assert.Single(snapshot.Routes, record => record.Template == "/api/tasks/{id}");
        Assert.Equal(("GET", RouteUsageCallerClasses.Browser, 3L, 1L), (read.Method, read.CallerClass, read.Counts.Total, read.Counts.ViaAlias));
        Assert.Equal(2, read.Counts.Statuses["2xx"]);
        Assert.Equal(1, read.Counts.Statuses["4xx"]);
        Assert.Equal(["2026-12-06", "2026-12-07"], read.Days.Keys);
        Assert.Equal(new DateTime(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc), read.Counts.LastSeenAt);
        Assert.Single(snapshot.Routes, record => record.Template == "/api/tasks/{id}/move" && record.CallerClass == RouteUsageCallerClasses.Token);
    }

    [Fact]
    public void Daily_buckets_end_after_the_retention_but_the_totals_stay()
    {
        var store = new RouteUsageStore(Folder, _clock);
        store.Record("GET", "/api/runner/status", RouteUsageCallerClasses.Runner, 200, viaAlias: false);
        _clock.Advance(RouteUsageStore.DailyRetention + TimeSpan.FromDays(2));
        store.Record("GET", "/api/runner/status", RouteUsageCallerClasses.Runner, 500, viaAlias: false);
        Assert.True(store.Flush());

        var record = Assert.Single(new RouteUsageStore(Folder, _clock).Snapshot().Routes);
        Assert.Equal(2, record.Counts.Total);
        Assert.Equal(1, record.Counts.Statuses["5xx"]);
        Assert.Single(record.Days);
    }

    [Fact]
    public void An_unreadable_file_is_set_aside_and_counting_starts_again()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, RouteUsageStore.FileName), "{ not json");

        var store = new RouteUsageStore(Folder, _clock);

        Assert.Empty(store.Snapshot().Routes);
        Assert.Null(store.Seed);
        Assert.Single(Directory.GetFiles(Folder, RouteUsageStore.FileName + ".unreadable-*"));
        Assert.True(store.Flush());
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, new RouteUsageStore(Folder, _clock).CountingSince);
    }

    [Fact]
    public void The_seed_is_applied_once()
    {
        var store = new RouteUsageStore(Folder, _clock);
        var at = _clock.GetUtcNow().UtcDateTime.AddDays(-30);
        var info = new RouteUsageSeedInfo(_clock.GetUtcNow().UtcDateTime, store.CountingSince, 1, 1, 0, at);
        RouteUsageSeedCall[] calls = [new("POST", "/api/tasks/{id}/move", RouteUsageCallerClasses.OperatorTool, 200, at)];

        Assert.True(store.ApplySeed(info, calls));
        Assert.False(store.ApplySeed(info, calls));
        Assert.True(store.Flush());

        var reloaded = new RouteUsageStore(Folder, _clock);
        Assert.NotNull(reloaded.Seed);
        var record = Assert.Single(reloaded.Snapshot().Routes);
        Assert.Equal((1L, at), (record.Counts.Total, record.Counts.FirstSeenAt));
    }

    [Fact]
    public async Task The_store_keeps_no_identity_query_or_body()
    {
        var store = new RouteUsageStore(Folder, _clock);
        var middleware = new RouteUsageMiddleware(async context =>
        {
            context.Items[AccessSecurityMiddleware.HumanPrincipalItem] = Human("usr_private_7f3", "private.person");
            context.Items["ClientId"] = "usr_private_7f3";
            using var reader = new StreamReader(context.Request.Body);
            await reader.ReadToEndAsync();
            context.Response.StatusCode = 204;
        }, store, NullLogger<RouteUsageMiddleware>.Instance);
        var request = Context("POST", "/api/tasks/AGT-9931/move", "/api/tasks/{id}/move");
        request.Request.QueryString = new QueryString("?project=SECRETPROJECT&reason=QUERYSECRET");
        request.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"reason\":\"BODYSECRET\"}"));
        request.Request.Headers.Cookie = "agentstudio-session=COOKIESECRET";

        await middleware.InvokeAsync(request);
        Assert.True(store.Flush());

        var text = File.ReadAllText(store.FilePath);
        Assert.Contains("/api/tasks/{id}/move", text, StringComparison.Ordinal);
        Assert.Contains("\"browser\"", text, StringComparison.Ordinal);
        foreach (var secret in new[] { "usr_private_7f3", "private.person", "AGT-9931", "SECRETPROJECT", "QUERYSECRET", "BODYSECRET", "COOKIESECRET" })
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_template_comes_from_the_endpoint_and_an_alias_hit_is_marked()
    {
        var store = new RouteUsageStore(Folder, _clock);
        var middleware = new RouteUsageMiddleware(_ => Task.CompletedTask, store, NullLogger<RouteUsageMiddleware>.Instance);
        var aliased = Context("GET", "/api/tasks/grouped", "/api/tasks/grouped");
        aliased.Items[StudioV1LegacyRouteAlias.OriginalPathItem] = "/api/v1/studio/board";
        await middleware.InvokeAsync(aliased);
        await middleware.InvokeAsync(Context("GET", "/api/v1/protocol", "/api/v1/protocol"));
        await middleware.InvokeAsync(Context("GET", "/api/no-such-route/AGT-5", null));
        await middleware.InvokeAsync(Context("GET", "/assets/app.js", null));
        var failing = new RouteUsageMiddleware(_ => throw new InvalidOperationException("boom"), store, NullLogger<RouteUsageMiddleware>.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.InvokeAsync(Context("GET", "/api/runner/status", "/api/runner/status")));

        var routes = store.Snapshot().Routes;
        Assert.Equal(1, Assert.Single(routes, record => record.Template == "/api/tasks/grouped").Counts.ViaAlias);
        Assert.Equal(0, Assert.Single(routes, record => record.Template == "/api/v1/protocol").Counts.ViaAlias);
        Assert.Single(routes, record => record.Template == RouteUsageStore.UnmatchedTemplate);
        Assert.Equal(1, Assert.Single(routes, record => record.Template == "/api/runner/status").Counts.Statuses["5xx"]);
        Assert.Equal(4, routes.Count);
    }

    [Fact]
    public void Each_caller_class_is_derived_from_the_established_credential()
    {
        Assert.Equal(RouteUsageCallerClasses.Browser, Classify(context =>
            context.Items[AccessSecurityMiddleware.HumanPrincipalItem] = Human("usr_1", "owner")));
        Assert.Equal(RouteUsageCallerClasses.Runner, Classify(context =>
            context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] = new RunnerPrincipal("run_1", "host-1", "cred_1", new HashSet<string>())));
        Assert.Equal(RouteUsageCallerClasses.OperatorTool, Classify(context =>
            context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] = new ServiceAccountPrincipal(
                "sa_1", "operator", "tok_1", Operator: new OperatorActor("oa_1", "ses_1", "usr_1"))));
        Assert.Equal(RouteUsageCallerClasses.OperatorTool, Classify(context =>
            context.Request.Headers["X-Client-Id"] = "studio-op"));
        Assert.Equal(RouteUsageCallerClasses.OperatorTool, Classify(context =>
            context.Request.Headers["X-Client-Id"] = "Operator-Session"));
        Assert.Equal(RouteUsageCallerClasses.OperatorTool, Classify(context =>
            context.Request.Headers.Authorization = "Bearer " + AccessSecurityStore.OperatorSessionTokenPrefix + ".ses_1." + Guid.NewGuid().ToString("N")));
        // An API token also carries a projected human principal; the token decides.
        Assert.Equal(RouteUsageCallerClasses.Token, Classify(context =>
        {
            context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] = new ServiceAccountPrincipal("sa_2", "build bot", "tok_2");
            context.Items[AccessSecurityMiddleware.HumanPrincipalItem] = Human("usr_1", "owner");
        }));
        // A bearer a handler verifies itself (deploy reporter, telemetry ingest).
        Assert.Equal(RouteUsageCallerClasses.Token, Classify(context =>
            context.Request.Headers.Authorization = "Bearer " + Guid.NewGuid().ToString("N")));
        Assert.Equal(RouteUsageCallerClasses.Unauthenticated, Classify(context =>
            context.Request.Headers.Authorization = "Bearer " + Guid.NewGuid().ToString("N"), status: 401));
        Assert.Equal(RouteUsageCallerClasses.Unauthenticated, Classify(context =>
            context.Request.Headers["X-Client-Id"] = "local-default"));
        // The local profile sets no principal; a session cookie a handler accepted marks the browser.
        Assert.Equal(RouteUsageCallerClasses.Browser, Classify(context =>
            context.Request.Headers.Cookie = AccessSecurityStore.InsecureSessionCookieName + "=" + Guid.NewGuid().ToString("N")));
        Assert.Equal(RouteUsageCallerClasses.Unauthenticated, Classify(context =>
            context.Request.Headers.Cookie = AccessSecurityStore.SessionCookieName + "=" + Guid.NewGuid().ToString("N"), status: 401));
    }

    [Fact]
    public async Task An_api_token_and_a_runner_are_classified_after_the_access_middleware_ran()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root, ["Security:Profile"] = "networked",
        }).Build();
        var security = new AccessSecurityStore(configuration, NullLogger<AccessSecurityStore>.Instance, _clock);
        var owner = security.Bootstrap(new BootstrapRequest("owner", "correct horse battery staple!", "Owner")).User;
        var token = security.CreateApiToken(new CreateApiTokenRequest("automation", StudioRoles.Operator,
            ["mine"], _clock.GetUtcNow().UtcDateTime.AddDays(1)), owner.Id);
        var runner = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest("host-1", null, null, null)).Code);
        var store = new RouteUsageStore(Folder, _clock);
        var access = new AccessSecurityMiddleware(context => { context.Response.StatusCode = 204; return Task.CompletedTask; },
            configuration, security);
        var counter = new RouteUsageMiddleware(access.InvokeAsync, store, NullLogger<RouteUsageMiddleware>.Instance);

        var tokenCall = Context("POST", "/api/projects/mine/batch-gate/close-now", "/api/projects/{projectName}/batch-gate/close-now");
        tokenCall.Request.Headers.Authorization = "Bearer " + token.Secret;
        await counter.InvokeAsync(tokenCall);
        var runnerCall = Context("GET", "/api/runner/status", "/api/runner/status");
        runnerCall.Request.Headers.Authorization = "Bearer " + runner.Secret;
        await counter.InvokeAsync(runnerCall);

        var routes = store.Snapshot().Routes;
        Assert.Equal(204, tokenCall.Response.StatusCode);
        Assert.Equal(RouteUsageCallerClasses.Token,
            Assert.Single(routes, record => record.Template == "/api/projects/{projectName}/batch-gate/close-now").CallerClass);
        Assert.Equal(RouteUsageCallerClasses.Runner,
            Assert.Single(routes, record => record.Template == "/api/runner/status").CallerClass);
    }

    private static string Classify(Action<DefaultHttpContext> arrange, int status = 200)
    {
        var context = new DefaultHttpContext();
        arrange(context);
        return RouteUsageCallerClassifier.Classify(context, status);
    }

    private static DefaultHttpContext Context(string method, string path, string? template)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Method = method;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        if (template is not null)
            context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(template), 0,
                new EndpointMetadataCollection(new HttpMethodMetadata([method])), template));
        return context;
    }

    private HumanPrincipal Human(string id, string username)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        return new HumanPrincipal(
            new StudioUser { Id = id, Username = username, DisplayName = username, Role = StudioRoles.Owner, PasswordHash = "x" },
            new StudioSession
            {
                Id = "ses_" + id, UserId = id, TokenHash = "h", CsrfHash = "c", CreatedAt = now, LastSeenAt = now,
                ExpiresAt = now.AddHours(1), AbsoluteExpiresAt = now.AddHours(8),
            });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
