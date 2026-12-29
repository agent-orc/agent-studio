using System.Collections;
using System.Reflection;
using AgentStudio.Security;

namespace AgentStudio.Tests;

/// <summary>
/// Arranges accounts, tokens, roles and runners for tests that are about
/// something else. Each call gives the acting person a session whose second
/// factor was just confirmed for exactly this action, runs the store's own
/// method, and removes the session again. The gate itself is under test in
/// <c>AccessWideningStepUpTests</c>, which confirms through the public routes.
/// </summary>
internal static class ConfirmedAccessChanges
{
    private const string Arranger = "usr_test_arrangement";
    private const string Digest = "sha256:test-arrangement";
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static (StudioUser User, string TemporaryPassword) CreateUser(this AccessSecurityStore store, CreateUserRequest request, string? actingUserId = null)
        => store.Confirmed(actingUserId, StepUpActions.UserCreate, owner => store.CreateUser(request, owner));

    internal static (StudioUser User, string Token, DateTime ExpiresAt) InviteUser(this AccessSecurityStore store, InviteUserRequest request, string? actingUserId = null)
        => store.Confirmed(actingUserId, StepUpActions.UserInvite, owner => store.InviteUser(request, owner));

    internal static StudioUser UpdateUser(this AccessSecurityStore store, string id, UpdateUserRequest request, string actingUserId)
        => store.Confirmed(actingUserId, StepUpActions.UserAccessWiden, owner => store.UpdateUser(id, request, owner));

    internal static (StudioUser User, string TemporaryPassword) ResetPassword(this AccessSecurityStore store, string id, PasswordResetRequest request, string? actingUserId = null)
        => store.Confirmed(actingUserId, StepUpActions.UserPasswordReset, owner => store.ResetPassword(id, request, owner));

    internal static (RunnerEnrollment Enrollment, string Code) CreateEnrollment(this AccessSecurityStore store, RunnerEnrollmentRequest request)
        => store.Confirmed(null, StepUpActions.RunnerEnrollmentCreate, owner => store.CreateEnrollment(request, owner));

    internal static (RunnerServiceIdentity Runner, RunnerCredential Credential, string Secret) RotateRunner(this AccessSecurityStore store, string runnerId, RunnerRotateRequest request)
        => store.Confirmed(null, StepUpActions.RunnerCredentialIssue, owner => store.RotateRunner(runnerId, request, owner));

    internal static RunnerServiceIdentity UpdateRunnerProjects(this AccessSecurityStore store, string runnerId, IReadOnlyList<string>? projects)
        => store.Confirmed(null, StepUpActions.RunnerProjectsAdd, owner => store.UpdateRunnerProjects(runnerId, projects, owner));

    internal static RunnerServiceIdentity SetRunnerRenewal(this AccessSecurityStore store, string runnerId, bool enabled)
        => store.Confirmed(null, StepUpActions.RunnerRenewalEnable, owner => store.SetRunnerRenewal(runnerId, enabled, owner));

    internal static StudioGroup UpdateGroup(this AccessSecurityStore store, string id, UpdateGroupRequest request, string actingUserId)
        => store.Confirmed(actingUserId, StepUpActions.GroupMembersAdd, owner => store.UpdateGroup(id, request, owner));

    internal static RoleBinding AddBinding(this AccessSecurityStore store, IamBindingRequest request, string actingUserId)
        => store.Confirmed(actingUserId, StepUpActions.RoleBindingAdd, owner => store.AddBinding(request, owner));

    internal static ServiceAccount CreateServiceAccount(this AccessSecurityStore store, CreateServiceAccountRequest request, string actingUserId)
        => store.Confirmed(actingUserId, StepUpActions.ServiceAccountCreate, owner => store.CreateServiceAccount(request, owner));

    internal static (ServiceAccount Account, ServiceAccountToken Token, string Secret) CreateServiceAccountToken(
        this AccessSecurityStore store, string id, CreateServiceAccountTokenRequest request, string? actingUserId = null)
        => store.Confirmed(actingUserId, StepUpActions.ServiceAccountTokenCreate, owner => store.CreateServiceAccountToken(id, request, owner));

