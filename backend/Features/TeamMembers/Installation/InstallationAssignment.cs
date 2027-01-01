using System.Text.Json;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

internal sealed record AssignmentTeamMember(string Id, string Title, IReadOnlyList<string> Areas, string State);

public sealed record AssignmentRequest(string? TeamMember, string? Scope, string? Deliverable,
    string? FinishCondition, decimal? CostCapUsd, DateTimeOffset? DueAt,
    string? ActionClass = null, string? Cadence = null, int? Count = null,
    DateTimeOffset? EndsAt = null, DateTimeOffset? EarliestAt = null);

public sealed record AssignmentDraft(string TeamMember, string Scope, string Deliverable,
    string FinishCondition, decimal CostCapUsd, DateTime DueAtUtc, DateTime EarliestAtUtc,
    string ActionClass, string Cadence, int? Count, DateTime? EndsAtUtc)
{
    internal static AssignmentDraft Resolve(AssignmentRequest request, DateTime now)
    {
        var teamMember = Required(request.TeamMember, "team-member", 80);
        if (!InstallationAssignments.Roles.Contains(teamMember))
            throw Invalid("Choose an installation team member.");
        var action = request.ActionClass ?? "research";
        if (action != "research") throw Invalid("Choose research. Changes require the existing proposal or decision path.");
        var cadence = request.Cadence ?? "once";
        var due = request.DueAt?.UtcDateTime ?? throw Invalid("Enter the first due time.");
        var earliest = request.EarliestAt?.UtcDateTime ?? due;
        var ends = request.EndsAt?.UtcDateTime;
        if (due < now || due > now.AddYears(2) || earliest > due || earliest < now.AddMinutes(-5))
            throw Invalid("Enter a future due time and an earliest time at or before it.");
        if (cadence == "once" ? request.Count is not null || ends is not null
            : cadence is not ("daily" or "weekly") || request.Count is null && ends is null
                || request.Count is < 1 or > 365 || ends < due || ends > due.AddYears(2))
            throw Invalid("Recurring assignments need a daily or weekly cadence and an end date or count.");
        var cap = request.CostCapUsd ?? InstallationAssignments.Limits(teamMember).AssignmentUsd;
        if (cap <= 0 || cap > InstallationAssignments.Limits(teamMember).AssignmentUsd)
            throw Invalid("Enter a positive cost cap within the team member's assignment allowance.");
        return new(teamMember, Required(request.Scope, "scope", 128),
            Required(request.Deliverable, "deliverable", 1800), Required(request.FinishCondition, "finish condition", 1800),
            cap, due, earliest, action, cadence, request.Count, ends);
    }

    internal DateTime Next(DateTime due)
    {
        var localDue = MeasurementPeriod.Local(DueAtUtc).TimeOfDay;
        var local = MeasurementPeriod.Local(due).Date.AddDays(Cadence == "daily" ? 1 : 7).Add(localDue);
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        return MeasurementPeriod.Utc(zone.IsInvalidTime(local) ? local.AddHours(1) : local);
    }

    internal static SecurityOperationException Invalid(string message) => new(400, "assignment-invalid", message);

    private static string Required(string? value, string label, int limit)
    {
        var trimmed = value?.Trim();
        return trimmed is { Length: > 0 } && trimmed.Length <= limit ? trimmed
            : throw Invalid($"Enter a {label} of at most {limit} characters.");
    }
}

public sealed record AssignmentPreview(string Id, string AssignmentId, int Revision, AssignmentDraft Draft)
{
    internal static AssignmentPreview Create(string requester, AssignmentDraft draft, string? id, int revision)
    {
        var digest = InstallationResearchCards.Hash(JsonSerializer.Serialize(new { requester, id, revision, draft }));
        return new(digest, id ?? digest, revision, draft);
    }
}

public sealed record AssignmentRevision(AssignmentPreview Preview, string Requester, DateTime ConfirmedAtUtc);
public sealed record AssignmentFinishReceipt(string AcceptedBy, DateTime AcceptedAtUtc, string ResultVersion, string Evidence);
public sealed record AssignmentOccurrence(string Key, int Revision, DateTime DueAtUtc, string State, string? Reason)
{
    public InstallationResearch? Reservation { get; init; }
    public string? Principal { get; init; }
    public int? ActivationRevision { get; init; }
    public AssignmentFinishReceipt? Finish { get; init; }
    public AssignmentExecution? Execution { get; init; }
}

public sealed record AssignmentUsage(long Tokens = 0, decimal Usd = 0)
{
    internal AssignmentUsage Add(AssignmentUsage usage) => new(Tokens + usage.Tokens, Usd + usage.Usd);
}

public sealed record AssignmentExecution(string State, AssignmentUsage Spent, AssignmentUsage Unreconciled)
{
    [System.Text.Json.Serialization.JsonInclude]
    internal string? PendingReport { get; init; }
    public DateTime? LastChargeAtUtc { get; init; }
}

internal sealed record AssignmentClaim(string AssignmentId, string Key, int Revision, string Project, string Card,
    string Scope, string Deliverable, string FinishCondition, string Model, string Thinking,
    long TokenLimit, decimal UsdLimit, IReadOnlyList<string> AllowedProjects, AssignmentExecution Execution);

public sealed record InstallationAssignment(string Id, string State, IReadOnlyList<AssignmentRevision> Revisions,
    DateTime? NextDueUtc, DateTime? EarliestAtUtc, int RemainingInRevision,
    IReadOnlyList<AssignmentOccurrence> Occurrences)
{
    internal AssignmentRevision Current => Revisions[^1];

    internal InstallationAssignment Schedule(AssignmentRevision revision) => this with
    {
        Revisions = [.. Revisions, revision],
        NextDueUtc = revision.Preview.Draft.DueAtUtc,
        EarliestAtUtc = revision.Preview.Draft.EarliestAtUtc,
        RemainingInRevision = revision.Preview.Draft.Count ?? (revision.Preview.Draft.Cadence == "once" ? 1 : int.MaxValue),
    };

    internal InstallationAssignment Advance(AssignmentOccurrence occurrence)
    {
        var draft = Current.Preview.Draft;
        var remaining = RemainingInRevision - 1;
        var next = draft.Cadence == "once" ? occurrence.DueAtUtc : draft.Next(occurrence.DueAtUtc);
        DateTime? due = remaining == 0 || next > draft.EndsAtUtc ? null : next;
        return this with
        {
            Occurrences = [.. Occurrences, occurrence],
            NextDueUtc = due,
            EarliestAtUtc = due,
            RemainingInRevision = remaining,
        };
    }

    internal InstallationAssignment Update(AssignmentOccurrence occurrence) => this with
    {
        Occurrences = Occurrences.Select(row => row.Key == occurrence.Key ? occurrence : row).ToArray(),
    };
}

public sealed record PendingAssignment(AssignmentPreview Preview, string Requester, DateTime ExpiresAtUtc);
internal sealed record AssignmentLedgerState(IReadOnlyList<InstallationAssignment> Assignments,
    IReadOnlyList<PendingAssignment> Drafts)
{
    internal AssignmentLedgerState Put(InstallationAssignment row) => this with
    {
        Assignments = Assignments.Where(existing => existing.Id != row.Id).Append(row).ToArray(),
    };

    internal InstallationAssignment Find(string id) => Assignments.FirstOrDefault(row => row.Id == id)
        ?? throw new SecurityOperationException(404, "assignment-not-found", "Assignment was not found.");
}
