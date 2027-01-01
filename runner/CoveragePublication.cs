using System.Net.Http.Json;
using System.Text.Json;
using System.Xml;
using AgentStudio.CodeQualityMetrics;

namespace AgentRunner;

internal sealed class CoveragePublication(HttpClient studio, string project, string checkout, TextWriter output)
{
    private readonly string _route = $"api/runner/code-quality/projects/{Uri.EscapeDataString(project)}/coverage";

    public async Task<CoverageUpload> PublishAsync(string commit, DateTimeOffset measuredAt,
        IReadOnlyList<CoverageRunStepRecord> steps, IReadOnlyDictionary<string, string[]> reports, CancellationToken ct)
    {
        var baseline = await studio.GetFromJsonAsync<CoverageBaseResponse>($"{_route}?tipCommit={commit}", ct)
            ?? throw new JsonException("Missing coverage base response.");
        var git = new GitReader(checkout);
        if (baseline.BaseCommit is { } sha)
        {
            if (sha.Length != 40 || !sha.All(Uri.IsHexDigit)) throw new JsonException("Invalid coverage base.");
            if (!git.CommitExists(sha))
                throw new InvalidOperationException($"Deploy {sha} is absent from the coverage checkout.");
        }
        var measurement = MeasurementRunner.Run(new(checkout, commit, baseline.BaseCommit, null, SkipTrendBackfill: true));
        var products = measurement.Files.Where(file => !file.IsTestFile).ToList();
        var coverage = new CoverageReports(products.Select(f => f.Path));
        var scheduled = new List<string>();
        var incomplete = new List<string>();
        foreach (var suite in steps.Where(s => s.Kind == CoverageRunPlanner.SuiteKind))
        {
            scheduled.Add(suite.Id);
            var valid = false;
            var failed = suite.ExitCode != 0;
            foreach (var report in reports[suite.Id])
            {
                try { valid |= coverage.Add(report); }
                catch (Exception ex) when (ex is IOException or XmlException or FormatException or OverflowException
                    or InvalidOperationException or IndexOutOfRangeException or ArgumentNullException or UnauthorizedAccessException)
                {
                    failed = true;
                    output.WriteLine($"coverage-run {suite.Id}: invalid report {Path.GetFileName(report)} ({ex.GetType().Name})");
                }
            }
            if (failed || !valid) incomplete.Add(suite.Id);
        }

        var diff = baseline.BaseCommit is null ? null : git.ChangedLines(baseline.BaseCommit, commit);
        var files = new List<CoverageFile>();
        foreach (var file in products)
        {
            var added = file.Status == FileStatus.New;
            var ranges = diff?.GetValueOrDefault(file.Path);
            bool Changed(int line) => added || ranges?.Any(range => line >= range.Start && line < range.End) == true;
            files.Add(new(file.Path, file.Part, file.Feature, file.Repairs, added,
                coverage.Counts(file.Path, diff is null ? null : Changed)));
        }
        var upload = new CoverageUpload(commit, measuredAt, baseline.BaseCommit, baseline.BaseLabel, incomplete, files, scheduled);
        using var response = await studio.PostAsJsonAsync(_route, upload, ct);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != System.Net.HttpStatusCode.NoContent)
            throw new HttpRequestException($"Unexpected coverage acknowledgement: {(int)response.StatusCode}.");
        return upload;
    }
}
