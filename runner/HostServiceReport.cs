using System.Globalization;
using System.Net.Http.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// <c>agent-host host-services-report</c> (AGT-5350): reads the state of the
/// systemd units and containers the Studio host is expected to run and hands
/// it to Studio, so the operations page can name what did not come back after
/// an unclean stop. Studio may still be starting when the boot timer fires, so
/// the command collects again and retries until the retry window ends.
/// </summary>
public static class HostServiceReportCommand
{
    public delegate Task<ProcessResult> CommandRunner(string fileName, IReadOnlyList<string> arguments, CancellationToken ct);

    public sealed record Settings(IReadOnlyList<string> Units, IReadOnlyList<string> Containers, string Host,
        TimeSpan RetryWindow, TimeSpan RetryDelay)
    {
        public static Settings Parse(IReadOnlyDictionary<string, string?> environment)
        {
            string? Env(string key) => environment.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
            static IReadOnlyList<string> List(string? value) => value is null ? []
                : value.Split([' ', ',', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var units = List(Env("HOST_SERVICES_UNITS"));
            var containers = List(Env("HOST_SERVICES_CONTAINERS"));
            if (units.Count + containers.Count == 0)
                throw new ArgumentException("Set HOST_SERVICES_UNITS or HOST_SERVICES_CONTAINERS to the services this host must run.");
            var minutes = Env("HOST_SERVICES_RETRY_MINUTES") is { } raw
                ? int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0
                    ? value : throw new ArgumentException("HOST_SERVICES_RETRY_MINUTES must be a whole number of minutes.")
                : 30;
            return new Settings(units, containers, Env("HOST_SERVICES_HOST") ?? Env("RUNNER_HOSTNAME") ?? Environment.MachineName,
                TimeSpan.FromMinutes(minutes), TimeSpan.FromSeconds(30));
        }
    }

    public static async Task<int> RunAsync(TextWriter error, CancellationToken ct)
    {
        Settings settings;
        RunnerOptions runner;
        try
        {
            var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value, StringComparer.Ordinal);
            settings = Settings.Parse(environment);
            runner = RunnerOptions.Parse([]).Options;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException
            or UnauthorizedAccessException)
        {
            await error.WriteLineAsync(exception.Message);
            return 2;
        }
        using var studio = new HttpClient(TaskServerClient.CreateServiceHandler(runner))
        {
            BaseAddress = new Uri(runner.ServerUrl), Timeout = TimeSpan.FromSeconds(30),
        };
        return await ReportAsync(settings, runner.RunnerId, studio,
            (file, arguments, token) => ProcessRunner.RunAsync(file, arguments, ct: token),
            TimeProvider.System, line => error.WriteLine(line), ct);
    }

    public static async Task<int> ReportAsync(Settings settings, string runnerId, HttpClient studio, CommandRunner run,
        TimeProvider clock, Action<string> log, CancellationToken ct)
    {
        var deadline = clock.GetUtcNow() + settings.RetryWindow;
        while (true)
        {
            var report = await CollectAsync(settings, run, clock, ct);
            try
            {
                using var response = await studio.PostAsJsonAsync(HostRecoveryRoutes.HostServices(runnerId), report, ct);
                if (response.IsSuccessStatusCode)
                {
                    var stopped = report.Services.Where(service => !service.Running).Select(service => service.Name).ToList();
                    log(stopped.Count == 0
                        ? $"host-services-report: all {report.Services.Count} services run"
                        : $"host-services-report: not running: {string.Join(", ", stopped)}");
                    return 0;
                }
                log($"host-services-report: Studio answered HTTP {(int)response.StatusCode}");
                if ((int)response.StatusCode is 400 or 403) return 1;
            }
            catch (Exception exception) when (exception is HttpRequestException
                or OperationCanceledException && !ct.IsCancellationRequested)
            {
                log($"host-services-report: Studio is not reachable yet ({exception.Message})");
            }
            if (clock.GetUtcNow() + settings.RetryDelay > deadline) return 1;
            await Task.Delay(settings.RetryDelay, clock, ct);
        }
    }

    public static async Task<HostServiceReport> CollectAsync(Settings settings, CommandRunner run, TimeProvider clock, CancellationToken ct)
    {
        var services = new List<HostServiceState>();
        foreach (var unit in settings.Units) services.Add(await UnitAsync(unit, run, ct));
        foreach (var container in settings.Containers) services.Add(await ContainerAsync(container, run, ct));
        var (bootId, bootedAt) = ReadBoot(clock);
        return new HostServiceReport(settings.Host, clock.GetUtcNow(), bootedAt, bootId, services);
    }

    internal static async Task<HostServiceState> UnitAsync(string unit, CommandRunner run, CancellationToken ct)
    {
        var result = await SafeRunAsync(run, "systemctl",
            ["show", unit, "--property=ActiveState", "--property=SubState", "--property=Result", "--property=ExecMainStatus"], ct);
        if (!result.Success)
            return new HostServiceState(HostServiceKinds.Unit, unit, "unknown", false, FirstLine(result.StdErr));
        var values = result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .GroupBy(parts => parts[0], StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First()[1], StringComparer.Ordinal);
        var active = values.GetValueOrDefault("ActiveState") ?? "unknown";
        var sub = values.GetValueOrDefault("SubState");
        var state = sub is { Length: > 0 } && sub != active ? $"{active} ({sub})" : active;
        string? detail = null;
        if (active != "active")
        {
            var reason = values.GetValueOrDefault("Result");
            var status = values.GetValueOrDefault("ExecMainStatus");
            detail = string.Join(", ", new[]
            {
                reason is { Length: > 0 } and not "success" ? $"result {reason}" : null,
                status is { Length: > 0 } and not "0" ? $"exit code {status}" : null,
            }.Where(part => part is not null));
            if (detail.Length == 0) detail = null;
        }
        return new HostServiceState(HostServiceKinds.Unit, unit, state, active == "active", detail);
    }

    internal static async Task<HostServiceState> ContainerAsync(string container, CommandRunner run, CancellationToken ct)
    {
        var result = await SafeRunAsync(run, "docker",
            ["inspect", "--format", "{{.State.Status}}|{{.State.ExitCode}}|{{if .State.Health}}{{.State.Health.Status}}{{end}}", container], ct);
        if (!result.Success)
            return new HostServiceState(HostServiceKinds.Container, container, "missing", false, FirstLine(result.StdErr));
        var parts = result.StdOut.Trim().Split('|');
        var status = parts.ElementAtOrDefault(0) is { Length: > 0 } value ? value : "unknown";
        var exitCode = parts.ElementAtOrDefault(1);
        var health = parts.ElementAtOrDefault(2) is { Length: > 0 } healthValue ? healthValue : null;
        var running = status == "running" && health != "unhealthy";
        var state = health is null ? status : $"{status} ({health})";
        var detail = !running && status != "running" && exitCode is { Length: > 0 } and not "0" ? $"exit code {exitCode}" : null;
        return new HostServiceState(HostServiceKinds.Container, container, state, running, detail);
    }

    /// <summary>A host without systemd or Docker reports the service as unknown instead of failing the report.</summary>
    private static async Task<ProcessResult> SafeRunAsync(CommandRunner run, string fileName, IReadOnlyList<string> arguments,
        CancellationToken ct)
    {
        try { return await run(fileName, arguments, ct); }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException)
        {
            return new ProcessResult(127, "", $"{fileName} could not be started: {exception.Message}");
        }
    }

    private static (string? BootId, DateTimeOffset? BootedAt) ReadBoot(TimeProvider clock)
    {
        string? bootId = null;
        DateTimeOffset? bootedAt = null;
        try { bootId = File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        try
        {
            var uptime = File.ReadAllText("/proc/uptime").Split(' ')[0];
            if (double.TryParse(uptime, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                bootedAt = clock.GetUtcNow() - TimeSpan.FromSeconds(seconds);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return (bootId, bootedAt);
    }

    private static string? FirstLine(string text)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
}
