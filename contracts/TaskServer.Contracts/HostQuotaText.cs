using System.Globalization;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>Plain wording of a quota reading for runner logs and operator messages.</summary>
public static class HostQuotaText
{
    private const string Week = "week";

    /// <summary>For example "week 12 %, five hours 31 %".</summary>
    public static string Windows(IEnumerable<HostQuotaWindowDto> windows)
        => string.Join(", ", windows.Select(window => (Name: Name(window.Label), window.UsedPct))
            .OrderByDescending(window => window.Name.StartsWith(Week, StringComparison.Ordinal))
            .Select(window => window.UsedPct is { } used
                ? string.Create(CultureInfo.InvariantCulture, $"{window.Name} {used:0.#} %")
                : $"{window.Name} unknown"));

    /// <summary>The account's week when it was reported, otherwise every window.</summary>
    public static string Headline(IReadOnlyList<HostQuotaWindowDto> windows)
        => Windows(windows.FirstOrDefault(window => Name(window.Label) == Week) is { } week
            ? [week] : windows);

    private static string Name(string label) => label switch
    {
        "Weekly" or "Weekly (all models)" => Week,
        "Weekly (Fable)" => "week (Fable)",
        "5-hour" or "Current session (5h)" => "five hours",
        _ => label,
    };
}
