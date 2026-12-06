using System.Text.Json;

namespace AgentStudio.Management;

public sealed record BackupAssuranceProof(string Id, string BackupId, string Kind, DateTime VerifiedAtUtc,
    bool OffHostChecksumVerified, bool Isolated, bool DataRecovered, bool KeysRecovered);

public sealed record BackupAssuranceEvidence(bool Complete, IReadOnlyList<BackupAssuranceProof> Proofs)
{
    public int SchemaVersion { get; init; }
}

/// <summary>Reads the Operations verification inventory. Upload and local staging receipts are separate evidence.</summary>
internal static class BackupAssurance
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static BackupAssuranceEvidence Read(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new(false, []);
        try
        {
            using var stream = File.OpenRead(path);
            var inventory = JsonSerializer.Deserialize<BackupAssuranceEvidence>(stream, Json);
            if (inventory is not { SchemaVersion: 1, Proofs: not null }) return new(false, []);
            var valid = inventory.Proofs.Where(proof => proof is not null
                && !string.IsNullOrWhiteSpace(proof.Id) && !string.IsNullOrWhiteSpace(proof.BackupId)
                && proof.VerifiedAtUtc.Kind == DateTimeKind.Utc
                && proof.Kind is "off-host-copy" or "isolated-restore").ToArray();
            return new(inventory.Complete && valid.Length == inventory.Proofs.Count, valid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Note(ex, "Backup assurance inventory unavailable");
            return new(false, []);
        }
    }
}
