using System.Diagnostics;
using AgentStudio.CliHosting.RuntimeAssets;

namespace AgentStudio.Git;

public partial class GitService
{
    private readonly RuntimeAssetPublication _runtimeAssetPublication;

    internal Task<string?> ReadRuntimeCatalogRefusalAsync(CancellationToken ct)
        => _runtimeAssetPublication.ReadCatalogRefusalAsync(ct);

    internal bool RuntimeCatalogFileExists() => _runtimeAssetPublication.CatalogFileExists();

    internal Task<RuntimeAssetPublicationResult> VerifyRuntimeAssetPublicationAsync(string root, string branch,
        string? target, string candidate, CancellationToken ct)
        => _runtimeAssetPublication.VerifyAsync((args, token) => ReadPublicationGitAsync(root, args, token),
            $"refs/heads/{branch}", target, candidate, ct);

    private static Task<byte[]> ReadPublicationGitAsync(string root, string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var result = GitProcessBoundary.RunBinary(start, null, 8 * 1024 * 1024,
            GitNetworkProcessRunner.DefaultTimeout, ct);
        ct.ThrowIfCancellationRequested();
        return result.Success && !result.OutputTruncated
            ? Task.FromResult(result.StandardOutput)
            : throw new IOException($"Could not read integration subject with git {args[0]}: {result.StandardError.Trim()}");
    }
}
