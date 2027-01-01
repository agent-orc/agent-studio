using System.Net.Http.Headers;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer.Execution;

/// <summary>Explicit operator entry point. The normal Task Server host never starts a fixture controller.</summary>
internal static class KubernetesFixtureCommand
{
    private const string Usage = "Usage: task-server kubernetes-fixture <state-dir> <attempt-id> <image@sha256:digest> <https-api-url> <token-file> <callback-url> <listen-url> [--cancel]";

    public static async Task<int> RunAsync(string[] args)
    {
        if (args is ["--help"]) { Console.WriteLine(Usage); return 0; }
        if (args.Length != 7 && (args.Length != 8 || args[7] != "--cancel"))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        var key = new AttemptExecutionKey(args[1], "dev-fixture-lease", 1);
        var choice = new AttemptExecutionChoice(AttemptExecutorKinds.KubernetesJob, "dev-kubernetes-fixture",
            KubernetesFixturePlan.RuntimeClass, true, "operator DEV fixture", DateTime.UtcNow, args[2]);
        var request = new AttemptExecutionRequest(AttemptExecutionRoles.Verification, key, choice);
        var work = new KubernetesFixtureWork(args[5]);
        try
        {
            KubernetesFixturePlan.Validate(request, work);
            if (!Uri.TryCreate(args[3].TrimEnd('/') + "/", UriKind.Absolute, out var apiUri) || apiUri.Scheme != "https"
                || apiUri.AbsolutePath != "/" || apiUri.UserInfo.Length != 0 || apiUri.Query.Length != 0 || apiUri.Fragment.Length != 0)
                throw new ArgumentException("The Kubernetes API URL must be an HTTPS origin.");
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { BaseAddress = apiUri, Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await File.ReadAllTextAsync(args[4], ct)).Trim());
            await using var executor = new KubernetesJobExecutor(new KubernetesFixtureApi(client), args[0]);
            if (args.Length == 8)
            {
                var cancelled = await executor.CancelAsync(key, "operator stop", ct);
                if (cancelled.State == AttemptExecutionState.Collected)
                {
                    Console.Error.WriteLine("fixture incomplete: the collected result needs acknowledgement. Repeat the command without --cancel.");
                    return 2;
                }
                Console.WriteLine($"fixture state={cancelled.State} job={KubernetesFixturePlan.JobName(key)}");
                return 0;
            }

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls(args[6]);
            builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 128);
            await using var app = builder.Build();
            app.MapPost("/start", async (HttpRequest incoming, CancellationToken cancellation) =>
            {
                if (!AuthenticationHeaderValue.TryParse(incoming.Headers.Authorization, out var header)
                    || header.Scheme != "Bearer" || header.Parameter is null) return Results.StatusCode(403);
                using var reader = new StreamReader(incoming.Body);
                var uid = await reader.ReadToEndAsync(cancellation);
                try
                {
                    return await executor.GrantStartAsync(key, header.Parameter, uid, cancellation)
                        ? Results.Ok() : Results.StatusCode(403);
                }
                catch (AttemptExecutionException) { return Results.StatusCode(409); }
            });
            await app.StartAsync(ct);
            try
            {
                await executor.SubmitAsync(request, work, ct);
                var status = await executor.WaitAsync(key, ct);
                if (status.State is AttemptExecutionState.Lost or AttemptExecutionState.Cancelled)
                {
                    await executor.CancelAsync(key, status.Reason ?? "fixture ended", ct);
                    Console.WriteLine($"fixture state={status.State} reason={status.Reason}");
                    return 1;
                }
                var result = await executor.CollectResultAsync(key, ct) ?? throw new InvalidOperationException("Fixture result missing.");
                await executor.AcknowledgeAsync(key, result.Digest, ct);
                Console.WriteLine(result.Payload.TrimEnd());
                Console.WriteLine($"fixture state=Acknowledged job={KubernetesFixturePlan.JobName(key)} digest={result.Digest} cleanup=verified");
                return 0;
            }
            finally { await app.StopAsync(CancellationToken.None); }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or OperationCanceledException
            or AttemptExecutionException or InvalidOperationException)
        {
            Console.Error.WriteLine($"fixture incomplete: {ex.Message}. Retain the ledger and repeat the same command to reconcile.");
            return 2;
        }
    }
}
