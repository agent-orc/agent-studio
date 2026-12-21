using System.Text.Json;

namespace AgentStudio.TaskServer.Contracts;

public sealed record RunSkillCandidate(string SkillId, string? Version, string? ContentDigest, int? TokenCount, string Reason);

public sealed record RunSkillReceipt(
    string SelectionId, string TaskKey, string AttemptId, string Mode, string RoleId, string RoleRevision,
    string? ForecastId, string? ForecastBaseSha, string? ForecastConfidence,
    int Revision, IReadOnlyList<RunSkillCandidate> Candidates);

public sealed record RunSkillPackage(
    string SkillId, string? Text, IReadOnlyList<string> Modes, IReadOnlyList<string> Paths)
{
    public string? RuleVersion { get; init; }
    public string? RuleContent { get; init; }
}

/// <summary>Frozen instruction bundle for a single Developer selection and its delivery check.</summary>
public sealed record RunSkillSelection(RunSkillReceipt Receipt, IReadOnlyList<RunSkillPackage> Packages)
{
    public string? RoleContent { get; init; }

    public const string Included = "included";
    public const string Extension = "extension";
    public const string OmittedBudget = "omitted-budget";
    public const string OmittedSize = "omitted-size";
    public const string SourceMissing = "source-missing";
    public const string Overflow = "skill-context-overflow";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string Preface(string? platformRules, string? skillText) => string.IsNullOrEmpty(skillText)
        ? string.Empty
        : (string.IsNullOrWhiteSpace(platformRules) ? "" : platformRules.TrimEnd() + "\n\n")
          + "## Developer skills\n\n" + skillText + "\n\n";

    [System.Text.Json.Serialization.JsonIgnore]
    public string PromptText => Render(Receipt.Candidates.Where(entry => entry.Reason is Included or Extension));

    public string Render(IEnumerable<RunSkillCandidate> entries) => string.Join("\n\n",
        entries.Select(entry => Packages.Single(package => package.SkillId == entry.SkillId).Text));

    public string ExtensionPrompt(IReadOnlyList<RunSkillCandidate> entries) =>
        "Check the current task diff against the following Developer skills. Make any corrections needed, "
        + "verify the result, and finish with the task's required terminal sentinel.\n\n" + Render(entries.Where(entry => entry.Reason == Extension));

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
        var attempt = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(receipt.AttemptId)));
        WriteAtomic(Path.Combine(resultsDirectory, $"skill-selection-{attempt[..24]}-r{receipt.Revision}.json"), receipt);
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
