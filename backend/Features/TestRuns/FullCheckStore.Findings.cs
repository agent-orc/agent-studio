using Microsoft.Data.Sqlite;

namespace AgentStudio.TestRuns;

internal sealed record FindingNotes(string? TakenBy = null, string? Cause = null, string? Card = null);
internal sealed record FailureFacts(long TestId, string Suite, string ClassName, string Name, string RunId,
    DateTimeOffset LastRed, string? Message, int RedCount, bool SameCommitPass, DateTimeOffset? LastPass,
    IReadOnlyList<string> Recent, FindingNotes Notes);

public sealed partial class FullCheckStore
{
    internal IReadOnlyList<string> SuiteNames(string project)
    {
        if (!File.Exists(path)) return [];
        using var db = Open(readOnly: true);
        using var query = db.CreateCommand();
        query.CommandText = "SELECT DISTINCT suite FROM tests WHERE project=$project ORDER BY suite";
        query.Parameters.AddWithValue("$project", project);
        using var reader = query.ExecuteReader();
        var suites = new List<string>();
        while (reader.Read()) suites.Add(reader.GetString(0));
        return suites;
    }

    internal IReadOnlyList<FailureFacts> Failures(string project, long? testId = null)
    {
        if (!File.Exists(path)) return [];
        using var db = Open(readOnly: true);
        using var snapshot = db.BeginTransaction(deferred: true);
        using var query = Query(snapshot, project, """
            SELECT id,run,ended,json_extract(summary,'$.Check.Commit') FROM checks
            WHERE project=$project ORDER BY ended DESC,id DESC;
            """, 1, 1);
        var runs = new Dictionary<long, (string Run, DateTimeOffset End, string? Commit)>();
        using (var checks = query.ExecuteReader())
            while (checks.Read())
                runs.Add(checks.GetInt64(0), (checks.GetString(1), new(checks.GetInt64(2), TimeSpan.Zero),
                    checks.IsDBNull(3) ? null : checks.GetString(3)));

        // Before the first annotation older installations only have observations.
        query.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='findings'";
        var notes = new Dictionary<long, FindingNotes>();
        if (query.ExecuteScalar() is 1L)
        {
            query.CommandText = "SELECT test,who,cause,card FROM findings WHERE project=$project";
            using var rows = query.ExecuteReader();
            while (rows.Read())
                notes.Add(rows.GetInt64(0), new(Message(rows, 1), Message(rows, 2), Message(rows, 3)));
        }

        query.CommandText = """
            WITH red AS (
                SELECT DISTINCT o.test FROM checks c JOIN observations o ON o.run=c.id
                WHERE c.project=$project AND o.outcome=1 AND ($test IS NULL OR o.test=$test)
            )
            SELECT t.id,t.suite,t.class,t.name,o.run,o.outcome,o.message FROM red
            JOIN tests t ON t.id=red.test JOIN observations o ON o.test=t.id
            JOIN checks c ON c.id=o.run WHERE t.project=$project AND c.project=$project
            ORDER BY t.id,c.ended DESC,c.id DESC
            """;
        query.Parameters.AddWithValue("$test", (object?)testId ?? DBNull.Value);
        using var reader = query.ExecuteReader();
        var result = new List<FailureFacts>();
        var strip = runs.Keys.Take(16).Reverse().ToArray();
        var more = reader.Read();
        while (more)
        {
            var id = reader.GetInt64(0);
            var suite = reader.GetString(1);
            var type = reader.GetString(2);
            var name = reader.GetString(3);
            var outcomes = new Dictionary<long, int>();
            var passed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? message = null;
            DateTimeOffset? lastPass = null;
            DateTimeOffset lastRed = default;
            string? runId = null;
            var count = 0;
            do
            {
                var run = reader.GetInt64(4);
                var outcome = reader.GetInt32(5);
                var check = runs[run];
                outcomes.Add(run, outcome);
                if (outcome == 1)
                {
                    if (count++ == 0)
                    {
                        message = Message(reader, 6);
                        lastRed = check.End;
                        runId = check.Run;
                    }
                    if (!string.IsNullOrWhiteSpace(check.Commit)) failed.Add(check.Commit);
                }
                if (outcome == 0)
                {
                    lastPass ??= check.End;
                    if (!string.IsNullOrWhiteSpace(check.Commit)) passed.Add(check.Commit);
                }
                more = reader.Read();
            } while (more && reader.GetInt64(0) == id);
            result.Add(new(id, suite, type, name, runId!, lastRed, message, count, failed.Overlaps(passed),
                lastPass, strip.Select(run => outcomes.GetValueOrDefault(run, -1) switch
                {
                    0 => "passed", 1 => "failed", 2 => "skipped", _ => "no observation",
                }).ToArray(), notes.GetValueOrDefault(id) ?? new()));
        }
        return result;
    }

    internal (DateTimeOffset From, DateTimeOffset To)? CheckWindow(string project, string run)
    {
        if (!File.Exists(path)) return null;
        using var db = Open(readOnly: true);
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT previous,ended FROM (
                SELECT run,ended,lag(ended) OVER (ORDER BY ended,id) AS previous
                FROM checks WHERE project=$project
            ) WHERE run=$run
            """;
        command.Parameters.AddWithValue("$project", project);
        command.Parameters.AddWithValue("$run", run);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var end = new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero);
        return (reader.IsDBNull(0) ? end : new DateTimeOffset(reader.GetInt64(0), TimeSpan.Zero), end);
    }

    internal FindingNotes UpdateFinding(string project, long testId, UpdateFindingRequest request, string name,
        Func<FailureFacts, string> publishCard)
    {
        FailureFacts Current() => Failures(project, testId).SingleOrDefault() ?? throw new KeyNotFoundException();

        FailureFacts failure;
        lock (_writer)
        {
            failure = Current();
            var plan = FindingPolicy.Decide(failure.Notes, request, name)
                ?? throw new InvalidOperationException("Someone has already taken this test.");
            if (!plan.CreateCard) return SaveNotes(project, testId, plan.Notes);
        }

        // Publication can scan the workspace and acquire task locks. Allow observations and notes to advance.
        var card = publishCard(failure);
        lock (_writer)
        {
            var latest = Current().Notes;
            return latest.Card is null ? SaveNotes(project, testId, latest with { Card = card }) : latest;
        }
    }

    private FindingNotes SaveNotes(string project, long testId, FindingNotes notes)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO findings(project,test,who,cause,card) VALUES ($project,$test,$who,$cause,$card)
            ON CONFLICT(test) DO UPDATE SET who=excluded.who,cause=excluded.cause,card=excluded.card
            """;
        command.Parameters.AddWithValue("$project", project);
        command.Parameters.AddWithValue("$test", testId);
        command.Parameters.AddWithValue("$who", (object?)notes.TakenBy ?? DBNull.Value);
        command.Parameters.AddWithValue("$cause", (object?)notes.Cause ?? DBNull.Value);
        command.Parameters.AddWithValue("$card", (object?)notes.Card ?? DBNull.Value);
        command.ExecuteNonQuery();
        return notes;
    }
}
