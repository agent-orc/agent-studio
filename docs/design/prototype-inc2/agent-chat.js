// ============================================================================
// Agent Studio — Inc 2 Studio-Wide Antigravity & Claude-Code Agentic Chat System
// Provides:
// 1. Persistent Global Agent Chat Dock (side-by-side next to ANY Studio view, Ctrl+J)
// 2. Central All-Sessions Hub (#chat) aggregating EVERY session across Tasks,
//    Server/Ops, Docs/Wiki, Goals/Org & Change Monitor with full Token Usage,
//    Cache Hit, Cost ($), Age, Context Window % and Tool-Call Inspector.
// 3. Antigravity / Claude-Code Turn Anatomy: Collapsible Thought, Expandable Tool
//    Call cards, Diffs, Interactive Action Approvals (actually mutating D.tasks
//    and alerts in prototype), Slash commands (/task, /server, /drift, /wiki, /plan),
//    and dynamic @context attachments.
// ============================================================================
(function () {
  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  function totalTokens(s) {
    return (s.tokensIn || 0) + (s.tokensThink || 0) + (s.tokensOut || 0);
  }

  function fmtTok(n) {
    if (n >= 1000000) return (n / 1000000).toFixed(2) + 'm';
    if (n >= 1000) return Math.round(n / 1000) + 'k';
    return String(n);
  }

  function countToolCalls(s) {
    return (s.turns || []).reduce((acc, t) => acc + ((t.tools && t.tools.length) || 0), 0);
  }

  const TEAM_MEMBERS = [
    { handle: '@product', actor: 'Product manager', role: 'Concept & Scope Lead', defaultCli: 'claude-4.5-sonnet' },
    { handle: '@quality', actor: 'Quality lead', role: 'Verification & Policy', defaultCli: 'gpt-6.2-sol' },
    { handle: '@security', actor: 'Security & Provider Counsel', role: 'ToS & Sandbox Compliance', defaultCli: 'opus-4.6' },
    { handle: '@cost', actor: 'Cost & Performance Steward', role: 'Warm CLI & TTFT Lead', defaultCli: 'gpt-6.2-sol' },
    { handle: '@design', actor: 'Chat Library Maintainer', role: 'UI & Library v0.6.1+', defaultCli: 'claude-4.5-sonnet' },
    { handle: '@chronicler', actor: 'Evolution Chronicler', role: 'Story, UI & Code Diff Lead', defaultCli: 'claude-4.5-sonnet' },
    { handle: '@general', actor: 'Allgemeiner Studio-Chat', role: 'Default Fallback', defaultCli: 'gpt-6.2-mini' },
  ];

  function memberByHandle(handle) {
    return TEAM_MEMBERS.find(m => m.handle === handle) || null;
  }

  function memberByActor(actor) {
    return TEAM_MEMBERS.find(m => m.actor === actor) || TEAM_MEMBERS[TEAM_MEMBERS.length - 1];
  }

  function resolveRouting(session, text) {
    const low = String(text || '').toLowerCase();
    for (const m of TEAM_MEMBERS) {
      if (m.handle !== '@general' && low.includes(m.handle)) {
        return { member: m, reason: `Direkte @-Ansprache (${m.handle})` };
      }
    }
    const ctx = (session.attachedContext || []).join(' ').toLowerCase();
    if (ctx.includes('agt-5017') || ctx.includes('team-member-chat')) {
      return { member: TEAM_MEMBERS[0], reason: 'Kontext-Rolle · Besitzer von AGT-5017' };
    }
    if (ctx.includes('progress') || ctx.includes('story') || session.originRoute === '#progress') {
      return { member: memberByHandle('@chronicler'), reason: 'Kontext-Rolle · Evolution Chronicler (@chronicler)' };
    }
    if (session.area === 'Server/Ops') {
      return { member: TEAM_MEMBERS[1], reason: 'Kontext-Rolle · Server/Ops' };
    }
    return { member: memberByHandle('@general'), reason: 'Kein @name & kein Rollen-Kontext → Allgemeiner Chat' };
  }

  const cState = {
    dockOpen: false,
    activeSessionId: 'SES-108',
    areaFilter: 'all',       // all | Tasks | Server/Ops | Docs/Wiki | Goals/Org | Change Monitor | Archived
    sortBy: 'recent',        // recent | tokens | cost
    search: '',
    nextTaskSeq: 4972,
    rightsPanelOpen: false,
    memberRights: {
      '@product':  { proposeTask: true,  editDocs: true,  triggerRun: false, approveCli: false },
      '@quality':  { proposeTask: true,  editDocs: false, triggerRun: true,  approveCli: false },
      '@security': { proposeTask: false, editDocs: true,  triggerRun: false, approveCli: true  },
      '@cost':       { proposeTask: true,  editDocs: false, triggerRun: true,  approveCli: false },
      '@design':     { proposeTask: true,  editDocs: true,  triggerRun: false, approveCli: false },
      '@chronicler': { proposeTask: false, editDocs: true,  triggerRun: false, approveCli: false },
    },
    sessions: [
      {
        id: 'SES-108',
        area: 'Tasks',
        originRoute: '#tasks/AGT-5017',
        originLabel: 'Konzept · AGT-5017',
        title: 'AGT-5017 Team-Member-Chat: Routing, Gedächtnis, Warme CLIs & Rechte',
        persona: 'Product manager',
        model: 'claude-4.5-sonnet',
        effort: 'high',
        mode: 'Planning',
        status: 'live',
        createdAge: '18m ago',
        lastActive: '2m ago',
        sortOrder: 108,
        tokensIn: 84000,
        tokensCached: 58000,
        tokensThink: 19000,
        tokensOut: 14000,
        contextMax: 200000,
        costUsd: 0.62,
        pins: ['Product manager @ v4', 'AGT-5017 @ v1', 'docs/team-member-chat/', 'AGT-5008'],
        attachedContext: ['@AGT-5017', '@docs/team-member-chat/', '@AGT-5008'],
        turns: [
          {
            role: 'user',
            time: '20:14',
            context: ['@AGT-5017', '@docs/team-member-chat/'],
            text: 'Wer antwortet eigentlich, wenn ich im Konzept AGT-5017 keinen Namen mit @ schreibe — und wie übergeben wir an Sicherheit?',
          },
          {
            role: 'agent',
            actor: 'Product manager',
            actorRole: 'Concept & Scope Lead',
            routeReason: 'Kontext-Rolle · Besitzer von AGT-5017',
            model: 'claude-4.5-sonnet',
            time: '20:14',
            thoughtSec: '2.1s',
            memory: {
              read: ['role/product-manager.md@v4', 'decisions/2026-12-09-handoff.md', 'docs/team-member-chat/01-routing.md'],
              written: 'Gemerkt: Operator prüft Fallback-Kette @name → Kontext-Rolle → Allgemein für docs/team-member-chat/.',
            },
            text: 'Ohne `@name` greift **Stufe 2 (Kontext-Rolle)**: Da `@AGT-5017` mir zugeordnet ist, antworte ich direkt. Fehlt auch ein Rollen-Kontext, antwortet der **Allgemeine Chat**. Mit `@security` übergibst du sofort (Zweitmeinungs-Regel vom `09.12.`).',
            tokDelta: '+16.4k tok (68% cached)',
            costDelta: '$0.11',
          },
          {
            role: 'user',
            time: '20:16',
            context: ['@AGT-5017', '@security'],
            text: '@security Prüfe kurz die Anbieterregeln für warme offene Sitzungen: Eigene Installation vs. Studio als Produkt!',
          },
          {
            role: 'agent',
            actor: 'Security & Provider Counsel',
            actorRole: 'ToS & Sandbox Compliance',
            handoff: 'Product manager → Security & Provider Counsel (via @security)',
            routeReason: 'Direkte @-Ansprache (@security)',
            model: 'opus-4.6',
            time: '20:16',
            thoughtSec: '2.8s',
            memory: {
              read: ['role/security-counsel.md@v2', 'policy/provider-tos-matrix.md', 'docs/team-member-chat/04-provider-rules.md'],
              written: 'Policy-Check: Multi-Tenant OAuth/Local CLI im Produkt-Hosting strikt auf Verboten markiert.',
            },
            tools: [
              { name: 'policy.provider.tosMatrix("local-vs-hosted")', ms: '62ms', status: 'ok', out: 'own_install: claude=Erlaubt, codex=Unklar, agy=Erlaubt · studio_product: claude=Verboten(OAuth), codex=Verboten, agy=Erlaubt(Service-Key)' },
            ],
            text: 'Klare Trennung in `04-provider-rules.md`: Auf **deiner eigenen Installation** sind warme OAuth-Sitzungen für `Claude Code` & `agy` **Erlaubt** (`Codex`: *Unklar* wegen Session-Lease). In **Studio als Produkt** (Multi-Tenant) sind lokale User-CLI-Sessions **Verboten** — dort braucht jedes Mitglied eigene API/Service-Keys (`Erlaubt`).',
            tokDelta: '+22.1k tok (71% cached)',
            costDelta: '$0.16',
          },
        ],
      },
      {
        id: 'SES-107',
        area: 'Server/Ops',
        originRoute: '#operations',
        originLabel: 'Operations · kori-gate',
        title: 'Diagnose AGT-4966 verification timeout & kori-gate 94% CPU spike',
        persona: 'Ops & Release Lead',
        model: 'gpt-6.2-sol',
        effort: 'high',
        mode: 'Planning',
        status: 'live',
        createdAge: '14m ago',
        lastActive: '4m ago',
        sortOrder: 107,
        tokensIn: 112000,
        tokensCached: 74000,
        tokensThink: 24000,
        tokensOut: 12000,
        contextMax: 200000,
        costUsd: 0.96,
        pins: ['Quality lead @ v3', 'G2 @ v2', 'kori-gate (24c/48G)'],
        attachedContext: ['@kori-gate', '@AGT-4966', '@DEC-51'],
        turns: [
          {
            role: 'user',
            time: '19:51',
            context: ['@kori-gate', '@AGT-4966'],
            text: '/server kori-gate spiked to 94% CPU on AGT-4966. Should we split the backend verification fixture or raise the 900s timeout?',
          },
          {
            role: 'agent',
            actor: 'Ops & Release Lead',
            model: 'gpt-6.2-sol',
            time: '19:51',
            thoughtSec: '3.2s',
            thought: 'Checked kori-gate telemetry series: bucket 08:00 hit 94% CPU and 41.8 GiB RAM on 1 single verification shard holding Npgsql pool locks during teardown. Raising timeout hides the leak; splitting into 4 parallel shards clears pg_locks cleanly.',
            tools: [
              { name: 'ops.host.metrics("kori-gate")', ms: '84ms', status: 'ok', out: 'cores=24 · peak_cpu=94% · peak_ram=41.8/48GiB · slots=2/3 · bottleneck=TaskTransitionFixture.DisposeAsync' },
              { name: 'studio-op.logs("AGT-4966", tail=40)', ms: '112ms', status: 'ok', out: 'EXIT 124 (timeout 900s) during OrchestrationReplayTests · 412/412 unit tests green' },
            ],
            diff: [
              '− <TestTimeoutSeconds>900</TestTimeoutSeconds>',
              '+ <ParallelTestShards>4</ParallelTestShards>',
              '+ NpgsqlConnection.ClearPool(_tenantConn); // deterministic schema teardown',
            ],
            text: 'Root cause confirmed on **kori-gate**: running `Backend.Verification` unsharded held Postgres connection pool locks across `DisposeAsync()`, pushing RAM to `41.8 GiB` and hitting the `900s` wall-clock cap. Recommend approving `DEC-51` Option 1 (`4 shards`) instead of extending the timeout.',
            approval: {
              id: 'apr-ses-107',
              actionType: 'apply-shard',
              title: 'Configure 4 parallel shards on kori-gate & re-queue AGT-4966',
              meta: 'Updates VerificationRunner.props · cuts expected runtime 15.2m → ~4.8m',
              btnLabel: '✓ Split into 4 shards & retry',
              doneLabel: '4 shards queued for AGT-4966 ✓',
              done: false,
            },
            tokDelta: '+38.4k tok (66% cached)',
            costDelta: '$0.24',
          },
        ],
      },
      {
        id: 'SES-106',
        area: 'Tasks',
        originRoute: '#tasks',
        originLabel: 'Taskboard · Backlog',
        title: 'Create task card: WireGuard mesh latency & packet-drop alert rule',
        persona: 'Studio engineering lead',
        model: 'gpt-6.2-sol',
        effort: 'high',
        mode: 'Planning',
        status: 'approval',
        createdAge: '22m ago',
        lastActive: '18m ago',
        sortOrder: 106,
        tokensIn: 52000,
        tokensCached: 36000,
        tokensThink: 14000,
        tokensOut: 8000,
        contextMax: 200000,
        costUsd: 0.44,
        pins: ['Studio eng lead @ v4', 'prompt-brief-check @ v7', 'G4 @ v2'],
        attachedContext: ['@Taskboard', '@k3s-node-01'],
        turns: [
          {
            role: 'user',
            time: '19:37',
            context: ['@Taskboard', '@k3s-node-01'],
            text: '/task Add WireGuard mesh latency p95 > 45ms alert rule and sparkline to Operations Monitoring',
          },
          {
            role: 'agent',
            actor: 'Studio engineering lead',
            model: 'gpt-6.2-sol',
            time: '19:37',
            thoughtSec: '2.4s',
            thought: 'Validated against prompt-brief-check @ v7: scope is self-contained in ops-telemetry + Operations Monitoring alert rules. No blocking dependencies found; assigning gpt-6.2-sol (medium).',
            tools: [
              { name: 'prompt-brief-check@v7', ms: '62ms', status: 'ok', out: '0 open blockers · brief clarity 96/100 · pinned G4@v2 & R5 dark-theme check' },
              { name: 'studio-op.task.draft', ms: '95ms', status: 'ok', out: 'Prepared AGT-4972 in Ready · project=AGT · model=gpt-6.2-sol · level=medium' },
            ],
            text: 'Brief validated under `prompt-brief-check @ v7`. Ready to publish **AGT-4972** into the **Ready** column on the Taskboard with full version pins and R1–R9 acceptance criteria.',
            approval: {
              id: 'apr-ses-106',
              actionType: 'create-task',
              taskSpec: {
                key: 'AGT-4972',
                project: 'AGT',
                title: 'Add WireGuard mesh latency p95 > 45ms alert rule and sparkline to Operations Monitoring',
                model: 'gpt-6.2-sol',
                level: 'medium',
                summary: 'Emits an active firing alert when runner-02 or k3s-node-01 WireGuard tunnel RTT exceeds 45ms p95.',
              },
              title: 'Create Task Card AGT-4972 on Taskboard (Ready lane)',
              meta: 'Project AGT · gpt-6.2-sol (medium) · prompt-brief-check @ v7 synced',
              btnLabel: '✓ Create Task AGT-4972',
              doneLabel: 'Created AGT-4972 on Taskboard ✓',
              done: false,
            },
            tokDelta: '+24.1k tok (70% cached)',
            costDelta: '$0.14',
          },
        ],
      },
      {
        id: 'SES-105',
        area: 'Docs/Wiki',
        originRoute: '#documents/AGT-W3473',
        originLabel: 'Documents · AGT-W3473',
        title: 'Audit stale readers on AGT-W3473 @ v4 & sync 2 drifting task cards',
        persona: 'Org & Change Steward',
        model: 'claude-4.5-sonnet',
        effort: 'medium',
        mode: 'Fast',
        status: 'settled',
        createdAge: '1h ago',
        lastActive: '1h ago',
        sortOrder: 105,
        tokensIn: 62000,
        tokensCached: 44000,
        tokensThink: 15000,
        tokensOut: 9000,
        contextMax: 200000,
        costUsd: 0.51,
        pins: ['AGT-W3473 @ v4', 'Org & Change Steward @ v1'],
        attachedContext: ['@AGT-W3473', '@CHG-11'],
        turns: [
          {
            role: 'user',
            time: '18:40',
            context: ['@AGT-W3473'],
            text: '/drift Check which team members and open cards have not read AGT-W3473 v4 yet',
          },
          {
            role: 'agent',
            actor: 'Org & Change Steward',
            model: 'claude-4.5-sonnet',
            time: '18:40',
            thoughtSec: '1.9s',
            thought: 'Scanned readership ledger for AGT-W3473@v4 and card pins across 160 open cards.',
            tools: [
              { name: 'wiki.readership("AGT-W3473")', ms: '54ms', status: 'ok', out: '4/6 current on v4 · stale(v3): Studio engineering lead, Second opinion' },
              { name: 'steward.drift.scan("AGT-W3473")', ms: '71ms', status: 'ok', out: '2 open cards pinned to v3: AGT-3383, AGT-4779' },
            ],
            text: 'Found **2 stale team readers** (`Studio engineering lead`, `Second opinion` still on `v3`) and **2 open task cards** (`AGT-3383`, `AGT-4779`) referencing `AGT-W3473 @ v3`. Prepared targeted CHG-11 delta summary for re-briefing.',
            tokDelta: '+19.2k tok (71% cached)',
            costDelta: '$0.11',
          },
        ],
      },
      {
        id: 'SES-104',
        area: 'Change Monitor',
        originRoute: '#monitoring/changes',
        originLabel: 'Change Monitor · CHG-14',
        title: 'Tune prompt-review v5 threshold to cut +14 Human Review backlog',
        persona: 'Quality lead',
        model: 'opus-4.6',
        effort: 'high',
        mode: 'Planning',
        status: 'approval',
        createdAge: '2h ago',
        lastActive: '2h ago',
        sortOrder: 104,
        tokensIn: 148000,
        tokensCached: 86000,
        tokensThink: 48000,
        tokensOut: 18000,
        contextMax: 200000,
        costUsd: 1.68,
        pins: ['Quality lead @ v3', 'G2 @ v2', 'prompt-review @ v5'],
        attachedContext: ['@CHG-14', '@G2'],
        turns: [
          {
            role: 'user',
            time: '17:50',
            context: ['@CHG-14', '@G2'],
            text: '/plan CHG-14 cut escaped defects by -80%, but Human Review wait rose +5.4h. How do we keep quality without blocking trivial CSS tweaks?',
          },
          {
            role: 'agent',
            actor: 'Quality lead',
            model: 'opus-4.6',
            time: '17:51',
            thoughtSec: '4.1s',
            thought: 'Analyzed 14 escalated review cards post-CHG-14: 6 were < 4px spacing deltas that triggered full Human Review because threshold was set to any layout diff > 0%. Raising harmless-delta auto-pass to 5% while keeping semantic assertion checks resolves 42% of queue spike.',
            tools: [
              { name: 'steward.impact("CHG-14")', ms: '138ms', status: 'ok', out: 'regressions: 10→2 (-80%) · review_wait: 11.4h→16.8h (+47%)' },
            ],
            diff: [
              '− Escalate to Human Review whenever UI layout delta > 0%',
              '+ Escalate when semantic assertion fails OR Playwright layout delta > 5%',
            ],
            text: 'Updating `prompt-review @ v5` with a `5%` non-semantic spacing tolerance keeps the `-80%` regression win while cutting the Human Review queue by ~6 cards/day.',
            approval: {
              id: 'apr-ses-104',
              actionType: 'generic',
              title: 'Publish prompt-review @ v5 tuning under CHG-14',
              meta: 'Tracked automatically by Org & Change Steward for 7 days',
              btnLabel: '✓ Apply CHG-14 tuning',
              doneLabel: 'Applied prompt-review v5 tuning ✓',
              done: false,
            },
            tokDelta: '+46.8k tok (58% cached)',
            costDelta: '$0.42',
          },
        ],
      },
      {
        id: 'SES-103',
        area: 'Goals/Org',
        originRoute: '#goals',
        originLabel: 'Goals · G4 @ v2',
        title: 'Verify -68% quota stall drop after 85% Codex fallback change',
        persona: 'Cost controller',
        model: 'claude-4.5-sonnet',
        effort: 'medium',
        mode: 'Fast',
        status: 'settled',
        createdAge: '5h ago',
        lastActive: '5h ago',
        sortOrder: 103,
        tokensIn: 46000,
        tokensCached: 34000,
        tokensThink: 11000,
        tokensOut: 7000,
        contextMax: 200000,
        costUsd: 0.38,
        pins: ['G4 @ v2', 'Cost controller @ v2'],
        attachedContext: ['@G4', '@CHG-13'],
        turns: [
          {
            role: 'user',
            time: '14:25',
            context: ['@G4', '@CHG-13'],
            text: 'Did lowering G4 fallback from 90% to 85% impact Claude headroom?',
          },
          {
            role: 'agent',
            actor: 'Cost controller',
            model: 'claude-4.5-sonnet',
            time: '14:25',
            thoughtSec: '1.6s',
            thought: 'Comparing quota timeseries before/after CHG-13: deferrals dropped 38→12/day while Claude weekly utilization stabilized at 23%.',
            tools: [{ name: 'ledger.quota.compare("G4@v1", "G4@v2")', ms: '68ms', status: 'ok', out: 'codex_waits: -68% · claude_wk: 23% · net_savings: ~$140/day' }],
            text: 'Net positive under **G4 @ v2**: quota-stall deferrals fell **-68%** (`38 → 12/day`) and Claude weekly sits safely at **23%**.',
            tokDelta: '+16.5k tok (74% cached)',
            costDelta: '$0.09',
          },
        ],
      },
      {
        id: 'SES-102',
        area: 'Server/Ops',
        originRoute: '#operations',
        originLabel: 'Operations · k3s-node-01',
        title: 'Promote KubernetesJobExecutor from shadow to canary on k3s-node-01',
        persona: 'Platform lead',
        model: 'gpt-6.2-sol',
        effort: 'medium',
        mode: 'Planning',
        status: 'settled',
        createdAge: '9h ago',
        lastActive: '9h ago',
        sortOrder: 102,
        tokensIn: 82000,
        tokensCached: 54000,
        tokensThink: 21000,
        tokensOut: 9000,
        contextMax: 200000,
        costUsd: 0.72,
        pins: ['k3s-node-01', 'KubernetesJobExecutor'],
        attachedContext: ['@k3s-node-01'],
        turns: [
          {
            role: 'user',
            time: '10:40',
            context: ['@k3s-node-01'],
            text: 'Verify k3s cleanup receipts on studio-jobs namespace before switching RUNNER_KUBERNETES_JOB_MODE to canary.',
          },
          {
            role: 'agent',
            actor: 'Platform lead',
            model: 'gpt-6.2-sol',
            time: '10:41',
            thoughtSec: '2.1s',
            thought: 'Checked last 20 shadow jobs: 0 residue files, credential revocation verified on every attempt, half-core grants honored.',
            tools: [{ name: 'k3s.jobs.verify("studio-jobs")', ms: '124ms', status: 'ok', out: 'cleanupVerified=true (20/20) · residue=0 · ttl=300s · mode=canary ready' }],
            text: 'All 20 shadow jobs passed `CleanupVerified = true` with zero credential residue. `k3s-node-01` is now actively serving canary pods for `AGT-4141` and `AGT-4778`.',
            tokDelta: '+28.0k tok (66% cached)',
            costDelta: '$0.18',
          },
        ],
      },
      {
        id: 'SES-101',
        area: 'Tasks',
        originRoute: '#tasks',
        originLabel: 'Taskboard · Archive',
        title: 'Enforce R9 single lane-presentation source in lint:structure',
        persona: 'Design lead',
        model: 'gpt-6.2-mini',
        effort: 'low',
        mode: 'Fast',
        status: 'archived',
        createdAge: '2d ago',
        lastActive: '2d ago',
        sortOrder: 101,
        tokensIn: 74000,
        tokensCached: 59000,
        tokensThink: 9000,
        tokensOut: 12000,
        contextMax: 200000,
        costUsd: 0.54,
        pins: ['AGT-W21 @ v4', 'Design lead @ v3'],
        attachedContext: ['@AGT-4847'],
        turns: [
          {
            role: 'user',
            time: '08 Dec',
            context: ['@AGT-4847'],
            text: 'Add automated check ensuring lane names and tones come from one canonical map.',
          },
          {
            role: 'agent',
            actor: 'Design lead',
            model: 'gpt-6.2-mini',
            time: '08 Dec',
            thoughtSec: '1.1s',
            thought: 'Updated scripts/lint-structure.mjs and verified 0 hits across components.',
            tools: [{ name: 'runner.exec("npm run lint:structure")', ms: '410ms', status: 'ok', out: '0 R1–R9 violations' }],
            text: 'Merged in commit `9b9c53b6` and verified clean across Light and Dark themes.',
            tokDelta: '+18.0k tok (80% cached)',
            costDelta: '$0.10',
          },
        ],
      },
    ],
  };

  function getActiveSession() {
    return cState.sessions.find(s => s.id === cState.activeSessionId) || cState.sessions[0];
  }

  function areaBadgeClass(area) {
    if (area === 'Server/Ops') return 'warn';
    if (area === 'Tasks') return 'info';
    if (area === 'Docs/Wiki') return 'ok';
    if (area === 'Change Monitor') return 'danger';
    return 'neutral';
  }

  function statusDotClass(st) {
    if (st === 'live') return 'ok';
    if (st === 'approval') return 'warn';
    if (st === 'archived') return 'neutral';
    return 'info';
  }

  function statusLabel(st) {
    if (st === 'live') return 'Live';
    if (st === 'approval') return 'Needs Approval';
    if (st === 'archived') return 'Archived';
    return 'Settled';
  }

  // ==================== TURN & COMPOSER RENDERERS (SHARED BY DOCK & HUB) ====================
  function renderTurnsHtml(session, compact) {
    return (session.turns || []).map((t, idx) => {
      if (t.role === 'user') {
        return `
          <div class="ac-turn ac-user">
            <div class="ac-turn-head">
              <strong>You (Owner)</strong>
              <span class="mono dim">${esc(t.time)}</span>
            </div>
            ${t.context && t.context.length ? `<div class="ac-msg-ctx">${t.context.map(c => `<span class="ac-ctx-chip static">${esc(c)}</span>`).join('')}</div>` : ''}
            <div class="ac-turn-body">${esc(t.text)}</div>
          </div>`;
      }
      const apr = t.approval;
      const handoffHtml = t.handoff ? `<div class="cw-handoff-divider"><span>⇄ Übergabe · ${esc(t.handoff)}</span></div>` : '';
      return `
        ${handoffHtml}
        <div class="ac-turn ac-agent">
          <div class="ac-turn-head">
            <span style="display:inline-flex;align-items:center;gap:5px;flex-wrap:wrap">
              <strong style="color:var(--fg-strong)">${esc(t.actor || session.persona)}</strong>
              ${t.actorRole ? `<span class="badge neutral" style="height:17px;font-size:10px">${esc(t.actorRole)}</span>` : ''}
              ${t.secondOpinion ? `<span class="badge accent" style="height:17px;font-size:10px">⚖ Zweitmeinung (09.12.)</span>` : ''}
              <span class="badge neutral" style="height:17px;font-size:10px">${esc(t.model || session.model)}</span>
            </span>
            <span class="mono dim">${esc(t.time)}</span>
          </div>

          ${t.routeReason ? `<div style="font-size:10.5px;color:var(--fg-muted);margin-bottom:4px">Routing: ${esc(t.routeReason)}</div>` : ''}

          ${t.memory ? `
            <details class="cw-memory-box">
              <summary>🧠 Gedächtnis · ${t.memory.read ? t.memory.read.length : 0} gelesen · Rückschrieb ✓</summary>
              <div class="cw-memory-grid">
                <div><span style="font-weight:600;color:var(--fg-muted)">← Gelesen:</span> ${(t.memory.read || []).map(r => `<code class="td-code">${esc(r)}</code>`).join(' ')}</div>
                <div><span style="font-weight:600;color:var(--accent)">→ Zurückgeschrieben:</span> ${esc(t.memory.written || '')}</div>
              </div>
            </details>
          ` : ''}

          ${t.thought ? `
            <details class="ac-thought">
              <summary>Thought for ${esc(t.thoughtSec || '2.1s')}</summary>
              <div class="ac-thought-body">${esc(t.thought)}</div>
            </details>
          ` : ''}

          ${t.tools && t.tools.length ? `
            <div class="ac-tools-stack">
              ${t.tools.map(tl => `
                <details class="ac-tool">
                  <summary>
                    <span class="dot ${tl.status === 'ok' ? 'ok' : 'warn'}"></span>
                    <span class="mono" style="font-weight:600;color:var(--fg-strong)">${esc(tl.name)}</span>
                    <span class="mono dim" style="margin-left:auto;font-size:10.5px">${esc(tl.ms || '80ms')}</span>
                  </summary>
                  <pre class="ac-tool-out">${esc(tl.out)}</pre>
                </details>
              `).join('')}
            </div>
          ` : ''}

          ${t.diff && t.diff.length ? `
            <div class="diff-box" style="margin:6px 0;font-size:${compact ? '11px' : '11.5px'}">
              ${t.diff.map(line => `<div class="${line.startsWith('+') ? 'diff-add' : line.startsWith('−') || line.startsWith('-') ? 'diff-del' : 'diff-mod'}">${esc(line)}</div>`).join('')}
            </div>
          ` : ''}

          <div class="ac-turn-body">${esc(t.text).replace(/`([^`]+)`/g, '<code class="td-code">$1</code>').replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>').replace(/\*([^*]+)\*/g, '<em>$1</em>')}</div>

          ${apr ? `
            <div class="ac-approval ${apr.done ? 'done' : ''}">
              <div style="min-width:0">
                <div style="font-weight:650;font-size:12px;color:var(--fg-strong)">${esc(apr.title)}</div>
                <div class="dim" style="font-size:11px">${esc(apr.meta)}</div>
              </div>
              ${apr.done
                ? `<span class="badge ok">${esc(apr.doneLabel)}</span>`
                : `<button type="button" class="pill-btn primary" data-ac-approve="${esc(session.id)}:${idx}" style="height:26px;font-size:11.5px;flex-shrink:0">${esc(apr.btnLabel)}</button>`}
            </div>
          ` : ''}

          <div class="ac-turn-foot mono dim">
            <span>${esc(t.tokDelta || '+12.4k tok')}</span>
            <span>·</span>
            <span>${esc(t.costDelta || '$0.08')}</span>
          </div>
        </div>`;
    }).join('');
  }

  function renderComposer(session, prefix) {
    const usedTok = totalTokens(session);
    const ctxPct = Math.min(99, Math.round((usedTok / (session.contextMax || 200000)) * 100));
    const slashCmds = [
      ['/task ', '/task', 'Create Task card'],
      ['/server ', '/server', 'Inspect Host / k3s'],
      ['/drift ', '/drift', 'Check Version Drift'],
      ['/wiki ', '/wiki', 'Draft Wiki / Doc'],
      ['/plan ', '/plan', 'Plan Steps'],
    ];

    return `
      <form class="ac-composer" data-ac-form="${esc(session.id)}" data-ac-prefix="${prefix}">
        <div class="ac-ctx-bar">
          <span class="ja-filter-lbl">Context</span>
          ${(session.attachedContext || []).map(ctx => `
            <span class="ac-ctx-chip">${esc(ctx)} <button type="button" data-ac-rm-ctx="${esc(session.id)}:${esc(ctx)}" title="Remove context">×</button></span>
          `).join('')}
          <button type="button" class="ac-ctx-add" data-ac-attach-current="${esc(session.id)}">+ Attach view</button>
        </div>

        <div class="cw-mention-bar" style="margin-bottom:4px">
          <span class="ja-filter-lbl">@-Mitglied</span>
          ${TEAM_MEMBERS.filter(m => m.handle !== '@general').map(m => `
            <button type="button" class="cw-mention-pill" data-ac-mention="${esc(m.handle)}" data-ac-target="${prefix}" title="${esc(m.actor)} · ${esc(m.role)}">${esc(m.handle)}</button>
          `).join('')}
          <button type="button" class="cw-mention-pill" data-ac-second-op="${esc(session.id)}" style="margin-left:auto" title="Zweitmeinung von einem anderen Teammitglied anfordern (09.12.)">⚖ Zweitmeinung</button>
          <button type="button" class="cw-mention-pill" data-ac-rights-toggle="${prefix}" title="Mitglieds-Rechte im Chat vergeben oder entziehen">🔐 Rechte</button>
        </div>

        ${cState.rightsPanelOpen ? `
          <div style="border:1px solid var(--border);border-radius:8px;padding:7px 9px;background:var(--surface);margin-bottom:6px;font-size:11px">
            <div style="display:flex;align-items:center;justify-content:space-between;margin-bottom:5px">
              <strong style="color:var(--fg-strong)">Rechte im Chat (steuert AGT-5008 Aktionsvorschläge)</strong>
              <span class="dim">Klick vergibt / entzieht</span>
            </div>
            <div style="display:grid;gap:4px">
              ${Object.entries(cState.memberRights).map(([h, r]) => `
                <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;flex-wrap:wrap">
                  <span class="mono" style="font-weight:600;color:var(--fg-strong)">${esc(h)}</span>
                  <div style="display:flex;gap:4px;flex-wrap:wrap">
                    ${[
                      ['proposeTask', 'Task vorschlagen'],
                      ['editDocs', 'Docs ändern'],
                      ['triggerRun', 'Run starten'],
                      ['approveCli', 'CLI freigeben'],
                    ].map(([rk, rl]) => `
                      <button type="button" class="pill-btn ${r[rk] ? 'active' : ''}" data-ac-right-set="${esc(h)}:${rk}" style="height:20px;font-size:10px;padding:0 6px">${r[rk] ? '✓ ' : '✗ '}${rl}</button>
                    `).join('')}
                  </div>
                </div>
              `).join('')}
            </div>
          </div>
        ` : ''}

        <div class="ac-slash-bar">
          ${slashCmds.map(([ins, lbl, title]) => `
            <button type="button" class="ac-slash-pill" data-ac-slash="${esc(ins)}" data-ac-target="${prefix}" title="${esc(title)}">${lbl}</button>
          `).join('')}
        </div>

        <div class="ac-input-row">
          <textarea class="ac-textarea" id="${prefix}Input" rows="2" placeholder="Ask anything, /task to create card, /server to inspect fleet…"></textarea>
          <button type="submit" class="pill-btn primary ac-send-btn">Send</button>
        </div>

        <div class="ac-ctrl-bar">
          <div style="display:inline-flex;align-items:center;gap:5px;flex-wrap:wrap">
            <select class="ja-select" data-ac-model="${esc(session.id)}" aria-label="Chat model" style="height:23px;font-size:11px">
              ${['gpt-6.2-sol', 'claude-4.5-sonnet', 'opus-4.6', 'gpt-6.2-mini'].map(m => `<option value="${m}" ${session.model === m ? 'selected' : ''}>${m}</option>`).join('')}
            </select>
            <div class="seg" style="height:23px">
              <button type="button" class="${session.mode === 'Planning' ? 'active' : ''}" data-ac-mode="${esc(session.id)}:Planning" style="font-size:10.5px;padding:0 7px">Planning</button>
              <button type="button" class="${session.mode === 'Fast' ? 'active' : ''}" data-ac-mode="${esc(session.id)}:Fast" style="font-size:10.5px;padding:0 7px">Fast</button>
            </div>
            <button type="button" class="pill-btn" data-ac-effort="${esc(session.id)}" style="height:23px;font-size:10.5px;padding:0 7px" title="Toggle reasoning effort">Effort: ${esc(session.effort)}</button>
          </div>
          <div class="ac-ctx-meter" title="${fmtTok(usedTok)} / ${fmtTok(session.contextMax)} context window">
            <span class="mono">${ctxPct}% ctx</span>
            <div class="bar-track" style="width:46px;height:4px"><div class="bar-fill ${ctxPct > 80 ? 'warn' : ''}" style="width:${ctxPct}%"></div></div>
          </div>
        </div>
      </form>
    `;
  }

  // ==================== 1. GLOBAL ANTIGRAVITY DOCK RENDERER ====================
  function renderDock(D, state) {
    const dock = document.getElementById('agentChatDock');
    const navCount = document.getElementById('navChatCount');
    if (navCount) navCount.textContent = String(cState.sessions.length);
    const topBtn = document.getElementById('topChatToggleBtn');
    if (topBtn) topBtn.classList.toggle('active-chat', cState.dockOpen && state.route !== 'chat');

    if (!dock) return;
    if (!cState.dockOpen || state.route === 'chat') {
      dock.hidden = true;
      return;
    }
    dock.hidden = false;

    const s = getActiveSession();
    const used = totalTokens(s);
    const ctxPct = Math.min(99, Math.round((used / s.contextMax) * 100));

    dock.innerHTML = `
      <header class="ac-dock-head">
        <div style="display:flex;align-items:center;gap:6px;min-width:0;flex:1">
          <span class="dot ${statusDotClass(s.status)}"></span>
          <select class="ja-select" id="acDockSessionSel" aria-label="Switch active agent session" style="flex:1;min-width:0;height:26px;font-size:11.5px;font-weight:600">
            ${cState.sessions.map(x => `<option value="${esc(x.id)}" ${x.id === s.id ? 'selected' : ''}>[${esc(x.area)}] ${esc(x.title.slice(0, 40))}</option>`).join('')}
          </select>
        </div>
        <div style="display:inline-flex;align-items:center;gap:4px;flex-shrink:0">
          <button type="button" class="pill-btn" data-ac-new-from-view="1" style="height:25px;font-size:11px;padding:0 7px" title="Start new session for current view">+ New</button>
          <a href="#chat" class="pill-btn" style="height:25px;font-size:11px;padding:0 7px;text-decoration:none" title="Open Central Chat Hub">Hub ↗</a>
          <button type="button" class="icon-btn" id="acDockCloseBtn" aria-label="Close Agent Chat Dock">×</button>
        </div>
      </header>

      <div class="ac-dock-telemetry mono">
        <span class="badge ${areaBadgeClass(s.area)}" style="height:17px;font-size:10px">${esc(s.area)}</span>
        <span>${fmtTok(used)} tok</span>
        <span>$${s.costUsd.toFixed(2)}</span>
        <span>${ctxPct}% ctx</span>
        <span class="dim" style="margin-left:auto">${countToolCalls(s)} tools · ${esc(s.lastActive)}</span>
      </div>

      <div class="ac-dock-scroll" id="acDockScroll">
        ${renderTurnsHtml(s, true)}
      </div>

      ${renderComposer(s, 'acDock')}
    `;

    bindDockEvents(dock, D, state);
    window.STUDIO_HOVER_CARDS?.enrich(dock);
  }

  // ==================== 2. CENTRAL ALL-SESSIONS CHAT HUB (#chat) ====================
  function renderHub(D, state) {
    const q = cState.search.trim().toLowerCase();
    let list = cState.sessions.filter(s => {
      if (cState.areaFilter === 'Archived') return s.status === 'archived';
      if (cState.areaFilter !== 'all' && s.area !== cState.areaFilter) return false;
      if (cState.areaFilter === 'all' && s.status === 'archived') return true;
      return true;
    }).filter(s => !q || `${s.id} ${s.title} ${s.area} ${s.persona} ${s.model}`.toLowerCase().includes(q));

    list = [...list].sort((a, b) => {
      if (cState.sortBy === 'tokens') return totalTokens(b) - totalTokens(a);
      if (cState.sortBy === 'cost') return b.costUsd - a.costUsd;
      return (b.sortOrder || 0) - (a.sortOrder || 0);
    });

    const active = cState.sessions.find(s => s.id === cState.activeSessionId) || list[0] || cState.sessions[0];
    const used = totalTokens(active);
    const ctxPct = Math.min(99, Math.round((used / active.contextMax) * 100));
    const totalAllTok = cState.sessions.reduce((acc, s) => acc + totalTokens(s), 0);
    const totalAllCost = cState.sessions.reduce((acc, s) => acc + s.costUsd, 0);
    const totalAllTools = cState.sessions.reduce((acc, s) => acc + countToolCalls(s), 0);

    const areas = ['all', 'Tasks', 'Server/Ops', 'Docs/Wiki', 'Change Monitor', 'Goals/Org', 'Archived'];

    return `
      <header class="wk-topbar" style="margin-bottom:10px">
        <div style="display:flex;align-items:center;gap:10px;flex-wrap:wrap">
          <h1 class="page-title" style="font-size:19px;margin:0">Agent Chat · Central Sessions Hub</h1>
          <span class="badge info">${cState.sessions.length} sessions across Studio</span>
          <span class="mono dim" style="font-size:11.5px">${fmtTok(totalAllTok)} tokens · <strong>$${totalAllCost.toFixed(2)}</strong> · ${totalAllTools} tool calls</span>
        </div>
        <div class="wk-topbar-actions">
          <button type="button" class="pill-btn primary" data-ac-new-modal="1" style="height:27px;font-size:11.5px">+ New Agent Session</button>
        </div>
      </header>

      <div class="ac-hub">
        <!-- Left Rail: Search, Area Filters, Sort & Full Session Ledger -->
        <aside class="ac-hub-list" aria-label="All Studio chat sessions">
          <div style="padding:9px;border-bottom:1px solid var(--border);display:flex;flex-direction:column;gap:7px">
            <input type="search" id="acHubSearch" class="doc-search-input" style="padding-left:10px" value="${esc(cState.search)}" placeholder="Search sessions, hosts, cards…">
            <div style="display:flex;flex-wrap:wrap;gap:4px">
              ${areas.map(ar => `
                <button type="button" class="doc-type-pill ${cState.areaFilter === ar ? 'active' : ''}" data-ac-area="${esc(ar)}" style="height:22px;font-size:10.5px;padding:0 7px">${ar === 'all' ? 'All' : ar}</button>
              `).join('')}
            </div>
            <div style="display:flex;align-items:center;justify-content:space-between;font-size:11px">
              <span class="dim">${list.length} session(s)</span>
              <div class="seg" style="height:22px">
                ${[['recent', 'Recent'], ['tokens', 'Tokens'], ['cost', 'Cost $']].map(([k, lbl]) => `
                  <button type="button" class="${cState.sortBy === k ? 'active' : ''}" data-ac-sort="${k}" style="font-size:10px;padding:0 6px">${lbl}</button>
                `).join('')}
              </div>
            </div>
          </div>

          <div class="ac-hub-scroll">
            ${list.map(s => {
              const sTok = totalTokens(s);
              const sCtx = Math.min(99, Math.round((sTok / s.contextMax) * 100));
              const isSel = s.id === active.id;
              return `
                <button type="button" class="ac-ses-item ${isSel ? 'selected' : ''}" data-ac-sel-ses="${esc(s.id)}">
                  <div style="display:flex;align-items:center;gap:5px;width:100%">
                    <span class="dot ${statusDotClass(s.status)}"></span>
                    <span class="badge ${areaBadgeClass(s.area)}" style="height:16px;font-size:9.5px;padding:0 5px">${esc(s.area)}</span>
                    <span class="mono dim" style="font-size:10px;margin-left:auto">${esc(s.lastActive)}</span>
                  </div>
                  <div style="font-weight:650;font-size:12.3px;color:var(--fg-strong);line-height:1.3;text-align:left">${esc(s.title)}</div>
                  <div class="mono dim" style="display:flex;align-items:center;gap:6px;font-size:10.5px;width:100%">
                    <span>${esc(s.model)}</span>
                    <span style="margin-left:auto">${fmtTok(sTok)} · <strong>$${s.costUsd.toFixed(2)}</strong> · ${sCtx}%</span>
                  </div>
                </button>`;
            }).join('')}
          </div>
        </aside>

        <!-- Center Pane: Active Antigravity / Claude-Code Thread + Composer -->
        <section class="ac-hub-main" aria-label="Active agent conversation">
          <header class="ac-hub-main-head">
            <div style="min-width:0">
              <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;margin-bottom:2px">
                <span class="mono" style="font-weight:700;font-size:11.5px;color:var(--accent-strong)">${esc(active.id)}</span>
                <span class="badge ${areaBadgeClass(active.area)}">${esc(active.area)}</span>
                <span class="badge neutral">${esc(statusLabel(active.status))}</span>
                <span class="dim" style="font-size:11.5px">${esc(active.persona)} · Started ${esc(active.createdAge)}</span>
              </div>
              <h2 style="margin:0;font-size:15.5px;font-weight:700;color:var(--fg-strong)">${esc(active.title)}</h2>
            </div>
            <div style="display:flex;gap:6px;flex-shrink:0">
              <a href="${esc(active.originRoute)}" class="pill-btn" style="height:26px;font-size:11.5px;text-decoration:none">Open ${esc(active.originLabel)} →</a>
            </div>
          </header>

          <div class="ac-hub-thread" id="acHubScroll">
            ${renderTurnsHtml(active, false)}
          </div>

          ${renderComposer(active, 'acHub')}
        </section>

        <!-- Right Rail: Session Token Usage, Context Window & Provenance Inspector -->
        <aside class="ac-hub-inspector" aria-label="Session token and telemetry inspector">
          <div>
            <h3 class="drawer-section-title">Token Usage &amp; Cost</h3>
            <div style="display:flex;justify-content:space-between;align-items:baseline;margin-bottom:6px">
              <span class="mono" style="font-size:18px;font-weight:750;color:var(--fg-strong)">${fmtTok(used)} tok</span>
              <span class="mono" style="font-size:14px;font-weight:700;color:var(--accent-strong)">$${active.costUsd.toFixed(2)}</span>
            </div>
            <div class="ac-tok-bar">
              <span style="width:${Math.round((active.tokensIn / used) * 100)}%;background:#3b63d6" title="Input ${fmtTok(active.tokensIn)}"></span>
              <span style="width:${Math.round((active.tokensThink / used) * 100)}%;background:#b05c0d" title="Thinking ${fmtTok(active.tokensThink)}"></span>
              <span style="width:${Math.round((active.tokensOut / used) * 100)}%;background:#1d7a46" title="Output ${fmtTok(active.tokensOut)}"></span>
            </div>
            <dl class="meta-grid" style="margin-top:8px;font-size:11.5px">
              <dt>Input (Cached)</dt><dd class="mono">${fmtTok(active.tokensIn)} (${Math.round((active.tokensCached / Math.max(1, active.tokensIn)) * 100)}% hit)</dd>
              <dt>Thinking</dt><dd class="mono">${fmtTok(active.tokensThink)}</dd>
              <dt>Output</dt><dd class="mono">${fmtTok(active.tokensOut)}</dd>
              <dt>Tool calls</dt><dd class="mono">${countToolCalls(active)} executed</dd>
            </dl>
          </div>

          <div>
            <h3 class="drawer-section-title">Context Window (${ctxPct}%)</h3>
            <div class="bar-track" style="height:7px;margin-bottom:5px"><div class="bar-fill ${ctxPct > 80 ? 'warn' : ''}" style="width:${ctxPct}%"></div></div>
            <div class="mono dim" style="font-size:11px">${fmtTok(used)} / ${fmtTok(active.contextMax)} · Model: ${esc(active.model)}</div>
          </div>

          <div>
            <h3 class="drawer-section-title">Session Age &amp; Origin</h3>
            <dl class="meta-grid" style="font-size:11.5px">
              <dt>Origin area</dt><dd><a href="${esc(active.originRoute)}" class="doc-detail-link">${esc(active.originLabel)}</a></dd>
              <dt>Created</dt><dd class="mono">${esc(active.createdAge)}</dd>
              <dt>Last active</dt><dd class="mono">${esc(active.lastActive)}</dd>
              <dt>Mode / Effort</dt><dd class="mono">${esc(active.mode)} · ${esc(active.effort)}</dd>
            </dl>
          </div>

          <div>
            <h3 class="drawer-section-title">Pinned Artifact Versions</h3>
            <div style="display:flex;flex-wrap:wrap;gap:5px">
              ${(active.pins || []).map(p => `<span class="ver-chip current" style="font-size:10.5px">${esc(p)}</span>`).join('')}
            </div>
          </div>

          <div style="display:flex;flex-direction:column;gap:6px;margin-top:auto">
            <button type="button" class="pill-btn" data-ac-fork="${esc(active.id)}" style="height:26px;font-size:11.5px;justify-content:center">Fork session</button>
            <button type="button" class="pill-btn" data-ac-archive="${esc(active.id)}" style="height:26px;font-size:11.5px;justify-content:center">${active.status === 'archived' ? 'Restore to active' : 'Archive session'}</button>
          </div>
        </aside>
      </div>
    `;
  }

  // ==================== INTERACTIVE AGENT TURN GENERATOR ====================
  function buildAgentTurn(session, text, D, state) {
    const low = text.toLowerCase().trim();
    const now = 'Just now';
    const prevAgent = [...(session.turns || [])].reverse().find(t => t.role === 'agent');
    const route = resolveRouting(session, text);
    const speaker = low.startsWith('/server') ? memberByHandle('@quality')
      : low.startsWith('/task') ? (route.member.handle === '@general' ? TEAM_MEMBERS[0] : route.member)
      : route.member;
    const handoff = prevAgent && prevAgent.actor && prevAgent.actor !== speaker.actor
      ? `${prevAgent.actor} → ${speaker.actor}${route.reason.startsWith('Direkte') ? ` (via ${speaker.handle})` : ' (Kontext-Routing)'}`
      : null;
    const rights = cState.memberRights[speaker.handle] || { proposeTask: false, editDocs: false };

    if (low.includes('zweitmeinung')) {
      const reviewer = prevAgent && prevAgent.actor === 'Security & Provider Counsel'
        ? memberByHandle('@cost')
        : memberByHandle('@security');
      return {
        role: 'agent',
        actor: reviewer.actor,
        actorRole: reviewer.role,
        secondOpinion: true,
        handoff: prevAgent ? `${prevAgent.actor} → ${reviewer.actor} (Zweitmeinung 09.12.)` : null,
        routeReason: 'Zweitmeinung-Regel (Entscheidung 09.12.)',
        model: reviewer.defaultCli,
        time: now,
        thoughtSec: '2.3s',
        memory: {
          read: [`role/${reviewer.handle.slice(1)}.md@v2`, 'docs/team-member-chat/03-warm-sessions.md', 'decisions/2026-12-09.md'],
          written: `Zweitmeinung dokumentiert für ${session.originLabel} ohne Primär-Owner zu überschreiben.`,
        },
        text: `**Zweitmeinung (${reviewer.actor}):** Ich bestätige die Trennung zwischen *Eigener Installation* und *Studio als Produkt*. Kritischer Punkt: Warme \`Codex\`-Sitzungen müssen beim Projektwechsel sauber gedrained werden, damit kein Token-Leak entsteht.`,
        tokDelta: '+15.1k tok (70% cached)',
        costDelta: '$0.10',
      };
    }

    if (low.startsWith('/task')) {
      const titleText = text.replace(/^\/task\s*/i, '').trim() || 'Follow-up engineering task from Agent Chat';
      const newKey = `AGT-${cState.nextTaskSeq++}`;
      const canPropose = !!rights.proposeTask;
      return {
        role: 'agent',
        actor: speaker.actor,
        actorRole: speaker.role,
        handoff,
        routeReason: route.reason,
        model: session.model,
        time: now,
        thoughtSec: '2.1s',
        memory: {
          read: [`role/${speaker.handle.slice(1)}.md@v4`, 'prompt-brief-check@v7', 'policies/agt-5008-rights.md'],
          written: canPropose ? `Aktionsvorschlag ${newKey} erzeugt.` : `Recht "Task vorschlagen" fehlte für ${speaker.handle}.`,
        },
        tools: [
          { name: 'agt5008.rights.check("proposeTask")', ms: '18ms', status: canPropose ? 'ok' : 'warn', out: `member=${speaker.handle} · proposeTask=${canPropose}` },
        ],
        text: canPropose
          ? `Entwurf **${newKey}** (\`${titleText}\`) über **AGT-5008 Aktionsvorschlag** vorbereitet. Klicke unten, um die Karte anzulegen.`
          : `**Recht fehlt (\`${speaker.handle}\`):** Ich darf aktuell keine Task-Karten über AGT-5008 vorschlagen (\`proposeTask=false\`). Klicke oben auf **🔐 Rechte**, um mir das Recht im Chat zu vergeben!`,
        approval: canPropose ? {
          id: 'apr-' + Date.now(),
          actionType: 'create-task',
          taskSpec: {
            key: newKey,
            project: 'AGT',
            title: titleText,
            model: session.model,
            level: session.effort || 'medium',
            summary: `Created interactively from Agent Chat (${session.originLabel}).`,
          },
          title: `Create Task Card ${newKey} on Taskboard`,
          meta: `Project AGT · ${session.model} (${session.effort}) · Ready lane`,
          btnLabel: `✓ Create Task ${newKey}`,
          doneLabel: `Created ${newKey} on Taskboard ✓`,
          done: false,
        } : null,
        tokDelta: '+18.6k tok (64% cached)',
        costDelta: '$0.12',
      };
    }

    if (low.startsWith('/server') || low.includes('cpu') || low.includes('k3s') || low.includes('kori') || low.includes('alert') || low.includes('memory')) {
      return {
        role: 'agent',
        actor: 'Ops & Release Lead',
        model: session.model,
        time: now,
        thoughtSec: '2.7s',
        thought: 'Queried 5-host fleet telemetry (runner-01, runner-02, kori-gate, k3s-node-01, review-executor-01) and k3s KubernetesJobExecutor pod table.',
        tools: [
          { name: 'ops.fleet.snapshot()', ms: '74ms', status: 'ok', out: '5/5 hosts online · total CPU 46% (38.7/52c) · total RAM 70.0/160GiB · kori-gate peak 94%' },
          { name: 'k3s.pods.list("studio-jobs")', ms: '96ms', status: 'ok', out: '2 Running (agt-job-4141, agt-job-4778-lint) · mode=canary · 0 residue' },
        ],
        text: `Fleet status across **5 hosts**: \`runner-01\` (38%), \`runner-02\` (54% LIVE), \`k3s-node-01\` (26% Canary), \`review-executor-01\` (7% Idle), and \`kori-gate\` (**56% now**, **94% peak** during AGT-4966). All k3s Canary pods in \`studio-jobs\` have clean fence leases.`,
        tokDelta: '+14.2k tok (72% cached)',
        costDelta: '$0.09',
      };
    }

    if (low.startsWith('/drift') || low.includes('stale') || low.includes('version')) {
      return {
        role: 'agent',
        actor: 'Org & Change Steward',
        model: session.model,
        time: now,
        thoughtSec: '1.8s',
        thought: 'Checked all open cards, documents, and team reader versions against latest immutable revisions.',
        tools: [
          { name: 'steward.drift.audit()', ms: '64ms', status: 'ok', out: 'stale_cards: [AGT-3383, AGT-4779, AGT-4966] · stale_doc_readers: 4 across AGT-W3473/W3466/W3480' },
        ],
        text: `Active version drift detected on **3 open cards** (\`AGT-3383\`, \`AGT-4779\`, \`AGT-4966\`) and **4 team reader entries** behind latest \`v4\`/\`v3\`. You can sync directly from **Change Monitor** or the Document Sidesheet.`,
        tokDelta: '+12.8k tok (75% cached)',
        costDelta: '$0.07',
      };
    }

    if (low.startsWith('/wiki')) {
      const topic = text.replace(/^\/wiki\s*/i, '').trim() || 'Operational Change Note';
      return {
        role: 'agent',
        actor: 'Chief of staff',
        model: session.model,
        time: now,
        thoughtSec: '2.0s',
        thought: 'Prepared a versioned Markdown section linking [[AGT-W3473]] and [[WIKI-OPS-RUNBOOK]].',
        tools: [
          { name: 'wiki.draft.section', ms: '52ms', status: 'ok', out: `Prepared Markdown patch for "${topic}" with [[Wiki-Links]]` },
        ],
        diff: [
          `+ ## ${topic}`,
          '+ Linked to [[AGT-W3473]] and monitored via Org & Change Steward (v1).',
        ],
        text: `Prepared a Markdown update for **${topic}** with immutable \`[[Wiki-Link]]\` references. Open **Wiki (` + '`#wiki`' + `)** to review or publish as \`vN+1\`.`,
        tokDelta: '+11.5k tok (69% cached)',
        costDelta: '$0.06',
      };
    }

    // General contextual agent response routed via Team-Member rules
    return {
      role: 'agent',
      actor: speaker.actor,
      actorRole: speaker.role,
      handoff,
      routeReason: route.reason,
      model: session.model,
      time: now,
      thoughtSec: '1.9s',
      memory: {
        read: [`role/${speaker.handle.slice(1) || 'general'}.md@v2`, ...(session.pins || []).slice(0, 2)],
        written: `Turn-Kontext in ${speaker.actor} Gedächtnis aktualisiert.`,
      },
      tools: [
        { name: `studio.context.read("${session.originLabel}")`, ms: '48ms', status: 'ok', out: `Loaded ${session.pins.length} pinned artifacts · route=${state.route} · speaker=${speaker.handle}` },
      ],
      text: `Beantwortet durch **${speaker.actor}** (${route.reason}). Probiere \`@security\`, \`@cost\`, \`@design\`, \`/task\` (prüft AGT-5008 Rechte) oder **⚖ Zweitmeinung**.`,
      tokDelta: '+10.4k tok (71% cached)',
      costDelta: '$0.06',
    };
  }

  function sendMessage(sessionId, rawText, D, state, render) {
    const text = String(rawText || '').trim();
    if (!text) return;
    const s = cState.sessions.find(x => x.id === sessionId);
    if (!s) return;

    s.turns.push({
      role: 'user',
      time: 'Just now',
      context: [...(s.attachedContext || [])],
      text,
    });
    const reply = buildAgentTurn(s, text, D, state);
    s.turns.push(reply);
    s.tokensIn += 14000;
    s.tokensCached += 9600;
    s.tokensThink += 3200;
    s.tokensOut += 2200;
    s.costUsd = Math.round((s.costUsd + 0.11) * 100) / 100;
    s.lastActive = 'Just now';
    s.status = reply.approval ? 'approval' : 'live';
    s.sortOrder = Date.now();
    render();
    setTimeout(() => {
      document.getElementById('acDockScroll')?.scrollTo({ top: 99999 });
      document.getElementById('acHubScroll')?.scrollTo({ top: 99999 });
    }, 20);
  }

  function executeApproval(sessionId, turnIdx, D, state, render) {
    const s = cState.sessions.find(x => x.id === sessionId);
    const t = s && s.turns[turnIdx];
    if (!t || !t.approval || t.approval.done) return;
    t.approval.done = true;

    if (t.approval.actionType === 'create-task' && t.approval.taskSpec) {
      const sp = t.approval.taskSpec;
      if (!D.tasks.some(x => x.key === sp.key)) {
        D.tasks.unshift({
          key: sp.key,
          project: sp.project || 'AGT',
          column: 'backlog',
          lane: 'ready',
          laneLabel: 'Ready',
          title: sp.title,
          cli: sp.model.includes('claude') || sp.model.includes('opus') ? 'claude' : 'codex',
          model: sp.model,
          level: sp.level || 'medium',
          attempt: 1,
          owner: 'Studio engineering lead',
          step: 'Brief check ✓',
          depText: 'Ready',
          depCount: 0,
          summary: sp.summary,
          evidence: 'Created via Agent Chat · prompt-brief-check @ v7 green',
        });
        D.taskTelemetry[sp.key] = {
          ownerInitials: 'EL', ownerFull: 'Studio engineering lead',
          dossier: null, decisionLink: null,
          tests: 'unreported', grade: null, commits: 0, rev: null,
          depsTotal: 0, depsOpen: 0, depsList: [],
          tokens: '19k', updated: 'Just now', canPickNext: true,
          pipeDots: ['done', 'done', 'pending', 'pending', 'pending'], pipeLabel: 'Created via Chat ✓',
          delivery: null, reviewVerdict: null,
        };
        D.taskVersionPins[sp.key] = ['Studio eng lead @ v4', 'prompt-brief-check @ v7', 'G4 @ v2'];
      }
    }
    s.status = 'settled';
    s.lastActive = 'Just now';
    render();
  }

  // ==================== CONTEXTUAL SESSION LAUNCHER (FROM ANY PAGE!) ====================
  function openForContext(launchKey, D, state, render) {
    cState.dockOpen = true;
    if (launchKey && launchKey.startsWith('concept:AGT-5017')) {
      cState.activeSessionId = 'SES-108';
    } else if (launchKey && launchKey.startsWith('progress:')) {
      const mId = launchKey.split(':')[1] || 'digest';
      let existing = cState.sessions.find(s => s.originRoute === '#progress' && s.milestoneRef === mId);
      if (!existing) {
        const sid = 'SES-' + (200 + cState.sessions.length);
        existing = {
          id: sid,
          area: 'Goals/Org',
          originRoute: '#progress',
          originLabel: 'Progress & Story',
          milestoneRef: mId,
          title: mId === 'digest'
            ? 'Evolution Briefing (7 Tage): +8,420 LOC · 11 UI-Screens · 86% Autonom'
            : `Meilenstein ${mId} · UI-Diff, Code-Delta & Team-Chef Pitch`,
          persona: 'Evolution Chronicler',
          model: 'claude-4.5-sonnet',
          effort: 'medium',
          mode: 'Planning',
          status: 'live',
          createdAge: 'Just now',
          lastActive: 'Just now',
          sortOrder: Date.now(),
          tokensIn: 9200, tokensCached: 6400, tokensThink: 1800, tokensOut: 1400,
          contextMax: 200000, costUsd: 0.08,
          pins: ['Evolution Chronicler @ v1', 'Chief of staff @ v3', 'Baseline vs Inc 2'],
          attachedContext: ['@Progress', '@chronicler', ...(mId !== 'digest' ? [`@${mId}`] : [])],
          turns: [{
            role: 'agent',
            actor: 'Evolution Chronicler',
            actorRole: 'Story, UI & Code Diff Lead',
            routeReason: 'Kontext-Rolle · Progress & Story (@chronicler)',
            model: 'claude-4.5-sonnet',
            time: 'Just now',
            memory: {
              read: ['role/chronicler.md@v1', 'screenshots/baseline-vs-inc2.json', 'decisions/autonomous-concept-log.md'],
              written: `Briefing-Kontext für ${mId === 'digest' ? '7-Tage-Evolution' : mId} geladen.`,
            },
            text: `Hier ist die verdichtete Story (**${mId === 'digest' ? '4 Meilensteine in 7 Tagen' : mId}**): Insgesamt **+8,420 / −1,940 LOC** über **42 Dateien**, **11 UI-Screens** weiterentwickelt und **3 Konzept-Entscheide** durch \`Chief of staff @ v3\` autonom ohne Operator-Blocker vorangetrieben. Frag mich nach Details zum UI-Diff, Code-Risiken oder einem Veto!`,
            tokDelta: '+7.8k tok',
            costDelta: '$0.06',
          }],
        };
        cState.sessions.unshift(existing);
      }
      cState.activeSessionId = existing.id;
    } else if (launchKey === 'alert:al-gate' || launchKey === 'ops:fleet') {
      cState.activeSessionId = 'SES-107';
    } else if (launchKey === 'ops:k3s') {
      cState.activeSessionId = 'SES-102';
    } else if (launchKey === 'docs:current') {
      cState.activeSessionId = 'SES-105';
    } else if (launchKey && launchKey.startsWith('alert:')) {
      const alId = launchKey.slice(6);
      const id = 'SES-' + (200 + cState.sessions.length);
      cState.sessions.unshift({
        id,
        area: 'Server/Ops',
        originRoute: '#operations',
        originLabel: `Operations · Alert ${alId}`,
        title: `Investigate alert ${alId} across 5-host fleet`,
        persona: 'Ops & Release Lead',
        model: 'gpt-6.2-sol',
        effort: 'high',
        mode: 'Planning',
        status: 'live',
        createdAge: 'Just now',
        lastActive: 'Just now',
        sortOrder: Date.now(),
        tokensIn: 14000, tokensCached: 9000, tokensThink: 4000, tokensOut: 2000,
        contextMax: 200000, costUsd: 0.14,
        pins: ['runner-01..02', 'kori-gate', 'k3s-node-01'],
        attachedContext: [`@${alId}`, '@Operations'],
        turns: [{
          role: 'agent', actor: 'Ops & Release Lead', model: 'gpt-6.2-sol', time: 'Just now',
          thoughtSec: '1.5s', thought: `Attached alert ${alId} telemetry context.`,
          tools: [{ name: `ops.alert.inspect("${alId}")`, ms: '44ms', status: 'ok', out: `Ready to diagnose ${alId} across 5 cluster hosts.` }],
          text: `Alert **${alId}** attached. Ask me to correlate CPU/RAM spikes, check k3s pods, or create a remediation Task card with \`/task\`.`,
          tokDelta: '+10.2k tok', costDelta: '$0.07',
        }],
      });
      cState.activeSessionId = id;
    } else if (launchKey && (launchKey.startsWith('code:') || launchKey.startsWith('step:') || launchKey.startsWith('arch:'))) {
      const parts = launchKey.split(':');
      const kind = parts[0];
      const subject = parts[1] || state.taskDetailKey || 'Studio';
      const target = parts.slice(2).join(':') || '';
      const shortTarget = target.split('/').pop() || target || subject;
      const id = 'SES-' + (200 + cState.sessions.length);
      const isCode = kind === 'code';
      const isStep = kind === 'step';
      const title = isCode
        ? (target ? `Explain code change in ${shortTarget} (${subject})` : `Explain architecture & diffs of ${subject}`)
        : isStep
        ? `Diagnose pipeline step "${shortTarget}" (${subject})`
        : `Architecture walk-through: ${shortTarget} (${subject})`;
      const ctxChip = target ? `@${shortTarget}` : `@${subject}`;
      cState.sessions.unshift({
        id,
        area: isStep ? 'Server/Ops' : 'Tasks',
        originRoute: state.taskDetailKey ? `#tasks/${state.taskDetailKey}` : '#' + state.route,
        originLabel: isCode ? `Code Diff · ${subject}` : isStep ? `Pipeline · ${subject}` : `Architecture · ${subject}`,
        title,
        persona: isCode || !isStep ? 'Studio engineering lead' : 'Quality lead',
        model: 'gpt-6.2-sol',
        effort: 'high',
        mode: 'Planning',
        status: 'live',
        createdAge: 'Just now',
        lastActive: 'Just now',
        sortOrder: Date.now(),
        tokensIn: 16500, tokensCached: 11200, tokensThink: 4200, tokensOut: 2600,
        contextMax: 200000, costUsd: 0.16,
        pins: ['Studio @ Inc 2', subject],
        attachedContext: [`@${subject}`, ctxChip].filter((v, i, a) => a.indexOf(v) === i),
        turns: [{
          role: 'agent',
          actor: isCode || !isStep ? 'Studio engineering lead' : 'Quality lead',
          model: 'gpt-6.2-sol',
          time: 'Just now',
          thoughtSec: '1.9s',
          thought: `Traced ${kind} context for ${subject} (${target || 'module level'}), checked callers, invariants, and test coverage.`,
          tools: [
            {
              name: isCode ? `git.diff.explain("${subject}", "${shortTarget}")` : isStep ? `pipeline.step.inspect("${subject}", "${shortTarget}")` : `arch.module.trace("${subject}", "${shortTarget}")`,
              ms: '62ms',
              status: 'ok',
              out: isCode ? 'Verified callers, ClearPool teardown invariant, and 0 unintended side effects outside test harness.' : isStep ? 'Checked step costBasis, earlierRuns attempts, and runner logs.' : 'Mapped inbound callers, ownership persona, and ADR constraints.',
            },
          ],
          text: isCode
            ? `**Code-Erklärung (${esc(shortTarget)}):** Die Änderung isoliert den Teardown/Dispatch sauber hinter \`${esc(shortTarget)}\` und sichert alle Aufrufer ohne Nebeneffekte auf produktive Laufzeitpfade ab. Frag mich gerne nach konkreten Zeilen, Callers oder Edge Cases.`
            : isStep
            ? `**Pipeline-Diagnose (${esc(shortTarget)}):** Dieser Schritt zeigt exakte Model-Herkunft (\`modelSource\`), \`costBasis\` und Retry-Historie. Soll ich prüfen, wie sich Wartezeit oder Token-Kosten hier reduzieren lassen?`
            : `**Architektur (${esc(shortTarget)}):** Ich habe Einstiegspunkt, Abhängigkeiten und Owner für \`${esc(shortTarget)}\` in **${esc(subject)}** geladen. Wozu möchtest du ein Sequenzdiagramm oder Detailwissen?`,
          tokDelta: '+11.8k tok (68% cached)',
          costDelta: '$0.09',
        }],
      });
      cState.activeSessionId = id;
    } else if (launchKey === 'tasks:new') {
      cState.activeSessionId = 'SES-106';
    } else {
      // Create or switch to a session scoped to current route
      const routeMap = {
        overview:  { area: 'Goals/Org', originRoute: '#overview', originLabel: 'Overview Briefing', ctx: '@Overview', persona: 'Chief of staff' },
        tasks:     { area: 'Tasks', originRoute: '#tasks', originLabel: 'Taskboard', ctx: '@Taskboard', persona: 'Studio engineering lead' },
        documents: { area: 'Docs/Wiki', originRoute: '#documents', originLabel: 'Documents', ctx: '@Documents', persona: 'Org & Change Steward' },
        wiki:      { area: 'Docs/Wiki', originRoute: '#wiki', originLabel: 'Wiki Workspace', ctx: '@Wiki', persona: 'Chief of staff' },
        operations:{ area: 'Server/Ops', originRoute: '#operations', originLabel: 'Operations Fleet', ctx: '@Fleet-5-Hosts', persona: 'Ops & Release Lead' },
        insights:  { area: 'Goals/Org', originRoute: '#insights', originLabel: 'Task Journeys (N=684)', ctx: '@Journeys-684', persona: 'Org & Change Steward' },
      };
      const cfg = routeMap[state.route] || { area: 'Tasks', originRoute: '#' + state.route, originLabel: state.route, ctx: '@' + state.route, persona: 'Chief of staff' };
      const id = 'SES-' + (200 + cState.sessions.length);
      cState.sessions.unshift({
        id,
        area: cfg.area,
        originRoute: state.taskDetailKey ? `#tasks/${state.taskDetailKey}` : cfg.originRoute,
        originLabel: state.taskDetailKey ? `Task · ${state.taskDetailKey}` : cfg.originLabel,
        title: `Session in ${state.taskDetailKey || cfg.originLabel}`,
        persona: cfg.persona,
        model: 'gpt-6.2-sol',
        effort: 'high',
        mode: 'Planning',
        status: 'live',
        createdAge: 'Just now',
        lastActive: 'Just now',
        sortOrder: Date.now(),
        tokensIn: 6000, tokensCached: 4000, tokensThink: 1500, tokensOut: 1200,
        contextMax: 200000, costUsd: 0.05,
        pins: [state.project && state.project !== 'all' ? `Project ${state.project} @ Inc 2` : 'Studio @ Inc 2'],
        attachedContext: [
          ...(state.project && state.project !== 'all' ? [`@${state.project}`] : []),
          state.taskDetailKey ? `@${state.taskDetailKey}` : cfg.ctx,
        ],
        turns: [{
          role: 'agent', actor: cfg.persona, model: 'gpt-6.2-sol', time: 'Just now',
          text: `Ready in **${state.taskDetailKey || cfg.originLabel}**. Use \`/task\`, \`/server\`, \`/drift\`, \`/wiki\` or ask any question.`,
          tokDelta: '+4.2k tok', costDelta: '$0.03',
        }],
      });
      cState.activeSessionId = id;
    }
    render();
    setTimeout(() => document.getElementById('acDockInput')?.focus(), 30);
  }

  function bindSharedComposerAndTurns(container, prefix, D, state, render) {
    container.querySelectorAll('[data-ac-approve]').forEach(b => b.addEventListener('click', () => {
      const [sid, tidx] = b.dataset.acApprove.split(':');
      executeApproval(sid, parseInt(tidx, 10), D, state, render);
    }));
    container.querySelectorAll('[data-ac-rm-ctx]').forEach(b => b.addEventListener('click', () => {
      const [sid, ctx] = b.dataset.acRmCtx.split(':');
      const s = cState.sessions.find(x => x.id === sid);
      if (s) s.attachedContext = (s.attachedContext || []).filter(c => c !== ctx);
      render();
    }));
    container.querySelectorAll('[data-ac-attach-current]').forEach(b => b.addEventListener('click', () => {
      const s = cState.sessions.find(x => x.id === b.dataset.acAttachCurrent);
      const tag = state.taskDetailKey ? `@${state.taskDetailKey}` : state.docDetailKey ? `@${state.docDetailKey}` : `@${state.route}`;
      if (s && !s.attachedContext.includes(tag)) s.attachedContext.push(tag);
      render();
    }));
    container.querySelectorAll('[data-ac-slash]').forEach(b => b.addEventListener('click', () => {
      const inp = document.getElementById(b.dataset.acTarget + 'Input');
      if (inp) { inp.value = b.dataset.acSlash; inp.focus(); }
    }));
    container.querySelectorAll('[data-ac-mention]').forEach(b => b.addEventListener('click', () => {
      const inp = document.getElementById(b.dataset.acTarget + 'Input');
      if (inp) {
        const mention = b.dataset.acMention + ' ';
        inp.value = inp.value.startsWith('@') ? inp.value.replace(/^@\S+\s*/, mention) : mention + inp.value;
        inp.focus();
      }
    }));
    container.querySelectorAll('[data-ac-second-op]').forEach(b => b.addEventListener('click', () => {
      sendMessage(b.dataset.acSecondOp, 'Zweitmeinung zu diesem Stand anfordern (Entscheidungsregel 09.12.)', D, state, render);
    }));
    container.querySelectorAll('[data-ac-rights-toggle]').forEach(b => b.addEventListener('click', () => {
      cState.rightsPanelOpen = !cState.rightsPanelOpen;
      render();
    }));
    container.querySelectorAll('[data-ac-right-set]').forEach(b => b.addEventListener('click', () => {
      const [h, rk] = b.dataset.acRightSet.split(':');
      if (cState.memberRights[h]) {
        cState.memberRights[h][rk] = !cState.memberRights[h][rk];
        render();
      }
    }));
    container.querySelectorAll('[data-ac-model]').forEach(sel => sel.addEventListener('change', e => {
      const s = cState.sessions.find(x => x.id === sel.dataset.acModel);
      if (s) s.model = e.target.value;
      render();
    }));
    container.querySelectorAll('[data-ac-mode]').forEach(b => b.addEventListener('click', () => {
      const [sid, md] = b.dataset.acMode.split(':');
      const s = cState.sessions.find(x => x.id === sid);
      if (s) s.mode = md;
      render();
    }));
    container.querySelectorAll('[data-ac-effort]').forEach(b => b.addEventListener('click', () => {
      const s = cState.sessions.find(x => x.id === b.dataset.acEffort);
      if (s) {
        const order = ['low', 'medium', 'high'];
        s.effort = order[(order.indexOf(s.effort) + 1) % order.length];
      }
      render();
    }));

    const form = container.querySelector(`form[data-ac-prefix="${prefix}"]`);
    if (form) {
      const ta = form.querySelector(`#${prefix}Input`);
      if (ta) {
        ta.addEventListener('keydown', e => {
          if (e.key === 'Enter' && !e.shiftKey) {
            e.preventDefault();
            sendMessage(form.dataset.acForm, ta.value, D, state, render);
          }
        });
      }
      form.addEventListener('submit', e => {
        e.preventDefault();
        sendMessage(form.dataset.acForm, ta?.value || '', D, state, render);
      });
    }
  }

  function bindDockEvents(dock, D, state) {
    const triggerRender = window.__STUDIO_RENDER || (() => {});
    dock.querySelector('#acDockSessionSel')?.addEventListener('change', e => {
      cState.activeSessionId = e.target.value;
      triggerRender();
    });
    dock.querySelector('#acDockCloseBtn')?.addEventListener('click', () => {
      cState.dockOpen = false;
      triggerRender();
    });
    dock.querySelectorAll('[data-ac-new-from-view]').forEach(b => b.addEventListener('click', () => {
      openForContext('new', D, state, triggerRender);
    }));
    bindSharedComposerAndTurns(dock, 'acDock', D, state, triggerRender);
  }

  function bindHub(viewRoot, D, state, render) {
    const inp = viewRoot.querySelector('#acHubSearch');
    if (inp) {
      inp.addEventListener('input', e => {
        const pos = e.target.selectionStart;
        cState.search = e.target.value;
        render();
        const next = document.getElementById('acHubSearch');
        if (next) { next.focus(); if (pos != null) next.setSelectionRange(pos, pos); }
      });
    }
    viewRoot.querySelectorAll('[data-ac-area]').forEach(b => b.addEventListener('click', () => { cState.areaFilter = b.dataset.acArea; render(); }));
    viewRoot.querySelectorAll('[data-ac-sort]').forEach(b => b.addEventListener('click', () => { cState.sortBy = b.dataset.acSort; render(); }));
    viewRoot.querySelectorAll('[data-ac-sel-ses]').forEach(b => b.addEventListener('click', () => { cState.activeSessionId = b.dataset.acSelSes; render(); }));
    viewRoot.querySelectorAll('[data-ac-new-modal]').forEach(b => b.addEventListener('click', () => {
      openForContext('new', D, state, () => {
        cState.dockOpen = false;
        render();
      });
    }));
    viewRoot.querySelectorAll('[data-ac-fork]').forEach(b => b.addEventListener('click', () => {
      const orig = cState.sessions.find(x => x.id === b.dataset.acFork);
      if (!orig) return;
      const copy = {
        ...orig,
        id: 'SES-' + (200 + cState.sessions.length),
        title: `Fork: ${orig.title}`,
        status: 'live',
        createdAge: 'Just now',
        lastActive: 'Just now',
        sortOrder: Date.now(),
        turns: [...orig.turns],
        pins: [...orig.pins],
        attachedContext: [...orig.attachedContext],
      };
      cState.sessions.unshift(copy);
      cState.activeSessionId = copy.id;
      render();
    }));
    viewRoot.querySelectorAll('[data-ac-archive]').forEach(b => b.addEventListener('click', () => {
      const s = cState.sessions.find(x => x.id === b.dataset.acArchive);
      if (s) s.status = s.status === 'archived' ? 'settled' : 'archived';
      render();
    }));
    bindSharedComposerAndTurns(viewRoot, 'acHub', D, state, render);
  }

  window.STUDIO_AGENT_CHAT = {
    renderDock,
    renderHub,
    bindHub,
    openForContext,
    toggleDock(render) { cState.dockOpen = !cState.dockOpen; render(); },
    isDockOpen() { return cState.dockOpen; },
    getSessionCount() { return cState.sessions.length; },
  };
})();
