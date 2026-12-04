namespace AgentStudio.OrchestrationDecisions;

public enum RuntimeAssetPublicationAction { Publish, EvidenceUnavailable, Incompatible, EvidenceChanged }

public static class RuntimeAssetPublicationPolicy
{
    public static RuntimeAssetPublicationAction Decide(bool assetsChanged, bool evidenceAvailable,
        bool readersCompatible, bool evidenceCurrent)
        => !assetsChanged ? RuntimeAssetPublicationAction.Publish
            : !evidenceAvailable ? RuntimeAssetPublicationAction.EvidenceUnavailable
            : !readersCompatible ? RuntimeAssetPublicationAction.Incompatible
            : !evidenceCurrent ? RuntimeAssetPublicationAction.EvidenceChanged
            : RuntimeAssetPublicationAction.Publish;
}
