using System.Globalization;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AgentRunner.WorkContainers;

internal sealed record WorkResultOwner(string Host, string Role, string Attempt, string Lease, long Fence, long Epoch)
{
    internal WorkAttemptAuthority Authority(bool live) => new(Attempt, Lease, Fence, live, Epoch);

    internal static WorkResultOwner From(WorkContainerAttempt attempt) =>
        new(attempt.HostId, attempt.Role, attempt.AttemptId, attempt.LeaseId, attempt.Fence, attempt.AuthorityEpoch);

    internal static WorkResultOwner From(PersistedRunnerSlot slot) =>
        new(slot.Lease.Hostname, "coding", slot.AttemptId, slot.Lease.LeaseId, slot.Lease.FencingToken,
            slot.Lease.AuthorityEpoch > 0 ? slot.Lease.AuthorityEpoch : slot.Lease.FencingToken);

    internal static WorkResultOwner From(PersistedReviewSlot slot)
    {
        var lease = slot.Claim.Lease!;
        return new(lease.HostId, "review", slot.AttemptId, lease.LeaseId, lease.Fence,
            lease.AuthorityEpoch > 0 ? lease.AuthorityEpoch : lease.Fence);
    }
}

internal sealed record WorkResultFile(string Path, byte[] Content);

internal sealed record WorkResultPayload(
    string InputSha, string? OutputTree, byte[]? Patch,
    DetachedJobResult? Coding, DetachedReviewResult? Review, WorkResultFile[] Files)
{
    internal const int FileLimit = 8 * 1024 * 1024;
    internal const int ContentLimit = 16 * 1024 * 1024;
    internal const int WireLimit = 32 * 1024 * 1024;
    internal const int FileCountLimit = 256;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static WorkResultPayload Parse(string wire, WorkResultOwner owner, string sha)
    {
        if (Encoding.UTF8.GetByteCount(wire) > WireLimit)
            throw new InvalidDataException("Container result exceeds its export budget.");
        WorkResultPayload? result;
        try { result = JsonSerializer.Deserialize<WorkResultPayload>(wire, Json); }
        catch (JsonException ex) { throw new InvalidDataException("Invalid container result.", ex); }
        return Validate(result, owner, sha);
    }

    internal static WorkResultPayload Validate(WorkResultPayload? result, WorkResultOwner owner, string sha)
    {
        if (result is null || result.InputSha != sha || !IsObjectId(sha) || result.Files is null
            || result.Files.Length > FileCountLimit)
            throw new InvalidDataException("Container result does not match the admitted input.");
        if (owner.Role == "coding"
            ? result is not { Coding: { StdOut: not null, StdErr: not null }, Review: null, Patch: not null }
                || !IsObjectId(result.OutputTree) || result.OutputTree!.Length != sha.Length
            : owner.Role != "review" || result is not { Review: not null, Coding: null, Patch: null, OutputTree: null, Files.Length: 0 })
            throw new InvalidDataException("Container result does not match its role.");
        if (result.Coding?.CompletedAtUtc == default(DateTime) || result.Review?.CompletedAtUtc == default(DateTime))
            throw new InvalidDataException("Container result has no terminal timestamp.");

        long total = result.Patch?.Length ?? 0;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in result.Files)
        {
            if (file is not { Content: not null } || !ValidRelativePath(file.Path)
                || file.Content.Length > FileLimit || !paths.Add(file.Path))
                throw new InvalidDataException("Invalid or oversized container result file.");
            total += file.Content.Length;
        }
        if (total > ContentLimit || paths.Any(path => Ancestors(path).Any(paths.Contains)))
            throw new InvalidDataException("Container result files exceed the export budget or overlap.");
        return result;
    }

    private static bool IsObjectId(string? value) => value is { Length: 40 or 64 }
        && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool ValidRelativePath(string? path) => path is { Length: > 0 and <= 240 }
        && path.Split('/').All(segment => segment.Length > 0 && segment is not ("." or "..")
            && !segment.Equals(".git", StringComparison.OrdinalIgnoreCase)
            && !segment.EndsWith('.') && !segment.EndsWith(' ')
            && !segment.Any(ch => char.IsControl(ch) || "\\:*?\"<>|".Contains(ch)));

    private static IEnumerable<string> Ancestors(string path)
    {
        for (var index = path.IndexOf('/'); index >= 0; index = path.IndexOf('/', index + 1))
            yield return path[..index];
    }
}

