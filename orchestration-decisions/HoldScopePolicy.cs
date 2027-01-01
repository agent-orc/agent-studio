using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>Covering folders match the immediate directory, never its subfolders.</summary>
public sealed record RedTestHoldScope(IReadOnlyList<string> CoveringFolders, IReadOnlyList<string> Files,
    bool Fallback = false);
public sealed record RedTestHold(RedTestHoldScope Scope, string RepairCardId,
    string? AttributedRevertCardId = null, IReadOnlyList<string>? OwnerExemptCardIds = null);

public static class HoldScopePolicy
{
    public static IReadOnlyList<TestQuarantineHoldFact> ActiveHolds(
        IReadOnlyList<ProjectTestQuarantine> quarantines, DateTimeOffset now)
        => quarantines.Where(entry => entry.Kind == "held" && TestQuarantineLifecyclePolicy.Active(entry, now))
            .Select(entry =>
            {
                // The scope is derived again at every evaluation, so an entry stored with
                // suite areas before AGT-5392 is held on the narrow fallback scope.
                var scope = Create(entry.TestFile ?? "", entry.CoveringFolders, entry.ConfirmedSuspectPaths);
                return new TestQuarantineHoldFact(entry.Id, entry.Test, entry.Card, scope.CoveringFolders,
                    scope.Files, [], entry.ExpiresAtUtc, entry.AttributedRevertCardId, entry.OwnerExemptCardIds)
                    { FallbackScope = scope.Fallback };
            }).ToArray();

    /// <summary>The active holds of a project state, with the awaited check its server projected on them.</summary>
    public static IReadOnlyList<TestQuarantineHoldFact> ActiveHolds(PostMergeProjectState? state, DateTimeOffset now)
        => state is null ? [] : ActiveHolds(state.Quarantines, now).Select(hold => hold with
            { AwaitedCheck = state.Holds.FirstOrDefault(item => item.QuarantineId == hold.QuarantineId)?.AwaitedCheck }).ToArray();

    public static string? IntegrationBlock(IReadOnlyCollection<string> changedPaths,
        IReadOnlyList<TestQuarantineHoldFact> holds, string cardId, IReadOnlyList<string>? aliases = null)
    {
        foreach (var fact in holds)
        {
            var hold = new RedTestHold(new(fact.CoveringFolders, fact.Files),
                fact.RepairCardId, fact.AttributedRevertCardId, fact.OwnerExemptCardIds);
            if ((aliases ?? []).Append(cardId).Any(id => MayIntegrate(changedPaths, [hold], id))) continue;
            var path = Normalize(changedPaths.First(path => Overlaps(path, hold.Scope)));
            var held = fact.Files.Contains(path, StringComparer.Ordinal) ? path : FolderOf(path);
            return $"Quarantine {fact.QuarantineId}: {fact.Test} holds {(held.Length == 0 ? "repository root" : held)}; repair {fact.RepairCardId}."
                + (fact.AwaitedCheck is { } check ? " " + check : "");
        }
        return null;
    }

    public static RedTestHoldScope Create(string testFile, IReadOnlyCollection<string> coveringFolders,
        IReadOnlyCollection<string> confirmedSuspectPaths)
    {
        var folders = coveringFolders.Select(Normalize).Distinct(StringComparer.Ordinal).ToArray();
        var fallback = UsesSuiteAreaFallback(folders);
        testFile = Normalize(testFile);
        var files = confirmedSuspectPaths.Select(Normalize).Append(testFile)
            .Where(path => path.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (!fallback) return new(folders, files);
        return new(testFile.Length == 0 ? [] : [FolderOf(testFile)], files, Fallback: true);
    }

    /// <summary>
    /// RT-3: a test file that names no repository type, or types in more than
    /// <see cref="RedTestTriageBounds.MaximumCoveringFolders"/> folders, has no clear
    /// area. Since AGT-5392 such a hold covers only the test file, the folder of the
    /// test file without its subfolders and the confirmed suspect paths; the area of
    /// the whole test project no longer holds anything. The post-merge run still
    /// covers every change, and the integration gate log records the fallback
    /// quarantines that did not prove a passing delivery (<see cref="UnprovenByFallback"/>).
    /// </summary>
    public static bool UsesSuiteAreaFallback(IReadOnlyCollection<string> coveringFolders)
    {
        var distinct = coveringFolders.Select(Normalize).Distinct(StringComparer.Ordinal).Count();
        return distinct == 0 || distinct > RedTestTriageBounds.MaximumCoveringFolders;
    }

    /// <summary>The quarantined tests of active fallback holds; a gate passed while they were quarantined did not prove the delivery.</summary>
    public static IReadOnlyList<string> UnprovenByFallback(IReadOnlyList<TestQuarantineHoldFact> holds)
        => holds.Where(hold => hold.FallbackScope).Select(hold => $"{hold.Test}@{hold.QuarantineId}")
            .Distinct(StringComparer.Ordinal).ToArray();

    public static bool MayIntegrate(IReadOnlyCollection<string> changedPaths,
        IReadOnlyCollection<RedTestHold> holds, string cardId)
        => holds.All(hold => cardId == hold.RepairCardId || cardId == hold.AttributedRevertCardId
            || (hold.OwnerExemptCardIds?.Contains(cardId, StringComparer.Ordinal) ?? false)
            || !changedPaths.Any(path => Overlaps(path, hold.Scope)));

    public static bool LaterMergeIsCoupled(IReadOnlyCollection<string> suspectPaths,
        IReadOnlyCollection<string> laterFirstParentMergePaths)
        => suspectPaths.Select(Normalize).Intersect(laterFirstParentMergePaths.Select(Normalize), StringComparer.Ordinal).Any();

    // Compatibility for the original exact-file hold vocabulary.
    public static bool MayMergeFiles(IReadOnlyCollection<string> changedPaths, IReadOnlyCollection<string> heldFiles)
        => !changedPaths.Any(path => heldFiles.Contains(path, StringComparer.OrdinalIgnoreCase));

    private static bool Overlaps(string path, RedTestHoldScope scope)
    {
        path = Normalize(path);
        return scope.Files.Contains(path, StringComparer.Ordinal)
            || scope.CoveringFolders.Contains(FolderOf(path), StringComparer.Ordinal);
    }

    private static string FolderOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');
}
