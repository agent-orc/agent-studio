namespace AgentStudio.Orchestrator;

/// <summary>
/// Checks the focus of a chat message against the card's own evidence (AGT-5860): the file is
/// changed by a commit of the card, the line exists in the file at that commit, and the picture
/// is one of the card's pictures. A focus that fails is refused, never dropped.
/// </summary>
public sealed class OrchestratorContextFocusResolver(
    TaskScannerService scanner, GitService git, ScreenshotIndexService pictures,
    GitCardFactReader gitFacts, ProjectSettingsService settings)
{
    internal ResolvedContextFocus? Resolve(OrchestratorContextEnvelope envelope, string? watchPath)
    {
        if (envelope.Focus is not { } focus) return null;
        if (focus.Kind == OrchestratorContextFocusKinds.Tab) return OrchestratorContextFocusPolicy.Tab(focus);

        var card = envelope.Scope.TaskKey is { } key ? scanner.GetJobDetail(key, watchPath)?.Info : null;
        if (card is null || !string.Equals(card.ProjectName, envelope.Scope.ProjectId, StringComparison.OrdinalIgnoreCase))
            throw OrchestratorContextFocusPolicy.Refused("card-not-found", "The card of this question was not found.");
        if (focus.Kind == OrchestratorContextFocusKinds.Picture)
            return OrchestratorContextFocusPolicy.Picture(focus,
                pictures.ListScreenshots(card).FirstOrDefault(item => string.Equals(item.RelativePath, focus.PictureId, StringComparison.Ordinal))
                ?? throw OrchestratorContextFocusPolicy.Refused("picture-not-in-card", $"The picture {focus.PictureId} does not belong to this card."));

        RequireFileOfCard(card, focus);
        if (focus.Kind == OrchestratorContextFocusKinds.File) return OrchestratorContextFocusPolicy.File(focus);

        var content = git.ResolveRepoRoot(card) is { } root ? git.GetFileAtCommit(root, focus.Commit!, focus.Path!) : null;
        if (content is null)
            throw OrchestratorContextFocusPolicy.Refused("file-not-at-commit",
                $"{focus.Path} does not exist at commit {OrchestratorContextFocusPolicy.Short(focus.Commit!)}.");
        if (content.Contains('\0'))
            throw OrchestratorContextFocusPolicy.Refused("file-not-text", $"{focus.Path} is not a text file, so it has no lines.");
        return OrchestratorContextFocusPolicy.Line(focus, content);
    }

    private void RequireFileOfCard(TaskInfo card, OrchestratorContextFocus focus)
    {
        var commits = (card.Commits.Count > 0 ? card.Commits : card.Commit is { } single ? [single] : []).Select(commit => commit.Sha).ToList();
        if (focus.Commit is { } sha && !commits.Contains(sha, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsAttributed(card, sha))
                throw OrchestratorContextFocusPolicy.Refused("commit-not-in-card",
                    $"The commit {OrchestratorContextFocusPolicy.Short(sha)} does not belong to this card.");
            commits.Add(sha);
        }
        // The named commit answers most questions, so it is read first.
        var changed = commits.OrderByDescending(commit => string.Equals(commit, focus.Commit, StringComparison.OrdinalIgnoreCase))
            .Any(commit => git.GetCommitFiles(card.Id, card.WatchPath, commit).Any(file => string.Equals(file.Path, focus.Path, StringComparison.Ordinal)));
        // A card without a commit shows its working tree on the Code tab.
        if (!changed && commits.Count == 0)
            changed = git.GetStatus(card.Id, card.WatchPath, preferRunLocation: true).Files
                .Any(file => string.Equals(file.Path, focus.Path, StringComparison.Ordinal));
        if (!changed)
            throw OrchestratorContextFocusPolicy.Refused("file-not-in-card", $"{focus.Path} is not a file this card changed.");
    }

    /// <summary>A commit of one of the card's runs that the card record does not list yet.</summary>
    private bool IsAttributed(TaskInfo card, string sha)
    {
        if (TaskGitFactReads.Facts(gitFacts, card, settings) is not { } published) throw StillReading();
        var misses = new List<GitFactWork>();
        var known = TaskGitFactReads.IsKnownCommit(card, published, sha, misses);
        TaskGitFactReads.Queue(gitFacts, card, misses);
        return known ?? throw StillReading();
    }

    private static OrchestratorContextEnvelopeException StillReading() => OrchestratorContextFocusPolicy.Refused(
        "commits-loading", "Studio is still reading the commits of this card. Send the question again in a moment.");
}
