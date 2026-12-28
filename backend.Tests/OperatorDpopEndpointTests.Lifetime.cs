using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class OperatorDpopEndpointTests
{
    [Fact]
    public async Task Renewal_endpoint_rotates_the_key_without_touching_idle_and_the_previous_key_is_refused()
    {
        var (factory, store, ownerToken, agentId, token, key, clock) = Setup();
        using var keyLifetime = key;
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = next.ExportParameters(false).Q;
        var newKey = new OperatorDevicePublicKey("EC", "P-256", OperatorDevicePublicKey.Base64Url(point.X!), OperatorDevicePublicKey.Base64Url(point.Y!));
        var session = store.ListOperatorAgents().Single().Sessions!.Single();
        var issuedAt = clock.GetUtcNow().ToUnixTimeSeconds();
        var signature = OperatorDevicePublicKey.Base64Url(key.SignData(Encoding.UTF8.GetBytes(
            AccessSecurityStore.OperatorRenewalStatement(session.Id, newKey.Thumbprint(), issuedAt)), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        using var renew = new HttpRequestMessage(HttpMethod.Post, OperatorSessionEndpoints.RenewPath)
        { Content = JsonContent.Create(new OperatorSessionRenewalRequest(session.Id, newKey, issuedAt, signature)) };
        renew.Headers.Add("Authorization", "Bearer " + token);
        renew.Headers.Add("DPoP", OperatorDpopTests.Proof(key, token, "POST", "https://studio.test" + OperatorSessionEndpoints.RenewPath, clock.GetUtcNow()));
        using var renewed = await client.SendAsync(renew);
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        Assert.True(renewed.Headers.CacheControl?.NoStore);
        Assert.Null((await renewed.Content.ReadFromJsonAsync<OperatorSessionResponse>())!.LastUsedAt);
        foreach (var (signer, expected) in new[] { (key, HttpStatusCode.Unauthorized), (next, HttpStatusCode.OK) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/operator/decisions");
            request.Headers.Add("Authorization", "Bearer " + token);
            request.Headers.Add("DPoP", OperatorDpopTests.Proof(signer, token, "GET", "https://studio.test/api/operator/decisions", clock.GetUtcNow()));
            using var answer = await client.SendAsync(request);
            Assert.Equal(expected, answer.StatusCode);
        }
    }

    // AGT-4813: the key a renewal replaced proves only a retry of that renewal within the grace; on every
    // other route it is refused at once, and after the grace the renewal retry is refused too.
    [Fact]
    public async Task Replaced_key_proves_only_the_renewal_retry_and_only_during_the_grace()
    {
        var (factory, store, _, _, token, key, clock) = Setup();
        using var keyLifetime = key;
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = next.ExportParameters(false).Q;
        var newKey = new OperatorDevicePublicKey("EC", "P-256", OperatorDevicePublicKey.Base64Url(point.X!), OperatorDevicePublicKey.Base64Url(point.Y!));
        var sessionId = store.ListOperatorAgents().Single().Sessions!.Single().Id;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        HttpRequestMessage Renewal(ECDsa signer)
        {
            var issuedAt = clock.GetUtcNow().ToUnixTimeSeconds();
            var signature = OperatorDevicePublicKey.Base64Url(key.SignData(Encoding.UTF8.GetBytes(
                AccessSecurityStore.OperatorRenewalStatement(sessionId, newKey.Thumbprint(), issuedAt)), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            var request = new HttpRequestMessage(HttpMethod.Post, OperatorSessionEndpoints.RenewPath)
                { Content = JsonContent.Create(new OperatorSessionRenewalRequest(sessionId, newKey, issuedAt, signature)) };
            request.Headers.Add("Authorization", "Bearer " + token);
            request.Headers.Add("DPoP", OperatorDpopTests.Proof(signer, token, "POST", "https://studio.test" + OperatorSessionEndpoints.RenewPath, clock.GetUtcNow()));
            return request;
        }
        async Task<(HttpStatusCode Status, string? Error)> Get(ECDsa signer, string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("Authorization", "Bearer " + token);
            request.Headers.Add("DPoP", OperatorDpopTests.Proof(signer, token, "GET", "https://studio.test" + path, clock.GetUtcNow()));
            using var answer = await client.SendAsync(request);
            return (answer.StatusCode, answer.StatusCode == HttpStatusCode.OK ? null
                : (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }

        OperatorSessionResponse first;
        using (var request = Renewal(key))
        using (var renewed = await client.SendAsync(request))
        {
            Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
            first = (await renewed.Content.ReadFromJsonAsync<OperatorSessionResponse>())!;
        }
        var stored = store.ListOperatorAgents().Single().Sessions!.Single();
        clock.Advance(TimeSpan.FromSeconds(30));

        // (a) The lost answer is asked for again with the replaced key: the same renewal, nothing changes.
        using (var request = Renewal(key))
        using (var retried = await client.SendAsync(request))
        {
            Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
            Assert.Equal(first.KeyExpiresAt, (await retried.Content.ReadFromJsonAsync<OperatorSessionResponse>())!.KeyExpiresAt);
        }
        // A second rotation 30 seconds later would move RenewedAt, KeyExpiresAt and the replaced key.
        var after = store.ListOperatorAgents().Single().Sessions!.Single();
        Assert.Equal(newKey.Thumbprint(), after.Device!.KeyThumbprint);
        Assert.Equal((stored.Device!.PreviousKeyThumbprint, stored.Device.PreviousKeyValidUntil, stored.KeyExpiresAt, stored.RenewedAt, stored.LastUsedAt),
            (after.Device.PreviousKeyThumbprint, after.Device.PreviousKeyValidUntil, after.KeyExpiresAt, after.RenewedAt, after.LastUsedAt));

        // (b) Inside the grace, the replaced key proves nothing else; the new key does.
        foreach (var path in new[] { "/api/operator/decisions", OperatorSessionEndpoints.StatusPath })
        {
            Assert.Equal((HttpStatusCode.Unauthorized, "dpop-key-mismatch"), await Get(key, path));
            Assert.Equal((HttpStatusCode.OK, (string?)null), await Get(next, path));
        }

        // (c) After the grace, the replaced key cannot retry the renewal either.
        clock.Advance(AccessSecurityStore.OperatorRenewalGrace);
        using (var request = Renewal(key))
        using (var late = await client.SendAsync(request))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, late.StatusCode);
            Assert.Equal("dpop-key-mismatch", (await late.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }
        Assert.Equal(newKey.Thumbprint(), store.ListOperatorAgents().Single().Sessions!.Single().Device!.KeyThumbprint);
    }

    [Theory]
    [InlineData(OperatorSessionEndpoints.StatusPath)]
    [InlineData("/API/Auth/Operator-Session/Status")]
    public async Task Status_response_is_not_cacheable_and_does_not_count_as_use(string path)
    {
        var (factory, store, _, _, token, key, clock) = Setup();
        using var keyLifetime = key;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Authorization", "Bearer " + token);
        request.Headers.Add("DPoP", OperatorDpopTests.Proof(key, token, "GET", "https://studio.test" + path, clock.GetUtcNow()));
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Null((await response.Content.ReadFromJsonAsync<OperatorSessionResponse>())!.LastUsedAt);
        Assert.Null(store.ListOperatorAgents().Single().Sessions!.Single().LastUsedAt);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    public async Task Session_limits_are_a_hard_refusal_for_operator_and_other_tokens(string method)
    {
        var (factory, store, ownerToken, agentId, token, key, clock) = Setup();
        using var keyLifetime = key;
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        const string path = "/api/auth/iam/session-limits";
        var ownerId = store.AuthenticateSession(ownerToken)!.User.Id;
        var legacy = store.StartOperatorSession(agentId, new("Settings", 1), ownerId);
        var api = store.CreateApiToken(new CreateApiTokenRequest("tool", StudioRoles.Operator, ["*"], clock.GetUtcNow().UtcDateTime.AddDays(1)), ownerId).Secret;
        var account = store.CreateServiceAccount(new("admin automation", null, [new IamGrantRequest(IamRoles.Admin, IamScope.Workspace)]), ownerId);
        var service = store.CreateServiceAccountToken(account.Id, new("tool", null), ownerId).Secret;
        foreach (var bearer in new[] { token, legacy.Secret, api, service })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = JsonContent.Create(new OperatorSessionLimits()) };
            request.Headers.Add("Authorization", "Bearer " + bearer);
            if (bearer == token) request.Headers.Add("DPoP", OperatorDpopTests.Proof(key, token, method, "https://studio.test" + path, clock.GetUtcNow()));
            using var answer = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
            Assert.Empty(store.ListOperatorApprovals());
        }
        Assert.Equal(new OperatorSessionLimits(), store.GetOperatorSessionLimits());
    }
    [Fact]
    public async Task Owner_changes_session_limits_only_after_a_fresh_step_up_through_the_http_route()
    {
        var (factory, store, ownerToken, agentId, token, key, clock) = Setup();
        using var keyLifetime = key;
        var human = store.AuthenticateSession(ownerToken)!;
        clock.Advance(TimeSpan.FromSeconds(30));
        var login = store.Login("first.owner", "correct horse battery staple!", "limits browser",
            SecondFactorCodes.CurrentTotp(human.User.TotpSecret!, clock.GetUtcNow().UtcDateTime));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        async Task<HttpResponseMessage> Put()
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, "/api/auth/iam/session-limits")
                { Content = JsonContent.Create(new OperatorSessionLimits(24, 168, 24, 12)) };
            request.Headers.Add("Cookie", AccessSecurityStore.SessionCookieName + "=" + login.SessionToken);
            request.Headers.Add("Origin", "https://studio.test");
            request.Headers.Add("X-CSRF-Token", login.CsrfToken);
            return await client.SendAsync(request);
        }
        using (var refused = await Put())
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("step-up-required", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }
        clock.Advance(TimeSpan.FromSeconds(30));
        await store.ConfirmRequestAsync(store.AuthenticateSession(login.SessionToken)!, SecondFactorCodes.CurrentTotp(human.User.TotpSecret!, clock.GetUtcNow().UtcDateTime),
            HttpMethod.Put, "/api/auth/iam/session-limits", new OperatorSessionLimits(24, 168, 24, 12));
        using (var accepted = await Put()) Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using (var reused = await Put()) Assert.Equal(HttpStatusCode.Forbidden, reused.StatusCode);
        Assert.Equal(12, store.GetOperatorSessionLimits().IdleHours);
    }

}
