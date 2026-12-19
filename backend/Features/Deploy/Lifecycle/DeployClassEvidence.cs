using AgentStudio.Projects;

namespace AgentStudio.Deploy;

/// <summary>Reads evidence tied to the release, environment and tenant being promoted.</summary>
public sealed class DeployClassEvidence(ReleaseArtifactRegistry artifacts, HostedVolumeBackupService backups,
    ProjectEnvironmentService environments)
{
    internal string? Check(string project, Release release)
    {
        if (release.PreDeliveryVerdict is { } verdict
            && string.Equals(verdict.CommitSha, release.CommitSha, StringComparison.OrdinalIgnoreCase))
            return verdict.Status == "green" ? verdict.CommandDigest : null;

        return release.ArtifactDigests.Select(artifact => artifacts.VerifiedForArtifact(project, release.CommitSha, artifact))
            .OfType<RegisteredArtifact>().FirstOrDefault()?.GateRunId;
    }

    internal IReadOnlyList<string> Backups(string project, EnvironmentDeclaration target, DateTime stageFinishedAt)
    {
        if (target.Data.Database is not null) return [];
        var volumeNames = target.Data.Volumes.Select(volume => volume.Name).ToArray();
        var databaseNames = target.Databases.Select(database => database.Name).ToArray();
        var volumes = backups.ReadDeployBackupIds(project, target.Id, volumeNames, stageFinishedAt);
        if (volumes.Count != volumeNames.Length) return [];
        var databases = environments.ReadVerifiedDeployDatabaseBackups(project, target.Id, databaseNames, stageFinishedAt);
        return databases.Count == databaseNames.Length ? [.. volumes, .. databases] : [];
    }
}
