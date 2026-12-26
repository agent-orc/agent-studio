using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Diagnostics.HostRecovery;

/// <summary>
/// Outage records handed over by the Studio outage watch and the latest
/// service report of each Studio host (AGT-5350). A record is accepted only
/// after it is on disk, so a watcher that sees a failure retries and the
/// record id keeps the retry from adding it twice.
/// </summary>
public sealed class HostRecoveryStore
{
    public const int MaxOutages = 200;
    public const int MaxHosts = 20;
    private const string FileName = "host-recovery.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _folder;
    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private HostRecoveryDocument _document;

    public HostRecoveryStore(IConfiguration configuration, ILogger<HostRecoveryStore> logger)
        : this(FolderFor(configuration), logger)
    {
    }

    internal HostRecoveryStore(string folder, ILogger? logger = null)
    {
        _folder = folder;
        _logger = logger;
        _document = Load();
    }

    public string FilePath => Path.Combine(_folder, FileName);

    public static string FolderFor(IConfiguration configuration)
    {
        var taskRepo = configuration["TaskRepository"];
        var runtime = !string.IsNullOrWhiteSpace(taskRepo)
            ? Path.Combine(taskRepo, ".runtime")
            : Path.Combine(AppContext.BaseDirectory, "runtime");
        return Path.Combine(runtime, "host-recovery");
    }

    /// <summary>Newest outage first.</summary>
    public IReadOnlyList<StudioOutageRecord> Outages()
    {
        lock (_gate) return _document.Outages.OrderByDescending(outage => outage.StartedAt).ToList();
    }

    public IReadOnlyList<HostServiceReport> HostReports()
    {
        lock (_gate) return _document.Hosts.OrderBy(report => report.Host, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Keeps the first record with an id. Returns false for a repeat. Throws
    /// <see cref="IOException"/> when the record could not be written; the
    /// caller then answers with a failure so the watcher hands it over again.
    /// </summary>
    public bool RecordOutage(StudioOutageRecord outage)
    {
        lock (_gate)
        {
            if (_document.Outages.Any(existing => string.Equals(existing.Id, outage.Id, StringComparison.Ordinal)))
            {
                // A replay can follow a visible rename whose directory flush failed, even after restart.
                AtomicJsonFileWriter.FlushDirectory(FilePath);
                return false;
            }
            var outages = _document.Outages.Append(outage)
                .OrderByDescending(item => item.StartedAt)
                .Take(MaxOutages)
                .ToList();
            Save(_document with { Outages = outages });
            return true;
        }
    }

    /// <summary>Replaces the host's previous report.</summary>
    public void RecordHostReport(HostServiceReport report)
    {
        lock (_gate)
        {
            var hosts = _document.Hosts
                .Where(existing => !string.Equals(existing.Host, report.Host, StringComparison.Ordinal))
                .Append(report)
                .OrderByDescending(item => item.ReportedAt)
                .Take(MaxHosts)
                .ToList();
            Save(_document with { Hosts = hosts });
        }
    }

    private void Save(HostRecoveryDocument next)
    {
        try
        {
            DurableFile.WriteAllText(FilePath, JsonSerializer.Serialize(next, Json));
        }
        catch (DirectoryDurabilityException)
        {
            // The complete new document is already visible. Keep it as the base for the next
            // mutation, but fail this request until a retry confirms durability.
            _document = next;
            throw;
        }
        catch (UnauthorizedAccessException error)
        {
            throw new IOException($"Host recovery records could not be written to {FilePath}.", error);
        }
        _document = next;
    }

    private HostRecoveryDocument Load()
    {
        if (!File.Exists(FilePath)) return HostRecoveryDocument.Empty;
        try
        {
            return JsonSerializer.Deserialize<HostRecoveryDocument>(File.ReadAllText(FilePath), Json) is { } document
                ? document with { Outages = document.Outages ?? [], Hosts = document.Hosts ?? [] }
                : HostRecoveryDocument.Empty;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Keep the unreadable file for an operator instead of overwriting it with the next record.
            _logger?.LogWarning(error, "host_recovery_unreadable path={Path}", FilePath);
            try { File.Move(FilePath, FilePath + ".unreadable", overwrite: true); }
            catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(moveError, "host_recovery_set_aside_failed path={Path}", FilePath);
            }
            return HostRecoveryDocument.Empty;
        }
    }

    private sealed record HostRecoveryDocument(List<StudioOutageRecord> Outages, List<HostServiceReport> Hosts)
    {
        public static HostRecoveryDocument Empty => new([], []);
    }
}

/// <summary>How the API process before this one ended, read once at boot.</summary>
public sealed class BackendPreviousRun(PreviousRunReport? report)
{
    public PreviousRunReport? Report { get; } = report;

    /// <summary>The previous run neither shut down cleanly nor is this the first boot.</summary>
    public bool Unclean => Report?.Verdict is PreviousRunVerdict.SilentKill or PreviousRunVerdict.ManagedCrash;
}
