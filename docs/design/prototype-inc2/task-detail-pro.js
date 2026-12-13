// ============================================================================
// Agent Studio — Inc 2 Clarity-First Task Detail & Software Comprehension Workbench
// Combines:
//   - Deep Software Comprehension (30s Change Story, Interactive SVG Impact Map,
//     Changed Symbols & Proof Matrix)
//   - Changed Source Code Workbench (File Tree + Unified Diff / Side-by-Side Split /
//     Full Source Context + Per-File Review State & Inline Notes)
//   - 3-Phase Interactive Pipeline (Pre | Core | Post, deterministic vs model costBasis,
//     earlierRuns retry history, evidenceRef, verdictSummary & Re-run)
//   - Deep Token Usage & Economics (Composition Bar, Cache Hit Savings, Per-Step Waterfall,
//     Attempt-by-Attempt Burn Table)
// Preserves all 3 Layout Alternatives: Clarity Flow (A), 2-Column Focus (B), 3-Pane Split (C).
// ============================================================================
(function () {
  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  function fmtTok(n) {
    const v = Number(n) || 0;
    if (v >= 1000000) return (v / 1000000).toFixed(2) + 'm';
    if (v >= 1000) return Math.round(v / 1000) + 'k';
    return String(v);
  }

  function buildSplitAndFull(unified) {
    const split = [];
    const fullSource = [];
    unified.forEach(row => {
      if (row.t === 'hunk') {
        split.push({ oldLn: '', oldText: row.text, oldT: 'hunk', newLn: '', newText: '', newT: 'hunk' });
        fullSource.push({ ln: '···', text: row.text, changed: false, isHunk: true });
      } else if (row.t === 'ctx') {
        split.push({ oldLn: row.oldLn, oldText: row.text, oldT: 'ctx', newLn: row.newLn, newText: row.text, newT: 'ctx' });
        fullSource.push({ ln: row.newLn, text: row.text, changed: false });
      } else if (row.t === 'del') {
        split.push({ oldLn: row.oldLn, oldText: row.text, oldT: 'del', newLn: '', newText: '', newT: 'empty' });
      } else if (row.t === 'add') {
        const last = split[split.length - 1];
        if (last && last.oldT === 'del' && last.newT === 'empty') {
          last.newLn = row.newLn;
          last.newText = row.text;
          last.newT = 'add';
        } else {
          split.push({ oldLn: '', oldText: '', oldT: 'empty', newLn: row.newLn, newText: row.text, newT: 'add' });
        }
        fullSource.push({ ln: row.newLn, text: row.text, changed: true });
      }
    });
    return { split, fullSource };
  }

  function fileObj(spec) {
    const { split, fullSource } = buildSplitAndFull(spec.unified);
    return { ...spec, split, fullSource };
  }

  // Deep production-near task records
  const RICH_TASKS = {
    'AGT-4966': {
      branch: 'fix/agt-4966-backend-verification-timeout',
      worktree: '/srv/runners/runner-01/wt/agt-4966',
      runner: 'runner-01 · linux-x64 (container-default)',
      environment: 'Integration (hold) · Staging green',
      reviewRound: { delivered: 2, maximum: 3, spentBy: 'Quality lead @ v3' },
      elapsed: '14m 52s (timed out at 15m cap)',
      parkedReason: 'Release hold on commit e1aaf37af: full backend verification suite timed out during Postgres fixture teardown on attempt 3.',
      decisionCard: {
        id: 'DEC-51',
        question: 'How should we unblock the production release gate for commit e1aaf37af?',
        options: [
          { id: 'opt-split', label: 'Split backend fixture teardown into parallel shards (Recommended)', impact: 'Cuts suite from 15.2m → ~4.8m; keeps full coverage' },
          { id: 'opt-cap',   label: 'Raise verification timeout from 15m to 25m temporarily', impact: 'Unblocks release today, but masks fixture leak' },
          { id: 'opt-hold',  label: 'Keep release hold until root-cause lock trace is captured', impact: 'Zero regression risk; delays integration promotion by ~6h' },
        ],
      },
      comprehension: {
        riskLevel: 'Medium',
        problem: 'In TaskTransitionFixture.DisposeAsync() hielten Npgsql-Pooling-Verbindungen nach Testende PostgreSQL-Locks offen. DROP SCHEMA ... CASCADE blockierte dadurch über das 900s-Timeout.',
        solution: 'Vor dem Schema-Drop leert NpgsqlConnection.ClearPool(_tenantConn) offene Pool-Verbindungen; aktive PIDs werden deterministisch terminiert, und VerificationRunner.props aktiviert 4 Shards + Lock-Trace-Capture.',
        howItWorks: [
          '1. Test beendet sich und ruft DisposeAsync() auf der isolierten Schema-Instanz auf.',
          '2. NpgsqlConnection.ClearPool(_tenantConn) gibt alle gepoolten TCP-Sockets sofort frei.',
          '3. Ein 10s-bounded pg_terminate_backend + DROP SCHEMA räumt ohne Deadlock ab.',
          '4. Bei künftigen Timeouts schreibt LockTraceCollector aktive pg_stat_activity Locks weg.',
        ],
        invariants: [
          'Jeder Integrationstest behält ein strikt isoliertes PostgreSQL-Schema (keine Cross-Test-Datenlecks).',
          'Production-Runtime-Code bleibt unberührt — Änderungen betreffen ausschließlich die Test-/Verification-Schicht.',
          '412 Unit Tests bleiben weiterhin in < 20s grün.',
        ],
        blastRadius: {
          touched: ['tests/Backend.Verification', 'VerificationRunner MSBuild Props', 'Release Gate #142 (exec-eu-02)'],
          unaffected: ['TaskServer REST API', 'Frontend Angular SPA', 'KubernetesJobExecutor Runtime'],
        },
        archNodes: [
          { id: 'n-fixture', label: 'TaskTransitionFixture', sub: 'DisposeAsync() · Modified', layer: 'Verification Harness', role: 'modified', owner: 'Platform lead @ v2', files: ['tests/Backend.Verification/TaskTransitionFixture.cs'], adr: 'AGT-W3476 @ v3', desc: 'Stellt isolierte PostgreSQL-Schemas pro Testklasse bereit und räumt Connections + Schemas beim Teardown deterministisch auf.', x: 260, y: 62 },
          { id: 'n-runner', label: 'VerificationRunner.props', sub: '4 Shards · Modified', layer: 'MSBuild Gate Config', role: 'modified', owner: 'Quality lead @ v3', files: ['tests/Backend.Verification/VerificationRunner.props'], adr: 'G2 @ v2', desc: 'Steuert Timeout-Grenze (900s), Shard-Parallelität (4) und Lock-Trace-Diagnose für remote Runner.', x: 20, y: 38 },
          { id: 'n-trace', label: 'LockTraceCollector', sub: 'New Helper · Added', layer: 'Diagnostics', role: 'test', owner: 'Reliability engineer', files: ['tests/Backend.Verification/Diagnostics/LockTraceCollector.cs'], adr: 'DEC-51', desc: 'Protokolliert blockierende PostgreSQL-PIDs aus pg_stat_activity falls ein Schema-Teardown > 5s hängt.', x: 260, y: 158 },
          { id: 'n-replay', label: 'OrchestrationReplayTests', sub: 'Caller · Blocked at 900s', layer: 'Integration Suite', role: 'caller', owner: 'Quality lead @ v3', files: ['tests/Backend.Verification/TaskTransitionFixture.cs'], adr: 'prompt-review @ v5', desc: 'Führt vollständige Lane-Transition-Replays gegen Postgres aus; profitierte sofort nach Pool-Clear und Sharding.', x: 505, y: 24 },
          { id: 'n-pg', label: 'PostgreSQL Pool & Locks', sub: 'exec-eu-02 · External', layer: 'Test Infrastructure', role: 'infra', owner: 'Operations warden @ v3', files: [], adr: 'ADR-0078', desc: 'Datenbank-Instanz auf dem Verification-Runner; zeigte zuvor blockierende Idle-Connections in pg_locks.', x: 505, y: 148 },
        ],
        archEdges: [
          { from: 'n-runner', to: 'n-fixture', label: 'shards=4' },
          { from: 'n-fixture', to: 'n-trace', label: 'on timeout' },
          { from: 'n-replay', to: 'n-fixture', label: 'uses schema' },
          { from: 'n-fixture', to: 'n-pg', label: 'ClearPool()' },
        ],
        symbols: [
          { name: 'TaskTransitionFixture.DisposeAsync()', file: 'tests/Backend.Verification/TaskTransitionFixture.cs', layer: 'Test Harness', change: 'Modified · ClearPool + PID terminate', callers: '18 integration test classes', testedBy: 'Unit (412/412) · Replay Gate (Hold → DEC-51)' },
          { name: 'ParallelTestShards', file: 'tests/Backend.Verification/VerificationRunner.props', layer: 'Runner Config', change: 'Added · 1 → 4 shards', callers: 'exec-eu-02 dotnet vstest', testedBy: 'Gate #142 retry pending' },
          { name: 'LockTraceCollector.DumpActiveLocksAsync()', file: 'tests/Backend.Verification/Diagnostics/LockTraceCollector.cs', layer: 'Diagnostics', change: 'Added · +28 lines', callers: 'TaskTransitionFixture', testedBy: 'Static build verified' },
        ],
      },
      changedFiles: [
        fileObj({
          path: 'tests/Backend.Verification/TaskTransitionFixture.cs',
          commit: 'e1aaf37', status: 'M', layer: 'Test Harness', adds: 14, dels: 2,
          whyChanged: 'Behebt hängende PostgreSQL-Locks beim Test-Teardown, indem offene Npgsql-Verbindungen explizit geleert und blockierende Session-PIDs vor DROP SCHEMA CASCADE beendet werden.',
          symbols: ['TaskTransitionFixture.DisposeAsync()', 'TaskTransitionFixture.InitializeAsync()'],
          unified: [
            { oldLn: 136, newLn: 136, t: 'hunk', text: '@@ -136,12 +136,24 @@ public sealed class TaskTransitionFixture : IAsyncLifetime' },
            { oldLn: 137, newLn: 137, t: 'ctx',  text: '  public async ValueTask DisposeAsync()' },
            { oldLn: 138, newLn: 138, t: 'ctx',  text: '  {' },
            { oldLn: 139, newLn: 139, t: 'ctx',  text: '    if (_disposed) return;' },
            { oldLn: 140, newLn: 140, t: 'ctx',  text: '    _disposed = true;' },
            { oldLn: 141, newLn: null, t: 'del', text: '    await using var cmd = _adminConn.CreateCommand();' },
            { oldLn: 142, newLn: null, t: 'del', text: '    cmd.CommandText = $"DROP SCHEMA IF EXISTS {_schema} CASCADE;";' },
            { oldLn: null, newLn: 141, t: 'add', text: '    try {' },
            { oldLn: null, newLn: 142, t: 'add', text: '      NpgsqlConnection.ClearPool(_tenantConn);' },
            { oldLn: null, newLn: 143, t: 'add', text: '      await _tenantConn.DisposeAsync();' },
            { oldLn: null, newLn: 144, t: 'add', text: '    } catch (Exception ex) {' },
            { oldLn: null, newLn: 145, t: 'add', text: '      await LockTraceCollector.DumpActiveLocksAsync(_adminConn, _diagLog, ex);' },
            { oldLn: null, newLn: 146, t: 'add', text: '    }' },
            { oldLn: null, newLn: 147, t: 'add', text: '    await using var cmd = _adminConn.CreateCommand();' },
            { oldLn: null, newLn: 148, t: 'add', text: '    cmd.CommandTimeout = 10;' },
            { oldLn: null, newLn: 149, t: 'add', text: '    cmd.CommandText = $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid(); DROP SCHEMA IF EXISTS {_schema} CASCADE;";' },
            { oldLn: 143, newLn: 150, t: 'ctx', text: '    await cmd.ExecuteNonQueryAsync();' },
            { oldLn: 144, newLn: 151, t: 'ctx', text: '  }' },
          ],
        }),
        fileObj({
          path: 'tests/Backend.Verification/VerificationRunner.props',
          commit: 'e1aaf37', status: 'M', layer: 'MSBuild Runner Config', adds: 3, dels: 1,
          whyChanged: 'Aktiviert 4 parallele Verification-Shards statt 1 monolithischen Suite-Laufs und schaltet Lock-Tracing bei Timeouts ein.',
          symbols: ['ParallelTestShards', 'CollectPgLockTraceOnTimeout'],
          unified: [
            { oldLn: 8,  newLn: 8,  t: 'hunk', text: '@@ -8,7 +8,9 @@ <Project>' },
            { oldLn: 9,  newLn: 9,  t: 'ctx',  text: '  <PropertyGroup>' },
            { oldLn: 10, newLn: 10, t: 'ctx',  text: '    <VerificationSuite>Backend.Verification.Tests</VerificationSuite>' },
            { oldLn: 11, newLn: null, t: 'del', text: '    <ParallelTestShards>1</ParallelTestShards>' },
            { oldLn: null, newLn: 11, t: 'add', text: '    <ParallelTestShards>4</ParallelTestShards>' },
            { oldLn: 12, newLn: 12, t: 'ctx',  text: '    <TestTimeoutSeconds>900</TestTimeoutSeconds>' },
            { oldLn: null, newLn: 13, t: 'add', text: '    <CollectPgLockTraceOnTimeout>true</CollectPgLockTraceOnTimeout>' },
            { oldLn: 13, newLn: 14, t: 'ctx',  text: '  </PropertyGroup>' },
            { oldLn: 14, newLn: 15, t: 'ctx',  text: '</Project>' },
          ],
        }),
        fileObj({
          path: 'tests/Backend.Verification/Diagnostics/LockTraceCollector.cs',
          commit: '9c40b21', status: 'A', layer: 'Diagnostics', adds: 14, dels: 0,
          whyChanged: 'Neue Diagnoseklasse, damit blockierende DB-Locks vor dem harten Runner-Timeout automatisch ins CLI-Protokoll geschrieben werden.',
          symbols: ['LockTraceCollector', 'DumpActiveLocksAsync()'],
          unified: [
            { oldLn: 1, newLn: 1, t: 'hunk', text: '@@ -0,0 +1,14 @@ (New File)' },
            { oldLn: null, newLn: 1,  t: 'add', text: 'using Npgsql;' },
            { oldLn: null, newLn: 2,  t: 'add', text: 'namespace Backend.Verification.Diagnostics;' },
            { oldLn: null, newLn: 3,  t: 'add', text: '' },
            { oldLn: null, newLn: 4,  t: 'add', text: 'public static class LockTraceCollector' },
            { oldLn: null, newLn: 5,  t: 'add', text: '{' },
            { oldLn: null, newLn: 6,  t: 'add', text: '  public static async Task DumpActiveLocksAsync(NpgsqlConnection conn, TextWriter log, Exception? cause = null)' },
            { oldLn: null, newLn: 7,  t: 'add', text: '  {' },
            { oldLn: null, newLn: 8,  t: 'add', text: '    await using var cmd = conn.CreateCommand();' },
            { oldLn: null, newLn: 9,  t: 'add', text: '    cmd.CommandText = "SELECT pid, state, wait_event_type, left(query, 90) FROM pg_stat_activity WHERE datname = current_database();";' },
            { oldLn: null, newLn: 10, t: 'add', text: '    await using var reader = await cmd.ExecuteReaderAsync();' },
            { oldLn: null, newLn: 11, t: 'add', text: '    while (await reader.ReadAsync()) {' },
            { oldLn: null, newLn: 12, t: 'add', text: '      await log.WriteLineAsync($"[pg-lock] pid={reader.GetInt32(0)} state={reader.GetString(1)} query={reader.GetString(3)}");' },
            { oldLn: null, newLn: 13, t: 'add', text: '    }' },
            { oldLn: null, newLn: 14, t: 'add', text: '  }' },
            { oldLn: null, newLn: 15, t: 'add', text: '}' },
          ],
        }),
      ],
      pipelinePhases: {
        pre: [
          {
            id: 'pre-brief', phase: 'pre', name: 'Brief check & dependency gate', kind: 'module', runMode: 'sequential',
            status: 'passed', host: 'orchestrator', dur: '3s', model: 'gpt-6.2-mini', modelSource: 'policy-economy',
            costBasis: 'model', inputTok: 9000, cacheReadTok: 7000, thinkingTok: 2000, outputTok: 1000, costUsd: 0.04, savingsPct: 64,
            verdictSummary: 'Brief complete; all predecessor gates checked.', evidenceRef: 'artifacts/brief-check.json',
            earlierRuns: null, logSnippet: '[09:13:58] brief-check@v7 -> 0 blockers (economy model gpt-6.2-mini saved 64% vs sol)',
          },
          {
            id: 'pre-bind', phase: 'pre', name: 'Context binder & worktree', kind: 'tool', runMode: 'sequential',
            status: 'passed', host: 'runner-01', dur: '9s', model: 'deterministic', modelSource: 'runtime',
            costBasis: 'deterministic', inputTok: 0, cacheReadTok: 0, thinkingTok: 0, outputTok: 0, costUsd: 0.00, savingsPct: 100,
            verdictSummary: 'Worktree checked out; 3 version pins resolved (1 stale detected).', evidenceRef: 'artifacts/pins-snapshot.json',
            earlierRuns: null, logSnippet: '[09:14:06] pinned: Quality lead@v3, G2@v2, prompt-review@v4 (stale -> v5)',
          },
          {
            id: 'pre-drift', phase: 'pre', name: 'Version drift audit', kind: 'drift', runMode: 'parallel',
            status: 'needsDecision', host: 'orchestrator', dur: '1s', model: 'deterministic', modelSource: 'policy',
            costBasis: 'deterministic', inputTok: 0, cacheReadTok: 0, thinkingTok: 0, outputTok: 0, costUsd: 0.00, savingsPct: 100,
            verdictSummary: 'prompt-review @ v4 superseded by v5 (CHG-14). Warning recorded without blocking.', evidenceRef: 'steward/drift-AGT-4966.md',
            earlierRuns: null, logSnippet: '[09:14:07] Org & Change Steward: non-blocking drift note attached (v4 vs v5)',
          },
        ],
        core: [
          {
            id: 'core-code', phase: 'core', name: 'Coding implementation (Attempt 3)', kind: 'core', runMode: 'sequential',
            status: 'passed', host: 'runner-01', dur: '5m 14s', model: 'gpt-6.2-sol (high)', modelSource: 'task-override',
            costBasis: 'model', inputTok: 410000, cacheReadTok: 312000, thinkingTok: 148000, outputTok: 54000, costUsd: 3.58, savingsPct: 0,
            verdictSummary: 'Committed e1aaf37 (+17/-3 across fixture + runner props) and 9c40b21 (LockTraceCollector).', evidenceRef: 'git/e1aaf37.diff',
            earlierRuns: [
              { attempt: 1, outcome: 'failed', dur: '6m 40s', tok: '142k', cost: '$0.88', note: 'Missing ClearPool in DisposeAsync' },
              { attempt: 2, outcome: 'failed', dur: '4m 55s', tok: '110k', cost: '$0.69', note: 'Timed out at 900s on shard 2' },
            ],
            logSnippet: '[09:19:11] Committed e1aaf37 (+68/-19 across 3 files) -> pushed to remote gate',
          },
        ],
        post: [
          {
            id: 'post-unit', phase: 'post', name: 'Unit test suite (412/412)', kind: 'tool', runMode: 'parallel',
            status: 'passed', host: 'runner-01', dur: '18s', model: 'deterministic', modelSource: 'runtime',
            costBasis: 'deterministic', inputTok: 0, cacheReadTok: 0, thinkingTok: 0, outputTok: 0, costUsd: 0.00, savingsPct: 100,
            verdictSummary: '412 / 412 unit tests green in 18.4 s (0 warnings).', evidenceRef: 'tests/unit-results.trx',
            earlierRuns: null, logSnippet: '[09:15:36] Passed! Failed: 0, Passed: 412, Duration: 18.4 s',
          },
          {
            id: 'post-int', phase: 'post', name: 'Backend integration suite (900s)', kind: 'tool', runMode: 'parallel',
            status: 'failed', host: 'exec-eu-02', dur: '15m 00s', model: 'deterministic', modelSource: 'runtime',
            costBasis: 'deterministic', inputTok: 0, cacheReadTok: 0, thinkingTok: 0, outputTok: 0, costUsd: 0.00, savingsPct: 100,
            verdictSummary: 'Timed out at 900s during OrchestrationReplayTests teardown while running single-shard mode (shards=1). Requires DEC-51 approval for 4 shards.', evidenceRef: 'logs/exec-eu-02-900s.log',
            earlierRuns: [{ attempt: 2, outcome: 'failed', dur: '15m 00s', tok: '0', cost: '$0.00', note: 'Same 900s wall-clock cap hit' }],
            logSnippet: '[09:34:22] ERROR: Command exceeded 900s wall-clock limit on shard 1/1 -> Release Hold applied',
          },
          {
            id: 'post-aspect', phase: 'post', name: 'Aspect · Quality & R1–R9 review', kind: 'aspect', runMode: 'parallel',
            status: 'passed', host: 'review-executor-01', dur: '1m 22s', model: 'claude-4.5-sonnet', modelSource: 'project',
            costBasis: 'model', inputTok: 118000, cacheReadTok: 89000, thinkingTok: 46000, outputTok: 24000, costUsd: 1.20, savingsPct: 18,
            verdictSummary: 'Code logic accepted (ClearPool fix sound); flagged stale prompt-review@v4 pin and escalated timeout hold to DEC-51.', evidenceRef: 'reviews/quality-aspect.md',
            earlierRuns: null, logSnippet: '[09:34:25] Quality lead @ v3 -> Conditional Accept pending DEC-51',
          },
          {
            id: 'post-gate', phase: 'post', name: 'Release Gate #142 & Owner DEC-51', kind: 'orchestrator', runMode: 'sequential',
            status: 'needsDecision', host: 'merge-gate', dur: 'parked', model: 'deterministic', modelSource: 'policy',
            costBasis: 'not-run', inputTok: 0, cacheReadTok: 0, thinkingTok: 0, outputTok: 0, costUsd: 0.00, savingsPct: 0,
            verdictSummary: 'Waiting on Owner Decision DEC-51 (enable 4 parallel shards on VerificationRunner).', evidenceRef: 'decisions/DEC-51',
            earlierRuns: null, logSnippet: '[09:34:26] Gate parked · waiting for DEC-51 option selection',
          },
        ],
      },
      tokenBreakdown: {
        // Reconciled exact R3 math: fresh 129k + cacheRead 408k + think 196k + output 79k = 812k tokens!
        // Costs: Pre ($0.04) + Core Attempt 3 ($3.58) + Aspect Review ($1.20) = $4.82 (plus $1.57 across earlier failed Attempts 1-2 = $6.39 cumulative)
        totalTok: 812000,
        totalCostUsd: 4.82,
        cumulativeAllAttemptsCostUsd: 6.39,
        inputFresh: 129000,
        cacheRead: 408000,
        thinking: 196000,
        output: 79000,
        cacheHitPct: 76,
        cacheSavingsUsd: 2.84,
        economySavingsUsd: 0.92,
        deterministicSteps: 5,
        attempts: [
          { n: 1, model: 'gpt-6.2-sol (med)', dur: '6m 40s', tok: 142000, cacheHitPct: 54, costUsd: 0.88, outcome: 'Failed · ClearPool missing' },
          { n: 2, model: 'gpt-6.2-sol (high)', dur: '4m 55s', tok: 110000, cacheHitPct: 68, costUsd: 0.69, outcome: 'Failed · 900s gate timeout' },
          { n: 3, model: 'gpt-6.2-sol (high) + Sonnet', dur: '14m 52s', tok: 812000, cacheHitPct: 76, costUsd: 4.82, outcome: 'Hold · Awaits DEC-51' },
        ],
      },
      promptMd: `## Objective
Repair the full backend verification run on commit \`e1aaf37af\` so the production release gate completes deterministically under the 10-minute SLO.

## Context & Pinned Artifacts
- Triggered by release hold on **Production Gate #142** after 2 consecutive runner timeouts at \`900s\`.
- Governed by **Quality lead @ v3** (CHG-14) and **G2 @ v2 (Visual & Review Verification Coverage)**.
- Related specs: \`AGT-W3476 @ v3\` (Execution patterns) and \`prompt-review @ v4\` *(stale → v5 available)*.

## Scope
1. Profile \`Backend.Verification.Tests\` fixture lifecycle and identify orphaned PostgreSQL transaction locks.
2. Ensure every integration test disposes its isolated schema within \`< 1.5s\`.
3. Attach deterministic timing receipt and green run proof to the release gate.

## Acceptance Criteria
- [x] Reproduce timeout locally inside isolated container executor
- [x] Isolate lock contention in \`TaskTransitionFixture.DisposeAsync()\`
- [ ] Full backend suite passes in \`< 600s\` with zero hanging connections
- [ ] Remote verification receipt attached and signed by \`review-executor-01\``,
      evidence: [
        { id: 'EV-1', severity: 'fail', title: 'Backend verification timed out at 900.0s', file: 'tests/Backend.Verification/TaskTransitionFixture.cs', rubric: 'Runtime & Gate SLO', detail: '3 parallel test workers deadlocked waiting on pg_locks during schema drop after attempt 3.', verdict: 'Hold' },
        { id: 'EV-2', severity: 'ok', title: 'Unit suite green (412 / 412 passed in 18.4s)', file: 'tests/Backend.Verification/VerificationRunner.props', rubric: 'Core Domain Logic', detail: 'All lane-transition invariants and R9 contract tests passed with 0 warnings.', verdict: 'Passed' },
        { id: 'EV-3', severity: 'warn', title: 'Stale reviewer prompt pin detected (v4 vs v5)', file: 'tests/Backend.Verification/Diagnostics/LockTraceCollector.cs', rubric: 'Org & Change Steward', detail: 'Card ran with prompt-review@v4; v5 adds automated fixture-timeout triage rules.', verdict: 'Drift' },
      ],
      screenshots: [
        { label: 'Release Gate #142 — Hold State', meta: 'Light · 1440×900 · Fail receipt', status: 'fail' },
        { label: 'Fixture Lock Flamegraph', meta: 'pg_stat_activity · 14m 52s', status: 'warn' },
      ],
      steps: [
        { n: 1, id: 'pre-brief', name: 'Brief check & dependency gate', skill: 'prompt-brief-check @ v7', status: 'ok', host: 'orchestrator', dur: '3s', tok: '19k', cost: '$0.04' },
        { n: 2, id: 'pre-bind', name: 'Prompt enrichment & version pins', skill: 'context-binder @ v3', status: 'ok', host: 'runner-01', dur: '9s', tok: '0 (det)', cost: '$0.00' },
        { n: 3, id: 'core-code', name: 'Agent execution (Attempt 3)', skill: 'gpt-6.2-sol (high)', status: 'ok', host: 'runner-01', dur: '5m 14s', tok: '614k', cost: '$3.58' },
        { n: 4, id: 'post-int', name: 'Remote verification & test gate', skill: 'review-executor-01', status: 'fail', host: 'exec-eu-02', dur: '15m 00s', tok: '0 (det)', cost: '$0.00' },
        { n: 5, id: 'post-aspect', name: 'Aspect & Quality review', skill: 'claude-4.5-sonnet', status: 'ok', host: 'review-executor-01', dur: '1m 22s', tok: '179k', cost: '$1.20' },
      ],
      protocol: [
        { role: 'system', actor: 'Orchestrator', time: '09:14 UTC', text: 'Dispatched Attempt 3 on runner-01 (container-default worktree). Pinned: Quality lead @ v3, G2 @ v2, prompt-review @ v4.' },
        { role: 'agent', actor: 'gpt-6.2-sol (high)', time: '09:19 UTC', text: 'Identified missing `NpgsqlConnection.ClearPool()` in `TaskTransitionFixture.DisposeAsync()`. Added explicit connection pool teardown and deterministic schema drop timeout (10s). Committed `e1aaf37` and pushed to isolated verification runner.' },
        { role: 'reviewer', actor: 'Quality lead @ v3', time: '09:34 UTC', text: 'Unit tests passed (412/412), but full backend integration suite still hit the 900s wall-clock cap on shard 2 (`OrchestrationReplayTests`). Applying Release Hold until shard parallelism or root-cause lock fix lands.' },
        { role: 'steward', actor: 'Org & Change Steward @ v1', time: '09:36 UTC', text: 'Flagged 1 stale prompt pin (`prompt-review @ v4 → v5`) and linked this hold to Decision `DEC-51` for Owner triage.' },
      ],
      commits: [
        { sha: 'e1aaf37', msg: 'fix(tests): clear Npgsql pool before schema drop in TaskTransitionFixture', author: 'codex-agent', time: '42m ago', files: 2, adds: 17, dels: 3 },
        { sha: '9c40b21', msg: 'chore(tests): capture pg_stat_activity diagnostics on teardown timeout', author: 'codex-agent', time: '1h 18m ago', files: 1, adds: 14, dels: 0 },
      ],
      cliLog: [
        '[09:14:02] runner-01  $ git worktree add /srv/runners/runner-01/wt/agt-4966 fix/agt-4966-backend-verification-timeout',
        '[09:14:06] runner-01  ✓ Pinned artifacts verified (2 current, 1 stale: prompt-review@v4)',
        '[09:15:18] codex      Running dotnet test tests/Backend.Unit --configuration Release',
        '[09:15:36] codex      Passed!  - Failed:     0, Passed:   412, Skipped:     0, Total:   412 - Duration: 18.4 s',
        '[09:19:11] codex      Committed e1aaf37 (+68/-19 across 3 files)',
        '[09:19:22] exec-eu-02 Dispatching remote verification suite (timeout=900s, shards=1)',
        '[09:34:22] exec-eu-02 ERROR: Command exceeded 900s wall-clock limit during OrchestrationReplayTests teardown',
        '[09:34:23] gate       Release hold applied on commit e1aaf37af · Escalated to Owner (DEC-51)',
      ],
      gates: [
        { label: 'Remote build (Release)', status: 'ok', note: '0 errors · 41s' },
        { label: 'Unit test suite', status: 'ok', note: '412 / 412 green' },
        { label: 'Backend integration suite', status: 'fail', note: 'Timed out at 900s' },
        { label: 'R1–R9 structure & style lint', status: 'ok', note: 'Passed' },
        { label: 'Production release promotion', status: 'warn', note: 'Held pending DEC-51' },
      ],
    },

    'AGT-4778': {
      branch: 'feat/agt-4778-lineage-related-panel',
      worktree: '/srv/runners/runner-02/wt/agt-4778',
      runner: 'runner-02 · linux-x64 (active · streaming)',
      environment: 'Preview ready · https://preview-4778.studio.local',
      reviewRound: { delivered: 1, maximum: 3, spentBy: 'Design lead @ v3' },
      elapsed: '4m 12s (running)',
      parkedReason: null,
      decisionCard: null,
      comprehension: {
        riskLevel: 'Low',
        problem: 'Bisher sprangen Operatoren beim Prüfen von Dokument-, Goal- oder Team-Referenzen auf andere Seiten weg und verloren den Kontext zur aktuellen Task-Karte.',
        solution: 'Führt eine einheitliche `<app-lineage-panel>`-Komponente ein, die direkt an Ort und Stelle alle typisierten Beziehungen (`Depends on`, `Referenced by`, `Supersedes`) inklusive exakter Versions-Pins (`vN`) rendert.',
        howItWorks: [
          '1. Komponente erhält `entityKey` und gebundene `pins` über Angular Signals.',
          '2. Graph-Resolver lädt direktionale Vor-/Rückwärts-Kanten aus Task Server `/api/lineage/{key}`.',
          '3. Klick auf verknüpfte Artefakte öffnet Detail oder Sidesheet ohne Kontextverlust.',
        ],
        invariants: [
          'R1–R9 strikt eingehalten: keine farbigen linken Akzentstreifen, volle Light/Dark-Token-Parität.',
          'Historische Links zeigen immer die zum Ausführungszeitpunkt gültige Version (`@ vN`).',
        ],
        blastRadius: {
          touched: ['shared/lineage-panel', 'Task Detail & Document Sidesheet', 'e2e/lineage-panel.spec.ts'],
          unaffected: ['Backend Pipeline Execution', 'Runner Lease Contract'],
        },
        archNodes: [
          { id: 'n-lp', label: 'LineagePanelComponent', sub: 'Angular 21 · Modified', layer: 'Shared UI', role: 'modified', owner: 'Design lead @ v3', files: ['frontend/src/app/shared/lineage-panel/lineage-panel.component.ts'], adr: 'AGT-W3474 @ v5', desc: 'Standalone Angular Signal-Komponente für bidirektionale Versions- und Beziehungsanzeige.', x: 255, y: 82 },
          { id: 'n-tpl', label: 'Lineage Template HTML', sub: 'R1-R9 Flat · Modified', layer: 'UI View', role: 'modified', owner: 'Design lead @ v3', files: ['frontend/src/app/shared/lineage-panel/lineage-panel.component.html'], adr: 'G7 UI Consistency', desc: 'Flaches Grid ohne farbige linke Balken; trennt Eingehende vs. Ausgehende Kanten klar.', x: 35, y: 82 },
          { id: 'n-e2e', label: 'Playwright Dual-Theme', sub: 'Light + Dark · Added', layer: 'E2E Verification', role: 'test', owner: 'Quality lead @ v3', files: ['frontend/e2e/lineage-panel.spec.ts'], adr: 'G2 @ v2', desc: 'Prüft 1440px und 1180px ohne Clipping in Light und Dark Mode.', x: 495, y: 82 },
        ],
        archEdges: [
          { from: 'n-tpl', to: 'n-lp', label: 'binds signals' },
          { from: 'n-e2e', to: 'n-lp', label: 'verifies R1-R9' },
        ],
        symbols: [
          { name: 'LineagePanelComponent', file: 'frontend/src/app/shared/lineage-panel/lineage-panel.component.ts', layer: 'Angular Shared', change: 'Added · Standalone + OnPush', callers: 'TaskDetail, DocSidesheet', testedBy: 'Playwright queued (step 4)' },
          { name: 'buildLineageEdges()', file: 'frontend/src/app/shared/lineage-panel/lineage-panel.component.ts', layer: 'Selector', change: 'Added · Pure computed signal', callers: 'LineagePanelComponent', testedBy: 'Unit spec green' },
        ],
      },
      changedFiles: [
        fileObj({
          path: 'frontend/src/app/shared/lineage-panel/lineage-panel.component.ts',
          commit: 'a82f19c', status: 'A', layer: 'Angular Signal Component', adds: 14, dels: 0,
          whyChanged: 'Neue Standalone-UI-Komponente zum Anzeigen von Artefakt-Abhängigkeiten und unveränderlichen Version-Pins neben dem aktiven Work-Item.',
          symbols: ['LineagePanelComponent', 'buildLineageEdges()'],
          unified: [
            { oldLn: 1, newLn: 1, t: 'hunk', text: '@@ -0,0 +1,14 @@ (New Component)' },
            { oldLn: null, newLn: 1,  t: 'add', text: 'import { ChangeDetectionStrategy, Component, computed, input } from "@angular/core";' },
            { oldLn: null, newLn: 2,  t: 'add', text: '@Component({' },
            { oldLn: null, newLn: 3,  t: 'add', text: '  selector: "app-lineage-panel",' },
            { oldLn: null, newLn: 4,  t: 'add', text: '  standalone: true,' },
            { oldLn: null, newLn: 5,  t: 'add', text: '  changeDetection: ChangeDetectionStrategy.OnPush,' },
            { oldLn: null, newLn: 6,  t: 'add', text: '  templateUrl: "./lineage-panel.component.html",' },
            { oldLn: null, newLn: 7,  t: 'add', text: '})' },
            { oldLn: null, newLn: 8,  t: 'add', text: 'export class LineagePanelComponent {' },
            { oldLn: null, newLn: 9,  t: 'add', text: '  readonly entityKey = input.required<string>();' },
            { oldLn: null, newLn: 10, t: 'add', text: '  readonly pins = input<readonly VersionPin[]>([]);' },
            { oldLn: null, newLn: 11, t: 'add', text: '  readonly staleCount = computed(() => this.pins().filter(p => p.stale).length);' },
            { oldLn: null, newLn: 12, t: 'add', text: '}' },
          ],
        }),
        fileObj({
          path: 'frontend/src/app/shared/lineage-panel/lineage-panel.component.html',
          commit: 'a82f19c', status: 'A', layer: 'Angular Template', adds: 9, dels: 0,
          whyChanged: 'Rendert R1-konforme flache Versions-Pills ohne linke Zierstreifen inklusive Hinweis auf veraltete Pins.',
          symbols: ['@for pin of pins()'],
          unified: [
            { oldLn: 1, newLn: 1, t: 'hunk', text: '@@ -0,0 +1,9 @@' },
            { oldLn: null, newLn: 1, t: 'add', text: '<section class="lineage-panel" data-testid="lineage-panel">' },
            { oldLn: null, newLn: 2, t: 'add', text: '  <header class="lineage-head"><strong>Lineage ({{ entityKey() }})</strong></header>' },
            { oldLn: null, newLn: 3, t: 'add', text: '  @for (pin of pins(); track pin.key) {' },
            { oldLn: null, newLn: 4, t: 'add', text: '    <span class="ver-chip" [class.stale]="pin.stale">{{ pin.key }} @ {{ pin.version }}</span>' },
            { oldLn: null, newLn: 5, t: 'add', text: '  }' },
            { oldLn: null, newLn: 6, t: 'add', text: '</section>' },
          ],
        }),
        fileObj({
          path: 'frontend/e2e/lineage-panel.spec.ts',
          commit: 'a82f19c', status: 'A', layer: 'Playwright Visual Spec', adds: 7, dels: 0,
          whyChanged: 'Automatischer visueller Nachweis für Light + Dark Mode und Null-Clipping bei 1180px.',
          symbols: ['test("lineage-panel light and dark parity")'],
          unified: [
            { oldLn: 1, newLn: 1, t: 'hunk', text: '@@ -0,0 +1,7 @@' },
            { oldLn: null, newLn: 1, t: 'add', text: 'test("lineage-panel renders pinned versions without clipping", async ({ page }) => {' },
            { oldLn: null, newLn: 2, t: 'add', text: '  await page.setViewportSize({ width: 1180, height: 820 });' },
            { oldLn: null, newLn: 3, t: 'add', text: '  await expect(page.getByTestId("lineage-panel")).toBeVisible();' },
            { oldLn: null, newLn: 4, t: 'add', text: '});' },
          ],
        }),
      ],
      pipelinePhases: {
        pre: [
          { id: 'pre-brief', phase: 'pre', name: 'Brief check & dependency gate', kind: 'module', runMode: 'sequential', status: 'passed', host: 'orchestrator', dur: '2s', model: 'gpt-6.2-mini', modelSource: 'policy-economy', costBasis: 'model', inputTok: 5000, cacheReadTok: 3000, thinkingTok: 1000, outputTok: 800, costUsd: 0.03, savingsPct: 60, verdictSummary: '4/4 artifact version pins valid.', evidenceRef: 'brief-check.json', earlierRuns: null, logSnippet: '[11:02:10] Passed brief-check@v7' },
          { id: 'pre-bind', phase: 'pre', name: 'Context binder', kind: 'tool', runMode: 'sequential', status: 'passed', host: 'runner-02', dur: '7s', model: 'deterministic', modelSource: 'runtime', costBasis: 'deterministic', inputTok: 0, cacheReadTok: 0, thinkingTok: 0, outputTok: 0, costUsd: 0.00, savingsPct: 100, verdictSummary: 'Worktree ready on runner-02.', evidenceRef: 'pins.json', earlierRuns: null, logSnippet: '[11:02:17] Worktree /srv/runners/runner-02/wt/agt-4778 checked out' },
        ],
        core: [
          { id: 'core-code', phase: 'core', name: 'Coding implementation (Live)', kind: 'core', runMode: 'sequential', status: 'running', host: 'runner-02', dur: '4m 12s…', model: 'gpt-6.2-sol (high)', modelSource: 'task-override', costBasis: 'model', inputTok: 102000, cacheReadTok: 84000, thinkingTok: 38000, outputTok: 19000, costUsd: 1.61, savingsPct: 0, verdictSummary: 'Implemented LineagePanelComponent + updating dark-mode Playwright spec.', evidenceRef: 'git/a82f19c.diff', earlierRuns: null, logSnippet: '[11:06:10] Running npm run lint:structure...' },
        ],
        post: [
          { id: 'post-lint', phase: 'post', name: 'Structure lint (R1–R9)', kind: 'tool', runMode: 'parallel', status: 'running', host: 'runner-02', dur: 'running…', model: 'deterministic', modelSource: 'runtime', costBasis: 'deterministic', inputTok: 0, cacheReadTok: 0, thinkingTok: 0, outputTok: 0, costUsd: 0.00, savingsPct: 100, verdictSummary: 'Checking CSS + DOM compliance.', evidenceRef: 'pending', earlierRuns: null, logSnippet: '[11:06:12] lint:structure executing...' },
          { id: 'post-pw', phase: 'post', name: 'Playwright Light + Dark', kind: 'aspect', runMode: 'parallel', status: 'planned', host: 'review-executor-01', dur: 'queued', model: 'claude-4.5-sonnet', modelSource: 'project', costBasis: 'not-run', inputTok: 0, cacheReadTok: 0, thinkingTok: 0, outputTok: 0, costUsd: 0.00, savingsPct: 0, verdictSummary: 'Queued after core implementation finishes.', evidenceRef: 'pending', earlierRuns: null, logSnippet: 'Waiting for core-code completion' },
        ],
      },
      tokenBreakdown: {
        totalTok: 252800,
        totalCostUsd: 1.64,
        cumulativeAllAttemptsCostUsd: 1.64,
        inputFresh: 20000,
        cacheRead: 87000,
        thinking: 39000,
        output: 19800,
        cacheHitPct: 81,
        cacheSavingsUsd: 0.94,
        economySavingsUsd: 0.08,
        deterministicSteps: 2,
        attempts: [
          { n: 1, model: 'gpt-6.2-sol (high)', dur: '4m 12s…', tok: 252800, cacheHitPct: 81, costUsd: 1.64, outcome: 'Running (Attempt 1)' },
        ],
      },
      promptMd: `## Objective
Add a unified **Lineage & Related** side panel across Document, Task Card, Goal, and Persona pages so operators can trace every decision back to its exact versioned inputs.

## Linked Decision & Charter
- Implements Decision: **Place lineage beside the work** (keep context in-place instead of forcing page teleports).
- Governed by **Design lead @ v3**, **AGT-W3474 @ v5**, **G4 @ v2**, and **prompt-brief-check @ v7**.

## Acceptance Criteria
- [x] Unified lineage contract returning typed directional links (\`Depends on\`, \`Referenced by\`, \`Supersedes\`)
- [x] Immutable version-pin badges (\`vN\`) rendered beside every historical link
- [ ] Playwright visual proof in Light and Dark themes (0 R1–R9 lint violations)
- [ ] Zero horizontal clipping at \`1180px\` and \`1440px\``,
      evidence: [
        { id: 'EV-1', severity: 'ok', title: 'Brief & version pins validated (4/4 current)', file: 'frontend/src/app/shared/lineage-panel/lineage-panel.component.ts', rubric: 'Intake Gate v7', detail: 'All 4 referenced artifacts match latest immutable versions.', verdict: 'Passed' },
        { id: 'EV-2', severity: 'warn', title: 'Playwright dark-mode visual check queued', file: 'frontend/e2e/lineage-panel.spec.ts', rubric: 'Visual Proof (G2@v2)', detail: 'Waiting for execution step 3 to finish before remote screenshot capture.', verdict: 'Pending' },
      ],
      screenshots: [
        { label: 'Lineage Panel — Light Draft', meta: '1440×900 · Preview build', status: 'ok' },
        { label: 'Lineage Panel — Dark Draft', meta: '1440×900 · Pending final run', status: 'warn' },
      ],
      steps: [
        { n: 1, id: 'pre-brief', name: 'Brief check & dependency gate', skill: 'prompt-brief-check @ v7', status: 'ok', host: 'orchestrator', dur: '2s', tok: '9.8k', cost: '$0.03' },
        { n: 2, id: 'pre-bind', name: 'Context binder', skill: 'context-binder @ v3', status: 'ok', host: 'runner-02', dur: '7s', tok: '0 (det)', cost: '$0.00' },
        { n: 3, id: 'core-code', name: 'Agent execution (Attempt 1 · Live)', skill: 'gpt-6.2-sol (high)', status: 'active', host: 'runner-02', dur: '4m 12s…', tok: '243k', cost: '$1.61' },
        { n: 4, id: 'post-lint', name: 'Structure lint (R1–R9)', skill: 'lint:structure', status: 'active', host: 'runner-02', dur: 'live', tok: '0 (det)', cost: '$0.00' },
        { n: 5, id: 'post-pw', name: 'Playwright Light + Dark', skill: 'review-executor-01', status: 'pending', host: 'queued', dur: '—', tok: '—', cost: '—' },
      ],
      protocol: [
        { role: 'system', actor: 'Orchestrator', time: '11:02 UTC', text: 'Dispatched Attempt 1 on runner-02. All 4 version pins current (`Design lead@v3`, `AGT-W3474@v5`, `G4@v2`, `prompt-brief-check@v7`).' },
        { role: 'agent', actor: 'gpt-6.2-sol (high)', time: '11:05 UTC', text: 'Implemented `<app-lineage-panel>` with bidirectional graph synthesis and version-pin chips. Currently updating unit specs and adding dark-mode Playwright snapshot assertions.' },
      ],
      commits: [
        { sha: 'a82f19c', msg: 'feat(ui): add shared lineage and version-pin side panel component', author: 'codex-agent', time: '18m ago', files: 3, adds: 30, dels: 0 },
      ],
      cliLog: [
        '[11:02:14] runner-02  $ git worktree add /srv/runners/runner-02/wt/agt-4778 feat/agt-4778-lineage-related-panel',
        '[11:02:17] runner-02  ✓ All 4 pinned versions up to date (0 drift)',
        '[11:04:41] codex      Created lineage-panel.component.ts (+14 lines)',
        '[11:06:10] codex      Running npm run lint:structure (checking R1–R9 hard rules)...',
      ],
      gates: [
        { label: 'Brief & version-pin check', status: 'ok', note: '4/4 current' },
        { label: 'Frontend TypeScript build', status: 'ok', note: '0 errors' },
        { label: 'Playwright Light + Dark proof', status: 'warn', note: 'Queued after step 3' },
        { label: 'R1–R9 structure lint', status: 'warn', note: 'Running…' },
      ],
    },
  };

  function buildRichRecord(t, D) {
    const tel = (D.taskTelemetry && D.taskTelemetry[t.key]) || {};
    const preset = RICH_TASKS[t.key];
    if (preset) return { ...preset, tel };

    const slug = t.key.toLowerCase();
    const isFail = tel.tests === 'failed' || t.lane === 'escalated';
    const isProven = tel.tests === 'proven';
    const tokNum = (parseInt(String(tel.tokens || '180').replace(/[^0-9]/g, ''), 10) || 180) * 1000;
    const costUsd = Math.round((tokNum / 1000) * 0.0058 * 100) / 100;
    const revSha = tel.rev || '7b19e04';
    const mainPath = `src/${t.project.toLowerCase()}/core/${slug.replace(/[^a-z0-9]/g, '-')}.ts`;
    const testPath = `src/${t.project.toLowerCase()}/core/${slug.replace(/[^a-z0-9]/g, '-')}.spec.ts`;

    const inputFresh = Math.round(tokNum * 0.16);
    const cacheRead = Math.round(tokNum * 0.50);
    const thinking = Math.round(tokNum * 0.24);
    const output = Math.max(0, tokNum - inputFresh - cacheRead - thinking);

    return {
      tel,
      branch: `${isFail ? 'fix' : 'feat'}/${slug}-${t.title.toLowerCase().replace(/[^a-z0-9]+/g, '-').slice(0, 28)}`,
      worktree: `/srv/runners/runner-01/wt/${slug}`,
      runner: tel.running ? 'runner-02 · linux-x64 (active)' : 'runner-01 · linux-x64 (isolated worktree)',
      environment: tel.delivery || (isProven ? 'Integration · Verified' : 'Worktree sandbox'),
      reviewRound: { delivered: Math.min(3, t.attempt || 1), maximum: 3, spentBy: tel.ownerFull || 'Quality lead @ v3' },
      costUsd,
      elapsed: tel.running ? '6m 18s (live)' : '4m 42s',
      parkedReason: t.lane === 'escalated' ? `${t.step}: ${t.evidence}` : null,
      decisionCard: tel.decisionLink ? {
        id: 'DEC-52',
        question: `${tel.decisionLink} — select preferred execution policy for ${t.key}:`,
        options: [
          { id: 'opt-a', label: 'Apply recommended policy & resume automated pipeline', impact: 'Keeps full audit trail and unblocks downstream cards' },
          { id: 'opt-b', label: 'Keep parked for manual Owner review in next triage window', impact: 'Zero automated mutation; preserves current snapshot' },
        ],
      } : null,
      comprehension: {
        riskLevel: isFail ? 'High' : 'Low',
        problem: t.summary || `Bearbeitet Arbeitspaket ${t.key}: ${t.title}`,
        solution: `Implementiert geordnete Zustands- und Versionsprüfung in \`${mainPath}\` inklusive zugehörigem Verification-Spec.`,
        howItWorks: [
          `1. Lädt die unveränderlichen Version-Pins vor Ausführung.`,
          `2. Prüft Invarianten und meldet Drift über strukturierte Telemetrie.`,
          `3. Schreibt verifizierbaren Beleg an ${t.key} für das Gate.`,
        ],
        invariants: [
          'Keine Änderung an fremden Projekt-Boundaries.',
          'Deterministischer Run ohne Netzwerklecks.',
        ],
        blastRadius: {
          touched: [mainPath, testPath],
          unaffected: ['Global Auth & T2 Hardware Key', 'Unrelated Workspace Projects'],
        },
        archNodes: [
          { id: 'n-core', label: `${t.key} Handler`, sub: 'Core · Modified', layer: 'Domain Logic', role: 'modified', owner: tel.ownerFull || 'Engineering lead', files: [mainPath], adr: 'G4 @ v2', desc: t.summary, x: 255, y: 82 },
          { id: 'n-spec', label: 'Verification Spec', sub: isProven ? 'Passed' : isFail ? 'Attention' : 'Queued', layer: 'Test Suite', role: 'test', owner: 'Quality lead @ v3', files: [testPath], adr: 'G2 @ v2', desc: t.evidence, x: 495, y: 82 },
          { id: 'n-pins', label: 'Version Pin Resolver', sub: 'Context Input', layer: 'Governance', role: 'caller', owner: 'Org & Change Steward', files: [mainPath], adr: 'AGT-W3473 @ v4', desc: 'Stellt aktuelle Dokument- und Charter-Versionen bereit.', x: 35, y: 82 },
        ],
        archEdges: [
          { from: 'n-pins', to: 'n-core', label: 'version pins' },
          { from: 'n-core', to: 'n-spec', label: 'verified by' },
        ],
        symbols: [
          { name: 'executeSlice(ctx)', file: mainPath, layer: 'Domain', change: 'Modified · Version-pin guard', callers: 'Orchestrator Dispatch', testedBy: isProven ? 'Unit + Integration green' : t.evidence },
          { name: 'shouldEmitDriftWarning()', file: testPath, layer: 'Spec', change: 'Added · Regression guard', callers: 'Test runner', testedBy: isProven ? 'Passed' : 'Pending' },
        ],
      },
      changedFiles: [
        fileObj({
          path: mainPath, commit: revSha, status: 'M', layer: 'Domain Handler', adds: 4, dels: 1,
          whyChanged: 'Bindet unveränderliche Versions-Pins in den Execution-Dispatch ein und meldet Drift explizit.',
          symbols: ['executeSlice()'],
          unified: [
            { oldLn: 42, newLn: 42, t: 'hunk', text: '@@ -42,6 +42,9 @@ export async function executeSlice(ctx: RunContext) {' },
            { oldLn: 43, newLn: 43, t: 'ctx',  text: '  const pinned = await ctx.resolveVersionPins();' },
            { oldLn: null, newLn: 44, t: 'add', text: '  if (pinned.hasStalePins) {' },
            { oldLn: null, newLn: 45, t: 'add', text: '    ctx.telemetry.emitDriftWarning(pinned.staleKeys);' },
            { oldLn: null, newLn: 46, t: 'add', text: '  }' },
            { oldLn: 44, newLn: null, t: 'del', text: '  return legacyDispatch(ctx);' },
            { oldLn: null, newLn: 47, t: 'add', text: '  return verifiedDispatch(ctx, pinned);' },
            { oldLn: 45, newLn: 48, t: 'ctx',  text: '}' },
          ],
        }),
        fileObj({
          path: testPath, commit: revSha, status: 'A', layer: 'Unit Spec', adds: 5, dels: 0,
          whyChanged: 'Verifiziert, dass veraltete Pins beim Dispatch erkannt werden.',
          symbols: ['it("flags stale version pins")'],
          unified: [
            { oldLn: 1, newLn: 1, t: 'hunk', text: '@@ -0,0 +1,5 @@' },
            { oldLn: null, newLn: 1, t: 'add', text: 'it("flags stale version pins", async () => {' },
            { oldLn: null, newLn: 2, t: 'add', text: '  const res = await executeSlice(mockStaleCtx());' },
            { oldLn: null, newLn: 3, t: 'add', text: '  expect(res.driftWarnings.length).toBeGreaterThan(0);' },
            { oldLn: null, newLn: 4, t: 'add', text: '});' },
          ],
        }),
      ],
      pipelinePhases: {
        pre: [
          { id: 'pre-brief', phase: 'pre', name: 'Brief check & dep gate', kind: 'module', runMode: 'sequential', status: 'passed', host: 'orchestrator', dur: '3s', model: 'gpt-6.2-mini', modelSource: 'policy-economy', costBasis: 'model', inputTok: Math.round(tokNum * 0.04), cacheReadTok: Math.round(tokNum * 0.04), thinkingTok: 1500, outputTok: 800, costUsd: 0.04, savingsPct: 60, verdictSummary: 'Brief check passed.', evidenceRef: 'brief.json', earlierRuns: null, logSnippet: 'Brief check @ v7 green' },
          { id: 'pre-bind', phase: 'pre', name: 'Context binder', kind: 'tool', runMode: 'sequential', status: 'passed', host: 'runner-01', dur: '7s', model: 'deterministic', modelSource: 'runtime', costBasis: 'deterministic', inputTok: 0, cacheReadTok: 0, thinkingTok: 0, outputTok: 0, costUsd: 0, savingsPct: 100, verdictSummary: 'Worktree initialized.', evidenceRef: 'pins.json', earlierRuns: null, logSnippet: `Worktree ready: /srv/runners/runner-01/wt/${slug}` },
        ],
        core: [
          { id: 'core-code', phase: 'core', name: `Agent execution (Attempt ${t.attempt})`, kind: 'core', runMode: 'sequential', status: tel.running ? 'running' : isFail ? 'failed' : 'passed', host: 'runner-01', dur: '4m 18s', model: `${t.model} (${t.level})`, modelSource: 'task-override', costBasis: 'model', inputTok: inputFresh, cacheReadTok: cacheRead, thinkingTok: thinking, outputTok: output, costUsd: Math.round(costUsd * 0.78 * 100) / 100, savingsPct: 0, verdictSummary: t.summary, evidenceRef: `git/${revSha}.diff`, earlierRuns: null, logSnippet: `Executing ${t.key} with ${t.model}` },
        ],
        post: [
          { id: 'post-verify', phase: 'post', name: 'Remote test verification', kind: 'tool', runMode: 'parallel', status: isProven ? 'passed' : isFail ? 'failed' : 'planned', host: 'exec-eu-01', dur: isProven ? '1m 14s' : '—', model: 'deterministic', modelSource: 'runtime', costBasis: 'deterministic', inputTok: 0, cacheReadTok: 0, thinkingTok: 0, outputTok: 0, costUsd: 0, savingsPct: 100, verdictSummary: t.evidence, evidenceRef: 'tests/report.trx', earlierRuns: null, logSnippet: t.evidence },
          { id: 'post-aspect', phase: 'post', name: 'Review aspect & gate', kind: 'aspect', runMode: 'parallel', status: isProven ? 'passed' : 'needsDecision', host: 'review-executor-01', dur: isProven ? '48s' : 'queued', model: 'claude-4.5-sonnet', modelSource: 'project', costBasis: 'model', inputTok: 8000, cacheReadTok: 12000, thinkingTok: 4000, outputTok: 2000, costUsd: Math.max(0.05, Math.round(costUsd * 0.22 * 100) / 100), savingsPct: 15, verdictSummary: tel.reviewVerdict || 'Pending operator review', evidenceRef: 'reviews/aspect.md', earlierRuns: null, logSnippet: 'Review summary attached' },
        ],
      },
      tokenBreakdown: {
        totalTok: tokNum,
        totalCostUsd: costUsd,
        cumulativeAllAttemptsCostUsd: costUsd,
        inputFresh, cacheRead, thinking, output,
        cacheHitPct: Math.round((cacheRead / Math.max(1, inputFresh + cacheRead)) * 100),
        cacheSavingsUsd: Math.round(costUsd * 0.42 * 100) / 100,
        economySavingsUsd: 0.12,
        deterministicSteps: 2,
        attempts: [
          { n: t.attempt || 1, model: `${t.model} (${t.level})`, dur: tel.running ? '6m 18s' : '4m 42s', tok: tokNum, cacheHitPct: 74, costUsd, outcome: t.laneLabel },
        ],
      },
      promptMd: `## Objective\n${t.title}\n\n## Context\n${t.summary}\n\n## Acceptance Criteria\n- [x] Brief check passed\n- [${isProven ? 'x' : ' '}] Remote test & R1–R9 proof verified`,
      evidence: [
        { id: 'EV-1', severity: isFail ? 'fail' : isProven ? 'ok' : 'warn', title: isFail ? 'Verification requires operator decision' : isProven ? 'Automated verification & visual proof green' : 'Execution & verification in progress', file: mainPath, rubric: 'prompt-review @ v5', detail: t.evidence, verdict: tel.reviewVerdict || (isProven ? 'Accept' : 'Pending') },
      ],
      screenshots: [
        { label: `${t.key} — Light Mode Check`, meta: '1440×900 · Playwright', status: isFail ? 'fail' : 'ok' },
        { label: `${t.key} — Dark Mode Check`, meta: '1440×900 · Playwright', status: isProven ? 'ok' : 'warn' },
      ],
      steps: [
        { n: 1, id: 'pre-brief', name: 'Brief check & dependency gate', skill: 'prompt-brief-check @ v7', status: 'ok', host: 'orchestrator', dur: '3s', tok: '11k', cost: '$0.04' },
        { n: 2, id: 'pre-bind', name: 'Prompt enrichment & version pins', skill: 'context-binder @ v3', status: 'ok', host: 'runner-01', dur: '8s', tok: '0 (det)', cost: '$0.00' },
        { n: 3, id: 'core-code', name: `Agent execution (Attempt ${t.attempt})`, skill: `${t.model} (${t.level})`, status: tel.running ? 'active' : isFail ? 'fail' : 'ok', host: 'runner-01', dur: '4m 18s', tok: fmtTok(tokNum), cost: `$${costUsd.toFixed(2)}` },
        { n: 4, id: 'post-verify', name: 'Remote verification & review', skill: 'review-executor-01', status: isProven ? 'ok' : isFail ? 'fail' : 'pending', host: 'exec-eu-01', dur: isProven ? '1m 14s' : '—', tok: '0 (det)', cost: '$0.00' },
      ],
      protocol: [
        { role: 'system', actor: 'Orchestrator', time: '10:08 UTC', text: `Dispatched ${t.key} (${t.project}) Attempt ${t.attempt} on isolated container worktree.` },
        { role: 'agent', actor: `${t.model} (${t.level})`, time: '10:12 UTC', text: `${t.summary} Prepared changes and submitted receipt for automated verification.` },
        { role: 'reviewer', actor: tel.ownerFull || 'Quality lead @ v3', time: '10:16 UTC', text: t.evidence },
      ],
      commits: (tel.commits || 0) > 0 || true ? [
        { sha: revSha, msg: `${isFail ? 'fix' : 'feat'}(${t.project.toLowerCase()}): ${t.title.slice(0, 56)}`, author: `${t.cli}-agent`, time: tel.updated || '31m ago', files: 2, adds: 9, dels: 1 },
      ] : [],
      cliLog: [
        `[10:08:01] runner-01  $ git worktree add /srv/runners/runner-01/wt/${slug}`,
        `[10:08:04] runner-01  ✓ Loaded immutable version pins for ${t.key}`,
        `[10:12:34] gate       Status: ${t.laneLabel} · ${t.evidence}`,
      ],
      gates: [
        { label: 'Brief & version-pin check', status: 'ok', note: 'Validated' },
        { label: 'Remote build & unit tests', status: isFail ? 'fail' : isProven ? 'ok' : 'warn', note: isFail ? 'Attention needed' : isProven ? 'All green' : 'Pending' },
      ],
    };
  }

  const tdState = {
    layout: 'clarity',         // clarity | focus2 | split3
    clarityTab: 'understand',  // understand | code | pipeline | tokens | all
    panes: { prompt: true, protocol: true, git: true },
    maximized: null,
    deckCollapsed: true,
    promptTab: 'brief',
    protocolTab: 'conversation',
    gitTab: 'commits',
    editingPrompt: false,
    promptDrafts: {},
    selectedCommitFilter: {},  // taskKey -> 'all' | sha
    selectedFilePath: {},      // taskKey -> path
    codeViewMode: 'unified',   // unified | split | source
    reviewedFiles: {},         // `${taskKey}:${path}` -> bool
    fileNotes: {},             // `${taskKey}:${path}` -> string[]
    selectedPipeStepId: {},    // taskKey -> stepId
    rerunSteps: {},            // `${taskKey}:${stepId}` -> string
    selectedArchNodeId: {},    // taskKey -> nodeId
    selectedDecisionOpt: {},
    showLogModal: false,
    ackEvidence: {},
    modelOverride: {},
    levelOverride: {},
    laneOverride: {},
    runningOverride: {},
  };

  function statusDotCls(st) {
    if (st === 'passed' || st === 'ok') return 'ok';
    if (st === 'failed' || st === 'fail') return 'fail';
    if (st === 'running' || st === 'active') return 'active';
    return 'neutral';
  }
  function statusBadgeCls(st) {
    if (st === 'passed' || st === 'ok') return 'ok';
    if (st === 'failed' || st === 'fail') return 'danger';
    if (st === 'running' || st === 'active') return 'info';
    if (st === 'needsDecision') return 'warn';
    return 'neutral';
  }

  function renderArchSvg(tKey, comp, selectedNodeId) {
    const nodes = comp.archNodes || [];
    const edges = comp.archEdges || [];
    const byId = new Map(nodes.map(n => [n.id, n]));
    const nw = 198, nh = 54;

    return `
      <div class="td-arch-wrap">
        <svg class="td-arch-svg" viewBox="0 0 730 220" role="img" aria-label="System and call-flow impact map for ${esc(tKey)}">
          <defs>
            <marker id="tdArrow-${esc(tKey)}" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
              <path d="M 0 1 L 10 5 L 0 9 z" fill="var(--fg-faint)"/>
            </marker>
          </defs>
          ${edges.map(e => {
            const a = byId.get(e.from), b = byId.get(e.to);
            if (!a || !b) return '';
            const x1 = a.x + nw / 2, y1 = a.y + nh / 2;
            const x2 = b.x + nw / 2, y2 = b.y + nh / 2;
            const mx = (x1 + x2) / 2, my = (y1 + y2) / 2;
            return `
              <g>
                <line x1="${x1}" y1="${y1}" x2="${x2}" y2="${y2}" stroke="var(--border-strong)" stroke-width="1.6" stroke-dasharray="4 3" marker-end="url(#tdArrow-${esc(tKey)})"/>
                <rect x="${mx - 38}" y="${my - 10}" width="76" height="17" rx="4" fill="var(--bg-surface)" stroke="var(--border)"/>
                <text x="${mx}" y="${my + 2}" text-anchor="middle" font-size="10" font-family="var(--font-mono)" fill="var(--fg-dim)">${esc(e.label)}</text>
              </g>`;
          }).join('')}
          ${nodes.map(n => {
            const isSel = n.id === selectedNodeId;
            const fill = n.role === 'modified' ? 'var(--accent-soft)' : n.role === 'test' ? 'var(--state-ok-bg)' : n.role === 'caller' ? 'var(--state-info-bg)' : 'var(--bg-surface)';
            const stroke = isSel ? 'var(--accent)' : n.role === 'modified' ? 'var(--accent-border)' : n.role === 'test' ? 'var(--state-ok-border)' : 'var(--border-strong)';
            const txtColor = n.role === 'modified' ? 'var(--accent-strong)' : n.role === 'test' ? 'var(--state-ok)' : n.role === 'caller' ? 'var(--state-info)' : 'var(--fg-strong)';
            return `
              <g class="td-arch-node" data-td-arch="${esc(tKey)}:${esc(n.id)}" transform="translate(${n.x}, ${n.y})">
                <rect width="${nw}" height="${nh}" rx="8" fill="${fill}" stroke="${stroke}" stroke-width="${isSel ? '2.2' : '1.3'}"/>
                <text x="10" y="21" font-size="11.5" font-weight="700" fill="var(--fg-strong)">${esc(n.label)}</text>
                <text x="10" y="38" font-size="10" font-family="var(--font-mono)" fill="${txtColor}">${esc(n.sub)}</text>
              </g>`;
          }).join('')}
        </svg>
      </div>
    `;
  }

  function renderUnderstandModule(t, rich, renderMd, promptText, staleCount, pins) {
    const comp = rich.comprehension;
    const selArchId = tdState.selectedArchNodeId[t.key] || comp.archNodes[0]?.id;
    const selArch = comp.archNodes.find(n => n.id === selArchId) || comp.archNodes[0];

    return `
      <section class="panel" style="margin-bottom:0">
        <div class="panel-head">
          <div>
            <h2 class="panel-title">Software Comprehension · Warum &amp; Wie diese Änderung wirkt</h2>
            <span class="panel-sub">In 30 Sekunden verstehen: Problem, Lösungspfad, Invarianten &amp; Blast Radius</span>
          </div>
          <div style="display:flex;gap:6px;align-items:center">
            <span class="badge ${comp.riskLevel === 'High' ? 'danger' : comp.riskLevel === 'Medium' ? 'warn' : 'ok'}">Risk: ${esc(comp.riskLevel)}</span>
            <button type="button" class="pill-btn" data-chat-launch="code:${esc(t.key)}" style="height:24px;font-size:11px">✦ Ask Architect in Chat</button>
          </div>
        </div>
        <div class="panel-body">
          <div class="td-story-grid">
            <div class="td-story-card">
              <strong style="color:var(--fg-strong);font-size:12.5px">1 · Ausgangslage / Was war das Problem?</strong>
              <p style="margin:0;font-size:12.2px;color:var(--fg)">${esc(comp.problem)}</p>
            </div>
            <div class="td-story-card">
              <strong style="color:var(--fg-strong);font-size:12.5px">2 · Technische Lösung</strong>
              <p style="margin:0;font-size:12.2px;color:var(--fg)">${esc(comp.solution)}</p>
            </div>
            <div class="td-story-card">
              <strong style="color:var(--fg-strong);font-size:12.5px">3 · Ausführungsfluss (Step-by-Step)</strong>
              <ul class="td-md-list" style="margin:0;padding-left:16px">
                ${comp.howItWorks.map(step => `<li style="font-size:12px">${esc(step)}</li>`).join('')}
              </ul>
            </div>
            <div class="td-story-card">
              <strong style="color:var(--fg-strong);font-size:12.5px">4 · Garantien &amp; Blast Radius</strong>
              <div style="font-size:11.5px">
                <div><strong style="color:var(--state-ok)">Invarianten:</strong> ${comp.invariants.map(i => esc(i)).join(' ')}</div>
                <div style="margin-top:5px"><span class="badge warn" style="height:17px;font-size:10px">Berührt</span> <span class="mono dim">${comp.blastRadius.touched.map(esc).join(' · ')}</span></div>
                <div style="margin-top:3px"><span class="badge ok" style="height:17px;font-size:10px">Unberührt</span> <span class="mono dim">${comp.blastRadius.unaffected.map(esc).join(' · ')}</span></div>
              </div>
            </div>
          </div>
        </div>
      </section>

      <section class="panel" style="margin-bottom:0">
        <div class="panel-head">
          <div><h2 class="panel-title">System &amp; Call-Flow Impact Map (Klick auf Modul)</h2><span class="panel-sub">Zeigt direkt, welche Module geändert, aufgerufen oder durch Tests abgesichert sind</span></div>
        </div>
        <div class="panel-body" style="display:flex;flex-direction:column;gap:9px">
          ${renderArchSvg(t.key, comp, selArchId)}
          ${selArch ? `
            <div class="doc-reader-row" style="padding:9px 12px;flex-wrap:wrap;gap:10px">
              <div style="flex:1;min-width:240px">
                <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;margin-bottom:2px">
                  <strong style="color:var(--fg-strong)">${esc(selArch.label)}</strong>
                  <span class="badge neutral">${esc(selArch.layer)}</span>
                  <span class="ver-chip current">${esc(selArch.adr)}</span>
                  <span class="dim" style="font-size:11.5px">Owner: ${esc(selArch.owner)}</span>
                </div>
                <div style="font-size:12px">${esc(selArch.desc)}</div>
              </div>
              <div style="display:flex;gap:6px;flex-shrink:0">
                ${selArch.files && selArch.files.length ? `<button type="button" class="pill-btn primary" data-td-jump-file="${esc(t.key)}:${esc(selArch.files[0])}" style="height:26px;font-size:11px">Geänderten Code ansehen →</button>` : ''}
              </div>
            </div>
          ` : ''}
        </div>
      </section>

      <section class="panel" style="margin-bottom:0">
        <div class="panel-head">
          <div><h2 class="panel-title">Geänderte Symbole &amp; Proof-Abdeckung (${comp.symbols.length})</h2><span class="panel-sub">Klassen, Methoden &amp; Konfigurationen mit Aufrufern und Test-Nachweis</span></div>
        </div>
        <table class="data-table">
          <thead><tr><th>Symbol</th><th>Änderung</th><th>Aufrufer</th><th>Test-Beweis</th><th>Diff</th></tr></thead>
          <tbody>
            ${comp.symbols.map(sym => `
              <tr>
                <td><strong class="mono" style="color:var(--accent-strong)">${esc(sym.name)}</strong><div class="mono dim" style="font-size:10.5px">${esc(sym.file)}</div></td>
                <td>${esc(sym.change)}</td>
                <td class="dim">${esc(sym.callers)}</td>
                <td><span class="badge neutral">${esc(sym.testedBy)}</span></td>
                <td><button type="button" class="pill-btn" data-td-jump-file="${esc(t.key)}:${esc(sym.file)}" style="height:23px;font-size:11px">Code →</button></td>
              </tr>
            `).join('')}
          </tbody>
        </table>
      </section>

      <section class="panel" style="margin-bottom:0">
        <div class="panel-head">
          <div><h2 class="panel-title">Brief &amp; Review Evidence (${rich.evidence.length})</h2><span class="panel-sub">Owner: ${esc(rich.tel.ownerFull || 'Unassigned')} · Round ${rich.reviewRound.delivered}/${rich.reviewRound.maximum}</span></div>
          <button type="button" class="pill-btn" data-td-edit-prompt="1" style="height:24px;font-size:11px">${tdState.editingPrompt ? 'Preview' : 'Edit prompt.md'}</button>
        </div>
        <div class="panel-body" style="display:flex;flex-direction:column;gap:10px">
          ${tdState.editingPrompt ? `
            <textarea id="tdPromptTextarea" class="td-md-editor" rows="10">${esc(promptText)}</textarea>
            <div style="display:flex;justify-content:flex-end;gap:6px"><button type="button" class="pill-btn primary" data-td-save-prompt="${esc(t.key)}" style="height:26px;font-size:11.5px">Save revision</button></div>
          ` : `<div class="td-md-view">${renderMd(promptText)}</div>`}
          <div style="display:flex;flex-direction:column;gap:7px">
            ${rich.evidence.map(ev => {
              const acked = !!tdState.ackEvidence[`${t.key}:${ev.id}`];
              return `
                <div class="td-ev-card">
                  <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;margin-bottom:3px;flex-wrap:wrap">
                    <span style="display:inline-flex;align-items:center;gap:6px"><span class="badge ${ev.severity === 'fail' ? 'danger' : ev.severity === 'ok' ? 'ok' : 'warn'}">${esc(ev.verdict)}</span><strong style="color:var(--fg-strong);font-size:12.5px">${esc(ev.title)}</strong></span>
                    <button type="button" class="doc-detail-link mono" style="border:0;background:transparent;padding:0;font-size:10.5px" data-td-jump-file="${esc(t.key)}:${esc(ev.file)}">${esc(ev.file)} →</button>
                  </div>
                  <p style="margin:0 0 6px;font-size:12px">${esc(ev.detail)}</p>
                  <div style="display:flex;gap:6px">
                    <button type="button" class="pill-btn" data-td-ack-ev="${esc(t.key)}:${esc(ev.id)}" style="height:22px;font-size:11px">${acked ? 'Acknowledged ✓' : 'Acknowledge'}</button>
                    <button type="button" class="pill-btn" data-td-prefill-fup="Address ${esc(ev.title)} (${esc(ev.file)})" style="height:22px;font-size:11px">Create follow-up</button>
                  </div>
                </div>`;
            }).join('')}
          </div>
        </div>
      </section>
    `;
  }

  function renderCodeModule(t, rich) {
    const cFilter = tdState.selectedCommitFilter[t.key] || 'all';
    const files = (rich.changedFiles || []).filter(f => cFilter === 'all' || f.commit === cFilter);
    const activePath = tdState.selectedFilePath[t.key] && files.some(f => f.path === tdState.selectedFilePath[t.key])
      ? tdState.selectedFilePath[t.key]
      : (files[0] && files[0].path);
    const file = files.find(f => f.path === activePath) || files[0];
    const reviewedCount = (rich.changedFiles || []).filter(f => tdState.reviewedFiles[`${t.key}:${f.path}`]).length;
    const totalFiles = (rich.changedFiles || []).length;
    const isReviewed = file ? !!tdState.reviewedFiles[`${t.key}:${file.path}`] : false;
    const notes = file ? (tdState.fileNotes[`${t.key}:${file.path}`] || []) : [];

    return `
      <section class="panel" style="margin-bottom:0">
        <div class="panel-head">
          <div>
            <h2 class="panel-title">Geänderter Quelltext &amp; Diff Explorer (${totalFiles} Dateien)</h2>
            <span class="panel-sub">Branch <span class="mono">${esc(rich.branch)}</span> · ${reviewedCount}/${totalFiles} Dateien geprüft</span>
          </div>
          <div style="display:flex;gap:6px;align-items:center;flex-wrap:wrap">
            <select class="select-compact" id="tdCommitFilterSel" aria-label="Filter by commit" style="height:26px;font-size:11px">
              <option value="all" ${cFilter === 'all' ? 'selected' : ''}>All commits (${totalFiles} files)</option>
              ${rich.commits.map(c => `<option value="${esc(c.sha)}" ${cFilter === c.sha ? 'selected' : ''}>${esc(c.sha)} · ${esc(c.msg.slice(0, 34))}</option>`).join('')}
            </select>
          </div>
        </div>
        <div class="panel-body">
          <div class="td-code-shell">
            <div class="td-file-tree" role="listbox" aria-label="Changed files">
              ${files.map(f => {
                const rev = !!tdState.reviewedFiles[`${t.key}:${f.path}`];
                const base = f.path.split('/').pop();
                const dir = f.path.slice(0, f.path.length - base.length);
                return `
                  <button type="button" class="td-file-item ${file && f.path === file.path ? 'active' : ''}" data-td-sel-file="${esc(t.key)}:${esc(f.path)}">
                    <div style="display:flex;align-items:center;justify-content:space-between;gap:5px">
                      <span style="display:inline-flex;align-items:center;gap:5px;min-width:0">
                        <span class="badge ${f.status === 'A' ? 'ok' : 'info'}" style="height:16px;font-size:9.5px;padding:0 5px">${esc(f.status)}</span>
                        <strong class="mono" style="font-size:11.5px;color:var(--fg-strong);overflow:hidden;text-overflow:ellipsis">${esc(base)}</strong>
                      </span>
                      ${rev ? '<span class="badge ok" style="height:16px;font-size:9.5px">✓</span>' : ''}
                    </div>
                    <div class="mono dim" style="font-size:10px;overflow:hidden;text-overflow:ellipsis">${esc(dir)}</div>
                    <div style="display:flex;justify-content:space-between;font-size:10.5px" class="mono">
                      <span class="dim">${esc(f.layer)}</span>
                      <span><span style="color:var(--state-ok)">+${f.adds}</span> <span style="color:var(--state-danger)">-${f.dels}</span></span>
                    </div>
                  </button>`;
              }).join('')}
            </div>

            ${file ? `
              <div style="min-width:0;display:flex;flex-direction:column;gap:8px">
                <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;flex-wrap:wrap">
                  <div style="min-width:0">
                    <div class="mono" style="font-weight:700;font-size:12.5px;color:var(--fg-strong)">${esc(file.path)}</div>
                    <div class="dim" style="font-size:11px">Symbole: ${file.symbols.map(s => `<code>${esc(s)}</code>`).join(', ')}</div>
                  </div>
                  <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap">
                    <div class="seg" role="group" aria-label="Code view mode">
                      <button type="button" class="${tdState.codeViewMode === 'unified' ? 'active' : ''}" data-td-codemode="unified">Unified</button>
                      <button type="button" class="${tdState.codeViewMode === 'split' ? 'active' : ''}" data-td-codemode="split">Side-by-Side Split</button>
                      <button type="button" class="${tdState.codeViewMode === 'source' ? 'active' : ''}" data-td-codemode="source">Full Source</button>
                    </div>
                    <button type="button" class="pill-btn ${isReviewed ? 'primary' : ''}" data-td-mark-rev="${esc(t.key)}:${esc(file.path)}" style="height:26px;font-size:11px">${isReviewed ? 'Reviewed ✓' : 'Mark reviewed'}</button>
                    <button type="button" class="pill-btn" data-chat-launch="code:${esc(t.key)}:${esc(file.path)}" style="height:26px;font-size:11px">✦ Explain file</button>
                  </div>
                </div>

                <div class="td-why-box">
                  <strong style="color:var(--state-info)">Warum wurde diese Datei geändert?</strong> ${esc(file.whyChanged)}
                </div>

                <div class="td-code-box">
                  ${tdState.codeViewMode === 'unified' ? `
                    <table class="td-diff-table">
                      <tbody>
                        ${file.unified.map(r => r.t === 'hunk'
                          ? `<tr class="hunk"><td colspan="3">${esc(r.text)}</td></tr>`
                          : `<tr class="${r.t}"><td class="ln">${r.oldLn ?? ''}</td><td class="ln">${r.newLn ?? ''}</td><td>${r.t === 'add' ? '+ ' : r.t === 'del' ? '− ' : '  '}${esc(r.text)}</td></tr>`
                        ).join('')}
                      </tbody>
                    </table>
                  ` : tdState.codeViewMode === 'split' ? `
                    <table class="td-split-table">
                      <tbody>
                        ${file.split.map(r => r.oldT === 'hunk'
                          ? `<tr class="hunk"><td colspan="4" style="background:var(--state-info-bg);color:var(--state-info);font-weight:600">${esc(r.oldText)}</td></tr>`
                          : `<tr><td class="ln ${r.oldT}">${r.oldLn}</td><td class="sep ${r.oldT}">${esc(r.oldText)}</td><td class="ln ${r.newT}">${r.newLn}</td><td class="${r.newT}">${esc(r.newText)}</td></tr>`
                        ).join('')}
                      </tbody>
                    </table>
                  ` : `
                    <table class="td-diff-table">
                      <tbody>
                        ${file.fullSource.map(r => `<tr class="${r.isHunk ? 'hunk' : r.changed ? 'hl' : ''}"><td class="ln">${r.ln}</td><td>${esc(r.text)}</td></tr>`).join('')}
                      </tbody>
                    </table>
                  `}
                </div>

                ${notes.length ? `
                  <div style="display:flex;flex-direction:column;gap:4px">
                    ${notes.map(nt => `<div class="doc-reader-row" style="font-size:12px"><span><strong>Review Note:</strong> ${esc(nt)}</span><span class="mono dim">Owner</span></div>`).join('')}
                  </div>
                ` : ''}

                <form id="tdFileNoteForm" data-td-file-note="${esc(t.key)}:${esc(file.path)}" style="display:flex;gap:6px">
                  <input id="tdFileNoteInput" class="input-compact" style="flex:1" placeholder="Add inline review comment on ${esc(file.path.split('/').pop())}…">
                  <button type="submit" class="pill-btn" style="height:28px;font-size:11.5px">Add note</button>
                </form>
              </div>
            ` : '<span class="dim">No changed files match the selected filter.</span>'}
          </div>
        </div>
      </section>
    `;
  }

  function renderPipelineModule(t, rich) {
    const pp = rich.pipelinePhases;
    const allSteps = [...pp.pre, ...pp.core, ...pp.post];
    const selStepId = tdState.selectedPipeStepId[t.key] || (allSteps.find(s => s.status === 'failed' || s.status === 'running') || allSteps[0]).id;
    const selStep = allSteps.find(s => s.id === selStepId) || allSteps[0];
    const rerunStatus = selStep ? tdState.rerunSteps[`${t.key}:${selStep.id}`] : null;

    function renderPhaseCol(title, sub, steps) {
      return `
        <div class="td-pipe-col">
          <div style="display:flex;justify-content:space-between;align-items:center">
            <strong style="font-size:11px;letter-spacing:0.04em;text-transform:uppercase;color:var(--fg-dim)">${esc(title)}</strong>
            <span class="mono dim" style="font-size:10.5px">${esc(sub)}</span>
          </div>
          ${steps.map(st => `
            <button type="button" class="td-pipe-card ${st.id === selStep.id ? 'selected' : ''}" data-td-sel-step="${esc(t.key)}:${esc(st.id)}">
              <div style="display:flex;align-items:center;justify-content:space-between;gap:5px">
                <span style="display:inline-flex;align-items:center;gap:5px;min-width:0">
                  <span class="dot ${statusDotCls(st.status)}"></span>
                  <strong style="font-size:12px;color:var(--fg-strong);text-align:left">${esc(st.name)}</strong>
                </span>
              </div>
              <div style="display:flex;align-items:center;gap:4px;flex-wrap:wrap;font-size:10.5px" class="mono">
                <span class="badge neutral" style="height:16px;font-size:9.5px">${esc(st.kind)}</span>
                <span class="badge ${statusBadgeCls(st.status)}" style="height:16px;font-size:9.5px">${esc(st.status)}</span>
                <span class="dim">${esc(st.dur)}</span>
                <span style="margin-left:auto;color:${st.costBasis === 'deterministic' ? 'var(--state-ok)' : 'var(--fg-strong)'}">${st.costBasis === 'deterministic' ? '$0 det' : `$${st.costUsd.toFixed(2)}`}</span>
              </div>
            </button>
          `).join('')}
        </div>`;
    }

    return `
      <section class="panel" style="margin-bottom:0">
        <div class="panel-head">
          <div>
            <h2 class="panel-title">3-Phase Execution Pipeline · Pre · Core · Post (${allSteps.length} Steps)</h2>
            <span class="panel-sub">Zeigt jeden Pipeline-Schritt inklusive deterministischer \$0-Schritte, Model Routing &amp; früherer Retry-Läufe</span>
          </div>
        </div>
        <div class="panel-body">
          <div class="td-pipe-phases">
            ${renderPhaseCol('1 · Pre-Checks', `${pp.pre.length} steps`, pp.pre)}
            ${renderPhaseCol('2 · Core Execution', `${pp.core.length} step`, pp.core)}
            ${renderPhaseCol('3 · Post & Verification', `${pp.post.length} steps`, pp.post)}
          </div>

          ${selStep ? `
            <div class="card" style="padding:12px">
              <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;flex-wrap:wrap;margin-bottom:8px">
                <div>
                  <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap">
                    <span class="badge ${statusBadgeCls(selStep.status)}">${esc(selStep.status)}</span>
                    <strong style="font-size:14px;color:var(--fg-strong)">${esc(selStep.name)}</strong>
                    <span class="badge neutral">${esc(selStep.kind)} · ${esc(selStep.runMode)}</span>
                    ${selStep.savingsPct > 0 ? `<span class="badge ok">-${selStep.savingsPct}% cost saved</span>` : ''}
                  </div>
                  <div class="mono dim" style="font-size:11px;margin-top:2px">Host: ${esc(selStep.host)} · Model: ${esc(selStep.model)} (source: ${esc(selStep.modelSource)}) · costBasis: ${esc(selStep.costBasis)} · Duration: ${esc(selStep.dur)}</div>
                </div>
                <div style="display:flex;gap:6px;flex-wrap:wrap">
                  ${rerunStatus ? `<span class="badge ok">${esc(rerunStatus)}</span>` : `<button type="button" class="pill-btn primary" data-td-rerun="${esc(t.key)}:${esc(selStep.id)}" style="height:26px;font-size:11px">↻ Re-run step</button>`}
                  <button type="button" class="pill-btn" data-chat-launch="step:${esc(t.key)}:${esc(selStep.name)}" style="height:26px;font-size:11px">✦ Diagnose in Chat</button>
                </div>
              </div>

              <div class="two-col" style="gap:10px">
                <div>
                  <div style="font-size:12px;margin-bottom:6px"><strong>Ergebnis / Verdict Summary:</strong> ${esc(selStep.verdictSummary)}</div>
                  <div class="mono dim" style="font-size:11px;margin-bottom:6px">Evidence ref: <code>${esc(selStep.evidenceRef)}</code></div>
                  <pre class="td-cli-pre" style="margin:0;padding:8px;font-size:11px">${esc(selStep.logSnippet)}</pre>
                </div>
                <div>
                  <div style="font-size:12px;font-weight:650;color:var(--fg-strong);margin-bottom:5px">Token &amp; Cost Breakdown (Step)</div>
                  <dl class="meta-grid" style="margin-bottom:8px">
                    <dt>Input / Cache Read</dt><dd class="mono">${fmtTok(selStep.inputTok)} / ${fmtTok(selStep.cacheReadTok)}</dd>
                    <dt>Thinking / Output</dt><dd class="mono">${fmtTok(selStep.thinkingTok)} / ${fmtTok(selStep.outputTok)}</dd>
                    <dt>Step Cost</dt><dd class="mono"><strong>$${selStep.costUsd.toFixed(2)}</strong> (${esc(selStep.costBasis)})</dd>
                  </dl>
                  ${selStep.earlierRuns && selStep.earlierRuns.length ? `
                    <div style="font-size:11.5px;font-weight:650;color:var(--fg-strong);margin-bottom:4px">Frühere Läufe (${selStep.earlierRuns.length})</div>
                    <div style="display:flex;flex-direction:column;gap:4px">
                      ${selStep.earlierRuns.map(er => `<div class="doc-reader-row" style="padding:4px 7px;font-size:11px"><span class="mono">Attempt ${er.attempt} · ${esc(er.dur)} · ${esc(er.tok)}</span><span class="dim">${esc(er.note)}</span><span class="mono">${esc(er.cost)}</span></div>`).join('')}
                    </div>
                  ` : ''}
                </div>
              </div>
            </div>
          ` : ''}
        </div>
      </section>
    `;
  }

  function renderTokensModule(t, rich) {
    const tb = rich.tokenBreakdown;
    const pp = rich.pipelinePhases;
    const allSteps = [...pp.pre, ...pp.core, ...pp.post];
    const maxStepTok = Math.max(1, ...allSteps.map(s => s.inputTok + s.cacheReadTok + s.thinkingTok + s.outputTok));
    const sumDenom = Math.max(1, tb.inputFresh + tb.cacheRead + tb.thinking + tb.output);
    const pFresh = Math.round((tb.inputFresh / sumDenom) * 100);
    const pCache = Math.round((tb.cacheRead / sumDenom) * 100);
    const pThink = Math.round((tb.thinking / sumDenom) * 100);
    const pOut = Math.max(1, 100 - pFresh - pCache - pThink);

    return `
      <section class="panel" style="margin-bottom:0">
        <div class="panel-head">
          <div>
            <h2 class="panel-title">Token Usage, Prompt Caching &amp; Cost Waterfall</h2>
            <span class="panel-sub">Vollständige Token-Zusammensetzung nach Kategorie, Pipeline-Schritt und Retry-Attempts</span>
          </div>
          <span class="ver-chip current">G4 @ v2 Budget Tracked</span>
        </div>
        <div class="panel-body" style="display:flex;flex-direction:column;gap:14px">
          <div class="kpi-strip" style="margin-bottom:0">
            <div class="kpi-card"><span class="kpi-label">Latest Run Tokens &amp; Cost</span><div class="kpi-value">${fmtTok(tb.totalTok)}</div><div class="kpi-sub"><strong>$${tb.totalCostUsd.toFixed(2)}</strong> (Cumulative attempts: $${tb.cumulativeAllAttemptsCostUsd.toFixed(2)})</div></div>
            <div class="kpi-card"><span class="kpi-label">Prompt Cache Hit Rate</span><div class="kpi-value" style="color:var(--state-ok)">${tb.cacheHitPct}%</div><div class="kpi-sub">${fmtTok(tb.cacheRead)} cached · saved ~$${tb.cacheSavingsUsd.toFixed(2)}</div></div>
            <div class="kpi-card"><span class="kpi-label">Reasoning / Thinking</span><div class="kpi-value">${fmtTok(tb.thinking)}</div><div class="kpi-sub">${pThink}% of total run tokens · Output ${fmtTok(tb.output)}</div></div>
            <div class="kpi-card"><span class="kpi-label">Economy &amp; $0 Steps</span><div class="kpi-value" style="color:var(--state-ok)">${tb.deterministicSteps}× $0</div><div class="kpi-sub">Deterministic tools + tier routing saved ~$${tb.economySavingsUsd.toFixed(2)}</div></div>
          </div>

          <div class="card" style="padding:12px">
            <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:6px;flex-wrap:wrap;gap:8px">
              <strong style="color:var(--fg-strong);font-size:12.5px">Token Composition Breakdown (R3 Exact Sum = ${fmtTok(tb.totalTok)})</strong>
              <span class="mono dim" style="font-size:11px">Fresh ${fmtTok(tb.inputFresh)} (${pFresh}%) · Cache ${fmtTok(tb.cacheRead)} (${pCache}%) · Think ${fmtTok(tb.thinking)} (${pThink}%) · Out ${fmtTok(tb.output)} (${pOut}%)</span>
            </div>
            <div class="td-tok-bar">
              <div style="width:${pCache}%;background:var(--state-ok)" title="Cache Read: ${fmtTok(tb.cacheRead)}"></div>
              <div style="width:${pFresh}%;background:var(--chart-primary)" title="Fresh Input: ${fmtTok(tb.inputFresh)}"></div>
              <div style="width:${pThink}%;background:var(--state-warn)" title="Thinking / Reasoning: ${fmtTok(tb.thinking)}"></div>
              <div style="width:${pOut}%;background:var(--accent)" title="Output: ${fmtTok(tb.output)}"></div>
            </div>
          </div>

          <div>
            <h3 class="drawer-section-title" style="margin-bottom:6px">Per-Step Token &amp; Cost Waterfall</h3>
            ${allSteps.map(s => {
              const sTok = s.inputTok + s.cacheReadTok + s.thinkingTok + s.outputTok;
              const pct = s.costBasis === 'deterministic' ? 4 : Math.max(5, Math.round((sTok / maxStepTok) * 100));
              return `
                <div class="td-wf-row">
                  <div style="min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap"><strong style="color:var(--fg-strong)">${esc(s.name)}</strong><div class="mono dim" style="font-size:10px">${esc(s.model)}</div></div>
                  <div class="td-wf-track"><div class="td-wf-fill ${s.costBasis === 'deterministic' ? 'det' : s.status === 'failed' ? 'fail' : ''}" style="width:${pct}%"></div></div>
                  <div class="mono" style="text-align:right">${s.costBasis === 'deterministic' ? '<span style="color:var(--state-ok)">0 tok · $0.00</span>' : `${fmtTok(sTok)} · <strong>$${s.costUsd.toFixed(2)}</strong>`}</div>
                </div>`;
            }).join('')}
          </div>

          <div>
            <h3 class="drawer-section-title" style="margin-bottom:6px">Attempt-by-Attempt Comparison</h3>
            <table class="data-table">
              <thead><tr><th>Attempt</th><th>Model</th><th>Duration</th><th class="r">Tokens</th><th class="r">Cache Hit</th><th class="r">Cost</th><th>Outcome</th></tr></thead>
              <tbody>
                ${tb.attempts.map(a => `
                  <tr>
                    <td class="mono"><strong>#${a.n}</strong></td>
                    <td class="mono">${esc(a.model)}</td>
                    <td class="mono dim">${esc(a.dur)}</td>
                    <td class="r mono">${fmtTok(a.tok)}</td>
                    <td class="r mono">${a.cacheHitPct}%</td>
                    <td class="r mono"><strong>$${a.costUsd.toFixed(2)}</strong></td>
                    <td><span class="badge ${a.outcome.includes('Failed') ? 'danger' : a.outcome.includes('Running') ? 'info' : 'warn'}">${esc(a.outcome)}</span></td>
                  </tr>
                `).join('')}
              </tbody>
            </table>
          </div>
        </div>
      </section>
    `;
  }

  function renderTaskDetailPro(D, state, thinkingBars, ICONS) {
    const allTasks = D.tasks;
    const t = allTasks.find(x => x.key === state.taskDetailKey) || allTasks[0];
    if (t && t.cardType === 'concept' && window.STUDIO_CONCEPT_WORKBENCH) {
      return window.STUDIO_CONCEPT_WORKBENCH.render(t, D, state);
    }
    const rich = buildRichRecord(t, D);
    const tel = rich.tel;
    const tb = rich.tokenBreakdown;
    const pp = rich.pipelinePhases;
    const allSteps = [...pp.pre, ...pp.core, ...pp.post];
    const passedSteps = allSteps.filter(s => s.status === 'passed').length;

    const laneTasks = allTasks.filter(x => x.lane === t.lane);
    const laneIdx = Math.max(0, laneTasks.findIndex(x => x.key === t.key));
    const prevTask = laneIdx > 0 ? laneTasks[laneIdx - 1] : null;
    const nextTask = laneIdx < laneTasks.length - 1 ? laneTasks[laneIdx + 1] : null;

    if (state.taskDetailTab === 'review') { tdState.promptTab = 'evidence'; tdState.clarityTab = 'understand'; }
    else if (state.taskDetailTab === 'runs') { tdState.protocolTab = 'pipeline'; tdState.clarityTab = 'pipeline'; }
    else if (state.taskDetailTab === 'changes') { tdState.gitTab = 'commits'; tdState.clarityTab = 'code'; }
    else if (state.taskDetailTab === 'tokens') { tdState.clarityTab = 'tokens'; }

    const pinsSynced = !!state.syncedTaskPins[t.key];
    const rawPins = D.taskVersionPins[t.key] || ['AGT-W3473 @ v4', 'G4 @ v2', 'prompt-brief-check @ v7'];
    const pins = pinsSynced ? rawPins.map(p => p.replace(/\s*\(stale → (v\d+)\)/, ' → $1 (synced)')) : rawPins;
    const staleCount = pinsSynced ? 0 : rawPins.filter(p => p.includes('stale')).length;

    const effModel = tdState.modelOverride[t.key] || t.model;
    const effLevel = tdState.levelOverride[t.key] || t.level;
    const effLane = tdState.laneOverride[t.key] || t.laneLabel;
    const isLiveRun = tdState.runningOverride[t.key] ?? !!tel.running;
    const localVerdict = state.taskVerdicts[t.key] || null;
    const followups = state.taskFollowups[t.key] || [];
    const promptText = tdState.promptDrafts[t.key] ?? rich.promptMd;
    const chosenOpt = tdState.selectedDecisionOpt[t.key] || null;
    const providerGlyph = t.cli === 'claude' ? ICONS.claude : ICONS.openai;

    const totalAdds = (rich.changedFiles || []).reduce((a, f) => a + f.adds, 0);
    const totalDels = (rich.changedFiles || []).reduce((a, f) => a + f.dels, 0);
    const reviewedCount = (rich.changedFiles || []).filter(f => tdState.reviewedFiles[`${t.key}:${f.path}`]).length;

    function renderMd(md) {
      const lines = String(md || '').split('\n');
      let out = '', inList = false;
      const inline = s => esc(s).replace(/`([^`]+)`/g, '<code class="td-code">$1</code>').replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>').replace(/\*([^*]+)\*/g, '<em>$1</em>');
      lines.forEach(line => {
        const tr = line.trim();
        if (!tr) { if (inList) { out += '</ul>'; inList = false; } return; }
        if (tr.startsWith('## ')) {
          if (inList) { out += '</ul>'; inList = false; }
          out += `<h3 class="td-md-h">${inline(tr.slice(3))}</h3>`;
        } else if (tr.startsWith('- [x] ') || tr.startsWith('- [ ] ')) {
          if (!inList) { out += '<ul class="td-md-list">'; inList = true; }
          const done = tr.startsWith('- [x] ');
          out += `<li class="td-chk ${done ? 'done' : ''}"><span>${done ? '☑' : '☐'}</span><span>${inline(tr.slice(6))}</span></li>`;
        } else if (tr.startsWith('- ') || /^\d+\.\s/.test(tr)) {
          if (!inList) { out += '<ul class="td-md-list">'; inList = true; }
          out += `<li>${inline(tr.replace(/^(-\s|\d+\.\s)/, ''))}</li>`;
        } else {
          if (inList) { out += '</ul>'; inList = false; }
          out += `<p class="td-md-p">${inline(tr)}</p>`;
        }
      });
      if (inList) out += '</ul>';
      return out;
    }

    const visPrompt = tdState.maximized ? tdState.maximized === 'prompt' : tdState.panes.prompt;
    const visProto = tdState.maximized ? tdState.maximized === 'protocol' : tdState.panes.protocol;
    const visGit = tdState.maximized ? tdState.maximized === 'git' : tdState.panes.git;
    const visCount = [visPrompt, visProto, visGit].filter(Boolean).length;

    return `
      <!-- 1. Compact Header + Lane Pager -->
      <header class="td-header">
        <div class="td-header-top">
          <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap">
            <a href="#tasks" class="pill-btn" style="height:26px;font-size:12px;text-decoration:none">← Taskboard</a>
            <div class="seg" aria-label="Lane pager">
              <button type="button" ${prevTask ? `data-td-jump="${prevTask.key}"` : 'disabled'}>‹</button>
              <button type="button" style="cursor:default;pointer-events:none;font-family:var(--font-mono)">${laneIdx + 1}/${laneTasks.length} · ${esc(effLane)}</button>
              <button type="button" ${nextTask ? `data-td-jump="${nextTask.key}"` : 'disabled'}>›</button>
            </div>
            <span class="mono" style="font-size:13px;font-weight:750;color:var(--accent-strong)">${esc(t.key)}</span>
            <span class="proj-tag">${esc(t.project)}</span>
            ${tel.dossier ? `<span class="hc-dossier">Dossier · ${esc(tel.dossier)}</span>` : ''}
            ${tel.grade ? `<span class="hc-grade ${esc(tel.grade)}">Grade ${esc(tel.grade)}</span>` : ''}
            ${tel.delivery ? `<span class="badge warn">${esc(tel.delivery)}</span>` : ''}
            ${localVerdict ? `<span class="badge ok">Operator: ${esc(localVerdict)}</span>` : ''}
          </div>
          <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap">
            <select class="ja-select" id="tdLaneSelect" aria-label="Move lane" style="height:26px;font-size:11.5px">
              ${['Ready', 'In Progress', 'Post Processing', 'Escalated', 'Human Review', 'Archived'].map(l => `<option value="${l}" ${effLane === l ? 'selected' : ''}>Lane: ${l}</option>`).join('')}
            </select>
            ${staleCount > 0 ? `<button class="pill-btn primary" type="button" data-sync-task-pins="${esc(t.key)}" style="height:26px;font-size:11.5px">Sync ${staleCount} stale pin(s)</button>` : ''}
            <button class="pill-btn primary" type="button" data-td-verdict="${esc(t.key)}" data-verdict-val="Accepted" style="height:26px;font-size:11.5px">Accept</button>
            <button class="pill-btn" type="button" data-td-toggle-run="${esc(t.key)}" style="height:26px;font-size:11.5px">${isLiveRun ? '■ Stop run' : '▶ Run'}</button>
          </div>
        </div>
        <div class="td-title-row">
          <h1 class="td-title">${esc(t.title)}</h1>
          <div class="td-telemetry-strip">
            <span class="sym">${providerGlyph}<span>${esc(effModel)}</span>${thinkingBars(effLevel)}</span>
            <span class="td-meta-chip"><strong>Attempt ${t.attempt}</strong> · Round ${rich.reviewRound.delivered}/${rich.reviewRound.maximum}</span>
            <span class="td-meta-chip mono">${fmtTok(tb.totalTok)} tok (${tb.cacheHitPct}% cache) · <strong>$${tb.totalCostUsd.toFixed(2)}</strong></span>
            <span class="td-meta-chip">${isLiveRun ? '<span class="dot ok"></span> ' : ''}${esc(rich.elapsed)}</span>
          </div>
        </div>
      </header>

      <!-- 2. Acute Banners -->
      ${rich.parkedReason ? `
        <section class="td-alert danger" role="status">
          <div><strong>Why this card is parked / escalated:</strong> ${esc(rich.parkedReason)}</div>
          <div style="display:flex;gap:6px;flex-shrink:0">
            <button class="pill-btn" type="button" data-td-open-log="1" style="height:25px;font-size:11.5px">Inspect CLI Log</button>
            <button class="pill-btn primary" type="button" data-td-verdict="${esc(t.key)}" data-verdict-val="Retry queued" style="height:25px;font-size:11.5px">Retry verification</button>
          </div>
        </section>
      ` : ''}

      ${rich.decisionCard ? `
        <section class="td-decision-box">
          <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;margin-bottom:6px;flex-wrap:wrap">
            <div><span class="badge warn">${esc(rich.decisionCard.id)} · Blocking Decision</span><strong style="margin-left:6px;color:var(--fg-strong);font-size:13px">${esc(rich.decisionCard.question)}</strong></div>
            ${chosenOpt ? `<span class="badge ok">Decision recorded ✓</span>` : ''}
          </div>
          <div class="td-decision-opts">
            ${rich.decisionCard.options.map(o => `
              <button type="button" class="td-dec-opt ${chosenOpt === o.id ? 'selected' : ''}" data-td-dec-opt="${esc(t.key)}:${esc(o.id)}">
                <div style="font-weight:600;color:var(--fg-strong)">${chosenOpt === o.id ? '✓ ' : ''}${esc(o.label)}</div>
                <div class="dim" style="font-size:11.5px">${esc(o.impact)}</div>
              </button>
            `).join('')}
          </div>
        </section>
      ` : ''}

      <!-- 3. Layout Switcher + Command Deck -->
      <div class="td-deck-bar">
        <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap">
          <span class="ja-filter-lbl">Layout</span>
          <div class="seg" role="group" aria-label="Task detail layout alternatives">
            <button type="button" class="${tdState.layout === 'clarity' ? 'active' : ''}" data-td-layout="clarity">A · Clarity Flow</button>
            <button type="button" class="${tdState.layout === 'focus2' ? 'active' : ''}" data-td-layout="focus2">B · 2-Column Focus</button>
            <button type="button" class="${tdState.layout === 'split3' ? 'active' : ''}" data-td-layout="split3">C · 3-Pane Split</button>
          </div>
          ${tdState.layout === 'split3' ? `
            <span class="doc-filter-sep" aria-hidden="true"></span>
            <button type="button" class="doc-type-pill ${visPrompt ? 'active' : ''}" data-td-pane="prompt">1 · Brief</button>
            <button type="button" class="doc-type-pill ${visProto ? 'active' : ''}" data-td-pane="protocol">2 · Protocol</button>
            <button type="button" class="doc-type-pill ${visGit ? 'active' : ''}" data-td-pane="git">3 · Git</button>
          ` : ''}
        </div>
        <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap">
          <button type="button" class="pill-btn" data-td-deck-toggle="1" style="height:24px;font-size:11px">${tdState.deckCollapsed ? '▸ Model & Runner' : '▾ Hide deck'}</button>
          <button type="button" class="pill-btn" data-td-open-log="1" style="height:24px;font-size:11px">Full CLI Log</button>
        </div>
      </div>

      ${!tdState.deckCollapsed ? `
        <section class="td-command-deck">
          <div class="ja-filter-group"><span class="ja-filter-lbl">Model</span>
            <select class="ja-select" id="tdModelSelect" style="height:26px">
              ${['gpt-6.2-sol', 'gpt-6.2-mini', 'claude-4.5-sonnet', 'opus-4.6'].map(m => `<option value="${m}" ${effModel === m ? 'selected' : ''}>${m}</option>`).join('')}
            </select>
          </div>
          <div class="ja-filter-group"><span class="ja-filter-lbl">Thinking</span>
            <div class="seg">${['low', 'medium', 'high'].map(lv => `<button type="button" class="${effLevel === lv ? 'active' : ''}" data-td-level="${esc(t.key)}:${lv}">${lv}</button>`).join('')}</div>
          </div>
          <div class="ja-filter-group"><span class="ja-filter-lbl">Worktree</span><code class="td-code">${esc(rich.worktree)}</code></div>
          <div class="ja-filter-group"><span class="ja-filter-lbl">Runner</span><span class="mono dim" style="font-size:11.5px">${esc(rich.runner)}</span></div>
        </section>
      ` : ''}

      ${tdState.layout === 'clarity' ? `
        <!-- LAYOUT A: CLARITY FLOW WITH FULL SOFTWARE COMPREHENSION, CODE, PIPELINE & TOKENS -->
        <section class="td-clarity-summary">
          <button type="button" class="td-cs-tile clickable ${tdState.clarityTab === 'understand' ? 'active' : ''}" data-td-ctab="understand" style="text-align:left">
            <span class="ja-filter-lbl">1 · Softwareverstehen</span>
            <div style="font-weight:650;color:var(--fg-strong);font-size:13px">${esc(rich.comprehension.symbols.length)} Symbole · ${esc(rich.comprehension.archNodes.length)} Module</div>
            <div class="dim" style="font-size:11px">Risk: ${esc(rich.comprehension.riskLevel)} · System Map &amp; Story</div>
          </button>
          <button type="button" class="td-cs-tile clickable ${tdState.clarityTab === 'pipeline' ? 'active' : ''}" data-td-ctab="pipeline" style="text-align:left">
            <span class="ja-filter-lbl">2 · Pipeline (Pre · Core · Post)</span>
            <div style="display:flex;align-items:center;gap:4px;margin:2px 0">
              ${allSteps.map((s, idx) => `<span class="td-pipe-pill ${statusDotCls(s.status)}" style="width:19px;height:19px;font-size:10px" title="${esc(s.name)}">${idx + 1}</span>`).join('')}
            </div>
            <div class="mono dim" style="font-size:11px">${passedSteps}/${allSteps.length} passed · ${esc(rich.elapsed)}</div>
          </button>
          <button type="button" class="td-cs-tile clickable ${tdState.clarityTab === 'code' ? 'active' : ''}" data-td-ctab="code" style="text-align:left">
            <span class="ja-filter-lbl">3 · Geänderter Quelltext</span>
            <div style="font-weight:650;color:var(--fg-strong);font-size:13px">${(rich.changedFiles || []).length} Dateien · <span style="color:var(--state-ok)">+${totalAdds}</span> <span style="color:var(--state-danger)">-${totalDels}</span></div>
            <div class="mono dim" style="font-size:11px">${reviewedCount}/${(rich.changedFiles || []).length} reviewed · ${esc(rich.branch.slice(0, 26))}</div>
          </button>
          <button type="button" class="td-cs-tile clickable ${tdState.clarityTab === 'tokens' ? 'active' : ''}" data-td-ctab="tokens" style="text-align:left">
            <span class="ja-filter-lbl">4 · Token Usage &amp; Cost</span>
            <div style="font-weight:650;color:var(--fg-strong);font-size:13px">$${tb.totalCostUsd.toFixed(2)} · ${fmtTok(tb.totalTok)} tok</div>
            <div class="mono dim" style="font-size:11px">${tb.cacheHitPct}% cache hit · saved $${tb.cacheSavingsUsd.toFixed(2)}</div>
          </button>
        </section>

        <div class="td-clarity-tabs">
          <div class="seg" role="tablist" aria-label="Clarity modules">
            <button type="button" class="${tdState.clarityTab === 'understand' ? 'active' : ''}" data-td-ctab="understand">✦ Understand &amp; Story</button>
            <button type="button" class="${tdState.clarityTab === 'code' ? 'active' : ''}" data-td-ctab="code">⟨/⟩ Changed Code (${(rich.changedFiles || []).length})</button>
            <button type="button" class="${tdState.clarityTab === 'pipeline' ? 'active' : ''}" data-td-ctab="pipeline">⚙ Pipeline (${allSteps.length})</button>
            <button type="button" class="${tdState.clarityTab === 'tokens' ? 'active' : ''}" data-td-ctab="tokens">◈ Token Usage ($${tb.totalCostUsd.toFixed(2)})</button>
            <button type="button" class="${tdState.clarityTab === 'all' ? 'active' : ''}" data-td-ctab="all">▤ All-in-One</button>
          </div>
          <button type="button" class="pill-btn" data-chat-launch="code:${esc(t.key)}" style="height:26px;font-size:11.5px">✦ Explain ${esc(t.key)} in Agent Chat</button>
        </div>

        <div class="td-clarity-grid" ${tdState.clarityTab === 'code' ? 'style="grid-template-columns:1fr"' : ''}>
          <div style="display:flex;flex-direction:column;gap:12px;min-width:0">
            ${tdState.clarityTab === 'understand' || tdState.clarityTab === 'all' ? renderUnderstandModule(t, rich, renderMd, promptText, staleCount, pins) : ''}
            ${tdState.clarityTab === 'code' || tdState.clarityTab === 'all' ? renderCodeModule(t, rich) : ''}
            ${tdState.clarityTab === 'pipeline' || tdState.clarityTab === 'all' ? renderPipelineModule(t, rich) : ''}
            ${tdState.clarityTab === 'tokens' || tdState.clarityTab === 'all' ? renderTokensModule(t, rich) : ''}
          </div>

          <aside style="display:flex;flex-direction:column;gap:12px;min-width:0;${tdState.clarityTab === 'code' ? 'display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:12px' : ''}">
            <section class="panel" style="margin-bottom:0">
              <div class="panel-head">
                <div><h2 class="panel-title">Live Protocol &amp; Steer</h2><span class="panel-sub">${rich.protocol.length + followups.length} entries</span></div>
                <button type="button" class="pill-btn" data-td-open-log="1" style="height:23px;font-size:11px">CLI Log</button>
              </div>
              <div class="panel-body">
                <div class="td-chat-stream" style="max-height:260px;overflow-y:auto">
                  ${rich.protocol.map(m => `<div class="td-msg ${m.role}"><div class="td-msg-head"><strong>${esc(m.actor)}</strong><span class="mono dim">${esc(m.time)}</span></div><div class="td-msg-text">${esc(m.text)}</div></div>`).join('')}
                  ${followups.map(f => `<div class="td-msg operator"><div class="td-msg-head"><strong>Owner (Follow-up queued)</strong><span class="mono dim">Just now</span></div><div class="td-msg-text">${esc(f)}</div></div>`).join('')}
                </div>
                <form id="tdFollowupForm" data-td-fup="${esc(t.key)}" class="td-steer-form">
                  <input class="doc-search-input" id="tdFollowupInput" style="padding-left:10px;height:30px" placeholder="Steer agent or queue follow-up…">
                  <button class="pill-btn primary" type="submit" style="height:30px;font-size:12px">Send</button>
                </form>
              </div>
            </section>

            <section class="panel" style="margin-bottom:0">
              <div class="panel-head"><div><h2 class="panel-title">Version Pins &amp; Dependencies</h2><span class="panel-sub">${pins.length} pins · ${tel.depsTotal || 0} deps</span></div>${staleCount > 0 ? `<button class="pill-btn primary" type="button" data-sync-task-pins="${esc(t.key)}" style="height:22px;font-size:10.5px">Sync ${staleCount}</button>` : ''}</div>
              <div class="panel-body" style="display:flex;flex-direction:column;gap:8px">
                <div style="display:flex;flex-wrap:wrap;gap:5px">
                  ${pins.map(p => /^[A-Z]+-W\d+/.test(p) ? `<a href="#documents/${esc(p.split(' ')[0])}" class="ver-chip ${p.includes('stale') ? 'stale' : 'current'}" style="text-decoration:none">${esc(p)} →</a>` : `<span class="ver-chip ${p.includes('stale') ? 'stale' : 'current'}">${esc(p)}</span>`).join('')}
                </div>
                ${tel.depsList && tel.depsList.length ? `<div style="display:flex;flex-direction:column;gap:4px">${tel.depsList.map(d => `<div class="doc-reader-row" style="padding:5px 7px"><span class="mono" style="font-size:11px">${esc(d)}</span><a href="#tasks/${esc(d.split(' ')[0])}" class="doc-detail-link">Open →</a></div>`).join('')}</div>` : '<span class="dim" style="font-size:11.5px">No blocking dependencies.</span>'}
              </div>
            </section>
          </aside>
        </div>
      ` : tdState.layout === 'focus2' ? `
        <div class="td-panes" style="grid-template-columns:minmax(0,1.15fr) minmax(0,0.95fr)">
          <section class="td-pane">
            <div class="td-pane-head">
              <div class="td-pane-tabs">
                <button type="button" class="${tdState.promptTab === 'brief' ? 'active' : ''}" data-td-ptab="brief">Prompt.md</button>
                <button type="button" class="${tdState.promptTab === 'evidence' ? 'active' : ''}" data-td-ptab="evidence">Review (${rich.evidence.length})</button>
                <button type="button" class="${tdState.promptTab === 'commits' ? 'active' : ''}" data-td-ptab="commits">Changed Code (${(rich.changedFiles || []).length})</button>
                <button type="button" class="${tdState.promptTab === 'gates' ? 'active' : ''}" data-td-ptab="gates">Gates</button>
              </div>
            </div>
            <div class="td-pane-body">
              ${tdState.promptTab === 'brief' ? `<div class="td-md-view">${renderMd(promptText)}</div>`
                : tdState.promptTab === 'evidence' ? rich.evidence.map(ev => `<div class="td-ev-card" style="margin-bottom:8px"><span class="badge ${ev.severity === 'fail' ? 'danger' : ev.severity === 'ok' ? 'ok' : 'warn'}">${esc(ev.verdict)}</span> <strong style="color:var(--fg-strong)">${esc(ev.title)}</strong><div class="mono dim" style="font-size:11px">${esc(ev.file)}</div><div style="font-size:12px">${esc(ev.detail)}</div></div>`).join('')
                : tdState.promptTab === 'commits' ? renderCodeModule(t, rich)
                : rich.gates.map(g => `<div class="doc-reader-row" style="margin-bottom:6px"><span><span class="dot ${g.status === 'ok' ? 'ok' : g.status === 'fail' ? 'danger' : g.status === 'warn' ? 'warn' : 'neutral'}" style="margin-right:6px"></span><strong>${esc(g.label)}</strong></span><span class="mono dim">${esc(g.note)}</span></div>`).join('')}
            </div>
          </section>
          <section class="td-pane">
            <div class="td-pane-head">
              <div class="td-pane-tabs">
                <button type="button" class="${tdState.protocolTab === 'conversation' ? 'active' : ''}" data-td-rtab="conversation">Protocol &amp; Steer</button>
                <button type="button" class="${tdState.protocolTab === 'pipeline' ? 'active' : ''}" data-td-rtab="pipeline">Pipeline (${allSteps.length})</button>
                <button type="button" class="${tdState.protocolTab === 'log' ? 'active' : ''}" data-td-rtab="log">CLI Log</button>
                <button type="button" class="${tdState.protocolTab === 'cost' ? 'active' : ''}" data-td-rtab="cost">Tokens ($${tb.totalCostUsd.toFixed(2)})</button>
              </div>
            </div>
            <div class="td-pane-body">
              ${tdState.protocolTab === 'conversation' ? `
                <div class="td-chat-stream">${rich.protocol.map(m => `<div class="td-msg ${m.role}"><div class="td-msg-head"><strong>${esc(m.actor)}</strong><span class="mono dim">${esc(m.time)}</span></div><div class="td-msg-text">${esc(m.text)}</div></div>`).join('')}${followups.map(f => `<div class="td-msg operator"><div class="td-msg-head"><strong>Owner (Follow-up)</strong><span class="mono dim">Just now</span></div><div class="td-msg-text">${esc(f)}</div></div>`).join('')}</div>
                <form id="tdFollowupForm" data-td-fup="${esc(t.key)}" class="td-steer-form"><input class="doc-search-input" id="tdFollowupInput" style="padding-left:10px;height:30px" placeholder="Steer agent or queue follow-up…"><button class="pill-btn primary" type="submit" style="height:30px;font-size:12px">Send</button></form>
              ` : tdState.protocolTab === 'pipeline' ? renderPipelineModule(t, rich)
                : tdState.protocolTab === 'log' ? `<pre class="td-cli-pre">${rich.cliLog.map(l => esc(l)).join('\n')}</pre>`
                : renderTokensModule(t, rich)}
            </div>
          </section>
        </div>
      ` : `
        <div class="td-panes" style="grid-template-columns:repeat(${Math.max(1, visCount)}, minmax(0, 1fr))">
          ${visPrompt ? `<section class="td-pane"><div class="td-pane-head"><div class="td-pane-tabs"><button type="button" class="active">Prompt &amp; Comprehension</button></div></div><div class="td-pane-body">${renderUnderstandModule(t, rich, renderMd, promptText, staleCount, pins)}</div></section>` : ''}
          ${visProto ? `<section class="td-pane"><div class="td-pane-head"><div class="td-pane-tabs"><button type="button" class="active">Pipeline &amp; Tokens</button></div></div><div class="td-pane-body">${renderPipelineModule(t, rich)}<div style="height:10px"></div>${renderTokensModule(t, rich)}</div></section>` : ''}
          ${visGit ? `<section class="td-pane"><div class="td-pane-head"><div class="td-pane-tabs"><button type="button" class="active">Changed Code</button></div></div><div class="td-pane-body">${renderCodeModule(t, rich)}</div></section>` : ''}
        </div>
      `}

      ${tdState.showLogModal ? `
        <div class="td-modal-backdrop" data-td-close-log="1">
          <div class="td-modal" onclick="event.stopPropagation()">
            <div class="panel-head">
              <div><h2 class="panel-title">Full CLI &amp; Runner Log · ${esc(t.key)}</h2><span class="panel-sub">${esc(rich.runner)} · ${esc(rich.worktree)}</span></div>
              <button type="button" class="pill-btn" data-td-close-log="1">Close</button>
            </div>
            <div class="panel-body"><pre class="td-cli-pre" style="max-height:60vh">${rich.cliLog.map(l => esc(l)).join('\n')}</pre></div>
          </div>
        </div>
      ` : ''}
    `;
  }

  function bindTaskDetailPro(viewRoot, state, render) {
    const D = window.__STUDIO_DATA_REF;
    const t = D && D.tasks ? D.tasks.find(x => x.key === state.taskDetailKey) : null;
    if (t && t.cardType === 'concept' && window.STUDIO_CONCEPT_WORKBENCH) {
      window.STUDIO_CONCEPT_WORKBENCH.bind(viewRoot, t, D, render);
    }
    viewRoot.querySelectorAll('[data-td-jump]').forEach(b => b.addEventListener('click', () => { location.hash = `#tasks/${b.dataset.tdJump}`; }));
    viewRoot.querySelectorAll('[data-td-layout]').forEach(b => b.addEventListener('click', () => { tdState.layout = b.dataset.tdLayout; render(); }));
    viewRoot.querySelectorAll('[data-td-ctab]').forEach(b => b.addEventListener('click', () => { tdState.clarityTab = b.dataset.tdCtab; state.taskDetailTab = 'brief'; render(); }));
    viewRoot.querySelectorAll('[data-td-pane]').forEach(b => b.addEventListener('click', () => {
      const k = b.dataset.tdPane;
      tdState.maximized = null;
      tdState.panes[k] = !tdState.panes[k];
      if (!tdState.panes.prompt && !tdState.panes.protocol && !tdState.panes.git) tdState.panes[k] = true;
      render();
    }));
    viewRoot.querySelectorAll('[data-td-deck-toggle]').forEach(b => b.addEventListener('click', () => { tdState.deckCollapsed = !tdState.deckCollapsed; render(); }));
    viewRoot.querySelectorAll('[data-td-ptab]').forEach(b => b.addEventListener('click', () => { tdState.promptTab = b.dataset.tdPtab; state.taskDetailTab = 'brief'; render(); }));
    viewRoot.querySelectorAll('[data-td-rtab]').forEach(b => b.addEventListener('click', () => { tdState.protocolTab = b.dataset.tdRtab; state.taskDetailTab = 'brief'; render(); }));
    viewRoot.querySelectorAll('[data-td-edit-prompt]').forEach(b => b.addEventListener('click', () => { tdState.editingPrompt = !tdState.editingPrompt; render(); }));
    viewRoot.querySelectorAll('[data-td-save-prompt]').forEach(b => b.addEventListener('click', () => {
      const ta = document.getElementById('tdPromptTextarea');
      if (ta) tdState.promptDrafts[b.dataset.tdSavePrompt] = ta.value;
      tdState.editingPrompt = false;
      render();
    }));
    viewRoot.querySelectorAll('[data-td-arch]').forEach(g => g.addEventListener('click', () => {
      const idx = g.dataset.tdArch.indexOf(':');
      const k = g.dataset.tdArch.slice(0, idx), nid = g.dataset.tdArch.slice(idx + 1);
      tdState.selectedArchNodeId[k] = nid;
      render();
    }));
    viewRoot.querySelectorAll('[data-td-jump-file]').forEach(b => b.addEventListener('click', () => {
      const idx = b.dataset.tdJumpFile.indexOf(':');
      const k = b.dataset.tdJumpFile.slice(0, idx), fp = b.dataset.tdJumpFile.slice(idx + 1);
      tdState.selectedFilePath[k] = fp;
      tdState.clarityTab = 'code';
      render();
    }));
    viewRoot.querySelectorAll('[data-td-sel-file]').forEach(b => b.addEventListener('click', () => {
      const idx = b.dataset.tdSelFile.indexOf(':');
      const k = b.dataset.tdSelFile.slice(0, idx), fp = b.dataset.tdSelFile.slice(idx + 1);
      tdState.selectedFilePath[k] = fp;
      render();
    }));
    viewRoot.querySelectorAll('[data-td-codemode]').forEach(b => b.addEventListener('click', () => { tdState.codeViewMode = b.dataset.tdCodemode; render(); }));
    viewRoot.querySelectorAll('[data-td-mark-rev]').forEach(b => b.addEventListener('click', () => {
      tdState.reviewedFiles[b.dataset.tdMarkRev] = !tdState.reviewedFiles[b.dataset.tdMarkRev];
      render();
    }));
    const cfSel = document.getElementById('tdCommitFilterSel');
    if (cfSel) cfSel.addEventListener('change', e => { tdState.selectedCommitFilter[state.taskDetailKey] = e.target.value; render(); });
    const fnForm = document.getElementById('tdFileNoteForm');
    if (fnForm) fnForm.addEventListener('submit', e => {
      e.preventDefault();
      const inp = document.getElementById('tdFileNoteInput');
      const txt = inp?.value.trim();
      if (!txt) return;
      const key = fnForm.dataset.tdFileNote;
      tdState.fileNotes[key] = [...(tdState.fileNotes[key] || []), txt];
      render();
    });
    viewRoot.querySelectorAll('[data-td-sel-step]').forEach(b => b.addEventListener('click', () => {
      const idx = b.dataset.tdSelStep.indexOf(':');
      const k = b.dataset.tdSelStep.slice(0, idx), sid = b.dataset.tdSelStep.slice(idx + 1);
      tdState.selectedPipeStepId[k] = sid;
      render();
    }));
    viewRoot.querySelectorAll('[data-td-rerun]').forEach(b => b.addEventListener('click', () => {
      tdState.rerunSteps[b.dataset.tdRerun] = 'Re-run queued ✓';
      render();
    }));
    viewRoot.querySelectorAll('[data-td-dec-opt]').forEach(b => b.addEventListener('click', () => {
      const [k, oid] = b.dataset.tdDecOpt.split(':');
      tdState.selectedDecisionOpt[k] = oid;
      render();
    }));
    viewRoot.querySelectorAll('[data-td-ack-ev]').forEach(b => b.addEventListener('click', () => {
      tdState.ackEvidence[b.dataset.tdAckEv] = !tdState.ackEvidence[b.dataset.tdAckEv];
      render();
    }));
    viewRoot.querySelectorAll('[data-td-prefill-fup]').forEach(b => b.addEventListener('click', () => {
      tdState.protocolTab = 'conversation';
      tdState.panes.protocol = true;
      render();
      const inp = document.getElementById('tdFollowupInput');
      if (inp) { inp.value = b.dataset.tdPrefillFup; inp.focus(); }
    }));
    viewRoot.querySelectorAll('[data-td-open-log]').forEach(b => b.addEventListener('click', () => { tdState.showLogModal = true; render(); }));
    viewRoot.querySelectorAll('[data-td-close-log]').forEach(b => b.addEventListener('click', () => { tdState.showLogModal = false; render(); }));
    viewRoot.querySelectorAll('[data-td-toggle-run]').forEach(b => b.addEventListener('click', () => {
      const k = b.dataset.tdToggleRun;
      tdState.runningOverride[k] = !tdState.runningOverride[k];
      render();
    }));
    viewRoot.querySelectorAll('[data-td-level]').forEach(b => b.addEventListener('click', () => {
      const [k, lv] = b.dataset.tdLevel.split(':');
      tdState.levelOverride[k] = lv;
      render();
    }));
    const mSel = document.getElementById('tdModelSelect');
    if (mSel) mSel.addEventListener('change', e => { tdState.modelOverride[state.taskDetailKey] = e.target.value; render(); });
    const lSel = document.getElementById('tdLaneSelect');
    if (lSel) lSel.addEventListener('change', e => { tdState.laneOverride[state.taskDetailKey] = e.target.value; render(); });
  }

  window.STUDIO_TASK_DETAIL_PRO = {
    render: renderTaskDetailPro,
    bind: bindTaskDetailPro,
  };
})();