    internal static (StudioApiToken Token, string Secret) CreateApiToken(this AccessSecurityStore store, CreateApiTokenRequest request, string creatorId)
        => store.Confirmed(creatorId, StepUpActions.ApiTokenCreate, owner => store.CreateApiToken(request, owner));

    internal static ServiceAccount CreateOperatorAgent(this AccessSecurityStore store, CreateOperatorAgentRequest request, string ownerId)
        => store.Confirmed(ownerId, StepUpActions.OperatorAgentCreate, owner => store.CreateOperatorAgent(request, owner));

    internal static (ServiceAccount Agent, OperatorAgentSession Session, string Secret) StartOperatorSession(
        this AccessSecurityStore store, string agentId, StartOperatorSessionRequest request, string ownerId)
        => store.Confirmed(ownerId, StepUpActions.OperatorSessionStart, owner => store.StartOperatorSession(agentId, request, owner));

    internal static OperatorAgentSession RenewOperatorSession(this AccessSecurityStore store, string agentId, string sessionId,
        RenewOperatorSessionRequest request, string ownerId)
        => store.Confirmed(ownerId, StepUpActions.OperatorSessionRenew, owner => store.RenewOperatorSession(agentId, sessionId, request, owner));

    private static T Confirmed<T>(this AccessSecurityStore store, string? actingUserId, string action, Func<HumanPrincipal, T> change)
    {
        var userId = actingUserId ?? Arranger;
        // The store's own lock is re-entrant, so nothing runs between the confirmation and its use.
        lock (typeof(AccessSecurityStore).GetField("_gate", Hidden)!.GetValue(store)!)
        {
            var now = Clock(store).GetUtcNow().UtcDateTime;
            var session = new StudioSession
            {
                Id = "arranged_" + Guid.NewGuid().ToString("N"), UserId = userId, TokenHash = "none", CsrfHash = "none", CreatedAt = now,
                LastSeenAt = now, ExpiresAt = now.AddMinutes(1), AbsoluteExpiresAt = now.AddMinutes(1),
                StepUpVerifiedAt = now, StepUpPurpose = new StepUpPurpose(action, Digest),
            };
            Sessions(store).Add(session);
            try
            {
                var user = store.ListUsers().FirstOrDefault(candidate => candidate.Id == userId)
                    ?? new StudioUser { Id = userId, Username = userId, DisplayName = userId, Role = StudioRoles.Owner, PasswordHash = "none", CreatedAt = now, PasswordChangedAt = now };
                return change(new HumanPrincipal(user, session) { RequestDigest = Digest });
            }
            finally
            {
                var sessions = Sessions(store);
                foreach (var arranged in sessions.Cast<StudioSession>().Where(candidate => candidate.Id == session.Id).ToList()) sessions.Remove(arranged);
                Save(store);
            }
        }
    }

    /// <summary>Gives every open session a fresh confirmation for one request a test is about to send.</summary>
    internal static void Admit(this AccessSecurityStore store, StepUpPurpose purpose)
    {
        lock (typeof(AccessSecurityStore).GetField("_gate", Hidden)!.GetValue(store)!)
        {
            var now = Clock(store).GetUtcNow().UtcDateTime;
            var sessions = Sessions(store);
            for (var index = 0; index < sessions.Count; index++)
                sessions[index] = (StudioSession)sessions[index]! with { StepUpVerifiedAt = now, StepUpPurpose = purpose };
        }
    }

    private static TimeProvider Clock(AccessSecurityStore store)
        => (TimeProvider)typeof(AccessSecurityStore).GetField("_clock", Hidden)!.GetValue(store)!;

    private static object State(AccessSecurityStore store)
        => typeof(AccessSecurityStore).GetMethod("StateLocked", Hidden)!.Invoke(store, null)!;

    private static IList Sessions(AccessSecurityStore store)
    {
        var state = State(store);
        return (IList)state.GetType().GetProperty("Sessions", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(state)!;
    }

    private static void Save(AccessSecurityStore store)
        => typeof(AccessSecurityStore).GetMethod("SaveLocked", Hidden)!.Invoke(store, [State(store)]);
}
