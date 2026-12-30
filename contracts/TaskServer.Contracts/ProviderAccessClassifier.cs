using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

public enum ProviderAccessEvidenceKind
{
    Authenticated,
    AuthenticationFailure,
    RateLimited,
    RequestRejected,
    TransientFailure,
    IndeterminateFailure,
    ModelCapacity,
}

public sealed record ProviderAccessEvidence(
    ProviderAccessEvidenceKind Kind,
    string Detail,
    DateTimeOffset? LimitedUntil = null,
    bool ResetTimeReported = false);

/// <summary>
/// Shared classification for provider access output. Only explicit provider
/// login signatures are authentication failures. A generic non-zero exit is
/// indeterminate, and quota, transport, timeout, and refresh-race output stays
/// out of the sign-in-required path.
/// </summary>
public static partial class ProviderAccessClassifier
{
    public static readonly TimeSpan UnknownLimitRetry = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Classifies a CLI run using only provider error frames and process stderr.
    /// Other stdout frames carry agent and tool content, including arbitrary
    /// source files and command output, so they cannot diagnose provider access.
    /// Status commands continue to use <see cref="Classify"/> directly.
    /// </summary>
    public static ProviderAccessEvidence ClassifyRun(
        int exitCode,
        string? stdout,
        string? stderr,
        bool completedSuccessfully = false,
        DateTimeOffset? observedAt = null,
        TimeZoneInfo? localZone = null)
    {
        if (exitCode == 0 && completedSuccessfully)
            return new ProviderAccessEvidence(
                ProviderAccessEvidenceKind.Authenticated,
                "The provider completed the turn successfully.");

        var providerErrors = new List<string>();
        foreach (var line in (stdout ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("type", out var typeProperty)
                    || typeProperty.ValueKind != JsonValueKind.String)
                    continue;
                var type = typeProperty.GetString();
                // Quota telemetry is a provider frame. An allowed warning is
                // counter-evidence for nearby limit prose on stderr.
                var isProviderError = type is "error" or "turn.failed" or "response.failed" or "rate_limit_event";
                if (type == "assistant"
                    && root.TryGetProperty("error", out var assistantError)
                    && assistantError.ValueKind == JsonValueKind.String
                    && assistantError.GetString() == "rate_limit")
                {
                    // Claude emits synthetic assistant messages for quota
                    // refusals. The typed error is evidence even when its
                    // human-readable wording changes.
                    providerErrors.Add(line);
                    providerErrors.Add("rate limit exceeded");
                    continue;
                }
                if (type == "result")
                {
                    isProviderError = root.TryGetProperty("is_error", out var isError)
                                      && isError.ValueKind == JsonValueKind.True;
                    if (root.TryGetProperty("subtype", out var subtype)
                        && subtype.ValueKind == JsonValueKind.String
                        && subtype.GetString()?.StartsWith("error", StringComparison.OrdinalIgnoreCase) == true)
                        isProviderError = true;
                }
                if (isProviderError) providerErrors.Add(line);
            }
            catch (JsonException)
            {
                // Unstructured stdout is agent content, not provider evidence.
            }
        }

