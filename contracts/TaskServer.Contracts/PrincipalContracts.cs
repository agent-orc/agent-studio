namespace AgentStudio.TaskServer.Contracts;

public static class TaskServerPrincipalKinds
{
    public const string Studio = "studio";
    public const string Engine = "engine";
    public const string Runner = "runner";
    public const string Operations = "operations";
}

public static class TaskServerScopes
{
    public const string OperationsIssue = "operations:issue";
    public const string OperationsInspect = "operations:inspect";
    public const string TasksRead = "tasks:read";
    public const string TasksWrite = "tasks:write";
    public const string RunsClaim = "runs:claim";
    public const string RunsWrite = "runs:write";
    /// <summary>May fetch GitHub App tokens that push. Enrolment leaves it out for a review host.</summary>
    public const string RepositoriesWrite = "repositories:write";
    public const string ReviewsClaim = "reviews:claim";
    public const string ReviewsWrite = "reviews:write";
    public const string OrchestrationClaim = "orchestration:claim";
    public const string OrchestrationWrite = "orchestration:write";
    public const string ModelCallsPublish = "model-calls:publish";
    public const string ModelCallsImport = "model-calls:import";
    public const string Management = "management";
    public const string EventsSubscribe = "events:subscribe";
    public const string EventsWrite = "events:write";
}

public sealed record CreatePrincipalRequest(
    string PrincipalId,
    string Kind,
    IReadOnlyList<string>? Scopes = null,
    string? RunnerId = null,
    string? HostId = null);

public sealed record RotatePrincipalRequest(
    int? OverlapSeconds = null,
    string? OperationId = null,
    IReadOnlyList<PrincipalRotationConsumer>? Consumers = null,
    string? DeliveryConsumerId = null);

public sealed record PrincipalRotationConsumer(string ConsumerId, string RequiredScope);

public sealed record PrincipalRotationReceipt(
    string OperationId,
    string PrincipalId,
    string CredentialGeneration,
    string State,
    DateTime IssuedAt,
    DateTime PreviousCredentialValidUntil,
    IReadOnlyList<PrincipalRotationConsumer> Consumers,
    IReadOnlyList<string> AcknowledgedConsumers,
    DateTime? RetiredAt = null,
    DateTime? DeliveredAt = null,
    string? ActorId = null,
    string? PreviousCredentialGeneration = null,
    IReadOnlyDictionary<string, DateTime>? AcknowledgedAt = null,
    IReadOnlyList<string>? DeliveredConsumers = null);

public sealed record PrincipalRotationAcknowledgement(string ConsumerId);

/// <summary>
/// <paramref name="Role"/> and <paramref name="BoundHostId"/> are the SM-9
/// binding of a runner credential: its coding, review or gate role and the host its
/// first registration (or the host enrolment) pinned.
/// </summary>
public sealed record PrincipalDto(
    string PrincipalId,
    string Kind,
    IReadOnlyList<string> Scopes,
    string? RunnerId,
    DateTime CreatedAt,
    DateTime? RevokedAt,
    DateTime? LastSeenAt,
    string? Role = null,
    string? BoundHostId = null)
{
    public string? AuthenticationMode { get; init; }
}

public sealed record IssuedPrincipalCredential(
    PrincipalDto Principal,
    string? Credential,
    DateTime CreatedAt,
    DateTime? PreviousCredentialValidUntil = null,
    PrincipalRotationReceipt? Rotation = null,
    string? ConsumerProof = null,
    DateTime? ExpiresAt = null);
