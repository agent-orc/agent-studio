using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Operator;

/// <summary>
/// The last measurement of one project and one value per number and UTC day.
/// <see cref="Filled"/> names the stages whose past days were already read from existing data.
/// </summary>
internal sealed record ProjectBriefDocument(DateTimeOffset MeasuredAtUtc, IReadOnlyList<BriefMeasurement> Numbers,
    IReadOnlyList<string> Unread, IReadOnlyList<string> Filled,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>> Days);

/// <summary>
/// One file per project under <c>&lt;TaskRepository&gt;/project-brief/</c>, named by the project id so a
/// rename keeps the history.
/// </summary>
internal sealed class ProjectBriefStore(IConfiguration configuration, IAtomicJsonFileWriter writer,
    ILogger<ProjectBriefStore> logger) : DayHistoryStore<ProjectBriefDocument>(configuration, writer, logger, "project-brief")
{
    protected override bool Complete(ProjectBriefDocument document)
        => document is not ({ Numbers: null } or { Unread: null } or { Filled: null } or { Days: null });

    protected override ProjectBriefDocument At(ProjectBriefDocument previous, ProjectBriefDocument next)
        => previous with { MeasuredAtUtc = next.MeasuredAtUtc };
}
