namespace AgentStudio.TaskServer.Contracts;

/// <summary>Why the tests of the causing card did not find a confirmed fault. Exactly one is stored per incident.</summary>
public static class PostMergeMissedFaultReasons
{
    /// <summary>A rule test (trait <c>Category=Guard</c> or folder <c>Architecture</c>) that the review did not select.</summary>
    public const string NotSelectedRuleTest = "not-selected-rule-test";
    /// <summary>Any other test that the review did not select.</summary>
    public const string NotSelected = "not-selected";
    /// <summary>The review ran the test and passed.</summary>
    public const string SelectedAndGreen = "selected-and-green";
    /// <summary>No card, no selection audit, no attribution, or evidence that does not decide the question.</summary>
    public const string Unknown = "unknown";

    public static readonly IReadOnlyList<string> All = [NotSelectedRuleTest, NotSelected, SelectedAndGreen, Unknown];
}

/// <summary>
/// AGT-5584: the stored reason of one regression incident. <see cref="AttributedMerge"/> and
/// <see cref="CardKey"/> are the attribution it was computed from; a different attribution on the
/// incident computes it again. <see cref="RunId"/> is the run that first showed the red test and
/// <see cref="ReviewId"/> the review whose selection audit was compared.
/// <see cref="HoursToRed"/> counts from the integration to that run and is null when the merge
/// time is not known.
/// </summary>
public sealed record PostMergeMissedFault(string Reason, string Test, string? CardKey, string? ReviewId,
    double? HoursToRed, string RunId, string? AttributedMerge, DateTimeOffset ComputedAtUtc);
