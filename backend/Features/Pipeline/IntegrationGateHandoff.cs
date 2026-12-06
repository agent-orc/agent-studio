namespace AgentStudio.Pipeline;

/// <summary>The exact SSH invocation and publication intent held by the integration journal.</summary>
public sealed record IntegrationGateHandoff(
    string RunId, string InstallationId, string Host, string Root, string BundleDigest,
    string InvocationDigest, string GateId, string Executor, DateTimeOffset Deadline,
    long BundleBytes, long TransferMs,
    string Tree, string OriginSha, long RefFence, RemoteDeliveryIntegrationRequest Delivery,
    MergeIntoIntegrationResult Merge)
{
    public BuildTestGateResult? RecoveredGate { get; init; }
    public bool Acknowledged { get; init; }
}

/// <summary>Host-only binding. The transport publishes it before starting the detached worker.</summary>
internal sealed class IntegrationGateHandoffBinding(
    Func<RemoteGateInvocation, string, RemoteGateOptions, DateTimeOffset, long, long, IntegrationGateHandoff> bind)
{
    internal IntegrationGateHandoff? Flight { get; private set; }

    internal void Bind(RemoteGateInvocation invocation, string digest, RemoteGateOptions options,
        DateTimeOffset deadline, long bundleBytes, long transferMs)
        => Flight = bind(invocation, digest, options, deadline, bundleBytes, transferMs);
}
