using AgentStudio.Cli;

namespace AgentStudio.TeamMembers;

/// <summary>One model call of a comparison run: a replayed case under one version, or the judge.</summary>
internal sealed record ChangeComparisonCall(string? Cli, string Model, string? ThinkingLevel, string Prompt, string Purpose, string? Worktree = null);

/// <summary>The text a call returned and the tokens it used; the service prices them.</summary>
internal sealed record ChangeComparisonReply(bool Ok, string Text, long InputTokens, long OutputTokens,
    long CacheReadTokens, long CacheWriteTokens, string? Model, string? Error);

/// <summary>
/// Coding calls receive disposable checkouts. Prompt replays and judges retain the read-only one-shot posture.
/// </summary>
internal interface IChangeComparisonModel
{
    Task<ChangeComparisonReply> RunAsync(ChangeComparisonCall call, CancellationToken ct);
}

internal sealed class CliChangeComparisonModel(CliOneShotRegistry calls) : IChangeComparisonModel
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(10);

    public async Task<ChangeComparisonReply> RunAsync(ChangeComparisonCall call, CancellationToken ct)
    {
        if (calls.Get(call.Cli) is not { } cli)
            return new(false, "", 0, 0, 0, 0, null, $"No one-shot CLI is available for '{call.Cli}'.");
        var result = await cli.RunAsync(new CliOneShotRequest(call.Cli!, call.Model, call.Prompt)
        {
            ThinkingLevel = call.ThinkingLevel,
            IsExplicitPin = true,
            Timeout = CallTimeout,
            Source = "change-comparison",
            StepId = "change-comparison-" + call.Purpose,
            // Only a coding side receives a writable sandbox. The judge never inherits it.
            WorkingDirectory = call.Worktree,
            ArtifactScratch = call.Worktree,
            ExtraArgs = call.Cli == CliTypes.Claude && call.Worktree is null ? ["--tools", ""] : null,
        }, ct).ConfigureAwait(false);
        var usage = result.Usage;
        return new(result.Ok, (result.ParsedText ?? result.Stdout ?? "").Trim(), usage?.InputTokens ?? 0,
            usage?.OutputTokens ?? 0, usage?.CacheReadTokens ?? 0, usage?.CacheCreationTokens ?? 0,
            result.EffectiveModel ?? usage?.Model, result.Ok ? null : result.Error ?? "The model call failed.");
    }
}
