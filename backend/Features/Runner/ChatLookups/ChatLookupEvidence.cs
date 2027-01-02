using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.Goals;
using AgentStudio.Orchestrator;
using AgentStudio.Projects;
using AgentStudio.Prompts;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;
using AgentStudio.Review;

namespace AgentStudio.Runner;

/// <summary>
/// The Studio facts a lookup reads live (AGT-5519): the project's cards, the cards the question
/// names, its goals and its Runner host. A Runner has the checkout but not these stores, so they
/// travel in the prompt; documents are read from the checkout. Each part is bounded, and a part
/// that cannot be read says so instead of being left out.
/// </summary>
public sealed partial class ChatLookupEvidence(TaskScannerService scanner, GoalService goals,
    ProjectSettingsService settings, V1ReviewExecutorRegistry hosts, ILogger<ChatLookupEvidence> logger)
{
    internal const int MaxNamedCards = 3;
    private const int CardListLength = 6_000, GoalListLength = 2_500, CardPartTokens = 1_800;

    /// <summary>The project's cards, archive included, after any pending folder change is read.</summary>
    internal IReadOnlyList<TaskInfo> Cards(string watchPath) =>
        scanner.ScanAllJobsWithArchiveForBackgroundIndex()
            .Where(card => !card.Fixture && WatchPathComparison.PathsEqual(card.WatchPath, watchPath)).ToArray();

    internal string Read(string projectName, string watchPath, StartChatLookupRequest request,
        ProjectRecord project, TeamMemberActivationV1 member, DateTime now)
    {
        var text = new StringBuilder();
        text.AppendLf($"Read at {now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC.");
        var cards = new Lazy<IReadOnlyList<TaskInfo>>(() => Cards(watchPath));
        Part("CARDS", () => CardList(cards.Value));
        Part("CARDS THE QUESTION NAMES", () => NamedCards(cards.Value, watchPath, request));
        Part("GOALS", () => GoalList(project, member));
        Part("RUNNER HOST", () => Host(projectName, now));
        return text.ToString();

        void Part(string heading, Func<string> read)
        {
            string content;
            try { content = read(); }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "chat_lookup_evidence_unavailable project={Project} part={Part}", projectName, heading);
                content = "This part could not be read. Do not answer from it.";
            }
            text.AppendLf($"--- {heading} ---").AppendLf(content.TrimEnd());
        }
    }

    internal static string CardList(IReadOnlyList<TaskInfo> cards)
    {
        if (cards.Count == 0) return "The project has no cards.";
        var text = new StringBuilder();
        text.AppendLf("Per lane: " + string.Join(", ", cards.GroupBy(card => card.State)
            .OrderBy(lane => lane.Key, StringComparer.Ordinal).Select(lane => $"{lane.Key} {lane.Count()}")));
        var listed = 0;
        foreach (var card in cards.OrderBy(card => card.State is TaskStates.Backlog or TaskStates.Completed or TaskStates.Archive ? 1 : 0)
                     .ThenByDescending(card => card.EnteredLaneAt))
        {
            var line = $"{card.Key ?? card.Id} | {card.State} since {card.EnteredLaneAt:yyyy-MM-dd HH:mm} | {OneLine(card.Title, 160)}";
            if (text.Length + line.Length > CardListLength) break;
            text.AppendLf(line);
            listed++;
        }
        if (listed < cards.Count) text.AppendLf($"{cards.Count - listed} older or closed cards are not listed.");
        return text.ToString();
    }

    private string NamedCards(IReadOnlyList<TaskInfo> cards, string watchPath, StartChatLookupRequest request)
    {
        var named = NamedKeys(request);
        if (named.Count == 0) return "None.";
        var text = new StringBuilder();
        foreach (var key in named)
        {
            var card = cards.FirstOrDefault(item => key.Equals(item.Key, StringComparison.OrdinalIgnoreCase));
            var detail = card is null ? null : scanner.GetJobDetail(card.Id, watchPath);
            if (detail is null)
            {
                text.AppendLf($"{key}: this project has no such card.");
                continue;
            }
            text.AppendLf($"{key} | {detail.Info.State} | {OneLine(detail.Info.Title, 300)}");
            if (!string.IsNullOrWhiteSpace(detail.PromptMarkdown))
                text.AppendLf(OrchestratorTaskPromptContextComposer.RenderBoundedBlock($"{key} prompt.md", detail.PromptMarkdown, CardPartTokens));
            if (!string.IsNullOrWhiteSpace(detail.StatusMarkdown))
                text.AppendLf(OrchestratorTaskPromptContextComposer.RenderBoundedBlock($"{key} status.md", detail.StatusMarkdown, CardPartTokens));
        }
        return text.ToString();
    }

    /// <summary>Card keys in the question first, then in the place and the latest utterances.</summary>
    internal static IReadOnlyList<string> NamedKeys(StartChatLookupRequest request) =>
        new[] { request.Question, request.Place?.PageRef, request.Place?.PageTitle }
            .Concat((request.Recent ?? []).Reverse().Select(item => item?.Text))
            .SelectMany(text => CardMention().Matches(text ?? "").Select(match => match.Value.ToUpperInvariant()))
            .Distinct(StringComparer.Ordinal).Take(MaxNamedCards).ToArray();

    private string GoalList(ProjectRecord project, TeamMemberActivationV1 member)
    {
        var text = new StringBuilder();
        var omitted = 0;
        foreach (var goal in (goals.ListForOrdering(project.Id)?.Items ?? []).Where(goal => !GoalService.IsProposalOnly(goal)
                     && TeamMemberGroundsPolicy.PathAllowed(member, goal.Path)
                     && TeamMemberGroundsPolicy.PathAllowed(member, $"{GoalService.Folder}/{goal.Key}.json")))
        {
            var line = $"{goal.Key} | {goal.State} | {OneLine(goal.Title, 160)} | target {goal.TargetDate ?? "none"} | {goal.Path}";
            if (text.Length + line.Length > GoalListLength) omitted++;
            else text.AppendLf(line);
        }
        if (omitted > 0) text.AppendLf($"{omitted} more goals are not listed.");
        return text.Length == 0 ? "The project has no goals." : text.ToString();
    }

    private string Host(string projectName, DateTime now)
    {
        var assigned = settings.Get(projectName);
        if (!assigned.RemoteExecutionEnabled || string.IsNullOrWhiteSpace(assigned.ExecutionRunner))
            return "No Runner is assigned to this project.";
        var host = hosts.ListCapabilitySnapshots().FirstOrDefault(snapshot =>
            string.Equals(snapshot.RunnerId, assigned.ExecutionRunner, StringComparison.OrdinalIgnoreCase)
            || string.Equals(snapshot.Name, assigned.ExecutionRunner, StringComparison.OrdinalIgnoreCase));
        if (host is null) return $"{assigned.ExecutionRunner} is assigned and has not reported.";
        var text = new StringBuilder();
        text.AppendLf($"{host.Name} | {host.Status} | last seen {Age(host.LastSeenAt)} | admission {host.HostAdmission.AdmissionState}");
        if ((host.HostAdmission.OperatorDrainReason ?? host.HostAdmission.AutomaticDrainReason) is { } reason)
            text.AppendLf($"Drain reason: {OneLine(reason, 300)}");
        if (host.Telemetry is { } telemetry)
            text.AppendLf(string.Create(CultureInfo.InvariantCulture,
                $"Measured {Age(telemetry.ObservedAt)}: {telemetry.ActiveSlots} active slots, CPU {telemetry.CpuPercent:0}%, load {telemetry.Load1:0.0} on {telemetry.CpuCores} cores, memory {Gigabytes(telemetry.MemoryUsedBytes)} of {Gigabytes(telemetry.MemoryTotalBytes)}, disk free {Gigabytes(telemetry.DiskFreeBytes)} of {Gigabytes(telemetry.DiskTotalBytes)}"));
        else text.AppendLf("The host sent no measurements.");
        return text.ToString();

        string Age(DateTime at) => $"{Math.Max(0, (int)(now - at).TotalSeconds)} s ago";
        static string Gigabytes(long? bytes) => bytes is { } value
            ? string.Create(CultureInfo.InvariantCulture, $"{value / 1_073_741_824d:0.0} GB") : "unknown";
    }

    private static string OneLine(string? text, int limit)
    {
        var line = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > limit ? line[..limit].TrimEnd() + "..." : line;
    }

    [GeneratedRegex(@"(?<![\w-])[A-Za-z][A-Za-z0-9]{1,5}-[0-9]+(?![\w-])", RegexOptions.CultureInvariant)]
    private static partial Regex CardMention();
}
