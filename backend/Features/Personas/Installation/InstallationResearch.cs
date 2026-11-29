using System.Security.Cryptography;
using System.Text;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Personas;

public sealed record InstallationFinding(string Condition, string Kind, DateTime OpenedAtUtc, IReadOnlyList<string> Evidence);
public sealed record InstallationResearch(string Id, string Condition, string Status, string? Reason,
    string? Project, string? Card, long ReservedTokens, decimal ReservedUsd, DateTime AtUtc);

public sealed class InstallationResearchCards(IConfiguration config, ProjectRegistry projects,
    TaskScannerService scanner, TaskMutationService tasks, ITokenPricing prices, PersonaSchedulingService scheduling)
{
    private const long MaximumInput = 10_000;
    private const long MaximumOutput = 15_000;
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

    internal void Reconcile(PersonaOccurrenceReceipt receipt, PersonaActivationV1 activation, DateTime now)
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

            var target = projects.FindByIdOrDisplayName(config["InstallationPersonas:MaintenanceProject"]);
            var running = attempts.Where(row => row.Action.Status is "reserved" or "drafted")
                .DistinctBy(row => row.Action.Id).ToArray();
            var accountingOpen = running.Any(row => IsUnreconciled(row.Action));
            var week = running.Where(row => row.Action.AtUtc >= now.AddDays(-7)
                || row.Action.Status == "reserved").ToArray();
            var persona = week.Where(row => row.Row.RoleId == receipt.RoleId).ToArray();
            var allocated = persona.Where(row => row.Row.InstallationDuty!.Duty == duty.Duty).ToArray();
            var modelWatch = scheduling.Receipts(receipt.WorkspaceId)
                .Where(row => row.ModelWatch is not null && row.CreatedAtUtc > now.AddDays(-7)).ToArray();
            var sharedTokens = modelWatch.Sum(row => row.Tokens);
            var sharedUsd = (decimal)modelWatch.Sum(row => row.CostUsd ?? 0);
            var costRole = receipt.RoleId == InstallationMeasurements.CostRole;
            var limits = costRole ? (Persona: (180_000, 6m), Duty: (50_000, 1.50m))
                : (Persona: (100_000, 4m), Duty: (75_000, 3m));

            (long Tokens, decimal Usd) Remaining(IEnumerable<(PersonaOccurrenceReceipt Row, InstallationResearch Action)> rows,
                long limitTokens, decimal limitUsd, long extraTokens = 0, decimal extraUsd = 0) =>
                (limitTokens - rows.Sum(row => row.Action.ReservedTokens) - extraTokens,
                 limitUsd - rows.Sum(row => row.Action.ReservedUsd) - extraUsd);

            (long Tokens, decimal Usd)[] balances =
            [
                Remaining(week, 460_000, 17m, sharedTokens, sharedUsd),
                Remaining(persona, Math.Min(limits.Persona.Item1, activation.Allowance.TokensPerWeek),
                    limits.Persona.Item2, costRole ? sharedTokens : 0, costRole ? sharedUsd : 0),
                Remaining(allocated, limits.Duty.Item1, limits.Duty.Item2),
                Remaining(week.Where(row => row.Row.Key == receipt.Key), 25_000, 1m),
            ];
            var available = balances.Min(row => row.Tokens);
            var dollars = balances.Min(row => row.Usd);
            var rate = prices.Estimate(InstallationMeasurements.StandardModel, MaximumInput, MaximumOutput, 0, 0, now);
            var output = OutputAllowance(available, dollars, (decimal)rate.InputUsd, (decimal)rate.OutputUsd);

            var reason = target is not { Archived: false } ? "maintenance-project-unavailable"
                : !rate.ModelKnown ? "unpriced-route"
                : accountingOpen || modelWatch.Any(row => row.Tokens > 0 && row.CostUsd is null) ? "usage-unreconciled"
                : output is null ? "budget-exhausted" : null;

            var action = new InstallationResearch(id, finding.Condition, reason is null ? "reserved" : "waiting", reason,
                target?.Id, null, reason is null ? MaximumInput + output!.Value : 0,
                reason is null ? (decimal)rate.InputUsd + output!.Value * (decimal)rate.OutputUsd / MaximumOutput : 0, now);
            scheduling.RecordInstallationResearch(receipt.Key, action);
            if (reason is null) Publish(receipt, action, activation);
        }
    }

    internal static long? OutputAllowance(long tokens, decimal usd, decimal inputUsd, decimal fullOutputUsd)
    {
        if (usd < inputUsd || tokens < MaximumInput + MinimumOutput) return null;
        var output = Math.Min(MaximumOutput, tokens - MaximumInput);
        if (fullOutputUsd > 0)
            output = (long)Math.Min(output, decimal.Floor((usd - inputUsd) * MaximumOutput / fullOutputUsd));
        return output >= MinimumOutput ? output : null;
    }

    private bool IsUnreconciled(InstallationResearch action)
    {
        if (action.Status == "reserved") return false;
        var project = projects.FindById(action.Project!);
        // Research is drafted in backlog. GP-2 has no execution grant. If a
        // person promotes a card, hold metered admissions until its usage can
        // be reconciled by a producer that supplies a bounded execution receipt.
        var card = project is null ? null : scanner.FindJob(action.Id, project.StorageLocation);
        return card is null || card.State != TaskStates.Backlog;
    }

    private void Publish(PersonaOccurrenceReceipt receipt, InstallationResearch action, PersonaActivationV1 activation)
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
            CreatedBy = TimelineActors.Persona(receipt.PersonaId, receipt.Key),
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
                The installation Owner can retrieve the evidence from /api/personas/installation/duties/{receipt.InstallationDuty.Duty}
                using occurrence {receipt.Key} and finding {action.Id}.
                Reserved envelope: {MaximumInput} input tokens and {action.ReservedTokens - MaximumInput} output tokens.
                """,
        });
        if (key is not null)
            scheduling.RecordInstallationResearch(receipt.Key, action with { Status = "drafted", Card = key });
    }

    private TaskInfo? FindReservedCard(InstallationResearch action, ProjectRecord target)
    {
        var found = scanner.FindJob(action.Id, target.StorageLocation);
        // A crash can occur after the task files are written and before the
        // task index publishes the card.
        return found ?? (CanReadTasks(target) ? TaskScannerService.FindMatches(
            scanner.ScanWatchPathRaw(target.StorageLocation), action.Id, target.StorageLocation).SingleOrDefault() : null);
    }

    private bool CanReadTasks(ProjectRecord target) => Directory.Exists(target.StorageLocation) &&
        scanner.GetWatchPaths().Any(entry => WatchPathComparison.PathsEqual(entry.Path, target.StorageLocation));

    private void ConfirmDraft(PersonaOccurrenceReceipt receipt, InstallationResearch action, TaskInfo found)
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

    private static string Source(PersonaOccurrenceReceipt receipt) => $"installation-persona:{receipt.Key}";

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32].ToLowerInvariant();
}
