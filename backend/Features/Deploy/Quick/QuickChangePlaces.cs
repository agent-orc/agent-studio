using System.Globalization;

namespace AgentStudio.Deploy;

/// <summary>
/// AGT-5568, AGT-5585: when a quick change may go on. Each open change can bring
/// a fault that only the full check finds, so the figure of a target falls with
/// their number.
/// </summary>
public static class QuickChangePlaces
{
    public const string Cancelled = "The quick mark was removed while the change was waiting.";

    /// <summary>A change is open until its tests are known; it then no longer lowers the figure.</summary>
    public static bool IsOpen(QuickChangeRecord record) => record.TestedAtUtc is null
        && record.State is QuickChangeStates.Prepared or QuickChangeStates.Checking
            or QuickChangeStates.CheckGreen or QuickChangeStates.Live;

    public static int Open(IEnumerable<QuickChangeRecord> records, string target)
        => records.Count(record => record.Target == target && IsOpen(record));

    /// <summary>
    /// How sure it is, in whole percent, that none of the open changes has a fault
    /// the full check would find: (1 - rate) to the power of their number, rounded down.
    /// </summary>
    public static int Percent(decimal rate, int open)
    {
        var sure = 100m;
        for (var i = 0; i < open && sure >= 1; i++) sure *= 1 - rate;
        return (int)Math.Floor(sure);
    }

    public static string Waiting(string target, int percent)
        => string.Create(CultureInfo.InvariantCulture, $"{NameOf(target)} would be {percent} % sure. The next full check comes first.");

    public static string NameOf(string target) => target == QuickMarkTargets.Master ? "Master" : "Beta";
}
