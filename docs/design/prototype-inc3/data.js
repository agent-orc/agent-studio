// ============================================================================
// Agent Studio — Prototype Increment 1 Dataset
// Grounded in the 9-11 Dec 2026 Studio capture (agt-studio-prototype)
// with reconciled R3 sum invariants and deduplicated simulation titles.
// ============================================================================

window.STUDIO_DATA = {
  capture: {
    boardDate: '9 Dec 2026, 15:07 UTC',
    laneDate: '10 Dec 2026, 21:24 UTC',
    signalDate: '10 Dec 2026, 06:39 UTC',
    quotaDate: '10 Dec 2026, 06:00 UTC',
    window: '5–9 Dec 2026 UTC',
    codexQuota: 73,
    claudeQuota: 23,
  },

  projects: [
    {
      id: 'AGT', code: 'AGT', name: 'Agent Studio', color: '#3b63d6',
      lastActivity: '9 Dec, 23:00 UTC', completed5d: 270, spark: [98, 12, 18, 68, 74],
      open: 111, decisions: 1180, tokens: '4.3bn', calls: 1804,
      opsStatus: 'Hold and reassess a production release', opsInterventions: 38, opsRev: 'e1aaf37af',
      escalated: 10, humanReview: 32, topCard: 'AGT-3383',
      ready: 2, inProgress: 1, postProc: 4,
    },
    {
      id: 'TE', code: 'TE', name: 'Token Economy', color: '#1d7a46',
      lastActivity: '9 Dec, 23:00 UTC', completed5d: 7, spark: [0, 0, 1, 2, 4],
      open: 12, decisions: 16, tokens: '26.7m', calls: 19,
      opsStatus: 'Nominal', opsInterventions: 0, opsRev: '7c4e12b',
      escalated: 1, humanReview: 7, topCard: 'SPA-86',
      ready: 2, inProgress: 0, postProc: 0,
    },
    {
      id: 'AOW', code: 'AOW', name: 'Agent Orchestrator Website', color: '#7c5cdb',
      lastActivity: '9 Dec, 06:00 UTC', completed5d: 0, spark: [0, 0, 0, 0, 0],
      open: 2, decisions: 2, tokens: '1.2m', calls: 7,
      opsStatus: 'Nominal', opsInterventions: 0, opsRev: '4a9f08c',
      escalated: 0, humanReview: 2, topCard: 'AOW-16',
      ready: 0, inProgress: 0, postProc: 0,
    },
    {
      id: 'AIP', code: 'AIP', name: 'AI Patterns', color: '#b05c0d',
      lastActivity: '8 Dec, 17:00 UTC', completed5d: 0, spark: [0, 0, 0, 0, 0],
      open: 2, decisions: 1, tokens: '2.6m', calls: 3,
      opsStatus: 'Nominal', opsInterventions: 0, opsRev: '91b0a3e',
      escalated: 1, humanReview: 1, topCard: 'SPJ-22',
      ready: 0, inProgress: 0, postProc: 0,
    },
    {
      id: 'QS', code: 'QS', name: 'Quality Studio', color: '#0d8a8a',
      lastActivity: '8 Dec, 12:00 UTC', completed5d: 0, spark: [0, 0, 0, 0, 0],
      open: 8, decisions: 0, tokens: '96k', calls: 2,
      opsStatus: 'Nominal', opsInterventions: 0, opsRev: '2d8c77a',
      escalated: 0, humanReview: 4, topCard: 'SPB-121',
      ready: 1, inProgress: 0, postProc: 0,
    },
    {
      id: 'OTHER', code: '+8', name: '8 further workspace projects (CAC, CAR, ASW, ASM, …)', color: '#64748b',
      lastActivity: '8 Dec, 09:00 UTC', completed5d: 0, spark: [0, 0, 0, 0, 0],
      open: 25, decisions: 0, tokens: '410k', calls: 4,
      opsStatus: 'Idle', opsInterventions: 0, opsRev: '—',
      escalated: 0, humanReview: 0, topCard: 'SPI-41',
      ready: 0, inProgress: 0, postProc: 0,
    },
  ],

  // Strict R3 reconciliation: 111+12+2+2+8+25 = 160 open cards!
  // Lanes: Backlog 48 (Ready 5, Backlog 43) + Active 5 (In Progress 1, Post Processing 4) + Done & Decide 107 (Escalated 12, Human Review 46, Auto Review / Integrated 49) = 160!
  laneTotals: {
    backlogGroup: 48,
    activeGroup: 5,
    decideGroup: 107,
    totalOpen: 160,
    escalated: 12,
    humanReview: 46,
    ready: 5,
    inProgress: 1,
    postProcessing: 4,
  },

  briefings: [
    {
      id: 'br-1', author: 'Quinn (Quality lead)', scope: 'Agent Studio', date: '10 Dec 2026', kind: 'Editorial brief',
      title: 'AGT-4776 failed product review after its tests passed',
      summary: 'The focus graph passed its final review. An earlier revision passed tests and still received a product failure.',
      relatedCard: 'AGT-4776',
    },
    {
      id: 'br-2', author: 'Quinn (Quality lead)', scope: 'Installation', date: '29 Nov 2026', kind: 'Published',
      title: 'A narrower test selection still covers ten known failures',
      summary: 'Selection rules covered all ten failed tests while cutting median verification wait by 41%.',
      relatedCard: 'AGT-4141',
    },
    {
      id: 'br-3', author: 'Noa (Cost)', scope: 'Installation', date: '28 Nov 2026', kind: 'Published',
      title: 'Waiting accounted for 31.3% of model calls overnight',
      summary: 'Comparing overnight queue latency with under four hours of active coding runs across four hosts.',
      relatedCard: 'AGT-4778',
    },
  ],

  tasks: [
    {
      key: 'AGT-3384', project: 'AGT', column: 'backlog', lane: 'ready', laneLabel: 'Ready',
      title: 'SM-13 · Customer isolation and verified releases',
      cli: 'codex', model: 'gpt-6.2-sol', level: 'high', attempt: 2,
      owner: null, step: null, depText: '1 open dependency', depCount: 1,
      summary: 'Enforce strict tenant boundary checks and signed release verification before promotion.',
      evidence: 'Waiting on prerequisite SM-12 control-plane separation.',
    },
    {
      key: 'AGT-4779', project: 'AGT', column: 'backlog', lane: 'ready', laneLabel: 'Ready',
      title: 'Task board highlights a card’s document; hover preview and # mention for documents, decisions, slices and goals',
      cli: 'codex', model: 'gpt-6.2-sol', level: 'medium', attempt: 2,
      owner: null, step: null, depText: '1 open dependency', depCount: 1,
      summary: 'Cross-link cards and documents directly on the board with lightweight hover context.',
      evidence: 'Blocked by AGT-4778 lineage panel contract.',
    },
    {
      key: 'SPA-91', project: 'TE', column: 'backlog', lane: 'ready', laneLabel: 'Ready',
      title: 'Normalize cached-input token pricing across Anthropic and OpenAI ledgers',
      cli: 'claude', model: 'claude-opus-5-5', level: 'medium', attempt: 1,
      owner: 'Noa (Cost)', step: 'Brief check · Passed', depText: null, depCount: 0,
      summary: 'Align cached prompt read discounts across model providers in the hourly rollup.',
      evidence: 'Ready for pickup as soon as TE coding slot opens.',
    },
    {
      key: 'AGT-4778', project: 'AGT', column: 'active', lane: 'progress', laneLabel: 'In Progress',
      title: 'Lineage and Related panel on document, card, goal and persona pages',
      cli: 'codex', model: 'gpt-6.2-sol', level: 'medium', attempt: 2,
      owner: 'Avery (Design lead)', step: 'Prompt enrichment · Passed', depText: '1 open dependency', depCount: 1,
      summary: 'Connects G4 guardrail through pricing outcome to Model call ledger on every record surface.',
      evidence: 'Active coding run on runner-01; prompt enrichment passed without warnings.',
    },
    {
      key: 'AGT-4141', project: 'AGT', column: 'active', lane: 'progress', laneLabel: 'Post Processing',
      title: 'Integration lane throughput: one merge check takes 10 minutes and a rebased delivery needs two — measure stages and cut merge time',
      cli: 'codex', model: 'gpt-6.2-sol', level: 'high', attempt: 1,
      owner: 'Release lead', step: 'Gate verification · Running', depText: null, depCount: 0,
      summary: 'Instrument merge-gate stages and remove redundant restore work on fast-forward rebases.',
      evidence: '4 cards in Post Processing awaiting remote gate receipts.',
    },
    {
      key: 'AGT-4912', project: 'AGT', column: 'active', lane: 'progress', laneLabel: 'Post Processing',
      title: 'Persist operator-feed push retry receipts with bounded backoff',
      cli: 'codex', model: 'gpt-6.2-sol', level: 'medium', attempt: 1,
      owner: 'Mara (Architecture lead)', step: 'Remote build · Passed', depText: null, depCount: 0,
      summary: 'Surface platform-owned git push failures as typed operator-feed events.',
      evidence: 'Build green; waiting on final integration bundle verification.',
    },
    {
      key: 'AGT-3383', project: 'AGT', column: 'decide', lane: 'escalated', laneLabel: 'Escalated',
      title: 'SM-12 · Control plane separation and key placement',
      cli: 'codex', model: 'gpt-6.2-sol', level: 'high', attempt: 2,
      owner: null, step: 'Agent execution · Needs decision', depText: 'Escalated', depCount: 0, acute: true,
      summary: 'Requires Owner decision on KMS vs host-bound hardware key storage for runner credentials.',
      evidence: 'Agent paused cleanly at authority boundary — decision card awaiting Owner sign-off.',
    },
    {
      key: 'AGT-4966', project: 'AGT', column: 'decide', lane: 'escalated', laneLabel: 'Escalated',
      title: 'Repair the backend verification run',
      cli: 'codex', model: 'gpt-6.2-sol', level: 'high', attempt: 3,
      owner: 'Quinn (Quality lead)', step: 'Production gate · Timed out', depText: 'Release hold', depCount: 0, acute: true,
      summary: 'The full backend suite timed out while checking the repair for the production gate.',
      evidence: 'Linked to active production release hold on commit e1aaf37af.',
    },
    {
      key: 'AGT-4408', project: 'AGT', column: 'decide', lane: 'escalated', laneLabel: 'Escalated',
      title: 'Connect the proven provider adapter to the existing container executor: any work on any host, slice H12',
      cli: 'codex', model: 'gpt-6.2-sol', level: 'high', attempt: 2,
      owner: null, step: 'Agent execution · Failed', depText: 'Escalated', depCount: 0, acute: true,
      summary: 'Container mount handshake rejected by SELinux profile on remote executor host.',
      evidence: 'Execution failed after 2 retries; requires host profile decision.',
    },
    {
      key: 'SPA-86', project: 'TE', column: 'decide', lane: 'escalated', laneLabel: 'Escalated',
      title: 'Backfill missing hourly quota snapshots during runner restart window',
      cli: 'claude', model: 'claude-opus-5-5', level: 'high', attempt: 2,
      owner: 'Noa (Cost)', step: 'Review · Needs decision', depText: 'Escalated', depCount: 0, acute: true,
      summary: 'Gap of 42 minutes in cached quota readings requires explicit gap marker policy.',
      evidence: 'Decision needed: mark gap as unknown vs interpolate from surrounding readings.',
    },
    {
      key: 'AGT-4919', project: 'AGT', column: 'decide', lane: 'review', laneLabel: 'Human Review',
      title: 'Department reports with weekly trends',
      cli: 'codex', model: 'gpt-6.2-sol', level: 'medium', attempt: 1,
      owner: 'Avery (Design lead)', step: 'Integration · Accept verdict', depText: 'Accept ready', depCount: 0,
      summary: 'Passed integration verification with an automated accept verdict; ready for final human check.',
      evidence: 'All tests & Playwright checks green.',
    },
    {
      key: 'SPB-121', project: 'QS', column: 'decide', lane: 'review', laneLabel: 'Human Review',
      title: 'Semantic review verdict citations with line-anchored excerpts',
      cli: 'claude', model: 'claude-sonnet-5-5', level: 'medium', attempt: 1,
      owner: 'Quinn (Quality lead)', step: 'Auto review · Accept verdict', depText: 'Accept ready', depCount: 0,
      summary: 'Attaches exact file/line citations to every semantic review finding.',
      evidence: 'Green review evidence; waiting on Owner acceptance.',
    },
  ],

  journeys: {
    recorded: {
      total: 684, timed: 536, median: '55.9 h', p90: '198.2 h', postDeploy: '0 of 590',
      phases: [
        { id: 'Deployment', label: 'Deployment', cases: 590, timed: 536, median: '55.9 h', p90: '198.2 h', color: '#3b63d6' },
        { id: 'Planning', label: 'Planning', cases: 60, timed: 0, median: '—', p90: '—', color: '#94a3b8' },
        { id: 'Testing', label: 'Testing', cases: 33, timed: 0, median: '—', p90: '—', color: '#b05c0d' },
        { id: 'Board closure', label: 'Board closure', cases: 1, timed: 0, median: '—', p90: '—', color: '#1d7a46' },
      ],
      cases: [
        { key: 'AGT-4894', title: 'Operator CLI board working-set commands and exit contract', project: 'AGT', phase: 'Deployment', status: 'Production', activeH: '4.2 h', waitH: '38.1 h', totalH: '42.3 h', rev: 'e1aaf37af' },
        { key: 'AGT-4881', title: 'Preserve inline citations in original document paragraphs and tables', project: 'AGT', phase: 'Deployment', status: 'Production', activeH: '3.1 h', waitH: '52.8 h', totalH: '55.9 h', rev: 'e1aaf37af' },
        { key: 'AGT-4862', title: 'Hourly token usage rollups by workspace and provider tier', project: 'AGT', phase: 'Deployment', status: 'Production', activeH: '6.8 h', waitH: '112.4 h', totalH: '119.2 h', rev: '9b9c53b6' },
        { key: 'AGT-4847', title: 'Enforce R9 single lane-presentation source in lint:structure', project: 'AGT', phase: 'Deployment', status: 'Production', activeH: '2.4 h', waitH: '19.6 h', totalH: '22.0 h', rev: '9b9c53b6' },
        { key: 'AGT-4919', title: 'Department reports with weekly trends', project: 'AGT', phase: 'Testing', status: 'Human review', activeH: '3.9 h', waitH: '14.2 h', totalH: '—', rev: 'pending' },
        { key: 'AGT-4966', title: 'Repair the backend verification run', project: 'AGT', phase: 'Testing', status: 'Escalated', activeH: '5.1 h', waitH: '9.8 h', totalH: '—', rev: 'hold' },
        { key: 'AGT-3384', title: 'SM-13 · Customer isolation and verified releases', project: 'AGT', phase: 'Planning', status: 'Ready', activeH: '0.6 h', waitH: '64.0 h', totalH: '—', rev: '—' },
        { key: 'SPA-86', title: 'Backfill missing hourly quota snapshots during runner restart window', project: 'TE', phase: 'Testing', status: 'Escalated', activeH: '1.8 h', waitH: '11.4 h', totalH: '—', rev: '—' },
      ],
    },
    simulation: {
      total: 120000, timed: 96420, median: '33.6 h', p90: '159.2 h', postDeploy: '16,947 of 96,420',
      phases: [
        { id: 'Deployment', label: 'Deployment', cases: 96420, timed: 96420, median: '33.6 h', p90: '159.2 h', color: '#3b63d6' },
        { id: 'Planning', label: 'Planning', cases: 13240, timed: 0, median: '—', p90: '—', color: '#94a3b8' },
        { id: 'Testing', label: 'Testing', cases: 8910, timed: 0, median: '—', p90: '—', color: '#b05c0d' },
        { id: 'Board closure', label: 'Board closure', cases: 1430, timed: 0, median: '—', p90: '—', color: '#1d7a46' },
      ],
      cases: [
        { key: 'SIM-90412', title: 'Timeout handling on remote review executor', project: 'AGT', phase: 'Deployment', status: 'Monitored (OK)', activeH: '2.9 h', waitH: '24.3 h', totalH: '27.2 h', rev: 'sim-4a2b' },
        { key: 'SIM-90411', title: 'Cache invalidation for scoped workspace documents', project: 'TE', phase: 'Deployment', status: 'Monitored (OK)', activeH: '4.1 h', waitH: '29.5 h', totalH: '33.6 h', rev: 'sim-4a2b' },
        { key: 'SIM-90409', title: 'Quota fallback routing on saturated Codex window', project: 'CAR', phase: 'Testing', status: 'Auto review', activeH: '1.7 h', waitH: '8.4 h', totalH: '—', rev: 'pending' },
        { key: 'SIM-90405', title: 'Post-deployment latency anomaly on search route', project: 'QS', phase: 'Deployment', status: 'Alert resolved', activeH: '5.5 h', waitH: '148.0 h', totalH: '153.5 h', rev: 'sim-3f19' },
      ],
    },
  },

  documents: {
    total: 151,
    inLanes: 141,
    ungrouped: 10,
    wikiWithPath: 141,
    wikiUnfiled: 1,
    wikiExternal: 9, // Reconciles R3: 141 + 1 + 9 = 151!
    lanes: [
      { id: 'draft', title: 'Draft', count: 0, dot: 'neutral', cards: [] },
      {
        id: 'proposed', title: 'Proposed', count: 48, dot: 'ok',
        cards: [
          { key: 'AGT-W3477', kind: 'Plan', title: 'Codex-only installation', done: 3, total: 4, evidence: 'In delivery', openDecisions: 1 },
          { key: 'AGT-W3476', kind: 'Decision', title: 'Execution patterns for Agent Studio', done: 5, total: 7, evidence: 'In delivery', openDecisions: 1 },
          { key: 'AGT-W3471', kind: 'Plan', title: 'Scoped operator sessions with hardware keys', done: 2, total: 5, evidence: 'Proposed', openDecisions: 0 },
        ],
      },
      {
        id: 'delivery', title: 'In delivery', count: 46, dot: 'warn',
        cards: [
          { key: 'AGT-W3473', kind: 'Plan', title: 'Team members and agent roles', done: 28, total: 31, evidence: null, openDecisions: 0 },
          { key: 'AGT-W3466', kind: 'Plan', title: 'Elevated operator session from the terminal', done: 10, total: 11, evidence: null, openDecisions: 0 },
          { key: 'AGT-W3474', kind: 'Plan', title: 'Model call ledger', done: 17, total: 18, evidence: null, openDecisions: 0 },
        ],
      },
      {
        id: 'current', title: 'Current', count: 29, dot: 'ok',
        cards: [
          { key: 'WEB-W8', kind: 'Unclassified', title: 'Website work: tasks, rules and decisions', done: 8, total: 8, evidence: null, openDecisions: 0 },
          { key: 'AGT-W6', kind: 'Decision', title: 'Execution model: container default', done: 5, total: 5, evidence: 'Archived', openDecisions: 0 },
          { key: 'AGT-W14', kind: 'Plan', title: 'Board status model and transition guarantees', done: 12, total: 12, evidence: null, openDecisions: 0 },
        ],
      },
      {
        id: 'archived', title: 'Archived', count: 18, dot: 'neutral',
        cards: [
          { key: 'AGT-W61', kind: 'Research', title: 'App survey: visual findings, 2026-07-11', done: 4, total: 4, evidence: 'Outdated', openDecisions: 0 },
          { key: 'AGT-W26', kind: 'Plan', title: 'Architecture and quality layer', done: 3, total: 3, evidence: null, openDecisions: 0 },
          { key: 'AGT-W36', kind: 'Plan', title: 'Batch Gate: one full suite for a delivery wave', done: 6, total: 6, evidence: null, openDecisions: 0 },
        ],
      },
    ],
  },

  orgNodes: [
    {
      id: 'owner', x: 250, y: 24, scope: 'Installation', actor: 'Human',
      title: 'Owner', remit: 'Sets hard limits, holds second-factor authority and approves product decisions.',
      reportsTo: null, advises: [], directReports: ['chief-of-staff'],
      rights: ['Hard limits & security policy', 'T2 step-up & kill switch', 'Dossier & decision acceptance'],
    },
    {
      id: 'chief-of-staff', x: 250, y: 154, scope: 'Installation', actor: 'Team member',
      title: 'Morgan (Lead)', remit: 'Decides within limits set by Owner. Coordinates leads and escalates exceptions.',
      reportsTo: 'owner', advises: [], directReports: ['agt-lead', 'quality-lead', 'cost-controller'],
      rights: ['Cross-project priority routing', 'Escalation triage', 'Weekly executive briefings'],
    },
    {
      id: 'second-opinion', x: 525, y: 154, scope: 'Installation', actor: 'Advisory',
      title: 'Second opinion', remit: 'Independent architectural & risk review advising Morgan (Lead).',
      reportsTo: null, advises: ['chief-of-staff'], directReports: [],
      rights: ['Independent dissent record', 'Pre-release risk challenge'],
    },
    {
      id: 'agt-lead', x: 30, y: 298, scope: 'Agent Studio (AGT)', actor: 'Team member',
      title: 'Mara (Architecture lead)', remit: 'Owns control plane, runner boundaries and release gates for AGT.',
      reportsTo: 'chief-of-staff', advises: [], directReports: [],
      rights: ['Merge gate dispatch', 'Architecture boundary checks'],
    },
    {
      id: 'quality-lead', x: 276, y: 298, scope: 'Installation', actor: 'Team member',
      title: 'Quinn (Quality lead)', remit: 'Owns verification coverage, visual proof and review verdict standards.',
      reportsTo: 'chief-of-staff', advises: [], directReports: [],
      rights: ['Hold release on failed proof', 'Review criteria stewardship'],
    },
    {
      id: 'cost-controller', x: 522, y: 298, scope: 'Token Economy', actor: 'Team member',
      title: 'Noa (Cost)', remit: 'Tracks quota utilization, token efficiency and routing ceilings.',
      reportsTo: 'chief-of-staff', advises: [], directReports: [],
      rights: ['Model tier routing advice', 'Quota saturation alerts'],
    },
  ],

  decisions: {
    date: '9 Dec 2026, 00:00 – 10 Dec 2026, 00:00 UTC',
    total: 459, avg7d: 201, comparison: 2914, passRate: '83.4%',
    breakdown: [
      { id: 'pass', label: 'Recorded passes', count: 383, color: '#8d5a3d', note: '329 cleared quota normally; 54 allowed primary provider despite projection.' },
      { id: 'handoff', label: 'Handoffs', count: 63, color: '#6d4aff', note: 'Queued follow-ups or referred delivered concepts for visual review.' },
      { id: 'wait', label: 'Waits', count: 12, color: '#64748b', note: 'Deferred launches while waiting on quota or coding slots.' },
      { id: 'intervention', label: 'Interventions', count: 1, color: '#c6362b', note: 'Watcher escalated one stall requiring operator review.' },
    ],
    actors: [
      { name: 'Orchestrator · quota admission', pass: 383, handoff: 0, wait: 12, intervention: 0 },
      { name: 'Orchestrator · follow-up queue', pass: 0, handoff: 59, wait: 0, intervention: 0 },
      { name: 'Review dispatcher · visual proof', pass: 0, handoff: 4, wait: 0, intervention: 0 },
      { name: 'Supervisor watcher · stall guard', pass: 0, handoff: 0, wait: 0, intervention: 1 },
    ],
  },

  settingsGroups: [
    {
      id: 'cli-completion', title: 'CLI management and completion contracts', open: true,
      rows: [
        { setting: 'Claude completion', value: 'Typed completion event', scope: 'Installation', status: 'configured' },
        { setting: 'Codex completion', value: 'Typed completion event', scope: 'Installation', status: 'configured' },
        { setting: 'Gemini completion', value: 'Typed completion event', scope: 'Installation', status: 'configured' },
      ],
    },
    {
      id: 'cli-paths', title: 'CLI paths and project roots', open: false,
      emptyHint: 'Uses runner-host defaults. Override per project only when custom binary paths are required.',
      rows: [],
    },
    {
      id: 'cli-sessions', title: 'CLI sessions and working directories', open: false,
      emptyHint: 'Managed automatically via isolated task worktrees on each execution host.',
      rows: [],
    },
    {
      id: 'usage-caps', title: 'Usage caps and fallback routing', open: true,
      rows: [
        { setting: 'Primary coding tier', value: 'codex · gpt-6.2-sol (high)', scope: 'Studio Engineering', status: 'configured' },
        { setting: 'Fallback on quota > 85%', value: 'claude · claude-opus-5-5 (high)', scope: 'Installation', status: 'configured' },
        { setting: 'Billing display mode', value: 'Subscription (weekly window)', scope: 'Browser profile', status: 'configured' },
      ],
    },
  ],
};
