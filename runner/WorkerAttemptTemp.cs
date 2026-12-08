namespace AgentRunner;

/// <summary>
/// Private temp directory of one coding worker (AGT-4745).
///
/// Roslyn derives the <c>VBCSCompiler</c> pipe from the user, the compiler
/// directory and the temp path, so every coding worker of the service account
/// that kept the daemon's <c>/tmp</c> shared one compiler server. That server
/// lived in the cgroup envelope of whichever worker built first, billed its CPU
/// to that attempt, capped every other attempt's compilation at that envelope's
/// quota, and died with its owner's scope. A per-worker <c>TMPDIR</c> gives each
/// worker its own pipe, so the server starts inside the worker's own envelope
/// and is removed with it. The root is short (<c>/tmp/cw-&lt;12 hex&gt;</c>)
/// because a Unix socket path holds at most 107 bytes; see
/// <see cref="ReviewAttemptTemp"/>.
/// </summary>
internal static class WorkerAttemptTemp
{
    internal const string DirectoryPrefix = "cw-";

    /// <summary>Temp root named by a digest of the worker directory, so it is unique per attempt.</summary>
    internal static string Root(string workerDirectory, string? tempBase = null)
        => Path.Combine(
            Path.GetFullPath(tempBase ?? ReviewAttemptTemp.DefaultBase()),
            AgentStudio.TaskServer.Contracts.ReviewTemporaryDirectory.Name(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(workerDirectory)),
                DirectoryPrefix));

    /// <summary>Creates the root owner-only; an existing root of a restarted launch is reused.</summary>
    internal static string Ensure(string workerDirectory, string? tempBase = null)
    {
        var root = Root(workerDirectory, tempBase);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(root);
        else
            Directory.CreateDirectory(
                root,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return root;
    }

    /// <summary>Removes the root; true when it is gone. Never throws.</summary>
    internal static bool Remove(string workerDirectory, string? tempBase = null)
    {
        var root = Root(workerDirectory, tempBase);
        try
        {
            if (Directory.Exists(root)) ResilientDirectory.Delete(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        return !Directory.Exists(root);
    }
}
