using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts.BatchGate;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: every record carries a fixed timestamp and the state reader receives an explicit now.
/// <summary>
/// AGT-3577: the state route names, per isolation finding, the run that
/// proved it and that run's failed tests, so the UI can say which member the
/// bisection proved red and why.
/// </summary>
public sealed class BatchGateIsolationStateTests : IDisposable
{
    private const string Base = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Candidate = "cccccccccccccccccccccccccccccccccccccccc";
    private static readonly DateTimeOffset Now = new(2026, 11, 9, 10, 0, 0, TimeSpan.Zero);
    private static readonly BatchGateScope Scope = new("project", "repo", "develop", "full", "digest", "v1");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "batch-isolation-state-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _evidenceReads = [];
    private readonly BatchGateStore _store;

    public BatchGateIsolationStateTests()
    {
        var reader = new BatchGateEvidenceReader(path =>
        {
            _evidenceReads.Add(path);
            return File.ReadLines(path);
        });
        _store = new BatchGateStore(_root, reader.Read);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }

    [Fact]
    public void State_exposes_the_latest_phase_start_and_live_flight_status()
    {
        var manifest = CloseParent();
        var state = State();
        var batch = state.GetProperty("batches").EnumerateArray()
            .Single(item => item.GetProperty("batchId").GetString() == manifest.BatchId);
        Assert.Equal(Now, batch.GetProperty("phaseAtUtc").GetDateTimeOffset());
        Assert.False(batch.GetProperty("liveFlight").GetBoolean());
    }

    [Fact]
    public void Proven_red_finding_carries_the_proving_run_and_its_failed_tests()
    {
        var parent = CloseParent();
        var (child, run, evidence) = RedChild(parent, "task-2");
        _store.RecordIsolationFinding(new BatchGateIsolationFinding("project", parent.BatchId, "task-2",
            "run-1", Base, Base, "proven-red", evidence, Now, child.BatchId, run));
        _store.RecordIsolationFinding(new BatchGateIsolationFinding("project", parent.BatchId, "task-1",
            "run-1", Base, Base, "proven-green", evidence, Now));

        var findings = State().GetProperty("isolationFindings").EnumerateArray().ToArray();

        var red = Assert.Single(findings, item => item.GetProperty("status").GetString() == "proven-red");
        Assert.Equal("task-2", red.GetProperty("taskKey").GetString());
        Assert.Equal(parent.BatchId, red.GetProperty("parentBatchId").GetString());
        Assert.Equal(child.BatchId, red.GetProperty("provingBatchId").GetString());
        Assert.Equal(run, red.GetProperty("provingRunId").GetString());
        Assert.Equal(evidence, red.GetProperty("evidencePath").GetString());
        Assert.True(red.GetProperty("evidenceAvailable").GetBoolean());
        var failures = red.GetProperty("failures").EnumerateArray().ToArray();
        Assert.Equal(["Product.Tests.Checkout", "Product.Tests.Cart"],
            failures.Select(item => item.GetProperty("testName").GetString()));
        Assert.Equal("Error Message: expected 3 but was 4", failures[0].GetProperty("errorExcerpt").GetString());
        var green = Assert.Single(findings, item => item.GetProperty("status").GetString() == "proven-green");
        Assert.Empty(green.GetProperty("failures").EnumerateArray());
        Assert.False(green.GetProperty("evidenceAvailable").GetBoolean());
    }

    [Fact]
    public void Legacy_finding_resolves_its_proving_run_from_the_evidence_path()
    {
        var parent = CloseParent();
        var (child, run, evidence) = RedChild(parent, "task-3");
        _store.RecordIsolationFinding(new BatchGateIsolationFinding("project", parent.BatchId, "task-3",
            "run-1", Base, Base, "proven-red", evidence, Now));

        var red = Assert.Single(State().GetProperty("isolationFindings").EnumerateArray());

        Assert.Equal(child.BatchId, red.GetProperty("provingBatchId").GetString());
        Assert.Equal(run, red.GetProperty("provingRunId").GetString());
        Assert.Equal(2, red.GetProperty("failures").GetArrayLength());
    }

    [Fact]
    public void Polling_the_state_reads_the_proving_evidence_once()
    {
        var parent = CloseParent();
        var (child, run, evidence) = RedChild(parent, "task-2");
        _store.RecordIsolationFinding(new BatchGateIsolationFinding("project", parent.BatchId, "task-2",
            "run-1", Base, Base, "proven-red", evidence, Now, child.BatchId, run));

        State();
        State();

        Assert.Equal([evidence], _evidenceReads);
    }

