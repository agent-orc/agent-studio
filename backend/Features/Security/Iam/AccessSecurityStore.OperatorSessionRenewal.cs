using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.Security;

public sealed record OperatorSessionRenewalRequest(string SessionId, OperatorDevicePublicKey NewPublicKey,
    long IssuedAt, string Signature);

public sealed partial class AccessSecurityStore
{
    /// <summary>
    /// AGT-4734: how long the replaced session key still proves requests after a renewal. The resident
    /// retries a renewal whose answer was lost within seconds; two minutes cover a slow network.
    /// </summary>
    public static readonly TimeSpan OperatorRenewalGrace = TimeSpan.FromMinutes(2);

    public static string OperatorRenewalStatement(string sessionId, string thumbprint, long issuedAt)
        => $"studio-op-session-renewal-v1\n{sessionId}\n{thumbprint}\n{issuedAt.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Rotates a certified session key without extending the chosen lifetime or idle clock.</summary>
    public OperatorSessionResponse RenewBoundOperatorSession(string? bearer, OperatorSessionRenewalRequest request,
        HttpRequest proof, string? address)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            var agent = next.ServiceAccounts.FirstOrDefault(account => IsOperatorAgent(account)
                && account.Sessions?.Any(session => session.Id == request.SessionId) == true);
            var session = agent?.Sessions!.First(candidate => candidate.Id == request.SessionId);
            if (OperatorKillRequested || agent is null || agent.DisabledAt is not null || session is null
                || SessionEnded(next, session, Now) || !ConfirmingPersonHasFactor(next, session)
                || !ActiveOwnerIds(next.Users, next.RoleBindings, next.Groups).Contains(session.CreatedBy)
                || !PasswordSecretHasher.VerifySecret(bearer ?? "", session.SecretHash))
                throw new SecurityOperationException(401, "session-ended", "The session ended. Run studio-op login.");
            using var actorScope = AgentStudio.Shared.OperatorActorScope.Enter(
                new AgentStudio.Shared.OperatorActor(agent.Id, session.Id, session.CreatedBy));
            var device = session.Device;
            if (device is null || agent.Devices?.Any(known => known.Id == device.DeviceId) != true
                || device.DevicePublicKey is null)
                throw new SecurityOperationException(401, "renewal-device-key-missing", "The device key is missing. Run studio-op login.");
            if (EffectiveSessionLimit(next, agent, device.BindingKind) is { } max && Now >= session.CreatedAt.AddHours(max))
            {
                next.ServiceAccounts[next.ServiceAccounts.IndexOf(agent)] = agent with
                {
                    Sessions = agent.Sessions!.Select(candidate => candidate.Id == session.Id
                        ? candidate with { RevokedAt = Now, RevokedBy = "session-limit" } : candidate).ToList(),
                };
                var cancelled = CancelOpenApprovalsLocked(next, approval => approval.SessionId == session.Id, Now, "session limit lowered");
                SaveLocked(next);
                AppendIamAudit(session.CreatedBy, "operator-session.revoke", "operator-agent", agent.Id,
                    new { sessionId = session.Id, reason = "limit-lowered" });
                AuditCancelledApprovals(session.CreatedBy, cancelled);
                throw new SecurityOperationException(401, "limit-lowered", "A session limit was lowered. Run studio-op login.");
            }
            var grace = device.PreviousKeyValidUntil > Now ? device.PreviousKeyThumbprint : null;
            var proven = proof.HttpContext.Items[ProofThumbprintItem] as string;
            string? refusal = null;
            if (proven is null || (proven != device.KeyThumbprint && proven != grace))
            {
                proven = device.KeyThumbprint;
                refusal = ValidateOperatorProof(proof, bearer!, device.KeyThumbprint);
                if (refusal == "dpop-key-mismatch" && grace is not null)
                {
                    proven = grace;
                    refusal = ValidateOperatorProof(proof, bearer!, grace);
                }
            }
            if (refusal is not null)
                throw new SecurityOperationException(401, refusal, "The current session key must prove renewal. Run studio-op login.");
            var key = ValidateDevicePublicKey(request.NewPublicKey);
            var seconds = _clock.GetUtcNow().ToUnixTimeSeconds();
            var signed = request.IssuedAt >= seconds - 60 && request.IssuedAt <= seconds + 60
                && ValidRenewalSignature(device.DevicePublicKey, request);
            // AGT-4734: the replaced key proves a retry whose first answer was lost. It may only ask
            // for the key Studio already holds, and gets the same renewal again; nothing changes.
            if (proven == grace)
                return signed && key.Thumbprint() == device.KeyThumbprint
                    ? ToOperatorSessionResponse(agent.Id, session)
                    : throw new SecurityOperationException(401, "renewal-device-key-missing", "Device renewal proof failed. Run studio-op login.");
            if (!signed || key.Thumbprint() == device.KeyThumbprint)
                throw new SecurityOperationException(401, "renewal-device-key-missing", "Device renewal proof failed. Run studio-op login.");
            var newAddress = address is not null && !session.UsedAddresses.Contains(address);
            var renewed = session with
            {
                Device = device with
                {
                    KeyThumbprint = key.Thumbprint(), PreviousKeyThumbprint = device.KeyThumbprint,
                    PreviousKeyValidUntil = Now.Add(OperatorRenewalGrace),
                },
                KeyExpiresAt = Now.AddMinutes(60), RenewedAt = Now,
                LastAddress = address ?? session.LastAddress, UsedAddresses = RememberAddress(session.UsedAddresses, address),
                NewAddressAt = newAddress ? Now : session.NewAddressAt,
            };
            next.ServiceAccounts[next.ServiceAccounts.IndexOf(agent)] = agent with
            {
                Sessions = agent.Sessions!.Select(candidate => candidate.Id == session.Id ? renewed : candidate).ToList(),
            };
            SaveLocked(next);
            AppendIamAudit(null, "operator-session.renew", "operator-agent", agent.Id,
                new { sessionId = session.Id, device.BindingKind, address, newAddress, renewed.KeyExpiresAt }, session.Id);
            return ToOperatorSessionResponse(agent.Id, renewed);
        }
    }

    private static bool ValidRenewalSignature(OperatorDevicePublicKey deviceKey, OperatorSessionRenewalRequest request)
    {
        try
        {
            using var verifier = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = DecodeCoordinate(deviceKey.X), Y = DecodeCoordinate(deviceKey.Y) },
            });
            if (request.Signature is null || request.Signature.Length != 86) return false;
            var signature = Convert.FromBase64String(request.Signature.Replace('-', '+').Replace('_', '/') + "==");
            return verifier.VerifyData(Encoding.UTF8.GetBytes(OperatorRenewalStatement(request.SessionId,
                request.NewPublicKey.Thumbprint(), request.IssuedAt)), signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception error) when (error is CryptographicException or FormatException or ArgumentException) { return false; }
    }
}