/// <summary>Host custody for an exact claim. The immutable payload is written before runtime cleanup.</summary>
internal sealed class WorkContainerResultSpool(string stateDirectory, WorkResultOwner owner)
{
    internal sealed record Intent(WorkResultOwner Owner, string InputSha, string Image,
        WorkContainerSourceLineage? SourceLineage, string RepositoryKey, int Uid, WorkContainerLimits Limits, string? Capability,
        string? ContainerName = null, string? RepositorySource = null,
        string? CredentialIssuanceId = null, DateTime CredentialExpiresAt = default,
        string? CredentialRevocation = null, bool CredentialDeletionRecorded = false,
        bool RuntimeRemoved = false)
    {
        internal Intent ResultIdentity() => new(Owner, InputSha, Image, SourceLineage, RepositoryKey, Uid, Limits, null);
    }
    internal sealed record Export(Intent Input, int ExitCode, WorkResultPayload Payload);
    internal sealed record MissingExport(Intent Input, int? ExitCode);
    internal const string MissingResultReason = "Container stopped before producing a recoverable export.";

    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly string _directory = Path.Combine(stateDirectory, "result-spool",
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(owner, WorkResultPayload.Json))));

    internal static string StateDirectory(string runnerState) =>
        Environment.GetEnvironmentVariable(WorkContainerSettings.StateDirectoryVariable) is { Length: > 0 } directory
            ? directory : Path.Combine(runnerState, "work-containers");
    internal static WorkContainerResultSpool For(PersistedRunnerSlot slot) =>
        new(StateDirectory(Path.GetDirectoryName(slot.WorkerDirectory)!), WorkResultOwner.From(slot));

    internal static WorkContainerResultSpool For(PersistedReviewSlot slot) =>
        new(StateDirectory(Path.GetDirectoryName(Path.GetDirectoryName(slot.WorkerDirectory))!), WorkResultOwner.From(slot));

    internal bool IsPending => File.Exists(IntentPath);
    internal bool IsExported => File.Exists(ExportPath);
    internal bool IsMissing => File.Exists(MissingPath);
    internal bool IsAcknowledged => File.Exists(AckPath);
    internal bool OwnsAttempt => IsPending || IsExported || IsMissing || IsAcknowledged;
    private string IntentPath => Path.Combine(_directory, "intent.json");
    private string ExportPath => Path.Combine(_directory, "export.json");
    private string MissingPath => Path.Combine(_directory, "missing-export.json");
    private string AckPath => Path.Combine(_directory, "acknowledged");
    internal string StartedPath => Path.Combine(_directory, "start-requested");

    internal async Task<FileStream> LockAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsLinux()) Directory.CreateDirectory(_directory, PrivateDirectory);
        else Directory.CreateDirectory(_directory);
        return await HostFileOperationLock.AcquireAsync(Path.Combine(_directory, "export.lock"), ct);
    }

    internal Intent? ReadIntent() => Read<Intent>(IntentPath, 64 * 1024);
    internal MissingExport? ReadMissing() => Read<MissingExport>(MissingPath, 64 * 1024);
    internal Export? ReadExport()
    {
        var exported = Read<Export>(ExportPath, WorkResultPayload.WireLimit + 64 * 1024);
        if (exported is not null)
        {
            if (exported.Input.Owner != owner)
                throw new InvalidDataException("Container result owner does not match the claim.");
            WorkResultPayload.Validate(exported.Payload, owner, exported.Input.InputSha);
        }
        return exported;
    }

    internal void Begin(Intent intent)
    {
        Write(IntentPath, intent);
        if (!OperatingSystem.IsLinux()) return;
        SyncDirectory(_directory);
        var parent = Path.GetDirectoryName(_directory)!;
        SyncDirectory(parent);
        SyncDirectory(Path.GetDirectoryName(parent)!);
    }

    internal void RecordStart()
    {
        Write(StartedPath, true);
        if (OperatingSystem.IsLinux()) SyncDirectory(_directory);
    }
    internal void Store(Intent intent, int exitCode, string wire)
    {
        var payload = WorkResultPayload.Parse(wire, owner, intent.InputSha);
        var exported = new Export(intent.ResultIdentity(), exitCode, payload);
        if (payload.Coding is { } coding && coding.ExitCode != exitCode)
            throw new InvalidDataException("Coding result exit code disagrees with the runtime.");
        Write(ExportPath, exported);
        ConfirmExportDurable();
    }

    internal void ConfirmExportDurable()
    {
        if (OperatingSystem.IsLinux()) SyncDirectory(_directory);
    }

    internal void RecordMissing(Intent input, int? exitCode)
    {
        Write(MissingPath, new MissingExport(input.ResultIdentity(), exitCode));
        ConfirmExportDurable();
    }

    internal void FinishCleanup()
    {
        File.Delete(StartedPath);
        File.Delete(IntentPath);
        ConfirmExportDurable();
    }

    // Keep an acknowledgement tombstone so a repeated executor call cannot launch again.
    internal void Acknowledge()
    {
        if (!IsExported && !IsMissing && !IsAcknowledged) return;
        Write(AckPath, true);
        if (OperatingSystem.IsLinux()) SyncDirectory(_directory);
        File.Delete(ExportPath);
        File.Delete(MissingPath);
    }

    private static void SyncDirectory(string path)
    {
        const int directoryOnly = 0x10000;
        const int closeOnExec = 0x80000;
        var descriptor = Open(path, directoryOnly | closeOnExec);
        if (descriptor < 0) throw new IOException("Could not open the container spool directory for sync.");
        try
        {
            if (Fsync(descriptor) != 0) throw new IOException("Could not sync the container spool directory.");
        }
        finally { Close(descriptor); }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int descriptor);
    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int descriptor);

    private static T? Read<T>(string path, long limit)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > limit) throw new InvalidDataException("Container spool record exceeds its budget.");
            return JsonSerializer.Deserialize<T>(stream, WorkResultPayload.Json)
                ?? throw new InvalidDataException("Container spool record is empty.");
        }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
    }

    internal static void Write<T>(string path, T value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(stream, value, WorkResultPayload.Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
