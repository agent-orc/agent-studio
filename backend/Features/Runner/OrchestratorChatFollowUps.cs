using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Orchestrator;

namespace AgentStudio.Runner;

/// <summary>
/// One message queued while a chat turn of its context runs (CH-6, decision
/// CH-D6 option A). <see cref="Request"/> is the send body as the composer
/// posted it, so model, thinking level, navigation context, context envelope
/// and attachments travel with the queued text.
/// </summary>
public sealed record OrchestratorChatFollowUp(string Id, DateTime QueuedAt, SendOrchestratorChatRequest Request);

/// <summary>
/// Answer of the list route. <see cref="RunningTurnId"/> names the context's
/// running turn, so a browser that did not start it (a reload, or a follow-up
/// turn the queue started on its own) can follow it.
/// </summary>
public sealed record OrchestratorChatFollowUpList(
    string ContextKey, IReadOnlyList<OrchestratorChatFollowUp> Items, string? RunningTurnId = null);

/// <summary>Body of the edit route: the replacement text of one queued message.</summary>
public sealed record EditOrchestratorChatFollowUpRequest(string Text);

/// <summary>Answer of the add route. <see cref="StartedTurnId"/> is set when no turn ran and the queue was sent at once.</summary>
public sealed record OrchestratorChatFollowUpQueued(string ContextKey, OrchestratorChatFollowUp Item, string? StartedTurnId);

/// <summary>Answer of Send now: the active or next turn, and the stopped turn on one-shot continuation.</summary>
public sealed record OrchestratorChatSendNowAccepted(string ContextKey, string TurnId, string Status, string? StoppedTurnId, bool SessionSend = false);

/// <summary>The provider refused a steering message while its turn was still active.</summary>
public sealed class OrchestratorChatSteeringRefusedException(Exception cause)
    : InvalidOperationException("The session refused the steering message. It is still queued.", cause);

/// <summary>The queue of one context is full.</summary>
public sealed class OrchestratorChatFollowUpQueueFullException()
    : InvalidOperationException($"At most {OrchestratorChatFollowUpStore.MaxQueued} messages can wait for one chat.");

/// <summary>
/// Server-side follow-up queue per chat context, stored as one JSON file per
/// context under <c>&lt;watchPath&gt;/.orchestrator/chat-follow-ups/</c> so
/// queued messages survive a page reload and a backend restart. Every write
/// replaces the file with one atomic rename. Callers serialise mutations of
/// one context; the store's own lock only keeps the file consistent.
/// </summary>
public sealed class OrchestratorChatFollowUpStore(ILogger<OrchestratorChatFollowUpStore> logger)
{
    /// <summary>Queued messages kept per context.</summary>
    public const int MaxQueued = 20;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();

    public IReadOnlyList<OrchestratorChatFollowUp> List(string watchPath, OrchestratorContextKey context)
    {
        lock (_gate) return Read(PathFor(watchPath, context));
    }

    public OrchestratorChatFollowUp Add(string watchPath, OrchestratorContextKey context, SendOrchestratorChatRequest request)
    {
        lock (_gate)
        {
            var path = PathFor(watchPath, context);
            var items = Read(path).ToList();
            if (items.Count >= MaxQueued) throw new OrchestratorChatFollowUpQueueFullException();
            var item = new OrchestratorChatFollowUp(Guid.NewGuid().ToString("N"), DateTime.UtcNow, request);
            items.Add(item);
            Write(path, items);
            return item;
        }
    }

    /// <summary>Replace the text of one queued message. Null when it is no longer queued.</summary>
    public OrchestratorChatFollowUp? Edit(string watchPath, OrchestratorContextKey context, string id, string text)
    {
        lock (_gate)
        {
            var path = PathFor(watchPath, context);
            var items = Read(path).ToList();
            var index = items.FindIndex(item => item.Id == id);
            if (index < 0) return null;
            items[index] = items[index] with { Request = items[index].Request with { Text = text } };
            Write(path, items);
            return items[index];
        }
    }

    /// <summary>Remove one queued message. False when it is no longer queued.</summary>
    public bool Remove(string watchPath, OrchestratorContextKey context, string id)
    {
        lock (_gate)
        {
            var path = PathFor(watchPath, context);
            var items = Read(path).ToList();
            if (items.RemoveAll(item => item.Id == id) == 0) return false;
            Write(path, items);
            return true;
        }
    }

    /// <summary>Take every queued message of the context, oldest first, and leave the queue empty.</summary>
    public IReadOnlyList<OrchestratorChatFollowUp> TakeAll(string watchPath, OrchestratorContextKey context)
    {
        lock (_gate)
        {
            var path = PathFor(watchPath, context);
            var items = Read(path);
            if (items.Count > 0) Write(path, []);
            return items;
        }
    }

