namespace AgentRunner;

/// <summary>
/// Private temp directory of one coding worker (AGT-4745).
///
/// Gives <c>TMPDIR</c> consumers an attempt-scoped location for scratch files
/// and runtime sockets. Roslyn uses a shared endpoint independently of this
/// directory, so the coding worker disables shared compilation separately.
/// The root is short (<c>/tmp/cw-&lt;12 hex&gt;</c>) to leave room for Unix socket names; see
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
