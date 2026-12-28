namespace AgentStudio.Deploy;

/// <summary>
/// AGT-5568: how many quick changes of a project may be open per target. Too
/// many untested changes at once would make the cause of a failure hard to find.
/// </summary>
public static class QuickChangePlaces
{
    /// <summary>A starting value (Owner, 27.12.2026).</summary>
    public const int MaxOpen = 5;

    public const string Waiting = "Five quick changes are still being tested.";
    public const string Cancelled = "The quick mark was removed while the change was waiting.";

    public static bool IsOpen(string state) => state is QuickChangeStates.Prepared or QuickChangeStates.Checking
        or QuickChangeStates.CheckGreen or QuickChangeStates.Live;

    public static int Free(IEnumerable<QuickChangeRecord> records, string target)
        => MaxOpen - records.Count(record => record.Target == target && IsOpen(record.State));

    /// <summary>
    /// When the last place at the target became free, or null. A change that
    /// waited could not start before, so its tries count from here.
    /// </summary>
    public static DateTime? LastFreed(IEnumerable<QuickChangeRecord> records, string target)
        => records.Where(record => record.Target == target && record.State != QuickChangeStates.Waiting && !IsOpen(record.State))
            .Max(record => (DateTime?)record.States[^1].AtUtc);
}
