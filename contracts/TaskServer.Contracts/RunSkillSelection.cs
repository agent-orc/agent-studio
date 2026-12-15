using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

public sealed record RunSkillCandidate(string SkillId, string? Version, string? ContentDigest, int? TokenCount, string Reason);

public sealed record RunSkillReceipt(
    string SelectionId, string TaskKey, string AttemptId, string Mode, string RoleId, string RoleRevision,
    string? ForecastId, string? ForecastBaseSha, string? ForecastConfidence,
    int Revision, IReadOnlyList<RunSkillCandidate> Candidates);

public sealed record RunSkillPackage(
    string SkillId, string? Text, IReadOnlyList<string> Modes, IReadOnlyList<string> Paths)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RunSkillRuleSource? RuleSource { get; init; }
}

public sealed record RunSkillRuleSource(string Path, string Commit, string Text);

/// <summary>Frozen instruction bundle for a single Developer selection and its delivery check.</summary>
public sealed record RunSkillSelection(RunSkillReceipt Receipt, IReadOnlyList<RunSkillPackage> Packages)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RoleDescriptor { get; init; }

    public const string Included = "included";
    public const string Extension = "extension";
    public const string OmittedBudget = "omitted-budget";
    public const string SourceMissing = "source-missing";
    public const string Overflow = "skill-context-overflow";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string Preface(string? platformRules, string? skillText) => string.IsNullOrEmpty(skillText)
        ? string.Empty
        : (string.IsNullOrWhiteSpace(platformRules) ? "" : platformRules.TrimEnd() + "\n\n")
          + "## Developer skills\n\n" + skillText + "\n\n";

    [JsonIgnore]
    public string PromptText => Render(Receipt.Candidates.Where(entry => entry.Reason is Included or Extension));

    public string Render(IEnumerable<RunSkillCandidate> entries) => string.Join("\n\n",
        entries.Select(entry => Packages.Single(package => package.SkillId == entry.SkillId).Text));

    public string ExtensionPrompt(IReadOnlyList<RunSkillCandidate> entries) =>
        "Check the current task diff against the following Developer skills. Make any corrections needed, "
        + "verify the result, and finish with the task's required terminal sentinel.\n\n" + Render(entries);

    public RunSkillReceipt Revise(IReadOnlyList<RunSkillCandidate> entries) =>
        Receipt with
        {
            Revision = 2,
            Candidates = Receipt.Candidates.Select(candidate =>
                entries.FirstOrDefault(entry => entry.SkillId == candidate.SkillId) ?? candidate).ToArray(),
        };

    public static bool IsReceiptFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("skill-selection-", StringComparison.Ordinal)
            && (name.EndsWith("-r1.json", StringComparison.Ordinal) || name.EndsWith("-r2.json", StringComparison.Ordinal))
            && name.Length == "skill-selection-".Length + 24 + "-r1.json".Length;
    }

    public void WriteReceipt(string resultsDirectory, RunSkillReceipt? receipt = null)
    {
        receipt ??= Receipt;
        WriteAtomic(ReceiptPath(resultsDirectory, receipt.AttemptId, receipt.Revision), receipt);
    }

    private static string ReceiptPath(string resultsDirectory, string attemptId, int revision)
    {
        var attempt = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(attemptId)));
        return Path.Combine(resultsDirectory, $"skill-selection-{attempt[..24]}-r{revision}.json");
    }

    public IReadOnlyList<RunSkillCandidate> ReadCompletedExtension(string resultsDirectory, string attemptId)
    {
        var path = ReceiptPath(resultsDirectory, attemptId, 2);
        if (!File.Exists(path)) return [];
        var receipt = JsonSerializer.Deserialize<RunSkillReceipt>(File.ReadAllText(path), Json);
        if (receipt?.AttemptId != attemptId || receipt.SelectionId != Receipt.SelectionId || receipt.Revision != 2)
            return [];
        // The worker receipt identifies the added packages. The pin supplies the version and text.
        return Receipt.Candidates.Where(candidate => candidate.Reason == "excluded-trigger"
                && receipt.Candidates.Contains(candidate with { Reason = Extension }))
            .Select(candidate => candidate with { Reason = Extension }).ToArray();
    }

    public static void WriteAtomic<T>(string path, T value, bool overwrite = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static RunSkillSelection? Read(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<RunSkillSelection>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("Developer skill selection is empty.")
        : null;
}
