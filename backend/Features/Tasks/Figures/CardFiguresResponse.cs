namespace AgentStudio.Tasks;

/// <summary>
/// The six figures of Overview (AGT-5867), <c>GET /api/tasks/{jobId}/figures</c>. Each one is taken from
/// the read behind its tab, so both show the same value. Null means that no record holds the figure.
/// </summary>
/// <param name="Revision">Changes when a shown value changes. The running time of an open card counts in minutes.</param>
/// <param name="Cost">Null for a session that may not read the usage of a card.</param>
/// <param name="Time">Null while the card was never in Ready.</param>
public sealed record CardFiguresResponse(string Revision, CardCodeFigure? Code, CardTestsFigure? Tests,
    CardCoverageFigure? Coverage, CardDeliveryFigure Delivery, CardCostFigure? Cost, CardTimeFigure? Time);

/// <summary>Values of <see cref="CardFilesOfKind.Kind"/> and <see cref="CardCoverageOfKind.Kind"/>.</summary>
public static class CardFileKinds
{
    public const string Interface = "interface";
    public const string Server = "server";
    public const string Tests = "tests";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = [Interface, Server, Tests, Other];
}

/// <param name="Kinds">The files by kind; they add up to <see cref="Files"/>.</param>
public sealed record CardCodeFigure(int Files, int Added, int Removed, IReadOnlyList<CardFilesOfKind> Kinds);

public sealed record CardFilesOfKind(string Kind, int Files);

/// <param name="Delivery">A <see cref="AgentStudio.Review.CardTestDeliveryStates"/> value.</param>
/// <param name="NewTests">Null without a readable delivery.</param>
/// <param name="Tests">All tests in the changed test files, the number beside the tab.</param>
/// <param name="Check">The check after the merge, else the latest round; null when nothing was checked.</param>
public sealed record CardTestsFigure(string Delivery, int? NewTests, int Tests,
    IReadOnlyList<CardTestsOfKind> Kinds, CardCheckFigure? Check);

public sealed record CardTestsOfKind(string Kind, int NewTests);

/// <param name="Branch">The integration branch for the check after the merge; null for a round.</param>
/// <param name="Round">The number of the round; null for the check after the merge.</param>
public sealed record CardCheckFigure(string? Result, string? Branch, int? Round);

/// <param name="Measured">False when the project has no coverage measurement.</param>
public sealed record CardCoverageFigure(bool Measured, int CoveredLines, int Lines, int Files,
    IReadOnlyList<CardCoverageOfKind> Kinds);

public sealed record CardCoverageOfKind(string Kind, int CoveredLines, int Lines);

/// <summary>Values of <see cref="CardDeliveryFigure.State"/>.</summary>
public static class CardDeliveryFigureStates
{
    public const string None = "none";
    public const string Delivered = "delivered";
    public const string Merged = "merged";
    public const string Live = "live";
}

/// <param name="Since">When the card reached <see cref="State"/>; null when no record tells.</param>
/// <param name="Deploys">Whether the card goes live with a deploy. False for a document and a project without deploys.</param>
/// <param name="Stops">Stops at the merge, of this card and of the cards that repair it.</param>
public sealed record CardDeliveryFigure(string State, string Branch, DateTimeOffset? Since, bool Document, bool Deploys,
    bool NothingToMerge, int Stops);

/// <param name="CostUsd">Null when no usage is recorded.</param>
/// <param name="Complete">False when a record has a model without a price.</param>
/// <param name="Runs">The cost of each coding run, in start order.</param>
/// <param name="OtherUsd">Reviews and every other call. With <see cref="Runs"/> it adds up to <see cref="CostUsd"/>.</param>
public sealed record CardCostFigure(bool Started, decimal? CostUsd, bool Complete, IReadOnlyList<decimal> Runs, decimal OtherUsd);

/// <param name="Open">True while the card is not accepted and its time still runs.</param>
public sealed record CardTimeFigure(double Seconds, bool Open, IReadOnlyList<AgentStudio.Projects.CardPhaseTotal> Totals);
