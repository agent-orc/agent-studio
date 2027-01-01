using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

internal sealed record BriefHoldReview(string Id, string ProjectId, string InstanceId, string? TaskId, BriefCheckInput Input,
    IReadOnlyList<BriefCheckFinding> Findings)
{
    internal static StudioBriefHoldEvidence Evidence(string hash, IReadOnlyList<BriefCheckFinding> findings) =>
        new(hash, findings.Select(finding => StudioDecisionSource.Capture("finding", "brief-check", new
        {
            Item = Normalize(finding.Item),
            Text = Normalize(string.IsNullOrWhiteSpace(finding.Quote) ? finding.Proposal : finding.Quote),
        }).Revision).Distinct(StringComparer.Ordinal).ToArray());

    private static string Normalize(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
}

internal sealed record BriefHoldVerdict(string Verdict, string Reason, string Sensitivity, string SensitivityReason,
    string? RequiredChange, IReadOnlyList<DecisionCitationV1> Citations)
{
    internal const string Release = "release";
    internal const string Edit = "release-after-edit";
    internal const string Keep = "keep";

    internal static BriefHoldVerdict? Parse(string? output)
    {
        var start = output?.IndexOf('{') ?? -1;
        var end = output?.LastIndexOf('}') ?? -1;
        if (start < 0 || end <= start) return null;
        try
        {
            using var json = JsonDocument.Parse(output![start..(end + 1)]);
            var root = json.RootElement;
            string? Text(string name, int maxLength) =>
                root.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String
                && item.GetString()?.Trim() is { Length: > 0 } text && text.Length <= maxLength ? text : null;

            var verdict = Text("verdict", 30);
            var reason = Text("reason", 2000);
            var sensitivity = Text("sensitivity", 30);
            var sensitivityReason = Text("sensitivityReason", 500);
            var change = Text("requiredChange", 2000);
            if (verdict is not (Release or Edit or Keep) || reason is null
                || sensitivity is not ("sensitive" or "not-sensitive") || sensitivityReason is null
                || sensitivityReason.Contains('\n') || sensitivityReason.Contains('\r')
                || (verdict == Edit && change is null)
                || !DecisionCitationV1.TryRead(root, out var citations))
                return null;

            return new(verdict, reason, sensitivity, sensitivityReason, verdict == Edit ? change : null, citations ?? []);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
