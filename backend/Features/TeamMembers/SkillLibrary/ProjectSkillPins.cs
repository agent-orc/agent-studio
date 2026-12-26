using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5258: a project pin of one skill. Run selection for the project delivers the text the
/// version store keeps for <see cref="Digest"/> (64 lowercase hexadecimal characters of SHA-256
/// over the delivered UTF-8 text, as in receipts) instead of the package text of the build.
/// </summary>
public sealed record ProjectSkillPin(string ProjectId, string SkillId, string Version, string Digest,
    string SetBy, DateTime SetAtUtc);

/// <summary>Body of <c>PUT /api/projects/{projectId}/skill-pins/{namespace}/{name}</c>.</summary>
public sealed record SetSkillPinRequest(string? Version, string? Digest);

/// <summary>A pin of one project in the Skill library detail, with the project's display name.</summary>
public sealed record SkillLibraryPin(string ProjectId, string ProjectName, string Version, string Digest,
    string SetBy, DateTime SetAtUtc);

/// <summary>The text a pin delivers. A null text means the version store no longer keeps it.</summary>
internal sealed record PinnedSkillText(string Version, string Digest, string? Text);

/// <summary>Pure rules of skill pins: the digest form and why a pin is refused.</summary>
internal static class ProjectSkillPinPolicy
{
    internal const string UnknownDigest = "unknown-skill-digest";
    internal const string VersionOutOfRange = "version-out-of-range";

    /// <summary>The receipt form of a digest. The version store form <c>sha256:&lt;hex&gt;</c> is accepted too.</summary>
    internal static string? NormalizeDigest(string? digest)
    {
        var hex = digest?.StartsWith("sha256:", StringComparison.Ordinal) is true ? digest["sha256:".Length..] : digest;
        return hex is { Length: 64 } && hex.All(character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f')
            ? hex : null;
    }

    internal static string VersionKey(string digest) => "sha256:" + digest;

    internal static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// The refusal of a pin, or null when it may be stored. A malformed digest names no kept text,
    /// and a malformed version lies outside every range. <paramref name="declaredRange"/> is the
    /// Developer role's range for the skill, null when the role does not declare it.
    /// </summary>
    internal static (string Error, string Message)? Refusal(string? version, string? digest, string? declaredRange,
        bool textKept)
    {
        if (NormalizeDigest(digest) is null || !textKept)
            return (UnknownDigest, "The version store keeps no text of this skill with that digest.");
        if (!RoleSkillValidator.IsVersion(version))
            return (VersionOutOfRange, "A pin requires a concrete semantic version such as 1.0.0.");
        if (declaredRange is null)
            return (VersionOutOfRange, "The Developer role does not declare this skill.");
        return SkillVersionRange.Satisfies(declaredRange, version)
            ? null
            : (VersionOutOfRange, $"Version {version} is outside the declared range {declaredRange}.");
    }

    /// <summary>Kept text counts only when it still hashes to the pinned digest.</summary>
    internal static string? Verified(string? text, string digest) => text is not null && Digest(text) == digest ? text : null;
}