    [Fact]
    public void Evidence_route_path_stays_inside_the_batch_store()
    {
        var parent = CloseParent();
        var (child, run, evidence) = RedChild(parent, "task-2");
        _store.RecordIsolationFinding(new BatchGateIsolationFinding("project", parent.BatchId, "task-2",
            "run-1", Base, Base, "proven-red", evidence, Now, child.BatchId, run));
        var outside = Path.Combine(Path.GetTempPath(), "outside-" + Guid.NewGuid().ToString("N") + ".jsonl");
        File.WriteAllText(outside, "{}");
        try
        {
            _store.RecordIsolationFinding(new BatchGateIsolationFinding("project", parent.BatchId, "task-1",
                "run-1", Base, Base, "proven-red", outside, Now));

            Assert.Equal(Path.GetFullPath(evidence), _store.IsolationEvidencePath("project", parent.BatchId, "task-2"));
            Assert.Null(_store.IsolationEvidencePath("project", parent.BatchId, "task-1"));
            Assert.Null(_store.IsolationEvidencePath("project", parent.BatchId, "task-0"));
            Assert.Null(_store.StoredEvidenceFile(Path.Combine(_root, "..", Path.GetFileName(outside))));
        }
        finally { File.Delete(outside); }
    }

    [Fact]
    public void Evidence_route_never_falls_back_to_an_older_finding_of_the_member()
    {
        var parent = CloseParent();
        var (child, run, evidence) = RedChild(parent, "task-2");
        _store.RecordIsolationFinding(new BatchGateIsolationFinding("project", parent.BatchId, "task-2",
            "run-1", Base, Base, "proven-red", evidence, Now, child.BatchId, run));
        _store.RecordIsolationFinding(new BatchGateIsolationFinding("project", parent.BatchId, "task-2",
            "run-2", Base, Base, "proven-green", "", Now.AddMinutes(5)));

        Assert.Null(_store.IsolationEvidencePath("project", parent.BatchId, "task-2"));
    }

