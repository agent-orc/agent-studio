using AgentStudio.Secrets;
using AgentStudio.Security;

namespace AgentStudio.Speech;

/// <summary><c>result</c> is one of <see cref="GeminiKeyResults"/>.</summary>
public sealed record GeminiKeyTestResponse(string Result);

internal static class GeminiEndpoints
{
    internal const string TestPath = "/api/workspace/gemini/test";
    private const string TestPurpose = "gemini-key-test";

    internal static void AddSpeech(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<GeminiKey>();
        registrations.AddSingleton<GeminiKeyCheck>();
        registrationOrder.Add(145, () => registrations.AddHttpClient(GeminiKeyCheck.ClientName)
            // A followed redirect would carry the key to another address.
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            // The default loggers can write request headers, and one of them is the key.
            .RemoveAllLoggers());
    }

    internal static void MapGeminiEndpoints(this WebApplication app)
    {
        // The public demo keeps no secrets and has no Owner.
        if (SecurityProfiles.IsPublicDemo(app.Configuration)) return;
        app.MapPost(TestPath, async (HttpContext context, GeminiKey keys, GeminiKeyCheck check, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                return await keys.ReadAsync(TestPurpose, ct) is { } key
                    ? Results.Ok(new GeminiKeyTestResponse(await check.RunAsync(key, ct)))
                    : Error(StatusCodes.Status404NotFound, "gemini-key-missing", "No Google Gemini key is stored.");
            }
            catch (SecretKeyUnavailableException exception)
            {
                return Error(StatusCodes.Status503ServiceUnavailable, "secret-key-unavailable", exception.Message);
            }
            catch (SecretBackendException exception)
            {
                return Error(StatusCodes.Status503ServiceUnavailable, exception.Code, exception.Message);
            }
            catch (SecretIntegrityException)
            {
                return Error(StatusCodes.Status500InternalServerError, "secret-integrity-failed", "The stored key failed its integrity check.");
            }
        }).RequireStudioRole(StudioRoles.Owner);
    }

    private static IResult Error(int status, string code, string message)
        => Results.Json(new { error = code, message }, statusCode: status);
}
