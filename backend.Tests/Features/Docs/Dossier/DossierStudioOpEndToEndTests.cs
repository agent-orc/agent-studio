using System.Diagnostics;
using System.Text.Json;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

// clock-independent: the Dossier fixture timestamp is stored as data and never compared with now.
namespace AgentStudio.Tests;

/// <summary>
/// AGT-4761 end to end: <c>studio-op doc</c> against a running Studio whose
/// project checkout is a temporary git repository, never the live Studio. A
/// draft is created, gets its area, receives a published page, moves to
/// documented with a reason, and <c>doc list</c> shows it with that status.
/// The same Studio proves that every new route declares its permission.
/// </summary>
public sealed class DossierStudioOpEndToEndTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dossier-studio-op-" + Guid.NewGuid().ToString("N"));
    private readonly string _repository;

    public DossierStudioOpEndToEndTests()
    {
        _repository = Path.Combine(_root, "repo");
        Directory.CreateDirectory(Path.Combine(_repository, "docs"));
        File.WriteAllText(Path.Combine(_repository, "docs", "README.md"), "# Docs\n");
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch { /* best-effort */ }
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task Studio_op_creates_sets_publishes_moves_and_lists_a_dossier()
    {
        Skip.IfNot(NodeAvailable(out var node), "node is not on PATH; skipping the studio-op doc end-to-end test.");
        File.WriteAllText(Path.Combine(_repository, ".gitignore"), ".orchestrator/\n");
        Git("init", "-q");
        Git("add", "--", "docs", ".gitignore");
        Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "initial");
        using var factory = Factory();
        factory.UseKestrel(0);
        factory.StartServer();
        var url = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.First().Replace("[::]", "127.0.0.1", StringComparison.Ordinal).Replace("localhost", "127.0.0.1", StringComparison.Ordinal);

        // 1. Create a draft.
        var created = await StudioOpAsync(node!, url, "doc", "new", "--project", "Project", "--title", "Gate retry budget",
            "--json");
        Assert.True(created.Exit == 0, created.Stdout + created.Stderr);
        var dossier = JsonDocument.Parse(created.Stdout).RootElement.GetProperty("dossier");
        var id = dossier.GetProperty("id").GetString()!;
        Assert.Equal("gate-retry-budget", id);
        Assert.Matches("-W[0-9]+$", dossier.GetProperty("key").GetString());
        Assert.Equal("docs/gate-retry-budget/index.md", dossier.GetProperty("path").GetString());

        // 2. Set its area.
        var area = await StudioOpAsync(node!, url, "doc", "set", id, "--project", "Project", "--area", "gates-and-review", "--json");
        Assert.True(area.Exit == 0, area.Stdout + area.Stderr);

        // 3. Publish a page.
        var page = Path.Combine(_root, "page.html");
        File.WriteAllText(page, "<!doctype html><html><body><h1>Gate retry budget</h1><script>document.title='ok'</script></body></html>");
        var published = await StudioOpAsync(node!, url, "doc", "publish", page, "--project", "Project", "--id", id, "--json");
        Assert.True(published.Exit == 0, published.Stdout + published.Stderr);
        Assert.Equal("docs/gate-retry-budget/index.html",
            JsonDocument.Parse(published.Stdout).RootElement.GetProperty("dossier").GetProperty("path").GetString());

        // A move without a reason and a stale revision are refused with their exit codes.
        var noReason = await StudioOpAsync(node!, url, "doc", "move", id, "--project", "Project", "--to", "documented");
        Assert.Equal(2, noReason.Exit);
        var stale = await StudioOpAsync(node!, url, "doc", "move", id, "--project", "Project", "--to", "documented",
            "--reason", "Shipped.", "--revision", "0000");
        Assert.True(stale.Exit == 6, stale.Stdout + stale.Stderr);

        // 4. Move it to documented.
        var moved = await StudioOpAsync(node!, url, "doc", "move", id, "--project", "Project", "--to", "documented",
            "--reason", "Shipped with the retry budget cards.", "--json");
        Assert.True(moved.Exit == 0, moved.Stdout + moved.Stderr);

        // 5. doc list shows it with that status, and the Studio list read agrees.
        var listed = await StudioOpAsync(node!, url, "doc", "list", "--project", "Project", "--area", "gates-and-review", "--json");
        Assert.True(listed.Exit == 0, listed.Stdout + listed.Stderr);
        var row = Assert.Single(JsonDocument.Parse(listed.Stdout).RootElement.GetProperty("dossiers").EnumerateArray());
        Assert.Equal(("documented", "current"), (row.GetProperty("status").GetString(), row.GetProperty("column").GetString()));
        Assert.Equal(JsonValueKind.Null, row.GetProperty("kind").ValueKind);

        using var http = new HttpClient { BaseAddress = new Uri(url) };
        using var overview = JsonDocument.Parse(await http.GetStringAsync("/api/workbenches?project=Project"));
        var item = Assert.Single(overview.RootElement.GetProperty("items").EnumerateArray()).GetProperty("workbench");
        Assert.Equal(("documented", "html"), (item.GetProperty("status").GetString(), item.GetProperty("entryFormat").GetString()));
        Assert.Equal(["gates-and-review"], item.GetProperty("tags").EnumerateArray().Select(tag => tag.GetString()));
        var history = item.GetProperty("lifecycleHistory").EnumerateArray().ToList();
        Assert.Equal("Shipped with the retry budget cards.", history[^1].GetProperty("note").GetString());

        // The git-free read serves the same revision the next write would compare.
        var shown = await StudioOpAsync(node!, url, "doc", "show", id, "--project", "Project", "--json");
        Assert.True(shown.Exit == 0, shown.Stdout + shown.Stderr);
        Assert.Equal(JsonDocument.Parse(moved.Stdout).RootElement.GetProperty("dossier").GetProperty("revision").GetString(),
            JsonDocument.Parse(shown.Stdout).RootElement.GetProperty("dossier").GetProperty("revision").GetString());

        // Every write landed as a commit and the checkout is clean.
        Assert.Empty(Git("status", "--porcelain"));
        Assert.True(int.Parse(Git("rev-list", "--count", "HEAD").Trim()) >= 5);

        // doc board shows the same Dossiers as the Studio list for the area.
        var board = await StudioOpAsync(node!, url, "doc", "board", "--project", "Project", "--area", "gates-and-review", "--json");
        Assert.True(board.Exit == 0, board.Stdout + board.Stderr);
        var current = JsonDocument.Parse(board.Stdout).RootElement.GetProperty("columns").EnumerateArray()
            .Single(column => column.GetProperty("id").GetString() == "current");
        Assert.Equal(1, current.GetProperty("count").GetInt32());
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task Studio_op_decides_and_confirms_assumed_choices_by_document_key()
    {
        Skip.IfNot(NodeAvailable(out var node), "node is not on PATH; skipping the studio-op doc end-to-end test.");
        var folder = Path.Combine(_repository, "docs", "choices");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.md"), "# Choices");
        File.WriteAllText(Path.Combine(folder, "workbench.json"), """
            {
              "schemaVersion": 1, "id": "choices", "key": "PRO-W12", "status": "active",
              "title": "Choices", "summary": "Recorded choices", "entrypoint": "index.md",
              "updatedAt": "2026-12-01T00:00:00Z",
              "openDecisions": [
                { "id": "D1", "options": { "A": "Once", "B": "Twice" }, "recommended": "A" },
                { "id": "D2", "status": "assumed", "assumedOption": "A" },
                { "id": "D3", "status": "assumed", "assumedOption": "B" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(_repository, ".gitignore"), ".orchestrator/\n");
        Git("init", "-q");
        Git("add", "--", "docs", ".gitignore");
        Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "initial");

        using var factory = Factory();
        factory.UseKestrel(0);
        factory.StartServer();
        var url = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.First().Replace("[::]", "127.0.0.1", StringComparison.Ordinal).Replace("localhost", "127.0.0.1", StringComparison.Ordinal);

        var decide = await StudioOpAsync(node!, url, "doc", "decide", "PRO-W12", "D1",
            "--option", "B", "--reason", "Use the longer budget.", "--json");
        Assert.True(decide.Exit == 0, decide.Stdout + decide.Stderr);
        var selective = await StudioOpAsync(node!, url, "doc", "confirm-assumed", "PRO-W12", "--json");
        Assert.Equal(2, selective.Exit);
        var confirm = await StudioOpAsync(node!, url, "doc", "confirm-assumed", "PRO-W12", "--all", "--json");
        Assert.True(confirm.Exit == 0, confirm.Stdout + confirm.Stderr);
        using var persisted = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "workbench.json")));
        var entries = persisted.RootElement.GetProperty("openDecisions").EnumerateArray().ToArray();
        Assert.Equal(["B", "A", "B"], entries.Select(entry => entry.GetProperty("selectedOption").GetString()));
        Assert.All(entries, entry =>
        {
            Assert.Equal("decided", entry.GetProperty("status").GetString());
            Assert.NotEmpty(entry.GetProperty("confirmedBy").GetString() ?? "");
        });
        Assert.Empty(Git("status", "--porcelain"));
    }

    [Theory]
    [InlineData("POST", DossierAuthoringEndpoints.CreateRoute, OperatorOperationIds.DossierCreate)]
    [InlineData("PUT", DossierAuthoringEndpoints.PageRoute, OperatorOperationIds.DossierPublish)]
    [InlineData("PUT", DossierAuthoringEndpoints.FieldsRoute, OperatorOperationIds.DossierSet)]
    [InlineData("POST", DossierAuthoringEndpoints.MoveRoute, OperatorOperationIds.DossierMove)]
    [InlineData("POST", DossierAuthoringEndpoints.DecisionRoute, OperatorOperationIds.DossierDecision)]
    public void Every_new_route_declares_the_dossier_permission_the_operator_role_holds(string method, string route, string operation)
    {
        using var factory = Factory();
        var endpoint = factory.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(candidate => candidate.RoutePattern.RawText == route
                && candidate.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method) == true);

        // Declared on the endpoint itself, not inherited from a catalogue rule.
        Assert.Equal(IamPermissions.ProjectDossiersWrite, endpoint.Metadata.GetMetadata<RequiredPermissionMetadata>()?.Permission);
        Assert.Equal(IamPermissions.ProjectDossiersWrite, RoutePermissionCatalog.Resolve(endpoint, method)!.Permission);
        Assert.Contains(IamPermissions.ProjectDossiersWrite, IamRoles.Find(IamRoles.OperatorAgent)!.Permissions);
        Assert.DoesNotContain(IamPermissions.ProjectDocsWrite, IamRoles.Find(IamRoles.OperatorAgent)!.Permissions);

        var rule = OperatorOperationCatalog.ResolveWrite(method, RoutePermissionCatalog.Normalize(endpoint.RoutePattern));
        Assert.Equal(operation, rule?.OperationId);
        Assert.Equal(OperatorTier.T1, OperatorOperationCatalog.Find(operation)!.Tier);
        Assert.Equal(OperatorConfirmationLevels.Free, OperatorConfirmationLevels.Default(operation));
    }

    [Theory]
    [InlineData(DossierAuthoringEndpoints.KindsRoute, IamPermissions.WorkspaceRead)]
    [InlineData(DossierAuthoringEndpoints.ReadRoute, IamPermissions.ProjectRead)]
    public void The_new_reads_declare_their_permission(string route, string permission)
    {
        using var factory = Factory();
        var endpoint = factory.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Single(candidate => candidate.RoutePattern.RawText == route
                && candidate.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true);

        Assert.Equal(permission, endpoint.Metadata.GetMetadata<RequiredPermissionMetadata>()?.Permission);
    }

    private WebApplicationFactory<Program> Factory() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Test");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_repository, ".orchestrator"),
            ["WatchPaths:0:Name"] = "Project",
            ["WatchPaths:0:RootPath"] = _repository,
            ["WatchPaths:0:Path"] = Path.Combine(_repository, ".orchestrator", "jobs"),
            ["AllowedHosts"] = "*",
            ["ReviewDecisionOrchestrator:Enabled"] = "false",
        }));
    });

    private async Task<(int Exit, string Stdout, string Stderr)> StudioOpAsync(string node, string url, params string[] arguments)
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        var start = new ProcessStartInfo
        {
            FileName = node, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        start.ArgumentList.Add(Path.Combine(RepositoryRoot.Find(), "tools", "studio-op", "studio-op.mjs"));
        foreach (var argument in arguments.Append("--url").Append(url)) start.ArgumentList.Add(argument);
        // Only what the CLI needs: a home without a token file and the PATH.
        start.Environment.Clear();
        start.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "";
        start.Environment["HOME"] = home;
        start.Environment["USERPROFILE"] = home;
        if (Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot) start.Environment["SystemRoot"] = systemRoot;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("node did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await stdout, await stderr);
    }

    private static bool NodeAvailable(out string? node)
    {
        var exe = OperatingSystem.IsWindows() ? "node.exe" : "node";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim(), exe);
            if (File.Exists(candidate))
            {
                node = candidate;
                return true;
            }
        }
        node = null;
        return false;
    }

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repository, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException(error);
        return output;
    }
}
