using System.Net;
using System.Net.Http.Json;
using AgentStudio.Security;
using Xunit;
using static AgentStudio.Tests.AccessWideningStepUpTests;

namespace AgentStudio.Tests;

public sealed class ConfirmingDeviceTests
{
    private const string Devices = "/api/auth/confirming-devices";
    private static readonly Call Mark = new(HttpMethod.Post, Devices, new { });
    private static readonly Call Token = new(HttpMethod.Post, "/api/auth/api-tokens",
        new { name = "device test", role = "viewer", projects = new[] { "*" } });

    [Fact]
    public void Admission_depends_on_the_operation_trust_and_request_match()
    {
        const string token = StepUpActions.ApiTokenCreate;
        const string approval = StepUpActions.OperatorApprovalDecide;
        static DeviceAdmission Decide(string action, bool sensitive = false, bool enabled = true, bool trusted = false,
            bool recovery = false, bool confirming = false, bool matches = false)
            => ConfirmingDevicePolicy.Decide(action, sensitive, enabled, trusted, recovery, confirming, matches);

        Assert.Equal(DeviceAdmission.Allow, Decide(token, enabled: false));
        Assert.Equal(DeviceAdmission.Allow, Decide(token, trusted: true));
        Assert.Equal(DeviceAdmission.Allow, Decide(approval));
        Assert.Equal(DeviceAdmission.Allow, Decide(StepUpActions.SessionRevoke));
        Assert.Equal(DeviceAdmission.Queue, Decide(approval, sensitive: true));
        Assert.Equal(DeviceAdmission.Queue, Decide(token, recovery: true));
        Assert.Equal(DeviceAdmission.Allow, Decide(StepUpActions.DeviceMark, recovery: true));
        Assert.Equal(DeviceAdmission.Queue, Decide(StepUpActions.DeviceMark));
        Assert.Equal(DeviceAdmission.Refuse, Decide(token, confirming: true, matches: true));
        Assert.Equal(DeviceAdmission.Refuse, Decide(token, trusted: true, confirming: true));
        Assert.Equal(DeviceAdmission.Confirm, Decide(token, trusted: true, confirming: true, matches: true));
    }

    [Fact]
    public void Reading_across_sessions_needs_current_proof_and_never_crosses_owners()
    {
        var key = new StudioPasskey("test-id", "Test key", "", 0, DateTime.UnixEpoch);
        var bound = key with { DeviceBound = true };
        Assert.False(ConfirmingDevicePolicy.VerifiedSecurityKey([bound], null));
        Assert.False(ConfirmingDevicePolicy.VerifiedSecurityKey([], key.Id));
        Assert.False(ConfirmingDevicePolicy.VerifiedSecurityKey([bound], "other-id"));
        Assert.False(ConfirmingDevicePolicy.VerifiedSecurityKey([key], key.Id));
        Assert.True(ConfirmingDevicePolicy.VerifiedSecurityKey([bound], key.Id));
        Assert.True(ConfirmingDevicePolicy.CanReadRequest(true, true, false));
        Assert.True(ConfirmingDevicePolicy.CanReadRequest(true, false, true));
        Assert.False(ConfirmingDevicePolicy.CanReadRequest(true, false, false));
        Assert.False(ConfirmingDevicePolicy.CanReadRequest(false, true, true));
        Assert.False(ConfirmingDevicePolicy.CanReadRequest(false, false, true));
    }

    [Fact]
    public async Task A_runner_cannot_remove_a_binding()
    {
        using var host = new StudioHost();
        await host.InitializeAsync();
        var binding = host.Store.AddBinding(new IamBindingRequest(IamPrincipalKind.User, host.User(),
            IamRoles.Developer, IamScope.ForProject("beta")), host.OwnerId);
        var issued = host.Store.RotateRunner(host.Runner(), new RunnerRotateRequest(null, null));
        using var runner = host.MachineClient();
        runner.DefaultRequestHeaders.Authorization = new("Bearer", issued.Secret);
        using var refused = await runner.DeleteAsync("/api/auth/iam/bindings/" + binding.Id);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains(host.Store.ReadIamSnapshot().Bindings, item => item.Id == binding.Id);
    }

