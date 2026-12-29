namespace AgentStudio.Security;

public sealed partial class AccessSecurityStore
{
    // Keep request content (which may include a temporary password) out of snapshots and audit events.
    private sealed record WaitingConfirmation(string UserId, string SessionId, string Digest,
        ConfirmationSummaryResponse Summary, string? CandidateHash);
    private readonly Dictionary<string, WaitingConfirmation> _waitingConfirmations = new(StringComparer.Ordinal);

    private static string FactorId(StudioPasskey key) => "key-" + PasswordSecretHasher.HashSecret(key.Id);

    private static bool DeviceBound(string authenticatorData)
        => (WebAuthnProofs.Decode(authenticatorData)[32] & 0x18) == 0; // Neither backup eligible nor backed up.

    private static ConfirmingDevice? CurrentDevice(SecurityState state, HumanPrincipal actor)
        => state.ConfirmingDevices.FirstOrDefault(device => device.UserId == actor.User.Id && device.Hash == actor.DeviceHash);

    private static bool ProtectionEnabled(SecurityState state, StudioUser user)
        => state.ConfirmingDevices.Any(device => device.UserId == user.Id) || user.Passkeys.Any(key => key.DeviceBound);

    private bool OwnerProtectionLocked(HumanPrincipal actor)
    {
        var state = StateLocked();
        return state.Users.Find(user => user.Id == actor.User.Id) is { } user && ProtectionEnabled(state, user)
            && ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(user.Id);
    }

    private void PruneConfirmationsLocked(SecurityState state)
    {
        var now = Now;
        foreach (var (id, request) in _waitingConfirmations.ToArray())
            if (request.Summary.ExpiresAt <= now || !state.Sessions.Any(s => s.Id == request.SessionId
                && s.UserId == request.UserId && s.ExpiresAt > now && s.AbsoluteExpiresAt > now))
                _waitingConfirmations.Remove(id);
    }

    internal DeviceOverviewResponse ConfirmingDevices(HumanPrincipal actor, bool verifyKey = false)
    {
        lock (_gate)
        {
            var state = StateLocked();
            RequireActiveOwnerLocked(state, actor);
            var devices = state.ConfirmingDevices.Where(d => d.UserId == actor.User.Id)
                .Select(d => new DeviceSummaryResponse(d.Id, d.MarkedAt, d.Hash == actor.DeviceHash)).ToList();
            var user = state.Users.Single(u => u.Id == actor.User.Id);
            var readAll = devices.Any(d => d.Current);
            if (verifyKey)
            {
                const string message = "Use a security key to view requests from other sessions.";
                var next = Copy(state);
                ConsumeStepUpLocked(next, actor, StepUpActions.DeviceRequests, message);
                var proof = state.Sessions.Single(s => s.Id == actor.Session.Id && s.UserId == actor.User.Id);
                if (!ConfirmingDevicePolicy.VerifiedSecurityKey(user.Passkeys, proof.VerifiedKeyId))
                    throw new SecurityOperationException(403, "security-key-required", message);
                SaveLocked(next);
                readAll = true;
            }
            PruneConfirmationsLocked(state);
            var requests = _waitingConfirmations.Values.Where(item => ConfirmingDevicePolicy.CanReadRequest(
                item.UserId == actor.User.Id, item.SessionId == actor.Session.Id, readAll))
                .Select(item => item.Summary).ToList();
            var factors = user.Passkeys.Select(key => new FactorSummaryResponse(FactorId(key), key.Name, key.DeviceBound)).ToList();
            if (user.TotpSecret is not null) factors.Insert(0, new("totp", "Authenticator", false));
            return new(devices, user.Passkeys.Any(key => key.DeviceBound), requests, factors);
        }
    }

