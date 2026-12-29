namespace AgentStudio.TestRuns;

internal sealed record FindingChange(FindingNotes Notes, bool CreateCard = false);

internal static class FindingPolicy
{
    internal static bool Valid(UpdateFindingRequest request) => request.Action switch
    {
        "take" or "card" => true,
        "cause" => !string.IsNullOrWhiteSpace(request.Cause) && request.Cause.Length <= 2000,
        _ => false,
    };

    // Decide against the latest notes under the store writer lock, before any card publication.
    internal static FindingChange? Decide(FindingNotes notes, UpdateFindingRequest request, string name)
        => request.Action switch
        {
            "take" when notes.TakenBy is null || notes.TakenBy == name => new(notes with { TakenBy = name }),
            "take" => null,
            "cause" => new(notes with { Cause = request.Cause!.Trim() }),
            "card" => new(notes, CreateCard: notes.Card is null),
            _ => throw new ArgumentOutOfRangeException(nameof(request)),
        };

    internal static (string Judgment, bool Open) Judge(TaskInfo? card, FailureFacts facts)
    {
        if (HasRepairEvidence(card, facts)) return ("Real fault", false);
        return (facts.SameCommitPass ? "Flaky" : "Not decided", true);
    }

    private static bool HasRepairEvidence(TaskInfo? card, FailureFacts facts)
    {
        if (card is null || card.State is not (TaskStates.Completed or TaskStates.Archive)
            || facts.LastPass is not { } pass || pass <= facts.LastRed) return false;
        return card.IntegrationRecords.Any(item => item.Classification == IntegrationRecordClasses.IntegratedVerified
            && item.AcceptedAtUtc > facts.LastRed && item.AcceptedAtUtc <= pass)
            || card.Commits.Any(commit => commit.At > facts.LastRed && commit.At <= pass);
    }
}
