using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-4986: team member stores keep their records under team member folder names in
/// <c>.metadata</c>. Opening a store moves the records of its folder under the earlier name.
/// A failed move leaves the earlier folder in place; readers still find its files through
/// <see cref="TeamMemberDataNames.ReadPath"/>.
/// </summary>
internal static class TeamMemberStorageFolders
{
    internal static string Migrate(string directory)
    {
        try { return TeamMemberDataNames.MigrateDirectory(directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Warn(ex, $"The team member records could not be moved into {directory}.");
            return directory;
        }
    }
}
