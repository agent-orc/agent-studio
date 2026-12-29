using System.Net;
using System.Net.Http.Json;
using AgentStudio.Security;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class OperatorConfirmationLevelTests
{
    private const string Devices = "/api/auth/confirming-devices";
    private const string Requests = Devices + "/requests";

    [Fact]
    public async Task Reading_requires_an_empty_object_and_spends_the_proof_only_after_the_save_succeeds()
    {
        using var factory = BuildFactory();
        using var browser = await OwnerClientAsync(factory);
        using var key = await RegisterPasskeyAsync(browser);
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var unknown = new { includeOtherUsers = true };
        await key.ConfirmAsync(browser, Purpose(StepUpActions.DeviceRequests, HttpMethod.Post, Requests, unknown));
        using var invalid = await browser.PostAsJsonAsync(Requests, unknown);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        await key.ConfirmAsync(browser, Purpose(StepUpActions.DeviceRequests, HttpMethod.Post, Requests, new { }));
        using var malformed = await browser.PostAsync(Requests, new StringContent("{", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        store.StateWriteFailureForTests = () => new IOException("Access state write failed in the test.");
        try
        {
            using var failed = await browser.PostAsJsonAsync(Requests, new { });
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.DoesNotContain("\"requests\":", await failed.Content.ReadAsStringAsync());
        }
        finally { store.StateWriteFailureForTests = null; }

        using var retry = await browser.PostAsJsonAsync(Requests, new { });
        retry.EnsureSuccessStatusCode();
        Assert.Empty((await retry.Content.ReadFromJsonAsync<DeviceOverviewResponse>())!.Requests);
        await AssertRefused(browser.PostAsJsonAsync(Requests, new { }), "step-up-required");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task An_unmarked_session_must_prove_the_key_to_read_and_again_to_confirm(
        bool registrationBackup, bool assertionBackup)
    {
        using var factory = BuildFactory();
        using var marked = await OwnerClientAsync(factory);
        await ConfirmAsync(marked, StepUpActions.DeviceMark, HttpMethod.Post, Devices, new { });
        await ReadOk(marked.PostAsJsonAsync(Devices, new { }));
        using var key = await RegisterPasskeyAsync(marked, registrationBackup);
        // The source and reviewing browsers share the Owner account, without the device cookie.
        using var laptop = await OwnerClientAsync(factory);
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var overview = (await laptop.GetFromJsonAsync<DeviceOverviewResponse>(Devices))!;
        Assert.Equal(!registrationBackup, overview.HasSecurityKey);
        Assert.Equal(!registrationBackup, Assert.Single(overview.Factors, factor => factor.Name == "Test passkey").SecurityKey);

        const string path = "/api/auth/api-tokens";
        var body = new { name = "Release reports", role = StudioRoles.Viewer, projects = new[] { "alpha" } };
        using var source = await OwnerClientAsync(factory);
        await ConfirmAsync(source, StepUpActions.ApiTokenCreate, HttpMethod.Post, path, body);
        using var queued = await source.PostAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.Conflict, queued.StatusCode);
        var waiting = Assert.Single((await source.GetFromJsonAsync<DeviceOverviewResponse>(Devices))!.Requests);
        Assert.Empty((await laptop.GetFromJsonAsync<DeviceOverviewResponse>(Devices))!.Requests);

        var read = Purpose(StepUpActions.DeviceRequests, HttpMethod.Post, Requests, new { });
        var confirm = Purpose(waiting.Action, HttpMethod.Post, path, body) with { ConfirmationId = waiting.Id };
        await ConfirmAsync(laptop, StepUpActions.DeviceRequests, HttpMethod.Post, Requests, new { });
        await AssertRefused(laptop.PostAsJsonAsync(Requests, new { }), "security-key-required");
        await key.ConfirmAsync(laptop, read, assertionBackup);
        using var list = await laptop.PostAsJsonAsync(Requests, new { });
        if (registrationBackup || assertionBackup)
        {
            Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
            Assert.Equal("security-key-required", await Error(list));
            await key.ConfirmAsync(laptop, confirm, assertionBackup);
            using var refused = await laptop.PostAsJsonAsync(path, body);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Empty(store.ListApiTokens());
            Assert.Single((await marked.GetFromJsonAsync<DeviceOverviewResponse>(Devices))!.Requests);
            return;
        }

        list.EnsureSuccessStatusCode();
        var unlocked = (await list.Content.ReadFromJsonAsync<DeviceOverviewResponse>())!;
        Assert.Equal(waiting, Assert.Single(unlocked.Requests));
        Assert.DoesNotContain(unlocked.Devices, device => device.Current);
        await AssertRefused(laptop.PostAsJsonAsync(Requests, new { }), "step-up-required");
        await AssertRefused(laptop.PostAsJsonAsync(path, body), "step-up-required");
        await ReadOk(laptop.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode(), purpose = confirm }));
        using var ordinary = await laptop.PostAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.Conflict, ordinary.StatusCode);
        Assert.Empty(store.ListApiTokens());
        await key.ConfirmAsync(laptop, confirm);
        await ReadOk(laptop.PostAsJsonAsync(path, body));
        Assert.Empty((await marked.GetFromJsonAsync<DeviceOverviewResponse>(Devices))!.Requests);
        await key.ConfirmAsync(laptop, confirm);
        using var replay = await laptop.PostAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        Assert.Single(store.ListApiTokens());
    }
}
