using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

public sealed record CreateHostJoinTokenRequest(string ServerUrl, string RunnerName, string Role,
    CodingRoleAttachmentTarget? Attachment = null);
internal sealed record CreateCodingRoleHandoffRequest(string ServerUrl, string RunnerName,
    CodingRoleAttachmentTarget Attachment, string SshTarget);
internal sealed record StagedCodingRoleHandoff(string RunnerId, DateTime ExpiresAt, string EnrolmentId);

public sealed record IssuedHostJoinToken(string JoinToken, string RunnerId, DateTime ExpiresAt,
    string? EnrolmentId = null);

/// <summary>Encodes a single-use enrolment code, never a management credential.</summary>
public static class HostJoinTokenEncoder
{
    public static string Encode(IssuedEnrolment enrolment, string serverUrl, string releaseVersion,
        DateTime issuedAt)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 2,
            serverUrl,
            credential = "",
            releaseVersion,
            issuedAtUtc = issuedAt,
            enrolmentCode = enrolment.EnrolmentCode,
            installationId = enrolment.InstallationId,
            runnerId = enrolment.RunnerId,
            expiresAtUtc = enrolment.ExpiresAt,
            hostId = enrolment.HostId,
            enrolmentId = enrolment.Attachment is null ? null : enrolment.EnrolmentId,
            attachment = enrolment.Attachment,
        });
        const string prefix = "aosj2";
        var body = Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var checksum = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{prefix}.{body}")))[..16].ToLowerInvariant();
        return $"{prefix}.{body}.{checksum}";
    }
}

public static class HostJoinTokenEndpoints
{
    public static void MapHostJoinTokenEndpoints(this WebApplication app)
    {
        app.MapPost("/api/v1/management/host-join-tokens", async (
            HttpContext context, CreateHostJoinTokenRequest request, TaskServerStore store,
            TaskServerBootstrapOptions bootstrap, TimeProvider clock, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!Valid(request)) return Results.BadRequest(new { error = "invalid-host-join-request" });
            try
            {
                if (request.Role == RunnerCredentialRoles.Gate
                    && await StudioRoleGate.ResolveAsync(context, store, bootstrap, ct) != StudioUserRoles.Owner)
                    return TaskServerEndpoints.MapError(new StudioAuthorizationException(
                        "owner-role-required", "An installation owner must issue a gate join token."));
                var issued = await IssueAsync(context, request, store, clock, ct);
                return Results.Json(issued, statusCode: StatusCodes.Status201Created);
            }
            catch (Exception exception)
            {
                return TaskServerEndpoints.MapError(exception);
            }
        }).RequireTaskServerScope(TaskServerScopes.Management)
          .RequireStudioRole(StudioUserRoles.Owner);

        app.MapPost("/api/v1/management/coding-role-handoffs", async (
            HttpContext context, CreateCodingRoleHandoffRequest request, TaskServerStore store,
            ICodingRoleHandoff transport, TimeProvider clock, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var join = new CreateHostJoinTokenRequest(request.ServerUrl, request.RunnerName,
                RunnerCredentialRoles.Coding, request.Attachment);
            if (!Valid(join) || request.Attachment is not { MachineFingerprint: { } fingerprint }
                || !SshCodingRoleHandoff.FingerprintPattern().IsMatch(fingerprint)
                || request.SshTarget is not { Length: > 0 and <= 200 } target
                || !SshCodingRoleHandoff.TargetPattern().IsMatch(target))
                return Results.BadRequest(new ApiError("invalid-coding-handoff", "Enter a valid SSH target and the verified Linux machine fingerprint."));

            try
            {
                var issued = await IssueAsync(context, join, store, clock, ct);
                if (!await transport.StageAsync(target, issued.RunnerId, fingerprint, issued.JoinToken, ct))
                    return Results.Json(new ApiError("coding-handoff-delivery-unconfirmed",
                        "SSH delivery could not be confirmed. Verify the SSH target, host key and machine fingerprint. Resume staged setup if the join file arrived, or authorize again after the pending enrolment expires."),
                        statusCode: StatusCodes.Status502BadGateway);

                return Results.Json(new StagedCodingRoleHandoff(issued.RunnerId, issued.ExpiresAt, issued.EnrolmentId!),
                    statusCode: StatusCodes.Status201Created);
            }
            catch (Exception exception)
            {
                return TaskServerEndpoints.MapError(exception);
            }
        }).RequireTaskServerScope(TaskServerScopes.Management)
          .RequireStudioRole(StudioUserRoles.Owner);
    }

    private static async Task<IssuedHostJoinToken> IssueAsync(HttpContext context,
        CreateHostJoinTokenRequest request, TaskServerStore store, TimeProvider clock, CancellationToken ct)
    {
        var runnerId = request.Role == RunnerCredentialRoles.Coding && request.Attachment is null
            ? request.RunnerName
            : $"{request.RunnerName}-{request.Role}";
        var enrolment = await store.CreateEnrolmentAsync(
            new CreateEnrolmentRequest("runner:" + runnerId,
                TaskServerPrincipalKinds.Runner, runnerId,
                RepositoryWrite: request.Role == RunnerCredentialRoles.Coding && request.Attachment is null,
                Role: request.Role, HostId: request.Role == RunnerCredentialRoles.Coding ? request.RunnerName : null,
                Attachment: request.Attachment),
            TaskServerEndpoints.Actor(context), ct, StudioEndpoints.StudioSessionToken(context));
        return new IssuedHostJoinToken(
            HostJoinTokenEncoder.Encode(enrolment, request.ServerUrl,
                TaskServerBuildIdentity.Current.Release, clock.GetUtcNow().UtcDateTime),
            runnerId, enrolment.ExpiresAt, enrolment.Attachment is null ? null : enrolment.EnrolmentId);
    }

    private static bool Valid(CreateHostJoinTokenRequest request)
        => RunnerCredentialRoles.IsValid(request.Role)
            && (request.Attachment is null || request.Role == RunnerCredentialRoles.Coding)
            && request.RunnerName is { Length: > 0 and <= 80 }
            && request.RunnerName.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            && Uri.TryCreate(request.ServerUrl, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            && uri.AbsolutePath is "" or "/";
}
