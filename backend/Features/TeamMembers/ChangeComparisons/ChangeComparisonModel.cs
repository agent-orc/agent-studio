using AgentStudio.Cli;

namespace AgentStudio.TeamMembers;

/// <summary>One model call of a comparison run: a replayed case under one version, or the judge.</summary>
internal sealed record ChangeComparisonCall(string? Cli, string Model, string? ThinkingLevel, string Prompt, string Purpose);

/// <summary>The text a call returned and the tokens it used; the service prices them.</summary>
internal sealed record ChangeComparisonReply(bool Ok, string Text, long InputTokens, long OutputTokens,
    long CacheReadTokens, long CacheWriteTokens, string? Model, string? Error);

/// <summary>
/// The model seam of a comparison run (AGT-4979). The Studio uses one-shot CLI calls without tools, so
/// a replayed case can read nothing beyond its stored input and change nothing (Shadow).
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
            // Claude gets no tools; the Codex one-shot already runs in a read-only sandbox.
            ExtraArgs = call.Cli == CliTypes.Claude ? ["--tools", ""] : null,
        }, ct).ConfigureAwait(false);
        var usage = result.Usage;
        return new(result.Ok, (result.ParsedText ?? result.Stdout ?? "").Trim(), usage?.InputTokens ?? 0,
            usage?.OutputTokens ?? 0, usage?.CacheReadTokens ?? 0, usage?.CacheCreationTokens ?? 0,
            result.EffectiveModel ?? usage?.Model, result.Ok ? null : result.Error ?? "The model call failed.");
    }
}
