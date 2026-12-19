using System.Text;
using System.Text.Json;

namespace AgentRunner.RunTargets;

/// <summary>
/// One started revision of an app: a compose project with one container. It
/// keeps the secret reference names (never values) so the host can restart or
/// restore it without a spec from Studio.
/// </summary>
public sealed record RunTargetSlot(string Revision, string Artifact, string ComposeProject, string ComposeFile,
    int ContainerPort, string HealthPath, IReadOnlyList<string>? SecretRefs = null,
    IReadOnlyList<RunTargetSlotDatabase>? Databases = null, bool RuntimeIdentity = false)
{
    public string Upstream => $"{ComposeProject}:{ContainerPort}";
}

/// <summary>How a revision reaches one managed database; the password stays a <c>secret://</c> reference.</summary>
public sealed record RunTargetSlotDatabase(string Name, string DatabaseKey, string PasswordRef);

/// <summary>
/// Host-local state of one managed database (AGT-3877). It outlives its app:
/// a database Studio no longer declares, or whose environment left the host,
/// is <c>retained</c> with its volume until Studio sends an owner's deletion.
/// </summary>
public sealed class RunTargetDatabaseState
{
    public string Project { get; set; } = "";
    public string EnvironmentId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string ComposeFile { get; set; } = "";
    public string PasswordRef { get; set; } = "";
    public string Status { get; set; } = "provisioning";
    public long? VolumeBytes { get; set; }
    public DateTime? MeasuredAt { get; set; }

    /// <summary>Result of the last readiness check (AGT-3878); null before the first one.</summary>
    public bool? Ready { get; set; }
    public int? Connections { get; set; }
    public int? MaxConnections { get; set; }
    public DateTime? ConnectionsMeasuredAt { get; set; }

    /// <summary>The schedule of the last spec; it keeps applying while Studio is unreachable.</summary>
    public RunTargetBackupPolicy Backup { get; set; } = RunTargetBackupPolicy.Default;

    /// <summary>Dumps in the backup directory, newest last. Only the host writes or prunes them.</summary>
    public List<RunTargetBackupRecord> Backups { get; set; } = [];
    public DateTime? LastBackupAttemptAt { get; set; }

    /// <summary>Why the last attempt failed; cleared by the next successful dump.</summary>
    public string? LastBackupError { get; set; }
}

/// <summary>Host-local state of one project environment. Holds no secret values.</summary>
public sealed class RunTargetAppState
{
    public string Project { get; set; } = "";
    public string EnvironmentId { get; set; } = "";
    public RunTargetSlot? Current { get; set; }
    public RunTargetSlot? Previous { get; set; }

    /// <summary>Routing of the last valid spec; it stays when Studio sends none.</summary>
    public List<string> Domains { get; set; } = [];
    public string Edge { get; set; } = "acme";
    public string Status { get; set; } = "stopped";
    public int CrashAttempts { get; set; }
    public int HostRestarts { get; set; }
    public DateTime? LastRestartAt { get; set; }
    public DateTime? NextRestartAt { get; set; }
    public int DockerRestarts { get; set; }
    public int TotalDockerRestarts { get; set; }

    /// <summary>Restarts of the current revision inside the crash-rollback window.</summary>
    public List<DateTime> RecentRestarts { get; set; } = [];

    /// <summary>Revision the host rolled back from after a crash loop; only a deploy job brings it back.</summary>
    public string? CrashRollbackRevision { get; set; }

    /// <summary>True while Studio sends no spec for the app and the host keeps it as it is.</summary>
    public bool Held { get; set; }
    public List<RunTargetEvent> Events { get; set; } = [];
    /// <summary>Masked tail from the last crashed revision, retained across a rollback.</summary>
    public List<string> CrashOutput { get; set; } = [];
}

/// <summary>Durable preview cleanup and routing state, independent of desired app environments.</summary>
public sealed class RunTargetPreviewState
{
    public string Domain { get; set; } = "";
    public string Edge { get; set; } = "cloudflare";
    public int Port { get; set; }
    public bool Routed { get; set; }
    /// <summary>Set before publishing a route and cleared after Caddy confirms its removal.</summary>
    public bool NeedsRouteRemoval { get; set; }
    public bool Ready { get; set; }
}

