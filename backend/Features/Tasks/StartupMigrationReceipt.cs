using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Tasks;

/// <summary>
/// A receipt covers one version of a historical migration and the projects
/// present at that point. A crash before publication leaves the idempotent
/// work retryable. Continuous repairs never use this shortcut.
/// </summary>
internal sealed class StartupMigrationReceipt
{
    private readonly string? _path;
    private readonly string _scope;

    internal StartupMigrationReceipt(string? root, TaskScannerService scanner, string migration)
    {
        if (!string.IsNullOrWhiteSpace(root))
            _path = Path.Combine(root, ".metadata", "migrations", migration + ".json");
        _scope = JsonSerializer.Serialize(scanner.GetWatchPaths()
            .Select(entry => Path.GetFullPath(entry.Path)).Order(StringComparer.Ordinal));
    }

    internal bool Completed
    {
        get
        {
            if (_path is null || !File.Exists(_path)) return false;
            try
            {
                return string.Equals(File.ReadAllText(_path), _scope, StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SilentCatch.Note(ex, "Unreadable startup receipt. Retry the historical migration.");
                return false;
            }
        }
    }

    internal void Complete()
    {
        if (_path is not null) new AtomicJsonFileWriter().Write(_path, _scope);
    }
}
