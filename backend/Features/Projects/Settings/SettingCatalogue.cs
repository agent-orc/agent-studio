using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Deploy;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Projects;

internal enum SettingAccess { Project, Owner, Approval, Deploy, Release }

internal sealed record SettingDefinition(string Property, string Type, JsonElement BuiltIn,
    Func<ProjectSettings, JsonElement>? Read, Func<ProjectSettings, JsonElement, ProjectSettings>? Write,
    Func<JsonElement, bool> Valid, SettingAccess Access, Func<WorkspaceSettings, int?>? Workspace = null,
    Func<DeploySettingsResponse, JsonElement>? ReadDeploy = null,
    Func<DeploySettingsResponse, JsonElement, DeploySettingsResponse>? WriteDeploy = null)
{
    internal string Id { get; } = JsonNamingPolicy.CamelCase.ConvertName(Property);
    internal bool IsDeploy => Access == SettingAccess.Deploy;
    internal bool OwnerOnly => Access != SettingAccess.Project;
    internal bool SecondFactor => Access == SettingAccess.Release;
}

internal static class SettingCatalogue
{
    internal static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static readonly ProjectSettings Defaults = ProjectExecutionPolicy.Migrate(new());
    private static SettingDefinition Project<T>(string name, Func<ProjectSettings, T> read,
        Func<ProjectSettings, T, ProjectSettings> write, Func<T, bool>? valid = null,
        SettingAccess access = SettingAccess.Project, Func<WorkspaceSettings, int?>? workspace = null,
        object? fallback = null)
    {
        var type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return new(name, Kind(type), JsonSerializer.SerializeToElement(fallback ?? (object?)read(Defaults), Web),
            p => JsonSerializer.SerializeToElement(read(p), Web),
            (p, value) => write(p, value.Deserialize<T>(Web)!),
            value => value.Deserialize<T>(Web) is { } parsed && (valid is null || valid(parsed)),
            access, workspace);
    }

    private static string Kind(Type type) => type == typeof(bool) ? "boolean"
        : type == typeof(int) ? "integer" : type == typeof(string) ? "string" : "object";

    private static SettingDefinition Deploy<T>(string name, T initial, Func<DeploySettingsResponse, T> read,
        Func<DeploySettingsResponse, T, DeploySettingsResponse> write, Func<T, bool>? valid = null) =>
        new(name, Kind(typeof(T)), JsonSerializer.SerializeToElement(initial), null, null,
            value => value.Deserialize<T>(Web) is { } parsed && (valid is null || valid(parsed)), SettingAccess.Deploy,
            ReadDeploy: p => JsonSerializer.SerializeToElement(read(p), Web),
            WriteDeploy: (p, value) => write(p, value.Deserialize<T>(Web)!));

