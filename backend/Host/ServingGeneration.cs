using System.Globalization;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Runtime;

namespace AgentStudio.Host;

/// <summary>
/// Exclusive custody of the networked monolith on one server. The lock covers
/// the whole process because startup, HTTP reads and hosted services can all
/// write installation state.
/// </summary>
internal sealed class ServingGeneration
{
    internal const string ConfigurationKey = "ServingGeneration:Requested";
    internal const string ProbeCommand = "--verify-serving-generation";
    internal const string Header = "X-Agent-Studio-Serving-Generation";
    private const int FormatVersion = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    // Keep the handle alive through process exit, including any shutdown callbacks.
    private static FileStream? _processLock;

    private readonly string _directory;
    private readonly string _releaseSha;
    private readonly string _workspace;

    internal ServingGeneration(string workspace, string releaseSha)
    {
        if (!Path.IsPathFullyQualified(workspace))
            throw new InvalidDataException("Serving generation requires an absolute workspace path.");
        if (!ValidSha(releaseSha))
            throw new InvalidDataException("Serving generation requires a published release SHA.");
        _workspace = workspace;
        _directory = DirectoryFor(workspace);
        _releaseSha = releaseSha.ToLowerInvariant();
    }

    internal sealed record Record(int FormatVersion, long Generation, string ReleaseSha);
    internal sealed record Readiness(int FormatVersion, long CurrentGeneration, long NextGeneration, string ReleaseSha);

    internal static string ReleaseSha(IConfiguration configuration) =>
        PublishedArtifactSha.Load(AppContext.BaseDirectory, BuildIdentity.Load(configuration)).Value
        ?? throw new InvalidDataException("Serving generation requires a published release SHA.");

    private static string DirectoryFor(string workspace) => Path.Combine(workspace, ".serving-authority");

    internal static bool IsManaged(string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return false;
        try
        {
            _ = File.GetAttributes(DirectoryFor(workspace));
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static long? Start(IConfiguration configuration, Func<string> localStateRoot)
    {
        var requested = configuration[ConfigurationKey];
        var workspace = configuration["TaskRepository"];
        if (string.IsNullOrEmpty(requested) && !IsManaged(workspace)) return null;
        if (!long.TryParse(requested, NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
            || generation < 1)
            throw new InvalidDataException("A positive ServingGeneration:Requested is required for this workspace.");

        var authority = new ServingGeneration(workspace ?? "", ReleaseSha(configuration));
        _processLock = authority.Acquire(generation, localStateRoot);
        return generation;
    }

    internal Readiness VerifyCandidate(string localStateRoot)
    {
        var current = Read()?.Generation ?? 0;
        VerifyFormats(localStateRoot);
        if ((Read()?.Generation ?? 0) != current)
            throw new InvalidDataException("Serving generation changed during candidate verification. Retry verification.");
        return new Readiness(FormatVersion, current, checked(current + 1), _releaseSha);
    }

    internal FileStream Acquire(long requested, Func<string> localStateRoot)
    {
        if (requested < 1)
            throw new ArgumentOutOfRangeException(nameof(requested));
        if (!Directory.Exists(_workspace))
            throw new DirectoryNotFoundException("The serving workspace must already exist.");

        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "writer.lock");
        var handle = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var current = Read();
            if (current?.Generation == requested && current.ReleaseSha == _releaseSha)
            {
                // A previous publication may have renamed the record before a
                // directory fsync failed. Confirm durability before restarting it.
                AtomicJsonFileWriter.FlushDirectory(RecordPath);
                return handle;
            }
            if (requested != checked((current?.Generation ?? 0) + 1))
                throw new InvalidDataException("The requested serving generation is stale, occupied by another release, or skips a generation.");

            VerifyFormats(localStateRoot());
            // Before first publication, also persist the directory entry in
            // the workspace. The atomic writer flushes the owner directory.
            if (current is null) AtomicJsonFileWriter.FlushDirectory(_directory);
            new AtomicJsonFileWriter().WriteJson(RecordPath, new Record(FormatVersion, requested, _releaseSha), Json);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static int Probe(string workspace, string localStateRoot, TextWriter output)
    {
        var authority = new ServingGeneration(workspace, ReleaseSha(new ConfigurationBuilder().Build()));
        output.WriteLine(JsonSerializer.Serialize(authority.VerifyCandidate(localStateRoot), Json));
        return 0;
    }

    private void VerifyFormats(string localStateRoot)
    {
        if (!Directory.Exists(_workspace) || !Path.IsPathFullyQualified(localStateRoot))
            throw new InvalidDataException("Candidate verification requires the serving workspace and an absolute local state path.");
        AttemptAuthorityService.VerifyServingCompatibility(_workspace);
        RefMutationLeaseService.VerifyServingCompatibility(localStateRoot);
    }

    private string RecordPath => Path.Combine(_directory, "owner.json");

    private Record? Read()
    {
        string json;
        try { json = File.ReadAllText(RecordPath); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        var record = JsonSerializer.Deserialize<Record>(json, Json);
        if (record is null || record.FormatVersion != FormatVersion
            || record.Generation < 1 || !ValidSha(record.ReleaseSha))
            throw new InvalidDataException("The durable serving generation record is invalid or incompatible.");
        return record;
    }

    private static bool ValidSha(string? sha) => sha is { Length: 40 } && sha.All(Uri.IsHexDigit);
}
