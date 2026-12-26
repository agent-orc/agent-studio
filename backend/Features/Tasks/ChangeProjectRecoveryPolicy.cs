namespace AgentStudio.Tasks;

/// <summary>
/// Names the staging folders of a project change and decides, at start,
/// what happens to a staged source that a stopped process left behind.
/// <see cref="TaskStateMachine.ChangeProject"/> renames the source card to
/// <c>.moving-&lt;folder&gt;-&lt;operation&gt;</c>, copies it to
/// <c>.incoming-&lt;newKey&gt;-&lt;operation&gt;</c> in the destination and
/// promotes the copy before it deletes the staged source. Dot-prefixed
/// folders are invisible to the scanner and the index, so a stop between
/// those steps would hide the card for good without this recovery.
/// </summary>
internal static class ChangeProjectRecoveryPolicy
{
    public const string SourceStagePrefix = ".moving-";
    public const string TargetStagePrefix = ".incoming-";

    // Guid.ToString("N"): 32 lowercase hex digits.
    private const int OperationIdLength = 32;

    public static string SourceStageName(string folderName, string operationId) =>
        $"{SourceStagePrefix}{folderName}-{operationId}";

    public static string TargetStageName(string destinationKey, string operationId) =>
        $"{TargetStagePrefix}{destinationKey}-{operationId}";

    /// <summary>
    /// Returns the original folder name of a staged source
    /// (<c>.moving-AGT-12-&lt;operation&gt;</c> yields <c>AGT-12</c>).
    /// </summary>
    public static bool TryParseSourceStage(string entryName, out string folderName) =>
        TryParse(entryName, SourceStagePrefix, out folderName);

    public static bool IsTargetStage(string entryName) =>
        TryParse(entryName, TargetStagePrefix, out _);

    /// <summary>
    /// A destination card whose <c>previousKey</c> names the staged key
    /// means the copy was promoted, so the card already lives in the other
    /// project and the staged source stays hidden. Otherwise the change never
    /// reached its destination and the source goes back under its own name,
    /// unless a visible card already holds that folder or key.
    /// </summary>
    public static ChangeProjectRecoveryAction Decide(StagedSourceFacts facts)
    {
        if (facts.PromotedInOtherProject) return ChangeProjectRecoveryAction.KeepPromoted;
        if (facts.VisibleFolderExists || facts.VisibleKeyExists) return ChangeProjectRecoveryAction.KeepConflict;
        return ChangeProjectRecoveryAction.Restore;
    }

    private static bool TryParse(string entryName, string prefix, out string name)
    {
        name = "";
        var minimum = prefix.Length + 1 + 1 + OperationIdLength;
        if (entryName.Length < minimum || !entryName.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var separator = entryName.Length - OperationIdLength - 1;
        if (entryName[separator] != '-') return false;
        for (var i = separator + 1; i < entryName.Length; i++)
            if (!char.IsAsciiHexDigitLower(entryName[i])) return false;
        name = entryName[prefix.Length..separator];
        return true;
    }
}

/// <param name="VisibleFolderExists">A visible folder with the original name
/// exists in the same bucket.</param>
/// <param name="VisibleKeyExists">A visible card of the same project carries
/// the staged key.</param>
/// <param name="PromotedInOtherProject">A visible card carries the staged key
/// as its <c>previousKey</c>.</param>
internal readonly record struct StagedSourceFacts(
    bool VisibleFolderExists, bool VisibleKeyExists, bool PromotedInOtherProject);

internal enum ChangeProjectRecoveryAction
{
    /// <summary>Rename the staged source back to its original folder.</summary>
    Restore,
    /// <summary>The destination copy is live; keep the staged source hidden and report it.</summary>
    KeepPromoted,
    /// <summary>A visible card already holds the name or key; keep the staged source hidden and report it.</summary>
    KeepConflict,
    /// <summary>The rename back failed; the staged source stays hidden and is reported.</summary>
    RestoreFailed,
    /// <summary>A partial destination copy that never became visible; kept and reported.</summary>
    KeepIncoming,
}

/// <summary>One staging folder found at start and what recovery did with it.</summary>
internal sealed record ChangeProjectRecoveryReport(string Path, string? Key, ChangeProjectRecoveryAction Action);
