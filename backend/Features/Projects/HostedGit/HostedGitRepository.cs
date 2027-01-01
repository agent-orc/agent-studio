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
    internal const string ConfigurationError = "Configure TaskRepository, HostedGit:BaseUrl and HostedGit:KeyFile to create Studio repositories.";
    internal bool Configured => credentials.Configured && !string.IsNullOrWhiteSpace(configuration["TaskRepository"]);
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

    public Task EnsureCreatedAsync(ProjectRecord project, string integrationBranch, CancellationToken ct)
        => EnsureCreatedAsync(project, integrationBranch, ct, files: null);

    internal async Task<ProvisionedRepository> CreateNewAsync(ProjectRecord project, string template,
        string integrationBranch, CancellationToken ct)
    {
        var url = Url(project);
        // Validate signing material before publishing the repository.
        credentials.Issue(url, HostedRepositoryCredentials.Setup);
        var templateRoot = configuration["ProjectOnboarding:TemplateRoot"]
            ?? Path.Combine(AppContext.BaseDirectory, "project-templates");
        var files = ProjectRepositoryTemplates.ReadFiles(template, templateRoot);
        await EnsureCreatedAsync(project, integrationBranch, ct, files);
        try
        {
            var checkout = await EnsureCheckoutAsync(project, integrationBranch, ct, requireNew: true);
            return new ProvisionedRepository(url, checkout);
        }
        catch
        {
            Directory.Delete(PathFor(project), recursive: true);
            throw;
        }
    }

    internal void DeleteNew(ProjectRecord project, ProvisionedRepository repository)
    {
        // Called only for a successfully provisioned, newly allocated project id.
        try { Directory.Delete(repository.CheckoutPath, recursive: true); }
        finally { Directory.Delete(PathFor(project), recursive: true); }
    }

    private async Task EnsureCreatedAsync(ProjectRecord project, string integrationBranch, CancellationToken ct,
        IReadOnlyDictionary<string, string>? files)
    {
        var path = Path.GetFullPath(PathFor(project));
        if (integrationBranch == "main")
            throw new ArgumentException("The integration branch must differ from the default branch main.");
        await GitAsync(RootPath, ["check-ref-format", "refs/heads/" + integrationBranch], ct, createDirectory: true);
        if (files is null && Exists(project)) return;
        if (Directory.Exists(path) || File.Exists(path))
            throw new IOException(files is null ? "The hosted repository is incomplete." : "A hosted repository already exists for this project id.");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".creating-" + Guid.NewGuid().ToString("N");
        try
        {
            await GitAsync(RootPath, ["init", "--bare", "--initial-branch=main", temporary], ct);
            var tree = files is null
                ? await GitAsync(temporary, ["mktree"], ct, input: "")
                : await WriteTemplateTreeAsync(temporary, files, ct);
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
            ct.ThrowIfCancellationRequested();
            try { Directory.Move(temporary, path); }
            catch (IOException exception) when (files is null && Exists(project))
            {
                SilentCatch.Note(exception, "A concurrent retry published the hosted repository");
            }
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
        }
    }

    private static async Task<string> WriteTemplateTreeAsync(string bare, IReadOnlyDictionary<string, string> files,
        CancellationToken ct)
    {
        var seed = Path.Combine(bare, "studio-seed");
        Directory.CreateDirectory(seed);
        foreach (var (name, content) in files)
        {
            var target = Path.Combine(seed, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, content, ct);
        }
        // Include all shipped files, including dotfiles and files ignored by global Git settings.
        await GitAsync(seed, ["--git-dir=" + Path.GetFullPath(bare), "--work-tree=" + Path.GetFullPath(seed), "add", "--force", "--all"], ct);
        var tree = await GitAsync(bare, ["write-tree"], ct);
        Directory.Delete(seed, recursive: true);
        File.Delete(Path.Combine(bare, "index"));
        return tree;
    }

    internal async Task<string> EnsureCheckoutAsync(ProjectRecord project, string integrationBranch,
        CancellationToken ct, bool requireNew = false)
    {
        var checkout = ProjectServerCheckoutService.ManagedPath(project);
        var url = Url(project);
        if (requireNew && (Directory.Exists(checkout) || File.Exists(checkout)))
            throw new IOException("A server checkout already exists for this project id.");
        if (requireNew || !Directory.Exists(checkout))
        {
            var temporary = checkout + ".creating-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(Path.GetDirectoryName(checkout)!);
            try
            {
                await GitAsync(RootPath,
                    ["clone", "--no-local", "--branch", integrationBranch, "--", Path.GetFullPath(PathFor(project)), temporary], ct);
                await GitAsync(temporary, ["remote", "set-url", "origin", url], ct);
                ct.ThrowIfCancellationRequested();
                try { Directory.Move(temporary, checkout); }
                catch (IOException exception) when (!requireNew && Directory.Exists(checkout))
                {
                    SilentCatch.Note(exception, "A concurrent retry published the hosted repository checkout");
                }
            }
            finally
            {
                if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
            }
        }
        if (!requireNew && await GitAsync(checkout, ["remote", "get-url", "origin"], ct) != url)
            throw new InvalidOperationException("The existing server checkout has a different origin.");
        return checkout;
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
