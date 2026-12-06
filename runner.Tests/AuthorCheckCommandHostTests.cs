using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class AuthorCheckCommandHostTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(false, true, "build", null)]
    [InlineData(false, true, "frontend-lint", null)]
    [InlineData(false, true, "test", 15)]
    [InlineData(false, false, "test", 15)]
    [InlineData(false, true, "test", 121)]
    [InlineData(true, true, "frontend-lint", 15)]
    [InlineData(true, true, "test", 15)]
    [InlineData(true, false, "test", 15)]
    public async Task Socket_accepts_both_client_formats_and_checks_the_approved_plan(
        bool negotiated, bool approved, string name, int? timeoutSeconds)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var root = Directory.CreateTempSubdirectory("check-wire-");
        try
        {
            await AuthorCheckGitTests.Git(root.FullName, "init", "--template=");
            await AuthorCheckGitTests.Git(root.FullName, "-c", "user.name=Test",
                "-c", "user.email=test@example.invalid", "commit", "--allow-empty", "-m", "Base");
            var revision = (await AuthorCheckGitTests.Git(root.FullName, "rev-parse", "HEAD")).Trim();
            var parent = new AuthorCheckParent("run", "runner", "instance", "lease", 1);
            var profile = new AuthorCheckProfile("repo", revision, "Example.sln", "example", 120, 2, 128, approved ? "plan" : null)
            {
                CommandCapability = PortableScriptCapabilities.NamedAuthorCheck,
            };
            using var fixture = new Server(profile);
            using var client = new TaskServerClient(
                new HttpClient(fixture) { BaseAddress = new Uri("http://task-server") },
                parent.RunnerId, usesDurableTaskServer: true);
            await using var host = new AuthorCheckCommandHost(client, parent, root.FullName, deadline.Token);
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(host.SocketPath), deadline.Token);
            using var stream = new NetworkStream(socket);
            using var reader = new StreamReader(stream);
            var id = Guid.NewGuid();
            var digest = new string('a', 64);
            var additions = Array.Empty<string>();
            var testClass = name == "test" ? new AuthorCheckTestClass("Example.Tests.SampleTests") : null;
            if (negotiated)
            {
                await SendAsync(stream, new { capabilities = true }, deadline.Token);
                using var probe = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!);
                Assert.Equal(PortableScriptCapabilities.NamedAuthorCheck, probe.RootElement.GetProperty("capability").GetString());
                Assert.Null(fixture.Submission);
                await SendAsync(stream, new { requestId = id, name, additions, testClass,
                    timeoutSeconds, helperSha256 = digest }, deadline.Token);
            }
            else
            {
                await SendAsync(stream, new { requestId = id, name, additions, reconnect = false,
                    testClass, timeoutSeconds }, deadline.Token);
            }
            using var result = JsonDocument.Parse(await reader.ReadToEndAsync(deadline.Token));
            if (!approved || timeoutSeconds > profile.TimeoutSeconds)
            {
                Assert.Contains(approved ? "approved plan limit" : "approved project definition",
                    result.RootElement.GetProperty("error").GetString());
                Assert.Null(fixture.Submission);
                return;
            }
            Assert.True(result.RootElement.TryGetProperty("receipt", out _), result.RootElement.GetRawText());
            var submission = Assert.IsType<AuthorCheckSubmission>(fixture.Submission);
            Assert.Equal(parent, submission.Parent);
            Assert.Equal(id, submission.RequestId);
            Assert.Equal(name, submission.Name);
            Assert.Equal(AuthorCheckProtocol.PlanDigest("plan", name), submission.Selection!.PlanDigest);
            Assert.Equal(AuthorCheckProtocol.ProfileDigest(profile), submission.Selection.ProfileDigest);
            Assert.Equal(testClass, submission.Selection.TestClass);
            Assert.Equal(timeoutSeconds, submission.Selection.TimeoutSeconds);
            Assert.Equal(new AuthorCheckCommandEvidence(RunnerReleaseIdentity.CurrentBinary, negotiated ? digest : null),
                submission.CommandEvidence);
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task SendAsync(Stream stream, object request, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(request, Json);
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, payload.Length);
        await stream.WriteAsync(length, ct);
        await stream.WriteAsync(payload, ct);
    }

    private sealed class Server(AuthorCheckProfile profile) : HttpMessageHandler
    {
        public AuthorCheckSubmission? Submission { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/profile", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(profile) };
            Assert.EndsWith("/submit", request.RequestUri.AbsolutePath);
            var submission = JsonSerializer.Deserialize<AuthorCheckSubmission>(
                Convert.FromBase64String(Assert.Single(request.Headers.GetValues("X-Author-Check"))), Json)!;
            Assert.Equal(submission.Snapshot.Bytes, (await request.Content!.ReadAsByteArrayAsync(ct)).Length);
            Submission = submission;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(
                new AuthorCheckReceipt("check", "passed", submission.Snapshot.Tree,
                    submission.Selection!.PlanDigest, submission.Snapshot.Bytes)) };
        }
    }
}
