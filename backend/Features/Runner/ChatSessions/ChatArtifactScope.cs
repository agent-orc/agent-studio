namespace AgentStudio.Runner;

/// <summary>
/// The artifact scratch folder of the local chat turn that is running (AGT-5165). The runner
/// reads it when it builds the one-shot request, so its public signatures stay unchanged, the
/// same way a streamed turn reaches the Codex one-shot through
/// <see cref="OrchestratorChatTurnStream.Current"/>. Outside a chat turn it is null and every
/// call keeps its usual posture.
/// </summary>
internal static class ChatArtifactScope
{
    private static readonly AsyncLocal<string?> Ambient = new();

    internal static string? Current => Ambient.Value;

    internal static IDisposable Enter(string scratch)
    {
        var previous = Ambient.Value;
        Ambient.Value = scratch;
        return new Restore(previous);
    }

    private sealed class Restore(string? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
