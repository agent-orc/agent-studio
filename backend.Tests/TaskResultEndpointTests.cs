using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TaskResultEndpointTests(TaskResultEndpointTests.ArtifactHost host) : IClassFixture<TaskResultEndpointTests.ArtifactHost>
{
    private TaskArtifactFixture Files => _files ??= host.NewCard();
    private TaskArtifactFixture? _files;
    private static readonly DateTimeOffset Start = new(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Cards_on_the_same_host_have_separate_artifact_trees()
    {
        var first = Files;
        first.Write("results/nested/proof.png");
        var second = host.NewCard();
        Assert.NotEqual(first.Job, second.Job);
        var scanner = host.Services.GetRequiredService<TaskScannerService>();
        Assert.NotNull(scanner.FindJob(first.TaskId, first.Watch));
        Assert.NotNull(scanner.FindJob(second.TaskId, second.Watch));
        using var client = host.Factory.CreateClient();
        using var own = await client.GetAsync(Url("results", first));
        using var other = await client.GetAsync(Url("results", second));
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    [Theory]
    [InlineData("results", "leaf")]
    [InlineData("results", "ancestor")]
    [InlineData("results", "root")]
    [InlineData("screenshot", "leaf")]
    [InlineData("screenshot", "ancestor")]
    [InlineData("screenshot", "root")]
    [InlineData("attachments", "leaf")]
    [InlineData("attachments", "root")]
    public async Task LinkedArtifact_ReturnsNotFound(string route, string kind)
    {
        if (route == "attachments" && kind == "leaf")
        {
            var outside = Path.Combine(Files.Root, Files.TaskId + "-outside.png");
            File.WriteAllText(outside, "harmless outside fixture");
            Directory.CreateDirectory(Path.Combine(Files.Job, "attachments"));
            File.CreateSymbolicLink(Path.Combine(Files.Job, "attachments", "proof.png"), outside);
        }
        else Files.Link(route == "screenshot" ? "results" : route, kind);
        var factory = host.Factory;
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(Url(route));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("results")]
    [InlineData("screenshot")]
    [InlineData("attachments")]
    public async Task RegularArtifact_StreamsFixtureBytes(string route)
    {
        var relative = route == "attachments" ? "attachments/proof.png" : "results/nested/proof.png";
        var path = Files.Write(relative);
        var factory = host.Factory;
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(Url(route));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(File.ReadAllBytes(path), await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("results-private")]
    [InlineData("RESULTS-private")]
    public async Task AbsoluteSiblingScreenshot_ReturnsNotFound(string sibling)
    {
        var path = Files.Write(sibling + "/secret.png");
        var factory = host.Factory;
        using var client = factory.CreateClient();
        using var response = await client.GetAsync($"/api/tasks/{Files.TaskId}/screenshot?path={Uri.EscapeDataString(path)}&watchPath={Uri.EscapeDataString(Files.Watch)}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task NestedReportLinks_KeepHtmlSandboxDispositionAndImageRangeServing()
    {
        var report = Files.Write("results/reports/report.html");
        File.WriteAllText(report, "<a href='proof.png'>Evidence</a>");
        var image = Files.Write("results/reports/proof.png");
        var factory = host.Factory;
        using var client = factory.CreateClient();
        var prefix = $"/api/tasks/{Files.TaskId}/results/reports/";
        var query = "?watchPath=" + Uri.EscapeDataString(Files.Watch);
        using var request = new HttpRequestMessage(HttpMethod.Get, prefix + "report.html" + query);
        request.Headers.Add("Sec-Fetch-Dest", "iframe");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("inline", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Contains("sandbox", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal(File.ReadAllText(report), await response.Content.ReadAsStringAsync());
        using var range = new HttpRequestMessage(HttpMethod.Get, prefix + "proof.png" + query);
        range.Headers.Range = new RangeHeaderValue(0, 7);
        using var imageResponse = await client.SendAsync(range);
        Assert.Equal(HttpStatusCode.PartialContent, imageResponse.StatusCode);
        Assert.Equal(File.ReadAllBytes(image)[..8], await imageResponse.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("results")]
    [InlineData("screenshot")]
    [InlineData("attachments")]
    public async Task LinkedTaskFolder_ReturnsNotFound(string route)
    {
        Files.Write("results/nested/proof.png");
        Files.Write("attachments/proof.png");
        var factory = host.Factory;
        // Warm the scanner before replacing the authoritative folder with a link.
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        Assert.NotNull(scanner.FindJob(Files.TaskId, Files.Watch));
        var moved = Path.Combine(Files.Root, Files.TaskId + "-outside-task");
        Directory.Move(Files.Job, moved);
        Directory.CreateSymbolicLink(Files.Job, moved);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(Url(route));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task NetworkedArtifactReads_PreserveHumanOperatorAndRevocationAdmission()
    {
        using var files = new TaskArtifactFixture();
        files.Write("results/nested/proof.png");
        files.Write("attachments/proof.png");
        files.Write("results/run.log");
        var outside = Path.Combine(files.Root, "outside.log");
        File.WriteAllText(outside, "harmless outside fixture");
        File.CreateSymbolicLink(Path.Combine(files.Job, "results", "report.png"), outside);
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
            Configure(builder, files.Root, new FakeTimeProvider(Start), networked: true));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var password = "fixture password " + Guid.NewGuid().ToString("N");
        var owner = store.Bootstrap(new BootstrapRequest("fixture.owner", password, null));
        var principal = store.AuthenticateSession(owner.SessionToken)!;
        var secret = store.BeginTotpEnrollment(principal);
        store.ConfirmTotpEnrollment(principal, SecondFactorCodes.CurrentTotp(secret,
            factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime));
        var invite = store.InviteUser(new InviteUserRequest("fixture.reader", "Reader", StudioRoles.Contributor, ["test"]));
        var reader = store.AcceptInvitation(new AcceptInvitationRequest(invite.Token, password));
        var outsiderInvite = store.InviteUser(new InviteUserRequest("fixture.outsider", "Outsider", StudioRoles.Operator, ["elsewhere"]));
        var outsider = store.AcceptInvitation(new AcceptInvitationRequest(outsiderInvite.Token, password));
        var agent = store.CreateOperatorAgent(new CreateOperatorAgentRequest("fixture operator", null,
            [new IamGrantRequest(IamRoles.Developer, IamScope.ForProject("test"))]), owner.User.Id);
        var token = store.StartOperatorSession(agent.Id, new StartOperatorSessionRequest(null, null), owner.User.Id).Secret;
        Assert.NotNull(store.AuthenticateOperatorSession(token, recordUse: false));

        foreach (var route in new[] { "results", "screenshot", "attachments" })
        {
            await Expect(Url(route, files), null, false, HttpStatusCode.Unauthorized);
            await Expect(Url(route, files), outsider.SessionToken, false, HttpStatusCode.Forbidden);
            await Expect(Url(route, files), owner.SessionToken, false, HttpStatusCode.OK);
            // Attachments retain their existing runner-credential gate for service identities.
            await Expect(Url(route, files), token, true,
                route == "attachments" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        }
        // AGT-5597: everybody who may read the card reads its pairs, nobody else.
        await Expect(Url("picture-pairs", files), null, false, HttpStatusCode.Unauthorized);
        await Expect(Url("picture-pairs", files), outsider.SessionToken, false, HttpStatusCode.Forbidden);
        await Expect(Url("picture-pairs", files), reader.SessionToken, false, HttpStatusCode.OK);
        await Expect(Url("picture-pairs", files), owner.SessionToken, false, HttpStatusCode.OK);
        await Expect(Url("picture-pairs", files), token, true, HttpStatusCode.OK);
        await Expect(Url("pictures", files), null, false, HttpStatusCode.Unauthorized);
        await Expect(Url("pictures", files), outsider.SessionToken, false, HttpStatusCode.Forbidden);
        await Expect(Url("pictures", files), reader.SessionToken, false, HttpStatusCode.OK);
        await Expect(Url("results", files), reader.SessionToken, false, HttpStatusCode.OK);
        var prefix = $"/api/tasks/{files.TaskId}/results/";
        var query = "?watchPath=" + Uri.EscapeDataString(files.Watch);
        await Expect(prefix + "run.log" + query, reader.SessionToken, false, HttpStatusCode.Forbidden);
        await Expect(prefix + "report.png" + query, reader.SessionToken, false, HttpStatusCode.NotFound);

        store.EndOperatorAccess(null, OperatorKillActor.Owner(owner.User.Id));
        foreach (var route in new[] { "results", "screenshot", "attachments" })
        {
            await Expect(Url(route, files), token, true, HttpStatusCode.Unauthorized);
            await Expect(Url(route, files), owner.SessionToken, false, HttpStatusCode.OK);
        }

        async Task Expect(string url, string? credential, bool bearer, HttpStatusCode status)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (bearer) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            else if (credential is not null) request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={credential}");
            using var response = await client.SendAsync(request);
            Assert.True(response.StatusCode == status,
                $"GET {url}, bearer={bearer}: expected {status}, got {response.StatusCode}.");
        }
    }

    [Theory]
    [InlineData("/api/tasks/{jobId}/results/{**path}")]
    [InlineData("/api/tasks/{jobId}/attachments/{fileName}")]
    [InlineData("/api/tasks/{jobId}/screenshot")]
    [InlineData("/api/tasks/{jobId}/picture-pairs")]
    [InlineData("/api/tasks/{jobId}/pictures")]
    public async Task ArtifactReadProtocols_KeepDeclaredProjectReadAndObserveClassification(string pattern)
    {
        foreach (var method in new[] { "GET", "HEAD", "OPTIONS" })
        {
            Assert.Equal(IamPermissions.ProjectRead, RoutePermissionCatalog.Resolve(method, pattern)?.Permission);
            var context = new DefaultHttpContext();
            context.Request.Method = method;
            var operation = await OperatorRequestClassifier.ClassifyAsync(context, true, null, (_, _) => null, _ => null);
            Assert.Equal(OperatorOperationIds.Observe, operation?.Id);
            Assert.Equal(OperatorTier.T0, operation?.Tier);
        }
    }

    private string Url(string route) => Url(route, Files);

    private static string Url(string route, TaskArtifactFixture files) => $"/api/tasks/{files.TaskId}/" + (route switch
    {
        "screenshot" => "screenshot?path=nested%2Fproof.png&",
        "attachments" => "attachments/proof.png?",
        "picture-pairs" => "picture-pairs?",
        "pictures" => "pictures?",
        _ => "results/nested/proof.png?",
    }) + "watchPath=" + Uri.EscapeDataString(files.Watch);

    public sealed class ArtifactHost() : SharedTestHost("artifact-boundary-")
    {
        protected override void ConfigureHost(IWebHostBuilder builder)
            => Configure(builder, Root, new FakeTimeProvider(Start), networked: false);

        internal TaskArtifactFixture NewCard()
        {
            var files = new TaskArtifactFixture(Root, "ARTIFACT-" + Guid.NewGuid().ToString("N"));
            Services.GetRequiredService<TaskScannerService>().InvalidateCache();
            Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
            return files;
        }
    }

    private static void Configure(IWebHostBuilder builder, string root, TimeProvider clock, bool networked)
    {
        var workspace = Path.Combine(root, "workspace");
        var watch = Path.Combine(workspace, "projects", "test");
        Directory.CreateDirectory(watch);
        builder.UseEnvironment("Test");
        builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = workspace,
            ["Security:Profile"] = networked ? "networked" : "local",
            ["AllowedHosts"] = "studio.test;localhost",
            ["Secrets:KeyFile"] = Path.Combine(root, "fixture.kek"),
            ["Secrets:KeyEnvironmentVariable"] = "AGT4108_UNSET_" + Guid.NewGuid().ToString("N"),
            ["WatchPaths:0:Name"] = "test",
            ["WatchPaths:0:Path"] = watch,
            ["WatchPaths:0:RootPath"] = watch,
            ["WatchPaths:0:RepositoryPath"] = watch,
        }));
    }
}
