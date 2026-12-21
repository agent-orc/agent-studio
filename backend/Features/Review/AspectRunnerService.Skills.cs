using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

public sealed partial class AspectRunnerService
{
    internal sealed record SkillPrompt(string Prompt, string? Omission, IReadOnlyList<StudioDecisionVersion> Versions, int BlockLength = 0);

    internal static RunSkillReceipt? ReadReviewSkillReceipt(string folder, string? sourceAttempt = null)
    {
        var results = TaskPaths.ResultsDir(folder);
        if (!Directory.Exists(results)) return null;
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        return new DirectoryInfo(results).EnumerateFiles("skill-selection-*.json")
            .Where(file => RunSkillSelection.IsReceiptFile(file.Name))
            .Select(file => (File: file, Receipt: JsonSerializer.Deserialize<RunSkillReceipt>(File.ReadAllText(file.FullName), json)))
            .Where(item => item.Receipt is not null && (sourceAttempt is null || item.Receipt.AttemptId == sourceAttempt))
            .GroupBy(item => item.Receipt!.AttemptId)
            .Select(group => group.OrderByDescending(item => item.Receipt!.Revision).First())
            .OrderByDescending(item => item.File.LastWriteTimeUtc)
            .ThenByDescending(item => item.File.Name, StringComparer.Ordinal)
            .Select(item => item.Receipt)
            .FirstOrDefault();
    }

    internal SkillPrompt IncludeReviewSkills(string prompt, string aspect, RunSkillReceipt? receipt)
    {
        var candidates = receipt?.Candidates.Where(candidate =>
            candidate.Reason is RunSkillSelection.Included or RunSkillSelection.Extension
            && (aspect == "code-quality" || aspect == "visual-review" && candidate.SkillId == "studio/design"))
            .ToArray() ?? [];
        if (candidates.Length == 0) return new(prompt, null, []);

        var block = new StringBuilder("\n\n## Skills delivered to the implementation\n");
        var versions = new List<StudioDecisionVersion>();
        foreach (var candidate in candidates)
        {
            var digest = "sha256:" + candidate.ContentDigest;
            var content = _versions?.KeptVersion(StudioVersionKinds.Skill, candidate.SkillId, digest)?.Content;
            if (content is null || digest != "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content))))
                return Omit($"kept content unavailable for {candidate.SkillId} ({digest})");
            block.Append("\n### ").Append(candidate.SkillId).Append(" (").Append(digest).Append(")\n\n").Append(content).Append('\n');
            versions.Add(new(StudioVersionKinds.Skill, candidate.SkillId, digest) { Number = candidate.Version });
        }

        block.Append(ReviewFindingIdentity.SkillFindingInstructions);

        // The remote executor reserves this complete block separately from its
        // bounded shared context and aspect instructions.
        var fits = prompt.Length + block.Length <= ReviewAspectBudgetDefaults.MaximumContextCharacters;
        return fits ? new(prompt + block, null, versions, block.Length) : Omit("aspect prompt limit exceeded");

        SkillPrompt Omit(string reason)
        {
            var note = $"Skills delivered to the implementation omitted: {reason}.";
            return new(prompt, note, []);
        }
    }

    /// <summary>
    /// AGT-5267: keeps the findings of one aspect reply that name a skill the aspect received.
    /// The review result never depends on this index, so a failed write only logs.
    /// </summary>
    internal void RecordReviewSkillFindings(string project, string job, string taskKey, string attempt, string aspect,
        IReadOnlyList<ReviewFindingClaim>? findings)
    {
        if (_versions is null || findings is not { Count: > 0 }) return;
        try { _versions.RecordReviewSkillFindings(project, job, taskKey, attempt, aspect, findings, DateTimeOffset.UtcNow); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            SilentCatch.Warn(ex, "Review findings about skills could not be indexed.");
        }
    }

    internal void CaptureReviewSkillVersions(string project, string job, string attempt, string aspect,
        string? cli, string? model, string? thinking, IReadOnlyList<StudioDecisionVersion> skills)
    {
        if (skills.Count == 0 || _versions is null) return;
        var at = DateTime.UtcNow;
        var run = StudioRunIds.Review(project, job, attempt + ":" + aspect);
        _versions.StartRun(run, StudioVersionIdentity.Union(
            _versions.Capture?.Run(project, $"review-aspect-{aspect}.md", cli, model, thinking, at), skills), at);
        // Visual review may already have captured its design rule and model.
        _versions.AddRunVersions(run, skills);
    }
}
