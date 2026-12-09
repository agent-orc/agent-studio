using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Docs;
using AgentStudio.Git;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4785: <c>GET /api/product-state</c> on a real host and a real
/// repository. The request answers from the background facts: before the first
/// refresh it says warming, after it the path history and the document files
/// come from one Git log. The test assembly's strict Git read guard fails any
/// Git start inside the request.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class ProductStateEndpointTests : IAsyncLifetime
{
    private const string ProjectName = "ProductStateDemo";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "product-state-" + Guid.NewGuid().ToString("N"));
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>? _factory;
    private HttpClient? _client;
    private string _first = "";
    private string _second = "";

    private string Repo => Path.Combine(_root, "repo");
    private string WatchPath => Path.Combine(_root, "workspace", "projects", ProjectName.ToLowerInvariant());

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Repo);
        Directory.CreateDirectory(WatchPath);
        await Git("init", "-q", "-b", "main");
        await Git("config", "user.email", "product-state@example.invalid");
        await Git("config", "user.name", "Product State");
        await Git("config", "commit.gpgsign", "false");
        Write("VERSION", "1.2.3\n");
        Write("docs/guide.md", "# Guide\n");
        Write("docs/plans/ledger/index.html", "<html><body><h1>Ledger</h1></body></html>");
        Write("docs/plans/ledger/workbench.json", JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "ledger",
            key = "PSD-W1",
            title = "Ledger",
            summary = "A plan with its own page.",
            entrypoint = "index.html",
            status = "active",
            // clock-independent: Dossier descriptor data the catalogue carries through.
            updatedAt = "2026-12-01T10:00:00Z",
            implementationTasks = new[]
            {
                new { id = "PSD-S1", title = "Ledger store", promptMarkdown = "Build the store.", environments = new[] { "production" } },
            },
        }));
        await Git("add", "-A");
        await Git("commit", "-q", "-m", "seed");
        _first = await Git("rev-parse", "HEAD");
        await Git("tag", "v1.2.3");
        Write("docs/guide.md", "# Guide\n\nChanged after the tag.\n");
        await Git("commit", "-q", "-am", "change the guide");
        _second = await Git("rev-parse", "HEAD");

        _factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("WatchPaths:0:Name", ProjectName);
            builder.UseSetting("WatchPaths:0:Path", WatchPath);
            builder.UseSetting("WatchPaths:0:RootPath", Repo);
            builder.UseSetting("WatchPaths:0:RepositoryPath", Repo);
            builder.UseSetting("Startup:RepairSweeps", "false");
            builder.UseSetting("Runner:RunLiveness:Enabled", "false");
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
        });
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
    }

    [Fact]
    public async Task Paths_and_documents_answer_from_the_background_facts_without_git_on_the_request()
    {
        var url = $"/api/product-state?project={ProjectName}&paths=docs/guide.md,docs/missing.md&documents=PSD-W1";
        using (var warming = JsonDocument.Parse(await Get(url)))
            Assert.Equal(ProductStateAvailability.Warming, warming.RootElement.GetProperty("availability").GetString());

        Services.GetRequiredService<ProductStateService>().Refresh(ProjectName);
        Assert.True(Services.GetRequiredService<ProjectDocsService>().PreloadWikiContent(ProjectName));
        using var body = JsonDocument.Parse(await Get(url));
        var root = body.RootElement;

        Assert.Equal("main", root.GetProperty("branch").GetString());
        Assert.Equal(_second, root.GetProperty("tip").GetString());
        var paths = root.GetProperty("paths").EnumerateArray().ToArray();
        Assert.Equal(("docs/guide.md", ProductStates.OnDevelop, _second),
            (paths[0].GetProperty("subject").GetString(), paths[0].GetProperty("state").GetString(),
                paths[0].GetProperty("lastChange").GetProperty("sha").GetString()));
        Assert.Equal(ProductStates.Unknown, paths[1].GetProperty("state").GetString());
        var document = Assert.Single(root.GetProperty("documents").EnumerateArray().ToArray());
        // The uncut slice is a planned card; it names an environment no deploy runs yet.
        Assert.Equal(("PSD-W1", "docs/plans/ledger/index.html", ProductStates.Planned),
            (document.GetProperty("key").GetString(), document.GetProperty("entryPath").GetString(),
                document.GetProperty("state").GetString()));
        Assert.Equal(["production"], document.GetProperty("plannedNotDeployed").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal("PSD-S1", Assert.Single(document.GetProperty("cards").EnumerateArray().ToArray()).GetProperty("subject").GetString());
        Assert.Equal(["docs/plans/ledger/index.html", "docs/plans/ledger/workbench.json"],
            document.GetProperty("files").EnumerateArray().Select(file => file.GetProperty("subject").GetString()));
        Assert.Equal(0, root.GetProperty("releases").GetArrayLength());
    }

    [Fact]
    public async Task Request_validation_names_the_missing_project_and_the_unknown_one()
    {
        using var missing = await _client!.GetAsync("/api/product-state?paths=docs/guide.md");
        using var unknown = await _client.GetAsync("/api/product-state?project=NoSuchProject");

        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public void Product_version_reads_VERSION_and_the_nearest_tag_of_a_release_commit()
    {
        var git = Services.GetRequiredService<GitService>();

        Assert.Equal(new ProductVersionFacts("1.2.3", "v1.2.3", 0), git.ReadProductVersion(Repo, _first));
        Assert.Equal(new ProductVersionFacts("1.2.3", "v1.2.3", 1), git.ReadProductVersion(Repo, _second));
        Assert.Null(git.ReadProductVersion(Repo, new string('f', 40)));
        var changes = git.ListPathChanges(Repo, _second, _first);
        Assert.Equal(["docs/guide.md"], Assert.Single(changes!).Paths);
    }

    private IServiceProvider Services => _factory!.Services;

    private async Task<string> Get(string url)
    {
        using var response = await _client!.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{url} answered {(int)response.StatusCode}: {body}");
        return body;
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(Repo, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private async Task<string> Git(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = Repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {await error}");
        return (await output).TrimEnd('\r', '\n');
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
        GitService.InvalidateToplevelCache(_root);
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
