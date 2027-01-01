using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.CodeQualityMetrics;

namespace AgentRunner;

/// <summary>
/// AGT-5781 item 2: a hidden subcommand so <c>PostMergeRunCommand</c> can spawn this work as its
/// own <c>nice</c>d child process, never inside the Studio server. Thin argument parsing around
/// <see cref="MeasurementRunner.Run"/>; the library does the actual measuring.
/// </summary>
public static class CodeQualityMeasureCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error)
    {
        string? repo = null, commit = null, baseCommit = null, baseLabel = null, outPath = null, previousTrendPath = null;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is not ("--repo" or "--commit" or "--base" or "--base-label" or "--out" or "--previous-trend")
                || i + 1 >= args.Count)
            {
                error.WriteLine($"code-quality-measure: unknown or incomplete option: {args[i]}");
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
            error.WriteLine("code-quality-measure: --repo, --commit and --out are required");
            return 2;
        }

        List<TrendPoint>? previousTrend = null;
        if (previousTrendPath is not null && File.Exists(previousTrendPath))
            previousTrend = JsonSerializer.Deserialize<List<TrendPoint>>(
                await File.ReadAllTextAsync(previousTrendPath), Json);

        try
        {
            var result = MeasurementRunner.Run(new MeasurementOptions(repo, commit, baseCommit, previousTrend,
                BaseLabel: baseLabel));
            await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(result, Json));
            output.WriteLine($"code-quality-measure: wrote {outPath} ({result.Run.ElapsedMs} ms, {result.Files.Count} files)");
            return 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            error.WriteLine($"code-quality-measure: {ex.Message}");
            return 2;
        }
    }
}
