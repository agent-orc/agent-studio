using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Deploy;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;

namespace AgentStudio.Operator;

internal static class NowHealthStates
{
    public const string Good = "good";
    public const string Slow = "slow";
    public const string Broken = "broken";
}

internal static class NowSteps
{
    public const string Coding = "coding";
    public const string Review = "review";
    public const string Merge = "merge";
    /// <summary>Only on the card page (AGT-5587); running work never has it.</summary>
    public const string Finished = "finished";
}

/// <summary>The active card with the facts that tell its step.</summary>
internal sealed record NowCardFacts(TaskInfo Task, string Project, TaskLiveStatus? Live, PipelineExecutionRecord? Execution);

/// <summary>What the coding hosts of the installation can take now.</summary>
/// <param name="Registered">Coding hosts that ever registered; zero on an installation that codes locally.</param>
/// <param name="Usable">Registered hosts with a fresh heartbeat.</param>
/// <param name="Closed">Usable hosts that admit no new card.</param>
/// <param name="Overloaded">Usable hosts whose load or memory gate is closed.</param>
internal sealed record NowHostFacts(int Registered, int Usable, int Closed, int Overloaded);

/// <summary>Pure rules of the phone's Now page: steps, day boundaries, plain sentences and the size limit.</summary>
internal static partial class OperatorNowProjection
{
    public const int MaxRunning = 20;
    public const int MaxProblems = 3;
    public const int DayCount = 7;
    public const int MaxSureness = 10;
    /// <summary>The answer stays below 20 KB; the margin is spare.</summary>
    public const int MaxBytes = 19_500;

    /// <summary>A stall older than this no longer says that the Studio is slow now.</summary>
    public static readonly TimeSpan StallWindow = TimeSpan.FromMinutes(5);

    private const string HostsPage = "#/workspace/settings/environment";
    private const string UsagePage = "#/workspace/settings/tokens";
    private const string OperationsPage = "#/workspace/settings/operations";
    private const string DecisionsPage = "#/decisions";

    /// <summary>Phases of a coding card that waits for an answer, a quota or a restart.</summary>
    private static readonly HashSet<string> WaitingPhases = new(StringComparer.OrdinalIgnoreCase)
    {
        LifecyclePhases.SteerPending, LifecyclePhases.QuotaWaiting, LifecyclePhases.LoopWaiting, LifecyclePhases.ExecutionStalled,
    };

    // ---- Cards ------------------------------------------------------------

    /// <summary>The card as running work, or null when nobody works on it now.</summary>
    public static NowRunningCard? Running(NowCardFacts card, DateTime now)
    {
        var (task, _, live, execution) = card;
        var entered = task.EnteredLaneAt == default ? (DateTime?)null : Utc(task.EnteredLaneAt);
        if (task.OperatorPark is not null) return null;
        if (task.State == TaskStates.Progress)
            return task.SteerPendingSince is not null || task.QuotaWait is not null || task.CauseWait is not null
                || WaitingPhases.Contains(task.Phase ?? "")
                ? null : Card(card, now, [new(NowSteps.Coding, entered, null)]);
        if (task.State != TaskStates.AutoReview) return null;

        var active = live?.ActiveStep;
        var queue = live?.Queue;
        var merging = active is not null ? PipelineCatalogue.GitStepIds.Contains(active.StepId)
            : queue is { State: TaskLiveQueueStates.Integration, ReasonCode: null };
        if (active is null && !merging && queue?.State != TaskLiveQueueStates.Reviewing) return null;

        var core = execution?.Steps.LastOrDefault(step => step.Kind == StepKind.Core);
        var coding = new NowStep(NowSteps.Coding, Utc(core?.StartedAt), Earlier(Utc(core?.CompletedAt), entered) ?? entered);
        if (!merging)
            return Card(card, now, [coding, new(NowSteps.Review, Utc(active?.StartedAt ?? queue?.Since) ?? entered, null)]);
        // The merge begins when its step starts, or when the last review step ended.
        var reviewed = Utc(active?.StartedAt) ?? execution?.Steps
            .Where(step => step.Kind != StepKind.Core && !PipelineCatalogue.GitStepIds.Contains(step.StepId))
            .Select(step => Utc(step.CompletedAt)).Where(at => at >= entered).Max();
        return Card(card, now, [coding, new(NowSteps.Review, entered, reviewed), new(NowSteps.Merge, reviewed, null)]);
    }

