using AgentStudio.DecisionRecords;
using AgentStudio.Runner;

namespace AgentStudio.TeamMembers;

/// <summary>
/// A sampled run with the input it ran on, under the old version and under the new one. The judge sees
/// the input with the compared text left out, so the input does not tell it which version it holds.
/// </summary>
internal sealed record ChangeComparisonInput(string Run, string Kind, DateTime AtUtc, string? Cli, string Model,
    string? ThinkingLevel, string OldPrompt, string NewPrompt, string JudgeInput, long OutputTokens);

/// <summary>
/// AGT-4979, Do step 1: finds recent runs that used the old version of a prompt or skill and whose
/// inputs the Studio stores. Team member runs keep their assembled instructions and their grounds;
/// engine decision calls keep the prompt of their job beside the receipt. Coding runs with launch
/// references can be listed for comparison. Review and brief checks keep no stored inputs.
/// </summary>
internal sealed class ChangeComparisonCases(StudioDecisionStore decisions, TeamMemberSchedulingService scheduling,
    OrchestratorDecisionStore engine, IConfiguration configuration)
{
    /// <summary>Runs older than this are not recent; the version they used is usually long replaced.</summary>
    internal static readonly TimeSpan Window = TimeSpan.FromDays(90);

    internal const string LeftOut = "[The instruction text under comparison is left out here.]";

    private static readonly Dictionary<string, string> RunKindLabels = new(StringComparer.Ordinal)
    {
        [StudioComparisonCaseKinds.Coding] = "coding runs", ["review"] = "review decision calls", ["brief-check"] = "brief checks",
        [StudioComparisonCaseKinds.TeamMember] = "team member runs", [StudioComparisonCaseKinds.Engine] = "engine decision calls",
    };

    internal static string RunKind(string run) => run.IndexOf(':') is > 0 and var colon ? run[..colon] : run;

    internal static bool Replayable(string kind) =>
        kind is StudioComparisonCaseKinds.TeamMember or StudioComparisonCaseKinds.Engine;

    /// <summary>
    /// The newest eligible runs, at most <paramref name="limit"/>, or the reason why no comparison is
    /// possible. <paramref name="oldText"/> must appear in a run's stored input to be replaced.
    /// </summary>
    internal (IReadOnlyList<ChangeComparisonInput> Cases, string? Reason) Sample(StudioChange change, string oldText,
        string newText, int limit, DateTime now)
    {
        var noun = change.ObjectKind == StudioVersionKinds.Skill ? "skill" : "prompt";
        var reads = decisions.Reads(change.ObjectKind, change.ObjectId, now - Window);
        if (reads.Count == 0) return ([], $"No run in the last 90 days used this {noun}.");
        var kinds = reads.Select(read => RunKind(read.Run)).Distinct(StringComparer.Ordinal).ToArray();
        if (!kinds.Any(Replayable) && !reads.Any(read => RunKind(read.Run) == StudioComparisonCaseKinds.Coding
                && decisions.CodingInput(read.Run) is not null))
            return ([], $"This {noun} is used only by {Join(kinds.Select(kind => RunKindLabels.GetValueOrDefault(kind, kind + " runs")))}, " +
                "which keep no stored inputs.");
        var cases = new List<ChangeComparisonInput>();
        foreach (var read in reads)
        {
            if (cases.Count == limit) break;
            if (!read.Versions.Any(entry => entry.Kind == change.ObjectKind
                    && entry.Id == change.ObjectId && entry.Version == change.BeforeVersion)) continue;
            if (RunKind(read.Run) == StudioComparisonCaseKinds.Coding)
            {
                if (decisions.CodingInput(read.Run) is { } coding)
                    cases.Add(new(read.Run, StudioComparisonCaseKinds.Coding, read.AtUtc, coding.Cli,
                        coding.Model ?? "", coding.ThinkingLevel, "", "", "", 0));
                continue;
            }
            if (!Replayable(RunKind(read.Run)) || Load(read) is not { } input) continue;
            var (oldPrompt, newPrompt) = (input.Prompt, Replace(input.Prompt, oldText, newText));
            if (newPrompt is null) continue;
            cases.Add(new(read.Run, RunKind(read.Run), read.AtUtc, input.Cli, input.Model, input.ThinkingLevel,
                oldPrompt, newPrompt, Replace(oldPrompt, oldText, LeftOut)!, input.OutputTokens));
        }
        return cases.Count > 0 ? (cases, null)
            : ([], $"No run of the last 90 days that used the old version has stored inputs that contain its text.");
    }

    /// <summary>
    /// The input with the old version's text replaced by the new one, or null when the old text does
    /// not appear verbatim, for example a template whose slots were filled per run.
    /// </summary>
    internal static string? Replace(string input, string oldText, string newText)
    {
        var (from, to) = (oldText.TrimEnd('\r', '\n'), newText.TrimEnd('\r', '\n'));
        return from.Length > 0 && input.Contains(from, StringComparison.Ordinal)
            ? input.Replace(from, to, StringComparison.Ordinal) : null;
    }

    private sealed record StoredInput(string Prompt, string? Cli, string Model, string? ThinkingLevel, long OutputTokens);

    private StoredInput? Load(StudioObjectRead read) => RunKind(read.Run) switch
    {
        StudioComparisonCaseKinds.TeamMember => TeamMemberInput(read),
        StudioComparisonCaseKinds.Engine => EngineInput(read.Run),
        _ => null,
    };

    /// <summary>The instructions kept for the run's assembled prompt and the grounds stored at its claim.</summary>
    private StoredInput? TeamMemberInput(StudioObjectRead read)
    {
        var rest = read.Run[(StudioComparisonCaseKinds.TeamMember.Length + 1)..];
        if (rest.IndexOf(':') is not (> 0 and var colon)) return null;
        var (workspace, key) = (rest[..colon], rest[(colon + 1)..]);
        if (scheduling.Receipts(workspace).FirstOrDefault(receipt => receipt.Key == key) is not
            { State: TeamMemberOccurrenceStates.Completed, ClaimToken: { } token, Model: { } model } receipt) return null;
        var assembled = read.Versions.FirstOrDefault(entry => entry.Kind == StudioVersionKinds.Prompt
            && entry.Id.StartsWith(StudioVersionCapture.TeamMemberPrompt + ":", StringComparison.Ordinal));
        if (assembled is null || decisions.KeptVersion(assembled.Kind, assembled.Id, assembled.Version)?.Content is not { } instructions)
            return null;
        var grounds = TeamMemberOccurrenceService.LoadGrounds(configuration["TaskRepository"], token, receipt.GroundsDigest);
        return grounds is null ? null : new(instructions + TeamMemberOccurrenceService.PromptGrounds(grounds),
            receipt.CliType, receipt.ActualModel ?? model, receipt.ThinkingLevel, receipt.OutputTokens);
    }

    /// <summary>The prompt the receipt's job sent, on the route it ran.</summary>
    private StoredInput? EngineInput(string run)
    {
        var occurrence = run[(StudioComparisonCaseKinds.Engine.Length + 1)..];
        if (engine.ReceiptForOccurrence(occurrence) is not { } receipt || engine.CallPrompt(receipt) is not { } call) return null;
        return new(call.Prompt, call.Cli, receipt.Call.Model ?? call.Model, receipt.Call.ThinkingLevel ?? call.ThinkingLevel,
            receipt.Call.Tokens.Output);
    }

    private static string Join(IEnumerable<string> labels)
    {
        var all = labels.ToArray();
        return all.Length <= 1 ? string.Concat(all) : string.Join(", ", all[..^1]) + " and " + all[^1];
    }
}
