using System.Globalization;

namespace AgentRunner;

/// <summary>One detached worker publishes the number of concurrent Codex aspects to its lease owner.</summary>
internal sealed class ReviewCodexActivity(string workerDirectory, Action<string> log)
{
    private const string FileName = "review-codex-steps";
    private readonly object _gate = new();
    private int _steps;

    // A replacement worker starts with no processes from the previous execution.
    internal void Start() => Publish(0);

    internal IDisposable Enter()
    {
        Publish(1);
        return new Step(this);
    }

    private sealed class Step(ReviewCodexActivity activity) : IDisposable
    {
        public void Dispose() => activity.Publish(-1);
    }

    private void Publish(int change)
    {
        lock (_gate)
        {
            _steps += change;
            var path = Path.Combine(workerDirectory, FileName);
            try
            {
                File.WriteAllText(path + ".tmp", _steps.ToString(CultureInfo.InvariantCulture));
                File.Move(path + ".tmp", path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"review Codex activity unavailable: {ex.Message}");
                try { File.Delete(path); }
                catch (Exception delete) when (delete is IOException or UnauthorizedAccessException)
                {
                    log($"review Codex activity cleanup failed: {delete.Message}");
                }
            }
        }
    }

    internal static int? Read(string workerDirectory)
    {
        try
        {
            var value = File.ReadAllText(Path.Combine(workerDirectory, FileName));
            return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
