using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>Why a finished provider call ended the way it did. Stored in the selection ledger as written here.</summary>
public static class ProviderCallCauses
{
    public const string Completed = "completed";

    // The provider was not usable.
    public const string SignInRejected = "sign-in-rejected";
    public const string LimitReached = "limit-reached";
    public const string ProviderUnavailable = "provider-unavailable";
    public const string NoConnection = "no-connection";
    public const string TimedOut = "timed-out";

    // The provider was usable, or nothing shows that it was not.
    public const string OutputLimitReached = "output-limit-reached";
    public const string InvalidAnswer = "invalid-answer";
    public const string InvalidRequest = "invalid-request";
    public const string Stopped = "stopped";
    public const string Unknown = "unknown";

    /// <summary>Accepts a cause from another host. A value this version does not know is <see cref="Unknown"/>.</summary>
    public static string Normalize(string? cause) => cause is Completed or SignInRejected or LimitReached
        or ProviderUnavailable or NoConnection or TimedOut or OutputLimitReached or InvalidAnswer
        or InvalidRequest or Stopped ? cause : Unknown;
}

/// <summary>
/// The only decision whether a finished call shows a provider outage. It builds on
/// <see cref="ExecutionOutcomeAdapter"/> and reads provider text only for a crash the adapter leaves untyped.
/// </summary>
public static partial class ProviderOutagePolicy
{
    public static bool IsOutage(string? cause) => cause is ProviderCallCauses.SignInRejected
        or ProviderCallCauses.LimitReached or ProviderCallCauses.ProviderUnavailable
        or ProviderCallCauses.NoConnection or ProviderCallCauses.TimedOut;

    /// <summary>The cause of a call whose caller already knows whether it succeeded.</summary>
    public static string ForCall(bool succeeded, string? answer, string? cliType, int exitCode,
        string? stdout, string? stderr) => !succeeded ? Classify(cliType, exitCode, stdout, stderr)
        : string.IsNullOrWhiteSpace(answer) ? ProviderCallCauses.InvalidAnswer : ProviderCallCauses.Completed;

    /// <summary>The cause of a failed call that left only an error message.</summary>
    public static string ForError(string? cliType, string? error) => Classify(cliType, 1, null, error);

    /// <summary>The cause of a review command. A runner that sent none leaves only the exit code.</summary>
    public static string ForReview(ReviewCommandEvidenceDto evidence) => evidence.ProviderCause is { } cause
        ? ProviderCallCauses.Normalize(cause)
        : evidence.ExitCode == 0 ? ProviderCallCauses.Completed : ProviderCallCauses.Unknown;

