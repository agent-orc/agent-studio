using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TestRuns;

public sealed partial class FullCheckStore
{
    private static SqliteCommand Query(SqliteTransaction snapshot, string project, string sql,
        int page, int pageSize)
    {
        var query = snapshot.Connection!.CreateCommand();
        query.Transaction = snapshot;
        query.CommandText = sql;
        query.Parameters.AddWithValue("$project", project);
        query.Parameters.AddWithValue("$limit", pageSize);
        query.Parameters.AddWithValue("$offset", (page - 1L) * pageSize);
        return query;
    }

    private static TestPageResponse<T> Page<T>(SqliteCommand query, int page, int size, Func<SqliteDataReader, T> map)
    {
        using var reader = query.ExecuteReader();
        reader.Read();
        var total = reader.GetInt32(0);
        reader.NextResult();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(map(reader));
        return new(rows, total, page, size);
    }

    public TestPageResponse<FullCheckListResponse> List(string project, int page, int size)
    {
        if (!File.Exists(path)) return new([], 0, page, size);
        using var db = Open(readOnly: true);
        using var snapshot = db.BeginTransaction(deferred: true);
        using var query = Query(snapshot, project, """
            SELECT count(*) FROM checks WHERE project=$project;
            SELECT summary FROM checks WHERE project=$project ORDER BY ended DESC,id DESC LIMIT $limit OFFSET $offset;
            """, page, size);
        return Page(query, page, size, reader =>
        {
            var summary = JsonSerializer.Deserialize<CheckSummary>(reader.GetString(0))!;
            return new FullCheckListResponse(summary.Check with { Stages = [] }, summary.Suites.Count,
                summary.Suites.Sum(item => item.Total), summary.RedCount);
        });
    }

    public CheckDetailResponse? Detail(string project, string runId, int page, int size, int suitePage, int stagePage = 1)
    {
        if (!File.Exists(path)) return null;
        using var db = Open(readOnly: true);
        using var snapshot = db.BeginTransaction(deferred: true);
        using var query = Query(snapshot, project,
            "SELECT summary FROM checks WHERE project=$project AND run=$run", page, size);
        query.Parameters.AddWithValue("$run", runId);
        if (query.ExecuteScalar() is not string json) return null;
        var summary = JsonSerializer.Deserialize<CheckSummary>(json)!;
        query.CommandText = """
            SELECT count(*) FROM observations WHERE outcome=1 AND run=(SELECT id FROM checks WHERE project=$project AND run=$run);
            SELECT t.id,t.suite,t.class,t.name,o.ms,o.message FROM observations o JOIN tests t ON t.id=o.test
            WHERE o.run=(SELECT id FROM checks WHERE project=$project AND run=$run) AND o.outcome=1
            ORDER BY t.suite,t.class,t.name LIMIT $limit OFFSET $offset;
            """;
        var red = Page(query, page, size, reader => new CheckFailureResponse(reader.GetInt64(0), reader.GetString(1),
            reader.GetString(2), reader.GetString(3), Duration(reader, 4), Message(reader, 5)));
        var suiteOffset = Math.Min((suitePage - 1L) * size, summary.Suites.Count);
        var stageOffset = Math.Min((stagePage - 1L) * size, summary.Check.Stages.Count);
        var check = summary.Check with { Stages = summary.Check.Stages.Skip((int)stageOffset).Take(size).ToArray() };
        return new(check, new(summary.Suites.Skip((int)suiteOffset).Take(size).ToArray(),
            summary.Suites.Count, suitePage, size), red, summary.Check.Stages.Count, stagePage);
    }

    public TestPageResponse<TestObservationResponse>? History(string project, long testId, int page, int size)
    {
        if (!File.Exists(path)) return null;
        using var db = Open(readOnly: true);
        using var snapshot = db.BeginTransaction(deferred: true);
        using var query = Query(snapshot, project, """
            SELECT suite FROM tests WHERE project=$project AND id=$test
            """, page, size);
        query.Parameters.AddWithValue("$test", testId);
        if (query.ExecuteScalar() is not string suite) return null;
        query.Parameters.AddWithValue("$suite", suite);
        query.CommandText = """
            SELECT count(*) FROM checks WHERE project=$project;
            SELECT c.run,c.ended,o.outcome,o.ms,o.message,
                CASE WHEN o.test IS NULL THEN EXISTS (SELECT 1 FROM json_each(c.summary,'$.Suites')
                    WHERE json_extract(value,'$.Suite')=$suite AND json_extract(value,'$.Status')='no result') END
            FROM checks c
            LEFT JOIN observations o ON o.run=c.id AND o.test=$test
            WHERE c.project=$project ORDER BY c.ended DESC,c.id DESC LIMIT $limit OFFSET $offset;
            """;
        var cutoff = clock.GetUtcNow().AddDays(-DetailDays).UtcTicks;
        return Page(query, page, size, reader =>
        {
            var ended = new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero);
            var outcome = reader.IsDBNull(2) ? null : (int?)reader.GetInt32(2);
            var label = outcome switch
            {
                0 => "passed", 1 => "failed", 2 => "skipped",
                _ when ended.UtcTicks < cutoff => "expired",
                _ when reader.GetBoolean(5) => "no result",
                _ => "not run",
            };
            return new TestObservationResponse(reader.GetString(0), ended, label, Duration(reader, 3), Message(reader, 4));
        });
    }

    public TestStatisticsPageResponse Statistics(string project, bool failedOnly, int page, int size)
    {
        var to = clock.GetUtcNow();
        var fromUtc = to.AddDays(-DetailDays);
        if (!File.Exists(path)) return new([], 0, page, size, fromUtc, to);
        using var db = Open(readOnly: true);
        using var snapshot = db.BeginTransaction(deferred: true);
        using var query = Query(snapshot, project, """
            SELECT count(*) FROM tests t WHERE t.project=$project AND ($red=0 OR EXISTS
                (SELECT 1 FROM observations WHERE test=t.id AND outcome=1));
            WITH samples AS (
                SELECT t.id,t.suite,t.class,t.name,o.outcome,
                    CASE WHEN c.ended BETWEEN $from AND $to THEN o.ms END AS duration
                FROM (SELECT * FROM tests t WHERE t.project=$project AND ($red=0 OR EXISTS
                    (SELECT 1 FROM observations WHERE test=t.id AND outcome=1))
                    ORDER BY suite,class,name LIMIT $limit OFFSET $offset) t
                JOIN observations o ON o.test=t.id
                JOIN checks c ON c.id=o.run
            )
            SELECT id,suite,class,name,coalesce(sum(duration),0),
                CASE WHEN count(duration)>=5 THEN avg(duration) END,sum(outcome=1)
            FROM samples GROUP BY id ORDER BY suite,class,name;
            """, page, size);
        query.Parameters.AddWithValue("$red", failedOnly);
        query.Parameters.AddWithValue("$from", fromUtc.UtcTicks);
        query.Parameters.AddWithValue("$to", to.UtcTicks);
        var results = Page(query, page, size, reader => new TestStatisticsResponse(reader.GetInt64(0), reader.GetString(1),
            reader.GetString(2), reader.GetString(3), reader.GetDouble(4), Duration(reader, 5), reader.GetInt32(6)));
        return new(results.Items, results.Total, page, size, fromUtc, to);
    }

    private static double? Duration(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetDouble(index);
    private static string? Message(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
}
