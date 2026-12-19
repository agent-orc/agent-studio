using AgentStudio.OrchestrationDecisions;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Operator;

internal sealed record FailureRecoveryEvidence(
    string? TestedSha, string? Command, string? Test, string? Error, string? Baseline,
    string? Envelope, string? ResultRef, string? Confidence, string? Dependency);

internal sealed record FailureRecoveryRequest(
    string Card, string Attempt, string Brief, string Fingerprint, string Receipt,
    FailureRecoveryKind Kind, FailureRecoveryEvidence Evidence, string? Question = null);

internal sealed record FailureRecoveryReceipt(
    string Key, string Generation, string Status, string Owner, string Reason,
    string? Reference = null, DateTimeOffset? AppliedAt = null);

internal sealed record FailureRecoveryEntry(
    FailureRecoveryRequest Request, FailureRecoveryReceipt Receipt, string[] Observations,
    string? DispatchKey = null, bool EvidenceChanged = false, int Unchanged = 0);

/// <summary>One write-ahead record per failure generation, serialized with other requests for the card.</summary>
internal sealed class FailureRecoveryJournal(IConfiguration config, IAtomicJsonFileWriter writer)
{
    private string Root => config["TaskRepository"] is { Length: > 0 } root
        ? Path.Combine(root, ".operator", "recovery-v1")
        : throw new OperatorAdmissionException(503, "operator-recovery-unavailable");

    internal FileStream? TryCard(OperatorFamilyScope scope, string card)
    {
        Directory.CreateDirectory(Root);
        var path = Path.Combine(Root, OperatorAdmissionJournal.Digest(new { scope, card }) + ".lock");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    private string PathFor(OperatorFamilyScope scope, string key) =>
        Path.Combine(Root, OperatorAdmissionJournal.Digest(new { scope, key }) + ".json");

    internal FailureRecoveryEntry? Read(OperatorFamilyScope scope, string key)
    {
        var path = PathFor(scope, key);
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        var entry = System.Text.Json.JsonSerializer.Deserialize<FailureRecoveryEntry>(stream, OperatorAdmissionJournal.Json)
            ?? throw new InvalidDataException("The recovery receipt is empty.");
        AtomicJsonFileWriter.FlushDirectory(path);
        return entry;
    }

    internal FailureRecoveryReceipt Save(OperatorFamilyScope scope, FailureRecoveryEntry entry)
    {
        writer.WriteJson(PathFor(scope, entry.Receipt.Key), entry, OperatorAdmissionJournal.Json);
        return entry.Receipt;
    }
}
