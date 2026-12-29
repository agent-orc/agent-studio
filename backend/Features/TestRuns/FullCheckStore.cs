using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TestRuns;

/// <summary>One transaction publishes the check and all its observations. Replayed receipts keep the first snapshot.</summary>
public sealed partial class FullCheckStore(string path, TimeProvider clock)
{
    private readonly object _writer = new();
    private const int DetailDays = FullCheckReport.DetailDays;
    private const int SummaryDays = 365;

    private SqliteConnection Open(bool readOnly = false)
    {
        if (!readOnly) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            DataSource = path, Pooling = false, ForeignKeys = true,
        }.ToString());
        try
        {
            db.Open();
            if (readOnly) return db;
            using var schema = db.CreateCommand();
            schema.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS checks (
                    id INTEGER PRIMARY KEY, project TEXT NOT NULL, run TEXT NOT NULL, ended INTEGER NOT NULL,
                    summary TEXT NOT NULL, UNIQUE(project,run));
                CREATE INDEX IF NOT EXISTS recent ON checks(project,ended DESC,id DESC);
                CREATE INDEX IF NOT EXISTS expiry ON checks(ended);
                CREATE TABLE IF NOT EXISTS tests (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, project TEXT NOT NULL, suite TEXT NOT NULL,
                    class TEXT NOT NULL, name TEXT NOT NULL, UNIQUE(project,suite,class,name));
                CREATE TABLE IF NOT EXISTS observations (
                    run INTEGER REFERENCES checks(id) ON DELETE CASCADE, test INTEGER REFERENCES tests(id),
                    outcome INTEGER NOT NULL, ms REAL, message TEXT, PRIMARY KEY(run,test)) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS history ON observations(test,run);
                CREATE TABLE IF NOT EXISTS findings (
                    project TEXT NOT NULL, test INTEGER PRIMARY KEY REFERENCES tests(id) ON DELETE CASCADE,
                    who TEXT, cause TEXT, card TEXT);
                CREATE INDEX IF NOT EXISTS failures ON observations(run,test) WHERE outcome=1;
                """;
            schema.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public void Append(string project, FullCheck check, IEnumerable<FullCheckReport> reports)
    {
        var (summary, cases) = FullCheckPolicy.Summarize(check, reports.Select(report =>
            new SuiteResults(report.Suite, report.Read())));
        lock (_writer)
        {
            using var db = Open();
            using var transaction = db.BeginTransaction();
            using var insert = db.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO checks(project,run,ended,summary) VALUES ($project,$run,$ended,$summary)
                ON CONFLICT(project,run) DO NOTHING RETURNING id
                """;
            insert.Parameters.AddWithValue("$project", project);
            insert.Parameters.AddWithValue("$run", check.RunId);
            insert.Parameters.AddWithValue("$ended", check.FinishedAtUtc.UtcTicks);
            insert.Parameters.AddWithValue("$summary", JsonSerializer.Serialize(summary));
            if (insert.ExecuteScalar() is not long id) return;

            using var add = db.CreateCommand();
            add.Transaction = transaction;
            add.CommandText = """
                INSERT OR IGNORE INTO tests(project,suite,class,name) VALUES ($project,$suite,$class,$name);
                INSERT INTO observations(run,test,outcome,ms,message)
                    SELECT $run,id,$outcome,$ms,$message FROM tests
                    WHERE project=$project AND suite=$suite AND class=$class AND name=$name;
                """;
            add.Parameters.AddWithValue("$project", project);
            add.Parameters.AddWithValue("$run", id);
            var suite = add.Parameters.Add("$suite", SqliteType.Text);
            var type = add.Parameters.Add("$class", SqliteType.Text);
            var name = add.Parameters.Add("$name", SqliteType.Text);
            var outcome = add.Parameters.Add("$outcome", SqliteType.Integer);
            var duration = add.Parameters.Add("$ms", SqliteType.Real);
            var message = add.Parameters.Add("$message", SqliteType.Text);
            add.Prepare();
            foreach (var (key, item) in cases)
            {
                suite.Value = key.Suite;
                type.Value = key.Class;
                name.Value = key.Name;
                outcome.Value = item.Outcome switch { "failed" => 1, "passed" => 0, _ => 2 };
                duration.Value = (object?)item.DurationMs ?? DBNull.Value;
                message.Value = item.Outcome == "failed" && FullCheckReport.Failure(item.Message) is { } safe
                    ? safe : DBNull.Value;
                add.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    private DateOnly? _lastSweep;

    public void Prune()
    {
        if (!File.Exists(path)) return;
        lock (_writer)
        {
            var now = clock.GetUtcNow();
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            if (_lastSweep == today) return;
            using var db = Open();
            using var transaction = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM observations WHERE outcome<>1 AND run IN (SELECT id FROM checks WHERE ended<$details);
                DELETE FROM checks WHERE ended<$summaries;
                DELETE FROM tests WHERE NOT EXISTS (SELECT 1 FROM observations WHERE test=tests.id);
                """;
            command.Parameters.AddWithValue("$details", now.AddDays(-DetailDays).UtcTicks);
            command.Parameters.AddWithValue("$summaries", now.AddDays(-SummaryDays).UtcTicks);
            command.ExecuteNonQuery();
            transaction.Commit();
            _lastSweep = today;
        }
    }
}
