namespace AgentRunner;

/// <summary>Decouples the stdout reader from best-effort network delivery.</summary>
internal sealed class RemoteChatProgressPump
{
    private readonly object _gate = new();
    private readonly List<RemoteChatProgressEvent> _pending = [];
    private readonly Task _sendLoop;
    private bool _finished;
    private bool _disabled;

    internal RemoteChatProgressPump(RemoteChatWorkItem work, string runnerId, TaskServerClient client,
        Action<string> log, CancellationToken shutdown)
    {
        _sendLoop = SendAsync();

        async Task SendAsync()
        {
            long batch = 0;
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), shutdown);
                    RemoteChatProgressEvent[] events;
                    bool finished;
                    lock (_gate)
                    {
                        if (_disabled) return;
                        events = _pending.ToArray();
                        _pending.Clear();
                        finished = _finished;
                    }
                    if (events.Length > 0)
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
                        deadline.CancelAfter(TimeSpan.FromSeconds(2));
                        await client.ReportProjectChatProgressAsync(
                            new(work.WorkId, work.ClaimToken, runnerId, ++batch, events), deadline.Token);
                    }
                    if (finished) return;
                }
            }
            catch (Exception ex)
            {
                // Older servers, stale claims and interrupted connections all
                // fall back to the full completion. Never retry a partial batch.
                log($"project-chat-progress-ended workId={work.WorkId} error={ex.GetType().Name}");
            }
            finally
            {
                lock (_gate)
                {
                    _disabled = true;
                    _pending.Clear();
                }
            }
        }
    }

    internal void Enqueue(IReadOnlyList<RemoteChatProgressEvent> events)
    {
        lock (_gate)
        {
            if (_disabled || _finished) return;
            foreach (var item in events)
            {
                // Coalesce adjacent text fragments while retaining the first
                // fragment's timestamp and the ordering around tool events.
                if (item.Type == "text.delta" && _pending.LastOrDefault() is { Type: "text.delta" } previous
                    && previous.StepId == item.StepId)
                    _pending[^1] = previous with { Text = previous.Text + item.Text };
                else
                    _pending.Add(item);
                if (_pending.Count <= 1024) continue;
                _disabled = true;
                _pending.Clear();
                return;
            }
        }
    }

    internal Task FinishAsync()
    {
        lock (_gate) _finished = true;
        return _sendLoop;
    }
}
