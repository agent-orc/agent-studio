using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Projects;

namespace AgentStudio.Benchmarks;

internal sealed record BenchProbe(string Id, string? Path = null, int Status = 200, string? Contains = null, string[]? Phases = null,
    string? Script = null, string? Target = null, string? File = null)
{
    private const int MaxFileBytes = 256 * 1024;

    internal bool IsStage => Target == "stage";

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
            || !probe.ValidKind(files)
            || probe.Status is < 100 or > 599 || probe.Contains?.Length > 4096
            || probe.Phases?.Any(phase => phase is not ("P1" or "P2" or "P3" or "P4" or "P5")) == true)
            || probes.Select(probe => probe.Id).Distinct(StringComparer.Ordinal).Count() != probes.Count
            || BenchPhasePolicy.Create().Any(phase => !probes.Any(probe => probe.Phases is null || probe.Phases.Contains(phase.Id))))
            throw Invalid();
        return probes;
    }

    private bool ValidKind(IReadOnlyDictionary<string, string> files)
    {
        if (File is not null)
            return Path is null && Script is null && Target is null && Status == 200
                && !Regex.IsMatch(File, @"\A[A-Za-z]:")
                && File.Split('/').All(part => part.Length > 0 && part is not ("." or "..")
                    && !part.Any(c => char.IsControl(c) || c == '\\'));
        if (Target is not (null or "version" or "stage")) return false;
        if (Script is null)
            return Path is not null && Regex.IsMatch(Path, @"\A/(?!/)[A-Za-z0-9._~/?&=%+:-]{0,500}\z");
        return Path is null && Script.StartsWith("checks/", StringComparison.Ordinal)
            && Script.EndsWith(".mjs", StringComparison.Ordinal) && Contains is null && Status == 200
            && files.TryGetValue(Script, out var source) && !string.IsNullOrWhiteSpace(source)
            && Encoding.UTF8.GetByteCount(source) <= 24 * 1024;
    }

    internal static IReadOnlyList<BenchProbe> ForPhase(VerifiedBenchKit kit, string phase, bool stage) => Validate(kit.Files)
        .Where(probe => probe.IsStage == stage && (probe.Phases is null || probe.Phases.Contains(phase))).ToArray();

    internal BenchCheck CheckFile(GitService git, string repository, string commit)
    {
        // The extra bytes cover the cat-file batch header and terminator.
        var read = git.ReadFileBytesAtRevision(repository, commit, [File!], MaxFileBytes + 128);
        if (read.Failure is not null || read.Files.GetValueOrDefault(File!) is not { } encoded)
            return new(Id, false, $"{File} is missing or could not be read at the reviewed commit (256 KiB limit).");
        var bytes = Convert.FromBase64String(encoded);
        if (bytes.Length > MaxFileBytes)
            return new(Id, false, $"{File} exceeds 256 KiB at the reviewed commit.");
        if (bytes.Length == 0)
            return new(Id, false, $"{File} is empty at the reviewed commit.");
        if (Contains is not null && !Encoding.UTF8.GetString(bytes).Contains(Contains, StringComparison.Ordinal))
            return new(Id, false, $"{File} does not contain the required text at the reviewed commit.");
        return new(Id, true, $"{File} passed at the reviewed commit.");
    }

    internal static async Task<IReadOnlyList<BenchCheck>> RunAsync(IHealthCheckProbe runner, string hostname,
        IReadOnlyList<BenchProbe> probes, CancellationToken ct)
    {
        if (!RunTargetHostingDeclaration.Domain().IsMatch(hostname)) throw new InvalidOperationException("Invalid benchmark hostname.");
        var checks = new List<BenchCheck>();
        foreach (var probe in probes)
        {
            if (probe.Path is null || probe.Script is not null || probe.File is not null) throw new InvalidOperationException("Expected an HTTP benchmark probe.");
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