    internal static readonly SettingDefinition[] All =
    [
        Project(nameof(ProjectSettings.BriefCheck), p => p.BriefCheck?.Enabled,
            (p, v) => p with { BriefCheck = (p.BriefCheck ?? new()) with { Enabled = v } }, fallback: true),
        Project(nameof(ProjectSettings.PickupMode), p => p.PickupMode, (p, v) => p with { PickupMode = v },
            v => PickupModes.All.Contains(v!)),
        Project(nameof(ProjectSettings.ExecutionLocation), p => p.ExecutionLocation,
            (p, v) => p with { ExecutionLocation = v }, v => !string.IsNullOrWhiteSpace(v) && v == v.Trim()),
        Project(nameof(ProjectSettings.MaxParallelism), p => p.MaxParallelism, (p, v) => p with { MaxParallelism = v }, v => v >= 1),
        Project(nameof(ProjectSettings.Testing), p => p.Testing?.Strategy,
            (p, v) => p with { Testing = v is null ? null : new() { Strategy = v } },
            v => TestingStrategies.Normalize(v) == v, fallback: TestingStrategies.Default),
        Project(nameof(ProjectSettings.ScopedReviewAfterFinding), p => p.ScopedReviewAfterFinding, (p, v) => p with { ScopedReviewAfterFinding = v }),
        Project(nameof(ProjectSettings.ScopedReviewMaximumDeltaFiles), p => p.ScopedReviewMaximumDeltaFiles,
            (p, v) => p with { ScopedReviewMaximumDeltaFiles = v }, v => v is >= 0 and <= 1000),
        Project(nameof(ProjectSettings.RequireDifferentReviewHost), p => p.RequireDifferentReviewHost, (p, v) => p with { RequireDifferentReviewHost = v }),
        Project(nameof(ProjectSettings.AutomaticFailureContinuationsEnabled), p => p.AutomaticFailureContinuationsEnabled,
            (p, v) => p with { AutomaticFailureContinuationsEnabled = v }),
        Project(nameof(ProjectSettings.MaxDeliveredReviewRounds), p => p.MaxDeliveredReviewRounds,
            (p, v) => p with { MaxDeliveredReviewRounds = v }, v => v is >= 1 and <= 20),
        Project(nameof(ProjectSettings.MaxReviewConcernRounds), p => p.MaxReviewConcernRounds,
            (p, v) => p with { MaxReviewConcernRounds = v }, v => v is >= 0 and <= 10),
        Project(nameof(ProjectSettings.MaxAutoReissueAttempts), p => p.MaxAutoReissueAttempts,
            (p, v) => p with { MaxAutoReissueAttempts = v }, v => v is >= 0 and <= 20, fallback: 2),
        Project(nameof(ProjectSettings.CauseBreakerEnabled), p => p.CauseBreakerEnabled, (p, v) => p with { CauseBreakerEnabled = v }),
        Project(nameof(ProjectSettings.CauseBreakerAttemptThreshold), p => p.CauseBreakerAttemptThreshold,
            (p, v) => p with { CauseBreakerAttemptThreshold = v }, v => v is >= 1 and <= CauseBreakerPolicy.MaxThreshold),
        Project(nameof(ProjectSettings.CauseBreakerCardThreshold), p => p.CauseBreakerCardThreshold,
            (p, v) => p with { CauseBreakerCardThreshold = v }, v => v is >= 1 and <= CauseBreakerPolicy.MaxThreshold),
        Project(nameof(ProjectSettings.CauseBreakerWindowHours), p => p.CauseBreakerWindowHours,
            (p, v) => p with { CauseBreakerWindowHours = v }, v => v is >= 1 and <= CauseBreakerPolicy.MaxWindowHours),
        Project(nameof(ProjectSettings.BatchGate), p => p.BatchGate, (p, v) => p with { BatchGate = v },
            v => v.IsValid && v.Scope is "documentation" or "code"),
        Project(nameof(ProjectSettings.AutoPushStrategy), p => p.AutoPushStrategy, (p, v) => p with { AutoPushStrategy = v }, v => AutoPushStrategies.All.Contains(v!)),
        Project(nameof(ProjectSettings.IntegrationGateReviewReuse), p => p.IntegrationGateReviewReuse, (p, v) => p with { IntegrationGateReviewReuse = v }),
        Project(nameof(ProjectSettings.AcceptanceRailMayAccept), p => p.AcceptanceRailMayAccept, (p, v) => p with { AcceptanceRailMayAccept = v }, access: SettingAccess.Approval),
        Deploy(nameof(DeploySettingsResponse.DeployClass), DeployClasses.K2, p => p.DeployClass,
            (p, v) => p with { DeployClass = v }, DeployClasses.IsValid),
        Deploy(nameof(DeploySettingsResponse.BetaReleaseBy), BetaReleaseModes.Owner, p => p.BetaReleaseBy,
            (p, v) => p with { BetaReleaseBy = v }, BetaReleaseModes.IsValid),
        Deploy(nameof(DeploySettingsResponse.HoldAutomatic), false, p => p.HoldAutomatic,
            (p, v) => p with { HoldAutomatic = v }),
        Deploy(nameof(DeploySettingsResponse.QuickChanges), QuickChangeModes.Off, p => p.QuickChanges,
            (p, v) => p with { QuickChanges = v }, QuickChangeModes.IsValid),
        Deploy(nameof(DeploySettingsResponse.QuickScope), QuickScopes.Interface, p => p.QuickScope,
            (p, v) => p with { QuickScope = v }, v => v is QuickScopes.Interface or QuickScopes.InterfaceAndServer),
        Deploy(nameof(DeploySettingsResponse.QuickChangeGoal), QuickChangeLimits.DefaultGoal, p => p.QuickChangeGoal,
            (p, v) => p with { QuickChangeGoal = v }, v => v is >= QuickChangeLimits.Lowest and <= QuickChangeLimits.Highest),
        Deploy(nameof(DeploySettingsResponse.QuickChangeHoldLine), QuickChangeLimits.DefaultHoldLine, p => p.QuickChangeHoldLine,
            (p, v) => p with { QuickChangeHoldLine = v }, v => v is >= QuickChangeLimits.Lowest and <= QuickChangeLimits.Highest),
        Project(nameof(ProjectSettings.ReleaseAfterGreenDeploy), p => p.ReleaseAfterGreenDeploy, (p, v) => p with { ReleaseAfterGreenDeploy = v }, access: SettingAccess.Release),
        Project(nameof(ProjectSettings.AutonomyLevel), p => p.AutonomyLevel, (p, v) => p with { AutonomyLevel = v },
            v => v is >= 0 and <= 4, workspace: w => w.AutonomyLevel, fallback: 2),
        Project(nameof(ProjectSettings.CodingEmergencyLimitSeconds), p => p.CodingEmergencyLimitSeconds, (p, v) => p with { CodingEmergencyLimitSeconds = v },
            v => v is >= 1 and <= CodingEmergencyLimit.MaximumSeconds, workspace: w => w.CodingEmergencyLimitSeconds, fallback: CodingEmergencyLimit.DefaultSeconds),
        Project(nameof(ProjectSettings.WaitOnQuotaEnabled), p => p.WaitOnQuotaEnabled, (p, v) => p with { WaitOnQuotaEnabled = v }, fallback: CliQuotaWaitPolicyService.DefaultEnabled),
        Project(nameof(ProjectSettings.WaitOnQuotaThresholdMinutes), p => p.WaitOnQuotaThresholdMinutes,
            (p, v) => p with { WaitOnQuotaThresholdMinutes = v },
            v => v is >= CliQuotaWaitPolicyService.MinThresholdMinutes and <= CliQuotaWaitPolicyService.MaxThresholdMinutes,
            fallback: CliQuotaWaitPolicyService.DefaultThresholdMinutes),
        Project(nameof(ProjectSettings.CrashRecoveryEnabled), p => p.CrashRecoveryEnabled, (p, v) => p with { CrashRecoveryEnabled = v }),
        Project(nameof(ProjectSettings.DailyUpdateAloud), p => p.DailyUpdateAloud, (p, v) => p with { DailyUpdateAloud = v }, access: SettingAccess.Owner),
        Project(nameof(ProjectSettings.ReadMorningRoundAloud), p => p.ReadMorningRoundAloud, (p, v) => p with { ReadMorningRoundAloud = v }, access: SettingAccess.Owner),
        Project(nameof(ProjectSettings.VoiceConversation), p => p.VoiceConversation, (p, v) => p with { VoiceConversation = v }, access: SettingAccess.Owner),
    ];

    internal static readonly Dictionary<string, SettingDefinition> ById = All.ToDictionary(s => s.Id);
    internal static readonly Dictionary<string, SettingDefinition> ByProperty = All.ToDictionary(s => s.Property);
    internal static readonly SettingDefinition[] Deployment = All.Where(s => s.IsDeploy).ToArray();

    internal static bool Equal(JsonElement? left, JsonElement? right) =>
        left is null || right is null ? left is null && right is null : JsonElement.DeepEquals(left.Value, right.Value);
}
