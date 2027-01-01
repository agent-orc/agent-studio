using AgentStudio.Gates;
using AgentStudio.Review;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ImpactedTestsPolicyTests
{
    [Fact]
    public void Missing_or_malformed_details_cannot_erase_a_recorded_decision()
    {
        var audit = new TestSelectionAudit
        {
            ImpactedTests = new()
            {
                TotalMatchedFiles = 3,
                Files =
                [
                    new() { Path = "A.cs", Order = 1, EstimatedSeconds = 710m },
                    new() { Path = "B.cs", Order = 2, EstimatedSeconds = 1m, Selected = false },
                    new() { Path = "C.cs", Order = 3, EstimatedSeconds = 10m },
                ],
            },
            Reasons =
            [
                "fast .NET review: selected A.cs (estimated 710.0 s)",
                "fast .NET review: selected B.cs (estimated 1.0 s)",
                "fast .NET review: deferred C.cs (estimated invalid s)",
            ],
        };

        var stored = Assert.IsType<ImpactedTestSelectionAudit>(ImpactedTestsPolicy.StoredAudit(audit));
        var selection = new ImpactedTestsPolicy.Selection(stored);

        Assert.Equal(["A.cs", "C.cs"], selection.Selected[10].Order(StringComparer.Ordinal));
        Assert.Equal(["B.cs", "C.cs"], selection.Selected[2].Order(StringComparer.Ordinal));
        Assert.Null(stored.Files[2].Selected);
    }

    [Fact]
    public void Unreadable_estimates_and_missing_limits_do_not_imply_a_budget()
    {
        var stored = ImpactedTestsPolicy.LegacyAudit(new TestSelectionAudit
        {
            Reasons =
            [
                "fast .NET review: selected Tests.cs (estimated 300.0 s)",
                "fast .NET review: deferred Other.cs (estimated 9999999999999999999999999999999999 s)",
            ],
        });

        Assert.NotNull(stored);
        Assert.Equal(0, stored.TimeLimitMinutes);
        Assert.True(Assert.Single(stored.Files).Selected);
    }

    [Fact]
    public void History_includes_the_boundary_and_excludes_future_old_and_unattributed_incidents()
    {
        var now = DateTimeOffset.UnixEpoch;
        PostMergeIncident Incident(string key, DateTimeOffset at, string? card)
            => new(key, "fix", "FixForward", at, null, null, [], [])
            {
                MissedFault = new("unknown", "A.Fails", card, null, null, key, null, at),
            };

        var history = ImpactedTestsPolicy.MissedFaultHistory(
        [
            Incident("start", now.AddDays(-60), "A"),
            Incident("old", now.AddDays(-60).AddTicks(-1), "A"),
            Incident("future", now.AddTicks(1), "A"),
            Incident("unattributed", now, null),
            Incident("latest", now, "B"),
        ], now);

        Assert.Equal(["latest", "start"], history.Select(entry => entry.Id));
    }
}
