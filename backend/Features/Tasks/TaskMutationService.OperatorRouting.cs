using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>The route of one card: CLI, model, thinking level and pin mode.</summary>
public sealed record CardRouteValue(string CliType, string? Model, string? ThinkingLevel, string PinMode);

public enum CardRouteWriteStatus { Applied, NotFound, Running, Refused }

/// <summary>The outcome of one card route write; <c>From</c> and <c>To</c> are set when it applied.</summary>
public sealed record CardRouteWrite(CardRouteWriteStatus Status, CardRouteValue? From = null, CardRouteValue? To = null);

public enum PromptAppendStatus { Appended, AlreadyPresent, NotFound }

/// <summary>The outcome of one prompt append; the brief versions are set when it appended.</summary>
public sealed record PromptAppendResult(PromptAppendStatus Status, string? Marker = null);

public partial class TaskMutationService
{
    private readonly object _promptAppendLock = new();

    /// <summary>
    /// AGT-4746: sets the card's whole route in one write under the routing
    /// fence and records it on the card timeline. A running card (leased,
    /// picked up or in a running phase) is refused; a run already admitted
    /// keeps the route it started with.
    /// </summary>
    public CardRouteWrite SetJobRoute(string jobId, string cliType, string? model, string? thinkingLevel,
        string pinMode, string? watchPath = null, string? actor = null)
    {
        var known = _scanner.FindJob(jobId, watchPath);
        if (known is null) return new(CardRouteWriteStatus.NotFound);
        return WithRoutingCard(known, (current, _, busy) =>
        {
            if (busy) return new CardRouteWrite(CardRouteWriteStatus.Running);
            var cli = CliTypes.Normalize(cliType);
            var normalizedModel = pinMode == "auto" ? null : ModelMetadataRegistry.NormalizeForCli(cli, model);
            var level = pinMode == "auto" ? null : ModelMetadataRegistry.ResolveThinkingLevel(cli, normalizedModel, thinkingLevel);
            var from = new CardRouteValue(current.CliType, current.Model, current.ThinkingLevel, current.PinMode);
            var fields = new Dictionary<string, object>
            {
                ["cliType"] = cli,
                ["agent"] = cli,
                ["model"] = normalizedModel ?? "",
                ["modelExplicit"] = pinMode != "auto" && !string.IsNullOrWhiteSpace(model),
                ["thinkingLevel"] = level ?? "",
                ["thinkingLevelExplicit"] = pinMode != "auto" && !string.IsNullOrWhiteSpace(thinkingLevel),
                ["pinMode"] = pinMode,
                ["nextRoundRouteSetAt"] = DateTime.UtcNow,
            };
            if (pinMode == "auto")
            {
                fields["preferenceModel"] = "";
                fields["preferenceThinkingLevel"] = "";
                fields["preferenceExpiresAt"] = DateTime.UnixEpoch;
            }
            // A new CLI cannot resume the previous CLI's session.
            if (!string.Equals(cli, current.CliType, StringComparison.OrdinalIgnoreCase)) fields["sessionName"] = "";
            if (!WriteRouteWithSessionChoice(current, cli, fields)) return new CardRouteWrite(CardRouteWriteStatus.Refused);
            var to = new CardRouteValue(cli, normalizedModel, level, pinMode);
            AppendModelChangeMarker(current, ModelMetadataRegistry.NormalizeForCli(from.CliType, from.Model), normalizedModel);
            _timeline?.Append(current.FolderPath, TimelineEventKinds.RouteChanged, actor ?? TimelineActors.System,
                $"Route changed from {Describe(from)} to {Describe(to)}.",
                details: new Dictionary<string, string>
                {
                    ["fromCliType"] = from.CliType,
                    ["toCliType"] = to.CliType,
                    ["fromModel"] = from.Model ?? "",
                    ["toModel"] = to.Model ?? "",
                    ["fromThinkingLevel"] = from.ThinkingLevel ?? "",
                    ["toThinkingLevel"] = to.ThinkingLevel ?? "",
                    ["fromPinMode"] = from.PinMode,
                    ["toPinMode"] = to.PinMode,
                });
            RoutingUpdated(current);
            return new CardRouteWrite(CardRouteWriteStatus.Applied, from, to);
        }, new CardRouteWrite(CardRouteWriteStatus.Refused));

        static string Describe(CardRouteValue route)
            => $"{route.CliType}/{(string.IsNullOrWhiteSpace(route.Model) ? "default" : route.Model)}/"
               + $"{(string.IsNullOrWhiteSpace(route.ThinkingLevel) ? "default" : route.ThinkingLevel)} ({route.PinMode})";
    }

