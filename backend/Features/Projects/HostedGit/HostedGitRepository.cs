using System.Diagnostics;
using System.Text;
using AgentStudio.Git;
using AgentStudio.Registry;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.Projects.HostedGit;

/// <summary>Creates the bare authority before publishing a project's repository registration.</summary>
public sealed class HostedGitRepository(IConfiguration configuration, HostedRepositoryCredentials credentials)
{
    internal static string Root(string workspaceRoot) => Path.Combine(workspaceRoot, HostedRepositoryCredentials.DirectoryName);
    public string RootPath => Root(configuration["TaskRepository"] ?? throw new InvalidOperationException("TaskRepository is required."));

    public string Url(ProjectRecord project)
    {
        var registered = RemoteProjectRepositoryResolver.ResolveRepositoryUrl(project);
        return credentials.Owns(registered)
            && new Uri(registered!).AbsolutePath.EndsWith("/" + project.Id + ".git", StringComparison.Ordinal)
            ? registered! : credentials.Url(project.WorkspaceId, project.Id);
    }

    public string PathFor(ProjectRecord project)
    {
        var segments = new Uri(Url(project)).AbsolutePath.Split('/');
        return Path.Combine(RootPath, Uri.UnescapeDataString(segments[2]), segments[3]);
    }

    public bool Exists(ProjectRecord project)
    {
        if (!credentials.Configured) return false;
        var path = PathFor(project);
        var hook = Path.Combine(path, "hooks", "pre-receive");
        return File.Exists(Path.Combine(path, "HEAD")) && File.Exists(Path.Combine(path, "config"))
            && Directory.Exists(Path.Combine(path, "objects")) && Directory.Exists(Path.Combine(path, "refs"))
            && File.Exists(hook)
            && (OperatingSystem.IsWindows() || File.GetUnixFileMode(hook).HasFlag(UnixFileMode.UserExecute));
    }

    public async Task EnsureCreatedAsync(ProjectRecord project, string integrationBranch, CancellationToken ct)
    {
        var path = PathFor(project);
        if (integrationBranch == "main")
            throw new ArgumentException("The integration branch must differ from the default branch main.");
        await GitAsync(RootPath, ["check-ref-format", "refs/heads/" + integrationBranch], ct, createDirectory: true);
        if (Exists(project)) return;
        if (Directory.Exists(path)) throw new IOException("The hosted repository is incomplete.");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".creating-" + Guid.NewGuid().ToString("N");
        try
        {
            await GitAsync(RootPath, ["init", "--bare", "--initial-branch=main", temporary], ct);
            var tree = await GitAsync(temporary, ["mktree"], ct, input: "");
            var commit = await GitAsync(temporary,
                ["-c", "user.name=Agent Studio", "-c", "user.email=studio@agent-studio.invalid",
                 "commit-tree", tree, "-m", "Initialize hosted repository"], ct);
            await GitAsync(temporary, ["update-ref", "refs/heads/main", commit], ct);
            await GitAsync(temporary, ["update-ref", "refs/heads/" + integrationBranch, commit], ct);
            await GitAsync(temporary, ["config", "studio.integrationBranch", integrationBranch], ct);
            await GitAsync(temporary, ["config", "http.receivepack", "true"], ct);
            var hook = Path.Combine(temporary, "hooks", "pre-receive");
            await File.WriteAllTextAsync(hook, PreReceiveHook + "\n", ct);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            try { Directory.Move(temporary, path); }
            catch (IOException exception) when (Exists(project))
            {
                SilentCatch.Note(exception, "A concurrent retry published the hosted repository");
            }
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
        }
    }

    // Receive-pack executes this hook before applying any ref update. Git's
    // own protocol parser supplies the complete set of ref updates.
    private const string PreReceiveHook = """
        #!/bin/sh
        set -eu
        original=$(git config --get studio.integrationBranch)
        [ -n "$original" ] && [ -n "${STUDIO_GIT_INTEGRATION_BRANCH:-}" ] || exit 1
        case "${STUDIO_GIT_ROLE:-}" in
          integration|coding|setup) ;;
          *) exit 1 ;;
        esac
        while read -r old new ref; do
          if [ "$ref" = "refs/heads/$original" ] || [ "$ref" = "refs/heads/$STUDIO_GIT_INTEGRATION_BRANCH" ]; then
            if [ "$STUDIO_GIT_ROLE" != integration ]; then
              echo "Only Studio integration may update the integration branch." >&2
              exit 1
            fi
            if [ -z "$(printf '%s' "$new" | tr -d 0)" ]; then
              echo "The integration branch cannot be deleted." >&2
              exit 1
            fi
          fi
          if [ "$ref" = refs/heads/main ] && [ -z "$(printf '%s' "$new" | tr -d 0)" ]; then
            echo "The default branch cannot be deleted." >&2
            exit 1
          fi
        done
        """;

    internal static async Task<string> GitAsync(string workingDirectory, string[] arguments, CancellationToken ct,
        string? input = null, bool createDirectory = false, string? indexPath = null)
    {
        if (createDirectory) Directory.CreateDirectory(workingDirectory);
        var start = new ProcessStartInfo("git") { WorkingDirectory = workingDirectory, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = input is not null, CreateNoWindow = true };
        if (input is not null) start.StandardInputEncoding = new UTF8Encoding(false);
        if (indexPath is not null) start.Environment["GIT_INDEX_FILE"] = indexPath;
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        var result = await GitProcessBoundary.RunAsync(start, input, GitProcessBoundary.LongOperationTimeout, ct);
        ct.ThrowIfCancellationRequested();
        if (!result.Success) throw new IOException("Hosted Git operation failed: " + result.StandardError.Trim());
        return result.StandardOutput.Trim();
    }
}
