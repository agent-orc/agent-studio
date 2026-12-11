using System.Security.Cryptography;
using System.Text;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

public sealed record InstallationFinding(string Condition, string Kind, DateTime OpenedAtUtc, IReadOnlyList<string> Evidence);
public sealed record InstallationResearch(string Id, string Condition, string Status, string? Reason,
    string? Project, string? Card, long ReservedTokens, decimal ReservedUsd, DateTime AtUtc);

public sealed class InstallationResearchCards(IConfiguration config, ProjectRegistry projects,
    TaskScannerService scanner, TaskMutationService tasks, ITokenPricing prices, TeamMemberSchedulingService scheduling)
{
    private const long MaximumInput = 10_000;
    internal const int MaximumAssignmentOutput = 15_000;
    private const long MinimumOutput = 2_000;

    internal void RecoverStoppedReservations(int? costRevision, int? qualityRevision)
    {
        foreach (var receipt in scheduling.Receipts(InstallationModelWatch.ScopeId))
        {
            if (receipt.InstallationDuty is not { } duty) continue;
            int? activeRevision = duty.Duty switch
            {
                InstallationMeasurements.Efficiency => costRevision,
                InstallationMeasurements.Integration => qualityRevision,
                _ => receipt.ActivationRevision,
            };
            if (receipt.ActivationRevision == activeRevision) continue;
            foreach (var action in duty.Research.Where(action => action.Status == "reserved"))
            {
                var target = projects.FindById(action.Project!);
                var found = target is null ? null : FindReservedCard(action, target);
                if (found?.CreationSource == Source(receipt))
                    ConfirmDraft(receipt, action, found);
                else if (target is { Archived: false } && CanReadTasks(target))
                    scheduling.RecordInstallationResearch(receipt.Key, action with
                    {
                        Status = "released", Reason = "activation-ended", ReservedTokens = 0, ReservedUsd = 0,
                    });
            }
        }
    }

    internal void Reconcile(TeamMemberOccurrenceReceipt receipt, TeamMemberActivationV1 activation, DateTime now)
    {
        var duty = receipt.InstallationDuty!;
        foreach (var finding in duty.Findings)
        {
            var id = "persona-research-" + Hash($"{receipt.RoleId}/{finding.Condition}/{finding.OpenedAtUtc:O}");
            var attempts = scheduling.Receipts(receipt.WorkspaceId)
                .SelectMany(row => (row.InstallationDuty?.Research ?? []).Select(action => (Row: row, Action: action)))
                .ToArray();
            var existing = attempts.FirstOrDefault(row => row.Action.Id == id &&
                row.Action.Status is "reserved" or "drafted");
            if (existing.Action?.Status == "drafted")
            {
                if (existing.Row.Key != receipt.Key && duty.Research.All(row => row.Id != id))
                    scheduling.RecordInstallationResearch(receipt.Key, existing.Action with
                    { Status = "linked", ReservedTokens = 0, ReservedUsd = 0 });
                continue;
            }
            if (existing.Action is { } reservation)
            {
                Publish(existing.Row, reservation, activation);
                continue;
            }

            var target = projects.FindByIdOrDisplayName((config["InstallationTeamMembers:MaintenanceProject"] ?? config["InstallationPersonas:MaintenanceProject"]));
            var balances = Balances(receipt.RoleId, activation, now, duty.Duty, receipt.Key);
            var available = balances.Select(row => row.Tokens).DefaultIfEmpty().Min();
            var dollars = balances.Select(row => row.Usd).DefaultIfEmpty().Min();
            var rate = prices.Estimate(InstallationMeasurements.StandardModel, MaximumInput, MaximumAssignmentOutput, 0, 0, now);
            var output = OutputAllowance(available, dollars, (decimal)rate.InputUsd, (decimal)rate.OutputUsd);

            var reason = target is not { Archived: false } ? "maintenance-project-unavailable"
                : !rate.ModelKnown ? "unpriced-route"
                : balances.Length == 0 ? "usage-unreconciled"
                : output is null ? "budget-exhausted" : null;

            var action = new InstallationResearch(id, finding.Condition, reason is null ? "reserved" : "waiting", reason,
                target?.Id, null, reason is null ? MaximumInput + output!.Value : 0,
                reason is null ? (decimal)rate.InputUsd + output!.Value * (decimal)rate.OutputUsd / MaximumAssignmentOutput : 0, now);
            scheduling.RecordInstallationResearch(receipt.Key, action);
            if (reason is null) Publish(receipt, action, activation);
        }
    }

    private (long Tokens, decimal Usd)[] Balances(string role, TeamMemberActivationV1 activation,
        DateTime now, string duty, string occurrence)
    {
        var rows = scheduling.Receipts(InstallationModelWatch.ScopeId);
        var duties = rows.SelectMany(row => (row.InstallationDuty?.Research ?? [])
                .Where(action => action.Status is "reserved" or "drafted")
                .Select(action => (row.RoleId, row.InstallationDuty!.Duty, row.Key, Action: action)))
            .DistinctBy(row => row.Action.Id).ToArray();
        var cutoff = now.AddDays(-7);
        var model = rows.Where(row => row.ModelWatch is not null && row.CreatedAtUtc >= cutoff).ToArray();
        if (duties.Any(row => IsUnreconciled(row.Action)) || model.Any(row => row.Tokens > 0 && row.CostUsd is null))
            return [];

        var assignments = scheduling.AssignmentLedger(state => (state, state.Assignments
            .SelectMany(row => row.Occurrences
                .Where(item => item.Reservation is not null &&
                    (item.Reservation.Status is "reserved" or "drafted" || item.Execution is not null))
                .Select(item => (RoleId: row.Revisions[item.Revision - 1].Preview.Draft.TeamMember,
                    Duty: "assignment", Key: item.Key, Action: BudgetedAssignment(item)))
                // Unresolved reservations for cancelled assignments age out of the weekly budget.
                .Where(entry => entry.Action.AtUtc >= cutoff
                    || row.State != "cancelled" && entry.Action.Status == "reserved"))
            .ToArray()));
        var week = duties.Where(row => row.Action.AtUtc >= cutoff || row.Action.Status == "reserved")
            .Concat(assignments).ToArray();
        var teamMember = week.Where(row => row.RoleId == role).ToArray();
        var costRole = role == InstallationMeasurements.CostRole;
        var limits = InstallationAssignments.Limits(role);
        var dutyLimit = duty == "assignment" ? (limits.AssignmentTokens, limits.AssignmentUsd)
            : costRole ? (50_000L, 1.50m) : (75_000L, 3m);
        var sharedTokens = model.Sum(row => row.Tokens);
        var sharedUsd = (decimal)model.Sum(row => row.CostUsd ?? 0);
        return
        [
            (460_000 - week.Sum(row => row.Action.ReservedTokens) - sharedTokens,
                17m - week.Sum(row => row.Action.ReservedUsd) - sharedUsd),
            (Math.Min(limits.TeamMemberTokens, activation.Allowance.TokensPerWeek) - teamMember.Sum(row => row.Action.ReservedTokens)
                - (costRole ? sharedTokens : 0),
                limits.TeamMemberUsd - teamMember.Sum(row => row.Action.ReservedUsd) - (costRole ? sharedUsd : 0)),
            (dutyLimit.Item1 - teamMember.Where(row => row.Duty == duty).Sum(row => row.Action.ReservedTokens),
                dutyLimit.Item2 - teamMember.Where(row => row.Duty == duty).Sum(row => row.Action.ReservedUsd)),
            (25_000 - week.Where(row => row.Key == occurrence).Sum(row => row.Action.ReservedTokens),
                1m - week.Where(row => row.Key == occurrence).Sum(row => row.Action.ReservedUsd)),
        ];
    }

    private static InstallationResearch BudgetedAssignment(AssignmentOccurrence item)
    {
        var reservation = item.Reservation!;
        if (item.Execution?.LastChargeAtUtc is { } chargedAt)
            reservation = reservation with { AtUtc = chargedAt };
        if (item.Execution is not { State: "published" or "cancelled" or "budget-exhausted" } &&
            reservation.Status != "released")
            return reservation;
        var charge = item.Execution?.Spent.Add(item.Execution.Unreconciled) ?? new();
        return reservation with { ReservedTokens = charge.Tokens, ReservedUsd = charge.Usd };
    }

    internal (long Tokens, decimal Usd, string? Hold) AssignmentEnvelope(string role,
        TeamMemberActivationV1 activation, string occurrence, decimal cap, DateTime now)
    {
        var balances = Balances(role, activation, now, "assignment", occurrence);
        if (balances.Length == 0) return (0, 0, "usage-unreconciled");
        var rate = prices.Estimate(InstallationMeasurements.StandardModel, MaximumInput, MaximumAssignmentOutput, 0, 0, now);
        if (!rate.ModelKnown) return (0, 0, "unpriced-route");
        var output = OutputAllowance(balances.Min(row => row.Tokens), Math.Min(cap, balances.Min(row => row.Usd)),
            (decimal)rate.InputUsd, (decimal)rate.OutputUsd);
        return output is { } allowed
            ? (MaximumInput + allowed, (decimal)rate.InputUsd + allowed * (decimal)rate.OutputUsd / MaximumAssignmentOutput, null)
            : (0, 0, "budget-exhausted");
    }

    internal static long? OutputAllowance(long tokens, decimal usd, decimal inputUsd, decimal fullOutputUsd)
    {
        if (usd < inputUsd || tokens < MaximumInput + MinimumOutput) return null;
        var output = Math.Min(MaximumAssignmentOutput, tokens - MaximumInput);
        if (fullOutputUsd > 0)
            output = (long)Math.Min(output, decimal.Floor((usd - inputUsd) * MaximumAssignmentOutput / fullOutputUsd));
        return output >= MinimumOutput ? output : null;
    }

    internal bool IsUnreconciled(InstallationResearch action)
    {
        if (action.Status == "reserved") return false;
        var project = projects.FindById(action.Project!);
        // Research is drafted in backlog. GP-2 has no execution grant. If a
        // person promotes a card, hold metered admissions until its usage can
        // be reconciled by a producer that supplies a bounded execution receipt.
        var card = project is null ? null : scanner.FindJob(action.Id, project.StorageLocation);
        return card is null || card.State != TaskStates.Backlog;
    }

    private void Publish(TeamMemberOccurrenceReceipt receipt, InstallationResearch action, TeamMemberActivationV1 activation)
    {
        if (receipt.ActivationRevision != activation.ActivationRevision) return;
        var target = projects.FindById(action.Project!);
        if (target is not { Archived: false }) return;
        var found = FindReservedCard(action, target);
        var source = Source(receipt);
        if (found is not null && found.CreationSource != source) return;
        if (found is not null)
        {
            ConfirmDraft(receipt, action, found);
            return;
        }
        var key = tasks.CreateInstallationResearch(new CreateTaskRequest
        {
            Id = action.Id,
            Project = target.Id,
            Title = receipt.RoleId == InstallationMeasurements.CostRole
                ? "Investigate installation efficiency evidence" : "Diagnose integration or test evidence",
            Agent = "codex",
            CliType = "codex",
            CreationSource = source,
            CreatedBy = TimelineActors.TeamMember(receipt.TeamMemberId, receipt.Key),
            OwnerClientId = activation.ActivatedBy,
            Mode = TaskModes.Research,
            TargetState = TaskStates.Backlog,
            Model = InstallationMeasurements.StandardModel,
            ThinkingLevel = InstallationMeasurements.StandardEffort,
            ModelExplicit = true,
            ThinkingLevelExplicit = true,
            AllowWebAccess = false,
            NoBranchExpected = true,
            RequiresIntegration = false,
            PromptMarkdown = $"""
                Prepare a bounded diagnostic report for the installation {receipt.InstallationDuty!.Duty} duty.
                Cite the triggering evidence, state what is reproducible, and identify the responsible owner and next check.
                Integration, route settings and test policy remain with their existing owners.
                The installation Owner can retrieve the evidence from /api/team-members/installation/duties/{receipt.InstallationDuty.Duty}
                using occurrence {receipt.Key} and finding {action.Id}.
                Reserved envelope: {MaximumInput} input tokens and {action.ReservedTokens - MaximumInput} output tokens.
                """,
        });
        if (key is not null)
            scheduling.RecordInstallationResearch(receipt.Key, action with { Status = "drafted", Card = key });
    }

    internal TaskInfo? FindReservedCard(InstallationResearch action, ProjectRecord target)
    {
        var found = scanner.FindJob(action.Id, target.StorageLocation);
        // A crash can occur after the task files are written and before the
        // task index publishes the card.
        return found ?? (CanReadTasks(target) ? TaskScannerService.FindMatches(
            scanner.ScanWatchPathRaw(target.StorageLocation), action.Id, target.StorageLocation).SingleOrDefault() : null);
    }

    private bool CanReadTasks(ProjectRecord target) => Directory.Exists(target.StorageLocation) &&
        scanner.GetWatchPaths().Any(entry => WatchPathComparison.PathsEqual(entry.Path, target.StorageLocation));

    private void ConfirmDraft(TeamMemberOccurrenceReceipt receipt, InstallationResearch action, TaskInfo found)
    {
        // Older writes could publish metadata before saving the prompt.
        if (!File.Exists(Path.Combine(found.FolderPath, "prompt.md")))
        {
            if (action.Reason != "draft-prompt-unavailable")
                scheduling.RecordInstallationResearch(receipt.Key, action with { Reason = "draft-prompt-unavailable" });
            return;
        }
        scheduling.RecordInstallationResearch(receipt.Key, action with { Status = "drafted", Reason = null, Card = found.Id });
    }

    private static string Source(TeamMemberOccurrenceReceipt receipt) => $"installation-persona:{receipt.Key}";

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32].ToLowerInvariant();
}
