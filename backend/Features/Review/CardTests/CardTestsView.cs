namespace AgentStudio.Review;

/// <summary>
/// What a card tested (AGT-5863), <c>GET /api/tasks/{jobId}/tests</c>. Every sum
/// in <see cref="Totals"/> is the sum of the rows in this response.
/// </summary>
public sealed record CardTestsView(
    string Delivery,
    string? HeadSha,
    CardTestTotals Totals,
    IReadOnlyList<CardTestFile> Files,
    IReadOnlyList<CardTestRound> Rounds,
    CardDevelopCheck Develop,
    CardTestCoverage Coverage);

/// <summary>Values of <see cref="CardTestsView.Delivery"/>.</summary>
public static class CardTestDeliveryStates
{
    public const string Ready = "ready";
    /// <summary>The card has no commit yet.</summary>
    public const string None = "none";
    /// <summary>The card names commits that the repository does not have.</summary>
    public const string Unavailable = "unavailable";
}

public sealed record CardTestTotals(int NewTests, int FilesWithNewTests, int Tests, int TestFiles,
    int CoveredLines, int Lines);

/// <summary>Values of <see cref="CardTestFile.State"/>.</summary>
public static class CardTestFileStates
{
    public const string Ready = "ready";
    public const string Deleted = "deleted";
    /// <summary>The file exceeds the stored size, so its tests are unknown.</summary>
    public const string TooLarge = "too-large";
    /// <summary>The tests are known, but the stored patch is incomplete, so the new ones are not.</summary>
    public const string ChangesTooLarge = "changes-too-large";
}

/// <param name="NewTests">Null when the number is unknown (<see cref="State"/>).</param>
public sealed record CardTestFile(string Path, string Kind, string State, int? NewTests, IReadOnlyList<CardTest> Tests);

public sealed record CardTest(string Name, int Line, bool IsNew);

/// <summary>Values of <see cref="CardTestRound.Result"/> and <see cref="CardDevelopCheck.Result"/>.</summary>
public static class CardCheckResults
{
    public const string Passed = "passed";
    public const string RedElsewhere = "red-elsewhere";
    public const string TestFailed = "test-failed";
    public const string CouldNotRun = "could-not-run";
}

/// <summary>Values of <see cref="CardFailedCheck.Repeat"/>.</summary>
public static class CardRepeatResults
{
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string NotRepeated = "not-repeated";
    public const string Unknown = "unknown";
}

/// <param name="Name">The failed test, or the command when it named no test.</param>
/// <param name="Repeat">A <see cref="CardRepeatResults"/> value.</param>
public sealed record CardFailedCheck(string Name, string Command, string Repeat);

/// <param name="Result">A <see cref="CardCheckResults"/> value; null when the stored report does not say.</param>
/// <param name="Passed">Passed commands; null when the full report of this round is no longer stored.</param>
public sealed record CardTestRound(int Number, string AttemptId, string? Result, int? Passed, int? Failed,
    string? Machine, double? DurationSeconds, DateTimeOffset FinishedAt, IReadOnlyList<CardFailedCheck> FailedChecks);

/// <summary>Values of <see cref="CardDevelopCheck.State"/>.</summary>
public static class CardDevelopStates
{
    public const string NotIntegrated = "not-integrated";
    /// <summary>No finished check has measured a tip with this change yet.</summary>
    public const string Waiting = "waiting";
    public const string Checked = "checked";
}

/// <summary>The check after the merge: the first finished one whose commit contains the change.</summary>
/// <param name="RepairCard">The card that carried this change to the branch, when a repair card did.</param>
public sealed record CardDevelopCheck(string State, string Branch, string? RepairCard, string? Result = null,
    int? Passed = null, int? Failed = null, string? Machine = null, double? DurationSeconds = null,
    DateTimeOffset? FinishedAt = null, string? TipSha = null)
{
    public IReadOnlyList<CardFailedCheck> FailedChecks { get; init; } = [];
}

/// <param name="Measured">False when the project has no coverage measurement at all.</param>
/// <param name="OlderThanChange">True when the measured commit does not contain this change.</param>
public sealed record CardTestCoverage(bool Measured, string? Commit, DateTimeOffset? MeasuredAt, bool OlderThanChange,
    IReadOnlyList<CardFileCoverage> Files);

public sealed record CardFileCoverage(string Path, int CoveredLines, int Lines, int CoveredBranches, int Branches);
