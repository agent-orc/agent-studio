using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.CodeQualityMetrics;

var usage = """
    Usage: dotnet run -- --repo <dir> --commit <sha> [--base <sha> [--base-label <text>]] --out <file>
           [--previous-trend <file>] [--skip-trend-backfill]

      --repo <dir>             Repository root; files are read through git, never a checkout.
      --commit <sha-or-ref>    The commit to measure.
      --base <sha-or-ref>      The commit of the last successful production deploy, if any.
      --base-label <text>      The deploy's label (e.g. "Deploy 100"), carried through unchanged;
                                the tool has no deploy history of its own (item 3).
      --out <file>             Where to write the compact JSON result.
      --previous-trend <file>  The trend array of the previous measurement, if any, so this run
                                can carry it forward and backfill at most two missing buckets.
      --skip-trend-backfill    Skip backfilling older trend buckets, for the acceptance timing run
                                ("without the older states of the trend") or a quick local check.

    Exit code 0 on success, 2 for invalid arguments or a repository/commit that cannot be read.
    """;

string? repo = null, commit = null, baseCommit = null, baseLabel = null, outPath = null, previousTrendPath = null;
var skipTrendBackfill = false;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--skip-trend-backfill") { skipTrendBackfill = true; continue; }
    if (args[i] is not ("--repo" or "--commit" or "--base" or "--base-label" or "--out" or "--previous-trend")
        || i + 1 >= args.Length)
    {
        Console.Error.WriteLine($"Unknown or incomplete option: {args[i]}");
        Console.Error.WriteLine(usage);
        return 2;
    }
    var value = args[++i];
    switch (args[i - 1])
    {
        case "--repo": repo = value; break;
        case "--commit": commit = value; break;
        case "--base": baseCommit = value; break;
        case "--base-label": baseLabel = value; break;
        case "--out": outPath = value; break;
        case "--previous-trend": previousTrendPath = value; break;
    }
}
if (repo is null || commit is null || outPath is null)
{
    Console.Error.WriteLine(usage);
    return 2;
}

var jsonOptions = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
};

List<TrendPoint>? previousTrend = null;
if (previousTrendPath is not null && File.Exists(previousTrendPath))
{
    previousTrend = JsonSerializer.Deserialize<List<TrendPoint>>(File.ReadAllText(previousTrendPath), jsonOptions);
}

try
{
    var result = MeasurementRunner.Run(new MeasurementOptions(repo, commit, baseCommit, previousTrend,
        skipTrendBackfill, baseLabel));
    await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(result, jsonOptions));
    Console.WriteLine($"code-quality-metrics: wrote {outPath} ({result.Run.ElapsedMs} ms, " +
        $"{result.Files.Count} files, {result.Run.PeakMemoryBytes} bytes peak, {result.Run.Cores} cores, " +
        $"{result.Run.Processor})");
    return 0;
}
catch (Exception error) when (error is InvalidOperationException or IOException)
{
    Console.Error.WriteLine($"code-quality-metrics: {error.Message}");
    return 2;
}
