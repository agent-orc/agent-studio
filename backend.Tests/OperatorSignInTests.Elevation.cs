using System.Security.Cryptography;
using AgentStudio.Security;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class OperatorSignInTests
{
    [Fact]
    public void Direct_class_lapses_after_24_hours_and_only_owner_step_up_rearms_without_resetting_rate()
    {
        using var device = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var current = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            var agent = NewAgent();
            var started = Start(Jwk(current), ["project.testing", "cards.accept-override", "cards.archive-override"]);
            _store.PollOperatorSignIn(started.Poll, certification: Certification(device, started.SignIn));
            var confirmed = Confirm(started.Code, agent.Id, hours: 168);
            var issued = Poll(started.Poll);
            var operation = OperatorOperationCatalog.Find(OperatorOperationIds.ProjectTestingSet)!;
            var initial = _store.ListOperatorAgents().Single().Sessions!.Single();
            var armed = initial.Elevation!.Classes.Single(entry => entry.Id == "project.testing");
            Assert.Equal(initial.CreatedAt.AddHours(24), armed.ArmedUntil);
            Assert.Equal(_ownerId, armed.ConfirmedBy);
            Assert.True(_store.AdmitOperatorElevation(agent.Id, confirmed.SessionId, operation, "alpha", "owner requested strict")!.Admitted);
            // Renew the device proof throughout the day and record ordinary use separately.
            while (_clock.GetUtcNow().UtcDateTime < armed.ArmedUntil)
            {
                _clock.Advance(TimeSpan.FromMinutes(50));
                var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                Rotate(issued, current, device, next);
                current.Dispose(); current = next;
                _store.RecordOperatorSessionUse(issued.Token!, Terminal);
                Assert.NotNull(Owner());
            }
            Assert.Null(_store.AdmitOperatorElevation(agent.Id, confirmed.SessionId, operation, "alpha", "owner requested strict"));
            var session = _store.ListOperatorAgents().Single().Sessions!.Single();
            Assert.Equal(3, session.Elevation!.Classes.Count);
            Assert.All(session.Elevation.Classes.Where(entry => entry.Id.StartsWith("cards.", StringComparison.Ordinal)), entry =>
            { Assert.Null(entry.ArmedUntil); Assert.Null(entry.ArmingId); });
            Assert.Equal("step-up-required", Assert.Throws<SecurityOperationException>(() =>
                _store.RearmOperatorClass(agent.Id, confirmed.SessionId, "project.testing", Owner())).Code);
            _store.RearmOperatorClass(agent.Id, confirmed.SessionId, "project.testing", SteppedUp(StepUpActions.OperatorClassRearm));
            var rearmed = _store.ListOperatorAgents().Single().Sessions!.Single().Elevation!.Classes.Single(entry => entry.Id == "project.testing");
            Assert.NotEqual(armed.ArmingId, rearmed.ArmingId);
            Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddHours(24), rearmed.ArmedUntil);
            Assert.True(_store.AdmitOperatorElevation(agent.Id, confirmed.SessionId, operation, "alpha", "owner requested strict")!.Admitted);
            Assert.Equal("class-not-rearmable", Assert.Throws<SecurityOperationException>(() =>
                _store.RearmOperatorClass(agent.Id, confirmed.SessionId, "cards.accept-override", SteppedUp(StepUpActions.OperatorClassRearm))).Code);
        }
        finally { current.Dispose(); }
    }

    [Fact]
    public void Six_uses_per_project_and_three_refusals_end_elevation_with_persisted_attention()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (agent, issued) = BoundSession(key);
        var operation = OperatorOperationCatalog.Find(OperatorOperationIds.ProjectTestingSet)!;
        Assert.Equal("elevation-reason-required", _store.AdmitOperatorElevation(agent.Id, issued.SessionId!, operation, "alpha", " ")!.Reason);
        for (var i = 0; i < 6; i++)
            Assert.True(_store.AdmitOperatorElevation(agent.Id, issued.SessionId!, operation, "alpha", "Use strict")!.Admitted);
        Assert.True(_store.AdmitOperatorElevation(agent.Id, issued.SessionId!, operation, "beta", "Use strict")!.Admitted);
        var restarted = OpenStore(_clock);
        Assert.Equal(7, restarted.ListOperatorAgents().Single().Sessions!.Single().Elevation!.Classes.Single().Uses.Count);
        _store.RearmOperatorClass(agent.Id, issued.SessionId!, "project.testing", SteppedUp(StepUpActions.OperatorClassRearm));
        for (var i = 0; i < 2; i++)
            Assert.Equal(AccessSecurityStore.ElevationRateExceeded,
                _store.AdmitOperatorElevation(agent.Id, issued.SessionId!, operation, "alpha", "Use strict")!.Reason);
        _store.StateWriteFailureForTests = () => new IOException("state write blocked by the test");
        try
        {
            var failure = Record.Exception(() => _store.AdmitOperatorElevation(agent.Id, issued.SessionId!, operation, "alpha", "Use strict"));
            Assert.True(failure is IOException or UnauthorizedAccessException);
            Assert.DoesNotContain("operator-elevation.rate-ended", AuditOperations());
            Assert.NotNull(_store.ListOperatorAgents().Single().Sessions!.Single().Elevation);
        }
        finally { _store.StateWriteFailureForTests = null; }
        Assert.Equal(AccessSecurityStore.ElevationRateExceeded,
            _store.AdmitOperatorElevation(agent.Id, issued.SessionId!, operation, "alpha", "Use strict")!.Reason);
        Assert.Single(AuditOperations(), operation => operation == "operator-elevation.rate-ended");
        var session = _store.ListOperatorAgents().Single().Sessions!.Single();
        Assert.Null(session.Elevation); Assert.Empty(session.Classes!);
        Assert.NotNull(_store.AuthenticateOperatorSession(issued.Token));
        Assert.Single(new OperatorElevationFactSource(_store).Collect(_clock.GetUtcNow().UtcDateTime));
        _store.ActOnElevatedSession(agent.Id, issued.SessionId!, "end-elevation", _ownerId);
        Assert.Empty(new OperatorElevationFactSource(_store).Collect(_clock.GetUtcNow().UtcDateTime));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rate_cutoff_is_audited_once_after_restart_even_if_delivery_or_acknowledgement_fails(bool batchClass)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var agent = NewAgent();
        var classId = batchClass ? "cards.archive-override" : "project.testing";
        var started = Start(Jwk(key), classes: [classId]);
        var confirmed = Confirm(started.Code, agent.Id, hours: 8);
        var principal = _store.AuthenticateOperatorSession(Poll(started.Poll).Token)!;
        var catalog = ElevatedActionClasses.Find(classId)!;
        OperatorBatch? batch = null;
        if (batchClass)
        {
            var requests = Enumerable.Range(1, catalog.RatePerHour + 3)
                .Select(index => new OperatorBatchItemRequest($"AGT-{index}", TaskStates.Archive, "Duplicate card.", "alpha")).ToArray();
            var items = requests.Select((request, index) => new OperatorBatchItem(index, request, "Completed card", "revision", null, null)).ToArray();
            var submitted = _store.SubmitOperatorBatch(principal, new(classId, requests, "owner-chat"), items);
            batch = _store.DecideOperatorBatch(submitted.Id, new(items.Select(item => item.Index).ToArray()), SteppedUp(StepUpActions.OperatorBatchDecide));
        }
        var operation = OperatorOperationCatalog.Find(OperatorOperationIds.ProjectTestingSet)!;
        string? Consume()
        {
            if (batch is not null) return _store.ConsumeBatchItem(batch, "alpha");
            var decision = _store.AdmitOperatorElevation(agent.Id, confirmed.SessionId, operation, "alpha", "Use strict");
            Assert.NotNull(decision);
            return decision.Reason;
        }
        for (var use = 0; use < catalog.RatePerHour; use++)
            Assert.Null(Consume());
        Assert.NotNull(Consume());
        Assert.NotNull(Consume());

        var auditFile = _store.ControlPlaneAudit.FilePath;
        File.Move(auditFile, auditFile + ".saved");
        Directory.CreateDirectory(auditFile);
        try
        {
            Assert.Contains(batchClass ? "Elevation ended" : AccessSecurityStore.ElevationRateExceeded, Consume());
        }
        finally
        {
            Directory.Delete(auditFile);
            File.Move(auditFile + ".saved", auditFile);
        }
        Assert.DoesNotContain("operator-elevation.rate-ended", AuditOperations());

        var cutoffAt = _clock.GetUtcNow().UtcDateTime;
        _clock.Advance(TimeSpan.FromMinutes(1));
        var restarted = OpenStore(_clock);
        // The restarted store cannot save the acknowledgement of the pending rate audit.
        restarted.StateWriteFailureForTests = () => new IOException("state write blocked by the test");
        var restartedSession = restarted.ListOperatorAgents().Single().Sessions!.Single();
        Assert.Null(restartedSession.Elevation);
        Assert.Equal(cutoffAt, restartedSession.ElevationRateEndedAt);
        Assert.Single(RateAudits(restarted));

        var recovered = OpenStore(_clock);
        Assert.Null(recovered.ListOperatorAgents().Single().Sessions!.Single().Elevation);
        var audit = Assert.Single(RateAudits(recovered));
        Assert.Equal(cutoffAt, audit.At);
        Assert.Equal(principal.ActorId, audit.Actor);
        Assert.Equal(confirmed.SessionId, audit.Session);
        Assert.Equal(classId, audit.Details!.Value.GetProperty("details").GetProperty("ClassId").GetString());
        Assert.Single(File.ReadLines(Path.Combine(_store.SecurityFolder, AccessSecurityStore.IamAuditFileName)),
            line => line.Contains("operator-elevation.rate-ended", StringComparison.Ordinal));
        Assert.True(recovered.ControlPlaneAudit.VerifyChain().Ok);
    }

    private static IReadOnlyList<ControlPlaneAuditEntry> RateAudits(AccessSecurityStore store)
        => store.ControlPlaneAudit.ReadNewest(entry => entry.Operation == "operator-elevation.rate-ended", 10);

    [Fact]
    public void Direct_arming_is_capped_at_session_end_and_batch_never_admits_single_request()
    {
        var agent = NewAgent();
        var started = Start(classes: ["project.testing", "cards.accept-override"]);
        var confirmed = Confirm(started.Code, agent.Id, hours: 8);
        var session = _store.ListOperatorAgents().Single().Sessions!.Single();
        Assert.Equal(session.ExpiresAt, session.Elevation!.Classes.Single(entry => entry.Id == "project.testing").ArmedUntil);
        Assert.Null(_store.AdmitOperatorElevation(agent.Id, confirmed.SessionId,
            OperatorOperationCatalog.Find(OperatorOperationIds.CardAcceptOverride)!, "alpha", "owner request"));
        _store.EndOperatorAccess(null, OperatorKillActor.Owner(_ownerId));
        Assert.Null(_store.ListOperatorAgents().Single().Sessions!.Single().Elevation);
    }

    [Fact]
    public void Running_batch_refuses_remaining_items_as_soon_as_the_host_kill_is_requested()
    {
        var agent = NewAgent();
        var started = Start(classes: ["cards.archive-override"]);
        Confirm(started.Code, agent.Id, hours: 8);
        var principal = _store.AuthenticateOperatorSession(Poll(started.Poll).Token)!;
        var item = new OperatorBatchItemRequest("AGT-1", TaskStates.Archive, "Duplicate card.", "alpha");
        var batch = _store.SubmitOperatorBatch(principal, new("cards.archive-override", [item], "owner-chat"),
            [new(0, item, "Completed card", "revision", null, null)]);
        var running = _store.DecideOperatorBatch(batch.Id, new([0]), SteppedUp(StepUpActions.OperatorBatchDecide));
        File.WriteAllText(_store.OperatorKillRequestPath, "{}");
        Assert.Equal("The operator session or token ended.", _store.ConsumeBatchItem(running, "alpha"));
        Assert.Empty(_store.ListOperatorAgents().Single().Sessions!.Single().Elevation!.Classes.Single().Uses);
    }
}
