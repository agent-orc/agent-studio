using System.Net;
using System.Net.Http.Headers;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Options;

namespace AgentStudio.TaskServer;

public sealed class TaskServerModelRoutingClient(IHttpClientFactory clients, IOptions<TaskServerOptions> options,
    TaskServerBootstrapOptions? bootstrap = null)
{
    internal async Task<HttpResponseMessage> SendAsync(string clientName, HttpMethod method, string path,
        Func<HttpContent>? content, CancellationToken ct)
    {
        var baseUrl = options.Value.QuotaAdmissionBaseUrl!.Trim().TrimEnd('/');
        var origin = new Uri(baseUrl);
        using var client = clients.CreateClient(clientName);
        var quota = ModelRouteAuthorityCredential.Derive(options.Value.QuotaAdmissionBearerToken);
        var studio = ModelRouteAuthorityCredential.Derive(bootstrap?.StudioAuthenticationToken);
        foreach (var credential in new[] { quota, studio }.OfType<string>().Distinct(StringComparer.Ordinal))
        {
            var response = await SendWithCredentialAsync(credential);
            if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized))
                return response;
            response.Dispose();
        }

        var local = ModelRouteAuthorityCredential.Local(origin, provision: true);
        return local is null ? new HttpResponseMessage(HttpStatusCode.Forbidden) : await SendWithCredentialAsync(local);

        async Task<HttpResponseMessage> SendWithCredentialAsync(string credential)
        {
            using var message = new HttpRequestMessage(method, baseUrl + path) { Content = content?.Invoke() };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            return await client.SendAsync(message, ct);
        }
    }
}
