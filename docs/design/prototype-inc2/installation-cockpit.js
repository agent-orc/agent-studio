// ============================================================================
// Agent Studio — Inc 2 Installation Telemetry, Disk, CPU & Coding Slots Cockpit
// Directly mirrors production agent-taskboard-dev models:
//   - remote-host.model.ts (HostSystemStats, RuntimeCapacitySettings,
//     HostProjectPolicy, RemoteChatUsage, HostTelemetrySeries, Findings)
//   - runtime-capacity-editor / host-telemetry-history / operational-stalls
//   - runner-infrastructure-failures / environment-health.model.ts
// Strict R3 fleet sum reconciliation across 5 execution hosts.
// ============================================================================
(function () {
  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  const FLEET_HOSTS = [
    {
      id: 'runner-01', name: 'runner-01', hostRole: 'local + runner', os: 'Ubuntu 24.04 · x64',
      status: 'online', heartbeat: '6s ago', release: '9b9c53b6', drift: false, link: 'WireGuard 10.88.0.10',
      cpuCores: 8, cpuModel: 'AMD EPYC 7543P', cpuPct: 44, load: '3.12 · 2.84 · 2.40', ioWait: 2.1, steal: 0.4,
      ramTotalGb: 24, ramUsedGb: 11.2, swapMb: 12,
      diskTotalGb: 180, disk: { worktrees: 32, images: 24, db: 8, artifacts: 5, logs: 3 },
      slotsMax: 4, slotsBusy: 2, targetLoad: 80, ramp: 'balanced', capVer: 7, appliedVer: 7, allowAllProjects: true,
      slotAssignments: [
        { proj: 'AGT', card: 'AGT-4966', kind: 'Coding (Attempt 3)', hostNote: 'wt/agt-4966' },
        { proj: 'AOW', card: 'AOW-16', kind: 'Coding', hostNote: 'wt/aow-16' },
      ],
      chatUsage: [{ proj: 'AGT', activeTurns: 1, heavyTurns: 0, cpuPct: 4, tok: 18400, cost: 0.14 }],
      findings: [],
      clis: [
        { name: 'codex', ver: '0.46.2', target: '0.46.2', drift: false },
        { name: 'claude', ver: '1.3.14', target: '1.3.14', drift: false },
        { name: 'dotnet', ver: '10.0.102', target: '10.0.102', drift: false },
      ],
      auth: [{ provider: 'Codex', state: 'Signed in · 73%', ok: true }, { provider: 'Claude', state: 'Signed in · 23%', ok: true }],
      series: {
        '1h':  { cpu: [34, 38, 41, 39, 46, 44], ram: [44, 45, 46, 46, 47, 47], io: [1.8, 2.0, 2.5, 2.1, 2.3, 2.1], slots: [1, 2, 2, 2, 2, 2] },
        '6h':  { cpu: [28, 36, 48, 52, 42, 44], ram: [42, 43, 45, 48, 46, 47], io: [1.5, 1.9, 2.9, 2.4, 2.0, 2.1], slots: [1, 2, 3, 2, 2, 2] },
        '24h': { cpu: [22, 31, 45, 58, 39, 44], ram: [39, 42, 46, 49, 45, 47], io: [1.4, 1.8, 3.1, 2.8, 1.9, 2.1], slots: [1, 2, 3, 4, 2, 2] },
        '7d':  { cpu: [29, 38, 42, 49, 41, 44], ram: [41, 44, 45, 47, 46, 47], io: [1.6, 2.1, 2.4, 2.7, 2.0, 2.1], slots: [2, 2, 3, 3, 2, 2] },
      },
    },
    {
      id: 'runner-02', name: 'runner-02', hostRole: 'coding runner', os: 'Ubuntu 24.04 · x64',
      status: 'online', heartbeat: '3s ago', release: '9b9c53b6', drift: false, link: 'WireGuard 10.88.0.11',
      cpuCores: 8, cpuModel: 'AMD EPYC 7543P', cpuPct: 58, load: '4.64 · 4.10 · 3.55', ioWait: 3.4, steal: 0.6,
      ramTotalGb: 24, ramUsedGb: 13.8, swapMb: 28,
      diskTotalGb: 180, disk: { worktrees: 44, images: 26, db: 0, artifacts: 11, logs: 5 },
      slotsMax: 3, slotsBusy: 2, targetLoad: 85, ramp: 'balanced', capVer: 5, appliedVer: 5, allowAllProjects: true,
      slotAssignments: [
        { proj: 'AGT', card: 'AGT-4778', kind: 'LIVE · lint:structure', hostNote: '4m 12s' },
        { proj: 'TE',  card: 'SPA-86',    kind: 'Quota replay', hostNote: 'wt/spa-86' },
      ],
      chatUsage: [{ proj: 'AGT', activeTurns: 2, heavyTurns: 1, cpuPct: 11, tok: 31200, cost: 0.23 }],
      findings: [{ kind: 'oversubscribed', label: 'Transient load burst during Playwright build (2× in 24h)', active: false }],
      clis: [
        { name: 'codex', ver: '0.46.2', target: '0.46.2', drift: false },
        { name: 'claude', ver: '1.3.14', target: '1.3.14', drift: false },
        { name: 'playwright', ver: '1.52.0', target: '1.52.0', drift: false },
      ],
      auth: [{ provider: 'Codex', state: 'Signed in · 73%', ok: true }, { provider: 'Git Token', state: 'Valid · 19d left', ok: true }],
      series: {
        '1h':  { cpu: [48, 52, 61, 64, 55, 58], ram: [52, 54, 57, 58, 57, 58], io: [2.8, 3.1, 3.8, 4.0, 3.2, 3.4], slots: [2, 2, 3, 2, 2, 2] },
        '6h':  { cpu: [39, 49, 68, 72, 54, 58], ram: [49, 52, 59, 61, 56, 58], io: [2.4, 3.0, 4.2, 4.5, 3.1, 3.4], slots: [1, 2, 3, 3, 2, 2] },
        '24h': { cpu: [31, 44, 62, 74, 51, 58], ram: [44, 50, 56, 62, 55, 58], io: [2.1, 2.8, 4.1, 4.8, 3.0, 3.4], slots: [1, 2, 3, 3, 2, 2] },
        '7d':  { cpu: [36, 46, 55, 63, 52, 58], ram: [48, 51, 55, 59, 56, 58], io: [2.3, 2.9, 3.7, 4.1, 3.2, 3.4], slots: [1, 2, 2, 3, 2, 2] },
      },
    },
    {
      id: 'kori-gate', name: 'kori-gate', hostRole: 'remote gate VM (3×6c)', os: 'Ubuntu 24.04 · Docker VM',
      status: 'online', heartbeat: '4s ago', release: '9b9c53b6', drift: false, link: 'WireGuard 10.88.0.20 (pull)',
      cpuCores: 24, cpuModel: 'EPYC 9254 · 3×6c shards', cpuPct: 62, load: '14.2 · 13.8 · 11.4', ioWait: 6.8, steal: 1.9,
      ramTotalGb: 48, ramUsedGb: 28.4, swapMb: 180,
      diskTotalGb: 360, disk: { worktrees: 102, images: 46, db: 16, artifacts: 16, logs: 8 },
      slotsMax: 3, slotsBusy: 2, targetLoad: 80, ramp: 'conservative', capVer: 9, appliedVer: 9, allowAllProjects: false,
      slotAssignments: [
        { proj: 'AGT', card: 'AGT-4141', kind: 'LIVE · Integration Gate (6m 40s)', hostNote: 'shard-1/2' },
        { proj: 'AGT', card: 'AGT-4966', kind: 'Hold · e1aaf37af', hostNote: 'DEC-51 pending' },
      ],
      chatUsage: [],
      findings: [
        { kind: 'vm-throttled', label: 'CPU spike 94% during unsharded AGT-4966 teardown', active: true },
        { kind: 'disk-warn', label: '102 GB stale verification worktrees reclaimable', active: true },
      ],
      clis: [
        { name: 'dotnet', ver: '10.0.102', target: '10.0.102', drift: false },
        { name: 'docker', ver: '27.3.1', target: '27.3.1', drift: false },
        { name: 'playwright', ver: '1.52.0', target: '1.52.0', drift: false },
      ],
      auth: [{ provider: 'Git Token', state: 'Valid · Pull Gate', ok: true }],
      series: {
        '1h':  { cpu: [54, 68, 94, 71, 60, 62], ram: [54, 58, 87, 63, 59, 59], io: [4.2, 6.1, 11.4, 7.2, 6.5, 6.8], slots: [2, 3, 3, 2, 2, 2] },
        '6h':  { cpu: [48, 62, 94, 78, 59, 62], ram: [51, 57, 87, 66, 58, 59], io: [3.8, 5.4, 11.4, 8.0, 6.4, 6.8], slots: [2, 2, 3, 3, 2, 2] },
        '24h': { cpu: [39, 55, 94, 81, 56, 62], ram: [47, 54, 87, 69, 57, 59], io: [3.2, 5.1, 11.4, 7.6, 6.1, 6.8], slots: [1, 2, 3, 3, 2, 2] },
        '7d':  { cpu: [44, 59, 86, 72, 58, 62], ram: [49, 55, 79, 64, 58, 59], io: [3.5, 4.9, 9.8, 7.1, 6.0, 6.8], slots: [2, 2, 3, 2, 2, 2] },
      },
    },
    {
      id: 'k3s-node-01', name: 'k3s-node-01', hostRole: 'k3s Canary cluster', os: 'Debian 12 · k3s v1.31',
      status: 'online', heartbeat: '2s ago', release: '9b9c53b6', drift: false, link: 'WireGuard + kubectl (canary)',
      cpuCores: 8, cpuModel: 'EPYC 7543P · studio-jobs', cpuPct: 28, load: '2.10 · 1.94 · 1.80', ioWait: 1.6, steal: 0.2,
      ramTotalGb: 48, ramUsedGb: 13.6, swapMb: 0,
      diskTotalGb: 200, disk: { worktrees: 6, images: 24, db: 4, artifacts: 7, logs: 3 },
      slotsMax: 2, slotsBusy: 1, targetLoad: 75, ramp: 'conservative', capVer: 4, appliedVer: 4, allowAllProjects: false,
      slotAssignments: [
        { proj: 'AGT', card: 'AGT-3383', kind: 'k3s Job · ns: studio-jobs', hostNote: 'lease fenced' },
      ],
      chatUsage: [{ proj: 'MEMO', activeTurns: 1, heavyTurns: 0, cpuPct: 3, tok: 8200, cost: 0.06 }],
      findings: [],
      clis: [
        { name: 'kubectl', ver: '1.31.2', target: '1.31.2', drift: false },
        { name: 'helm', ver: '3.16.1', target: '3.16.1', drift: false },
      ],
      auth: [{ provider: 'Kubeconfig', state: 'Canary · studio-jobs', ok: true }],
      series: {
        '1h':  { cpu: [22, 25, 31, 29, 27, 28], ram: [27, 28, 29, 28, 28, 28], io: [1.2, 1.4, 1.9, 1.7, 1.5, 1.6], slots: [1, 1, 2, 1, 1, 1] },
        '6h':  { cpu: [19, 24, 34, 30, 26, 28], ram: [26, 27, 30, 29, 28, 28], io: [1.1, 1.3, 2.0, 1.8, 1.5, 1.6], slots: [1, 1, 2, 1, 1, 1] },
        '24h': { cpu: [18, 23, 35, 29, 25, 28], ram: [25, 27, 31, 29, 28, 28], io: [1.0, 1.3, 2.2, 1.6, 1.5, 1.6], slots: [0, 1, 2, 1, 1, 1] },
        '7d':  { cpu: [21, 25, 30, 28, 26, 28], ram: [26, 27, 29, 28, 28, 28], io: [1.2, 1.4, 1.8, 1.6, 1.5, 1.6], slots: [1, 1, 1, 2, 1, 1] },
      },
    },
    {
      id: 'review-executor-01', name: 'review-executor-01', hostRole: 'review executor', os: 'Ubuntu 24.04 · x64',
      status: 'degraded', heartbeat: '28s ago', release: '8d31b02', drift: true, link: 'WireGuard 10.88.0.30',
      cpuCores: 4, cpuModel: 'Ryzen 9 7950X slice', cpuPct: 14, load: '0.52 · 0.61 · 0.70', ioWait: 0.9, steal: 0.1,
      ramTotalGb: 16, ramUsedGb: 3.0, swapMb: 0,
      diskTotalGb: 100, disk: { worktrees: 8, images: 9, db: 0, artifacts: 3, logs: 2 },
      slotsMax: 1, slotsBusy: 0, targetLoad: 80, ramp: 'balanced', capVer: 3, appliedVer: 3, allowAllProjects: true,
      slotAssignments: [],
      chatUsage: [],
      findings: [{ kind: 'cli-drift', label: 'claude 1.3.10 below target 1.3.14 + release 8d31b02', active: true }],
      clis: [
        { name: 'claude', ver: '1.3.10', target: '1.3.14', drift: true },
        { name: 'playwright', ver: '1.52.0', target: '1.52.0', drift: false },
      ],
      auth: [{ provider: 'Claude', state: 'Signed in · 23%', ok: true }],
      series: {
        '1h':  { cpu: [18, 24, 15, 12, 13, 14], ram: [20, 21, 19, 19, 19, 19], io: [1.1, 1.2, 0.9, 0.8, 0.9, 0.9], slots: [1, 1, 0, 0, 0, 0] },
        '6h':  { cpu: [16, 29, 22, 14, 13, 14], ram: [19, 22, 20, 19, 19, 19], io: [1.0, 1.4, 1.1, 0.9, 0.9, 0.9], slots: [1, 1, 1, 0, 0, 0] },
        '24h': { cpu: [12, 26, 28, 18, 15, 14], ram: [18, 21, 22, 20, 19, 19], io: [0.9, 1.3, 1.4, 1.0, 0.9, 0.9], slots: [0, 1, 1, 1, 0, 0] },
        '7d':  { cpu: [15, 22, 24, 19, 16, 14], ram: [19, 20, 21, 20, 19, 19], io: [1.0, 1.2, 1.2, 1.0, 0.9, 0.9], slots: [0, 1, 1, 0, 1, 0] },
      },
    },
  ];

  const STALLS = [
    {
      id: 'stl-1', subject: 'kori-gate · Verification Runner Container', severity: 'warning',
      summary: 'Postgres schema teardown locks stalled single-shard verification at 900s (AGT-4966).',
      since: '42m ago', affectedCount: 2,
      action: 'Enable 4 parallel shards + reclaim 34 GB stale verification worktrees on kori-gate',
      intervened: false, receiptNote: '',
    },
  ];

  const INFRA_FAILURES = [
    { key: 'AGT-4966', host: 'kori-gate', attempts: 2, fp: 'pg_lock_teardown_900s', err: 'Exit 124 after 900.0s in OrchestrationReplayTests.DisposeAsync' },
    { key: 'AGT-4408', host: 'runner-02', attempts: 1, fp: 'selinux_mount_ro', err: 'Resolved after container relabel :Z in attempt 2' },
  ];

  const ENV_PROBES = [
    { env: 'Studio Control Plane', kind: 'HTTPS', target: 'https://studio.example.com', status: 'Up', up24: '100.00%', up7: '99.98%', lat: '14 / 22 / 38 ms', tlsDays: 68 },
    { env: 'Task Server API', kind: 'HTTP', target: 'http://127.0.0.1:5000/api/health', status: 'Up', up24: '100.00%', up7: '100.00%', lat: '9 / 14 / 21 ms', tlsDays: null },
    { env: 'WireGuard Runner Mesh', kind: 'TCP', target: '10.88.0.10..30:51820', status: 'Up', up24: '99.96%', up7: '99.94%', lat: '4 / 8 / 15 ms', tlsDays: null },
    { env: 'Staging Preview', kind: 'HTTPS', target: 'https://staging.studio.example.com', status: 'Up', up24: '99.91%', up7: '99.84%', lat: '28 / 44 / 71 ms', tlsDays: 41 },
    { env: 'k3s Canary Ingress', kind: 'TLS', target: 'k3s-node-01:6443 (studio-jobs)', status: 'Up', up24: '100.00%', up7: '99.95%', lat: '6 / 11 / 19 ms', tlsDays: 112 },
  ];

  const cState = {
    tab: 'fleet', // fleet | slots | storage | stalls | deployment
    selectedHostId: 'runner-01',
    win: '24h',
    gcDone: {},
    toast: '',
    lastDrill: '2.724 s (Verified ✓)',
  };

  function hostDiskUsed(h) {
    const d = h.disk;
    return d.worktrees + d.images + d.db + d.artifacts + d.logs;
  }

  function computeFleetTotals() {
    let slotsBusy = 0, slotsMax = 0, cores = 0, cpuWeighted = 0, ramUsed = 0, ramTotal = 0, diskUsed = 0, diskTotal = 0;
    FLEET_HOSTS.forEach(h => {
      slotsBusy += h.slotsBusy;
      slotsMax += h.slotsMax;
      cores += h.cpuCores;
      cpuWeighted += h.cpuPct * h.cpuCores;
      ramUsed += h.ramUsedGb;
      ramTotal += h.ramTotalGb;
      diskUsed += hostDiskUsed(h);
      diskTotal += h.diskTotalGb;
    });
    const cpuAvg = Math.round(cpuWeighted / Math.max(1, cores));
    const ramPct = Math.round((ramUsed / Math.max(1, ramTotal)) * 100);
    const diskPct = Math.round((diskUsed / Math.max(1, diskTotal)) * 100);
    return {
      slotsBusy, slotsMax, slotsFree: slotsMax - slotsBusy,
      cores, cpuAvg,
      ramUsed: Math.round(ramUsed * 10) / 10, ramTotal, ramPct,
      diskUsed, diskTotal, diskFree: diskTotal - diskUsed, diskPct,
      openStalls: STALLS.filter(s => !s.intervened).length,
      onlineHosts: FLEET_HOSTS.filter(h => h.status === 'online').length,
    };
  }

  function barTone(pct) {
    return pct >= 85 ? 'danger' : pct >= 60 ? 'warn' : 'ok';
  }

  function renderTelemetryHistorySvg(h) {
    const ser = h.series[cState.win] || h.series['24h'];
    const tracks = [
      { key: 'cpu', label: `CPU % (now ${h.cpuPct}%)`, data: ser.cpu, max: 100, stroke: 'var(--chart-primary)', unit: '%' },
      { key: 'ram', label: `RAM % (now ${Math.round((h.ramUsedGb / h.ramTotalGb) * 100)}%)`, data: ser.ram, max: 100, stroke: 'var(--state-ok)', unit: '%' },
      { key: 'io',  label: `IO-Wait % (now ${h.ioWait}%)`, data: ser.io, max: 15, stroke: 'var(--state-warn)', unit: '%' },
      { key: 'slt', label: `Active Slots (max ${h.slotsMax})`, data: ser.slots, max: Math.max(1, h.slotsMax), stroke: 'var(--accent)', unit: '' },
    ];
    return `
      <div style="display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:8px">
        ${tracks.map(tr => {
          const pts = tr.data.map((v, idx) => {
            const x = 6 + (idx / Math.max(1, tr.data.length - 1)) * 148;
            const y = 44 - (Math.min(tr.max, Math.max(0, v)) / tr.max) * 36;
            return `${x.toFixed(1)},${y.toFixed(1)}`;
          }).join(' ');
          const last = tr.data[tr.data.length - 1];
          return `
            <div class="card" style="padding:8px 10px">
              <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:4px">
                <span class="dim" style="font-size:11px">${esc(tr.label)}</span>
              </div>
              <svg viewBox="0 0 160 50" style="width:100%;height:48px;display:block">
                <line x1="0" y1="44" x2="160" y2="44" stroke="var(--border-subtle)" stroke-width="1"/>
                <polyline fill="none" stroke="${tr.stroke}" stroke-width="2" points="${pts}"/>
                <circle cx="154" cy="${pts.split(' ').pop().split(',')[1]}" r="2.8" fill="${tr.stroke}"/>
              </svg>
              <div class="mono dim" style="font-size:10.5px;display:flex;justify-content:space-between">
                <span>Window: ${esc(cState.win)}</span>
                <strong style="color:var(--fg-strong)">Peak ${Math.max(...tr.data)}${tr.unit} · Now ${last}${tr.unit}</strong>
              </div>
            </div>`;
        }).join('')}
      </div>
    `;
  }

  function render(pState) {
    const tot = computeFleetTotals();
    const selHost = FLEET_HOSTS.find(h => h.id === cState.selectedHostId) || FLEET_HOSTS[0];
    const tabs = [
      ['fleet', 'Fleet, CPU, RAM & Disk (5)'],
      ['slots', `Coding Slots & Capacity (${tot.slotsBusy}/${tot.slotsMax})`],
      ['storage', `Storage & Backups (${tot.diskUsed}/${tot.diskTotal} GB)`],
      ['stalls', `CLIs, Auth & Stalls (${tot.openStalls})`],
      ['deployment', 'Deployment & Health Probes'],
    ];

    return `
      <div class="subnav" role="tablist" aria-label="Installation sections">
        ${tabs.map(([id, lbl]) => `<button type="button" role="tab" aria-selected="${cState.tab === id}" class="subnav-tab ${cState.tab === id ? 'active' : ''}" data-ic-tab="${id}">${esc(lbl)}</button>`).join('')}
      </div>

      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Installation · ${esc(tabs.find(x => x[0] === cState.tab)?.[1] || 'Cockpit')}</h1>
          <span class="page-meta">5 Execution Hosts (52 cores · 160 GiB RAM · 1,020 GB Disk · k3s Canary) · Reconciled Fleet Telemetry</span>
        </div>
        <div class="page-head-right">
          <button type="button" class="pill-btn" data-chat-launch="ops:fleet" style="height:28px;font-size:12px">✦ Ask Ops Agent</button>
          <button type="button" class="pill-btn ${pState.t2KillSwitch ? 'primary' : ''}" data-p-toggle="t2KillSwitch" style="height:28px;font-size:12px">${pState.t2KillSwitch ? 'PAUSED (T2 Kill Switch) — Resume' : 'Owner T2 Kill Switch: Armed'}</button>
        </div>
      </div>

      ${cState.toast ? `<div class="steward-banner" style="padding:8px 12px;margin-bottom:10px"><span><strong>Installation update:</strong> ${esc(cState.toast)}</span><button type="button" class="pill-btn" data-ic-clear-toast="1" style="height:22px;font-size:11px">Dismiss</button></div>` : ''}

      <!-- Reconciled 5-Host Fleet KPIs (Exact R3 Sums!) -->
      <section class="kpi-strip" style="grid-template-columns:repeat(5,minmax(0,1fr))">
        <div class="kpi-card">
          <span class="kpi-label">Coding &amp; Gate Slots</span>
          <div class="kpi-value">${tot.slotsBusy} / ${tot.slotsMax}</div>
          <div class="kpi-sub"><strong>${tot.slotsFree} slots free</strong> · 5 Ready cards claimable</div>
        </div>
        <div class="kpi-card">
          <span class="kpi-label">Fleet CPU (${tot.cores} Cores)</span>
          <div class="kpi-value" style="color:var(--state-${barTone(tot.cpuAvg)})">${tot.cpuAvg}%</div>
          <div class="kpi-sub">kori-gate peak 94% (AGT-4966)</div>
        </div>
        <div class="kpi-card">
          <span class="kpi-label">Memory Footprint</span>
          <div class="kpi-value">${tot.ramUsed} / ${tot.ramTotal} GiB</div>
          <div class="kpi-sub">${tot.ramPct}% utilized · 220 MB swap fleet</div>
        </div>
        <div class="kpi-card">
          <span class="kpi-label">Disk Storage</span>
          <div class="kpi-value">${tot.diskUsed} / ${tot.diskTotal} GB</div>
          <div class="kpi-sub"><strong>${tot.diskFree} GB free</strong> (${tot.diskPct}% used · reclaimable WT)</div>
        </div>
        <div class="kpi-card">
          <span class="kpi-label">Hosts &amp; Open Stalls</span>
          <div class="kpi-value" style="color:${tot.openStalls ? 'var(--state-warn)' : 'var(--state-ok)'}">${tot.onlineHosts}/5 · ${tot.openStalls}</div>
          <div class="kpi-sub">1 CLI drift (review-executor-01)</div>
        </div>
      </section>

      ${cState.tab === 'fleet' ? `
        <section class="panel">
          <div class="panel-head">
            <div><h2 class="panel-title">5-Host Vitals &amp; Coding Slot Matrix (Klick auf Host für Detail &amp; Capacity-Editor)</h2><span class="panel-sub">All sums reconcile exactly with Fleet KPIs above</span></div>
            <button type="button" class="pill-btn" data-ic-reprobe="all" style="height:25px;font-size:11px">↻ Re-Probe All Hosts</button>
          </div>
          <div style="overflow-x:auto">
            <table class="data-table">
              <thead><tr><th>Host &amp; Release</th><th>Status</th><th>Coding Slots</th><th>CPU &amp; Load (1/5/15)</th><th>RAM</th><th>Disk Used / Free</th><th>Findings</th></tr></thead>
              <tbody>
                ${FLEET_HOSTS.map(h => {
                  const ramPct = Math.round((h.ramUsedGb / h.ramTotalGb) * 100);
                  const dUsed = hostDiskUsed(h);
                  const dFree = h.diskTotalGb - dUsed;
                  const dPct = Math.round((dUsed / h.diskTotalGb) * 100);
                  const isSel = h.id === selHost.id;
                  return `
                    <tr class="row-clickable ${isSel ? 'selected' : ''}" data-ic-sel-host="${esc(h.id)}">
                      <td>
                        <div style="display:flex;align-items:center;gap:6px">
                          <span class="dot ${h.status === 'online' ? 'ok' : 'warn'}"></span>
                          <strong style="color:var(--fg-strong)">${esc(h.name)}</strong>
                          <span class="badge neutral" style="height:17px;font-size:10px">${esc(h.hostRole)}</span>
                        </div>
                        <div class="mono dim" style="font-size:10.5px;margin-top:2px">${esc(h.os)} · sha ${esc(h.release)} ${h.drift ? '<span style="color:var(--state-warn)">(drift)</span>' : ''}</div>
                      </td>
                      <td>
                        <span class="badge ${h.status === 'online' ? 'ok' : 'warn'}">${esc(h.status)}</span>
                        <div class="mono dim" style="font-size:10px;margin-top:2px">${esc(h.heartbeat)}</div>
                      </td>
                      <td>
                        <span class="inst-slot-pips">
                          ${Array.from({ length: h.slotsMax }).map((_, i) => `<i class="inst-slot-pip ${i < h.slotsBusy ? 'busy' : ''}"></i>`).join('')}
                        </span>
                        <strong class="mono">${h.slotsBusy}/${h.slotsMax}</strong>
                        <div class="mono dim" style="font-size:10px">${h.slotAssignments.map(a => a.card).join(', ') || 'Idle'}</div>
                      </td>
                      <td>
                        <div class="inst-vitals-mini">
                          <div class="inst-vitals-track"><div class="inst-vitals-fill ${barTone(h.cpuPct)}" style="width:${h.cpuPct}%"></div></div>
                          <strong class="mono">${h.cpuPct}%</strong>
                          <span class="dim mono" style="font-size:10.5px">${h.cpuCores}c</span>
                        </div>
                        <div class="mono dim" style="font-size:10px">load ${esc(h.load)} · iowait ${h.ioWait}%</div>
                      </td>
                      <td>
                        <div class="inst-vitals-mini">
                          <div class="inst-vitals-track"><div class="inst-vitals-fill ${barTone(ramPct)}" style="width:${ramPct}%"></div></div>
                          <strong class="mono">${ramPct}%</strong>
                        </div>
                        <div class="mono dim" style="font-size:10px">${h.ramUsedGb} / ${h.ramTotalGb} GiB</div>
                      </td>
                      <td>
                        <div class="inst-vitals-mini">
                          <div class="inst-vitals-track"><div class="inst-vitals-fill ${barTone(dPct)}" style="width:${dPct}%"></div></div>
                          <strong class="mono">${dPct}%</strong>
                        </div>
                        <div class="mono dim" style="font-size:10px">${dUsed} GB · <strong>${dFree} GB free</strong></div>
                      </td>
                      <td>
                        ${h.findings.length ? h.findings.map(f => `<span class="badge ${f.active ? 'warn' : 'neutral'}" style="font-size:10px">${esc(f.kind)}</span>`).join(' ') : '<span class="badge ok" style="font-size:10px">Clean ✓</span>'}
                      </td>
                    </tr>`;
                }).join('')}
              </tbody>
            </table>
          </div>
        </section>

        <!-- Selected Host Deep Inspector + Telemetry History + Live Runtime Capacity Editor -->
        <section class="panel">
          <div class="panel-head">
            <div>
              <h2 class="panel-title">Host Deep Inspector · ${esc(selHost.name)}</h2>
              <span class="panel-sub">${esc(selHost.cpuModel)} · ${esc(selHost.link)} · Policy v${selHost.capVer} (applied v${selHost.appliedVer})</span>
            </div>
            <div style="display:flex;gap:6px;align-items:center;flex-wrap:wrap">
              <div class="seg" role="group" aria-label="Telemetry window">
                ${['1h', '6h', '24h', '7d'].map(w => `<button type="button" class="${cState.win === w ? 'active' : ''}" data-ic-win="${w}">${w}</button>`).join('')}
              </div>
              <button type="button" class="pill-btn" data-ic-gc="${esc(selHost.id)}" style="height:25px;font-size:11px">Cleanup Worktrees (-${Math.max(4, Math.round(selHost.disk.worktrees * 0.35))} GB)</button>
              <button type="button" class="pill-btn" data-chat-launch="ops:fleet" style="height:25px;font-size:11px">✦ Diagnose in Chat</button>
            </div>
          </div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:12px">
            ${selHost.findings.length ? `
              <div style="display:flex;gap:6px;flex-wrap:wrap">
                ${selHost.findings.map(f => `<span class="badge ${f.active ? 'warn' : 'neutral'}">${f.active ? 'Active finding:' : 'Window finding:'} ${esc(f.label)}</span>`).join('')}
              </div>
            ` : ''}

            ${renderTelemetryHistorySvg(selHost)}

            <div class="card" style="padding:11px 12px">
              <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:8px;flex-wrap:wrap;gap:6px">
                <div>
                  <strong style="color:var(--fg-strong)">Runtime Capacity &amp; Admission Settings (${esc(selHost.name)})</strong>
                  <span class="dim" style="font-size:11.5px;margin-left:6px">Host ceiling shared by all admitted projects</span>
                </div>
                <span class="ver-chip current">Policy v${selHost.capVer} · Target ${selHost.targetLoad}% (${esc(selHost.ramp)})</span>
              </div>
              <div class="inst-cap-form">
                <label>Slot ceiling (1–16)
                  <input type="number" id="icSlotsInp" class="input-compact" min="1" max="16" value="${selHost.slotsMax}">
                </label>
                <label>Target CPU load (%)
                  <input type="number" id="icLoadInp" class="input-compact" min="50" max="95" value="${selHost.targetLoad}">
                </label>
                <label>Ramp strategy
                  <select id="icRampSel" class="select-compact">
                    ${['conservative', 'balanced', 'aggressive'].map(r => `<option value="${r}" ${selHost.ramp === r ? 'selected' : ''}>${r}</option>`).join('')}
                  </select>
                </label>
                <button type="button" class="pill-btn primary" id="icApplyCapBtn" style="height:29px">Apply capacity</button>
              </div>
            </div>
          </div>
        </section>
      ` : cState.tab === 'slots' ? `
        <section class="panel">
          <div class="panel-head">
            <div><h2 class="panel-title">Live Coding &amp; Gate Slot Allocation Grid (${tot.slotsBusy} / ${tot.slotsMax} occupied)</h2><span class="panel-sub">${tot.slotsFree} free slot(s) available for immediate Ready-Queue pickup</span></div>
          </div>
          <div class="panel-body">
            <div class="inst-slot-grid">
              ${FLEET_HOSTS.flatMap(h => Array.from({ length: h.slotsMax }).map((_, i) => {
                const job = h.slotAssignments[i];
                return job ? `
                  <div class="inst-slot-cell">
                    <div style="display:flex;justify-content:space-between;align-items:center">
                      <a href="#tasks/${esc(job.card)}" class="mono" style="font-weight:700;color:var(--accent-strong);text-decoration:none">${esc(job.card)}</a>
                      <span class="badge info" style="height:16px;font-size:9.5px">${esc(job.proj)}</span>
                    </div>
                    <div style="font-size:11.5px;font-weight:600;color:var(--fg-strong)">${esc(job.kind)}</div>
                    <div class="mono dim" style="font-size:10px">${esc(h.name)} · Slot ${i + 1}/${h.slotsMax} · ${esc(job.hostNote)}</div>
                  </div>` : `
                  <div class="inst-slot-cell free">
                    <div style="display:flex;justify-content:space-between;align-items:center">
                      <strong class="dim" style="font-size:12px">Free Slot</strong>
                      <span class="badge ok" style="height:16px;font-size:9.5px">Claimable</span>
                    </div>
                    <div class="dim" style="font-size:11px">Ready for next unblocked card</div>
                    <div class="mono dim" style="font-size:10px">${esc(h.name)} · Slot ${i + 1}/${h.slotsMax}</div>
                  </div>`;
              })).join('')}
            </div>
          </div>
        </section>

        <div class="two-col" style="gap:12px">
          <section class="panel" style="margin-bottom:0">
            <div class="panel-head"><h2 class="panel-title">Interactive Agent Chat Load (RemoteChatUsage)</h2><span class="panel-sub">Active chat turns consuming host CPU / coding capacity</span></div>
            <table class="data-table">
              <thead><tr><th>Host</th><th>Project</th><th>Active / Heavy</th><th>CPU %</th><th class="r">Tokens</th><th class="r">Cost</th></tr></thead>
              <tbody>
                ${FLEET_HOSTS.flatMap(h => h.chatUsage.map(u => `
                  <tr>
                    <td class="mono">${esc(h.name)}</td>
                    <td><strong>${esc(u.proj)}</strong></td>
                    <td class="mono">${u.activeTurns} active / ${u.heavyTurns} heavy</td>
                    <td class="mono">${u.cpuPct}%</td>
                    <td class="r mono">${u.tok.toLocaleString('en-US')}</td>
                    <td class="r mono">\$${u.cost.toFixed(2)}</td>
                  </tr>
                `)).join('')}
              </tbody>
            </table>
          </section>

          <section class="panel" style="margin-bottom:0">
            <div class="panel-head"><h2 class="panel-title">Host Project Admission Policy</h2><span class="panel-sub">Click policy button to toggle All Projects vs Restricted</span></div>
            <table class="data-table">
              <thead><tr><th>Host</th><th>Slot Ceiling</th><th>Admission Mode</th><th>Action</th></tr></thead>
              <tbody>
                ${FLEET_HOSTS.map(h => `
                  <tr>
                    <td><strong>${esc(h.name)}</strong></td>
                    <td class="mono">${h.slotsBusy}/${h.slotsMax} · ${h.targetLoad}%</td>
                    <td><span class="badge ${h.allowAllProjects ? 'ok' : 'info'}">${h.allowAllProjects ? 'All 13 projects' : 'Allowlist (AGT only)'}</span></td>
                    <td><button type="button" class="pill-btn" data-ic-toggle-adm="${esc(h.id)}" style="height:24px;font-size:11px">Toggle</button></td>
                  </tr>
                `).join('')}
              </tbody>
            </table>
          </section>
        </div>
      ` : cState.tab === 'storage' ? `
        <section class="panel">
          <div class="panel-head">
            <div><h2 class="panel-title">Disk Breakdown by Host (${tot.diskUsed} / ${tot.diskTotal} GB used · ${tot.diskFree} GB free)</h2><span class="panel-sub">Stacked allocation: Worktrees · Container Images · Postgres &amp; Ledger · Visual Proofs · Logs</span></div>
          </div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:12px">
            <div style="display:flex;gap:12px;flex-wrap:wrap;font-size:11.5px" class="dim">
              <span><span class="dot warn"></span> Git Worktrees</span>
              <span><span class="dot info"></span> Container Images</span>
              <span><span class="dot ok"></span> DB &amp; Token Ledger</span>
              <span><span class="dot neutral"></span> Visual Proof &amp; Logs</span>
            </div>
            ${FLEET_HOSTS.map(h => {
              const d = h.disk;
              const used = hostDiskUsed(h);
              const free = h.diskTotalGb - used;
              const pct = p => ((p / h.diskTotalGb) * 100).toFixed(1);
              return `
                <div class="card" style="padding:10px 12px">
                  <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:6px;flex-wrap:wrap;gap:6px">
                    <div>
                      <strong style="color:var(--fg-strong)">${esc(h.name)}</strong>
                      <span class="mono dim" style="margin-left:8px;font-size:11.5px">${used} / ${h.diskTotalGb} GB used · <strong>${free} GB free</strong> (${Math.round((used / h.diskTotalGb) * 100)}%)</span>
                    </div>
                    <button type="button" class="pill-btn" data-ic-gc="${esc(h.id)}" style="height:24px;font-size:11px">${cState.gcDone[h.id] ? 'GC Cleaned ✓' : `Run Worktree GC (${d.worktrees} GB wt)`}</button>
                  </div>
                  <div class="inst-disk-bar">
                    <div style="width:${pct(d.worktrees)}%;background:var(--state-warn)" title="Worktrees: ${d.worktrees} GB"></div>
                    <div style="width:${pct(d.images)}%;background:var(--state-info)" title="Container images: ${d.images} GB"></div>
                    <div style="width:${pct(d.db)}%;background:var(--state-ok)" title="DB/Ledger: ${d.db} GB"></div>
                    <div style="width:${pct(d.artifacts + d.logs)}%;background:var(--fg-faint)" title="Artifacts+Logs: ${d.artifacts + d.logs} GB"></div>
                  </div>
                  <div class="mono dim" style="font-size:10.5px;margin-top:5px">Worktrees ${d.worktrees} GB · Images ${d.images} GB · DB/Ledger ${d.db} GB · Artifacts ${d.artifacts} GB · Logs ${d.logs} GB · Free ${free} GB</div>
                </div>`;
            }).join('')}
          </div>
        </section>

        <section class="panel">
          <div class="panel-head">
            <div><h2 class="panel-title">Backup &amp; Restore Assurance (G2 Hard Limit)</h2><span class="panel-sub">Off-host encrypted Postgres &amp; task artifact snapshots</span></div>
            <button type="button" class="pill-btn primary" id="icDrillBtn" style="height:26px;font-size:11.5px">▶ Run Restore Drill</button>
          </div>
          <div class="panel-body">
            <dl class="meta-grid">
              <dt>Postgres + Ledger DB</dt><dd class="mono">4.8 GB (20,454 priced model calls)</dd>
              <dt>Off-host backup state</dt><dd><span class="badge ok">Verified (every 6h)</span></dd>
              <dt>Latest restore drill</dt><dd class="mono">${esc(cState.lastDrill)}</dd>
              <dt>Artifact retention policy</dt><dd>30d default (Playwright captures + bundles)</dd>
            </dl>
          </div>
        </section>
      ` : cState.tab === 'stalls' ? `
        <div class="two-col" style="gap:12px;margin-bottom:12px">
          <section class="panel" style="margin-bottom:0">
            <div class="panel-head"><h2 class="panel-title">Open Host &amp; Container Stalls (${STALLS.length})</h2><span class="panel-sub">Operational stalls &amp; AI operator intervention receipts</span></div>
            <div class="panel-body" style="display:flex;flex-direction:column;gap:9px">
              ${STALLS.map(st => `
                <div class="card" style="padding:10px 12px">
                  <div style="display:flex;justify-content:space-between;align-items:center;gap:6px;margin-bottom:4px">
                    <strong style="color:var(--fg-strong)">${esc(st.subject)}</strong>
                    <span class="badge ${st.intervened ? 'ok' : 'warn'}">${st.intervened ? 'Intervention Applied ✓' : esc(st.severity)}</span>
                  </div>
                  <div style="font-size:12px;margin-bottom:4px">${esc(st.summary)}</div>
                  <div class="mono dim" style="font-size:11px;margin-bottom:8px">Since ${esc(st.since)} · ${st.affectedCount} affected cards · Suggested: ${esc(st.action)}</div>
                  <div style="display:flex;gap:6px">
                    ${st.intervened
                      ? `<button type="button" class="pill-btn" data-ic-undo-stall="${esc(st.id)}" style="height:24px;font-size:11px">Undo Intervention</button>`
                      : `<button type="button" class="pill-btn primary" data-ic-fix-stall="${esc(st.id)}" style="height:24px;font-size:11px">Apply AI Intervention</button>`}
                  </div>
                </div>
              `).join('')}
            </div>
          </section>

          <section class="panel" style="margin-bottom:0">
            <div class="panel-head"><h2 class="panel-title">Runner Infrastructure Failures (${INFRA_FAILURES.length})</h2><span class="panel-sub">Recent container / environment failure fingerprints</span></div>
            <table class="data-table">
              <thead><tr><th>Card</th><th>Host</th><th>Fingerprint</th><th>Detail</th></tr></thead>
              <tbody>
                ${INFRA_FAILURES.map(f => `
                  <tr>
                    <td><a href="#tasks/${esc(f.key)}" class="mono" style="font-weight:700">${esc(f.key)}</a></td>
                    <td class="mono dim">${esc(f.host)}</td>
                    <td class="mono"><code>${esc(f.fp)}</code></td>
                    <td style="font-size:11.5px">${esc(f.err)}</td>
                  </tr>
                `).join('')}
              </tbody>
            </table>
          </section>
        </div>

        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Installed CLI Versions, Drift &amp; Auth per Host</h2><span class="panel-sub">Detects out-of-date agent binaries before dispatch</span></div>
          <table class="data-table">
            <thead><tr><th>Host</th><th>Installed CLIs</th><th>Provider Auth</th><th>Action</th></tr></thead>
            <tbody>
              ${FLEET_HOSTS.map(h => `
                <tr>
                  <td><strong>${esc(h.name)}</strong><div class="mono dim" style="font-size:10.5px">sha ${esc(h.release)}</div></td>
                  <td>
                    <div style="display:flex;gap:5px;flex-wrap:wrap">
                      ${h.clis.map(c => `<span class="ver-chip ${c.drift ? 'stale' : 'current'}">${esc(c.name)} ${esc(c.ver)}${c.drift ? ` → ${esc(c.target)}` : ''}</span>`).join('')}
                    </div>
                  </td>
                  <td>
                    <div style="display:flex;gap:5px;flex-wrap:wrap">
                      ${h.auth.map(a => `<span class="badge ${a.ok ? 'ok' : 'warn'}" style="font-size:10.5px">${esc(a.provider)}: ${esc(a.state)}</span>`).join('')}
                    </div>
                  </td>
                  <td>${h.drift ? `<button type="button" class="pill-btn primary" data-ic-upd-cli="${esc(h.id)}" style="height:24px;font-size:11px">Update CLIs</button>` : '<span class="badge ok">Up to date</span>'}</td>
                </tr>
              `).join('')}
            </tbody>
          </table>
        </section>
      ` : `
        <section class="panel">
          <div class="panel-head">
            <div><h2 class="panel-title">Environment Health Probes (${ENV_PROBES.length}/${ENV_PROBES.length} Up)</h2><span class="panel-sub">Continuous HTTP, TCP &amp; TLS certificate checks</span></div>
          </div>
          <table class="data-table">
            <thead><tr><th>Surface</th><th>Kind</th><th>Target</th><th>Status</th><th>24h / 7d Uptime</th><th>Latency (p50 / p95 / p99)</th><th>TLS Cert</th></tr></thead>
            <tbody>
              ${ENV_PROBES.map(p => `
                <tr>
                  <td><strong style="color:var(--fg-strong)">${esc(p.env)}</strong></td>
                  <td><span class="badge neutral">${esc(p.kind)}</span></td>
                  <td class="mono dim">${esc(p.target)}</td>
                  <td><span class="badge ok">${esc(p.status)}</span></td>
                  <td class="mono">${esc(p.up24)} / ${esc(p.up7)}</td>
                  <td class="mono">${esc(p.lat)}</td>
                  <td class="mono">${p.tlsDays !== null ? `<span class="badge ok">${p.tlsDays}d left</span>` : '<span class="dim">—</span>'}</td>
                </tr>
              `).join('')}
            </tbody>
          </table>
        </section>

        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Studio Rollout (v2.4.1 · sha 9b9c53b6) &amp; T2 Boundaries</h2><span class="panel-sub">Replaced 8d31b02 · Full fleet 11 min · API switch ~2 s</span></div>
          <div class="panel-body">
            <dl class="meta-grid">
              <dt>Origin URL</dt><dd class="mono">https://studio.example.com</dd>
              <dt>Refused Agent Routes</dt><dd class="mono">/api/auth/* · /api/v1/* · /hubs/*</dd>
              <dt>Owner-Only Actions</dt><dd>CLI logins, secrets, T2 step-up, kill switch, decision acceptance</dd>
              <dt>Checkpoints</dt><dd class="mono">Build 4m → Runner sync 4m → Canary k3s probe 2m → Promote 1m ✓</dd>
            </dl>
          </div>
        </section>
      `}
    `;
  }

  function getFooterSummary() {
    const tot = computeFleetTotals();
    return `Slots ${tot.slotsBusy}/${tot.slotsMax} · CPU ${tot.cpuAvg}% · Disk ${tot.diskPct}%`;
  }

  function bind(viewRoot, pState, render) {
    viewRoot.querySelectorAll('[data-ic-tab]').forEach(b => b.addEventListener('click', () => {
      cState.tab = b.dataset.icTab;
      render();
    }));
    viewRoot.querySelectorAll('[data-ic-sel-host]').forEach(tr => tr.addEventListener('click', () => {
      cState.selectedHostId = tr.dataset.icSelHost;
      render();
    }));
    viewRoot.querySelectorAll('[data-ic-win]').forEach(b => b.addEventListener('click', () => {
      cState.win = b.dataset.icWin;
      render();
    }));
    viewRoot.querySelectorAll('[data-ic-clear-toast]').forEach(b => b.addEventListener('click', () => {
      cState.toast = '';
      render();
    }));
    viewRoot.querySelectorAll('[data-ic-reprobe]').forEach(b => b.addEventListener('click', () => {
      FLEET_HOSTS.forEach(h => { h.heartbeat = 'Just now'; });
      cState.toast = 'All 5 hosts re-probed (WireGuard + k3s healthy).';
      render();
    }));
    const applyBtn = viewRoot.querySelector('#icApplyCapBtn');
    if (applyBtn) applyBtn.addEventListener('click', () => {
      const h = FLEET_HOSTS.find(x => x.id === cState.selectedHostId);
      if (!h) return;
      const slotsVal = parseInt(document.getElementById('icSlotsInp')?.value, 10);
      const loadVal = parseInt(document.getElementById('icLoadInp')?.value, 10);
      const rampVal = document.getElementById('icRampSel')?.value;
      if (slotsVal >= 1 && slotsVal <= 16) h.slotsMax = slotsVal;
      if (loadVal >= 50 && loadVal <= 95) h.targetLoad = loadVal;
      if (rampVal) h.ramp = rampVal;
      h.capVer += 1;
      h.appliedVer = h.capVer;
      cState.toast = `Updated ${h.name} runtime capacity → ${h.slotsMax} slots, ${h.targetLoad}% target load (policy v${h.capVer}).`;
      render();
    });
    viewRoot.querySelectorAll('[data-ic-gc]').forEach(b => b.addEventListener('click', () => {
      const h = FLEET_HOSTS.find(x => x.id === b.dataset.icGc);
      if (!h) return;
      const reclaimed = Math.max(4, Math.round(h.disk.worktrees * 0.35));
      if (!cState.gcDone[h.id]) {
        h.disk.worktrees = Math.max(2, h.disk.worktrees - reclaimed);
        h.findings = h.findings.filter(f => f.kind !== 'disk-warn');
        cState.gcDone[h.id] = true;
        cState.toast = `Reclaimed ${reclaimed} GB stale git worktrees & artifacts on ${h.name}.`;
        render();
      }
    }));
    viewRoot.querySelectorAll('[data-ic-toggle-adm]').forEach(b => b.addEventListener('click', () => {
      const h = FLEET_HOSTS.find(x => x.id === b.dataset.icToggleAdm);
      if (h) h.allowAllProjects = !h.allowAllProjects;
      render();
    }));
    viewRoot.querySelectorAll('[data-ic-upd-cli]').forEach(b => b.addEventListener('click', () => {
      const h = FLEET_HOSTS.find(x => x.id === b.dataset.icUpdCli);
      if (!h) return;
      h.clis.forEach(c => { c.ver = c.target; c.drift = false; });
      h.release = '9b9c53b6';
      h.drift = false;
      h.status = 'online';
      h.findings = [];
      cState.toast = `Updated CLIs and host release on ${h.name} to 9b9c53b6.`;
      render();
    }));
    viewRoot.querySelectorAll('[data-ic-fix-stall]').forEach(b => b.addEventListener('click', () => {
      const st = STALLS.find(x => x.id === b.dataset.icFixStall);
      if (st) { st.intervened = true; cState.toast = `Applied AI operator intervention to ${st.subject}.`; }
      render();
    }));
    viewRoot.querySelectorAll('[data-ic-undo-stall]').forEach(b => b.addEventListener('click', () => {
      const st = STALLS.find(x => x.id === b.dataset.icUndoStall);
      if (st) { st.intervened = false; cState.toast = `Reverted intervention on ${st.subject}.`; }
      render();
    }));
    const drill = viewRoot.querySelector('#icDrillBtn');
    if (drill) drill.addEventListener('click', () => {
      cState.lastDrill = '2.390 s (Verified just now ✓)';
      cState.toast = 'Off-host Postgres + ledger restore drill completed in 2.390 s.';
      render();
    });
  }

  window.STUDIO_INSTALLATION_COCKPIT = {
    render,
    bind,
    getFooterSummary,
  };
})();
