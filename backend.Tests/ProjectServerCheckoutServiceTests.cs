using System.Diagnostics;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3809: a second project added by repository URL on the local profile got
/// no server checkout, because only the first-run checklist cloned and only for
/// its first project. Its first card escalated with server-checkout-missing.
/// </summary>
public sealed class ProjectServerCheckoutServiceTests : IDisposable
{
    private const string Url = "https://github.com/example/second-project.git";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "server-checkout-" + Guid.NewGuid().ToString("N"));
    private readonly string _origin;
    private readonly ProjectRegistry _projects;
    private readonly ProjectSettingsService _settings;

    public ProjectServerCheckoutServiceTests()
    {
        Directory.CreateDirectory(_root);
        _origin = Path.Combine(_root, "origin.git");
        var config = Configuration();
        _projects = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        _settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Url_project_without_checkout_is_cloned_onto_its_integration_branch_and_registered(bool networked)
    {
        SeedOrigin(publishDevelop: true);
        var project = AddUrlProject("Second project");
        _settings.SetIntegrationBranch(project.DisplayName, "develop");
        var service = Service(networked);
        Assert.Equal("missing", service.Get(project.Id)?.State);

        var started = service.Start(project.Id);
        Assert.Equal("running", started.State);
        var finished = await WaitAsync(service, project.Id);

        var expected = Path.Combine(_root, "repository-checkouts", project.Id);
        Assert.Equal("ready", finished.State);
        Assert.Equal(expected, finished.RepositoryPath);
        Assert.Equal("develop", finished.Branch);
        Assert.Equal("develop", Git(expected, "rev-parse", "--abbrev-ref", "HEAD").Trim());
        Assert.Equal("origin/develop", Git(expected, "rev-parse", "--abbrev-ref", "@{u}").Trim());
        Assert.Equal("develop line\n", File.ReadAllText(Path.Combine(expected, "DEVELOP.md")));
        Assert.Equal(expected, _projects.FindById(project.Id)!.RepositoryPath);
        Assert.Equal(expected, _projects.FindById(project.Id)!.RootPath);
        Assert.Equal("ready", service.Get(project.Id)?.State);
        Assert.Throws<InvalidOperationException>(() => service.Start(project.Id));
    }

    [Fact]
    public async Task Unpublished_integration_branch_starts_at_the_default_branch()
    {
        SeedOrigin(publishDevelop: false);
        var project = AddUrlProject("Unpublished branch");
        _settings.SetIntegrationBranch(project.DisplayName, "integration");

        var finished = await Service().RunAsync(project.Id, CancellationToken.None);

        Assert.Equal("ready", finished.State);
        var checkout = finished.RepositoryPath!;
        Assert.Equal("integration", Git(checkout, "rev-parse", "--abbrev-ref", "HEAD").Trim());
        Assert.Equal(Git(checkout, "rev-parse", "origin/main").Trim(), Git(checkout, "rev-parse", "HEAD").Trim());
    }

    [Fact]
    public async Task Failed_clone_leaves_no_checkout_and_can_be_retried()
    {
        var project = AddUrlProject("Unreachable");
        var service = Service();

        var failed = await service.RunAsync(project.Id, CancellationToken.None);

        Assert.Equal("failed", failed.State);
        Assert.Contains(Url, failed.Error);
        Assert.False(Directory.Exists(Path.Combine(_root, "repository-checkouts", project.Id)));
        Assert.Null(_projects.FindById(project.Id)!.RepositoryPath);
        Assert.Equal("failed", service.Get(project.Id)?.State);

        SeedOrigin(publishDevelop: false);
        Assert.Equal("ready", (await service.RunAsync(project.Id, CancellationToken.None)).State);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_taken_folder_leads_to_a_free_one_and_stays_untouched()
    {
        SeedOrigin(publishDevelop: false);
        var project = AddUrlProject("Occupied");
        var occupied = Path.Combine(_root, "repository-checkouts", project.Id);
        Directory.CreateDirectory(occupied);
        File.WriteAllText(Path.Combine(occupied, "notes.txt"), "keep me");

        File.WriteAllText(occupied + "-2", "a file, not a folder");

        var finished = await Service().RunAsync(project.Id, CancellationToken.None);

        Assert.Equal("ready", finished.State);
        Assert.Equal(occupied + "-3", finished.RepositoryPath);
        Assert.True(File.Exists(Path.Combine(occupied + "-3", "README.md")));
        Assert.Equal("keep me", File.ReadAllText(Assert.Single(Directory.GetFileSystemEntries(occupied))));
        Assert.Equal("a file, not a folder", File.ReadAllText(occupied + "-2"));

        // Deleting the project removes Studio's own copy only.
        NetworkedRepositoryCheckout.RemoveIfOwned(_projects.FindById(project.Id)!);
        Assert.False(Directory.Exists(occupied + "-3"));
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(occupied, "notes.txt")));
    }

    [Theory]
    [InlineData("PROJ-7-old")]
    [InlineData("PROJ-71")]
    [InlineData("PROJ-7-")]
    public void Deleting_a_project_keeps_a_folder_studio_did_not_name(string folder)
    {
        var path = Path.Combine(_root, "repository-checkouts", folder);
        Directory.CreateDirectory(path);

        NetworkedRepositoryCheckout.RemoveIfOwned(new ProjectRecord
        {
            Id = "PROJ-7", RepositoryPath = path, StorageLocation = Path.Combine(_root, "projects", "PROJ-7", "tasks"),
        });

        Assert.True(Directory.Exists(path));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_subfolder_chosen_before_the_copy_becomes_the_working_directory()
    {
        SeedOrigin(publishDevelop: false, "apps/web/index.html");
        var workspaces = new WorkspaceRegistry(Configuration(), NullLogger<WorkspaceRegistry>.Instance);
        var project = AddUrlProject("Monorepo");
        _projects.Update(project.Id, new UpdateProjectRequest { RepositorySubfolder = "apps/missing" }, workspaces);
        var service = Service();

        var failed = await service.RunAsync(project.Id, CancellationToken.None);
        Assert.Equal("failed", failed.State);
        Assert.Contains("'apps/missing' does not exist in the repository", failed.Error);
        Assert.Null(_projects.FindById(project.Id)!.RepositoryPath);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, "repository-checkouts")));

        _projects.Update(project.Id, new UpdateProjectRequest { RepositorySubfolder = @"apps\web/" }, workspaces);
        Assert.Equal("apps/web", ProjectSummary.From(_projects.FindById(project.Id)!).RepositorySubfolder);
        var ready = await service.RunAsync(project.Id, CancellationToken.None);

        Assert.Equal("ready", ready.State);
        var registered = _projects.FindById(project.Id)!;
        Assert.Equal(Path.Combine(ready.RepositoryPath!, "apps", "web"), registered.RootPath);
        Assert.Equal("apps/web", ProjectSummary.From(registered).RepositorySubfolder);

        var cleared = _projects.Update(project.Id, new UpdateProjectRequest { ClearRepositorySubfolder = true }, workspaces);
        Assert.Equal(cleared.RepositoryPath, cleared.RootPath);
        foreach (var outside in new[] { "../other", "/etc", "C:/other", "apps/.git" })
            Assert.Throws<ArgumentException>(() => _projects.Update(project.Id,
                new UpdateProjectRequest { RepositorySubfolder = outside }, workspaces));
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task Existing_matching_clone_and_manual_path_are_preserved_on_networked_profile()
    {
        SeedOrigin(publishDevelop: false);
        var project = AddUrlProject("Existing checkout");
        var target = ProjectServerCheckoutService.ManagedPath(project);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Git(_root, "clone", _origin, target);
        Git(target, "remote", "set-url", "origin", Url);
        File.WriteAllText(Path.Combine(target, "README.md"), "owner edit");
        var service = Service(networked: true);

        _projects.SetRepositoryPath(project.Id, target);
        Assert.Equal("present", service.Get(project.Id)?.State);
        Assert.Throws<InvalidOperationException>(() => service.Start(project.Id));
        Assert.Equal(target, _projects.FindById(project.Id)!.RepositoryPath);
        Assert.Equal("owner edit", File.ReadAllText(Path.Combine(target, "README.md")));
    }

    [Fact]
    public void Project_without_url_offers_no_checkout()
    {
        var project = AddUrlProject("No url", url: null);
        var service = Service();

        Assert.Equal("unavailable", service.Get(project.Id)?.State);
        Assert.Throws<InvalidOperationException>(() => service.Start(project.Id));
        Assert.Throws<KeyNotFoundException>(() => service.Start("PROJ-404"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["TaskRepository"] = _root,
    }).Build();

    private ProjectServerCheckoutService Service(bool networked = false)
    {
        var credentials = new LocalFirstRunGitSetup(_projects,
            new LocalFirstRunRepositoryProbe(new FakeTimeProvider()),
            Path.Combine(_root, "first-run-git"), Path.Combine(_root, "gitconfig"));
        // No App is connected here, so the clone uses the environment below as the host's own access.
        var configuration = new ConfigurationBuilder().Build();
        var clock = new FakeTimeProvider();
        var broker = new GitHubAppBroker(new GitHubAppClient(new HttpClient(), clock),
            new CloneAppVault { Connected = false }, new CloneCatalog(), clock);
        var access = new ProjectRepositoryAccess(new ProjectRepositoryAppCoverage(broker, null!, configuration),
            broker, configuration, NullLogger<ProjectRepositoryAccess>.Instance, null, _root);
        // The registered URL is an https GitHub address; this maps it onto the
        // local bare repository the way the e2e Git shim does.
        return new ProjectServerCheckoutService(_projects, _settings, credentials, access, null, null,
            new Dictionary<string, string?>
            {
                ["GIT_ALLOW_PROTOCOL"] = "file",
                ["GIT_CONFIG_COUNT"] = "1",
                ["GIT_CONFIG_KEY_0"] = $"url.file://{_origin}.insteadOf",
                ["GIT_CONFIG_VALUE_0"] = Url,
            }, networked);
    }

    private ProjectRecord AddUrlProject(string name, string? url = Url)
    {
        var id = _projects.AllocateNextId();
        var storage = Path.Combine(_root, "projects", id, "tasks");
        Directory.CreateDirectory(storage);
        return _projects.Append(new ProjectRecord
        {
            Id = id,
            SourceType = ProjectSourceTypes.LocalFolder,
            DisplayName = name,
            ShortCode = "P" + id[^2..].Replace("-", "X"),
            WorkspaceId = "ws-default",
            StorageLocation = storage,
            Urls = url is null ? [] : [new ProjectUrlRecord { Id = "repo", Label = "Repository", Url = url, SortOrder = 0 }],
            CreatedAt = new DateTime(2026, 11, 15, 0, 0, 0, DateTimeKind.Utc),
        });
    }

    private void SeedOrigin(bool publishDevelop, string? extraFile = null)
    {
        var seed = Path.Combine(_root, "seed");
        Directory.CreateDirectory(seed);
        Git(_root, "init", "--bare", _origin);
        Git(seed, "init", "-b", "main");
        Git(seed, "config", "user.name", "Fixture");
        Git(seed, "config", "user.email", "fixture@example.invalid");
        File.WriteAllText(Path.Combine(seed, "README.md"), "fixture\n");
        if (extraFile is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(seed, extraFile))!);
            File.WriteAllText(Path.Combine(seed, extraFile), "extra\n");
        }
        Git(seed, "add", ".");
        Git(seed, "commit", "-m", "initial");
        Git(seed, "remote", "add", "origin", _origin);
        Git(seed, "push", "origin", "main");
        if (publishDevelop)
        {
            Git(seed, "checkout", "-b", "develop");
            File.WriteAllText(Path.Combine(seed, "DEVELOP.md"), "develop line\n");
            Git(seed, "add", "DEVELOP.md");
            Git(seed, "commit", "-m", "develop");
            Git(seed, "push", "origin", "develop");
        }
        Git(_origin, "symbolic-ref", "HEAD", "refs/heads/main");
    }

    private static async Task<ProjectServerCheckoutStatus> WaitAsync(ProjectServerCheckoutService service, string id)
    {
        for (var attempt = 0; attempt < 1_200; attempt++)
        {
            var status = service.Get(id)!;
            if (status.State != "running") return status;
            await Task.Delay(50);
        }
        throw new TimeoutException("The server checkout did not finish.");
    }

    private static string Git(string directory, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = directory,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output;
    }
}
