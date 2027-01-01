using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

public partial class ProjectRunner
{
    /// <summary>
    /// Local coding checkout preparation (AGT-4997). The budget is the
    /// project's declared <c>preparation.timeoutSeconds</c> bounded by
    /// <see cref="ProjectPreparationTimeout.HostUpperLimit"/>, and
    /// <see cref="ProjectPreparationTimeout.Default"/> when nothing is declared.
    /// </summary>
    internal static Task<ProjectPreparationResult> PrepareCodingCheckoutAsync(
        string workingDirectory, string productCacheRoot, string manifestPath, string? subjectSha,
        Action<string> log, CancellationToken ct)
        => ProjectPreparationExecutor.RunCodingCheckoutAsync(
            workingDirectory, productCacheRoot, manifestPath, subjectSha, log, ct);
}
