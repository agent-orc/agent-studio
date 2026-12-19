using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4727 evaluation of the brief check with the real model. It calls the
/// Codex CLI and costs money, so it runs only on request:
/// <c>BRIEF_CHECK_LIVE=1 BRIEF_CHECK_LIVE_REPORT=/path/report.json</c> with a
/// class filter. Without <c>BRIEF_CHECK_LIVE=1</c> it returns at once.
/// The first sample brief carries three planted faults: two requirements that
/// contradict each other, a reference to a text the agent does not receive,
/// and a follow-up card named without a key. The second sample is clean.
/// </summary>
public sealed class BriefCheckLiveEvaluationTests
{
    internal const string FaultySummary =
        "Adds a CSV export of the cost table so operators can analyse costs in a spreadsheet. " +
        "Operators asked for it in the cost review of 2 December. " +
        "The export covers the visible table only. The Excel export follows later.";

    internal const string FaultyBrief = """
        ## Goal

        Operators can download the cost table as a CSV file.

        ## Why

        Operators asked for a spreadsheet export in the cost review of 2 December (AGT-4688).

        ## Do

        1. Add a `GET /api/projects/{projectName}/costs/export.csv` route in `backend/Features/Tokens/CostEndpoints.cs`.
        2. Use the column layout described in the cost concept AGT-4500.
        3. Generate the file synchronously in the request; do not add a background job or a queue.
        4. Add an "Export CSV" button to the cost table in `frontend/src/app/features/costs/cost-table.component.html`.

        ## Not in this card

        The Excel export follows in a later card.

        ## Acceptance

        - The export runs as a background job and the route answers 202 Accepted within 100 ms.
        - A backend test reads the CSV and checks the header row.
        - A Playwright spec clicks the button and receives a file.
        """;

    internal const string CleanSummary =
        "Adds a CSV export of the cost table so operators can analyse costs in a spreadsheet. " +
        "Operators asked for it in the cost review of 2 December (AGT-4688). " +
        "The export covers the rows the table shows with the active filter, and nothing else changes. " +
        "An Excel export is a card to be created after this one: \"Excel export of the cost table\".";

    internal const string CleanBrief = """
        ## Goal

        Operators can download the rows of the cost table, with the active filter, as a CSV file.

        ## Why

        Operators asked for a spreadsheet export in the cost review of 2 December (AGT-4688); today they copy rows by hand.

        ## Do

        1. Add the route `GET /api/projects/{projectName}/costs/export.csv` in `backend/Features/Tokens/CostEndpoints.cs`. It takes the same filter query parameters as `GET /api/projects/{projectName}/costs` and writes the rows synchronously in the response.
        2. Write these columns, in this order, with a header row: `date` (ISO 8601 day), `card` (card key), `model`, `inputTokens`, `outputTokens`, `costUsd` (decimal point, four decimals). Use RFC 4180 quoting.
        3. Add an "Export CSV" button to `frontend/src/app/features/costs/cost-table.component.html` that downloads the file for the current filter.

        ## Not in this card

        - An Excel export: card to be created, "Excel export of the cost table".
        - Changes to how costs are calculated.

        ## Acceptance

        - A backend test calls the route with a filter and checks the header row, the column order and one row.
        - A Playwright spec clicks the button and receives a file whose first line is the header row.
        - The route answers 200 with `text/csv`.
        """;

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Planted_faults_get_findings_and_the_clean_brief_passes()
    {
        if (Environment.GetEnvironmentVariable("BRIEF_CHECK_LIVE") != "1") return;

        var root = Directory.CreateTempSubdirectory("brief-check-live-").FullName;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = root,
            ["Security:Profile"] = "local",
            ["CodexCli:Path"] = Environment.GetEnvironmentVariable("BRIEF_CHECK_CODEX") ?? "codex",
        }).Build();
        var codex = new CodexOneShot(config, NullLogger<CodexOneShot>.Instance,
            new CliUsageParserRegistry([new CodexUsageParser()]), new CliModelRegistry());
        var runner = new BriefCheckRunner(new CliOneShotRegistry([codex]),
            new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config),
            NullLogger<BriefCheckRunner>.Instance, pricing: new TokenPricingService(new TokenEconomyPriceProvider()));

        var faulty = await runner.CheckAsync(new BriefCheckInput("evaluation", FaultySummary, FaultyBrief), CancellationToken.None);
        var clean = await runner.CheckAsync(new BriefCheckInput("evaluation", CleanSummary, CleanBrief), CancellationToken.None);

        if (Environment.GetEnvironmentVariable("BRIEF_CHECK_LIVE_REPORT") is { Length: > 0 } report)
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { faulty, clean },
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));

        Assert.Equal(BriefCheckStatuses.Findings, faulty.Status);
        var items = faulty.Findings.Select(finding => new string(finding.Item.Where(char.IsDigit).ToArray())).ToHashSet();
        Assert.Superset(new HashSet<string> { "3", "4", "5" }, items);
        Assert.Equal(BriefCheckStatuses.Pass, clean.Status);
    }
}
