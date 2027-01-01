using AgentStudio.Shared;
using AgentStudio.Tokens;

namespace AgentStudio.Milestones;

/// <summary>The token usage of one card, as a milestone proposal sums it.</summary>
public interface IMilestoneCardUsage
{
    TaskTokenSummary? Read(string project, string watchPath, string cardId);
}

/// <summary>Reads the priced per-card token usage the card detail shows (<see cref="TaskTokenUsageCache"/>).</summary>
internal sealed class MilestoneCardUsage(TaskTokenUsageCache tokens) : IMilestoneCardUsage
{
    public TaskTokenSummary? Read(string project, string watchPath, string cardId) => tokens.Get(project, watchPath, cardId);
}