    /// <summary>The cause of a finished CLI process, from its protocol frames and stderr.</summary>
    public static string Classify(string? cliType, int exitCode, string? stdout, string? stderr, bool timedOut = false)
    {
        var provider = ProviderOutputEvidenceExtractor.Extract(stdout);
        return Classify(ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts("provider-call",
            ExecutionAttemptKind.Coding, provider.TerminalEvent, provider.FinalAssistantOutput, stdout, stderr,
            exitCode, TimedOut: timedOut, EffectiveCliType: cliType)));
    }

    public static string Classify(ExecutionOutcomeDecision decision)
    {
        var facts = decision.RawFacts;
        if (ReachedOutputLimit(facts.ProviderTerminalEvent)) return ProviderCallCauses.OutputLimitReached;
        return decision.Outcome switch
        {
            ExecutionOutcomeKind.SuccessfulCompletion or ExecutionOutcomeKind.ExplicitAgentBlocker
                => ProviderCallCauses.Completed,
            ExecutionOutcomeKind.AuthenticationFailure or ExecutionOutcomeKind.ProviderSignInExpired
                => ProviderCallCauses.SignInRejected,
            ExecutionOutcomeKind.QuotaExceeded => ProviderCallCauses.LimitReached,
            ExecutionOutcomeKind.TransientModelCapacity => ProviderCallCauses.ProviderUnavailable,
            ExecutionOutcomeKind.TransportLoss => ProviderCallCauses.NoConnection,
            // A run that was still working when its time budget ended did get answers.
            ExecutionOutcomeKind.Timeout => ModelAnswered(facts)
                ? ProviderCallCauses.Stopped : ProviderCallCauses.TimedOut,
            ExecutionOutcomeKind.ProviderRejectedRequest or ExecutionOutcomeKind.InvalidModelOrConfiguration
                or ExecutionOutcomeKind.InvalidSession => ProviderCallCauses.InvalidRequest,
            ExecutionOutcomeKind.OperatorCancellation or ExecutionOutcomeKind.HostShutdown
                or ExecutionOutcomeKind.LeaseLoss or ExecutionOutcomeKind.OutOfMemory => ProviderCallCauses.Stopped,
            ExecutionOutcomeKind.ProtocolInconclusive => ProviderCallCauses.InvalidAnswer,
            ExecutionOutcomeKind.CliCrash => FromCrash(facts),
            // The runner replaced the outcome to request a fresh round; the facts still name the cause.
            ExecutionOutcomeKind.MechanicalFallback => Classify(ExecutionOutcomeAdapter.Classify(facts)),
            _ => ProviderCallCauses.Unknown,
        };
    }

    private static string FromCrash(ExecutionRawFacts facts)
    {
        if (facts.Signal is not null) return ProviderCallCauses.Stopped;
        // Once the model answered, stderr also carries the output of its tools. A tool that
        // could not connect says nothing about the provider, so only the provider's own frame counts.
        var evidence = facts.ProviderTerminalEvent ?? (ModelAnswered(facts) ? null : facts.StdErr);
        if (string.IsNullOrWhiteSpace(evidence)) return ProviderCallCauses.Unknown;
        return ReachedOutputLimit(evidence) ? ProviderCallCauses.OutputLimitReached
            : SignInRegex().IsMatch(evidence) ? ProviderCallCauses.SignInRejected
            : LimitRegex().IsMatch(evidence) ? ProviderCallCauses.LimitReached
            : ProviderErrorRegex().IsMatch(evidence) ? ProviderCallCauses.ProviderUnavailable
            : ConnectionRegex().IsMatch(evidence) ? ProviderCallCauses.NoConnection
            : TimeoutRegex().IsMatch(evidence) ? ProviderCallCauses.TimedOut
            : ProviderCallCauses.Unknown;
    }

    private static bool ReachedOutputLimit(string? evidence)
    {
        if (string.IsNullOrWhiteSpace(evidence)) return false;
        if (evidence.Contains("output token maximum", StringComparison.OrdinalIgnoreCase)
            || evidence.Contains(OneShotJobErrors.OutputTokenLimit, StringComparison.OrdinalIgnoreCase)
            || evidence.Contains(OneShotJobErrors.TurnLimit, StringComparison.OrdinalIgnoreCase)
            || evidence.Contains(OneShotJobErrors.OutputByteLimit, StringComparison.OrdinalIgnoreCase)
            || evidence.Contains(OneShotJobErrors.RawOutputByteLimit, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!evidence.TrimStart().StartsWith('{')) return false;
        try
        {
            using var frame = JsonDocument.Parse(evidence);
            return ClaudeOneShotLimits.GetLimitError(frame.RootElement) is not null;
        }
        catch (JsonException)
        {
            // Not one protocol frame, so it carries no typed limit.
            return false;
        }
    }

    private static bool ModelAnswered(ExecutionRawFacts facts)
        => facts.StdOut is { } output && ModelFrameRegex().IsMatch(output);

    // Claude reports its own refusals as synthetic assistant frames with a typed error.
    [GeneratedRegex(@"^(?!.*""error""\s*:\s*"").*""type""\s*:\s*""(?:assistant|item\.(?:started|completed))""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ModelFrameRegex();

    [GeneratedRegex(@"\bauthentication_(?:error|failed)\b|please run /login", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SignInRegex();

    [GeneratedRegex(@"\brate_limit_error\b|\brate limit reached\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LimitRegex();

    [GeneratedRegex(@"\boverloaded(?:_error)?\b|\b(?:api_error|server_error|internal server error|service unavailable|bad gateway|gateway time-?out)\b|(?:\bHTTP|\b(?:api_error_)?status(?:_code|\s+code)?|\berror)[\\""]*\s*[:=]?\s*5\d\d\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProviderErrorRegex();

    [GeneratedRegex(@"\b(?:ECONNREFUSED|ECONNRESET|ENOTFOUND|EAI_AGAIN|ENETUNREACH|EHOSTUNREACH)\b|\bunable to connect\b|\bconnection (?:error|refused|reset|closed)\b|\bnetwork (?:error|is unreachable)\b|\bfetch failed\b|\berror sending request\b|\bstream (?:disconnected|closed) before\b|\bname resolution\b|\bcould not resolve host\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionRegex();

    [GeneratedRegex(@"\bETIMEDOUT\b|\btimed out\b|\btimeout\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TimeoutRegex();
}
