namespace AgentStudio.Integration;

/// <summary>
/// AGT-4657: origin confirmed <paramref name="Sha"/> as the tip of
/// <paramref name="IntegrationBranch"/> for <paramref name="Project"/>.
/// </summary>
public sealed record IntegrationPublication(string Project, string IntegrationBranch, string Sha, string? WatchPath);

public sealed partial class MergeIntoDevelopRunner
{
    /// <summary>
    /// Raised after every confirmed push of an integration branch (inline in
    /// the gate or by the push worker, including a restart backstop that finds
    /// the SHA already on origin). Handlers run on the push path and must
    /// return at once; a handler failure never changes the push result.
    /// </summary>
    public event Action<IntegrationPublication>? Published;

    private void NotifyPublished(IntegrationPublication publication)
    {
        if (Published is not { } handlers) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<IntegrationPublication>>())
        {
            try { handler(publication); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "integration publication observer failed project={Project} branch={Branch} sha={Sha}",
                    publication.Project, publication.IntegrationBranch, publication.Sha);
            }
        }
    }
}
