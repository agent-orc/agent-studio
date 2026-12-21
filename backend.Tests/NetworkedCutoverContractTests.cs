using AgentStudio.Security;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AgentStudio.Tests;

[Trait("Category", "Guard")]
public sealed class NetworkedCutoverContractTests
{
    [Fact]
    public void Public_edge_requires_an_account_specific_client_certificate()
    {
        var root = FindRepositoryRoot();
        var stack = Path.Combine(root, "deploy", "compose", "monolith-networked");
        var publicCaddy = File.ReadAllText(Path.Combine(stack, "Caddyfile.public"));
        var cloudflareCaddy = File.ReadAllText(Path.Combine(stack, "Caddyfile.cloudflare"));
        var frontendCaddy = File.ReadAllText(Path.Combine(stack, "Caddyfile.frontend"));
        var compose = File.ReadAllText(Path.Combine(stack, "compose.yaml"));
        var apiDockerfile = File.ReadAllText(Path.Combine(root, "backend", "Dockerfile"));
        var frontendDockerfile = File.ReadAllText(Path.Combine(root, "frontend", "Dockerfile"));

        Assert.Contains("client_auth {", publicCaddy);
        Assert.Contains("mode require_and_verify", publicCaddy);
        Assert.Contains("trust_pool file /etc/caddy/origin-pull/ca.pem", publicCaddy);
        Assert.Contains("client_auth {", cloudflareCaddy);
        Assert.Contains("mode require_and_verify", cloudflareCaddy);
        Assert.Contains("trust_pool file /etc/caddy/origin-pull/ca.pem", cloudflareCaddy);
        Assert.Contains("header_up X-Forwarded-For {client_ip}", publicCaddy);
        Assert.Contains("client_ip_headers CF-Connecting-IP", publicCaddy);
        Assert.DoesNotContain("client_ip_headers X-Forwarded-For", publicCaddy);
        Assert.Contains("import /etc/caddy/cloudflare-ips.caddy", publicCaddy);
        Assert.Contains("trusted_proxies static 172.30.83.2", frontendCaddy);
        Assert.Contains("handle @health {", frontendCaddy);
        Assert.DoesNotContain("respond @health 200", frontendCaddy);
        Assert.Contains("header_down -X-Agent-Studio-Tag", frontendCaddy);
        Assert.Contains("header_down -X-Agent-Studio-Commit", frontendCaddy);
        Assert.Contains("Security__TrustedProxyAddresses: 172.30.83.3,172.30.83.2", compose);
        Assert.Contains("0.0.0.0:443:443", compose);
        Assert.Contains("${STUDIO_DATA_DIR}/origin-pull:/etc/caddy/origin-pull:ro", compose);
        Assert.Contains("Security__PublicCloudflareEdge: ${STUDIO_PUBLIC_CLOUDFLARE_EDGE:?", compose);
        Assert.Contains("127.0.0.1:5031/healthz/container", apiDockerfile);
        Assert.Contains("127.0.0.1:8080/", frontendDockerfile);
        Assert.DoesNotContain("127.0.0.1:8080/healthz", frontendDockerfile);
    }

    [Fact]
    public void Edge_routes_api_and_web_independently_during_a_switch()
    {
        var stack = Path.Combine(FindRepositoryRoot(), "deploy", "compose", "monolith-networked");
        foreach (var edge in new[] { "Caddyfile.public", "Caddyfile.private", "Caddyfile.cloudflare" })
        {
            var text = File.ReadAllText(Path.Combine(stack, edge));
            Assert.Contains("@api path /healthz /api /api/* /git/* /hubs /hubs/* /.well-known/agent-studio/*", text);
            Assert.Contains("handle @api {", text);
            Assert.Equal(1, CountOf(text, "reverse_proxy api:5031 {"));
            Assert.Equal(1, CountOf(text, "reverse_proxy frontend:8080 {"));
            Assert.Equal(2, CountOf(text, "lb_try_duration 85s"));
            Assert.Contains("keepalive off", text);
            Assert.DoesNotContain("retry_match", text);
            Assert.Contains("header @health {", text);
            Assert.Contains("-X-Agent-Studio-Tag", text);
            Assert.Contains("-X-Agent-Studio-Commit", text);
        }
        var frontendCaddy = File.ReadAllText(Path.Combine(stack, "Caddyfile.frontend"));
        Assert.Contains("root /srv/retained", frontendCaddy);
        Assert.Contains("not path /index.html", frontendCaddy);
        Assert.Contains("${STUDIO_DATA_DIR}/web-assets/${STUDIO_WEB_ASSET_PATH:-files}:/srv/retained:ro",
            File.ReadAllText(Path.Combine(stack, "compose.yaml")));
    }

