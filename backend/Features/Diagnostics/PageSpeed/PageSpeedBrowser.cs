using System.Text.Json;
using AgentStudio.TeamMembers;

namespace AgentStudio.Diagnostics;

internal sealed record PageSpeedVisit(string Id, string Route, int Width);

internal sealed record PageSpeedSession(string Name, string Value);

internal sealed record PageSpeedPlan(string BaseUrl, IReadOnlyList<PageSpeedVisit> Pages, PageSpeedSession? Session);

/// <summary>Every finished run of one page. <see cref="Error"/> says why a run is missing.</summary>
internal sealed record PageSpeedCapture(string Id, IReadOnlyList<PageSpeedValues> Runs, string? Error);

internal interface IPageSpeedBrowser
{
    Task<IReadOnlyList<PageSpeedCapture>> RunAsync(PageSpeedPlan plan, CancellationToken ct);
}

/// <summary>
/// Runs <c>scripts/page-speed-capture.mjs</c> in the develop checkout of the Design walk. The
/// script opens the pages one after the other, twice each, and lets only GET requests through.
/// </summary>
internal sealed class CheckoutPageSpeedBrowser(IConfiguration configuration) : IPageSpeedBrowser
{
    internal const string Script = "scripts/page-speed-capture.mjs";
    /// <summary>A missing figure must not count as zero, which would be within every limit.</summary>
    private static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
    };
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(25);

    public async Task<IReadOnlyList<PageSpeedCapture>> RunAsync(PageSpeedPlan plan, CancellationToken ct)
    {
        var checkout = configuration["DesignWalk:DevelopCheckout"]!;
        if (!File.Exists(Path.Combine(checkout, Script)))
            throw new IOException($"The develop checkout has no {Script}. Update the checkout.");
        var output = Path.Combine(Path.GetTempPath(), "page-speed-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var exit = await DesignWalkCapture.RunInCheckoutAsync(checkout, "node", [Script], new Dictionary<string, string>
            {
                ["PAGE_SPEED_PLAN"] = JsonSerializer.Serialize(plan, JsonSerializerOptions.Web),
                ["PAGE_SPEED_OUTPUT"] = output,
            }, Limit, "The page speed measurement", ct);
            if (exit != 0 || !File.Exists(output))
                throw new IOException($"The browser could not run (exit {exit}). Check Node, the frontend packages and Playwright Chromium in the develop checkout.");
            return Parse(await File.ReadAllTextAsync(output, ct));
        }
        finally
        {
            File.Delete(output);
        }
    }

    internal static IReadOnlyList<PageSpeedCapture> Parse(string answer)
    {
        const string invalid = "The browser returned an answer that Studio cannot read. Update the develop checkout.";
        PageSpeedCapture?[]? captures;
        try { captures = JsonSerializer.Deserialize<PageSpeedCapture?[]>(answer, Strict); }
        catch (JsonException error) { throw new InvalidDataException(invalid, error); }
        // The serializer does not check the items of a list for null.
        if (captures is null || captures.Any(capture => capture is null
                || capture.Runs.Any(run => run is null || run.Largest.Any(item => item is null)))
            || captures.DistinctBy(capture => capture!.Id).Count() != captures.Length)
            throw new InvalidDataException(invalid);
        return captures!;
    }
}
