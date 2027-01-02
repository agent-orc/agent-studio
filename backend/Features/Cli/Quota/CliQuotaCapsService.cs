using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Cli;

/// <summary>
/// User-configurable per-CLI per-window usage caps. The user wants the runner
/// to leave a buffer in their CLI subscription (e.g. keep 3-4% of a 5-hour
/// Claude session free, never run weekly to 100%) so manual ad-hoc work outside
/// the orchestrator still has headroom.
///
/// A confirmed subscription cap overrides the provider default for the window
/// label emitted by that account's probe. The default is 95% when neither cap
/// is configured.
///
/// Storage: the model selection policy, with legacy JSON support when used
/// without the policy store. Caps are shared across projects because the
/// underlying quota is per-CLI-subscription, not per-project.
/// </summary>
public sealed class CliQuotaCapsService : IQuotaCapTable
{
    private readonly LocalStateRoot.Location _localState = LocalStateRoot.Current;
    public const int DefaultCapPct = QuotaCapDefaults.CapPct;
    private const string FileName = "cli-quota-caps.json";

    private readonly ILogger<CliQuotaCapsService> _logger;
    private readonly IConfiguration _config;
    private readonly ModelSelectionPolicyStore? _policy;
    private readonly object _lock = new();
    private Dictionary<string, Dictionary<string, int>> _cache =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;

    public CliQuotaCapsService(ILogger<CliQuotaCapsService> logger, IConfiguration config,
        ModelSelectionPolicyStore? policy = null)
    {
        _logger = logger;
        _config = config;
        _policy = policy;
    }

    public Dictionary<string, Dictionary<string, int>> GetAll()
    {
        if (_policy is not null) return CopyCaps(_policy.Get().Caps);
        EnsureLoaded();
        lock (_lock) return CopyCaps(_cache);
    }

    private static Dictionary<string, Dictionary<string, int>> CopyCaps(Dictionary<string, Dictionary<string, int>> caps) =>
        caps.ToDictionary(entry => entry.Key,
            entry => new Dictionary<string, int>(entry.Value, StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

    public QuotaPace GetPace(string cli, string window) => _policy?.Get().PaceFor(cli, window) ?? QuotaPace.Steady;

    public int GetCap(string cliType, string windowLabel) => GetCap(cliType, windowLabel, null);

    public int GetCap(string cliType, string windowLabel, string? subscriptionKey) =>
        GetCap(cliType, windowLabel, subscriptionKey, null);

    public int GetCap(string cliType, string windowLabel, string? subscriptionKey, DateTime? resetAt)
    {
        if (string.IsNullOrWhiteSpace(cliType) || string.IsNullOrWhiteSpace(windowLabel))
            return DefaultCapPct;
        if (_policy is not null)
            return _policy.Get().CapFor(cliType, windowLabel, subscriptionKey,
                resetAt is { } reset ? new DateTimeOffset(DateTime.SpecifyKind(reset, DateTimeKind.Utc)) : null);
        EnsureLoaded();
        lock (_lock)
        {
            if (_cache.TryGetValue(cliType, out var byWindow) &&
                byWindow.TryGetValue(windowLabel, out var pct))
                return pct;
            return DefaultCapPct;
        }
    }

    public void SetCap(string cliType, string windowLabel, int capPct)
    {
        if (string.IsNullOrWhiteSpace(cliType) || string.IsNullOrWhiteSpace(windowLabel))
            throw new ArgumentException("cliType and windowLabel are required");
        var clamped = Math.Clamp(capPct, 1, 100);
        if (_policy is not null) _policy.SetCap(cliType, windowLabel, clamped);
        else SetLegacyCap(cliType, windowLabel, clamped);
        _logger.LogInformation(
            "Quota cap set: {Cli} / {Window} = {Pct}%", cliType, windowLabel, clamped);
    }

    private void SetLegacyCap(string cliType, string windowLabel, int clamped)
    {
        EnsureLoaded();
        lock (_lock)
        {
            if (!_cache.TryGetValue(cliType, out var byWindow))
            {
                byWindow = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                _cache[cliType] = byWindow;
            }
            byWindow[windowLabel] = clamped;
            PersistLegacy();
        }
    }

    /// <summary>
    /// Evaluate whether the supplied <paramref name="snapshot"/> currently
    /// exceeds any configured cap for its CLI. Returns the most-overshooting
    /// window so the runner can produce a useful "blocked because…" message.
    /// </summary>
    public CapEvaluation Evaluate(QuotaSnapshot? snapshot) => SelectionQuotaMath.EvaluateCap(snapshot, this);

    private void EnsureLoaded()
    {
        lock (_lock)
        {
            if (_loaded) return;
            _loaded = true;
            var path = ResolveStorePath();
            if (path == null || !File.Exists(path)) return;
            try
            {
                var json = File.ReadAllText(path);
                var doc = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int>>>(
                    json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (doc != null)
                {
                    _cache = new Dictionary<string, Dictionary<string, int>>(
                        StringComparer.OrdinalIgnoreCase);
                    foreach (var (cli, windows) in doc)
                    {
                        _cache[cli] = new Dictionary<string, int>(
                            windows ?? new(), StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read {File} - starting with defaults", FileName);
            }
        }
    }

    private void PersistLegacy()
    {
        var path = ResolveStorePath();
        if (path == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path,
                JsonSerializer.Serialize(_cache,
                    new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write {File} at {Path}", FileName, path);
        }
    }

    private string? ResolveStorePath()
    {
        var taskRepo = _config["TaskRepository"];
        if (!string.IsNullOrWhiteSpace(taskRepo))
            return Path.Combine(taskRepo, FileName);

        return _localState.Combine("agent-taskboard", FileName);
    }
}

// CapEvaluation lives in the contracts package (ModelSelection/QuotaDecisionContracts.cs).
