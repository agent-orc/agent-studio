using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// Wire contracts for the Studio P2 "project settings, project CRUD,
/// ownership mappings, project URLs" bundle. The nine simple per-project
/// settings (auto-commit through quota-wait-policy) are modeled as columns
/// on a single settings row per project and are returned together as
/// <see cref="StudioProjectSettingsDto"/> after each individual PUT, so a
/// client that only ever calls one setter still sees the full effective
/// settings state (with sensible defaults for columns nobody has set yet).
/// </summary>
public sealed record SetAutoCommitRequest(bool Enabled);

public sealed record SetAutoPushStrategyRequest
{
    private string? _strategy;

    public SetAutoPushStrategyRequest() { }

    public SetAutoPushStrategyRequest(string Strategy) => this.Strategy = Strategy;

    public string? Strategy
    {
        get => _strategy;
        init
        {
            _strategy = value;
            HasStrategy = true;
        }
    }

    // The local route defaults an omitted strategy but rejects an explicit null.
    [JsonIgnore]
    public bool HasStrategy { get; private init; }
}

public sealed record SetCliContextModeRequest(string? Mode)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CliType { get; init; }
}

public sealed record SetCliModeRequest(string? Mode)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CliType { get; init; }
}

public sealed record SetCrashRecoveryRequest(bool Enabled);

public sealed record SetLaneSortStrategyRequest(string? Strategy)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Lane { get; init; }
}

public sealed record SetMaxParallelismRequest(int MaxParallelism);

public sealed record SetOrchestratorModelRequest(string? Model)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThinkingLevel { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Prompt { get; init; }
}

public sealed record SetQuotaWaitPolicyRequest(string PolicyJson);

public sealed record StudioProjectSettingsDto(
    string ProjectId,
    bool AutoCommit,
    string AutoPushStrategy,
    string CliContextMode,
    string CliMode,
    bool CrashRecoveryEnabled,
    string LaneSortStrategy,
    int MaxParallelism,
    string OrchestratorModel,
    string? QuotaWaitPolicyJson,
    DateTime UpdatedAt,
    int StatusCommandIntervalSeconds = StatusCommandInterval.DefaultSeconds,
    CommitCoAuthor? CommitCoAuthor = null);

public sealed record UpdateStudioProjectRequest(string? Name);

public sealed record UpsertProjectOwnershipMappingRequest(string Pattern, string Owner);

public sealed record ProjectOwnershipMappingDto(
    string MappingId,
    string ProjectId,
    string Pattern,
    string Owner,
    DateTime UpdatedAt);

public sealed record CreateProjectUrlRequest(string Url, string? Label = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectUrlStartRule? StartRule { get; init; }
}

public sealed record UpdateProjectUrlRequest(string? Url, string? Label)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectUrlStartRule? StartRule { get; init; }
}

/// <summary>
/// How to build and start the server that serves a project URL.
/// </summary>
public record ProjectUrlStartRule
{
    /// <summary>Command to run, e.g. <c>npm run website</c>.</summary>
    public string Command { get; init; } = "";
    /// <summary>Working directory; falls back to a valid project repository/root path.</summary>
    public string? Cwd { get; init; }
    /// <summary>Port the server listens on, when known.</summary>
    public int? Port { get; init; }
    /// <summary>Optional HTTP readiness target; defaults to the URL itself.</summary>
    public string? HealthUrl { get; init; }
    /// <summary>
    /// Console-silence window for startup validation. Startup is abandoned only
    /// after this many seconds pass with no new process output <em>and</em> the
    /// URL is still unreachable; while the command keeps producing output the
    /// wait continues (bounded by <see cref="StartupTimeoutSeconds"/>).
    /// Existing persisted values keep their numeric value and are interpreted
    /// as this silence window. Defaults to 30 seconds.
    /// </summary>
    public int ReadinessTimeoutSeconds { get; init; } = 30;
    /// <summary>
    /// Absolute startup limit even while console output remains active.
    /// Defaults to 10 minutes.
    /// </summary>
    public int StartupTimeoutSeconds { get; init; } = 600;
    /// <summary>Where the rule came from: <c>manual</c> | <c>package-json</c> | <c>readme</c>.</summary>
    public string Source { get; init; } = "manual";
}

public sealed record ProjectUrlDto(
    string UrlId,
    string ProjectId,
    string Url,
    string? Label,
    DateTime CreatedAt,
    DateTime UpdatedAt);
