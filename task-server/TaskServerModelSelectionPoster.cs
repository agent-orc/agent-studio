using System.Net;
using System.Net.Http.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Options;

namespace AgentStudio.TaskServer;

/// <summary>Posts Task Server selection receipts to the monolith after a committed transition.</summary>
public sealed class TaskServerModelSelectionPoster(
    TaskServerModelRoutingClient client, IOptions<TaskServerOptions> options, ILogger<TaskServerModelSelectionPoster> logger)
{
    public Task PostAsync(object entry, CancellationToken ct)
        => PostAsync("/api/model-selection/events", entry, ct);

    internal Task<bool> PostExecutionAsync(ModelRouteExecutionReport report, CancellationToken ct)
        => PostAsync(ModelRouteAuthorityPaths.Executions, report, ct);

    private async Task<bool> PostAsync(string path, object entry, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.Value.QuotaAdmissionBaseUrl)) return false;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var response = await client.SendAsync(nameof(TaskServerModelSelectionPoster), HttpMethod.Post,
                    path, () => JsonContent.Create(entry), ct);
                if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    logger.LogWarning("Studio rejected a model selection execution assignment");
                    return true;
                }
                response.EnsureSuccessStatusCode();
                return true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is (HttpRequestException
                or OperationCanceledException or InvalidOperationException or UriFormatException
                or IOException or UnauthorizedAccessException))
            {
                if (attempt == 2) logger.LogWarning("model_selection_ingestion_failed after bounded retry ({ErrorType})",
                    ex.GetType().Name);
                else await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)), ct);
            }
        }
        return false;
    }

    public static string NewId() => ModelSelectionEventId.New();
}
