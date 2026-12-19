using System.Diagnostics;
using System.Text;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using Xunit;

namespace TaskServer.Tests;

/// <summary>Checks the authorized Git process and substitutes a real local bare Git repository for GitHub.</summary>
internal sealed class LocalGitHubTransport(string repositoryUrl, string bareRepository)
{
    private readonly string _token = Guid.NewGuid().ToString("N");
    public List<(string Repository, string Access)> Grants { get; } = [];
    public Func<ProcessStartInfo, WorkspaceExportGitResult, WorkspaceExportGitResult>? AfterTransport { get; set; }
    public Func<ProcessStartInfo, WorkspaceExportGitResult?>? BeforeTransport { get; set; }

    public GitHubRepositoryGit Create()
        => new("git", (repository, access, _) =>
        {
            Grants.Add((repository.CloneUrl, access));
            Assert.Equal(repositoryUrl, repository.CloneUrl);
            return Task.FromResult<GitHubInstallationToken?>(new(_token, DateTime.MaxValue));
        }, RunAsync);

    private async Task<WorkspaceExportGitResult> RunAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken ct)
    {
        if (start.ArgumentList[0] is "config" or "init"
            || start.ArgumentList.Count > 1 && start.ArgumentList[1] == "--get-url")
            return await GitHubRepositoryGit.RunProcessAsync(start, timeout, ct);

        Assert.Equal("https", start.Environment["GIT_ALLOW_PROTOCOL"]);
        Assert.Equal("1", start.Environment["GIT_CONFIG_NOSYSTEM"]);
        Assert.Equal(OperatingSystem.IsWindows() ? "NUL" : "/dev/null", start.Environment["GIT_CONFIG_GLOBAL"]);
        Assert.Equal("0", start.Environment["GIT_TERMINAL_PROMPT"]);
        Assert.False(start.Environment.ContainsKey("GIT_SSH_COMMAND"));
        Assert.False(start.Environment.ContainsKey("SSH_AUTH_SOCK"));
        Assert.False(start.Environment.ContainsKey("GIT_ASKPASS"));
        Assert.Empty(Directory.GetFileSystemEntries(start.Environment["HOME"]!));
        var configCount = int.Parse(start.Environment["GIT_CONFIG_COUNT"]!, System.Globalization.CultureInfo.InvariantCulture);
        var config = Enumerable.Range(0, configCount).Select(index => (
            Key: start.Environment[$"GIT_CONFIG_KEY_{index}"],
            Value: start.Environment[$"GIT_CONFIG_VALUE_{index}"])).ToArray();
        Assert.Contains(("credential.helper", ""), config);
        Assert.Contains(($"http.{repositoryUrl}.followRedirects", "false"), config);
        var expectedAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"x-access-token:{_token}"));
        Assert.Contains(($"http.{repositoryUrl}.extraHeader", $"Authorization: Basic {expectedAuth}"), config);
        Assert.DoesNotContain(start.ArgumentList, arg => arg.Contains(_token, StringComparison.Ordinal));
        var replacement = BeforeTransport?.Invoke(start);
        if (replacement is not null) return replacement;

        // Only this test process permits the file protocol. Git still executes the real refspec.
        start.Environment["GIT_ALLOW_PROTOCOL"] = "file";
        start.ArgumentList.Insert(0, $"url.{new Uri(bareRepository).AbsoluteUri}.insteadOf={repositoryUrl}");
        start.ArgumentList.Insert(0, "-c");
        var result = await GitHubRepositoryGit.RunProcessAsync(start, timeout, ct);
        return AfterTransport?.Invoke(start, result) ?? result;
    }

    public static async Task<string> GitAsync(string root, params string[] args)
    {
        var start = GitHubRepositoryGit.StartInfo("git", root, args);
        start.Environment["GIT_ALLOW_PROTOCOL"] = "file";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        var result = await GitHubRepositoryGit.RunProcessAsync(start, TimeSpan.FromSeconds(15), default);
        Assert.True(result.Code == 0, $"git {string.Join(' ', args)}: {result.Error}");
        return result.Output.Trim();
    }
}
