using AgentStudio.Pipeline;
using Xunit;

namespace AgentStudio.Tests;

public abstract partial class BatchGatePilotServiceTests
{
    // A hang guard only. Completion is acknowledged by the operation's task
    // and checked against the durable records by the caller.
    private protected static readonly TimeSpan FlightProgressDeadline = TimeSpan.FromMinutes(2);

    private protected async Task AcknowledgeAsync(Task operation, string stage,
        BatchGatePilotService pilot, BatchGateStore store)
    {
        try
        {
            await operation.WaitAsync(FlightProgressDeadline);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(DescribeFlightProgress(stage, pilot, store), ex);
        }
    }

    private protected string DescribeFlightProgress(string stage, BatchGatePilotService pilot, BatchGateStore store)
    {
        var claim = store.ReadFlightClaim(ProjectName);
        var journal = store.ListManifests().Select(manifest =>
        {
            var state = store.LatestState(manifest.BatchId);
            return $"{manifest.BatchId}/{state.Phase}/fence={state.CoordinatorFence}/"
                + $"version={store.ReadPhaseRecord(manifest.BatchId)?.Version}/{state.Reason}";
        });
        return $"{stage} at {_clock:O}\nClaim: {claim}\nJournal: {string.Join(" | ", journal)}"
            + $"\nPending flight exits: {string.Join(" | ", pilot.PendingFlightsForTesting())}\nErrors: {_errors}";
    }

    private protected static Task CaptureExit(BatchGatePilotService pilot, BatchFlightClaim claim)
        => Assert.IsAssignableFrom<Task>(pilot.FlightExitForTesting(claim));

    private protected static BatchFlightClaim AssertLiveClaim(BatchGateStore store, string batchId,
        BatchFlightStage stage)
    {
        var claim = Assert.IsType<BatchFlightClaim>(store.ReadFlightClaim(ProjectName));
        Assert.Equal(batchId, claim.BatchId);
        Assert.Equal(stage, claim.Stage);
        Assert.Null(claim.End);
        Assert.Contains(store.StateHistory(batchId), row => row.FlightClaimId == claim.ClaimId);
        return claim;
    }
}
