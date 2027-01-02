using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.TeamMembers;

namespace AgentStudio.DecisionRecords;

/// <summary>Release state and its AGT-4976 decision share one immediate transaction.</summary>
public sealed partial class StudioDecisionStore
{
    // Retain the product sidecar and delivery bundle together across builds. Workspace
    // packages already have an immutable archive and retirement marker in WorkspaceSkillStore.
    internal IReadOnlyList<InstalledSkillPackage> DiscoverSkills(IReadOnlyList<InstalledSkillPackage> product,
        Func<IEnumerable<(string Workspace, InstalledSkillPackage Package)>> existing)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var check = Command(connection, transaction, "SELECT 1 FROM skill_packages LIMIT 1");
        var first = check.ExecuteScalar() is null;
        foreach (var package in product)
        {
            if (package is not { Error: null, Sidecar: { } sidecar, Bundle: not null }) continue;
            using var insert = Command(connection, transaction, """
                INSERT OR IGNORE INTO skill_packages (skill, version, package, initial)
                VALUES ($id, $version, $package, $initial)
                """, ("$id", sidecar.Id), ("$version", sidecar.Version), ("$package", Serialize(package)),
                ("$initial", first ? "released" : "candidate"));
            insert.ExecuteNonQuery();
        }
        if (first)
        {
            foreach (var (workspace, package) in existing())
            {
                if (package is not { Error: null, Sidecar: { } sidecar }) continue;
                using var seed = Command(connection, transaction, """
                    INSERT OR IGNORE INTO skill_releases (workspace, skill, version, status, role, reason)
                    VALUES ($workspace, $id, $version, 'released', 'engine', 'Known at deployment')
                    """, ("$workspace", workspace), ("$id", sidecar.Id), ("$version", sidecar.Version));
                seed.ExecuteNonQuery();
            }
        }
        transaction.Commit();

        // The archive is immutable for this build. Deserialize it once, never on a run's hot path.
        var installedIds = product.Where(package => package.Error is null).Select(package => package.Sidecar!.Id)
            .ToHashSet(StringComparer.Ordinal);
        var retained = product.Where(package => package.Error is not null).ToList();
        using var query = Command(connection, null, "SELECT skill, package, initial FROM skill_packages");
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            if (!installedIds.Contains(reader.GetString(0))) continue;
            var package = JsonSerializer.Deserialize<InstalledSkillPackage>(reader.GetString(1), Json)!;
            retained.Add(package with { ReleaseStatus = reader.GetString(2) });
        }
        return retained;
    }

    internal IReadOnlyList<InstalledSkillPackage> ReleasePackages(string workspace,
        IReadOnlyList<InstalledSkillPackage> packages)
    {
        using var connection = Open();
        using var query = Command(connection, null, """
            SELECT skill, version, status FROM skill_releases WHERE workspace = $workspace
            """, ("$workspace", workspace));
        using var reader = query.ExecuteReader();
        var statuses = new Dictionary<(string Id, string Version), string>();
        while (reader.Read()) statuses[(reader.GetString(0), reader.GetString(1))] = reader.GetString(2);
        return packages.Select(package =>
        {
            if (package is not { Error: null, Sidecar: { } sidecar }) return package;
            var fallback = package.ReleaseStatus ?? "candidate";
            return package with { ReleaseStatus = statuses.GetValueOrDefault((sidecar.Id, sidecar.Version), fallback) };
        }).ToArray();
    }

    internal bool SetSkillRelease(string workspace, InstalledSkillPackage package, string status, string role,
        string actor, string reason, DateTime at, bool ownerOverride = false)
    {
        var sidecar = package.Sidecar!;
        var (id, version) = (sidecar.Id, sidecar.Version);
        var digest = ProjectSkillPinPolicy.VersionKey(ProjectSkillPinPolicy.Digest(package.Bundle!));
        var author = role == "workspace-admin"
            ? StudioChangeActor.From(actor, reason)
            : new StudioChangeActor(StudioChangeActorKinds.TeamMember, actor, reason);
        using var writing = Writing();
        using var connection = OpenWithComparisons();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var read = Command(connection, transaction, """
            SELECT status FROM skill_releases WHERE workspace = $workspace AND skill = $id AND version = $version
            """, ("$workspace", workspace), ("$id", id), ("$version", version));
        var before = read.ExecuteScalar() as string ?? package.ReleaseStatus!;
        if (ownerOverride && (status != "released" || author.Kind != StudioChangeActorKinds.Owner || string.IsNullOrWhiteSpace(reason)))
            return false;
        if (status == before) return true;
        if (status == "released" && !ownerOverride && !HasPassingComparison()) return false;

        using var update = Command(connection, transaction, """
            INSERT INTO skill_releases (workspace, skill, version, status, role, reason)
            VALUES ($workspace, $id, $version, $status, $role, $reason)
            ON CONFLICT(workspace, skill, version) DO UPDATE SET
                status = excluded.status, role = excluded.role, reason = excluded.reason
            """, ("$workspace", workspace), ("$id", id), ("$version", version), ("$status", status),
            ("$role", role), ("$reason", reason));
        update.ExecuteNonQuery();
        // Policy changes refer to the unchanged delivery digest. A new source per
        // transition preserves repeated release / pause cycles in version history.
        var change = new StudioChange(StudioVersionKinds.Skill, id, digest, digest, author.Kind, author.Identity,
            new([$"workspaces.{workspace}.versions.{version}.status: {before} to {status}", $"decidingRole: {role}"]));
        var step = StudioDecisionWriter.Step(StudioChanges.Kind, at, status, reason, author.Identity, author.Kind)
            with { Change = change, Override = ownerOverride };
        Write(connection, transaction, new(StudioDecisionWriter.Source(StudioChanges.Kind, "skill-release",
            Guid.NewGuid().ToString("N")), null, $"Change {id} {version} in {workspace} from {before} to {status} as {role}",
            [new(status, status)], new StudioDecisionPlaces(), step));
        transaction.Commit();
        return true;

        bool HasPassingComparison()
        {
            using var query = Command(connection, transaction, """
                SELECT body FROM change_comparisons WHERE state = $state
                    AND json_extract(body, '$.objectKind') = 'skill'
                    AND json_extract(body, '$.objectId') = $id AND json_extract(body, '$.afterVersion') = $digest
                """, ("$state", StudioComparisonStates.Completed), ("$id", id), ("$digest", digest));
            using var rows = query.ExecuteReader();
            while (rows.Read())
                if (JsonSerializer.Deserialize<StudioChangeComparison>(rows.GetString(0), Json)?.Report?.Passes == true)
                    return true;
            return false;
        }
    }
}
