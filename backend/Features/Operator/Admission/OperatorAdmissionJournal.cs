using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Persistence;

namespace AgentStudio.Operator;

internal sealed class OperatorAdmissionState
{
    public List<OperatorFamilyControl> Controls { get; init; } = [];
    public List<OperatorCaseRating> Ratings { get; init; } = [];
    public List<OperatorPreviewReceipt> Previews { get; init; } = [];
    public List<OperatorEffectIntent> Effects { get; init; } = [];

    internal OperatorFamilyControl? Current(OperatorFamilyScope scope, string family) =>
        Controls.FindLast(row => row.Family == family && (row.Scope == scope || row.Scope.Workspace == scope.Workspace && row.CaseId is not null));
}

internal sealed class OperatorAdmissionJournal(IConfiguration config, IAtomicJsonFileWriter writer)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private string DirectoryPath => config["TaskRepository"] is { Length: > 0 } root && !string.IsNullOrWhiteSpace(root)
        ? Path.Combine(root, ".operator", "admission-v1")
        : throw new OperatorAdmissionException(503, "operator-admission-unavailable");

    internal static string Digest<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));

    internal T Read<T>(Func<OperatorAdmissionState, T> read)
        => Access(read, write: false);

    internal T Update<T>(Func<OperatorAdmissionState, T> change)
        => Access(change, write: true);

    private T Access<T>(Func<OperatorAdmissionState, T> access, bool write)
    {
        lock (_gate)
        {
            var path = Path.Combine(DirectoryPath, "journal.json");
            using var lease = TryLock(path + ".lock")
                ?? throw new OperatorAdmissionException(409, "operator-admission-journal-busy");
            var state = File.Exists(path)
                ? JsonSerializer.Deserialize<OperatorAdmissionState>(File.ReadAllText(path), Json)
                    ?? throw new InvalidDataException("Operator admission journal is empty.")
                : new();
            var result = access(state);
            if (write) writer.WriteJson(path, state, Json);
            // A prior rename may have succeeded while its directory flush failed.
            // Reconfirm the on-disk journal before returning a recovered receipt.
            else AtomicJsonFileWriter.FlushDirectory(path);
            return result;
        }
    }

    internal FileStream? TryEffect(string workspace, Guid permit)
        => TryLock(Path.Combine(DirectoryPath, Digest(new { workspace, permit }) + ".effect-lock"));

    private static FileStream? TryLock(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex)
        {
            AgentStudio.Diagnostics.SilentCatch.Note(ex, "Operator admission journal lock unavailable");
            return null;
        }
    }
}
