// ============================================================================
// Agent Studio — Inc 2 Multi-Host & k3s Operations Telemetry + SVG Chart Suite
// Replaces single-host text tiles with a 5-node cluster model (runner-01,
// runner-02, kori-gate 24c, k3s-node-01 Canary, review-executor-01) and 5 rich
// time-series SVG charts: CPU over time, Memory over time, Gateway/Latency
// (p50/p95 + Errors), Runner & k3s Pod Concurrency, and Host Resource Heatmap.
// ============================================================================
(function () {
  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  const HOSTS = [
    {
      id: 'runner-01', name: 'runner-01', role: 'Control + Coding', runtime: 'Docker Compose · Ubuntu 24.04',
      cores: 8, ramTotal: 32, diskPct: 24, slotsUsed: 2, slotsMax: 3, color: '#3b63d6', status: 'ok',
      workload: 'Task Server · AGT-4912', k3sMode: 'Control Plane',
      cpuSeries: [22, 24, 28, 31, 35, 33, 39, 44, 41, 36, 38, 42, 46, 40, 34, 32, 35, 38, 41, 39, 37, 36, 38, 38],
      memSeries: [11.2, 11.4, 11.8, 12.1, 12.6, 12.8, 13.4, 14.1, 13.9, 13.5, 13.8, 14.4, 15.1, 14.8, 14.2, 13.9, 14.0, 14.3, 14.6, 14.4, 14.2, 14.1, 14.2, 14.2],
    },
    {
      id: 'runner-02', name: 'runner-02', role: 'Coding Worker', runtime: 'Podman Rootless · Ubuntu 24.04',
      cores: 8, ramTotal: 32, diskPct: 31, slotsUsed: 2, slotsMax: 3, color: '#0d9488', status: 'ok',
      workload: 'LIVE: AGT-4778 · lint:structure', k3sMode: 'WireGuard Worker',
      cpuSeries: [18, 22, 30, 42, 51, 48, 55, 62, 58, 49, 44, 52, 64, 71, 66, 54, 48, 52, 59, 63, 61, 56, 53, 54],
      memSeries: [9.4, 10.1, 11.2, 13.4, 15.2, 15.8, 16.4, 17.8, 17.2, 16.0, 15.4, 16.8, 18.9, 20.4, 19.6, 17.8, 17.1, 17.5, 18.2, 19.0, 18.8, 18.4, 18.5, 18.6],
    },
    {
      id: 'kori-gate', name: 'kori-gate', role: 'Remote Gate VM (24c)', runtime: 'Docker VM · 3×6c Gate Slots',
      cores: 24, ramTotal: 48, diskPct: 46, slotsUsed: 2, slotsMax: 3, color: '#b05c0d', status: 'warn',
      workload: 'AGT-4966 timeout spike · AGT-4141', k3sMode: 'SSH Sharded Gate',
      cpuSeries: [28, 32, 36, 44, 52, 48, 62, 86, 94, 92, 68, 54, 49, 58, 72, 81, 64, 52, 48, 55, 62, 58, 54, 56],
      memSeries: [16.0, 16.8, 18.2, 20.4, 22.8, 22.0, 26.5, 36.2, 41.8, 40.4, 31.2, 24.8, 23.0, 25.4, 29.8, 33.6, 27.4, 24.0, 22.8, 24.2, 26.8, 25.6, 24.4, 24.8],
    },
    {
      id: 'k3s-node-01', name: 'k3s-node-01', role: 'k3s Job Canary', runtime: 'k3s v1.31 · KubernetesJobExecutor',
      cores: 8, ramTotal: 32, diskPct: 19, slotsUsed: 1, slotsMax: 4, color: '#7c3aed', status: 'ok',
      workload: 'Canary pod: agt-job-4141 (ns: studio-jobs)', k3sMode: 'Canary Active',
      cpuSeries: [10, 11, 14, 18, 24, 22, 19, 26, 32, 28, 24, 30, 36, 34, 28, 25, 22, 29, 35, 38, 33, 27, 24, 26],
      memSeries: [5.2, 5.4, 6.0, 6.8, 7.6, 7.4, 7.0, 8.2, 9.4, 8.8, 8.1, 9.0, 10.6, 10.2, 9.1, 8.6, 8.2, 9.3, 10.8, 11.4, 10.4, 9.2, 8.8, 9.0],
    },
    {
      id: 'review-exec', name: 'review-executor-01', role: 'Visual & Review', runtime: 'Podman · Chromium/Playwright',
      cores: 4, ramTotal: 16, diskPct: 22, slotsUsed: 0, slotsMax: 2, color: '#1d7a46', status: 'ok',
      workload: 'Idle · Last: AGT-4919 Light+Dark ✓', k3sMode: 'Read-only Ref',
      cpuSeries: [6, 8, 24, 38, 14, 8, 6, 12, 42, 34, 10, 8, 28, 46, 18, 8, 6, 10, 32, 26, 12, 8, 6, 7],
      memSeries: [3.1, 3.2, 5.8, 7.2, 4.1, 3.3, 3.1, 3.8, 7.6, 6.9, 3.5, 3.3, 6.1, 8.0, 4.4, 3.4, 3.2, 3.6, 6.4, 5.8, 3.8, 3.4, 3.3, 3.4],
    },
  ];

  // 24 time labels matching selected window
  function timeLabels(win) {
    if (win === '1h') return Array.from({ length: 24 }, (_, i) => `${String(Math.floor(i * 2.5)).padStart(2, '0')}m`);
    if (win === '6h') return Array.from({ length: 24 }, (_, i) => `-${(6 - i * 0.25).toFixed(0)}h`);
    if (win === '7d') return Array.from({ length: 24 }, (_, i) => `D${Math.floor(i / 3.5) + 1}`);
    return Array.from({ length: 24 }, (_, i) => `${String(i).padStart(2, '0')}:00`);
  }

  const GATEWAY_REQ = [42, 38, 45, 52, 61, 58, 74, 88, 96, 84, 72, 68, 79, 92, 86, 74, 65, 71, 83, 91, 85, 78, 74, 82];
  const GATEWAY_ERR = [0, 0, 0, 1, 0, 0, 2, 9, 14, 6, 1, 0, 1, 2, 1, 0, 0, 1, 1, 2, 1, 0, 0, 0];
  const LAT_P50     = [68, 70, 72, 76, 82, 79, 88, 112, 128, 108, 84, 78, 82, 94, 89, 81, 76, 79, 86, 92, 87, 82, 80, 84];
  const LAT_P95     = [142, 148, 155, 168, 184, 176, 210, 318, 392, 294, 198, 174, 188, 224, 206, 182, 165, 174, 196, 218, 204, 186, 179, 192];
  const SLOTS_CODE  = [2, 2, 3, 4, 4, 3, 4, 5, 5, 4, 3, 4, 5, 5, 4, 4, 3, 4, 4, 5, 4, 4, 4, 4];
  const SLOTS_GATE  = [1, 1, 1, 2, 2, 1, 2, 3, 3, 3, 2, 1, 2, 2, 3, 2, 1, 1, 2, 2, 2, 2, 2, 2];
  const SLOTS_K3S   = [0, 0, 1, 1, 1, 1, 1, 2, 2, 2, 1, 1, 2, 2, 1, 1, 1, 2, 2, 2, 1, 1, 1, 1];

  const DISK_IO     = [18, 22, 26, 34, 42, 38, 52, 84, 118, 96, 64, 48, 58, 74, 68, 56, 42, 48, 62, 78, 66, 52, 46, 54]; // MB/s
  const NET_MESH    = [14, 18, 24, 31, 38, 35, 48, 72, 94, 82, 54, 42, 51, 68, 61, 49, 38, 44, 58, 71, 62, 48, 41, 47]; // Mbps WireGuard
  const CODEX_BURN  = [110, 95, 88, 124, 158, 142, 184, 240, 268, 215, 176, 162, 198, 224, 212, 188, 154, 168, 204, 232, 214, 186, 172, 194]; // k tok/h
  const CLAUDE_BURN = [24, 22, 26, 32, 38, 36, 44, 62, 74, 68, 56, 52, 64, 78, 72, 66, 58, 62, 74, 82, 78, 72, 68, 76]; // k tok/h
  const CACHE_PCT   = [61, 63, 64, 62, 60, 65, 63, 58, 55, 59, 64, 67, 66, 63, 65, 68, 70, 69, 66, 64, 67, 69, 71, 70]; // %

  const K3S_PODS = [
    { pod: 'agt-job-4141',      ns: 'studio-jobs', task: 'AGT-4141', phase: 'Running',   node: 'k3s-node-01', grant: '4 half-cores', lease: 'f=18 · 4m left', ttl: '300s', clean: 'Pending',     mode: 'canary' },
    { pod: 'agt-job-4778-lint', ns: 'studio-jobs', task: 'AGT-4778', phase: 'Running',   node: 'k3s-node-01', grant: '2 half-cores', lease: 'f=22 · 9m left', ttl: '300s', clean: 'Pending',     mode: 'canary' },
    { pod: 'agt-job-4919-pw',   ns: 'studio-jobs', task: 'AGT-4919', phase: 'Succeeded', node: 'k3s-node-01', grant: '4 half-cores', lease: 'Released',       ttl: '300s', clean: 'Verified ✓', mode: 'canary' },
    { pod: 'agt-job-4966-gate', ns: 'studio-jobs', task: 'AGT-4966', phase: 'TimedOut',  node: 'k3s-node-01', grant: '6 half-cores', lease: 'Fenced f=14',    ttl: '300s', clean: 'Verified ✓', mode: 'shadow' },
  ];

  const ALERT_RULES = [
    { id: 'al-cpu',   sev: 'warn',   rule: 'kori-gate CPU > 80%',           current: '94% peak · 56% now', target: '< 80%',      chatKey: 'alert:al-cpu',   note: 'Backend fixture teardown spiked CPU across 3 shards' },
    { id: 'al-gate',  sev: 'danger', rule: 'Verification timeout > 600s',   current: '900s (AGT-4966)',    target: '< 600s',     chatKey: 'alert:al-gate',  note: 'Production release hold on e1aaf37af; DEC-51 open' },
    { id: 'al-quota', sev: 'warn',   rule: 'Codex weekly quota > 70%',      current: '73% (Warn)',         target: 'Fallback 85%', chatKey: 'alert:al-quota', note: 'Early warning threshold active under G4 @ v2' },
    { id: 'al-bkp',   sev: 'warn',   rule: 'Automated backups unscheduled', current: 'Manual only',        target: 'RPO ≤ 30m',  chatKey: 'alert:al-bkp',   note: 'Enable daily 02:00Z snapshot schedule in Recovery' },
    { id: 'al-drift', sev: 'info',   rule: 'Open cards on stale doc v3',    current: '2 cards drifting',   target: '0 stale',    chatKey: 'alert:al-drift', note: 'AGT-3383 & AGT-4779 still pinned to AGT-W3473@v3' },
  ];

  const oState = {
    hostId: 'all',    // all | runner-01 | runner-02 | kori-gate | k3s-node-01 | review-exec
    window: '24h',    // 1h | 6h | 24h | 7d
    cpuUnit: 'pct',   // pct | cores
    ackAlerts: {},
    mutedAlerts: {},
  };

  function visibleHosts() {
    return oState.hostId === 'all' ? HOSTS : HOSTS.filter(h => h.id === oState.hostId);
  }

  function miniSpark(series, maxV, color) {
    const W = 76, H = 22;
    const pts = series.map((v, i) => `${((i / (series.length - 1)) * W).toFixed(1)},${(H - (v / maxV) * (H - 3) - 1.5).toFixed(1)}`).join(' ');
    const area = `M0,${H} L${pts.replace(/ /g, ' L')} L${W},${H} Z`;
    return `<svg width="${W}" height="${H}" viewBox="0 0 ${W} ${H}" style="display:block;flex-shrink:0"><path d="${area}" fill="${color}" fill-opacity="0.16"/><polyline points="${pts}" fill="none" stroke="${color}" stroke-width="1.6" stroke-linejoin="round"/></svg>`;
  }

  // ==================== SHARED FILTER BAR ====================
  function renderOpsFilterBar() {
    return `
      <section class="ja-filter-bar" aria-label="Operations fleet and time filters" style="margin-bottom:12px">
        <div class="ja-filter-group">
          <span class="ja-filter-lbl">Host / Cluster</span>
          <div class="seg">
            <button type="button" class="${oState.hostId === 'all' ? 'active' : ''}" data-ops-set="hostId:all">All 5 Hosts</button>
            ${HOSTS.map(h => `<button type="button" class="${oState.hostId === h.id ? 'active' : ''}" data-ops-set="hostId:${h.id}"><span class="doc-type-dot" style="background:${h.color};display:inline-block;margin-right:4px"></span>${esc(h.name)}</button>`).join('')}
          </div>
        </div>
        <div class="ja-filter-group" style="margin-left:auto">
          <span class="ja-filter-lbl">Window</span>
          <div class="seg">
            ${['1h', '6h', '24h', '7d'].map(w => `<button type="button" class="${oState.window === w ? 'active' : ''}" data-ops-set="window:${w}">${w}</button>`).join('')}
          </div>
          <button type="button" class="pill-btn primary" data-chat-launch="ops:fleet" style="height:28px;font-size:11.5px;margin-left:6px">✦ Ask Ops Agent</button>
        </div>
      </section>
    `;
  }

  // ==================== CHART 1: MULTI-HOST CPU OVER TIME ====================
  function renderCpuTimeSeries(compact) {
    const hosts = visibleHosts();
    const labels = timeLabels(oState.window);
    const W = compact ? 920 : 940, H = compact ? 205 : 240;
    const padL = 44, padR = 16, padT = 26, padB = 30;
    const plotW = W - padL - padR, plotH = H - padT - padB;
    const xOf = i => padL + (i / 23) * plotW;
    const maxY = oState.cpuUnit === 'pct' ? 100 : Math.max(8, ...hosts.map(h => h.cores));
    const yOf = v => padT + plotH - (Math.min(v, maxY) / maxY) * plotH;

    const single = hosts.length === 1;
    const eventIdx = 8; // 08:00 / timeout spike on kori-gate

    return `
      <svg class="ja-svg" viewBox="0 0 ${W} ${H}" role="img" aria-label="CPU utilization over time across hosts">
        ${[0, 25, 50, 75, 100].map(f => {
          const val = Math.round((maxY * f) / 100);
          const y = yOf(val);
          return `<line x1="${padL}" y1="${y}" x2="${W - padR}" y2="${y}" class="ja-grid"/><text x="${padL - 6}" y="${y + 3}" text-anchor="end" class="ja-tick">${val}${oState.cpuUnit === 'pct' ? '%' : 'c'}</text>`;
        }).join('')}

        <!-- 80% Saturation Warning Line -->
        ${oState.cpuUnit === 'pct' ? `
          <line x1="${padL}" y1="${yOf(80)}" x2="${W - padR}" y2="${yOf(80)}" stroke="var(--state-warn)" stroke-width="1.2" stroke-dasharray="4 3"/>
          <text x="${W - padR - 4}" y="${yOf(80) - 4}" text-anchor="end" class="ja-tick" fill="var(--state-warn)">80% saturation guardrail</text>
        ` : ''}

        <!-- Incident Spike Annotation -->
        <line x1="${xOf(eventIdx)}" y1="${padT}" x2="${xOf(eventIdx)}" y2="${padT + plotH}" stroke="var(--state-danger)" stroke-width="1.2" stroke-dasharray="3 2"/>
        <rect x="${xOf(eventIdx) - 72}" y="3" width="144" height="17" rx="8.5" fill="var(--state-danger-bg)" stroke="var(--state-danger-border)"/>
        <text x="${xOf(eventIdx)}" y="14.5" text-anchor="middle" style="font-size:9.5px;font-weight:700;fill:var(--state-danger);font-family:var(--font-mono)">AGT-4966 gate spike</text>

        <!-- Series Lines & Soft Area -->
        ${hosts.map(h => {
          const vals = h.cpuSeries.map(p => oState.cpuUnit === 'pct' ? p : (p / 100) * h.cores);
          const line = vals.map((v, i) => `${i === 0 ? 'M' : 'L'}${xOf(i).toFixed(1)},${yOf(v).toFixed(1)}`).join(' ');
          const area = `${line} L${xOf(23).toFixed(1)},${padT + plotH} L${xOf(0).toFixed(1)},${padT + plotH} Z`;
          const latest = vals[vals.length - 1];
          const peak = Math.max(...vals);
          return `
            <path d="${area}" fill="${h.color}" fill-opacity="${single ? '0.18' : '0.07'}"/>
            <path d="${line}" fill="none" stroke="${h.color}" stroke-width="${single ? '2.6' : '2'}" stroke-linejoin="round" data-tip="${esc(h.name)} (${esc(h.role)}) | Now: ${latest.toFixed(1)}${oState.cpuUnit === 'pct' ? '%' : 'c'} · Peak: ${peak.toFixed(1)}${oState.cpuUnit === 'pct' ? '%' : 'c'} · ${h.cores} cores"/>
            <circle cx="${xOf(23)}" cy="${yOf(latest)}" r="3.5" fill="${h.color}" stroke="var(--bg-surface)" stroke-width="1.4" data-tip="${esc(h.name)} latest: ${latest.toFixed(1)}${oState.cpuUnit === 'pct' ? '%' : 'c'}"/>
          `;
        }).join('')}

        <!-- X Axis Labels -->
        ${[0, 4, 8, 12, 16, 20, 23].map(i => `<text x="${xOf(i)}" y="${H - 10}" text-anchor="middle" class="ja-tick">${labels[i]}</text>`).join('')}
      </svg>
    `;
  }

  // ==================== CHART 2: MEMORY OVER TIME (GiB) ====================
  function renderMemTimeSeries() {
    const hosts = visibleHosts();
    const labels = timeLabels(oState.window);
    const W = 540, H = 228;
    const padL = 44, padR = 14, padT = 22, padB = 30;
    const plotW = W - padL - padR, plotH = H - padT - padB;
    const xOf = i => padL + (i / 23) * plotW;

    const single = hosts.length === 1;
    const maxY = single ? hosts[0].ramTotal : Math.ceil(hosts.reduce((s, h) => s + h.ramTotal, 0) / 20) * 20;
    const yOf = v => padT + plotH - (Math.min(v, maxY) / maxY) * plotH;

    // Stacked cumulative memory across visible hosts (shows true cluster RAM footprint)
    const layers = [];
    let running = Array(24).fill(0);
    hosts.forEach(h => {
      const bot = [...running];
      const top = running.map((v, i) => v + h.memSeries[i]);
      layers.push({ h, bot, top });
      running = top;
    });

    const totalCap = hosts.reduce((s, h) => s + h.ramTotal, 0);
    const curUsed = running[23];

    return `
      <svg class="ja-svg" viewBox="0 0 ${W} ${H}" role="img" aria-label="Memory footprint over time in GiB">
        ${[0, 0.25, 0.5, 0.75, 1].map(f => {
          const val = Math.round(maxY * f);
          const y = yOf(val);
          return `<line x1="${padL}" y1="${y}" x2="${W - padR}" y2="${y}" class="ja-grid"/><text x="${padL - 6}" y="${y + 3}" text-anchor="end" class="ja-tick">${val}G</text>`;
        }).join('')}

        <!-- 85% OOM Guardrail -->
        <line x1="${padL}" y1="${yOf(totalCap * 0.85)}" x2="${W - padR}" y2="${yOf(totalCap * 0.85)}" stroke="var(--state-danger)" stroke-width="1.2" stroke-dasharray="4 3"/>
        <text x="${W - padR - 4}" y="${yOf(totalCap * 0.85) - 4}" text-anchor="end" class="ja-tick" fill="var(--state-danger)">85% OOM ceiling (${Math.round(totalCap * 0.85)} GiB)</text>

        <!-- Stacked Area Bands -->
        ${layers.map(({ h, bot, top }) => {
          const topP = top.map((v, i) => `${i === 0 ? 'M' : 'L'}${xOf(i).toFixed(1)},${yOf(v).toFixed(1)}`).join(' ');
          const botP = [...bot].reverse().map((v, ri) => `L${xOf(23 - ri).toFixed(1)},${yOf(v).toFixed(1)}`).join(' ');
          const cur = h.memSeries[23], peak = Math.max(...h.memSeries);
          return `
            <path d="${topP} ${botP} Z" fill="${h.color}" fill-opacity="0.28" stroke="${h.color}" stroke-width="1.3"
              data-tip="${esc(h.name)} RAM: ${cur.toFixed(1)} / ${h.ramTotal} GiB (${Math.round(cur / h.ramTotal * 100)}%) · Peak ${peak.toFixed(1)} GiB"/>
          `;
        }).join('')}

        <!-- Total Top Line -->
        <path d="${running.map((v, i) => `${i === 0 ? 'M' : 'L'}${xOf(i).toFixed(1)},${yOf(v).toFixed(1)}`).join(' ')}" fill="none" stroke="var(--fg-strong)" stroke-width="1.8"/>
        <text x="${W - padR - 4}" y="13" text-anchor="end" class="ja-num-strong">Now: ${curUsed.toFixed(1)} / ${totalCap} GiB (${Math.round(curUsed / totalCap * 100)}%)</text>

        ${[0, 6, 12, 18, 23].map(i => `<text x="${xOf(i)}" y="${H - 10}" text-anchor="middle" class="ja-tick">${labels[i]}</text>`).join('')}
      </svg>
    `;
  }

  // ==================== CHART 3: GATEWAY REQUESTS + p50/p95 LATENCY + ERRORS ====================
  function renderGatewayLatencyChart() {
    const labels = timeLabels(oState.window);
    const W = 540, H = 228;
    const padL = 42, padR = 42, padT = 24, padB = 30;
    const plotW = W - padL - padR, plotH = H - padT - padB;
    const xOf = i => padL + (i / 23) * plotW;
    const maxLat = 420;
    const yLat = ms => padT + plotH - (Math.min(ms, maxLat) / maxLat) * plotH;
    const maxReq = 110;
    const barW = Math.max(6, plotW / 24 - 4);

    const p50Path = LAT_P50.map((v, i) => `${i === 0 ? 'M' : 'L'}${xOf(i).toFixed(1)},${yLat(v).toFixed(1)}`).join(' ');
    const p95Path = LAT_P95.map((v, i) => `${i === 0 ? 'M' : 'L'}${xOf(i).toFixed(1)},${yLat(v).toFixed(1)}`).join(' ');

    return `
      <svg class="ja-svg" viewBox="0 0 ${W} ${H}" role="img" aria-label="Gateway requests, error spikes and p50/p95 latency">
        ${[0, 100, 200, 300, 400].map(ms => {
          const y = yLat(ms);
          return `<line x1="${padL}" y1="${y}" x2="${W - padR}" y2="${y}" class="ja-grid"/><text x="${padL - 5}" y="${y + 3}" text-anchor="end" class="ja-tick">${ms}ms</text>`;
        }).join('')}

        <!-- G6 120ms p50 SLO line -->
        <line x1="${padL}" y1="${yLat(120)}" x2="${W - padR}" y2="${yLat(120)}" stroke="var(--state-ok)" stroke-width="1.2" stroke-dasharray="3 3"/>
        <text x="${W - padR - 4}" y="${yLat(120) - 4}" text-anchor="end" class="ja-tick" fill="var(--state-ok)">G6 p50 target &lt; 120ms</text>

        <!-- Request Volume Bars + Error Overlay -->
        ${GATEWAY_REQ.map((req, i) => {
          const bh = (req / maxReq) * (plotH * 0.42);
          const errH = (GATEWAY_ERR[i] / 20) * (plotH * 0.35);
          const bx = xOf(i) - barW / 2;
          return `
            <rect x="${bx.toFixed(1)}" y="${(padT + plotH - bh).toFixed(1)}" width="${barW.toFixed(1)}" height="${bh.toFixed(1)}" rx="2" fill="var(--accent)" fill-opacity="0.22"
              data-tip="${labels[i]} | ${req} req · ${GATEWAY_ERR[i]} errors · p50: ${LAT_P50[i]}ms · p95: ${LAT_P95[i]}ms"/>
            ${GATEWAY_ERR[i] > 0 ? `<rect x="${bx.toFixed(1)}" y="${(padT + plotH - errH).toFixed(1)}" width="${barW.toFixed(1)}" height="${Math.max(3, errH).toFixed(1)}" rx="1.5" fill="var(--state-danger)" fill-opacity="0.82" data-tip="${labels[i]} | ${GATEWAY_ERR[i]} gateway errors during backend timeout window"/>` : ''}
          `;
        }).join('')}

        <!-- Latency Curves -->
        <path d="${p95Path}" fill="none" stroke="var(--state-warn)" stroke-width="1.8" stroke-dasharray="4 3"/>
        <path d="${p50Path}" fill="none" stroke="var(--accent)" stroke-width="2.3"/>

        <!-- Legend top -->
        <text x="${padL}" y="13" class="ja-tick" fill="var(--accent-strong)">— p50 (84ms)</text>
        <text x="${padL + 92}" y="13" class="ja-tick" fill="var(--state-warn)">--- p95 (192ms)</text>
        <text x="${padL + 190}" y="13" class="ja-tick" fill="var(--state-danger)">■ Errors (42)</text>

        ${[0, 6, 12, 18, 23].map(i => `<text x="${xOf(i)}" y="${H - 10}" text-anchor="middle" class="ja-tick">${labels[i]}</text>`).join('')}
      </svg>
    `;
  }

  // ==================== CHART 4: RUNNER SLOTS & k3s POD CONCURRENCY ====================
  function renderConcurrencyChart() {
    const labels = timeLabels(oState.window);
    const W = 540, H = 205;
    const padL = 38, padR = 14, padT = 22, padB = 30;
    const plotW = W - padL - padR, plotH = H - padT - padB;
    const xOf = i => padL + (i / 23) * plotW;
    const maxSlots = 15;
    const yOf = s => padT + plotH - (s / maxSlots) * plotH;

    const layers = [
      { label: 'Coding Slots (runner-01/02)', col: '#3b63d6', vals: SLOTS_CODE },
      { label: 'Gate Shards (kori-gate)', col: '#b05c0d', vals: SLOTS_GATE },
      { label: 'k3s Job Pods (k3s-node-01)', col: '#7c3aed', vals: SLOTS_K3S },
    ];
    let acc = Array(24).fill(0);
    const bands = layers.map(l => {
      const bot = [...acc];
      const top = acc.map((v, i) => v + l.vals[i]);
      acc = top;
      return { ...l, bot, top };
    });

    return `
      <svg class="ja-svg" viewBox="0 0 ${W} ${H}" role="img" aria-label="Active runner slots and k3s job pods over time">
        ${[0, 5, 10, 15].map(v => `<line x1="${padL}" y1="${yOf(v)}" x2="${W - padR}" y2="${yOf(v)}" class="ja-grid"/><text x="${padL - 6}" y="${yOf(v) + 3}" text-anchor="end" class="ja-tick">${v}</text>`).join('')}
        <line x1="${padL}" y1="${yOf(12)}" x2="${W - padR}" y2="${yOf(12)}" stroke="var(--border-strong)" stroke-width="1.2" stroke-dasharray="4 3"/>
        <text x="${W - padR - 4}" y="${yOf(12) - 4}" text-anchor="end" class="ja-tick">Cluster capacity: 12 slots</text>

        ${bands.map(b => {
          const topP = b.top.map((v, i) => `${i === 0 ? 'M' : 'L'}${xOf(i).toFixed(1)},${yOf(v).toFixed(1)}`).join(' ');
          const botP = [...b.bot].reverse().map((v, ri) => `L${xOf(23 - ri).toFixed(1)},${yOf(v).toFixed(1)}`).join(' ');
          return `<path d="${topP} ${botP} Z" fill="${b.col}" fill-opacity="0.34" stroke="${b.col}" stroke-width="1.4" data-tip="${esc(b.label)} · Now: ${b.vals[23]} active"/>`;
        }).join('')}

        <text x="${padL}" y="13" class="ja-tick" fill="#3b63d6">■ Coding</text>
        <text x="${padL + 66}" y="13" class="ja-tick" fill="#b05c0d">■ Gate Shards</text>
        <text x="${padL + 158}" y="13" class="ja-tick" fill="#7c3aed">■ k3s Canary Pods</text>

        ${[0, 6, 12, 18, 23].map(i => `<text x="${xOf(i)}" y="${H - 10}" text-anchor="middle" class="ja-tick">${labels[i]}</text>`).join('')}
      </svg>
    `;
  }

  // ==================== CHART 5: MULTI-HOST HEATMAP MATRIX ====================
  function renderHostHeatmap() {
    const heatCell = pct => {
      const tone = pct >= 80 ? 'var(--state-danger)' : pct >= 60 ? 'var(--state-warn)' : 'var(--state-ok)';
      const bg = pct >= 80 ? 'var(--state-danger-bg)' : pct >= 60 ? 'var(--state-warn-bg)' : 'var(--state-ok-bg)';
      return `style="background:${bg};color:${tone};font-weight:700;border-radius:4px;padding:3px 6px;display:inline-block;min-width:44px;text-align:center"`;
    };
    return `
      <table class="data-table ja-matrix">
        <thead><tr><th>Host</th><th>Role / Mode</th><th class="r">CPU</th><th class="r">RAM</th><th class="r">Disk</th><th class="r">Slots</th><th>Trend</th></tr></thead>
        <tbody>
          ${HOSTS.map(h => {
            const cpu = h.cpuSeries[23];
            const ramPct = Math.round((h.memSeries[23] / h.ramTotal) * 100);
            const sel = oState.hostId === h.id;
            return `
              <tr class="row-clickable ${sel ? 'ja-row-active' : ''}" data-ops-set="hostId:${sel ? 'all' : h.id}">
                <td><span class="doc-type-dot" style="background:${h.color};display:inline-block;margin-right:5px"></span><strong style="color:var(--fg-strong)">${esc(h.name)}</strong></td>
                <td><span class="badge ${h.id === 'k3s-node-01' ? 'info' : 'neutral'}" style="font-size:10px">${esc(h.k3sMode)}</span></td>
                <td class="r mono"><span ${heatCell(cpu)}>${cpu}%</span></td>
                <td class="r mono"><span ${heatCell(ramPct)}>${ramPct}%</span></td>
                <td class="r mono dim">${h.diskPct}%</td>
                <td class="r mono"><strong>${h.slotsUsed}/${h.slotsMax}</strong></td>
                <td>${miniSpark(h.cpuSeries, 100, h.color)}</td>
              </tr>`;
          }).join('')}
        </tbody>
      </table>
    `;
  }

  // ==================== OPERATIONS OVERVIEW (MULTI-HOST + LIVE GRAPHS) ====================
  function renderOpsOverview(pState) {
    const hosts = visibleHosts();
    const totalCores = hosts.reduce((s, h) => s + h.cores, 0);
    const usedCores = hosts.reduce((s, h) => s + (h.cpuSeries[23] / 100) * h.cores, 0);
    const totalRam = hosts.reduce((s, h) => s + h.ramTotal, 0);
    const usedRam = hosts.reduce((s, h) => s + h.memSeries[23], 0);
    const usedSlots = hosts.reduce((s, h) => s + h.slotsUsed, 0);
    const maxSlots = hosts.reduce((s, h) => s + h.slotsMax, 0);

    return `
      ${renderOpsFilterBar()}

      <!-- Fleet KPI Strip -->
      <section class="ja-kpi-grid" style="grid-template-columns:repeat(4,minmax(0,1fr));margin-bottom:12px">
        <div class="kpi-card">
          <div class="kpi-label">Cluster CPU (${hosts.length} host${hosts.length > 1 ? 's' : ''})</div>
          <div class="kpi-value">${usedCores.toFixed(1)} <span class="ja-kpi-unit">/ ${totalCores} cores</span></div>
          <div class="kpi-foot">${Math.round((usedCores / totalCores) * 100)}% fleet load · Peak 94% on kori-gate</div>
        </div>
        <div class="kpi-card">
          <div class="kpi-label">Cluster Memory</div>
          <div class="kpi-value">${usedRam.toFixed(1)} <span class="ja-kpi-unit">/ ${totalRam} GiB</span></div>
          <div class="kpi-foot">${Math.round((usedRam / totalRam) * 100)}% allocated · OOM ceiling 85%</div>
        </div>
        <div class="kpi-card">
          <div class="kpi-label">Execution &amp; k3s Capacity</div>
          <div class="kpi-value" style="color:var(--state-ok)">${usedSlots} <span class="ja-kpi-unit">/ ${maxSlots} slots</span></div>
          <div class="kpi-foot">2 live runs · k3s Job Executor: <strong>Canary</strong></div>
        </div>
        <div class="kpi-card">
          <div class="kpi-label">Gateway &amp; Recovery</div>
          <div class="kpi-value">1,280 <span class="ja-kpi-unit">req/h</span></div>
          <div class="kpi-foot">p50 <strong>84 ms</strong> · ${pState.backupScheduled ? 'Backups daily ✓' : '<span style="color:var(--state-warn)">Backup unscheduled</span>'}</div>
        </div>
      </section>

      <!-- 5-Host Cluster Fleet Cards (Click any machine to focus!) -->
      <div class="ops-fleet-grid">
        ${HOSTS.map(h => {
          const cpu = h.cpuSeries[23];
          const ram = h.memSeries[23];
          const ramPct = Math.round((ram / h.ramTotal) * 100);
          const isSel = oState.hostId === h.id;
          return `
            <article class="ops-host-card ${isSel ? 'selected' : ''}" data-ops-set="hostId:${isSel ? 'all' : h.id}">
              <div style="display:flex;align-items:center;justify-content:space-between;gap:6px">
                <span style="display:inline-flex;align-items:center;gap:5px;min-width:0">
                  <span class="dot ${h.status === 'warn' ? 'warn' : 'ok'}"></span>
                  <strong class="mono" style="font-size:12.5px;color:var(--fg-strong)">${esc(h.name)}</strong>
                </span>
                <span class="badge ${h.id === 'k3s-node-01' ? 'info' : h.status === 'warn' ? 'warn' : 'neutral'}" style="font-size:9.5px;height:17px">${esc(h.k3sMode)}</span>
              </div>
              <div class="dim" style="font-size:11px">${esc(h.role)} · ${h.cores}c / ${h.ramTotal}G</div>
              <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;margin:2px 0">
                <div style="flex:1;display:flex;flex-direction:column;gap:4px;font-size:10.5px" class="mono">
                  <div>CPU <strong>${cpu}%</strong> <div class="bar-track" style="height:4px;margin-top:2px"><div class="bar-fill" style="width:${cpu}%;background:${h.color}"></div></div></div>
                  <div>RAM <strong>${ram.toFixed(0)}/${h.ramTotal}G</strong> <div class="bar-track" style="height:4px;margin-top:2px"><div class="bar-fill ${ramPct > 75 ? 'warn' : ''}" style="width:${ramPct}%;background:${h.color};opacity:0.7"></div></div></div>
                </div>
                ${miniSpark(h.cpuSeries, 100, h.color)}
              </div>
              <div class="dim" style="font-size:10.5px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;border-top:1px solid var(--border-subtle);padding-top:4px">${esc(h.workload)}</div>
            </article>`;
        }).join('')}
      </div>

      <!-- Live CPU Over Time directly visible on Overview! -->
      <section class="panel">
        <div class="panel-head">
          <div>
            <h2 class="panel-title">CPU Utilization Over Time (${oState.window} · ${oState.hostId === 'all' ? 'All 5 Hosts' : esc(oState.hostId)})</h2>
            <span class="panel-sub">Shows real-time load curves across Docker, Podman &amp; k3s Canary nodes · Click any host card above to isolate</span>
          </div>
          <div style="display:flex;gap:6px;align-items:center">
            <div class="seg">
              <button type="button" class="${oState.cpuUnit === 'pct' ? 'active' : ''}" data-ops-set="cpuUnit:pct">%</button>
              <button type="button" class="${oState.cpuUnit === 'cores' ? 'active' : ''}" data-ops-set="cpuUnit:cores">Cores</button>
            </div>
            <button type="button" class="pill-btn primary" data-p-set="opsTab:monitoring" style="height:26px;font-size:11.5px">Full Monitoring Suite →</button>
          </div>
        </div>
        <div class="panel-body">
          ${renderCpuTimeSeries(true)}
        </div>
      </section>

      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">Active operational interventions</h2><span class="panel-sub">Production stays healthy on 9b9c53b6 while Staging holds e1aaf37af</span></div>
        <div class="panel-body">
          <div class="task-card" onclick="location.hash='#tasks/AGT-4966'">
            <div class="task-card-top"><span class="badge danger">Production release hold</span><span class="mono dim">kori-gate · e1aaf37af</span><span class="proj-tag" style="margin-left:auto">AGT-4966</span></div>
            <h3 class="task-title">Hold and reassess production release pending backend verification run</h3>
            <div class="dim" style="font-size:12px">Backend suite spiked kori-gate CPU to 94% / 41.8 GiB before hitting 900s cap. Click to inspect DEC-51.</div>
          </div>
        </div>
      </section>
      <div id="opsTooltip" class="ja-tooltip" hidden></div>
    `;
  }

  // ==================== CHART 6: DISK I/O & WIREGUARD MESH NETWORK OVER TIME ====================
  function renderDiskNetChart() {
    const labels = timeLabels(oState.window);
    const W = 540, H = 205;
    const padL = 42, padR = 14, padT = 22, padB = 30;
    const plotW = W - padL - padR, plotH = H - padT - padB;
    const xOf = i => padL + (i / 23) * plotW;
    const maxV = 130;
    const yOf = v => padT + plotH - (Math.min(v, maxV) / maxV) * plotH;

    const diskPath = DISK_IO.map((v, i) => `${i === 0 ? 'M' : 'L'}${xOf(i).toFixed(1)},${yOf(v).toFixed(1)}`).join(' ');
    const netPath  = NET_MESH.map((v, i) => `${i === 0 ? 'M' : 'L'}${xOf(i).toFixed(1)},${yOf(v).toFixed(1)}`).join(' ');
    const diskArea = `${diskPath} L${xOf(23).toFixed(1)},${padT + plotH} L${xOf(0).toFixed(1)},${padT + plotH} Z`;

    return `
      <svg class="ja-svg" viewBox="0 0 ${W} ${H}" role="img" aria-label="Disk I/O and WireGuard mesh network throughput over time">
        ${[0, 30, 60, 90, 120].map(v => `<line x1="${padL}" y1="${yOf(v)}" x2="${W - padR}" y2="${yOf(v)}" class="ja-grid"/><text x="${padL - 6}" y="${yOf(v) + 3}" text-anchor="end" class="ja-tick">${v}</text>`).join('')}
        <path d="${diskArea}" fill="#0d9488" fill-opacity="0.14"/>
        <path d="${diskPath}" fill="none" stroke="#0d9488" stroke-width="2.2" data-tip="Disk R/W (MB/s) · Now: ${DISK_IO[23]} MB/s · Peak: ${Math.max(...DISK_IO)} MB/s"/>
        <path d="${netPath}" fill="none" stroke="#3b63d6" stroke-width="2" stroke-dasharray="5 3" data-tip="WireGuard Mesh Rx/Tx (Mbps) · Now: ${NET_MESH[23]} Mbps · Peak: ${Math.max(...NET_MESH)} Mbps"/>
        ${DISK_IO.map((v, i) => i % 3 === 0 ? `<circle cx="${xOf(i)}" cy="${yOf(v)}" r="3" fill="#0d9488" data-tip="${labels[i]} | Disk: ${v} MB/s · WireGuard Mesh: ${NET_MESH[i]} Mbps"/>` : '').join('')}
        <text x="${padL}" y="13" class="ja-tick" fill="#0d9488">— Disk R/W (${DISK_IO[23]} MB/s)</text>
        <text x="${padL + 138}" y="13" class="ja-tick" fill="#3b63d6">--- WireGuard Mesh (${NET_MESH[23]} Mbps)</text>
        ${[0, 6, 12, 18, 23].map(i => `<text x="${xOf(i)}" y="${H - 10}" text-anchor="middle" class="ja-tick">${labels[i]}</text>`).join('')}
      </svg>
    `;
  }

  // ==================== CHART 7: PROVIDER API HEALTH, CACHE HIT & TOKEN BURN ====================
  function renderProviderBurnChart() {
    const labels = timeLabels(oState.window);
    const W = 540, H = 205;
    const padL = 44, padR = 38, padT = 22, padB = 30;
    const plotW = W - padL - padR, plotH = H - padT - padB;
    const xOf = i => padL + (i / 23) * plotW;
    const maxTok = 360;
    const yTok = v => padT + plotH - (Math.min(v, maxTok) / maxTok) * plotH;
    const yPct = p => padT + plotH - (Math.min(p, 100) / 100) * plotH;

    const barW = Math.max(5, plotW / 24 - 4);
    const cachePath = CACHE_PCT.map((p, i) => `${i === 0 ? 'M' : 'L'}${xOf(i).toFixed(1)},${yPct(p).toFixed(1)}`).join(' ');

    return `
      <svg class="ja-svg" viewBox="0 0 ${W} ${H}" role="img" aria-label="Provider token burn rate and prompt cache hit percentage">
        ${[0, 120, 240, 360].map(v => `<line x1="${padL}" y1="${yTok(v)}" x2="${W - padR}" y2="${yTok(v)}" class="ja-grid"/><text x="${padL - 5}" y="${yTok(v) + 3}" text-anchor="end" class="ja-tick">${v}k</text>`).join('')}
        ${[0, 50, 100].map(p => `<text x="${W - padR + 5}" y="${yPct(p) + 3}" text-anchor="start" class="ja-tick">${p}%</text>`).join('')}

        ${CODEX_BURN.map((cb, i) => {
          const cl = CLAUDE_BURN[i];
          const bx = xOf(i) - barW / 2;
          const hCodex = (cb / maxTok) * plotH;
          const hClaude = (cl / maxTok) * plotH;
          return `
            <rect x="${bx.toFixed(1)}" y="${(padT + plotH - hCodex).toFixed(1)}" width="${barW.toFixed(1)}" height="${hCodex.toFixed(1)}" rx="1.5" fill="var(--accent)" fill-opacity="0.34"
              data-tip="${labels[i]} | Codex: ${cb}k tok/h · Claude: ${cl}k tok/h · Cache hit: ${CACHE_PCT[i]}%"/>
            <rect x="${bx.toFixed(1)}" y="${(padT + plotH - hCodex - hClaude).toFixed(1)}" width="${barW.toFixed(1)}" height="${hClaude.toFixed(1)}" rx="1.5" fill="#1d7a46" fill-opacity="0.48"
              data-tip="${labels[i]} | Claude fallback: ${cl}k tok/h (23% weekly)"/>
          `;
        }).join('')}

        <path d="${cachePath}" fill="none" stroke="var(--state-ok)" stroke-width="2.1"/>
        <text x="${padL}" y="13" class="ja-tick" fill="var(--accent-strong)">■ Codex (73% wk)</text>
        <text x="${padL + 105}" y="13" class="ja-tick" fill="#1d7a46">■ Claude (23% wk)</text>
        <text x="${padL + 210}" y="13" class="ja-tick" fill="var(--state-ok)">— Cache hit (${CACHE_PCT[23]}%)</text>
        ${[0, 6, 12, 18, 23].map(i => `<text x="${xOf(i)}" y="${H - 10}" text-anchor="middle" class="ja-tick">${labels[i]}</text>`).join('')}
      </svg>
    `;
  }

  // ==================== PANEL 8: k3s WORK-CONTAINER POD MONITOR ====================
  function renderK3sPodsPanel() {
    return `
      <table class="data-table">
        <thead><tr><th>Pod (<code>ns: studio-jobs</code>)</th><th>Card</th><th>Phase</th><th>Grant</th><th>Lease / Fence</th><th>Cleanup</th></tr></thead>
        <tbody>
          ${K3S_PODS.map(p => `
            <tr class="row-clickable" onclick="location.hash='#tasks/${esc(p.task)}'">
              <td class="mono"><strong>${esc(p.pod)}</strong><div class="dim" style="font-size:10.5px">${esc(p.node)} · ${esc(p.mode)}</div></td>
              <td class="mono"><a href="#tasks/${esc(p.task)}" style="color:var(--accent-strong);font-weight:700;text-decoration:none">${esc(p.task)}</a></td>
              <td><span class="badge ${p.phase === 'Running' ? 'info' : p.phase === 'Succeeded' ? 'ok' : 'danger'}">${p.phase === 'Running' ? '<span class="live-beacon"></span>' : ''}${esc(p.phase)}</span></td>
              <td class="mono dim">${esc(p.grant)}</td>
              <td class="mono dim">${esc(p.lease)}</td>
              <td><span class="badge ${p.clean.includes('Verified') ? 'ok' : 'neutral'}">${esc(p.clean)}</span></td>
            </tr>
          `).join('')}
        </tbody>
      </table>
    `;
  }

  // ==================== PANEL 9: INTERACTIVE ALERT RULES & CHAT INVESTIGATION ====================
  function renderAlertRulesPanel() {
    return `
      <div style="display:flex;flex-direction:column;gap:7px">
        ${ALERT_RULES.map(a => {
          const acked = !!oState.ackAlerts[a.id];
          const muted = !!oState.mutedAlerts[a.id];
          return `
            <div class="doc-reader-row" style="padding:8px 10px;align-items:center;flex-wrap:wrap">
              <div style="min-width:210px;flex:1">
                <div style="display:flex;align-items:center;gap:6px;margin-bottom:2px">
                  <span class="badge ${acked ? 'ok' : muted ? 'neutral' : a.sev}" style="height:18px;font-size:10px">${acked ? 'Ack ✓' : muted ? 'Muted 1h' : 'Firing'}</span>
                  <strong style="color:var(--fg-strong);font-size:12.5px">${esc(a.rule)}</strong>
                </div>
                <div class="mono dim" style="font-size:11px">Now: <strong>${esc(a.current)}</strong> · Target: ${esc(a.target)} — ${esc(a.note)}</div>
              </div>
              <div style="display:flex;gap:5px;flex-wrap:wrap">
                <button type="button" class="pill-btn" data-ops-ack-alert="${esc(a.id)}" style="height:24px;font-size:11px">${acked ? 'Acked' : 'Ack'}</button>
                <button type="button" class="pill-btn" data-ops-mute-alert="${esc(a.id)}" style="height:24px;font-size:11px">${muted ? 'Unmute' : 'Mute 1h'}</button>
                <button type="button" class="pill-btn primary" data-chat-launch="${esc(a.chatKey)}" style="height:24px;font-size:11px">Investigate in Chat →</button>
              </div>
            </div>`;
        }).join('')}
      </div>
    `;
  }

  // ==================== OPERATIONS MONITORING (EXPANDED 9-PANEL VISUAL SUITE) ====================
  function renderOpsMonitoring() {
    return `
      ${renderOpsFilterBar()}

      <!-- Row 1: Hero Chart 1 — Multi-Host CPU Over Time -->
      <section class="panel">
        <div class="panel-head">
          <div>
            <h2 class="panel-title">CPU Utilization Over Time (${oState.window} · ${oState.hostId === 'all' ? 'All 5 Cluster Hosts' : esc(oState.hostId)})</h2>
            <span class="panel-sub">Hover any curve for live host peak &amp; core readout · Correlated against AGT-4966 gate timeout spike</span>
          </div>
          <div class="seg">
            <button type="button" class="${oState.cpuUnit === 'pct' ? 'active' : ''}" data-ops-set="cpuUnit:pct">% Utilization</button>
            <button type="button" class="${oState.cpuUnit === 'cores' ? 'active' : ''}" data-ops-set="cpuUnit:cores">Active Cores</button>
          </div>
        </div>
        <div class="panel-body">
          <div style="display:flex;flex-wrap:wrap;gap:12px;margin-bottom:6px;font-size:11.5px">
            ${visibleHosts().map(h => `<span style="display:inline-flex;align-items:center;gap:5px"><span class="doc-type-dot" style="background:${h.color}"></span><strong>${esc(h.name)}</strong> <span class="mono dim">${h.cpuSeries[23]}%</span></span>`).join('')}
          </div>
          ${renderCpuTimeSeries(false)}
        </div>
      </section>

      <!-- Row 2: Stacked Memory Over Time | Gateway Throughput & p50/p95 Latency -->
      <div class="two-col" style="margin-bottom:14px">
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div><h2 class="panel-title">Memory Footprint Over Time (GiB)</h2><span class="panel-sub">Stacked RAM across selected hosts vs 85% OOM guardrail</span></div>
          </div>
          <div class="panel-body">${renderMemTimeSeries()}</div>
        </section>

        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div><h2 class="panel-title">Gateway Throughput, Errors &amp; Latency (p50 / p95)</h2><span class="panel-sub">Requests/bucket + red error spikes + G6 120ms target</span></div>
          </div>
          <div class="panel-body">${renderGatewayLatencyChart()}</div>
        </section>
      </div>

      <!-- Row 3: Runner & k3s Pod Concurrency | Fleet Resource Heatmap -->
      <div class="two-col" style="margin-bottom:14px">
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div><h2 class="panel-title">Runner Slots &amp; k3s Job Pod Concurrency</h2><span class="panel-sub">Coding slots, kori-gate shards &amp; KubernetesJobExecutor Canary pods</span></div>
          </div>
          <div class="panel-body">${renderConcurrencyChart()}</div>
        </section>

        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div><h2 class="panel-title">Fleet Resource Heatmap (Click host to filter)</h2><span class="panel-sub">Live CPU, RAM, Disk, Slots &amp; sparkline across all 5 machines</span></div>
          </div>
          <div style="overflow-x:auto">${renderHostHeatmap()}</div>
        </section>
      </div>

      <!-- Row 4: Disk I/O & WireGuard Mesh | Provider API Health & Token Burn -->
      <div class="two-col" style="margin-bottom:14px">
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div><h2 class="panel-title">Disk I/O &amp; WireGuard Mesh Throughput</h2><span class="panel-sub">Container worktree R/W MB/s + encrypted host mesh Mbps</span></div>
          </div>
          <div class="panel-body">${renderDiskNetChart()}</div>
        </section>

        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div><h2 class="panel-title">Provider API Health, Cache Hit &amp; Token Burn</h2><span class="panel-sub">Hourly Codex vs Claude burn + G4 @ v2 fallback at 85%</span></div>
          </div>
          <div class="panel-body">${renderProviderBurnChart()}</div>
        </section>
      </div>

      <!-- Row 5: k3s Pods (studio-jobs) | Interactive Alert Rules -->
      <div class="two-col">
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div><h2 class="panel-title">k3s Cluster &amp; Work-Container Pods (ns: studio-jobs)</h2><span class="panel-sub">Live KubernetesJobExecutor leases, fences, TTL &amp; cleanup receipts</span></div>
            <button type="button" class="pill-btn" data-chat-launch="ops:k3s" style="height:24px;font-size:11px">Ask Ops Agent →</button>
          </div>
          <div style="overflow-x:auto">${renderK3sPodsPanel()}</div>
        </section>

        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div><h2 class="panel-title">Active Alert Rules &amp; Guardrail Thresholds</h2><span class="panel-sub">Acknowledge, mute, or jump straight into Agent Chat to resolve</span></div>
          </div>
          <div class="panel-body">${renderAlertRulesPanel()}</div>
        </section>
      </div>
      <div id="opsTooltip" class="ja-tooltip" hidden></div>
    `;
  }

  // ==================== OPERATIONS TOPOLOGY (MULTI-HOST + k3s TARGET ARCHITECTURE) ====================
  function renderOpsTopology() {
    return `
      <section class="panel">
        <div class="panel-head">
          <div><h2 class="panel-title">Distributed Multi-Host &amp; k3s Target Topology (ADR-0078)</h2><span class="panel-sub">Control Plane (One-box Docker → Distributed) + Outbound WireGuard Workers + k3s KubernetesJobExecutor (Canary)</span></div>
          <span class="badge info">k3s Job Mode: Canary</span>
        </div>
        <div class="panel-body">
          <svg viewBox="0 0 900 285" style="width:100%;height:auto;display:block" role="img" aria-label="Multi-host and k3s architecture topology">
            <!-- Links -->
            <line x1="140" y1="142" x2="215" y2="142" stroke="var(--border-strong)" stroke-width="2"/>
            <line x1="405" y1="115" x2="475" y2="85" stroke="var(--border-strong)" stroke-width="1.8"/>
            <line x1="405" y1="168" x2="475" y2="195" stroke="var(--border-strong)" stroke-width="1.8"/>
            <line x1="635" y1="142" x2="695" y2="34" stroke="#3b63d6" stroke-width="1.7" stroke-dasharray="4 3"/>
            <line x1="635" y1="142" x2="695" y2="88" stroke="#0d9488" stroke-width="1.7" stroke-dasharray="4 3"/>
            <line x1="635" y1="142" x2="695" y2="142" stroke="#b05c0d" stroke-width="1.7" stroke-dasharray="4 3"/>
            <line x1="635" y1="142" x2="695" y2="196" stroke="#7c3aed" stroke-width="2" stroke-dasharray="4 3"/>
            <line x1="635" y1="142" x2="695" y2="250" stroke="#1d7a46" stroke-width="1.7" stroke-dasharray="4 3"/>

            <!-- Ingress -->
            <rect x="14" y="106" width="126" height="72" rx="8" fill="var(--bg-subtle)" stroke="var(--border-strong)" stroke-width="1.4"/>
            <text x="77" y="132" text-anchor="middle" style="font-size:12px;font-weight:700;fill:var(--fg-strong)">Studio + BFF</text>
            <text x="77" y="150" text-anchor="middle" style="font-size:10px;fill:var(--fg-dim);font-family:var(--font-mono)">HTTPS / TLS</text>
            <text x="77" y="166" text-anchor="middle" style="font-size:9.5px;fill:var(--fg-faint)">studio.example.com</text>

            <!-- Control Plane -->
            <rect x="215" y="96" width="190" height="92" rx="9" fill="var(--accent-soft)" stroke="var(--accent)" stroke-width="2"/>
            <text x="310" y="122" text-anchor="middle" style="font-size:13px;font-weight:750;fill:var(--fg-strong)">Task Server</text>
            <text x="310" y="140" text-anchor="middle" style="font-size:10.5px;fill:var(--accent-strong);font-family:var(--font-mono)">Durable Authority · Leases</text>
            <text x="310" y="158" text-anchor="middle" style="font-size:10px;fill:var(--fg-dim)">SQLite/PG + Artifact Registry</text>
            <text x="310" y="174" text-anchor="middle" style="font-size:9.5px;fill:var(--fg-faint)">Permits · Version Ledger</text>

            <!-- Orchestrator & Ops Broker -->
            <rect x="475" y="48" width="160" height="70" rx="8" fill="var(--bg-subtle)" stroke="var(--border-strong)" stroke-width="1.4"/>
            <text x="555" y="74" text-anchor="middle" style="font-size:12px;font-weight:700;fill:var(--fg-strong)">Orchestrator Engine</text>
            <text x="555" y="92" text-anchor="middle" style="font-size:10px;fill:var(--fg-dim);font-family:var(--font-mono)">2× Stateless Deciders</text>
            <text x="555" y="107" text-anchor="middle" style="font-size:9.5px;fill:var(--fg-faint)">Pure transition intents</text>

            <rect x="475" y="160" width="160" height="70" rx="8" fill="var(--bg-subtle)" stroke="var(--border-strong)" stroke-width="1.4"/>
            <text x="555" y="186" text-anchor="middle" style="font-size:12px;font-weight:700;fill:var(--fg-strong)">Operations Broker</text>
            <text x="555" y="204" text-anchor="middle" style="font-size:10px;fill:var(--fg-dim);font-family:var(--font-mono)">Outbound Host Agents</text>
            <text x="555" y="219" text-anchor="middle" style="font-size:9.5px;fill:var(--fg-faint)">WireGuard private mesh</text>

            <!-- 5 Multi-Host / k3s Fleet Nodes -->
            ${HOSTS.map((h, i) => {
              const y = 12 + i * 54;
              return `
                <g style="cursor:pointer" data-ops-jump-host="${h.id}">
                  <rect x="695" y="${y}" width="192" height="44" rx="7" fill="var(--bg-surface)" stroke="${h.color}" stroke-width="1.6"/>
                  <text x="706" y="${y + 18}" style="font-size:11.5px;font-weight:700;fill:var(--fg-strong);font-family:var(--font-mono)">${esc(h.name)} · ${h.cpuSeries[23]}%</text>
                  <text x="706" y="${y + 34}" style="font-size:10px;fill:var(--fg-dim)">${esc(h.role)} (${h.slotsUsed}/${h.slotsMax})</text>
                </g>`;
            }).join('')}
          </svg>
        </div>
      </section>

      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">k3s &amp; Kubernetes Rollout Status (Verified in Repository)</h2><span class="badge info">KubernetesJobExecutor + KubernetesDeployAdapter</span></div>
        <div class="panel-body two-col" style="font-size:12.5px">
          <div>
            <strong style="display:block;margin-bottom:4px;color:var(--fg-strong)">Work Containers on k3s (<code>KubernetesJobExecutor</code>)</strong>
            <p class="dim" style="margin:0">Already implemented in <code>runner/WorkContainers/KubernetesJobExecutor.cs</code> with modes <code>off | shadow | canary</code>, per-job half-core grants, lease fencing, finished-job TTL, and cleanup verification.</p>
          </div>
          <div>
            <strong style="display:block;margin-bottom:4px;color:var(--fg-strong)">Deployments &amp; Control Plane (ADR-0078)</strong>
            <p class="dim" style="margin:0"><code>KubernetesDeployAdapter</code> ships verified Helm/YAML manifests by digest. Control Plane standard is One-box Docker → Distributed across WireGuard, with k3s serving as the scalable container/job execution target.</p>
          </div>
        </div>
      </section>
    `;
  }

  function bindOpsTelemetry(viewRoot, render, setOpsTab) {
    viewRoot.querySelectorAll('[data-ops-set]').forEach(el => el.addEventListener('click', () => {
      const [k, v] = el.dataset.opsSet.split(':');
      oState[k] = v;
      render();
    }));
    viewRoot.querySelectorAll('[data-ops-jump-host]').forEach(el => el.addEventListener('click', () => {
      oState.hostId = el.dataset.opsJumpHost;
      if (setOpsTab) setOpsTab('monitoring');
      render();
    }));
    viewRoot.querySelectorAll('[data-ops-ack-alert]').forEach(b => b.addEventListener('click', () => {
      const id = b.dataset.opsAckAlert;
      oState.ackAlerts[id] = !oState.ackAlerts[id];
      render();
    }));
    viewRoot.querySelectorAll('[data-ops-mute-alert]').forEach(b => b.addEventListener('click', () => {
      const id = b.dataset.opsMuteAlert;
      oState.mutedAlerts[id] = !oState.mutedAlerts[id];
      render();
    }));
    const tipEl = viewRoot.querySelector('#opsTooltip');
    if (tipEl) {
      viewRoot.querySelectorAll('[data-tip]').forEach(node => {
        node.addEventListener('mouseenter', e => {
          tipEl.textContent = node.getAttribute('data-tip');
          tipEl.hidden = false;
          tipEl.style.left = `${Math.min(window.innerWidth - 320, e.clientX + 14)}px`;
          tipEl.style.top = `${Math.max(12, e.clientY - 38)}px`;
        });
        node.addEventListener('mousemove', e => {
          tipEl.style.left = `${Math.min(window.innerWidth - 320, e.clientX + 14)}px`;
          tipEl.style.top = `${Math.max(12, e.clientY - 38)}px`;
        });
        node.addEventListener('mouseleave', () => { tipEl.hidden = true; });
      });
    }
  }

  window.STUDIO_OPS_TELEMETRY = {
    HOSTS,
    ALERT_RULES,
    renderOverview: renderOpsOverview,
    renderMonitoring: renderOpsMonitoring,
    renderTopology: renderOpsTopology,
    bind: bindOpsTelemetry,
  };
})();
