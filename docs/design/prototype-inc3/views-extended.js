// ============================================================================
// Shared Interactive Extended Views for Complete Navigation Parity (Inc 1 & 2)
// Every sidebar view and sub-tab is genuinely interactive (no dead buttons!).
// ============================================================================

window.STUDIO_EXTENDED_VIEWS = (function () {
  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  const extState = {
    chatTab: 'active',
    activeChatId: 'c1',
    goalTab: 'lineage',          // lineage | canvas | board
    goalSelectedId: 'G2',
    canvasMode: 'conceptual',    // conceptual (1: Organisation) | flow (2: Im Flow)
    canvasFocusId: 'G2',         // selected node id in conceptual or flow canvas
    canvasGoalFilter: 'all',     // all | G1 | G2 | G4
    flowDayFilter: 'all',        // all | 07 Dec | 08 Dec | 09 Dec | 10 Dec | 11 Dec
    canvasZoom: 1,
    instrKind: 'all',
    instrQuery: '',
    devTab: 'overview',
    delTab: 'environments',
    opsTab: 'overview',
    // Role Catalogue (reusable versioned blueprints) & Role Assignments (concrete Scope x Actor bindings)
    teamActivityView: 'all',     // all (Gesamtliste) | member (Einzelansicht)
    teamActivityMember: 'quality-lead',
    teamSizeFilter: 'all',       // all | major | minor
    teamTypeFilter: 'all',       // all | decision | action | tuning | escalation
    teamRange: '24h',            // 24h | 7d
    selectedDecisionId: null,
    catFilter: 'all',
    assignScopeFilter: 'all',
    assignStatusFilter: 'all',
    assigningRoleId: null,
    editingAssignId: null,
    roleTemplates: [
      {
        id: 'tpl-eng-lead', title: 'Engineering Lead', ver: 'v4', category: 'Leadership',
        model: 'gpt-6.2-sol · high', prompt: 'prompt-brief-check@v7',
        remit: 'Owns architecture boundaries, merge gates and technical delivery throughput for an assigned project.',
        decides: ['Dispatch ready cards & merge-gate order', 'Approve technical refactors within ADR bounds'],
        escalates: ['Cross-project security boundary changes', 'Production release holds > 24h'],
      },
      {
        id: 'tpl-quality-lead', title: 'Quality Lead', ver: 'v3', category: 'Quality & Gate',
        model: 'claude-opus-5-5 · high', prompt: 'prompt-review@v5',
        remit: 'Owns verification coverage, visual proof standards and release-hold authority.',
        decides: ['Hold release on failed visual or semantic proof', 'Require follow-up review round'],
        escalates: ['Waiving red tests (Owner-only)', 'Changing product acceptance criteria'],
      },
      {
        id: 'tpl-steward', title: 'Ellis (Organisation)', ver: 'v1', category: 'Advisory & Monitor',
        model: 'claude-opus-5-5 · med', prompt: 'charter-org-steward@v1', isNew: true,
        remit: 'Monitors changes across team members, goals, prompts & documents; measures before/after impact.',
        decides: ['Flag version drift & trade-off alerts', 'Publish before/after impact verdicts'],
        escalates: ['Rolling back a team charter change', 'Blocking active card dispatch'],
      },
      {
        id: 'tpl-cost', title: 'Cost Controller', ver: 'v2', category: 'Advisory & Monitor',
        model: 'claude-sonnet-5-5 · med', prompt: 'G4@v2',
        remit: 'Tracks weekly quota utilization, token efficiency and automatic fallback ceilings.',
        decides: ['Recommend model-tier routing adjustments', 'Emit quota saturation warnings at 70%'],
        escalates: ['Changing installation spend caps (Owner-only)'],
      },
      {
        id: 'tpl-design', title: 'Design Lead', ver: 'v3', category: 'Quality & Gate',
        model: 'gpt-6.2-sol · med', prompt: 'prompt-coding-angular@v4',
        remit: 'Owns style-guide hard rules (R1–R9), card density and visual consistency.',
        decides: ['Enforce R1–R9 design checks in review', 'Approve prototype increments'],
        escalates: ['Amending non-negotiable hard rules'],
      },
      {
        id: 'tpl-second-opinion', title: 'Second Opinion Advisor', ver: 'v2', category: 'Advisory & Monitor',
        model: 'claude-opus-5-5 · high', prompt: 'charter-second-opinion@v2',
        remit: 'Provides independent architectural & risk dissent without blocking emergency hotfixes.',
        decides: ['Record formal dissent on high-risk changes'],
        escalates: ['Vetoing production promotion (advisory only)'],
      },
      {
        id: 'tpl-sec-auditor', title: 'Security & Release Auditor', ver: 'v1', category: 'Quality & Gate',
        model: 'claude-opus-5-5 · high', prompt: 'security-policy@v2',
        remit: 'Verifies tenant isolation, credential fencing (SM-1) and signed artifact promotion.',
        decides: ['Block unsigned artifacts or secret-shaped leaks'],
        escalates: ['Key rotation & break-glass approvals (Owner T2)'],
      },
    ],
    roleAssignments: [
      { id: 'asg-1', roleId: 'tpl-eng-lead', scope: 'AGT', scopeLabel: 'Agent Studio', actor: 'Mara (Architecture lead)', actorKind: 'Team member', pinnedVer: 'v4', chartNode: 'agt-lead' },
      { id: 'asg-2', roleId: 'tpl-quality-lead', scope: 'Installation', scopeLabel: 'Installation', actor: 'Quinn (Quality lead)', actorKind: 'Team member', pinnedVer: 'v3', chartNode: 'quality-lead' },
      { id: 'asg-3', roleId: 'tpl-steward', scope: 'Installation', scopeLabel: 'Installation', actor: 'Ellis (Organisation)', actorKind: 'Department', pinnedVer: 'v1', chartNode: 'org-steward' },
      { id: 'asg-4', roleId: 'tpl-cost', scope: 'TE', scopeLabel: 'Token Economy', actor: 'Noa (Cost)', actorKind: 'Team member', pinnedVer: 'v2', chartNode: 'cost-controller' },
      { id: 'asg-5', roleId: 'tpl-second-opinion', scope: 'Installation', scopeLabel: 'Installation', actor: 'Second opinion', actorKind: 'Advisory', pinnedVer: 'v2', chartNode: 'second-opinion' },
      { id: 'asg-6', roleId: 'tpl-design', scope: 'AGT', scopeLabel: 'Agent Studio', actor: 'Avery (Design lead)', actorKind: 'Team member', pinnedVer: 'v3', chartNode: 'agt-lead' },
      { id: 'asg-7', roleId: 'tpl-quality-lead', scope: 'TE', scopeLabel: 'Token Economy', actor: 'Quinn (Quality lead) · TE', actorKind: 'Team member', pinnedVer: 'v2', chartNode: 'quality-lead' },
      { id: 'asg-8', roleId: 'tpl-eng-lead', scope: 'QS', scopeLabel: 'Quality Studio', actor: 'QS engineering lead', actorKind: 'Team member', pinnedVer: 'v3', chartNode: 'agt-lead' },
      { id: 'asg-9', roleId: 'tpl-sec-auditor', scope: 'QS', scopeLabel: 'Quality Studio', actor: null, actorKind: 'Vacant', pinnedVer: null, chartNode: null },
    ],

    // Autonomous Team Activity, System Interactions & Per-Decision Token/Cost Telemetry
    teamProfiles: [
      {
        id: 'quality-lead', name: 'Quinn (Quality lead)', ver: 'v3', scope: 'Installation', status: 'Active', lastActive: '42m ago',
        dec24h: 14, major24h: 4, minor24h: 10, tokens24h: '5.8m', cost24h: 18.40, autonomousPct: 86,
        hourly: [1, 0, 2, 1, 0, 0, 1, 3, 2, 1, 2, 1],
        triggers: ['6× Gate / Review', '5× Visual sweep', '3× Escalation'],
        roiNote: 'Prevented 8 escaped regressions (-80% false passes); currently tuning visual threshold to cut +14 review queue.',
      },
      {
        id: 'chief-of-staff', name: 'Morgan (Lead)', ver: 'v3', scope: 'Installation', status: 'Active', lastActive: '18m ago',
        dec24h: 11, major24h: 3, minor24h: 8, tokens24h: '4.1m', cost24h: 14.90, autonomousPct: 91,
        hourly: [0, 1, 1, 0, 1, 1, 2, 1, 1, 2, 1, 0],
        triggers: ['5× Queue triage', '4× Cross-project route', '2× Briefing'],
        roiNote: 'Unblocked 9 stalled cards across 4 projects and surfaced 3 Owner-only decisions cleanly.',
      },
      {
        id: 'cost-controller', name: 'Noa (Cost)', ver: 'v2', scope: 'Token Economy', status: 'Active', lastActive: '25m ago',
        dec24h: 9, major24h: 2, minor24h: 7, tokens24h: '2.9m', cost24h: 9.10, autonomousPct: 100,
        hourly: [2, 1, 0, 0, 1, 0, 1, 1, 1, 0, 1, 1],
        triggers: ['5× Quota probe', '3× Tier fallback', '1× Guardrail G4'],
        roiNote: 'Spent $9.10 across 9 adjustments and eliminated ~$140/day in wasted quota-stall retries (-68% waits).',
      },
      {
        id: 'agt-lead', name: 'Mara (Architecture lead)', ver: 'v4', scope: 'Agent Studio', status: 'Active', lastActive: '9m ago',
        dec24h: 12, major24h: 3, minor24h: 9, tokens24h: '4.6m', cost24h: 15.20, autonomousPct: 92,
        hourly: [0, 0, 1, 1, 2, 1, 1, 2, 1, 1, 1, 1],
        triggers: ['6× Merge gate', '4× Brief check v7', '2× Re-scope'],
        roiNote: 'Cut reverted pickups by -79% via prompt-brief-check v7 and isolated slow backend gate fixture.',
      },
      {
        id: 'org-steward', name: 'Ellis (Organisation)', ver: 'v1', scope: 'Installation', status: 'Monitoring', lastActive: '12m ago',
        dec24h: 6, major24h: 2, minor24h: 4, tokens24h: '1.8m', cost24h: 5.40, autonomousPct: 100,
        hourly: [0, 1, 0, 0, 1, 0, 0, 1, 1, 1, 0, 1],
        triggers: ['3× Version diff', '2× Drift watch', '1× Trade-off alert'],
        roiNote: 'Caught CH-AGT-28 human-review queue spike within 4h and flagged 2 open cards drifting on AGT-W3473@v3.',
      },
      {
        id: 'second-opinion', name: 'Second opinion', ver: 'v2', scope: 'Installation', status: 'On demand', lastActive: '3h ago',
        dec24h: 2, major24h: 2, minor24h: 0, tokens24h: '1.1m', cost24h: 4.10, autonomousPct: 100,
        hourly: [0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0],
        triggers: ['2× High-risk dissent review'],
        roiNote: 'Challenged KMS key placement on SM-12 before coding started, avoiding costly rewrite.',
      },
    ],

    teamEvents: [
      {
        id: 'ACT-941', when: '11 Dec, 03:05 UTC', age: '42m', memberId: 'quality-lead', member: 'Quinn (Quality lead)', ver: 'v3',
        size: 'major', sizeLabel: 'Major', type: 'decision', typeLabel: 'Decision',
        trigger: 'Backend suite timeout (10m14s)',
        title: 'Held production release e1aaf37af & opened repair card AGT-4966',
        systemAction: 'POST /api/releases/e1aaf37af/hold · created AGT-4966 · notified Mara (Architecture lead)',
        tokens: '482k', inputTok: '340k (62% cached)', outputTok: '48k', thinkTok: '94k', calls: 7, duration: '44s', cost: 3.12,
        outcome: 'Prod stays healthy on 9b9c53b6', outcomeTone: 'warn',
        pins: ['Quinn @ v6', 'G2 @ v2', 'prompt-review @ v5'],
      },
      {
        id: 'ACT-940', when: '11 Dec, 02:48 UTC', age: '59m', memberId: 'agt-lead', member: 'Mara (Architecture lead)', ver: 'v4',
        size: 'minor', sizeLabel: 'Small', type: 'tuning', typeLabel: 'Tuning',
        trigger: 'AGT-4141 merge-gate latency > 10m',
        title: 'Split slow TransitionDecisionBoundaryTests fixture into dedicated gate shard',
        systemAction: 'PATCH /api/tasks/AGT-4141/route · updated gate shard config · re-queued verification',
        tokens: '118k', inputTok: '88k (71% cached)', outputTok: '14k', thinkTok: '16k', calls: 2, duration: '11s', cost: 0.68,
        outcome: 'Merge gate ETA -4.2m', outcomeTone: 'ok',
        pins: ['Mara (Architecture lead) @ v4', 'G3 @ v1'],
      },
      {
        id: 'ACT-939', when: '11 Dec, 02:35 UTC', age: '1h', memberId: 'org-steward', member: 'Ellis (Organisation)', ver: 'v1',
        size: 'major', sizeLabel: 'Major', type: 'action', typeLabel: 'Impact alert',
        trigger: '6h post-change telemetry sweep (CH-AGT-28)',
        title: 'Flagged CH-AGT-28 trade-off: -80% false passes vs. +44% Human Review queue',
        systemAction: 'POST /api/monitoring/verdicts/CH-AGT-28 · drafted prompt-review v5 threshold tuning proposal',
        tokens: '310k', inputTok: '230k (55% cached)', outputTok: '38k', thinkTok: '42k', calls: 5, duration: '29s', cost: 1.94,
        outcome: 'Tuning proposal ready', outcomeTone: 'info',
        pins: ['Ellis @ v1', 'Quinn @ v6', 'G2 @ v2'],
      },
      {
        id: 'ACT-938', when: '11 Dec, 02:12 UTC', age: '1h', memberId: 'chief-of-staff', member: 'Morgan (Lead)', ver: 'v3',
        size: 'minor', sizeLabel: 'Small', type: 'tuning', typeLabel: 'Triage',
        trigger: 'Queue priority imbalance across 13 projects',
        title: 'Promoted AGT-4778 to Ready #1 and deferred 3 low-impact website cards',
        systemAction: 'POST /api/board/top [AGT-4778] · updated queue order on AOW-16, AOW-18, AOW-19',
        tokens: '54k', inputTok: '41k (78% cached)', outputTok: '6k', thinkTok: '7k', calls: 2, duration: '6s', cost: 0.24,
        outcome: 'Critical path unblocked', outcomeTone: 'ok',
        pins: ['Morgan @ v3', 'AGT-W3473 @ v4'],
      },
      {
        id: 'ACT-937', when: '11 Dec, 01:40 UTC', age: '2h', memberId: 'cost-controller', member: 'Noa (Cost)', ver: 'v2',
        size: 'major', sizeLabel: 'Major', type: 'decision', typeLabel: 'Decision',
        trigger: 'Codex weekly allowance crossed 72% projection',
        title: 'Activated G4 @ v2 fallback threshold (90% → 85%) & shifted 4 review cards to Claude',
        systemAction: 'PATCH /api/settings/routing-fallback (85%) · re-routed SPB-121, SPA-86, SPA-91, AGT-4919',
        tokens: '264k', inputTok: '195k (64% cached)', outputTok: '29k', thinkTok: '40k', calls: 4, duration: '22s', cost: 1.58,
        outcome: 'Quota waits -68% (38→12/d)', outcomeTone: 'ok',
        pins: ['Noa (Cost) @ v2', 'G4 @ v2'],
      },
      {
        id: 'ACT-936', when: '10 Dec, 23:55 UTC', age: '3h', memberId: 'second-opinion', member: 'Second opinion', ver: 'v2',
        size: 'major', sizeLabel: 'Major', type: 'escalation', typeLabel: 'Dissent',
        trigger: 'High-risk security card SM-12 (AGT-3383)',
        title: 'Filed formal dissent on host-bound key storage & escalated KMS choice to Owner',
        systemAction: 'POST /api/tasks/AGT-3383/dissent · moved AGT-3383 → Escalated · linked DEC-AGT-119',
        tokens: '540k', inputTok: '380k (48% cached)', outputTok: '62k', thinkTok: '98k', calls: 6, duration: '52s', cost: 3.45,
        outcome: 'Awaiting Owner decision', outcomeTone: 'danger',
        pins: ['Second opinion @ v2', 'AGT-W3473 @ v4', 'G5 @ v1'],
      },
      {
        id: 'ACT-935', when: '10 Dec, 22:18 UTC', age: '5h', memberId: 'org-steward', member: 'Ellis (Organisation)', ver: 'v1',
        size: 'minor', sizeLabel: 'Small', type: 'action', typeLabel: 'Drift check',
        trigger: 'Document AGT-W3473 published as v4',
        title: 'Detected 2 open cards (AGT-3383, AGT-4779) still referencing AGT-W3473 @ v3',
        systemAction: 'TAG version-drift on AGT-3383, AGT-4779 · linked CH-AGT-24 sync action',
        tokens: '46k', inputTok: '38k (81% cached)', outputTok: '4k', thinkTok: '4k', calls: 1, duration: '5s', cost: 0.19,
        outcome: '2 drift badges surfaced', outcomeTone: 'warn',
        pins: ['Ellis @ v1', 'AGT-W3473 @ v4'],
      },
      {
        id: 'ACT-934', when: '10 Dec, 20:40 UTC', age: '6h', memberId: 'quality-lead', member: 'Quinn (Quality lead)', ver: 'v3',
        size: 'minor', sizeLabel: 'Small', type: 'tuning', typeLabel: 'Review',
        trigger: 'Integration green on AGT-4919',
        title: 'Verified visual proof & issued automated Accept verdict for AGT-4919',
        systemAction: 'POST /api/tasks/AGT-4919/verdict (accept, grade A) · moved → Human Review',
        tokens: '132k', inputTok: '104k (70% cached)', outputTok: '12k', thinkTok: '16k', calls: 3, duration: '14s', cost: 0.76,
        outcome: 'Ready for Owner accept', outcomeTone: 'ok',
        pins: ['Quinn @ v6', 'prompt-review @ v5'],
      },
      {
        id: 'ACT-933', when: '10 Dec, 18:10 UTC', age: '9h', memberId: 'cost-controller', member: 'Noa (Cost)', ver: 'v2',
        size: 'minor', sizeLabel: 'Small', type: 'tuning', typeLabel: 'Tuning',
        trigger: 'Routine token-efficiency audit',
        title: 'Downgraded 5 documentation-only cards from high to medium reasoning tier',
        systemAction: 'BATCH PATCH /api/tasks/*/thinking (high → medium) across 5 doc cards',
        tokens: '38k', inputTok: '30k (84% cached)', outputTok: '4k', thinkTok: '4k', calls: 1, duration: '4s', cost: 0.14,
        outcome: 'Est. -$4.80 saved / wave', outcomeTone: 'ok',
        pins: ['Noa (Cost) @ v2', 'G4 @ v2'],
      },
      {
        id: 'ACT-932', when: '10 Dec, 15:20 UTC', age: '12h', memberId: 'agt-lead', member: 'Mara (Architecture lead)', ver: 'v4',
        size: 'major', sizeLabel: 'Major', type: 'decision', typeLabel: 'Decision',
        trigger: '19% pick-reverted-no-run rate on Ready lane',
        title: 'Published prompt-brief-check @ v7 requiring mandatory dependency & doc-version pre-check',
        systemAction: 'PUBLISH instruction prompt-brief-check@v7 · rolled out to 13 projects (CH-AGT-25)',
        tokens: '395k', inputTok: '275k (59% cached)', outputTok: '54k', thinkTok: '66k', calls: 6, duration: '37s', cost: 2.48,
        outcome: 'Reverted picks -79%', outcomeTone: 'ok',
        pins: ['Mara (Architecture lead) @ v4', 'prompt-brief-check @ v7'],
      },
    ],
    chats: [
      {
        id: 'c1', status: 'active', scope: 'AGT-4966', actor: 'Quinn (Quality lead)', time: '11 Dec, 03:05 UTC',
        title: 'Backend verification timeout holding release e1aaf37af',
        messages: [
          { from: 'Quinn (Quality lead)', time: '11 Dec, 03:05 UTC', text: 'Full backend suite timed out at 10m14s on runner-01. Narrowed verification suite passed cleanly; waiting on gate decision.' },
          { from: 'Mara (Architecture lead)', time: '11 Dec, 03:18 UTC', text: 'Isolated slow test in TransitionDecisionBoundaryTests fixture setup. Re-run queued after AGT-4141.' },
        ],
      },
      {
        id: 'c2', status: 'active', scope: 'AGT-4778', actor: 'Avery (Design lead)', time: '10 Dec, 22:18 UTC',
        title: 'Lineage & Related panel contract across records',
        messages: [
          { from: 'Avery (Design lead)', time: '10 Dec, 22:18 UTC', text: 'Prompt enrichment passed. Confirmed R8 scroll containment and shared version pin chips across document, card, goal and team member surfaces.' },
        ],
      },
      {
        id: 'c3', status: 'active', scope: 'Token Economy', actor: 'Noa (Cost)', time: '10 Dec, 18:40 UTC',
        title: 'Quota fallback threshold dropped to 85% (G4 v2)',
        messages: [
          { from: 'Noa (Cost)', time: '10 Dec, 18:40 UTC', text: 'After updating G4 from v1 to v2, quota-stall deferrals fell from 38/day to 12/day while Claude weekly sits cleanly at 23%.' },
        ],
      },
      {
        id: 'c4', status: 'active', scope: 'Org & Team', actor: 'Morgan (Lead)', time: '10 Dec, 09:12 UTC',
        title: 'Weekly executive briefing & human review queue',
        messages: [
          { from: 'Morgan (Lead)', time: '10 Dec, 09:12 UTC', text: '46 cards awaiting Human Review across 5 projects; 12 escalated cards need Owner decision. Ellis (Organisation) flagged CH-AGT-28 trade-off.' },
        ],
      },
      {
        id: 'c5', status: 'draft', scope: 'AGT-4899', actor: 'Local operator', time: '11 Dec, 23:15 UTC',
        title: 'Draft: Consolidate tab accent tokens across Studio redesign',
        messages: [
          { from: 'Local operator', time: '11 Dec, 23:15 UTC', text: 'Draft note: Unify terracotta underline across Insights, Decisions, Team, Documents and Wiki.' },
        ],
      },
      {
        id: 'c6', status: 'archived', scope: 'AGT-4847', actor: 'Avery (Design lead)', time: '08 Dec, 15:02 UTC',
        title: 'Archived: Enforce R9 single lane-presentation source',
        messages: [
          { from: 'Avery (Design lead)', time: '08 Dec, 15:02 UTC', text: 'Merged and verified in production revision 9b9c53b6. Zero lint:structure violations.' },
        ],
      },
    ],
  };

  const GOALS = [
    {
      id: 'G1', ver: 'v2', kind: 'Guardrail', state: 'Active', title: 'Control plane durability & zero orphaned runs',
      owner: 'Mara (Architecture lead)', ownerId: 'agt-lead', threshold: '0 orphaned runs / restart',
      status: 'Green', statusTone: 'ok', trend: 'Ambiguity escalations -71%', spend24h: '$11.40',
      decisions: ['CH-AGT-24 (AGT-W3473 v4)', 'DEC-AGT-095 (studio-op CLI)', 'ACT-936 ($3.45)'],
      cards: ['AGT-3383 (Escalated)', 'AGT-3384 (Ready)', 'AGT-4912 (Post Proc)'],
      reports: ['RPT-4 · Organisation charter v4'],
    },
    {
      id: 'G2', ver: 'v2', kind: 'Guardrail', state: 'Active', title: 'Visual & semantic review verification coverage',
      owner: 'Quinn (Quality lead)', ownerId: 'quality-lead', threshold: '100% UI cards with proof',
      status: 'Trade-off (CH-AGT-28)', statusTone: 'warn', trend: 'False passes 10→2 (-80%) · Queue +14', spend24h: '$21.52',
      decisions: ['DEC-AGT-098 (Tighten gate)', 'CH-AGT-28 (Quinn v6)', 'ACT-941 ($3.12)', 'ACT-939 ($1.94)'],
      cards: ['AGT-4966 (Release hold)', 'AGT-4919 (Human Review)', 'SPB-121 (Human Review)'],
      reports: ['RPT-1 · AGT-4776 review miss', 'RPT-3 · Narrower test selection'],
    },
    {
      id: 'G3', ver: 'v1', kind: 'Guardrail', state: 'Active', title: 'Remote-only builds & exact-commit artifact promotion',
      owner: 'Mara (Architecture lead)', ownerId: 'agt-lead', threshold: '0 local source builds',
      status: 'Effective (CH-AGT-25)', statusTone: 'ok', trend: 'Reverted picks 19%→4% (-79%)', spend24h: '$8.90',
      decisions: ['CH-AGT-25 (brief-check v7)', 'ACT-940 ($0.68)', 'ACT-932 ($2.48)'],
      cards: ['AGT-4141 (Post Proc)', 'AGT-4408 (Escalated)'],
      reports: ['RPT-3 · Narrower test selection'],
    },
    {
      id: 'G4', ver: 'v2', kind: 'Guardrail', state: 'Active', title: 'Cost, token & weekly quota ceiling with auto-fallback',
      owner: 'Noa (Cost)', ownerId: 'cost-controller', threshold: 'Fallback >= 85% weekly',
      status: 'Effective (CH-AGT-27)', statusTone: 'ok', trend: 'Quota waits 38→12/d (-68%)', spend24h: '$9.10',
      decisions: ['CH-AGT-27 (G4 v1→v2 · 85%)', 'ACT-937 ($1.58)', 'ACT-933 ($0.14)'],
      cards: ['SPA-86 (Escalated)', 'SPA-91 (Ready)', 'AGT-4778 (In Progress)'],
      reports: ['RPT-2 · 31.3% overnight waiting'],
    },
    {
      id: 'G5', ver: 'v1', kind: 'Guardrail', state: 'Active', title: 'Operator credential fencing & zero secret leakage',
      owner: 'Owner', ownerId: 'owner', threshold: '0 raw token prints',
      status: 'Green', statusTone: 'ok', trend: '100% fenced routes verified', spend24h: '$3.45',
      decisions: ['DEC-AGT-095 (studio-op OA-D4)', 'ACT-936 (SM-12 dissent)'],
      cards: ['AGT-3383 (Escalated)', 'AGT-3384 (Ready)'],
      reports: ['RPT-5 · Security model SM-1 audit'],
    },
    {
      id: 'G6', ver: 'v1', kind: 'Guardrail', state: 'Active', title: 'Fast board & card-switch interaction latency',
      owner: 'Avery (Design lead)', ownerId: 'agt-lead', threshold: 'p50 < 120 ms local',
      status: 'Measured (84 ms)', statusTone: 'ok', trend: 'Card switch p50: 84 ms', spend24h: '$2.10',
      decisions: ['ACT-938 (Promote AGT-4778)'],
      cards: ['AGT-4778 (In Progress)', 'AGT-4779 (Ready)'],
      reports: ['RPT-6 · Card-switch benchmark'],
    },
    {
      id: 'G7', ver: 'v1', kind: 'Guardrail', state: 'Proposed', title: 'Bounded drive-to-conclusion escalation on busy worktrees',
      owner: 'Mara (Architecture lead)', ownerId: 'agt-lead', threshold: '<= 5 attempts then gate',
      status: 'Green', statusTone: 'ok', trend: '0 infinite retry loops', spend24h: '$0.80',
      decisions: ['CH-AGT-25 (Intake dep check)'],
      cards: ['AGT-4408 (Escalated)'],
      reports: ['RPT-3 · Narrower test selection'],
    },
    {
      id: 'G8', ver: 'v1', kind: 'Guardrail', state: 'Proposed', title: 'One lane name & one tone from single source (R9)',
      owner: 'Avery (Design lead)', ownerId: 'agt-lead', threshold: '0 lint:structure hits',
      status: 'Green', statusTone: 'ok', trend: '0 hard-coded lane strings', spend24h: '$0.40',
      decisions: ['DEC-AGT-101 (Canonical classes)'],
      cards: ['AGT-4779 (Ready)'],
      reports: ['RPT-6 · Style-guide audit'],
    },
    {
      id: 'O1', ver: 'v1', kind: 'Outcome', state: 'Active', title: 'Transparent API-equivalent pricing across model call ledger',
      owner: 'Noa (Cost)', ownerId: 'cost-controller', threshold: '100% calls priced',
      status: 'Active', statusTone: 'info', trend: '20,454 calls priced', spend24h: '$1.90',
      decisions: ['CH-AGT-27 (G4 pricing link)'],
      cards: ['AGT-4778 (In Progress)', 'SPA-91 (Ready)'],
      reports: ['RPT-2 · 31.3% overnight waiting'],
    },
  ];

  // Unified System Canvas Data (Mode 1: Konzeptionell Organisation + Mode 2: Im Flow Evolution)
  const CANVAS_CONCEPTUAL = {
    columns: [
      { id: 'goals', label: '1 · Goals', sub: 'Target state & guardrails' },
      { id: 'teams', label: '2 · Teams', sub: 'Autonomous roles' },
      { id: 'decisions', label: '3 · Decisions', sub: 'Versioned choices & cost' },
      { id: 'cards', label: '4 · Cards', sub: 'Active execution work' },
      { id: 'reports', label: '5 · Reports', sub: 'Evidence & briefings' },
    ],
    nodes: [
      // Col 0: Goals
      { id: 'G2', col: 0, goal: 'G2', kind: 'Goal', ver: 'v2', title: 'G2 · Visual & Review Quality', meta: 'False passes -80% · Queue +14', tone: 'warn' },
      { id: 'G4', col: 0, goal: 'G4', kind: 'Goal', ver: 'v2', title: 'G4 · Cost & Quota Ceiling', meta: 'Fallback 85% · Waits -68%', tone: 'ok' },
      { id: 'G1', col: 0, goal: 'G1', kind: 'Goal', ver: 'v2', title: 'G1 · Control Plane & Org', meta: '0 orphaned runs · -71% ambiguity', tone: 'ok' },
      { id: 'G3', col: 0, goal: 'G3', kind: 'Goal', ver: 'v1', title: 'G3 · Remote Gate Delivery', meta: 'Reverted picks -79%', tone: 'ok' },
      // Col 1: Teams
      { id: 'T-QL', col: 1, goal: 'G2', kind: 'Team', ver: 'v3', title: 'Quinn (Quality lead)', meta: '14 dec · $18.40 / 24h', tone: 'warn' },
      { id: 'T-CC', col: 1, goal: 'G4', kind: 'Team', ver: 'v2', title: 'Noa (Cost)', meta: '9 dec · $9.10 / 24h', tone: 'ok' },
      { id: 'T-ST', col: 1, goal: 'G1', kind: 'Team', ver: 'v1', title: 'Ellis (Organisation)', meta: '6 checks · $5.40 / 24h', tone: 'info' },
      { id: 'T-EL', col: 1, goal: 'G3', kind: 'Team', ver: 'v4', title: 'Studio eng lead', meta: '12 dec · $15.20 / 24h', tone: 'ok' },
      // Col 2: Decisions
      { id: 'D-48', col: 2, goal: 'G2', kind: 'Decision', ver: 'CH-AGT-28', title: 'DEC-AGT-098 · Tighten visual gate', meta: '$3.12 · Quinn v5→v6', tone: 'warn' },
      { id: 'D-13', col: 2, goal: 'G4', kind: 'Decision', ver: 'CH-AGT-27', title: 'G4 Fallback 90% → 85%', meta: '$1.58 · Re-routed 4 cards', tone: 'ok' },
      { id: 'D-11', col: 2, goal: 'G1', kind: 'Decision', ver: 'CH-AGT-24', title: 'AGT-W3473 v4 + Organisation', meta: '$1.94 · 2 drift flagged', tone: 'info' },
      { id: 'D-12', col: 2, goal: 'G3', kind: 'Decision', ver: 'CH-AGT-25', title: 'prompt-brief-check v7', meta: '$2.48 · Dep pre-check', tone: 'ok' },
      // Col 3: Cards
      { id: 'C-4966', col: 3, goal: 'G2', kind: 'Card', ver: 'Hold', title: 'AGT-4966 · Repair backend gate', meta: 'Escalated · 840k tok', tone: 'danger' },
      { id: 'C-4919', col: 3, goal: 'G2', kind: 'Card', ver: 'Grade A', title: 'AGT-4919 · Department reports', meta: 'Human Review · Accept ✓', tone: 'ok' },
      { id: 'C-TE86', col: 3, goal: 'G4', kind: 'Card', ver: 'Grade B', title: 'SPA-86 · Quota gap backfill', meta: 'Escalated · 124k tok', tone: 'warn' },
      { id: 'C-3383', col: 3, goal: 'G1', kind: 'Card', ver: '2 drift', title: 'AGT-3383 · SM-12 key split', meta: 'Escalated · AGT-W3473@v3', tone: 'warn' },
      { id: 'C-4141', col: 3, goal: 'G3', kind: 'Card', ver: 'Gate', title: 'AGT-4141 · Merge throughput', meta: 'Post Proc · -4.2m shard', tone: 'info' },
      // Col 4: Reports
      { id: 'R-1', col: 4, goal: 'G2', kind: 'Report', ver: '10 Dec', title: 'AGT-4776 failed product review', meta: 'Triggered DEC-AGT-098 / CH-AGT-28', tone: 'warn' },
      { id: 'R-2', col: 4, goal: 'G4', kind: 'Report', ver: '28 Nov', title: '31.3% overnight model wait', meta: 'Triggered G4 v2 (-68%)', tone: 'ok' },
      { id: 'R-4', col: 4, goal: 'G1', kind: 'Report', ver: '11 Dec', title: 'Organisation impact verdict CH-AGT-28', meta: 'Trade-off & 2 drift cards', tone: 'info' },
      { id: 'R-3', col: 4, goal: 'G3', kind: 'Report', ver: '29 Nov', title: 'Narrower test selection report', meta: 'Covers 10/10 known failures', tone: 'ok' },
    ],
    edges: [
      ['G2', 'T-QL'], ['T-QL', 'D-48'], ['D-48', 'C-4966'], ['D-48', 'C-4919'], ['C-4966', 'R-1'], ['C-4919', 'R-4'], ['T-ST', 'R-4'],
      ['G4', 'T-CC'], ['T-CC', 'D-13'], ['D-13', 'C-TE86'], ['C-TE86', 'R-2'],
      ['G1', 'T-ST'], ['T-ST', 'D-11'], ['D-11', 'C-3383'], ['C-3383', 'R-4'],
      ['G3', 'T-EL'], ['T-EL', 'D-12'], ['D-12', 'C-4141'], ['C-4141', 'R-3'],
    ],
  };

  const CANVAS_FLOW = {
    days: ['07 Dec', '08 Dec', '09 Dec', '10 Dec', '11 Dec'],
    lanes: [
      {
        id: 'flow-g2', goal: 'G2', label: 'G2 · Quality Gate Evolution', tone: 'warn',
        steps: [
          { id: 'F-1', day: 0, kind: 'Report', title: 'AGT-4776 visual bug missed', meta: 'Tests green, UI failed', tone: 'danger' },
          { id: 'F-2', day: 2, kind: 'Decision', title: 'DEC-AGT-098 · Quinn v5→v6', meta: '$3.12 · Visual proof mandatory', tone: 'warn' },
          { id: 'F-3', day: 3, kind: 'Card', title: 'AGT-4966 Hold + AGT-4919 ✓', meta: 'Prod safe on 9b9c53b6', tone: 'info' },
          { id: 'F-4', day: 4, kind: 'Impact', title: 'Organisation: -80% bugs / +44% queue', meta: 'Proposes prompt-review v5 tune', tone: 'warn' },
        ],
      },
      {
        id: 'flow-g4', goal: 'G4', label: 'G4 · Cost & Quota Evolution', tone: 'ok',
        steps: [
          { id: 'F-5', day: 0, kind: 'Report', title: '31.3% overnight quota waits', meta: '38 stall deferrals / day', tone: 'warn' },
          { id: 'F-6', day: 2, kind: 'Decision', title: 'CH-AGT-27 · G4 v1→v2 (85%)', meta: '$1.58 · Noa (Cost)', tone: 'ok' },
          { id: 'F-7', day: 3, kind: 'Card', title: 'Re-routed SPA-86, SPB-121', meta: 'Shifted review tier to Claude', tone: 'info' },
          { id: 'F-8', day: 4, kind: 'Impact', title: 'System shift: -68% quota waits', meta: '38 → 12/d · ~$140/d saved', tone: 'ok' },
        ],
      },
      {
        id: 'flow-g3', goal: 'G3', label: 'G3 · Intake & Gate Throughput', tone: 'ok',
        steps: [
          { id: 'F-9', day: 1, kind: 'Decision', title: 'CH-AGT-25 · prompt-brief-check v7', meta: '$2.48 · Studio eng lead', tone: 'ok' },
          { id: 'F-10', day: 2, kind: 'Card', title: '69 runs guarded by dep check', meta: 'AGT-4778, AGT-4141', tone: 'info' },
          { id: 'F-11', day: 3, kind: 'Decision', title: 'ACT-940 · Split gate shard', meta: '$0.68 · -4.2m merge ETA', tone: 'ok' },
          { id: 'F-12', day: 4, kind: 'Impact', title: 'System shift: -79% reverted picks', meta: 'Wasted tokens -81%', tone: 'ok' },
        ],
      },
      {
        id: 'flow-g1', goal: 'G1', label: 'G1 · Organisation & versioning', tone: 'info',
        steps: [
          { id: 'F-13', day: 0, kind: 'Decision', title: 'CH-AGT-24 · AGT-W3473 v3→v4', meta: 'Added Ellis (Organisation) v1', tone: 'info' },
          { id: 'F-14', day: 3, kind: 'Card', title: 'Flagged 2 drifting cards', meta: 'AGT-3383 & AGT-4779 on v3', tone: 'warn' },
          { id: 'F-15', day: 4, kind: 'Impact', title: 'Ambiguity escalations -71%', meta: 'Continuous drift watch live', tone: 'ok' },
        ],
      },
    ],
  };

  const INSTRUCTIONS = [
    { id: 'prompt-brief-check', ver: 'v7', kind: 'Prompt', state: 'Reviewed', owner: 'Mara (Architecture lead)', renders7d: 412, title: 'Brief check & dependency gate before Ready pickup', note: 'Updated v6→v7 (CH-AGT-25): -79% reverted picks.' },
    { id: 'prompt-review', ver: 'v5', kind: 'Prompt', state: 'Drift (2)', owner: 'Quinn (Quality lead)', renders7d: 298, title: 'Semantic & visual product review rubric', note: '2 projects still bound to v4; tuning proposed under CH-AGT-28.' },
    { id: 'prompt-coding-angular', ver: 'v4', kind: 'Prompt', state: 'Reviewed', owner: 'Avery (Design lead)', renders7d: 184, title: 'Angular UI coding guidance & style-guide hard rules R1–R9', note: 'Enforces no left accent bars & full-bleed views.' },
    { id: 'charter-quality-lead', ver: 'v3', kind: 'Role charter', state: 'Reviewed', owner: 'Owner', renders7d: 96, title: 'Quality lead role charter & release-hold authority', note: 'Tightened on 10 Dec after AGT-4776.' },
    { id: 'charter-org-steward', ver: 'v1', kind: 'Role charter', state: 'Proposed', owner: 'Morgan (Lead)', renders7d: 28, title: 'Ellis (Organisation) monitoring charter', note: 'Watches team, goal, prompt & doc changes for before/after impact.' },
    { id: 'skill-operator', ver: 'v2', kind: 'Skill', state: 'Reviewed', owner: 'Morgan (Lead)', renders7d: 147, title: 'operator (studio-op runbooks & board triage)', note: 'Linked into ~/.claude/skills/operator and ~/.codex/skills/operator.' },
    { id: 'skill-task-api', ver: 'v3', kind: 'Skill', state: 'Reviewed', owner: 'Mara (Architecture lead)', renders7d: 205, title: 'task-api (task creation, reissue, archive & triage)', note: 'Enforces API-only workspace mutations.' },
    { id: 'doc-agents-root', ver: 'v5', kind: 'Agent doc', state: 'Reviewed', owner: 'Owner', renders7d: 530, title: 'AGENTS.md root navigation & non-negotiable guardrails', note: 'Loaded by Claude Code, Codex, Copilot & Gemini.' },
  ];

  const USERS = [
    { name: 'Robert Mischke', role: 'Owner', scope: 'Installation (18 projects)', auth: 'Hardware key + T2', tokens: '2 active (sat…426e)', lastSeen: '11 Dec, 23:22 UTC' },
    { name: 'operator-agent (studio-op)', role: 'Operator agent', scope: '18 projects (fenced)', auth: 'API token (OA-D4)', tokens: '1 active (30d expiry)', lastSeen: '11 Dec, 23:10 UTC' },
    { name: 'runner-01-executor', role: 'Runner host', scope: 'Claim/Lease/Results', auth: 'Scoped principal', tokens: 'Volume credential', lastSeen: '11 Dec, 23:20 UTC' },
    { name: 'review-executor-01', role: 'Remote reviewer', scope: 'Read-only immutable refs', auth: 'Fenced principal', tokens: 'Volume credential', lastSeen: '11 Dec, 22:55 UTC' },
  ];

  function renderProjects(D, isInc2) {
    const totalOpen = D.projects.reduce((a, p) => a + p.open, 0);
    const totalComp = D.projects.reduce((a, p) => a + p.completed5d, 0);
    return `
      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">Projects</h1>
          <span class="page-meta">13 technical projects in Studio Engineering · ${totalOpen} open cards · ${totalComp} completed (5d)</span>
        </div>
        <div class="page-head-right">
          <button class="pill-btn" type="button" onclick="location.hash='#tasks'">Open Taskboard (${totalOpen})</button>
        </div>
      </div>
      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">Project portfolio directory</h2><span class="panel-sub">5–9 Dec 2026 UTC</span></div>
        <div style="overflow-x:auto">
          <table class="data-table">
            <thead><tr><th>Project</th><th class="r">Completed (5d)</th><th class="r">Open</th><th class="r">Decisions</th><th class="r">Tokens</th><th>Operations</th><th>Human attention</th></tr></thead>
            <tbody>
              ${D.projects.map(p => `
                <tr>
                  <td><span class="proj-tag"><span class="dot" style="background:${p.color}"></span>${esc(p.code)}</span> <strong style="margin-left:6px;color:var(--fg-strong)">${esc(p.name)}</strong></td>
                  <td class="r num"><strong>${p.completed5d}</strong></td>
                  <td class="r num">${p.open}</td>
                  <td class="r num">${p.decisions.toLocaleString('en-US')}</td>
                  <td class="r num"><strong>${esc(p.tokens)}</strong> <span class="dim">(${p.calls})</span></td>
                  <td>${p.opsInterventions > 0 ? `<span style="color:var(--state-warn);font-weight:600">${esc(p.opsStatus)}</span>` : `<span class="dim">${esc(p.opsStatus)}</span>`}</td>
                  <td>
                    ${p.escalated > 0 ? `<span class="badge danger">${p.escalated} escalated</span>` : ''}
                    ${p.humanReview > 0 ? `<span class="badge info">${p.humanReview} review</span>` : ''}
                    ${isInc2 && p.id === 'AGT' ? `<span class="ver-chip stale" style="margin-left:4px">2 drift</span>` : ''}
                    ${p.escalated === 0 && p.humanReview === 0 ? '<span class="dim">—</span>' : ''}
                  </td>
                </tr>
              `).join('')}
            </tbody>
          </table>
        </div>
      </section>
    `;
  }

  function renderChat(isInc2) {
    const list = extState.chats.filter(c => c.status === extState.chatTab);
    const active = list.find(c => c.id === extState.activeChatId) || list[0] || extState.chats[0];
    return `
      <div class="subnav" role="tablist">
        <button class="subnav-tab ${extState.chatTab === 'active' ? 'active' : ''}" data-ext-chat-tab="active">Active threads <span class="tab-count">${extState.chats.filter(c => c.status === 'active').length}</span></button>
        <button class="subnav-tab ${extState.chatTab === 'draft' ? 'active' : ''}" data-ext-chat-tab="draft">Drafts <span class="tab-count">${extState.chats.filter(c => c.status === 'draft').length}</span></button>
        <button class="subnav-tab ${extState.chatTab === 'archived' ? 'active' : ''}" data-ext-chat-tab="archived">Archived rooms <span class="tab-count">${extState.chats.filter(c => c.status === 'archived').length}</span></button>
      </div>
      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">Chat</h1>
          <span class="page-meta">Scoped conversations attached to cards, projects, team members &amp; decisions (interactive local replies)</span>
        </div>
      </div>
      <div class="two-col">
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">${extState.chatTab === 'active' ? 'Active conversations' : extState.chatTab === 'draft' ? 'Saved drafts' : 'Archived conversations'}</h2></div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:8px">
            ${list.map(c => `
              <div class="task-card ${c.id === active.id ? 'selected' : ''}" data-ext-chat-sel="${c.id}" tabindex="0">
                <div class="task-card-top">
                  <span class="proj-tag">${esc(c.scope)}</span>
                  <span class="badge neutral">${esc(c.actor)}</span>
                  <span class="dim mono" style="margin-left:auto;font-size:11px">${esc(c.time)}</span>
                </div>
                <h3 class="task-title">${esc(c.title)}</h3>
                <div class="dim" style="font-size:12px">${esc(c.messages[c.messages.length - 1].text)}</div>
              </div>
            `).join('')}
          </div>
        </section>
        <section class="panel">
          <div class="panel-head">
            <div><h2 class="panel-title">${esc(active.scope)} · ${esc(active.title)}</h2><span class="panel-sub">${esc(active.actor)} · ${active.messages.length} messages</span></div>
            ${isInc2 ? `<span class="ver-chip current">${esc(active.actor)} @ v3</span>` : ''}
          </div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:10px">
            ${active.messages.map(m => `
              <div style="padding:10px 12px;border-radius:var(--radius-sm);background:${m.from === 'You (Operator)' ? 'var(--accent-soft)' : 'var(--bg-subtle)'};border:1px solid ${m.from === 'You (Operator)' ? 'var(--accent-border)' : 'var(--border)'}">
                <div style="font-size:11.5px;margin-bottom:4px"><strong>${esc(m.from)}</strong> <span class="dim">· ${esc(m.time)}</span></div>
                <div>${esc(m.text)}</div>
              </div>
            `).join('')}
            <form id="extChatForm" style="display:flex;gap:8px;margin-top:4px">
              <input class="input-compact" id="extChatInput" style="flex:1" placeholder="Write a reply to ${esc(active.scope)}…">
              <button class="pill-btn primary" type="submit">Send</button>
            </form>
          </div>
        </section>
      </div>
    `;
  }

  function connectedSet(focusId) {
    if (!focusId) return null;
    const set = new Set([focusId]);
    // Traverse both directions along edges so clicking ANY node lights up its full Goal↔Team↔Decision↔Card↔Report lineage!
    let changed = true;
    while (changed) {
      changed = false;
      for (const [a, b] of CANVAS_CONCEPTUAL.edges) {
        if (set.has(a) && !set.has(b)) { set.add(b); changed = true; }
        if (set.has(b) && !set.has(a)) { set.add(a); changed = true; }
      }
    }
    return set;
  }

  function renderSystemCanvas(isInc2) {
    const mode = extState.canvasMode; // conceptual | flow
    const focus = extState.canvasFocusId;
    const goalFilter = extState.canvasGoalFilter;

    if (mode === 'conceptual') {
      const visibleNodes = CANVAS_CONCEPTUAL.nodes.filter(n => goalFilter === 'all' || n.goal === goalFilter);
      const visibleIds = new Set(visibleNodes.map(n => n.id));
      const lit = connectedSet(focus);
      const selNode = CANVAS_CONCEPTUAL.nodes.find(n => n.id === focus) || visibleNodes[0];
      const linkedItems = selNode ? CANVAS_CONCEPTUAL.nodes.filter(n => n.id !== selNode.id && lit && lit.has(n.id)) : [];

      return `
        <div class="page-head" style="margin-bottom:10px">
          <div class="page-head-left">
            <h1 class="page-title">System canvas · Organisation</h1>
            <span class="page-meta">Goals → Teams → Decisions → Cards → Reports · Click any node to trace full lineage across the organization</span>
          </div>
          <div class="page-head-right">
            <div class="seg" role="group" aria-label="Canvas mode">
              <button type="button" class="active" data-c-mode="conceptual">1 · Organisation</button>
              <button type="button" data-c-mode="flow">2 · In flow (Entwicklung)</button>
            </div>
          </div>
        </div>

        <div class="toolbar" style="margin-bottom:10px">
          <div class="toolbar-group">
            <span class="dim" style="font-size:12px">Goal-Fokus:</span>
            <div class="seg" role="group" aria-label="Filter by goal">
              ${[['all', 'Alle Goals'], ['G2', 'G2 Quality'], ['G4', 'G4 Cost'], ['G1', 'G1 Control Plane'], ['G3', 'G3 Delivery']].map(([k, lbl]) => `
                <button type="button" class="${goalFilter === k ? 'active' : ''}" data-c-goal="${k}">${lbl}</button>
              `).join('')}
            </div>
          </div>
          <div class="toolbar-group">
            <button class="pill-btn" style="height:26px;font-size:11.5px" type="button" data-c-zoom="-0.1">−</button>
            <span class="mono dim">${Math.round(extState.canvasZoom * 100)}%</span>
            <button class="pill-btn" style="height:26px;font-size:11.5px" type="button" data-c-zoom="0.1">+</button>
            <button class="pill-btn" style="height:26px;font-size:11.5px" type="button" data-c-zoom="reset">Fit</button>
          </div>
        </div>

        <div style="display:grid;grid-template-columns:minmax(0,1fr) 290px;gap:12px;align-items:start">
          <div class="canvas-shell" style="min-height:520px;overflow:auto">
            <div id="sysCanvasWorld" style="position:relative;min-width:780px;padding:12px;transform:scale(${extState.canvasZoom});transform-origin:top left">
              <svg id="sysCanvasSvg" style="position:absolute;inset:0;width:100%;height:100%;pointer-events:none;overflow:visible"></svg>
              <div style="display:grid;grid-template-columns:repeat(5,minmax(136px,1fr));gap:18px;position:relative;z-index:2">
                ${CANVAS_CONCEPTUAL.columns.map((col, colIdx) => {
                  const colNodes = visibleNodes.filter(n => n.col === colIdx);
                  return `
                    <div style="display:flex;flex-direction:column;gap:10px">
                      <div style="padding:5px 8px;border-radius:6px;background:var(--bg-subtle);border:1px solid var(--border)">
                        <div style="font-weight:700;font-size:12px;color:var(--fg-strong)">${esc(col.label)}</div>
                        <div class="dim" style="font-size:10.5px">${esc(col.sub)}</div>
                      </div>
                      ${colNodes.map(n => {
                        const isSel = selNode && n.id === selNode.id;
                        const isDimmed = lit && !lit.has(n.id);
                        return `
                          <button type="button" data-c-node="${n.id}" style="text-align:left;padding:9px 10px;border-radius:8px;border:1.5px solid ${isSel ? 'var(--accent)' : (lit && lit.has(n.id)) ? 'var(--accent-border)' : 'var(--border)'};background:${isSel ? 'var(--bg-selected)' : 'var(--bg-surface)'};opacity:${isDimmed ? '0.32' : '1'};box-shadow:0 1px 3px rgba(15,23,42,0.05);display:flex;flex-direction:column;gap:3px;transition:opacity 120ms ease,border-color 120ms ease">
                            <div style="display:flex;align-items:center;justify-content:space-between;gap:4px">
                              <span class="badge ${n.tone}" style="font-size:10px;padding:0 5px">${esc(n.kind)}</span>
                              <span class="ver-chip" style="font-size:10px;padding:0 4px">${esc(n.ver)}</span>
                            </div>
                            <div style="font-weight:650;font-size:12px;color:var(--fg-strong);line-height:1.28">${esc(n.title)}</div>
                            <div class="dim mono" style="font-size:10.5px">${esc(n.meta)}</div>
                          </button>`;
                      }).join('')}
                    </div>`;
                }).join('')}
              </div>
            </div>
          </div>

          <aside class="inspector-panel">
            ${selNode ? `
              <div style="display:flex;align-items:center;justify-content:space-between;gap:6px">
                <span class="badge ${selNode.tone}">${esc(selNode.kind)}</span>
                <span class="ver-chip current">${esc(selNode.ver)}</span>
              </div>
              <div>
                <h2 style="margin:0 0 4px;font-size:15.5px;color:var(--fg-strong)">${esc(selNode.title)}</h2>
                <div class="dim mono" style="font-size:12px">${esc(selNode.meta)}</div>
              </div>
              <div>
                <h3 class="drawer-section-title">Connected lineage (${linkedItems.length} nodes)</h3>
                <div style="display:flex;flex-direction:column;gap:5px">
                  ${linkedItems.map(li => `
                    <button type="button" data-c-node="${li.id}" style="text-align:left;padding:6px 8px;border-radius:6px;border:1px solid var(--border);background:var(--bg-subtle);display:flex;align-items:center;justify-content:space-between;gap:6px;font-size:11.5px">
                      <span><strong>${esc(li.kind)}:</strong> ${esc(li.title)}</span>
                      <span class="mono dim">${esc(li.ver)}</span>
                    </button>
                  `).join('')}
                </div>
              </div>
              <div style="display:flex;gap:6px;flex-wrap:wrap">
                <button class="pill-btn primary" type="button" data-c-mode="flow">Watch this in Flow →</button>
              </div>
            ` : ''}
          </aside>
        </div>
      `;
    }

    // Mode 2: IM FLOW (Chronological System Evolution 07 Dec -> 11 Dec)
    const dayFilter = extState.flowDayFilter;
    const allSteps = CANVAS_FLOW.lanes.flatMap(l => l.steps.map(s => ({ ...s, laneLabel: l.label, goal: l.goal })));
    const selStep = allSteps.find(s => s.id === focus) || allSteps[1];

    return `
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">System canvas · In flow</h1>
          <span class="page-meta">Chronological causal flow (07 → 11 Dec): Trigger / Report → Team Decision ($ cost) → Cards → Measured System Shift</span>
        </div>
        <div class="page-head-right">
          <div class="seg" role="group" aria-label="Canvas mode">
            <button type="button" data-c-mode="conceptual">1 · Organisation</button>
            <button type="button" class="active" data-c-mode="flow">2 · In flow (Entwicklung)</button>
          </div>
        </div>
      </div>

      <div class="toolbar" style="margin-bottom:10px">
        <div class="toolbar-group">
          <span class="dim" style="font-size:12px">Zeit-Fokus (Replay):</span>
          <div class="seg" role="group" aria-label="Filter day">
            <button type="button" class="${dayFilter === 'all' ? 'active' : ''}" data-c-day="all">Alle Tage (07–11 Dec)</button>
            ${CANVAS_FLOW.days.map(d => `<button type="button" class="${dayFilter === d ? 'active' : ''}" data-c-day="${d}">bis ${d}</button>`).join('')}
          </div>
        </div>
      </div>

      <div style="display:grid;grid-template-columns:minmax(0,1fr) 290px;gap:12px;align-items:start">
        <div class="canvas-shell" style="min-height:500px;overflow:auto;padding:12px">
          <div id="flowCanvasWorld" style="position:relative;min-width:760px;display:flex;flex-direction:column;gap:12px">
            <svg id="flowCanvasSvg" style="position:absolute;inset:0;width:100%;height:100%;pointer-events:none;overflow:visible"></svg>
            <!-- Day column headers -->
            <div style="display:grid;grid-template-columns:138px repeat(5,minmax(112px,1fr));gap:8px;position:relative;z-index:2">
              <div class="dim" style="font-size:11px;font-weight:700;text-transform:uppercase;padding:4px 6px">Goal-Stream</div>
              ${CANVAS_FLOW.days.map((d, idx) => {
                const cutoff = dayFilter === 'all' ? 4 : CANVAS_FLOW.days.indexOf(dayFilter);
                return `<div style="padding:5px 8px;border-radius:6px;background:${idx <= cutoff ? 'var(--bg-subtle)' : 'transparent'};border:1px solid ${idx <= cutoff ? 'var(--border)' : 'var(--border-subtle)'};font-weight:700;font-size:12px;color:${idx <= cutoff ? 'var(--fg-strong)' : 'var(--fg-faint)'};text-align:center">${d}</div>`;
              }).join('')}
            </div>

            ${CANVAS_FLOW.lanes.map(lane => {
              const cutoff = dayFilter === 'all' ? 4 : CANVAS_FLOW.days.indexOf(dayFilter);
              return `
                <div style="display:grid;grid-template-columns:138px repeat(5,minmax(112px,1fr));gap:8px;align-items:center;position:relative;z-index:2;padding:8px 0;border-top:1px solid var(--border-subtle)">
                  <div style="padding:6px 8px">
                    <span class="badge ${lane.tone}" style="margin-bottom:4px">${esc(lane.goal)}</span>
                    <div style="font-weight:650;font-size:12px;color:var(--fg-strong);line-height:1.25">${esc(lane.label)}</div>
                  </div>
                  ${CANVAS_FLOW.days.map((_, dayIdx) => {
                    const st = lane.steps.find(s => s.day === dayIdx);
                    if (!st) return '<div></div>';
                    const isFuture = dayIdx > cutoff;
                    const isSel = selStep && st.id === selStep.id;
                    return `
                      <button type="button" data-f-node="${st.id}" data-f-lane="${lane.id}" style="text-align:left;padding:8px 9px;border-radius:8px;border:1.5px solid ${isSel ? 'var(--accent)' : 'var(--border)'};background:${isSel ? 'var(--bg-selected)' : 'var(--bg-surface)'};opacity:${isFuture ? '0.22' : '1'};display:flex;flex-direction:column;gap:3px;box-shadow:0 1px 2px rgba(15,23,42,0.04)">
                        <span class="badge ${st.tone}" style="font-size:10px;padding:0 5px">${esc(st.kind)}</span>
                        <div style="font-weight:650;font-size:11.8px;color:var(--fg-strong);line-height:1.25">${esc(st.title)}</div>
                        <div class="dim mono" style="font-size:10.5px">${esc(st.meta)}</div>
                      </button>`;
                  }).join('')}
                </div>`;
            }).join('')}
          </div>
        </div>

        <aside class="inspector-panel">
          ${selStep ? `
            <div style="display:flex;align-items:center;justify-content:space-between">
              <span class="badge ${selStep.tone}">${esc(selStep.kind)} · ${esc(selStep.goal)}</span>
              <span class="mono dim">${CANVAS_FLOW.days[selStep.day]}</span>
            </div>
            <div>
              <h2 style="margin:0 0 4px;font-size:15.5px;color:var(--fg-strong)">${esc(selStep.title)}</h2>
              <div class="dim mono" style="font-size:12px">${esc(selStep.meta)}</div>
            </div>
            <div style="padding:9px 10px;border-radius:var(--radius-sm);background:var(--bg-subtle);border:1px solid var(--border);font-size:12px">
              <strong>Stream:</strong> ${esc(selStep.laneLabel)}
            </div>
            <button class="pill-btn primary" type="button" data-c-mode="conceptual">View organizational lineage →</button>
          ` : ''}
        </aside>
      </div>
    `;
  }

  function renderGoals(isInc2) {
    const selGoal = GOALS.find(g => g.id === extState.goalSelectedId) || GOALS[1];
    return `
      <div class="subnav" role="tablist">
        <button class="subnav-tab ${extState.goalTab === 'lineage' ? 'active' : ''}" data-ext-goal-tab="lineage">Goals, Decisions &amp; Cards <span class="tab-count">${GOALS.length}</span></button>
        <button class="subnav-tab ${extState.goalTab === 'canvas' ? 'active' : ''}" data-ext-goal-tab="canvas">System Canvas (Organisation &amp; Flow)</button>
        <button class="subnav-tab ${extState.goalTab === 'board' ? 'active' : ''}" data-ext-goal-tab="board">Goal board (by state)</button>
      </div>

      ${extState.goalTab === 'canvas' ? renderSystemCanvas(isInc2) : extState.goalTab === 'lineage' ? `
        <div class="page-head">
          <div class="page-head-left">
            <h1 class="page-title">Goals</h1>
            <span class="page-meta">Teams work toward Goals — every Goal links its Decisions, Cards, Reports &amp; measured impact (9 records)</span>
          </div>
          <div class="page-head-right">
            <button class="pill-btn primary" type="button" data-ext-goal-tab="canvas">Open System Canvas (Org &amp; Flow) →</button>
          </div>
        </div>

        <div style="display:grid;grid-template-columns:minmax(0,1.45fr) minmax(300px,0.95fr);gap:12px;align-items:start">
          <section class="panel" style="margin-bottom:0">
            <div style="overflow-x:auto">
              <table class="data-table">
                <thead><tr><th>Goal</th><th>Team Owner</th><th>Decisions</th><th>Cards</th><th>Measured Trend</th><th>Status</th></tr></thead>
                <tbody>
                  ${GOALS.map(g => `
                    <tr class="row-clickable" data-goal-sel="${g.id}" style="${g.id === selGoal.id ? 'background:var(--bg-selected)' : ''}">
                      <td>
                        <div style="display:flex;align-items:center;gap:5px;margin-bottom:2px">
                          <strong class="mono">${esc(g.id)}</strong>
                          ${isInc2 ? `<span class="ver-chip ${g.ver !== 'v1' ? 'current' : ''}" style="font-size:10px">${esc(g.ver)}</span>` : ''}
                          <span class="badge neutral" style="font-size:10px;padding:0 5px">${esc(g.kind)}</span>
                        </div>
                        <div style="font-weight:600;color:var(--fg-strong);line-height:1.3">${esc(g.title)}</div>
                      </td>
                      <td class="dim" style="white-space:nowrap">${esc(g.owner)}</td>
                      <td class="mono"><strong style="color:var(--fg-strong)">${g.decisions.length}</strong> <span class="dim">(${esc(g.spend24h)})</span></td>
                      <td class="mono"><strong style="color:var(--fg-strong)">${g.cards.length}</strong></td>
                      <td class="mono dim" style="font-size:11.5px">${esc(g.trend)}</td>
                      <td><span class="badge ${g.statusTone}">${esc(g.status)}</span></td>
                    </tr>
                  `).join('')}
                </tbody>
              </table>
            </div>
          </section>

          <aside class="inspector-panel" aria-label="Goal lineage inspector">
            <div style="display:flex;align-items:center;justify-content:space-between;gap:6px">
              <span class="mono"><strong>${esc(selGoal.id)}</strong> ${isInc2 ? `<span class="ver-chip current">${esc(selGoal.ver)}</span>` : ''}</span>
              <span class="badge ${selGoal.statusTone}">${esc(selGoal.status)}</span>
            </div>
            <div>
              <h2 style="margin:0 0 4px;font-size:16px;color:var(--fg-strong)">${esc(selGoal.title)}</h2>
              <div class="dim" style="font-size:12px">Owner: <strong style="color:var(--fg-strong)">${esc(selGoal.owner)}</strong> · Threshold: <span class="mono">${esc(selGoal.threshold)}</span></div>
            </div>
            <div style="padding:8px 10px;border-radius:var(--radius-sm);background:var(--state-ok-bg);font-size:12px">
              <strong style="color:var(--state-ok)">Measured trend:</strong> ${esc(selGoal.trend)} · Team spend (24h): <strong class="mono">${esc(selGoal.spend24h)}</strong>
            </div>
            <div>
              <h3 class="drawer-section-title">Decisions driving this goal (${selGoal.decisions.length})</h3>
              <div style="display:flex;flex-wrap:wrap;gap:5px">${selGoal.decisions.map(d => `<span class="ver-chip">${esc(d)}</span>`).join('')}</div>
            </div>
            <div>
              <h3 class="drawer-section-title">Linked task cards (${selGoal.cards.length})</h3>
              <div style="display:flex;flex-wrap:wrap;gap:5px">${selGoal.cards.map(c => `<span class="badge neutral">${esc(c)}</span>`).join('')}</div>
            </div>
            <div>
              <h3 class="drawer-section-title">Reports &amp; briefings (${selGoal.reports.length})</h3>
              <div style="display:flex;flex-direction:column;gap:4px;font-size:12px">${selGoal.reports.map(r => `<div>📄 ${esc(r)}</div>`).join('')}</div>
            </div>
            <div style="display:flex;gap:6px;flex-wrap:wrap">
              <button class="pill-btn primary" type="button" data-trace-goal="${selGoal.id}">Trace ${esc(selGoal.id)} on System Canvas →</button>
            </div>
          </aside>
        </div>
      ` : `
        <div class="page-head">
          <div class="page-head-left"><h1 class="page-title">Goal board</h1><span class="page-meta">Grouped by lifecycle state · Linked decisions &amp; cards on every goal</span></div>
        </div>
        <div class="two-col">
          ${['Active', 'Proposed'].map(st => `
            <section class="panel">
              <div class="panel-head"><h2 class="panel-title">${st}</h2><span class="mono dim">${GOALS.filter(g => g.state === st).length}</span></div>
              <div class="panel-body" style="display:flex;flex-direction:column;gap:8px">
                ${GOALS.filter(g => g.state === st).map(g => `
                  <div class="task-card" data-trace-goal="${g.id}">
                    <div class="task-card-top">
                      <span class="task-key">${esc(g.id)}</span>
                      ${isInc2 ? `<span class="ver-chip">${esc(g.ver)}</span>` : ''}
                      <span class="badge ${g.statusTone}" style="margin-left:auto">${esc(g.status)}</span>
                    </div>
                    <h3 class="task-title">${esc(g.title)}</h3>
                    <div class="dim" style="font-size:12px">${esc(g.owner)} · ${g.decisions.length} decisions · ${g.cards.length} cards · <span class="mono">${esc(g.trend)}</span></div>
                  </div>
                `).join('')}
              </div>
            </section>
          `).join('')}
        </div>
      `}
    `;
  }

  function renderInstructions(isInc2) {
    const base = INSTRUCTIONS.filter(i => isInc2 || i.id !== 'charter-org-steward');
    const items = base.filter(i => {
      if (extState.instrKind !== 'all' && i.kind !== extState.instrKind) return false;
      if (extState.instrQuery.trim()) {
        const q = extState.instrQuery.toLowerCase();
        if (!(`${i.id} ${i.title} ${i.owner} ${i.note}`.toLowerCase().includes(q))) return false;
      }
      return true;
    });
    return `
      <div class="subnav" role="tablist">
        <button class="subnav-tab ${extState.instrKind === 'all' ? 'active' : ''}" data-ext-ikind="all">All <span class="tab-count">103</span></button>
        <button class="subnav-tab ${extState.instrKind === 'Prompt' ? 'active' : ''}" data-ext-ikind="Prompt">Prompts <span class="tab-count">69</span></button>
        <button class="subnav-tab ${extState.instrKind === 'Role charter' ? 'active' : ''}" data-ext-ikind="Role charter">Role charters <span class="tab-count">19</span></button>
        <button class="subnav-tab ${extState.instrKind === 'Skill' ? 'active' : ''}" data-ext-ikind="Skill">Skills <span class="tab-count">10</span></button>
        <button class="subnav-tab ${extState.instrKind === 'Agent doc' ? 'active' : ''}" data-ext-ikind="Agent doc">Agent docs <span class="tab-count">5</span></button>
      </div>
      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">Instructions</h1>
          <span class="page-meta">103 versioned AGT records · Showing ${items.length} representative entries</span>
        </div>
        <div class="page-head-right">
          <input class="input-compact" id="extInstrSearch" type="search" value="${esc(extState.instrQuery)}" placeholder="Filter instructions…">
        </div>
      </div>
      <section class="panel">
        <table class="data-table">
          <thead><tr><th>Identifier</th><th>Version</th><th>Kind</th><th>Owner</th><th class="r">7d renders</th><th>State</th><th>Notes</th></tr></thead>
          <tbody>
            ${items.map(i => `
              <tr>
                <td class="mono"><strong>${esc(i.id)}</strong></td>
                <td><span class="ver-chip ${i.state.includes('Drift') ? 'stale' : ''}">${esc(i.ver)}</span></td>
                <td><span class="badge neutral">${esc(i.kind)}</span></td>
                <td class="dim">${esc(i.owner)}</td>
                <td class="r mono">${i.renders7d}</td>
                <td><span class="badge ${i.state.includes('Drift') ? 'warn' : i.state.includes('New') ? 'info' : 'ok'}">${esc(i.state)}</span></td>
                <td class="dim" style="font-size:12px">${esc(i.note)}</td>
              </tr>
            `).join('')}
          </tbody>
        </table>
      </section>
    `;
  }

  function renderDevelopment(isInc2) {
    return `
      <div class="subnav" role="tablist">
        ${[['overview', 'Overview'], ['builds', 'Builds'], ['security', 'Security'], ['capacity', 'Coding capacity'], ['tokens', 'Token usage']].map(([id, label]) => `
          <button class="subnav-tab ${extState.devTab === id ? 'active' : ''}" data-ext-dev="${id}">${label}</button>
        `).join('')}
      </div>
      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">Development · ${esc(extState.devTab)}</h1>
          <span class="page-meta">Builds, remote gate verification, coding capacity &amp; token ledger</span>
        </div>
      </div>
      <section class="kpi-strip">
        <div class="kpi-card"><span class="kpi-label">Latest AGT build</span><div class="kpi-value mono" style="font-size:18px">e1aaf37af</div><div class="kpi-sub">Held at backend verification gate</div></div>
        <div class="kpi-card"><span class="kpi-label">Runner coding slots</span><div class="kpi-value">4 / 6</div><div class="kpi-sub">Active across 2 Linux runner hosts</div></div>
        <div class="kpi-card"><span class="kpi-label">Ready eligible</span><div class="kpi-value">0 / 18</div><div class="kpi-sub">Blocked by open dependencies</div></div>
        <div class="kpi-card"><span class="kpi-label">5-day tokens (AGT)</span><div class="kpi-value">4.3 bn</div><div class="kpi-sub">1,804 calls · Codex 73% / Claude 23%</div></div>
      </section>
      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">Recent builds &amp; security policy receipts</h2>${isInc2 ? '<span class="ver-chip current">G3 @ v1 · Remote-only</span>' : ''}</div>
        <table class="data-table">
          <thead><tr><th>Build / Rev</th><th>Project</th><th>Tests</th><th>Security scan</th><th>Deployment status</th></tr></thead>
          <tbody>
            <tr><td class="mono"><strong>e1aaf37af</strong></td><td>Agent Studio (AGT)</td><td><span class="badge warn">Backend suite timeout</span></td><td><span class="badge ok">Policy passed</span></td><td><span class="badge danger">Production hold</span></td></tr>
            <tr><td class="mono"><strong>9b9c53b6</strong></td><td>Agent Studio (AGT)</td><td><span class="badge ok">Full gate passed</span></td><td><span class="badge ok">Policy passed</span></td><td><span class="badge ok">Serving production</span></td></tr>
            <tr><td class="mono"><strong>app-209</strong></td><td>Field Notes (example)</td><td><span class="badge ok">Passed</span></td><td><span class="badge ok">Replacement passed</span></td><td><span class="badge warn">Staging OK · Prod failed</span></td></tr>
          </tbody>
        </table>
      </section>
    `;
  }

  function renderDelivery(isInc2) {
    return `
      <div class="subnav" role="tablist">
        ${[['environments', 'Environments'], ['pipeline', 'Pipeline'], ['history', 'History'], ['rollouts', 'Rollouts'], ['runbooks', 'Runbooks']].map(([id, label]) => `
          <button class="subnav-tab ${extState.delTab === id ? 'active' : ''}" data-ext-del="${id}">${label}</button>
        `).join('')}
      </div>
      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">Delivery · ${esc(extState.delTab)}</h1>
          <span class="page-meta">Serving artifacts, commit-pinned promotion gates &amp; 11 recorded production revisions</span>
        </div>
      </div>
      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">Environment promotion matrix</h2>${isInc2 ? '<span class="ver-chip current">G1 @ v2 · Zero orphan runs</span>' : ''}</div>
        <table class="data-table">
          <thead><tr><th>Environment</th><th>Host / Topology</th><th>Serving revision</th><th>Gate proof</th><th>State</th></tr></thead>
          <tbody>
            <tr><td><strong>Production</strong></td><td class="mono">runner-01 (systemd / HTTPS)</td><td class="mono">9b9c53b6</td><td><span class="badge ok">PROMOTION_FULL_GATE</span></td><td><span class="badge ok">Serving</span></td></tr>
            <tr><td><strong>Staging (proposed)</strong></td><td class="mono">k3s-stage / remote gate</td><td class="mono">e1aaf37af</td><td><span class="badge warn">Backend suite timeout</span></td><td><span class="badge warn">Held</span></td></tr>
            <tr><td><strong>Local Stable</strong></td><td class="mono">127.0.0.1:5031 / 4011</td><td class="mono">9b9c53b6</td><td><span class="badge ok">Prebuilt artifact</span></td><td><span class="badge neutral">Read-only ref</span></td></tr>
          </tbody>
        </table>
      </section>
    `;
  }

  function renderOperations() {
    return `
      <div class="subnav" role="tablist">
        ${[['overview', 'Overview'], ['topology', 'Topology'], ['infrastructure', 'Infrastructure'], ['monitoring', 'Monitoring'], ['security', 'Security'], ['incidents', 'Incidents'], ['recovery', 'Recovery']].map(([id, label]) => `
          <button class="subnav-tab ${extState.opsTab === id ? 'active' : ''}" data-ext-ops="${id}">${label}</button>
        `).join('')}
      </div>
      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">Operations · ${esc(extState.opsTab)}</h1>
          <span class="page-meta">Agent Studio · Production (runner-01) · Recorded readings</span>
        </div>
        <div class="page-head-right">
          <span class="badge warn">1 needs attention</span>
          <span class="badge neutral">3 evidence gaps</span>
        </div>
      </div>
      <section class="panel">
        <div class="ops-grid">
          <div class="ops-tile">
            <div class="ops-tile-head"><span>Server load</span><span class="mono faint">10 Dec</span></div>
            <div class="ops-metric">0.55–1.27 <span style="font-size:13px;font-weight:500" class="dim">cores</span></div>
            <div class="dim" style="font-size:12px">API container CPU (down from 3.6–3.7 peak)</div>
            <div class="bar-track"><div class="bar-fill" style="width:32%"></div></div>
            <div class="ops-kv"><span>Host CPU</span><strong>Not measured</strong></div>
          </div>
          <div class="ops-tile">
            <div class="ops-tile-head"><span>Web usage</span><span class="mono faint">11 Dec</span></div>
            <div class="ops-metric">0 <span style="font-size:13px;font-weight:500" class="dim">reads / 5m</span></div>
            <div class="dim" style="font-size:12px">Card detail reads · installation scope</div>
            <div class="ops-kv"><span>Active users</span><strong>Not measured</strong></div>
            <div class="ops-kv"><span>Card move p50</span><strong>1.4–1.7 s</strong></div>
          </div>
          <div class="ops-tile">
            <div class="ops-tile-head"><span>Backup &amp; restore</span><span class="mono faint">9 Dec</span></div>
            <div class="ops-metric" style="color:var(--state-warn)">Unscheduled</div>
            <div class="dim" style="font-size:12px">Automated backup policy pending</div>
            <div class="ops-kv"><span>Last backup</span><strong>None</strong></div>
            <div class="ops-kv"><span>Restore drill</span><strong>2.724 s (5 Oct)</strong></div>
          </div>
          <div class="ops-tile">
            <div class="ops-tile-head"><span>Coding capacity</span><span class="mono faint">10 Dec</span></div>
            <div class="ops-metric">0 / 18 <span style="font-size:13px;font-weight:500" class="dim">eligible</span></div>
            <div class="dim" style="font-size:12px">Ready cards waiting on dependencies</div>
            <div class="ops-kv"><span>Runner slots</span><strong>4 / 6 busy</strong></div>
            <div class="ops-kv"><span>Codex weekly</span><strong>73% used</strong></div>
          </div>
        </div>
      </section>
      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">Active operational interventions</h2><span class="panel-sub">38 recorded interventions · 5–9 Dec</span></div>
        <div class="panel-body">
          <div class="task-card" onclick="location.hash='#tasks'">
            <div class="task-card-top"><span class="badge warn">Production release hold</span><span class="mono dim">e1aaf37af</span><span class="proj-tag" style="margin-left:auto">AGT-4966</span></div>
            <h3 class="task-title">Hold and reassess production release pending backend verification run</h3>
            <div class="dim" style="font-size:12px">Production continues on the preceding verified deploy without interruption.</div>
          </div>
        </div>
      </section>
    `;
  }

  function renderUsers() {
    return `
      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">Users &amp; tokens</h1>
          <span class="page-meta">Human principals, fenced operator agents &amp; execution credentials (OA-D4 / SM-1)</span>
        </div>
      </div>
      <section class="panel">
        <table class="data-table">
          <thead><tr><th>Principal</th><th>Role</th><th>Scope</th><th>Auth method</th><th>Tokens</th><th>Last active</th></tr></thead>
          <tbody>
            ${USERS.map(u => `
              <tr>
                <td style="font-weight:650;color:var(--fg-strong)">${esc(u.name)}</td>
                <td><span class="badge ${u.role === 'Owner' ? 'info' : 'neutral'}">${esc(u.role)}</span></td>
                <td class="dim">${esc(u.scope)}</td>
                <td class="mono dim">${esc(u.auth)}</td>
                <td class="mono">${esc(u.tokens)}</td>
                <td class="mono dim">${esc(u.lastSeen)}</td>
              </tr>
            `).join('')}
          </tbody>
        </table>
      </section>
    `;
  }

  function renderInstallation() {
    return `
      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">Installation</h1>
          <span class="page-meta">Live Studio on runner-01 (https://studio.example.com) · Shared infrastructure &amp; quota coverage</span>
        </div>
      </div>
      <section class="kpi-strip">
        <div class="kpi-card"><span class="kpi-label">Control plane</span><div class="kpi-value" style="color:var(--state-ok)">Healthy</div><div class="kpi-sub">Task Server + Orchestrator Engine</div></div>
        <div class="kpi-card"><span class="kpi-label">Registered projects</span><div class="kpi-value">18</div><div class="kpi-sub">13 in Studio Engineering · 5 further</div></div>
        <div class="kpi-card"><span class="kpi-label">Codex weekly quota</span><div class="kpi-value">73%</div><div class="kpi-sub">Checked 10 Dec, 06:00 UTC</div></div>
        <div class="kpi-card"><span class="kpi-label">Claude weekly quota</span><div class="kpi-value">23%</div><div class="kpi-sub">Available for review &amp; fallback</div></div>
      </section>
      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">Operator CLI (studio-op) status</h2></div>
        <div class="panel-body">
          <dl class="meta-grid">
            <dt>Origin</dt><dd class="mono">https://studio.example.com</dd>
            <dt>Refused routes</dt><dd class="mono">/api/auth/* · /api/v1/* · /hubs/*</dd>
            <dt>Owner-only actions</dt><dd>CLI logins, secrets, T2 step-up, kill switch, decision acceptance</dd>
          </dl>
        </div>
      </section>
    `;
  }

  function renderStyleSystem() {
    return `
      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">Style system</h1>
          <span class="page-meta">Living Studio tokens, single-accent contract &amp; Hard Rules R1–R9 compliance</span>
        </div>
      </div>
      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">Semantic status encoding (R1: zero left accent stripes)</h2></div>
        <div class="panel-body" style="display:flex;gap:8px;flex-wrap:wrap">
          <span class="badge ok"><span class="dot ok"></span>Ready / Verified</span>
          <span class="badge warn"><span class="dot warn"></span>In Progress / Attention</span>
          <span class="badge info"><span class="dot info"></span>Human Review / Info</span>
          <span class="badge danger"><span class="dot danger"></span>Escalated / Release Hold</span>
          <span class="badge neutral"><span class="dot neutral"></span>Settled / History (R4)</span>
        </div>
      </section>
    `;
  }

  function renderDoku(isInc2) {
    return `
      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">DOKU · Product handbook</h1>
          <span class="page-meta">Architecture, operating model, page guide &amp; increment evolution</span>
        </div>
      </div>
      <div class="two-col">
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Core architecture</h2></div>
          <div class="panel-body" style="font-size:13px">
            <p style="margin-top:0"><strong>Task Server</strong> acts as the durable control plane while the API-only <strong>Orchestrator Engine</strong> evaluates pure transition rules (<span class="mono">orchestration-decisions/</span>). Isolated <strong>Runner Hosts</strong> and <strong>Remote Review Executors</strong> run coding &amp; review steps over outbound claim/lease channels.</p>
            ${isInc2 ? '<p>Universal immutable versioning across Team members, Goals, Prompts/Skills &amp; Documents, with historical decision pinning and continuous before/after impact monitoring led by the <strong>Ellis (Organisation)</strong>.</p>' : ''}
          </div>
        </section>
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Quick links in this preview</h2></div>
          <div class="panel-body" style="display:flex;flex-wrap:wrap;gap:8px">
            <button class="pill-btn" type="button" onclick="location.hash='#overview'">Overview</button>
            <button class="pill-btn" type="button" onclick="location.hash='#tasks'">Taskboard (160)</button>
            <button class="pill-btn" type="button" onclick="location.hash='#documents'">Documents (151)</button>
            <button class="pill-btn" type="button" onclick="location.hash='#instructions'">Instructions (103)</button>
            <button class="pill-btn" type="button" onclick="location.hash='#hierarchy'">Org Chart</button>
            ${isInc2 ? '<button class="pill-btn primary" type="button" onclick="location.hash=\'#monitoring/changes\'">Change &amp; Impact Monitor</button>' : ''}
          </div>
        </section>
      </div>
    `;
  }

  // Interactive Org-Chart Workspace (shared engine)
  // Supports: real node dragging (live SVG re-routing), canvas pan, zoom, inline Edit Position form,
  // + Add position / + Add report, and working sub-tabs (Team activity | Org chart | Role assignments | Role catalogue)!
  function renderOrgWorkspace(state, D, isInc2) {
    const sel = state.orgNodes.find(n => n.id === state.orgSelectedId) || state.orgNodes[1] || state.orgNodes[0];
    const tab = state.orgTab || 'hierarchy';
    const panX = state.orgPanX || 0;
    const panY = state.orgPanY || 0;

    function buildSvgLines() {
      const lines = [];
      for (const n of state.orgNodes) {
        if (n.reportsTo) {
          const parent = state.orgNodes.find(p => p.id === n.reportsTo);
          if (parent) {
            const w = isInc2 ? 214 : 224;
            const x1 = parent.x + w / 2, y1 = parent.y + 84;
            const x2 = n.x + w / 2, y2 = n.y;
            const midY = (y1 + y2) / 2;
            lines.push(`<path d="M${x1} ${y1} V${midY} H${x2} V${y2}" fill="none" stroke="var(--border-strong)" stroke-width="1.8"/>`);
          }
        }
        for (const advId of (n.advises || [])) {
          const target = state.orgNodes.find(p => p.id === advId);
          if (target) {
            const w = isInc2 ? 214 : 224;
            const fromLeft = n.x < target.x;
            const x1 = fromLeft ? n.x + w : n.x;
            const x2 = fromLeft ? target.x : target.x + w;
            lines.push(`<line x1="${x1}" y1="${n.y + 42}" x2="${x2}" y2="${target.y + 42}" stroke="var(--accent)" stroke-width="1.8" stroke-dasharray="5 4"/>`);
          }
        }
      }
      return lines.join('');
    }

    const subnav = `
      <div class="subnav" role="tablist" aria-label="Team views">
        <button class="subnav-tab ${tab === 'activity' ? 'active' : ''}" data-otab="activity">Team activity</button>
        <button class="subnav-tab ${tab === 'hierarchy' ? 'active' : ''}" data-otab="hierarchy">Organization chart${isInc2 ? ' (Versioned)' : ''}</button>
        <button class="subnav-tab ${tab === 'assignments' ? 'active' : ''}" data-otab="assignments">Role assignments</button>
        <button class="subnav-tab ${tab === 'catalogue' ? 'active' : ''}" data-otab="catalogue">Role catalogue</button>
      </div>
    `;

    if (tab === 'activity') {
      const profiles = extState.teamProfiles;
      const isSingle = extState.teamActivityView === 'member';
      const activeProf = profiles.find(p => p.id === extState.teamActivityMember) || profiles[0];

      const totalDec = profiles.reduce((s, p) => s + p.dec24h, 0);
      const totalMajor = profiles.reduce((s, p) => s + p.major24h, 0);
      const totalMinor = profiles.reduce((s, p) => s + p.minor24h, 0);
      const totalCost = profiles.reduce((s, p) => s + p.cost24h, 0);

      const events = extState.teamEvents.filter(ev => {
        if (isSingle && ev.memberId !== activeProf.id) return false;
        if (extState.teamSizeFilter !== 'all' && ev.size !== extState.teamSizeFilter) return false;
        if (extState.teamTypeFilter !== 'all' && ev.type !== extState.teamTypeFilter) return false;
        return true;
      });

      const selectedEv = extState.teamEvents.find(e => e.id === extState.selectedDecisionId) || events[0] || null;
      const hourlyBars = isSingle
        ? activeProf.hourly
        : Array.from({ length: 12 }, (_, idx) => profiles.reduce((s, p) => s + (p.hourly[idx] || 0), 0));
      const maxH = Math.max(1, ...hourlyBars);

      return subnav + `
        <div class="page-head">
          <div class="page-head-left">
            <h1 class="page-title">Team activity &amp; autonomous actions</h1>
            <span class="page-meta">When team members acted, what they changed in the platform, and what every decision cost</span>
          </div>
          <div class="page-head-right">
            <div class="seg" role="group" aria-label="All members or one member">
              <button type="button" class="${!isSingle ? 'active' : ''}" data-ta-view="all">All (${profiles.length})</button>
              <button type="button" class="${isSingle ? 'active' : ''}" data-ta-view="member">One member</button>
            </div>
            <div class="seg" role="group" aria-label="Time window">
              <button type="button" class="${extState.teamRange === '24h' ? 'active' : ''}" data-ta-range="24h">24h</button>
              <button type="button" class="${extState.teamRange === '7d' ? 'active' : ''}" data-ta-range="7d">7d</button>
            </div>
          </div>
        </div>

        <!-- Member Switcher / Live Pulse Strip (Clean 6-across single row, zero 5+1 orphan wrap!) -->
        <div style="display:grid;grid-template-columns:repeat(6,minmax(0,1fr));gap:8px;margin-bottom:12px">
          ${profiles.map(p => {
            const selected = isSingle && p.id === activeProf.id;
            return `
              <button type="button" data-ta-member="${p.id}" style="min-width:0;text-align:left;padding:8px 10px;border-radius:var(--radius-md);border:1px solid ${selected ? 'var(--accent)' : 'var(--border)'};background:${selected ? 'var(--bg-selected)' : 'var(--bg-surface)'};display:flex;flex-direction:column;gap:4px">
                <div style="display:flex;align-items:center;justify-content:space-between;gap:4px;min-width:0">
                  <span style="display:inline-flex;align-items:center;gap:5px;font-weight:650;font-size:12px;color:var(--fg-strong);min-width:0;flex:1" title="${esc(p.name)}">
                    <span class="dot ${p.status === 'Active' ? 'ok' : p.status === 'Monitoring' ? 'info' : 'neutral'}"></span>
                    <span style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(p.name)}</span>
                  </span>
                  ${isInc2 ? `<span class="ver-chip" style="font-size:10px;padding:0 4px;flex-shrink:0">${esc(p.ver)}</span>` : ''}
                </div>
                <div style="display:flex;align-items:baseline;justify-content:space-between;gap:6px;font-size:11.5px">
                  <span class="mono" style="color:var(--fg-strong)"><strong>${p.dec24h}</strong> <span class="dim">(${p.major24h}G/${p.minor24h}K)</span></span>
                  <span class="mono" style="color:var(--accent-strong);font-weight:650">$${p.cost24h.toFixed(2)}</span>
                </div>
                <div style="display:flex;align-items:center;justify-content:space-between;font-size:10.5px" class="dim">
                  <span class="mono">${esc(p.tokens24h)} tok</span>
                  <span>${esc(p.lastActive)}</span>
                </div>
              </button>`;
          }).join('')}
        </div>

        <!-- Top KPI + 24h Activation Rhythm Strip -->
        <section class="kpi-strip">
          <div class="kpi-card">
            <span class="kpi-label">${isSingle ? `${esc(activeProf.name)} · Decisions (${extState.teamRange})` : `Team decisions (${extState.teamRange})`}</span>
            <div class="kpi-value">${isSingle ? activeProf.dec24h : totalDec}</div>
            <div class="kpi-sub">${isSingle ? `${activeProf.major24h} Major · ${activeProf.minor24h} Small tweaks` : `${totalMajor} Major · ${totalMinor} Small adjustments`}</div>
          </div>
          <div class="kpi-card">
            <span class="kpi-label">Decision token spend</span>
            <div class="kpi-value">$${(isSingle ? activeProf.cost24h : totalCost).toFixed(2)}</div>
            <div class="kpi-sub">${isSingle ? `${esc(activeProf.tokens24h)} tokens · avg $${(activeProf.cost24h / activeProf.dec24h).toFixed(2)} / decision` : `20.3m tokens · avg $${(totalCost / totalDec).toFixed(2)} / decision`}</div>
          </div>
          <div class="kpi-card">
            <span class="kpi-label">Autonomy rate</span>
            <div class="kpi-value" style="color:var(--state-ok)">${isSingle ? activeProf.autonomousPct + '%' : '93%'}</div>
            <div class="kpi-sub">${isSingle ? `Last active ${esc(activeProf.lastActive)}` : 'Executed autonomously · 7% escalated to Owner'}</div>
          </div>
          <div class="kpi-card">
            <span class="kpi-label">When active (2h buckets, 24h UTC)</span>
            <div style="display:flex;align-items:flex-end;gap:3px;height:28px;margin-top:4px" title="Activations per 2-hour window over last 24h">
              ${hourlyBars.map((v, idx) => `<span style="flex:1;height:${Math.max(4, Math.round((v / maxH) * 26))}px;border-radius:2px;background:${v >= maxH * 0.7 ? 'var(--accent)' : v > 0 ? 'var(--chart-primary)' : 'var(--border)'}" title="${String(idx * 2).padStart(2, '0')}:00–${String(idx * 2 + 2).padStart(2, '0')}:00 UTC · ${v} actions"></span>`).join('')}
            </div>
            <div class="kpi-sub" style="display:flex;justify-content:space-between;font-size:10.5px"><span>00:00</span><span>12:00</span><span>24:00 UTC</span></div>
          </div>
        </section>

        ${isSingle ? `
          <!-- Einzelansicht Context Card: Triggers & ROI vs Token Cost -->
          <section class="panel">
            <div class="panel-head">
              <div>
                <div style="display:flex;align-items:center;gap:6px">
                  <h2 class="panel-title">${esc(activeProf.name)} · Einzelansicht</h2>
                  ${isInc2 ? `<span class="ver-chip current">${esc(activeProf.ver)}</span>` : ''}
                  <span class="badge ok">${esc(activeProf.status)}</span>
                </div>
                <span class="panel-sub">Triggers: ${activeProf.triggers.join(' · ')}</span>
              </div>
              <div style="display:flex;gap:6px">
                <button class="pill-btn" type="button" data-open-on-chart="${activeProf.id}">Inspect on Org chart →</button>
                <button class="pill-btn" type="button" data-ta-view="all">← Zur Gesamtliste</button>
              </div>
            </div>
            <div class="panel-body" style="padding:10px 14px;background:var(--state-info-bg);font-size:12.5px">
              <strong style="color:var(--state-info)">Kosten-Nutzen-Bilanz (24h):</strong> ${esc(activeProf.roiNote)}
            </div>
          </section>
        ` : ''}

        <!-- Filter Bar for Autonomous Decision & System Interaction Ledger -->
        <div class="toolbar">
          <div class="toolbar-group">
            <span class="dim" style="font-size:12px">Size:</span>
            <div class="seg" role="group" aria-label="Filter decision size">
              <button type="button" class="${extState.teamSizeFilter === 'all' ? 'active' : ''}" data-ta-size="all">Alle (${events.length})</button>
              <button type="button" class="${extState.teamSizeFilter === 'major' ? 'active' : ''}" data-ta-size="major">Major (strategic)</button>
              <button type="button" class="${extState.teamSizeFilter === 'minor' ? 'active' : ''}" data-ta-size="minor">Minor (tuning)</button>
            </div>
            <div class="seg" role="group" aria-label="Filter action type">
              ${[['all', 'Alle Typen'], ['decision', 'Entscheidung'], ['tuning', 'Justierung'], ['action', 'Monitoring'], ['escalation', 'Eskalation']].map(([k, lbl]) => `
                <button type="button" class="${extState.teamTypeFilter === k ? 'active' : ''}" data-ta-type="${k}">${lbl}</button>
              `).join('')}
            </div>
          </div>
          <span class="dim mono" style="font-size:11.5px">Summe sichtbar: $${events.reduce((s, e) => s + e.cost, 0).toFixed(2)}</span>
        </div>

        <!-- Split: Zero-Overflow Decision & System Interaction Feed + Live Decision Cost & Execution Inspector -->
        <div style="display:grid;grid-template-columns:minmax(0,1.45fr) minmax(300px,0.95fr);gap:12px;align-items:start">
          <section class="panel" style="margin-bottom:0">
            <div class="panel-body" style="padding:8px;display:flex;flex-direction:column;gap:7px">
              ${events.length ? events.map(ev => {
                const isSel = selectedEv && selectedEv.id === ev.id;
                return `
                <article data-ta-ev="${ev.id}" tabindex="0" style="padding:9px 11px;border-radius:var(--radius-sm);border:1px solid ${isSel ? 'var(--accent)' : 'var(--border)'};background:${isSel ? 'var(--bg-selected)' : 'var(--bg-surface)'};display:flex;flex-direction:column;gap:5px;cursor:pointer;min-width:0">
                  <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;flex-wrap:wrap">
                    <div style="display:inline-flex;align-items:center;gap:6px;flex-wrap:wrap;min-width:0">
                      <span class="mono" style="font-weight:650;color:var(--fg-strong)">${esc(ev.age)}</span>
                      ${!isSingle ? `<button type="button" class="pill-btn" style="height:22px;padding:0 7px;font-size:11px" data-ta-member="${ev.memberId}">${esc(ev.member)}</button>` : ''}
                      ${isInc2 ? `<span class="ver-chip" style="font-size:10px;padding:0 4px">${esc(ev.ver)}</span>` : ''}
                      <span class="badge ${ev.size === 'major' ? 'warn' : 'neutral'}" style="font-size:10.5px">${esc(ev.sizeLabel)} · ${esc(ev.typeLabel)}</span>
                    </div>
                    <div style="display:inline-flex;align-items:center;gap:8px;flex-shrink:0">
                      <span class="badge ${ev.outcomeTone}" style="font-size:10.5px">${esc(ev.outcome)}</span>
                      <span class="mono" style="font-weight:700;color:${ev.cost >= 2 ? 'var(--accent-strong)' : 'var(--fg-strong)'}">$${ev.cost.toFixed(2)} <span class="dim" style="font-weight:500">· ${esc(ev.tokens)}</span></span>
                    </div>
                  </div>
                  <div style="font-weight:600;font-size:13px;color:var(--fg-strong);line-height:1.32">${esc(ev.title)}</div>
                  <div class="mono dim" style="font-size:11px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap" title="${esc(ev.systemAction)}">⚡ ${esc(ev.systemAction)}</div>
                </article>`;
              }).join('') : `<div class="dim" style="padding:16px">Keine Entscheidungen in diesem Filter.</div>`}
            </div>
          </section>

          <!-- Decision Cost & System Execution Inspector -->
          ${selectedEv ? `
            <aside class="inspector-panel" aria-label="Decision telemetry inspector">
              <div style="display:flex;align-items:center;justify-content:space-between;gap:6px">
                <span class="mono dim"><strong>${esc(selectedEv.id)}</strong> · ${esc(selectedEv.when)}</span>
                <span class="badge ${selectedEv.size === 'major' ? 'warn' : 'neutral'}">${esc(selectedEv.sizeLabel)} · ${esc(selectedEv.typeLabel)}</span>
              </div>
              <div>
                <h2 style="margin:0 0 4px;font-size:15.5px;color:var(--fg-strong);line-height:1.3">${esc(selectedEv.title)}</h2>
                <div class="dim" style="font-size:12px">Actor: <strong style="color:var(--fg-strong)">${esc(selectedEv.member)}</strong> ${isInc2 ? `<span class="ver-chip">${esc(selectedEv.ver)}</span>` : ''}</div>
              </div>
              <div style="padding:9px 11px;border-radius:var(--radius-sm);background:var(--bg-subtle);border:1px solid var(--border);font-size:12px">
                <div class="drawer-section-title" style="margin-bottom:4px">Trigger &amp; System Interaction</div>
                <div style="margin-bottom:4px"><span class="dim">Trigger:</span> <strong>${esc(selectedEv.trigger)}</strong></div>
                <div class="mono" style="font-size:11px;color:var(--accent-strong);overflow-wrap:anywhere">⚡ ${esc(selectedEv.systemAction)}</div>
              </div>
              <div>
                <h3 class="drawer-section-title">Cost &amp; Token Breakdown (Wie teuer war diese Entscheidung?)</h3>
                <div style="display:flex;align-items:baseline;justify-content:space-between;padding:8px 10px;border-radius:var(--radius-sm);background:var(--accent-soft);border:1px solid var(--accent-border);margin-bottom:8px">
                  <span style="font-size:12px;font-weight:600;color:var(--accent-strong)">Estimated decision cost</span>
                  <span class="mono" style="font-size:18px;font-weight:700;color:var(--fg-strong)">$${selectedEv.cost.toFixed(2)}</span>
                </div>
                <dl class="meta-grid" style="grid-template-columns:108px 1fr">
                  <dt>Total tokens</dt><dd class="mono">${esc(selectedEv.tokens)} (${selectedEv.calls} model calls · ${esc(selectedEv.duration)})</dd>
                  <dt>Input / Cache</dt><dd class="mono">${esc(selectedEv.inputTok)}</dd>
                  <dt>Reasoning</dt><dd class="mono">${esc(selectedEv.thinkTok)}</dd>
                  <dt>Output</dt><dd class="mono">${esc(selectedEv.outputTok)}</dd>
                </dl>
              </div>
              <div>
                <h3 class="drawer-section-title">Measured Outcome &amp; Version Pins</h3>
                <div style="margin-bottom:6px"><span class="badge ${selectedEv.outcomeTone}">${esc(selectedEv.outcome)}</span></div>
                ${isInc2 ? `<div style="display:flex;flex-wrap:wrap;gap:5px">${selectedEv.pins.map(p => `<span class="ver-chip current">${esc(p)}</span>`).join('')}</div>` : ''}
              </div>
              <div style="display:flex;gap:6px;flex-wrap:wrap">
                <button class="pill-btn" type="button" data-ta-member="${selectedEv.memberId}">Alle von ${esc(selectedEv.member)} →</button>
                <button class="pill-btn" type="button" data-open-on-chart="${selectedEv.memberId}">Org Chart →</button>
              </div>
            </aside>
          ` : ''}
        </div>
      `;
    }

    if (tab === 'assignments') {
      const tplById = id => extState.roleTemplates.find(t => t.id === id);
      const enriched = extState.roleAssignments.map(a => {
        const tpl = tplById(a.roleId) || { title: a.roleId, ver: 'v1', category: 'Role' };
        const status = !a.actor ? 'vacant' : (a.pinnedVer !== tpl.ver ? 'drift' : 'synced');
        return { ...a, tpl, status };
      });
      const syncedCnt = enriched.filter(x => x.status === 'synced').length;
      const driftCnt = enriched.filter(x => x.status === 'drift').length;
      const vacantCnt = enriched.filter(x => x.status === 'vacant').length;
      const visible = enriched.filter(x => {
        if (extState.assignScopeFilter !== 'all' && x.scope !== extState.assignScopeFilter) return false;
        if (extState.assignStatusFilter !== 'all' && x.status !== extState.assignStatusFilter) return false;
        return true;
      });
      return subnav + `
        <div class="page-head">
          <div class="page-head-left">
            <h1 class="page-title">Role assignments</h1>
            <span class="page-meta">Concrete Scope × Role × Actor bindings · ${enriched.length} slots = ${syncedCnt} synced + ${driftCnt} drift + ${vacantCnt} vacant</span>
          </div>
          <div class="page-head-right">
            <button class="pill-btn primary" type="button" data-otab="catalogue">+ Assign from catalogue</button>
          </div>
        </div>

        <section class="kpi-strip">
          <button type="button" class="kpi-card clickable" data-asg-st="all"><span class="kpi-label">Total role slots</span><div class="kpi-value">${enriched.length}</div><div class="kpi-sub">Across Installation, AGT, TE &amp; QS</div></button>
          <button type="button" class="kpi-card clickable" data-asg-st="synced"><span class="kpi-label">Synced to latest</span><div class="kpi-value" style="color:var(--state-ok)">${syncedCnt}</div><div class="kpi-sub">Running current role charter version</div></button>
          <button type="button" class="kpi-card clickable" data-asg-st="drift"><span class="kpi-label">Version drift</span><div class="kpi-value" style="color:var(--state-warn)">${driftCnt}</div><div class="kpi-sub">Bound to superseded role version</div></button>
          <button type="button" class="kpi-card clickable" data-asg-st="vacant"><span class="kpi-label">Coverage gaps</span><div class="kpi-value" style="color:var(--state-danger)">${vacantCnt}</div><div class="kpi-sub">Required role currently unassigned</div></button>
        </section>

        <div class="toolbar">
          <div class="toolbar-group">
            <select class="select-compact" id="asgScopeSelect" aria-label="Filter scope">
              <option value="all" ${extState.assignScopeFilter === 'all' ? 'selected' : ''}>All scopes</option>
              <option value="Installation" ${extState.assignScopeFilter === 'Installation' ? 'selected' : ''}>Installation</option>
              <option value="AGT" ${extState.assignScopeFilter === 'AGT' ? 'selected' : ''}>Agent Studio (AGT)</option>
              <option value="TE" ${extState.assignScopeFilter === 'TE' ? 'selected' : ''}>Token Economy (TE)</option>
              <option value="QS" ${extState.assignScopeFilter === 'QS' ? 'selected' : ''}>Quality Studio (QS)</option>
            </select>
            <div class="seg" role="group" aria-label="Filter assignment state">
              ${[['all', 'All'], ['synced', 'Synced'], ['drift', 'Drift'], ['vacant', 'Vacant']].map(([k, lbl]) => `
                <button type="button" class="${extState.assignStatusFilter === k ? 'active' : ''}" data-asg-st="${k}">${lbl}</button>
              `).join('')}
            </div>
          </div>
          <span class="dim" style="font-size:12px">Showing ${visible.length} of ${enriched.length} assignments</span>
        </div>

        <section class="panel">
          <div style="overflow-x:auto">
            <table class="data-table">
              <thead>
                <tr><th>Role blueprint</th><th>Scope</th><th>Assigned actor</th><th>Version &amp; sync</th><th class="r">Actions</th></tr>
              </thead>
              <tbody>
                ${visible.map(a => {
                  const isEditing = extState.editingAssignId === a.id;
                  return `
                  <tr>
                    <td>
                      <div style="font-weight:650;color:var(--fg-strong)">${esc(a.tpl.title)}</div>
                      <div class="dim mono" style="font-size:11px">Latest ${esc(a.tpl.ver)} · ${esc(a.tpl.model || '')}</div>
                    </td>
                    <td><span class="proj-tag">${esc(a.scope)}</span> <span class="dim" style="font-size:12px">${esc(a.scopeLabel)}</span></td>
                    <td>
                      ${isEditing ? `
                        <form class="asg-inline-form" data-asg-save="${a.id}" style="display:flex;gap:6px;align-items:center">
                          <input class="input-compact" style="min-width:140px;height:26px" name="actor" value="${esc(a.actor || '')}" placeholder="Team member or human name" required>
                          <button class="pill-btn primary" style="height:26px;font-size:11.5px" type="submit">Save</button>
                          <button class="pill-btn" style="height:26px;font-size:11.5px" type="button" data-asg-cancel="1">Cancel</button>
                        </form>
                      ` : a.actor ? `
                        <strong style="color:var(--fg-strong)">${esc(a.actor)}</strong>
                        <span class="badge neutral" style="margin-left:5px">${esc(a.actorKind)}</span>
                      ` : `<span class="badge danger">Unassigned coverage gap</span>`}
                    </td>
                    <td>
                      ${a.status === 'synced' ? `<span class="ver-chip current">${esc(a.pinnedVer)} · Synced</span>` : ''}
                      ${a.status === 'drift' ? `<span class="ver-chip stale">${esc(a.pinnedVer)} → ${esc(a.tpl.ver)} drift</span>` : ''}
                      ${a.status === 'vacant' ? `<span class="dim">Target ${esc(a.tpl.ver)}</span>` : ''}
                    </td>
                    <td class="r">
                      <div style="display:inline-flex;gap:5px;justify-content:flex-end">
                        ${a.status === 'drift' ? `<button class="pill-btn primary" style="height:26px;font-size:11.5px" type="button" data-asg-sync="${a.id}">Sync to ${esc(a.tpl.ver)}</button>` : ''}
                        ${a.status === 'vacant' ? `<button class="pill-btn primary" style="height:26px;font-size:11.5px" type="button" data-asg-edit="${a.id}">Fill gap</button>` : `<button class="pill-btn" style="height:26px;font-size:11.5px" type="button" data-asg-edit="${a.id}">Reassign</button>`}
                        ${a.chartNode ? `<button class="pill-btn" style="height:26px;font-size:11.5px" type="button" data-open-on-chart="${a.chartNode}">Chart →</button>` : ''}
                      </div>
                    </td>
                  </tr>`;
                }).join('')}
              </tbody>
            </table>
          </div>
        </section>
      `;
    }

    if (tab === 'catalogue') {
      const cats = ['all', 'Leadership', 'Quality & Gate', 'Advisory & Monitor'];
      const templates = extState.roleTemplates.filter(t => extState.catFilter === 'all' || t.category === extState.catFilter);
      return subnav + `
        <div class="page-head">
          <div class="page-head-left">
            <h1 class="page-title">Role catalogue</h1>
            <span class="page-meta">${extState.roleTemplates.length} reusable versioned role blueprints · Authority boundaries, bound instructions &amp; model tiers</span>
          </div>
          <div class="page-head-right">
            <div class="seg" role="group" aria-label="Filter role category">
              ${cats.map(c => `<button type="button" class="${extState.catFilter === c ? 'active' : ''}" data-cat-tpl="${c}">${c === 'all' ? 'All' : c}</button>`).join('')}
            </div>
            <button class="pill-btn primary" type="button" id="newRoleTplBtn">+ New role template</button>
          </div>
        </div>

        <div class="two-col">
          ${templates.map(t => {
            const boundCount = extState.roleAssignments.filter(a => a.roleId === t.id && a.actor).length;
            const driftCount = extState.roleAssignments.filter(a => a.roleId === t.id && a.actor && a.pinnedVer !== t.ver).length;
            const isAssigning = extState.assigningRoleId === t.id;
            return `
            <section class="panel" style="margin-bottom:0">
              <div class="panel-head">
                <div>
                  <div style="display:flex;align-items:center;gap:6px;margin-bottom:2px">
                    <h2 class="panel-title">${esc(t.title)}</h2>
                    <span class="ver-chip ${driftCount > 0 ? 'stale' : 'current'}">${esc(t.ver)}</span>
                    ${t.isNew ? '<span class="badge info">NEW</span>' : ''}
                  </div>
                  <span class="panel-sub">${esc(t.category)} · <span class="mono">${esc(t.model)}</span> · <span class="mono">${esc(t.prompt)}</span></span>
                </div>
                <span class="badge ${boundCount > 0 ? 'neutral' : 'warn'}">${boundCount} active${driftCount > 0 ? ` · ${driftCount} drift` : ''}</span>
              </div>
              <div class="panel-body" style="display:flex;flex-direction:column;gap:10px">
                <p style="margin:0;font-size:12.5px">${esc(t.remit)}</p>
                <div class="two-col" style="gap:8px">
                  <div style="padding:8px 10px;border-radius:var(--radius-sm);background:var(--state-ok-bg);font-size:12px">
                    <strong style="color:var(--state-ok);display:block;margin-bottom:3px">Decides autonomously</strong>
                    <ul style="margin:0;padding-left:15px">${t.decides.map(d => `<li>${esc(d)}</li>`).join('')}</ul>
                  </div>
                  <div style="padding:8px 10px;border-radius:var(--radius-sm);background:var(--state-warn-bg);font-size:12px">
                    <strong style="color:var(--state-warn);display:block;margin-bottom:3px">Must escalate</strong>
                    <ul style="margin:0;padding-left:15px">${t.escalates.map(e => `<li>${esc(e)}</li>`).join('')}</ul>
                  </div>
                </div>
                ${isAssigning ? `
                  <form class="tpl-assign-form" data-tpl-assign-save="${t.id}" style="display:flex;gap:6px;flex-wrap:wrap;padding-top:6px;border-top:1px solid var(--border-subtle)">
                    <select class="select-compact" name="scope" style="height:28px">
                      <option value="AGT|Agent Studio">Agent Studio (AGT)</option>
                      <option value="TE|Token Economy">Token Economy (TE)</option>
                      <option value="QS|Quality Studio">Quality Studio (QS)</option>
                      <option value="Installation|Installation">Installation</option>
                    </select>
                    <input class="input-compact" style="flex:1;min-width:130px;height:28px" name="actor" placeholder="Team member or human name…" value="${esc(t.title)}" required>
                    <button class="pill-btn primary" style="height:28px;font-size:12px" type="submit">Assign ${esc(t.ver)}</button>
                    <button class="pill-btn" style="height:28px;font-size:12px" type="button" data-tpl-assign-cancel="1">Cancel</button>
                  </form>
                ` : `
                  <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;padding-top:6px;border-top:1px solid var(--border-subtle)">
                    <button class="pill-btn primary" style="height:27px;font-size:12px" type="button" data-tpl-assign-open="${t.id}">Assign to project / scope</button>
                    <button class="pill-btn" style="height:27px;font-size:12px" type="button" data-otab="assignments">View assignments (${boundCount}) →</button>
                  </div>
                `}
              </div>
            </section>`;
          }).join('')}
        </div>
      `;
    }

    // Default: Interactive Organization Chart Canvas
    const editing = !!state.orgEditing;
    return subnav + `
      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">Organization chart</h1>
          <span class="page-meta">${state.orgNodes.length} positions · Drag cards to arrange · Drag background to pan · Click to inspect &amp; edit</span>
        </div>
        <div class="page-head-right">
          ${isInc2 ? `<button class="pill-btn" type="button" data-sim-impact="${sel.id}">Simulate impact (${esc(sel.version || 'v1')} → v${parseInt((sel.version || 'v1').slice(1)) + 1})</button>` : ''}
          <button class="pill-btn primary" type="button" id="addOrgPosBtn">+ Add position</button>
        </div>
      </div>

      <div class="org-layout">
        <div class="canvas-shell">
          <div class="canvas-bar">
            <div style="display:flex;align-items:center;gap:14px;font-size:12px;color:var(--fg-dim)">
              <span><strong style="color:var(--fg-strong)">—</strong> Reports to</span>
              <span><strong style="color:var(--accent)">- -</strong> Independent opinion / Monitor</span>
            </div>
            <div style="display:flex;align-items:center;gap:6px">
              <button class="pill-btn" style="height:26px;padding:0 8px" type="button" data-zoom="-0.1">−</button>
              <span class="mono dim" style="min-width:42px;text-align:center">${Math.round((state.orgZoom || 1) * 100)}%</span>
              <button class="pill-btn" style="height:26px;padding:0 8px" type="button" data-zoom="0.1">+</button>
              <button class="pill-btn" style="height:26px;padding:0 8px" type="button" data-zoom="reset">Fit</button>
            </div>
          </div>
          <div class="canvas-stage" id="orgStage">
            <div class="canvas-world" id="orgWorld" style="transform:translate(${panX}px,${panY}px) scale(${state.orgZoom || 1})">
              <svg class="org-svg" id="orgSvg" width="1600" height="1000" viewBox="0 0 1600 1000" style="width:1600px;height:1000px;overflow:visible"></svg>
              ${state.orgNodes.map(n => {
                const prof = extState.teamProfiles.find(p => p.id === n.id);
                return `
                <div class="org-node ${n.id === sel.id ? 'selected' : ''} ${n.isNew ? 'steward-node' : ''}" style="left:${n.x}px;top:${n.y}px" data-org-node="${n.id}" tabindex="0">
                  <div class="org-node-scope" style="justify-content:space-between">
                    <span>${esc(n.actor)} · ${esc(n.scope)}</span>
                    ${isInc2 ? `<span class="ver-chip ${n.recentlyChanged ? 'stale' : ''}">${esc(n.version || 'v1')}</span>` : ''}
                  </div>
                  <div class="org-node-title">${esc(n.title)} ${n.isNew ? '<span class="badge info" style="font-size:10px;padding:0 5px">NEW</span>' : ''}</div>
                  <div class="org-node-remit">${esc(n.remit)}</div>
                  ${prof ? `<div style="margin-top:6px;padding-top:5px;border-top:1px solid var(--border-subtle);display:flex;justify-content:space-between;font-size:10.5px" class="mono dim"><span>${prof.dec24h} dec · ${esc(prof.lastActive)}</span><strong style="color:var(--accent-strong)">$${prof.cost24h.toFixed(2)}</strong></div>` : ''}
                </div>`;
              }).join('')}
            </div>
          </div>
        </div>

        <aside class="inspector-panel" aria-label="Selected position inspector">
          <div style="display:flex;align-items:center;justify-content:space-between;gap:8px">
            <span class="badge ${sel.isNew ? 'info' : 'neutral'}">${esc(sel.actor)} · ${esc(sel.scope)}</span>
            ${isInc2 ? `<span class="ver-chip current">${esc(sel.version || 'v1')}</span>` : `<span class="mono faint">#${esc(sel.id)}</span>`}
          </div>

          ${editing ? `
            <form id="orgEditForm" style="display:flex;flex-direction:column;gap:8px">
              <label style="font-size:11.5px;font-weight:600">Title<input class="input-compact" style="width:100%;margin-top:3px" name="title" value="${esc(sel.title)}" required></label>
              <label style="font-size:11.5px;font-weight:600">Scope<input class="input-compact" style="width:100%;margin-top:3px" name="scope" value="${esc(sel.scope)}" required></label>
              <label style="font-size:11.5px;font-weight:600">Remit<textarea name="remit" rows="3" style="width:100%;margin-top:3px;padding:6px 8px;border:1px solid var(--border);border-radius:var(--radius-sm);background:var(--bg-canvas);font:inherit;font-size:12.5px">${esc(sel.remit)}</textarea></label>
              <label style="font-size:11.5px;font-weight:600">Reports to
                <select class="select-compact" name="reportsTo" style="width:100%;margin-top:3px">
                  <option value="">None (top authority / advisory)</option>
                  ${state.orgNodes.filter(x => x.id !== sel.id).map(x => `<option value="${esc(x.id)}" ${sel.reportsTo === x.id ? 'selected' : ''}>${esc(x.title)}</option>`).join('')}
                </select>
              </label>
              <div style="display:flex;gap:8px;margin-top:4px">
                <button class="pill-btn primary" type="submit">${isInc2 ? `Save as v${parseInt((sel.version || 'v1').slice(1)) + 1}` : 'Save changes'}</button>
                <button class="pill-btn" type="button" id="orgCancelEditBtn">Cancel</button>
              </div>
            </form>
          ` : `
            <div>
              <h2 style="margin:0 0 6px;font-size:17px;color:var(--fg-strong)">${esc(sel.title)}</h2>
              <p style="margin:0;font-size:13px;color:var(--fg)">${esc(sel.remit)}</p>
            </div>
            <div style="display:flex;gap:8px;flex-wrap:wrap">
              <button class="pill-btn primary" type="button" id="orgStartEditBtn">Edit position</button>
              <button class="pill-btn" type="button" id="addReportBtn">+ Add report</button>
              ${extState.teamProfiles.some(p => p.id === sel.id) ? `<button class="pill-btn" type="button" data-ta-member-jump="${sel.id}">Activity &amp; costs →</button>` : ''}
            </div>
            ${isInc2 && sel.changeImpact ? `
              <div style="padding:10px 11px;border-radius:var(--radius-sm);background:var(--state-warn-bg);border:1px solid var(--state-warn-border);font-size:12px">
                <strong style="color:var(--state-warn);display:block;margin-bottom:4px">Change impact preview</strong>
                <div style="display:flex;gap:10px;margin-bottom:4px" class="mono">
                  <span><strong>${sel.changeImpact.cards}</strong> cards</span>
                  <span><strong>${sel.changeImpact.roles}</strong> roles</span>
                  <span><strong>${sel.changeImpact.goals}</strong> goals</span>
                </div>
                <div>${esc(sel.changeImpact.note)}</div>
              </div>
            ` : ''}
            ${isInc2 && sel.recentlyChanged ? `<button class="pill-btn" type="button" data-open-chg="${sel.recentlyChanged}">Inspect ${esc(sel.recentlyChanged)} before/after impact →</button>` : ''}
            <div>
              <h3 class="drawer-section-title">Decision rights${isInc2 ? ` (${esc(sel.version || 'v1')})` : ''}</h3>
              <ul style="margin:0;padding-left:18px;font-size:12.5px;display:flex;flex-direction:column;gap:4px">
                ${(sel.rights || []).map(r => `<li>${esc(r)}</li>`).join('')}
              </ul>
            </div>
            <div>
              <h3 class="drawer-section-title">Reporting &amp; connections</h3>
              <dl class="meta-grid" style="grid-template-columns:100px 1fr">
                <dt>Reports to</dt>
                <dd>${sel.reportsTo ? esc(state.orgNodes.find(x => x.id === sel.reportsTo)?.title || sel.reportsTo) : '<span class="dim">Top authority</span>'}</dd>
                <dt>Direct reports</dt>
                <dd>${state.orgNodes.filter(x => x.reportsTo === sel.id).map(x => esc(x.title)).join(', ') || '<span class="dim">None</span>'}</dd>
              </dl>
            </div>
          `}
        </aside>
      </div>
    `;
  }

  function bindOrgEvents(viewRoot, state, D, isInc2, rerender) {
    viewRoot.querySelectorAll('[data-otab]').forEach(b => b.addEventListener('click', () => {
      state.orgTab = b.dataset.otab;
      state.orgEditing = false;
      rerender();
    }));
    viewRoot.querySelectorAll('[data-open-on-chart]').forEach(b => b.addEventListener('click', () => {
      state.orgSelectedId = b.dataset.openOnChart;
      state.orgTab = 'hierarchy';
      state.orgEditing = false;
      rerender();
    }));

    // Team Activity interactive controls (Gesamtliste vs Einzelansicht, size/type filters, decision telemetry inspector)
    viewRoot.querySelectorAll('[data-ta-view]').forEach(b => b.addEventListener('click', () => { extState.teamActivityView = b.dataset.taView; rerender(); }));
    viewRoot.querySelectorAll('[data-ta-range]').forEach(b => b.addEventListener('click', () => { extState.teamRange = b.dataset.taRange; rerender(); }));
    viewRoot.querySelectorAll('[data-ta-size]').forEach(b => b.addEventListener('click', () => { extState.teamSizeFilter = b.dataset.taSize; rerender(); }));
    viewRoot.querySelectorAll('[data-ta-type]').forEach(b => b.addEventListener('click', () => { extState.teamTypeFilter = b.dataset.taType; rerender(); }));
    viewRoot.querySelectorAll('[data-ta-member]').forEach(b => b.addEventListener('click', e => {
      e.stopPropagation();
      extState.teamActivityMember = b.dataset.taMember;
      extState.teamActivityView = 'member';
      extState.selectedDecisionId = null;
      rerender();
    }));
    viewRoot.querySelectorAll('[data-ta-member-jump]').forEach(b => b.addEventListener('click', () => {
      extState.teamActivityMember = b.dataset.taMemberJump;
      extState.teamActivityView = 'member';
      state.orgTab = 'activity';
      rerender();
    }));
    viewRoot.querySelectorAll('[data-ta-ev]').forEach(r => r.addEventListener('click', () => {
      extState.selectedDecisionId = r.dataset.taEv;
      rerender();
    }));

    // Role Assignments interactive controls (filter, sync version drift, reassign / fill gap)
    const asgScope = document.getElementById('asgScopeSelect');
    if (asgScope) asgScope.addEventListener('change', e => { extState.assignScopeFilter = e.target.value; rerender(); });
    viewRoot.querySelectorAll('[data-asg-st]').forEach(b => b.addEventListener('click', () => { extState.assignStatusFilter = b.dataset.asgSt; rerender(); }));
    viewRoot.querySelectorAll('[data-asg-sync]').forEach(b => b.addEventListener('click', () => {
      const a = extState.roleAssignments.find(x => x.id === b.dataset.asgSync);
      const tpl = a && extState.roleTemplates.find(t => t.id === a.roleId);
      if (a && tpl) a.pinnedVer = tpl.ver;
      rerender();
    }));
    viewRoot.querySelectorAll('[data-asg-edit]').forEach(b => b.addEventListener('click', () => { extState.editingAssignId = b.dataset.asgEdit; rerender(); }));
    viewRoot.querySelectorAll('[data-asg-cancel]').forEach(b => b.addEventListener('click', () => { extState.editingAssignId = null; rerender(); }));
    viewRoot.querySelectorAll('[data-asg-save]').forEach(f => f.addEventListener('submit', e => {
      e.preventDefault();
      const a = extState.roleAssignments.find(x => x.id === f.dataset.asgSave);
      const tpl = a && extState.roleTemplates.find(t => t.id === a.roleId);
      const fd = new FormData(f);
      if (a) {
        a.actor = String(fd.get('actor') || '').trim() || a.actor;
        a.actorKind = 'Team member';
        if (!a.pinnedVer && tpl) a.pinnedVer = tpl.ver;
      }
      extState.editingAssignId = null;
      rerender();
    }));

    // Role Catalogue interactive controls (filter category, assign blueprint -> creates live assignment, create template)
    viewRoot.querySelectorAll('[data-cat-tpl]').forEach(b => b.addEventListener('click', () => { extState.catFilter = b.dataset.catTpl; rerender(); }));
    viewRoot.querySelectorAll('[data-tpl-assign-open]').forEach(b => b.addEventListener('click', () => { extState.assigningRoleId = b.dataset.tplAssignOpen; rerender(); }));
    viewRoot.querySelectorAll('[data-tpl-assign-cancel]').forEach(b => b.addEventListener('click', () => { extState.assigningRoleId = null; rerender(); }));
    viewRoot.querySelectorAll('[data-tpl-assign-save]').forEach(f => f.addEventListener('submit', e => {
      e.preventDefault();
      const tpl = extState.roleTemplates.find(t => t.id === f.dataset.tplAssignSave);
      const fd = new FormData(f);
      const [scope, scopeLabel] = String(fd.get('scope') || 'AGT|Agent Studio').split('|');
      const actor = String(fd.get('actor') || tpl?.title || 'Assigned role').trim();
      if (tpl) {
        extState.roleAssignments.unshift({
          id: 'asg-' + (extState.roleAssignments.length + 1),
          roleId: tpl.id,
          scope,
          scopeLabel,
          actor,
          actorKind: 'Team member',
          pinnedVer: tpl.ver,
          chartNode: 'chief-of-staff',
        });
      }
      extState.assigningRoleId = null;
      state.orgTab = 'assignments';
      rerender();
    }));
    const newTplBtn = document.getElementById('newRoleTplBtn');
    if (newTplBtn) newTplBtn.addEventListener('click', () => {
      const idx = extState.roleTemplates.length + 1;
      extState.roleTemplates.unshift({
        id: 'tpl-custom-' + idx,
        title: `Custom Specialist #${idx}`,
        ver: 'v1',
        category: 'Quality & Gate',
        model: 'gpt-6.2-sol · med',
        prompt: 'custom-charter@v1',
        isNew: true,
        remit: 'Newly drafted role blueprint in local preview. Assign to any project scope to activate.',
        decides: ['Execute scoped specialist checks'],
        escalates: ['Cross-project policy changes'],
      });
      rerender();
    });

    const startEdit = document.getElementById('orgStartEditBtn');
    if (startEdit) startEdit.addEventListener('click', () => { state.orgEditing = true; rerender(); });
    const cancelEdit = document.getElementById('orgCancelEditBtn');
    if (cancelEdit) cancelEdit.addEventListener('click', () => { state.orgEditing = false; rerender(); });
    const editForm = document.getElementById('orgEditForm');
    if (editForm) {
      editForm.addEventListener('submit', e => {
        e.preventDefault();
        const fd = new FormData(editForm);
        const node = state.orgNodes.find(n => n.id === state.orgSelectedId);
        if (node) {
          node.title = String(fd.get('title') || node.title).trim();
          node.scope = String(fd.get('scope') || node.scope).trim();
          node.remit = String(fd.get('remit') || node.remit).trim();
          node.reportsTo = String(fd.get('reportsTo') || '') || null;
          if (isInc2 && node.version) {
            const nextV = 'v' + (parseInt(node.version.slice(1)) + 1);
            node.version = nextV;
            node.recentlyChanged = 'CH-AGT-28';
          }
        }
        state.orgEditing = false;
        rerender();
      });
    }

    const addPosition = (parentId) => {
      const n = state.orgNodes.length + 1;
      const id = 'pos-' + n;
      const parent = state.orgNodes.find(x => x.id === parentId) || state.orgNodes[1];
      const siblings = state.orgNodes.filter(x => x.reportsTo === parent?.id).length;
      state.orgNodes.push({
        id,
        version: 'v1',
        x: Math.max(20, (parent ? parent.x : 180) + (siblings - 1) * 235),
        y: (parent ? parent.y + 148 : 300),
        scope: 'Agent Studio',
        actor: 'Team member',
        title: `New role #${n}`,
        remit: 'Added interactively in preview. Click Edit position to customize remit and rights.',
        reportsTo: parent ? parent.id : null,
        advises: [],
        directReports: [],
        rights: ['Scoped task execution'],
        changeImpact: { cards: 0, roles: 1, goals: 1, note: 'New role v1 tracked by Ellis (Organisation).' },
      });
      state.orgSelectedId = id;
      state.orgTab = 'hierarchy';
      state.orgEditing = false;
      rerender();
    };
    const addOrg = document.getElementById('addOrgPosBtn');
    if (addOrg) addOrg.addEventListener('click', () => addPosition('chief-of-staff'));
    const addRep = document.getElementById('addReportBtn');
    if (addRep) addRep.addEventListener('click', () => addPosition(state.orgSelectedId));

    // Zoom
    viewRoot.querySelectorAll('[data-zoom]').forEach(b => b.addEventListener('click', () => {
      const z = b.dataset.zoom;
      if (z === 'reset') { state.orgZoom = 1; state.orgPanX = 0; state.orgPanY = 0; }
      else state.orgZoom = Math.min(1.4, Math.max(0.6, +((state.orgZoom || 1) + parseFloat(z)).toFixed(2)));
      rerender();
    }));

    // Real Drag-to-Move Nodes + Drag-to-Pan Canvas + Pixel-Exact Measured SVG Connectors!
    const stage = document.getElementById('orgStage');
    const world = document.getElementById('orgWorld');
    if (!stage || !world) return;

    function syncOrgConnectors() {
      const svg = document.getElementById('orgSvg');
      if (!svg) return;
      const boxMap = new Map();
      world.querySelectorAll('[data-org-node]').forEach(el => {
        boxMap.set(el.dataset.orgNode, {
          x: el.offsetLeft,
          y: el.offsetTop,
          w: el.offsetWidth,
          h: el.offsetHeight,
        });
      });
      const lines = [];
      for (const n of state.orgNodes) {
        const nb = boxMap.get(n.id);
        if (!nb) continue;
        if (n.reportsTo) {
          const pb = boxMap.get(n.reportsTo);
          if (pb) {
            const x1 = Math.round(pb.x + pb.w / 2);
            const y1 = Math.round(pb.y + pb.h);
            const x2 = Math.round(nb.x + nb.w / 2);
            const y2 = Math.round(nb.y);
            const midY = Math.round((y1 + y2) / 2);
            lines.push(`<path d="M${x1} ${y1} V${midY} H${x2} V${y2}" fill="none" stroke="var(--border-strong)" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/>`);
            lines.push(`<circle cx="${x1}" cy="${y1}" r="3" fill="var(--border-strong)"/>`);
            lines.push(`<circle cx="${x2}" cy="${y2}" r="3" fill="var(--accent)"/>`);
          }
        }
        for (const advId of (n.advises || [])) {
          const tb = boxMap.get(advId);
          if (tb) {
            const fromLeft = (nb.x + nb.w / 2) < (tb.x + tb.w / 2);
            const x1 = Math.round(fromLeft ? nb.x + nb.w : nb.x);
            const y1 = Math.round(nb.y + nb.h / 2);
            const x2 = Math.round(fromLeft ? tb.x : tb.x + tb.w);
            const y2 = Math.round(tb.y + tb.h / 2);
            const midX = Math.round((x1 + x2) / 2);
            lines.push(`<path d="M${x1} ${y1} H${midX} V${y2} H${x2}" fill="none" stroke="var(--accent)" stroke-width="1.8" stroke-dasharray="5 4" stroke-linecap="round" stroke-linejoin="round"/>`);
            lines.push(`<circle cx="${x2}" cy="${y2}" r="3" fill="var(--accent)"/>`);
          }
        }
      }
      svg.innerHTML = lines.join('');
    }

    // Draw pixel-exact connectors immediately after DOM layout
    requestAnimationFrame(syncOrgConnectors);

    let dragMode = null; // 'node' | 'pan'
    let dragNode = null;
    let dragEl = null;
    let startX = 0, startY = 0, origX = 0, origY = 0, moved = false;

    viewRoot.querySelectorAll('[data-org-node]').forEach(el => {
      el.addEventListener('mousedown', e => {
        if (e.button !== 0) return;
        e.stopPropagation();
        dragMode = 'node';
        dragEl = el;
        dragNode = state.orgNodes.find(n => n.id === el.dataset.orgNode);
        startX = e.clientX; startY = e.clientY;
        origX = dragNode.x; origY = dragNode.y;
        moved = false;
      });
    });

    stage.addEventListener('mousedown', e => {
      if (e.button !== 0 || e.target.closest('[data-org-node]')) return;
      dragMode = 'pan';
      startX = e.clientX; startY = e.clientY;
      origX = state.orgPanX || 0; origY = state.orgPanY || 0;
      moved = false;
    });

    const onMove = e => {
      if (!dragMode) return;
      const dx = e.clientX - startX;
      const dy = e.clientY - startY;
      if (Math.abs(dx) > 3 || Math.abs(dy) > 3) moved = true;
      const zoom = state.orgZoom || 1;
      if (dragMode === 'node' && dragNode && dragEl) {
        dragNode.x = Math.round(Math.max(8, origX + dx / zoom));
        dragNode.y = Math.round(Math.max(8, origY + dy / zoom));
        dragEl.style.left = dragNode.x + 'px';
        dragEl.style.top = dragNode.y + 'px';
        syncOrgConnectors();
      } else if (dragMode === 'pan') {
        state.orgPanX = Math.round(origX + dx);
        state.orgPanY = Math.round(origY + dy);
        world.style.transform = `translate(${state.orgPanX}px,${state.orgPanY}px) scale(${zoom})`;
      }
    };

    const onUp = () => {
      if (!dragMode) return;
      const wasNode = dragMode === 'node';
      const clickedNode = dragNode;
      dragMode = null; dragNode = null; dragEl = null;
      window.removeEventListener('mousemove', onMove);
      window.removeEventListener('mouseup', onUp);
      if (wasNode && clickedNode && !moved) {
        state.orgSelectedId = clickedNode.id;
        state.orgEditing = false;
        rerender();
      }
    };

    stage.addEventListener('mousedown', () => {
      window.addEventListener('mousemove', onMove);
      window.addEventListener('mouseup', onUp);
    }, { capture: true });
  }

  function bindExtended(viewRoot, rerender) {
    viewRoot.querySelectorAll('[data-ext-chat-tab]').forEach(b => b.addEventListener('click', () => { extState.chatTab = b.dataset.extChatTab; rerender(); }));
    viewRoot.querySelectorAll('[data-ext-chat-sel]').forEach(el => el.addEventListener('click', () => { extState.activeChatId = el.dataset.extChatSel; rerender(); }));
    const chatForm = document.getElementById('extChatForm');
    if (chatForm) {
      chatForm.addEventListener('submit', e => {
        e.preventDefault();
        const inp = document.getElementById('extChatInput');
        const txt = inp?.value.trim();
        if (!txt) return;
        const list = extState.chats.filter(c => c.status === extState.chatTab);
        const active = list.find(c => c.id === extState.activeChatId) || list[0];
        if (active) active.messages.push({ from: 'You (Operator)', time: 'Just now', text: txt });
        rerender();
      });
    }
    viewRoot.querySelectorAll('[data-ext-goal-tab]').forEach(b => b.addEventListener('click', () => { extState.goalTab = b.dataset.extGoalTab; rerender(); }));
    viewRoot.querySelectorAll('[data-goal-sel]').forEach(r => r.addEventListener('click', () => { extState.goalSelectedId = r.dataset.goalSel; rerender(); }));
    viewRoot.querySelectorAll('[data-trace-goal]').forEach(b => b.addEventListener('click', () => {
      const gid = b.dataset.traceGoal;
      extState.goalSelectedId = gid;
      extState.goalTab = 'canvas';
      extState.canvasMode = 'conceptual';
      extState.canvasGoalFilter = ['G1', 'G2', 'G3', 'G4'].includes(gid) ? gid : 'all';
      extState.canvasFocusId = ['G1', 'G2', 'G3', 'G4'].includes(gid) ? gid : 'G2';
      rerender();
    }));
    viewRoot.querySelectorAll('[data-c-mode]').forEach(b => b.addEventListener('click', () => { extState.canvasMode = b.dataset.cMode; rerender(); }));
    viewRoot.querySelectorAll('[data-c-goal]').forEach(b => b.addEventListener('click', () => { extState.canvasGoalFilter = b.dataset.cGoal; extState.canvasFocusId = b.dataset.cGoal === 'all' ? 'G2' : b.dataset.cGoal; rerender(); }));
    viewRoot.querySelectorAll('[data-c-node]').forEach(b => b.addEventListener('click', () => { extState.canvasFocusId = b.dataset.cNode; rerender(); }));
    viewRoot.querySelectorAll('[data-f-node]').forEach(b => b.addEventListener('click', () => { extState.canvasFocusId = b.dataset.fNode; rerender(); }));
    viewRoot.querySelectorAll('[data-c-day]').forEach(b => b.addEventListener('click', () => { extState.flowDayFilter = b.dataset.cDay; rerender(); }));
    viewRoot.querySelectorAll('[data-c-zoom]').forEach(b => b.addEventListener('click', () => {
      const z = b.dataset.cZoom;
      extState.canvasZoom = z === 'reset' ? 1 : Math.min(1.25, Math.max(0.7, +(extState.canvasZoom + parseFloat(z)).toFixed(2)));
      rerender();
    }));

    // Draw pixel-exact Bezier connectors on Conceptual System Canvas & Causal Flow Canvas!
    const sysWorld = document.getElementById('sysCanvasWorld');
    const sysSvg = document.getElementById('sysCanvasSvg');
    if (sysWorld && sysSvg) {
      requestAnimationFrame(() => {
        const wRect = sysWorld.getBoundingClientRect();
        const zoom = extState.canvasZoom || 1;
        const boxes = new Map();
        sysWorld.querySelectorAll('[data-c-node]').forEach(el => {
          const r = el.getBoundingClientRect();
          boxes.set(el.dataset.cNode, {
            x: (r.left - wRect.left) / zoom,
            y: (r.top - wRect.top) / zoom,
            w: r.width / zoom,
            h: r.height / zoom,
          });
        });
        const lit = connectedSet(extState.canvasFocusId);
        const paths = [];
        for (const [a, b] of CANVAS_CONCEPTUAL.edges) {
          const ba = boxes.get(a), bb = boxes.get(b);
          if (!ba || !bb) continue;
          const x1 = Math.round(ba.x + ba.w), y1 = Math.round(ba.y + ba.h / 2);
          const x2 = Math.round(bb.x), y2 = Math.round(bb.y + bb.h / 2);
          const cx = Math.round((x1 + x2) / 2);
          const active = lit && lit.has(a) && lit.has(b);
          paths.push(`<path d="M${x1} ${y1} C${cx} ${y1}, ${cx} ${y2}, ${x2} ${y2}" fill="none" stroke="${active ? 'var(--accent)' : 'var(--border-strong)'}" stroke-width="${active ? '2.2' : '1.3'}" opacity="${active ? '1' : '0.35'}"/>`);
        }
        sysSvg.innerHTML = paths.join('');
      });
    }

    const flowWorld = document.getElementById('flowCanvasWorld');
    const flowSvg = document.getElementById('flowCanvasSvg');
    if (flowWorld && flowSvg) {
      requestAnimationFrame(() => {
        const wRect = flowWorld.getBoundingClientRect();
        const boxes = new Map();
        flowWorld.querySelectorAll('[data-f-node]').forEach(el => {
          const r = el.getBoundingClientRect();
          boxes.set(el.dataset.fNode, { x: r.left - wRect.left, y: r.top - wRect.top, w: r.width, h: r.height });
        });
        const paths = [];
        for (const lane of CANVAS_FLOW.lanes) {
          for (let i = 0; i < lane.steps.length - 1; i++) {
            const ba = boxes.get(lane.steps[i].id), bb = boxes.get(lane.steps[i + 1].id);
            if (!ba || !bb) continue;
            const x1 = Math.round(ba.x + ba.w), y1 = Math.round(ba.y + ba.h / 2);
            const x2 = Math.round(bb.x), y2 = Math.round(bb.y + bb.h / 2);
            paths.push(`<line x1="${x1}" y1="${y1}" x2="${x2}" y2="${y2}" stroke="var(--accent)" stroke-width="1.8" stroke-dasharray="4 3"/>`);
            paths.push(`<circle cx="${x2}" cy="${y2}" r="3" fill="var(--accent)"/>`);
          }
        }
        flowSvg.innerHTML = paths.join('');
      });
    }
    viewRoot.querySelectorAll('[data-ext-ikind]').forEach(b => b.addEventListener('click', () => { extState.instrKind = b.dataset.extIkind; rerender(); }));
    const isearch = document.getElementById('extInstrSearch');
    if (isearch) isearch.addEventListener('input', e => { extState.instrQuery = e.target.value; rerender(); document.getElementById('extInstrSearch')?.focus(); });
    viewRoot.querySelectorAll('[data-ext-dev]').forEach(b => b.addEventListener('click', () => { extState.devTab = b.dataset.extDev; rerender(); }));
    viewRoot.querySelectorAll('[data-ext-del]').forEach(b => b.addEventListener('click', () => { extState.delTab = b.dataset.extDel; rerender(); }));
    viewRoot.querySelectorAll('[data-ext-ops]').forEach(b => b.addEventListener('click', () => { extState.opsTab = b.dataset.extOps; rerender(); }));
  }

  return {
    render(route, D, isInc2) {
      if (route === 'projects') return renderProjects(D, isInc2);
      if (route === 'chat') return renderChat(isInc2);
      if (route === 'goals') return renderGoals(isInc2);
      if (route === 'instructions') return renderInstructions(isInc2);
      if (route === 'development') return renderDevelopment(isInc2);
      if (route === 'delivery') return renderDelivery(isInc2);
      if (route === 'operations') return renderOperations();
      if (route === 'users') return renderUsers();
      if (route === 'installation') return renderInstallation();
      if (route === 'style-system') return renderStyleSystem();
      if (route === 'doku') return renderDoku(isInc2);
      return null;
    },
    renderOrgWorkspace,
    bindOrgEvents,
    bindExtended,
  };
})();
