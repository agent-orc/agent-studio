// ============================================================================
// Agent Studio — Inc 2 Scope Switching, Capability-Driven Navigation & Project Settings
// Models:
// 1. 3-tier hierarchy: Installation -> Workspace -> Project
// 2. Dynamic left navigation rail (Work / Code & Preview / Context / Run / Project Admin)
//    that genuinely adapts to workspace vs project scope & live project capabilities
// 3. Project Overview Dashboard + 4 dedicated Project-Only pages:
//    - #project-git (branches, worktrees, curated merge queue)
//    - #project-urls (live preview URLs, readiness probe, restart)
//    - #project-graph (component topology SVG & dependency table)
//    - #project-workflow (7-lane transition pipeline, auto-pickup & sort rules)
// 4. Scoped Settings hierarchy: Global Settings, Workspace Settings, Project Settings
//    with explicit Workspace Default (Inherited) vs Project Override cards & live toggles
// ============================================================================
(function () {
  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  const WORKSPACES = [
    { id: 'studio', title: 'Studio Engineering', projectCount: 13, origin: 'Live Studio capture' },
    { id: 'ops',    title: 'Platform Operations', projectCount: 2,  origin: 'Scenario workspace' },
  ];

  const WORKSPACE_DEFAULTS = {
    agent: 'codex · gpt-6.2-sol (high)',
    autonomy: 'L3 Balanced',
    quotaWait: 'Enabled (30 min)',
    spendCapDaily: 150,
    retentionDays: '30 days',
    wikiBranch: 'Checkout (instance branch)',
    emergencyLimit: '2 hours (7,200 s)',
  };

  const PROJECT_CONFIGS = {
    AGT: {
      id: 'AGT', code: 'AGT', name: 'Agent Studio', workspaceId: 'studio', color: '#3b63d6',
      capabilities: { delivery: true, hosting: true, previews: true },
      repoPath: '/srv/repos/agent-taskboard-dev',
      defaultBranch: 'develop', promoteBranch: 'main',
      wikiBranch: 'origin/develop (read-only)',
      buildProfile: { status: 'Verified', plan: 'dotnet test + angular lint + playwright', gate: true, pickup: true },
      executionHost: 'kori-gate (3×6c) + k3s-node-01',
      isolationMode: 'k3s Job (Canary)',
      parallelSlots: 3, autoPickup: true, batchGate: true,
      mergeMode: 'Curated publisher merge → develop',
      agentOverride: 'inherit', autonomyOverride: 'inherit',
      quotaWaitOverride: 'inherit', quotaWaitMinutes: 30,
      spendCapDaily: 120, retentionDays: 'inherit',
      laneSort: { backlog: 'Priority + Dep clear', ready: 'Pick-next FIFO', progress: 'Lease age', review: 'Grade + Risk' },
      counts: { tasks: 111, docs: 118, goals: 7, instr: 64, chats: 5, drift: 2 },
      urls: [
        { id: 'agt-fe', name: 'Studio Frontend', url: 'http://127.0.0.1:4200', cmd: 'npm start', health: 'Healthy', latency: '18ms', port: 4200 },
        { id: 'agt-ts', name: 'Task Server API', url: 'http://127.0.0.1:5000/api/health', cmd: 'dotnet run --project task-server', health: 'Healthy', latency: '9ms', port: 5000 },
        { id: 'agt-stg', name: 'Staging HTTPS', url: 'https://staging.studio.example.com', cmd: 'helm upgrade studio-stg', health: 'Ready (e1aaf37af)', latency: '44ms', port: 443 },
      ],
      worktrees: [
        { branch: 'feat/agt-4778-lineage', card: 'AGT-4778', host: 'runner-02', path: '/srv/runners/wt/AGT/4778', dirty: 'Clean · lease 4m' },
        { branch: 'fix/agt-4966-shards', card: 'AGT-4966', host: 'kori-gate', path: '/srv/runners/wt/AGT/4966', dirty: 'Hold · e1aaf37af' },
        { branch: 'feat/agt-3383-kms', card: 'AGT-3383', host: 'k3s-node-01', path: 'pod/agt-job-3383', dirty: 'Escalated · DEC-49' },
      ],
      mergeQueue: [
        { card: 'AGT-4961', title: 'Scoped decision & team filter propagation', target: 'develop', sha: '8f12c9a', state: 'Ready to merge' },
        { card: 'AGT-4141', title: 'Selective shard verification rules (-41% wait)', target: 'develop', sha: '3b7e401', state: 'Verified ✓' },
      ],
      components: [
        { name: 'Agent Studio Web', kind: 'Angular 21 SPA', path: 'frontend/', owner: 'Design lead', deps: 'Task Server API' },
        { name: 'Task Server', kind: '.NET 10 API + SQLite', path: 'task-server/', owner: 'Platform lead', deps: 'Engine, Git' },
        { name: 'Orchestrator Engine', kind: '.NET 10 Worker', path: 'backend/', owner: 'Studio engineering lead', deps: 'Task Server, Runner' },
        { name: 'KubernetesJobExecutor', kind: 'k3s Work Container', path: 'runner/WorkContainers/', owner: 'Operations warden', deps: 'k3s-node-01' },
      ],
      ownership: [
        { glob: 'frontend/src/app/**', owner: 'Design lead (v4)', reviewer: 'Quality lead (v3)', tier: 'UI Visual Gate' },
        { glob: 'task-server/**, backend/**', owner: 'Platform lead (v2)', reviewer: 'Second opinion (v2)', tier: 'Core Backend' },
        { glob: 'runner/WorkContainers/**', owner: 'Operations warden (v3)', reviewer: 'Security officer (v2)', tier: 'Hard Limit G1/G2' },
      ],
      secrets: [
        { key: 'STUDIO_SIGNING_KMS_KEY', scope: 'k3s + runner-01..02', rot: '14d ago', status: 'Fenced (OA-D4)' },
        { key: 'GITHUB_APP_PRIVATE_KEY', scope: 'Publisher merge only', rot: '22d ago', status: 'Fenced (OA-D4)' },
      ],
      pipelineSteps: [
        { id: 'unit', label: 'dotnet test (Core + TaskServer)', host: 'kori-gate', timeout: '300s', enabled: true, required: true },
        { id: 'lint', label: 'npm run lint:structure (R1–R9)', host: 'runner-02', timeout: '120s', enabled: true, required: true },
        { id: 'pw', label: 'Playwright Light + Dark Visual Proof', host: 'runner-02', timeout: '240s', enabled: true, required: true },
        { id: 'sec', label: 'Semgrep + Credential Fence Audit', host: 'review-executor-01', timeout: '90s', enabled: true, required: true },
        { id: 'helm', label: 'Helm Digest Verify & k3s Canary Probe', host: 'k3s-node-01', timeout: '180s', enabled: true, required: false },
      ],
    },
    TE: {
      id: 'TE', code: 'TE', name: 'Token Economy', workspaceId: 'studio', color: '#1d7a46',
      capabilities: { delivery: true, hosting: false, previews: false },
      repoPath: '/srv/repos/token-economy',
      defaultBranch: 'main', promoteBranch: 'release',
      wikiBranch: 'Checkout (instance branch)',
      buildProfile: { status: 'Verified', plan: 'pytest + ledger-reconcile-check', gate: true, pickup: true },
      executionHost: 'runner-02',
      isolationMode: 'Docker worktree',
      parallelSlots: 2, autoPickup: true, batchGate: false,
      mergeMode: 'Fast-forward verified PR → main',
      agentOverride: 'claude · sonnet-4.5 (med)', autonomyOverride: 'L4 Autonomous',
      quotaWaitOverride: 'enabled', quotaWaitMinutes: 45,
      spendCapDaily: 60, retentionDays: '60 days',
      laneSort: { backlog: 'Priority', ready: 'FIFO', progress: 'Lease age', review: 'Risk' },
      counts: { tasks: 12, docs: 14, goals: 3, instr: 18, chats: 2, drift: 0 },
      urls: [],
      worktrees: [
        { branch: 'feat/spa-86-quota-gap', card: 'SPA-86', host: 'runner-02', path: '/srv/runners/wt/SPA/86', dirty: 'Escalated · DEC-50' },
      ],
      mergeQueue: [
        { card: 'SPA-84', title: 'Normalize cached token accounting per turn', target: 'main', sha: '7c4e12b', state: 'Verified ✓' },
      ],
      components: [
        { name: 'Model Call Ledger', kind: 'Python Package', path: 'ledger/', owner: 'Cost controller', deps: 'Task Server Events' },
        { name: 'Quota Window Projector', kind: '.NET Library', path: 'quota/', owner: 'Budget steward', deps: 'Model Call Ledger' },
      ],
      ownership: [
        { glob: 'ledger/**', owner: 'Cost controller (v2)', reviewer: 'Budget steward (v2)', tier: 'G4 Guardrail' },
      ],
      secrets: [
        { key: 'LEDGER_EXPORT_HMAC', scope: 'runner-02', rot: '9d ago', status: 'Fenced (OA-D4)' },
      ],
      pipelineSteps: [
        { id: 'unit', label: 'pytest ledger & rounding invariants', host: 'runner-02', timeout: '180s', enabled: true, required: true },
        { id: 'r3', label: 'R3 Exact Sum Conservation Check', host: 'runner-02', timeout: '60s', enabled: true, required: true },
      ],
    },
    QS: {
      id: 'QS', code: 'QS', name: 'Quality Studio', workspaceId: 'studio', color: '#0d8a8a',
      capabilities: { delivery: false, hosting: false, previews: true },
      repoPath: '/srv/repos/quality-studio',
      defaultBranch: 'main', promoteBranch: 'main',
      wikiBranch: 'Checkout (instance branch)',
      buildProfile: { status: 'Verified', plan: 'vitest + quality-rubric-check', gate: true, pickup: true },
      executionHost: 'review-executor-01',
      isolationMode: 'Docker worktree',
      parallelSlots: 1, autoPickup: false, batchGate: false,
      mergeMode: 'Direct owner merge',
      agentOverride: 'claude · opus-4.6 (high)', autonomyOverride: 'L2 Guided',
      quotaWaitOverride: 'disabled', quotaWaitMinutes: 15,
      spendCapDaily: 40, retentionDays: '90 days',
      laneSort: { backlog: 'Severity', ready: 'FIFO', progress: 'Lease age', review: 'Grade' },
      counts: { tasks: 8, docs: 9, goals: 3, instr: 14, chats: 1, drift: 0 },
      urls: [
        { id: 'qs-prev', name: 'Quality Dashboard Preview', url: 'http://127.0.0.1:4300', cmd: 'pnpm dev', health: 'Healthy', latency: '21ms', port: 4300 },
      ],
      worktrees: [
        { branch: 'feat/spb-121-diff-score', card: 'SPB-121', host: 'review-executor-01', path: '/srv/runners/wt/SPB/121', dirty: 'Human Review' },
      ],
      mergeQueue: [],
      components: [
        { name: 'Visual Diff Scorer', kind: 'Playwright Harness', path: 'scorer/', owner: 'Quality lead', deps: 'Design Rules R1–R9' },
        { name: 'Tuning Replay Suite', kind: 'CLI Tool', path: 'replay/', owner: 'Reliability engineer', deps: 'Task Archives' },
      ],
      ownership: [
        { glob: '**', owner: 'Quality lead (v3)', reviewer: 'Design lead (v4)', tier: 'Verification' },
      ],
      secrets: [],
      pipelineSteps: [
        { id: 'vitest', label: 'vitest run', host: 'review-executor-01', timeout: '120s', enabled: true, required: true },
        { id: 'rubric', label: 'Visual Diff Golden Check', host: 'review-executor-01', timeout: '180s', enabled: true, required: false },
      ],
    },
    AOW: {
      id: 'AOW', code: 'AOW', name: 'Agent Orchestrator Website', workspaceId: 'studio', color: '#7c5cdb',
      capabilities: { delivery: true, hosting: true, previews: true },
      repoPath: '/srv/repos/agent-orchestrator-site',
      defaultBranch: 'main', promoteBranch: 'prod',
      wikiBranch: 'origin/main (read-only)',
      buildProfile: { status: 'Verified', plan: 'astro build + linkcheck', gate: true, pickup: true },
      executionHost: 'runner-01',
      isolationMode: 'Docker worktree',
      parallelSlots: 2, autoPickup: true, batchGate: false,
      mergeMode: 'Auto-deploy main → CDN',
      agentOverride: 'inherit', autonomyOverride: 'inherit',
      quotaWaitOverride: 'inherit', quotaWaitMinutes: 30,
      spendCapDaily: 30, retentionDays: 'inherit',
      laneSort: { backlog: 'Priority', ready: 'FIFO', progress: 'Lease age', review: 'Latest' },
      counts: { tasks: 2, docs: 6, goals: 2, instr: 8, chats: 1, drift: 0 },
      urls: [
        { id: 'aow-live', name: 'Public Website Preview', url: 'http://127.0.0.1:4321', cmd: 'npm run dev', health: 'Healthy', latency: '14ms', port: 4321 },
      ],
      worktrees: [],
      mergeQueue: [],
      components: [
        { name: 'Docs & Landing Static Site', kind: 'Astro 5', path: 'src/', owner: 'Documentation editor', deps: 'CDN Edge' },
      ],
      ownership: [
        { glob: 'src/content/**', owner: 'Documentation editor (v2)', reviewer: 'Design lead (v4)', tier: 'G8 Accuracy' },
      ],
      secrets: [],
      pipelineSteps: [
        { id: 'build', label: 'astro check && astro build', host: 'runner-01', timeout: '150s', enabled: true, required: true },
      ],
    },
    AIP: {
      id: 'AIP', code: 'AIP', name: 'AI Patterns', workspaceId: 'studio', color: '#b05c0d',
      capabilities: { delivery: false, hosting: false, previews: false },
      repoPath: '/srv/repos/ai-patterns',
      defaultBranch: 'main', promoteBranch: 'main',
      wikiBranch: 'Checkout (instance branch)',
      buildProfile: {
        status: 'Contradiction',
        plan: null, gate: false, pickup: false,
        warning: 'package.json test script conflicts with .agent-studio/project.yml verification command — auto-pickup paused until resolved.',
      },
      executionHost: 'runner-01',
      isolationMode: 'Docker worktree',
      parallelSlots: 1, autoPickup: false, batchGate: false,
      mergeMode: 'Manual owner review',
      agentOverride: 'inherit', autonomyOverride: 'L2 Guided',
      quotaWaitOverride: 'inherit', quotaWaitMinutes: 30,
      spendCapDaily: 25, retentionDays: 'inherit',
      laneSort: { backlog: 'Priority', ready: 'FIFO', progress: 'Lease age', review: 'Latest' },
      counts: { tasks: 2, docs: 4, goals: 2, instr: 7, chats: 0, drift: 0 },
      urls: [],
      worktrees: [{ branch: 'fix/spj-22-schema', card: 'SPJ-22', host: 'runner-01', path: '/srv/runners/wt/SPJ/22', dirty: 'Escalated · Profile mismatch' }],
      mergeQueue: [],
      components: [{ name: 'Pattern Prompt Specs', kind: 'JSON Schema + MD', path: 'patterns/', owner: 'Product manager', deps: 'None' }],
      ownership: [{ glob: 'patterns/**', owner: 'Product manager (v2)', reviewer: 'Design lead (v4)', tier: 'Standard' }],
      secrets: [],
      pipelineSteps: [{ id: 'schema', label: 'ajv validate patterns/*.json', host: 'runner-01', timeout: '60s', enabled: false, required: true }],
    },
    MEMO: {
      id: 'MEMO', code: 'MEMO', name: 'Sample App', workspaceId: 'ops', color: '#0284c7',
      capabilities: { delivery: true, hosting: true, previews: true },
      repoPath: '/srv/repos/sample-app',
      defaultBranch: 'main', promoteBranch: 'prod',
      wikiBranch: 'origin/main (read-only)',
      buildProfile: { status: 'Verified', plan: 'dotnet test + k3s health probe', gate: true, pickup: true },
      executionHost: 'k3s-node-01',
      isolationMode: 'k3s Job (Canary)',
      parallelSlots: 2, autoPickup: true, batchGate: true,
      mergeMode: 'Tagged release → k3s cluster',
      agentOverride: 'inherit', autonomyOverride: 'inherit',
      quotaWaitOverride: 'inherit', quotaWaitMinutes: 30,
      spendCapDaily: 80, retentionDays: 'inherit',
      laneSort: { backlog: 'Priority', ready: 'FIFO', progress: 'Lease age', review: 'Latest' },
      counts: { tasks: 6, docs: 18, goals: 4, instr: 11, chats: 1, drift: 0 },
      urls: [{ id: 'memo-prod', name: 'Sample App Live Host', url: 'https://app.example.com', cmd: 'helm status sample-app', health: 'Healthy', latency: '27ms', port: 443 }],
      worktrees: [], mergeQueue: [],
      components: [{ name: 'Wiki Graph Engine', kind: '.NET + PostgreSQL', path: 'src/', owner: 'Operations warden', deps: 'k3s-node-01' }],
      ownership: [{ glob: '**', owner: 'Operations warden (v3)', reviewer: 'Reliability engineer (v2)', tier: 'Hosted Runtime' }],
      secrets: [{ key: 'SAMPLE_APP_DB_DSN', scope: 'k3s-node-01', rot: '5d ago', status: 'Fenced (OA-D4)' }],
      pipelineSteps: [{ id: 'k3s', label: 'k3s Rollout & Readiness Check', host: 'k3s-node-01', timeout: '180s', enabled: true, required: true }],
    },
    FIELD: {
      id: 'FIELD', code: 'FIELD', name: 'Field Notes', workspaceId: 'ops', color: '#059669',
      capabilities: { delivery: true, hosting: true, previews: true },
      repoPath: '/srv/repos/field-notes',
      defaultBranch: 'main', promoteBranch: 'main',
      wikiBranch: 'Checkout (instance branch)',
      buildProfile: { status: 'Verified', plan: 'pnpm test + e2e smoke', gate: true, pickup: true },
      executionHost: 'runner-01',
      isolationMode: 'Docker worktree',
      parallelSlots: 2, autoPickup: true, batchGate: false,
      mergeMode: 'Publisher merge → main',
      agentOverride: 'claude · sonnet-4.5 (med)', autonomyOverride: 'L3 Balanced',
      quotaWaitOverride: 'inherit', quotaWaitMinutes: 30,
      spendCapDaily: 45, retentionDays: 'inherit',
      laneSort: { backlog: 'Priority', ready: 'FIFO', progress: 'Lease age', review: 'Latest' },
      counts: { tasks: 4, docs: 9, goals: 2, instr: 7, chats: 1, drift: 0 },
      urls: [{ id: 'field-prev', name: 'Field Notes App', url: 'http://127.0.0.1:4410', cmd: 'pnpm dev', health: 'Healthy', latency: '16ms', port: 4410 }],
      worktrees: [], mergeQueue: [],
      components: [{ name: 'Mobile Notes PWA', kind: 'TypeScript + IndexedDB', path: 'app/', owner: 'Product manager', deps: 'Sync Worker' }],
      ownership: [{ glob: '**', owner: 'Product manager (v2)', reviewer: 'Quality lead (v3)', tier: 'PWA Sync' }],
      secrets: [],
      pipelineSteps: [{ id: 'smoke', label: 'pnpm test && playwright smoke', host: 'runner-01', timeout: '180s', enabled: true, required: true }],
    },
  };

  const sState = {
    settingsTab: 'basics', // basics | overrides | pipeline | workflow | preview | secrets
    globalTab: 'defaults', // defaults | workspaces | policies
    probeStatus: {},
    testToast: '',
    selectedGraphComp: {}, // projId -> component name
  };

  function getProjectConfig(projId) {
    return PROJECT_CONFIGS[projId] || PROJECT_CONFIGS.AGT;
  }

  function countOverrides(cfg) {
    let n = 0;
    if (cfg.agentOverride !== 'inherit') n++;
    if (cfg.autonomyOverride !== 'inherit') n++;
    if (cfg.quotaWaitOverride !== 'inherit') n++;
    if (cfg.retentionDays !== 'inherit') n++;
    return n;
  }

  const SVGS = {
    overview: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><rect x="3" y="3" width="7" height="9" rx="1"/><rect x="14" y="3" width="7" height="5" rx="1"/><rect x="14" y="12" width="7" height="9" rx="1"/><rect x="3" y="16" width="7" height="5" rx="1"/></svg>',
    tasks: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><rect x="3" y="4" width="5" height="16" rx="1"/><rect x="10" y="4" width="5" height="11" rx="1"/><rect x="17" y="4" width="4" height="14" rx="1"/></svg>',
    projects: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/></svg>',
    decisions: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><path d="m5 12 5 5L20 7"/></svg>',
    progress: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><path d="M4 19h16M4 15l4-4 4 3 6-7"/><circle cx="18" cy="7" r="1.5"/></svg>',
    chat: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><path d="M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z"/></svg>',
    branch: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><circle cx="6" cy="6" r="2.5"/><circle cx="18" cy="6" r="2.5"/><circle cx="6" cy="18" r="2.5"/><path d="M6 8.5v7M18 8.5c0 4-12 3-12 7"/></svg>',
    link: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><path d="M10 13a5 5 0 0 0 7.54.54l2-2a5 5 0 0 0-7.07-7.07l-1.72 1.71"/><path d="M14 11a5 5 0 0 0-7.54-.54l-2 2a5 5 0 0 0 7.07 7.07l1.71-1.71"/></svg>',
    documents: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><path d="M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z"/><path d="M14 2v6h6"/></svg>',
    wiki: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><path d="M4 19.5A2.5 2.5 0 0 1 6.5 17H20"/><path d="M6.5 2H20v20H6.5A2.5 2.5 0 0 1 4 19.5v-15A2.5 2.5 0 0 1 6.5 2z"/></svg>',
    goals: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><circle cx="12" cy="12" r="8"/><circle cx="12" cy="12" r="3"/></svg>',
    hierarchy: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><circle cx="12" cy="5" r="2.5"/><circle cx="6" cy="18" r="2.5"/><circle cx="18" cy="18" r="2.5"/><path d="M12 7.5V12m0 0H6v3.5m6-3.5h6v3.5"/></svg>',
    instructions: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><circle cx="12" cy="12" r="9"/><path d="m10 8 6 4-6 4z"/></svg>',
    development: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><path d="m16 18 6-6-6-6M8 6l-6 6 6 6"/></svg>',
    delivery: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><rect x="3" y="4" width="18" height="4" rx="1"/><path d="M5 8v10a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8"/><path d="M10 12h4"/></svg>',
    operations: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><path d="M3 12h4l3-7 4 14 3-7h4"/></svg>',
    insights: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><path d="M2 12s4-7 10-7 10 7 10 7-4 7-10 7-10-7-10-7z"/><circle cx="12" cy="12" r="3"/></svg>',
    monitoring: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 3"/></svg>',
    users: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><circle cx="12" cy="8" r="4"/><path d="M4 20a8 8 0 0 1 16 0"/></svg>',
    installation: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><circle cx="6" cy="6" r="2.5"/><circle cx="18" cy="6" r="2.5"/><circle cx="12" cy="18" r="2.5"/><path d="M8 7.5 11 15.5M16 7.5 13 15.5"/></svg>',
    settings: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 0 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06a1.65 1.65 0 0 0 .33-1.82 1.65 1.65 0 0 0-1.51-1H3a2 2 0 0 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06a1.65 1.65 0 0 0 1.82.33H9a1.65 1.65 0 0 0 1-1.51V3a2 2 0 0 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06a1.65 1.65 0 0 0-.33 1.82V9c.26.6.85 1 1.51 1H21a2 2 0 0 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1z"/></svg>',
    styleSystem: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><rect x="3" y="3" width="18" height="18" rx="2"/><path d="M3 9h18M9 21V9"/></svg>',
    workflow: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><rect x="3" y="5" width="5" height="6" rx="1"/><rect x="16" y="13" width="5" height="6" rx="1"/><path d="M8 8h4a2 2 0 0 1 2 2v4a2 2 0 0 0 2 2"/></svg>',
  };

  function navLink(href, nav, label, iconSvg, badge, acute) {
    return `<a class="nav-item" href="${href}" data-nav="${nav}">${iconSvg}<span class="nav-label">${label}</span>${badge !== undefined && badge !== null ? `<span class="nav-count ${acute ? 'acute' : ''}">${badge}</span>` : ''}</a>`;
  }

  /* ==================== 1. SCOPE ROUTE GUARD & DYNAMIC SIDEBAR ==================== */
  function guardRouteForScope(state) {
    if (state.workspace === 'installation') {
      const allowed = new Set(['installation', 'delivery', 'operations', 'development', 'settings', 'users', 'style-system', 'doku']);
      if (!allowed.has(state.route)) {
        state.route = 'installation';
        if (location.hash !== '#installation') location.hash = '#installation';
      }
      return;
    }
    if (state.project === 'all') {
      if (state.route.startsWith('project-')) {
        state.route = 'overview';
        location.hash = '#overview';
      }
      return;
    }
    const cfg = getProjectConfig(state.project);
    if (state.route === 'projects' || (state.route === 'operations' && !cfg.capabilities.hosting) ||
        (state.route === 'delivery' && !cfg.capabilities.delivery) || (state.route === 'project-urls' && !cfg.capabilities.previews)) {
      state.route = 'overview';
      if (location.hash !== '#overview') location.hash = '#overview';
    }
  }

  function syncShellScope(state, D, setScope) {
    const wsSel = document.getElementById('workspaceSelect');
    const projSel = document.getElementById('projectSelect');
    const scopeSep = wsSel?.parentElement?.querySelector('.scope-sep');
    const isInst = state.workspace === 'installation';
    const ws = WORKSPACES.find(w => w.id === state.workspace) || WORKSPACES[0];
    const wsProjects = Object.values(PROJECT_CONFIGS).filter(p => p.workspaceId === ws.id);

    if (wsSel) wsSel.value = state.workspace;

    if (projSel) {
      if (isInst) {
        projSel.style.display = 'none';
        if (scopeSep) scopeSep.style.display = 'none';
      } else {
        projSel.style.display = '';
        if (scopeSep) scopeSep.style.display = '';
        const opts = [
          `<option value="all">All ${ws.projectCount} projects</option>`,
          ...wsProjects.map(p => `<option value="${p.id}">${esc(p.name)} (${esc(p.code)})</option>`),
        ];
        projSel.innerHTML = opts.join('');
        projSel.value = state.project;
      }
    }

    const navEl = document.querySelector('#sidebar .nav-scroll');
    if (!navEl) return;

    const chatCount = window.STUDIO_AGENT_CHAT?.getSessionCount() ?? 7;

    if (isInst) {
      navEl.innerHTML = `
        <div class="proj-rail-card">
          <div class="proj-rail-top">
            <span class="proj-rail-title"><span class="dot ok"></span><span>AGT Installation</span></span>
            <span class="ver-chip current" style="font-size:10px">Global</span>
          </div>
          <div class="dim" style="font-size:11px">Platform &amp; fleet scope across all workspaces</div>
          <button type="button" class="proj-rail-back" data-switch-ws="studio">← Back to Studio Engineering</button>
        </div>
        <div class="nav-group">
          <div class="nav-group-label">Installation</div>
          ${navLink('#installation', 'installation', 'Overview', SVGS.overview)}
          ${navLink('#delivery/environments', 'delivery', 'Studio deployment', SVGS.delivery)}
          ${navLink('#operations', 'operations', 'Shared infrastructure', SVGS.operations)}
          ${navLink('#development', 'development', 'Token usage', SVGS.development)}
          ${navLink('#settings', 'settings', 'Global settings', SVGS.settings)}
        </div>
        <div class="nav-group">
          <div class="nav-group-label">Administration</div>
          ${navLink('#users', 'users', 'Users &amp; tokens', SVGS.users)}
          ${navLink('#style-system', 'style-system', 'Style system', SVGS.styleSystem)}
        </div>
      `;
    } else if (state.project === 'all') {
      const openTasks = state.workspace === 'studio'
        ? (D.tasks.some(t => t.key === 'AGT-4972') ? 161 : 160)
        : wsProjects.reduce((a, p) => a + p.counts.tasks, 0);
      const docsCount = state.workspace === 'studio' ? 151 : wsProjects.reduce((a, p) => a + p.counts.docs, 0);
      navEl.innerHTML = `
        <div class="nav-group">
          <div class="nav-group-label">Work</div>
          ${navLink('#overview', 'overview', 'Overview', SVGS.overview)}
          ${navLink('#tasks', 'tasks', 'Taskboard', SVGS.tasks, openTasks)}
          ${navLink('#projects', 'projects', 'Projects', SVGS.projects, ws.projectCount)}
          ${navLink('#decisions/activity', 'decisions', 'Decisions', SVGS.decisions)}
          ${navLink('#progress', 'progress', 'Progress &amp; Story', SVGS.progress, 4)}
          ${navLink('#chat', 'chat', 'Chat', SVGS.chat, chatCount)}
        </div>
        <div class="nav-group">
          <div class="nav-group-label">Context</div>
          ${navLink('#documents', 'documents', 'Documents', SVGS.documents, docsCount)}
          ${navLink('#wiki/folders', 'wiki', 'Wiki', SVGS.wiki)}
          ${navLink('#goals', 'goals', 'Goals', SVGS.goals, 9)}
          ${navLink('#hierarchy', 'hierarchy', 'Team members', SVGS.hierarchy)}
          ${navLink('#instructions', 'instructions', 'Instructions', SVGS.instructions, 103)}
        </div>
        <div class="nav-group">
          <div class="nav-group-label">Run</div>
          ${navLink('#development', 'development', 'Development', SVGS.development)}
          ${navLink('#delivery/environments', 'delivery', 'Delivery', SVGS.delivery)}
          ${navLink('#operations', 'operations', 'Operations', SVGS.operations)}
          ${navLink('#insights/journey', 'insights', 'Insights', SVGS.insights)}
          ${navLink('#monitoring/changes', 'monitoring', 'Change Monitor', SVGS.monitoring, 2, true)}
        </div>
        <div class="nav-group">
          <div class="nav-group-label">Administration</div>
          ${navLink('#users', 'users', 'Users', SVGS.users)}
          ${navLink('#installation', 'installation', 'Installation', SVGS.installation)}
          ${navLink('#settings/models', 'settings', 'Workspace settings', SVGS.settings)}
          ${navLink('#style-system', 'style-system', 'Style system', SVGS.styleSystem)}
        </div>
      `;
    } else {
      const cfg = getProjectConfig(state.project);
      const ovrCount = countOverrides(cfg);
      navEl.innerHTML = `
        <div class="proj-rail-card">
          <div class="proj-rail-top">
            <span class="proj-rail-title">
              <span class="dot" style="background:${cfg.color}"></span>
              <span>${esc(cfg.code)} · ${esc(cfg.name)}</span>
            </span>
          </div>
          <div class="proj-rail-caps">
            <span class="proj-cap-chip mono">${esc(cfg.defaultBranch)}</span>
            <span class="proj-cap-chip ${cfg.capabilities.delivery ? 'on' : ''}">${cfg.capabilities.delivery ? '✓ Delivery' : 'No Delivery'}</span>
            <span class="proj-cap-chip ${cfg.capabilities.hosting ? 'on' : ''}">${cfg.capabilities.hosting ? '✓ Hosted' : 'Lib / Local'}</span>
            <span class="proj-cap-chip ${cfg.capabilities.previews ? 'on' : ''}">${cfg.capabilities.previews ? '✓ URLs' : 'No URLs'}</span>
          </div>
          <button type="button" class="proj-rail-back" data-switch-proj="all">← All ${ws.projectCount} projects</button>
        </div>

        <div class="nav-group">
          <div class="nav-group-label">Work · ${esc(cfg.code)}</div>
          ${navLink('#overview', 'overview', 'Overview', SVGS.overview)}
          ${navLink('#tasks', 'tasks', 'Taskboard', SVGS.tasks, cfg.counts.tasks)}
          ${navLink('#decisions/activity', 'decisions', 'Decisions', SVGS.decisions)}
          ${navLink('#progress', 'progress', 'Progress &amp; Story', SVGS.progress, 4)}
          ${navLink('#chat', 'chat', 'Chat', SVGS.chat, cfg.counts.chats)}
        </div>

        <div class="nav-group">
          <div class="nav-group-label">Code &amp; Preview</div>
          ${navLink('#project-git', 'project-git', 'Git &amp; Integration', SVGS.branch, cfg.mergeQueue.length || null)}
          ${cfg.capabilities.previews ? navLink('#project-urls', 'project-urls', 'Preview URLs', SVGS.link, cfg.urls.length || null) : ''}
          ${navLink('#project-graph', 'project-graph', 'Project Graph', SVGS.installation)}
        </div>

        <div class="nav-group">
          <div class="nav-group-label">Context</div>
          ${navLink('#documents', 'documents', 'Documents', SVGS.documents, cfg.counts.docs)}
          ${navLink('#wiki/folders', 'wiki', 'Wiki', SVGS.wiki)}
          ${navLink('#goals', 'goals', 'Goals', SVGS.goals, cfg.counts.goals)}
          ${navLink('#hierarchy', 'hierarchy', 'Team members', SVGS.hierarchy)}
          ${navLink('#instructions', 'instructions', 'Instructions', SVGS.instructions, cfg.counts.instr)}
        </div>

        <div class="nav-group">
          <div class="nav-group-label">Run</div>
          ${navLink('#development', 'development', 'Development', SVGS.development)}
          ${cfg.capabilities.delivery ? navLink('#delivery/environments', 'delivery', 'Delivery', SVGS.delivery) : ''}
          ${cfg.capabilities.hosting ? navLink('#operations', 'operations', 'Operations', SVGS.operations) : ''}
          ${navLink('#insights/journey', 'insights', 'Insights', SVGS.insights)}
          ${navLink('#monitoring/changes', 'monitoring', 'Change Monitor', SVGS.monitoring, cfg.counts.drift || null, cfg.counts.drift > 0)}
        </div>

        <div class="nav-group">
          <div class="nav-group-label">Project Admin</div>
          ${navLink('#project-workflow', 'project-workflow', 'Workflow &amp; Lanes', SVGS.workflow)}
          ${navLink('#settings', 'settings', 'Project settings', SVGS.settings, ovrCount > 0 ? `${ovrCount} ovr` : null)}
          ${navLink('#users', 'users', 'Users', SVGS.users)}
          ${navLink('#installation', 'installation', 'Installation', SVGS.installation)}
          ${navLink('#style-system', 'style-system', 'Style system', SVGS.styleSystem)}
        </div>
      `;
    }

    navEl.querySelectorAll('[data-switch-proj]').forEach(b => b.addEventListener('click', () => {
      setScope(state.workspace, b.dataset.switchProj, '#projects');
    }));
    navEl.querySelectorAll('[data-switch-ws]').forEach(b => b.addEventListener('click', () => {
      setScope(b.dataset.switchWs, 'all', '#overview');
    }));
  }

  /* ==================== 2. PROJECT OVERVIEW DASHBOARD ==================== */
  function renderProjectOverview(projId, D, state) {
    const cfg = getProjectConfig(projId);
    const pData = D.projects.find(p => p.id === projId) || { completed5d: cfg.counts.tasks, open: cfg.counts.tasks, decisions: 18, tokens: '14.2m', calls: 24, opsStatus: cfg.capabilities.hosting ? 'Healthy' : 'Un-hosted library', escalated: 0, humanReview: 2 };
    const ws = WORKSPACES.find(w => w.id === cfg.workspaceId) || WORKSPACES[0];
    const ovrCount = countOverrides(cfg);

    return `
      <nav class="settings-crumb" aria-label="Scope breadcrumb">
        <button type="button" data-sc-scope="installation:all:#settings">AGT Studio installation</button>
        <span>›</span>
        <button type="button" data-sc-scope="${esc(ws.id)}:all:#overview">${esc(ws.title)}</button>
        <span>›</span>
        <span class="cur">${esc(cfg.code)} · ${esc(cfg.name)}</span>
      </nav>

      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title"><span class="proj-tag" style="margin-right:8px"><span class="dot" style="background:${cfg.color}"></span>${esc(cfg.code)}</span>${esc(cfg.name)} · Project Overview</h1>
          <span class="page-meta">${esc(cfg.repoPath)} · Branch <span class="mono">${esc(cfg.defaultBranch)}</span> → <span class="mono">${esc(cfg.promoteBranch)}</span> · Host: <span class="mono">${esc(cfg.executionHost)}</span></span>
        </div>
        <div class="page-head-right">
          <button type="button" class="pill-btn primary" onclick="location.hash='#tasks'">Open Taskboard (${cfg.counts.tasks})</button>
          <button type="button" class="pill-btn" onclick="location.hash='#settings'">Project Settings${ovrCount ? ` (${ovrCount} ovr)` : ''}</button>
          <button type="button" class="pill-btn" data-chat-launch="overview:project">✦ Ask ${esc(cfg.code)} Agent</button>
          <button type="button" class="pill-btn" data-sc-scope="${esc(ws.id)}:all:#projects">← All projects</button>
        </div>
      </div>

      ${cfg.buildProfile.status === 'Contradiction' ? `
        <section class="panel" style="border-color:var(--state-danger-border);background:var(--state-danger-bg);margin-bottom:12px">
          <div class="panel-body" style="display:flex;align-items:center;justify-content:space-between;gap:12px;flex-wrap:wrap">
            <div>
              <strong style="color:var(--state-danger)">Build Profile Contradiction Detected · Auto-pickup paused</strong>
              <div style="font-size:12.5px;margin-top:2px">${esc(cfg.buildProfile.warning)}</div>
            </div>
            <button type="button" class="pill-btn primary" data-sc-fix-profile="${esc(cfg.id)}">Resolve &amp; enable gate →</button>
          </div>
        </section>
      ` : ''}

      <section class="kpi-strip">
        <div class="kpi-card">
          <span class="kpi-label">Open Cards (${esc(cfg.code)})</span>
          <div class="kpi-value">${cfg.counts.tasks}</div>
          <div class="kpi-sub">${pData.escalated || 0} escalated · ${pData.humanReview || 0} human review</div>
        </div>
        <div class="kpi-card">
          <span class="kpi-label">Completed (5d)</span>
          <div class="kpi-value" style="color:var(--state-ok)">${pData.completed5d}</div>
          <div class="kpi-sub">${pData.decisions.toLocaleString('en-US')} recorded decisions</div>
        </div>
        <div class="kpi-card">
          <span class="kpi-label">Token Spend &amp; Policy</span>
          <div class="kpi-value">${esc(pData.tokens)}</div>
          <div class="kpi-sub">${pData.calls} calls · Cap \$${cfg.spendCapDaily}/day · ${esc(cfg.autonomyOverride === 'inherit' ? WORKSPACE_DEFAULTS.autonomy : cfg.autonomyOverride)}</div>
        </div>
        <div class="kpi-card">
          <span class="kpi-label">Sidebar Capabilities</span>
          <div class="kpi-value" style="font-size:16px">${[cfg.capabilities.delivery ? 'Delivery' : null, cfg.capabilities.hosting ? 'Hosted' : null, cfg.capabilities.previews ? 'Previews' : null].filter(Boolean).join(' + ') || 'Code & Docs Only'}</div>
          <div class="kpi-sub">${cfg.capabilities.hosting ? 'Operations menu active' : 'Operations hidden (un-hosted)'}</div>
        </div>
      </section>

      <div class="two-col" style="gap:12px">
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div><h2 class="panel-title">Live Preview URLs &amp; Git Integration</h2><span class="panel-sub">${cfg.worktrees.length} active worktrees · ${cfg.mergeQueue.length} ready to merge</span></div>
            <button type="button" class="pill-btn" onclick="location.hash='#project-git'" style="height:24px;font-size:11px">Git View →</button>
          </div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:8px">
            ${cfg.capabilities.previews && cfg.urls.length ? cfg.urls.map(u => `
              <div class="doc-reader-row">
                <div>
                  <div style="display:flex;align-items:center;gap:6px"><span class="dot ok"></span><strong style="color:var(--fg-strong)">${esc(u.name)}</strong><span class="mono dim">${esc(u.latency)}</span></div>
                  <div class="mono dim" style="font-size:11px">${esc(u.url)} · <code>${esc(u.cmd)}</code></div>
                </div>
                <button type="button" class="pill-btn" onclick="location.hash='#project-urls'" style="height:24px;font-size:11px">Inspect URLs</button>
              </div>
            `).join('') : `
              <div class="doc-reader-row">
                <div><strong style="color:var(--fg-strong)">No Preview URLs configured</strong><div class="dim" style="font-size:11.5px">Enable Previews in Project Settings to show Preview URLs in the sidebar.</div></div>
                <button type="button" class="pill-btn" onclick="location.hash='#settings'" style="height:24px;font-size:11px">Configure</button>
              </div>
            `}
            ${cfg.mergeQueue.map(m => `
              <div class="doc-reader-row">
                <div><strong class="mono">${esc(m.card)}</strong> <span style="font-size:12px">${esc(m.title)}</span></div>
                <span class="badge ok">${esc(m.state)}</span>
              </div>
            `).join('')}
          </div>
        </section>

        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div><h2 class="panel-title">Effective Config &amp; Overrides (${ovrCount} custom)</h2><span class="panel-sub">Inherited from ${esc(ws.title)} unless overridden below</span></div>
            <button type="button" class="pill-btn primary" onclick="location.hash='#settings'" style="height:24px;font-size:11px">Edit Project Settings</button>
          </div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:7px">
            <div class="doc-reader-row">
              <span><strong>Default Agent</strong></span>
              <span>${cfg.agentOverride === 'inherit' ? `<span class="inherit-pill">Inherited · ${esc(WORKSPACE_DEFAULTS.agent)}</span>` : `<span class="override-pill">Override · ${esc(cfg.agentOverride)}</span>`}</span>
            </div>
            <div class="doc-reader-row">
              <span><strong>Orchestrator Autonomy</strong></span>
              <span>${cfg.autonomyOverride === 'inherit' ? `<span class="inherit-pill">Inherited · ${esc(WORKSPACE_DEFAULTS.autonomy)}</span>` : `<span class="override-pill">Override · ${esc(cfg.autonomyOverride)}</span>`}</span>
            </div>
            <div class="doc-reader-row">
              <span><strong>Quota Reset Wait</strong></span>
              <span>${cfg.quotaWaitOverride === 'inherit' ? `<span class="inherit-pill">Inherited · ${esc(WORKSPACE_DEFAULTS.quotaWait)}</span>` : `<span class="override-pill">Override · ${esc(cfg.quotaWaitOverride)} (${cfg.quotaWaitMinutes}m)</span>`}</span>
            </div>
            <div class="doc-reader-row">
              <span><strong>Wiki Source Branch</strong></span>
              <span class="mono" style="font-size:11.5px">${esc(cfg.wikiBranch)}</span>
            </div>
            <div class="doc-reader-row">
              <span><strong>Execution Isolation</strong></span>
              <span class="badge info">${esc(cfg.isolationMode)} · ${cfg.parallelSlots} slots</span>
            </div>
          </div>
        </section>
      </div>
    `;
  }

  /* ==================== 3. GLOBAL SETTINGS (INSTALLATION SCOPE) ==================== */
  function renderGlobalSettings(D, state) {
    const tab = sState.globalTab;
    return `
      <nav class="settings-crumb" aria-label="Settings hierarchy">
        <span class="cur">AGT Studio installation (Global)</span>
      </nav>
      <div class="subnav" role="tablist">
        <button type="button" class="subnav-tab ${tab === 'defaults' ? 'active' : ''}" data-sc-set="globalTab:defaults">Platform Defaults</button>
        <button type="button" class="subnav-tab ${tab === 'workspaces' ? 'active' : ''}" data-sc-set="globalTab:workspaces">Workspaces &amp; Drill-Down</button>
        <button type="button" class="subnav-tab ${tab === 'policies' ? 'active' : ''}" data-sc-set="globalTab:policies">Installation Guardrails &amp; k3s</button>
      </div>
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Global Installation Settings</h1>
          <span class="page-meta">Platform-wide defaults inherited by all workspaces unless overridden at Workspace or Project level</span>
        </div>
        <div class="page-head-right">
          <button type="button" class="pill-btn" data-sc-scope="studio:all:#settings">Open Studio Engineering Settings →</button>
        </div>
      </div>

      ${tab === 'defaults' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Platform Fallbacks (Root of Inheritance Tree)</h2><span class="panel-sub">Workspaces and individual projects inherit these values</span></div>
          <table class="data-table">
            <thead><tr><th>Setting</th><th>Platform Default</th><th>Overridable At</th><th>Source</th></tr></thead>
            <tbody>
              <tr><td><strong>Default Orchestrator Model</strong></td><td class="mono">${esc(WORKSPACE_DEFAULTS.agent)}</td><td>Workspace · Project</td><td class="mono dim">installation.yml</td></tr>
              <tr><td><strong>Default Autonomy Level</strong></td><td><span class="badge info">${esc(WORKSPACE_DEFAULTS.autonomy)}</span></td><td>Workspace · Project</td><td class="mono dim">installation.yml</td></tr>
              <tr><td><strong>Coding Emergency Limit</strong></td><td class="mono">${esc(WORKSPACE_DEFAULTS.emergencyLimit)}</td><td>Workspace only</td><td class="mono dim">G3 @ v1</td></tr>
              <tr><td><strong>Quota Reset Wait Policy</strong></td><td class="mono">${esc(WORKSPACE_DEFAULTS.quotaWait)}</td><td>Workspace · Project</td><td class="mono dim">G4 @ v2</td></tr>
              <tr><td><strong>k3s Work-Container Mode</strong></td><td><span class="badge ok">Canary (ns: studio-jobs)</span></td><td>Project Execution</td><td class="mono dim">KubernetesJobExecutor</td></tr>
            </tbody>
          </table>
        </section>
      ` : tab === 'workspaces' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Configured Workspaces</h2><span class="panel-sub">Select a workspace to switch scope or open its settings</span></div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:8px">
            ${WORKSPACES.map(w => `
              <div class="doc-reader-row">
                <div><strong style="color:var(--fg-strong)">${esc(w.title)}</strong><div class="dim" style="font-size:11.5px">${w.projectCount} projects · ${esc(w.origin)}</div></div>
                <div style="display:flex;gap:6px">
                  <button type="button" class="pill-btn" data-sc-scope="${esc(w.id)}:all:#overview">Open Workspace</button>
                  <button type="button" class="pill-btn primary" data-sc-scope="${esc(w.id)}:all:#settings">Workspace Settings →</button>
                </div>
              </div>
            `).join('')}
          </div>
        </section>
      ` : `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Control Plane &amp; Credential Boundaries</h2><span class="panel-sub">Enforced globally (cannot be relaxed by projects)</span></div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:8px">
            <div class="doc-reader-row"><span><strong>T2 Hardware Key for Secrets &amp; Runner Tokens</strong></span><span class="badge ok">Enforced installation-wide</span></div>
            <div class="doc-reader-row"><span><strong>OA-D4 Route Fencing (/api/auth/*, /hubs/*)</strong></span><span class="badge ok">Enforced (G5 @ v1)</span></div>
            <div class="doc-reader-row"><span><strong>Remote-Only Builds (G3 @ v1)</strong></span><span class="badge ok">kori-gate, runner-01..02, k3s-node-01</span></div>
          </div>
        </section>
      `}
    `;
  }

  /* ==================== 4. PROJECT SETTINGS (INHERITED vs OVERRIDDEN + CAPABILITY TOGGLES) ==================== */
  function renderProjectSettings(projId, D, state) {
    const cfg = getProjectConfig(projId);
    const ws = WORKSPACES.find(w => w.id === cfg.workspaceId) || WORKSPACES[0];
    const tab = sState.settingsTab;
    const ovrCount = countOverrides(cfg);
    const tabs = [
      ['basics', 'Basics & Capabilities'],
      ['overrides', `Models & Overrides (${ovrCount})`],
      ['pipeline', 'Execution & Pipeline'],
      ['workflow', 'Workflow & Ownership'],
      ['preview', 'URL Previews & Retention'],
      ['secrets', 'Secrets & Access'],
    ];

    return `
      <nav class="settings-crumb" aria-label="Settings hierarchy">
        <button type="button" data-sc-scope="installation:all:#settings">AGT Studio installation</button>
        <span>›</span>
        <button type="button" data-sc-scope="${esc(ws.id)}:all:#settings">${esc(ws.title)}</button>
        <span>›</span>
        <span class="cur">${esc(cfg.name)} (${esc(cfg.code)})</span>
      </nav>

      <div class="subnav" role="tablist">
        ${tabs.map(([id, lbl]) => `<button type="button" role="tab" aria-selected="${tab === id}" class="subnav-tab ${tab === id ? 'active' : ''}" data-sc-set="settingsTab:${id}">${lbl}</button>`).join('')}
      </div>

      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title"><span class="proj-tag" style="margin-right:8px"><span class="dot" style="background:${cfg.color}"></span>${esc(cfg.code)}</span>Project Settings · ${esc(cfg.name)}</h1>
          <span class="page-meta">${ovrCount} active project override(s) · Remaining settings inherit from <strong>${esc(ws.title)}</strong></span>
        </div>
        <div class="page-head-right">
          <button type="button" class="pill-btn" data-chat-launch="settings:project">✦ Ask Config Agent</button>
          <button type="button" class="pill-btn" data-sc-scope="${esc(ws.id)}:all:#settings">Workspace Defaults ↑</button>
        </div>
      </div>

      ${sState.testToast ? `<div class="steward-banner" style="padding:8px 12px;margin-bottom:10px"><span><strong>Probe result:</strong> ${esc(sState.testToast)}</span><button type="button" class="pill-btn" data-sc-clear-toast="1" style="height:22px;font-size:11px">Dismiss</button></div>` : ''}

      ${tab === 'basics' ? `
        <div class="two-col" style="gap:12px">
          <section class="panel" style="margin-bottom:0">
            <div class="panel-head"><div><h2 class="panel-title">Project Basics &amp; Wiki Source</h2><span class="panel-sub">Repository identity, branch policy &amp; read-only Wiki ref</span></div></div>
            <div class="panel-body" style="display:flex;flex-direction:column;gap:10px">
              <dl class="meta-grid">
                <dt>Project key</dt><dd class="mono">${esc(cfg.code)}</dd>
                <dt>Repository path</dt><dd class="mono">${esc(cfg.repoPath)}</dd>
                <dt>Integration branch</dt><dd class="mono">${esc(cfg.defaultBranch)} → ${esc(cfg.promoteBranch)}</dd>
                <dt>Build profile</dt><dd><span class="badge ${cfg.buildProfile.status === 'Verified' ? 'ok' : 'danger'}">${esc(cfg.buildProfile.status)}</span> ${cfg.buildProfile.plan ? `<span class="mono dim" style="font-size:11px">${esc(cfg.buildProfile.plan)}</span>` : ''}</dd>
              </dl>
              <label style="display:flex;flex-direction:column;gap:4px;font-size:12px">
                <strong style="color:var(--fg-strong)">Wiki source branch (read-only)</strong>
                <select class="select-compact" data-sc-cfg="wikiBranch" style="max-width:300px">
                  ${['Checkout (instance branch)', 'origin/develop (read-only)', 'origin/main (read-only)'].map(o => `<option value="${esc(o)}" ${cfg.wikiBranch === o ? 'selected' : ''}>${esc(o)}</option>`).join('')}
                </select>
                <span class="dim" style="font-size:11px">Selects which git branch feeds Project Wiki without switching runner checkouts.</span>
              </label>
            </div>
          </section>

          <section class="panel" style="margin-bottom:0">
            <div class="panel-head"><div><h2 class="panel-title">Capabilities (Drives Left Sidebar Navigation)</h2><span class="panel-sub">Toggling a capability adds or hides its views in the left rail immediately</span></div></div>
            <div class="panel-body" style="display:flex;flex-direction:column;gap:8px">
              <div class="cap-toggle-row">
                <div><strong style="color:var(--fg-strong)">Delivery Pipeline</strong><div class="dim" style="font-size:11.5px">Enables Run → Delivery (environments, release notes, rollouts) in sidebar.</div></div>
                <button type="button" class="pill-btn ${cfg.capabilities.delivery ? 'primary' : ''}" data-sc-cap="delivery">${cfg.capabilities.delivery ? 'Enabled ✓' : 'Disabled'}</button>
              </div>
              <div class="cap-toggle-row">
                <div><strong style="color:var(--fg-strong)">Hosted Runtime / Operations</strong><div class="dim" style="font-size:11.5px">Enables Run → Operations (fleet host metrics, alerts, k3s pods) in sidebar.</div></div>
                <button type="button" class="pill-btn ${cfg.capabilities.hosting ? 'primary' : ''}" data-sc-cap="hosting">${cfg.capabilities.hosting ? 'Enabled ✓' : 'Disabled'}</button>
              </div>
              <div class="cap-toggle-row">
                <div><strong style="color:var(--fg-strong)">Embedded Preview URLs</strong><div class="dim" style="font-size:11.5px">Enables Code &amp; Preview → Preview URLs in sidebar for live dev servers.</div></div>
                <button type="button" class="pill-btn ${cfg.capabilities.previews ? 'primary' : ''}" data-sc-cap="previews">${cfg.capabilities.previews ? 'Enabled ✓' : 'Disabled'}</button>
              </div>
            </div>
          </section>
        </div>
      ` : tab === 'overrides' ? `
        <section class="panel">
          <div class="panel-head">
            <div><h2 class="panel-title">Workspace Defaults vs Project Overrides</h2><span class="panel-sub">Project overrides win cleanly over Studio Engineering defaults</span></div>
          </div>
          <div class="panel-body two-col" style="gap:10px">
            <div class="card" style="padding:12px">
              <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:6px">
                <strong style="color:var(--fg-strong)">Default Coding Agent</strong>
                ${cfg.agentOverride === 'inherit' ? '<span class="inherit-pill">Inherited</span>' : '<span class="override-pill">Project override</span>'}
              </div>
              <div class="dim" style="font-size:11.5px;margin-bottom:8px">Workspace fallback: <span class="mono">${esc(WORKSPACE_DEFAULTS.agent)}</span></div>
              <div style="display:flex;gap:6px;align-items:center">
                <select class="select-compact" data-sc-cfg="agentOverride" style="flex:1">
                  <option value="inherit" ${cfg.agentOverride === 'inherit' ? 'selected' : ''}>Inherit workspace default</option>
                  <option value="codex · gpt-6.2-sol (high)" ${cfg.agentOverride === 'codex · gpt-6.2-sol (high)' ? 'selected' : ''}>codex · gpt-6.2-sol (high)</option>
                  <option value="claude · opus-4.6 (high)" ${cfg.agentOverride === 'claude · opus-4.6 (high)' ? 'selected' : ''}>claude · opus-4.6 (high)</option>
                  <option value="claude · sonnet-4.5 (med)" ${cfg.agentOverride === 'claude · sonnet-4.5 (med)' ? 'selected' : ''}>claude · sonnet-4.5 (med)</option>
                </select>
                ${cfg.agentOverride !== 'inherit' ? '<button type="button" class="pill-btn" data-sc-reset="agentOverride" style="height:26px;font-size:11px">Reset</button>' : ''}
              </div>
            </div>

            <div class="card" style="padding:12px">
              <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:6px">
                <strong style="color:var(--fg-strong)">Orchestrator Autonomy Level</strong>
                ${cfg.autonomyOverride === 'inherit' ? '<span class="inherit-pill">Inherited</span>' : '<span class="override-pill">Project override</span>'}
              </div>
              <div class="dim" style="font-size:11.5px;margin-bottom:8px">Workspace fallback: <span class="mono">${esc(WORKSPACE_DEFAULTS.autonomy)}</span></div>
              <div style="display:flex;gap:6px;align-items:center">
                <select class="select-compact" data-sc-cfg="autonomyOverride" style="flex:1">
                  <option value="inherit" ${cfg.autonomyOverride === 'inherit' ? 'selected' : ''}>Inherit workspace (L3 Balanced)</option>
                  <option value="L1 Manual Only" ${cfg.autonomyOverride === 'L1 Manual Only' ? 'selected' : ''}>L1 Manual Only</option>
                  <option value="L2 Guided" ${cfg.autonomyOverride === 'L2 Guided' ? 'selected' : ''}>L2 Guided</option>
                  <option value="L3 Balanced" ${cfg.autonomyOverride === 'L3 Balanced' ? 'selected' : ''}>L3 Balanced</option>
                  <option value="L4 Autonomous" ${cfg.autonomyOverride === 'L4 Autonomous' ? 'selected' : ''}>L4 Autonomous</option>
                </select>
                ${cfg.autonomyOverride !== 'inherit' ? '<button type="button" class="pill-btn" data-sc-reset="autonomyOverride" style="height:26px;font-size:11px">Reset</button>' : ''}
              </div>
            </div>

            <div class="card" style="padding:12px">
              <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:6px">
                <strong style="color:var(--fg-strong)">Quota Reset Wait Policy</strong>
                ${cfg.quotaWaitOverride === 'inherit' ? '<span class="inherit-pill">Inherited</span>' : '<span class="override-pill">Project override</span>'}
              </div>
              <div class="dim" style="font-size:11.5px;margin-bottom:8px">Wait before fallback when primary model reset is near (Workspace: ${esc(WORKSPACE_DEFAULTS.quotaWait)})</div>
              <div style="display:flex;gap:6px;align-items:center">
                <select class="select-compact" data-sc-cfg="quotaWaitOverride" style="flex:1">
                  <option value="inherit" ${cfg.quotaWaitOverride === 'inherit' ? 'selected' : ''}>Inherit global (30 min)</option>
                  <option value="enabled" ${cfg.quotaWaitOverride === 'enabled' ? 'selected' : ''}>Enabled (${cfg.quotaWaitMinutes} min)</option>
                  <option value="disabled" ${cfg.quotaWaitOverride === 'disabled' ? 'selected' : ''}>Disabled for ${esc(cfg.code)}</option>
                </select>
                ${cfg.quotaWaitOverride !== 'inherit' ? '<button type="button" class="pill-btn" data-sc-reset="quotaWaitOverride" style="height:26px;font-size:11px">Reset</button>' : ''}
              </div>
            </div>

            <div class="card" style="padding:12px">
              <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:6px">
                <strong style="color:var(--fg-strong)">Daily Spend Cap</strong>
                <span class="override-pill">\$${cfg.spendCapDaily} / day</span>
              </div>
              <div class="dim" style="font-size:11.5px;margin-bottom:8px">Workspace ceiling: \$${WORKSPACE_DEFAULTS.spendCapDaily}/day · Budget Steward alerts at 80%</div>
              <input type="range" min="20" max="250" step="10" value="${cfg.spendCapDaily}" id="scSpendRange" style="width:100%">
            </div>
          </div>
        </section>
      ` : tab === 'pipeline' ? `
        <section class="panel">
          <div class="panel-head"><div><h2 class="panel-title">Remote Execution Host &amp; Work-Container Isolation</h2><span class="panel-sub">Select runner placement, k3s Job Canary mode, and parallel slot ceiling</span></div></div>
          <div class="panel-body" style="display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:10px">
            <label style="display:flex;flex-direction:column;gap:4px;font-size:12px">
              <strong style="color:var(--fg-strong)">Execution Host Assignment</strong>
              <select class="select-compact" data-sc-cfg="executionHost">
                ${['kori-gate (3×6c) + k3s-node-01', 'k3s-node-01', 'runner-01', 'runner-02', 'review-executor-01'].map(h => `<option value="${esc(h)}" ${cfg.executionHost === h ? 'selected' : ''}>${esc(h)}</option>`).join('')}
              </select>
            </label>
            <label style="display:flex;flex-direction:column;gap:4px;font-size:12px">
              <strong style="color:var(--fg-strong)">Isolation Mode</strong>
              <select class="select-compact" data-sc-cfg="isolationMode">
                ${['k3s Job (Canary)', 'k3s Job (Shadow)', 'Docker worktree', 'Local worktree'].map(m => `<option value="${esc(m)}" ${cfg.isolationMode === m ? 'selected' : ''}>${esc(m)}</option>`).join('')}
              </select>
            </label>
            <label style="display:flex;flex-direction:column;gap:4px;font-size:12px">
              <strong style="color:var(--fg-strong)">Parallel Card Slots</strong>
              <select class="select-compact" data-sc-num="parallelSlots">
                ${[1, 2, 3, 4].map(n => `<option value="${n}" ${cfg.parallelSlots === n ? 'selected' : ''}>${n} concurrent card${n > 1 ? 's' : ''}</option>`).join('')}
              </select>
            </label>
          </div>
        </section>
        <section class="panel">
          <div class="panel-head"><div><h2 class="panel-title">Verification Pipeline Steps (${cfg.pipelineSteps.filter(s => s.enabled).length} / ${cfg.pipelineSteps.length} enabled)</h2><span class="panel-sub">Executed remotely before Auto Review → Human Review</span></div></div>
          <table class="data-table">
            <thead><tr><th>Step</th><th>Runner Host</th><th>Timeout</th><th>Role</th><th>Enabled</th></tr></thead>
            <tbody>
              ${cfg.pipelineSteps.map((st, idx) => `
                <tr>
                  <td><strong style="color:var(--fg-strong)">${esc(st.label)}</strong></td>
                  <td class="mono dim">${esc(st.host)}</td>
                  <td class="mono">${esc(st.timeout)}</td>
                  <td><span class="badge ${st.required ? 'info' : 'neutral'}">${st.required ? 'Required gate' : 'Optional'}</span></td>
                  <td><button type="button" class="pill-btn ${st.enabled ? 'primary' : ''}" data-sc-pipe="${esc(cfg.id)}:${idx}" style="height:24px;font-size:11px">${st.enabled ? 'On ✓' : 'Off'}</button></td>
                </tr>
              `).join('')}
            </tbody>
          </table>
        </section>
      ` : tab === 'workflow' ? `
        <div class="two-col" style="gap:12px">
          <section class="panel" style="margin-bottom:0">
            <div class="panel-head"><div><h2 class="panel-title">Automation &amp; Lane Behavior</h2><span class="panel-sub">How the orchestrator claims and integrates cards in ${esc(cfg.code)}</span></div></div>
            <div class="panel-body" style="display:flex;flex-direction:column;gap:8px">
              <div class="cap-toggle-row">
                <div><strong style="color:var(--fg-strong)">Automatic Ready-Queue Pickup</strong><div class="dim" style="font-size:11.5px">Runner claims top unblocked card automatically.</div></div>
                <button type="button" class="pill-btn ${cfg.autoPickup ? 'primary' : ''}" data-sc-bool="autoPickup">${cfg.autoPickup ? 'Active ✓' : 'Paused'}</button>
              </div>
              <div class="cap-toggle-row">
                <div><strong style="color:var(--fg-strong)">Batch Verification Gate</strong><div class="dim" style="font-size:11.5px">Batches sequential merges through one shared gate run.</div></div>
                <button type="button" class="pill-btn ${cfg.batchGate ? 'primary' : ''}" data-sc-bool="batchGate">${cfg.batchGate ? 'Enabled ✓' : 'Disabled'}</button>
              </div>
              <div class="doc-reader-row"><span><strong>Merge mode</strong></span><span class="mono" style="font-size:11.5px">${esc(cfg.mergeMode)}</span></div>
            </div>
          </section>
          <section class="panel" style="margin-bottom:0">
            <div class="panel-head"><div><h2 class="panel-title">Ownership Routing</h2><span class="panel-sub">Automatic assignee &amp; reviewer selection per path glob</span></div></div>
            <table class="data-table">
              <thead><tr><th>Path Glob</th><th>Primary Owner</th><th>Reviewer</th><th>Gate</th></tr></thead>
              <tbody>
                ${cfg.ownership.map(o => `<tr><td class="mono">${esc(o.glob)}</td><td>${esc(o.owner)}</td><td class="dim">${esc(o.reviewer)}</td><td><span class="badge neutral">${esc(o.tier)}</span></td></tr>`).join('')}
              </tbody>
            </table>
          </section>
        </div>
      ` : tab === 'preview' ? `
        <div class="two-col" style="gap:12px">
          <section class="panel" style="margin-bottom:0">
            <div class="panel-head"><div><h2 class="panel-title">URL Preview Quick Setup</h2><span class="panel-sub">Commands &amp; readiness probes for live previews</span></div></div>
            <div class="panel-body" style="display:flex;flex-direction:column;gap:8px">
              ${cfg.urls.length ? cfg.urls.map(u => `
                <div class="doc-reader-row">
                  <div><strong style="color:var(--fg-strong)">${esc(u.name)}</strong><div class="mono dim" style="font-size:11px">${esc(u.url)} · ${esc(u.cmd)}</div></div>
                  <button type="button" class="pill-btn" data-sc-probe="${esc(u.url)}" style="height:24px;font-size:11px">Probe HTTP 200</button>
                </div>
              `).join('') : '<div class="dim" style="font-size:12px">No preview endpoints registered for this project yet.</div>'}
            </div>
          </section>
          <section class="panel" style="margin-bottom:0">
            <div class="panel-head"><div><h2 class="panel-title">Artifact &amp; Visual Proof Retention</h2><span class="panel-sub">Playwright captures &amp; build bundle retention window</span></div></div>
            <div class="panel-body">
              <select class="select-compact" data-sc-cfg="retentionDays" style="width:100%">
                ${['inherit', '14 days', '30 days', '60 days', '90 days'].map(r => `<option value="${r}" ${cfg.retentionDays === r ? 'selected' : ''}>${r === 'inherit' ? 'Inherit workspace (30 days)' : r + ' (project override)'}</option>`).join('')}
              </select>
            </div>
          </section>
        </div>
      ` : `
        <section class="panel">
          <div class="panel-head"><div><h2 class="panel-title">Project Secrets &amp; Runner Principals</h2><span class="panel-sub">Scoped exclusively to ${esc(cfg.code)} — never exposed to un-fenced chat</span></div></div>
          <table class="data-table">
            <thead><tr><th>Key</th><th>Allowed Scope</th><th>Last Rotated</th><th>Status</th></tr></thead>
            <tbody>
              ${cfg.secrets.length ? cfg.secrets.map(s => `<tr><td class="mono"><strong>${esc(s.key)}</strong></td><td class="dim">${esc(s.scope)}</td><td class="mono dim">${esc(s.rot)}</td><td><span class="badge ok">${esc(s.status)}</span></td></tr>`).join('') : '<tr><td colspan="4" class="dim">No project-specific secrets configured (uses standard runner worktree token).</td></tr>'}
            </tbody>
          </table>
        </section>
      `}
    `;
  }

  /* ==================== 5. FOUR DEDICATED PROJECT-ONLY VIEWS ==================== */
  function renderProjectGit(projId) {
    const cfg = getProjectConfig(projId);
    return `
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">${esc(cfg.code)} · Git &amp; Integration</h1>
          <span class="page-meta">${esc(cfg.repoPath)} · Default: <span class="mono">${esc(cfg.defaultBranch)}</span> → Promote: <span class="mono">${esc(cfg.promoteBranch)}</span></span>
        </div>
        <div class="page-head-right">
          <button type="button" class="pill-btn primary" data-sc-probe="promote:${cfg.defaultBranch}->${cfg.promoteBranch}">Preview ${esc(cfg.defaultBranch)} → ${esc(cfg.promoteBranch)} diff</button>
        </div>
      </div>
      ${sState.testToast ? `<div class="steward-banner" style="padding:8px 12px;margin-bottom:10px"><span>${esc(sState.testToast)}</span><button type="button" class="pill-btn" data-sc-clear-toast="1" style="height:22px;font-size:11px">Dismiss</button></div>` : ''}
      <div class="two-col" style="gap:12px">
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head"><h2 class="panel-title">Active Worktrees &amp; Leases (${cfg.worktrees.length})</h2><span class="panel-sub">Isolated per-card runner checkouts</span></div>
          <table class="data-table">
            <thead><tr><th>Branch</th><th>Card</th><th>Host</th><th>State</th></tr></thead>
            <tbody>
              ${cfg.worktrees.length ? cfg.worktrees.map(w => `<tr><td class="mono">${esc(w.branch)}</td><td><a href="#tasks/${esc(w.card)}" class="mono">${esc(w.card)}</a></td><td class="mono dim">${esc(w.host)}</td><td><span class="badge neutral">${esc(w.dirty)}</span></td></tr>`).join('') : '<tr><td colspan="4" class="dim">No active runner worktrees checked out.</td></tr>'}
            </tbody>
          </table>
        </section>
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head"><h2 class="panel-title">Accepted-Card Merge Queue (${cfg.mergeQueue.length})</h2><span class="panel-sub">Curated publisher queue into ${esc(cfg.defaultBranch)}</span></div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:8px">
            ${cfg.mergeQueue.length ? cfg.mergeQueue.map(m => `
              <div class="doc-reader-row">
                <div><strong class="mono">${esc(m.card)}</strong> <span class="mono dim">${esc(m.sha)}</span> · ${esc(m.title)}</div>
                <span class="badge ok">${esc(m.state)}</span>
              </div>
            `).join('') : '<div class="dim" style="font-size:12px">Merge queue is currently clear.</div>'}
          </div>
        </section>
      </div>
    `;
  }

  function renderProjectUrls(projId) {
    const cfg = getProjectConfig(projId);
    return `
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">${esc(cfg.code)} · Preview URLs</h1>
          <span class="page-meta">Live dev servers, API readiness endpoints &amp; quick restart controls</span>
        </div>
        <div class="page-head-right"><button type="button" class="pill-btn" onclick="location.hash='#settings'">Configure URLs →</button></div>
      </div>
      ${sState.testToast ? `<div class="steward-banner" style="padding:8px 12px;margin-bottom:10px"><span>${esc(sState.testToast)}</span><button type="button" class="pill-btn" data-sc-clear-toast="1" style="height:22px;font-size:11px">Dismiss</button></div>` : ''}
      <section class="panel">
        <table class="data-table">
          <thead><tr><th>Surface</th><th>URL</th><th>Command</th><th>Status</th><th>Latency</th><th>Actions</th></tr></thead>
          <tbody>
            ${cfg.urls.map(u => `
              <tr>
                <td><strong style="color:var(--fg-strong)">${esc(u.name)}</strong></td>
                <td class="mono">${esc(u.url)}</td>
                <td class="mono dim">${esc(u.cmd)}</td>
                <td><span class="badge ok">${esc(u.health)}</span></td>
                <td class="mono">${esc(u.latency)}</td>
                <td><button type="button" class="pill-btn" data-sc-probe="${esc(u.url)}" style="height:24px;font-size:11px">Probe</button></td>
              </tr>
            `).join('')}
          </tbody>
        </table>
      </section>
    `;
  }

  function renderProjectGraph(projId) {
    const cfg = getProjectConfig(projId);
    const comps = cfg.components || [];
    const selectedName = sState.selectedGraphComp[cfg.id] && comps.some(c => c.name === sState.selectedGraphComp[cfg.id])
      ? sState.selectedGraphComp[cfg.id]
      : (comps[0] && comps[0].name);
    const sel = comps.find(c => c.name === selectedName) || comps[0];

    const archDocsMap = {
      'Agent Studio Web': { purpose: 'Stellt Board, Task Detail Clarity, Operations Telemetry und den eingebetteten Agent Chat im Browser dar.', entry: 'frontend/src/app/app.ts → app.routes.ts', adrs: ['AGT-W3474', 'G7'], callers: 'Human Operator Browser (:4200)' },
      'Task Server': { purpose: 'Kanonische REST/SignalR-Schnittstelle für Task-Zustände, Leases, Version-Pins und Lineage.', entry: 'task-server/Program.cs', adrs: ['AGT-W84', 'ADR-0078'], callers: 'Angular SPA, Orchestrator Engine, CLI' },
      'Orchestrator Engine': { purpose: 'Plant Runs, löst Brief-Checks & Model-Routing aus und koordiniert Review-Loops.', entry: 'backend/Features/Orchestrator/', adrs: ['AGT-W3473', 'G4'], callers: 'Task Server Events' },
      'KubernetesJobExecutor': { purpose: 'Startet isolierte Work-Container als Kubernetes Jobs (Off / Shadow / Canary) mit Lease-Fencing.', entry: 'runner/WorkContainers/KubernetesJobExecutor.cs', adrs: ['ADR-0078', 'G1'], callers: 'Orchestrator Engine → k3s-node-01' },
    };

    const coords = [
      { x: 30, y: 40 },
      { x: 265, y: 40 },
      { x: 265, y: 155 },
      { x: 30, y: 155 },
    ];

    const selMeta = sel ? (archDocsMap[sel.name] || {
      purpose: `${sel.name} kapselt den Kernbereich ${sel.path} (${sel.kind}) innerhalb von ${cfg.name}.`,
      entry: `${cfg.repoPath}/${sel.path}`,
      adrs: ['G3', 'G4'],
      callers: sel.deps || 'Workspace Runtime',
    }) : null;

    return `
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">${esc(cfg.code)} · Software Architecture &amp; Component Graph</h1>
          <span class="page-meta">Verstehen, wie Module zusammenspielen (${comps.length} Komponenten · Eigentümer, Einstiegspunkte &amp; Abhängigkeiten)</span>
        </div>
        <div class="page-head-right">
          <button type="button" class="pill-btn" data-chat-launch="arch:${esc(cfg.code)}:${esc(sel ? sel.name : cfg.name)}" style="height:28px;font-size:12px">✦ Architecture Q&amp;A in Chat</button>
        </div>
      </div>

      <div class="pg-arch-layout">
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head"><h2 class="panel-title">System &amp; Data-Flow Map (Klick auf Komponente)</h2><span class="panel-sub">${esc(cfg.repoPath)}</span></div>
          <div class="panel-body">
            <div class="td-arch-wrap">
              <svg class="td-arch-svg" viewBox="0 0 510 245" role="img" aria-label="Architecture topology for ${esc(cfg.code)}">
                <defs>
                  <marker id="pgArrow" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
                    <path d="M 0 1 L 10 5 L 0 9 z" fill="var(--fg-faint)"/>
                  </marker>
                </defs>
                ${comps.slice(0, 4).map((c, idx) => {
                  if (idx >= comps.length - 1 && comps.length > 1) return '';
                  if (idx + 1 >= Math.min(4, comps.length)) return '';
                  const p1 = coords[idx], p2 = coords[idx + 1];
                  return `<line x1="${p1.x + 100}" y1="${p1.y + 30}" x2="${p2.x + 100}" y2="${p2.y + 30}" stroke="var(--border-strong)" stroke-width="1.8" stroke-dasharray="4 3" marker-end="url(#pgArrow)"/>`;
                }).join('')}
                ${comps.slice(0, 4).map((c, idx) => {
                  const pos = coords[idx] || { x: 30 + idx * 140, y: 40 };
                  const isSel = sel && c.name === sel.name;
                  return `
                    <g class="td-arch-node" data-pg-comp="${esc(cfg.id)}:${esc(c.name)}" transform="translate(${pos.x}, ${pos.y})">
                      <rect width="206" height="60" rx="8" fill="${isSel ? 'var(--accent-soft)' : 'var(--bg-surface)'}" stroke="${isSel ? 'var(--accent)' : 'var(--border-strong)'}" stroke-width="${isSel ? '2.2' : '1.3'}"/>
                      <text x="10" y="21" font-size="12" font-weight="700" fill="var(--fg-strong)">${esc(c.name)}</text>
                      <text x="10" y="38" font-size="10" font-family="var(--font-mono)" fill="var(--accent-strong)">${esc(c.kind)}</text>
                      <text x="10" y="51" font-size="9.5" fill="var(--fg-dim)">Owner: ${esc(c.owner)}</text>
                    </g>`;
                }).join('')}
              </svg>
            </div>
          </div>
        </section>

        ${sel && selMeta ? `
          <section class="panel" style="margin-bottom:0">
            <div class="panel-head">
              <div><h2 class="panel-title">${esc(sel.name)}</h2><span class="panel-sub">${esc(sel.kind)} · ${esc(sel.path)}</span></div>
              <button type="button" class="pill-btn primary" data-chat-launch="arch:${esc(cfg.code)}:${esc(sel.name)}" style="height:24px;font-size:11px">✦ Explain</button>
            </div>
            <div class="panel-body" style="display:flex;flex-direction:column;gap:9px">
              <div style="font-size:12.5px;color:var(--fg-strong)"><strong>Was dieses Modul macht:</strong> ${esc(selMeta.purpose)}</div>
              <dl class="meta-grid">
                <dt>Einstiegspunkt</dt><dd class="mono">${esc(selMeta.entry)}</dd>
                <dt>Primary Owner</dt><dd>${esc(sel.owner)}</dd>
                <dt>Abhängig von</dt><dd>${esc(sel.deps)}</dd>
                <dt>Aufrufer / Kontext</dt><dd>${esc(selMeta.callers)}</dd>
              </dl>
              <div style="display:flex;flex-wrap:wrap;gap:5px">
                ${selMeta.adrs.map(a => `<a href="${a.startsWith('AGT-W') ? '#documents/' + esc(a) : '#goals'}" class="ver-chip current" style="text-decoration:none">${esc(a)} →</a>`).join('')}
              </div>
            </div>
          </section>
        ` : ''}
      </div>

      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">Component Inventory &amp; Ownership (${comps.length})</h2><span class="panel-sub">Klick auf eine Zeile fokussiert das Modul im Architektur-Diagramm</span></div>
        <table class="data-table">
          <thead><tr><th>Component</th><th>Runtime Kind</th><th>Path</th><th>Primary Owner</th><th>Depends On</th></tr></thead>
          <tbody>
            ${comps.map(c => `
              <tr class="row-clickable ${sel && c.name === sel.name ? 'selected' : ''}" data-pg-comp="${esc(cfg.id)}:${esc(c.name)}">
                <td><strong style="color:var(--fg-strong)">${esc(c.name)}</strong></td>
                <td><span class="badge neutral">${esc(c.kind)}</span></td>
                <td class="mono dim">${esc(c.path)}</td>
                <td>${esc(c.owner)}</td>
                <td class="dim">${esc(c.deps)}</td>
              </tr>`).join('')}
          </tbody>
        </table>
      </section>
    `;
  }

  function renderProjectWorkflow(projId) {
    const cfg = getProjectConfig(projId);
    const stages = [
      { name: 'Backlog', sort: cfg.laneSort.backlog, auto: 'Prioritize', tone: 'neutral' },
      { name: 'Ready', sort: cfg.laneSort.ready, auto: cfg.autoPickup ? 'Auto-claim' : 'Paused', tone: 'ok' },
      { name: 'In Progress', sort: cfg.laneSort.progress, auto: `${cfg.isolationMode}`, tone: 'warn' },
      { name: 'Post Proc', sort: 'Completion order', auto: cfg.batchGate ? 'Batch gate' : 'Direct gate', tone: 'warn' },
      { name: 'Auto Review', sort: 'Gate exit', auto: 'Rubric v5', tone: 'info' },
      { name: 'Human Review', sort: cfg.laneSort.review, auto: 'Owner T1/T2', tone: 'info' },
      { name: 'Integrated', sort: 'Merge SHA', auto: cfg.defaultBranch, tone: 'ok' },
    ];
    return `
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">${esc(cfg.code)} · Workflow &amp; Lanes</h1>
          <span class="page-meta">Per-lane ordering, auto-pickup policy &amp; transition behavior</span>
        </div>
        <div class="page-head-right">
          <button type="button" class="pill-btn ${cfg.autoPickup ? 'primary' : ''}" data-sc-bool="autoPickup">Auto-Pickup: ${cfg.autoPickup ? 'ON' : 'PAUSED'}</button>
        </div>
      </div>
      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">7-Stage Delivery Lane Flow</h2><span class="panel-sub">${esc(cfg.mergeMode)}</span></div>
        <div class="panel-body">
          <div class="wf-pipeline">
            ${stages.map((s, idx) => `
              <div class="wf-stage">
                <div style="display:flex;justify-content:space-between;align-items:center">
                  <strong style="font-size:12px;color:var(--fg-strong)">${idx + 1}. ${esc(s.name)}</strong>
                  <span class="dot ${s.tone}"></span>
                </div>
                <div class="dim" style="font-size:11px">Sort: ${esc(s.sort)}</div>
                <div class="mono" style="font-size:10.5px;color:var(--accent-strong)">${esc(s.auto)}</div>
              </div>
            `).join('')}
          </div>
        </div>
      </section>
    `;
  }

  /* ==================== 6. EVENT BINDINGS ==================== */
  function bind(viewRoot, state, D, render, setScope) {
    viewRoot.querySelectorAll('[data-sc-scope]').forEach(el => el.addEventListener('click', () => {
      const [ws, proj, hash] = el.dataset.scScope.split(':');
      setScope(ws, proj, hash || null);
    }));
    viewRoot.querySelectorAll('[data-sc-set]').forEach(b => b.addEventListener('click', () => {
      const [k, v] = b.dataset.scSet.split(':');
      sState[k] = v;
      render();
    }));
    viewRoot.querySelectorAll('[data-sc-cap]').forEach(b => b.addEventListener('click', () => {
      const cfg = getProjectConfig(state.project);
      const cap = b.dataset.scCap;
      cfg.capabilities[cap] = !cfg.capabilities[cap];
      render();
    }));
    viewRoot.querySelectorAll('[data-sc-bool]').forEach(b => b.addEventListener('click', () => {
      const cfg = getProjectConfig(state.project);
      const k = b.dataset.scBool;
      cfg[k] = !cfg[k];
      render();
    }));
    viewRoot.querySelectorAll('select[data-sc-cfg]').forEach(sel => sel.addEventListener('change', () => {
      const cfg = getProjectConfig(state.project);
      cfg[sel.dataset.scCfg] = sel.value;
      render();
    }));
    viewRoot.querySelectorAll('select[data-sc-num]').forEach(sel => sel.addEventListener('change', () => {
      const cfg = getProjectConfig(state.project);
      cfg[sel.dataset.scNum] = parseInt(sel.value, 10);
      render();
    }));
    viewRoot.querySelectorAll('[data-sc-reset]').forEach(b => b.addEventListener('click', () => {
      const cfg = getProjectConfig(state.project);
      cfg[b.dataset.scReset] = 'inherit';
      render();
    }));
    const spend = viewRoot.querySelector('#scSpendRange');
    if (spend) spend.addEventListener('input', e => {
      const cfg = getProjectConfig(state.project);
      cfg.spendCapDaily = parseInt(e.target.value, 10);
      render();
    });
    viewRoot.querySelectorAll('[data-sc-pipe]').forEach(b => b.addEventListener('click', () => {
      const [pid, idxStr] = b.dataset.scPipe.split(':');
      const cfg = getProjectConfig(pid);
      const step = cfg.pipelineSteps[parseInt(idxStr, 10)];
      if (step) step.enabled = !step.enabled;
      render();
    }));
    viewRoot.querySelectorAll('[data-sc-fix-profile]').forEach(b => b.addEventListener('click', () => {
      const cfg = getProjectConfig(b.dataset.scFixProfile);
      cfg.buildProfile = { status: 'Verified', plan: 'ajv validate patterns/*.json', gate: true, pickup: true };
      cfg.pipelineSteps.forEach(s => { s.enabled = true; });
      cfg.autoPickup = true;
      render();
    }));
    viewRoot.querySelectorAll('[data-sc-probe]').forEach(b => b.addEventListener('click', () => {
      sState.testToast = `${b.dataset.scProbe} · HTTP 200 OK · Clean diff / readiness verified just now.`;
      render();
    }));
    viewRoot.querySelectorAll('[data-sc-clear-toast]').forEach(b => b.addEventListener('click', () => {
      sState.testToast = '';
      render();
    }));
    viewRoot.querySelectorAll('[data-pg-comp]').forEach(el => el.addEventListener('click', () => {
      const idx = el.dataset.pgComp.indexOf(':');
      const pid = el.dataset.pgComp.slice(0, idx);
      const cname = el.dataset.pgComp.slice(idx + 1);
      sState.selectedGraphComp[pid] = cname;
      render();
    }));
  }

  window.STUDIO_PROJECT_SCOPE = {
    WORKSPACES,
    PROJECT_CONFIGS,
    getProjectConfig,
    guardRouteForScope,
    syncShellScope,
    renderProjectOverview,
    renderGlobalSettings,
    renderProjectSettings,
    renderProjectGit,
    renderProjectUrls,
    renderProjectGraph,
    renderProjectWorkflow,
    bind,
  };
})();
