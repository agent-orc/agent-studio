using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.Git;

/// <summary>
/// Incremental <c>card_git_facts</c> writes. A publish writes the rows that
/// are new or differ and deletes the rows of cards that left the repository,
/// so a row keeps the generation that last wrote it.
/// </summary>
public sealed partial class GitFactStore
{
    /// <summary>
    /// The pointer condition on <c>git_ref_generations</c>. The newest matching
    /// row is the current one: after a rollback an older release publishes with
    /// its own state and leaves a lower row of the other state behind.
    /// </summary>
    private const string IsLiveGeneration =
        $"state IN ('{GitFactStoreSchema.CurrentGeneration}', '{GitFactStoreSchema.IncrementalGeneration}')";

    /// <summary>What the last committed publish of this process left stored, per repository.</summary>
    private readonly Dictionary<string, StoredCardRows> _storedCardRows = new(StringComparer.Ordinal);

    /// <summary>Applies the difference between the stored rows and <paramref name="cards"/>; returns what it did.</summary>
    private static GitCardRowPlan WriteCardRows(SqliteConnection connection, SqliteTransaction transaction,
        string repoId, long generation, IReadOnlyList<CardGitFactRow> cards,
        IReadOnlyDictionary<string, string> stored)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var plan = GitCardRowPolicy.Plan(stored, cards.Select(card => (card.TaskKey,
            HashCardRow(hasher, card.InputSignature, card.Facts, card.ErrorCode))).ToArray());
        using (var upsert = Command(connection, transaction, """
            INSERT INTO card_git_facts (repo_id, task_key, input_signature, generation, facts, error_code)
            VALUES ($repo, $key, $signature, $generation, $facts, $error)
            ON CONFLICT (repo_id, task_key) DO UPDATE SET
              input_signature = excluded.input_signature, generation = excluded.generation,
              facts = excluded.facts, error_code = excluded.error_code
            """, ("$repo", repoId), ("$key", ""), ("$signature", ""),
            ("$generation", generation), ("$facts", null), ("$error", null)))
        {
            foreach (var index in plan.Writes)
            {
                var card = cards[index];
                upsert.Parameters["$key"].Value = card.TaskKey;
                upsert.Parameters["$signature"].Value = card.InputSignature;
                upsert.Parameters["$facts"].Value = (object?)card.Facts ?? DBNull.Value;
                upsert.Parameters["$error"].Value = (object?)card.ErrorCode ?? DBNull.Value;
                upsert.ExecuteNonQuery();
            }
        }
        using (var delete = Command(connection, transaction,
            "DELETE FROM card_git_facts WHERE repo_id = $repo AND task_key = $key",
            ("$repo", repoId), ("$key", "")))
        {
            foreach (var key in plan.Deletes)
            {
                delete.Parameters["$key"].Value = key;
                delete.ExecuteNonQuery();
            }
        }
        return plan;
    }

    /// <summary>Reads every stored row once: the first publish of a process, or one after a publish that did not commit.</summary>
    private static Dictionary<string, string> ReadCardRowHashes(SqliteConnection connection,
        SqliteTransaction transaction, string repoId)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var command = Command(connection, transaction,
            "SELECT task_key, input_signature, facts, error_code FROM card_git_facts WHERE repo_id = $repo",
            ("$repo", repoId));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            hashes[reader.GetString(0)] = HashCardRow(hasher, reader.GetString(1),
                OptionalString(reader, 2), OptionalString(reader, 3));
        return hashes;
    }

    private static string HashCardRow(IncrementalHash hasher, string signature, string? facts, string? errorCode)
    {
        Append(signature);
        Append(facts);
        Append(errorCode);
        return Convert.ToHexString(hasher.GetHashAndReset());

        // The length separates the fields and tells null from an empty text.
        void Append(string? value)
        {
            var length = value?.Length ?? -1;
            hasher.AppendData(MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in length)));
            hasher.AppendData(MemoryMarshal.AsBytes(value.AsSpan()));
        }
    }

    /// <summary>Row hashes by task key, valid only while <paramref name="Generation"/> is the newest stored one.</summary>
    private sealed record StoredCardRows(long Generation, IReadOnlyDictionary<string, string> Hashes);
}
