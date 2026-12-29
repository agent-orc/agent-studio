using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5464: a second-factor confirmation belongs to one catalogued action
/// with its exact request. These tests send the step-up requests themselves,
/// without the dialog the other tests of this class use.
/// </summary>
public sealed partial class OperatorConfirmationLevelTests
{
    private const string ArchiveLevelPath = LevelsPath + "/" + OperatorOperationIds.CardArchive;
    private const string OtherAction = "step-up-other-action";
    private static readonly string RenewGrantsPath = $"/api/workspaces/{DefaultWorkspace.Id}/team-members/renew-grants";
    private static readonly string ActivateMemberPath = $"/api/workspaces/{DefaultWorkspace.Id}/team-members/cost-controller/activate";
    private static readonly object RaiseArchive = new { level = OperatorConfirmationLevels.Click };

    [Fact]
    public async Task A_confirmation_for_renewing_team_grants_does_not_admit_a_change_of_confirmation_levels()
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        using var owner = await OwnerClientAsync(factory);
        // A renewal needs a member with an access identity; without one it answers 404 (AGT-5457).
        factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock);
        await ConfirmAsync(owner, StepUpActions.TeamMemberChange, HttpMethod.Post, ActivateMemberPath, new { });
        await ReadOk(owner.PostAsJsonAsync(ActivateMemberPath, new { }));
        await ConfirmAsync(owner, StepUpActions.TeamGrantsRenew, HttpMethod.Post, RenewGrantsPath, null);

        using (var refused = await owner.PutAsJsonAsync(ArchiveLevelPath, RaiseArchive))
            Assert.Equal((HttpStatusCode.Forbidden, OtherAction), (refused.StatusCode, await Error(refused)));
        Assert.Equal(OperatorConfirmationLevels.Free, store.OperatorConfirmationLevel(OperatorOperationIds.CardArchive));

        // The refusal kept the confirmation: the confirmed renewal still runs, once.
        var renewal = await ReadOk(owner.PostAsync(RenewGrantsPath, null));
        Assert.Single(renewal.GetProperty("grants").EnumerateArray());
        using var again = await owner.PostAsync(RenewGrantsPath, null);
        Assert.Equal("step-up-required", await Error(again));
    }

    [Fact]
    public async Task The_named_action_must_be_the_one_that_runs_even_for_the_same_request()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        await ConfirmAsync(owner, StepUpActions.TeamGrantsRenew, HttpMethod.Put, ArchiveLevelPath, RaiseArchive);
        using var refused = await owner.PutAsJsonAsync(ArchiveLevelPath, RaiseArchive);
        Assert.Equal((HttpStatusCode.Forbidden, OtherAction), (refused.StatusCode, await Error(refused)));
    }

    [Theory]
    [InlineData(ArchiveLevelPath, OperatorConfirmationLevels.SecondFactor)]
    [InlineData(ArchiveLevelPath + "?source=desk", OperatorConfirmationLevels.Click)]
    [InlineData(LevelsPath + "/" + OperatorOperationIds.GateRerun, OperatorConfirmationLevels.Click)]
    public async Task A_confirmation_does_not_admit_the_same_action_with_other_content(string path, string level)
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        using var owner = await OwnerClientAsync(factory);
        await ConfirmAsync(owner, StepUpActions.ConfirmationLevelChange, HttpMethod.Put, ArchiveLevelPath, RaiseArchive);

        using (var refused = await owner.PutAsJsonAsync(path, new { level }))
            Assert.Equal((HttpStatusCode.Forbidden, OtherAction), (refused.StatusCode, await Error(refused)));
        Assert.Equal(OperatorConfirmationLevels.Free, store.OperatorConfirmationLevel(OperatorOperationIds.CardArchive));

        await ReadOk(owner.PutAsJsonAsync(ArchiveLevelPath, RaiseArchive));
        Assert.Equal(OperatorConfirmationLevels.Click, store.OperatorConfirmationLevel(OperatorOperationIds.CardArchive));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_confirmed_action_runs_once_within_five_minutes(bool byPasskey)
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        using var passkey = byPasskey ? await RegisterPasskeyAsync(owner) : null;
        Task Confirm() => passkey is null
            ? ConfirmAsync(owner, StepUpActions.ConfirmationLevelChange, HttpMethod.Put, ArchiveLevelPath, RaiseArchive)
            : passkey.ConfirmAsync(owner, Purpose(StepUpActions.ConfirmationLevelChange, HttpMethod.Put, ArchiveLevelPath, RaiseArchive));

        await Confirm();
        using (var other = await owner.PutAsJsonAsync(ArchiveLevelPath, new { level = OperatorConfirmationLevels.Free }))
            Assert.Equal(OtherAction, await Error(other));
        _clock.Advance(TimeSpan.FromMinutes(5));
        await ReadOk(owner.PutAsJsonAsync(ArchiveLevelPath, RaiseArchive));
        using (var again = await owner.PutAsJsonAsync(ArchiveLevelPath, RaiseArchive))
            Assert.Equal((HttpStatusCode.Forbidden, "step-up-required"), (again.StatusCode, await Error(again)));

        await Confirm();
        _clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        using var late = await owner.PutAsJsonAsync(ArchiveLevelPath, RaiseArchive);
        Assert.Equal((HttpStatusCode.Forbidden, "step-up-required"), (late.StatusCode, await Error(late)));
    }

    [Fact]
    public async Task A_bulk_decision_needs_one_confirmation_of_the_shown_list()
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        using var owner = await OwnerClientAsync(factory);
        await SetLevel(factory, owner, OperatorOperationIds.CardRequeue, OperatorConfirmationLevels.SecondFactor);
        using var token = BearerClient(factory, OperatorToken(factory).Secret);
        using var session = BearerClient(factory, StartSession(factory).Secret);
        var first = (await AssertRefused(Move(token, new MoveJobRequest { TargetState = TaskStates.Preparation }, apiToken: true),
            OperatorPolicyReasons.ApprovalRequired)).GetProperty("approvalId").GetString()!;
        var second = (await AssertRefused(Move(session, new MoveJobRequest { TargetState = TaskStates.Backlog }, apiToken: false),
            OperatorPolicyReasons.ApprovalRequired)).GetProperty("approvalId").GetString()!;
        var shown = new { approve = true, items = new[] { new { id = first }, new { id = second } } };
        await ConfirmAsync(owner, StepUpActions.OperatorApprovalDecide, HttpMethod.Post, DecidePath, shown);

        // One request of the list, or the opposite decision, is not what the Owner confirmed.
        using (var single = await owner.PostAsJsonAsync($"/api/auth/iam/operator-approvals/{first}/approve", new { }))
            Assert.Equal(OtherAction, await Error(single));
        using (var opposite = await owner.PostAsJsonAsync(DecidePath, shown with { approve = false }))
            Assert.Equal(OtherAction, await Error(opposite));
        Assert.All(store.ListOperatorApprovals(), approval => Assert.Null(approval.DecidedAt));

        var outcomes = (await ReadOk(owner.PostAsJsonAsync(DecidePath, shown))).EnumerateArray().ToList();
        Assert.Equal(2, outcomes.Count);
        Assert.All(outcomes, outcome => Assert.Equal("approved", outcome.GetProperty("approval").GetProperty("state").GetString()));
    }

    [Fact]
    public async Task A_step_up_without_a_usable_purpose_is_refused_and_does_not_burn_the_code()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var code = CurrentCode();
        var good = Purpose(StepUpActions.ConfirmationLevelChange, HttpMethod.Put, ArchiveLevelPath, RaiseArchive);
        foreach (var (purpose, error) in new (StepUpPurposeRequest? Purpose, string Error)[]
                 {
                     (good with { Action = "everything" }, "step-up-action-unknown"),
                     (good with { Method = "" }, "step-up-purpose-invalid"),
                     (good with { Path = "https://studio.test" + ArchiveLevelPath }, "step-up-purpose-invalid"),
                 })
            foreach (var (path, body) in new (string, object)[]
                     { ("/api/auth/step-up", new { code, purpose }), ("/api/auth/passkeys/step-up-options", new { purpose }) })
            {
                using var refused = await owner.PostAsJsonAsync(path, body);
                Assert.Equal((HttpStatusCode.BadRequest, error), (refused.StatusCode, await Error(refused)));
            }
        using (var nameless = await owner.PostAsJsonAsync("/api/auth/passkeys/step-up-options", new { }))
            Assert.Equal((HttpStatusCode.BadRequest, "step-up-purpose-required"), (nameless.StatusCode, await Error(nameless)));

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code, purpose = good }));
        await ReadOk(owner.PutAsJsonAsync(ArchiveLevelPath, RaiseArchive));
    }

    [Fact]
    public async Task A_confirmed_factor_setup_continues_only_the_setup_it_started()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        const string start = "/api/auth/totp/start";
        using (var unconfirmed = await owner.PostAsJsonAsync(start, new { }))
            Assert.Equal("step-up-required", await Error(unconfirmed));

        await ConfirmAsync(owner, StepUpActions.AuthenticatorAdd, HttpMethod.Post, start, new { });
        using (var passkey = await owner.PostAsJsonAsync("/api/auth/passkeys/register-options", new { }))
            Assert.Equal(OtherAction, await Error(passkey));
        var secret = (await ReadOk(owner.PostAsJsonAsync(start, new { }))).GetProperty("secret").GetString()!;
        var next = SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime);
        Assert.NotEmpty((await ReadOk(owner.PostAsJsonAsync("/api/auth/totp/confirm", new { code = next })))
            .GetProperty("recoveryCodes").EnumerateArray());
        // The finished setup spent the confirmation.
        using var again = await owner.PostAsJsonAsync(start, new { });
        Assert.Equal("step-up-required", await Error(again));
    }

    private static StepUpPurposeRequest Purpose(string action, HttpMethod method, string path, object? body)
        => new(action, method.Method, path, null, body is null ? null : JsonSerializer.Serialize(body, JsonSerializerOptions.Web));

    private async Task ConfirmAsync(HttpClient owner, string action, HttpMethod method, string path, object? body)
        => await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode(), purpose = Purpose(action, method, path, body) }));

    /// <summary>Registers a passkey for the signed-in Owner, itself behind a confirmation of that setup.</summary>
    private async Task<TestPasskey> RegisterPasskeyAsync(HttpClient owner, bool backupEligible = false)
    {
        const string options = "/api/auth/passkeys/register-options";
        await ConfirmAsync(owner, StepUpActions.PasskeyAdd, HttpMethod.Post, options, new { });
        var challenge = (await ReadOk(owner.PostAsJsonAsync(options, new { }))).GetProperty("challenge").GetString()!;
        var passkey = new TestPasskey();
        await ReadOk(owner.PostAsJsonAsync("/api/auth/passkeys/register", passkey.Registration(challenge, backupEligible)));
        return passkey;
    }

    /// <summary>A passkey that signs the challenges Studio returns.</summary>
    private sealed class TestPasskey : IDisposable
    {
        private const string RpId = "studio.test";
        private const string Origin = "https://studio.test";
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] _id = RandomNumberGenerator.GetBytes(20);
        private uint _count;

        internal PasskeyRegistrationProof Registration(string challenge, bool backupEligible)
        {
            var data = SecondFactorSecurityTests.RegistrationData(_key.ExportParameters(false), _id, RpId);
            if (backupEligible) data[32] |= 0x08;
            return new(WebAuthnProofs.Encode(_id), SecondFactorSecurityTests.ClientData("webauthn.create", challenge, Origin),
                WebAuthnProofs.Encode(data), "Test passkey");
        }

        internal async Task ConfirmAsync(HttpClient owner, StepUpPurposeRequest purpose, bool backupEligible = false)
        {
            var challenge = (await ReadOk(owner.PostAsJsonAsync("/api/auth/passkeys/step-up-options", new { purpose })))
                .GetProperty("challenge").GetString()!;
            var clientData = SecondFactorSecurityTests.ClientData("webauthn.get", challenge, Origin);
            var authenticator = SecondFactorSecurityTests.AssertionData(RpId, ++_count);
            if (backupEligible) authenticator[32] |= 0x08;
            var signature = _key.SignData([.. authenticator, .. SHA256.HashData(WebAuthnProofs.Decode(clientData))],
                HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            var passkey = new PasskeyAssertionProof(WebAuthnProofs.Encode(_id), clientData, WebAuthnProofs.Encode(authenticator),
                WebAuthnProofs.Encode(signature));
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { passkey }));
        }

        public void Dispose() => _key.Dispose();
    }
}
