using System.Text;
using System.Text.Json;
using AgentStudio.Security;
using Xunit;

// clock-independent: the policy takes the time as an argument; these dates never meet the wall clock.

namespace AgentStudio.Tests;

/// <summary>The branches of <see cref="AccessStateRecoveryPolicy"/> (AGT-5348) with plain inputs.</summary>
public sealed class AccessStateRecoveryPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime DamagedAt = Now.AddMinutes(-10);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    [Theory]
    [InlineData(null, true)]
    [InlineData(-59, false)]
    [InlineData(-60, true)]
    [InlineData(-180, true)]
    // A clock moved back: an hour or more ahead starts a new copy, less waits.
    [InlineData(30, false)]
    [InlineData(120, true)]
    public void A_copy_is_due_once_an_hour(int? newestMinutesFromNow, bool due)
        => Assert.Equal(due, AccessStateRecoveryPolicy.CopyDue(
            newestMinutesFromNow is { } minutes ? Now.AddMinutes(minutes) : null, Now));

    [Theory]
    [InlineData("", AccessStateRecoveryPolicy.Empty)]
    [InlineData("\0\0\0\0", AccessStateRecoveryPolicy.Empty)]
    [InlineData(" \r\n\t", AccessStateRecoveryPolicy.Empty)]
    [InlineData("{\"IamVersion\": 3, \"Users\": [{\"Id\"", AccessStateRecoveryPolicy.NotReadable)]
    [InlineData("null", AccessStateRecoveryPolicy.NotReadable)]
    [InlineData("[]", AccessStateRecoveryPolicy.NotReadable)]
    [InlineData("{\"IamVersion\": \"three\"}", AccessStateRecoveryPolicy.NotReadable)]
    public void Damaged_content_names_its_damage_and_returns_no_state(string content, string damage)
    {
        Assert.Equal(damage, AccessStateRecoveryPolicy.Classify(Encoding.UTF8.GetBytes(content), Json, out var state));
        Assert.Null(state);
    }

    [Fact]
    public void A_readable_state_is_returned_unchanged()
    {
        Assert.Null(AccessStateRecoveryPolicy.Classify("{\"IamVersion\": 3, \"Users\": []}"u8, Json, out var state));
        Assert.Equal(3, state!.IamVersion);
    }

    [Fact]
    public void Rights_older_than_the_damaged_file_end_and_newer_or_finished_ones_stay()
    {
        var before = DamagedAt.AddMinutes(-30);
        var after = DamagedAt.AddMinutes(1);
        var copy = new SecurityState
        {
            Sessions = [BrowserSession("old", before), BrowserSession("new", after)],
            ServiceAccounts =
            [
                new ServiceAccount
                {
                    Id = "opa_1", Name = "ops", CreatedBy = "usr_owner",
                    Sessions = [OperatorSession("live", before, null), OperatorSession("revoked", before, before),
                        OperatorSession("later", after, null)],
                },
                new ServiceAccount { Id = "svc_1", Name = "plain", CreatedBy = "usr_owner" },
            ],
            OperatorApprovals = [Approval("open", before, Now.AddMinutes(5)), Approval("expired", before, before.AddMinutes(15)),
                Approval("later", after, Now.AddMinutes(5))],
            OperatorSignIns = [SignIn("pending", before, OperatorSignInStates.Pending), SignIn("confirmed", before, OperatorSignInStates.Confirmed),
                SignIn("issued", before, OperatorSignInStates.Issued), SignIn("later", after, OperatorSignInStates.Pending)],
            BreakGlassWindows = [Window("open", before, null), Window("closed", before, before), Window("later", after, null)],
        };

        var ended = AccessStateRecoveryPolicy.EndRightsOfCopy(copy, DamagedAt, Now);

        Assert.Equal(["old"], ended.BrowserSessions);
        Assert.Equal(["new"], copy.Sessions.Select(session => session.Id));
        Assert.Equal([("opa_1", "live")], ended.OperatorSessions);
        var sessions = copy.ServiceAccounts[0].Sessions!.ToDictionary(session => session.Id);
        Assert.Equal(Now, sessions["live"].RevokedAt);
        Assert.Equal(before, sessions["revoked"].RevokedAt);
        Assert.Null(sessions["later"].RevokedAt);
        Assert.Equal(["open"], ended.CancelledApprovals.Select(approval => approval.Id));
        var approvals = copy.OperatorApprovals.ToDictionary(approval => approval.Id);
        Assert.Equal((Now, AccessSecurityStore.StateRestoredReason), (approvals["open"].CancelledAt!.Value, approvals["open"].CancelReason));
        Assert.Null(approvals["expired"].CancelledAt);
        Assert.Null(approvals["later"].CancelledAt);
        Assert.Equal(2, ended.ExpiredSignIns);
        Assert.Equal([OperatorSignInStates.Expired, OperatorSignInStates.Expired, OperatorSignInStates.Issued, OperatorSignInStates.Pending],
            copy.OperatorSignIns.Select(signIn => signIn.State));
        Assert.Equal(1, ended.ClosedBreakGlassWindows);
        Assert.Equal([Now, before, (DateTime?)null], copy.BreakGlassWindows.Select(window => window.ClosedAt));
    }

    [Fact]
    public void A_copy_without_rights_ends_nothing()
    {
        var ended = AccessStateRecoveryPolicy.EndRightsOfCopy(new SecurityState(), DamagedAt, Now);
        Assert.Equal((0, 0, 0, 0, 0), (ended.BrowserSessions.Count, ended.OperatorSessions.Count,
            ended.CancelledApprovals.Count, ended.ExpiredSignIns, ended.ClosedBreakGlassWindows));
    }

    private static StudioSession BrowserSession(string id, DateTime createdAt) => new()
    {
        Id = id, UserId = "usr_owner", TokenHash = "hash", CsrfHash = "csrf", CreatedAt = createdAt, LastSeenAt = createdAt,
        ExpiresAt = Now.AddHours(8), AbsoluteExpiresAt = Now.AddDays(7),
    };

    private static OperatorAgentSession OperatorSession(string id, DateTime createdAt, DateTime? revokedAt) => new()
    {
        Id = id, SecretHash = "hash", CreatedBy = "usr_owner", CreatedAt = createdAt, ExpiresAt = Now.AddHours(4), RevokedAt = revokedAt,
    };

    private static OperatorApproval Approval(string id, DateTime requestedAt, DateTime expiresAt) => new()
    {
        Id = id, PrincipalId = "opa_1", SessionId = "live", Actor = "operator-agent:opa_1/session:live", DelegatedBy = "human:usr_owner",
        OperationId = "data.delete", Method = "DELETE", Path = "/api/tasks/alpha-card", ParameterDigest = "sha256:aa",
        InstructionSource = "owner-chat", RequestedAt = requestedAt, ExpiresAt = expiresAt,
    };

    private static OperatorSignIn SignIn(string id, DateTime createdAt, string state) => new()
    {
        Id = id, UserCodeHash = "code", PollHandleHash = "poll", PublicKey = new("EC", "P-256", "x", "y"), KeyThumbprint = "thumb",
        DeviceLabel = "terminal", CreatedAt = createdAt, ExpiresAt = createdAt.AddMinutes(10), State = state,
    };

    private static BreakGlassWindow Window(string id, DateTime openedAt, DateTime? closedAt) => new()
    {
        Id = id, OwnerId = "usr_owner", Project = "alpha", SessionIds = ["live"], OpenedAt = openedAt,
        ExpiresAt = openedAt.AddHours(2), ClosedAt = closedAt,
    };
}
