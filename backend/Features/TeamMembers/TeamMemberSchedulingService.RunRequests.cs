namespace AgentStudio.TeamMembers;

/// <summary>
/// Accepted "Run now" requests (AGT-5409). They are stored with the receipts, so a restart keeps them,
/// and the sweep that plans a request removes it in the same atomic save.
/// </summary>
public sealed partial class TeamMemberSchedulingService
{
    /// <summary>Stores a request, or returns the one that is still waiting to be planned.</summary>
    internal TeamMemberTrigger RequestRun(string workspaceId, string instance, DateTime now)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            if (state.RunRequests.TryGetValue(instance, out var waiting)) return waiting;
            var request = new TeamMemberTrigger(now, ManualRunTrigger, "run-now:" + Guid.NewGuid().ToString("N"));
            Save(workspaceId, state with
            {
                RunRequests = new Dictionary<string, TeamMemberTrigger>(state.RunRequests) { [instance] = request },
            });
            return request;
        }
    }

    internal bool HasRunRequests(string workspaceId)
    {
        lock (_gate) return Load(workspaceId).RunRequests.Count > 0;
    }

    /// <summary>The request of a member that no sweep has planned yet, or null.</summary>
    internal TeamMemberTrigger? RunRequest(string workspaceId, string instance)
    {
        lock (_gate) return Load(workspaceId).RunRequests.GetValueOrDefault(instance);
    }

    /// <summary>
    /// The newest run of a member and the request that no sweep has planned yet. An open Run now session
    /// comes before later runs, because its owner waits for it. Waiting runs that no sweep retries any more are left out.
    /// </summary>
    internal (TeamMemberTrigger? Request, TeamMemberOccurrenceReceipt? Run, bool Publishing) LatestRun(
        string workspaceId, TeamMemberActivationV1 activation, DateTime now)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            if (state.RunRequests.TryGetValue(activation.InstanceId ?? activation.TeamMemberId, out var request))
                return (request, null, false);
            var run = state.Receipts.Where(row => Owns(activation, row) && (row.State != TeamMemberOccurrenceStates.Waiting
                    || row.WindowEndUtc.AddDays(7) > now && row.DescriptorRevision == activation.DescriptorRevision))
                .OrderByDescending(row => IsOpen(row) && row.TriggerKinds.Contains(ManualRunTrigger))
                .ThenByDescending(row => row.CreatedAtUtc).ThenByDescending(row => row.WindowEndUtc).FirstOrDefault();
            return (null, run, run is not null && state.PendingReports?.ContainsKey(run.Key) == true);
        }
    }

    private static bool IsOpen(TeamMemberOccurrenceReceipt receipt)
        => receipt.State is TeamMemberOccurrenceStates.Waiting or TeamMemberOccurrenceStates.Admitted or TeamMemberOccurrenceStates.Claimed;

    private static Dictionary<string, TeamMemberTrigger> DueRunRequests(State state, DateTime now)
        => state.RunRequests.Where(pair => pair.Value.At <= now).ToDictionary(StringComparer.Ordinal);

    /// <summary>
    /// Removes the requests this sweep handled. A request that led to no run leaves a failed one with
    /// its reason, so that no accepted request ends without an answer.
    /// </summary>
    private static State SettleRunRequests(State state, string workspaceId, DateTime now,
        Dictionary<string, TeamMemberTrigger> requests, IReadOnlyList<TeamMemberActivationV1> activations,
        IReadOnlyDictionary<string, IReadOnlyList<TeamMemberTrigger>> triggers,
        List<TeamMemberOccurrenceReceipt> receipts, List<TeamMemberOccurrenceReceipt> changed)
    {
        if (requests.Count == 0) return state;
        foreach (var (instance, request) in requests)
        {
            var activation = activations.FirstOrDefault(row => (row.InstanceId ?? row.TeamMemberId) == instance);
            if (activation is null || receipts.Any(row => row.TriggerRefs.Contains(request.Ref, StringComparer.Ordinal))) continue;
            var fleet = FleetOperatorPolicy.Is(activation);
            // A fleet diagnosis has one run per day; the request opens or joins that run.
            if (fleet && receipts.Any(row => Owns(activation, row) && IsOpen(row))) continue;
            var reason = activation.State is not (TeamMemberStates.Active or TeamMemberStates.Shadow)
                ? TeamMemberRunReasons.MemberNotRunning
                : activation.Hiring is { Onboarded: false } ? TeamMemberRunReasons.GrantNotLive
                : fleet ? triggers.GetValueOrDefault(instance) is { Count: > 0 } ? "fleet-session-limit" : "no-current-unresolved-cases"
                : TeamMemberRunReasons.RoleWithoutSessions;
            var row = new TeamMemberOccurrenceReceipt(
                Key(workspaceId, instance, request.At, activation.DescriptorRevision), workspaceId, activation.TeamMemberId,
                activation.RoleId ?? activation.Descriptor.Id, activation.DescriptorRevision, request.At, now,
                TeamMemberOccurrenceStates.Failed, reason, [request.Ref], null)
            {
                ActivationRevision = activation.ActivationRevision,
                DescriptorDigest = activation.DescriptorDigest,
                TriggerKinds = [ManualRunTrigger],
                FinishedAtUtc = now,
            };
            receipts.Add(row);
            changed.Add(row);
        }
        return state with
        {
            RunRequests = state.RunRequests.Where(pair => !requests.ContainsKey(pair.Key))
                .ToDictionary(StringComparer.Ordinal),
        };
    }
}
