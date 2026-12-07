using AgentStudio.CliHosting;

namespace AgentStudio.OrchestratorEngine;

/// <summary>Counts claim requests as active work until their settlement finishes.</summary>
public sealed class EngineAdmission(EngineOptions options)
{
    private readonly object _sync = new();
    private int _active;
    private bool _ready;

    internal void Ready()
    {
        lock (_sync)
        {
            _ready = true;
            ObserveDrain();
        }
    }

    internal IDisposable? TryEnter()
    {
        lock (_sync)
        {
            if (!_ready || ObserveDrain()) return null;

            _active++;
            return new Admission(this);
        }
    }

    private bool ObserveDrain()
    {
        if (options.ControlDirectory is not { } directory
            || HostRoleDrainControl.ReadRequest(directory, "engine") is not { } request)
            return false;

        HostRoleDrainControl.Acknowledge(directory, "engine", request, _active);
        return true;
    }

    private void Leave()
    {
        lock (_sync)
        {
            _active--;
            ObserveDrain();
        }
    }

    private sealed class Admission(EngineAdmission owner) : IDisposable
    {
        public void Dispose() => owner.Leave();
    }
}