    [Fact]
    public async Task A_protected_owner_cannot_remove_a_binding_with_only_an_actor_id()
    {
        using var host = new StudioHost();
        await host.InitializeAsync();
        var binding = host.Store.AddBinding(new IamBindingRequest(IamPrincipalKind.User, host.User(),
            IamRoles.Developer, IamScope.ForProject("beta")), host.OwnerId);
        await host.ConfirmAsync(StepUpActions.DeviceMark, Mark);
        using var marked = await host.SendAsync(Mark);
        marked.EnsureSuccessStatusCode();

        var before = host.Access();
        // The release scenario and product-session fixture send an empty DELETE as the Owner.
        using var bare = await host.Browser.DeleteAsync("/api/auth/iam/bindings/" + binding.Id);
        Assert.Equal(HttpStatusCode.Forbidden, bare.StatusCode);
        Assert.Contains("step-up-required", await bare.Content.ReadAsStringAsync());
        var denied = Assert.Throws<SecurityOperationException>(() => host.Store.RemoveBinding(binding.Id, host.OwnerId));
        Assert.Equal((403, "authentication-required"), (denied.Status, denied.Code));
        Assert.Equal(before, host.Access());
    }

    [Fact]
    public async Task Invalid_confirmation_id_is_refused_before_verifying_a_factor()
    {
        using var host = new StudioHost();
        await host.InitializeAsync();
        var purpose = new StepUpPurposeRequest(StepUpActions.ApiTokenCreate, "POST", Token.Path, ConfirmationId: "invalid");
        using var response = await host.Browser.PostAsJsonAsync("/api/auth/step-up", new { purpose, code = "invalid" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("confirmation-id-invalid", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Protected_access_changes_queue_the_exact_request_and_confirmation_spends_it()
    {
        using var host = new StudioHost();
        await host.InitializeAsync();
        using var other = await host.NewBrowserAsync();
        var binding = host.Store.AddBinding(new IamBindingRequest(IamPrincipalKind.User, host.User(),
            IamRoles.Developer, IamScope.ForProject("beta")), host.OwnerId);
        var (agent, session) = host.Session();
        var calls = new List<(string Action, Call Call)>();
        foreach (var action in new[] {
            StepUpActions.UserCreate, StepUpActions.UserInvite, StepUpActions.UserAccessWiden,
            StepUpActions.UserPasswordReset, StepUpActions.ServiceAccountCreate, StepUpActions.ServiceAccountTokenCreate,
            StepUpActions.OperatorAgentCreate, StepUpActions.RoleBindingAdd, StepUpActions.GroupMembersAdd,
            StepUpActions.RoleBindingRemove, StepUpActions.PasskeyAdd, StepUpActions.AuthenticatorAdd })
        {
            var call = action switch
            {
                StepUpActions.RoleBindingRemove => new Call(HttpMethod.Delete, "/api/auth/iam/bindings/" + binding.Id, new { }),
                StepUpActions.AuthenticatorAdd => new Call(HttpMethod.Post, "/api/auth/totp/start", new { }),
                StepUpActions.PasskeyAdd => new Call(HttpMethod.Post, "/api/auth/passkeys/register-options", new { }),
                _ => ProtectedCall(action, host),
            };
            calls.Add((action, call));
        }

        await host.ConfirmAsync(StepUpActions.DeviceMark, Mark);
        using var marked = await host.SendAsync(Mark);
        marked.EnsureSuccessStatusCode();
        foreach (var (action, call) in calls)
        {
            await host.ConfirmAsync(action, call, other);
            var before = host.Access();
            using var refused = await other.SendAsync(new HttpRequestMessage(call.Method, call.Path) { Content = JsonContent.Create(call.Body) });
            Assert.True(refused.StatusCode == HttpStatusCode.Conflict, action + " " + await refused.Content.ReadAsStringAsync());
            Assert.Equal(before, host.Access());
            var waiting = Assert.Single((await host.Browser.GetFromJsonAsync<DeviceOverviewResponse>(Devices))!.Requests);
            Assert.Equal((action, call.Path), (waiting.Action, waiting.Path));
            await host.ConfirmAsync(action, call, confirmationId: waiting.Id);
            using var admitted = await host.SendAsync(call);
            Assert.True(admitted.IsSuccessStatusCode, action + " " + await admitted.Content.ReadAsStringAsync());
            Assert.Empty((await host.Browser.GetFromJsonAsync<DeviceOverviewResponse>(Devices))!.Requests);
            if (action is StepUpActions.PasskeyAdd or StepUpActions.AuthenticatorAdd)
            {
                using var secondStart = await host.SendAsync(call);
                Assert.Equal(HttpStatusCode.Conflict, secondStart.StatusCode);
            }
            else Assert.NotEqual(before, host.Access());
        }
        using var stop = await other.PostAsJsonAsync("/api/auth/iam/operator-kill-switch/end-all", new { reason = "Emergency" });
        stop.EnsureSuccessStatusCode();
        Assert.NotNull(host.Store.ListOperatorAgents().Single(a => a.Id == agent).Sessions!.Single(s => s.Id == session).RevokedAt);
    }

    [Fact]
    public async Task Browser_cookie_is_private_and_a_different_session_cannot_mark_itself()
    {
        using var host = new StudioHost();
        await host.InitializeAsync();
        using var other = await host.NewBrowserAsync();
        await host.ConfirmAsync(StepUpActions.DeviceMark, Mark);
        using var marked = await host.SendAsync(Mark);
        Assert.True(marked.IsSuccessStatusCode, await marked.Content.ReadAsStringAsync());
        var cookie = Assert.Single(marked.Headers.GetValues("Set-Cookie"), value => value.Contains("confirming="));
        Assert.Contains("HttpOnly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SameSite=Strict", cookie, StringComparison.OrdinalIgnoreCase);
        var secret = cookie.Split(';')[0].Split('=')[1];
        Assert.NotEmpty(secret);
        Assert.DoesNotContain(secret, await host.Browser.GetStringAsync(Devices));
        foreach (var file in Directory.EnumerateFiles(host.Store.SecurityFolder, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(secret, await File.ReadAllTextAsync(file));

        await host.ConfirmAsync(StepUpActions.DeviceMark, Mark, other);
        using var refused = await other.PostAsJsonAsync(Devices, Mark.Body);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var waiting = Assert.Single((await host.Browser.GetFromJsonAsync<DeviceOverviewResponse>(Devices))!.Requests);
        Assert.Single((await other.GetFromJsonAsync<DeviceOverviewResponse>(Devices))!.Devices);
        await host.ConfirmAsync(StepUpActions.DeviceMark, Mark, confirmationId: waiting.Id);
        using var admitted = await host.SendAsync(Mark);
        Assert.True(admitted.IsSuccessStatusCode, await admitted.Content.ReadAsStringAsync());
        var second = Assert.Single((await other.GetFromJsonAsync<DeviceOverviewResponse>(Devices))!.Devices, d => d.Current);
        var remove = new Call(HttpMethod.Delete, Devices + "/" + second.Id, new { });
        await host.ConfirmAsync(StepUpActions.DeviceRemove, remove);
        using var removed = await host.SendAsync(remove);
        removed.EnsureSuccessStatusCode();
        Assert.DoesNotContain((await other.GetFromJsonAsync<DeviceOverviewResponse>(Devices))!.Devices, d => d.Current);
    }

    [Fact]
    public async Task Confirmation_runs_once_on_the_confirming_browser_and_expires_after_fifteen_minutes()
    {
        using var host = new StudioHost();
        await host.InitializeAsync();
        using var phone = await host.NewBrowserAsync();
        await host.ConfirmAsync(StepUpActions.DeviceMark, Mark);
        using var marked = await host.SendAsync(Mark);
        marked.EnsureSuccessStatusCode();
        async Task<ConfirmationSummaryResponse> Queue()
        {
            await host.ConfirmAsync(StepUpActions.ApiTokenCreate, Token, phone);
            using var refused = await phone.PostAsJsonAsync(Token.Path, Token.Body);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("Confirm this on your confirming device.", await refused.Content.ReadAsStringAsync());
            return Assert.Single((await host.Browser.GetFromJsonAsync<DeviceOverviewResponse>(Devices))!.Requests);
        }

        var first = await Queue();
        Assert.Empty(host.Store.ListApiTokens());
        Assert.Equal(StepUpActions.ApiTokenCreate, first.Action);
        Assert.Equal(Token.Path, first.Path);
        Assert.Equal(await JsonContent.Create(Token.Body).ReadAsStringAsync(), first.Body);
        await host.ConfirmAsync(first.Action, Token, confirmationId: first.Id);
        using var admitted = await host.SendAsync(Token);
        Assert.True(admitted.IsSuccessStatusCode, await admitted.Content.ReadAsStringAsync());
        var token = Assert.Single(host.Store.ListApiTokens());
        await host.ConfirmAsync(first.Action, Token, confirmationId: first.Id);
        using var replay = await host.SendAsync(Token);
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        Assert.Single(host.Store.ListApiTokens());
        using var stop = await phone.DeleteAsync(Token.Path + "/" + token.Id);
        stop.EnsureSuccessStatusCode();

        var expired = await Queue();
        host.Advance(TimeSpan.FromMinutes(15));
        await host.ConfirmAsync(expired.Action, Token, confirmationId: expired.Id);
        using var late = await host.SendAsync(Token);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Empty((await host.Browser.GetFromJsonAsync<DeviceOverviewResponse>(Devices))!.Requests);
    }
}
