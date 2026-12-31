using Microsoft.Data.Sqlite;

namespace AgentStudio.Infrastructure.Persistence;

/// <summary>
/// Opens a pooled SQLite connection without tying the pool to its first caller
/// (AGT-5717). The connection pool is process-wide and starts one pruning timer
/// per connection string. The timer captures the execution context of the code
/// that opens the first connection, and that context keeps the calling host's
/// whole service graph reachable for as long as the pool exists. A store that
/// opens its connections with pooling opens them here.
/// </summary>
internal static class PooledSqliteConnection
{
    internal static SqliteConnection Open(string connectionString)
    {
        if (ExecutionContext.IsFlowSuppressed()) return OpenCore(connectionString);
        using (ExecutionContext.SuppressFlow()) return OpenCore(connectionString);
    }

    private static SqliteConnection OpenCore(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
