using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer.RootKeys;

/// <summary>Fingerprint-bound dates and owner attestations. No key material is persisted here.</summary>
public sealed class RootKeyMetadata(string path)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly object Gate = new();

    public static RootKeyStatusDto Inspect(string id, string source, Func<string> fingerprint, RootKeyMetadata? metadata = null)
    {
        string? active;
        try { active = fingerprint(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or FormatException or InvalidDataException or System.Security.Cryptography.CryptographicException)
        {
            active = null;
        }
        var state = active is not null ? metadata?.Read(active) : null;
        return new(id, source, active, state?.GenerationAt,
            active is null ? null : metadata?.Confirmation(active, state?.GenerationAt));
    }

    public DateTimeOffset? Confirmation(string fingerprint, DateTimeOffset? generationAt)
    {
        var receipt = ReceiptPath(fingerprint);
        if (!File.Exists(receipt)) return null;
        var stored = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(receipt), Json);
        return stored?.GenerationAt == generationAt ? stored?.ConfirmedAt : null;
    }

    public DateTimeOffset? GenerationAt(string fingerprint) => Read(fingerprint)?.GenerationAt;

    public bool HasRotation(string fingerprint) => Read(fingerprint)?.Rotated is true;

    public void RecordGeneration(string fingerprint, DateTimeOffset at, bool rotated = false)
    {
        lock (Gate)
        {
            var state = Read(fingerprint);
            if (state?.GenerationAt is null || rotated && !state.Rotated)
                RootKeyRotation.AtomicWrite(path, JsonSerializer.SerializeToUtf8Bytes(new State(fingerprint, at, rotated), Json));
        }
    }

    public void Confirm(string fingerprint, DateTimeOffset? generationAt, DateTimeOffset at) =>
        RootKeyRotation.AtomicWrite(ReceiptPath(fingerprint), JsonSerializer.SerializeToUtf8Bytes(new Receipt(generationAt, at), Json));

    private string ReceiptPath(string fingerprint)
    {
        if (!RootKeyRotation.Matches(fingerprint, fingerprint))
            throw new InvalidDataException("Invalid root key fingerprint.");
        return path + "." + fingerprint.ToLowerInvariant() + ".escrow";
    }

    private State? Read(string fingerprint)
    {
        if (!File.Exists(path)) return null;
        var state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(path), Json);
        return state?.Fingerprint == fingerprint ? state : null;
    }

    private sealed record State(string Fingerprint, DateTimeOffset? GenerationAt, bool Rotated = false);
    private sealed record Receipt(DateTimeOffset? GenerationAt, DateTimeOffset ConfirmedAt);
}
