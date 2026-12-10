using System.Text.Json;
using AgentStudio.CliHosting.RuntimeAssets;

namespace AgentStudio.Integration;

internal static class RuntimeCompatibilityEndpoints
{
    internal static void MapRuntimeCompatibilityEndpoints(this WebApplication app)
    {
        app.MapGet("/api/operator/runtime-compatibility/readers", ReadAsync);
    }

    private static async Task<IResult> ReadAsync(
        HttpContext context, StudioRuntimeReaders readers, RuntimeAssetPublication publication, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        IReadOnlyList<StudioRuntimeReaders.ObservedReader> observed;
        try
        {
            observed = await readers.ReadWithSourcesAsync(budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                detail: "Reading the runtime compatibility cohort timed out.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or HttpRequestException or JsonException or InvalidOperationException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: ex.Message);
        }

        var catalog = await publication.InspectCatalogAsync(observed.Select(reader => reader.Identity).ToArray(), ct);
        return Results.Ok(new
        {
            catalogReadable = catalog.Readable,
            readers = observed.Select((reader, index) => new
            {
                reader.Identity.Role,
                reader.Identity.Instance,
                reader.Identity.Release,
                reader.Identity.Revision,
                reader.Identity.Integrity,
                reader.Source,
                resolved = catalog.Resolved[index],
            }).ToArray(),
        });
    }
}
