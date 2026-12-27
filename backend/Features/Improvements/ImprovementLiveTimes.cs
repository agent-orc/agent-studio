using AgentStudio.Deploy;

namespace AgentStudio.Improvements;

/// <summary>When the cards of a project went live, from the deploy projection.</summary>
public class ImprovementLiveTimes(DeployService deploy)
{
    /// <summary>
    /// Card key to the time the card went live in the first production
    /// environment that runs it. A card production does not run is missing.
    /// </summary>
    public virtual IReadOnlyDictionary<string, DateTime> Read(string projectName)
        => (deploy.Cards(projectName) ?? [])
            .Select(card => (card.CardKey, Since: card.Environments
                .FirstOrDefault(badge => badge.Kind == EnvironmentKinds.Production && badge.LiveSinceUtc is not null)?.LiveSinceUtc))
            .Where(card => card.Since is not null)
            .ToDictionary(card => card.CardKey, card => card.Since!.Value, StringComparer.OrdinalIgnoreCase);
}
