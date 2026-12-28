namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// Wire records of the Studio outage watch and the host service report
/// (AGT-5350). A watcher on a second host hands each closed outage over once
/// Studio answers again; the Studio host reports its services after a start.
/// </summary>
public static class HostRecoveryRoutes
{
    public static string StudioOutages(string runnerId)
        => $"/api/v1/runners/{Uri.EscapeDataString(runnerId)}/studio-outages";

    public static string HostServices(string runnerId)
        => $"/api/v1/runners/{Uri.EscapeDataString(runnerId)}/host-services";

    public const string OperationsView = "/api/system/host-recovery";

    /// <summary>Header of the public health route while Studio is about to replace its own server (AGT-5539).</summary>
    public const string PlannedSwitchHeader = "X-Agent-Studio-Planned-Switch";
}

/// <summary>Symptoms a failed health check can show.</summary>
public static class StudioOutageSymptoms
{
    public const string NoConnection = "no-connection";
    public const string Timeout = "timeout";
    public const string HttpStatusPrefix = "http-";

    public static string HttpStatus(int status) => HttpStatusPrefix + status.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// One outage as the watcher saw it. <see cref="Id"/> makes the handover
/// idempotent: Studio keeps the first record with an id and ignores repeats.
/// <see cref="StartedAt"/> is the first failed check of the streak,
/// <see cref="EndedAt"/> the first successful check after it.
/// </summary>
public sealed record StudioOutageRecord(
    string Id,
    string WatcherHost,
    string HealthUrl,
    DateTimeOffset StartedAt,
    DateTimeOffset DetectedAt,
    DateTimeOffset? EndedAt,
    int FailedChecks,
    IReadOnlyList<string> Symptoms,
    string? LastDetail);

public sealed record StudioOutageHandoverResponse(bool Recorded);

/// <summary>One systemd unit or container the Studio host is expected to run.</summary>
public sealed record HostServiceState(string Kind, string Name, string State, bool Running, string? Detail);

public static class HostServiceKinds
{
    public const string Unit = "unit";
    public const string Container = "container";
}

public sealed record HostServiceReport(
    string Host,
    DateTimeOffset ReportedAt,
    DateTimeOffset? BootedAt,
    string? BootId,
    IReadOnlyList<HostServiceState> Services);
