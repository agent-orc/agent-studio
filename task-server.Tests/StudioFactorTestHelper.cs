using System.Net.Http.Json;
using AgentStudio.Security;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;

namespace TaskServer.Tests;

internal static class StudioFactorTestHelper
{
    internal sealed class OwnerStepUp(string token, string secret)
    {
        public async Task<string> VerifyAsync(TaskServerStore store, ManualTimeProvider clock)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            await store.VerifyStudioStepUpAsync(token, SecondFactorCodes.CurrentTotp(secret, clock.GetUtcNow().UtcDateTime), default);
            return token;
        }
    }

    public static async Task<OwnerStepUp> RegisterOwnerAsync(TaskServerStore store, DateTime now)
    {
        var owner = await store.BootstrapStudioAuthAsync(
            new StudioBootstrapRequest("owner", "fixture owner password " + Guid.NewGuid().ToString("N")), false, default);
        var secret = await store.BeginStudioTotpAsync(owner.SessionToken, default);
        await store.ConfirmStudioTotpAsync(owner.SessionToken, SecondFactorCodes.CurrentTotp(secret, now), default);
        return new OwnerStepUp(owner.SessionToken, secret);
    }

    public static async Task<string> EnrollTotpAsync(HttpClient client, DateTime? now = null)
    {
        var (secret, serverNow) = await RegisterTotpAsync(client, now);
        return SecondFactorCodes.CurrentTotp(secret, serverNow.AddSeconds(30));
    }

    public static async Task<(string Secret, DateTime ServerNow)> RegisterTotpAsync(HttpClient client, DateTime? now = null)
    {
        var start = await client.PostAsync("/api/v1/studio/auth/totp/start", null);
        start.EnsureSuccessStatusCode();
        var secret = (await start.Content.ReadFromJsonAsync<SetupResponse>())!.Secret;
        var serverNow = now ?? start.Headers.Date?.UtcDateTime
            ?? throw new InvalidOperationException("The test server did not provide a clock for factor setup.");
        var code = SecondFactorCodes.CurrentTotp(secret, serverNow);
        (await client.PostAsJsonAsync("/api/v1/studio/auth/totp/confirm", new StudioConfirmTotpRequest(code)))
            .EnsureSuccessStatusCode();
        return (secret, serverNow);
    }

    private sealed record SetupResponse(string Secret);
}
