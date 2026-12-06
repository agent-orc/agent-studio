using System.Net;
using System.Net.Http.Json;
using AgentStudio.TaskServer.Contracts;
using static AgentStudio.TaskServer.Contracts.RunnerEnrollmentRequestProtocol;
using System.Text;
using AgentRunner;
using Xunit;

namespace AgentRunner.Tests;

public sealed class RunnerEnrollmentCommandTests
{
    [Fact]
    public async Task Enrollment_saves_enrolled_identity_and_secret_with_private_permissions()
    {
        var directory = Path.Combine(Path.GetTempPath(), "runner-enrollment-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var http = new HttpClient(new FakeEnrollmentHandler()) { BaseAddress = new Uri("https://studio.example") };
            using var output = new StringWriter();
            using var error = new StringWriter();
            var result = await RunnerEnrollmentCommand.RunAsync(
                "https://studio.example", "one-time-code", output, error,
                CancellationToken.None, http, directory);
            Assert.Equal(0, result);
            Assert.Equal("", error.ToString());
            Assert.Contains("RUNNER_ID=runner_enrolled", File.ReadAllText(Path.Combine(directory, "installation.env")));
            Assert.Contains("RUNNER_NAME=\"agent-runner-01\"", File.ReadAllText(Path.Combine(directory, "installation.env")));
            Assert.Equal("generated-secret", File.ReadAllText(Path.Combine(directory, "runner.token")).Trim());
            Assert.DoesNotContain("generated-secret", output.ToString());
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(Path.Combine(directory, "runner.token")));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(Path.Combine(directory, "installation.env")));
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Enrollment_refuses_cleartext_without_sending_the_code()
    {
        using var handler = new FakeEnrollmentHandler();
        using var http = new HttpClient(handler);
        var result = await RunnerEnrollmentCommand.RunAsync(
            "http://studio.example", "one-time-code", TextWriter.Null, TextWriter.Null,
            CancellationToken.None, http, Path.GetTempPath());
        Assert.Equal(2, result);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Enrollment_names_the_server_refusal_code()
    {
        var directory = Path.Combine(Path.GetTempPath(), "runner-enrollment-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var http = new HttpClient(new RefusalHandler());
            using var error = new StringWriter();
            var result = await RunnerEnrollmentCommand.RunAsync(
                "https://studio.example", "one-time-code", TextWriter.Null, error,
                CancellationToken.None, http, directory);
            Assert.Equal(4, result);
            Assert.Contains("HTTP 401, invalid-enrollment", error.ToString());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(Rejected, "The Owner rejected")]
    [InlineData(Expired, "request expired")]
    public async Task Request_enrollment_explains_terminal_status_without_writing_files(string status, string message)
    {
        var directory = Path.Combine(Path.GetTempPath(), "runner-enrollment-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var handler = new RequestHandler(status);
            using var http = new HttpClient(handler);
            using var output = new StringWriter();
            using var error = new StringWriter();
            var result = await RunnerEnrollmentCommand.RequestAsync("https://studio.example", "spare-host", HostRoles.Review,
                ["PROJ-001"], output, error, CancellationToken.None, http, directory, TimeSpan.Zero);
            Assert.Equal(4, result);
            Assert.Contains("Host enrollment request code: FA12-34BE", output.ToString());
            Assert.Contains(message, error.ToString());
            Assert.Empty(Directory.EnumerateFiles(directory));
            Assert.Equal(2, handler.Calls);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private sealed class RequestHandler(string status) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            if (request.RequestUri!.AbsolutePath == StartPath)
            {
                var opened = await request.Content!.ReadFromJsonAsync<StartRunnerEnrollmentRequest>(ct);
                Assert.Equal("spare-host", opened!.Name);
                Assert.Equal(HostRoles.Review, opened.Purpose);
                Assert.Equal(["PROJ-001"], opened.Projects);
                Assert.Matches("^[0-9A-F]{64}$", opened.ProofHash);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(
                    new StartedRunnerEnrollmentRequest("request", "FA12-34BE", DateTime.UnixEpoch.AddMinutes(15))) };
            }
            Assert.Equal(StatusPath, request.RequestUri.AbsolutePath);
            Assert.Equal("{\"id\":\"request\"}", await request.Content!.ReadAsStringAsync(ct));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new RunnerEnrollmentRequestStatus(status)) };
        }
    }

    private sealed class RefusalHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"error\":\"invalid-enrollment\"}", Encoding.UTF8, "application/json"),
            });
    }

    private sealed class FakeEnrollmentHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://studio.example/api/auth/runner-enroll", request.RequestUri!.ToString());
            Assert.Contains("one-time-code", await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"runnerId\":\"runner_enrolled\",\"runnerName\":\"agent-runner-01\",\"secret\":\"generated-secret\"}",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
