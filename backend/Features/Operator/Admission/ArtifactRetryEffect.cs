using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;
using RetryArguments = AgentStudio.Security.OperatorFamilyCatalog.ArtifactRetryArguments;

namespace AgentStudio.Operator;

// OP-06 commits a permission. Only the local deploy coordinator consumes it
// under the same journal lock and records the outcome of the build.
internal sealed class ArtifactRetryEffect(IConfiguration config, IAtomicJsonFileWriter writer, TimeProvider clock)
    : IOperatorFamilyEffect
{
    private sealed record Journal(string Status, string EvidenceStatus, string RequestId, string Commit,
        string ManifestSha256, RetryOffer? ArtifactRetry);
    private sealed record RetryOffer(string Status, DateTimeOffset ExpiresAt, OperatorFamilyScope Scope,
        RetryArguments Arguments);
    private sealed record Permission(string WriteKey, OperatorFamilyScope Scope, RetryArguments Arguments,
        DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt);

    public string Family => OperatorFamilyCatalog.ArtifactRetry;

    public Task<OperatorEffectFacts?> ReadAsync(OperatorFamilyScope scope, JsonElement arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var args = ReadArguments(arguments);
        return Task.FromResult(args is not null && JournalPath(args) is { } path ? ReadFacts(path, scope, args) : null);
    }

    public Task<OperatorKeyedResult> ReconcileAsync(OperatorKeyedCommand command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = new OperatorKeyedResult(OperatorKeyedStatus.Unknown);
        if (!command.Undo && ReadArguments(command.Permit.Arguments) is { } args && JournalPath(args) is { } path)
        {
            using var lease = TryLock(path);
            if (lease is not null)
            {
                var permissionPath = PermissionPath(path);
                var existing = ReadFile<Permission>(permissionPath);
                if (existing is null || existing.WriteKey != command.WriteKey)
                    result = new(OperatorKeyedStatus.NotApplied, Refusal: "retry-permission-not-written");
                else if (existing.Arguments == args && existing.Scope == command.Permit.Scope)
                {
                    AtomicJsonFileWriter.FlushDirectory(permissionPath);
                    result = Applied(existing);
                }
            }
        }
        return Task.FromResult(result);
    }

    public Task<OperatorKeyedResult> ApplyAsync(OperatorKeyedCommand command, OperatorEffectCommit commit, CancellationToken ct)
        => commit((admit, token) => Task.FromResult(admit(() =>
        {
            if (command.Undo || ReadArguments(command.Permit.Arguments) is not { } args || JournalPath(args) is not { } path)
                return new(OperatorKeyedStatus.NotApplied, Refusal: "retry-target-unavailable");
            using var lease = TryLock(path);
            if (lease is null)
                return new(OperatorKeyedStatus.NotApplied, Refusal: "build-journal-busy");
            var facts = ReadFacts(path, command.Permit.Scope, args);
            var offer = ReadFile<Journal>(path)?.ArtifactRetry;
            var now = clock.GetUtcNow();
            if (facts != command.Expected || facts is not { Remaining: 1, LeaseCurrent: true } ||
                offer is null || offer.ExpiresAt <= now || command.Permit.ExpiresAt <= now)
                return new(OperatorKeyedStatus.NotApplied, Refusal: "retry-offer-changed");
            var expires = offer.ExpiresAt < command.Permit.ExpiresAt ? offer.ExpiresAt : command.Permit.ExpiresAt;
            var permission = new Permission(command.WriteKey, offer.Scope, args, now, expires);
            writer.WriteJson(PermissionPath(path), permission, OperatorAdmissionJournal.Json);
            return Applied(permission);
        }, token)), ct);

    private OperatorEffectFacts? ReadFacts(string path, OperatorFamilyScope scope, RetryArguments args)
    {
        var journal = ReadFile<Journal>(path);
        if (journal is not { Status: "failed", EvidenceStatus: "verified", ArtifactRetry: { Status: "offered" } offer }
            || journal.RequestId != args.RequestId || journal.Commit != args.Commit || journal.ManifestSha256 != args.Manifest
            || offer.Scope != scope || offer.Arguments != args)
            return null;
        return new(new(args.RequestId, args.Attempt, args.Inputs), null, args.Host,
            "build:" + args.RequestId, offer.ExpiresAt > clock.GetUtcNow(),
            File.Exists(PermissionPath(path)) ? 0 : 1, "none");
    }

    private static RetryArguments? ReadArguments(JsonElement arguments) =>
        OperatorFamilyCatalog.Find(OperatorFamilyCatalog.ArtifactRetry)?.Normalize(arguments) as RetryArguments;

    internal static string? ConfiguredDirectory(IConfiguration config)
    {
        var directory = config["OperatorArtifactRetry:Directory"];
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(directory) ||
            !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            return null;
        const UnixFileMode shared = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(directory) & shared) == 0 ? directory : null;
    }

    private string? JournalPath(RetryArguments args)
    {
        var directory = ConfiguredDirectory(config);
        if (directory is null) return null;
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(args.RequestId)));
        return Path.Combine(directory, name + ".json");
    }

    private static string PermissionPath(string journal) => Path.ChangeExtension(journal, ".permit.json");

    private static T? ReadFile<T>(string path) where T : class
    {
        try
        {
            // Deploy replaces the journal atomically, so a reader sees one complete revision.
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), OperatorAdmissionJournal.Json)
                ?? throw new InvalidDataException("Artifact retry record is empty.");
        }
        catch (FileNotFoundException) { return null; }
    }

    private static FileStream? TryLock(string path)
    {
        // On Linux FileShare.None uses flock, like deploy.py's journal lock.
        try { return new FileStream(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error)
        {
            AgentStudio.Shared.SilentCatch.Note(error, "Artifact retry journal lock unavailable");
            return null;
        }
    }

    private static OperatorKeyedResult Applied(Permission permission) =>
        new(OperatorKeyedStatus.Applied, "artifact-retry:" + permission.Arguments.Attempt, permission.IssuedAt);
}
