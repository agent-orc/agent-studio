using System.Text.Json.Serialization;

namespace AgentStudio.Security;

internal static class ConfirmingDeviceEndpoints
{
    internal const string Cookie = "__Host-agentstudio-confirming";

    internal static void MapConfirmingDevices(this RouteGroupBuilder auth)
    {
        var devices = auth.MapGroup("/confirming-devices").AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
        devices.MapGet("", (HttpContext context, AccessSecurityStore store) => AccessSecurityEndpoints.Execute(() =>
            Results.Ok(store.ConfirmingDevices(AccessSecurityEndpoints.RequireHuman(context, store)))));

        devices.MapPost("/requests", (DeviceQueueRequest _, HttpContext context, AccessSecurityStore store) => AccessSecurityEndpoints.Execute(() =>
            Results.Ok(store.ConfirmingDevices(AccessSecurityEndpoints.RequireHuman(context, store), verifyKey: true))));

        devices.MapPost("", (HttpContext context, AccessSecurityStore store) => AccessSecurityEndpoints.Execute(() =>
        {
            var owner = AccessSecurityEndpoints.RequireHuman(context, store);
            var secret = PasswordSecretHasher.RandomToken();
            try
            {
                if (store.MarkDevice(owner, PasswordSecretHasher.HashSecret(secret))) SetCookie(context, secret);
            }
            catch (SecurityOperationException error) when (error.Code == "confirming-device-required")
            {
                // A second browser holds the candidate cookie while the first one decides.
                SetCookie(context, secret);
                throw;
            }
            return Results.NoContent();
        }));

        auth.MapDelete("/factors/{id}", (string id, HttpContext context, AccessSecurityStore store) => AccessSecurityEndpoints.Execute(() =>
        {
            store.RemoveFactor(AccessSecurityEndpoints.RequireHuman(context, store), id);
            return Results.NoContent();
        }));

        devices.MapDelete("/{id}", (string id, HttpContext context, AccessSecurityStore store) => AccessSecurityEndpoints.Execute(() =>
        {
            store.RemoveDevice(AccessSecurityEndpoints.RequireHuman(context, store), id);
            return Results.NoContent();
        }));
    }

    private static void SetCookie(HttpContext context, string value)
        => context.Response.Cookies.Append(Cookie, value, new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/",
            IsEssential = true, MaxAge = TimeSpan.FromDays(365)
        });
}

// Only the signed purpose chooses the queue. The client supplies no filters or user id.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeviceQueueRequest;

public sealed record DeviceSummaryResponse(string Id, DateTime MarkedAt, bool Current);
public sealed record ConfirmationSummaryResponse(string Id, string Action, string Method, string Path, string? Query,
    string? Body, string? Operation, DateTime ExpiresAt);
public sealed record FactorSummaryResponse(string Id, string Name, bool SecurityKey);
public sealed record DeviceOverviewResponse(IReadOnlyList<DeviceSummaryResponse> Devices, bool HasSecurityKey,
    IReadOnlyList<ConfirmationSummaryResponse> Requests, IReadOnlyList<FactorSummaryResponse> Factors);
