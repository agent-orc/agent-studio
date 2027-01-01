using System.Globalization;

namespace AgentRunner;

/// <summary>One detached worker publishes the number of concurrent Codex aspects to its lease owner.</summary>
internal sealed class ReviewCodexActivity(string workerDirectory, Action<string> log)
{
    private const string FileName = "review-codex-steps";
    private readonly object _gate = new();
    private int _steps;
    private int _waiting;

    // A replacement worker starts with no processes from the previous execution.
    internal void Start() => Publish(0, 0);

    internal Step Enter()
    {
        Publish(1, 1);
        return new Step(this);
    }

    internal sealed class Step(ReviewCodexActivity activity) : IDisposable
    {
        private bool _waiting = true;

        internal void Admitted()
        {
            _waiting = false;
            activity.Publish(0, -1);
        }

        public void Dispose() => activity.Publish(-1, _waiting ? -1 : 0);
    }

    private void Publish(int change, int waitingChange)
    {
        lock (_gate)
        {
            _steps += change;
            _waiting += waitingChange;
            var path = Path.Combine(workerDirectory, FileName);
            try
            {
                File.WriteAllText(path + ".tmp", FormattableString.Invariant($"{_steps} {_waiting}"));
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

    internal static (int? Steps, int? Waiting) Read(string workerDirectory)
    {
        try
        {
            var fields = File.ReadAllText(Path.Combine(workerDirectory, FileName)).Split(' ');
            if (!int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                return default;
            // A reattached worker from before the split only wrote the total.
            if (fields.Length == 1) return (count, null);
            return fields.Length == 2
                && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var waiting)
                && waiting <= count ? (count, waiting) : default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }
}
