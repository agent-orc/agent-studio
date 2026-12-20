using System.Net;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Execution;

namespace AgentRunner.Tests.Execution;

/// <summary>Stateful fake HTTP API. The adapter uses the production REST transport and the rendered Job.</summary>
internal sealed class FakeKubernetesFixtureApi : HttpMessageHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal sealed record Job(string AttemptId, string Name, string Uid, string Token, Dictionary<string, string> Annotations)
    {
        public string? Condition { get; set; }
        public string? Reason { get; set; }
        public List<FixturePod> Pods { get; } = [];
    }

    public List<Job> Jobs { get; } = [];
    public List<string> Calls { get; } = [];
    public int Creates { get; private set; }
    public bool Outage { get; set; }
    public bool LoseCreateReply { get; set; }
    public bool DropCreateBeforeCommit { get; set; }
    public bool MalformedInventory { get; set; }
    public bool RejectCreate { get; set; }
    public bool Pending { get; set; }
    public bool LoseDeleteReply { get; set; }
    public Action<Job>? OnDelete { get; set; }
    public Action? OnCreate { get; set; }
    public string? LogOverride { get; set; }
    public string? LastManifest { get; private set; }

    public HttpClient Client() => new(this, disposeHandler: false) { BaseAddress = new Uri("https://cluster.invalid/") };
    public Job For(AttemptExecutionKey key) => Jobs.Single(j => j.Name == KubernetesFixturePlan.JobName(key));

    public void Complete(AttemptExecutionKey key)
    {
        var job = For(key);
        job.Condition = "Complete";
        job.Pods[0] = job.Pods[0] with { Phase = "Succeeded", ExitCode = 0 };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = Uri.UnescapeDataString(request.RequestUri.Query);
        Calls.Add(request.Method + " " + path + query);
        if (Outage) throw new HttpRequestException("fake API offline");
        if (request.Method == HttpMethod.Post && path.EndsWith("/jobs", StringComparison.Ordinal))
        {
            Creates++;
            OnCreate?.Invoke();
            if (RejectCreate) return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
            if (DropCreateBeforeCommit) { DropCreateBeforeCommit = false; throw new HttpRequestException("create request lost"); }
            LastManifest = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var manifest = JsonDocument.Parse(LastManifest);
            var meta = manifest.RootElement.GetProperty("metadata");
            var name = meta.GetProperty("name").GetString()!;
            if (Jobs.Any(job => job.Name == name)) return new HttpResponseMessage(HttpStatusCode.Conflict);
            var uid = Guid.NewGuid().ToString();
            var annotations = meta.GetProperty("annotations").Deserialize<Dictionary<string, string>>()!;
            var env = manifest.RootElement.GetProperty("spec").GetProperty("template").GetProperty("spec")
                .GetProperty("containers")[0].GetProperty("env");
            var token = env.EnumerateArray().Single(e => e.GetProperty("name").GetString() == "GRANT_TOKEN").GetProperty("value").GetString()!;
            var job = new Job(meta.GetProperty("labels").GetProperty(KubernetesFixturePlan.AttemptLabel).GetString()!, name, uid, token, annotations);
            Jobs.Add(job);
            job.Pods.Add(new(name + "-pod", Guid.NewGuid().ToString(), uid, Pending ? "Pending" : "Running"));
            if (LoseCreateReply) { LoseCreateReply = false; throw new HttpRequestException("create reply lost"); }
            return Response(RenderJob(job));
        }
        if (request.Method == HttpMethod.Delete)
        {
            var job = Jobs.SingleOrDefault(j => path.EndsWith("/" + j.Name, StringComparison.Ordinal));
            if (job is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
            using var deletion = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (deletion.RootElement.GetProperty("propagationPolicy").GetString() != "Foreground"
                || deletion.RootElement.GetProperty("preconditions").GetProperty("uid").GetString() != job.Uid)
                throw new InvalidOperationException("Delete must fence the UID and use foreground propagation.");
            OnDelete?.Invoke(job);
            Jobs.Remove(job);
            if (LoseDeleteReply) { LoseDeleteReply = false; throw new HttpRequestException("delete reply lost"); }
            return Response(new { });
        }
        if (path.EndsWith("/log", StringComparison.Ordinal))
        {
            var pod = Jobs.SelectMany(j => j.Pods).Single(p => path.EndsWith("/" + p.Name + "/log", StringComparison.Ordinal));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(LogOverride ?? KubernetesFixturePlan.ResultPrefix + pod.Uid + "\n") };
        }
        var selected = Jobs.Where(j => query == "?labelSelector=" + KubernetesFixturePlan.AttemptLabel + "=" + j.AttemptId);
        if (path.EndsWith("/jobs", StringComparison.Ordinal))
            return MalformedInventory ? Response(new { error = "invalid inventory" }) : Response(new { items = selected.Select(RenderJob) });
        if (path.EndsWith("/pods", StringComparison.Ordinal)) return Response(new { items = selected.SelectMany(j => j.Pods).Select(RenderPod) });
        throw new InvalidOperationException("Unexpected API operation " + path);
    }

    private static object RenderJob(Job job) => new
    {
        metadata = new { name = job.Name, uid = job.Uid, annotations = job.Annotations },
        status = new { conditions = job.Condition is null ? [] : new[] { new { type = job.Condition, status = "True", reason = job.Reason } } },
    };

    private static object RenderPod(FixturePod pod) => new
    {
        metadata = new { name = pod.Name, uid = pod.Uid, ownerReferences = new[] { new { kind = "Job", uid = pod.JobUid, controller = true } } },
        status = new
        {
            phase = pod.Phase, reason = pod.Reason,
            containerStatuses = new[] { new { name = "fixture", state = new { terminated = new { exitCode = pod.ExitCode } } } },
        },
    };

    private static HttpResponseMessage Response(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body, Json)),
    };
}
