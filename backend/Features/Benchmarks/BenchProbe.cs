using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Projects;

namespace AgentStudio.Benchmarks;

internal sealed record BenchProbe(string Id, string? Path = null, int Status = 200, string? Contains = null, string[]? Phases = null,
    string? Script = null)
{
    internal static IReadOnlyList<BenchProbe> Validate(IReadOnlyDictionary<string, string> files)
    {
        List<BenchProbe> probes = [];
        try
        {
            // Every manifest-listed declarative check suite contributes its probes.
            foreach (var file in files.Where(pair => pair.Key.StartsWith("checks/", StringComparison.Ordinal)
                && pair.Key.EndsWith(".json", StringComparison.Ordinal)).OrderBy(pair => pair.Key, StringComparer.Ordinal))
                probes.AddRange(JsonSerializer.Deserialize<BenchProbe[]>(file.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                    ?? throw Invalid());
        }
        catch (JsonException) { throw Invalid(); }
        if (probes.Count is 0 or > 100 || probes.Any(probe => probe is null
            || string.IsNullOrWhiteSpace(probe.Id) || probe.Id.Length > 100 || probe.Id is "security-scan" or "load-test"
                or "backup-restore" or "deployment-ownership" or "screenshot-1400" or "screenshot-390" or "runtime-health"
            || (probe.Script is null
                ? probe.Path is null || !Regex.IsMatch(probe.Path, @"\A/(?!/)[A-Za-z0-9._~/?&=%+:-]{0,500}\z")
                : probe.Path is not null || !probe.Script.StartsWith("checks/", StringComparison.Ordinal)
                    || !probe.Script.EndsWith(".mjs", StringComparison.Ordinal)
                    || probe.Contains is not null || probe.Status != 200
                    || !files.TryGetValue(probe.Script, out var source) || string.IsNullOrWhiteSpace(source)
                    || System.Text.Encoding.UTF8.GetByteCount(source) > 24 * 1024)
            || probe.Status is < 100 or > 599 || probe.Contains?.Length > 4096
            || probe.Phases?.Any(phase => phase is not ("P1" or "P2" or "P3" or "P4" or "P5")) == true)
            || probes.Select(probe => probe.Id).Distinct(StringComparer.Ordinal).Count() != probes.Count
            || BenchPhasePolicy.Create().Any(phase => !probes.Any(probe => probe.Phases is null || probe.Phases.Contains(phase.Id))))
            throw Invalid();
        return probes;
    }

    internal static async Task<IReadOnlyList<BenchCheck>> RunAsync(IHealthCheckProbe runner, string hostname,
        IReadOnlyList<BenchProbe> probes, CancellationToken ct)
    {
        if (!RunTargetHostingDeclaration.Domain().IsMatch(hostname)) throw new InvalidOperationException("Invalid benchmark hostname.");
        var checks = new List<BenchCheck>();
        foreach (var probe in probes)
        {
            if (probe.Path is null || probe.Script is not null) throw new InvalidOperationException("Expected an HTTP benchmark probe.");
            var sample = await runner.ProbeAsync(new(probe.Id, "http", "https://" + hostname + probe.Path, null, null,
                probe.Status, probe.Contains, 60, 10, 1, 1), ct);
            checks.Add(new(probe.Id, sample.Ok, $"HTTP {sample.Status?.ToString() ?? "unavailable"}, expected {probe.Status}; "
                + (sample.Ok ? "passed" : sample.Error ?? "failed")));
        }
        return checks;
    }

    private static SecurityOperationException Invalid() =>
        new(400, "invalid-kit-probes", "The kit needs valid, unique checks for every phase.");
}
