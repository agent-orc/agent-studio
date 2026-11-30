using System.Net;
using System.Net.Http.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Options;

namespace AgentStudio.TaskServer;

internal enum ModelSelectionPublishResult { Delivered, Rejected, Unavailable }

/// <summary>Posts Task Server selection receipts to the monolith after a committed transition.</summary>
public sealed class TaskServerModelSelectionPoster(
    TaskServerModelRoutingClient client, IOptions<TaskServerOptions> options, ILogger<TaskServerModelSelectionPoster> logger)
{
    public Task PostAsync(object entry, CancellationToken ct)
        => PostAsync("/api/model-selection/events", entry, ct);

    internal Task<ModelSelectionPublishResult> PostExecutionAsync(ModelRouteExecutionReport report, CancellationToken ct)
        => PostAsync(ModelRouteAuthorityPaths.Executions, report, ct);

    private async Task<ModelSelectionPublishResult> PostAsync(string path, object entry, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.Value.QuotaAdmissionBaseUrl)) return ModelSelectionPublishResult.Unavailable;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var response = await client.SendAsync(nameof(TaskServerModelSelectionPoster), HttpMethod.Post,
                    path, () => JsonContent.Create(entry), ct);
                if (path == ModelRouteAuthorityPaths.Executions && response.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    logger.LogWarning("Studio rejected a model selection execution assignment. The receipt will be retried.");
                    return ModelSelectionPublishResult.Rejected;
                }
                response.EnsureSuccessStatusCode();
                return ModelSelectionPublishResult.Delivered;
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
        return ModelSelectionPublishResult.Unavailable;
    }

    public static string NewId() => ModelSelectionEventId.New();
}
