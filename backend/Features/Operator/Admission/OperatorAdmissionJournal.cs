using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Operator;

internal sealed class OperatorAdmissionState
{
    public List<OperatorFamilyControl> Controls { get; init; } = [];
    public List<OperatorCaseRating> Ratings { get; init; } = [];
    public List<OperatorPreviewReceipt> Previews { get; init; } = [];
    public List<OperatorEffectIntent> Effects { get; init; } = [];

    public List<ConfirmedRouteRequest> RouteRequests { get; init; } = [];
    public List<RouteApproval> RouteApprovals { get; init; } = [];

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

    internal async Task<T> CommitEffectAsync<T>(Func<OperatorAdmissionState, Task<T>> commit)
    {
        using var lease = LockJournal(out var path);
        var state = ReadState(path);
        AtomicJsonFileWriter.FlushDirectory(path);
        return await commit(state);
    }

    internal async Task<T> UpdateAsync<T>(Func<OperatorAdmissionState, Task<T>> change)
    {
        using var lease = LockJournal(out var path);
        var state = ReadState(path);
        var result = await change(state);
        writer.WriteJson(path, state, Json);
        return result;
    }

    private T Access<T>(Func<OperatorAdmissionState, T> access, bool write)
    {
        lock (_gate)
        {
            using var lease = LockJournal(out var path);
            var state = ReadState(path);
            var result = access(state);
            if (write) writer.WriteJson(path, state, Json);
            // A prior rename may have succeeded while its directory flush failed.
            // Reconfirm the on-disk journal before returning a recovered receipt.
            else AtomicJsonFileWriter.FlushDirectory(path);
            return result;
        }
    }

    private FileStream LockJournal(out string path)
    {
        path = Path.Combine(DirectoryPath, "journal.json");
        return TryLock(path + ".lock")
            ?? throw new OperatorAdmissionException(409, "operator-admission-journal-busy");
    }

    private static OperatorAdmissionState ReadState(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<OperatorAdmissionState>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("Operator admission journal is empty.")
        : new();

    internal FileStream? TryEffect(string workspace, Guid permit)
        => TryLock(Path.Combine(DirectoryPath, Digest(new { workspace, permit }) + ".effect-lock"));

    private static FileStream? TryLock(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "Operator admission journal lock unavailable");
            return null;
        }
    }
}
