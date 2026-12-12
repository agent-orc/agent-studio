using AgentStudio.TaskServer.Contracts;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.TeamMembers;

public sealed class TeamMemberGoalDecisionStore(TeamMemberItemStore items, IAtomicJsonFileWriter writer)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { TypeInfoResolver = TeamMemberDataNames.StorageResolver };
    private readonly string? _root = items.GoalDecisionDirectory;

    internal void Record(string instanceId, string projectId, TeamMemberDecisionV1 decision)
    {
        if (DirectoryFor(instanceId) is not { } directory) return;
        Directory.CreateDirectory(directory);
        writer.Write(Path.Combine(directory, decision.Id + ".json"),
            JsonSerializer.Serialize(new Entry(projectId, decision), Json));
    }

    internal IEnumerable<TeamMemberDecisionV1> Read(string instanceId, IReadOnlySet<string>? projects = null)
    {
        if (DirectoryFor(instanceId) is not { } directory || !Directory.Exists(directory)) yield break;
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(file), Json);
            if (entry is not null && (projects is null || projects.Contains(entry.ProjectId)))
                yield return entry.Decision;
        }
    }

    private string? DirectoryFor(string instanceId) =>
        _root is not null && instanceId.StartsWith("prs_", StringComparison.Ordinal)
            && instanceId.Length == 36 && instanceId.AsSpan(4).IndexOfAnyExcept("0123456789abcdef") < 0
            ? Path.Combine(_root, instanceId) : null;

    private sealed record Entry(string ProjectId, TeamMemberDecisionV1 Decision);
}