    internal bool MarkDevice(HumanPrincipal actor, string candidateHash)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, actor);
            var session = next.Sessions.FirstOrDefault(s => s.Id == actor.Session.Id);
            var remote = session?.ConfirmationRequestId is { } id
                ? _waitingConfirmations.GetValueOrDefault(id)?.CandidateHash : null;
            if (remote is null && CurrentDevice(next, actor) is not null)
                throw new SecurityOperationException(409, "already-marked", "This browser is already a confirming device.");
            ConsumeStepUpLocked(next, actor, StepUpActions.DeviceMark, "Verify a second factor to mark this browser.",
                candidateHash: candidateHash);
            var device = new ConfirmingDevice(Guid.NewGuid().ToString("N"), actor.User.Id, remote ?? candidateHash, Now);
            next.ConfirmingDevices.Add(device);
            SaveLocked(next);
            AppendIamAudit(actor.User.Id, "device.mark", "device", device.Id, null, actor.Session.Id);
            return remote is null;
        }
    }

    internal void RemoveFactor(HumanPrincipal actor, string id)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, actor);
            var user = next.Users.Single(u => u.Id == actor.User.Id);
            var totp = id == "totp";
            if (totp ? user.TotpSecret is null : !user.Passkeys.Any(key => FactorId(key) == id))
                throw new SecurityOperationException(404, "factor-not-found", "Factor already removed.");
            if (user.Passkeys.Count + (user.TotpSecret is null ? 0 : 1) <= 1)
                throw new SecurityOperationException(409, "last-factor", "Register another second factor before removing this one.");
            ConsumeStepUpLocked(next, actor, StepUpActions.FactorRemove, "Verify a second factor to remove this factor.");
            next.Users[next.Users.IndexOf(user)] = user with
            {
                TotpSecret = totp ? null : user.TotpSecret,
                LastAcceptedTotpStep = totp ? null : user.LastAcceptedTotpStep,
                Passkeys = user.Passkeys.Where(key => totp || FactorId(key) != id).ToList(),
                FactorChangedAt = Now
            };
            SaveLocked(next);
            AppendIamAudit(actor.User.Id, "factor.removed", "user", actor.User.Id,
                new { sessionId = actor.Session.Id, factor = totp ? "totp" : "passkey" }, actor.Session.Id);
        }
    }

    internal void RemoveDevice(HumanPrincipal actor, string id)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            RequireActiveOwnerLocked(next, actor);
            var device = next.ConfirmingDevices.Find(d => d.Id == id && d.UserId == actor.User.Id)
                ?? throw new SecurityOperationException(404, "device-not-found", "Device already removed.");
            ConsumeStepUpLocked(next, actor, StepUpActions.DeviceRemove, "Verify a second factor to remove this device.");
            next.ConfirmingDevices.Remove(device);
            SaveLocked(next);
            AppendIamAudit(actor.User.Id, "device.remove", "device", id, null, actor.Session.Id);
        }
    }

    private string? RequireConfirmingDeviceLocked(HumanPrincipal actor, StudioSession session, string action,
        bool protectedOperation = false, string? candidateHash = null, string? operation = null)
    {
        var state = StateLocked();
        var confirmation = session.ConfirmationRequestId;
        if (confirmation is not null) PruneConfirmationsLocked(state);
        var item = confirmation is null ? null : _waitingConfirmations.GetValueOrDefault(confirmation);
        var purpose = session.StepUpPurpose;
        var matches = item is not null && item.UserId == actor.User.Id && item.Digest == purpose?.Digest
            && item.Summary.Action == action;
        var trusted = (session.VerifiedDeviceId is { } id && CurrentDevice(state, actor)?.Id == id)
            || state.Users.Any(user => user.Id == actor.User.Id && ConfirmingDevicePolicy.VerifiedSecurityKey(user.Passkeys, session.VerifiedKeyId));
        var admission = ConfirmingDevicePolicy.Decide(action, protectedOperation, OwnerProtectionLocked(actor),
            trusted, session.VerifiedRecoveryCode, confirmation is not null, matches);
        switch (admission)
        {
            case DeviceAdmission.Allow:
                return null;
            case DeviceAdmission.Confirm:
                return confirmation;
            case DeviceAdmission.Queue:
                if (actor.ConfirmationContent is { } content && purpose is not null)
                    QueueConfirmationLocked(actor, session, action, content, purpose, candidateHash, operation);
                throw new SecurityOperationException(409, "confirming-device-required", "Confirm this on your confirming device.");
            default:
                throw new SecurityOperationException(409, "confirmation-ended", "This request expired or was already decided.");
        }
    }

    private void QueueConfirmationLocked(HumanPrincipal actor, StudioSession session, string action,
        StepUpPurposeRequest content, StepUpPurpose purpose, string? candidateHash, string? operation)
    {
        var state = StateLocked();
        if (action == StepUpActions.DeviceMark)
            operation = $"Browser from {session.Address ?? "unknown address"}, signed in at {session.CreatedAt:O}";
        PruneConfirmationsLocked(state);
        if (_waitingConfirmations.Count >= 128 || (content.Body?.Length ?? 0) > 65536)
            throw new SecurityOperationException(429, "confirmation-limit", "Confirm directly on your confirming device.");
        var summary = new ConfirmationSummaryResponse(Guid.NewGuid().ToString("N"), action, content.Method!.ToUpperInvariant(),
            content.Path!, content.Query, content.Body, operation, Now.AddMinutes(15));
        var next = Copy(state);
        var index = next.Sessions.FindIndex(s => s.Id == session.Id);
        next.Sessions[index] = session with { StepUpPurpose = null, StepUpVerifiedAt = null };
        SaveLocked(next);
        _waitingConfirmations.Add(summary.Id, new(actor.User.Id, session.Id, purpose.Digest, summary, candidateHash));
    }
}
