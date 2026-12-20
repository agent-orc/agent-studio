using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace AgentStudio.TaskServer.Execution;

public sealed record FixtureJob(string Name, string Uid, string LeaseId, long Fence, string Binding,
    string? Condition = null, string? Reason = null, bool Deleting = false);
public sealed record FixturePod(string Name, string Uid, string JobUid, string Phase, string? Reason = null, int? ExitCode = null, bool Deleting = false);

public interface IKubernetesFixtureApi
{
    Task<IReadOnlyList<FixtureJob>> FindJobsAsync(string attemptId, CancellationToken ct);
    Task<string> CreateJobAsync(string manifest, CancellationToken ct);
    Task<IReadOnlyList<FixturePod>> FindPodsAsync(string attemptId, CancellationToken ct);
    Task<string> ReadLogsAsync(string podName, CancellationToken ct);
    Task DeleteJobAsync(FixtureJob job, CancellationToken ct);
}

public sealed class KubernetesApiUnavailableException(string message) : IOException(message);
public sealed class KubernetesJobRejectedException(string message) : Exception(message);

/// <summary>Uses only the DEV namespace REST resources granted to studio-job-runner.</summary>
public sealed class KubernetesFixtureApi(HttpClient client) : IKubernetesFixtureApi
{
    private const string Jobs = "apis/batch/v1/namespaces/" + KubernetesFixturePlan.Namespace + "/jobs";
    private const string Pods = "api/v1/namespaces/" + KubernetesFixturePlan.Namespace + "/pods";

    public async Task<IReadOnlyList<FixtureJob>> FindJobsAsync(string attemptId, CancellationToken ct)
    {
        var body = await SendAsync(HttpMethod.Get, Selected(Jobs, attemptId), null, ct);
        return Decode(body, root => root.GetProperty("items").EnumerateArray().Select(job =>
        {
            var meta = job.GetProperty("metadata");
            var annotations = Property(meta, "annotations");
            var condition = Elements(Property(Property(job, "status"), "conditions"))
                .FirstOrDefault(c => Value(c, "status") == "True" && Value(c, "type") is "Complete" or "Failed" or "FailureTarget");
            return new FixtureJob(Required(meta, "name"), Required(meta, "uid"), Value(annotations, "studio.agent/lease-id") ?? "",
                long.TryParse(Value(annotations, "studio.agent/fence"), CultureInfo.InvariantCulture, out var fence) ? fence : 0,
                Value(annotations, "studio.agent/binding") ?? "", Value(condition, "type"), Value(condition, "reason"), Value(meta, "deletionTimestamp") is not null);
        }).ToArray());
    }

    public async Task<string> CreateJobAsync(string manifest, CancellationToken ct)
    {
        var body = await SendAsync(HttpMethod.Post, Jobs + $"?timeout={KubernetesFixturePlan.CreateRequestSeconds}s", manifest, ct);
        return Decode(body, root => Required(Property(root, "metadata"), "uid"));
    }

    public async Task<IReadOnlyList<FixturePod>> FindPodsAsync(string attemptId, CancellationToken ct)
    {
        var body = await SendAsync(HttpMethod.Get, Selected(Pods, attemptId), null, ct);
        return Decode(body, root => root.GetProperty("items").EnumerateArray().Select(pod =>
        {
            var meta = pod.GetProperty("metadata");
            var owner = Elements(Property(meta, "ownerReferences")).FirstOrDefault(o => Value(o, "kind") == "Job" && Property(o, "controller").ValueKind == JsonValueKind.True);
            var status = Property(pod, "status");
            var container = Elements(Property(status, "containerStatuses")).FirstOrDefault(c => Value(c, "name") == "fixture");
            var state = Property(container, "state");
            var terminated = Property(state, "terminated");
            var reason = Value(status, "reason") ?? Value(terminated, "reason") ?? Value(Property(state, "waiting"), "reason");
            var exitCode = Property(terminated, "exitCode");
            return new FixturePod(Required(meta, "name"), Required(meta, "uid"), Value(owner, "uid") ?? "",
                Value(status, "phase") ?? "Pending", reason, exitCode.ValueKind == JsonValueKind.Number ? exitCode.GetInt32() : null, Value(meta, "deletionTimestamp") is not null);
        }).ToArray());
    }

    public Task<string> ReadLogsAsync(string podName, CancellationToken ct)
        => SendAsync(HttpMethod.Get, $"{Pods}/{Uri.EscapeDataString(podName)}/log?container=fixture&limitBytes=4096", null, ct);

    public Task DeleteJobAsync(FixtureJob job, CancellationToken ct)
        => SendAsync(HttpMethod.Delete, $"{Jobs}/{Uri.EscapeDataString(job.Name)}", JsonSerializer.Serialize(new
        {
            apiVersion = "v1", kind = "DeleteOptions", propagationPolicy = "Foreground", preconditions = new { uid = job.Uid },
        }), ct);

    private async Task<string> SendAsync(HttpMethod method, string path, string? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        try
        {
            using var response = await client.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return await response.Content.ReadAsStringAsync(ct);
            if (method == HttpMethod.Delete && response.StatusCode == HttpStatusCode.NotFound) return "";
            if (method == HttpMethod.Post && response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity
                or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                throw new KubernetesJobRejectedException($"Job admission refused ({(int)response.StatusCode}).");
            // Conflict can be a previously accepted create. Never interpret it as a new launch.
            throw new KubernetesApiUnavailableException($"Kubernetes API returned {(int)response.StatusCode}.");
        }
        catch (HttpRequestException ex) { throw new KubernetesApiUnavailableException($"Kubernetes API unavailable: {ex.HttpRequestError}."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new KubernetesApiUnavailableException("Kubernetes API deadline exceeded."); }
    }

    private static T Decode<T>(string body, Func<JsonElement, T> decode)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return decode(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new KubernetesApiUnavailableException("Kubernetes API returned an invalid response.");
        }
    }

    private static string Required(JsonElement element, string name) => Value(element, name) is { Length: > 0 } value
        ? value : throw new JsonException($"Missing Kubernetes metadata {name}.");

    private static string Selected(string path, string attemptId) => path + "?labelSelector=" + Uri.EscapeDataString(KubernetesFixturePlan.AttemptLabel + "=" + attemptId);
    private static JsonElement Property(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    private static string? Value(JsonElement element, string name) => Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static IEnumerable<JsonElement> Elements(JsonElement element) => element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];
}
