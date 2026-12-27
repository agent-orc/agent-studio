using System.Diagnostics;
using AgentStudio.Git;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.Registry;

/// <summary>Creates the monolith's authoritative checkout before a URL project is registered.</summary>
public static class NetworkedRepositoryCheckout
{
    /// <param name="credentialConfig">Generated Git config that hands this one process its repository token.</param>
    internal static async Task<string> CloneToPathAsync(string repositoryUrl, string checkout,
        IReadOnlyDictionary<string, string?>? environment, CancellationToken ct, string? credentialConfig = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(checkout)!);
        if (Directory.Exists(checkout) || File.Exists(checkout))
            throw new InvalidOperationException("A server checkout already exists for this project id.");

        var staging = checkout + ".clone-" + Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = Path.GetDirectoryName(checkout)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "Never";
        // A failure is classified by Git's own words, which are translated otherwise.
        start.Environment["LC_ALL"] = "C";
        if (environment is not null)
            foreach (var (key, value) in environment)
                if (value is null) start.Environment.Remove(key);
                else start.Environment[key] = value;
        if (credentialConfig is not null) RepositoryGitCredentialFiles.Include(start.Environment, credentialConfig);
        foreach (var argument in new[] { "clone", "--", repositoryUrl, staging })
            start.ArgumentList.Add(argument);
        try
        {
            var result = await GitProcessBoundary.RunAsync(start, null,
                GitProcessBoundary.LongOperationTimeout, ct);
            ct.ThrowIfCancellationRequested();
            if (!result.Success) throw new RepositoryCloneException(GitCloneFailures.Classify(result));
            ProjectRegistry.ValidateRepositoryPath(staging);
            Directory.Move(staging, checkout);
            return checkout;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    /// <summary>
    /// Deletes the checkout Studio cloned for this project. A project without a
    /// server checkout, or whose storage has no task repository root, owns
    /// nothing here, so project delete never fails on this step.
    /// </summary>
    public static void RemoveIfOwned(ProjectRecord project)
    {
        if (string.IsNullOrWhiteSpace(project.RepositoryPath)
            || string.IsNullOrWhiteSpace(project.StorageLocation)) return;
        var managed = TryManagedPath(project.StorageLocation, project.Id);
        if (managed is not null
            && string.Equals(project.RepositoryPath, managed, StringComparison.Ordinal)
            && Directory.Exists(managed))
            Directory.Delete(managed, recursive: true);
    }

    internal static string ManagedPath(string storagePath, string projectId)
        => TryManagedPath(storagePath, projectId)
            ?? throw new ArgumentException("Project storage path has no task repository root.", nameof(storagePath));

    internal static string? TryManagedPath(string storagePath, string projectId)
    {
        // Storage lives at <task-repository>/projects/<id>/tasks. Keep Git
        // outside projects, which the task scanner treats as managed storage.
        var root = new DirectoryInfo(storagePath).Parent?.Parent?.Parent?.FullName;
        return root is null ? null : Path.Combine(root, "repository-checkouts", projectId);
    }
}
