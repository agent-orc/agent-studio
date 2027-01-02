using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.CodeQualityMetrics;
using AgentStudio.Projects;
using AgentStudio.Review;

namespace AgentStudio.Tasks;

/// <summary>Takes the figures of Overview out of the reads behind the tabs. Pure: no files, Git or clock.</summary>
internal static class CardFiguresPolicy
{
    private static readonly HashSet<string> InterfaceExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".ts", ".tsx", ".js", ".jsx", ".html", ".css", ".scss", ".sass", ".less", ".vue", ".svelte" };
    private static readonly HashSet<string> ServerExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".cs", ".fs", ".vb", ".java", ".kt", ".go", ".rs", ".py", ".rb", ".php", ".sql" };

    /// <summary>The change as Git tells it. <see cref="Files"/> is null when the card changed nothing.</summary>
    internal sealed record ReadChange(TaskChangeFiles? Files);

    /// <param name="change">Null while Git facts are missing. A sum over the known ones would be too small.</param>
    /// <param name="tests">Null while Git facts are missing, for the same reason.</param>
    /// <param name="cost">Null for a session that may not read the usage of a card.</param>
    internal static CardFiguresResponse Figures(ReadChange? change, CardTestsView? tests, CardDeliveryResponse delivery,
        CardCostFigure? cost, CardPhaseTimes? times)
        => WithRevision(new("", Code(change?.Files), tests is null ? null : Tests(tests), tests is null ? null : Coverage(tests),
            Delivery(delivery), cost, Time(times)));

    internal static string KindOf(string path)
    {
        if (TestDeclarations.KindOf(path) is not null || RepositoryFiles.IsTestFile(path)) return CardFileKinds.Tests;
        if (path.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)) return CardFileKinds.Other;
        var extension = Path.GetExtension(path);
        return InterfaceExtensions.Contains(extension) ? CardFileKinds.Interface
            : ServerExtensions.Contains(extension) ? CardFileKinds.Server : CardFileKinds.Other;
    }

    internal static CardCodeFigure? Code(TaskChangeFiles? change)
        => change is not { Files.Count: > 0 } ? null
            : new(change.Files.Count, change.Added, change.Removed, CardFileKinds.All
                .Select(kind => new CardFilesOfKind(kind, change.Files.Count(file => KindOf(file.Path) == kind)))
                .Where(item => item.Files > 0).ToArray());

    internal static CardTestsFigure Tests(CardTestsView view)
        => new(view.Delivery, view.Delivery == CardTestDeliveryStates.Ready ? view.Totals.NewTests : null, view.Totals.Tests,
            view.Files.Where(file => file.NewTests > 0).GroupBy(file => file.Kind, StringComparer.Ordinal)
                .Select(group => new CardTestsOfKind(group.Key, group.Sum(file => file.NewTests ?? 0))).ToArray(),
            view.Develop.State == CardDevelopStates.Checked ? new(view.Develop.Result, view.Develop.Branch, null)
                : view.Rounds.LastOrDefault() is { } round ? new(round.Result, null, round.Number) : null);

    internal static CardCoverageFigure Coverage(CardTestsView view)
        => new(view.Coverage.Measured, view.Totals.CoveredLines, view.Totals.Lines, view.Coverage.Files.Count,
            view.Coverage.Files.GroupBy(file => KindOf(file.Path), StringComparer.Ordinal)
                .Select(group => new CardCoverageOfKind(group.Key, group.Sum(file => file.CoveredLines), group.Sum(file => file.Lines)))
                .ToArray());

    internal static CardDeliveryFigure Delivery(CardDeliveryResponse delivery)
    {
        var (state, since) = delivery.Deploys is { Live: true } deploys
            ? (CardDeliveryFigureStates.Live, deploys.Items.FirstOrDefault(item => item.Id == deploys.LiveId)?.LiveSince)
            : delivery.Merge is { } merge ? (CardDeliveryFigureStates.Merged, merge.At)
            : delivery.DeliveredAt is { } at ? (CardDeliveryFigureStates.Delivered, at)
            : (CardDeliveryFigureStates.None, (DateTimeOffset?)null);
        return new(state, delivery.IntegrationBranch, since, delivery.Document, delivery.Deploys is not null,
            delivery.IntegrationStatus == IntegrationStatuses.NotApplicable, delivery.Lanes.Sum(lane => lane.Stops.Count));
    }

    internal static CardTimeFigure? Time(CardPhaseTimes? times)
        => times is null ? null : new(times.Seconds, times.Open, times.Totals);

    /// <summary>One revision over all figures. The seconds of an open card would change it with every read.</summary>
    internal static CardFiguresResponse WithRevision(CardFiguresResponse view)
    {
        static double Minutes(double seconds) => Math.Floor(seconds / 60);
        var stable = view with
        {
            Revision = "",
            Time = view.Time is not { Open: true } time ? view.Time : time with
            {
                Seconds = Minutes(time.Seconds),
                Totals = time.Totals.Select(total => total with { Seconds = Minutes(total.Seconds) }).ToArray(),
            },
        };
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(stable, JsonSerializerOptions.Web));
        return view with { Revision = Convert.ToHexStringLower(hash)[..16] };
    }
}
