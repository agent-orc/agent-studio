namespace AgentStudio.Integration;

/// <summary>The exact SSH invocation and publication intent held by the integration journal.</summary>
public sealed record IntegrationGateHandoff(
    string RunId, string InstallationId, string Host, string Root, string BundleDigest,
    string InvocationDigest, string GateId, string Executor, DateTimeOffset Deadline,
    long BundleBytes, long TransferMs,
    string Tree, string OriginSha, long RefFence, RemoteDeliveryIntegrationRequest Delivery,
    MergeIntoIntegrationResult Merge)
    : DetachedGateRun(RunId, InstallationId, Host, Root, BundleDigest, InvocationDigest, GateId, Executor,
        Deadline, BundleBytes, TransferMs)
{
    public BuildTestGateResult? RecoveredGate { get; init; }
    public bool Acknowledged { get; init; }

    /// <summary>
    /// AGT-4749: the push status of a publication after the gate that returned a
    /// refusal that ends this handoff. A catalog wait is queued separately.
    /// Written before the runner rolls the unpublished merge back and releases the
    /// handoff, so a process that stops in between never replays it.
    /// </summary>
    public string? PublicationFailure { get; init; }

    /// <summary>
    /// AGT-4749: replays of this handoff that the merge runner started. Recovery
    /// settles the handoff once <see cref="IntegrationHandoffDecisions.MaxReplays"/>
    /// replays ended without a conclusion.
    /// </summary>
    public int Replays { get; init; }
}

/// <summary>AGT-4749: shared bounds and the one log line per decision about an integration handoff.</summary>
internal static class IntegrationHandoffDecisions
{
    /// <summary>Replays of one handoff before recovery settles it like an interrupted gate.</summary>
    internal const int MaxReplays = 3;

    internal static void Log(ILogger logger, IntegrationGateJournalEntry journal, IntegrationGateHandoff handoff,
        string decision, string reason, string? detail = null)
        => logger.LogWarning(
            "integration-handoff-decision decision={Decision} reason={Reason} owner={Owner} fence={Fence} run={RunId} host={Host} job={JobId} repo={RepoRoot} branch={Branch} detail={Detail}",
            decision, reason, journal.Owner, handoff.RefFence, handoff.RunId, handoff.Host, journal.JobId,
            journal.RepoRoot, journal.IntegrationBranch, detail ?? string.Empty);
}
