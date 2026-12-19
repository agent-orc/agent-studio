using AgentStudio.Shared;
using AgentStudio.Operations.Contracts;

namespace AgentStudio.Security;

public static class HostCertificateEndpoints
{
    public static void MapHostCertificateEndpoints(this WebApplication app)
    {
        app.MapPost("/api/hosts/{id}/certificates", async (string id, HostCertificateRequest request,
            HttpContext context, HostCertificateAuthority authority, AccessSecurityStore store,
            ControlPlaneAuditLog audit, IConfiguration configuration, CancellationToken ct) =>
        {
            if (!AdmittedOperator(context)) return Results.Json(new { error = "operator-policy-required" }, statusCode: 403);
            if (request.PublicKey is null) return Results.BadRequest(new { error = "invalid-host-certificate-request" });
            try
            {
                if (request.Kind == "deploy-host")
                    return await IssueDeployHostAsync(id, request.PublicKey, authority, store, audit, configuration, ct);
                if (request.Kind is not null)
                    return Results.BadRequest(new { error = "invalid-host-certificate-request" });
                audit.Append(new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator,
                    OperatorActorScope.Current!.Actor, "host.certificate.issue", "issuance-requested", id,
                    ParameterDigest: OperationsProtocol.Digest(request.PublicKey)));
                var emergencyWindow = store.ActiveBreakGlassWindow(OperatorActorScope.Current!.SessionId);
                var receipt = await authority.IssueAsync(id, OperatorActorScope.Current.Actor, request.PublicKey, ct,
                    emergencyWindow?.ExpiresAt);
                return Results.Ok(receipt);
            }
            catch (InvalidDataException) { return Results.BadRequest(new { error = "invalid-host-certificate-request" }); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return Results.Json(new { error = "host-certificate-issuer-unavailable" }, statusCode: 503); }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or HttpRequestException
                or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { return Results.Json(new { error = "host-certificate-issuer-unavailable" }, statusCode: 503); }
        }).RequirePermission(IamPermissions.WorkspaceOperate);

        app.MapPost("/api/hosts/{id}/certificates/{certificateId}/revoke", async (string id, string certificateId,
            HttpContext context, HostCertificateAuthority authority, ControlPlaneAuditLog audit, CancellationToken ct) =>
        {
            if (!AdmittedOperator(context)) return Results.Json(new { error = "operator-policy-required" }, statusCode: 403);
            try
            {
                audit.Append(new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator,
                    OperatorActorScope.Current!.Actor, "host.certificate.revoke", "revocation-requested", id,
                    ParameterDigest: OperationsProtocol.Digest(certificateId)));
                await authority.RevokeAsync(id, certificateId, ct);
                return Results.NoContent();
            }
            catch (FileNotFoundException) { return Results.NotFound(new { error = "host-certificate-not-found" }); }
            catch (InvalidDataException) { return Results.BadRequest(new { error = "invalid-host-certificate-request" }); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return Results.Json(new { error = "host-certificate-revocation-unavailable" }, statusCode: 503); }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or HttpRequestException
                or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { return Results.Json(new { error = "host-certificate-revocation-unavailable" }, statusCode: 503); }
        }).RequirePermission(IamPermissions.WorkspaceOperate);
    }

    private static async Task<IResult> IssueDeployHostAsync(string id, string publicKey, HostCertificateAuthority authority,
        AccessSecurityStore store, ControlPlaneAuditLog audit, IConfiguration configuration, CancellationToken ct)
    {
        if (store.DeployHostRunnerId(id) is null || SshDeployTargetSettings.Read(configuration, id) is not
            { TrustHostCertificate: true, HostPublicKey: { } enrolledKey })
            return Results.NotFound(new { error = "ssh-deploy-host-not-enrolled" });
        if (HostCertificateAuthority.NormalizeEd25519Key(publicKey) != enrolledKey)
            return Results.BadRequest(new { error = "invalid-host-certificate-request" });
        var actor = OperatorActorScope.Current!;
        var window = store.ActiveBreakGlassWindow(actor.SessionId);
        var receipt = await authority.IssueDeployHostAsync(id, actor.Actor, enrolledKey, window?.ExpiresAt, ct);
        audit.Append(new(ControlPlaneAuditStreams.Operator, actor.Actor, "deploy-ssh-host-certificate-issue", "issued", id,
            Details: new { principal = id, receipt.IssuedAt, receipt.ExpiresAt, keyId = "deploy-host:" + receipt.Id,
                certificateId = receipt.Id }));
        return Results.Ok(receipt);
    }

    private static bool AdmittedOperator(HttpContext context)
        => OperatorActorScope.Current is not null
            && context.Items[AccessSecurityMiddleware.OperatorPolicyItem] is OperatorPolicyDecision { Admitted: true };
}
