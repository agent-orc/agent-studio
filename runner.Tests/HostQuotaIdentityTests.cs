using AgentRunner;
using AgentStudio.TestSupport;
using System.Text.Json;
using Xunit;

namespace AgentRunner.Tests;

public sealed class HostQuotaIdentityTests
{
    [Fact]
    public void AccountIdentityIsStableOpaqueAndDistinct()
    {
        var first = HostQuotaIdentity.DigestAccount("codex", "Account-A");
        Assert.Equal(first, HostQuotaIdentity.DigestAccount("codex", " account-a "));
        Assert.NotEqual(first, HostQuotaIdentity.DigestAccount("codex", "Account-B"));
        Assert.NotEqual(first, HostQuotaIdentity.DigestAccount("claude", "Account-A"));
        Assert.Equal(64, first.Length);
        Assert.DoesNotContain("Account", first, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProviderFallbackIsStableWhenNoAccountIdentityIsAvailable()
    {
        Assert.Equal(HostQuotaIdentity.DigestAccount("claude", null),
            HostQuotaIdentity.DigestAccount("claude", " "));
        Assert.NotEqual(HostQuotaIdentity.DigestAccount("claude", null),
            HostQuotaIdentity.DigestAccount("codex", null));
    }

    [Fact]
    public void NativeCodexAccountWinsOverUserAliasAndSurvivesCredentialRefresh()
    {
        using var home = new TempWorkspace("quota-account");
        var path = Path.Combine(home.Path, "auth.json");
        var environment = new Dictionary<string, string?> { ["CODEX_HOME"] = home.Path };
        var identity = Guid.NewGuid().ToString("N");
        var secret = Guid.NewGuid().ToString("N");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            auth_mode = "chatgpt",
            tokens = new { account_id = identity, id_token = secret }
        }));
        File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddDays(1));
        var first = HostQuotaIdentity.Observe("codex", home.Path, environment);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));
        var refreshed = HostQuotaIdentity.Observe("codex", home.Path, environment);

        Assert.Equal(HostQuotaIdentity.DigestAccount("codex", identity), first.Digest);
        Assert.False(first.IsAlias);
        Assert.NotNull(first.Generation);
        Assert.Equal(first.Digest, refreshed.Digest);
        Assert.NotEqual(first.Generation, refreshed.Generation);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(refreshed));
        Assert.DoesNotContain(identity, JsonSerializer.Serialize(refreshed));
        environment["OPENAI_API_KEY"] = secret;
        Assert.Null(HostQuotaIdentity.Observe("codex", home.Path, environment).Digest);
    }

    [Fact]
    public void ClaudeEmailIsAnAliasAndAnExplicitHomeCannotReadAnotherRolesProfile()
    {
        using var home = new TempWorkspace("quota-account");
        using var config = new TempWorkspace("quota-account");
        var environment = new Dictionary<string, string?> { ["CLAUDE_CONFIG_DIR"] = config.Path };
        File.WriteAllText(Path.Combine(config.Path, ".credentials.json"), "{}");
        File.WriteAllText(Path.Combine(home.Path, ".claude.json"),
            """{"oauthAccount":{"accountUuid":"other-role"}}""");
        Assert.Null(HostQuotaIdentity.Observe("claude", home.Path, environment).Digest);

        File.WriteAllText(Path.Combine(config.Path, ".claude.json"),
            """{"oauthAccount":{"emailAddress":"alias@example.test"}}""");
        var alias = HostQuotaIdentity.Observe("claude", home.Path, environment);
        Assert.True(alias.IsAlias);
        Assert.Equal(HostQuotaIdentity.DigestAccount("claude", "alias@example.test"), alias.Digest);
    }
}
