using AgentStudio.Gates;

namespace AgentStudio.Deploy;

internal interface IReleaseCheckGate
{
    Task<string> RunAsync(string kind, string hostname, LoadTestLimits limits, CancellationToken ct);
}

/// <summary>Executes only platform-owned scripts on the configured remote gate host.</summary>
internal sealed class ReleaseCheckGate(IConfiguration configuration, RemoteGateTransport transport,
    GateSlotUsageTracker slots) : IReleaseCheckGate
{
    public const string LoadImage = "grafana/k6@sha256:70af91f86cd8e142e0544a4edaf79835a80033f71974b92edd5ac36fd4442a7b";
    public const string ScanImage = "zaproxy/zap-stable@sha256:9624669db72f54d86c4b46a7064518bd9bf79d8c61a4c31befa9923489f328af";
    private const string ResultPrefix = "STUDIO_RELEASE_CHECK ";
    private const int MaxResultLength = 256 * 1024;

    internal static string Image(string kind) => kind == ReleaseCheckPolicy.LoadTest ? LoadImage : ScanImage;

    public async Task<string> RunAsync(string kind, string hostname, LoadTestLimits limits, CancellationToken ct)
    {
        var options = RemoteGateOptions.Read(configuration);
        var id = "studio-release-check-" + Guid.NewGuid().ToString("N");
        using var dispatch = slots.TryBeginDispatch(id) ?? throw new IOException("Gate host is drained.");
        string? result = null;
        var root = RemoteGateTransport.Quote(options.Root);
        var lockPath = RemoteGateTransport.Quote(options.Root + "/release-check.lock");
        var command = $"mkdir -p {root} && flock -n {lockPath} sh -c {RemoteGateTransport.Quote(Command(kind, hostname, limits, id))}";
        await transport.Ssh(options, Path.GetTempPath(), command, TimeSpan.FromMinutes(8), ct,
            line =>
            {
                if (!line.StartsWith(ResultPrefix, StringComparison.Ordinal)) return;
                if (line.Length > MaxResultLength || result is not null)
                    throw new InvalidDataException("Invalid release check output.");
                result = line[ResultPrefix.Length..];
            });
        return result ?? throw new InvalidDataException("Release check returned no measurement.");
    }

    internal static string Command(string kind, string hostname, LoadTestLimits limits, string id)
    {
        var load = kind == ReleaseCheckPolicy.LoadTest;
        var script = load ? LoadScript : ScanScript;
        var target = RemoteGateTransport.Quote(hostname);
        var args = load
            ? FormattableString.Invariant($"-e TARGET={target} -e VUS={limits.VirtualUsers} -e RATE={limits.RequestsPerSecond} -e DURATION={limits.DurationSeconds} {LoadImage} run --quiet -")
            : $"--entrypoint python3 {ScanImage} - {target}";
        // The host-side timeout survives loss of the SSH client. The container has no host mounts or credentials.
        return $"trap 'docker rm -f {id} >/dev/null 2>&1 || true' EXIT; "
            + $"printf %s {RemoteGateTransport.Quote(script)} | timeout -k 5s 420s docker run --rm -i --name {id} "
            + "--cpus 2 --memory 2g --pids-limit 256 --cap-drop ALL --security-opt no-new-privileges " + args;
    }

    private const string LoadScript = """
        import http from 'k6/http';
        const vus = Number(__ENV.VUS), rate = Number(__ENV.RATE), duration = Number(__ENV.DURATION);
        export const options = {
            scenarios: { bounded: { executor: 'constant-arrival-rate', rate, timeUnit: '1s',
                duration: `${duration}s`, preAllocatedVUs: vus, maxVUs: vus, gracefulStop: '0s' } },
            rps: rate, maxRedirects: 0, discardResponseBodies: true,
        };
        export default function () {
            http.get(`https://${__ENV.TARGET}/`, { redirects: 0, timeout: '5s' });
        }
        export function handleSummary(data) {
            const m = data.metrics;
            return { stdout: 'STUDIO_RELEASE_CHECK ' + JSON.stringify({
                p95: m.http_req_duration.values['p(95)'], errorRate: m.http_req_failed.values.rate,
                requests: m.http_reqs.values.count, droppedIterations: m.dropped_iterations?.values.count ?? 0
            }) + '\n' };
        }
        """;

    // ZAP only observes a single ordinary HTTPS request. No spider, active scan, redirects or browser execution.
    private const string ScanScript = """
        import json, subprocess, sys, time, urllib.parse, urllib.request
        target = 'https://' + sys.argv[1] + '/'
        zap = subprocess.Popen(['/zap/zap.sh', '-daemon', '-host', '127.0.0.1', '-port', '8090',
            '-config', 'api.disablekey=true', '-config', 'autoupdate.checkOnStart=false',
            '-config', 'connection.timeoutInSecs=15'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        def api(path, **params):
            url = 'http://127.0.0.1:8090/JSON/' + path + '/?' + urllib.parse.urlencode(params)
            with urllib.request.urlopen(url, timeout=30) as response:
                result = json.load(response)
            if 'code' in result:
                raise RuntimeError('ZAP API request failed')
            return result
        try:
            for attempt in range(60):
                try:
                    api('core/view/version')
                    break
                except OSError:
                    if zap.poll() is not None or attempt == 59:
                        raise
                    time.sleep(1)
            api('core/action/accessUrl', url=target, followRedirects='false')
            messages = api('core/view/messages', baseurl=target)['messages']
            if not messages or not any(m.get('responseHeader', '').startswith('HTTP/') for m in messages):
                raise RuntimeError('No HTTP response observed')
            for attempt in range(120):
                if int(api('pscan/view/recordsToScan')['recordsToScan']) == 0:
                    break
                if attempt == 119:
                    raise RuntimeError('Passive scan did not finish')
                time.sleep(1)
            alerts = api('alert/view/alerts', baseurl=target)['alerts']
            print('STUDIO_RELEASE_CHECK ' + json.dumps({'alerts': [
                {'name': a['name'], 'risk': a['risk']} for a in alerts]}), flush=True)
        finally:
            zap.terminate()
        """;
}
