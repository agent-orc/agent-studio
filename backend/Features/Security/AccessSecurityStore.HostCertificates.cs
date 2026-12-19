using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.HostIdentity;

namespace AgentStudio.Security;

public sealed partial class AccessSecurityStore
{
    internal RunnerPrincipal? AuthenticateRunnerCertificate(HostCertificateIdentity identity, string trustDomain)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var runner = state.Runners.Find(r => r.Credentials.Exists(c => c.Id == identity.GrantId));
            var credential = runner?.Credentials.Find(c => c.Id == identity.GrantId);
            if (runner is not { RevokedAt: null, RetiredAt: null } || !IsHostCertificateGrant(credential)
                || identity.ExpiresAt <= Now || !identity.Matches(trustDomain, runner.Id))
                return null;

            ObserveRunnerAuthenticationModeLocked(state, runner.Id, HostCertificateProtocol.Certificate);
            return new RunnerPrincipal(runner.Id, runner.Name, credential!.Id,
                new HashSet<string>(credential.Scopes, StringComparer.Ordinal))
            {
                Projects = runner.Projects ?? [RunnerProjectBinding.AllProjects],
                CredentialExpiresAt = identity.ExpiresAt,
                AuthenticationMode = HostCertificateProtocol.Certificate,
            };
        }
    }

    internal bool RecordRunnerCertificateIssue(RunnerPrincipal principal, HostCertificateIssue issue, ControlPlaneAuditLog audit)
    {
        lock (_gate)
        {
            var runner = StateLocked().Runners.Find(r => r.Id == principal.RunnerId);
            var credential = runner?.Credentials.Find(c => c.Id == principal.CredentialId);
            if (runner is not { RevokedAt: null, RetiredAt: null } || credential is null)
                return false;
            var valid = principal.AuthenticationMode == HostCertificateProtocol.Certificate
                ? IsHostCertificateGrant(credential) && principal.CredentialExpiresAt > Now
                : IsRunnerCredentialLive(runner, credential, Now);
            if (!valid) return false;

            audit.Append(new(ControlPlaneAuditStreams.Run, runner.Id, "runner.host-certificate-issued", "issued",
                issue.Subject, Details: new { issue.ExpiresAt, issue.Serial }));
            return true;
        }
    }

    private static bool IsHostCertificateGrant(RunnerCredential? credential)
        // The lifetime of the bearer that bootstrapped this grant is independent
        // of the SVID. Explicitly revoking the credential chain ends both.
        => credential is { RevokedAt: null } && !IsPending(credential);

    private void ObserveRunnerAuthenticationModeLocked(SecurityState state, string runnerId, string mode)
    {
        var index = state.Runners.FindIndex(runner => runner.Id == runnerId);
        if (state.Runners[index].AuthenticationMode == mode) return;
        state.Runners[index] = state.Runners[index] with { AuthenticationMode = mode };
        _lastSeenDirty = true;
    }
}
