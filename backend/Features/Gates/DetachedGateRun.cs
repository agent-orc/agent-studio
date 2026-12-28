namespace AgentStudio.Gates;

/// <summary>The exact SSH invocation of a worker that outlives its connection and this process.</summary>
public record DetachedGateRun(
    string RunId, string InstallationId, string Host, string Root, string BundleDigest,
    string InvocationDigest, string GateId, string Executor, DateTimeOffset Deadline,
    long BundleBytes, long TransferMs);

/// <summary>Host-only binding. The transport publishes it before starting the detached worker.</summary>
/// <param name="existing">A run an earlier process already started; the transport only waits for it.</param>
internal sealed class DetachedGateBinding(
    Func<RemoteGateInvocation, string, RemoteGateOptions, DateTimeOffset, long, long, DetachedGateRun> bind,
    DetachedGateRun? existing = null)
{
    internal DetachedGateRun? Flight { get; private set; } = existing;

    internal void Bind(RemoteGateInvocation invocation, string digest, RemoteGateOptions options,
        DateTimeOffset deadline, long bundleBytes, long transferMs)
        => Flight = bind(invocation, digest, options, deadline, bundleBytes, transferMs);
}