public sealed class RunTargetHostState
{
    public Dictionary<string, RunTargetAppState> Apps { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, RunTargetPreviewState> Previews { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Revisions whose Docker teardown failed after they stopped being an app slot.</summary>
    public List<RunTargetSlot> PendingCleanup { get; set; } = [];

    /// <summary>Replaced revisions that Docker has not yet confirmed stopped.</summary>
    public List<RunTargetSlot> PendingStops { get; set; } = [];

    /// <summary>Domain to app key. The first app that routed a domain keeps it (<see cref="RunTargetCaddyfile.ClaimDomains"/>).</summary>
    public Dictionary<string, string> DomainOwners { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Managed databases by <see cref="RunTargetNames.DatabaseKey"/>.</summary>
    public Dictionary<string, RunTargetDatabaseState> Databases { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Finished database operations (AGT-3878). An operation id Studio sends
    /// again is answered from here and never runs twice; the newest
    /// <see cref="RunTargetDatabaseBackups.KeptResults"/> are kept.
    /// </summary>
    public List<RunTargetDatabaseOperationResult> OperationResults { get; set; } = [];
}

/// <summary>
/// Durable host state so a restarted agent knows current and previous
/// revisions. Every write is flushed to disk before it replaces the old file,
/// and the state is kept twice: <c>state.json</c> and <c>state.last-good.json</c>.
/// A torn or unparsable <c>state.json</c> falls back to the last-good copy, so
/// the host keeps supervising its apps.
/// </summary>
public sealed class RunTargetStateStore(string stateDirectory, Action<string>? log = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string Directory { get; } = stateDirectory;
    public string PreviewsDirectory => Path.Combine(Directory, "previews");
    public string AppsDirectory => Path.Combine(Directory, "apps");
    public string DatabasesDirectory => Path.Combine(Directory, "databases");
    public string EdgeDirectory => Path.Combine(Directory, "edge");
    public string CaddyDirectory => Path.Combine(EdgeDirectory, "caddy");
    public string CaddyfilePath => Path.Combine(CaddyDirectory, "Caddyfile");
    public string EdgeComposePath => Path.Combine(EdgeDirectory, "compose.yaml");
    public string StatePath => Path.Combine(Directory, "state.json");
    public string LastGoodPath => Path.Combine(Directory, "state.last-good.json");

    /// <exception cref="InvalidDataException">Neither copy of an existing state can be read.</exception>
    public RunTargetHostState Load()
    {
        if (!File.Exists(StatePath) && !File.Exists(LastGoodPath)) return new();
        if (TryParse(StatePath, out var state)) return state;
        if (TryParse(LastGoodPath, out var lastGood))
        {
            log?.Invoke($"run-target: {StatePath} is unreadable; continuing from {LastGoodPath}");
            return lastGood;
        }
        throw new InvalidDataException($"Neither {StatePath} nor {LastGoodPath} holds a readable run-target state.");
    }

    public void Save(RunTargetHostState state)
    {
        var text = JsonSerializer.Serialize(state, Json);
        if (!WriteIfChanged(StatePath, text)) return;
        WriteAtomically(LastGoodPath, text);
    }

    /// <summary>Writes when the content differs; returns whether it changed.</summary>
    public bool WriteIfChanged(string path, string content)
    {
        if (File.Exists(path) && File.ReadAllText(path) == content) return false;
        WriteAtomically(path, content);
        return true;
    }

    public string? Read(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    /// <summary>Writes a temporary file, flushes it to disk, then renames it over <paramref name="path"/>.</summary>
    public static void WriteAtomically(string path, string content)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
        {
            stream.Write(new UTF8Encoding(false).GetBytes(content));
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, true);
    }

    private static bool TryParse(string path, out RunTargetHostState state)
    {
        state = new();
        if (!File.Exists(path)) return false;
        try
        {
            if (JsonSerializer.Deserialize<RunTargetHostState>(File.ReadAllText(path), Json) is not { } parsed) return false;
            state = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
