// ============================================================================
// Agent Studio — Inc 2 Production-Near 3-Pane Task Detail Workbench
// Mirrors production Agent Studio Task Detail (Header + Lane Pager + Live Run
// & Blocker/Decision Banners + Collapsible Command Deck + 3 Toggleable Panes:
// 1) Brief & Evidence  2) Protocol, Runs & Steer  3) Git, Diffs & Delivery)
// enriched with Inc 2 Universal Versioning, Immutable Version Pins & Drift Sync.
// ============================================================================
(function () {
  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  // Deep production-near task records (with full prompt.md, review receipts, diffs,
  // conversation protocol, pipeline step telemetry, CLI logs, environments & cost)
  const RICH_TASKS = {
    'AGT-4966': {
      branch: 'fix/agt-4966-backend-verification-timeout',
      worktree: '/srv/runners/runner-01/wt/agt-4966',
      runner: 'runner-01 · linux-x64 (container-default)',
      environment: 'Integration (hold) · Staging green',
      reviewRound: { delivered: 2, maximum: 3, spentBy: 'Quinn @ v6' },
      costUsd: 4.82,
      elapsed: '14m 52s (timed out at 15m cap)',
      parkedReason: 'Release hold on commit e1aaf37af: full backend verification suite timed out during Postgres fixture teardown on attempt 3.',
      decisionCard: {
        id: 'DEC-AGT-121',
        question: 'How should we unblock the production release gate for commit e1aaf37af?',
        options: [
          { id: 'opt-split', label: 'Split backend fixture teardown into parallel shards (Recommended)', impact: 'Cuts suite from 15.2m → ~4.8m; keeps full coverage' },
          { id: 'opt-cap',   label: 'Raise verification timeout from 15m to 25m temporarily', impact: 'Unblocks release today, but masks fixture leak' },
          { id: 'opt-hold',  label: 'Keep release hold until root-cause lock trace is captured', impact: 'Zero regression risk; delays integration promotion by ~6h' },
        ],
      },
      promptMd: `## Objective
Repair the full backend verification run on commit \`e1aaf37af\` so the production release gate completes deterministically under the 10-minute SLO.

## Context & Pinned Artifacts
- Triggered by release hold on **Production Gate #142** after 2 consecutive runner timeouts at \`900s\`.
- Governed by **Quinn @ v6** (CH-AGT-28) and **G2 @ v2 (Visual & Review Verification Coverage)**.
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
        { id: 'EV-1', severity: 'fail', title: 'Backend verification timed out at 900.0s', file: 'tests/Backend.Verification/TaskTransitionFixture.cs:148', rubric: 'Runtime & Gate SLO', detail: '3 parallel test workers deadlocked waiting on pg_locks during schema drop after attempt 3.', verdict: 'Hold' },
        { id: 'EV-2', severity: 'ok', title: 'Unit suite green (412 / 412 passed in 18.4s)', file: 'tests/Backend.Unit/TransitionRulesTests.cs:1', rubric: 'Core Domain Logic', detail: 'All lane-transition invariants and R9 contract tests passed with 0 warnings.', verdict: 'Passed' },
        { id: 'EV-3', severity: 'warn', title: 'Stale reviewer prompt pin detected (v4 vs v5)', file: 'prompts/prompt-review.md', rubric: 'Ellis (Organisation)', detail: 'Card ran with prompt-review@v4; v5 adds automated fixture-timeout triage rules.', verdict: 'Drift' },
      ],
      screenshots: [
        { label: 'Release Gate #142 — Hold State', meta: 'Light · 1440×900 · Fail receipt', status: 'fail' },
        { label: 'Fixture Lock Flamegraph', meta: 'pg_stat_activity · 14m 52s', status: 'warn' },
      ],
      steps: [
        { n: 1, name: 'Brief check & dependency gate', skill: 'prompt-brief-check @ v7', status: 'ok', host: 'orchestrator', dur: '3s', tok: '12k', cost: '$0.04' },
        { n: 2, name: 'Prompt enrichment & version pins', skill: 'context-binder @ v3', status: 'ok', host: 'runner-01', dur: '9s', tok: '31k', cost: '$0.11' },
        { n: 3, name: 'Agent execution (Attempt 3)', skill: 'gpt-6.2-sol (high)', status: 'ok', host: 'runner-01', dur: '5m 14s', tok: '612k', cost: '$3.58' },
        { n: 4, name: 'Remote verification & test gate', skill: 'review-executor-01', status: 'fail', host: 'exec-eu-02', dur: '15m 00s', tok: '185k', cost: '$1.09' },
        { n: 5, name: 'Integration & release promotion', skill: 'merge-gate @ v2', status: 'pending', host: 'pending', dur: '—', tok: '—', cost: '—' },
      ],
      protocol: [
        { role: 'system', actor: 'Orchestrator', time: '09:14 UTC', text: 'Dispatched Attempt 3 on runner-01 (container-default worktree). Pinned: Quinn @ v6, G2 @ v2, prompt-review @ v4.' },
        { role: 'agent', actor: 'gpt-6.2-sol (high)', time: '09:19 UTC', text: 'Identified missing `NpgsqlConnection.ClearPool()` in `TaskTransitionFixture.DisposeAsync()`. Added explicit connection pool teardown and deterministic schema drop timeout (10s). Committed `e1aaf37` and pushed to isolated verification runner.' },
        { role: 'reviewer', actor: 'Quinn @ v6', time: '09:34 UTC', text: 'Unit tests passed (412/412), but full backend integration suite still hit the 900s wall-clock cap on shard 2 (`OrchestrationReplayTests`). Applying Release Hold until shard parallelism or root-cause lock fix lands.' },
        { role: 'steward', actor: 'Ellis @ v1', time: '09:36 UTC', text: 'Flagged 1 stale prompt pin (`prompt-review @ v4 → v5`) and linked this hold to Decision `DEC-AGT-121` for Owner triage.' },
      ],
      commits: [
        {
          sha: 'e1aaf37', msg: 'fix(tests): clear Npgsql pool before schema drop in TaskTransitionFixture', author: 'codex-agent', time: '42m ago', files: 3, adds: 68, dels: 19,
          diff: [
            { f: 'tests/Backend.Verification/TaskTransitionFixture.cs', hunks: [
              '@@ -141,9 +141,16 @@ public async ValueTask DisposeAsync()',
              '   await using var cmd = _adminConn.CreateCommand();',
              '−  cmd.CommandText = $"DROP SCHEMA IF EXISTS {_schema} CASCADE;";',
              '+  NpgsqlConnection.ClearPool(_tenantConn);',
              '+  cmd.CommandTimeout = 10;',
              '+  cmd.CommandText = $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid(); DROP SCHEMA IF EXISTS {_schema} CASCADE;";',
              '   await cmd.ExecuteNonQueryAsync();',
            ]},
            { f: 'tests/Backend.Verification/VerificationRunner.props', hunks: [
              '@@ -12,4 +12,6 @@',
              '   <TestTimeoutSeconds>900</TestTimeoutSeconds>',
              '+  <ParallelTestShards>4</ParallelTestShards>',
              '+  <CollectPgLockTraceOnTimeout>true</CollectPgLockTraceOnTimeout>',
            ]},
          ],
        },
        {
          sha: '9c40b21', msg: 'chore(tests): capture pg_stat_activity diagnostics on teardown timeout', author: 'codex-agent', time: '1h 18m ago', files: 2, adds: 44, dels: 4,
          diff: [
            { f: 'tests/Backend.Verification/Diagnostics/LockTraceCollector.cs', hunks: [
              '@@ -1,0 +1,28 @@',
              '+public static class LockTraceCollector {',
              '+  public static async Task DumpActiveLocksAsync(NpgsqlConnection conn, TextWriter log) {',
              '+    // Captures blocking PIDs before runner cancels verification gate',
              '+  }',
              '+}',
            ]},
          ],
        },
      ],
      cliLog: [
        '[09:14:02] runner-01  $ git worktree add /srv/runners/runner-01/wt/agt-4966 fix/agt-4966-backend-verification-timeout',
        '[09:14:06] runner-01  ✓ Pinned artifacts verified (2 current, 1 stale: prompt-review@v4)',
        '[09:15:18] codex      Running dotnet test tests/Backend.Unit --configuration Release',
        '[09:15:36] codex      Passed!  - Failed:     0, Passed:   412, Skipped:     0, Total:   412 - Duration: 18.4 s',
        '[09:19:11] codex      Committed e1aaf37 (+68/-19 across 3 files)',
        '[09:19:22] exec-eu-02 Dispatching remote verification suite (timeout=900s, shards=1)',
        '[09:34:22] exec-eu-02 ERROR: Command exceeded 900s wall-clock limit during OrchestrationReplayTests teardown',
        '[09:34:23] gate       Release hold applied on commit e1aaf37af · Escalated to Owner (DEC-AGT-121)',
      ],
      gates: [
        { label: 'Remote build (Release)', status: 'ok', note: '0 errors · 41s' },
        { label: 'Unit test suite', status: 'ok', note: '412 / 412 green' },
        { label: 'Backend integration suite', status: 'fail', note: 'Timed out at 900s' },
        { label: 'R1–R9 structure & style lint', status: 'ok', note: 'Passed' },
        { label: 'Production release promotion', status: 'warn', note: 'Held pending DEC-AGT-121' },
      ],
    },

    'AGT-4778': {
      branch: 'feat/agt-4778-lineage-related-panel',
      worktree: '/srv/runners/runner-02/wt/agt-4778',
      runner: 'runner-02 · linux-x64 (active · streaming)',
      environment: 'Preview ready · https://preview-4778.studio.local',
      reviewRound: { delivered: 1, maximum: 3, spentBy: 'Avery @ v3' },
      costUsd: 1.64,
      elapsed: '4m 12s (running)',
      parkedReason: null,
      decisionCard: null,
      promptMd: `## Objective
Add a unified **Lineage & Related** side panel across Document, Task Card, Goal, and team member pages so operators can trace every decision back to its exact versioned inputs.

## Linked Decision & Charter
- Implements Decision: **Place lineage beside the work** (keep context in-place instead of forcing page teleports).
- Governed by **Avery @ v3**, **AGT-W3474 @ v5**, **G4 @ v2**, and **prompt-brief-check @ v7**.

## Acceptance Criteria
- [x] Unified lineage contract returning typed directional links (\`Depends on\`, \`Referenced by\`, \`Supersedes\`)
- [x] Immutable version-pin badges (\`vN\`) rendered beside every historical link
- [ ] Playwright visual proof in Light and Dark themes (0 R1–R9 lint violations)
- [ ] Zero horizontal clipping at \`1180px\` and \`1440px\``,
      evidence: [
        { id: 'EV-1', severity: 'ok', title: 'Brief & version pins validated (4/4 current)', file: 'prompts/prompt-brief-check.md', rubric: 'Intake Gate v7', detail: 'All 4 referenced artifacts match latest immutable versions.', verdict: 'Passed' },
        { id: 'EV-2', severity: 'warn', title: 'Playwright dark-mode visual check queued', file: 'frontend/e2e/lineage-panel.spec.ts:24', rubric: 'Visual Proof (G2@v2)', detail: 'Waiting for execution step 3 to finish before remote screenshot capture.', verdict: 'Pending' },
      ],
      screenshots: [
        { label: 'Lineage Panel — Light Draft', meta: '1440×900 · Preview build', status: 'ok' },
        { label: 'Lineage Panel — Dark Draft', meta: '1440×900 · Pending final run', status: 'warn' },
      ],
      steps: [
        { n: 1, name: 'Brief check & dependency gate', skill: 'prompt-brief-check @ v7', status: 'ok', host: 'orchestrator', dur: '2s', tok: '9k', cost: '$0.03' },
        { n: 2, name: 'Prompt enrichment & context pins', skill: 'context-binder @ v3', status: 'ok', host: 'runner-02', dur: '7s', tok: '24k', cost: '$0.09' },
        { n: 3, name: 'Agent execution (Attempt 1 · Live)', skill: 'gpt-6.2-sol (high)', status: 'active', host: 'runner-02', dur: '4m 12s…', tok: '185k', cost: '$1.52' },
        { n: 4, name: 'Remote verification & Playwright', skill: 'review-executor-01', status: 'pending', host: 'queued', dur: '—', tok: '—', cost: '—' },
        { n: 5, name: 'Human review & acceptance', skill: 'Avery @ v3', status: 'pending', host: 'queued', dur: '—', tok: '—', cost: '—' },
      ],
      protocol: [
        { role: 'system', actor: 'Orchestrator', time: '11:02 UTC', text: 'Dispatched Attempt 1 on runner-02. All 4 version pins current (`Avery (Design lead)@v3`, `AGT-W3474@v5`, `G4@v2`, `prompt-brief-check@v7`).' },
        { role: 'agent', actor: 'gpt-6.2-sol (high)', time: '11:05 UTC', text: 'Implemented `<app-lineage-panel>` with bidirectional graph synthesis and version-pin chips. Currently updating unit specs and adding dark-mode Playwright snapshot assertions.' },
      ],
      commits: [
        {
          sha: 'a82f19c', msg: 'feat(ui): add shared lineage and version-pin side panel component', author: 'codex-agent', time: '18m ago', files: 4, adds: 142, dels: 11,
          diff: [
            { f: 'frontend/src/app/shared/lineage-panel/lineage-panel.component.ts', hunks: [
              '@@ -1,0 +1,22 @@',
              '+@Component({ selector: "app-lineage-panel", standalone: true })',
              '+export class LineagePanelComponent {',
              '+  readonly entityKey = input.required<string>();',
              '+  readonly pins = input<VersionPin[]>([]);',
              '+}',
            ]},
          ],
        },
      ],
      cliLog: [
        '[11:02:14] runner-02  $ git worktree add /srv/runners/runner-02/wt/agt-4778 feat/agt-4778-lineage-related-panel',
        '[11:02:17] runner-02  ✓ All 4 pinned versions up to date (0 drift)',
        '[11:04:41] codex      Created lineage-panel.component.ts (+142 lines)',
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

  function buildRichRecord(t, D, state) {
    const tel = (D.taskTelemetry && D.taskTelemetry[t.key]) || {};
    const preset = RICH_TASKS[t.key];
    if (preset) return { ...preset, tel };

    const slug = t.key.toLowerCase();
    const isFail = tel.tests === 'failed' || t.lane === 'escalated';
    const isProven = tel.tests === 'proven';
    const tokNum = parseInt(String(tel.tokens || '180').replace(/[^0-9]/g, ''), 10) || 180;
    const costUsd = Math.round(tokNum * 0.0058 * 100) / 100;

    return {
      tel,
      branch: `${isFail ? 'fix' : 'feat'}/${slug}-${t.title.toLowerCase().replace(/[^a-z0-9]+/g, '-').slice(0, 28)}`,
      worktree: `/srv/runners/runner-01/wt/${slug}`,
      runner: tel.running ? 'runner-02 · linux-x64 (active)' : 'runner-01 · linux-x64 (isolated worktree)',
      environment: tel.delivery || (isProven ? 'Integration · Verified' : 'Worktree sandbox'),
      reviewRound: { delivered: Math.min(3, t.attempt || 1), maximum: 3, spentBy: tel.ownerFull || 'Quinn @ v6' },
      costUsd,
      elapsed: tel.running ? '6m 18s (live)' : '4m 42s',
      parkedReason: t.lane === 'escalated' ? `${t.step}: ${t.evidence}` : null,
      decisionCard: tel.decisionLink ? {
        id: 'DEC-AGT-122',
        question: `${tel.decisionLink} — select preferred execution policy for ${t.key}:`,
        options: [
          { id: 'opt-a', label: 'Apply recommended policy & resume automated pipeline', impact: 'Keeps full audit trail and unblocks downstream cards' },
          { id: 'opt-b', label: 'Keep parked for manual Owner review in next triage window', impact: 'Zero automated mutation; preserves current snapshot' },
        ],
      } : null,
      promptMd: `## Objective
${t.title}

## Context & Operational Scope
${t.summary}

## Current Evidence & Hand-off State
- **Lane**: ${t.laneLabel} (${t.step})
- **Evidence**: ${t.evidence}
- **Model & Effort**: \`${t.model}\` (\`${t.level}\`) · Attempt ${t.attempt}

## Acceptance Criteria
- [x] Brief & dependency contract validated (\`prompt-brief-check @ v7\`)
- [${isProven ? 'x' : ' '}] Remote verification & test receipts attached
- [${isProven ? 'x' : ' '}] Style-guide hard rules R1–R9 verified in Light and Dark themes
- [x] All referenced documents, goals and role charters remain version-pinned`,
      evidence: [
        { id: 'EV-1', severity: isFail ? 'fail' : isProven ? 'ok' : 'warn', title: isFail ? 'Verification requires operator decision' : isProven ? 'Automated verification & visual proof green' : 'Execution & verification in progress', file: 'src/app/features/board/task-card.component.ts:42', rubric: 'prompt-review @ v5', detail: t.evidence, verdict: tel.reviewVerdict || (isProven ? 'Accept' : 'Pending') },
        { id: 'EV-2', severity: 'ok', title: 'R1–R9 structural lint & sum reconciliation passed', file: 'scripts/lint-structure.mjs:88', rubric: 'Style-Guide Hard Rules', detail: 'Zero colored left accent stripes; light and dark token contrast verified.', verdict: 'Passed' },
      ],
      screenshots: [
        { label: `${t.key} — Light Mode Check`, meta: '1440×900 · Playwright', status: isFail ? 'fail' : 'ok' },
        { label: `${t.key} — Dark Mode Check`, meta: '1440×900 · Playwright', status: isProven ? 'ok' : 'warn' },
      ],
      steps: [
        { n: 1, name: 'Brief check & dependency gate', skill: 'prompt-brief-check @ v7', status: 'ok', host: 'orchestrator', dur: '3s', tok: '11k', cost: '$0.04' },
        { n: 2, name: 'Prompt enrichment & version pins', skill: 'context-binder @ v3', status: 'ok', host: 'runner-01', dur: '8s', tok: '26k', cost: '$0.09' },
        { n: 3, name: `Agent execution (Attempt ${t.attempt})`, skill: `${t.model} (${t.level})`, status: tel.running ? 'active' : isFail ? 'fail' : 'ok', host: 'runner-01', dur: '4m 18s', tok: tel.tokens || '160k', cost: `$${(costUsd * 0.75).toFixed(2)}` },
        { n: 4, name: 'Remote verification & review', skill: 'review-executor-01', status: isProven ? 'ok' : isFail ? 'fail' : 'pending', host: 'exec-eu-01', dur: isProven ? '1m 14s' : '—', tok: isProven ? '38k' : '—', cost: isProven ? '$0.22' : '—' },
        { n: 5, name: 'Integration & release gate', skill: 'merge-gate @ v2', status: tel.delivery === 'In release' ? 'ok' : 'pending', host: 'merge-gate', dur: '—', tok: '—', cost: '—' },
      ],
      protocol: [
        { role: 'system', actor: 'Orchestrator', time: '10:08 UTC', text: `Dispatched ${t.key} (${t.project}) Attempt ${t.attempt} on isolated container worktree.` },
        { role: 'agent', actor: `${t.model} (${t.level})`, time: '10:12 UTC', text: `${t.summary} Prepared changes and submitted receipt for automated verification.` },
        { role: 'reviewer', actor: tel.ownerFull || 'Quinn @ v6', time: '10:16 UTC', text: t.evidence },
      ],
      commits: (tel.commits || 0) > 0 ? [
        {
          sha: tel.rev || '7b19e04', msg: `${isFail ? 'fix' : 'feat'}(${t.project.toLowerCase()}): ${t.title.slice(0, 56)}`, author: `${t.cli}-agent`, time: tel.updated || '31m ago', files: 3, adds: 96, dels: 22,
          diff: [
            { f: `src/${t.project.toLowerCase()}/core/handler.ts`, hunks: [
              '@@ -42,6 +42,14 @@ export async function executeSlice(ctx: RunContext) {',
              '   const pinned = await ctx.resolveVersionPins();',
              '+  if (pinned.hasStalePins) {',
              '+    ctx.telemetry.emitDriftWarning(pinned.staleKeys);',
              '+  }',
              '−  return legacyDispatch(ctx);',
              '+  return verifiedDispatch(ctx, pinned);',
              ' }',
            ]},
          ],
        },
      ] : [],
      cliLog: [
        `[10:08:01] runner-01  $ git worktree add /srv/runners/runner-01/wt/${slug}`,
        `[10:08:04] runner-01  ✓ Loaded immutable version pins for ${t.key}`,
        `[10:10:19] ${t.cli.padEnd(10)} Running verification suite for ${t.key}`,
        `[10:12:34] gate       Status: ${t.laneLabel} · ${t.evidence}`,
      ],
      gates: [
        { label: 'Brief & version-pin check', status: 'ok', note: 'Validated' },
        { label: 'Remote build & unit tests', status: isFail ? 'fail' : isProven ? 'ok' : 'warn', note: isFail ? 'Attention needed' : isProven ? 'All green' : 'Pending' },
        { label: 'R1–R9 structure & dark lint', status: isProven ? 'ok' : 'warn', note: isProven ? 'Passed' : 'Queued' },
        { label: 'Integration / Release gate', status: tel.delivery === 'In release' ? 'ok' : 'pending', note: tel.delivery || 'Not yet promoted' },
      ],
    };
  }

  // Persistent local state for Task Detail Layout Alternatives (A: Clarity Flow | B: 2-Col Focus | C: 3-Pane)
  const tdState = {
    layout: 'clarity',         // clarity | focus2 | split3
    panes: { prompt: true, protocol: true, git: true },
    maximized: null,           // null | 'prompt' | 'protocol' | 'git'
    deckCollapsed: true,
    promptTab: 'brief',        // brief | evidence | versions | deps | commits | gates
    protocolTab: 'conversation', // conversation | pipeline | log | cost
    gitTab: 'commits',         // commits | gates
    editingPrompt: false,
    promptDrafts: {},
    selectedCommitIdx: {},
    selectedDecisionOpt: {},
    showLogModal: false,
    ackEvidence: {},
    modelOverride: {},
    levelOverride: {},
    laneOverride: {},
    runningOverride: {},
    commitMsgDraft: {},
  };

  function renderTaskDetailPro(D, state, thinkingBars, ICONS) {
    const allTasks = D.tasks;
    const t = allTasks.find(x => x.key === state.taskDetailKey) || allTasks[0];
    const rich = buildRichRecord(t, D, state);
    const tel = rich.tel;

    // Lane Pager (Prev / Next inside same lane, just like production detail-header!)
    const laneTasks = allTasks.filter(x => x.lane === t.lane);
    const laneIdx = Math.max(0, laneTasks.findIndex(x => x.key === t.key));
    const prevTask = laneIdx > 0 ? laneTasks[laneIdx - 1] : null;
    const nextTask = laneIdx < laneTasks.length - 1 ? laneTasks[laneIdx + 1] : null;

    // Route tab deep-link sync (e.g. #tasks/AGT-4966/review opens Evidence tab!)
    if (state.taskDetailTab === 'review') tdState.promptTab = 'evidence';
    else if (state.taskDetailTab === 'runs') tdState.protocolTab = 'pipeline';
    else if (state.taskDetailTab === 'changes') tdState.gitTab = 'commits';
    else if (state.taskDetailTab === 'relations') tdState.promptTab = 'deps';
    else if (state.taskDetailTab === 'result') tdState.protocolTab = 'conversation';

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
    const selCommitIdx = tdState.selectedCommitIdx[t.key] || 0;
    const selCommit = rich.commits[selCommitIdx] || rich.commits[0] || null;
    const chosenOpt = tdState.selectedDecisionOpt[t.key] || null;

    const providerGlyph = t.cli === 'claude' ? ICONS.claude : ICONS.openai;

    // Lightweight safe markdown-to-HTML renderer for prompt.md
    function renderMd(md) {
      const lines = String(md || '').split('\n');
      let out = '', inList = false;
      const inline = s => esc(s)
        .replace(/`([^`]+)`/g, '<code class="td-code">$1</code>')
        .replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>')
        .replace(/\*([^*]+)\*/g, '<em>$1</em>');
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
      <!-- 1. Compact Production Detail Header + Lane Pager -->
      <header class="td-header">
        <div class="td-header-top">
          <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap">
            <a href="#tasks" class="pill-btn" style="height:26px;font-size:12px;text-decoration:none">← Taskboard</a>
            <div class="seg" aria-label="Lane pager">
              <button type="button" ${prevTask ? `data-td-jump="${prevTask.key}"` : 'disabled'} title="${prevTask ? 'Previous: ' + prevTask.key : 'First in lane'}">‹</button>
              <button type="button" style="cursor:default;pointer-events:none;font-family:var(--font-mono)">${laneIdx + 1}/${laneTasks.length} · ${esc(effLane)}</button>
              <button type="button" ${nextTask ? `data-td-jump="${nextTask.key}"` : 'disabled'} title="${nextTask ? 'Next: ' + nextTask.key : 'Last in lane'}">›</button>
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
              ${['Backlog', 'Preparation', 'Ready', 'In progress', 'Auto review', 'Human review', 'Escalated'].map(l => `<option value="${l}" ${effLane === l ? 'selected' : ''}>Lane: ${l}</option>`).join('')}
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
            <span class="td-meta-chip mono">${esc(tel.tokens || '180k')} tok · <strong>$${rich.costUsd.toFixed(2)}</strong></span>
            <span class="td-meta-chip">${isLiveRun ? '<span class="dot ok"></span> ' : ''}${esc(rich.elapsed)}</span>
            <span class="td-meta-chip">${esc(rich.environment)}</span>
          </div>
        </div>
      </header>

      <!-- 2. Acute Contextual Banners (Parked Blocker / Inline Decision Card / Stale Pins) -->
      ${rich.parkedReason ? `
        <section class="td-alert danger" role="status">
          <div>
            <strong>Why this card is parked / escalated:</strong> ${esc(rich.parkedReason)}
          </div>
          <div style="display:flex;gap:6px;flex-shrink:0">
            <button class="pill-btn" type="button" data-td-open-log="1" style="height:25px;font-size:11.5px">Inspect CLI Log</button>
            <button class="pill-btn primary" type="button" data-td-verdict="${esc(t.key)}" data-verdict-val="Retry queued" style="height:25px;font-size:11.5px">Retry verification</button>
          </div>
        </section>
      ` : ''}

      ${rich.decisionCard ? `
        <section class="td-decision-box">
          <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;margin-bottom:6px;flex-wrap:wrap">
            <div>
              <span class="badge warn">${esc(rich.decisionCard.id)} · Blocking Decision</span>
              <strong style="margin-left:6px;color:var(--fg-strong);font-size:13px">${esc(rich.decisionCard.question)}</strong>
            </div>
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

      <!-- 3. Command deck (one layout: Clarity Flow, chosen in increment 3) -->
      <div class="td-deck-bar">
        <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap">
          ${tdState.layout === 'split3' ? `
            <span class="doc-filter-sep" aria-hidden="true"></span>
            <button type="button" class="doc-type-pill ${visPrompt ? 'active' : ''}" data-td-pane="prompt">1 · Brief</button>
            <button type="button" class="doc-type-pill ${visProto ? 'active' : ''}" data-td-pane="protocol">2 · Protocol</button>
            <button type="button" class="doc-type-pill ${visGit ? 'active' : ''}" data-td-pane="git">3 · Git (${rich.commits.length})</button>
            ${tdState.maximized ? `<button type="button" class="pill-btn" data-td-max="" style="height:24px;font-size:11px">Restore split</button>` : ''}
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
              ${['claude-opus-5-5', 'claude-sonnet-5-5', 'claude-fable-5-2', 'gpt-6.2-sol'].map(m => `<option value="${m}" ${effModel === m ? 'selected' : ''}>${m}</option>`).join('')}
            </select>
          </div>
          <div class="ja-filter-group"><span class="ja-filter-lbl">Thinking</span>
            <div class="seg">
              ${['low', 'medium', 'high'].map(lv => `<button type="button" class="${effLevel === lv ? 'active' : ''}" data-td-level="${esc(t.key)}:${lv}">${lv}</button>`).join('')}
            </div>
          </div>
          <div class="ja-filter-group"><span class="ja-filter-lbl">Worktree</span><code class="td-code">${esc(rich.worktree)}</code></div>
          <div class="ja-filter-group"><span class="ja-filter-lbl">Runner</span><span class="mono dim" style="font-size:11.5px">${esc(rich.runner)}</span></div>
        </section>
      ` : ''}

      ${tdState.layout === 'clarity' ? `
        <!-- LAYOUT A: CLARITY FLOW — Fastest human comprehension, ZERO lost details -->
        <section class="td-clarity-summary">
          <div class="td-cs-tile">
            <span class="ja-filter-lbl">1 · What happens right now</span>
            <div style="font-weight:650;color:var(--fg-strong);font-size:13px">${isLiveRun ? '<span class="live-beacon"></span> Agent actively executing' : esc(t.step || effLane)}</div>
            <div class="dim" style="font-size:11.5px">${esc(t.evidence)}</div>
          </div>
          <div class="td-cs-tile">
            <span class="ja-filter-lbl">2 · Pipeline Progress</span>
            <div style="display:flex;align-items:center;gap:5px;margin:2px 0">
              ${rich.steps.map(s => `<span class="td-pipe-pill ${s.status}" title="${s.n}. ${esc(s.name)} (${esc(s.dur)})">${s.n}</span>`).join('')}
            </div>
            <div class="mono dim" style="font-size:11px">${rich.steps.filter(s => s.status === 'ok').length}/5 passed · ${esc(rich.elapsed)}</div>
          </div>
          <div class="td-cs-tile">
            <span class="ja-filter-lbl">3 · Proof &amp; Code</span>
            <div style="font-weight:650;color:var(--fg-strong);font-size:13px">${rich.commits.length} commit(s) · ${rich.evidence.length} review receipt(s)</div>
            <div class="mono dim" style="font-size:11px">${esc(rich.branch)}</div>
          </div>
          <div class="td-cs-tile">
            <span class="ja-filter-lbl">4 · Governance &amp; Cost</span>
            <div style="font-weight:650;color:var(--fg-strong);font-size:13px">$${rich.costUsd.toFixed(2)} · ${esc(tel.tokens || '180k')} tok</div>
            <div class="mono dim" style="font-size:11px">${pins.length} pins (${staleCount ? staleCount + ' stale' : 'all synced'}) · ${tel.depsTotal || 0} deps</div>
          </div>
        </section>

        <div class="td-clarity-grid">
          <!-- Left Reading Column: Story, Evidence & Diffs (All visible, clean scan) -->
          <div style="display:flex;flex-direction:column;gap:12px;min-width:0">
            <section class="panel" style="margin-bottom:0">
              <div class="panel-head">
                <div><h2 class="panel-title">Brief &amp; Acceptance Criteria (prompt.md)</h2><span class="panel-sub">Owner: ${esc(tel.ownerFull || 'Unassigned')} · ${promptText.length} chars</span></div>
                <button type="button" class="pill-btn" data-td-edit-prompt="1" style="height:24px;font-size:11px">${tdState.editingPrompt ? 'Preview' : 'Edit prompt.md'}</button>
              </div>
              <div class="panel-body">
                ${tdState.editingPrompt ? `
                  <textarea id="tdPromptTextarea" class="td-md-editor" rows="12">${esc(promptText)}</textarea>
                  <div style="display:flex;justify-content:flex-end;gap:6px;margin-top:6px"><button type="button" class="pill-btn primary" data-td-save-prompt="${esc(t.key)}" style="height:26px;font-size:11.5px">Save revision</button></div>
                ` : `<div class="td-md-view">${renderMd(promptText)}</div>`}
              </div>
            </section>

            <section class="panel" style="margin-bottom:0">
              <div class="panel-head">
                <div><h2 class="panel-title">Review Evidence &amp; Visual Proof (${rich.evidence.length})</h2><span class="panel-sub">Rubric: prompt-review @ v5 · Round ${rich.reviewRound.delivered}/${rich.reviewRound.maximum}</span></div>
                ${tel.grade ? `<span class="hc-grade ${esc(tel.grade)}">Grade ${esc(tel.grade)}</span>` : ''}
              </div>
              <div class="panel-body" style="display:flex;flex-direction:column;gap:9px">
                ${rich.evidence.map(ev => {
                  const acked = !!tdState.ackEvidence[`${t.key}:${ev.id}`];
                  return `
                    <div class="td-ev-card">
                      <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;margin-bottom:3px">
                        <span style="display:inline-flex;align-items:center;gap:6px"><span class="badge ${ev.severity === 'fail' ? 'danger' : ev.severity === 'ok' ? 'ok' : 'warn'}">${esc(ev.verdict)}</span><strong style="color:var(--fg-strong);font-size:12.5px">${esc(ev.title)}</strong></span>
                        <span class="mono dim" style="font-size:10.5px">${esc(ev.file)}</span>
                      </div>
                      <p style="margin:0 0 6px;font-size:12px;color:var(--fg)">${esc(ev.detail)}</p>
                      <div style="display:flex;gap:6px">
                        <button type="button" class="pill-btn" data-td-ack-ev="${esc(t.key)}:${esc(ev.id)}" style="height:22px;font-size:11px">${acked ? 'Acknowledged ✓' : 'Acknowledge'}</button>
                        <button type="button" class="pill-btn" data-td-prefill-fup="Address ${esc(ev.title)} (${esc(ev.file)})" style="height:22px;font-size:11px">Create follow-up</button>
                      </div>
                    </div>`;
                }).join('')}
                <div style="display:grid;grid-template-columns:1fr 1fr;gap:8px">
                  ${rich.screenshots.map(sc => `
                    <div class="td-shot-card">
                      <div class="td-shot-thumb ${sc.status}"><span class="badge ${sc.status === 'ok' ? 'ok' : sc.status === 'fail' ? 'danger' : 'warn'}">${sc.status === 'ok' ? '✓ Visual proof' : sc.status === 'fail' ? '✕ Hold capture' : '⏳ Pending'}</span></div>
                      <div style="font-weight:600;font-size:11.5px;color:var(--fg-strong)">${esc(sc.label)}</div>
                      <div class="mono dim" style="font-size:10.5px">${esc(sc.meta)}</div>
                    </div>
                  `).join('')}
                </div>
              </div>
            </section>

            <section class="panel" style="margin-bottom:0">
              <div class="panel-head">
                <div><h2 class="panel-title">Git Commits, Diffs &amp; Delivery Gates (${rich.commits.length})</h2><span class="panel-sub mono">${esc(rich.branch)}</span></div>
              </div>
              <div class="panel-body" style="display:flex;flex-direction:column;gap:10px">
                ${rich.commits.length ? `
                  <div style="display:flex;flex-direction:column;gap:5px">
                    ${rich.commits.map((c, idx) => `
                      <button type="button" class="td-commit-row ${idx === selCommitIdx ? 'active' : ''}" data-td-commit="${esc(t.key)}:${idx}">
                        <div style="display:flex;justify-content:space-between;gap:6px"><span class="mono" style="font-weight:700;color:var(--accent-strong)">${esc(c.sha)} · ${esc(c.msg)}</span><span class="mono" style="font-size:10.5px"><span style="color:var(--state-ok)">+${c.adds}</span> <span style="color:var(--state-danger)">-${c.dels}</span> · ${esc(c.time)}</span></div>
                      </button>
                    `).join('')}
                  </div>
                  ${selCommit ? selCommit.diff.map(fd => `
                    <div class="diff-box" style="font-size:11px">
                      <div style="font-weight:700;margin-bottom:4px;color:var(--fg-strong)">${esc(fd.f)}</div>
                      ${fd.hunks.map(line => `<div class="${line.startsWith('+') ? 'diff-add' : line.startsWith('−') || line.startsWith('-') ? 'diff-del' : 'dim'}">${esc(line)}</div>`).join('')}
                    </div>
                  `).join('') : ''}
                ` : '<span class="dim" style="font-size:12px">No commits landed on branch yet.</span>'}
                <div style="display:grid;grid-template-columns:repeat(auto-fit, minmax(210px, 1fr));gap:6px">
                  ${rich.gates.map(g => `<div class="doc-reader-row"><span><span class="dot ${g.status === 'ok' ? 'ok' : g.status === 'fail' ? 'danger' : g.status === 'warn' ? 'warn' : 'neutral'}" style="margin-right:5px"></span><strong>${esc(g.label)}</strong></span><span class="mono dim" style="font-size:10.5px">${esc(g.note)}</span></div>`).join('')}
                </div>
              </div>
            </section>
          </div>

          <!-- Right Sticky Operational Rail: Live Protocol/Steer + Pipeline + Version Pins & Deps -->
          <aside style="display:flex;flex-direction:column;gap:12px;min-width:0">
            <section class="panel" style="margin-bottom:0">
              <div class="panel-head">
                <div><h2 class="panel-title">Live Protocol &amp; Steer</h2><span class="panel-sub">${rich.protocol.length + followups.length} entries</span></div>
                <button type="button" class="pill-btn" data-td-open-log="1" style="height:23px;font-size:11px">CLI Log</button>
              </div>
              <div class="panel-body">
                <div class="td-chat-stream" style="max-height:280px;overflow-y:auto">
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
              <div class="panel-head"><div><h2 class="panel-title">5-Step Pipeline &amp; Cost</h2><span class="panel-sub">$${rich.costUsd.toFixed(2)} · ${esc(tel.tokens || '180k')} tok</span></div></div>
              <div class="panel-body" style="display:flex;flex-direction:column;gap:6px">
                ${rich.steps.map(st => `
                  <div class="td-step-row" style="padding:6px 8px">
                    <span class="dot ${st.status === 'ok' ? 'ok' : st.status === 'fail' ? 'danger' : st.status === 'active' ? 'info' : 'neutral'}"></span>
                    <div style="min-width:0;flex:1"><div style="font-weight:600;font-size:12px;color:var(--fg-strong)">${st.n}. ${esc(st.name)}</div><div class="mono dim" style="font-size:10.5px">${esc(st.skill)}</div></div>
                    <div style="text-align:right;font-family:var(--font-mono);font-size:10.5px"><div>${esc(st.dur)}</div><div class="dim">${esc(st.cost)}</div></div>
                  </div>
                `).join('')}
              </div>
            </section>

            <section class="panel" style="margin-bottom:0">
              <div class="panel-head">
                <div><h2 class="panel-title">Version Pins &amp; Dependencies</h2><span class="panel-sub">${pins.length} pins · ${tel.depsTotal || 0} deps</span></div>
                ${staleCount > 0 ? `<button class="pill-btn primary" type="button" data-sync-task-pins="${esc(t.key)}" style="height:22px;font-size:10.5px">Sync ${staleCount}</button>` : ''}
              </div>
              <div class="panel-body" style="display:flex;flex-direction:column;gap:8px">
                <div style="display:flex;flex-wrap:wrap;gap:5px">
                  ${pins.map(p => {
                    const isDoc = /^[A-Z]+-W\d+/.test(p);
                    return isDoc
                      ? `<a href="#documents/${esc(p.split(' ')[0])}" class="ver-chip ${p.includes('stale') ? 'stale' : 'current'}" style="text-decoration:none">${esc(p)} →</a>`
                      : `<span class="ver-chip ${p.includes('stale') ? 'stale' : 'current'}">${esc(p)}</span>`;
                  }).join('')}
                </div>
                ${tel.depsList && tel.depsList.length ? `
                  <div style="display:flex;flex-direction:column;gap:4px">
                    ${tel.depsList.map(d => `<div class="doc-reader-row" style="padding:5px 7px"><span class="mono" style="font-size:11px">${esc(d)}</span><a href="#tasks/${esc(d.split(' ')[0])}" class="doc-detail-link">Open →</a></div>`).join('')}
                  </div>
                ` : '<span class="dim" style="font-size:11.5px">No blocking dependencies.</span>'}
              </div>
            </section>
          </aside>
        </div>
      ` : tdState.layout === 'focus2' ? `
        <!-- LAYOUT B: 2-COLUMN FOCUS (Left = Work & Diffs | Right = Protocol, Pipeline & Log) -->
        <div class="td-panes" style="grid-template-columns:minmax(0,1.15fr) minmax(0,0.95fr)">
          <section class="td-pane">
            <div class="td-pane-head">
              <div class="td-pane-tabs">
                <button type="button" class="${tdState.promptTab === 'brief' ? 'active' : ''}" data-td-ptab="brief">Prompt.md</button>
                <button type="button" class="${tdState.promptTab === 'evidence' ? 'active' : ''}" data-td-ptab="evidence">Review (${rich.evidence.length})</button>
                <button type="button" class="${tdState.promptTab === 'commits' ? 'active' : ''}" data-td-ptab="commits">Git &amp; Diffs (${rich.commits.length})</button>
                <button type="button" class="${tdState.promptTab === 'gates' ? 'active' : ''}" data-td-ptab="gates">Gates</button>
                <button type="button" class="${tdState.promptTab === 'versions' ? 'active' : ''}" data-td-ptab="versions">Pins &amp; Deps</button>
              </div>
            </div>
            <div class="td-pane-body">
              ${tdState.promptTab === 'brief' ? `<div class="td-md-view">${renderMd(promptText)}</div>`
                : tdState.promptTab === 'evidence' ? rich.evidence.map(ev => `<div class="td-ev-card" style="margin-bottom:8px"><span class="badge ${ev.severity === 'fail' ? 'danger' : ev.severity === 'ok' ? 'ok' : 'warn'}">${esc(ev.verdict)}</span> <strong style="color:var(--fg-strong)">${esc(ev.title)}</strong><div class="mono dim" style="font-size:11px;margin:2px 0">${esc(ev.file)}</div><div style="font-size:12px">${esc(ev.detail)}</div></div>`).join('')
                : tdState.promptTab === 'commits' ? (selCommit ? selCommit.diff.map(fd => `<div class="diff-box" style="margin-bottom:8px;font-size:11px"><div style="font-weight:700;margin-bottom:4px">${esc(fd.f)}</div>${fd.hunks.map(line => `<div class="${line.startsWith('+') ? 'diff-add' : line.startsWith('−') || line.startsWith('-') ? 'diff-del' : 'dim'}">${esc(line)}</div>`).join('')}</div>`).join('') : '<span class="dim">No commits yet.</span>')
                : tdState.promptTab === 'gates' ? rich.gates.map(g => `<div class="doc-reader-row" style="margin-bottom:6px"><span><span class="dot ${g.status === 'ok' ? 'ok' : g.status === 'fail' ? 'danger' : g.status === 'warn' ? 'warn' : 'neutral'}" style="margin-right:6px"></span><strong>${esc(g.label)}</strong></span><span class="mono dim">${esc(g.note)}</span></div>`).join('')
                : `<div style="display:flex;flex-wrap:wrap;gap:6px;margin-bottom:10px">${pins.map(p => `<span class="ver-chip ${p.includes('stale') ? 'stale' : 'current'}">${esc(p)}</span>`).join('')}</div>${tel.depsList && tel.depsList.length ? tel.depsList.map(d => `<div class="doc-reader-row" style="margin-bottom:5px"><span class="mono">${esc(d)}</span><a href="#tasks/${esc(d.split(' ')[0])}" class="doc-detail-link">Open →</a></div>`).join('') : '<span class="dim">No dependencies.</span>'}`}
            </div>
          </section>
          <section class="td-pane">
            <div class="td-pane-head">
              <div class="td-pane-tabs">
                <button type="button" class="${tdState.protocolTab === 'conversation' ? 'active' : ''}" data-td-rtab="conversation">Protocol &amp; Steer</button>
                <button type="button" class="${tdState.protocolTab === 'pipeline' ? 'active' : ''}" data-td-rtab="pipeline">Pipeline (5)</button>
                <button type="button" class="${tdState.protocolTab === 'log' ? 'active' : ''}" data-td-rtab="log">CLI Log</button>
                <button type="button" class="${tdState.protocolTab === 'cost' ? 'active' : ''}" data-td-rtab="cost">Cost ($${rich.costUsd.toFixed(2)})</button>
              </div>
            </div>
            <div class="td-pane-body">
              ${tdState.protocolTab === 'conversation' ? `
                <div class="td-chat-stream">${rich.protocol.map(m => `<div class="td-msg ${m.role}"><div class="td-msg-head"><strong>${esc(m.actor)}</strong><span class="mono dim">${esc(m.time)}</span></div><div class="td-msg-text">${esc(m.text)}</div></div>`).join('')}${followups.map(f => `<div class="td-msg operator"><div class="td-msg-head"><strong>Owner (Follow-up)</strong><span class="mono dim">Just now</span></div><div class="td-msg-text">${esc(f)}</div></div>`).join('')}</div>
                <form id="tdFollowupForm" data-td-fup="${esc(t.key)}" class="td-steer-form"><input class="doc-search-input" id="tdFollowupInput" style="padding-left:10px;height:30px" placeholder="Steer agent or queue follow-up…"><button class="pill-btn primary" type="submit" style="height:30px;font-size:12px">Send</button></form>
              ` : tdState.protocolTab === 'pipeline' ? rich.steps.map(st => `<div class="td-step-row" style="margin-bottom:6px"><span class="dot ${st.status === 'ok' ? 'ok' : st.status === 'fail' ? 'danger' : st.status === 'active' ? 'info' : 'neutral'}"></span><div style="flex:1"><strong>${st.n}. ${esc(st.name)}</strong><div class="mono dim" style="font-size:11px">${esc(st.skill)} · ${esc(st.host)}</div></div><div class="mono" style="text-align:right;font-size:11px">${esc(st.dur)}<div class="dim">${esc(st.cost)}</div></div></div>`).join('')
                : tdState.protocolTab === 'log' ? `<pre class="td-cli-pre">${rich.cliLog.map(l => esc(l)).join('\n')}</pre>`
                : `<div style="font-size:13px"><strong>Total Spend:</strong> $${rich.costUsd.toFixed(2)} (${esc(tel.tokens || '180k')} tokens across ${t.attempt} attempts)</div>`}
            </div>
          </section>
        </div>
      ` : `
      <!-- LAYOUT C: 3-Pane Split Workbench -->
      <div class="td-panes" style="grid-template-columns:repeat(${Math.max(1, visCount)}, minmax(0, 1fr))">

        ${visPrompt ? `
          <section class="td-pane">
            <div class="td-pane-head">
              <div class="td-pane-tabs">
                <button type="button" class="${tdState.promptTab === 'brief' ? 'active' : ''}" data-td-ptab="brief">Prompt.md</button>
                <button type="button" class="${tdState.promptTab === 'evidence' ? 'active' : ''}" data-td-ptab="evidence">Review (${rich.evidence.length})</button>
                <button type="button" class="${tdState.promptTab === 'versions' ? 'active' : ''}" data-td-ptab="versions">Pins (${pins.length}${staleCount ? '!' : ''})</button>
                <button type="button" class="${tdState.promptTab === 'deps' ? 'active' : ''}" data-td-ptab="deps">Deps (${tel.depsTotal || 0})</button>
              </div>
              <button type="button" class="icon-btn" data-td-max="${tdState.maximized === 'prompt' ? '' : 'prompt'}" title="Maximize / restore pane">${tdState.maximized === 'prompt' ? '⤡' : '⤢'}</button>
            </div>
            <div class="td-pane-body">
              ${tdState.promptTab === 'brief' ? `
                <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:8px">
                  <span class="mono dim" style="font-size:11px">prompt.md · ${promptText.length} chars · Owner: ${esc(tel.ownerFull || 'Unassigned')}</span>
                  <button type="button" class="pill-btn" data-td-edit-prompt="1" style="height:23px;font-size:11px">${tdState.editingPrompt ? 'Preview' : 'Edit prompt.md'}</button>
                </div>
                ${tdState.editingPrompt ? `
                  <textarea id="tdPromptTextarea" class="td-md-editor" rows="16">${esc(promptText)}</textarea>
                  <div style="display:flex;justify-content:flex-end;gap:6px;margin-top:6px">
                    <button type="button" class="pill-btn primary" data-td-save-prompt="${esc(t.key)}" style="height:26px;font-size:11.5px">Save prompt revision</button>
                  </div>
                ` : `<div class="td-md-view">${renderMd(promptText)}</div>`}
              ` : tdState.promptTab === 'evidence' ? `
                <div style="display:flex;flex-direction:column;gap:9px">
                  ${rich.evidence.map(ev => {
                    const acked = !!tdState.ackEvidence[`${t.key}:${ev.id}`];
                    return `
                      <div class="td-ev-card">
                        <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;margin-bottom:4px">
                          <span class="badge ${ev.severity === 'fail' ? 'danger' : ev.severity === 'ok' ? 'ok' : 'warn'}">${esc(ev.verdict)}</span>
                          <span class="mono dim" style="font-size:10.5px">${esc(ev.rubric)}</span>
                        </div>
                        <div style="font-weight:600;color:var(--fg-strong);font-size:12.5px">${esc(ev.title)}</div>
                        <div class="mono dim" style="font-size:11px;margin:2px 0 5px">${esc(ev.file)}</div>
                        <p style="margin:0 0 7px;font-size:12px;color:var(--fg)">${esc(ev.detail)}</p>
                        <div style="display:flex;gap:6px">
                          <button type="button" class="pill-btn" data-td-ack-ev="${esc(t.key)}:${esc(ev.id)}" style="height:23px;font-size:11px">${acked ? 'Acknowledged ✓' : 'Acknowledge'}</button>
                          <button type="button" class="pill-btn" data-td-prefill-fup="Address ${esc(ev.title)} (${esc(ev.file)})" style="height:23px;font-size:11px">Create follow-up</button>
                        </div>
                      </div>`;
                  }).join('')}
                  <div>
                    <h4 class="drawer-section-title">Visual Proof Captures</h4>
                    <div style="display:grid;grid-template-columns:1fr 1fr;gap:8px">
                      ${rich.screenshots.map(sc => `
                        <div class="td-shot-card">
                          <div class="td-shot-thumb ${sc.status}">
                            <span class="badge ${sc.status === 'ok' ? 'ok' : sc.status === 'fail' ? 'danger' : 'warn'}">${sc.status === 'ok' ? '✓ Visual proof' : sc.status === 'fail' ? '✕ Hold capture' : '⏳ Pending'}</span>
                          </div>
                          <div style="font-weight:600;font-size:11.5px;color:var(--fg-strong)">${esc(sc.label)}</div>
                          <div class="mono dim" style="font-size:10.5px">${esc(sc.meta)}</div>
                        </div>
                      `).join('')}
                    </div>
                  </div>
                </div>
              ` : tdState.promptTab === 'versions' ? `
                <div style="display:flex;flex-direction:column;gap:10px">
                  <div style="font-size:12px;color:var(--fg-dim)">Immutable artifacts bound to this run snapshot:</div>
                  <div style="display:flex;flex-direction:column;gap:6px">
                    ${pins.map(p => {
                      const isDoc = /^[A-Z]+-W\d+/.test(p);
                      const docKey = isDoc ? p.split(' ')[0] : null;
                      return `
                        <div class="doc-reader-row">
                          <span class="ver-chip ${p.includes('stale') ? 'stale' : 'current'}">${esc(p)}</span>
                          ${docKey ? `<a href="#documents/${esc(docKey)}" class="doc-detail-link">Open doc →</a>` : `<span class="mono dim" style="font-size:10.5px">Immutable pin</span>`}
                        </div>`;
                    }).join('')}
                  </div>
                  ${staleCount > 0 ? `<button class="pill-btn primary" type="button" data-sync-task-pins="${esc(t.key)}" style="align-self:flex-start">Sync ${staleCount} stale pin(s) to latest</button>` : `<span class="badge ok" style="align-self:flex-start">All pins match latest versions ✓</span>`}
                </div>
              ` : `
                <div style="display:flex;flex-direction:column;gap:10px">
                  <div>
                    <h4 class="drawer-section-title">Dependencies (${tel.depsTotal || 0} total · ${tel.depsOpen || 0} open)</h4>
                    ${tel.depsList && tel.depsList.length ? `<div style="display:flex;flex-direction:column;gap:5px">${tel.depsList.map(d => {
                      const dk = d.split(' ')[0];
                      return `<div class="doc-reader-row"><span class="mono">${esc(d)}</span><a href="#tasks/${esc(dk)}" class="doc-detail-link">Open →</a></div>`;
                    }).join('')}</div>` : '<span class="dim" style="font-size:12px">No blocking dependencies recorded.</span>'}
                  </div>
                  <div>
                    <h4 class="drawer-section-title">Related Documents &amp; Goals</h4>
                    <div style="display:flex;flex-wrap:wrap;gap:6px">
                      <a href="#documents/AGT-W3473" class="ver-chip current" style="text-decoration:none">AGT-W3473 @ v4 →</a>
                      <a href="#documents/AGT-W3476" class="ver-chip current" style="text-decoration:none">AGT-W3476 @ v3 →</a>
                      <a href="#goals" class="badge info" style="text-decoration:none">G2 · Verification Coverage →</a>
                    </div>
                  </div>
                </div>
              `}
            </div>
          </section>
        ` : ''}

        ${visProto ? `
          <section class="td-pane">
            <div class="td-pane-head">
              <div class="td-pane-tabs">
                <button type="button" class="${tdState.protocolTab === 'conversation' ? 'active' : ''}" data-td-rtab="conversation">Protocol</button>
                <button type="button" class="${tdState.protocolTab === 'pipeline' ? 'active' : ''}" data-td-rtab="pipeline">Pipeline (5)</button>
                <button type="button" class="${tdState.protocolTab === 'log' ? 'active' : ''}" data-td-rtab="log">CLI Log</button>
                <button type="button" class="${tdState.protocolTab === 'cost' ? 'active' : ''}" data-td-rtab="cost">Cost</button>
              </div>
              <button type="button" class="icon-btn" data-td-max="${tdState.maximized === 'protocol' ? '' : 'protocol'}" title="Maximize / restore pane">${tdState.maximized === 'protocol' ? '⤡' : '⤢'}</button>
            </div>
            <div class="td-pane-body">
              ${tdState.protocolTab === 'conversation' ? `
                <div class="td-chat-stream">
                  ${rich.protocol.map(m => `
                    <div class="td-msg ${m.role}">
                      <div class="td-msg-head"><strong>${esc(m.actor)}</strong><span class="mono dim">${esc(m.time)}</span></div>
                      <div class="td-msg-text">${esc(m.text)}</div>
                    </div>
                  `).join('')}
                  ${followups.map(f => `
                    <div class="td-msg operator">
                      <div class="td-msg-head"><strong>Owner (Follow-up queued)</strong><span class="mono dim">Just now</span></div>
                      <div class="td-msg-text">${esc(f)}</div>
                    </div>
                  `).join('')}
                </div>
                <form id="tdFollowupForm" data-td-fup="${esc(t.key)}" class="td-steer-form">
                  <input class="doc-search-input" id="tdFollowupInput" style="padding-left:10px;height:30px" placeholder="Steer agent or queue follow-up round for ${esc(t.key)}…">
                  <button class="pill-btn primary" type="submit" style="height:30px;font-size:12px">Send</button>
                </form>
              ` : tdState.protocolTab === 'pipeline' ? `
                <div style="display:flex;flex-direction:column;gap:7px">
                  ${rich.steps.map(st => `
                    <div class="td-step-row">
                      <span class="dot ${st.status === 'ok' ? 'ok' : st.status === 'fail' ? 'danger' : st.status === 'active' ? 'info' : 'neutral'}"></span>
                      <div style="min-width:0;flex:1">
                        <div style="font-weight:600;font-size:12.5px;color:var(--fg-strong)">${st.n}. ${esc(st.name)}</div>
                        <div class="mono dim" style="font-size:11px">${esc(st.skill)} · ${esc(st.host)}</div>
                      </div>
                      <div style="text-align:right;font-family:var(--font-mono);font-size:11px">
                        <div style="color:var(--fg-strong)">${esc(st.dur)}</div>
                        <div class="dim">${esc(st.tok)} · ${esc(st.cost)}</div>
                      </div>
                    </div>
                  `).join('')}
                </div>
              ` : tdState.protocolTab === 'log' ? `
                <pre class="td-cli-pre">${rich.cliLog.map(l => esc(l)).join('\n')}</pre>
              ` : `
                <div style="display:flex;flex-direction:column;gap:10px">
                  <div style="display:grid;grid-template-columns:1fr 1fr;gap:8px">
                    <div class="kpi-card" style="padding:10px"><div class="kpi-label">Total Run Spend</div><div class="kpi-value" style="font-size:20px">$${rich.costUsd.toFixed(2)}</div><div class="kpi-foot">${esc(tel.tokens || '180k')} tokens across ${t.attempt} attempt(s)</div></div>
                    <div class="kpi-card" style="padding:10px"><div class="kpi-label">Model Tier</div><div class="kpi-value" style="font-size:16px">${esc(effModel)}</div><div class="kpi-foot">Thinking: ${esc(effLevel)} · G4 @ v2 compliant</div></div>
                  </div>
                  <table class="data-table">
                    <thead><tr><th>Step</th><th class="r">Tokens</th><th class="r">Cost</th></tr></thead>
                    <tbody>
                      ${rich.steps.filter(s => s.tok !== '—').map(s => `<tr><td>${s.n}. ${esc(s.name)}</td><td class="r mono">${esc(s.tok)}</td><td class="r mono"><strong>${esc(s.cost)}</strong></td></tr>`).join('')}
                    </tbody>
                  </table>
                </div>
              `}
            </div>
          </section>
        ` : ''}

        ${visGit ? `
          <section class="td-pane">
            <div class="td-pane-head">
              <div class="td-pane-tabs">
                <button type="button" class="${tdState.gitTab === 'commits' ? 'active' : ''}" data-td-gtab="commits">Git &amp; Diffs (${rich.commits.length})</button>
                <button type="button" class="${tdState.gitTab === 'gates' ? 'active' : ''}" data-td-gtab="gates">Delivery Gates</button>
              </div>
              <button type="button" class="icon-btn" data-td-max="${tdState.maximized === 'git' ? '' : 'git'}" title="Maximize / restore pane">${tdState.maximized === 'git' ? '⤡' : '⤢'}</button>
            </div>
            <div class="td-pane-body">
              ${tdState.gitTab === 'commits' ? `
                <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;margin-bottom:8px;flex-wrap:wrap">
                  <code class="td-code">${esc(rich.branch)}</code>
                  <span class="mono dim" style="font-size:11px">${rich.commits.length} commit(s)</span>
                </div>
                ${rich.commits.length ? `
                  <div style="display:flex;flex-direction:column;gap:5px;margin-bottom:10px">
                    ${rich.commits.map((c, idx) => `
                      <button type="button" class="td-commit-row ${idx === selCommitIdx ? 'active' : ''}" data-td-commit="${esc(t.key)}:${idx}">
                        <div style="display:flex;justify-content:space-between;gap:6px">
                          <span class="mono" style="font-weight:700;color:var(--accent-strong)">${esc(c.sha)}</span>
                          <span class="mono" style="font-size:10.5px"><span style="color:var(--state-ok)">+${c.adds}</span> <span style="color:var(--state-danger)">-${c.dels}</span> · ${esc(c.time)}</span>
                        </div>
                        <div style="font-size:12px;color:var(--fg-strong);text-align:left">${esc(c.msg)}</div>
                      </button>
                    `).join('')}
                  </div>
                  ${selCommit ? selCommit.diff.map(fd => `
                    <div class="diff-box" style="margin-bottom:8px;font-size:11px">
                      <div style="font-weight:700;margin-bottom:4px;color:var(--fg-strong)">${esc(fd.f)}</div>
                      ${fd.hunks.map(line => `<div class="${line.startsWith('+') ? 'diff-add' : line.startsWith('−') || line.startsWith('-') ? 'diff-del' : 'dim'}">${esc(line)}</div>`).join('')}
                    </div>
                  `).join('') : ''}
                ` : `<p class="dim" style="font-size:12.5px">No commits landed on branch yet — runner is still preparing worktree changes.</p>`}
              ` : `
                <div style="display:flex;flex-direction:column;gap:7px">
                  ${rich.gates.map(g => `
                    <div class="doc-reader-row">
                      <div>
                        <span class="dot ${g.status === 'ok' ? 'ok' : g.status === 'fail' ? 'danger' : g.status === 'warn' ? 'warn' : 'neutral'}" style="margin-right:6px"></span>
                        <strong style="color:var(--fg-strong)">${esc(g.label)}</strong>
                      </div>
                      <span class="mono dim" style="font-size:11px">${esc(g.note)}</span>
                    </div>
                  `).join('')}
                </div>
              `}
            </div>
          </section>
        ` : ''}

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
    viewRoot.querySelectorAll('[data-td-jump]').forEach(b => b.addEventListener('click', () => { location.hash = `#tasks/${b.dataset.tdJump}`; }));
    viewRoot.querySelectorAll('[data-td-layout]').forEach(b => b.addEventListener('click', () => { tdState.layout = b.dataset.tdLayout; render(); }));
    viewRoot.querySelectorAll('[data-td-pane]').forEach(b => b.addEventListener('click', () => {
      const k = b.dataset.tdPane;
      tdState.maximized = null;
      tdState.panes[k] = !tdState.panes[k];
      if (!tdState.panes.prompt && !tdState.panes.protocol && !tdState.panes.git) tdState.panes[k] = true;
      render();
    }));
    viewRoot.querySelectorAll('[data-td-max]').forEach(b => b.addEventListener('click', () => {
      tdState.maximized = b.dataset.tdMax || null;
      render();
    }));
    viewRoot.querySelectorAll('[data-td-deck-toggle]').forEach(b => b.addEventListener('click', () => { tdState.deckCollapsed = !tdState.deckCollapsed; render(); }));
    viewRoot.querySelectorAll('[data-td-ptab]').forEach(b => b.addEventListener('click', () => { tdState.promptTab = b.dataset.tdPtab; state.taskDetailTab = 'brief'; render(); }));
    viewRoot.querySelectorAll('[data-td-rtab]').forEach(b => b.addEventListener('click', () => { tdState.protocolTab = b.dataset.tdRtab; state.taskDetailTab = 'brief'; render(); }));
    viewRoot.querySelectorAll('[data-td-gtab]').forEach(b => b.addEventListener('click', () => { tdState.gitTab = b.dataset.tdGtab; state.taskDetailTab = 'brief'; render(); }));
    viewRoot.querySelectorAll('[data-td-edit-prompt]').forEach(b => b.addEventListener('click', () => { tdState.editingPrompt = !tdState.editingPrompt; render(); }));
    viewRoot.querySelectorAll('[data-td-save-prompt]').forEach(b => b.addEventListener('click', () => {
      const ta = document.getElementById('tdPromptTextarea');
      if (ta) tdState.promptDrafts[b.dataset.tdSavePrompt] = ta.value;
      tdState.editingPrompt = false;
      render();
    }));
    viewRoot.querySelectorAll('[data-td-commit]').forEach(b => b.addEventListener('click', () => {
      const [k, idx] = b.dataset.tdCommit.split(':');
      tdState.selectedCommitIdx[k] = parseInt(idx, 10) || 0;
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