    private static NowRunningCard Card(NowCardFacts card, DateTime now, IReadOnlyList<NowStep> steps)
        => new(CodingCapacityProjection.Key(card.Task), Plain(card.Task.Title), card.Project, steps[^1].Step,
            steps[^1].StartedAt is { } at ? Math.Max(0, (int)(now - at).TotalMinutes) : null, steps)
        {
            Summary = Plain(card.Task.Summary) is { Length: > 0 } summary ? summary : null,
        };

    /// <summary>Ready cards plus the active cards nobody works on now; parked cards wait for nobody.</summary>
    /// <param name="ready">Cards in Ready without the parked ones.</param>
    public static int Waiting(int ready, IReadOnlyCollection<TaskInfo> active, int running)
        => ready + active.Count(task => task.OperatorPark is null) - running;

    // ---- Days -------------------------------------------------------------

    /// <summary>The last seven local days with their UTC bounds, oldest first; a day has 23 or 25 hours at a clock change.</summary>
    public static IReadOnlyList<(DateOnly Date, DateTime StartUtc, DateTime EndUtc)> Days(DateTime nowUtc, TimeZoneInfo zone)
    {
        var today = TimeZoneInfo.ConvertTimeFromUtc(Utc(nowUtc), zone).Date;
        return Enumerable.Range(0, DayCount).Select(index => today.AddDays(index + 1 - DayCount))
            .Select(day => (DateOnly.FromDateTime(day), UsageCockpitProjection.ToUtc(day, zone),
                UsageCockpitProjection.ToUtc(day.AddDays(1), zone))).ToArray();
    }

    public static IReadOnlyList<NowDay> Finished(
        IReadOnlyList<(DateOnly Date, DateTime StartUtc, DateTime EndUtc)> days, IReadOnlyCollection<DateTime> completedAt)
        => days.Select(day => new NowDay(day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            completedAt.Count(at => at >= day.StartUtc && at < day.EndUtc))).ToArray();

    // ---- Health -----------------------------------------------------------

    public static bool Stalled(IEnumerable<DateTime> detectedAt, DateTime now) => detectedAt.Any(at => now - at <= StallWindow);

