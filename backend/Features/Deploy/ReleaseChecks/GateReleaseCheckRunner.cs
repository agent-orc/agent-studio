using System.Text.Json;
using AgentStudio.Gates;

namespace AgentStudio.Deploy;

internal interface IReleaseCheckRunner
{
    Task<string> LoadAsync(string hostname, LoadTestLimits limits, CancellationToken ct);
    Task<string> ScanAsync(string hostname, CancellationToken ct);
    Task<SiblingProbeEvidence> ProbeAsync(string hostname, string studioHost, string domain, CancellationToken ct);
}

internal sealed class GateReleaseCheckRunner : IReleaseCheckRunner
{
    private readonly IConfiguration configuration;
    private readonly Func<string, IReadOnlyList<string>, string, TimeSpan, CancellationToken, Action<string>?, Task<int>> _runProcess;

    public GateReleaseCheckRunner(IConfiguration configuration)
        : this(configuration, RemoteGateProcess.RunForExitCodeAsync) { }

    internal GateReleaseCheckRunner(IConfiguration configuration,
        Func<string, IReadOnlyList<string>, string, TimeSpan, CancellationToken, Action<string>?, Task<int>> runProcess)
    {
        this.configuration = configuration;
        _runProcess = runProcess;
    }

    internal const string LoadImage = "grafana/k6@sha256:c787d14a57c77391fe7ba129b6b0dc7e443ff4fbf0f20846e998200b6f9fd722";
    internal const string ScanImage = "ghcr.io/zaproxy/zaproxy@sha256:5ca82326d46caeb263d64ace43af453219ba1c86375017d079b315680e24e2d7";
    internal const string BrowserImage = "mcr.microsoft.com/playwright@sha256:8fb7af3bb488c51364d6554876a8eddf377736608327dbdf4177b4901faf7bc9";
    private readonly SemaphoreSlim _remoteGate = new(1, 1);
    private const int MaxEvidenceCharacters = 512 * 1024;
    private static string Quote(string value) => RemoteGateTransport.Quote(value);

    public Task<string> LoadAsync(string hostname, LoadTestLimits limits, CancellationToken ct)
    {
        var script = $$"""
            import http from 'k6/http';
            export const options = {
              scenarios: { bounded: { executor: 'constant-arrival-rate', rate: {{limits.RequestsPerSecond}},
                timeUnit: '1s', duration: '{{limits.DurationSeconds}}s', preAllocatedVUs: {{limits.VirtualUsers}},
                maxVUs: {{limits.VirtualUsers}}, gracefulStop: '0s' } },
              maxRedirects: 0, discardResponseBodies: true
            };
            export default function () { http.get('https://{{hostname}}/', { redirects: 0, timeout: '10s' }); }
            export function handleSummary(data) {
              const metrics = data.metrics;
              return { '/work/result.json': JSON.stringify({
                p95Milliseconds: metrics.http_req_duration?.values['p(95)'],
                errorRate: metrics.http_req_failed?.values.rate,
                requests: metrics.http_reqs?.values.count,
                droppedIterations: metrics.dropped_iterations?.values.count || 0
              }) };
            }
            """;
        return ExecuteAsync(script, "load.js", $"{LoadImage} run --quiet --no-usage-report /work/load.js", 300, ct);
    }

    public Task<string> ScanAsync(string hostname, CancellationToken ct)
    {
        // ZAP baseline uses the traditional spider and passive rules. Disable form processing and never enable active scan.
        var command = $"{ScanImage} zap-baseline.py -t {Quote("https://" + hostname + "/")} -m 1 -T 3 "
            + "-J result.json -I -z '-config spider.postform=false -config spider.processform=false'";
        return ExecuteAsync(null, null, command, 360, ct, scanner: true);
    }

    public async Task<SiblingProbeEvidence> ProbeAsync(string hostname, string studioHost, string domain, CancellationToken ct)
    {
        var credentialPath = configuration["ReleaseChecks:ProbeCredentialsFile"] ?? "/etc/agentstudio/release-check-probe.json";
        if (!credentialPath.StartsWith('/') || credentialPath.Contains(':') || credentialPath.Contains(',') || credentialPath.Contains('\n'))
            throw new InvalidOperationException("Invalid gate probe credential file path.");
        var command = $"--mount {Quote("type=bind,source=" + credentialPath + ",target=/probe-credentials.json,readonly")} "
            + $"{BrowserImage} bash -c {Quote("npm install --prefix /tmp/probe --no-audit --no-fund --ignore-scripts playwright@1.57.0 >/dev/null && node /work/probe.cjs " + hostname + " " + studioHost + " " + domain)}";
        var json = await ExecuteAsync(SiblingBrowserScript.Source, "probe.cjs", command, 180, ct);
        using var report = JsonDocument.Parse(json);
        return new(report.RootElement.GetProperty("cookiesRejected").GetBoolean(),
            report.RootElement.GetProperty("mutationRejected").GetBoolean(),
            report.RootElement.GetProperty("sessionPreserved").GetBoolean());
    }

