using AgentStudio.Quota;
using AgentStudio.Security;

namespace AgentStudio.Speech;

internal sealed record SpeechSampleRequest(string? Voice, string? Style);
internal sealed record SpeechSampleResponse(string Url, double Seconds, string Text);
internal sealed record SpeechLimitRequest(decimal? MonthlyLimitUsd);

/// <param name="Calculated">Always true: the amount is a calculation from the list price, not a bill of Google.</param>
internal sealed record SpeechBudgetResponse(bool KeyStored, string Month, decimal MonthlyLimitUsd, decimal UsedUsd, bool Calculated = true);

/// <summary>The workspace routes of speech, for the Owner: a sound, a sample of a voice, and the monthly limit.</summary>
internal static class SpeechEndpoints
{
    private const string Root = "/api/workspace/speech";
    internal const string SoundPrefix = Root + "/sounds/";
    /// <summary>A sample holds no content of a project.</summary>
    internal const string SampleText = "Good morning. This is how I will read the round to you.";
    private const int StyleLimit = 200;
    private static readonly TimeSpan SampleRetention = TimeSpan.FromDays(7);

    internal static void AddSpeech(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<SpeechStore>();
        registrations.AddSingleton<SpeechLedger>();
        registrations.AddSingleton<GeminiSpeechClient>();
        registrations.AddSingleton<SpeechService>();
        registrationOrder.Add(1448, () => registrations.AddHttpClient(GeminiSpeechClient.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(90);
                client.MaxResponseContentBufferSize = 64 * 1024 * 1024;
            })
            // A redirect would carry the key to another address.
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders([GeminiSpeechClient.KeyHeader]));
    }

    internal static void MapSpeechEndpoints(this IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup(Root).RequireStudioRole(StudioRoles.Owner);

        routes.MapGet("", async (SpeechService speech, ILogger<SpeechService> logger, CancellationToken ct) =>
        {
            try { return Results.Ok(Answer(speech.Budget(), await speech.HasKeyAsync(ct))); }
            catch (Exception exception) when (Unreadable(exception)) { return BudgetUnreadable(logger, exception); }
        });

        routes.MapPut("/limit", async (SpeechLimitRequest request, HttpContext context, SpeechService speech, SpeechLedger ledger,
            ControlPlaneAuditLog audit, ILogger<SpeechService> logger, CancellationToken ct) =>
        {
            if (!WorkspaceQuotaEndpoints.Owner(context)) return OwnerRequired();
            if (request.MonthlyLimitUsd is not { } limit || limit is < 0 or > SpeechBudget.HighestLimitUsd)
                return Results.BadRequest(new { errorCode = "invalid-limit", error = $"The limit is an amount from 0 to {SpeechBudget.HighestLimitUsd} US dollars." });
            try
            {
                var entry = new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator, TimelineActors.Human(WorkspaceQuotaEndpoints.Actor(context)),
                    "workspace.speech-limit.set", "requested", Details: new { before = ledger.Read().MonthlyLimitUsd, after = limit });
                audit.Append(entry);
                var budget = ledger.SetLimit(limit);
                audit.Append(entry with { Outcome = "applied" });
                return Results.Ok(Answer(budget, await speech.HasKeyAsync(ct)));
            }
            catch (Exception exception) when (Unreadable(exception)) { return BudgetUnreadable(logger, exception); }
        });

        routes.MapPost("/sample", async (SpeechSampleRequest request, HttpContext context, SpeechService speech,
            IHostApplicationLifetime lifetime, TimeProvider clock, ILogger<SpeechService> logger) =>
        {
            // A person asks for a sample; a session or token of an agent never does.
            if (!WorkspaceQuotaEndpoints.Owner(context)) return OwnerRequired();
            if (request.Voice is null || !SpeechVoices.All.Contains(request.Voice))
                return Results.BadRequest(new { errorCode = "unknown-voice", error = "This voice does not exist." });
            var style = string.IsNullOrWhiteSpace(request.Style) ? SpeechVoices.DefaultStyle : request.Style.Trim();
            if (style.Length > StyleLimit || style.Any(char.IsControl))
                return Results.BadRequest(new { errorCode = "invalid-style", error = $"The style is one line of at most {StyleLimit} characters." });
            try
            {
                // A closed page does not cancel the call: Google has the text by then, and the sound is stored for the next click.
                var result = await speech.SpeakAsync(new(SampleText, request.Voice, style),
                    clock.GetUtcNow().UtcDateTime + SampleRetention, mayWait: false, permitted: null, lifetime.ApplicationStopping);
                return result switch
                {
                    { Sound: { } sound } => Results.Ok(new SpeechSampleResponse(sound.Url, sound.Seconds, SampleText)),
                    { Outcome: SpeechOutcome.NoKey } => Results.Conflict(new { errorCode = "no-key", error = "The workspace has no Gemini key that Google accepts." }),
                    { Outcome: SpeechOutcome.Limit } => Results.Conflict(new { errorCode = "limit", error = "The monthly limit for speech is reached." }),
                    _ => Results.Json(new { errorCode = "speech-failed", error = "Google returned no sound. Try again in a minute." },
                        statusCode: StatusCodes.Status502BadGateway),
                };
            }
            catch (Exception exception) when (Unreadable(exception)) { return BudgetUnreadable(logger, exception); }
        });

        routes.MapGet("/sounds/{id}", (string id, HttpContext context, SpeechStore store) =>
        {
            if (store.FileOf(id) is not { } path)
                return Results.NotFound(new { errorCode = "not-found", error = "This sound is not stored." });
            // The id is the hash of the content, so the sound behind an address never changes.
            context.Response.Headers.CacheControl = "private, max-age=604800, immutable";
            return Results.File(path, "audio/wav", enableRangeProcessing: true);
        });
    }

    private static SpeechBudgetResponse Answer(SpeechBudget budget, bool keyStored)
        => new(keyStored, budget.Month, budget.MonthlyLimitUsd, budget.UsedUsd);

    internal static IResult OwnerRequired() => Results.Json(
        new { errorCode = "owner-required", error = "Only the Owner can do this, signed in as a person." }, statusCode: StatusCodes.Status403Forbidden);

    internal static bool Unreadable(Exception exception) => exception is InvalidDataException or IOException or UnauthorizedAccessException;

    internal static IResult BudgetUnreadable(ILogger logger, Exception exception)
    {
        logger.LogError(exception, "speech-budget-unreadable");
        return Results.Json(new { errorCode = "speech-unreadable", error = "The stored speech data cannot be read or written." },
            statusCode: StatusCodes.Status500InternalServerError);
    }
}
