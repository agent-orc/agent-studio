using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Magazine;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed class MagazineReadStateTests
{
    private static object Report(string body) => new
    {
        title = "Reader state report", summary = "A report with two revisions.", body, kind = "report",
        items = new[]
        {
            new
            {
                id = "release-review", headline = "Review the release", importance = 95,
                howDerived = "Release audit", evidence = new[] { "Release notes" },
                proposal = "Review the release notes.", needsOwner = true,
            },
        },
    };

    [Fact]
    public async Task Private_state_follows_the_user_and_canonical_scope_without_changing_content()
    {
        using var host = new MagazineEndpointTests.Host();
        const string slug = "reader-report";
        var article = $"/api/magazine/{host.AlphaScope}/{slug}";
        var list = $"/api/magazine?scope={host.AlphaScope}";
        var privateList = list + "&includeReadState=true";
        var access = host.Services.GetRequiredService<AccessSecurityStore>();
        var login = access.Login("alpha.viewer", "another long passphrase!", "viewer-second-device");
        var secondDevice = new MagazineEndpointTests.Session(login.SessionToken, login.CsrfToken);
        var viewer = host.AlphaViewerSession;

        Assert.Equal(HttpStatusCode.Created, (await host.Send("PUT", article, Report("First"), host.OwnerSession)).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.Send("PUT", article, Report("Second"), host.OwnerSession, ifMatch: "\"1\"")).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.Send("GET", article + "?revision=1", null, viewer)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Send("GET", article + "?revision=3", null, viewer)).Status);
        Assert.Empty(Seen(await host.Send("GET", privateList, null, viewer)));

        var project = host.Services.GetRequiredService<ProjectRegistry>().FindById(host.AlphaId)!;
        var alias = $"/api/magazine/project:{project.ShortCode}/{slug}";
        Assert.Equal(HttpStatusCode.OK, (await host.Send("POST", alias + "/read-state", new { revision = 1 }, viewer)).Status);
        Assert.Equal(1, Seen(await host.Send("GET", privateList, null, secondDevice))[slug]);

        var future = await host.Send("POST", article + "/read-state", new { revision = 3 }, viewer);
        Assert.Equal(HttpStatusCode.NotFound, future.Status);
        Assert.Equal(1, Seen(await host.Send("GET", privateList, null, viewer))[slug]);
        var withoutCsrf = await host.Send("POST", article + "/read-state", new { revision = 2 }, viewer with { Csrf = "" });
        Assert.Equal(HttpStatusCode.Forbidden, withoutCsrf.Status);

        var concurrent = await Task.WhenAll(new[] { 2, 1, 1, 2 }.Select(revision =>
            host.Send("POST", article + "/read-state", new { revision }, viewer)));
        Assert.All(concurrent, reply => Assert.Equal(HttpStatusCode.OK, reply.Status));
        var stale = await host.Send("POST", article + "/read-state", new { revision = 1 }, secondDevice);
        Assert.Equal(HttpStatusCode.OK, stale.Status);
        Assert.Equal(2, Revision(stale.Body));

        var after = await host.Send("GET", privateList, null, secondDevice);
        Assert.Equal(2, Seen(after)[slug]);
        Assert.Contains("no-store", after.CacheControl);
        Assert.Contains("no-store", stale.CacheControl);
        Assert.Empty(Seen(await host.Send("GET", privateList, null, host.AlphaProductSession)));
        Assert.Empty(Seen(await host.Send("GET", privateList, null, bearer: host.ViewerToken)));
        Assert.DoesNotContain("readState", (await host.Send("GET", list, null, host.OwnerSession)).Body);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await host.Send("POST", article + "/read-state", new { revision = 2 }, bearer: host.ViewerToken)).Status);

        var workspaceScope = $"workspace:{host.AlphaWorkspaceId}";
        var workspaceArticle = $"/api/magazine/{workspaceScope}/{slug}";
        Assert.Equal(HttpStatusCode.Created, (await host.Send("PUT", workspaceArticle, Report("Workspace"), host.OwnerSession)).Status);
        Assert.Empty(Seen(await host.Send("GET", $"/api/magazine?scope={workspaceScope}&includeReadState=true", null, viewer)));
        Assert.Equal(HttpStatusCode.OK,
            (await host.Send("POST", workspaceArticle + "/read-state", new { revision = 1 }, host.AlphaProductSession)).Status);
        Assert.Equal(1, Seen(await host.Send("GET", $"/api/magazine?scope={workspaceScope}&includeReadState=true",
            null, host.AlphaProductSession))[slug]);

        foreach (var reader in new[] { viewer, host.AlphaProductSession })
        {
            Assert.Equal(HttpStatusCode.Forbidden,
                (await host.Send("GET", $"/api/magazine?scope={host.BetaScope}&includeReadState=true", null, reader)).Status);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await host.Send("POST", $"/api/magazine/{host.BetaScope}/{slug}/read-state", new { revision = 1 }, reader)).Status);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await host.Send("POST", "/api/auth/logout", new { }, viewer)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Send("GET", privateList, null, viewer)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Send("POST", article + "/read-state", new { revision = 2 }, viewer)).Status);
        Assert.Equal(2, Seen(await host.Send("GET", privateList, null, secondDevice))[slug]);

        using var history = JsonDocument.Parse((await host.Send("GET", article + "/history", null, host.OwnerSession)).Body);
        Assert.Equal(2, history.RootElement.GetProperty("revisions").GetArrayLength());
        var magazine = host.Services.GetRequiredService<MagazineStore>();
        Assert.True(MagazineScope.TryParse(host.AlphaScope, out var scope));
        var ownerEvent = Assert.Single(Assert.Single(magazine.OwnerAttention(scope)).State.Events);
        Assert.Null(ownerEvent.ClosedAtRevision);
        var restarted = new MagazineReadStateStore(host.Services.GetRequiredService<IConfiguration>(), new AtomicJsonFileWriter());
        var viewerPrincipal = access.AuthenticateSession(login.SessionToken)!;
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Items[AccessSecurityMiddleware.HumanPrincipalItem] = viewerPrincipal;
        Assert.Equal(2, restarted.Read(restarted.Reader(context)!, scope)[slug]);
    }

    [Fact]
    public async Task A_failed_acknowledgement_keeps_the_previous_cursor_and_can_be_retried()
    {
        var writer = new FailReaderWrite();
        using var host = new MagazineEndpointTests.Host(services => services.AddSingleton<IAtomicJsonFileWriter>(writer));
        var path = $"/api/magazine/{host.AlphaScope}/retry-report";
        var list = $"/api/magazine?scope={host.AlphaScope}&includeReadState=true";
        var viewer = host.AlphaViewerSession;
        Assert.Equal(HttpStatusCode.Created, (await host.Send("PUT", path, Report("First"), host.OwnerSession)).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.Send("POST", path + "/read-state", new { revision = 1 }, viewer)).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.Send("PUT", path, Report("Second"), host.OwnerSession, ifMatch: "\"1\"")).Status);

        writer.FailNextReadStateWrite = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            (await host.Send("POST", path + "/read-state", new { revision = 2 }, viewer)).Status);
        Assert.Equal(1, Seen(await host.Send("GET", list, null, viewer))["retry-report"]);
        Assert.Equal(2, Revision((await host.Send("GET", path, null, viewer)).Body));
        Assert.Equal(HttpStatusCode.OK, (await host.Send("POST", path + "/read-state", new { revision = 2 }, viewer)).Status);
        Assert.Equal(2, Seen(await host.Send("GET", list, null, viewer))["retry-report"]);
    }

    [Fact]
    public async Task Local_profile_uses_a_separate_namespace_without_a_session()
    {
        var root = Directory.CreateTempSubdirectory("magazine-local-").FullName;
        try
        {
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = root,
                    ["Security:Profile"] = SecurityProfiles.Local,
                }));
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            const string article = "/api/magazine/installation/local-report";
            const string list = "/api/magazine?scope=installation&includeReadState=true";
            using var created = await client.PutAsJsonAsync(article, Report("Local article"));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            using var before = JsonDocument.Parse(await client.GetStringAsync(list));
            Assert.Empty(before.RootElement.GetProperty("readState").EnumerateObject());
            using var acknowledged = await client.PostAsJsonAsync(article + "/read-state", new { revision = 1 });
            Assert.Equal(HttpStatusCode.OK, acknowledged.StatusCode);
            using var after = JsonDocument.Parse(await client.GetStringAsync(list));
            Assert.Equal(1, after.RootElement.GetProperty("readState").GetProperty("local-report").GetInt32());
            Assert.True(File.Exists(Path.Combine(root, ".magazine", ".read-state", "local", "installation.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static Dictionary<string, int> Seen(MagazineEndpointTests.Reply reply)
    {
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        using var document = JsonDocument.Parse(reply.Body);
        return document.RootElement.GetProperty("readState").Deserialize<Dictionary<string, int>>()!;
    }

    private static int Revision(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("revision").GetInt32();
    }

    private sealed class FailReaderWrite : IAtomicJsonFileWriter
    {
        private readonly AtomicJsonFileWriter _inner = new();
        public bool FailNextReadStateWrite { get; set; }

        public void Write(string path, string content)
        {
            if (FailNextReadStateWrite && path.Split(Path.DirectorySeparatorChar).Contains(".read-state"))
            {
                FailNextReadStateWrite = false;
                throw new IOException("Injected reader-state write failure.");
            }
            _inner.Write(path, content);
        }
    }
}
