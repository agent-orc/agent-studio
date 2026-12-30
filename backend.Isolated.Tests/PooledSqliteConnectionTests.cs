using System.Runtime.CompilerServices;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.TestSupport;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5717: the process-wide SQLite pool must not keep the execution context,
/// and with it the host, of the code that opened its first connection.
/// </summary>
public sealed class PooledSqliteConnectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_pool_does_not_keep_the_context_of_its_first_caller(bool flowAlreadySuppressed)
    {
        using var root = new TempWorkspace("pooled-sqlite");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root.Path, "store.sqlite"),
        }.ToString();

        var context = OpenInContext(connectionString, flowAlreadySuppressed);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(context.IsAlive, "The SQLite pool keeps the execution context of its first caller.");
        Assert.False(ExecutionContext.IsFlowSuppressed());
        using var connection = PooledSqliteConnection.Open(connectionString);
        SqliteConnection.ClearPool(connection);
    }

    [Fact]
    public void A_failed_open_reaches_the_caller_and_restores_the_flow()
    {
        using var root = new TempWorkspace("pooled-sqlite");
        var store = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root.Path, "store.sqlite"),
            Mode = SqliteOpenMode.ReadOnly,
        };

        Assert.Throws<SqliteException>(() => PooledSqliteConnection.Open(store.ToString()));
        Assert.False(ExecutionContext.IsFlowSuppressed());

        store.Mode = SqliteOpenMode.ReadWriteCreate;
        using (var created = PooledSqliteConnection.Open(store.ToString())) SqliteConnection.ClearPool(created);
        store.Mode = SqliteOpenMode.ReadOnly;
        using var retried = PooledSqliteConnection.Open(store.ToString());
        SqliteConnection.ClearPool(retried);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OpenInContext(string connectionString, bool flowAlreadySuppressed)
    {
        var state = new object();
        var local = new AsyncLocal<object?> { Value = state };
        if (flowAlreadySuppressed)
        {
            using (ExecutionContext.SuppressFlow()) PooledSqliteConnection.Open(connectionString).Dispose();
        }
        else
        {
            PooledSqliteConnection.Open(connectionString).Dispose();
        }
        local.Value = null;
        return new WeakReference(state);
    }
}