    [Fact]
    public void State_names_live_isolation_and_the_interrupted_terminal_time()
    {
        var parent = CloseParent();
        var active = JsonSerializer.SerializeToElement(BatchGateStateSnapshotReader.Read(
            _store, "project", new BatchGateFormationOptions(Enabled: true), now: Now,
            activeIsolationFlights: new HashSet<string> { parent.BatchId }),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var running = Assert.Single(active.GetProperty("batches").EnumerateArray());
        Assert.True(running.GetProperty("isolationActive").GetBoolean());
        Assert.Equal(Now, running.GetProperty("phaseAtUtc").GetDateTimeOffset());

        _store.AppendState(new BatchGateState(parent.BatchId, parent.MembershipDigest,
            BatchPhase.Paused, Candidate, 2, Now.AddMinutes(1), "isolation interrupted"));
        var ended = Assert.Single(State().GetProperty("batches").EnumerateArray());
        Assert.False(ended.GetProperty("isolationActive").GetBoolean());
        Assert.Equal("isolation interrupted", ended.GetProperty("phaseReason").GetString());
        Assert.Equal(Now.AddMinutes(1), ended.GetProperty("phaseAtUtc").GetDateTimeOffset());
    }

    [Fact]
    public void Red_batch_without_a_flight_names_the_planner_and_no_moving_deadline()
    {
        var parent = CloseParent();
        foreach (var member in parent.Members.Take(2))
            _store.Enqueue(new BatchGatePendingRecord("review-" + member.TaskKey, member, "/repo", null,
                "/job", "linear", "default", Now));

        var first = Single(State(Now.AddMinutes(1)));
        var later = Single(State(Now.AddMinutes(2)));

        var next = first.GetProperty("nextAction");
        Assert.Equal("planner", next.GetProperty("actor").GetString());
        Assert.Contains("next tick", next.GetProperty("action").GetString());
        Assert.Equal(JsonValueKind.Null, next.GetProperty("dueAtUtc").ValueKind);
        Assert.Equal(next.GetRawText(), later.GetProperty("nextAction").GetRawText());
        Assert.True(first.GetProperty("isolationPending").GetBoolean());
        Assert.Equal(["task-0", "task-1"], first.GetProperty("heldTaskKeys").EnumerateArray()
            .Select(item => item.GetString()));
    }

    [Fact]
    public void Red_batch_under_live_isolation_names_the_planner()
    {
        var parent = CloseParent();
        var batch = Single(JsonSerializer.SerializeToElement(BatchGateStateSnapshotReader.Read(
            _store, "project", new BatchGateFormationOptions(Enabled: true), now: Now,
            activeIsolationFlights: new HashSet<string> { parent.BatchId }),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var next = batch.GetProperty("nextAction");
        Assert.Equal("planner", next.GetProperty("actor").GetString());
        Assert.Equal(JsonValueKind.Null, next.GetProperty("dueAtUtc").ValueKind);
    }

    [Fact]
    public void Isolated_red_batch_hands_the_proven_red_cards_to_the_owner()
    {
        var parent = CloseParent();
        foreach (var member in parent.Members)
            _store.RecordIsolationFinding(new BatchGateIsolationFinding("project", parent.BatchId,
                member.TaskKey, "run-1", Base, Base, member.TaskKey == "task-2" ? "proven-red" : "proven-green",
                "", Now));

        var batch = Single(State());

        var next = batch.GetProperty("nextAction");
        Assert.Equal("owner", next.GetProperty("actor").GetString());
        Assert.Equal(["task-2"], next.GetProperty("taskKeys").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(JsonValueKind.Null, next.GetProperty("dueAtUtc").ValueKind);
        Assert.Empty(batch.GetProperty("heldTaskKeys").EnumerateArray());
        Assert.False(batch.GetProperty("isolationPending").GetBoolean());
    }

    [Fact]
    public void Isolated_red_batch_without_a_proven_red_member_names_no_actor()
    {
        var parent = CloseParent();
        foreach (var member in parent.Members)
            _store.RecordIsolationFinding(new BatchGateIsolationFinding("project", parent.BatchId,
                member.TaskKey, "run-1", Base, Base, "superseded", "", Now));

        var next = Single(State()).GetProperty("nextAction");

        Assert.Equal("none", next.GetProperty("actor").GetString());
        Assert.Contains("holds no cards", next.GetProperty("action").GetString());
    }

    private static JsonElement Single(JsonElement state)
        => Assert.Single(state.GetProperty("batches").EnumerateArray());

    private JsonElement State(DateTimeOffset at)
        => JsonSerializer.SerializeToElement(BatchGateStateSnapshotReader.Read(
            _store, "project", new BatchGateFormationOptions(Enabled: true), now: at),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private JsonElement State()
        => JsonSerializer.SerializeToElement(BatchGateStateSnapshotReader.Read(
            _store, "project", new BatchGateFormationOptions(Enabled: true), now: Now),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static BatchGateSubject Subject(string key, int order) => new(
        key, "project", "repo", "develop", "full", "digest", "v1",
        "refs/heads/agent-studio/results/one", Base, "run-1", 1, 1, Base,
        true, true, true, true, false, null, true, Now.AddMinutes(order), order + 1);

    private BatchGateManifest CloseParent()
    {
        var members = Enumerable.Range(0, 4).Select(i => Subject($"task-{i}", i)).ToArray();
        var manifest = new BatchGateManifest("batch-14", Scope, Base,
            BatchGatePolicy.MembershipDigest(Base, Scope, members), Now, members, [],
            members.Select(member => member.TaskKey).ToArray());
        _store.CloseManifest(manifest);
        BatchGateStates.Reach(_store, new BatchGateState(manifest.BatchId, manifest.MembershipDigest,
            BatchPhase.Red, Candidate, 1, Now));
        return manifest;
    }

    private (BatchGateManifest Child, string RunId, string Evidence) RedChild(BatchGateManifest parent, string key)
    {
        var members = parent.Members.Where(member => member.TaskKey == key).ToArray();
        var digest = BatchGatePolicy.MembershipDigest(parent.BaseSha, parent.Scope, members);
        var child = parent with
        {
            BatchId = "batch-14-" + key, MembershipDigest = digest, Members = members,
            EligibleKeys = [key], ParentBatchId = parent.BatchId, Diagnostic = true,
        };
        _store.CloseManifest(child);
        BatchGateStates.Reach(_store, new BatchGateState(child.BatchId, digest, BatchPhase.Assembled,
            Candidate, 1, Now));
        var evidence = Path.Combine(_store.BatchDirectory(child.BatchId), "gate-evidence.jsonl");
        var runId = "run-" + key;
        File.WriteAllText(evidence, JsonSerializer.Serialize(new
        {
            gateRunId = runId,
            testedSha = Candidate,
            gateCompletedAtUtc = Now,
            recordedFailedTests = new[] { "Product.Tests.Checkout", "Product.Tests.Cart" },
            output = "Failed Product.Tests.Checkout [1 ms]\nError Message: expected 3 but was 4",
        }) + "\n");
        _store.RecordRun(new BatchGateRunRecord(runId, child.BatchId, digest, Base, Candidate,
            "full", "digest", "agent-runner-01", 1, ["dotnet test"], Now, evidence));
        _store.RecordVerdict(new BatchGateRunVerdict(runId, child.BatchId, digest, Candidate,
            "digest", "fail", "DeterministicSuiteRed", evidence, Now));
        BatchGateStates.Reach(_store, new BatchGateState(child.BatchId, digest, BatchPhase.Red,
            Candidate, 1, Now));
        _store.RecordExecution(new BatchGateExecutionFact("project", child.BatchId, runId, Candidate,
            "fail", "agent-runner-01", Now, Now, 0, 0, evidence, MemberKeys: [key], EvidenceGateRunId: runId));
        return (child, runId, evidence);
    }
}
