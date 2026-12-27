namespace AgentStudio.TaskServer.Contracts.RunnerWire;

/// <summary>
/// Wire contract for the Runner → Server log-ingestion API (Step 6). A remote
/// Runner ships the output lines it produced for a task to the server, which
/// appends them to that task's durable <c>logs/cli-output.log</c> for history
/// and cross-machine viewing.
/// </summary>
public sealed record LogIngestRequest(
    string TaskKey,
    List<CliOutputLine> Lines,
    string? RunnerId = null,
    string? LeaseId = null,
    long FencingToken = 0,
    string? AttemptId = null,
    long? Fence = null,
    long? AuthorityEpoch = null,
    string? IdempotencyKey = null,
    ResultPushReceipt? ResultPush = null);

/// <summary>One consolidated line of runner output.</summary>
public sealed record CliOutputLine(DateTime Timestamp, string Stream, string Text);

public sealed record LogIngestResponse(string TaskKey, int Appended, string? Message = null);

/// <summary>
/// Wire contract for Runner -> Server artifact ingestion. Remote runners upload
/// durable review evidence such as screenshots and Playwright output, and the
/// server writes it under the task's <c>results/</c> folder.
/// </summary>
public sealed record ArtifactIngestRequest(
    string TaskKey,
    List<RunnerArtifactUpload> Artifacts,
    string? RunnerId = null,
    string? LeaseId = null,
    long FencingToken = 0,
    string? AttemptId = null,
    long? Fence = null,
    long? AuthorityEpoch = null,
    string? IdempotencyKey = null,
    bool FinalizeResult = false,
    string? ResultSha = null,
    ArtifactUploadProgress? Progress = null);

/// <summary>
/// One result file. A server that reads <paramref name="Sha256"/> checks the
/// decoded content against it; without it the content is stored unchecked, as
/// an older runner sends it.
/// </summary>
public sealed record RunnerArtifactUpload(string Path, string ContentBase64, string? Sha256 = null);

/// <summary>How many of the run's result files the server stored before this request, and how many the run sends.</summary>
public sealed record ArtifactUploadProgress(int Sent, int Total);

/// <summary>
/// One refused file of a package. <paramref name="StatusCode"/> and
/// <paramref name="Reason"/> are the answer the file gets when it is sent alone.
/// </summary>
public sealed record ArtifactRefusal(string Path, int StatusCode, string Reason);

public sealed record ArtifactIngestResponse(
    string TaskKey,
    int Uploaded,
    List<string> Files,
    string? Message = null,
    string? CommitSha = null,
    string? CommitStatus = null,
    bool ResultDocumentGenerated = false,
    string? ResultDocumentStatus = null,
    List<ArtifactRefusal>? Refused = null);

public sealed record ArtifactTransferIssue(
    string Path,
    long SizeBytes,
    string Reason,
    string Outcome = "ArtifactTooLarge",
    int Attempts = 0);

public sealed record ArtifactTransferReportRequest(
    string TaskKey,
    string Status,
    IReadOnlyList<ArtifactTransferIssue> Issues,
    string? RunnerId = null,
    string? LeaseId = null,
    long FencingToken = 0,
    string? AttemptId = null);