        return Classify(exitCode, string.Join('\n', providerErrors), stderr,
            observedAt: observedAt, localZone: localZone);
    }

    public const string SignInExpiredSignal = "sign-in-expired";
    public const string InteractiveSignInUnsupportedSignal = "interactive-sign-in-unsupported";
    public const string InteractiveClaudeUnsupported =
        "Interactive file sign-in is unavailable on managed Claude runners. Configure a long-lived CLAUDE_CODE_OAUTH_TOKEN.";
    public const string ClaudeSignInExpiredDetail = "Claude sign-in expired. Renew the host's Claude credential.";

    /// <summary>Recognizes Claude's login refusal before any model turn succeeded.</summary>
    public static bool IsClaudeSignInExpired(int exitCode, string? stdout, string? stderr, bool statusProbe = false)
    {
        if (statusProbe && (IsExpiredMessage(stdout) || IsExpiredStatus(stdout) || IsExpiredStatus(stderr)))
            return true;
        if (exitCode == 0) return false;

        var refused = IsExpiredMessage(stderr) || stderr?.Trim() == InteractiveClaudeUnsupported;
        foreach (var line in (stdout ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var frame = document.RootElement;
                if (frame.ValueKind != JsonValueKind.Object) continue;
                var type = StringProperty(frame, "type");
                if (type is "tool_use" or "tool_result") return false;
                var error = StringProperty(frame, "error") == "authentication_failed";
                if (type == "assistant" && !error) return false;
                if (type == "result" && frame.TryGetProperty("num_turns", out var turns)
                    && turns.ValueKind == JsonValueKind.Number && turns.TryGetInt32(out var count) && count > 1)
                    return false;
                if (type is "error" or "result" or "assistant")
                    refused |= error || (frame.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True
                        || StringProperty(frame, "subtype")?.StartsWith("error", StringComparison.OrdinalIgnoreCase) == true
                        || type == "error")
                        && IsExpiredMessage(StringProperty(frame, "result") ?? StringProperty(frame, "message"));
            }
            catch (JsonException)
            {
                // A failed Claude status command can also write a plain diagnostic.
                if (statusProbe) refused |= IsExpiredMessage(line);
            }
        }
        return refused;
    }

    private static bool IsExpiredMessage(string? text)
        => text?.Contains("OAuth session expired", StringComparison.OrdinalIgnoreCase) == true
            || text?.Contains("OAuth session could not be refreshed", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsExpiredStatus(string? text)
        => text?.Split('\n').Any(line =>
            line.TrimStart().StartsWith("Login: Expired", StringComparison.OrdinalIgnoreCase)) == true;

    private static string? StringProperty(JsonElement frame, string name)
        => frame.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static readonly string[] RateLimitSignals =
    [
        "hit your session limit",
        "hit your weekly limit",
        "session limit",
        "usage limit",
        "usage_limit_reached",
        "quota exceeded",
        "quota exhausted",
        "rate limit exceeded",
        "rate limited",
        "rate-limited",
        "rate_limit_exceeded",
        "insufficient_quota",
        "too many requests",
        "status=rejected",
        "· rejected ·",
    ];

    private static readonly string[] AuthenticationSignals =
    [
        "not logged in",
        "not signed in",
        "logged out",
        "no active session",
        "not authenticated",
        "no credentials",
        "login required",
        "please log in",
        "please login",
        "re-authenticate",
        "reauthenticate",
        "oauth token expired",
        "access token expired",
        "refresh token expired",
        "refresh_token_reused",
        "token has expired",
        "invalid api key",
        "invalid_grant",
        "missing bearer authentication",
        "missing basic authentication",
        "missing bearer or basic authentication",
        "invalid authentication credentials",
    ];

    private static readonly string[] TransientSignals =
    [
        "timed out",
        "timeout",
        "temporarily unavailable",
        "temporary failure",
        "connection reset",
        "connection refused",
        "network error",
        "network is unreachable",
        "dns",
        "econnreset",
        "econnrefused",
        "etimedout",
        "token refresh in progress",
        "refresh already in progress",
        "refresh race",
    ];

    private static readonly string[] ModelCapacitySignals = ["model is at capacity", "selected model is at capacity"];

    public static ProviderAccessEvidence Classify(
        int exitCode,
        string? stdout,
        string? stderr,
        bool statusProbe = false,
        DateTimeOffset? observedAt = null,
        TimeZoneInfo? localZone = null)
    {
        var text = string.Join('\n', new[] { stdout, stderr }
            .Where(value => !string.IsNullOrWhiteSpace(value)));

        // Provider telemetry reports approaching limits as normal stream events.
        // Those events are evidence that the request was admitted, even when a
        // human-readable field happens to contain "usage limit". They must not
        // poison the host-wide authentication capability.
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var allowedTelemetry = lines.Where(line => AllowedRateLimitEventRegex().IsMatch(line)).ToArray();
        if (allowedTelemetry.Length > 0)
            text = string.Join('\n', lines.Except(allowedTelemetry));
        if (allowedTelemetry.Length > 0 && string.IsNullOrWhiteSpace(text))
            return exitCode == 0
                ? new ProviderAccessEvidence(
                    ProviderAccessEvidenceKind.Authenticated,
                    "The provider admitted the request and emitted quota telemetry.")
                : new ProviderAccessEvidence(
                    ProviderAccessEvidenceKind.IndeterminateFailure,
                    "The run emitted allowed quota telemetry but ended for another reason.");

        if (ProviderRequestRejectionClassifier.TryClassify(text, out var rejection))
        {
            return new ProviderAccessEvidence(
                ProviderAccessEvidenceKind.RequestRejected,
                rejection.Message);
        }

        // Retry diagnostics can contain HTTP 429 or "too many requests" after
        // the provider has already identified the selected model as full.
        // That is a model-scoped refusal unless a reset time identifies an
        // actual account quota window.
        if (Contains(text, ModelCapacitySignals)
            && ParseResetAt(text, observedAt ?? DateTimeOffset.UtcNow, localZone ?? TimeZoneInfo.Local) is null)
            return new ProviderAccessEvidence(
                ProviderAccessEvidenceKind.ModelCapacity,
                FirstMatchingLine(text, ModelCapacitySignals, "selected model is at capacity"),
                ParseModelRetryAt(text, observedAt ?? DateTimeOffset.UtcNow));

        var explicitRefusal = ProviderRequestRejectionClassifier.IsUsageWindowRefusal(text)
                              || Contains(text, RateLimitSignals) || Http429Regex().IsMatch(text);
        if (explicitRefusal)
        {
            var now = observedAt ?? DateTimeOffset.UtcNow;
            var reset = ParseResetAt(text, now, localZone ?? TimeZoneInfo.Local);
            // An allowed telemetry event is counter-evidence for nearby warning
            // prose. Only a separate refusal with a reset or an HTTP 429 can
            // override it.
            if (allowedTelemetry.Length > 0
                && reset is null
                && !Http429Regex().IsMatch(text))
                return new ProviderAccessEvidence(
                    ProviderAccessEvidenceKind.IndeterminateFailure,
                    "The provider admitted the request and emitted quota telemetry.");
            return new ProviderAccessEvidence(
                ProviderAccessEvidenceKind.RateLimited,
                FirstMatchingLine(text, RateLimitSignals, "provider rate limit"),
                reset ?? now.Add(UnknownLimitRetry),
                reset is not null);
        }

        if (Contains(text, ModelCapacitySignals))
            return new ProviderAccessEvidence(
                ProviderAccessEvidenceKind.ModelCapacity,
                FirstMatchingLine(text, ModelCapacitySignals, "selected model is at capacity"),
                ParseModelRetryAt(text, observedAt ?? DateTimeOffset.UtcNow));

        if (Contains(text, AuthenticationSignals)
            || ExplicitHttp401Regex().IsMatch(text)
            || ExplicitAuthenticationFailureLine(text))
        {
            return new ProviderAccessEvidence(
                ProviderAccessEvidenceKind.AuthenticationFailure,
                FirstMatchingLine(text, AuthenticationSignals, "provider authentication rejected"));
        }

        if (Contains(text, TransientSignals))
        {
            return new ProviderAccessEvidence(
                ProviderAccessEvidenceKind.TransientFailure,
                FirstMatchingLine(text, TransientSignals, "transient provider access failure"));
        }

        if (statusProbe && exitCode == 0 && !string.IsNullOrWhiteSpace(text))
        {
            return new ProviderAccessEvidence(
                ProviderAccessEvidenceKind.Authenticated,
                "The provider status command confirmed an active session.");
        }

        return new ProviderAccessEvidence(
            ProviderAccessEvidenceKind.IndeterminateFailure,
            string.IsNullOrWhiteSpace(text)
                ? $"The provider command returned no diagnostic output (exit {exitCode})."
                : FirstLine(text));
    }

    private static bool Contains(string text, IEnumerable<string> signals)
        => signals.Any(signal => text.Contains(signal, StringComparison.OrdinalIgnoreCase));

    private static bool ExplicitAuthenticationFailureLine(string text)
        => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Any(line => line.StartsWith("authentication failed", StringComparison.OrdinalIgnoreCase)
                         && !line.Contains(" for http", StringComparison.OrdinalIgnoreCase)
                         && !line.Contains("git", StringComparison.OrdinalIgnoreCase));

    private static DateTimeOffset? ParseResetAt(
        string text,
        DateTimeOffset observedAt,
        TimeZoneInfo localZone)
    {
        var epoch = EpochResetRegex().Match(text);
        if (epoch.Success
            && long.TryParse(epoch.Groups["value"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return DateTimeOffset.FromUnixTimeSeconds(seconds);

        var iso = IsoResetRegex().Match(text);
        if (iso.Success
            && DateTimeOffset.TryParse(
                iso.Groups["value"].Value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var absolute))
            return absolute;

        var clock = ClockResetRegex().Match(text);
        if (!clock.Success
            || !DateTime.TryParse(
                clock.Groups["value"].Value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out var parsed))
            return null;

        var utcNow = observedAt.UtcDateTime;
        if (clock.Groups["zone"].Success
            && TimeZoneInfo.TryFindSystemTimeZoneById(clock.Groups["zone"].Value, out var reportedZone))
            localZone = reportedZone;
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(utcNow, localZone);
        var localReset = new DateTime(
            localNow.Year,
            localNow.Month,
            localNow.Day,
            parsed.Hour,
            parsed.Minute,
            0,
            DateTimeKind.Unspecified);
        if (localReset <= localNow) localReset = localReset.AddDays(1);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localReset, localZone));
    }

    private static DateTimeOffset? ParseModelRetryAt(string text, DateTimeOffset observedAt)
    {
        var match = ModelRetryRegex().Match(text);
        if (!match.Success || !int.TryParse(match.Groups["amount"].Value,
                NumberStyles.None, CultureInfo.InvariantCulture, out var amount)
            || amount <= 0) return null;
        var unit = match.Groups["unit"].Value.ToLowerInvariant();
        var delay = unit[0] switch
        {
            'h' => TimeSpan.FromHours(amount),
            'm' => TimeSpan.FromMinutes(amount),
            _ => TimeSpan.FromSeconds(amount),
        };
        return observedAt.Add(delay);
    }

    private static string FirstMatchingLine(
        string text,
        IEnumerable<string> signals,
        string fallback)
    {
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (Contains(line, signals) || ProviderRequestRejectionClassifier.IsUsageWindowRefusal(line) || Http429Regex().IsMatch(line) || ExplicitHttp401Regex().IsMatch(line))
                return Trim(line);
        }
        return fallback;
    }

    private static string FirstLine(string text)
        => Trim(text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? text);

    private static string Trim(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= 300 ? trimmed : trimmed[..300];
    }

    [GeneratedRegex(@"(?:\bhttp\s*429\b|\bstatus(?:\s+code)?\s*[:=]?\s*429\b|\berror\s*[:=]?\s*429\b|\b429\s+too\s+many\s+requests\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Http429Regex();

    [GeneratedRegex("\\\"status\\\"\\s*:\\s*\\\"(?:allowed|allowed_warning)\\\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AllowedRateLimitEventRegex();

    [GeneratedRegex(@"(?:\bhttp\s*401\b|\bstatus(?:\s+code)?\s*[:=]?\s*401\b|\berror\s*[:=]?\s*401\b|\b401\s+(?:unauthori[sz]ed|missing\s+(?:bearer|basic)))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitHttp401Regex();

    [GeneratedRegex(@"\bresets?(?:\s+(?:at|on))?\s+(?<value>\d{4}-\d{2}-\d{2}[T ]\d{1,2}:\d{2}(?::\d{2})?(?:\s*Z|\s*[+-]\d{2}:?\d{2})?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IsoResetRegex();

    [GeneratedRegex(@"\breset(?:sAt|s_at)\\?""?\s*[:=]\s*\\?""?(?<value>\d{10})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpochResetRegex();

    [GeneratedRegex(@"\bresets?(?:\s+(?:at|on))?\s+(?<value>(?:\d{1,2}:\d{2}\s*(?:a\.?m\.?|p\.?m\.?)?|\d{1,2}\s*(?:a\.?m\.?|p\.?m\.?)))(?:\s*\((?<zone>[A-Za-z_+./-]+)\))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClockResetRegex();

    [GeneratedRegex(@"\bretry\s+(?:after|in)\s+(?<amount>\d{1,5})\s*(?<unit>seconds?|minutes?|hours?|s|m|h)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ModelRetryRegex();
}
