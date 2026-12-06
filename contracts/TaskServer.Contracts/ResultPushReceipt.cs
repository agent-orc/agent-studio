using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<ResultPushRefusal>))]
public enum ResultPushRefusal
{
    RemoteRejected,
    Authorization,
    WorkflowScope,
    PushProtection,
    RefConflict,
    TransientRetriesExhausted,
    GitFailure,
}

[JsonConverter(typeof(JsonStringEnumConverter<ResultPushCustody>))]
public enum ResultPushCustody
{
    LocalWorktreeRetained,
    RemoteSalvageVerified,
    IntendedRefVerified,
}

public sealed record ResultPushReceipt(
    string AttemptId,
    string Repository,
    string Remote,
    string Ref,
    string LocalSha,
    DateTime AtUtc,
    ResultPushCustody Custody,
    ResultPushRefusal? Refusal = null,
    int? ExitCode = null,
    int Retries = 0)
{
    public const string OutboxKind = "result-push-receipt";
    public const string EventKind = "runner." + OutboxKind;

    public static string? RepositoryKey(string? url) =>
        ReviewRepositoryAccessPolicy.CanonicalRepository(url) ?? RepositoryIdentityContract.FromUrl(url);

    public bool IsValidFor(string attemptId) =>
        string.Equals(AttemptId, attemptId, StringComparison.Ordinal)
        && Repository is { Length: > 0 and <= 512 } && Remote is { Length: > 0 and <= 512 }
        && Repository.All(IsIdentityCharacter) && Remote.All(IsIdentityCharacter)
        && Ref is { Length: > 11 and <= 512 } && Ref.StartsWith("refs/heads/", StringComparison.Ordinal)
        && Ref.All(IsIdentityCharacter)
        && LocalSha is { Length: 40 or 64 } && LocalSha.All(Uri.IsHexDigit)
        && AtUtc.Kind == DateTimeKind.Utc && AtUtc != default
        && Enum.IsDefined(Custody) && Retries >= 0
        && (Refusal is { } refusal
            ? Enum.IsDefined(refusal) && ExitCode is not null and not 0 && Custody != ResultPushCustody.IntendedRefVerified
            : ExitCode is null && Custody == ResultPushCustody.IntendedRefVerified);

    private static bool IsIdentityCharacter(char c) => !char.IsControl(c) && !char.IsWhiteSpace(c);
}

public sealed record ProjectResultPushEvent(long Cursor, string TaskKey, ResultPushReceipt Receipt);
