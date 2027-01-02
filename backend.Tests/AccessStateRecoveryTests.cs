using AgentStudio.Operator;
using AgentStudio.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5348: after the power loss of 2026-12-22 <c>access-state.json</c> had 0 bytes
/// and the API crashed at every start. A damaged file now starts from the newest
/// good copy, ends the sessions and approvals of the copy, audits the restore and
/// raises a Needs you item; without a good copy the start stops and writes nothing.
/// </summary>
public sealed class AccessStateRecoveryTests : IDisposable
{
    private const string Password = "correct horse battery staple!";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "access-state-recovery-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));

    public AccessStateRecoveryTests()
    {
        // The stores stay atomic; these cases damage the file themselves instead of cutting the power.
        AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
    }

    private string SecurityFolder => Path.Combine(_root, ".security");
    private string StatePath => Path.Combine(SecurityFolder, "access-state.json");
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private AccessSecurityStore OpenStore(int? keepCopies = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["Secrets:KeyFile"] = _root + ".kek",
            ["Security:Profile"] = "networked",
        };
        if (keepCopies is { } keep) values["Security:StateCopies:Keep"] = keep.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), NullLogger<AccessSecurityStore>.Instance, _clock);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("truncated")]
    public void A_damaged_state_starts_from_the_newest_good_copy_with_an_audit_entry_and_a_needs_you_item(string damage)
    {
        var (store, owner) = Bootstrapped();
        _clock.Advance(TimeSpan.FromMinutes(61));
        var runner = store.CreateEnrollment(new RunnerEnrollmentRequest("runner-before-copy", null, null, null));
        var good = File.ReadAllBytes(StatePath);
        Assert.Equal(2, CopyFiles().Count);

        Damage(damage == "empty" ? [] : good[..(good.Length / 2)]);
        var restarted = OpenStore();
        restarted.RecoverDamagedStateAtStart();

        Assert.False(restarted.BootstrapRequired);
        Assert.Contains(restarted.ListEnrollments(), enrollment => enrollment.Id == runner.Enrollment.Id);
        Assert.Null(restarted.AuthenticateSession(owner.SessionToken));
        var kept = Assert.Single(Directory.GetFiles(SecurityFolder, "access-state.json.damaged-*"));
        Assert.Equal(damage == "empty" ? 0 : good.Length / 2, new FileInfo(kept).Length);
        Assert.False(OpenStore().BootstrapRequired);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(StatePath));

        var audit = File.ReadAllLines(Path.Combine(SecurityFolder, AccessSecurityStore.IamAuditFileName));
        Assert.Single(audit, line => line.Contains("\"access-state.restore\"", StringComparison.Ordinal));
        Assert.Contains(restarted.ControlPlaneAudit.ReadNewest(entry => entry.Operation == "access-state.restore", 5),
            entry => entry.Operation == "access-state.restore");

        var fact = Assert.Single(new AccessStateRecoveryFactSource(restarted).Collect(Now));
        Assert.Equal(OperatorDecisionTypes.AuditAlert, fact.Type);
        Assert.StartsWith($"{OperatorDecisionTypes.AuditAlert}|access-state-restored|", fact.Key, StringComparison.Ordinal);
        Assert.Contains(damage == "empty" ? "was empty" : "was not readable", fact.Reason, StringComparison.Ordinal);
        Assert.Contains(Path.GetFileName(kept), fact.Reason, StringComparison.Ordinal);
        Assert.True(OperatorAttentionItemNeedsDecision(fact));
    }

    [Fact]
    public void Without_a_good_copy_the_start_stops_with_one_message_and_creates_no_empty_state()
    {
        Bootstrapped();
        foreach (var copy in CopyFiles()) File.Delete(copy);
        Damage("{\"IamVersion\": 3, \"Users\": [{\"Id\""u8.ToArray());
        var damaged = File.ReadAllBytes(StatePath);

        var restarted = OpenStore();
        var failure = Assert.Throws<AccessStateUnrecoverableException>(restarted.RecoverDamagedStateAtStart);
        Assert.Contains("is not readable and no good copy", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Restore access-state.json from a backup", failure.Message, StringComparison.Ordinal);
        // Every later read refuses too; nothing turns the damaged file into a new installation.
        Assert.Throws<AccessStateUnrecoverableException>(() => restarted.BootstrapRequired);
        Assert.Equal(damaged, File.ReadAllBytes(StatePath));
        Assert.Empty(Directory.GetFiles(SecurityFolder, "access-state.json.damaged-*"));
        Assert.Empty(CopyFiles());
        Assert.Null(restarted.LastStateRecovery);
        Assert.Empty(new AccessStateRecoveryFactSource(restarted).Collect(Now));
    }

    [Fact]
    public void A_restore_whose_save_fails_keeps_the_damaged_file_and_completes_on_the_next_load()
    {
        var (_, owner) = Bootstrapped();
        _clock.Advance(TimeSpan.FromMinutes(1));
        Damage([]);
        var restarted = OpenStore();
        restarted.StateWriteFailureForTests = () => new IOException("disk full");

        Assert.Throws<IOException>(restarted.RecoverDamagedStateAtStart);
        // The damaged file is never moved away first, so a failed save leaves it for the next try
        // instead of a missing file that would read as a new installation.
        Assert.Empty(File.ReadAllBytes(StatePath));
        Assert.Empty(RestoreAudits());

        restarted.StateWriteFailureForTests = null;
        restarted.RecoverDamagedStateAtStart();

        Assert.False(restarted.BootstrapRequired);
        Assert.Null(restarted.AuthenticateSession(owner.SessionToken));
        // Both tries keep the damaged bytes under the same name.
        Assert.Single(Directory.GetFiles(SecurityFolder, "access-state.json.damaged-*"));
        Assert.Single(RestoreAudits());
        Assert.Single(new AccessStateRecoveryFactSource(restarted).Collect(Now));
        Assert.False(OpenStore().BootstrapRequired);
    }

    private IEnumerable<string> RestoreAudits()
        => File.ReadLines(Path.Combine(SecurityFolder, AccessSecurityStore.IamAuditFileName))
            .Where(line => line.Contains("\"access-state.restore\"", StringComparison.Ordinal));

    [Fact]
    public void Sessions_and_approvals_from_the_copy_are_ended()
    {
        var (store, owner) = Bootstrapped();
        var agent = store.CreateOperatorAgent(new CreateOperatorAgentRequest("ops-agent", null), owner.User.Id);
        var started = store.StartOperatorSession(agent.Id, new StartOperatorSessionRequest("terminal", 4), owner.User.Id);
        _clock.Advance(TimeSpan.FromMinutes(61));
        // The first save after an hour writes the copy; it holds the session and the open approval.
        var (approval, _) = store.RequestOperatorApproval(new OperatorApprovalRequestFacts(
            agent.Id, started.Session.Id, $"operator-agent:{agent.Id}/session:{started.Session.Id}", $"human:{owner.User.Id}",
            OperatorOperationCatalog.Find(OperatorOperationIds.DataDelete)!, "DELETE", "/api/tasks/alpha-card",
            "?project=alpha", null, "sha256:aa", "project:alpha/task:alpha-card",
            OperatorInstructionSources.OwnerChat, "Remove the duplicate card"));
        Assert.Equal(2, CopyFiles().Count);
        _clock.Advance(TimeSpan.FromMinutes(5));
        // Revoked after the copy: a restore must not bring the session back.
        store.RevokeOperatorSession(agent.Id, started.Session.Id, owner.User.Id);
        _clock.Advance(TimeSpan.FromMinutes(5));

        Damage([]);
        var restarted = OpenStore();
        restarted.RecoverDamagedStateAtStart();

        Assert.Null(restarted.AuthenticateSession(owner.SessionToken));
        Assert.Null(restarted.AuthenticateOperatorSession(started.Secret));
        Assert.NotNull(Assert.Single(restarted.ListOperatorAgents().Single().Sessions!).RevokedAt);
        var restored = Assert.Single(restarted.ListOperatorApprovals(), candidate => candidate.Id == approval.Id);
        Assert.NotNull(restored.CancelledAt);
        Assert.Equal(AccessSecurityStore.StateRestoredReason, restored.CancelReason);
        var notice = restarted.LastStateRecovery!;
        Assert.Equal((1, 1, 1), (notice.EndedSessions, notice.EndedOperatorSessions, notice.CancelledApprovals));
        // The owner signs in again with the restored password.
        Assert.NotNull(restarted.AuthenticateSession(restarted.Login("first.owner", Password, "owner|ip").SessionToken));
    }

    [Fact]
    public void Copies_keep_the_owner_only_mode_at_most_one_per_hour_and_a_bounded_number()
    {
        var store = OpenStore(keepCopies: 3);
        store.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        for (var i = 0; i < 5; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(10));
            store.Login("first.owner", Password, $"client-{i}|ip");
        }
        Assert.Single(CopyFiles());
        for (var hour = 0; hour < 5; hour++)
        {
            _clock.Advance(TimeSpan.FromMinutes(60));
            store.Login("first.owner", Password, $"hour-{hour}|ip");
        }
        // Copies at 09:00, then 10:50 to 14:50; the bound keeps the newest three.
        var copies = CopyFiles();
        Assert.Equal(3, copies.Count);
        Assert.Equal(AccessSecurityStore.StateCopies(SecurityFolder).Select(copy => copy.Path).Order(StringComparer.Ordinal),
            copies.Order(StringComparer.Ordinal));
        Assert.Contains(Path.Combine(SecurityFolder, "access-state.good-20261222T145000000Z.json"), copies);
        if (!OperatingSystem.IsWindows())
            Assert.All(copies, copy => Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(copy)));
        // Each copy is a complete state, and the root key rotation rewraps the copies too.
        Assert.All(copies, copy => Assert.Contains("first.owner", File.ReadAllText(copy), StringComparison.Ordinal));
        Assert.Equal(copies.Order(StringComparer.Ordinal),
            AccessSecurityStore.TotpRotationFiles(SecurityFolder).Where(path => path != StatePath).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void An_unclaimed_runner_poll_waits_for_the_last_seen_flush_and_a_claim_saves_at_once()
    {
        var (store, _) = Bootstrapped();
        var enrollment = store.CreateEnrollment(new RunnerEnrollmentRequest("runner-polling", null, null, null));
        var runner = store.EnrollRunner(enrollment.Code).Runner;
        var before = File.ReadAllBytes(StatePath);

        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(2, store.RecordRunnerActivity(runner.Id, 0, 2, claimed: false)!.AvailableSlots);
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, store.RecordRunnerActivity(runner.Id, 1, 1, claimed: false)!.ActiveSlots);
        Assert.Equal(before, File.ReadAllBytes(StatePath));
        Assert.Equal(1, store.ListRunners().Single().ActiveSlots);

        store.FlushLastSeen();
        Assert.Equal(1, OpenStore().ListRunners().Single().ActiveSlots);

        _clock.Advance(TimeSpan.FromSeconds(2));
        store.RecordRunnerActivity(runner.Id, 2, 0, claimed: true);
        Assert.Equal((2, Now), (OpenStore().ListRunners().Single().ActiveSlots, OpenStore().ListRunners().Single().LastClaimAt!.Value));
    }

    private (AccessSecurityStore Store, (StudioUser User, string SessionToken, string CsrfToken) Owner) Bootstrapped()
    {
        var store = OpenStore();
        var owner = store.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        Assert.Single(CopyFiles());
        return (store, owner);
    }

    /// <summary>What a power loss left: the given bytes, written at the current time.</summary>
    private void Damage(byte[] content)
    {
        File.WriteAllBytes(StatePath, content);
        File.SetLastWriteTimeUtc(StatePath, Now);
    }

    private List<string> CopyFiles() => Directory.GetFiles(SecurityFolder, "access-state.good-*.json").ToList();

    private static bool OperatorAttentionItemNeedsDecision(OperatorDecisionFact fact)
        => OperatorAttentionItem.NeedsDecision(fact.Type, fact.OwnerOptions, requiresApproval: false);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        if (File.Exists(_root + ".kek")) File.Delete(_root + ".kek");
    }
}
