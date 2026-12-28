using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Runtime;
using AgentStudio.Tags;

namespace AgentStudio.Deploy;

/// <param name="Id">Actor of the audit log, for example <c>human:owner</c>.</param>
public sealed record StudioVersionActor(string Id, string? Name, bool IsOwner);

/// <summary>AGT-5537: collects the facts about the next version of Studio, asks the policy and applies the Owner's changes.</summary>
public sealed class StudioVersionService(StudioVersionStore store, DeployRecordStore records, InstanceDeployService instance,
    TaskScannerService scanner, WorkspaceRegistry workspaces, WorkspaceSettingsService workspaceSettings, TimeProvider clock,
    BuildIdentity? identity = null)
{
    private static readonly StudioVersionOwnerFact UnreadableCards = new("cards", "cards of the version");

    public StudioVersionResponse View(bool canWrite)
    {
        var state = store.Read();
        // The next version is live now, so nothing waits any more.
        return Answer(state, Running(state.Next?.Question.Commit) ? null : state.Next, canWrite);
    }

    /// <summary>Answers the deploy service. Studio shows the version of the last question as the next one.</summary>
    public StudioVersionResponse Ask(StudioVersionQuestion question)
    {
        var (cards, detail) = records.CardRange(instance.SourceProject, question.LiveCommit, question.Commit);
        var next = new NextStudioVersion(question, cards, detail, clock.GetUtcNow());
        return Answer(store.Remember(next), next, canWrite: false);
    }

    private StudioVersionResponse Answer(StudioVersionState state, NextStudioVersion? next, bool canWrite)
    {
        var zone = AgentStudio.Operator.OperatorNowReader.Zone(workspaces, workspaceSettings);
        if (next is null) return new(StudioVersionSettingsResponse.From(state, zone), null, null, canWrite);
        var ownerFacts = OwnerFacts(next);
        return new(StudioVersionSettingsResponse.From(state, zone), NextStudioVersionResponse.From(next, ownerFacts, state.Start),
            Decide(state, next, ownerFacts, zone), canWrite);
    }

    public DeployOutcome<StudioVersionState> SetHold(bool on, string? reason, StudioVersionActor actor)
        => store.Change(actor.Id, "studio-version.hold", "studio-version", new { On = on, Reason = reason }, state =>
        {
            // The deploy service must not replace the name and the reason of a person.
            if (on && state.Hold.On && !actor.IsOwner) return DeployOutcome<StudioVersionState>.Ok(state);
            var now = clock.GetUtcNow();
            return DeployOutcome<StudioVersionState>.Ok(state with
            {
                Hold = new(on, actor.Id, actor.Name, now, reason, on ? state.Hold.OffAtUtc : now),
            });
        });

    public DeployOutcome<StudioVersionState> Refuse(string commit, string? reason, StudioVersionActor actor)
        => store.Change(actor.Id, "studio-version.refuse", commit, new { Reason = reason }, state =>
            DeployOutcome<StudioVersionState>.Ok(state.IsRefused(commit) ? state : state with
            {
                Refused = [.. state.Refused, new(commit, actor.Id, actor.Name, clock.GetUtcNow(), reason)],
                // An old start must not come back when the refusal is taken back.
                Start = state.Start?.Commit == commit ? null : state.Start,
            }));

    public DeployOutcome<StudioVersionState> TakeBackRefusal(string commit, StudioVersionActor actor)
        => store.Change(actor.Id, "studio-version.refusal-taken-back", commit, new { }, state => state.IsRefused(commit)
            ? DeployOutcome<StudioVersionState>.Ok(state with { Refused = [.. state.Refused.Where(item => item.Commit != commit)] })
            : DeployOutcome<StudioVersionState>.NotFound("This commit is not refused."));

    /// <summary>Records the start by the Owner. The switch unit reads it with its next question.</summary>
    public DeployOutcome<StudioVersionState> Start(string commit, StudioVersionActor actor)
        => store.Change(actor.Id, "studio-version.start", commit,
            new { OwnerFacts = store.Read().Next is { } next && next.Question.Commit == commit ? OwnerFacts(next) : [] }, state =>
        {
            if (state.IsRefused(commit))
                return DeployOutcome<StudioVersionState>.Conflict("This commit is refused. Take the refusal back first.");
            if (state.Next?.Question.Commit != commit || Running(commit))
                return DeployOutcome<StudioVersionState>.Conflict("This commit is not the next version.");
            return DeployOutcome<StudioVersionState>.Ok(state with { Start = new(commit, actor.Id, actor.Name, clock.GetUtcNow()) });
        });

    private StudioVersionStartDecision Decide(StudioVersionState state, NextStudioVersion next,
        IReadOnlyList<StudioVersionOwnerFact> ownerFacts, TimeZoneInfo zone)
    {
        var commit = next.Question.Commit;
        // The journal wins: its copy of a record can be newer than the one in Studio.
        var switches = next.Question.Switches.Concat(records.Records().Select(SwitchOf).OfType<StudioVersionSwitch>())
            .DistinctBy(item => item.Id, StringComparer.Ordinal).ToLookup(item => item.WentBack, item => item.AtUtc);
        return MonolithTransitionAdapter.StudioVersionStart(new(clock.GetUtcNow(), zone, state.Limits,
            state.Hold.On, next.Question.HoldFile, state.Hold.OffAtUtc, [.. switches[true]], state.IsRefused(commit),
            ownerFacts, state.Start?.Commit == commit, [.. switches[false]]));
    }

    /// <summary>The changes from the preparation, and the cards that ask for the Owner.</summary>
    private List<StudioVersionOwnerFact> OwnerFacts(NextStudioVersion next)
    {
        var facts = next.Question.OwnerFacts.ToList();
        // A card that cannot be read may wait for the Owner.
        if (next.Cards is null || next.CardsDetail is not null) facts.Add(UnreadableCards);
        var keys = (next.Cards ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (keys.Count > 0)
            facts.AddRange(scanner.ScanAllJobsWithArchive()
                .Where(task => task.Key is { } key && keys.Contains(key)
                    && task.Tags.Contains(TagRegistryService.WaitForOwner, StringComparer.OrdinalIgnoreCase))
                .Select(task => task.Key!).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)
                .Select(key => new StudioVersionOwnerFact("card", key)));
        return facts;
    }

    /// <summary>What a deploy record of this installation says about the server, or null when it did not change the version.</summary>
    internal static StudioVersionSwitch? SwitchOf(DeployRecord record)
    {
        if (record.Project is not null || record.EnvironmentId is not null) return null;
        if (record.Outcome == "rolled-back")
            return new(record.Id, record.EndedAtUtc ?? record.StartedAtUtc, WentBack: true);
        // A record of the hosts names the live commit twice and switches no server.
        if (string.Equals(record.FromCommit, record.ToCommit, StringComparison.OrdinalIgnoreCase)) return null;
        var step = record.Steps?.FirstOrDefault(item => item.Name == "Server switch" && item.Outcome == "succeeded");
        return step is null && record.Outcome != "succeeded" ? null
            : new(record.Id, step?.StartedAtUtc ?? record.StartedAtUtc, WentBack: false);
    }

    private bool Running(string? commit)
        => commit is not null && string.Equals(identity?.Commit, commit, StringComparison.OrdinalIgnoreCase);
}
