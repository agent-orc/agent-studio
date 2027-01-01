using System.Text.Json;

namespace AgentStudio.TaskServer.Contracts;

public sealed record RunSkillCandidate(string SkillId, string? Version, string? ContentDigest, int? TokenCount, string Reason)
{
    /// <summary>AGT-5768: true when the role declares this skill as required. Used by session-kind selection.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Required { get; init; }
}

/// <summary>
/// AGT-5768: one catalogue package's facts for team member session-kind skill selection. The pure
/// <c>TeamMemberSkillPolicy</c> in orchestration-decisions decides only from these fields.
/// </summary>
public sealed record TeamMemberSkillEntry(string SkillId, IReadOnlyList<string> Roles, IReadOnlyList<string> Sessions,
    string? Version, string? ContentDigest, int? TokenCount);

/// <summary>
/// AGT-5768: the subset of a role's <c>RoleSkillDeclaration</c> the pure policy needs. The Runner
/// layer maps the role declarations it reads into this shape, keeping the policy free of that
/// feature's types.
/// </summary>
public sealed record TeamMemberSkillDeclaration(string SkillId, bool Required);

public sealed record RunSkillReceipt(
    string SelectionId, string TaskKey, string AttemptId, string Mode, string RoleId, string RoleRevision,
    string? ForecastId, string? ForecastBaseSha, string? ForecastConfidence,
    int Revision, IReadOnlyList<RunSkillCandidate> Candidates)
{
    public DateTimeOffset? RecordedAt { get; init; }
}

public sealed record RunSkillDeliveryEvidence(RunSkillReceipt Receipt, string Event, string? Reason, DateTimeOffset At);

public sealed record RunSkillPackage(
    string SkillId, string? Text, IReadOnlyList<string> Modes, IReadOnlyList<string> Paths)
{
    public string? RuleVersion { get; init; }
    public string? RuleContent { get; init; }

    /// <summary>Ids of the skills this package requires. Null in selections frozen before AGT-5254.</summary>
    public IReadOnlyList<string>? Requires { get; init; }

    /// <summary>Ids that conflict with this package in either direction. Null in selections frozen before AGT-5254.</summary>
    public IReadOnlyList<string>? ConflictsWith { get; init; }

    /// <summary>
    /// The product skill id a workspace package is delivered instead of (AGT-5259). It fills
    /// the role's declaration of that id. Null for product packages and older selections.
    /// </summary>
    public string? Replaces { get; init; }
}

/// <summary>Frozen instruction bundle for a single role skill selection and its delivery check.</summary>
public sealed record RunSkillSelection(RunSkillReceipt Receipt, IReadOnlyList<RunSkillPackage> Packages)
{
    public string? RoleContent { get; init; }

    /// <summary>
    /// AGT-5258: skills whose text came from a project pin during this preparation. Admission
    /// reads it once; an admitted selection is frozen without it, and workers never receive it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> PinnedSkillIds { get; init; } = [];

    public const string Included = "included";
    public const string Extension = "extension";
    public const string RequiredBy = "required-by";
    public const string ExcludedDependency = "excluded-dependency";
    public const string OmittedBudget = "omitted-budget";
    public const string OmittedSize = "omitted-size";
    public const string SourceMissing = "source-missing";
    /// <summary>AGT-5768: a declared skill whose package does not list the session kind in <c>triggers.sessions</c>.</summary>
    public const string ExcludedSession = "excluded-session";
    /// <summary>AGT-5768: a declared skill whose package does not list the role in <c>roles</c>.</summary>
    public const string NotInRole = "not-in-role";
    public const string Overflow = "skill-context-overflow";
    public const string PinMissing = "skill-pin-missing";
    public const string Conflict = "skill-conflict";
    public const string DependencyMissing = "skill-dependency-missing";

    /// <summary>True for a reason whose skill text reaches the CLI.</summary>
    public static bool IsDelivered(string? reason) => reason is Included or Extension or RequiredBy;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string Preface(string? platformRules, string? skillText, string heading = "Developer skills") =>
        string.IsNullOrEmpty(skillText)
        ? string.Empty
        : (string.IsNullOrWhiteSpace(platformRules) ? "" : platformRules.TrimEnd() + "\n\n")
          + "## " + heading + "\n\n" + skillText + "\n\n";

    [System.Text.Json.Serialization.JsonIgnore]
    public string PromptText => Render(Receipt.Candidates.Where(entry => IsDelivered(entry.Reason)));

    public string Render(IEnumerable<RunSkillCandidate> entries) => string.Join("\n\n",
        entries.Select(entry => Packages.Single(package => package.SkillId == entry.SkillId).Text));

    public string ExtensionPrompt(IReadOnlyList<RunSkillCandidate> entries) =>
        "Check the current task diff against the following Developer skills. Make any corrections needed, "
        + "verify the result, and finish with the task's required terminal sentinel.\n\n" + Render(entries.Where(entry => entry.Reason == Extension));

    /// <summary>The next receipt revision, with <paramref name="entries"/> applied over the current candidates.</summary>
    public RunSkillReceipt Revise(IReadOnlyList<RunSkillCandidate> entries) =>
        Receipt with
        {
            Revision = Receipt.Revision + 1,
            Candidates = Receipt.Candidates.Select(candidate =>
                entries.FirstOrDefault(entry => entry.SkillId == candidate.SkillId) ?? candidate).ToArray(),
        };

    public static bool IsReceiptFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("skill-selection-", StringComparison.Ordinal)
            && name.Length == "skill-selection-".Length + 24 + "-r1.json".Length
            && name[^8..^6] == "-r" && name[^6] is >= '1' and <= '9'
            && name.EndsWith(".json", StringComparison.Ordinal);
    }

    public void WriteReceipt(string resultsDirectory, RunSkillReceipt? receipt = null)
    {
        receipt ??= Receipt;
        var attempt = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(receipt.AttemptId)));
        WriteAtomic(Path.Combine(resultsDirectory, $"skill-selection-{attempt[..24]}-r{receipt.Revision}.json"),
            receipt with { RecordedAt = DateTimeOffset.UtcNow });
    }

    public void WriteDeliveryEvidence(string resultsDirectory, string kind, string? reason = null,
        IReadOnlyList<RunSkillCandidate>? candidates = null)
    {
        var entries = candidates ?? Receipt.Candidates.Where(candidate => kind == "delivered"
            ? candidate.Reason is Included or RequiredBy
            : reason == Overflow ? candidate.Reason == OmittedBudget
            : candidate.Reason == "excluded-trigger").ToArray();
        if (entries.Count == 0) return;
        var attempt = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Receipt.AttemptId)));
        foreach (var candidate in entries)
        {
            var identity = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { candidate.SkillId, candidate.ContentDigest }, Json))));
            var path = Path.Combine(resultsDirectory, $"skill-delivery-{attempt[..24]}-{identity[..24]}-{kind}.json");
            if (File.Exists(path)) continue;
            try
            {
                WriteAtomic(path, new RunSkillDeliveryEvidence(Receipt with { Candidates = [candidate] },
                    kind, reason, DateTimeOffset.UtcNow), overwrite: false);
            }
            catch (IOException) when (File.Exists(path)) { }
        }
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
