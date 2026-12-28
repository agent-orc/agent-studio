using System.Text.RegularExpressions;
using AgentStudio.TeamMembers;
using AgentStudio.Tests.Architecture;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>Every reason a team member run can store has a sentence for the owner (AGT-5409).</summary>
public sealed partial class TeamMemberRunReasonsTests
{
    // Files that write a run reason themselves, or return one to TeamMemberOccurrence for its receipt.
    private static readonly string[] Sources =
    [
        "backend/Features/TeamMembers/TeamMemberSchedulingService.cs",
        "backend/Features/TeamMembers/TeamMemberSchedulingService.RunRequests.cs",
        "backend/Features/TeamMembers/TeamMemberSchedulingService.ClaimSkips.cs",
        "backend/Features/TeamMembers/TeamMemberOccurrence.cs",
        "backend/Features/TeamMembers/TeamMemberGoals.cs",
        "backend/Features/TeamMembers/TeamMemberCardPlanning.cs",
        "backend/Features/TeamMembers/Hiring/HiringShadow.cs",
        "backend/Features/TeamMembers/DesignWalk/DesignWalkSession.cs",
        "backend/Features/TeamMembers/QuotaSteward/QuotaStewardRounds.cs",
        "runner/TeamMemberLeaseRunner.cs",
    ];

    /// <summary>Matches that no receipt stores: log event kinds, a source kind and reasons why a member plans no cards.</summary>
    private static readonly string[] NoReason =
        ["run-end", "usage-settled", "platform-rule", "team-planning-setting-invalid", "team-planning-off", "bench-run-stopped"];

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_stored_reason_has_a_sentence()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var reasons = Sources.SelectMany(file => WrittenReason().Matches(File.ReadAllText(Path.Combine(root, file))))
            .Select(match => match.Groups[1].Value).Except(NoReason).ToHashSet(StringComparer.Ordinal);

        Assert.Superset(new HashSet<string>
        {
            "grant-not-live", "model-route-wait", "runner-lease-unclaimed", "team-member-allowance-exhausted",
            "team-member-ground-cap-exceeded", "item-count-exceeded",
            "grounds-persist-failed", "workspace-quota-warning", "team-member-lease-expired", "distribution-plan-invalid",
            "card-plan-limit", "goal-draft-invalid", "team-member-call-failed", "no-current-unresolved-cases",
            "session-instructions-too-long",
        }, reasons);
        Assert.Empty(reasons.Where(reason => !TeamMemberRunReasons.Describes(reason)));
    }

    /// <summary>These codes reach the receipt through a constant, so the source scan above does not see them.</summary>
    [Fact]
    public void Every_reason_stored_through_a_constant_has_a_sentence()
    {
        var ending = typeof(TeamMemberClaimSkip)
            .GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
            .Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!)
            .Where(TeamMemberClaimSkip.EndsSession).ToArray();

        Assert.Contains("goal-lead-changed", ending);
        Assert.All(ending, reason => Assert.True(TeamMemberRunReasons.Describes(reason), reason));
        Assert.Equal("The answer had the wrong format.", TeamMemberRunReasons.Text(TeamMemberAnswerFormat.Refused));
    }

    [Fact]
    public void A_reason_without_an_entry_never_shows_its_code()
    {
        Assert.Equal("The session waits. The reason has no description yet.", TeamMemberRunReasons.Text("some-new-code"));
        Assert.Equal("The session waits. The reason has no description yet.", TeamMemberRunReasons.Text(null));
        Assert.Equal("Cards in Ready go first.", TeamMemberRunReasons.Text("ready-card-waiting"));
        Assert.Equal("The answer proposed an improvement without a valid target.", TeamMemberRunReasons.Text("proposal-improvement-invalid"));
    }

    // A code directly after a construct that returns, assigns or stores a reason.
    [GeneratedRegex("""(?:\breturn\s(?:\(false,\s*)?|\bFail\(|\bReason\s*=\s*|\bconst string reason\s*=\s*|\bError\s*=\s*|[Ff]ailure\s*\?\?=\s*|\?\?\s*|InvalidDataException\(|DeclineFleet\(receipt, now,\s*|claimed\.ClaimToken!, false,\s*|\?\s|:\s|lease\.Model,\s*)"([a-z]+(?:-[a-z]+)+)["]""")]
    private static partial Regex WrittenReason();
}
