using System.Text;
using System.Text.Json;

namespace AgentStudio.Reports;

/// <summary>File-backed projection of a report kind's per-project index.</summary>
public sealed class ReportStore<TReport> : InMemoryStore<TReport> where TReport : Report
{
    private static readonly ReportKind Kind =
        typeof(TReport) == typeof(AnalysisReport) ? ReportKind.Analysis :
        typeof(TReport) == typeof(DriftReport) ? ReportKind.Drift :
        throw new NotSupportedException($"Unsupported report type {typeof(TReport).Name}.");

    protected override string ResolvePath(string workspaceRoot, string project)
        => ReportPaths.IndexFile(Kind, workspaceRoot, project);

    protected override string GetId(TReport item) => item.ReportId;

    protected override bool TryValidate(TReport item, out string? error)
        => ReportValidator.TryValidate(item, out error);

    public async Task<long> AppendAsync(
        string workspaceRoot,
        string project,
        TReport report,
        string markdownBody,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        ArgumentNullException.ThrowIfNull(report);
        if (string.IsNullOrWhiteSpace(markdownBody))
            throw new InvalidOperationException(
                $"{typeof(TReport).Name} rejected: markdownBody required (Markdown is the durable human artifact).");
        if (!TryValidate(report, out var error))
            throw new InvalidOperationException($"{typeof(TReport).Name} rejected: {error}");

        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(ReportPaths.ProjectDir(Kind, workspaceRoot, project));

        // Keep the human artifact available if the sidecar or index write fails.
        var markdownPath = ReportPaths.MarkdownFile(Kind, workspaceRoot, project, report.ReportId);
        await File.WriteAllTextAsync(markdownPath, markdownBody, Encoding.UTF8, ct).ConfigureAwait(false);

        if (report.Kind == ReportKind.Drift || report.ParseStatus == ReportParseStatus.Structured)
        {
            var sidecarPath = ReportPaths.JsonSidecarFile(Kind, workspaceRoot, project, report.ReportId);
            var sidecarBytes = JsonSerializer.SerializeToUtf8Bytes(report, JsonOptions);
            await File.WriteAllBytesAsync(sidecarPath, sidecarBytes, ct).ConfigureAwait(false);
        }

        return await base.AppendAsync(workspaceRoot, project, report, ct).ConfigureAwait(false);
    }

    public string? ReadMarkdown(string workspaceRoot, string project, string reportId)
    {
        if (string.IsNullOrWhiteSpace(reportId) || GetById(workspaceRoot, project, reportId) is null)
            return null;

        var path = ReportPaths.MarkdownFile(Kind, workspaceRoot, project, reportId);
        return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
    }
}
