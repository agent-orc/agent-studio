using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Integration;

/// <summary>
/// AGT-3002 - the card's latest answer to "did a gate pass on the tree that
/// carries this delivery". Written by the integration lane for every
/// successful integration and for every contained delivery it could not
/// verify; read by the integration projection, the accepted-integration
/// backstop, and the acceptance rail.
/// </summary>
public sealed record IntegrationVerificationRecord
{
    public int Version { get; init; } = 1;

    /// <summary>One of <see cref="IntegrationVerificationStates"/>.</summary>
    public string State { get; init; } = IntegrationVerificationStates.Unverified;

    /// <summary>Exact integration-branch SHA the verdict is about.</summary>
    public string? Sha { get; init; }

    public string IntegrationBranch { get; init; } = "";

    /// <summary>
    /// AGT-3103: the published branch SHA that proved a no-op integration's
    /// delivery contained. May differ from <see cref="Sha"/> when the evidence
    /// is an earlier verified tree the branch still carries.
    /// </summary>
    public string? ContainmentSha { get; init; }

    /// <summary>
    /// Full SHAs of the card's delivery that <see cref="Sha"/> contained when
    /// the verdict was recorded (review-subject result, attributed commits).
    /// Lets a later branch tip keep this verdict only while it still carries
    /// <see cref="Sha"/> and the card's current delivery is one of these.
    /// Empty on records from before this field; those match the exact tree only.
    /// </summary>
    public List<string> DeliveryShas { get; init; } = [];

    /// <summary>One of <see cref="IntegrationVerificationEvidence"/>.</summary>
    public string Evidence { get; init; } = IntegrationVerificationEvidence.None;

    /// <summary>Verdict of the gate behind <see cref="Evidence"/>, when a gate is behind it.</summary>
    public string? GateVerdict { get; init; }

    /// <summary>
    /// A gate reached a product verdict on this tree and it failed. The
    /// once-per-tree rule is spent: recovery returns the card to Human Review
    /// instead of running the gate again.
    /// </summary>
    public bool GateFailed { get; init; }

    public string Reason { get; init; } = "";

    public DateTimeOffset RecordedAtUtc { get; init; }

    public TaskIntegrationVerification ToProjection() => new()
    {
        State = State,
        Sha = Sha,
        Evidence = Evidence,
        GateVerdict = GateVerdict,
        GateFailed = GateFailed,
        Reason = Reason,
    };
}

/// <summary>
/// Reads and writes <see cref="IntegrationVerificationRecord"/> at the task
/// folder root, beside <c>pipeline-execution.json</c>. Writes flush file contents
/// and supported rename metadata; a missing or malformed file reads as "no record".
/// </summary>
public static class IntegrationVerificationStore
{
    public const string FileName = "integration-verification.json";
    private static readonly AgentStudio.Shared.FileVersionedReadCache<IntegrationVerificationRecord> ReadCache = new();
    private static readonly object PublicationGate = new();
    private const int PublicationLimit = 4096;
    private static readonly Queue<PublishedVerification> Publications = new();
    private static long _generation;

    public sealed record PublishedVerification(string Folder, bool Verified, long Generation);

    /// <summary>Process-local changes published after the durable file mutation.</summary>
    public static (long Generation, PublishedVerification[] Changes, bool Gap) ChangesSince(long generation)
    {
        lock (PublicationGate)
            return generation == _generation
                ? (_generation, [], false)
                : (_generation, Publications.Where(item => item.Generation > generation).ToArray(),
                    Publications.Count > 0 && generation < Publications.Peek().Generation - 1);
    }

    internal static int PublicationCount
    {
        get { lock (PublicationGate) return Publications.Count; }
    }

    private static void Publish(string taskFolder, bool verified)
    {
        lock (PublicationGate)
        {
            Publications.Enqueue(new(taskFolder, verified, ++_generation));
            if (Publications.Count > PublicationLimit) Publications.Dequeue();
        }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static string PathFor(string taskFolder) => Path.Combine(taskFolder, FileName);

    public static void Write(string taskFolder, IntegrationVerificationRecord record)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskFolder);
        ArgumentNullException.ThrowIfNull(record);

        var path = PathFor(taskFolder);
        new AtomicJsonFileWriter().Write(path, JsonSerializer.Serialize(record, Json));
        ReadCache.Invalidate(path);
        AgentStudio.Tasks.SidecarFileGeneration.Changed(path);
        Publish(taskFolder, record.State == IntegrationVerificationStates.Verified);
    }

    public static void Delete(string taskFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskFolder);
        var path = PathFor(taskFolder);
        File.Delete(path);
        ReadCache.Invalidate(path);
        AgentStudio.Tasks.SidecarFileGeneration.Changed(path);
        Publish(taskFolder, false);
    }

    public static IntegrationVerificationRecord? Read(string taskFolder)
    {
        if (string.IsNullOrWhiteSpace(taskFolder)) return null;
        return ReadCache.Read(PathFor(taskFolder), ReadFile);
    }

    private static IntegrationVerificationRecord? ReadFile(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            AgentStudio.Git.GitProcessTelemetry.RecordFileRead();
            var record = JsonSerializer.Deserialize<IntegrationVerificationRecord>(
                File.ReadAllText(path), Json);
            return record is not null
                   && (record.State == IntegrationVerificationStates.Verified
                       || record.State == IntegrationVerificationStates.Unverified)
                ? record
                : null;
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "IntegrationVerificationStore: malformed or unreadable verification record");
            return null;
        }
    }
}
