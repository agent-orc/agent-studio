using System.Security.Cryptography;
using System.Text;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;

namespace AgentStudio.Tasks;

public partial class TaskMutationService
{
    private readonly object _quickWishGate = new();

    private static int FirstReadyOrder(IEnumerable<int> orders)
    {
        var minimum = orders.DefaultIfEmpty().Min();
        return minimum == int.MinValue ? minimum : minimum - 1;
    }

    // A project-scoped request has one exact identity, even after the card leaves Ready.
    internal TaskInfo? QuickWish(string project, string requestId, string text, string target, string actor,
        Func<string?> refusal, out string? problem)
    {
        problem = null;
        var entry = _scanner.GetWatchPaths().FirstOrDefault(path => path.Name == project);
        if (entry is null) return null;
        var identity = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(project + "\n" + requestId)));
        var id = $"quick-{identity}";
        lock (_quickWishGate)
        {
            if (_scanner.GetResidentIdentityFacts().FirstOrDefault(card => card.CreationSource == id
                    && card.ProjectName == project) is { } existing)
                return existing;
            problem = refusal();
            if (problem is not null) return null;
            var request = new CreateTaskRequest
            {
                Id = id, Title = text.Split('\n', 2)[0].Trim(), PromptMarkdown = text, TargetState = TaskStates.Ready,
                Mode = TaskModes.Coding, CreatedBy = actor, CreationSource = id,
            };
            var mark = new QuickMark { Target = target, At = DateTime.UtcNow, By = actor };
            // Publish the prompt, mark and lane together before the first pickup.
            var created = CreateJob(request, initialReferences: null, destination: entry, createExact: true, quick: mark);
            return created is null ? null : _scanner.FindPublishedJob(created, entry.Path);
        }
    }
}
