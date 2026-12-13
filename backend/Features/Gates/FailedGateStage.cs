namespace AgentStudio.Gates;

/// <summary>
/// The project-declared execution stage that turned a gate red, and the
/// command that ran for it. Build-failure follow-ups name this stage and
/// command instead of fixed Studio commands (REV-5, PRE-42). A gate whose
/// red step ran no declared stage yields no value, and the follow-up keeps
/// its previous text.
/// </summary>
public sealed record FailedGateStage(string Name, string Command)
{
    /// <summary>The sentence that names the stage and its reproduction command.</summary>
    public string Sentence => $"The stage `{Name}` failed. Run `{Command}` to reproduce it. ";

    /// <summary>
    /// The last failed declared stage of the gate's own steps. The targeted
    /// flaky re-run repeats a planned step and is not counted; a stage that was
    /// refused, cancelled or never launched is no reproducible failure.
    /// </summary>
    public static FailedGateStage? From(IEnumerable<BuildTestGateProcessEvidence>? processes)
    {
        var failed = processes?.LastOrDefault(process => process.Phase != "flaky-rerun"
            && process.Stage is { DeclarationSource: not null, Outcome: GateStageOutcome.Failed }
            && !string.IsNullOrWhiteSpace(process.Stage.StageId)
            && !string.IsNullOrWhiteSpace(process.Command));
        return failed is null
            ? null
            : new(failed.Stage!.StageId, failed.Command.Trim());
    }

    public static FailedGateStage? From(BuildTestGateResult? result) => From(result?.Processes);
}
