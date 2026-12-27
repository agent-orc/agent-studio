using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>
/// Durable post-guard for remote claims that fail while preparing the repository
/// or execution environment, before an agent process can start.
///
/// The counter lives on the task so a runner or backend restart cannot reset the
/// loop. The first two failures return the task to Ready; the third hands it to
/// the intervention lane. A deliberate operator requeue after escalation starts
/// a fresh chain.
/// </summary>
public sealed class RemoteClaimFailureBudget
{
    public const int MaxAttempts = 3;
    internal const string FieldName = "remoteClaimFailure";

    private readonly ILogger<RemoteClaimFailureBudget> _logger;
    public int MaximumAttempts { get; }

    public RemoteClaimFailureBudget(ILogger<RemoteClaimFailureBudget> logger, int maximumAttempts = MaxAttempts)
    {
        _logger = logger;
        MaximumAttempts = Math.Clamp(maximumAttempts, 1, 20);
    }

    public RemoteClaimFailureDecision Record(TaskInfo task, string? reason, string? cause = null, string? host = null)
    {
        var previous = Read(task.FolderPath);
        var normalized = NormalizeReason(reason);
        var fingerprint = Fingerprint(cause ?? "environment-preparation", reason);
        var attempts = previous is not null && IsSameCause(previous, fingerprint)
            ? Math.Max(0, previous.Attempts) + 1
            : 1;
        var exhausted = attempts >= MaximumAttempts;
        var state = new RemoteClaimFailureState(
            attempts,
            normalized,
            DateTime.UtcNow,
            fingerprint,
            cause ?? "environment-preparation",
            host,
            exhausted);
        TaskJsonFile.UpdateFieldOrThrow(task.FolderPath, FieldName, state);
        return new RemoteClaimFailureDecision(
            attempts,
            MaximumAttempts,
            exhausted,
            state.Reason)
        {
            Signal = MonolithTransitionAdapter.LoopSignal(
                "remote-claim.environment-preparation-per-task", attempts,
                MaximumAttempts, "per-cause", task.Id,
                ["retry on another host", "prepare repair", "ask"]),
        };
    }

    /// <summary>
    /// A card manually requeued after the exhausted terminal starts a new
    /// attempt chain. Automatic retries retain their budget.
    /// </summary>
    public void PrepareForClaim(TaskInfo task)
    {
        var state = Read(task.FolderPath);
        if (state is null || state.BudgetExhausted == false
            || (state.BudgetExhausted is null && state.Attempts < MaximumAttempts)) return;
        Reset(task);
    }

    /// <summary>
    /// True when the card spent this budget and would still have attempts left
    /// without the failures a paused host caused.
    /// </summary>
    internal bool EscalatedOnlyBecauseOf(TaskInfo task, string fingerprint, int causedByHost)
        => Read(task.FolderPath) is { BudgetExhausted: true } state && IsSameCause(state, fingerprint)
            && MonolithTransitionAdapter.AttemptsWithoutHostPause(state.Attempts, causedByHost) < MaximumAttempts;

    /// <summary>
    /// Takes back the attempts that a paused host caused. A chain with nothing
    /// left ends; otherwise the attempts of other causes and hosts stay counted.
    /// </summary>
    internal void Refund(TaskInfo task, string fingerprint, int causedByHost)
    {
        if (Read(task.FolderPath) is not { } state || !IsSameCause(state, fingerprint)) return;
        var remaining = MonolithTransitionAdapter.AttemptsWithoutHostPause(state.Attempts, causedByHost);
        if (remaining == 0)
            Reset(task);
        else
            TaskJsonFile.UpdateFieldOrThrow(task.FolderPath, FieldName, state with
            {
                Attempts = remaining,
                BudgetExhausted = remaining >= MaximumAttempts,
            });
    }

    public void Reset(TaskInfo task)
        => TaskJsonFile.RemoveField(task.FolderPath, FieldName, _logger);

    public RemoteClaimFailureState? GetState(TaskInfo task)
        => Read(task.FolderPath);

    /// <summary>The identity of a cause, equal on every card, run and checkout path.</summary>
    public static string Fingerprint(string cause, string? reason)
    {
        var text = PreparationFailureText.Normalize(string.IsNullOrWhiteSpace(reason) ? NormalizeReason(reason) : reason);
        var value = $"{cause.Trim().ToLowerInvariant()}:{(text.Length <= 1000 ? text : text[..1000])}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16].ToLowerInvariant();
    }

    /// <summary>
    /// Records written before the text was normalised carry a fingerprint of the
    /// raw reason; their stored reason gives the current one.
    /// </summary>
    private static bool IsSameCause(RemoteClaimFailureState state, string fingerprint)
        => string.Equals(state.Fingerprint, fingerprint, StringComparison.Ordinal)
            || string.Equals(Fingerprint(state.Cause ?? "environment-preparation", state.Reason),
                fingerprint, StringComparison.Ordinal);

    internal static RemoteClaimFailureState? Read(string folderPath)
    {
        var path = Path.Combine(folderPath, "task.json");
        if (!File.Exists(path)) return null;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty(FieldName, out var value)
            || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        return value.Deserialize<RemoteClaimFailureState>(TaskJsonFile.ReadOpts);
    }

    internal static string NormalizeReason(string? reason)
    {
        var value = (reason ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (value.Length == 0)
            return "remote repository/environment preparation failed without a diagnostic";
        return value.Length <= 1000 ? value : value[..1000];
    }
}

public sealed record RemoteClaimFailureDecision(
    int Attempt,
    int MaximumAttempts,
    bool Escalate,
    string Reason)
{
    public LoopExhaustionSignalV1? Signal { get; init; }
}
