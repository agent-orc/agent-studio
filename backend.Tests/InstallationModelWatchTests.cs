using AgentStudio.TeamMembers;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the observation, host projection and replay all receive explicit timestamps.
public sealed class InstallationModelWatchTests
{
    private static readonly DateTime Now = new(2026, 11, 28, 13, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void Scheduled_receipt_keeps_original_observation_after_reopen_and_deduplicates_window()
    {
        var root = Path.Combine(Path.GetTempPath(), "model-watch-" + Guid.NewGuid().ToString("N"));
        try
        {
            var descriptor = new TeamMemberCatalogue().Find("cost-controller")!.Descriptor;
            var activation = new TeamMemberActivationV1(descriptor.Id, TeamMemberSources.Catalogue, TeamMemberStates.Shadow, 1,
                descriptor.Revision, TeamMemberDescriptorDigest.Compute(descriptor), descriptor,
                new(null, null, null), descriptor.Attributes, descriptor.Budget, descriptor.Scope,
                descriptor.Operations, Now.AddHours(-3), "owner", Now.AddDays(1), null, null, []);
            var end = InstallationModelWatch.WindowEnd(Now);
            var observation = new ModelWatchObservation(end.AddHours(-6), "partial", "team-member", null,
                new(1, 0, 0, 0, 1, 0, false), [], [], [], [], []);
            var first = new TeamMemberSchedulingService(root).RecordModelWatch(activation, end, Now, observation);
            var reopened = new TeamMemberSchedulingService(root);
            var retry = reopened.RecordModelWatch(activation, end, Now.AddMinutes(5),
                observation with { Status = "covered" });

            Assert.Equal(Now.Date.AddHours(12), end);
            Assert.Equal(first.Key, retry.Key);
            Assert.Equal(Now, retry.CreatedAtUtc);
            Assert.Equal("partial", retry.ModelWatch!.Status);
            Assert.Equal(0, retry.Tokens);
            Assert.Equal(0d, retry.CostUsd);
            Assert.Single(reopened.Receipts(InstallationModelWatch.ScopeId));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Stale_host_does_not_supply_usable_model_acceptance()
    {
        var available = CapabilityProtocol.CliExecution("codex");
        var acceptance = CapabilityProtocol.ModelAcceptance("codex", "gpt-6.2-sol");
        var host = new RunnerCapabilitySnapshotDto("runner", "name", "host", "instance", "test", 1, "active",
            Now.AddDays(-1), Now.AddMinutes(-4), new("host", "open", null, null, null, null),
            [Capability(available), Capability(acceptance)], null);

        var observed = ModelWatchSources.Host(host, "codex", Now);

        Assert.Equal("stale", observed.State);
        Assert.Equal("stale", Assert.Single(observed.Acceptance).State);
        var live = host with { LastSeenAt = Now, Capabilities = [Capability(available), Capability(acceptance, "blocked")] };
        var refused = ModelWatchSources.Host(live, "codex", Now);
        Assert.Equal("ready", refused.State);
        Assert.Equal("unavailable", Assert.Single(refused.Acceptance).State);
    }

    [Fact]
    public void November_replay_preserves_the_pin_and_reports_release_and_stale_review_route()
    {
        var release = new ModelWatchRelease("codex", "approved-feed", "0.166.0",
            new DateTime(2026, 11, 17, 0, 0, 0, DateTimeKind.Utc), Now, "observed");
        var previous = new TeamMemberOccurrenceReceipt("replay-prior", "installation-model-watch", "cost-controller",
            "cost-controller", "1", Now.AddHours(-6), Now.AddHours(-6), TeamMemberOccurrenceStates.Completed, null, [], null)
        {
            ModelWatch = new(Now.AddHours(-12), "partial", "team-member", null, new(1, 1, 0, 0, 0, 0, true),
                [release with { Version = "0.165.0" }], [], [], [], []),
        };
        var olderRoute = new SelectionRoute("codex", "gpt-6-sol", "medium");
        var review = new ModelWatchRoute("consumer/review-grade", "consumer", null, null, null, null,
            "settings", olderRoute, olderRoute, olderRoute, null, []);
        var pin = review with { Id = "pin/AGT-3958", Family = "card-pin", Pinned = true };
        var findings = InstallationModelWatch.Compare(new ModelMigrationCatalogRegistry().Catalog,
            [previous], [release], [review, pin], [], Now);

        Assert.Equal("0.166.0", Assert.Single(findings, finding => finding.Kind == "cli-release").Current);
        Assert.Equal("gpt-6.2-sol", Assert.Single(findings, finding => finding.Subject == review.Id).Current);
        Assert.Equal("Card owner", Assert.Single(findings, finding => finding.Subject == pin.Id).Owner);
        Assert.Equal(olderRoute, pin.Configured);
        Assert.All(findings, finding => Assert.Equal(Now.AddHours(24), finding.DueAtUtc));
    }

    private static CapabilityHealthDto Capability(string key, string status = "ready")
        => new(key, "test", status, "healthy", null, Now, Now.AddMinutes(4), true,
            null, null, null, null, 0, "0.166.0", null, null, [], []);
}
