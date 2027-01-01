extern alias TaskServerAssembly;
using System.Text.Json;
using System.Text.RegularExpressions;
using TaskServerAssembly::AgentStudio.TaskServer;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5535: the answer that studio-deploy reads from the API image.</summary>
public sealed class VersionFactsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Built_api_prints_the_answer_and_starts_no_server()
    {
        var directory = Directory.CreateTempSubdirectory("version-facts-").FullName;
        try
        {
            using var api = BuiltProcessLauncher.StartBuiltIn(
                RepositoryRoot.Find(), directory, "backend", "OrchestratorApi.dll", null, VersionFacts.Command);
            await api.WaitForExitAsync(TimeSpan.FromSeconds(90));
            Assert.True(api.Process.ExitCode == 0, api.ToString());
            Assert.True(api.Contains(VersionFacts.Current.ToJson()), api.ToString());
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Answer_has_the_schema_numbers_and_digests_that_studio_deploy_reads()
    {
        using var answer = JsonDocument.Parse(VersionFacts.Current.ToJson());
        var root = answer.RootElement;
        Assert.Equal(["stores", "roleCatalogue", "signInSources"], root.EnumerateObject().Select(field => field.Name));
        var stores = root.GetProperty("stores");
        Assert.Equal(2, stores.EnumerateObject().Count());
        Assert.Equal(TaskServerStore.CurrentSchemaVersion, stores.GetProperty("TaskServerStore").GetInt32());
        Assert.Equal(AttemptAuthorityService.CurrentSchemaVersion,
            stores.GetProperty("AttemptAuthorityService").GetInt32());
        foreach (var digest in new[] { "roleCatalogue", "signInSources" })
            Assert.Matches("^[0-9a-f]{64}$", root.GetProperty(digest).GetString());
    }

    [Fact]
    public void Role_digest_changes_with_a_right_and_not_with_a_text_or_the_order()
    {
        var viewer = IamRoles.Find(IamRoles.Viewer)!;
        RoleDefinition[] With(RoleDefinition changed) =>
            [.. IamRoles.All.Select(role => role.Id == changed.Id ? changed : role)];
        string Digest(IEnumerable<PermissionDefinition> permissions, IEnumerable<RoleDefinition> roles) =>
            VersionFacts.Digest(VersionFacts.DescribeRoles(permissions, roles));

        var current = VersionFacts.Current.RoleCatalogue;
        Assert.Equal(current, Digest(IamPermissions.All.Reverse(), IamRoles.All.Reverse()));
        Assert.Equal(current, Digest(IamPermissions.All, With(viewer with { Description = "Another text." })));

        Assert.NotEqual(current, Digest(IamPermissions.All, With(viewer with
        {
            Permissions = viewer.Permissions.Append(IamPermissions.SecretsWrite).ToHashSet(),
        })));
        Assert.NotEqual(current, Digest(IamPermissions.All, With(viewer with
        {
            BindableScopes = new HashSet<IamScopeKind> { IamScopeKind.Workspace },
        })));
        Assert.NotEqual(current, Digest(IamPermissions.All.Skip(1), IamRoles.All));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_listed_sign_in_source_exists()
    {
        var root = RepositoryRoot.Find();
        var names = File.ReadAllLines(Path.Combine(root, "backend", "sign-in-sources.txt"));

        Assert.NotEmpty(names);
        Assert.Distinct(names);
        var missing = names.Where(name => !File.Exists(Path.Combine(root, name))).ToArray();
        Assert.True(missing.Length == 0,
            "backend/sign-in-sources.txt names files that do not exist. Name the file that holds the sign-in code now: "
            + string.Join(", ", missing));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Api_image_stores_the_answer_beside_the_assembly()
    {
        var dockerfile = File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "backend", "Dockerfile"));

        Assert.Matches(new Regex(
            @"^RUN dotnet /app/OrchestratorApi\.dll " + VersionFacts.Command + @" > /app/version-facts\.json$",
            RegexOptions.Multiline), dockerfile);
    }
}
