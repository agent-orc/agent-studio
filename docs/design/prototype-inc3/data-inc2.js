// ============================================================================
// Agent Studio — Prototype Increment 2 Dataset
// Extends Inc 1 with:
// 1. Universal versioning (vN) on Team members, Goals, Prompts/Skills & Docs
// 2. Version-pinned historical references on Decisions & Task runs
// 3. Change Impact Analysis (Blast Radius) & Before/After Effect Monitoring
// 4. Dedicated "Ellis (Organisation)" role watching team & artifact changes
// ============================================================================

window.STUDIO_DATA_INC2 = {
  ...window.STUDIO_DATA,

  // Universal versioned artifacts & recent changes monitored by Ellis (Organisation)
  changes: [
    {
      id: 'CH-AGT-28',
      kind: 'Team member',
      kindTone: 'info',
      targetKey: 'quality-lead',
      targetTitle: 'Quinn (Quality lead)',
      fromVer: 'v2',
      toVer: 'v3',
      date: '10 Dec 2026, 08:15 UTC',
      author: 'Owner (via Morgan (Lead))',
      verdict: 'tradeoff',
      verdictLabel: 'Trade-off detected',
      summary: 'Tightened product-review gate after AGT-4776 passed unit tests but failed visual product review.',
      diff: [
        '− Approve automatically when integration suite passes',
        '+ Require visual proof receipt + semantic checklist before accept verdict',
        '+ Escalate to Human Review whenever UI layout delta > 15%',
      ],
      blastRadius: [
        { type: 'Team', key: 'agt-lead@v4', label: 'Mara (Architecture lead) (downstream review target)', synced: true },
        { type: 'Goal', key: 'G2@v2', label: 'G2 · Visual & Review Verification Coverage', synced: true },
        { type: 'Cards', key: '14 active', label: '14 open cards in Review/Active lanes re-evaluated', synced: true },
        { type: 'Prompt', key: 'prompt-review@v5', label: 'Review checklist prompt (still on v4 in 2 projects)', synced: false },
      ],
      metrics: [
        { label: 'False-pass regressions / wk', before: '10', after: '2', delta: '-80%', good: true, beforePct: 84, afterPct: 17 },
        { label: 'Human Review queue', before: '32 cards', after: '46 cards', delta: '+44%', good: false, beforePct: 58, afterPct: 86 },
        { label: 'Median review wait', before: '11.4 h', after: '16.8 h', delta: '+47%', good: false, beforePct: 48, afterPct: 72 },
      ],
      stewardNote: 'Quality goal achieved (-80% escaped defects), but human review load jumped +14 cards. Recommend adding an automated visual-diff threshold in prompt-review v5 so minor spacing edits do not escalate.',
      stewardAction: 'Propose prompt-review v5 tuning',
    },
    {
      id: 'CH-AGT-27',
      kind: 'Goal',
      kindTone: 'ok',
      targetKey: 'G4',
      targetTitle: 'G4 · Cost & Quota Guardrail',
      fromVer: 'v1',
      toVer: 'v2',
      date: '09 Dec 2026, 14:20 UTC',
      author: 'Noa (Cost)',
      verdict: 'effective',
      verdictLabel: 'Effective',
      summary: 'Lowered automatic Codex-to-Claude fallback threshold from 90% to 85% weekly quota.',
      diff: [
        '− Fallback routing threshold: Codex weekly quota >= 90%',
        '+ Fallback routing threshold: Codex weekly quota >= 85%',
        '+ Emit early warning at 70% weekly utilization',
      ],
      blastRadius: [
        { type: 'Team', key: 'cost-controller@v2', label: 'Noa (Cost) charter updated', synced: true },
        { type: 'Config', key: 'Models & CLIs', label: 'Installation fallback policy active across 13 projects', synced: true },
        { type: 'Decisions', key: '12 waits', label: 'Orchestrator quota admission rule updated', synced: true },
      ],
      metrics: [
        { label: 'Quota-stall deferrals / day', before: '38', after: '12', delta: '-68%', good: true, beforePct: 88, afterPct: 28 },
        { label: 'Overnight waiting share', before: '31.3%', after: '14.8%', delta: '-53%', good: true, beforePct: 74, afterPct: 35 },
        { label: 'Claude weekly usage', before: '11%', after: '23%', delta: '+12 pp', good: true, beforePct: 22, afterPct: 46 },
      ],
      stewardNote: 'Clear net win: stall waits dropped by two-thirds while Claude headroom remains healthy at 23%. Keep G4 @ v2.',
      stewardAction: 'Confirm & lock G4 v2',
    },
    {
      id: 'CH-AGT-25',
      kind: 'Prompt / Skill',
      kindTone: 'info',
      targetKey: 'prompt-brief-check',
      targetTitle: 'prompt-brief-check (Intake skill)',
      fromVer: 'v6',
      toVer: 'v7',
      date: '08 Dec 2026, 19:40 UTC',
      author: 'Mara (Architecture lead)',
      verdict: 'effective',
      verdictLabel: 'Effective',
      summary: 'Added mandatory open-dependency & scope verification before moving cards from Backlog to Ready.',
      diff: [
        '+ Verify every predecessor card is merged or archived before Ready',
        '+ Require explicit linked document version (e.g. AGT-W3473@v4) in brief',
      ],
      blastRadius: [
        { type: 'Cards', key: '69 runs', label: '69 task dispatches executed under v7', synced: true },
        { type: 'Skill', key: 'task-api@v3', label: 'Task API intake validation updated', synced: true },
      ],
      metrics: [
        { label: 'Pick-reverted-no-run rate', before: '19%', after: '4%', delta: '-79%', good: true, beforePct: 78, afterPct: 16 },
        { label: 'Wasted setup tokens / day', before: '180m', after: '34m', delta: '-81%', good: true, beforePct: 82, afterPct: 15 },
        { label: 'Planning dwell time', before: '6.2 h', after: '8.3 h', delta: '+2.1 h', good: true, beforePct: 45, afterPct: 60 },
      ],
      stewardNote: 'Small +2.1 h planning investment eliminated almost all wasted runner pickups. High leverage.',
      stewardAction: 'Mark benchmark baseline',
    },
    {
      id: 'CH-AGT-24',
      kind: 'Document',
      kindTone: 'warn',
      targetKey: 'AGT-W3473',
      targetTitle: 'AGT-W3473 · Team members and agent roles',
      fromVer: 'v3',
      toVer: 'v4',
      date: '07 Dec 2026, 11:05 UTC',
      author: 'Morgan (Lead)',
      verdict: 'drift',
      verdictLabel: 'Version drift (2)',
      summary: 'Separated Second opinion advisory remit from line approval and added Ellis (Organisation) role.',
      diff: [
        '+ Add Ellis (Organisation) role (monitors team/doc/goal changes & outcomes)',
        '~ Clarify Second opinion has dissent right without blocking emergency hotfixes',
      ],
      blastRadius: [
        { type: 'Team', key: 'org-steward@v1', label: 'New role created in Organization chart', synced: true },
        { type: 'Decisions', key: 'DEC-AGT-101 / DEC-AGT-095', label: '2 historical decisions remain pinned to AGT-W3473@v3', synced: true },
        { type: 'Cards', key: 'AGT-3383, AGT-4779', label: '2 open cards still reference AGT-W3473@v3', synced: false },
      ],
      metrics: [
        { label: 'Decision ambiguity escalations', before: '7 / wk', after: '2 / wk', delta: '-71%', good: true, beforePct: 75, afterPct: 22 },
        { label: 'Open cards on stale doc ver', before: '0', after: '2', delta: 'Needs sync', good: false, beforePct: 0, afterPct: 35 },
      ],
      stewardNote: '2 open cards (AGT-3383, AGT-4779) were briefed against v3 before the charter split. Re-bind them to v4 before dispatch.',
      stewardAction: 'Re-bind 2 drifting cards to v4',
    },
  ],

  // Historical decisions with explicit immutable version pins!
  decisionRecords: [
    {
      id: 'DEC-AGT-098', date: '10 Dec, 08:15 UTC', title: 'Tighten Quinn (Quality lead) review gate for visual regressions',
      outcome: 'Approved', actor: 'Owner',
      pins: [
        { kind: 'Team', ref: 'Quinn @ v6', current: 'v3', stale: false },
        { kind: 'Goal', ref: 'G2 @ v2', current: 'v2', stale: false },
        { kind: 'Doc', ref: 'AGT-W3473 @ v4', current: 'v4', stale: false },
      ],
      impactLink: 'CH-AGT-28',
    },
    {
      id: 'DEC-AGT-095', date: '06 Dec, 16:40 UTC', title: 'Adopt studio-op as sole operator CLI over private scripts',
      outcome: 'Approved', actor: 'Owner',
      pins: [
        { kind: 'Doc', ref: 'AGT-W3466 @ v2', current: 'v3', stale: true },
        { kind: 'Team', ref: 'Morgan (Lead) @ v2', current: 'v3', stale: true },
        { kind: 'Prompt', ref: 'operator-skill @ v2', current: 'v2', stale: false },
      ],
      impactLink: 'CH-AGT-24',
    },
    {
      id: 'DEC-AGT-101', date: '04 Dec, 11:20 UTC', title: 'Keep five canonical document classes (Plan, Decision, Research, Guide, Story)',
      outcome: 'Amended', actor: 'Owner',
      pins: [
        { kind: 'Doc', ref: 'AGT-W3473 @ v3', current: 'v4', stale: true },
        { kind: 'Goal', ref: 'G4 @ v1', current: 'v2', stale: true },
        { kind: 'Prompt', ref: 'prompt-brief-check @ v6', current: 'v7', stale: true },
      ],
      impactLink: 'CH-AGT-25',
    },
  ],

  // Extended Org Chart with versions + the new Ellis (Organisation) role!
  orgNodesInc2: [
    {
      id: 'owner', version: 'v2', x: 255, y: 18, scope: 'Installation', actor: 'Human',
      title: 'Owner', remit: 'Sets hard limits, holds second-factor authority and approves product decisions.',
      reportsTo: null, advises: [], directReports: ['chief-of-staff'],
      rights: ['Hard limits & security policy', 'T2 step-up & kill switch', 'Dossier & decision acceptance'],
      changeImpact: { cards: 160, roles: 6, goals: 9, note: 'Changes to Owner limits cascade to all workspace guardrails.' },
    },
    {
      id: 'chief-of-staff', version: 'v3', x: 255, y: 158, scope: 'Installation', actor: 'Team member',
      title: 'Morgan (Lead)', remit: 'Decides within limits set by Owner. Coordinates leads and escalates exceptions.',
      reportsTo: 'owner', advises: [], directReports: ['agt-lead', 'quality-lead', 'cost-controller'],
      rights: ['Cross-project priority routing', 'Escalation triage', 'Weekly executive briefings'],
      changeImpact: { cards: 42, roles: 3, goals: 5, note: 'Altering triage remit affects Escalated routing across all 13 projects.' },
    },
    {
      id: 'org-steward', version: 'v1', x: 10, y: 158, scope: 'Installation', actor: 'Department', isNew: true,
      title: 'Ellis (Organisation)', remit: 'Monitors changes to team members, goals, prompts & docs; measures before/after impact.',
      reportsTo: null, advises: ['chief-of-staff'], directReports: [],
      rights: ['Track version drift across all artifacts', 'Publish before/after impact verdicts', 'Flag unintended team-change side effects'],
      changeImpact: { cards: 0, roles: 6, goals: 9, note: 'Advisory monitor: watches all 4 change classes without blocking execution.' },
    },
    {
      id: 'second-opinion', version: 'v2', x: 505, y: 158, scope: 'Installation', actor: 'Advisory',
      title: 'Second opinion', remit: 'Independent architectural & risk review advising Morgan (Lead).',
      reportsTo: null, advises: ['chief-of-staff'], directReports: [],
      rights: ['Independent dissent record', 'Pre-release risk challenge'],
      changeImpact: { cards: 6, roles: 1, goals: 2, note: 'Changes alter high-risk review criteria on architecture decisions.' },
    },
    {
      id: 'agt-lead', version: 'v4', x: 24, y: 326, scope: 'Agent Studio (AGT)', actor: 'Team member',
      title: 'Mara (Architecture lead)', remit: 'Owns control plane, runner boundaries and release gates for AGT.',
      reportsTo: 'chief-of-staff', advises: [], directReports: [],
      rights: ['Merge gate dispatch', 'Architecture boundary checks'],
      changeImpact: { cards: 111, roles: 0, goals: 4, note: 'Directly governs 111 open AGT cards and prompt-brief-check v7.' },
    },
    {
      id: 'quality-lead', version: 'v3', x: 266, y: 326, scope: 'Installation', actor: 'Team member', recentlyChanged: 'CH-AGT-28',
      title: 'Quinn (Quality lead)', remit: 'Owns verification coverage, visual proof and review verdict standards.',
      reportsTo: 'chief-of-staff', advises: [], directReports: [],
      rights: ['Hold release on failed proof', 'Review criteria stewardship'],
      changeImpact: { cards: 46, roles: 1, goals: 2, note: 'Changed v2→v3 on 10 Dec: -80% false passes, +14 human review cards (see CH-AGT-28).' },
    },
    {
      id: 'cost-controller', version: 'v2', x: 508, y: 326, scope: 'Token Economy', actor: 'Team member', recentlyChanged: 'CH-AGT-27',
      title: 'Noa (Cost)', remit: 'Tracks quota utilization, token efficiency and routing ceilings.',
      reportsTo: 'chief-of-staff', advises: [], directReports: [],
      rights: ['Model tier routing advice', 'Quota saturation alerts'],
      changeImpact: { cards: 12, roles: 0, goals: 1, note: 'G4 v2 threshold cut quota deferrals by -68% (see CH-AGT-27).' },
    },
  ],

  // Version annotations per document & task
  docVersions: {
    'AGT-W3477': { ver: 'v2', drift: 0 },
    'AGT-W3476': { ver: 'v3', drift: 0 },
    'AGT-W3471': { ver: 'v1', drift: 0 },
    'AGT-W3473': { ver: 'v4', drift: 2 },
    'AGT-W3466': { ver: 'v3', drift: 1 },
    'AGT-W3474': { ver: 'v5', drift: 0 },
    'WEB-W8': { ver: 'v2', drift: 0 },
    'AGT-W6': { ver: 'v3', drift: 0 },
    'AGT-W14': { ver: 'v6', drift: 0 },
    'AGT-W61': { ver: 'v1', drift: 0 },
    'AGT-W26': { ver: 'v4', drift: 0 },
    'AGT-W36': { ver: 'v2', drift: 0 },
  },

  taskVersionPins: {
    'AGT-3384': ['AGT-W3473 @ v4', 'G4 @ v2', 'prompt-brief-check @ v7'],
    'AGT-4779': ['AGT-W3473 @ v3 (stale → v4)', 'G6 @ v1', 'prompt-brief-check @ v6 (stale → v7)'],
    'AGT-4778': ['Avery @ v3', 'AGT-W3474 @ v5', 'G4 @ v2', 'prompt-brief-check @ v7'],
    'AGT-3383': ['AGT-W3473 @ v3 (stale → v4)', 'Quinn (Quality lead) @ v2 (stale → v3)'],
    'AGT-4966': ['Quinn @ v6', 'G2 @ v2', 'prompt-review @ v4 (stale → v5)'],
    'AGT-4919': ['Avery @ v3', 'Quinn @ v6', 'prompt-brief-check @ v7'],
  },

  // Rich Handoff + Live Studio card telemetry (matched against Handoff reference & live task-card)
  taskTelemetry: {
    'AGT-3384': {
      ownerInitials: null, ownerFull: null,
      dossier: 'SM-13', decisionLink: null,
      tests: 'unreported', grade: null, commits: 0, rev: null,
      depsTotal: 3, depsOpen: 1, depsList: ['AGT-3383 (Escalated)', 'AGT-3381 (Archived)', 'AGT-3379 (Archived)'],
      tokens: '64k', updated: '4h', canPickNext: true,
      pipeDots: ['done', 'pending', 'pending', 'pending', 'pending'], pipeLabel: 'Ready · dep wait',
      delivery: null, reviewVerdict: null,
    },
    'AGT-4779': {
      ownerInitials: null, ownerFull: null,
      dossier: null, decisionLink: null,
      tests: 'unreported', grade: null, commits: 0, rev: null,
      depsTotal: 1, depsOpen: 1, depsList: ['AGT-4778 (In Progress)'],
      tokens: '42k', updated: '6h', canPickNext: true,
      pipeDots: ['done', 'pending', 'pending', 'pending', 'pending'], pipeLabel: 'Blocked by AGT-4778',
      delivery: null, reviewVerdict: null,
    },
    'SPA-91': {
      ownerInitials: 'NO', ownerFull: 'Noa (Cost)',
      dossier: 'Token Ledger', decisionLink: null,
      tests: 'unreported', grade: null, commits: 0, rev: null,
      depsTotal: 0, depsOpen: 0, depsList: [],
      tokens: '18k', updated: '2h', canPickNext: true,
      pipeDots: ['done', 'done', 'pending', 'pending', 'pending'], pipeLabel: 'Brief check ✓',
      delivery: null, reviewVerdict: null,
    },
    'AGT-4778': {
      ownerInitials: 'AV', ownerFull: 'Avery (Design lead)',
      dossier: 'Lineage', decisionLink: 'Place lineage beside the work',
      tests: 'unreported', grade: null, commits: 0, rev: null,
      depsTotal: 2, depsOpen: 1, depsList: ['AGT-4768 (Review)', 'AGT-4771 (Archived)'],
      tokens: '218k', updated: '18m', canPickNext: false, running: true,
      pipeDots: ['done', 'done', 'active', 'pending', 'pending'], pipeLabel: 'Prompt enrichment ✓',
      delivery: null, reviewVerdict: null,
    },
    'AGT-4141': {
      ownerInitials: 'RL', ownerFull: 'Release lead',
      dossier: 'Merge Gate', decisionLink: null,
      tests: 'running', grade: null, commits: 3, rev: 'c84d91a',
      depsTotal: 0, depsOpen: 0, depsList: [],
      tokens: '490k', updated: '9m', canPickNext: false, running: true,
      pipeDots: ['done', 'done', 'done', 'active', 'pending'], pipeLabel: 'Gate verification…',
      delivery: 'In integration', reviewVerdict: null,
    },
    'AGT-4912': {
      ownerInitials: 'MA', ownerFull: 'Mara (Architecture lead)',
      dossier: null, decisionLink: null,
      tests: 'proven', grade: 'A', commits: 2, rev: '7b19e04',
      depsTotal: 0, depsOpen: 0, depsList: [],
      tokens: '165k', updated: '31m', canPickNext: false,
      pipeDots: ['done', 'done', 'done', 'done', 'active'], pipeLabel: 'Remote build ✓',
      delivery: 'In integration', reviewVerdict: null,
    },
    'AGT-3383': {
      ownerInitials: null, ownerFull: null,
      dossier: 'SM-12', decisionLink: 'KMS vs host key placement',
      tests: 'unreported', grade: null, commits: 0, rev: null,
      depsTotal: 2, depsOpen: 0, depsList: ['AGT-3380 (Archived)', 'AGT-3378 (Archived)'],
      tokens: '310k', updated: '1h', canPickNext: false,
      pipeDots: ['done', 'done', 'warn', 'pending', 'pending'], pipeLabel: 'Needs decision',
      delivery: null, reviewVerdict: 'Needs input',
    },
    'AGT-4966': {
      ownerInitials: 'QU', ownerFull: 'Quinn (Quality lead)',
      dossier: null, decisionLink: 'Hold release e1aaf37af',
      tests: 'failed', grade: 'C', commits: 2, rev: 'e1aaf37',
      depsTotal: 1, depsOpen: 0, depsList: ['AGT-4961 (Archived)'],
      tokens: '840k', updated: '42m', canPickNext: false,
      pipeDots: ['done', 'done', 'done', 'fail', 'pending'], pipeLabel: 'Backend gate timeout',
      delivery: 'Release hold', reviewVerdict: 'Hold',
    },
    'AGT-4408': {
      ownerInitials: null, ownerFull: null,
      dossier: 'Slice H12', decisionLink: null,
      tests: 'failed', grade: null, commits: 1, rev: '5d22c18',
      depsTotal: 0, depsOpen: 0, depsList: [],
      tokens: '520k', updated: '3h', canPickNext: false,
      pipeDots: ['done', 'done', 'fail', 'pending', 'pending'], pipeLabel: 'SELinux mount error',
      delivery: null, reviewVerdict: 'Failed',
    },
    'SPA-86': {
      ownerInitials: 'NO', ownerFull: 'Noa (Cost)',
      dossier: 'Quota Gaps', decisionLink: 'Mark gap unknown vs interpolate',
      tests: 'proven', grade: 'B', commits: 1, rev: '3a90f12',
      depsTotal: 0, depsOpen: 0, depsList: [],
      tokens: '124k', updated: '2h', canPickNext: false,
      pipeDots: ['done', 'done', 'done', 'warn', 'pending'], pipeLabel: 'Review · decision',
      delivery: null, reviewVerdict: 'Needs decision',
    },
    'AGT-4919': {
      ownerInitials: 'AV', ownerFull: 'Avery (Design lead)',
      dossier: null, decisionLink: null,
      tests: 'proven', grade: 'A', commits: 4, rev: '89405c5',
      depsTotal: 0, depsOpen: 0, depsList: [],
      tokens: '295k', updated: '25m', canPickNext: false,
      pipeDots: ['done', 'done', 'done', 'done', 'done'], pipeLabel: 'Integration ✓',
      delivery: 'In release', reviewVerdict: 'Accept',
    },
    'SPB-121': {
      ownerInitials: 'QU', ownerFull: 'Quinn (Quality lead)',
      dossier: null, decisionLink: null,
      tests: 'proven', grade: 'A', commits: 2, rev: '4e11a8b',
      depsTotal: 0, depsOpen: 0, depsList: [],
      tokens: '96k', updated: '50m', canPickNext: false,
      pipeDots: ['done', 'done', 'done', 'done', 'done'], pipeLabel: 'Auto review ✓',
      delivery: 'In release', reviewVerdict: 'Accept',
    },
  },

  // Enriched Inc 2 Document Board covering all 5 canonical document types (Plan, Decision, Research, Guide, Story) + Unclassified
  // Exact R3 totals preserved: 151 total = 141 in lanes (0 + 48 + 46 + 29 + 18) + 10 ungrouped
  documentsInc2: {
    total: 151,
    inLanes: 141,
    ungrouped: 10,
    wikiWithPath: 141,
    wikiUnfiled: 1,
    wikiExternal: 9,
    typeTotals: { Plan: 64, Decision: 31, Research: 22, Guide: 19, Story: 11, Unclassified: 4 }, // 64+31+22+19+11+4 = 151 exact!
    lanes: [
      { id: 'draft', title: 'Draft', count: 0, dot: 'neutral', cards: [] },
      {
        id: 'proposed', title: 'Proposed', count: 48, dot: 'ok',
        cards: [
          { key: 'AGT-W3477', kind: 'Plan', title: 'Codex-only installation & provider routing fallback', done: 3, total: 4, ver: 'v2', drift: 0, openDecisions: 1, owner: 'Noa (Cost)', path: 'docs/plans/codex-only-installation.md', updated: '2h ago', summary: 'Defines Codex-first execution with automatic Claude fallback above 85% weekly quota.' },
          { key: 'AGT-W3476', kind: 'Decision', title: 'Execution patterns for Agent Studio control plane', done: 5, total: 7, ver: 'v3', drift: 0, openDecisions: 1, owner: 'Mara (Architecture lead)', path: 'docs/decisions/execution-patterns.md', updated: '4h ago', summary: 'Establishes remote container executor boundaries and deterministic verification receipts.' },
          { key: 'AGT-W3479', kind: 'Story', title: 'Operator handoff from failed verification run to clean release', done: 1, total: 4, ver: 'v1', drift: 0, openDecisions: 0, owner: 'Avery (Design lead)', path: 'docs/stories/operator-handoff-release.md', updated: '6h ago', summary: 'End-to-end user story for triaging escalated cards, reading review proof, and triggering follow-ups.' },
          { key: 'AGT-W3471', kind: 'Plan', title: 'Scoped operator sessions with hardware keys', done: 2, total: 5, ver: 'v1', drift: 0, openDecisions: 0, owner: 'Owner', path: 'docs/plans/scoped-operator-sessions.md', updated: '1d ago', summary: 'Step-up authentication and time-boxed T2 permissions for high-impact installation changes.' },
        ],
      },
      {
        id: 'delivery', title: 'In delivery', count: 46, dot: 'warn',
        cards: [
          { key: 'AGT-W3473', kind: 'Plan', title: 'Team members, agent roles and the Organisation department', done: 28, total: 31, ver: 'v4', drift: 2, openDecisions: 0, owner: 'Morgan (Lead)', path: 'docs/plans/global-personas.md', updated: '3h ago', summary: 'Separates Second opinion advisory dissent from line approval and introduces the Ellis (Organisation) (CH-AGT-24).' },
          { key: 'AGT-W3466', kind: 'Guide', title: 'Elevated operator session & studio-op CLI handbook', done: 10, total: 11, ver: 'v3', drift: 1, openDecisions: 0, owner: 'Mara (Architecture lead)', path: 'docs/guides/operator-cli-handbook.md', updated: '5h ago', summary: 'Canonical operator guide for studio-op board, decision, and log queries replacing private scripts.' },
          { key: 'AGT-W3474', kind: 'Plan', title: 'Model call ledger & per-decision token accounting', done: 17, total: 18, ver: 'v5', drift: 0, openDecisions: 0, owner: 'Noa (Cost)', path: 'docs/plans/model-call-ledger.md', updated: '9h ago', summary: 'Tracks autonomous team-member token spend and dollar attribution per decision and goal.' },
          { key: 'AGT-W3480', kind: 'Research', title: 'Population-scale cycle time & wait-queue bottleneck study', done: 4, total: 5, ver: 'v2', drift: 0, openDecisions: 1, owner: 'Ellis (Organisation)', path: 'docs/research/journey-wait-bottlenecks.md', updated: '1d ago', summary: 'Empirical quantile analysis across 684 recorded task journeys linking CH-AGT-25, 27/14 to median lead time.' },
        ],
      },
      {
        id: 'current', title: 'Current', count: 29, dot: 'ok',
        cards: [
          { key: 'AGT-W14', kind: 'Plan', title: 'Board status model and transition guarantees', done: 12, total: 12, ver: 'v6', drift: 0, openDecisions: 0, owner: 'Mara (Architecture lead)', path: 'docs/architecture/board-state-machine.md', updated: '2d ago', summary: 'Single source of truth for lane names, legal transitions, and R9 presentation invariants.' },
          { key: 'AGT-W6', kind: 'Decision', title: 'Execution model: container default & isolated worktrees', done: 5, total: 5, ver: 'v3', drift: 0, openDecisions: 0, owner: 'Owner', path: 'docs/decisions/container-default.md', updated: '3d ago', summary: 'All autonomous agent runs execute inside isolated container worktrees with zero host writes.' },
          { key: 'AGT-W21', kind: 'Guide', title: 'Style-Guide Hard Rules (R1–R9) & Light/Dark Parity', done: 9, total: 9, ver: 'v4', drift: 0, openDecisions: 0, owner: 'Avery (Design lead)', path: 'docs/quality/design/style-guide-hard-rules.md', updated: '2d ago', summary: 'Mandatory UI rules: zero colored left accent stripes, exact R3 sums, calm history, and full dark-mode support.' },
          { key: 'AGT-W19', kind: 'Story', title: 'Autonomous weekly team self-optimization loop', done: 6, total: 6, ver: 'v2', drift: 0, openDecisions: 0, owner: 'Morgan (Lead)', path: 'docs/stories/autonomous-team-loop.md', updated: '4d ago', summary: 'How team members monitor goals, adjust prompts/guardrails, and report outcomes to the Owner.' },
          { key: 'WEB-W8', kind: 'Unclassified', title: 'Website work: tasks, rules and decisions', done: 8, total: 8, ver: 'v2', drift: 0, openDecisions: 0, owner: 'Morgan (Lead)', path: 'docs/web/website-rules.md', updated: '5d ago', summary: 'Legacy cross-project website checklist awaiting classification into Guide or Plan.' },
        ],
      },
      {
        id: 'archived', title: 'Archived', count: 18, dot: 'neutral',
        cards: [
          { key: 'AGT-W61', kind: 'Research', title: 'App survey: visual findings & baseline audit (2026-07-11)', done: 4, total: 4, ver: 'v1', drift: 0, openDecisions: 0, owner: 'Avery (Design lead)', path: 'docs/research/app-survey-2026-07.md', updated: '8d ago', summary: 'Historical visual benchmark that motivated the flat operational Handoff card grammar.' },
          { key: 'AGT-W26', kind: 'Plan', title: 'Architecture and quality layer (v1 superseded)', done: 3, total: 3, ver: 'v4', drift: 0, openDecisions: 0, owner: 'Quinn (Quality lead)', path: 'docs/archive/architecture-quality-v1.md', updated: '10d ago', summary: 'Superseded by G2 visual proof coverage and CH-AGT-28 semantic review checklist.' },
          { key: 'AGT-W36', kind: 'Decision', title: 'Batch Gate: one full suite for a delivery wave', done: 6, total: 6, ver: 'v2', drift: 0, openDecisions: 0, owner: 'Quinn (Quality lead)', path: 'docs/archive/batch-gate-decision.md', updated: '11d ago', summary: 'Archived decision replaced by per-card remote verification + integration gate.' },
        ],
      },
    ],
  },

  // Rich Document Readership, Document-to-Document Relationships, Version History & Content
  docDetails: {
    'AGT-W3473': {
      agentRunReads: 31,
      readers: [
        { actor: 'Owner', role: 'Human', readVer: 'v4', when: 'Today 09:12', context: 'Approved CH-AGT-24 remit split (DEC-AGT-098)' },
        { actor: 'Morgan (Lead)', role: 'Team member', readVer: 'v4', when: 'Today 08:45', context: 'Author & daily triage routing' },
        { actor: 'Ellis (Organisation)', role: 'Department', readVer: 'v4', when: 'Today 08:20', context: 'Charter baseline & drift monitoring' },
        { actor: 'Quinn (Quality lead)', role: 'Team member', readVer: 'v4', when: 'Yesterday 18:10', context: 'Aligned review gate v3' },
        { actor: 'Mara (Architecture lead)', role: 'Team member', readVer: 'v3', when: '06 Dec 14:20', context: 'Last read before CH-AGT-24 split (stale)' },
        { actor: 'Second opinion', role: 'Advisory', readVer: 'v3', when: '05 Dec 11:05', context: 'Prior advisory remit (stale)' },
      ],
      docLinks: [
        { dir: 'out', rel: 'Depends on', target: 'AGT-W14', note: 'Maps team member rights onto legal board lane transitions' },
        { dir: 'out', rel: 'Governed by', target: 'AGT-W6', note: 'Applies container-isolation boundaries to team member runners' },
        { dir: 'in',  rel: 'Referenced by', target: 'AGT-W19', note: 'Weekly autonomous self-optimization loop uses Organisation remit' },
        { dir: 'in',  rel: 'Referenced by', target: 'AGT-W3466', note: 'Operator CLI permission scopes derive from agent roles' },
        { dir: 'out', rel: 'Related to', target: 'AGT-W3474', note: 'Links each team member to its per-decision token ledger' },
      ],
      goals: ['G1 · Autonomous Team Governance', 'G2 · Visual & Review Verification Coverage'],
      decisions: ['DEC-AGT-098', 'DEC-AGT-101'],
      cards: [
        { key: 'AGT-3384', pin: 'v4', stale: false },
        { key: 'AGT-3383', pin: 'v3', stale: true },
        { key: 'AGT-4779', pin: 'v3', stale: true },
      ],
      changeId: 'CH-AGT-24',
      history: [
        { ver: 'v4', date: '07 Dec 2026', author: 'Morgan (Lead)', summary: 'Added Ellis (Organisation) role; clarified Second opinion non-blocking dissent right.', chg: 'CH-AGT-24' },
        { ver: 'v3', date: '03 Dec 2026', author: 'Owner', summary: 'Split Quinn (Quality lead) and Mara (Architecture lead) approval scopes.' },
        { ver: 'v2', date: '26 Nov 2026', author: 'Morgan (Lead)', summary: 'Introduced Noa (Cost) quota guardrail mandate.' },
        { ver: 'v1', date: '18 Nov 2026', author: 'Owner', summary: 'Initial agent role catalogue and T2 step-up limits.' },
      ],
      sections: [
        { h: '1. Purpose & Authority Boundaries', p: 'Defines the canonical team roster, hard security limits reserved for the Human Owner, and delegated decision authority for autonomous operations across all 13 Studio projects.' },
        { h: '2. Ellis (Organisation) Mandate (Added in v4)', p: 'Watches every version bump across Team members, Goals, Prompts/Skills, and Documents. Measures before/after cycle time and quality outcomes, surfacing trade-offs and stale pins without blocking execution.' },
        { h: '3. Second Opinion Dissent Protocol', p: 'Second opinion records independent architectural dissent directly on Decision records and Dossiers, but cannot silently block emergency production hotfixes.' },
      ],
    },
    'AGT-W3466': {
      agentRunReads: 19,
      readers: [
        { actor: 'Mara (Architecture lead)', role: 'Team member', readVer: 'v3', when: 'Today 10:02', context: 'Maintainer of studio-op contract' },
        { actor: 'Owner', role: 'Human', readVer: 'v3', when: 'Yesterday 19:30', context: 'Verified elevated terminal workflow' },
        { actor: 'Morgan (Lead)', role: 'Team member', readVer: 'v3', when: 'Yesterday 15:10', context: 'Adopted in DEC-AGT-095' },
        { actor: 'Noa (Cost)', role: 'Team member', readVer: 'v2', when: '05 Dec 13:15', context: 'Still referencing pre-v3 CLI flags (stale)' },
      ],
      docLinks: [
        { dir: 'out', rel: 'Depends on', target: 'AGT-W3473', note: 'Inherits Owner vs team member step-up scopes' },
        { dir: 'out', rel: 'Depends on', target: 'AGT-W3471', note: 'Hardware-key T2 verification for destructive CLI actions' },
        { dir: 'in',  rel: 'Referenced by', target: 'AGT-W3479', note: 'Operator handoff story executes via studio-op' },
      ],
      goals: ['G1 · Autonomous Team Governance'],
      decisions: ['DEC-AGT-095'],
      cards: [
        { key: 'AGT-4141', pin: 'v3', stale: false },
        { key: 'AGT-4778', pin: 'v2', stale: true },
      ],
      history: [
        { ver: 'v3', date: '08 Dec 2026', author: 'Mara (Architecture lead)', summary: 'Standardized JSON exit contract and deprecated ad-hoc operator scripts.' },
        { ver: 'v2', date: '04 Dec 2026', author: 'Mara (Architecture lead)', summary: 'Added board working-set and decision query subcommands.' },
        { ver: 'v1', date: '24 Nov 2026', author: 'Owner', summary: 'Initial terminal session elevation spec.' },
      ],
      sections: [
        { h: '1. Canonical Operator CLI', p: 'All programmatic inspection of boards, logs, and decisions runs exclusively through studio-op with scoped tokens and deterministic JSON output.' },
        { h: '2. Step-Up Verification', p: 'Destructive installation mutations require hardware-key step-up confirmation logged to the immutable operator audit trail.' },
      ],
    },
    'AGT-W3477': {
      agentRunReads: 14,
      readers: [
        { actor: 'Noa (Cost)', role: 'Team member', readVer: 'v2', when: 'Today 11:05', context: 'Primary author & quota steward (G4@v2)' },
        { actor: 'Owner', role: 'Human', readVer: 'v2', when: 'Yesterday 14:25', context: 'Reviewed 85% Codex fallback policy' },
        { actor: 'Mara (Architecture lead)', role: 'Team member', readVer: 'v2', when: 'Yesterday 15:00', context: 'Verified runner routing config' },
        { actor: 'Ellis (Organisation)', role: 'Department', readVer: 'v2', when: 'Today 07:30', context: 'Confirmed -68% stall drop (CH-AGT-27)' },
      ],
      docLinks: [
        { dir: 'out', rel: 'Depends on', target: 'AGT-W3474', note: 'Uses hourly model call ledger to detect 85% saturation' },
        { dir: 'out', rel: 'Related to', target: 'AGT-W3476', note: 'Defines provider adapter routing inside control plane' },
        { dir: 'in',  rel: 'Referenced by', target: 'AGT-W3480', note: 'Queue bottleneck study measures CH-AGT-27 impact' },
      ],
      goals: ['G4 · Cost & Quota Guardrail'],
      decisions: ['DEC-AGT-095'],
      cards: [
        { key: 'SPA-91', pin: 'v2', stale: false },
        { key: 'SPA-86', pin: 'v2', stale: false },
      ],
      changeId: 'CH-AGT-27',
      history: [
        { ver: 'v2', date: '09 Dec 2026', author: 'Noa (Cost)', summary: 'Lowered fallback threshold from 90% to 85% weekly Codex quota (CH-AGT-27).', chg: 'CH-AGT-27' },
        { ver: 'v1', date: '01 Dec 2026', author: 'Noa (Cost)', summary: 'Initial Codex-primary routing plan.' },
      ],
      sections: [
        { h: '1. Provider Routing Policy', p: 'Routes primary engineering runs to Codex while automatically spilling over to Claude at >= 85% weekly Codex quota to eliminate overnight queue stalls.' },
        { h: '2. Measured Telemetry (G4 @ v2)', p: 'Quota-stall deferrals fell from 38/day to 12/day (-68%) while Claude weekly headroom remains healthy at 23%.' },
      ],
    },
    'AGT-W3476': {
      agentRunReads: 27,
      readers: [
        { actor: 'Mara (Architecture lead)', role: 'Team member', readVer: 'v3', when: 'Today 09:40', context: 'Author & architecture owner' },
        { actor: 'Quinn (Quality lead)', role: 'Team member', readVer: 'v3', when: 'Yesterday 17:15', context: 'Aligned remote verification contract' },
        { actor: 'Second opinion', role: 'Advisory', readVer: 'v3', when: 'Yesterday 13:50', context: 'Completed architecture risk review' },
        { actor: 'Owner', role: 'Human', readVer: 'v2', when: '05 Dec 18:10', context: 'Pending sign-off on v3 executor split (stale)' },
      ],
      docLinks: [
        { dir: 'out', rel: 'Depends on', target: 'AGT-W6', note: 'Builds on container-default isolation guarantee' },
        { dir: 'out', rel: 'Supersedes', target: 'AGT-W36', note: 'Replaces wave batch-gate with per-card verification' },
        { dir: 'in',  rel: 'Referenced by', target: 'AGT-W3477', note: 'Provider routing plugs into execution pattern contract' },
        { dir: 'in',  rel: 'Referenced by', target: 'AGT-W3479', note: 'Handoff story relies on verification receipts' },
      ],
      goals: ['G2 · Visual & Review Verification Coverage'],
      decisions: ['DEC-AGT-098'],
      cards: [
        { key: 'AGT-4141', pin: 'v3', stale: false },
        { key: 'AGT-4408', pin: 'v3', stale: false },
        { key: 'AGT-4966', pin: 'v3', stale: false },
      ],
      history: [
        { ver: 'v3', date: '09 Dec 2026', author: 'Mara (Architecture lead)', summary: 'Formalized per-card remote verification receipt and SELinux mount contract.' },
        { ver: 'v2', date: '02 Dec 2026', author: 'Mara (Architecture lead)', summary: 'Separated control plane from container runner hosts.' },
        { ver: 'v1', date: '20 Nov 2026', author: 'Owner', summary: 'Initial execution pattern options.' },
      ],
      sections: [
        { h: '1. Control Plane vs Executor Boundary', p: 'Control plane schedules and audits transitions; isolated container executors run agent loops and return signed verification receipts.' },
        { h: '2. Deterministic Verification Gate', p: 'No card may enter Integration or Human Review without an attached test + visual verification receipt from the remote executor.' },
      ],
    },
    'AGT-W21': {
      agentRunReads: 44,
      readers: [
        { actor: 'Avery (Design lead)', role: 'Team member', readVer: 'v4', when: 'Today 11:20', context: 'Custodian of R1–R9 hard rules' },
        { actor: 'Quinn (Quality lead)', role: 'Team member', readVer: 'v4', when: 'Today 09:05', context: 'Enforced in semantic review rubric (CH-AGT-28)' },
        { actor: 'Mara (Architecture lead)', role: 'Team member', readVer: 'v4', when: 'Yesterday 16:45', context: 'Automated R9 checks in lint:structure' },
        { actor: 'Owner', role: 'Human', readVer: 'v4', when: 'Yesterday 10:30', context: 'Approved flat Handoff card standard' },
      ],
      docLinks: [
        { dir: 'out', rel: 'Supersedes', target: 'AGT-W61', note: 'Codifies baseline visual survey into hard rules R1–R9' },
        { dir: 'out', rel: 'Depends on', target: 'AGT-W14', note: 'R9 binds every lane badge to one canonical state source' },
        { dir: 'in',  rel: 'Governed by', target: 'AGT-W3479', note: 'Handoff UI must pass R1–R9 in light and dark themes' },
      ],
      goals: ['G2 · Visual & Review Verification Coverage'],
      decisions: ['DEC-AGT-098'],
      cards: [
        { key: 'AGT-4778', pin: 'v4', stale: false },
        { key: 'AGT-4919', pin: 'v4', stale: false },
      ],
      history: [
        { ver: 'v4', date: '10 Dec 2026', author: 'Avery (Design lead)', summary: 'Tightened R1 (zero colored left stripes) and R7 (flat operational Handoff grammar).' },
        { ver: 'v3', date: '04 Dec 2026', author: 'Avery (Design lead)', summary: 'Added R5 dark-theme & prefers-reduced-motion parity rule.' },
      ],
      sections: [
        { h: '1. Core Visual Rules (R1–R9)', p: 'Zero colored left accent stripes (R1), full-bleed operational surfaces (R2), exact sum reconciliation (R3), calm history vs acute signals (R4), and light/dark parity (R5).' },
        { h: '2. Operational Density (R7–R9)', p: 'No repeated implied timestamps, keyboard-scrollable drawers, and one canonical name and tone per lane.' },
      ],
    },
    'AGT-W3480': {
      agentRunReads: 12,
      readers: [
        { actor: 'Ellis (Organisation)', role: 'Department', readVer: 'v2', when: 'Today 11:45', context: 'Primary analyst of 684-card population' },
        { actor: 'Morgan (Lead)', role: 'Team member', readVer: 'v2', when: 'Today 10:15', context: 'Reviewing Human Review bottleneck (+47% wait)' },
        { actor: 'Quinn (Quality lead)', role: 'Team member', readVer: 'v2', when: 'Today 09:50', context: 'Evaluating CH-AGT-28 visual-diff threshold' },
        { actor: 'Owner', role: 'Human', readVer: 'v1', when: '09 Dec 12:00', context: 'Unread v2 CH-AGT-28 quantile update (stale)' },
      ],
      docLinks: [
        { dir: 'out', rel: 'Depends on', target: 'AGT-W3477', note: 'Measures before/after queue drop from CH-AGT-27' },
        { dir: 'out', rel: 'Related to', target: 'AGT-W3474', note: 'Correlates cycle-time loops with token spend' },
        { dir: 'in',  rel: 'Referenced by', target: 'AGT-W19', note: 'Feeds weekly autonomous team optimization loop' },
      ],
      goals: ['G2 · Visual & Review Verification Coverage', 'G4 · Cost & Quota Guardrail'],
      decisions: ['DEC-AGT-098'],
      cards: [
        { key: 'AGT-4966', pin: 'v2', stale: false },
        { key: 'SPB-121', pin: 'v2', stale: false },
      ],
      changeId: 'CH-AGT-28',
      history: [
        { ver: 'v2', date: '11 Dec 2026', author: 'Ellis (Organisation)', summary: 'Added 684-card population quantile analysis & CH-AGT-28 Human Review bottleneck.' },
        { ver: 'v1', date: '08 Dec 2026', author: 'Ellis (Organisation)', summary: 'Baseline cycle-time & wait-share measurement.' },
      ],
      sections: [
        { h: '1. Population Findings (N = 684)', p: 'Typical median journey is 40.7 h (Active 3.7 h vs Wait 37.3 h, Flow Efficiency 8.6%). Human Review alone accounts for 41% of median dwell time.' },
        { h: '2. Causal Version Correlation', p: 'CH-AGT-25 & CH-AGT-27 reduced median lead time by -9.2 h overall, while CH-AGT-28 cut escaped defects by -80% at the cost of +47% human review queue wait.' },
      ],
    },
  },
};
