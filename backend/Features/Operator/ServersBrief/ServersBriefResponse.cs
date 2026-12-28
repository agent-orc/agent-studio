using System.Text.Json.Serialization;

namespace AgentStudio.Operator;

/// <summary>Answer of <c>GET /api/operator/servers/brief</c> (AGT-5591): every machine of the installation on one phone page.</summary>
/// <param name="Servers">Machines that need a look first.</param>
internal sealed record ServersBriefResponse(DateTime At, IReadOnlyList<ServerBrief> Servers)
{
    /// <summary>True for a reader without installation access, who gets no machines, like the pressure of the capacity route.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Restricted { get; init; }

    /// <summary>What the answer left out to stay small: <c>cards</c>, then <c>history</c>. Absent when it is complete.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Shortened { get; init; }
}

/// <param name="Id">Stable, and never an address.</param>
/// <param name="Job">What the machine is there for, from the roles that run on it.</param>
/// <param name="State"><c>ok</c>, <c>warning</c>, or <c>none</c> while nobody measures the machine.</param>
/// <param name="Sentence">The most important fact in one plain sentence.</param>
/// <param name="Processor">Percent, like memory and disk; null when nobody measures it.</param>
/// <param name="Disk">The fullest file system.</param>
/// <param name="ReadingAt">Time of the three numbers; null without a reading.</param>
/// <param name="Running">Cards that run here now; null when that is not known.</param>
/// <param name="FreePlaces">Cards the machine could take now; null when that is not known.</param>
/// <param name="Hold">Why the machine takes no new work; null while it does.</param>
/// <param name="Backup">Only where the machine stores data.</param>
/// <param name="History">At most fourteen days, oldest first. A day without a reading is missing.</param>
internal sealed record ServerBrief(string Id, string Name, string Job, string State, string Sentence,
    double? Processor, double? Memory, double? Disk, DateTime? ReadingAt, int? Running, int? FreePlaces,
    string? Hold, string? Forecast, ServerBackup? Backup, IReadOnlyList<ServerCard> Cards,
    IReadOnlyList<ServerDayValues> History);

/// <param name="LastGoodAt">Null when no good backup exists or when the state could not be read.</param>
internal sealed record ServerBackup(DateTime? LastGoodAt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Unread { get; init; }
}

internal sealed record ServerCard(string Key, string Title, string Project);

/// <param name="Day">UTC day, <c>yyyy-MM-dd</c>.</param>
internal sealed record ServerDayValues(string Day, double? Processor, double? Memory, double? Disk);
