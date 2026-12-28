using AgentStudio.Registry;
using AgentStudio.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class RepositorySubfolderTests : IDisposable
{
    private readonly string _repository = Directory.CreateTempSubdirectory("subfolder-").FullName;

    public RepositorySubfolderTests() => Directory.CreateDirectory(Path.Combine(_repository, "apps", "web"));

    public void Dispose() => Directory.Delete(_repository, recursive: true);

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData(".", null)]
    [InlineData("./", null)]
    [InlineData(" apps/web/ ", "apps/web")]
    [InlineData(@"apps\web", "apps/web")]
    [InlineData("apps//./web", "apps/web")]
    [InlineData("..config", "..config")]
    public void Normalize_keeps_a_folder_inside_the_repository(string? value, string? expected)
        => Assert.Equal(expected, RepositorySubfolder.Normalize(value));

    [Theory]
    [InlineData("..")]
    [InlineData("apps/../..")]
    [InlineData(@"apps\..\..")]
    [InlineData("/etc")]
    [InlineData(@"\\host\share")]
    [InlineData("C:/other")]
    [InlineData("apps/.GIT")]
    [InlineData("apps\nweb")]
    public void Normalize_refuses_everything_else(string value)
        => Assert.Throws<ArgumentException>(() => RepositorySubfolder.Normalize(value));

    [Fact]
    public void Settle_applies_a_waiting_subfolder_once_and_never_over_a_set_working_directory()
    {
        var web = Path.Combine(_repository, "apps", "web");
        var waiting = new ProjectRecord { PendingRepositorySubfolder = "apps/web" };

        Assert.Same(waiting, RepositorySubfolder.Settle(waiting));
        var settled = RepositorySubfolder.Settle(waiting with { RepositoryPath = _repository });
        Assert.Equal((web, null), (settled.RootPath, settled.PendingRepositorySubfolder));
        var own = RepositorySubfolder.Settle(waiting with { RepositoryPath = _repository, RootPath = "/srv/own" });
        Assert.Equal(("/srv/own", null), (own.RootPath, own.PendingRepositorySubfolder));
        Assert.Throws<ArgumentException>(() => RepositorySubfolder.Settle(
            waiting with { RepositoryPath = _repository, PendingRepositorySubfolder = "missing" }));
    }

    [Fact]
    public void An_update_applies_the_waiting_subfolder_and_only_the_owner_changes_it()
    {
        Directory.CreateDirectory(Path.Combine(_repository, ".git"));
        var store = Path.Combine(_repository, "store");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = store, ["Security:Profile"] = "networked",
        }).Build();
        var projects = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var workspaces = new WorkspaceRegistry(config, NullLogger<WorkspaceRegistry>.Instance);
        var id = projects.EnsureProjectForStorage(Path.Combine(store, "project"), "Monorepo", "ws-default").Id;
        var owner = User(StudioRoles.Owner);
        projects.Update(id, new UpdateProjectRequest { RepositorySubfolder = "apps/web" }, workspaces, owner);

        Assert.Throws<UnauthorizedAccessException>(() => projects.Update(id,
            new UpdateProjectRequest { RepositorySubfolder = "apps" }, workspaces, User(StudioRoles.Operator)));
        Assert.Throws<ArgumentException>(() => projects.Update(id,
            new UpdateProjectRequest { RepositorySubfolder = "apps", RootPath = _repository }, workspaces, owner));
        Assert.Equal("apps/web", projects.FindById(id)!.PendingRepositorySubfolder);

        var updated = projects.Update(id, new UpdateProjectRequest { RepositoryPath = _repository }, workspaces, owner);

        Assert.Equal((Path.Combine(_repository, "apps", "web"), null), (updated.RootPath, updated.PendingRepositorySubfolder));
    }

    private static StudioUser User(string role) => new()
    {
        Id = role, Username = role, DisplayName = role, Role = role, PasswordHash = "",
    };

    [Fact]
    public void Of_shows_only_a_folder_inside_the_repository()
    {
        var project = new ProjectRecord { RepositoryPath = _repository };
        Assert.Null(RepositorySubfolder.Of(project));
        Assert.Null(RepositorySubfolder.Of(project with { RootPath = _repository }));
        Assert.Null(RepositorySubfolder.Of(project with { RootPath = Path.GetTempPath() }));
        Assert.Equal("apps/web", RepositorySubfolder.Of(project with { RootPath = Path.Combine(_repository, "apps", "web") }));
        Assert.Equal("later", RepositorySubfolder.Of(new ProjectRecord { PendingRepositorySubfolder = "later" }));
    }
}