    [Theory]
    [InlineData("Caddyfile.public")]
    [InlineData("Caddyfile.cloudflare")]
    public void Public_edge_forwards_only_the_configured_metadata_paths_without_interactive_auth(string file)
    {
        var edge = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "deploy", "compose", "monolith-networked", file));
        Assert.Contains("forward_auth @studio_session", edge);
        Assert.Contains("method GET HEAD", edge);
        Assert.Contains("path {$STUDIO_WORKLOAD_ISSUER_PATH:}/.well-known/openid-configuration {$STUDIO_WORKLOAD_ISSUER_PATH:}/jwks.json", edge);
        Assert.Contains("/.well-known/agent-studio/* {$STUDIO_WORKLOAD_ISSUER_PATH:}/.well-known/openid-configuration {$STUDIO_WORKLOAD_ISSUER_PATH:}/jwks.json", edge);
    }

    private static int CountOf(string text, string value) =>
        (text.Length - text.Replace(value, "", StringComparison.Ordinal).Length) / value.Length;

    [Fact]
    public void Firewall_covers_the_subnet_and_starts_before_the_edge_container()
    {
        var stack = Path.Combine(FindRepositoryRoot(), "deploy", "compose", "monolith-networked");
        var rules = File.ReadAllText(Path.Combine(stack, "apply-cloudflare-docker-firewall.sh"));
        var verifier = File.ReadAllText(Path.Combine(stack, "verify-cloudflare-docker-firewall.sh"));
        var installer = File.ReadAllText(Path.Combine(stack, "install-cloudflare-docker-firewall.sh"));
        var compose = File.ReadAllText(Path.Combine(stack, "compose.yaml"));
        Assert.Contains("-I DOCKER-USER 1 -d 172.30.83.0/24 -j STUDIO-CF-V4", rules);
        Assert.Contains("-i br-studio-web -j RETURN", rules);
        Assert.Contains("-d 172.30.83.2 -p tcp -m multiport --dports 80,443 -j RETURN", rules);
        Assert.Contains("-A STUDIO-CF-V4 -j REJECT", rules);
        Assert.Contains("-S DOCKER-USER", verifier);
        Assert.Contains("172.30.83.0/24 -j STUDIO-CF-V4", verifier);
        Assert.Contains("-C STUDIO-CF-V4 -j REJECT", verifier);
        Assert.Contains("com.docker.network.bridge.name: br-studio-web", compose);
        Assert.Contains("subnet: 172.30.83.0/24", compose);
        var serviceAddresses = new Dictionary<string, string>
        {
            ["edge"] = "172.30.83.2",
            ["frontend"] = "172.30.83.3",
            ["api"] = "172.30.83.4",
            ["quality-studio"] = "172.30.83.5",
            ["operations-server"] = "172.30.83.6",
            ["operations-agent"] = "172.30.83.7",
        };
        foreach (var (service, address) in serviceAddresses)
        {
            var block = System.Text.RegularExpressions.Regex.Match(compose,
                $@"^  {service}:\n(.*?)(?=^  [a-z-]+:|^networks:)",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(block.Success, $"Missing Compose service {service}");
            Assert.Contains("restart: ${STUDIO_RESTART_POLICY:-on-failure}", block.Groups[1].Value);
            Assert.Contains("ipv4_address: " + address, block.Groups[1].Value);
        }
        Assert.Equal(serviceAddresses.Count, System.Text.RegularExpressions.Regex.Matches(compose,
            @"restart: \$\{STUDIO_RESTART_POLICY:-on-failure\}").Count);
        Assert.Contains("network_mode: none", compose);
        Assert.Contains("ports: ['127.0.0.1:5081:5081']", compose);
        Assert.Contains("profiles: [quality]", compose);
        Assert.Contains("Before=agent-studio-website.service", installer);
        Assert.Contains("Requires=docker.service agent-studio-cloudflare-firewall.service", installer);
        Assert.Contains("After=docker.service agent-studio-cloudflare-firewall.service", installer);
        Assert.Contains("ExecStartPre=/bin/bash $stack_dir/verify-cloudflare-docker-firewall.sh", installer);
        Assert.Contains("systemctl enable agent-studio-website.service", installer);
    }

    [Theory]
    [InlineData("172.30.83.3", true)]
    [InlineData("192.168.1.2", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("203.0.113.15", false)]
    [InlineData("2001:db8::1", false)]
    public void Login_address_diagnostic_rejects_internal_peers(string raw, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:TrustedProxyAddresses"] = "172.30.83.3,172.30.83.2"
        }).Build();
        Assert.Equal(expected, NetworkedLoginAddressHealth.IsInvalid(System.Net.IPAddress.Parse(raw), configuration));
    }

    [Theory]
    [InlineData("10.42.3.9", true)]
    [InlineData("198.51.100.7", true)]
    [InlineData("203.0.113.15", false)]
    [InlineData("2001:db8:5::1", true)]
    [InlineData("2001:db8:6::1", false)]
    public void Login_address_diagnostic_treats_addresses_in_a_trusted_range_as_proxies(string raw, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:TrustedProxyAddresses"] = "10.42.0.0/16, 198.51.100.0/24, 2001:db8:5::/48"
        }).Build();
        Assert.Equal(expected, NetworkedLoginAddressHealth.IsInvalid(System.Net.IPAddress.Parse(raw), configuration));
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, ".agent-studio", "project.yml")))
                return directory.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }
}
