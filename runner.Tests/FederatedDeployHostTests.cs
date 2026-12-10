using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

public sealed class FederatedDeployHostTests
{
    [Theory]
    [InlineData("aws", false, "health-ok")]
    [InlineData("google-cloud", false, "health-ok")]
    [InlineData("azure", false, "health-ok")]
    [InlineData("kubernetes", false, "health-ok")]
    [InlineData("aws", true, "federation-token-refused")]
    [InlineData("google-cloud", true, "federation-token-refused")]
    [InlineData("azure", true, "federation-token-refused")]
    [InlineData("kubernetes", true, "federation-token-refused")]
    public Task Deploy_exchanges_identity_and_reports_only_typed_evidence(string kind, bool refused, string evidence)
        => RunDeploy(kind, refused, approved: true, evidence);

    [Fact]
    public Task Schema_two_container_release_uses_federation_and_reports_its_step()
        => RunDeploy("kubernetes", refused: false, approved: true, "health-ok", schemaTwo: true);

    [Fact]
    public Task Production_refusal_does_not_contact_the_target()
        => RunDeploy("kubernetes", refused: false, approved: false, "production-approval-required");

    private static async Task RunDeploy(string kind, bool refused, bool approved, string evidence, bool schemaTwo = false)
    {
        using var root = new FixtureDirectory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero));
        var hostToken = Guid.NewGuid().ToString("N");
        var subjectToken = Guid.NewGuid().ToString("N");
        var accessToken = Guid.NewGuid().ToString("N");
        var intermediateToken = Guid.NewGuid().ToString("N");
        var leaseToken = Guid.NewGuid().ToString("N");
        var hostFile = Path.Combine(root.Path, "host");
        await File.WriteAllTextAsync(hostFile, hostToken);
        var digest = new string('a', 64);
        var artifact = "registry.test/fixture/image@sha256:" + digest;
        var role = "arn:aws:iam::" + new string('1', 12) + ":role/deployer";
        var tenant = Guid.NewGuid().ToString();
        var app = Guid.NewGuid().ToString();
        var audience = "fixture-audience";
        var cloudProject = "example-" + Guid.NewGuid().ToString("N")[..12];
        var resource = "//iam.googleapis.com/projects/" + new string('1', 8)
            + "/locations/global/workloadIdentityPools/fixture/providers/studio";
        var target = new
        {
            id = "target", kind, audience, roleArn = role, region = "us-test-1",
            clusterName = "fixture", clusterUrl = "https://cluster.test", @namespace = "apps",
            deployment = "example", container = "web", tenantId = tenant, clientId = app,
            scope = "fixture/.default", providerResource = resource, cloudProject,
            cloudService = "example-service", cloudServiceAccount = $"deployer@{cloudProject}.iam.gserviceaccount.com"
        };
        var job = new
        {
            id = "job", project = "fixture", environmentId = "prod", hostId = "host", artifact,
            template = schemaTwo ? "ssh-v2" : "container", destination = "8181", status = "claimed", leaseToken,
            secretRefs = Array.Empty<string>(), containerPort = 8080, credentialMode = "federated",
            sshSteps = schemaTwo ? new[] { new { step = "container" } } : [],
            federationTarget = target
        };

        string? report = null;
        var issued = false;
        using var studio = new HttpClient(new Endpoint(async request =>
        {
            Assert.True(new AuthenticationHeaderValue("Bearer", hostToken).Equals(request.Headers.Authorization));
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/deploy/jobs/claim":
                    using (var claim = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()))
                        Assert.Equal("federated-deploy-v1", claim.RootElement.GetProperty("federatedDeployCapability").GetString());
                    return Json(job);
                case "/api/deploy/jobs/fixture/job/artifact":
                    return Json(new
                    {
                        project = "fixture", commit = "commit", artifact, digest, gateRunId = "gate",
                        template = "container", builderIdentity = "builder", location = "external"
                    });
                case "/api/runner/workload-identity/token":
                    issued = true;
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()))
                    {
                        var issuance = body.RootElement;
                        Assert.Equal("target", issuance.GetProperty("target").GetString());
                        Assert.Equal(audience, issuance.GetProperty("audience").GetString());
                        var workload = issuance.GetProperty("workload");
                        Assert.Equal("deploy-job", workload.GetProperty("kind").GetString());
                        Assert.Equal("fixture", workload.GetProperty("project").GetString());
                        Assert.Equal("job", workload.GetProperty("jobId").GetString());
                        Assert.True(workload.GetProperty("leaseToken").GetString() == leaseToken);
                    }
                    return approved
                        ? Json(new { token = subjectToken, expiresAt = clock.GetUtcNow().AddMinutes(10) })
                        : Json(new { error = "production-approval-required" }, HttpStatusCode.Forbidden);
                case "/api/deploy/jobs/fixture/job/report":
                    report = await request.Content!.ReadAsStringAsync();
                    return Json(new { });
                default:
                    throw new InvalidOperationException("Unexpected Studio request.");
            }
        })) { BaseAddress = new Uri("https://studio.test/") };

        var targetCalls = new List<string>();
        using var remote = new HttpClient(new Endpoint(async request =>
        {
            Assert.True(issued);
            var path = request.RequestUri!.AbsolutePath;
            targetCalls.Add(request.Method + " " + path);
            var content = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
            if (request.Method == HttpMethod.Post && (path is "/" or "/v1/token" || path.EndsWith("/token")))
            {
                Assert.True(content.Contains(subjectToken, StringComparison.Ordinal));
                Assert.Null(request.Headers.Authorization);
                if (kind == "aws")
                {
                    Assert.Contains("Action=AssumeRoleWithWebIdentity", content);
                    Assert.Contains("RoleArn=" + Uri.EscapeDataString(role), content);
                    Assert.Contains("DurationSeconds=3600", content);
                    if (refused) return new(HttpStatusCode.Forbidden)
                    {
                        Content = new StringContent(new XElement("Error", new XElement("Message", subjectToken)).ToString())
                    };
                    return new(HttpStatusCode.OK)
                    {
                        Content = new StringContent(new XElement("AssumeRoleWithWebIdentityResponse",
                            new XElement("AssumeRoleWithWebIdentityResult", new XElement("Credentials",
                                new XElement("AccessKeyId", accessToken), new XElement("SecretAccessKey", intermediateToken),
                                new XElement("SessionToken", Guid.NewGuid().ToString("N")),
                                new XElement("Expiration", clock.GetUtcNow().AddHours(1).ToString("O"))))).ToString())
                    };
                }
                Assert.Contains(kind == "google-cloud"
                    ? "audience=" + Uri.EscapeDataString(resource) : "client_id=" + app, content);
                if (refused) return Json(new { error = "invalid_grant", error_description = subjectToken },
                    HttpStatusCode.Forbidden);
                return Json(new { access_token = kind == "google-cloud" ? intermediateToken : accessToken, expires_in = 3600 });
            }
            if (path.EndsWith(":generateAccessToken"))
            {
                Assert.True(request.Headers.Authorization?.Parameter == intermediateToken);
                return Json(new { accessToken, expireTime = clock.GetUtcNow().AddHours(1) });
            }
            if (kind == "aws")
            {
                Assert.StartsWith("k8s-aws-v1.", request.Headers.Authorization?.Parameter);
                var encoded = request.Headers.Authorization!.Parameter!["k8s-aws-v1.".Length..]
                    .Replace('-', '+').Replace('_', '/');
                var signed = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded.PadRight(
                    (encoded.Length + 3) / 4 * 4, '=')));
                Assert.True(signed.Contains(accessToken) && signed.Contains("x-k8s-aws-id"));
            }
            else Assert.True(request.Headers.Authorization?.Parameter == (kind == "kubernetes" ? subjectToken : accessToken));
            if (refused) return Json(new { message = subjectToken }, HttpStatusCode.Unauthorized);
            if (request.Method == HttpMethod.Get)
            {
                var containers = new[] { new { name = "web", image = "previous" } };
                return kind == "google-cloud"
                    ? Json(new { etag = "fixture-version", template = new { containers } })
                    : Json(new { spec = new { template = new { spec = new { containers } } } });
            }
            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Contains(artifact, content);
            return Json(new { done = true });
        }));

        var legacyCommands = 0;
        var result = await DeployHostCommand.RunAsync(
            ["https://studio.test/", "host", hostFile, root.Path, root.Path], CancellationToken.None,
            transport: studio, clock: clock, runCommand: (_, _, _) =>
            {
                legacyCommands++;
                return Task.CompletedTask;
            }, targetTransport: remote);
        Assert.True(issued);
        Assert.Equal(0, legacyCommands);
        Assert.Equal(refused || !approved ? 1 : 0, result);
        Assert.NotNull(report);
        using var reportJson = JsonDocument.Parse(report);
        Assert.Equal(evidence, reportJson.RootElement.GetProperty("evidence").GetString());
        if (schemaTwo)
        {
            var step = Assert.Single(reportJson.RootElement.GetProperty("steps").EnumerateArray());
            Assert.Equal("deploy[0]:container", step.GetProperty("name").GetString());
            Assert.True(step.GetProperty("succeeded").GetBoolean());
        }
        Assert.False(report.Contains(subjectToken) || report.Contains(accessToken) || report.Contains(intermediateToken));
        Assert.Equal(approved ? refused ? 1 : kind switch { "google-cloud" => 4, "kubernetes" => 2, _ => 3 } : 0,
            targetCalls.Count);
        Assert.Single(Directory.EnumerateFileSystemEntries(root.Path));
    }

    private static HttpResponseMessage Json(object payload, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = JsonContent.Create(payload) };

    private sealed class FixtureDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("federation-test-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class Endpoint(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }
}
