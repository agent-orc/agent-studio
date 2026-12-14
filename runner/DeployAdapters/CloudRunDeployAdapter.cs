using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner.DeployAdapters;

/// <summary>Uses the file-backed external_account exchange and service account impersonation from the Cloud Run adapter.</summary>
internal sealed class CloudRunDeployAdapter(DeployTargetTransport transport, TimeProvider clock)
{
    private const string ApiRoot = "https://run.googleapis.com/v2/";

    internal async Task DeployAsync(FederatedDeployTarget target, string subject, string image, CancellationToken ct)
    {
        var bearer = await ExchangeAsync(target, subject, ct);
        var service = $"projects/{target.CloudProject}/locations/{target.Region}/services/{target.CloudService}";
        var serviceUrl = ApiRoot + service;
        using var read = DeployTargetTransport.Bearer(HttpMethod.Get, serviceUrl, bearer);
        using var serviceResponse = await transport.JsonAsync(read, ct);
        var root = serviceResponse.RootElement;
        var containers = JsonNode.Parse(DeployTargetTransport.Field(
            DeployTargetTransport.Field(root, "template"), "containers") is { ValueKind: JsonValueKind.Array } array
            ? array.GetRawText() : "null") as JsonArray;
        if (containers is null) throw new FederationFailure("federation-response-invalid");
        var matches = containers.OfType<JsonObject>()
            .Where(container => target.Container is null || (string?)container["name"] == target.Container).Take(2).ToArray();
        if (matches is not [var selected])
            throw new FederationFailure("federation-target-invalid");
        selected["image"] = image;

        // The etag fences the read-modify-write of the container list.
        using var update = DeployTargetTransport.Bearer(HttpMethod.Patch, serviceUrl + "?updateMask=template.containers", bearer);
        update.Content = JsonContent.Create(new
        {
            name = service,
            etag = DeployTargetTransport.RequireString(root, "etag"),
            template = new { containers }
        });
        using var operation = await transport.JsonAsync(update, ct);
        await WaitForRolloutAsync(operation.RootElement, bearer, ct);
    }

    private async Task<string> ExchangeAsync(FederatedDeployTarget target, string subject, CancellationToken ct)
    {
        // The old external_account configuration used this same assertion type,
        // credential source, STS audience and impersonation endpoint.
        using var exchange = WorkloadFederationRequests.Google(target.ProviderResource!, subject);
        using var externalAccount = await transport.JsonAsync(exchange, ct, exchange: true);
        var exchanged = DeployTargetTransport.OAuthToken(externalAccount);
        using var impersonate = DeployTargetTransport.Bearer(HttpMethod.Post,
            "https://iamcredentials.googleapis.com/v1/projects/-/serviceAccounts/"
                + Uri.EscapeDataString(target.CloudServiceAccount!) + ":generateAccessToken", exchanged);
        impersonate.Content = JsonContent.Create(new { scope = new[] { WorkloadFederationRequests.GoogleCloudScope },
            lifetime = "3600s" });
        using var serviceAccount = await transport.JsonAsync(impersonate, ct, exchange: true);
        DeployTargetTransport.RequireExpiration(DeployTargetTransport.ReadString(serviceAccount.RootElement, "expireTime"), clock);
        return DeployTargetTransport.RequireString(serviceAccount.RootElement, "accessToken");
    }

    private async Task WaitForRolloutAsync(JsonElement initial, string bearer, CancellationToken ct)
    {
        if (Done(initial)) return;
        var name = DeployTargetTransport.RequireString(initial, "name");
        if (!Regex.IsMatch(name, @"\Aprojects/[a-zA-Z0-9-]+/locations/[a-z0-9-]+/operations/[a-zA-Z0-9_-]+\z"))
            throw new FederationFailure("federation-response-invalid");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10), clock);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ct);
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), clock, limit.Token);
                using var read = DeployTargetTransport.Bearer(HttpMethod.Get, ApiRoot + name, bearer);
                using var operation = await transport.JsonAsync(read, limit.Token);
                if (Done(operation.RootElement)) return;
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new FederationFailure("federation-target-timeout");
        }
    }

    private static bool Done(JsonElement operation)
    {
        if (DeployTargetTransport.Field(operation, "done").ValueKind != JsonValueKind.True)
            return false;
        if (DeployTargetTransport.Field(operation, "error").ValueKind != JsonValueKind.Undefined)
            throw new FederationFailure("federation-rollout-failed");
        return true;
    }
}
