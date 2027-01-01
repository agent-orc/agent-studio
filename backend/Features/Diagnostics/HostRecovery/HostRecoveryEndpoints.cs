using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Diagnostics.HostRecovery;

/// <summary>
/// Host recovery routes (AGT-5350). The Studio outage watch on a second host
/// hands over each closed outage; a reporter on the Studio host sends the state
/// of its expected units and containers; the operations page reads both
/// together with how the previous API process ended.
/// </summary>
public static class HostRecoveryEndpoints
{
    private const int MaxIdLength = 80;
    private const int MaxTextLength = 500;
    private const int MaxSymptoms = 20;
    private const int MaxServices = 100;

    public static void MapHostRecoveryEndpoints(this WebApplication app)
    {
        app.MapPost("/api/v1/runners/{runnerId}/studio-outages", (HttpContext context, string runnerId,
            StudioOutageRecord outage, HostRecoveryStore store, ILogger<HostRecoveryStore> logger) =>
        {
            if (!RunnerMatches(context, runnerId)) return Results.Forbid();
            if (Invalid(outage) is { } problem) return Results.BadRequest(new { error = problem });
            try
            {
                var recorded = store.RecordOutage(outage with
                {
                    Symptoms = outage.Symptoms.Select(symptom => Clip(symptom)!).Distinct(StringComparer.Ordinal).ToList(),
                    LastDetail = Clip(outage.LastDetail),
                });
                if (recorded)
                    logger.LogWarning("studio_outage_recorded id={Id} watcher={Watcher} started={Started:O} ended={Ended:O}",
                        outage.Id, outage.WatcherHost, outage.StartedAt, outage.EndedAt);
                return Results.Ok(new StudioOutageHandoverResponse(recorded));
            }
            catch (IOException error)
            {
                logger.LogError(error, "studio_outage_write_failed id={Id}", outage.Id);
                return Results.Problem("The outage record could not be stored.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        app.MapPost("/api/v1/runners/{runnerId}/host-services", (HttpContext context, string runnerId,
            HostServiceReport report, HostRecoveryStore store, ILogger<HostRecoveryStore> logger) =>
        {
            if (!RunnerMatches(context, runnerId)) return Results.Forbid();
            if (string.IsNullOrWhiteSpace(report.Host) || report.Host.Length > MaxIdLength
                || report.Services is null || report.Services.Count > MaxServices
                || report.Services.Any(service => string.IsNullOrWhiteSpace(service?.Name) || string.IsNullOrWhiteSpace(service.Kind)))
                return Results.BadRequest(new { error = "A host report needs a host name and at most 100 named services." });
            try
            {
                store.RecordHostReport(report with
                {
                    Services = report.Services.Select(service => service with
                    {
                        Name = Clip(service.Name)!, State = Clip(service.State) ?? "unknown", Detail = Clip(service.Detail),
                    }).ToList(),
                });
                return Results.NoContent();
            }
            catch (IOException error)
            {
                logger.LogError(error, "host_service_report_write_failed host={Host}", report.Host);
                return Results.Problem("The host report could not be stored.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        app.MapGet(HostRecoveryRoutes.OperationsView, (HttpContext context, HostRecoveryStore store, BackendPreviousRun previousRun) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(View(store, previousRun));
        }).RequireStudioRole(StudioRoles.Operator);
    }

    internal static HostRecoveryResponse View(HostRecoveryStore store, BackendPreviousRun previousRun)
    {
        var report = previousRun.Report;
        return new HostRecoveryResponse(
            store.Outages().Select(outage => new StudioOutageView(outage,
                outage.EndedAt is { } ended ? (long)Math.Max(0, (ended - outage.StartedAt).TotalSeconds) : null)).ToList(),
            new PreviousRunView(report?.Verdict.ToString(), report?.PreviousStartedAt, previousRun.Unclean),
            store.HostReports().Select(host => new HostServicesView(host.Host, host.ReportedAt, host.BootedAt,
                host.Services.Count, host.Services.Where(service => !service.Running).ToList())).ToList());
    }

    private static string? Invalid(StudioOutageRecord outage)
    {
        if (string.IsNullOrWhiteSpace(outage.Id) || outage.Id.Length > MaxIdLength)
            return "An outage needs an id of at most 80 characters.";
        if (string.IsNullOrWhiteSpace(outage.WatcherHost) || outage.WatcherHost.Length > MaxIdLength)
            return "An outage needs the watcher host.";
        if (outage.EndedAt is not { } ended || ended < outage.StartedAt)
            return "Only a closed outage with an end after its start is handed over.";
        if (outage.Symptoms is null || outage.Symptoms.Count > MaxSymptoms || outage.Symptoms.Any(string.IsNullOrWhiteSpace))
            return "An outage lists at most 20 symptoms.";
        return null;
    }

    private static string? Clip(string? value)
        => value is null ? null : value.Length <= MaxTextLength ? value : value[..MaxTextLength];

    /// <summary>
    /// The networked profile admits only the path's own runner credential. The
    /// local profile has no runner credential and trusts its loopback callers.
    /// </summary>
    private static bool RunnerMatches(HttpContext context, string runnerId)
        => context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is not RunnerPrincipal principal
           || string.Equals(principal.RunnerId, runnerId, StringComparison.Ordinal);
}

public sealed record HostRecoveryResponse(
    IReadOnlyList<StudioOutageView> Outages,
    PreviousRunView PreviousRun,
    IReadOnlyList<HostServicesView> Hosts);

public sealed record StudioOutageView(StudioOutageRecord Outage, long? DurationSeconds);

/// <summary><see cref="Unclean"/> is true when the API process before this one died without a clean shutdown.</summary>
public sealed record PreviousRunView(string? Verdict, DateTime? PreviousStartedAt, bool Unclean);

public sealed record HostServicesView(
    string Host,
    DateTimeOffset ReportedAt,
    DateTimeOffset? BootedAt,
    int CheckedCount,
    IReadOnlyList<HostServiceState> NotRunning);
