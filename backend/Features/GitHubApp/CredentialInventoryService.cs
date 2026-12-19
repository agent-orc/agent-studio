using System.Net.Http.Json;
using AgentStudio.Host;
using AgentStudio.Secrets;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.RootKeys;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.GitHubApp;

/// <summary>Installation inventory joins host custody metadata with Studio-owned secrets and IAM.</summary>
public sealed class CredentialInventoryService(IServiceProvider services, IConfiguration configuration,
    IHttpClientFactory clients, CredentialLifecycleMonitor monitor, TimeProvider clock)
{
    public async Task<bool> ConfirmEscrowAsync(string id, string? fingerprint, CancellationToken ct)
    {
        if (id is not (RootKeyStatusDto.Secrets or RootKeyStatusDto.Attempts or RootKeyStatusDto.Backup) ||
            fingerprint is null || !RootKeyRotation.Matches(fingerprint, fingerprint)) return false;
        RootKeyStatusDto? attempt = null;
        if (id == RootKeyStatusDto.Attempts && TaskServerPlaneProxy.IsConfigured(configuration))
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            attempt = (await ReadTaskServerInventoryAsync(deadline.Token)).AttemptWrappingKey;
        }
        var active = InstallationRootKeyInventory.Read(services, configuration, attempt)
            .Select(item => item.RootKey!).Single(key => key.Id == id);
        if (active.Fingerprint is not { } current || !RootKeyRotation.Matches(fingerprint, current)) return false;
        InstallationRootKeyInventory.Metadata(configuration, id).Confirm(current, active.GenerationAt, clock.GetUtcNow());
        return true;
    }

    private async Task<CredentialInventoryDto> ReadTaskServerInventoryAsync(CancellationToken ct)
        => await clients.CreateClient(TaskServerPlaneProxy.ClientName).GetFromJsonAsync<CredentialInventoryDto>(
            "/api/v1/management/credential-inventory", ct)
            ?? throw new InvalidOperationException("Task Server returned no inventory.");

    public async Task<CredentialInventoryDto> ReadAsync(bool notify, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var security = services.GetRequiredService<AccessSecurityStore>();
        var secrets = services.GetRequiredService<ISecretProvider>();
        var backends = services.GetRequiredService<SecretBackendSettings>();
        CredentialInventoryDto inventory;
        var broker = services.GetRequiredService<GitHubAppBroker>();
        var appCoverage = new List<GitHubAppCoverageSnapshot>();
        var studioApp = await broker.StatusAsync(false, ct);
        appCoverage.Add(GitHubOperationReceiptStore.Coverage("Studio", studioApp));
        if (TaskServerPlaneProxy.IsConfigured(configuration))
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var client = clients.CreateClient(TaskServerPlaneProxy.ClientName);
            inventory = await ReadTaskServerInventoryAsync(deadline.Token);
            var app = await client.GetFromJsonAsync<GitHubAppStatus>("/api/v1/management/github-app", deadline.Token)
                ?? throw new InvalidOperationException("Task Server returned no App metadata.");
            appCoverage.Add(GitHubOperationReceiptStore.Coverage("Task Server", app));
            var appItems = LocalCredentialInventory.Project(new(app, [], new SecretListing([], []),
                security.ListRunners(), [], [], security.RunnerRenewalEnabled), now).Items;
            var supplemental = LocalCredentialInventory.Supplemental(await secrets.ListAsync(null, ct),
                security.ReadIamSnapshot(), backends.All(), now);
            inventory = inventory with { Items = [.. inventory.Items, .. appItems, .. supplemental] };
        }
        else
        {
            inventory = await LocalCredentialInventory.ReadAsync(broker,
                services.GetRequiredService<GitHubAppHostKeys>(), secrets, security,
                services.GetRequiredService<AgentStudio.Review.V1ReviewExecutorRegistry>(),
                services.GetRequiredService<AgentStudio.Clients.ClientIdentityStore>(), now, ct, studioApp);
            inventory = new(now, [.. inventory.Items,
                .. LocalCredentialInventory.Supplemental(new SecretListing([], []), security.ReadIamSnapshot(), backends.All(), now)]);
        }
        var items = inventory.Items.DistinctBy(item => item.Id).ToDictionary(item => item.Id, StringComparer.Ordinal);
        foreach (var backend in backends.All())
        {
            if (backend.CredentialReference is not { } reference ||
                !items.TryGetValue($"secret:{SecretReference.Parse(reference).Unpinned()}", out var source) ||
                !items.TryGetValue($"external-store:{backend.Scope}", out var target)) continue;
            items[target.Id] = target with
            {
                Holder = source.Holder, CreatedAt = source.CreatedAt, LastUseAt = source.LastUseAt,
                RotationBasisAt = source.RotationBasisAt, RotationIntervalDays = source.RotationIntervalDays,
            };
        }
        inventory = await monitor.CompleteAsync(inventory with { Items = items.Values.ToArray() }, notify, ct);
        inventory = inventory with
        {
            Items = [.. inventory.Items, .. InstallationRootKeyInventory.Read(services, configuration, inventory.AttemptWrappingKey)],
            AttemptWrappingKey = null,
        };
        if (notify) return inventory;
        var receipts = await services.GetRequiredService<GitHubOperationReceiptStore>().ReadAsync(ct);
        var operations = inventory.GitHubOperations ?? new GitHubOperationManifest([], [], [], null, []);
        return inventory with
        {
            GitHubOperations = operations with
            {
                Callers = GitHubCallerCatalogue.All,
                Receipts = receipts.OrderBy(value => value.Host, StringComparer.Ordinal)
                    .ThenBy(value => value.Slot, StringComparer.Ordinal).ToArray(),
                AppCoverage = appCoverage,
            },
        };
    }
}

