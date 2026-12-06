namespace AgentRunner;

/// <summary>
/// Private temp directory of one detached coding worker (AGT-4745).
///
/// Roslyn derives the <c>VBCSCompiler</c> pipe name from the user, the compiler
/// directory and the temp path, and .NET puts the socket below <c>TMPDIR</c>.
/// Coding workers shared the default <c>/tmp</c>, so every build by the service
/// account used the one compiler server that the first build had started, inside
/// that run's CPU envelope. Giving each worker its own <c>TMPDIR</c> gives it its
/// own pipe name and therefore its own server, started by the worker's own
/// builds, billed to its own cgroup and gone with it.
///
/// The root is the short <c>/tmp/cw-&lt;12 hex&gt;</c> of
/// <see cref="ReviewAttemptTemp"/>, named by a digest of the worker directory:
/// the worker directory is too deep for a Unix socket path (107 bytes).
/// Linux only; the compiler server problem does not exist elsewhere.
/// </summary>
internal static class CodingWorkerTemp
{
    internal const string Prefix = "cw-";

    internal static string Root(string workerDirectory, string? tempBase = null)
        => ReviewAttemptTemp.Root(tempBase ?? ReviewAttemptTemp.DefaultBase(), workerDirectory, Prefix);

    /// <summary>
    /// Creates the temp root and points <c>TMPDIR</c>, <c>TMP</c> and <c>TEMP</c>
    /// at it. Repeatable: a restarted start accepts the root it already owns.
    /// Returns the root, or null on Windows where nothing is changed.
    /// </summary>
    internal static string? Apply(
        IDictionary<string, string?> environment, string workerDirectory, string? tempBase = null)
    {
        if (OperatingSystem.IsWindows()) return null;
        var root = Root(workerDirectory, tempBase);
        ReviewAttemptTemp.Ensure(root, workerDirectory, mustBeNew: false);
        environment["TMPDIR"] = root;
        environment["TMP"] = root;
        environment["TEMP"] = root;
        return root;
    }

    /// <summary>Removes the worker's temp root. Never throws; true when it is gone.</summary>
    internal static bool Remove(string workerDirectory, string? tempBase = null)
    {
        if (OperatingSystem.IsWindows()) return true;
        var root = Root(workerDirectory, tempBase);
        if (Directory.Exists(root) && !ReviewAttemptTemp.OwnedBy(root, workerDirectory)) return false;
        return ReviewAttemptTemp.Remove(root);
    }
}