    /// <summary>
    /// AGT-5633: writes the route and makes the next run start fresh when the
    /// route leaves the provider of the card's last session. The reason is saved
    /// first and withdrawn when the route write fails, so a stored route never
    /// lacks it. A route back to the session's provider withdraws it as well.
    /// </summary>
    private bool WriteRouteWithSessionChoice(TaskInfo card, string cli, Dictionary<string, object> fields)
    {
        var pending = SessionContinuationLedgerStore.PeekFreshReason(card.FolderPath);
        var leavesSession = CodingSelectionCalls.LastSessionRoute(card) is { } session
            && !string.Equals(CliTypes.Normalize(session.SessionCli), cli, StringComparison.OrdinalIgnoreCase);
        // Another pending reason already starts the next run fresh and keeps its own meaning.
        var saved = leavesSession && pending is null;
        if (saved)
            SessionContinuationLedgerStore.SaveFreshReason(card.FolderPath,
                SessionContinuationLedgerStore.RouteProviderChangedReason);
        var written = false;
        try
        {
            written = WriteRoutingFields(card, fields);
        }
        finally
        {
            var obsolete = written
                ? !leavesSession && pending == SessionContinuationLedgerStore.RouteProviderChangedReason
                : saved;
            if (obsolete) SessionContinuationLedgerStore.ConsumeFreshReason(card.FolderPath);
        }
        return written;
    }

    /// <summary>
    /// AGT-4746: appends a section to the card's <c>prompt.md</c> unless the
    /// prompt already holds the section's first non-blank line as a line of
    /// its own, so a repeated append changes nothing. The write goes through
    /// <see cref="UpdateJobFile"/>, which records the brief change on the
    /// card timeline. The caller refuses a running card first.
    /// </summary>
    public PromptAppendResult AppendPromptSection(string jobId, string section, string? watchPath = null, string? actor = null)
    {
        var marker = PromptSectionMarker(section);
        if (marker is null) throw new ArgumentException("The section is empty.", nameof(section));
        lock (_promptAppendLock)
        {
            var info = _scanner.FindJob(jobId, watchPath);
            if (info is null) return new(PromptAppendStatus.NotFound);
            var path = Path.Combine(info.FolderPath, "prompt.md");
            var prompt = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
            if (prompt.Split('\n').Any(line => string.Equals(line.Trim(), marker, StringComparison.Ordinal)))
                return new(PromptAppendStatus.AlreadyPresent, marker);
            var body = section.Replace("\r\n", "\n").Trim('\n').TrimEnd() + "\n";
            var updated = string.IsNullOrWhiteSpace(prompt) ? body : prompt.TrimEnd() + "\n\n" + body;
            return UpdateJobFile(jobId, "prompt.md", updated, watchPath, actor)
                ? new(PromptAppendStatus.Appended, marker) : new(PromptAppendStatus.NotFound);
        }
    }

    /// <summary>
    /// AGT-5556: writes the block between <paramref name="start"/> and
    /// <paramref name="end"/> into the card's <c>prompt.md</c>. A block with
    /// the same markers is replaced in place, so the brief holds it once.
    /// <paramref name="block"/> includes both markers. False when the card is gone.
    /// </summary>
    internal bool WritePromptBlock(string jobId, string start, string end, string block, string? watchPath, string? actor)
    {
        lock (_promptAppendLock)
        {
            if (_scanner.FindJob(jobId, watchPath) is not { } info) return false;
            var path = Path.Combine(info.FolderPath, "prompt.md");
            var prompt = File.Exists(path) ? File.ReadAllText(path).Replace("\r\n", "\n") : string.Empty;
            var from = prompt.IndexOf(start, StringComparison.Ordinal);
            var to = from < 0 ? -1 : prompt.IndexOf(end, from, StringComparison.Ordinal);
            var updated = to >= 0 ? prompt[..from] + block + prompt[(to + end.Length)..]
                : string.IsNullOrWhiteSpace(prompt) ? block + "\n" : prompt.TrimEnd() + "\n\n" + block + "\n";
            return updated == prompt || UpdateJobFile(jobId, "prompt.md", updated, watchPath, actor);
        }
    }

    /// <summary>The first non-blank line of a section, trimmed; null for an empty section.</summary>
    public static string? PromptSectionMarker(string? section)
        => section?.Replace("\r\n", "\n").Split('\n').Select(line => line.Trim())
            .FirstOrDefault(line => line.Length > 0);
}