public static class CredentialInventoryEndpoints
{
    public static void MapCredentialInventoryEndpoints(this WebApplication app)
    {
        if (SecurityProfiles.IsPublicDemo(app.Configuration)) return;
        app.MapGet("/api/v1/management/credential-inventory", async Task<IResult> (HttpContext context,
            CredentialInventoryService inventory, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try { return Results.Ok(await inventory.ReadAsync(false, ct)); }
            catch (Exception exception) when (exception is HttpRequestException or SecretBackendException
                or IOException or System.Text.Json.JsonException
                or SecretKeyUnavailableException or TaskCanceledException)
            {
                return Results.Json(new { error = "inventory-unavailable", message = "Credential metadata could not be read." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).RequireStudioRole(StudioRoles.Owner);
        app.MapPut("/api/v1/management/credential-inventory/root-keys/{id}/escrow", ConfirmRootKeyAsync)
            .RequireStudioRole(StudioRoles.Owner);
        app.MapPut("/api/v1/management/credential-inventory/github-receipt", RecordGitHubReceiptAsync)
            .RequireStudioRole(StudioRoles.Owner);
    }

    private static async Task<IResult> ConfirmRootKeyAsync(string id, RootKeyEscrowConfirmation confirmation,
        CredentialInventoryService inventory, CancellationToken ct)
    {
        try
        {
            if (await inventory.ConfirmEscrowAsync(id, confirmation.Fingerprint, ct)) return Results.NoContent();
            return Results.BadRequest(new { error = "root-key-fingerprint-mismatch", message = "Enter the fingerprint of an off-host copy of the active key." });
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
            or System.Text.Json.JsonException or TaskCanceledException or InvalidOperationException)
        {
            return Results.Json(new { error = "root-key-escrow-unavailable", message = "The key or confirmation record is unavailable." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> RecordGitHubReceiptAsync(
        GitHubCallerReceipt receipt, GitHubOperationReceiptStore store, CancellationToken ct)
    {
        if (await store.RecordAsync(receipt, ct)) return Results.NoContent();
        return Results.BadRequest(new { error = "invalid-github-receipt", message = "Expected a metadata-only GitHub operation receipt." });
    }
}

/// <summary>Hourly threshold check, including immediately after startup. Only metadata enters the feed.</summary>
public sealed class CredentialLifecycleHostedService(CredentialInventoryService inventory, IConfiguration configuration,
    TimeProvider clock, ILogger<CredentialLifecycleHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (SecurityProfiles.IsPublicDemo(configuration)) return;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), clock);
        do
        {
            try { await inventory.ReadAsync(true, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                logger.LogWarning("Credential lifecycle sweep failed ({FailureType}); retry on the next tick", exception.GetType().Name);
            }
        }
        while (await TickAsync(timer, stoppingToken));
    }

    private static async Task<bool> TickAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
    }
}
