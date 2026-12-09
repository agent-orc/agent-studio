using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// The review daemon's side of verification receipts (AGT-4753). The daemon
/// holds the Task Server credential and the review lease; the detached worker
/// holds neither. So the daemon looks receipts up before it launches the
/// worker and publishes the worker's executed results before the report.
/// Both calls are best effort: a failure costs reuse, never the review.
/// </summary>
internal static class ReviewVerifyReceiptExchange
{
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Looks up green receipts for the prepared checkout and hands them to
    /// the worker beside its spec. Without hits, or after a failed lookup, the
    /// worker gets an empty offer: it runs every command and still stamps the
    /// keys, so its green results can be published.
    /// </summary>
    internal static async Task<IReadOnlyList<ReviewVerifyReceiptDto>> OfferAsync(
        TaskServerClient client,
        ReviewLeaseDto lease,
        string attemptId,
        RemoteReviewWorkspace workspace,
        string workerDirectory,
        Action<string> log)
    {
        IReadOnlyList<ReviewVerifyReceiptDto> offered = [];
        using var timeout = new CancellationTokenSource(RequestTimeout);
        try
        {
            var keys = await workspace.VerifyReceiptKeysAsync(timeout.Token);
            if (keys.Count > 0)
            {
                offered = (await client.LookupReviewVerifyReceiptsAsync(
                    attemptId,
                    new ReviewVerifyReceiptLookupRequest(
                        lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, lease.AuthorityEpoch,
                        keys.Values.ToArray()),
                    timeout.Token)).Receipts;
            }
            log($"review verify receipts attempt={attemptId} keys={keys.Count} hits={offered.Count} " +
                $"steps={string.Join(',', offered.Select(receipt => receipt.Key.StepId))}");
        }
        catch (Exception exception)
        {
            log($"review verify receipt lookup skipped attempt={attemptId}: {exception.Message}");
        }
        DurableReviewProcess.WriteOfferedReceipts(workerDirectory, offered);
        return offered;
    }

    /// <summary>
    /// Publishes the attempt's executed verification results while its lease
    /// is still live. Green results become receipts; red runs of a green key
    /// are kept beside it as conflicts. Safe to repeat after a restart.
    /// </summary>
    internal static async Task<ReviewVerifyReceiptPublishResponse?> PublishAsync(
        TaskServerClient client,
        ReviewLeaseDto lease,
        string attemptId,
        IReadOnlyList<ReviewCommandEvidenceDto> commands,
        Action<string> log)
    {
        var results = ReviewVerifyReceiptPolicy.PublishableResults(commands);
        if (results.Count == 0) return null;
        using var timeout = new CancellationTokenSource(RequestTimeout);
        try
        {
            var published = await client.PublishReviewVerifyReceiptsAsync(
                attemptId,
                new ReviewVerifyReceiptPublishRequest(
                    lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, lease.AuthorityEpoch, results),
                timeout.Token);
            log($"review verify receipts published attempt={attemptId} results={results.Count} " +
                $"stored={published.Stored} conflicts={published.Conflicts}");
            return published;
        }
        catch (Exception exception)
        {
            log($"review verify receipt publish skipped attempt={attemptId}: {exception.Message}");
            return null;
        }
    }
}