    internal async Task<string> BenchmarkBrowserAsync(string script, int maxCharacters, CancellationToken ct)
    {
        var command = $"{BrowserImage} bash -c {Quote("npm install --prefix /tmp/probe --no-audit --no-fund --ignore-scripts playwright@1.57.0 >/dev/null && node /work/bench.cjs")}";
        return await ExecuteAsync(script, "bench.cjs", command, 180, ct, maxCharacters: maxCharacters);
    }

    private async Task ProbeToolsAsync(string host, CancellationToken ct)
    {
        int exit;
        try
        {
            exit = await _runProcess("ssh", RemoteGateTransport.SshArguments(host,
                "command -v flock >/dev/null 2>&1 && command -v timeout >/dev/null 2>&1 && command -v docker >/dev/null 2>&1 || exit 70"),
                Path.GetTempPath(), TimeSpan.FromSeconds(20), ct, null);
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            throw new ReleaseCheckHostException(ReleaseCheckHostException.Unreachable);
        }
        if (exit == 70) throw new ReleaseCheckHostException(ReleaseCheckHostException.ToolMissing);
        if (exit != 0) throw new ReleaseCheckHostException(ReleaseCheckHostException.Unreachable);
    }

    private async Task<string> ExecuteAsync(string? script, string? file, string command, int timeoutSeconds,
        CancellationToken ct, bool scanner = false, int maxCharacters = MaxEvidenceCharacters)
    {
        var host = (configuration["ReleaseChecks:SshHost"] ?? configuration["RemoteGate:SshHost"])?.Trim();
        if (!RemoteGateOptions.IsApprovedHost(host))
            throw new ReleaseCheckHostException(ReleaseCheckHostException.Unreachable);

        await ProbeToolsAsync(host!, ct);
        await _remoteGate.WaitAsync(ct);
        try
        {
            var name = "studio-release-check-" + Guid.NewGuid().ToString("N");
            var writeScript = script is null ? "" : $"printf '%s' {Quote(script)} > \"$work/{file}\"\n";
            var mount = scanner ? "-v \"$work:/zap/wrk:rw\"" : "-v \"$work:/work:rw\"";
            var acceptedExit = scanner ? "[ \"$code\" -le 2 ] || exit 1" : "[ \"$code\" -eq 0 ] || exit 1";
            var shell = $$"""
                set -eu
                exec 9>/tmp/agentstudio-release-check.lock
                flock -n 9
                timeout --signal=KILL 20s docker info >/dev/null 2>&1 || exit 71
                work=$(mktemp -d)
                cleanup() { docker rm -f {{name}} >/dev/null 2>&1 || true; rm -rf "$work"; }
                trap cleanup EXIT
                trap 'exit 1' HUP INT TERM
                {{writeScript}}
                code=0
                # The private mount belongs to the SSH user. Container root needs DAC_OVERRIDE for its files.
                timeout --kill-after=10s {{timeoutSeconds}}s docker run --rm --name {{name}} --user 0:0 --cap-drop ALL --cap-add DAC_OVERRIDE \
                  --security-opt no-new-privileges --memory 2g --cpus 2 --pids-limit 512 {{mount}} {{command}} >&2 || code=$?
                {{acceptedExit}}
                test -s "$work/result.json"
                head -c {{maxCharacters + 1}} "$work/result.json"
                """;
            var output = new System.Text.StringBuilder();
            var exit = await _runProcess("ssh", RemoteGateTransport.SshArguments(host!, "bash -c " + Quote(shell)),
                Path.GetTempPath(), TimeSpan.FromSeconds(timeoutSeconds + 60), ct, line =>
                {
                    if (output.Length <= maxCharacters) output.AppendLine(line);
                });
            if (exit == 71) throw new ReleaseCheckHostException(ReleaseCheckHostException.DockerUnavailable);
            if (exit == 255) throw new ReleaseCheckHostException(ReleaseCheckHostException.Unreachable);
            if (exit != 0) throw new IOException("Release check could not complete.");
            if (output.Length > maxCharacters) throw new IOException("Release check evidence exceeds its budget.");
            return output.ToString();
        }
        finally { _remoteGate.Release(); }
    }
}

internal sealed class ReleaseCheckHostException(string message) : IOException(message)
{
    internal const string Unreachable = "The check host is not reachable.";
    internal const string DockerUnavailable = "The Docker service on the check host is not reachable.";
    internal const string ToolMissing = "A required tool (flock, timeout or Docker client) is missing on the check host.";

    internal static bool IsHostError(string? error) => error is Unreachable or DockerUnavailable or ToolMissing;
}