    public static NowHostFacts Hosts(DateTime now, IReadOnlyCollection<ClientIdentity> identities,
        IReadOnlyList<RunnerCapabilitySnapshotDto> snapshots)
    {
        var usable = CodingCapacityService.Hosts(now, identities, snapshots);
        var overloaded = snapshots.Where(host => host.Telemetry?.ClaimLoadGate is { State: "closed" })
            .Select(host => host.RunnerId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A host somebody drains or retires is not missed.
        var leaving = identities.Where(client => client.Kind == ClientIdentityKind.Retired || client.RetireRequestedAt is not null
            || client.DrainRequestedAt is not null).Select(client => client.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var registered = snapshots.Where(host => host.Capabilities.Any(capability => capability.Key == CapabilityProtocol.CodingExecutor))
            .Select(host => host.RunnerId).Concat(usable.Select(host => host.Id))
            .Where(id => !leaving.Contains(id)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return new(registered, usable.Length, usable.Count(host => host.AdmissionBlocks.Count > 0),
            usable.Count(host => overloaded.Contains(host.Id)));
    }

    public static NowHealth Health(IEnumerable<OperatorAttentionItem> attention, NowHostFacts? hosts,
        bool stalled, int ready, Func<string, string> projectName)
    {
        var problems = new List<(int Rank, NowProblem Problem)>();
        void Add(int rank, string level, string text, string target)
        {
            if (problems.All(row => row.Problem.Text != text)) problems.Add((rank, new(level, text, target)));
        }

        if (hosts is { Registered: > 0 } && ready > 0)
        {
            if (hosts.Usable == 0)
                Add(0, NowHealthStates.Broken, "New cards wait: no server is connected.", HostsPage);
            else if (hosts.Overloaded == hosts.Usable)
                Add(20, NowHealthStates.Slow, "New cards wait: the server is busy.", HostsPage);
            else if (hosts.Closed == hosts.Usable)
                Add(20, NowHealthStates.Slow, "New cards wait: the server takes no new work right now.", HostsPage);
        }
        var cardsWait = problems.Count > 0;
        if (stalled) Add(21, NowHealthStates.Slow, "The Studio answers slowly right now.", OperationsPage);
        foreach (var item in attention)
        {
            var project = item.Project is { } name ? Cut(projectName(name), 60) : null;
            switch (item.Type)
            {
                case OperatorDecisionTypes.EnvironmentIncidentOpen:
                    Add(1, NowHealthStates.Broken, project is null ? "An app is not reachable."
                        : $"An app of {project} is not reachable.",
                        item.CardKey is { } card ? "#/tasks/" + Uri.EscapeDataString(card) : DecisionsPage);
                    break;
                case OperatorDecisionTypes.ServerCheckoutDamaged:
                    Add(2, NowHealthStates.Broken, project is null ? "The code on the server is damaged."
                        : $"The code of {project} on the server is damaged.", DecisionsPage);
                    break;
                case OperatorDecisionTypes.GateHostUnreachable:
                    Add(3, NowHealthStates.Broken, "Tests stand still: their server does not answer.", HostsPage);
                    break;
                case OperatorDecisionTypes.PostMergeRedIncident:
                    Add(4, NowHealthStates.Broken, project is null ? "The newest code fails its tests."
                        : $"The newest code of {project} fails its tests.", DecisionsPage);
                    break;
                case OperatorDecisionTypes.PushBlocked:
                    Add(22, NowHealthStates.Slow, "Finished work waits: it could not be saved to the code store.", DecisionsPage);
                    break;
                case OperatorDecisionTypes.BatchGateStuck or OperatorDecisionTypes.BatchRunningWithoutGate:
                    Add(23, NowHealthStates.Slow, "Finished work waits: its tests do not move on.", DecisionsPage);
                    break;
                case OperatorDecisionTypes.ProgressIdleWithReady when !cardsWait:
                    Add(24, NowHealthStates.Slow, "New cards wait: nobody picks them up.", HostsPage);
                    break;
                case OperatorDecisionTypes.ReviewRetrySchedulerStalled:
                    Add(25, NowHealthStates.Slow, "Reviews wait: a stopped review does not start again.", DecisionsPage);
                    break;
                case OperatorDecisionTypes.BackendStalled when !cardsWait:
                    Add(26, NowHealthStates.Slow, "A server needs attention.", HostsPage);
                    break;
                case OperatorDecisionTypes.HostDiskPressure:
                    Add(27, NowHealthStates.Slow, "A server has little free space left.", HostsPage);
                    break;
                // A card's own quota wait is not a problem of the Studio.
                case OperatorDecisionTypes.QuotaExhausted when item.CardKey is null:
                    Add(28, NowHealthStates.Slow, "An AI subscription is used up.", UsagePage);
                    break;
            }
        }
        var worst = problems.OrderBy(row => row.Rank).Select(row => row.Problem).Take(MaxProblems).ToArray();
        return new(worst.Length == 0 ? NowHealthStates.Good : worst[0].Level, worst);
    }

    // ---- Version and subscriptions ----------------------------------------

    public static NowVersion Version(InstanceDeployView? instance, string runningVersion, string runningCommit)
    {
        if (instance?.Live is not { } live) return new(VersionName(runningVersion, runningCommit), null, null);
        bool? healthy = instance.LatestRun is not { FromVersionRoute: false } run ? null
            : run.State == InstanceDeployStates.Running ? null
            : run.State == InstanceDeployStates.Succeeded ? true
            // A later attempt that failed before its server switch left this version alone.
            : run.TargetCommit != live.CommitSha && !run.Steps.Any(step => step.Kind == InstanceDeployStepKinds.ServerSwitch
                && step.State is InstanceDeployStates.Running or InstanceDeployStates.Failed);
        return new(VersionName(live.Version, live.CommitSha), Utc(live.LiveSinceUtc), healthy);
    }

    /// <summary>The version without the parts that are a commit hash; null when nothing else is left.</summary>
    internal static string? VersionName(string version, string commit)
    {
        var name = HashPart().Replace(version, match =>
        {
            var hash = match.Groups["hash"].Value;
            return commit.StartsWith(hash, StringComparison.OrdinalIgnoreCase) || hash.Any(char.IsAsciiLetter) ? "" : match.Value;
        }).Trim('-', '+', '.', '_', ' ');
        return name.Length == 0 || name.Equals("unknown", StringComparison.OrdinalIgnoreCase) ? null : Cut(name, 40);
    }

    /// <summary>
    /// Each provider with a current weekly reading. Several accounts or weekly
    /// windows of one provider answer with the one that is used most.
    /// </summary>
    public static IReadOnlyList<NowSubscription> Subscriptions(QuotaReport report, DateTime now)
        => report.Snapshots
            .Where(snapshot => snapshot.FetchedAt != default && snapshot.Error is null && !snapshot.Suspicious
                && now - snapshot.FetchedAt <= TimeSpan.FromSeconds(report.TtlSeconds))
            .SelectMany(snapshot => snapshot.Windows
                .Where(window => window.UsedPct is >= 0 && (window.ResetAt is null || window.ResetAt > now)
                    && QuotaWindowProjection.InferWindowLength(window.Label) == TimeSpan.FromDays(7))
                .Select(window => new NowSubscription(snapshot.CliType.ToLowerInvariant(),
                    Math.Round(window.UsedPct!.Value), Utc(window.ResetAt))))
            .GroupBy(row => row.Provider, StringComparer.Ordinal)
            .Select(group => group.MaxBy(row => row.UsedPercent)!)
            .OrderBy(row => row.Provider, StringComparer.Ordinal).ToArray();

    /// <summary>Recoveries a person has to decide; trivial metadata sidecars are left out, as in the Studio's status bar.</summary>
    public static int Recoveries(IEnumerable<PendingCrashRecovery> pending)
        => pending.Count(item => item.Classification != CrashRecoveryClassifications.Trivial);

    /// <summary>One row per target with quick changes, the least sure first; at most <see cref="MaxSureness"/>.</summary>
    public static IReadOnlyList<NowSureness> Sureness(IEnumerable<(string Project, QuickChangeFigureView? Figure)> projects)
        => projects.Where(row => row.Figure is not null)
            .SelectMany(row => row.Figure!.Targets.Select(target => new NowSureness(Cut(row.Project, 60), target.Name, target.Percent,
                target.Open, row.Figure.Rate?.Estimate == true, row.Figure.LastFullCheckAtUtc?.UtcDateTime, row.Figure.Rate?.CoveredDays)))
            .OrderBy(row => row.Percent ?? 100).ThenByDescending(row => row.Open)
            .ThenBy(row => row.Project, StringComparer.OrdinalIgnoreCase).Take(MaxSureness).ToArray();

    // ---- Text and size ----------------------------------------------------

    /// <summary>
    /// Shortens titles, names and summaries until the serialized answer fits.
    /// Characters outside ASCII take up to six bytes each, so a fixed character
    /// limit alone does not keep the size.
    /// </summary>
    public static OperatorNowResponse Fit(OperatorNowResponse response, JsonSerializerOptions json)
    {
        foreach (var (title, summary) in new[] { (120, 240), (100, 120), (80, 0), (40, 0), (20, 0) })
        {
            var fitted = response with
            {
                Running = response.Running?.Select(card => card with
                {
                    Title = Cut(card.Title, title), Project = Cut(card.Project, Math.Min(title, 60)),
                    Summary = summary == 0 || card.Summary is null ? null : Cut(card.Summary, summary),
                }).ToArray(),
            };
            if (JsonSerializer.SerializeToUtf8Bytes(fitted, json).Length <= MaxBytes) return fitted;
        }
        // Only oversized identifiers get here.
        return response with { Running = null, Unavailable = [.. response.Unavailable, "running"] };
    }

    /// <summary>One line without Markdown marks: links keep their text, code and emphasis lose their signs.</summary>
    internal static string Plain(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var plain = MarkdownLink().Replace(text, "${label}");
        plain = MarkdownLine().Replace(plain, "");
        plain = plain.Replace("**", "").Replace("__", "").Replace("`", "");
        return WhiteSpace().Replace(plain, " ").Trim();
    }

    internal static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        var length = max - 1;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length].TrimEnd() + "…";
    }

    private static DateTime Utc(DateTime value)
        => value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

    private static DateTime? Utc(DateTime? value) => value is { } at && at != default ? Utc(at) : null;

    private static DateTime? Earlier(DateTime? left, DateTime? right) => left < right ? left : right is null ? left : right;

    [GeneratedRegex(@"(?:^|[-+._])g?(?<hash>[0-9a-fA-F]{7,40})(?=$|[-+._])")]
    private static partial Regex HashPart();

    [GeneratedRegex(@"!?\[(?<label>[^\]]*)\]\([^)]*\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"^\s*(?:#{1,6}\s+|>\s?|[-*+]\s+)", RegexOptions.Multiline)]
    private static partial Regex MarkdownLine();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
