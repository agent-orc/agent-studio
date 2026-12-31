using AgentStudio.Integration;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Gates;

public sealed record TestQuarantineCard(string Key, string? Lane);

/// <summary>A quarantine as the project list shows it. An active hold also names its repair card and the cards that wait for it.</summary>
public sealed record TestQuarantineListEntry : ProjectTestQuarantine
{
    private TestQuarantineListEntry(ProjectTestQuarantine entry) : base(entry) { }

    public TestQuarantineCard? RepairCard { get; private init; }
    public IReadOnlyList<TestQuarantineCard> WaitingCards { get; private init; } = [];

    /// <summary>
    /// The waiting cards come from the wait reasons the delivery queue already published, so this read
    /// starts no Git work. A card that several holds block is listed under the hold its reason names.
    /// </summary>
    internal static IReadOnlyList<TestQuarantineListEntry> Project(ProjectRecord project,
        IEnumerable<ProjectTestQuarantine> entries, DeliveryIntegrationQueueBoard queue,
        TaskScannerService scanner, DateTimeOffset now)
    {
        var waiting = (queue.ReadProject(project.DisplayName)?.Rows ?? []).Where(row => row.WaitReason is not null).ToArray();
        return entries.Select(entry => entry.Kind != "held" || !MonolithTransitionAdapter.QuarantineActive(entry, now)
            ? new TestQuarantineListEntry(entry)
            : new TestQuarantineListEntry(entry)
            {
                RepairCard = Card(entry.Card),
                WaitingCards = waiting.Where(row => IntegrationLaneWaitReasons.NamesHold(row.WaitReason!, entry))
                    .Select(row => row.JobId).Distinct(StringComparer.OrdinalIgnoreCase).Select(Card).ToArray(),
            }).ToArray();

        TestQuarantineCard Card(string id)
        {
            var card = scanner.FindJob(id, project.StorageLocation);
            return new(string.IsNullOrWhiteSpace(card?.Key) ? id : card.Key, card?.State);
        }
    }
}
