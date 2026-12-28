using System.Security.Cryptography;
using System.Text;
using AgentStudio.Clients;
using AgentStudio.TaskServer.Contracts;
using static AgentStudio.TaskServer.Contracts.RunnerEnrollmentRequestProtocol;

namespace AgentStudio.Security;

public sealed record RunnerEnrollmentRequestView(string Id, string ComparisonCode, string Name, string Purpose,
    int Cores, long MemoryBytes, string OperatingSystem, IReadOnlyList<string> Projects, IReadOnlyList<string> Scopes,
    DateTime RequestedAt, DateTime ExpiresAt);

public sealed record PendingRunnerEnrollment(RunnerEnrollmentRequestView Request, string ProofHash,
    List<string>? ApprovedProjects = null, string? DecidedBy = null, DateTime? DecidedAt = null, DateTime? UsedAt = null)
{
    internal string StatusAt(DateTime now) => UsedAt is not null ? Used
        : DecidedAt is not null && ApprovedProjects is null ? Rejected
        : Request.ExpiresAt <= now ? Expired
        : ApprovedProjects is not null ? Approved : Pending;
}

public sealed partial class AccessSecurityStore
{
    public StartedRunnerEnrollmentRequest RequestRunnerEnrollment(StartRunnerEnrollmentRequest input)
    {
        var name = input.Name?.Trim();
        if (name is not { Length: > 0 and <= 100 }
            || name.Any(c => char.IsControl(c) || c is '"' or '\\' or '$' or '`'))
            throw new SecurityOperationException(400, "invalid-host-name", "Enter a host name of up to 100 characters without shell metacharacters.");
        var scopes = input.Purpose switch
        {
            HostRoles.Coding => (string[])[.. RunnerScopes.Minimum, RunnerScopes.RepositoryWrite],
            HostRoles.Review => [.. RunnerScopes.Minimum, RunnerScopes.RepositoryRead],
            HostRoles.Deploy => [RunnerScopes.Deploy],
            _ => throw new SecurityOperationException(400, "invalid-purpose", "Choose coding, review, or deploy."),
        };
        if (input.Cores <= 0 || input.MemoryBytes < 0
            || input.OperatingSystem is not { Length: > 0 and <= 160 } os || os.Any(char.IsControl))
            throw new SecurityOperationException(400, "invalid-host-facts", "Report the host's cores, memory, and operating system.");
        if (input.Projects is { Count: > 64 } || (input.Projects ?? []).Any(project =>
                project is not { Length: > 0 and <= 80 } || string.IsNullOrWhiteSpace(project)
                || project.Trim() == RunnerProjectBinding.AllProjects || project.Any(char.IsControl)))
            throw new SecurityOperationException(400, "invalid-projects", "Provide up to 64 explicit project IDs.");
        if (input.ProofHash is not { Length: 64 } || !input.ProofHash.All(Uri.IsHexDigit))
            throw new SecurityOperationException(400, "invalid-enrollment-proof", "The host must supply a proof verifier.");

        lock (_gate)
        {
            var state = StateLocked();
            var now = Now;
            var open = state.RunnerEnrollmentRequests.Where(request => request.StatusAt(now) is Pending or Approved).ToArray();
            if (open.Length >= 64)
                throw new SecurityOperationException(429, "enrollment-queue-full", "The host enrollment queue is full. Try again after pending requests are decided or expire.");

            string code;
            do
            {
                code = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).Insert(4, "-");
            } while (open.Any(request => request.Request.ComparisonCode == code));

            var request = new RunnerEnrollmentRequestView(Guid.NewGuid().ToString("N"), code, name, input.Purpose,
                input.Cores, input.MemoryBytes, os, NormalizeProjects(input.Projects), scopes, now, now + Lifetime);
            var next = Copy(state);
            // Keep recent terminal requests for callers that are finishing their wait.
            next.RunnerEnrollmentRequests.RemoveAll(entry => entry.Request.ExpiresAt < now.AddHours(-1));
            if (next.RunnerEnrollmentRequests.Count >= 256)
                next.RunnerEnrollmentRequests.Remove(next.RunnerEnrollmentRequests.First(entry => entry.StatusAt(now) is not (Pending or Approved)));
            next.RunnerEnrollmentRequests.Add(new(request, input.ProofHash));
            SaveLocked(next);
            return new(request.Id, request.ComparisonCode, request.ExpiresAt);
        }
    }

    public IReadOnlyList<RunnerEnrollmentRequestView> PendingRunnerEnrollmentRequests()
    {
        lock (_gate)
        {
            var now = Now;
            return StateLocked().RunnerEnrollmentRequests.Where(entry => entry.StatusAt(now) == Pending)
                .Select(entry => entry.Request).Reverse().ToArray();
        }
    }

    public RunnerEnrollmentRequestStatus ReadRunnerEnrollmentStatus(string id)
    {
        lock (_gate)
            return new(FindEnrollmentRequest(StateLocked(), id).StatusAt(Now));
    }

    public void DecideRunnerEnrollment(string id, bool approve, IReadOnlyList<string>? projects, HumanPrincipal owner)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            if (!ActiveOwnerIds(next.Users, next.RoleBindings, next.Groups).Contains(owner.User.Id)
                || !next.Sessions.Any(session => session.Id == owner.Session.Id && session.UserId == owner.User.Id
                    && !session.SecondFactorEnrollmentOnly && session.ExpiresAt > Now && session.AbsoluteExpiresAt > Now))
                throw new SecurityOperationException(403, "owner-required", "An active Owner session is required.");
            var entry = FindEnrollmentRequest(next, id);
            RequireEnrollmentStatus(entry.StatusAt(Now), Pending);
            var selected = projects is null ? entry.Request.Projects.ToList() : NormalizeProjects(projects);
            if (approve)
            {
                if (selected.Except(entry.Request.Projects, StringComparer.OrdinalIgnoreCase).Any())
                    throw new SecurityOperationException(400, "enrollment-project-widening", "Approve only projects requested by this host.");
                ConsumeStepUpLocked(next, owner, StepUpActions.HostEnrollmentApprove, "Verify a second factor before approving host enrollment.");
            }
            next.RunnerEnrollmentRequests[next.RunnerEnrollmentRequests.IndexOf(entry)] = entry with
            {
                ApprovedProjects = approve ? selected : null, DecidedAt = Now, DecidedBy = owner.User.Id
            };
            SaveLocked(next);
        }
    }

    internal (RunnerServiceIdentity Runner, RunnerCredential Credential, string Secret) RedeemRunnerEnrollment(
        RedeemRunnerEnrollmentRequest input, ClientIdentityStore clients)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var entry = FindEnrollmentRequest(state, input.Id);
            if (input.Proof is not { Length: 64 } || !input.Proof.All(Uri.IsHexDigit)
                || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(entry.ProofHash),
                    SHA256.HashData(Encoding.ASCII.GetBytes(input.Proof))))
                throw new SecurityOperationException(401, "invalid-enrollment-proof", "The proof must come from the host that opened this request.");
            RequireEnrollmentStatus(entry.StatusAt(Now), Approved);
            var next = Copy(state);
            var made = AddEnrolledRunner(next, "runner_" + entry.Request.Id, entry.Request.Name,
                entry.Request.Scopes.ToList(), entry.ApprovedProjects);
            next.RunnerEnrollmentRequests[state.RunnerEnrollmentRequests.IndexOf(entry)] = entry with { UsedAt = Now };
            // A retry after a failed access-state write reuses the same client id.
            clients.EnsureEnrolledRunner(made.Runner.Id, made.Runner.Name);
            SaveLocked(next);
            return made;
        }
    }

    private static PendingRunnerEnrollment FindEnrollmentRequest(SecurityState state, string id)
        => state.RunnerEnrollmentRequests.FirstOrDefault(entry => entry.Request.Id == id)
            ?? throw new SecurityOperationException(404, "enrollment-request-not-found", "Host enrollment request was not found. Start a new request.");

    private static void RequireEnrollmentStatus(string status, string expected)
    {
        if (status == expected) return;
        var message = status switch
        {
            Expired => "The host enrollment request expired. Start a new request.",
            Rejected => "The Owner rejected this host enrollment request.",
            Used => "This host enrollment request has already been used.",
            Approved => "This host enrollment request has already been approved.",
            _ => "The Owner has not approved this host enrollment request yet.",
        };
        throw new SecurityOperationException(409, "enrollment-request-" + status, message);
    }
}
