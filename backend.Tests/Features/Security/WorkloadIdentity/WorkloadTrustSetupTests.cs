using AgentStudio.Security;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AgentStudio.Tests;

public sealed class WorkloadTrustSetupTests
{
    [Theory]
    [InlineData("aws")]
    [InlineData("google-cloud")]
    [InlineData("azure")]
    [InlineData("kubernetes")]
    [InlineData("anthropic")]
    [InlineData("openai")]
    public void Trust_setup_matches_the_provider_golden_file(string kind)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WorkloadIdentity:Targets:fixture:Kind"] = kind,
            ["WorkloadIdentity:Targets:fixture:Project"] = "fixture",
            ["WorkloadIdentity:Targets:fixture:Environment"] = "stage"
        }).Build();
        var target = WorkloadFederationTarget.Read(config)["fixture"];
        const string issuer = "https://issuer.example/oidc";
        const string subject = "spiffe://studio.example/deploy/fixture/stage";
        const string audience = "urn:fixture:federation";
        var setup = WorkloadTrustSetup.Render(target, issuer, subject, audience,
            () => throw new InvalidOperationException("Discovery targets do not export inline JWKS."));
        var actual = string.Join("\n\n", setup.Select(block => block.Label + "\n" + block.Text));
        var golden = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "workload-identity", kind + ".txt"));
        Assert.Equal(golden.ReplaceLineEndings("\n").TrimEnd(), actual.ReplaceLineEndings("\n"));
        Assert.Contains(issuer, actual);
        Assert.Contains(subject, actual);
        Assert.Contains(audience, actual);
    }

    [Theory]
    [InlineData("google-cloud")]
    [InlineData("anthropic")]
    [InlineData("openai")]
    public void Inline_export_is_the_public_key_set(string kind)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WorkloadIdentity:Targets:fixture:Kind"] = kind,
            ["WorkloadIdentity:Targets:fixture:Project"] = "fixture",
            ["WorkloadIdentity:Targets:fixture:Environment"] = "stage",
            ["WorkloadIdentity:Targets:fixture:InlineJwks"] = "true"
        }).Build();
        var target = WorkloadFederationTarget.Read(config)["fixture"];
        var result = WorkloadTrustSetup.Render(target, "https://issuer.example", "spiffe://studio.example/deploy/fixture/stage",
            "urn:fixture:federation", () => [new("fixture-key", "RS256", "modulus", "exponent")]);
        var jwks = Assert.Single(result, block => block.Label == "Inline JWKS");
        Assert.Equal("""{"keys":[{"kid":"fixture-key","alg":"RS256","n":"modulus","e":"exponent","kty":"RSA","use":"sig"}]}""",
            jwks.Text);
    }
}
