using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Projects;
using AgentStudio.Review;
using AgentStudio.Security;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5565: the quick mark of a card, its rights and its refusals, through the real route.</summary>
public sealed class QuickMarkEndpointTests : IDisposable
{
    private const string Project = "demo";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "studio-quick-mark-" + Guid.NewGuid().ToString("N"));
    private string? _live = new('a', 40);

    public void Dispose() => TestTempRoot.TryDelete(_root);

    [Fact]
    public async Task Owner_sets_reads_changes_and_removes_the_mark_with_one_timeline_row_each()
    {
        var folder = Seed("QM-1");
        await using var factory = Factory(QuickChangeModes.BetaAndMaster);
        using var client = Client(factory);
        var owner = Owner(factory);

        var set = await Mark(client, owner, "QM-1", "beta");
        Assert.True(set.Body.GetProperty("changed").GetBoolean());
        Assert.Equal("beta", set.Body.GetProperty("quick").GetProperty("target").GetString());
        Assert.Equal("beta", (await Detail(client, owner, "QM-1")).GetProperty("quick").GetProperty("target").GetString());
        var row = Assert.Single(Rows(folder));
        Assert.Equal("beta", row.GetProperty("details").GetProperty("target").GetString());
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("actor").GetString()));

        Assert.False((await Mark(client, owner, "QM-1", "beta")).Body.GetProperty("changed").GetBoolean());
        Assert.Single(Rows(folder));

        Assert.Equal(HttpStatusCode.OK, (await Mark(client, owner, "QM-1", "master")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Mark(client, owner, "QM-1", null)).Status);
        Assert.False((await Detail(client, owner, "QM-1")).TryGetProperty("quick", out _));
        Assert.DoesNotContain("\"quick\"", File.ReadAllText(Path.Combine(folder, "task.json")));
        var rows = Rows(folder);
        Assert.Equal(["beta", "master", ""], rows.Select(item => item.GetProperty("details").GetProperty("target").GetString()));
        Assert.Equal("master", rows[2].GetProperty("details").GetProperty("previousTarget").GetString());
    }

    private const string Wishes = "/api/projects/demo/deploy/quick-changes";

    [Fact]
    public async Task A_repeated_wish_is_one_marked_card_before_Ready_and_leaves_the_running_card_alone()
    {
        Seed("QM-10");
        await using var factory = Factory(QuickChangeModes.Beta);
        using var client = Client(factory);
        var owner = Owner(factory);
        // Seed the active run after startup, which recovers abandoned Progress cards.
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        Seed("QM-11", TaskStates.Progress);
        scanner.InvalidateCache();
        Assert.Equal(TaskStates.Progress, scanner.FindJob("QM-11")!.State);
        var wish = new { requestId = "wish-12", target = "beta", text = "Fix the phone heading" };
        var first = await Send(client, owner, HttpMethod.Post, Wishes, wish);
        Assert.True(first.Status == HttpStatusCode.OK, $"{first.Status}: {first.Body}");
        var key = first.Body.GetProperty("key").GetString()!;
        Assert.Equal(key, (await Send(client, owner, HttpMethod.Post, Wishes, wish)).Body.GetProperty("key").GetString());
        var ready = scanner.ScanAllJobs().Where(card => card.State == TaskStates.Ready).OrderBy(card => card.Order).ToArray();
        Assert.Equal(2, ready.Length);
        Assert.Equal(key, ready[0].Key ?? ready[0].Id);
        Assert.Equal(wish.text, File.ReadAllText(Path.Combine(ready[0].FolderPath, "prompt.md")));
        Assert.Equal("beta", ready[0].Quick?.Target);
        Assert.Equal(TaskModes.Coding, ready[0].Mode);
        var snapshot = await Send(client, owner, HttpMethod.Get, "/api/projects/demo/deploy/quick-wishes", null);
        Assert.Equal(HttpStatusCode.OK, snapshot.Status);
        Assert.Equal(key, Assert.Single(snapshot.Body.GetProperty("cards").EnumerateArray()).GetProperty("key").GetString());
        Assert.Equal("beta", Assert.Single(snapshot.Body.GetProperty("targets").EnumerateArray()).GetProperty("target").GetString());
        Assert.Equal(TaskStates.Progress, scanner.FindJob("QM-11")!.State);
    }

    [Theory]
    [InlineData(TaskStates.AutoReview, null)]
    [InlineData(TaskStates.Ready, ReviewSubjectStore.FileName)]
    [InlineData(TaskStates.Ready, ReviewSubjectStore.FileName + ".invalidated")]
    public async Task After_the_delivery_the_mark_can_be_neither_set_changed_nor_removed(string state, string? evidence)
    {
        var folder = Seed("QM-2", state, quick: "beta");
        if (evidence is not null) File.WriteAllText(Path.Combine(TaskPaths.LogsDir(folder), evidence), "{}");
        await using var factory = Factory(QuickChangeModes.BetaAndMaster);
        using var client = Client(factory);
        var owner = Owner(factory);
        foreach (var target in new[] { "beta", "master", null })
        {
            var refused = await Mark(client, owner, "QM-2", target);
            Assert.Equal(HttpStatusCode.Conflict, refused.Status);
            Assert.Equal("card-delivered", refused.Body.GetProperty("error").GetString());
        }
        Assert.Empty(Rows(folder));
        Assert.Contains("\"beta\"", File.ReadAllText(Path.Combine(folder, "task.json")));
    }

    [Fact]
    public async Task Card_rights_without_the_deploy_right_for_the_target_are_refused()
    {
        var folder = Seed("QM-3");
        await using var factory = Factory(QuickChangeModes.BetaAndMaster);
        using var client = Client(factory);
        Owner(factory);
        var project = factory.Services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>()
            .FindByIdOrDisplayName(Project)!.Id;
        var product = SignIn(factory, "product.person", new IamGrantRequest(IamRoles.Contributor, IamScope.ForProject(project)));
        var developer = SignIn(factory, "team.developer", new IamGrantRequest(IamRoles.Developer, IamScope.ForProject(project)));

        // The Product role writes cards and deploys nowhere; its route list stops it before the handler.
        foreach (var target in new[] { "beta", "master" })
            Assert.Equal(HttpStatusCode.Forbidden, (await Mark(client, product, "QM-3", target)).Status);
        var master = await Mark(client, developer, "QM-3", "master");
        Assert.Equal(HttpStatusCode.Forbidden, master.Status);
        Assert.Equal("quick-deploy-right-required", master.Body.GetProperty("error").GetString());
        var allowed = await Send(client, developer, HttpMethod.Get, "/api/projects/demo/deploy/quick-wishes", null);
        Assert.Equal(HttpStatusCode.OK, allowed.Status);
        Assert.Equal("beta", Assert.Single(allowed.Body.GetProperty("targets").EnumerateArray()).GetProperty("target").GetString());
        var store = factory.Services.GetRequiredService<DeployStore>();
        store.SaveQuickChange(new(Project, "QM-3", "master", null, null, null, QuickChangeStates.Live, null,
            [new(QuickChangeStates.Live, DateTime.UnixEpoch)]));
        foreach (var user in new[] { product, developer })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(client, user, HttpMethod.Post, Wishes,
                new { text = "Edit the button", target = "master", requestId = "forbidden" })).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(client, user, HttpMethod.Post, Wishes + "/QM-3/undo", null)).Status);
        }
        Assert.Null(Assert.Single(store.ReadQuickChanges(Project)).Reason);
        Assert.Empty(Rows(folder));

        Assert.Equal(HttpStatusCode.OK, (await Mark(client, developer, "QM-3", "beta")).Status);
        // Removing the mark puts nothing live, so the card right is enough.
        Assert.Equal(HttpStatusCode.OK, (await Mark(client, developer, "QM-3", null)).Status);
    }

    [Theory]
    [InlineData(IamRoles.Contributor, false, false)]
    [InlineData(IamRoles.Developer, true, false)]
    [InlineData(IamRoles.Admin, true, true)]
    public void The_handler_asks_for_the_deploy_right_of_the_target(string role, bool beta, bool master)
    {
        var subject = new IamSubject(IamPrincipalKind.User, "person", new HashSet<string>());
        var binding = new RoleBinding
        {
            Id = "binding", PrincipalKind = IamPrincipalKind.User, PrincipalId = "person", Role = role,
            Scope = IamScope.ForProject(Project), Source = "test",
        };
        var context = new DefaultHttpContext();
        context.Items[AccessSecurityMiddleware.RequestAccessItem] = new RequestAccess(subject, [binding],
            IamPermissions.ProjectCardsWrite, (left, right) => left == right);
        Assert.Equal(beta, TaskCrudEndpoints.MayDeployTo(context, Project, QuickMarkTargets.Beta));
        Assert.Equal(master, TaskCrudEndpoints.MayDeployTo(context, Project, QuickMarkTargets.Master));
    }

    [Theory]
    [InlineData(QuickChangeModes.Off, "beta", TaskModes.Coding, true, "off for this application")]
    [InlineData(QuickChangeModes.Beta, "master", TaskModes.Coding, true, "only go to Beta")]
    [InlineData(QuickChangeModes.Beta, "beta", TaskModes.Coding, false, "no live version on Beta")]
    [InlineData(QuickChangeModes.Beta, "beta", TaskModes.Research, true, "Only a coding card")]
    [InlineData(QuickChangeModes.Beta, "beta", TaskModes.Concept, true, "Only a coding card")]
    public async Task Each_refusal_is_a_conflict_with_a_plain_reason(
        string setting, string target, string mode, bool isLive, string reason)
    {
        var folder = Seed("QM-4", mode: mode);
        if (!isLive) _live = null;
        await using var factory = Factory(setting);
        using var client = Client(factory);
        var refused = await Mark(client, Owner(factory), "QM-4", target);
        Assert.True(refused.Status == HttpStatusCode.Conflict, $"{refused.Status}: {refused.Body}");
        Assert.Equal("quick-refused", refused.Body.GetProperty("error").GetString());
        Assert.Contains(reason, refused.Body.GetProperty("message").GetString());
        Assert.Empty(Rows(folder));
    }

    [Fact]
    public async Task An_unknown_target_a_missing_target_and_an_unknown_card_are_refused()
    {
        Seed("QM-5");
        await using var factory = Factory(QuickChangeModes.Beta);
        using var client = Client(factory);
        var owner = Owner(factory);
        Assert.Equal(HttpStatusCode.BadRequest, (await Mark(client, owner, "QM-5", "production")).Status);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await Send(client, owner, HttpMethod.Put, $"/api/tasks/QM-5/quick?project={Project}", new { })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Mark(client, owner, "QM-404", "beta")).Status);
    }

    private string Seed(string key, string state = TaskStates.Ready, string mode = TaskModes.Coding, string? quick = null)
    {
        var folder = Path.Combine(_root, "demo-tasks", state, key);
        Directory.CreateDirectory(TaskPaths.LogsDir(folder));
        var card = new Dictionary<string, object?>
        {
            ["id"] = key, ["key"] = key, ["title"] = "Card " + key, ["state"] = state, ["agent"] = "claude",
            ["mode"] = mode, ["kind"] = TaskKinds.Task,
        };
        if (quick is not null) card["quick"] = new { target = quick, by = "owner", at = DateTime.UnixEpoch };
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(card));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "fixture");
        return folder;
    }

    private static List<JsonElement> Rows(string folder)
    {
        var path = Path.Combine(folder, "logs", "timeline.jsonl");
        return !File.Exists(path) ? [] : File.ReadAllLines(path).Where(line => line.Length > 0)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(row => row.GetProperty("kind").GetString() == TimelineEventKinds.QuickMarkChanged).ToList();
    }

    private static Task<(HttpStatusCode Status, JsonElement Body)> Mark(HttpClient client, Session session, string key, string? target)
        => Send(client, session, HttpMethod.Put, $"/api/tasks/{key}/quick?project={Project}", new { target });

    private static async Task<JsonElement> Detail(HttpClient client, Session session, string key)
        => (await Send(client, session, HttpMethod.Get, $"/api/tasks/{key}?project={Project}", null)).Body.GetProperty("info");

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Send(
        HttpClient client, Session session, HttpMethod method, string path, object? body)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session.Token}");
        request.Headers.Add("X-CSRF-Token", session.Csrf);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    private static Session Owner(WebApplicationFactory<Program> factory)
    {
        var created = factory.Services.GetRequiredService<AccessSecurityStore>()
            .Bootstrap(new BootstrapRequest("first.owner", $"test-{Guid.NewGuid():N}!", null));
        return new(created.SessionToken, created.CsrfToken);
    }

    private static Session SignIn(WebApplicationFactory<Program> factory, string name, params IamGrantRequest[] grants)
    {
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var created = store.CreateUser(new CreateUserRequest(name, name, StudioRoles.Viewer, [], null, grants));
        var login = store.Login(name, created.TemporaryPassword, name + "|test");
        store.ChangePassword(store.AuthenticateSession(login.SessionToken)!,
            new ChangePasswordRequest(created.TemporaryPassword, $"test-{Guid.NewGuid():N}!"));
        return new(login.SessionToken, login.CsrfToken);
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory)
        => factory.CreateClient(new WebApplicationFactoryClientOptions 
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });

    private WebApplicationFactory<Program> Factory(string quickChanges)
    {
        Directory.CreateDirectory(Path.Combine(_root, "workspace"));
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("Security:Profile", "networked");
            builder.UseSetting("AllowedHosts", "studio.test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("WatchPaths:0:Name", Project);
            builder.UseSetting("WatchPaths:0:Path", Path.Combine(_root, "demo-tasks"));
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AccessSecurityStore>();
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider));
                services.RemoveAll<QuickChangeLiveVersion>();
                services.AddSingleton<QuickChangeLiveVersion>(provider => new FixedLive(provider, () => _live));
            });
        });
        factory.Services.GetRequiredService<DeployStore>().InitializeChoices(Project, new(quickChanges, BetaReleaseModes.Owner));
        return factory;
    }

    private sealed record Session(string Token, string Csrf);

    private sealed class FixedLive(IServiceProvider services, Func<string?> commit) : QuickChangeLiveVersion(
        services.GetRequiredService<ProjectEnvironmentService>(), services.GetRequiredService<DeployStore>(),
        services.GetRequiredService<InstanceDeployService>())
    {
        public override string? Read(string project, string target) => commit();
    }
}
