using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

public sealed record SteeringBinding(
    string WorkspaceId, string ProjectId, string Repository, string Area,
    IReadOnlyList<string> AllowedPaths, IReadOnlyList<string> EvidencePermissions,
    TeamMemberBudgetV1 Allowance, string DescriptorRevision, string DescriptorDigest,
    string RoleRevision, string GrantRevision, string PolicyDigest);

public sealed record SteeringActivationPreview(
    string WorkspaceId, SteeringBinding? Scope, string? ProjectName, string? Confirmation,
    IReadOnlyList<SteeringEvidenceCoverage> Evidence, string? UnavailableReason);

public sealed record SteeringEvidenceCoverage(string Source, string Status, int? RetainedCount = null,
    DateTimeOffset? LatestAtUtc = null);

// Only the server may supply these facts. A caller must resolve the current project revision,
// allowance usage and vetted effects before admitting an ordinary task API request.
internal enum SteeringCardChange
{
    BuildData,
    Credentials,
    AccessRoles,
    HumanGates,
    OwnerRoutes,
    PlatformCode,
    PublicRepository,
}

// A revert card (GP-D9 B) is bounded by one request per experiment instead of the weekly draft allowance,
// so containment is never blocked by the card that is being reverted.
internal sealed record SteeringRequest(string PrincipalId, string WorkspaceId, string ProjectId,
    string Area, string Operation, int ActivationRevision, string Confirmation,
    IReadOnlyList<string> Paths, string? EvidenceSource = null, bool Redacted = false,
    string? ExpectedRevision = null, string? CurrentRevision = null,
    int? CardsUsed = null, int? SteeringUpdatesUsed = null, SteeringCardChange? CardChange = null,
    int? RevertsRequested = null);

internal static partial class SteeringPolicy
{
    internal const string Id = "steering";
    internal const string Read = "steering.evidence.read";
    internal const string Publish = "steering.finding.publish";
    internal const string Create = "steering.card.create";
    internal const string Steer = "steering.card.steer";

    internal static readonly (SteeringRole Value, string Digest) Role = Load("role", ReadRole);
    internal static readonly (SteeringGrants Value, string Digest) Grants = Load("grants", bytes => JsonSerializer.Deserialize<SteeringGrants>(bytes,
        new JsonSerializerOptions(JsonSerializerDefaults.Web))!);

    internal static IReadOnlyList<string> Operations { get; } =
        Grants.Value.Grants.Where(grant => grant.Tier == "T1").Select(grant => grant.Operation).ToArray();

    internal static string Confirmation(SteeringBinding scope)
        => Hash(JsonSerializer.SerializeToUtf8Bytes(scope, TeamMemberDescriptorJson.Options));

    internal static bool Allows(SteeringBinding scope, SteeringRequest request, bool live)
    {
        if (scope.WorkspaceId != request.WorkspaceId || scope.ProjectId != request.ProjectId ||
            scope.Area != request.Area || Confirmation(scope) != request.Confirmation ||
            !Operations.Contains(request.Operation) || !request.Paths.All(scope.AllowedPaths.Contains))
            return false;

        return request.Operation switch
        {
            Read => request.Paths.Count == 0 && request.EvidenceSource is { } source && scope.EvidencePermissions.Contains(source),
            Publish => request.Paths.Count == 0 && request.Redacted
                && request.EvidenceSource is { } source && scope.EvidencePermissions.Contains(source),
            Create or Steer => live && request.CardChange == SteeringCardChange.BuildData && request.Paths.Count > 0
                && request.ExpectedRevision is { } expected && ReviewSubjectStore.IsValidResultSha(expected)
                && expected == request.CurrentRevision
                && (request.Operation == Create
                    ? request.RevertsRequested is { } reverts
                        ? reverts == 0
                        : request.CardsUsed >= 0 && request.CardsUsed < scope.Allowance.DraftCardsPerWeek
                    : request.RevertsRequested is null
                      && request.SteeringUpdatesUsed >= 0 && request.SteeringUpdatesUsed < scope.Allowance.ProposalsPerWeek),
            _ => false,
        };
    }

    internal static bool AllowsBuildPath(string path)
        => path == ".agent-studio/project.yml" || BuildScriptPath().IsMatch(path);

    [GeneratedRegex(@"\A\.agent-studio/build/[a-zA-Z0-9][a-zA-Z0-9_-]*\.sh\z", RegexOptions.CultureInvariant)]
    private static partial Regex BuildScriptPath();

