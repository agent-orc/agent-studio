using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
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
        if (local is not null)
        {
            var response = await SendWithCredentialAsync(local);
            if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized))
                return response;
            response.Dispose();
        }

        var managed = ModelRouteAuthorityCredential.Managed(options.Value.ResolveDataDirectory(), provision: true)!;
        return await SendWithCredentialAsync(managed);

        async Task<HttpResponseMessage> SendWithCredentialAsync(string credential)
        {
            using var message = new HttpRequestMessage(method, baseUrl + path) { Content = content?.Invoke() };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            return await client.SendAsync(message, ct);
        }
    }

    internal static void MapServiceVerification(IEndpointRouteBuilder app)
    {
        app.MapPost(ModelRouteAuthorityPaths.VerifyService, (HttpContext context, ModelRouteServiceProof proof,
            TaskServerBootstrapOptions bootstrap, IOptions<TaskServerOptions> options) =>
        {
            if (bootstrap.RequiresAuthentication && context.TaskServerPrincipal()?.Kind != TaskServerPrincipalKinds.Studio)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (proof.Digest is not { Length: 64 }
                || ModelRouteAuthorityCredential.Managed(options.Value.ResolveDataDirectory(), provision: false) is not { } key
                || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(proof.Digest),
                    Encoding.UTF8.GetBytes(ModelRouteAuthorityCredential.Digest(key))))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.NoContent();
        }).RequireTaskServerScope(TaskServerScopes.Management);
    }
}
