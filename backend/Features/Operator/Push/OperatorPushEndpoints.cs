using AgentStudio.Secrets;
using AgentStudio.Security;

namespace AgentStudio.Operator;

/// <summary>Marks a write that changes only the caller's own phone registration, so a viewer may send it.</summary>
internal sealed class OwnPhoneRoute
{
    internal static readonly OwnPhoneRoute Instance = new();
    private OwnPhoneRoute() { }
}

/// <summary>
/// AGT-5446: a signed-in person registers the own phones for push messages. The routes answer 404 while
/// <c>Push:Enabled</c> is off and in the public demo.
/// </summary>
internal static class OperatorPushEndpoints
{
    private const string Prefix = "/api/operator/push";

    internal static bool Owns(string path)
        => path.Equals(Prefix, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(Prefix + "/", StringComparison.OrdinalIgnoreCase);

    internal static void MapOperatorPushEndpoints(this WebApplication app)
    {
        var group = app.MapGroup(Prefix)
            .RequirePermission(IamPermissions.ProjectRead)
            .WithMetadata(StandaloneDecisionDeskReadRoute.Instance, OwnPhoneRoute.Instance)
            .AddEndpointFilter(async (invocation, next) =>
            {
                var context = invocation.HttpContext;
                if (!OperatorPushOptions.IsEnabled(context.RequestServices.GetRequiredService<IConfiguration>()))
                    return Refuse(StatusCodes.Status404NotFound, "push-disabled", "Push messages are switched off.");
                context.Response.Headers.CacheControl = "no-store";
                try
                {
                    return await next(invocation);
                }
                catch (PushRefusedException refused)
                {
                    if (refused.RetryAfter is { } wait)
                        context.Response.Headers.RetryAfter = Math.Ceiling(wait.TotalSeconds)
                            .ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return Refuse(refused.Status, refused.Code, refused.Message);
                }
            });

        group.MapGet("", async (HttpContext context, AccessSecurityStore security, OperatorPushService push,
            OperatorPushDevices phones, VapidKeyStore keys, CancellationToken ct) =>
        {
            var person = Person(context, security, push);
            string publicKey;
            try
            {
                publicKey = (await keys.GetOrCreateAsync(person.User.Id, ct)).PublicKey;
            }
            catch (Exception exception) when (exception is SecretKeyUnavailableException or SecretBackendException)
            {
                throw new PushRefusedException(StatusCodes.Status503ServiceUnavailable, "push-key-unavailable",
                    "The secret store cannot keep the push key now.");
            }
            return Results.Ok(new
            {
                publicKey,
                devices = phones.List(person).Select(device => PushDeviceResponse.Of(device, person.Session.Id)).ToArray(),
            });
        });

        group.MapPut("/devices/current", (PushDeviceRequest request, HttpContext context, AccessSecurityStore security,
            OperatorPushService push, OperatorPushDevices phones) =>
        {
            var person = Person(context, security, push);
            return Results.Ok(PushDeviceResponse.Of(phones.Save(person, request), person.Session.Id));
        });

        group.MapDelete("/devices/{id}", (string id, HttpContext context, AccessSecurityStore security,
            OperatorPushService push, OperatorPushDevices phones) =>
        {
            phones.Delete(Person(context, security, push), id);
            return Results.NoContent();
        });

        group.MapPost("/devices/{id}/test", async (string id, HttpContext context, AccessSecurityStore security,
            OperatorPushService push, OperatorPushDevices phones, CancellationToken ct) =>
        {
            var result = await phones.TestAsync(Person(context, security, push), id, ct);
            return result.Outcome == PushOutcome.Delivered
                ? Results.NoContent()
                : Results.Json(new { error = "push-not-delivered", message = "The push service did not accept the message.",
                    reason = result.Error }, statusCode: StatusCodes.Status502BadGateway);
        });
    }

    /// <summary>The signed-in person who may read the attention list; a token or a runner is none.</summary>
    private static HumanPrincipal Person(HttpContext context, AccessSecurityStore security, OperatorPushService push)
    {
        AccessViewer caller = context;
        if (caller.IsServiceAccount || caller.Access is { Subject.Kind: not IamPrincipalKind.User })
            throw new PushRefusedException(StatusCodes.Status403Forbidden, "person-required", "Only a signed-in person has phones.");
        var person = AccessSecurityEndpoints.FindHuman(context, security)
            ?? throw new PushRefusedException(StatusCodes.Status401Unauthorized, "authentication-required", "Sign in first.");
        return push.Viewer(person) is not null ? person
            : throw new PushRefusedException(StatusCodes.Status403Forbidden, "permission-denied",
                "This account cannot read the attention list.");
    }

    private static IResult Refuse(int status, string error, string message)
        => Results.Json(new { error, message }, statusCode: status);
}
