namespace AgentStudio.OrchestrationDecisions;

public enum RuntimeAssetPublicationAction { Publish, EvidenceUnavailable, Incompatible, EvidenceChanged }

public static class RuntimeAssetPublicationPolicy
{
    public const string EvidenceUnavailable = "runtime-compatibility-unavailable";
    public const string EvidenceChanged = "runtime-compatibility-changed";
    public const string CatalogWaiting = "runtime-catalog-waiting";
    public const string CatalogTimedOut = "runtime-catalog-timeout";

    public static bool AwaitsCatalog(string? status)
        => status is EvidenceUnavailable or EvidenceChanged;

    public static bool CatalogWaitExpired(DateTimeOffset since, DateTimeOffset now)
        => now - since >= TimeSpan.FromHours(6);

    public static TimeSpan MissingCatalogRetryDelay(int attempts)
        => TimeSpan.FromSeconds(Math.Min(600, 30 << (Math.Clamp(attempts, 1, 6) - 1)));

    public static RuntimeAssetPublicationAction Decide(bool assetsChanged, bool evidenceAvailable,
        bool readersCompatible, bool evidenceCurrent)
        => !assetsChanged ? RuntimeAssetPublicationAction.Publish
            : !evidenceAvailable ? RuntimeAssetPublicationAction.EvidenceUnavailable
            : !readersCompatible ? RuntimeAssetPublicationAction.Incompatible
            : !evidenceCurrent ? RuntimeAssetPublicationAction.EvidenceChanged
            : RuntimeAssetPublicationAction.Publish;
}