    private static SteeringRole ReadRole(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        return AgentRoleDescriptorJson.Read<SteeringRole>(document.RootElement, fromPolicy: true);
    }

    private static (T, string) Load<T>(string kind, Func<byte[], T> read)
    {
        using var stream = typeof(SteeringPolicy).Assembly
            .GetManifestResourceStream($"Policies.team-members.steering.{kind}.v1.json")!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        return (read(bytes), Hash(bytes));
    }

    private static string Hash(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal sealed record SteeringRole(int SchemaVersion, string Id, string Revision, string Area, IReadOnlyList<string> Evidence)
        : AgentRoleDescriptorV1(SchemaVersion, Id);
    internal sealed record SteeringGrants(string Revision, IReadOnlyList<SteeringGrant> Grants);
    internal sealed record SteeringGrant(string Operation, string Tier);
}

public sealed class SteeringScopeResolver(
    IConfiguration config, ProjectRegistry projects, ProjectSettingsService settings,
    ProjectRepositoryVisibility visibility, GateRunLedger gateRuns, TimeProvider time, SteeringEvidence evidence)
{
    internal (SteeringBinding Scope, ProjectRecord Project)? Resolve(string workspaceId, TeamMemberCatalogueEntry entry)
    {
        var policy = config.GetSection("Steering:Workspaces").GetSection(workspaceId);
        if (policy["ProjectId"] is not { Length: > 0 } projectId ||
            projects.FindById(projectId) is not { Archived: false } project ||
            project.WorkspaceId != workspaceId || project.Id != projectId)
            return null;

        var repository = ReviewRepositoryAccessPolicy.CanonicalRepository(
            RemoteProjectRepositoryResolver.ResolveRepositoryUrl(project));
        if (repository is null or "github.com/agent-orc/agent-studio" ||
            repository != policy["Repository"] ||
            !visibility.AllowsPrivateSteering(project, settings.Get(project.DisplayName).RepositoryVisibility))
            return null;

        var paths = policy.GetSection("AllowedPaths").GetChildren().Select(path => path.Value ?? "")
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (paths.Length == 0 || !paths.All(SteeringPolicy.AllowsBuildPath)) return null;

        return (new SteeringBinding(workspaceId, project.Id, repository, SteeringPolicy.Role.Value.Area,
            paths, SteeringPolicy.Role.Value.Evidence, entry.Descriptor.Budget, entry.Descriptor.Revision,
            entry.Digest, SteeringPolicy.Role.Value.Revision, SteeringPolicy.Grants.Value.Revision,
            SteeringPolicy.Role.Digest + "/" + SteeringPolicy.Grants.Digest), project);
    }

    internal IReadOnlyList<SteeringEvidenceCoverage> Coverage(ProjectRecord project)
    {
        var receipts = PublishedGateEvidenceStore.Read(project.StorageLocation).Where(receipt => receipt.Passed
            && (receipt.Project == project.Id || receipt.Project == project.DisplayName)).ToArray();
        return SteeringPolicy.Role.Value.Evidence.Select(source => source switch
        {
            "gate-stage-receipts" => StageCoverage(project, source),
            "verification-receipts" => new SteeringEvidenceCoverage(source,
                receipts.Length > 0 ? "retained-green-receipts" : "missing",
                receipts.Length, receipts.Length == 0 ? null : receipts.Max(receipt => receipt.RecordedAtUtc)),
            _ => evidence.PreviewCoverage(project, source),
        }).ToArray();
    }

    private SteeringEvidenceCoverage StageCoverage(ProjectRecord project, string source)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        try
        {
            var stages = Enumerable.Range(0, 7)
                .SelectMany(offset => gateRuns.ReadAll(project.DisplayName, today.AddDays(-offset)))
                .SelectMany(run => run.Spans.Where(span => span.Stage is { } stage
                    && (stage.Project == project.Id || stage.Project == project.DisplayName)
                    && ReviewSubjectStore.IsValidResultSha(stage.Revision))
                    .Select(span => span.FinishedAtUtc ?? run.FinishedAtUtc))
                .ToArray();
            return new(source, stages.Length > 0 ? "retained-stage-receipts" : "missing",
                stages.Length, stages.Length == 0 ? null : stages.Max());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "Steering preview: gate-stage evidence is unavailable");
            return new(source, "unavailable");
        }
    }
}
