using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace AgentStudio.Tokens;

public sealed class ModelInvocationPublisher(
    IConfiguration configuration, IHttpClientFactory clients,
    ProjectRegistry projects, WorkspaceRegistry workspaces, ILogger<ModelInvocationPublisher> logger,
    string? stateRoot = null, TimeProvider? timeProvider = null) : BackgroundService
{
    private static readonly AsyncLocal<ModelInvocationContext?> Context = new();
    private readonly ModelInvocationOutbox outbox = new(stateRoot ?? LocalStateRoot.Resolve(), "studio",
        message => logger.LogWarning("{ModelCallDiagnostic}", message));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly Lazy<IDataProtector> grants = CreateGrants(stateRoot ?? LocalStateRoot.Resolve());

    private static Lazy<IDataProtector> CreateGrants(string root) => new(() =>
    {
        var directory = Path.Combine(root, "model-call-grants");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return DataProtectionProvider.Create(new DirectoryInfo(directory))
            .CreateProtector("AgentStudio.ModelInvocationGrant.v1");
    }, LazyThreadSafetyMode.PublicationOnly);

    internal static ModelInvocationContext? Current => Context.Value;
    internal static IDisposable Attribute(ModelInvocationContext context)
    {
        var scope = new AttributionScope(Context.Value);
        Context.Value = context;
        return scope;
    }

    private sealed class AttributionScope(ModelInvocationContext? previous) : IDisposable
    {
        public void Dispose() => Context.Value = previous;
    }

    internal ModelInvocationCapture? Start(CliOneShotRequest request, string prompt, string cli)
    {
        var context = Current ?? new("local-one-shot", null, request.Project, request.JobId,
            Guid.NewGuid().ToString("N"), ManifestId: request.TemplateRef);
        return Start(cli, request.Model, request.ThinkingLevel, context, prompt, "turn", request.InlineImages);
    }

    internal ModelInvocationCapture? Start(string cli, string? model, string? thinking, ModelInvocationContext context,
        string prompt, string granularity, IReadOnlyList<CliOneShotImage>? images = null)
    {
        var invocation = CreateLocal(cli, model, thinking, context, prompt, images);
        return invocation is null ? null : OpenCapture(outbox, invocation, granularity);
    }

    internal ModelInvocationDelivery? CreateLocal(string cli, string? model, string? thinking,
        ModelInvocationContext context, string prompt, IReadOnlyList<CliOneShotImage>? images = null)
        => Create("studio", Environment.MachineName, cli, model, thinking, context, prompt, images);

    internal static ModelInvocationCapture OpenCapture(ModelInvocationOutbox storage, ModelInvocationDelivery invocation,
        string granularity)
        => new(invocation.Cli, (usage, ready) =>
            storage.Save(invocation.Id, usage, ready, item => invocation with { Usage = item }), granularity);

    internal static ModelInvocationCapture OpenWorkerCapture(ModelInvocationDelivery invocation, Action<string> log)
        => OpenCapture(new(LocalStateRoot.Resolve(), "studio", log), invocation, invocation.Cli == "codex" ? "turn" : "session");

    internal string? Grant(string runner, string host, string cli, string? model, string? thinking,
        ModelInvocationContext context, string prompt, bool assembledOnly = false, IReadOnlyList<CliOneShotImage>? images = null)
    {
        var invocation = Create(runner, host, cli, model, thinking, context, prompt, images, assembledOnly);
        if (invocation is null) return null;
        try { return grants.Value.Protect(JsonSerializer.Serialize(invocation)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            logger.LogWarning("Model-call claim capture unavailable ({Fault}).", ex.GetType().Name);
            return null;
        }
    }

    private ModelInvocationDelivery? Create(string runner, string host, string cli, string? model,
        string? thinking, ModelInvocationContext context, string prompt, IReadOnlyList<CliOneShotImage>? images = null,
        bool assembledOnly = false)
    {
        if (TaskServerPlaneProxy.ModelCallLedgerClient(configuration) is null) return null;
        context = Canonicalize(context);
        string? hash = null;
        try
        {
            var key = outbox.WorkspaceKey(context.Workspace ?? context.Project ?? "");
            var digest = HMACSHA256.HashData(key, JsonSerializer.SerializeToUtf8Bytes(new { prompt, images }));
            hash = (assembledOnly ? "assembly-hmac-v1:" : "launch-hmac-v1:") + Convert.ToHexStringLower(digest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            logger.LogWarning("Model-call prompt reference unavailable ({Fault}).", ex.GetType().Name);
        }
        return new(Guid.NewGuid().ToString("N"), Safe(runner) ?? Opaque(runner)!,
            Safe(host) ?? Opaque(host)!, cli, Safe(model), Safe(thinking), hash, context,
            new(clock.GetUtcNow().ToUnixTimeMilliseconds(), "interrupted", false, null, []));
    }

    internal ModelInvocationContext Canonicalize(ModelInvocationContext context)
    {
        var project = context.Project is { } projectId ? projects.FindByIdOrDisplayName(projectId) : null;
        var workspace = project?.WorkspaceId ?? context.Workspace;
        if (workspace is null && workspaces.List() is { Count: 1 } scopes) workspace = scopes[0].Id;
        return context with
        {
            Project = project?.Id ?? Safe(context.Project),
            Workspace = Safe(workspace),
            Task = Safe(context.Task),
            Actor = context.Actor?.StartsWith("actor-v1:", StringComparison.Ordinal) == true
                ? Safe(context.Actor) : context.Actor is null ? null : "actor-v1:" + Opaque(context.Actor),
            Correlation = Safe(context.Correlation) ?? Opaque(context.Correlation)!,
            ManifestId = Safe(context.ManifestId),
            ManifestRevision = Safe(context.ManifestRevision),
            TeamMember = Safe(context.TeamMember),
            SelectionId = Safe(context.SelectionId),
            DecisionId = Safe(context.DecisionId),
            Decider = Safe(context.Decider),
        };
    }

    private static string? Safe(string? value) => value is { Length: > 0 and <= 160 } &&
        value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or ':' or '-' or '_') ? value : null;

    private static string? Opaque(string? value) => string.IsNullOrEmpty(value) ? null
        : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal async Task<IResult> DeliverClaimAsync(RunnerPrincipal principal, ClaimedModelInvocation claim, CancellationToken ct)
    {
        if (claim.Usage is null || claim.Grant is not { Length: > 0 and <= 8192 }) return Results.BadRequest();
        ModelInvocationDelivery? invocation;
        try { invocation = JsonSerializer.Deserialize<ModelInvocationDelivery>(grants.Value.Unprotect(claim.Grant)); }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return Results.StatusCode(403);
        }
        if (invocation is null || invocation.Runner != (Safe(principal.RunnerId) ?? Opaque(principal.RunnerId))) return Results.StatusCode(403);
        var issued = invocation.Usage.FinishedAtMs;
        if (claim.Usage.FinishedAtMs < issued - 120_000 ||
            claim.Usage.FinishedAtMs > issued + (long)TimeSpan.FromHours(2).TotalMilliseconds ||
            issued < clock.GetUtcNow().AddDays(-180).ToUnixTimeMilliseconds())
            return Results.BadRequest();

        try { return Results.Ok(await SendAsync(invocation with { Usage = claim.Usage }, ct)); }
        catch (ModelInvocationDeliveryRejected ex)
        {
            return Results.StatusCode(ex.Status);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException)
        {
            logger.LogWarning("Model-call relay unavailable ({Fault}).", ex.GetType().Name);
            return Results.StatusCode(503);
        }
    }

    private async Task<OneShotLedgerAck> SendAsync(ModelInvocationDelivery invocation, CancellationToken ct)
    {
        var name = TaskServerPlaneProxy.ModelCallLedgerClient(configuration)
            ?? throw new InvalidDataException("Model-call Task Server is unavailable.");
        using var client = clients.CreateClient(name);
        using var response = await client.PostAsJsonAsync("/api/v1/model-calls/invocations", invocation, ct);
        if ((int)response.StatusCode is >= 400 and < 500)
            throw new ModelInvocationDeliveryRejected((int)response.StatusCode);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<OneShotLedgerAck>(ct)
            ?? throw new InvalidDataException("Missing model-call acknowledgement.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (TaskServerPlaneProxy.ModelCallLedgerClient(configuration) is null) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try { await outbox.FlushAsync<ModelInvocationDelivery>(SendAsync, stoppingToken); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested && ex is
                (IOException or UnauthorizedAccessException or SqliteException or HttpRequestException or
                 OperationCanceledException or JsonException))
            {
                logger.LogWarning("Model-call delivery will retry ({Fault}).", ex.GetType().Name);
            }
        } while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken));
    }
}