    /// <summary>Put taken messages back in front of anything queued since, when their turn could not start.</summary>
    public void Restore(string watchPath, OrchestratorContextKey context, IReadOnlyList<OrchestratorChatFollowUp> taken)
    {
        if (taken.Count == 0) return;
        lock (_gate)
        {
            var path = PathFor(watchPath, context);
            var current = Read(path);
            Write(path, taken.Concat(current.Where(item => taken.All(old => old.Id != item.Id))).ToList());
        }
    }

    /// <summary>Restore a refused steering message in its original queue order.</summary>
    internal void RestoreSteering(string watchPath, OrchestratorContextKey context, OrchestratorChatFollowUp item)
    {
        lock (_gate)
        {
            var path = PathFor(watchPath, context);
            var current = Read(path);
            if (current.Any(existing => existing.Id == item.Id)) return;
            Write(path, current.Append(item).OrderBy(message => message.QueuedAt).ToArray());
        }
    }

    internal static string PathFor(string watchPath, OrchestratorContextKey context) =>
        Path.Combine(watchPath, ".orchestrator", "chat-follow-ups", context.Encode() + ".json");

    private IReadOnlyList<OrchestratorChatFollowUp> Read(string path)
    {
        if (!File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<OrchestratorChatFollowUp>>(File.ReadAllText(path), Json) ?? [];
        }
        catch (JsonException exception)
        {
            // Writes are atomic, so this is a hand-edited or foreign file. It
            // is kept on disk until the next queue write replaces it.
            logger.LogWarning(exception, "Unreadable chat follow-up queue {Path}; treating it as empty", path);
            return [];
        }
    }

    private static void Write(string path, IReadOnlyList<OrchestratorChatFollowUp> items) =>
        AtomicFilePublication.Replace(path, ParentDirectoryPolicy.Create,
            stream => JsonSerializer.Serialize(stream, items, Json));
}

/// <summary>
/// Composes the prompt text of a follow-up turn. Several queued messages
/// become one turn; Send now adds what the stopped turn already produced.
/// </summary>
internal static class OrchestratorChatFollowUpPrompt
{
    /// <summary>
    /// One send body for the queued messages, oldest first: the texts joined
    /// by blank lines, every attachment, and the latest message's model,
    /// thinking level, navigation context and context envelope. The latest
    /// question answer (CH-9) is kept, so a queued option click still records it.
    /// </summary>
    internal static SendOrchestratorChatRequest Combine(IReadOnlyList<OrchestratorChatFollowUp> items)
    {
        var latest = items[^1].Request;
        return latest with
        {
            Text = string.Join("\n\n", items.Select(item => item.Request.Text.Trim())),
            Attachments = CombinedAttachments(items),
            Answer = LatestAnswer(items),
        };
    }

    /// <summary>
    /// Send now: the partial answer and finished steps of the stopped turn,
    /// the other messages still queued for the context, then the new message.
    /// </summary>
    internal static SendOrchestratorChatRequest SendNow(
        OrchestratorChatFollowUp sendNow,
        IReadOnlyList<OrchestratorChatFollowUp> otherQueued,
        string? partialAnswer,
        IReadOnlyList<OrchestratorChatTurnEvent> finishedSteps)
    {
        var lines = new List<string>
        {
            "I stopped your previous answer to send this message now.",
            "",
            "Your answer before the stop:",
            string.IsNullOrWhiteSpace(partialAnswer) ? "(no answer text yet)" : partialAnswer.Trim(),
            "",
            "Steps you finished before the stop:",
        };
        if (finishedSteps.Count == 0)
            lines.Add("(none)");
        else
            lines.AddRange(finishedSteps.Select(step => step.Status == OrchestratorChatTurnStatus.Failed
                ? $"- {step.Label} (failed)"
                : $"- {step.Label}"));
        if (otherQueued.Count > 0)
        {
            lines.Add("");
            lines.Add("Messages I queued while you worked:");
            lines.AddRange(otherQueued.Select(item => item.Request.Text.Trim()));
        }
        lines.Add("");
        lines.Add("New message:");
        lines.Add(sendNow.Request.Text.Trim());
        var all = otherQueued.Append(sendNow).ToList();
        return sendNow.Request with
        {
            Text = string.Join("\n", lines),
            Attachments = CombinedAttachments(all),
            Answer = LatestAnswer(all),
        };
    }

    private static ChatQuestionAnswer? LatestAnswer(IReadOnlyList<OrchestratorChatFollowUp> items)
        => items.Select(item => item.Request.Answer).LastOrDefault(answer => answer is not null);

    private static List<OrchestratorChatAttachment>? CombinedAttachments(IReadOnlyList<OrchestratorChatFollowUp> items)
    {
        var attachments = items.SelectMany(item => item.Request.Attachments ?? []).ToList();
        return attachments.Count == 0 ? null : attachments;
    }
}
