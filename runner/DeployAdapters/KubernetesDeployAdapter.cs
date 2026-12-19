using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner.DeployAdapters;

/// <summary>Updates the immutable image on an existing Deployment, retaining its provisioned pod settings.</summary>
internal sealed class KubernetesDeployAdapter(DeployTargetTransport transport)
{
    internal async Task DeployAsync(FederatedDeployTarget target, string bearer, string image, CancellationToken ct)
    {
        var url = target.ClusterUrl!.TrimEnd('/') + $"/apis/apps/v1/namespaces/{target.Namespace}/deployments/{target.Deployment}";
        using var read = DeployTargetTransport.Bearer(HttpMethod.Get, url, bearer);
        using var deployment = await transport.JsonAsync(read, ct);
        var template = DeployTargetTransport.Field(DeployTargetTransport.Field(deployment.RootElement, "spec"), "template");
        var containers = DeployTargetTransport.Field(DeployTargetTransport.Field(template, "spec"), "containers");
        if (containers.ValueKind != JsonValueKind.Array)
            throw new FederationFailure("federation-response-invalid");
        var matches = containers.EnumerateArray().Select((container, index) => (container, index))
            .Where(item => DeployTargetTransport.ReadString(item.container, "name") == target.Container).Take(2).ToArray();
        if (matches is not [var match])
            throw new FederationFailure("federation-target-invalid");

        // Refuse to update the wrong container if another writer reorders the array.
        var path = $"/spec/template/spec/containers/{match.index}";
        var patch = new[]
        {
            new { op = "test", path = path + "/name", value = target.Container! },
            new { op = "replace", path = path + "/image", value = image }
        };
        using var update = DeployTargetTransport.Bearer(HttpMethod.Patch, url, bearer);
        update.Content = JsonContent.Create(patch, mediaType: new MediaTypeHeaderValue("application/json-patch+json"));
        using var response = await transport.SendAsync(update, ct);
    }
}
