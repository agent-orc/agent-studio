using System.Globalization;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>What a host's reports say about its sign-in at one provider.</summary>
public enum ProviderSignInState
{
    /// <summary>No fresh report, or one that says nothing about the sign-in (a rate limit, a network failure).</summary>
    Unknown,
    Valid,
    Invalid,
}

/// <summary>
/// The unbroken run of equal sign-in reports of one runner for one provider.
/// <see cref="SinceUtc"/> is the first report of the run and
/// <see cref="Reports"/> how many followed each other; a runner checks once a minute.
/// </summary>
public sealed record ProviderSignInRun(ProviderSignInState State, DateTime SinceUtc, int Reports,
    DateTime LastReportUtc, DateTime FreshUntilUtc);

/// <summary>One machine whose sign-in a request names: id, display name and the time since when it is invalid.</summary>
public sealed record StallSignInHost(string HostId, string Name, DateTime SinceUtc);

/// <summary>
/// Machines that lost their sign-in at the same provider together, and the
/// number of waiting cards that need this provider.
/// </summary>
public sealed record StallSignInFacts(string Provider, IReadOnlyList<StallSignInHost> Hosts, int WaitingCards);

/// <summary>
/// AGT-5480: when an invalid provider sign-in is confirmed, which machines
/// share one request to the Owner, when the request closes and what it says.
/// The text names machines and times only, never a report's detail.
/// </summary>
public static class ProviderSignInPolicy
{
    /// <summary>An invalid sign-in must last this long, over at least two reports, before the Owner is asked.</summary>
    public static readonly TimeSpan ConfirmAfter = TimeSpan.FromMinutes(3);

    /// <summary>Machines that became invalid within this time of the first one share its request.</summary>
    public static readonly TimeSpan GroupWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Reports of the same state in a row that confirm it. A restarted runner
    /// may report its first state before the provider answered.
    /// </summary>
    private const int MinReports = 2;

    public const string RequestReason = "sign-in-required";
    public const string RecoveredOutcome = "sign-in works again";

    /// <summary>
    /// Reads one advertised <c>provider-auth:*</c> capability. An older runner
    /// contract sends only the signal, a newer one also the health outcome.
    /// </summary>
    public static ProviderSignInState Classify(CapabilityHealthDto capability)
    {
        if (capability.CredentialHealth == "invalid" || capability.HealthOutcome == "credential_invalid"
            || capability.Signal is "signed-out" or "credential_invalid" or ProviderAccessClassifier.SignInExpiredSignal
                or ProviderAccessClassifier.InteractiveSignInUnsupportedSignal)
            return ProviderSignInState.Invalid;
        // "unverified" marks a binary that is present while the provider did not confirm a session.
        var confirmed = capability.AdvertisedStatus is "ready" or "degraded"
            && capability.Signal is "ok" or "healthy" or "busy" or "credentials-expiring"
            && capability.HealthOutcome is null or "healthy"
            && capability.Detail?.StartsWith("unverified", StringComparison.OrdinalIgnoreCase) != true;
        return confirmed ? ProviderSignInState.Valid : ProviderSignInState.Unknown;
    }

    /// <summary>Adds one report: it extends a run of the same state, or starts a new one after a change or a gap.</summary>
    public static ProviderSignInRun Next(ProviderSignInRun? run, ProviderSignInState state,
        DateTime reportedAtUtc, DateTime freshUntilUtc)
    {
        if (run is null || run.State != state || reportedAtUtc > run.FreshUntilUtc)
            return new ProviderSignInRun(state, reportedAtUtc, 1, reportedAtUtc, freshUntilUtc);
        return reportedAtUtc <= run.LastReportUtc ? run
            : run with { Reports = run.Reports + 1, LastReportUtc = reportedAtUtc, FreshUntilUtc = freshUntilUtc };
    }

