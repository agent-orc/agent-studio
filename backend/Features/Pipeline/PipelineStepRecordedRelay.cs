namespace AgentStudio.Pipeline;

/// <summary>
/// Notifies read models after <see cref="PipelineExecutionLog.RecordStep"/>
/// wrote a step row. It has no dependencies, so a subscriber may depend on
/// services that themselves use the pipeline log. A subscriber must return
/// quickly and never throw into the writer; failures are logged and dropped.
/// </summary>
public sealed class PipelineStepRecordedRelay
{
    private readonly List<Action<string, PipelineStepExecution>> _handlers = [];
    private readonly object _gate = new();

    public void Subscribe(Action<string, PipelineStepExecution> handler)
    {
        lock (_gate) _handlers.Add(handler);
    }

    internal void Publish(string jobFolderPath, PipelineStepExecution step, ILogger logger)
    {
        Action<string, PipelineStepExecution>[] handlers;
        lock (_gate) handlers = [.. _handlers];
        foreach (var handler in handlers)
        {
            try
            {
                handler(jobFolderPath, step);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "pipeline-step-relay-handler-failed step={StepId}", step.StepId);
            }
        }
    }
}
