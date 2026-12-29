using AgentStudio.Registry;

namespace AgentStudio.Operator;

/// <summary>The time zone the days on the phone follow: the usage time zone of the default workspace, else UTC.</summary>
internal static class OperatorTimeZone
{
    internal static TimeZoneInfo Read(WorkspaceRegistry workspaces, WorkspaceSettingsService settings)
    {
        var all = workspaces.List();
        var workspace = all.FirstOrDefault(row => row.Id == DefaultWorkspace.Id) ?? all.FirstOrDefault();
        var id = settings.Get(workspace?.Id ?? DefaultWorkspace.Id).UsageTimeZone;
        return string.IsNullOrWhiteSpace(id) ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(id);
    }
}
