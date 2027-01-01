namespace AgentStudio.Runner;

/// <summary>Facts for the decision whether a chat turn runs in an open CLI session.</summary>
internal sealed record ChatSessionFacts(
    string? ConfiguredRuntime, bool LocalProfile, bool Streamed, ChatSessionSender? Sender,
    string CliType, ChatSessionSignIn? SignIn);

/// <summary>The decision: run in a session, on whose sign-in, or why the turn stays one-shot.</summary>
internal sealed record ChatSessionDecision(bool UseSession, string Reason, ChatSessionSignIn? SignIn = null);

/// <summary>
/// Decides whether a chat turn runs in an open CLI session (E1, 19 December 2026)
/// or as one process per turn. Sessions run streamed turns of a local Studio only.
/// A Codex turn runs on a sign-in the provider-terms admission approved for the
/// sender (TM-D10 A). Without such a binding, only the owner's turns run in a
/// session, on the host's own sign-in, which is the owner's: a signed-in owner,
/// or the workstation's user when nobody is signed in. Every other turn keeps
/// the one-shot runtime, exactly as before sessions existed.
/// </summary>
internal static class ChatSessionPolicy
{
    internal const string SessionRuntime = "cli-session";
    /// <summary>The setting of the retired Codex app-server runtime; it selects the session runtime.</summary>
    internal const string LegacyCodexRuntime = "codex-app-server";
    internal const string Off = "off";

    internal static bool Enabled(string? configured)
        => string.IsNullOrWhiteSpace(configured)
           || string.Equals(configured, SessionRuntime, StringComparison.OrdinalIgnoreCase)
           || string.Equals(configured, LegacyCodexRuntime, StringComparison.OrdinalIgnoreCase);

    internal static bool SupportsCli(string cliType)
        => cliType is CliTypes.Claude or CliTypes.Codex or CliTypes.Gemini;

    internal static ChatSessionDecision Decide(ChatSessionFacts facts)
    {
        if (!Enabled(facts.ConfiguredRuntime)) return new(false, "the session runtime is off");
        if (!facts.LocalProfile) return new(false, "sessions run in the local profile only");
        if (!facts.Streamed) return new(false, "synchronous sends run one-shot");
        if (facts.Sender is null) return new(false, "the sender is unknown");
        if (!SupportsCli(facts.CliType)) return new(false, $"{facts.CliType} has no session runtime");
        if (facts.CliType == CliTypes.Codex && facts.SignIn is { } signIn
            && !string.IsNullOrWhiteSpace(signIn.BindingId) && Path.IsPathFullyQualified(signIn.CodexHome))
            return new(true, "the sender's approved sign-in", signIn);
        if (facts.Sender.IsOwner) return new(true, "the owner's turn on the host sign-in");
        return facts.Sender.AuthenticatedUserId is null
            ? new(true, "the workstation user's turn on the host sign-in")
            : new(false, "no approved sign-in for this sender");
    }
}
