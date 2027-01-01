using System.Collections.Concurrent;
using System.Globalization;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;

namespace AgentStudio.Goals;

/// <summary>
/// AGT-5281: collects the paused Outcomes of a project as <see cref="GoalPaused"/>
/// facts for the pickup rule and returns that rule's decision for a card. The
/// goals of a project are read once per dispatch pass: a read serves every card
/// and every pickup path for <see cref="PassLifetime"/>, so a resumed goal frees
/// its cards within seconds. Only a Ready card that names a goal causes a read, and
/// the read takes the published data snapshot, so board and status reads start no Git.
/// </summary>
public sealed class GoalPauseReader
{
    internal static readonly TimeSpan PassLifetime = TimeSpan.FromSeconds(5);

    private readonly Func<string, IReadOnlyList<PausedOutcome>> _read;
    private readonly TimeProvider _clock;
    private readonly ILogger<GoalPauseReader>? _logger;
    private readonly ConcurrentDictionary<string, (DateTimeOffset ReadAt, IReadOnlyList<GoalPaused> Paused)> _passes =
        new(StringComparer.OrdinalIgnoreCase);

    public GoalPauseReader(GoalService goals, TimeProvider? clock = null, ILogger<GoalPauseReader>? logger = null)
        : this(goals.PausedOutcomes, clock, logger)
    {
    }

    internal GoalPauseReader(Func<string, IReadOnlyList<PausedOutcome>> read, TimeProvider? clock = null,
        ILogger<GoalPauseReader>? logger = null)
    {
        _read = read;
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>The pickup decision for <paramref name="task"/>; a card outside Ready is never held.</summary>
    public GoalPickupDecision Decide(TaskInfo task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var inPickupLane = task.State == TaskStates.Ready;
        var paused = inPickupLane && !string.IsNullOrWhiteSpace(task.Goal?.Key)
            ? Paused(task.ProjectName)
            : [];
        return MonolithTransitionAdapter.GoalPickup(
            new GoalPickupFacts(task.Key ?? task.Id, task.Goal?.Key, inPickupLane, paused));
    }

    /// <summary>The paused Outcomes of <paramref name="projectName"/> in the current pass.</summary>
    public IReadOnlyList<GoalPaused> Paused(string? projectName)
    {
        if (string.IsNullOrWhiteSpace(projectName)) return [];
        var now = _clock.GetUtcNow();
        if (_passes.TryGetValue(projectName, out var pass) && now - pass.ReadAt < PassLifetime) return pass.Paused;
        var paused = Read(projectName);
        _passes[projectName] = (now, paused);
        return paused;
    }

    // An unreadable or warming data snapshot holds no card: holding every
    // goal-linked card on a transient read error would stop work the owner
    // never paused. The next pass reads again.
    private IReadOnlyList<GoalPaused> Read(string projectName)
    {
        try
        {
            return _read(projectName)
                .Select(goal => new GoalPaused(goal.Key, PausedAt(goal.PausedAt), PausedUntil(goal.PausedUntil)))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                       or System.Text.Json.JsonException or InvalidOperationException)
        {
            _logger?.LogWarning(ex, "goal-pause-read-failed project={Project}", projectName);
            return [];
        }
    }

    private static DateTimeOffset? PausedAt(string? at) =>
        DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var pausedAt)
            ? pausedAt
            : null;

    private static DateOnly? PausedUntil(string? date) =>
        DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var until)
            ? until
            : null;
}