    /// <summary>
    /// The sign-in of one machine over all its runner roles. One confirmed
    /// invalid role is enough for invalid; valid needs every role. Anything
    /// between, for example a single failed check, stays unknown.
    /// </summary>
    public static (ProviderSignInState State, DateTime SinceUtc) Host(
        IReadOnlyCollection<ProviderSignInRun> roles, DateTime nowUtc)
    {
        var invalid = roles.Where(run => run.State == ProviderSignInState.Invalid && Confirmed(run, nowUtc)
            && nowUtc - run.SinceUtc >= ConfirmAfter).ToArray();
        if (invalid.Length > 0) return (ProviderSignInState.Invalid, invalid.Min(run => run.SinceUtc));
        return roles.Count > 0 && roles.All(run => run.State == ProviderSignInState.Valid && Confirmed(run, nowUtc))
            ? (ProviderSignInState.Valid, roles.Max(run => run.SinceUtc))
            : (ProviderSignInState.Unknown, nowUtc);
    }

    private static bool Confirmed(ProviderSignInRun run, DateTime nowUtc)
        => run.Reports >= MinReports && run.FreshUntilUtc > nowUtc;

    /// <summary>
    /// Splits the machines of one provider into requests: each starts with the
    /// earliest machine left and takes the ones that followed within <see cref="GroupWindow"/>.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<StallSignInHost>> Group(IEnumerable<StallSignInHost> hosts)
    {
        var groups = new List<List<StallSignInHost>>();
        foreach (var host in Ordered(hosts))
        {
            if (groups.Count > 0 && host.SinceUtc - groups[^1][0].SinceUtc <= GroupWindow) groups[^1].Add(host);
            else groups.Add([host]);
        }
        return groups;
    }

    /// <summary>The machines of an open request with every later one that still belongs to it.</summary>
    public static IReadOnlyList<StallSignInHost> Extend(IReadOnlyList<StallSignInHost> open,
        IEnumerable<StallSignInHost> unnamed)
    {
        var first = open.Min(host => host.SinceUtc);
        var last = first + GroupWindow;
        return [.. open, .. Ordered(unnamed.Where(host => host.SinceUtc >= first - GroupWindow && host.SinceUtc <= last))];
    }

    /// <summary>A request closes only when every machine it names reports a valid sign-in.</summary>
    public static bool Recovered(IEnumerable<ProviderSignInState> named)
    {
        var states = named.ToArray();
        return states.Length > 0 && states.All(state => state == ProviderSignInState.Valid);
    }

    public static string Title(string provider, IReadOnlyList<StallSignInHost> hosts)
        => $"Sign in to {Name(provider)} again on " + (hosts.Count == 1 ? hosts[0].Name : $"{hosts.Count} machines");

    /// <summary>The request to the Owner: a proposal that changes nothing by itself.</summary>
    public static StallInterventionPlan Plan(StallSignInFacts facts)
    {
        var request = Request(facts);
        return new StallInterventionPlan(StallInterventionActions.ProposeProviderLogin, AutonomyClass.A2,
            RequestReason, facts.Hosts[0].HostId,
            $"The {Name(facts.Provider)} sign-in is invalid on {string.Join(", ", facts.Hosts.Select(host => host.Name))}.",
            "A proposal is ready for operator review. No action was taken.", request,
            string.Empty, string.Empty, string.Empty, 0, Provider: facts.Provider, Proposal: request,
            SignInHosts: facts.Hosts);
    }

    private static string Request(StallSignInFacts facts)
    {
        var provider = Name(facts.Provider);
        var machines = facts.Hosts.Select(host => string.Create(CultureInfo.InvariantCulture,
            $"{host.Name} (since {host.SinceUtc:yyyy-MM-dd HH:mm} UTC)")).ToArray();
        var named = machines.Length == 1 ? machines[0]
            : string.Join(", ", machines[..^1]) + " and " + machines[^1];
        return $"The Owner has to sign in to {provider} again on {named}. " + (facts.WaitingCards == 1
            ? $"1 waiting card needs {provider}." : $"{facts.WaitingCards} waiting cards need {provider}.");
    }

    private static IEnumerable<StallSignInHost> Ordered(IEnumerable<StallSignInHost> hosts)
        => hosts.OrderBy(host => host.SinceUtc).ThenBy(host => host.HostId, StringComparer.Ordinal);

    private static string Name(string provider)
        => provider.Length == 0 ? "the provider" : char.ToUpperInvariant(provider[0]) + provider[1..];
}
