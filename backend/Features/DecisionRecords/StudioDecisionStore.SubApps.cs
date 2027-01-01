using System.Text.Json;

namespace AgentStudio.DecisionRecords;

internal sealed record SubAppAnswer(string Id, DateOnly Day, string Choice, string? Comment, string Actor,
    DateTimeOffset AnsweredAt, DateOnly? NextDay, string? Project, string? Card = null)
{
    internal static string Key(string id, DateOnly day) => FormattableString.Invariant($"sub-app-review|{id}|{day:yyyy-MM-dd}");
    internal string Occurrence => Key(Id, Day);
    internal bool Pending => Project is not null && Card is null;
}

public sealed partial class StudioDecisionStore
{
    internal SubAppAnswer? LastReview(string id)
    {
        if (_path is null || !File.Exists(_path)) return null;
        using var connection = Open();
        using var query = Command(connection, null,
            "SELECT body FROM sub_app_reviews WHERE app = $app ORDER BY day DESC LIMIT 1", ("$app", id));
        return query.ExecuteScalar() is string body ? JsonSerializer.Deserialize<SubAppAnswer>(body, Json) : null;
    }

    // Reserve the choice before publishing a card. Another browser can only finish the same request.
    internal SubAppAnswer? AnswerReview(SubAppAnswer proposed, Func<SubAppAnswer, string?> createCard)
    {
        using var writing = Writing();
        using var connection = Open();
        using (var reserve = connection.BeginTransaction(deferred: false))
        {
            using var insert = Command(connection, reserve, """
                INSERT INTO sub_app_reviews (occurrence, app, day, body) VALUES ($key, $app, $day, $body)
                ON CONFLICT(occurrence) DO NOTHING
                """, ("$key", proposed.Occurrence), ("$app", proposed.Id), ("$day", proposed.Day), ("$body", Serialize(proposed)));
            insert.ExecuteNonQuery();
            reserve.Commit();
        }

        using var transaction = connection.BeginTransaction(deferred: false);
        using var read = Command(connection, transaction,
            "SELECT body FROM sub_app_reviews WHERE occurrence = $key", ("$key", proposed.Occurrence));
        var answer = JsonSerializer.Deserialize<SubAppAnswer>((string)read.ExecuteScalar()!, Json)!;
        if (answer.Choice != proposed.Choice) return null;
        if (!answer.Pending) return answer;

        // A crash between publication and commit leaves the reservation. The exact card id
        // lets the retry recover that publication, even after a restart.
        if (createCard(answer) is not { } card) return null;
        answer = answer with { Card = card };
        using var finish = Command(connection, transaction,
            "UPDATE sub_app_reviews SET body = $body WHERE occurrence = $key",
            ("$key", answer.Occurrence), ("$body", Serialize(answer)));
        finish.ExecuteNonQuery();
        transaction.Commit();
        return answer;
    }
}
