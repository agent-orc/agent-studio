using System.Text.Json.Serialization;

namespace AgentStudio.Shared;

/// <summary>
/// Append-only application-owned integration bookkeeping for one task. Live
/// acceptance continues to use pipeline and timeline facts. Historical rows
/// classify older cards; curated mappings bind a current source SHA to a
/// published integration SHA for rewritten deliveries.
/// </summary>
public sealed record TaskIntegrationRecord
{
    public const string SupersedingRepairPrefix = "superseding-repair-";

    [JsonIgnore]
    public bool IsSupersedingRepair => Classification == IntegrationRecordClasses.IntegratedVerified
        && Id.StartsWith(SupersedingRepairPrefix, StringComparison.Ordinal);

    private const string SupersedingRepairSubject = "Explicitly linked repair ";

    /// <summary>The evidence sentence of a superseding repair; <see cref="RepairCardKey"/> reads it back.</summary>
    public static string SupersedingRepairEvidence(string repairKey, string proof)
        => $"{SupersedingRepairSubject}{repairKey} published the same change. {proof}";

    /// <summary>The card that published this change, for a superseding repair; null when the record names none.</summary>
    [JsonIgnore]
    public string? RepairCardKey
    {
        get
        {
            if (!IsSupersedingRepair || !Evidence.StartsWith(SupersedingRepairSubject, StringComparison.Ordinal)) return null;
            var rest = Evidence[SupersedingRepairSubject.Length..];
            var end = rest.IndexOf(' ');
            return end > 0 ? rest[..end] : null;
        }
    }

    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("version")]
    public int Version { get; init; } = 1;

    [JsonPropertyName("classification")]
    public string Classification { get; init; } = IntegrationRecordClasses.GenuinelyMissing;

    [JsonPropertyName("recordedAtUtc")]
    public DateTime RecordedAtUtc { get; init; }

    [JsonPropertyName("acceptedAtUtc")]
    public DateTime? AcceptedAtUtc { get; init; }

    [JsonPropertyName("integrationBranch")]
    public string? IntegrationBranch { get; init; }

    [JsonPropertyName("commitShas")]
    public List<string> CommitShas { get; init; } = [];

    [JsonPropertyName("fenceRefs")]
    public List<string> FenceRefs { get; init; } = [];

    [JsonPropertyName("evidence")]
    public string Evidence { get; init; } = "";

    /// <summary>Immutable result or attributed commit represented by a curated merge.</summary>
    [JsonPropertyName("sourceSha")]
    public string? SourceSha { get; init; }

    /// <summary>Commit on the published integration branch that contains that source.</summary>
    [JsonPropertyName("integrationSha")]
    public string? IntegrationSha { get; init; }

    [JsonPropertyName("deliveryEpoch")]
    public string? DeliveryEpoch { get; init; }

    [JsonPropertyName("actor")]
    public string? Actor { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    [JsonPropertyName("verificationHost")]
    public string? VerificationHost { get; init; }

    [JsonPropertyName("suiteSummary")]
    public string? SuiteSummary { get; init; }

    [JsonPropertyName("verificationSuites")]
    public List<TaskIntegrationSuite> VerificationSuites { get; init; } = [];

    [JsonPropertyName("logHash")]
    public string? LogHash { get; init; }

    [JsonPropertyName("verificationStartedAtUtc")]
    public DateTime? VerificationStartedAtUtc { get; init; }

    [JsonPropertyName("verificationEndedAtUtc")]
    public DateTime? VerificationEndedAtUtc { get; init; }
}

public sealed record TaskIntegrationSuite(string Command, int Passed, int Failed, int Skipped);

/// <summary>Durable classifications produced by the historical integration sweep.</summary>
public static class IntegrationRecordClasses
{
    public const string IntegratedVerified = "integrated-verified";
    public const string IntegratedHistorical = "integrated-historical";
    public const string NoCodeExpected = "no-code-expected";
    public const string NoAttributionLegacy = "no-attribution-legacy";
    public const string ContentOnFence = "content-on-fence";
    public const string GenuinelyMissing = "genuinely-missing";
    public const string CuratedMapping = "curated-mapping";

    public static readonly string[] All =
    [
        IntegratedVerified,
        IntegratedHistorical,
        NoCodeExpected,
        NoAttributionLegacy,
        ContentOnFence,
        GenuinelyMissing,
        CuratedMapping,
    ];

    public static bool IsOperatorVisible(string? classification)
        => string.Equals(classification, ContentOnFence, StringComparison.Ordinal)
           || string.Equals(classification, GenuinelyMissing, StringComparison.Ordinal);
}
