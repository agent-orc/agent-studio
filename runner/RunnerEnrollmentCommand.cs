using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunner.WorkContainers;
using AgentStudio.TaskServer.Contracts;
using static AgentStudio.TaskServer.Contracts.RunnerEnrollmentRequestProtocol;

namespace AgentRunner;

internal static class RunnerEnrollmentCommand
{
    internal static Task<int> RunAsync(
        string installationUrl, string code, TextWriter output, TextWriter error, CancellationToken ct,
        HttpClient? client = null, string? configDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            error.WriteLine("Enrollment requires a one-time code.");
            return Task.FromResult(2);
        }

        return EnrollAsync(installationUrl, (http, uri, token) =>
            ExchangeAsync<EnrolledIdentity>(http, uri, "/api/auth/runner-enroll", new { code }, token),
            output, error, ct, client, configDirectory);
    }

    internal static Task<int> RequestAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        if (args is not [var url, "--name", var name, "--purpose", var purpose, .. var options]
            || !HostRoles.All.Contains(purpose, StringComparer.Ordinal)
            || options.Length % 2 != 0
            || options.Chunk(2).Any(pair => pair[0] != "--project" || string.IsNullOrWhiteSpace(pair[1])))
        {
            error.WriteLine("Usage: agent-host --request-enrollment <installation-url> --name <name> --purpose coding|review|deploy [--project <id>]...");
            return Task.FromResult(2);
        }

        return RequestAsync(url, name, purpose, options.Chunk(2).Select(pair => pair[1]).ToArray(), output, error, ct);
    }

    internal static Task<int> RequestAsync(string url, string name, string purpose, IReadOnlyList<string> projects,
        TextWriter output, TextWriter error, CancellationToken ct, HttpClient? client = null, string? configDirectory = null,
        TimeSpan? pollInterval = null)
        => EnrollAsync(url, (http, uri, token) => WaitForApprovalAsync(http, uri, name, purpose, projects,
            output, pollInterval ?? TimeSpan.FromSeconds(3), token), output, error, ct, client, configDirectory);

    private static async Task<EnrolledIdentity> WaitForApprovalAsync(HttpClient http, Uri uri, string name, string purpose,
        IReadOnlyList<string> projects, TextWriter output, TimeSpan interval, CancellationToken ct)
    {
        var proof = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var verifier = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(proof)));
        var os = RuntimeInformation.OSDescription.Trim();
        var started = await ExchangeAsync<StartedRunnerEnrollmentRequest>(http, uri, StartPath,
            new StartRunnerEnrollmentRequest(name, purpose, Environment.ProcessorCount, HostMemory.Read().TotalBytes,
                os.Length <= 160 ? os : os[..160], projects, verifier), ct);
        output.WriteLine($"Host enrollment request code: {started.ComparisonCode}");
        output.WriteLine($"Waiting for Owner approval in Studio Access. Request expires at {started.ExpiresAt:u}.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Lifetime + TimeSpan.FromSeconds(15));
        try
        {
            while (true)
            {
                await Task.Delay(interval, deadline.Token);
                RunnerEnrollmentRequestStatus current;
                try
                {
                    current = await ExchangeAsync<RunnerEnrollmentRequestStatus>(http, uri, StatusPath,
                        new ReadRunnerEnrollmentRequest(started.Id), deadline.Token);
                }
                catch (HttpRequestException) when (!deadline.IsCancellationRequested)
                {
                    // Reading status is safe to retry across a brief interruption or restart.
                    continue;
                }
                catch (EnrollmentRefusal refusal) when (refusal.HttpStatus is >= 500 and <= 599)
                {
                    continue;
                }
                switch (current.Status)
                {
                    case Pending:
                        continue;
                    case Approved:
                        return await ExchangeAsync<EnrolledIdentity>(http, uri, RedeemPath,
                            new RedeemRunnerEnrollmentRequest(started.Id, proof), deadline.Token);
                    case Rejected:
                    case Expired:
                    case Used:
                        throw new EnrollmentRefusal(409, "enrollment-request-" + current.Status);
                    default:
                        throw new InvalidDataException("Unknown host enrollment status.");
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new EnrollmentRefusal(409, "enrollment-request-expired");
        }
    }

    private static async Task<T> ExchangeAsync<T>(HttpClient http, Uri uri, string path, object request, CancellationToken ct)
    {
        // The default handler validates HTTPS against the host system trust store.
        using var response = await http.PostAsJsonAsync(new Uri(uri, path), request, ct);
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct)
                ?? throw new InvalidDataException("Enrollment returned an empty response.");

        string? refusalCode = null;
        try
        {
            using var refusal = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (refusal.RootElement.ValueKind == JsonValueKind.Object
                && (refusal.RootElement.TryGetProperty("error", out var property)
                    || refusal.RootElement.TryGetProperty("code", out property))
                && property.ValueKind == JsonValueKind.String)
                refusalCode = property.GetString();
        }
        catch (JsonException) { /* A proxy may return a plain-text refusal. */ }
        throw new EnrollmentRefusal((int)response.StatusCode, refusalCode);
    }

    private static async Task<int> EnrollAsync(string installationUrl,
        Func<HttpClient, Uri, CancellationToken, Task<EnrolledIdentity>> exchange, TextWriter output, TextWriter error,
        CancellationToken ct, HttpClient? client, string? configDirectory)
    {
        if (!Uri.TryCreate(installationUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            error.WriteLine("Enrollment requires an HTTPS installation URL.");
            return 2;
        }
        var directory = configDirectory
            ?? Environment.GetEnvironmentVariable("RUNNER_ENROLLMENT_CONFIG_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "agent-host");
        if (!Path.IsPathFullyQualified(directory))
        {
            error.WriteLine("RUNNER_ENROLLMENT_CONFIG_DIR must be an absolute path.");
            return 2;
        }
        var certificatePath = Environment.GetEnvironmentVariable("RUNNER_HOST_CERTIFICATE_FILE")?.Trim();
        if (!string.IsNullOrEmpty(certificatePath) && !Path.IsPathFullyQualified(certificatePath))
        {
            error.WriteLine("RUNNER_HOST_CERTIFICATE_FILE must be an absolute path.");
            return 2;
        }
        var credentialPath = Path.Combine(directory, "runner.token");
        var environmentPath = Path.Combine(directory, "installation.env");
        if (File.Exists(credentialPath) || File.Exists(environmentPath))
        {
            error.WriteLine("Enrollment files already exist. Move them aside before enrolling this host again.");
            return 2;
        }

        using var ownedClient = client is null ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(15)
        } : null;
        try
        {
            Directory.CreateDirectory(directory);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var certificateSetting = string.IsNullOrEmpty(certificatePath) ? ""
                : $"RUNNER_HOST_CERTIFICATE_FILE={EscapeEnvironmentValue(certificatePath)}\n";
            var enrolled = await exchange(client ?? ownedClient!, uri, ct);
            if (string.IsNullOrWhiteSpace(enrolled.RunnerId)
                || !enrolled.RunnerId.StartsWith("runner_", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(enrolled.RunnerName)
                || string.IsNullOrWhiteSpace(enrolled.Secret))
                throw new InvalidDataException("Enrollment returned an invalid runner identity.");

            var displayName = EscapeEnvironmentValue(enrolled.RunnerName);
            await WritePrivateAsync(credentialPath, enrolled.Secret + Environment.NewLine, ct);
            try
            {
                await WritePrivateAsync(environmentPath,
                    $"RUNNER_SERVER_URL={uri.GetLeftPart(UriPartial.Path).TrimEnd('/')}\n"
                    + $"RUNNER_ID={enrolled.RunnerId}\n"
                    + $"RUNNER_NAME={displayName}\n"
                    + $"RUNNER_AUTH_TOKEN_FILE={credentialPath}\n"
                    + certificateSetting, ct);
            }
            catch
            {
                File.Delete(credentialPath);
                throw;
            }
            output.WriteLine($"Enrolled {enrolled.RunnerName} as {enrolled.RunnerId}.");
            output.WriteLine($"Load {environmentPath} in the host service environment. TLS uses the system trust store.");
            return 0;
        }
        catch (EnrollmentRefusal refusal)
        {
            error.WriteLine(refusal.Code switch
            {
                "enrollment-request-expired" => "The host enrollment request expired. Start a new request.",
                "enrollment-request-rejected" => "The Owner rejected this host enrollment request.",
                "enrollment-request-used" => "This host enrollment request has already been used. Start a new request.",
                _ => $"Enrollment was refused (HTTP {refusal.HttpStatus}"
                     + (string.IsNullOrWhiteSpace(refusal.Code) ? "" : $", {refusal.Code}") + ").",
            });
            return 4;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error.WriteLine("Host enrollment cancelled.");
            return 4;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException
                                            or JsonException or InvalidDataException or OperationCanceledException)
        {
            error.WriteLine($"Enrollment failed: {exception.GetType().Name}. Verify HTTPS trust and the host file permissions.");
            return 4;
        }
    }

    private static async Task WritePrivateAsync(string path, string content, CancellationToken ct)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(temporary, options))
            await using (var writer = new StreamWriter(file))
                await writer.WriteAsync(content.AsMemory(), ct);
            File.Move(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string EscapeEnvironmentValue(string value)
    {
        if (value.Contains('\n') || value.Contains('\r') || value.Contains('"') || value.Contains('\\'))
            throw new InvalidDataException("Runner display name cannot be written to the environment file.");
        return $"\"{value}\"";
    }

    private sealed record EnrolledIdentity(string RunnerId, string RunnerName, string Secret);
    private sealed class EnrollmentRefusal(int status, string? code) : Exception
    {
        internal int HttpStatus { get; } = status;
        internal string? Code { get; } = code;
    }
}
