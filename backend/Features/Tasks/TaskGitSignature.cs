using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentStudio.Tasks;

/// <summary>Only durable facts which can change a task's Git verdict.</summary>
internal static class TaskGitSignature
{
    // Published task snapshots treat their Git collections as read-only.
    // A replacement snapshot gets its own entry, and concurrent readers
    // evaluate only the Lazy stored for that snapshot.
    private static readonly ConditionalWeakTable<TaskInfo, Lazy<string>> Signatures = new();

    internal static string For(TaskInfo task) =>
        Signatures.GetValue(task, static snapshot => new Lazy<string>(() => Compute(snapshot))).Value;

    private static string Compute(TaskInfo task)
    {
        // Hash the UTF-8 JSON directly: the same bytes as encoding the
        // serialized string, without the intermediate string.
        var input = JsonSerializer.SerializeToUtf8Bytes(new
        {
            task.Id,
            task.TaskKey,
            task.State,
            task.WatchPath,
            task.FolderPath,
            task.IntegrationBranch,
            task.NoBranchExpected,
            task.Commits,
            task.Commit,
            task.IntegrationRecords,
            task.Provenance,
        });
        return Convert.ToHexString(SHA256.HashData(input));
    }
}
