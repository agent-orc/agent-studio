using System.Globalization;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    // Consume proof in the same transaction as the role grant and its audit row.
    private async Task<string> AuthorizeCodingRoleAsync(SqliteConnection connection, SqliteTransaction transaction,
        string? sessionToken, CancellationToken ct)
    {
        var session = await ResolveStudioSessionAsync(connection, transaction, sessionToken, ct, touch: false)
            ?? throw new StudioAuthenticationException("authentication-required", "An installation owner session is required.");
        if (!StudioRolePolicy.MayAdministerIdentity(session.User.Role))
            throw new StudioAuthorizationException("owner-role-required", "Only an installation owner may add a coding role.");
        if (session.EnrollmentOnly || session.User.MustChangePassword)
            throw new StudioAuthorizationException("owner-session-restricted", "Complete owner sign-in before adding a coding role.");
        try
        {
            await ConsumeStudioStepUpAsync(connection, transaction, session.SessionId, ct);
        }
        catch (StudioAuthenticationException exception) when (exception.Code == "step-up-required")
        {
            throw new StudioAuthorizationException(exception.Code, "Verify a second factor before adding a coding role.");
        }
        return session.User.Id;
    }

    private static async Task<string?> AssignedRunnerHostAsync(SqliteConnection connection, SqliteTransaction transaction,
        string runnerId, CancellationToken ct)
        => Convert.ToString(await ScalarAsync(connection, """
            SELECT COALESCE(
                (SELECT host_id FROM host_enrolment_principals WHERE principal_id = $runner),
                (SELECT bound_host_id FROM principals WHERE runner_id = $runner),
                (SELECT host_id FROM runners WHERE id = $runner)
            );
            """, ct, transaction, ("$runner", runnerId)), CultureInfo.InvariantCulture) is { Length: > 0 } hostId
            ? hostId : null;

    private static async Task<string> ResolveCodingRoleHostAsync(SqliteConnection connection, SqliteTransaction transaction,
        string runnerId, string? requestedHost, CancellationToken ct)
    {
        var assigned = await AssignedRunnerHostAsync(connection, transaction, runnerId, ct);
        if (assigned is not null && requestedHost is not null && assigned != requestedHost)
            throw new TaskServerConflictException("runner-host-mismatch", "Use the runner's assigned host or a distinct runner identity.");
        return requestedHost ?? assigned ?? runnerId;
    }

    private static async Task<bool> RunnerRoleMatchesAsync(SqliteConnection connection, SqliteTransaction transaction,
        string runnerId, string? recordedRole, string role, CancellationToken ct)
    {
        var assigned = await ScalarAsync(connection, """
            SELECT role FROM host_enrolment_principals WHERE principal_id = $runner;
            """, ct, transaction, ("$runner", runnerId)) as string;
        return (assigned is null || assigned == role) && (recordedRole is null || recordedRole == role);
    }
}
