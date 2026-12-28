using System.Diagnostics;
using AgentStudio.Git;

namespace AgentStudio.Registry;

/// <summary>Puts a fresh clone on the project's integration branch, for registration and for a later checkout.</summary>
internal static class IntegrationBranchCheckout
{
    /// <summary>The branch the clone is on now, or why it could not be checked out.</summary>
    internal static async Task<(string? Name, string? Error)> CheckOutAsync(string checkout, string? branch,
        IReadOnlyDictionary<string, string?>? environment, CancellationToken ct)
    {
        var configured = branch?.Trim();
        if (string.IsNullOrWhiteSpace(configured))
        {
            var (_, head) = await GitAsync(checkout, ["rev-parse", "--abbrev-ref", "HEAD"], environment, ct);
            return (head.Trim(), null);
        }
        if (!(await GitAsync(checkout, ["check-ref-format", "--branch", configured], environment, ct)).Success)
            return (null, $"The integration branch '{configured}' is not a valid branch name. Correct it in the project settings under Repository.");
        var remote = "refs/remotes/origin/" + configured;
        var published = (await GitAsync(checkout, ["rev-parse", "--verify", "--quiet", remote], environment, ct)).Success;
        // An unpublished integration branch starts at the default branch; the
        // first integration publishes it.
        var (checkedOut, _) = await GitAsync(checkout, published
            ? ["checkout", "-B", configured, "--track", "origin/" + configured]
            : ["checkout", "-B", configured], environment, ct);
        return checkedOut ? (configured, null)
            : (null, $"The checkout was cloned, but the integration branch '{configured}' could not be checked out.");
    }

    internal static async Task<(bool Success, string Output)> GitAsync(string directory, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string?>? environment, CancellationToken ct)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "Never";
        foreach (var (key, value) in environment ?? new Dictionary<string, string?>())
            if (value is null) start.Environment.Remove(key);
            else start.Environment[key] = value;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var result = await GitProcessBoundary.RunAsync(start, null, GitProcessBoundary.LongOperationTimeout, ct);
        ct.ThrowIfCancellationRequested();
        return (result.Success, result.StandardOutput);
    }
}
