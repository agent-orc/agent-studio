// ============================================================================
// Agent Studio — Inc 2 Population-Scale Task Journey Analytics & SVG Charting
// Deterministic 684-card population model + live quantile engine + 5 interactive
// SVG charts (Stage Box-Whisker, Distribution+KDE, Flow Sankey, Daily IQR Trend
// with CH-AGT-24..14 markers, Active-vs-Wait Scatter, and Segment Heatmap Matrix).
// Zero external dependencies; 100% theme-aware via Studio CSS custom properties.
// ============================================================================
(function () {
  const STAGES = [
    { id: 'intake',  label: 'Intake & Brief',     short: 'Intake',  color: '#6366f1', activeColor: '#4f46e5', desc: 'Triage, brief check (prompt-brief-check) & scope binding' },
    { id: 'queue',   label: 'Ready Queue',        short: 'Queue',   color: '#94a3b8', activeColor: '#64748b', desc: 'Dependency wait, runner admission & quota windows (G4)' },
    { id: 'exec',    label: 'Agent Execution',    short: 'Execute', color: '#3b63d6', activeColor: '#2563eb', desc: 'Autonomous implementation runs & context enrichment' },
    { id: 'verify',  label: 'Auto Verification',  short: 'Verify',  color: '#0d9488', activeColor: '#0f766e', desc: 'Remote build, lint, test suite & semantic review checks' },
    { id: 'review',  label: 'Human Review',       short: 'Review',  color: '#b05c0d', activeColor: '#c2410c', desc: 'Quinn (Quality lead) gate (CH-AGT-28) & owner acceptance queue' },
    { id: 'release', label: 'Merge & Release',    short: 'Release', color: '#1d7a46', activeColor: '#15803d', desc: 'Integration gate, release promotion & board closure' },
  ];

  const DAYS = ['01 Dec', '02 Dec', '03 Dec', '04 Dec', '05 Dec', '06 Dec', '07 Dec', '08 Dec', '09 Dec', '10 Dec', '11 Dec'];
  const CHANGE_MARKERS = [
    { dayIdx: 6, id: 'CH-AGT-24', label: 'CH-AGT-24 · Team v4', tone: 'warn', desc: 'Added Ellis (Organisation); separated Second opinion' },
    { dayIdx: 7, id: 'CH-AGT-25', label: 'CH-AGT-25 · Brief v7',    tone: 'ok',   desc: 'Pre-Ready dependency check (-79% reverted picks)' },
    { dayIdx: 8, id: 'CH-AGT-27', label: 'CH-AGT-27 · G4 v2',       tone: 'ok',   desc: 'Codex fallback 90%→85% (-68% quota stalls)' },
    { dayIdx: 9, id: 'CH-AGT-28', label: 'CH-AGT-28 · Quality v3',  tone: 'warn', desc: 'Visual proof gate (-80% false passes, +47% review wait)' },
  ];

  const PROJECTS = ['AGT', 'TE', 'QS', 'CAR'];
  const MODELS = ['gpt-6.2-sol', 'gpt-6.2-mini', 'claude-sonnet-5-5', 'claude-opus-5-5'];

  // Deterministic PRNG (Mulberry32) so cohort numbers are stable & reproducible
  function mulberry32(seed) {
    let a = seed >>> 0;
    return function () {
      a |= 0; a = (a + 0x6D2B79F5) | 0;
      let t = Math.imul(a ^ (a >>> 15), 1 | a);
      t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
      return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
  }

  function logNormal(rng, mu, sigma) {
    const u1 = Math.max(1e-7, rng());
    const u2 = rng();
    const z = Math.sqrt(-2 * Math.log(u1)) * Math.cos(2 * Math.PI * u2);
    return Math.exp(mu + sigma * z);
  }

  function clamp(v, lo, hi) { return Math.max(lo, Math.min(hi, v)); }
  function round1(v) { return Math.round(v * 10) / 10; }

  // Build exact 684 recorded journeys matching R3 totals:
  // 590 Deployment, 60 Planning, 33 Testing, 1 Board closure => 684 total
  function buildPopulation() {
    const rng = mulberry32(20261211);
    const items = [];

    // Named real board/journey records first so they appear organically in traces & scatter
    const namedSeeds = [
      { key: 'AGT-4894', title: 'Operator CLI board working-set commands and exit contract', project: 'AGT', model: 'gpt-6.2-sol', phase: 'Deployment', status: 'Production', dayIdx: 8, isBoardTask: false },
      { key: 'AGT-4881', title: 'Preserve inline citations in original document paragraphs and tables', project: 'AGT', model: 'gpt-6.2-sol', phase: 'Deployment', status: 'Production', dayIdx: 7, isBoardTask: false },
      { key: 'AGT-4862', title: 'Hourly token usage rollups by workspace and provider tier', project: 'AGT', model: 'claude-sonnet-5-5', phase: 'Deployment', status: 'Production', dayIdx: 4, isBoardTask: false },
      { key: 'AGT-4847', title: 'Enforce R9 single lane-presentation source in lint:structure', project: 'AGT', model: 'gpt-6.2-mini', phase: 'Deployment', status: 'Production', dayIdx: 8, isBoardTask: false },
      { key: 'AGT-4919', title: 'Department reports with weekly trends', project: 'AGT', model: 'gpt-6.2-sol', phase: 'Testing', status: 'Human review', dayIdx: 10, isBoardTask: true },
      { key: 'AGT-4966', title: 'Repair the backend verification run', project: 'AGT', model: 'gpt-6.2-sol', phase: 'Testing', status: 'Escalated', dayIdx: 10, escalated: true, hadRetry: true, isBoardTask: true },
      { key: 'AGT-3384', title: 'SM-13 · Customer isolation and verified releases', project: 'AGT', model: 'gpt-6.2-sol', phase: 'Planning', status: 'Ready', dayIdx: 9, isBoardTask: true },
      { key: 'SPA-86',    title: 'Backfill missing hourly quota snapshots during runner restart window', project: 'TE', model: 'claude-opus-5-5', phase: 'Testing', status: 'Escalated', dayIdx: 10, escalated: true, hadFollowup: true, isBoardTask: true },
      { key: 'AGT-4778', title: 'Lineage and Related panel on document, card, goal and persona pages', project: 'AGT', model: 'gpt-6.2-sol', phase: 'Testing', status: 'In progress', dayIdx: 9, isBoardTask: true },
      { key: 'AGT-4141', title: 'Enforce clean merge gate verification receipts on integration branch', project: 'AGT', model: 'gpt-6.2-sol', phase: 'Testing', status: 'In progress', dayIdx: 9, isBoardTask: true },
      { key: 'AGT-4912', title: 'Consolidate runner worktree cleanup on aborted verification steps', project: 'AGT', model: 'gpt-6.2-mini', phase: 'Deployment', status: 'In integration', dayIdx: 9, isBoardTask: true },
      { key: 'SPB-121',   title: 'Semantic review verdict citations with line-anchored excerpts', project: 'QS', model: 'claude-sonnet-5-5', phase: 'Testing', status: 'Human review', dayIdx: 10, isBoardTask: true },
    ];

    const titleTemplates = [
      'Normalize queue admission telemetry for workspace scope',
      'Add version-pin drift guard on document handoff cards',
      'Stabilize playwright dark-theme contrast verification step',
      'Deduplicate retry logs in remote verification runner',
      'Expose median cycle-time percentiles in operator export',
      'Tighten schema validation on prompt-brief-check intake',
      'Route saturated Codex bursts to Claude fallback pool',
      'Capture line-anchored evidence receipts for semantic review',
      'Preserve immutable decision links across doc revisions',
      'Compress runner artifact snapshots before archive upload',
      'Track per-decision token spend for team members',
      'Prevent stale team member bindings on queued follow-up cards',
      'Align lane badge tokens across taskboard and journey views',
      'Cache hourly provider quota snapshots during restart window',
      'Surface dependency blockers directly on ready-lane cards',
      'Validate merge-gate exit codes on isolated build containers',
    ];

    // Phase allocation matching exact R3 sums: 590 Deployment, 60 Planning, 33 Testing, 1 Board closure
    const phasePool = [];
    for (let i = 0; i < 590; i++) phasePool.push('Deployment');
    for (let i = 0; i < 60; i++) phasePool.push('Planning');
    for (let i = 0; i < 33; i++) phasePool.push('Testing');
    phasePool.push('Board closure');

    // Reserve counts already consumed by namedSeeds
    const usedPhase = { Deployment: 0, Planning: 0, Testing: 0, 'Board closure': 0 };
    namedSeeds.forEach(s => { usedPhase[s.phase] = (usedPhase[s.phase] || 0) + 1; });

    const remainingPhases = [];
    Object.entries({ Deployment: 590, Planning: 60, Testing: 33, 'Board closure': 1 }).forEach(([ph, target]) => {
      const rem = target - (usedPhase[ph] || 0);
      for (let i = 0; i < rem; i++) remainingPhases.push(ph);
    });

    // Shuffle remaining phases deterministically
    for (let i = remainingPhases.length - 1; i > 0; i--) {
      const j = Math.floor(rng() * (i + 1));
      [remainingPhases[i], remainingPhases[j]] = [remainingPhases[j], remainingPhases[i]];
    }

    const total = 684;
    for (let i = 0; i < total; i++) {
      const seed = i < namedSeeds.length ? namedSeeds[i] : null;
      const phase = seed ? seed.phase : remainingPhases[i - namedSeeds.length];

      // Pick project
      const pRoll = rng();
      const project = seed ? seed.project : (pRoll < 0.61 ? 'AGT' : pRoll < 0.77 ? 'TE' : pRoll < 0.89 ? 'QS' : 'CAR');

      // Pick day (0..10 => 01 Dec .. 11 Dec) — slightly higher throughput mid/late window
      const dayIdx = seed ? seed.dayIdx : Math.min(10, Math.floor(Math.pow(rng(), 0.92) * 11));
      const era = dayIdx <= 6 ? 'pre' : dayIdx <= 8 ? 'post-g4' : 'post-ql';

      // Pick model (more Claude after CH-AGT-27 on day 8!)
      const mRoll = rng();
      let model = seed ? seed.model : null;
      if (!model) {
        if (era === 'pre') {
          model = mRoll < 0.56 ? 'gpt-6.2-sol' : mRoll < 0.82 ? 'gpt-6.2-mini' : mRoll < 0.94 ? 'claude-sonnet-5-5' : 'claude-opus-5-5';
        } else {
          model = mRoll < 0.45 ? 'gpt-6.2-sol' : mRoll < 0.68 ? 'gpt-6.2-mini' : mRoll < 0.92 ? 'claude-sonnet-5-5' : 'claude-opus-5-5';
        }
      }

      // Causal effects of CH-AGT-25, CH-AGT-27, CH-AGT-28!
      const retryProb = era === 'pre' ? 0.19 : 0.055;
      const followupProb = era === 'post-ql' ? 0.17 : 0.10;
      const escProb = era === 'post-ql' ? 0.055 : era === 'post-g4' ? 0.032 : 0.062;

      const hadRetry = seed?.hadRetry ?? (rng() < retryProb);
      const hadFollowup = seed?.hadFollowup ?? (rng() < followupProb);
      const escalated = seed?.escalated ?? (phase !== 'Planning' && rng() < escProb);
      const attempts = 1 + (hadRetry ? 1 : 0) + (hadFollowup ? 1 : 0) + (escalated && rng() < 0.45 ? 1 : 0);

      // Model speed multiplier
      const modelSpeed = model === 'gpt-6.2-mini' ? 0.78 : model === 'claude-sonnet-5-5' ? 0.92 : model === 'claude-opus-5-5' ? 1.28 : 1.0;
      // Project complexity multiplier
      const projMult = project === 'AGT' ? 1.06 : project === 'TE' ? 0.88 : project === 'QS' ? 0.95 : 1.12;

      // Stage durations (Active vs Wait in hours) — calibrated to real Studio ~55.9h median & heavy tail!
      const intakeA = clamp(logNormal(rng, -0.75, 0.42), 0.15, 3.2);
      const intakeW = clamp(logNormal(rng, era === 'pre' ? 1.65 : 1.35, 0.62) * projMult, 0.4, 38);

      // Queue wait: drops sharply after CH-AGT-27 (G4 v2 quota fallback) on day 8+
      const queueA = 0;
      const queueW = clamp(logNormal(rng, era === 'pre' ? 2.55 : 1.48, 0.72) * projMult, 0.3, 68);

      // Execution: active work dominates, retries add active + wait
      const execA = clamp(logNormal(rng, 0.55, 0.52) * modelSpeed * (hadRetry ? 1.55 : 1.0), 0.35, 16);
      const execW = clamp(logNormal(rng, -0.25, 0.65) * (hadRetry ? 2.2 : 1.0), 0.1, 14);

      // Verification: automated suite
      const verifyA = clamp(logNormal(rng, -0.55, 0.45) * (hadRetry ? 1.6 : 1.0), 0.15, 5.5);
      const verifyW = clamp(logNormal(rng, 0.35, 0.68) * (hadRetry ? 2.4 : 1.0), 0.1, 22);

      // Human Review: rises sharply after CH-AGT-28 (Quinn v6 visual gate) on day 9–10!
      const reviewA = clamp(logNormal(rng, -0.85, 0.42) * (hadFollowup ? 1.5 : 1.0), 0.15, 3.5);
      const reviewMu = era === 'post-ql' ? 2.86 : era === 'post-g4' ? 2.32 : 2.48;
      const reviewW = clamp(logNormal(rng, reviewMu, 0.78) * (hadFollowup ? 1.65 : 1.0) * (escalated ? 1.5 : 1.0), 0.5, 115);

      // Merge & Release
      const releaseA = clamp(logNormal(rng, -1.1, 0.38), 0.1, 2.2);
      const releaseW = clamp(logNormal(rng, 0.95, 0.74), 0.2, 34);

      const stageData = {
        intake:  { a: round1(intakeA),  w: round1(intakeW),  t: round1(intakeA + intakeW) },
        queue:   { a: 0,                w: round1(queueW),   t: round1(queueW) },
        exec:    { a: round1(execA),    w: round1(execW),    t: round1(execA + execW) },
        verify:  { a: round1(verifyA),  w: round1(verifyW),  t: round1(verifyA + verifyW) },
        review:  { a: round1(reviewA),  w: round1(reviewW),  t: round1(reviewA + reviewW) },
        release: { a: round1(releaseA), w: round1(releaseW), t: round1(releaseA + releaseW) },
      };

      // If still in Planning or Testing, later stages haven't happened yet
      if (phase === 'Planning') {
        stageData.exec = { a: 0, w: 0, t: 0 };
        stageData.verify = { a: 0, w: 0, t: 0 };
        stageData.review = { a: 0, w: 0, t: 0 };
        stageData.release = { a: 0, w: 0, t: 0 };
      } else if (phase === 'Testing') {
        stageData.release = { a: 0, w: 0, t: 0 };
      }

      const activeH = round1(STAGES.reduce((s, st) => s + stageData[st.id].a, 0));
      const waitH = round1(STAGES.reduce((s, st) => s + stageData[st.id].w, 0));
      const totalH = round1(Math.max(0.4, activeH + waitH));
      const flowEff = round1((activeH / totalH) * 100);
      const tokensK = Math.round(clamp(40 + execA * 72 + (attempts - 1) * 115 + rng() * 65, 22, 960));

      const numSuffix = 4100 + i;
      const key = seed ? seed.key : `${project}-${project === 'AGT' ? numSuffix : (10 + (i % 380))}`;
      const title = seed ? seed.title : titleTemplates[i % titleTemplates.length];
      const status = seed ? seed.status : (
        phase === 'Deployment' ? 'Production'
        : phase === 'Board closure' ? 'Closed'
        : escalated ? 'Escalated'
        : phase === 'Testing' ? 'Human review'
        : 'Ready'
      );

      items.push({
        key,
        title,
        project,
        model,
        phase,
        status,
        dayIdx,
        day: DAYS[dayIdx],
        era,
        hadRetry,
        hadFollowup,
        escalated,
        attempts,
        tokensK,
        stages: stageData,
        activeH,
        waitH,
        totalH,
        flowEff,
        isBoardTask: !!seed?.isBoardTask,
      });
    }
    return items;
  }

  // Quantitative helpers
  function quantile(sorted, p) {
    if (!sorted.length) return 0;
    const idx = (sorted.length - 1) * p;
    const lo = Math.floor(idx);
    const hi = Math.ceil(idx);
    if (lo === hi) return sorted[lo];
    return sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
  }

  function statsOf(values) {
    if (!values.length) return { n: 0, min: 0, p10: 0, p25: 0, p50: 0, p75: 0, p90: 0, p95: 0, max: 0, mean: 0 };
    const s = [...values].sort((a, b) => a - b);
    const mean = s.reduce((a, b) => a + b, 0) / s.length;
    return {
      n: s.length,
      min: s[0],
      p10: quantile(s, 0.10),
      p25: quantile(s, 0.25),
      p50: quantile(s, 0.50),
      p75: quantile(s, 0.75),
      p90: quantile(s, 0.90),
      p95: quantile(s, 0.95),
      max: s[s.length - 1],
      mean,
    };
  }

  function fmtVal(val, metric) {
    if (metric === 'flowEff') return `${val.toFixed(1)}%`;
    if (val < 10) return `${val.toFixed(1)} h`;
    return `${val.toFixed(1)} h`;
  }

  function fmtH(h) {
    if (h === 0) return '0 h';
    return h < 10 ? `${h.toFixed(1)} h` : `${Math.round(h * 10) / 10} h`;
  }

  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  // Gaussian KDE on grid
  function computeKDE(values, minX, maxX, steps) {
    if (!values.length) return [];
    const n = values.length;
    const st = statsOf(values);
    const iqr = Math.max(0.5, st.p75 - st.p25);
    // Silverman's rule of thumb with robust IQR estimate
    const bw = Math.max((maxX - minX) / 28, 0.9 * (iqr / 1.34) * Math.pow(n, -0.2));
    const pts = [];
    for (let i = 0; i <= steps; i++) {
      const x = minX + (maxX - minX) * (i / steps);
      let sum = 0;
      for (let j = 0; j < n; j++) {
        const u = (x - values[j]) / bw;
        if (Math.abs(u) < 4) sum += Math.exp(-0.5 * u * u);
      }
      const density = sum / (n * bw * Math.sqrt(2 * Math.PI));
      pts.push({ x, y: density });
    }
    return pts;
  }

  const POPULATION = buildPopulation();

  // Persistent UI state for Journeys Analytics
  const jState = {
    project: 'all',
    model: 'all',
    era: 'all',           // all | pre | post-g4 | post-ql
    phase: 'all',         // all | Deployment | Testing | Planning
    path: 'all',          // all | happy | loops | escalated
    metric: 'totalH',     // totalH | activeH | waitH | flowEff
    scale: 'linear',      // linear | log
    compareEra: false,    // overlay Before (01–07 Dec) vs After (08–11 Dec) KDE
    selectedStage: null,  // stage id highlight
    deepTab: 'trend',     // trend | scatter
    matrixGroup: 'project', // project | model | era | stage
    traceSort: 'typical', // typical | slowest | fastest | loops
  };

  function filterItems(overrideEra) {
    return POPULATION.filter(it => {
      if (jState.project !== 'all' && it.project !== jState.project) return false;
      if (jState.model !== 'all' && it.model !== jState.model) return false;
      const effEra = overrideEra !== undefined ? overrideEra : jState.era;
      if (effEra !== 'all') {
        if (effEra === 'post-any') {
          if (it.era === 'pre') return false;
        } else if (it.era !== effEra) {
          return false;
        }
      }
      if (jState.phase !== 'all' && it.phase !== jState.phase) return false;
      if (jState.path === 'happy' && (it.hadRetry || it.hadFollowup || it.escalated)) return false;
      if (jState.path === 'loops' && !(it.hadRetry || it.hadFollowup)) return false;
      if (jState.path === 'escalated' && !it.escalated) return false;
      return true;
    });
  }

  function metricValue(it, metric) {
    if (metric === 'activeH') return it.activeH;
    if (metric === 'waitH') return it.waitH;
    if (metric === 'flowEff') return it.flowEff;
    return it.totalH;
  }

  function metricLabel(metric) {
    if (metric === 'activeH') return 'Active Work Time (h)';
    if (metric === 'waitH') return 'Wait & Queue Time (h)';
    if (metric === 'flowEff') return 'Flow Efficiency (%)';
    return 'Total Lead Time (h)';
  }

  // ==================== CHART 1: TYPICAL JOURNEY SPINE + STAGE BOX-WHISKER ====================
  function renderStageBoxWhisker(items) {
    const stageStats = STAGES.map(st => {
      // Only include cards that actually reached this stage (t > 0)
      const reached = items.filter(it => it.stages[st.id].t > 0);
      const totals = reached.map(it => it.stages[st.id].t);
      const actives = reached.map(it => it.stages[st.id].a);
      const waits = reached.map(it => it.stages[st.id].w);
      const stTotal = statsOf(totals);
      const stActive = statsOf(actives);
      const stWait = statsOf(waits);
      const waitShare = stTotal.p50 > 0 ? Math.round((stWait.p50 / (stActive.p50 + stWait.p50 || 1)) * 100) : 0;
      return { ...st, reachedN: reached.length, total: stTotal, active: stActive, wait: stWait, waitShare };
    });

    const sumMedians = Math.max(0.1, stageStats.reduce((s, x) => s + x.total.p50, 0));
    const maxP90 = Math.max(8, ...stageStats.map(x => x.total.p90));
    const axisMax = Math.ceil(maxP90 / 10) * 10;

    // SVG dimensions (responsive via viewBox)
    const W = 980, rowH = 44, topPad = 24, leftPad = 148, rightPad = 246;
    const plotW = W - leftPad - rightPad;
    const H = topPad + STAGES.length * rowH + 28;

    function xPos(val) {
      if (jState.scale === 'log') {
        const lv = Math.log10(1 + Math.max(0, val));
        const lm = Math.log10(1 + axisMax);
        return leftPad + (lv / lm) * plotW;
      }
      return leftPad + (Math.min(val, axisMax) / axisMax) * plotW;
    }

    const ticks = jState.scale === 'log'
      ? [0, 2, 5, 10, 25, 50, axisMax].filter((v, idx, arr) => v <= axisMax && arr.indexOf(v) === idx)
      : [0, 0.25, 0.5, 0.75, 1].map(f => Math.round(axisMax * f));

    // Proportional Median Journey Ribbon (Active vs Wait per stage)
    const ribbonHtml = `
      <div class="ja-ribbon-wrap">
        <div class="ja-ribbon-head">
          <span class="ja-ribbon-title">Typical Median Journey Composition <span class="dim mono">(Σ stage medians = ${fmtH(sumMedians)})</span></span>
          <span class="ja-legend-inline">
            <span><i class="ja-swatch-solid"></i> Active work</span>
            <span><i class="ja-swatch-wait"></i> Wait / queue dwell</span>
          </span>
        </div>
        <div class="ja-ribbon-bar" role="img" aria-label="Proportional median journey stage breakdown">
          ${stageStats.map(s => {
            const pct = (s.total.p50 / sumMedians) * 100;
            const actPctOfStage = s.total.p50 > 0 ? (s.active.p50 / (s.active.p50 + s.wait.p50 || 1)) * 100 : 0;
            const isSel = jState.selectedStage === s.id;
            return `
              <button type="button" class="ja-ribbon-seg ${isSel ? 'selected' : ''}" data-ja-stage="${s.id}"
                style="flex:${Math.max(4, pct)} 1 0%;--seg-col:${s.color}"
                data-tip="${esc(s.label)}: Median ${fmtH(s.total.p50)} (${Math.round(pct)}% of typical journey) · Active ${fmtH(s.active.p50)} · Wait ${fmtH(s.wait.p50)}">
                <span class="ja-ribbon-active" style="width:${Math.min(100, actPctOfStage)}%"></span>
                <span class="ja-ribbon-lbl">
                  <strong>${esc(s.short)}</strong>
                  <span>${pct >= 11 ? fmtH(s.total.p50) : ''}</span>
                </span>
              </button>`;
          }).join('')}
        </div>
      </div>
    `;

    // Box-and-Whisker SVG
    const svg = `
      <svg class="ja-svg" viewBox="0 0 ${W} ${H}" role="img" aria-label="Stage duration box-and-whisker quantiles">
        <!-- Column headers -->
        <text x="${leftPad - 10}" y="14" text-anchor="end" class="ja-ax-lbl">JOURNEY STAGE</text>
        <text x="${leftPad + plotW / 2}" y="14" text-anchor="middle" class="ja-ax-lbl">DURATION DISTRIBUTION · P10 — [ P25 · MEDIAN P50 · P75 ] — P90 (${jState.scale.toUpperCase()})</text>
        <text x="${W - 190}" y="14" text-anchor="end" class="ja-ax-lbl">MEDIAN</text>
        <text x="${W - 122}" y="14" text-anchor="end" class="ja-ax-lbl">IQR</text>
        <text x="${W - 64}" y="14" text-anchor="end" class="ja-ax-lbl">P90</text>
        <text x="${W - 8}" y="14" text-anchor="end" class="ja-ax-lbl">WAIT %</text>

        <!-- Vertical gridlines -->
        ${ticks.map(t => {
          const x = xPos(t);
          return `
            <line x1="${x}" y1="${topPad}" x2="${x}" y2="${H - 22}" class="ja-grid"/>
            <text x="${x}" y="${H - 7}" text-anchor="middle" class="ja-tick">${t}h</text>
          `;
        }).join('')}

        <!-- Stage Rows -->
        ${stageStats.map((s, idx) => {
          const cy = topPad + idx * rowH + rowH / 2;
          const x10 = xPos(s.total.p10);
          const x25 = xPos(s.total.p25);
          const x50 = xPos(s.total.p50);
          const x75 = xPos(s.total.p75);
          const x90 = xPos(s.total.p90);
          const xMean = xPos(s.total.mean);
          const boxW = Math.max(4, x75 - x25);
          const isSel = jState.selectedStage === s.id;
          const sharePct = Math.round((s.total.p50 / sumMedians) * 100);
          const tip = `${s.label} (N=${s.reachedN}) | P10: ${fmtH(s.total.p10)} · P25: ${fmtH(s.total.p25)} · Median P50: ${fmtH(s.total.p50)} · P75: ${fmtH(s.total.p75)} · P90: ${fmtH(s.total.p90)} · Mean: ${fmtH(s.total.mean)} | Active ${fmtH(s.active.p50)} vs Wait ${fmtH(s.wait.p50)}`;
          return `
            <g class="ja-bw-row ${isSel ? 'selected' : ''}" data-ja-stage="${s.id}" data-tip="${esc(tip)}" style="cursor:pointer">
              <rect x="0" y="${cy - rowH / 2 + 2}" width="${W}" height="${rowH - 4}" rx="6" class="ja-row-bg"/>
              <circle cx="12" cy="${cy}" r="4" fill="${s.color}"/>
              <text x="23" y="${cy - 3}" class="ja-stage-name">${esc(s.label)}</text>
              <text x="23" y="${cy + 11}" class="ja-stage-sub">N=${s.reachedN} · ${sharePct}% of median</text>

              <!-- Whisker P10..P90 -->
              <line x1="${x10}" y1="${cy}" x2="${x90}" y2="${cy}" stroke="${s.color}" stroke-width="1.8" opacity="0.65"/>
              <line x1="${x10}" y1="${cy - 6}" x2="${x10}" y2="${cy + 6}" stroke="${s.color}" stroke-width="1.6" opacity="0.75"/>
              <line x1="${x90}" y1="${cy - 6}" x2="${x90}" y2="${cy + 6}" stroke="${s.color}" stroke-width="1.6" opacity="0.75"/>

              <!-- IQR Box P25..P75 -->
              <rect x="${x25}" y="${cy - 10}" width="${boxW}" height="20" rx="4" fill="${s.color}" fill-opacity="0.22" stroke="${s.color}" stroke-width="1.6"/>

              <!-- Median P50 bar -->
              <line x1="${x50}" y1="${cy - 12}" x2="${x50}" y2="${cy + 12}" stroke="${s.color}" stroke-width="3" stroke-linecap="round"/>

              <!-- Mean diamond -->
              <polygon points="${xMean},${cy - 4.5} ${xMean + 4.5},${cy} ${xMean},${cy + 4.5} ${xMean - 4.5},${cy}" fill="var(--bg-surface)" stroke="${s.color}" stroke-width="1.7"/>

              <!-- Numeric columns -->
              <text x="${W - 190}" y="${cy + 4}" text-anchor="end" class="ja-num-strong">${fmtH(s.total.p50)}</text>
              <text x="${W - 122}" y="${cy + 4}" text-anchor="end" class="ja-num-dim">${s.total.p25.toFixed(1)}–${s.total.p75.toFixed(1)}</text>
              <text x="${W - 64}" y="${cy + 4}" text-anchor="end" class="ja-num-dim">${fmtH(s.total.p90)}</text>
              <text x="${W - 8}" y="${cy + 4}" text-anchor="end" class="ja-num-strong" fill="${s.waitShare >= 80 ? 'var(--state-warn)' : 'var(--fg-dim)'}">${s.waitShare}%</text>
            </g>
          `;
        }).join('')}
      </svg>
    `;

    const selObj = jState.selectedStage ? stageStats.find(s => s.id === jState.selectedStage) : null;
    const focusStrip = selObj ? `
      <div class="ja-stage-callout">
        <div>
          <strong style="color:var(--fg-strong)">Focused Stage: ${esc(selObj.label)}</strong>
          <span class="dim"> — ${esc(selObj.desc)} · Median ${fmtH(selObj.total.p50)} (Active ${fmtH(selObj.active.p50)} / Wait ${fmtH(selObj.wait.p50)}, ${selObj.waitShare}% wait)</span>
        </div>
        <button class="pill-btn" type="button" data-ja-stage="">Clear stage focus</button>
      </div>
    ` : '';

    return ribbonHtml + svg + focusStrip;
  }

  // ==================== CHART 2: POPULATION HISTOGRAM + KDE + QUANTILE MARKERS ====================
  function renderDistributionKDE(items) {
    const metric = jState.metric;
    const vals = items.map(it => metricValue(it, metric));
    const st = statsOf(vals);
    if (!vals.length) return `<div class="dim" style="padding:28px;text-align:center">No cards match the active filter combination.</div>`;

    const W = 540, H = 268;
    const padL = 44, padR = 18, padT = 36, padB = 38;
    const plotW = W - padL - padR;
    const plotH = H - padT - padB;

    // Cap display domain at P95*1.18 (or 100 for flowEff) so outliers don't crush the typical peak
    const domainMax = metric === 'flowEff'
      ? Math.max(40, Math.min(100, Math.ceil(st.p95 / 10) * 10))
      : Math.max(12, Math.ceil((st.p95 * 1.15) / 10) * 10);
    const domainMin = 0;

    function xPos(v) {
      const vc = clamp(v, domainMin, domainMax);
      if (jState.scale === 'log') {
        return padL + (Math.log10(1 + vc) / Math.log10(1 + domainMax)) * plotW;
      }
      return padL + ((vc - domainMin) / (domainMax - domainMin)) * plotW;
    }

    // Build 22 histogram bins
    const binCount = 22;
    const bins = Array.from({ length: binCount }, (_, i) => {
      const lo = domainMin + (domainMax - domainMin) * (i / binCount);
      const hi = domainMin + (domainMax - domainMin) * ((i + 1) / binCount);
      return { lo, hi, count: 0 };
    });
    let overflowCount = 0;
    vals.forEach(v => {
      if (v > domainMax) { overflowCount++; bins[binCount - 1].count++; return; }
      const idx = Math.min(binCount - 1, Math.floor(((v - domainMin) / (domainMax - domainMin)) * binCount));
      bins[Math.max(0, idx)].count++;
    });

    const maxBin = Math.max(1, ...bins.map(b => b.count));
    const kde = computeKDE(vals.map(v => Math.min(v, domainMax)), domainMin, domainMax, 72);
    const maxKde = Math.max(1e-6, ...kde.map(p => p.y));

    // Optional Before vs After comparison curves
    let compareHtml = '';
    let compareLegend = '';
    if (jState.compareEra) {
      const preVals = filterItems('pre').map(it => Math.min(metricValue(it, metric), domainMax));
      const postVals = filterItems('post-any').map(it => Math.min(metricValue(it, metric), domainMax));
      const preSt = statsOf(filterItems('pre').map(it => metricValue(it, metric)));
      const postSt = statsOf(filterItems('post-any').map(it => metricValue(it, metric)));
      const kdePre = computeKDE(preVals, domainMin, domainMax, 64);
      const kdePost = computeKDE(postVals, domainMin, domainMax, 64);
      const maxBoth = Math.max(1e-6, ...kdePre.map(p => p.y), ...kdePost.map(p => p.y));
      const pathOf = pts => pts.map((p, i) => `${i === 0 ? 'M' : 'L'}${xPos(p.x).toFixed(1)},${(padT + plotH - (p.y / maxBoth) * (plotH * 0.92)).toFixed(1)}`).join(' ');
      const areaOf = pts => `${pathOf(pts)} L${xPos(domainMax).toFixed(1)},${padT + plotH} L${xPos(domainMin).toFixed(1)},${padT + plotH} Z`;
      compareHtml = `
        <path d="${areaOf(kdePre)}" fill="var(--state-warn)" fill-opacity="0.14"/>
        <path d="${pathOf(kdePre)}" fill="none" stroke="var(--state-warn)" stroke-width="2" stroke-dasharray="5 3"/>
        <path d="${areaOf(kdePost)}" fill="var(--state-ok)" fill-opacity="0.16"/>
        <path d="${pathOf(kdePost)}" fill="none" stroke="var(--state-ok)" stroke-width="2.2"/>
      `;
      const delta = postSt.p50 - preSt.p50;
      const sign = delta > 0 ? '+' : '';
      compareLegend = `
        <div class="ja-compare-strip">
          <span><i style="background:var(--state-warn)"></i> Before (01–07 Dec): Median <strong>${fmtVal(preSt.p50, metric)}</strong> (N=${preSt.n})</span>
          <span><i style="background:var(--state-ok)"></i> After CH-AGT-25, 27, 28 (08–11 Dec): Median <strong>${fmtVal(postSt.p50, metric)}</strong> (N=${postSt.n})</span>
          <span class="badge ${delta <= 0 ? (metric === 'flowEff' ? 'warn' : 'ok') : (metric === 'flowEff' ? 'ok' : 'warn')}">Δ P50: ${sign}${delta.toFixed(1)}${metric === 'flowEff' ? ' pp' : ' h'}</span>
        </div>
      `;
    }

    const kdeLine = kde.map((p, i) => `${i === 0 ? 'M' : 'L'}${xPos(p.x).toFixed(1)},${(padT + plotH - (p.y / maxKde) * (plotH * 0.92)).toFixed(1)}`).join(' ');
    const kdeArea = `${kdeLine} L${xPos(domainMax).toFixed(1)},${padT + plotH} L${xPos(domainMin).toFixed(1)},${padT + plotH} Z`;

    const x25 = xPos(st.p25), x50 = xPos(st.p50), x75 = xPos(st.p75), x90 = xPos(st.p90);
    const xTicks = [0, 0.25, 0.5, 0.75, 1].map(f => Math.round(domainMax * f));

    let cum = 0;
    const barsHtml = bins.map((b, i) => {
      cum += b.count;
      const bx = xPos(b.lo);
      const bx2 = xPos(b.hi);
      const bw = Math.max(2, bx2 - bx - 1.5);
      const bh = (b.count / maxBin) * (plotH * 0.88);
      const by = padT + plotH - bh;
      const inIQR = b.hi >= st.p25 && b.lo <= st.p75;
      const pct = ((b.count / vals.length) * 100).toFixed(1);
      const cumPct = ((cum / vals.length) * 100).toFixed(0);
      const unit = metric === 'flowEff' ? '%' : 'h';
      const tip = `Range ${b.lo.toFixed(0)}–${b.hi.toFixed(0)}${unit}${i === binCount - 1 && overflowCount > 0 ? '+' : ''} · ${b.count} cards (${pct}%) · Cumulative ${cumPct}%`;
      return `<rect x="${bx.toFixed(1)}" y="${by.toFixed(1)}" width="${bw.toFixed(1)}" height="${Math.max(0, bh).toFixed(1)}" rx="2" class="ja-hist-bar ${inIQR ? 'iqr' : ''}" data-tip="${esc(tip)}"/>`;
    }).join('');

    return `
      ${compareLegend}
      <svg class="ja-svg" viewBox="0 0 ${W} ${H}" role="img" aria-label="Population distribution histogram and KDE curve">
        <!-- Shaded IQR Typical Band (P25–P75) -->
        <rect x="${x25}" y="${padT}" width="${Math.max(2, x75 - x25)}" height="${plotH}" class="ja-iqr-band"/>

        <!-- Horizontal grid -->
        ${[0, 0.5, 1].map(f => {
          const y = padT + plotH - f * (plotH * 0.88);
          return `
            <line x1="${padL}" y1="${y}" x2="${W - padR}" y2="${y}" class="ja-grid"/>
            <text x="${padL - 6}" y="${y + 3}" text-anchor="end" class="ja-tick">${Math.round(maxBin * f)}</text>
          `;
        }).join('')}

        <!-- Histogram Bars -->
        ${!jState.compareEra ? barsHtml : ''}

        <!-- KDE Smooth Density Curve -->
        ${!jState.compareEra ? `
          <path d="${kdeArea}" fill="var(--accent)" fill-opacity="0.11"/>
          <path d="${kdeLine}" fill="none" stroke="var(--accent)" stroke-width="2.1"/>
        ` : compareHtml}

        <!-- Quantile Vertical Markers -->
        <line x1="${x25}" y1="${padT}" x2="${x25}" y2="${padT + plotH}" stroke="var(--fg-faint)" stroke-width="1.2" stroke-dasharray="3 3"/>
        <text x="${x25}" y="${padT - 5}" text-anchor="middle" class="ja-q-lbl">P25</text>

        <line x1="${x75}" y1="${padT}" x2="${x75}" y2="${padT + plotH}" stroke="var(--fg-faint)" stroke-width="1.2" stroke-dasharray="3 3"/>
        <text x="${x75}" y="${padT - 5}" text-anchor="middle" class="ja-q-lbl">P75</text>

        <line x1="${x90}" y1="${padT}" x2="${x90}" y2="${padT + plotH}" stroke="var(--state-warn)" stroke-width="1.4" stroke-dasharray="4 3"/>
        <text x="${x90}" y="${padT - 5}" text-anchor="middle" class="ja-q-lbl" fill="var(--state-warn)">P90 (${fmtVal(st.p90, metric)})</text>

        <!-- Bold Median P50 Marker -->
        <line x1="${x50}" y1="${padT - 3}" x2="${x50}" y2="${padT + plotH}" stroke="var(--accent-strong)" stroke-width="2.4"/>
        <rect x="${clamp(x50 - 44, padL, W - padR - 88)}" y="4" width="88" height="19" rx="9.5" fill="var(--accent)"/>
        <text x="${clamp(x50, padL + 44, W - padR - 44)}" y="16.5" text-anchor="middle" fill="#fff" style="font-size:10.5px;font-weight:700;font-family:var(--font-mono)">P50 ${fmtVal(st.p50, metric)}</text>

        <!-- X Axis -->
        <line x1="${padL}" y1="${padT + plotH}" x2="${W - padR}" y2="${padT + plotH}" stroke="var(--border-strong)" stroke-width="1"/>
        ${xTicks.map(t => `<text x="${xPos(t)}" y="${H - 18}" text-anchor="middle" class="ja-tick">${t}${metric === 'flowEff' ? '%' : 'h'}</text>`).join('')}
        <text x="${padL + plotW / 2}" y="${H - 4}" text-anchor="middle" class="ja-ax-lbl">${esc(metricLabel(metric).toUpperCase())}${overflowCount > 0 ? ` · ${overflowCount} TAIL OUTLIERS > ${domainMax}h` : ''}</text>
      </svg>
    `;
  }

  // ==================== CHART 3: POPULATION FLOW SANKEY & REWORK LOOPS ====================
  function renderFlowSankey(items) {
    const N = Math.max(1, items.length);
    const planningOnly = items.filter(it => it.phase === 'Planning').length;
    const toExec = N - planningOnly;
    const retries = items.filter(it => it.phase !== 'Planning' && it.hadRetry).length;
    const toReview = toExec;
    const followups = items.filter(it => it.phase !== 'Planning' && it.hadFollowup).length;
    const escalated = items.filter(it => it.escalated).length;
    const deployed = items.filter(it => it.phase === 'Deployment' || it.phase === 'Board closure').length;
    const inReviewNow = Math.max(0, toReview - deployed - escalated);

    const W = 540, H = 268;
    const nodes = [
      { id: 'intake',   x: 16,  y: 78, w: 68, h: 96, count: N,        label: 'Intake',   sub: '100%', col: '#6366f1' },
      { id: 'exec',     x: 126, y: 72, w: 72, h: Math.max(30, 96 * (toExec / N)),   count: toExec,   label: 'Execute',  sub: `${Math.round(toExec / N * 100)}%`,   col: '#3b63d6' },
      { id: 'verify',   x: 238, y: 72, w: 72, h: Math.max(30, 96 * (toExec / N)),   count: toExec,   label: 'Verify',   sub: `${Math.round(toExec / N * 100)}%`,   col: '#0d9488' },
      { id: 'review',   x: 348, y: 72, w: 72, h: Math.max(30, 96 * (toReview / N)), count: toReview, label: 'Review',   sub: `${Math.round(toReview / N * 100)}%`, col: '#b05c0d' },
      { id: 'released', x: 454, y: 58, w: 72, h: Math.max(26, 92 * (deployed / N)), count: deployed, label: 'Released', sub: `${Math.round(deployed / N * 100)}%`, col: '#1d7a46' },
    ];

    function linkPath(x1, y1, x2, y2) {
      const mx = (x1 + x2) / 2;
      return `M${x1},${y1} C${mx},${y1} ${mx},${y2} ${x2},${y2}`;
    }

    const nMap = Object.fromEntries(nodes.map(n => [n.id, n]));
    const wMain = count => Math.max(3, (count / N) * 44);

    return `
      <svg class="ja-svg" viewBox="0 0 ${W} ${H}" role="img" aria-label="Population flow Sankey with rework and escalation loops">
        <!-- Main forward flows -->
        <path d="${linkPath(nMap.intake.x + nMap.intake.w, nMap.intake.y + 38, nMap.exec.x, nMap.exec.y + 38)}"
          fill="none" stroke="#3b63d6" stroke-opacity="0.28" stroke-width="${wMain(toExec)}"
          data-tip="Intake → Execute: ${toExec} cards (${Math.round(toExec / N * 100)}%)"/>
        <path d="${linkPath(nMap.exec.x + nMap.exec.w, nMap.exec.y + 38, nMap.verify.x, nMap.verify.y + 38)}"
          fill="none" stroke="#0d9488" stroke-opacity="0.28" stroke-width="${wMain(toExec)}"
          data-tip="Execute → Auto Verification: ${toExec} cards"/>
        <path d="${linkPath(nMap.verify.x + nMap.verify.w, nMap.verify.y + 38, nMap.review.x, nMap.review.y + 38)}"
          fill="none" stroke="#b05c0d" stroke-opacity="0.26" stroke-width="${wMain(toReview)}"
          data-tip="Auto Verification → Human Review: ${toReview} cards"/>
        <path d="${linkPath(nMap.review.x + nMap.review.w, nMap.review.y + 28, nMap.released.x, nMap.released.y + 28)}"
          fill="none" stroke="#1d7a46" stroke-opacity="0.34" stroke-width="${wMain(deployed)}"
          data-tip="Human Review → Released: ${deployed} cards (${Math.round(deployed / N * 100)}%)"/>

        <!-- Top Rework Loop 1: Verify -> Execute (Retry) -->
        ${retries > 0 ? `
          <path d="M ${nMap.verify.x + 36} ${nMap.verify.y} C ${nMap.verify.x + 36} 18, ${nMap.exec.x + 36} 18, ${nMap.exec.x + 36} ${nMap.exec.y}"
            fill="none" stroke="var(--state-warn)" stroke-width="${Math.max(2.5, (retries / N) * 28)}" stroke-opacity="0.65" stroke-dasharray="5 3"
            data-tip="Verification Retry Loop: ${retries} cards (${(retries / N * 100).toFixed(1)}%) looped back to Execute"/>
          <rect x="172" y="14" width="96" height="20" rx="10" fill="var(--state-warn-bg)" stroke="var(--state-warn-border)"/>
          <text x="220" y="27.5" text-anchor="middle" class="ja-loop-lbl" fill="var(--state-warn)">↺ Retry: ${retries} (${(retries / N * 100).toFixed(0)}%)</text>
        ` : ''}

        <!-- Top Rework Loop 2: Review -> Execute (Follow-up) -->
        ${followups > 0 ? `
          <path d="M ${nMap.review.x + 36} ${nMap.review.y} C ${nMap.review.x + 36} 36, ${nMap.verify.x + 36} 36, ${nMap.verify.x + 54} ${nMap.verify.y}"
            fill="none" stroke="var(--accent)" stroke-width="${Math.max(2.2, (followups / N) * 26)}" stroke-opacity="0.6" stroke-dasharray="4 3"
            data-tip="Review Follow-up Loop: ${followups} cards (${(followups / N * 100).toFixed(1)}%) requested follow-up"/>
          <rect x="292" y="28" width="114" height="20" rx="10" fill="var(--accent-soft)" stroke="var(--accent-border)"/>
          <text x="349" y="41.5" text-anchor="middle" class="ja-loop-lbl" fill="var(--accent-strong)">↺ Follow-up: ${followups} (${(followups / N * 100).toFixed(0)}%)</text>
        ` : ''}

        <!-- Bottom Branches: Planning/Queued & Escalated & Active Review -->
        ${planningOnly > 0 ? `
          <path d="${linkPath(nMap.intake.x + nMap.intake.w, nMap.intake.y + 82, 126, 224)}"
            fill="none" stroke="#94a3b8" stroke-opacity="0.45" stroke-width="${Math.max(3, (planningOnly / N) * 32)}"/>
          <rect x="126" y="206" width="118" height="34" rx="6" fill="var(--bg-subtle)" stroke="var(--border)"/>
          <text x="136" y="221" class="ja-node-t" style="font-size:11px">Queued / Planning</text>
          <text x="136" y="234" class="ja-node-s">${planningOnly} cards (${(planningOnly / N * 100).toFixed(1)}%)</text>
        ` : ''}

        ${escalated > 0 ? `
          <path d="${linkPath(nMap.review.x + 36, nMap.review.y + nMap.review.h, 396, 224)}"
            fill="none" stroke="var(--state-danger)" stroke-opacity="0.45" stroke-width="${Math.max(3, (escalated / N) * 34)}"/>
          <rect x="386" y="206" width="140" height="34" rx="6" fill="var(--state-danger-bg)" stroke="var(--state-danger-border)"/>
          <text x="396" y="221" class="ja-node-t" fill="var(--state-danger)" style="font-size:11px">Escalated / Hold</text>
          <text x="396" y="234" class="ja-node-s" fill="var(--state-danger)">${escalated} cards (${(escalated / N * 100).toFixed(1)}%)</text>
        ` : ''}

        ${inReviewNow > 0 ? `
          <rect x="454" y="158" width="72" height="36" rx="6" fill="var(--state-info-bg)" stroke="var(--state-info-border)"/>
          <text x="490" y="173" text-anchor="middle" class="ja-node-t" fill="var(--state-info)" style="font-size:10.5px">In Review</text>
          <text x="490" y="187" text-anchor="middle" class="ja-node-s" fill="var(--state-info)">${inReviewNow}</text>
        ` : ''}

        <!-- Stage Nodes -->
        ${nodes.map(n => `
          <g class="ja-sankey-node" data-tip="${esc(n.label)}: ${n.count} cards (${n.sub} of filtered cohort)">
            <rect x="${n.x}" y="${n.y}" width="${n.w}" height="${n.h}" rx="7" fill="var(--bg-surface)" stroke="${n.col}" stroke-width="1.8"/>
            <rect x="${n.x}" y="${n.y}" width="${n.w}" height="6" rx="3" fill="${n.col}"/>
            <text x="${n.x + n.w / 2}" y="${n.y + 24}" text-anchor="middle" class="ja-node-t">${esc(n.label)}</text>
            <text x="${n.x + n.w / 2}" y="${n.y + 40}" text-anchor="middle" class="ja-node-n">${n.count}</text>
            <text x="${n.x + n.w / 2}" y="${n.y + 54}" text-anchor="middle" class="ja-node-s">${esc(n.sub)}</text>
          </g>
        `).join('')}

        <text x="${W / 2}" y="${H - 6}" text-anchor="middle" class="ja-ax-lbl">VOLUME FLOW &amp; REWORK LOOPS ACROSS N=${items.length} FILTERED CARDS</text>
      </svg>
    `;
  }

  // ==================== CHART 4A: DAILY MEDIAN + IQR RIBBON + CHANGE MARKERS ====================
  function renderDailyTrend(items) {
    const metric = jState.metric;
    const byDay = DAYS.map((day, idx) => {
      const sub = items.filter(it => it.dayIdx === idx);
      const st = statsOf(sub.map(it => metricValue(it, metric)));
      return { day, idx, n: sub.length, st };
    });

    const W = 580, H = 264;
    const padL = 44, padR = 16, padT = 34, padB = 40;
    const plotW = W - padL - padR;
    const plotH = H - padT - padB;

    const maxY = Math.max(15, ...byDay.filter(d => d.n > 0).map(d => d.st.p90));
    const yCeil = metric === 'flowEff' ? Math.min(100, Math.ceil(maxY / 10) * 10) : Math.ceil((maxY * 1.08) / 20) * 20;
    const maxN = Math.max(1, ...byDay.map(d => d.n));

    const xOf = idx => padL + (idx / (DAYS.length - 1)) * plotW;
    const yOf = val => padT + plotH - (clamp(val, 0, yCeil) / yCeil) * plotH;

    const valid = byDay.filter(d => d.n > 0);
    if (!valid.length) return `<div class="dim" style="padding:24px;text-align:center">No daily series data for active filter.</div>`;

    const p50Path = valid.map((d, i) => `${i === 0 ? 'M' : 'L'}${xOf(d.idx).toFixed(1)},${yOf(d.st.p50).toFixed(1)}`).join(' ');
    const p90Path = valid.map((d, i) => `${i === 0 ? 'M' : 'L'}${xOf(d.idx).toFixed(1)},${yOf(d.st.p90).toFixed(1)}`).join(' ');
    const iqrTop = valid.map((d, i) => `${i === 0 ? 'M' : 'L'}${xOf(d.idx).toFixed(1)},${yOf(d.st.p75).toFixed(1)}`).join(' ');
    const iqrBot = [...valid].reverse().map(d => `L${xOf(d.idx).toFixed(1)},${yOf(d.st.p25).toFixed(1)}`).join(' ');
    const iqrArea = `${iqrTop} ${iqrBot} Z`;

    return `
      <svg class="ja-svg" viewBox="0 0 ${W} ${H}" role="img" aria-label="Daily median and IQR trend with version change pins">
        <!-- Gridlines -->
        ${[0, 0.25, 0.5, 0.75, 1].map(f => {
          const val = Math.round(yCeil * f);
          const y = yOf(val);
          return `
            <line x1="${padL}" y1="${y}" x2="${W - padR}" y2="${y}" class="ja-grid"/>
            <text x="${padL - 6}" y="${y + 3}" text-anchor="end" class="ja-tick">${val}${metric === 'flowEff' ? '%' : 'h'}</text>
          `;
        }).join('')}

        <!-- Background volume bars -->
        ${byDay.map(d => {
          const bh = (d.n / maxN) * 34;
          return `<rect x="${xOf(d.idx) - 10}" y="${padT + plotH - bh}" width="20" height="${bh}" rx="2" fill="var(--fg-faint)" fill-opacity="0.14" data-tip="${d.day}: ${d.n} cards"/>`;
        }).join('')}

        <!-- Shaded P25–P75 IQR Band -->
        <path d="${iqrArea}" fill="var(--accent)" fill-opacity="0.16"/>

        <!-- P90 Tail Ceiling -->
        <path d="${p90Path}" fill="none" stroke="var(--state-warn)" stroke-width="1.5" stroke-dasharray="4 3"/>

        <!-- Median P50 Line -->
        <path d="${p50Path}" fill="none" stroke="var(--accent)" stroke-width="2.5"/>

        <!-- Change Event Vertical Pins (Clickable -> Opens In-Place Drawer!) -->
        ${CHANGE_MARKERS.map((cm, ci) => {
          const x = xOf(cm.dayIdx);
          const col = cm.tone === 'ok' ? 'var(--state-ok)' : 'var(--state-warn)';
          const badgeY = ci % 2 === 0 ? 5 : 18;
          return `
            <g class="ja-chg-pin" data-open-chg="${cm.id}" data-tip="${esc(cm.label)}: ${esc(cm.desc)} (Click to inspect impact)" style="cursor:pointer">
              <line x1="${x}" y1="${padT - 2}" x2="${x}" y2="${padT + plotH}" stroke="${col}" stroke-width="1.4" stroke-dasharray="3 2"/>
              <circle cx="${x}" cy="${padT - 2}" r="3.2" fill="${col}"/>
              <text x="${x}" y="${badgeY + 7}" text-anchor="middle" fill="${col}" style="font-size:9.5px;font-weight:700;font-family:var(--font-mono)">${cm.id}</text>
            </g>
          `;
        }).join('')}

        <!-- Median Interactive Points -->
        ${valid.map(d => {
          const cx = xOf(d.idx), cy = yOf(d.st.p50);
          const tip = `${d.day} (N=${d.n}) | Median P50: ${fmtVal(d.st.p50, metric)} · IQR: ${fmtVal(d.st.p25, metric)}–${fmtVal(d.st.p75, metric)} · P90: ${fmtVal(d.st.p90, metric)}`;
          return `<circle cx="${cx}" cy="${cy}" r="4" fill="var(--bg-surface)" stroke="var(--accent)" stroke-width="2.2" data-tip="${esc(tip)}" style="cursor:pointer"/>`;
        }).join('')}

        <!-- X Axis Day Labels -->
        ${DAYS.map((day, idx) => `<text x="${xOf(idx)}" y="${H - 20}" text-anchor="middle" class="ja-tick">${day.replace(' Dec', '')}</text>`).join('')}
        <text x="${padL + plotW / 2}" y="${H - 4}" text-anchor="middle" class="ja-ax-lbl">DEC 2026 · SHADED = IQR (P25–P75) · SOLID = MEDIAN P50 · DASHED = P90 · CLICK CHG PINS TO INSPECT</text>
      </svg>
    `;
  }

  // ==================== CHART 4B: ACTIVE VS WAIT SCATTER (OUTLIER & EFFICIENCY MAP) ====================
  function renderScatterPlot(items) {
    const W = 580, H = 264;
    const padL = 46, padR = 16, padT = 18, padB = 38;
    const plotW = W - padL - padR;
    const plotH = H - padT - padB;

    // Sample up to 240 points deterministically so SVG stays blazing fast & crisp
    const step = Math.max(1, Math.floor(items.length / 220));
    const pts = items.filter((_, idx) => idx % step === 0 || items[idx].isBoardTask || items[idx].escalated);
    const maxA = Math.max(8, Math.ceil(quantile(items.map(i => i.activeH).sort((a, b) => a - b), 0.98) / 2) * 2);
    const maxW = Math.max(20, Math.ceil(quantile(items.map(i => i.waitH).sort((a, b) => a - b), 0.96) / 20) * 20);

    const xOf = a => jState.scale === 'log'
      ? padL + (Math.log10(1 + clamp(a, 0, maxA)) / Math.log10(1 + maxA)) * plotW
      : padL + (clamp(a, 0, maxA) / maxA) * plotW;
    const yOf = w => jState.scale === 'log'
      ? padT + plotH - (Math.log10(1 + clamp(w, 0, maxW)) / Math.log10(1 + maxW)) * plotH
      : padT + plotH - (clamp(w, 0, maxW) / maxW) * plotH;

    // Iso-efficiency guide curves (Eff = A / (A + W) => W = A * (1 - e) / e)
    const isoLines = [0.25, 0.10, 0.04].map(eff => {
      const segs = [];
      for (let i = 0; i <= 20; i++) {
        const a = (maxA * i) / 20;
        const w = a * (1 - eff) / eff;
        if (w <= maxW) segs.push(`${segs.length ? 'L' : 'M'}${xOf(a).toFixed(1)},${yOf(w).toFixed(1)}`);
      }
      const lastA = Math.min(maxA, maxW * eff / (1 - eff));
      const lastW = Math.min(maxW, lastA * (1 - eff) / eff);
      return { path: segs.join(' '), lx: xOf(lastA) - 4, ly: yOf(lastW) + 11, label: `${Math.round(eff * 100)}% eff` };
    });

    return `
      <svg class="ja-svg" viewBox="0 0 ${W} ${H}" role="img" aria-label="Active vs wait time scatter plot">
        ${[0, 0.25, 0.5, 0.75, 1].map(f => {
          const yv = Math.round(maxW * f), xv = Math.round(maxA * f);
          return `
            <line x1="${padL}" y1="${yOf(yv)}" x2="${W - padR}" y2="${yOf(yv)}" class="ja-grid"/>
            <text x="${padL - 6}" y="${yOf(yv) + 3}" text-anchor="end" class="ja-tick">${yv}h</text>
            <text x="${xOf(xv)}" y="${H - 20}" text-anchor="middle" class="ja-tick">${xv}h</text>
          `;
        }).join('')}

        <!-- Iso-efficiency diagonal guides -->
        ${isoLines.map(iso => `
          <path d="${iso.path}" fill="none" stroke="var(--border-strong)" stroke-width="1" stroke-dasharray="3 3"/>
          <text x="${iso.lx}" y="${iso.ly}" text-anchor="end" class="ja-tick" opacity="0.85">${iso.label}</text>
        `).join('')}

        <!-- Scatter points -->
        ${pts.map(it => {
          const cx = xOf(it.activeH), cy = yOf(it.waitH);
          const col = it.escalated ? 'var(--state-danger)' : (it.hadRetry || it.hadFollowup) ? 'var(--state-warn)' : 'var(--accent)';
          const r = it.escalated ? 4.4 : it.isBoardTask ? 4.2 : 3.1;
          const tip = `${it.key} (${it.project} · ${it.model}) | Active: ${fmtH(it.activeH)} · Wait: ${fmtH(it.waitH)} · Flow Eff: ${it.flowEff}% · ${it.status}${it.isBoardTask ? ' (Click for Task Detail)' : ' (Click for Journey Trace)'}`;
          return `<circle cx="${cx.toFixed(1)}" cy="${cy.toFixed(1)}" r="${r}" fill="${col}" fill-opacity="0.72" stroke="var(--bg-surface)" stroke-width="0.8" data-ja-inspect="${esc(it.key)}" data-tip="${esc(tip)}" style="cursor:pointer"/>`;
        }).join('')}

        <text x="${padL + plotW / 2}" y="${H - 4}" text-anchor="middle" class="ja-ax-lbl">ACTIVE WORK HOURS (X) VS WAIT HOURS (Y) · BLUE = HAPPY PATH · AMBER = LOOPS · RED = ESCALATED</text>
      </svg>
    `;
  }

  // ==================== CHART 5: SEGMENT COMPARISON MATRIX WITH MINI BOX-WHISKER ====================
  function renderCohortMatrix(items) {
    const groupBy = jState.matrixGroup;
    let groups = [];
    if (groupBy === 'project') {
      groups = PROJECTS.map(p => ({ key: p, label: p, filterKey: 'project', sub: items.filter(i => i.project === p) }));
    } else if (groupBy === 'model') {
      groups = MODELS.map(m => ({ key: m, label: m, filterKey: 'model', sub: items.filter(i => i.model === m) }));
    } else if (groupBy === 'era') {
      groups = [
        { key: 'pre', label: '01–07 Dec (Baseline)', filterKey: 'era', sub: items.filter(i => i.era === 'pre') },
        { key: 'post-g4', label: '08–09 Dec (CH-AGT-25, 27)', filterKey: 'era', sub: items.filter(i => i.era === 'post-g4') },
        { key: 'post-ql', label: '10–11 Dec (CH-AGT-28)', filterKey: 'era', sub: items.filter(i => i.era === 'post-ql') },
      ];
    } else {
      groups = [
        { key: 'happy', label: 'Happy path (1 try)', filterKey: 'path', sub: items.filter(i => !i.hadRetry && !i.hadFollowup && !i.escalated) },
        { key: 'loops', label: 'Rework / Follow-up', filterKey: 'path', sub: items.filter(i => i.hadRetry || i.hadFollowup) },
        { key: 'escalated', label: 'Escalated / Hold', filterKey: 'path', sub: items.filter(i => i.escalated) },
      ];
    }

    const metric = jState.metric;
    const rows = groups.map(g => {
      const st = statsOf(g.sub.map(i => metricValue(i, metric)));
      const effSt = statsOf(g.sub.map(i => i.flowEff));
      const loopPct = g.sub.length ? (g.sub.filter(i => i.hadRetry || i.hadFollowup).length / g.sub.length) * 100 : 0;
      return { ...g, n: g.sub.length, st, effP50: effSt.p50, loopPct };
    });

    const maxP90 = Math.max(10, ...rows.map(r => r.st.p90));

    return `
      <div style="overflow-x:auto">
      <table class="data-table ja-matrix">
        <thead>
          <tr>
            <th>Segment</th>
            <th class="r">N</th>
            <th class="r">P50</th>
            <th class="r">P90</th>
            <th>IQR / P50</th>
            <th class="r">Eff</th>
            <th class="r">Loops</th>
          </tr>
        </thead>
        <tbody>
          ${rows.map(r => {
            const p25 = (r.st.p25 / maxP90) * 100;
            const p50 = (r.st.p50 / maxP90) * 100;
            const p75 = (r.st.p75 / maxP90) * 100;
            const p90 = (r.st.p90 / maxP90) * 100;
            const active = jState[r.filterKey] === r.key;
            return `
              <tr class="row-clickable ${active ? 'ja-row-active' : ''}" data-ja-quickfilter="${r.filterKey}:${r.key}" title="Click to toggle filter on ${esc(r.label)}">
                <td><strong style="color:var(--fg-strong)">${esc(r.label)}</strong></td>
                <td class="r mono">${r.n}</td>
                <td class="r mono"><strong>${r.n ? fmtVal(r.st.p50, metric) : '—'}</strong></td>
                <td class="r mono dim">${r.n ? fmtVal(r.st.p90, metric) : '—'}</td>
                <td style="width:90px">
                  ${r.n ? `
                    <div class="ja-spark-bw">
                      <span class="ja-spark-w" style="left:0%;width:${Math.min(100, p90)}%"></span>
                      <span class="ja-spark-iqr" style="left:${p25}%;width:${Math.max(4, p75 - p25)}%"></span>
                      <span class="ja-spark-med" style="left:${p50}%"></span>
                    </div>
                  ` : '<span class="dim">—</span>'}
                </td>
                <td class="r mono">${r.n ? r.effP50.toFixed(1) + '%' : '—'}</td>
                <td class="r mono" style="color:${r.loopPct > 22 ? 'var(--state-warn)' : 'var(--fg-dim)'}">${r.n ? r.loopPct.toFixed(0) + '%' : '—'}</td>
              </tr>
            `;
          }).join('')}
        </tbody>
      </table>
      </div>
    `;
  }

  // ==================== INDIVIDUAL TRACE TABLE (SORTABLE FROM ACTIVE COHORT) ====================
  function renderTracesTable(items, cohortMedian) {
    let sorted = [...items];
    if (jState.traceSort === 'typical') {
      sorted.sort((a, b) => Math.abs(a.totalH - cohortMedian) - Math.abs(b.totalH - cohortMedian));
    } else if (jState.traceSort === 'slowest') {
      sorted.sort((a, b) => b.totalH - a.totalH);
    } else if (jState.traceSort === 'fastest') {
      sorted.sort((a, b) => a.totalH - b.totalH);
    } else {
      sorted.sort((a, b) => (b.attempts - a.attempts) || (b.totalH - a.totalH));
    }
    const sample = sorted.slice(0, 12);

    return `
      <table class="data-table">
        <thead>
          <tr>
            <th>Card</th>
            <th>Title &amp; Model</th>
            <th>Stage Breakdown (Proportional)</th>
            <th class="r">Active</th>
            <th class="r">Wait</th>
            <th class="r">Total</th>
            <th class="r">Eff</th>
            <th>Path</th>
          </tr>
        </thead>
        <tbody>
          ${sample.map(it => {
            const sumS = Math.max(0.1, STAGES.reduce((s, st) => s + it.stages[st.id].t, 0));
            return `
              <tr class="row-clickable" data-ja-inspect="${esc(it.key)}">
                <td class="mono">
                  ${it.isBoardTask
                    ? `<a href="#tasks/${esc(it.key)}" data-open-task-detail="${esc(it.key)}" style="color:var(--accent-strong);font-weight:700;text-decoration:none">${esc(it.key)}</a>`
                    : `<strong style="color:var(--fg-strong)">${esc(it.key)}</strong>`}
                </td>
                <td>
                  <div style="font-weight:550;color:var(--fg-strong);max-width:290px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis">${esc(it.title)}</div>
                  <div class="mono dim" style="font-size:10.5px">${esc(it.project)} · ${esc(it.model)} · ${esc(it.day)}</div>
                </td>
                <td style="width:170px">
                  <div class="ja-micro-bar" title="Active ${fmtH(it.activeH)} · Wait ${fmtH(it.waitH)}">
                    ${STAGES.map(st => {
                      const v = it.stages[st.id].t;
                      if (v <= 0) return '';
                      return `<span style="width:${(v / sumS) * 100}%;background:${st.color}" data-tip="${esc(st.label)}: ${fmtH(v)} (Active ${fmtH(it.stages[st.id].a)}, Wait ${fmtH(it.stages[st.id].w)})"></span>`;
                    }).join('')}
                  </div>
                </td>
                <td class="r mono">${fmtH(it.activeH)}</td>
                <td class="r mono dim">${fmtH(it.waitH)}</td>
                <td class="r mono"><strong>${fmtH(it.totalH)}</strong></td>
                <td class="r mono" style="color:${it.flowEff >= 15 ? 'var(--state-ok)' : 'var(--fg-dim)'}">${it.flowEff.toFixed(0)}%</td>
                <td>
                  ${it.escalated ? '<span class="badge danger">Escalated</span>'
                    : (it.hadRetry || it.hadFollowup) ? `<span class="badge warn">↺ ${it.attempts}×</span>`
                    : '<span class="badge ok">1-pass</span>'}
                </td>
              </tr>
            `;
          }).join('')}
        </tbody>
      </table>
    `;
  }

  // ==================== MAIN VIEW RENDERER ====================
  function renderJourneysAnalytics() {
    const items = filterItems();
    const vals = items.map(it => metricValue(it, jState.metric));
    const st = statsOf(vals);
    const totalSt = statsOf(items.map(i => i.totalH));
    const actSt = statsOf(items.map(i => i.activeH));
    const waitSt = statsOf(items.map(i => i.waitH));
    const effSt = statsOf(items.map(i => i.flowEff));

    const nTotal = POPULATION.length;
    const nFiltered = items.length;
    const nDeployed = items.filter(i => i.phase === 'Deployment' || i.phase === 'Board closure').length;
    const nLoops = items.filter(i => i.hadRetry || i.hadFollowup).length;
    const nEsc = items.filter(i => i.escalated).length;
    const loopPct = nFiltered ? (nLoops / nFiltered) * 100 : 0;
    const escPct = nFiltered ? (nEsc / nFiltered) * 100 : 0;

    const hasActiveFilters = jState.project !== 'all' || jState.model !== 'all' || jState.era !== 'all' || jState.phase !== 'all' || jState.path !== 'all';

    return `
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Task journeys</h1>
          <span class="page-meta">Median distribution, stage box-whiskers, volume flow &amp; version-change correlation across ${nTotal} recorded journeys</span>
        </div>
        <div class="page-head-right">
          <div class="seg" role="group" aria-label="Scale">
            <button type="button" class="${jState.scale === 'linear' ? 'active' : ''}" data-ja-set="scale:linear">Linear</button>
            <button type="button" class="${jState.scale === 'log' ? 'active' : ''}" data-ja-set="scale:log">Log</button>
          </div>
          <button type="button" class="pill-btn ${jState.compareEra ? 'primary' : ''}" data-ja-toggle="compareEra">
            ${jState.compareEra ? '✓ Comparing Before vs After Changes' : 'Compare Before vs After CH-AGT-25–14'}
          </button>
        </div>
      </div>

      <!-- Multi-Dimensional Filter Bar -->
      <section class="ja-filter-bar" aria-label="Population journey filters">
        <div class="ja-filter-group">
          <span class="ja-filter-lbl">Metric</span>
          <div class="seg">
            <button type="button" class="${jState.metric === 'totalH' ? 'active' : ''}" data-ja-set="metric:totalH">Lead Time</button>
            <button type="button" class="${jState.metric === 'activeH' ? 'active' : ''}" data-ja-set="metric:activeH">Active</button>
            <button type="button" class="${jState.metric === 'waitH' ? 'active' : ''}" data-ja-set="metric:waitH">Wait</button>
            <button type="button" class="${jState.metric === 'flowEff' ? 'active' : ''}" data-ja-set="metric:flowEff">Flow Eff %</button>
          </div>
        </div>

        <div class="ja-filter-group">
          <span class="ja-filter-lbl">Project</span>
          <div class="seg">
            <button type="button" class="${jState.project === 'all' ? 'active' : ''}" data-ja-set="project:all">All</button>
            ${PROJECTS.map(p => `<button type="button" class="${jState.project === p ? 'active' : ''}" data-ja-set="project:${p}">${p}</button>`).join('')}
          </div>
        </div>

        <div class="ja-filter-group">
          <span class="ja-filter-lbl">Change Period</span>
          <select class="ja-select" id="jaEraSelect" aria-label="Change Period">
            <option value="all" ${jState.era === 'all' ? 'selected' : ''}>All (01–11 Dec · 684)</option>
            <option value="pre" ${jState.era === 'pre' ? 'selected' : ''}>Before changes (01–07 Dec)</option>
            <option value="post-g4" ${jState.era === 'post-g4' ? 'selected' : ''}>After CH-AGT-25 &amp; G4@v2 (08–09 Dec)</option>
            <option value="post-ql" ${jState.era === 'post-ql' ? 'selected' : ''}>After Quinn (Quality lead)@v3 (10–11 Dec)</option>
          </select>
        </div>

        <div class="ja-filter-group">
          <span class="ja-filter-lbl">Model</span>
          <select class="ja-select" id="jaModelSelect" aria-label="Model">
            <option value="all" ${jState.model === 'all' ? 'selected' : ''}>All models</option>
            ${MODELS.map(m => `<option value="${m}" ${jState.model === m ? 'selected' : ''}>${m}</option>`).join('')}
          </select>
        </div>

        <div class="ja-filter-group">
          <span class="ja-filter-lbl">Path</span>
          <div class="seg">
            <button type="button" class="${jState.path === 'all' ? 'active' : ''}" data-ja-set="path:all">All</button>
            <button type="button" class="${jState.path === 'happy' ? 'active' : ''}" data-ja-set="path:happy">1-Pass</button>
            <button type="button" class="${jState.path === 'loops' ? 'active' : ''}" data-ja-set="path:loops">Loops</button>
            <button type="button" class="${jState.path === 'escalated' ? 'active' : ''}" data-ja-set="path:escalated">Escalated</button>
          </div>
        </div>

        ${hasActiveFilters ? `<button type="button" class="pill-btn" data-ja-reset="1" style="margin-left:auto;height:26px;font-size:11.5px">Reset filters</button>` : ''}
      </section>

      <!-- Dynamic 5-Tile Population KPI Strip -->
      <section class="ja-kpi-grid" aria-label="Cohort summary statistics">
        <div class="kpi-card">
          <div class="kpi-label">Cohort Volume (N)</div>
          <div class="kpi-value">${nFiltered} <span class="ja-kpi-unit">/ ${nTotal}</span></div>
          <div class="kpi-foot">${Math.round(nFiltered / nTotal * 100)}% of total · ${nDeployed} deployed · ${nFiltered - nDeployed} open</div>
        </div>
        <div class="kpi-card">
          <div class="kpi-label">Typical Median (P50)</div>
          <div class="kpi-value" style="color:var(--accent-strong)">${fmtVal(st.p50, jState.metric)}</div>
          <div class="kpi-foot">Active ${fmtH(actSt.p50)} · Wait ${fmtH(waitSt.p50)} · Mean ${fmtVal(st.mean, jState.metric)}</div>
        </div>
        <div class="kpi-card">
          <div class="kpi-label">Middle 50% (IQR) &amp; Tail</div>
          <div class="kpi-value">${st.p25.toFixed(1)}–${st.p75.toFixed(1)}<span class="ja-kpi-unit">${jState.metric === 'flowEff' ? '%' : 'h'}</span></div>
          <div class="kpi-foot">P90: <strong>${fmtVal(st.p90, jState.metric)}</strong> · P95: ${fmtVal(st.p95, jState.metric)}</div>
        </div>
        <div class="kpi-card">
          <div class="kpi-label">Median Flow Efficiency</div>
          <div class="kpi-value" style="color:${effSt.p50 >= 14 ? 'var(--state-ok)' : 'var(--state-warn)'}">${effSt.p50.toFixed(1)}%</div>
          <div class="kpi-foot">Active ÷ Total · P75: ${effSt.p75.toFixed(1)}% · Target ≥ 20%</div>
        </div>
        <div class="kpi-card">
          <div class="kpi-label">Rework &amp; Escalation</div>
          <div class="kpi-value">${loopPct.toFixed(1)}%</div>
          <div class="kpi-foot">${nLoops} looped cards · ${nEsc} escalated (${escPct.toFixed(1)}%)</div>
        </div>
      </section>

      <!-- Row 1: Hero Typical Journey Spine + Stage Box-and-Whisker -->
      <section class="panel">
        <div class="panel-head">
          <div>
            <h2 class="panel-title">Typical Journey Profile — Median Spine &amp; Stage Quantiles (P10 · P25 · P50 · P75 · P90)</h2>
            <span class="panel-sub">Shows where time accumulates across the 6 lifecycle stages · Diamond = Mean, Bold bar = Median · Click any stage to inspect</span>
          </div>
          <span class="badge info">N = ${nFiltered} cards</span>
        </div>
        <div class="panel-body">
          ${renderStageBoxWhisker(items)}
        </div>
      </section>

      <!-- Row 2: Distribution Histogram + KDE  |  Population Flow Sankey -->
      <div class="two-col" style="margin-bottom:14px">
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div>
              <h2 class="panel-title">Population Distribution &amp; KDE Density</h2>
              <span class="panel-sub">${esc(metricLabel(jState.metric))} · Shaded band highlights typical middle 50% (IQR)</span>
            </div>
            <button type="button" class="pill-btn" style="height:24px;font-size:11px" data-ja-toggle="compareEra">
              ${jState.compareEra ? 'Single cohort' : 'Before vs After'}
            </button>
          </div>
          <div class="panel-body">
            ${renderDistributionKDE(items)}
          </div>
        </section>

        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div>
              <h2 class="panel-title">Population Flow &amp; Rework Loops (Mengenfluss)</h2>
              <span class="panel-sub">End-to-end card routing, retry loops &amp; review follow-ups across N=${nFiltered}</span>
            </div>
            <span class="badge ${loopPct > 22 ? 'warn' : 'ok'}">${Math.round(100 - loopPct)}% 1-pass</span>
          </div>
          <div class="panel-body">
            ${renderFlowSankey(items)}
          </div>
        </section>
      </div>

      <!-- Row 3: Daily IQR Trend / Active-vs-Wait Scatter  |  Segment Comparison Matrix -->
      <div class="ja-deep-grid" style="margin-bottom:14px">
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div>
              <h2 class="panel-title">${jState.deepTab === 'trend' ? 'Daily Median & IQR Trend with Change Pins' : 'Active vs Wait Scatter (Outlier & Efficiency Map)'}</h2>
              <span class="panel-sub">${jState.deepTab === 'trend' ? 'Correlate P50/IQR shifts directly against CH-AGT-24..14 artifact changes' : 'Each dot is a task journey · Click any point to inspect trace or Task Detail'}</span>
            </div>
            <div class="seg">
              <button type="button" class="${jState.deepTab === 'trend' ? 'active' : ''}" data-ja-set="deepTab:trend">Trend + Changes</button>
              <button type="button" class="${jState.deepTab === 'scatter' ? 'active' : ''}" data-ja-set="deepTab:scatter">Active vs Wait</button>
            </div>
          </div>
          <div class="panel-body">
            ${jState.deepTab === 'trend' ? renderDailyTrend(items) : renderScatterPlot(items)}
          </div>
        </section>

        <section class="panel" style="margin-bottom:0">
          <div class="panel-head">
            <div>
              <h2 class="panel-title">Segment Comparison Matrix</h2>
              <span class="panel-sub">Click any row to filter the entire analytics view</span>
            </div>
            <div class="seg">
              <button type="button" class="${jState.matrixGroup === 'project' ? 'active' : ''}" data-ja-set="matrixGroup:project">Project</button>
              <button type="button" class="${jState.matrixGroup === 'model' ? 'active' : ''}" data-ja-set="matrixGroup:model">Model</button>
              <button type="button" class="${jState.matrixGroup === 'era' ? 'active' : ''}" data-ja-set="matrixGroup:era">Period</button>
              <button type="button" class="${jState.matrixGroup === 'path' ? 'active' : ''}" data-ja-set="matrixGroup:path">Path</button>
            </div>
          </div>
          ${renderCohortMatrix(items)}
        </section>
      </div>

      <!-- Row 4: Individual Journey Traces (Sampled from Filtered Cohort) -->
      <section class="panel">
        <div class="panel-head">
          <div>
            <h2 class="panel-title">Journey Traces from Active Cohort (Showing 12 of ${nFiltered})</h2>
            <span class="panel-sub">Proportional 6-stage bar per card · Click any row for full trace breakdown</span>
          </div>
          <div class="seg">
            <button type="button" class="${jState.traceSort === 'typical' ? 'active' : ''}" data-ja-set="traceSort:typical">Around Median</button>
            <button type="button" class="${jState.traceSort === 'slowest' ? 'active' : ''}" data-ja-set="traceSort:slowest">Slowest Tail</button>
            <button type="button" class="${jState.traceSort === 'fastest' ? 'active' : ''}" data-ja-set="traceSort:fastest">Fastest</button>
            <button type="button" class="${jState.traceSort === 'loops' ? 'active' : ''}" data-ja-set="traceSort:loops">Most Loops</button>
          </div>
        </div>
        ${renderTracesTable(items, totalSt.p50)}
      </section>

      <div id="jaTooltip" class="ja-tooltip" hidden></div>
    `;
  }

  // ==================== INTERACTION & TOOLTIP BINDING ====================
  function bindJourneysAnalytics(viewRoot, render, openDrawer) {
    viewRoot.querySelectorAll('[data-ja-set]').forEach(btn => {
      btn.addEventListener('click', () => {
        const [k, v] = btn.dataset.jaSet.split(':');
        jState[k] = v;
        render();
      });
    });

    viewRoot.querySelectorAll('[data-ja-toggle]').forEach(btn => {
      btn.addEventListener('click', () => {
        const k = btn.dataset.jaToggle;
        jState[k] = !jState[k];
        render();
      });
    });

    viewRoot.querySelectorAll('[data-ja-reset]').forEach(btn => {
      btn.addEventListener('click', () => {
        jState.project = 'all';
        jState.model = 'all';
        jState.era = 'all';
        jState.phase = 'all';
        jState.path = 'all';
        jState.selectedStage = null;
        render();
      });
    });

    const eraSel = viewRoot.querySelector('#jaEraSelect');
    if (eraSel) eraSel.addEventListener('change', e => { jState.era = e.target.value; render(); });

    const modelSel = viewRoot.querySelector('#jaModelSelect');
    if (modelSel) modelSel.addEventListener('change', e => { jState.model = e.target.value; render(); });

    viewRoot.querySelectorAll('[data-ja-stage]').forEach(el => {
      el.addEventListener('click', () => {
        const st = el.dataset.jaStage || null;
        jState.selectedStage = jState.selectedStage === st ? null : st;
        render();
      });
    });

    viewRoot.querySelectorAll('[data-ja-quickfilter]').forEach(tr => {
      tr.addEventListener('click', () => {
        const [k, v] = tr.dataset.jaQuickfilter.split(':');
        jState[k] = jState[k] === v ? 'all' : v;
        render();
      });
    });

    // Click trace row or scatter point -> Open Task Detail (if board task) or Journey Trace Drawer
    viewRoot.querySelectorAll('[data-ja-inspect]').forEach(el => {
      el.addEventListener('click', e => {
        if (e.target.closest('a')) return;
        const key = el.dataset.jaInspect;
        const it = POPULATION.find(x => x.key === key);
        if (!it) return;
        if (it.isBoardTask && el.tagName === 'circle') {
          location.hash = `#tasks/${it.key}`;
          return;
        }
        const sumS = Math.max(0.1, STAGES.reduce((s, st) => s + it.stages[st.id].t, 0));
        openDrawer(`${it.key} · ${it.project} · ${it.day}`, it.title, `
          <div style="display:flex;gap:6px;flex-wrap:wrap;align-items:center">
            ${it.isBoardTask ? `<a class="pill-btn primary" href="#tasks/${esc(it.key)}" style="text-decoration:none">Open full task detail →</a>` : ''}
            <span class="badge ${it.escalated ? 'danger' : it.phase === 'Deployment' ? 'ok' : 'info'}">${esc(it.status)}</span>
            <span class="badge neutral">${esc(it.model)}</span>
            <span class="badge ${it.flowEff >= 15 ? 'ok' : 'warn'}">Flow Eff ${it.flowEff.toFixed(1)}%</span>
          </div>
          <div>
            <h3 class="drawer-section-title">Journey Summary</h3>
            <dl class="meta-grid">
              <dt>Total lead time</dt><dd class="mono"><strong>${fmtH(it.totalH)}</strong></dd>
              <dt>Active vs Wait</dt><dd class="mono">${fmtH(it.activeH)} active · ${fmtH(it.waitH)} wait</dd>
              <dt>Attempts &amp; loops</dt><dd class="mono">${it.attempts} attempt(s)${it.hadRetry ? ' · Retry' : ''}${it.hadFollowup ? ' · Follow-up' : ''}</dd>
              <dt>Token spend</dt><dd class="mono">${it.tokensK}k tokens</dd>
              <dt>Change era</dt><dd>${it.era === 'pre' ? '01–07 Dec (Baseline)' : it.era === 'post-g4' ? '08–09 Dec (Post CH-AGT-25, 27)' : '10–11 Dec (Post CH-AGT-28)'}</dd>
            </dl>
          </div>
          <div>
            <h3 class="drawer-section-title">6-Stage Duration Breakdown</h3>
            <div style="display:flex;flex-direction:column;gap:7px">
              ${STAGES.map(st => {
                const sd = it.stages[st.id];
                const pct = Math.round((sd.t / sumS) * 100);
                return `
                  <div>
                    <div style="display:flex;justify-content:space-between;font-size:12px;margin-bottom:3px">
                      <span><i style="display:inline-block;width:8px;height:8px;border-radius:50%;background:${st.color};margin-right:6px"></i><strong>${esc(st.label)}</strong></span>
                      <span class="mono">${fmtH(sd.t)} <span class="dim">(${pct}% · A:${fmtH(sd.a)} W:${fmtH(sd.w)})</span></span>
                    </div>
                    <div class="bar-track" style="height:6px"><div class="bar-fill" style="width:${pct}%;background:${st.color}"></div></div>
                  </div>
                `;
              }).join('')}
            </div>
          </div>
        `);
      });
    });

    // Crisp floating hover tooltip for every SVG element with [data-tip]
    const tipEl = viewRoot.querySelector('#jaTooltip');
    if (tipEl) {
      viewRoot.querySelectorAll('[data-tip]').forEach(node => {
        node.addEventListener('mouseenter', e => {
          tipEl.textContent = node.getAttribute('data-tip');
          tipEl.hidden = false;
          const x = Math.min(window.innerWidth - 320, e.clientX + 14);
          const y = Math.max(12, e.clientY - 38);
          tipEl.style.left = `${x}px`;
          tipEl.style.top = `${y}px`;
        });
        node.addEventListener('mousemove', e => {
          const x = Math.min(window.innerWidth - 320, e.clientX + 14);
          const y = Math.max(12, e.clientY - 38);
          tipEl.style.left = `${x}px`;
          tipEl.style.top = `${y}px`;
        });
        node.addEventListener('mouseleave', () => { tipEl.hidden = true; });
      });
    }
  }

  window.STUDIO_JOURNEYS_ANALYTICS = {
    render: renderJourneysAnalytics,
    bind: bindJourneysAnalytics,
    populationCount: POPULATION.length,
  };
})();
