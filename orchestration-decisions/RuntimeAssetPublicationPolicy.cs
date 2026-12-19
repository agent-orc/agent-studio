namespace AgentStudio.OrchestrationDecisions;

public enum RuntimeAssetPublicationAction { Publish, EvidenceUnavailable, Incompatible, EvidenceChanged, FixtureLimitExceeded }

public static class RuntimeAssetPublicationPolicy
{
    public const string EvidenceUnavailable = "runtime-compatibility-unavailable";
    public const string EvidenceChanged = "runtime-compatibility-changed";
    public const string CatalogWaiting = "runtime-catalog-waiting";
    public const string CatalogTimedOut = "runtime-catalog-timeout";

    /// <summary>
    /// The delivery's runtime asset fixture exceeds the verifier's input limits. The same commit
    /// can never pass, so publication is refused at once instead of waiting for the catalog.
    /// </summary>
    public const string FixtureLimitExceeded = "runtime-asset-fixture-limit";

    public static bool AwaitsCatalog(string? status)
        => status is EvidenceUnavailable or EvidenceChanged;

    public static bool CatalogWaitExpired(DateTimeOffset since, DateTimeOffset now)
        => now - since >= TimeSpan.FromHours(6);

    public static TimeSpan MissingCatalogRetryDelay(int attempts)
        => TimeSpan.FromSeconds(Math.Min(600, 30 << (Math.Clamp(attempts, 1, 6) - 1)));

    public static RuntimeAssetPublicationAction Decide(bool assetsChanged, bool evidenceAvailable,
        bool readersCompatible, bool evidenceCurrent, bool fixtureWithinLimits = true)
        => !assetsChanged ? RuntimeAssetPublicationAction.Publish
            : !fixtureWithinLimits ? RuntimeAssetPublicationAction.FixtureLimitExceeded
            : !evidenceAvailable ? RuntimeAssetPublicationAction.EvidenceUnavailable
            : !readersCompatible ? RuntimeAssetPublicationAction.Incompatible
            : !evidenceCurrent ? RuntimeAssetPublicationAction.EvidenceChanged
            : RuntimeAssetPublicationAction.Publish;
}
