// ============================================================================
// Agent Studio — Inc 2 Universal Token, Cost & Decision Hover Inspector
// Provides:
//   - Fixed-position, viewport-clamped Hover Popover for ANY token, cost ($),
//     or Decision (DEC-XX) pill across Taskboard, Task Detail, Decisions,
//     Progress & Story, Operations, Team Activity, and Agent Chat Dock/Hub.
//   - Auto-enrichment pass (`enrich(root)`) decorating token/cost/DEC chips
//     globally on every render() and renderDock().
// ============================================================================
(function () {
  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  const TOKEN_PROFILES = {
    'task:AGT-5017': {
      title: 'AGT-5017 · Konzept Team-Member-Chat',
      totalTok: '194k', cost: '$1.42',
      inTok: '32k', cacheTok: '112k', thinkTok: '34k', outTok: '16k',
      cachePct: 68, savedUsd: '$0.54', calls: '14 Aufrufe · 4m 30s', medianDelta: '+12% vs. Konzept-Median',
      models: [
        { name: 'opus-4.6',          tier: 'high',   role: 'Konzept-Synthese (5 Blöcke)', tok: '118k', cost: '$0.96', pct: 61 },
        { name: 'claude-4.5-sonnet', tier: 'medium', role: 'TTFT & docs/team-member-chat/', tok: '54k',  cost: '$0.34', pct: 28 },
        { name: 'gpt-6.2-sol',       tier: 'medium', role: 'Anbieterregeln & Rechte-Audit', tok: '22k',  cost: '$0.12', pct: 11 },
      ],
    },
    'task:AGT-4778': {
      title: 'AGT-4778 · Lineage-Graph & Runner Fence',
      totalTok: '812k', cost: '$4.18',
      inTok: '124k', cacheTok: '518k', thinkTok: '112k', outTok: '58k',
      cachePct: 81, savedUsd: '$2.15', calls: '28 Aufrufe · runner-02', medianDelta: '-9% vs. AGT-Median',
      models: [
        { name: 'gpt-6.2-sol',       tier: 'high',   role: 'Codex · Core Implementierung', tok: '540k', cost: '$2.62', pct: 66 },
        { name: 'claude-4.5-sonnet', tier: 'medium', role: 'Visual & lint:structure Gate', tok: '188k', cost: '$1.04', pct: 23 },
        { name: 'opus-4.6',          tier: 'high',   role: 'Second opinion Architecture',  tok: '84k',  cost: '$0.52', pct: 11 },
      ],
    },
    'task:AGT-4966': {
      title: 'AGT-4966 · Backend Shard Timeout Repair',
      totalTok: '482k', cost: '$3.12',
      inTok: '118k', cacheTok: '222k', thinkTok: '94k', outTok: '48k',
      cachePct: 62, savedUsd: '$0.98', calls: '17 Aufrufe · kori-gate', medianDelta: '+38% wegen Retry-Loop',
      models: [
        { name: 'gpt-6.2-sol',       tier: 'high',   role: 'Npgsql DisposeAsync Diagnose', tok: '310k', cost: '$1.94', pct: 64 },
        { name: 'opus-4.6',          tier: 'high',   role: 'Quality lead · Release Hold',  tok: '112k', cost: '$0.86', pct: 23 },
        { name: 'gpt-6.2-mini',      tier: 'low',    role: 'Telemetry Log Sweep',          tok: '60k',  cost: '$0.32', pct: 13 },
      ],
    },
    'task:AGT-3383': {
      title: 'AGT-3383 · SM-12 Keystore Isolation',
      totalTok: '615k', cost: '$3.74',
      inTok: '98k', cacheTok: '342k', thinkTok: '125k', outTok: '50k',
      cachePct: 78, savedUsd: '$1.46', calls: '19 Aufrufe · k3s-node-01', medianDelta: 'Im Security-Budget',
      models: [
        { name: 'opus-4.6',          tier: 'high',   role: 'SM-12 Threat Model & KMS',     tok: '365k', cost: '$2.48', pct: 59 },
        { name: 'gpt-6.2-sol',       tier: 'high',   role: 'Keystore Envelope Code',       tok: '250k', cost: '$1.26', pct: 41 },
      ],
    },
    'day:DAY-1213': {
      title: 'Heute · Sonntag, 13. Dez 2026 (Tages-Rollup)',
      totalTok: '812k', cost: '$5.48',
      inTok: '132k', cacheTok: '504k', thinkTok: '112k', outTok: '64k',
      cachePct: 79, savedUsd: '$2.42', calls: '46 Modell-Turns · M-04 + M-03', medianDelta: '-22% Kosten dank Prompt-Cache',
      models: [
        { name: 'claude-4.5-sonnet', tier: 'medium', role: 'UI, Concept-Workbench & Chat', tok: '382k', cost: '$2.24', pct: 47 },
        { name: 'opus-4.6',          tier: 'high',   role: 'Team-Chef Autonomie & Review', tok: '264k', cost: '$2.18', pct: 33 },
        { name: 'gpt-6.2-sol',       tier: 'high',   role: 'Task-Detail & Project Scope',  tok: '166k', cost: '$1.06', pct: 20 },
      ],
    },
    'day:DAY-1212': {
      title: 'Gestern · Samstag, 12. Dez 2026 (Tages-Rollup)',
      totalTok: '648k', cost: '$4.12',
      inTok: '110k', cacheTok: '398k', thinkTok: '88k', outTok: '52k',
      cachePct: 78, savedUsd: '$1.75', calls: '31 Modell-Turns · M-02', medianDelta: '-18% vs. Wochen-Schnitt',
      models: [
        { name: 'gpt-6.2-sol',       tier: 'high',   role: '5-Host Ops & k3s Telemetry',   tok: '390k', cost: '$2.32', pct: 60 },
        { name: 'claude-4.5-sonnet', tier: 'medium', role: '1,240-Card Median Analytics',  tok: '208k', cost: '$1.42', pct: 32 },
        { name: 'gpt-6.2-mini',      tier: 'low',    role: 'Snapshot Aggregation',         tok: '50k',  cost: '$0.38', pct: 8 },
      ],
    },
    'day:DAY-1210': {
      title: 'Donnerstag, 10. Dez 2026 (Tages-Rollup)',
      totalTok: '520k', cost: '$3.28',
      inTok: '92k', cacheTok: '312k', thinkTok: '74k', outTok: '42k',
      cachePct: 77, savedUsd: '$1.31', calls: '24 Modell-Turns · M-01', medianDelta: 'Baseline-Woche',
      models: [
        { name: 'gpt-6.2-sol',       tier: 'high',   role: 'Universal Versioning Schema',  tok: '310k', cost: '$1.84', pct: 60 },
        { name: 'opus-4.6',          tier: 'high',   role: 'Org & Change Steward Charter', tok: '210k', cost: '$1.44', pct: 40 },
      ],
    },
    'milestone:M-04': {
      title: 'Meilenstein M-04 · Konzept-Workflow & Iframes',
      totalTok: '346k', cost: '$2.38',
      inTok: '58k', cacheTok: '212k', thinkTok: '48k', outTok: '28k',
      cachePct: 78, savedUsd: '$0.94', calls: '18 Turns · 5 Dateien', medianDelta: '0 Operator-Blocker',
      models: [
        { name: 'claude-4.5-sonnet', tier: 'medium', role: 'Iframe Comparator & Team-Chat', tok: '192k', cost: '$1.16', pct: 55 },
        { name: 'opus-4.6',          tier: 'high',   role: 'DEC-55/56 & Provider Rules',   tok: '112k', cost: '$0.96', pct: 32 },
        { name: 'gpt-6.2-sol',       tier: 'medium', role: 'Regression Verification',      tok: '42k',  cost: '$0.26', pct: 13 },
      ],
    },
    'milestone:M-03': {
      title: 'Meilenstein M-03 · Clarity Task-Detail & Scope',
      totalTok: '466k', cost: '$3.10',
      inTok: '74k', cacheTok: '292k', thinkTok: '64k', outTok: '36k',
      cachePct: 80, savedUsd: '$1.48', calls: '28 Turns · 14 Dateien', medianDelta: 'High Cache Reuse',
      models: [
        { name: 'gpt-6.2-sol',       tier: 'high',   role: 'Task-Detail & Project Scope',  tok: '248k', cost: '$1.62', pct: 53 },
        { name: 'claude-4.5-sonnet', tier: 'medium', role: 'Agent Chat Hub & Dock UI',     tok: '174k', cost: '$1.08', pct: 37 },
        { name: 'opus-4.6',          tier: 'high',   role: 'UX Coherence Audit',           tok: '44k',  cost: '$0.40', pct: 10 },
      ],
    },
    'milestone:M-02': {
      title: 'Meilenstein M-02 · 5-Host Fleet & k3s',
      totalTok: '648k', cost: '$4.12',
      inTok: '110k', cacheTok: '398k', thinkTok: '88k', outTok: '52k',
      cachePct: 78, savedUsd: '$1.75', calls: '31 Turns · 12 Dateien', medianDelta: '-18% Kosten vs. Schnitt',
      models: [
        { name: 'gpt-6.2-sol',       tier: 'high',   role: '5-Host Cluster & Cockpit',     tok: '390k', cost: '$2.32', pct: 60 },
        { name: 'claude-4.5-sonnet', tier: 'medium', role: 'Journey Distribution Charts',  tok: '208k', cost: '$1.42', pct: 32 },
        { name: 'gpt-6.2-mini',      tier: 'low',    role: 'Data Fixture Formatting',      tok: '50k',  cost: '$0.38', pct: 8 },
      ],
    },
    'milestone:M-01': {
      title: 'Meilenstein M-01 · Versionierung & Steward',
      totalTok: '520k', cost: '$3.28',
      inTok: '92k', cacheTok: '312k', thinkTok: '74k', outTok: '42k',
      cachePct: 77, savedUsd: '$1.31', calls: '24 Turns · 11 Dateien', medianDelta: 'Baseline-Meilenstein',
      models: [
        { name: 'gpt-6.2-sol',       tier: 'high',   role: 'Version Pin & Wiki Tree',      tok: '310k', cost: '$1.84', pct: 60 },
        { name: 'opus-4.6',          tier: 'high',   role: 'Org Steward Blast Radius',     tok: '210k', cost: '$1.44', pct: 40 },
      ],
    },
    'dec:DEC-55': {
      title: 'Entscheidungs-Kosten DEC-55 (Rechte im Chat)',
      totalTok: '44k', cost: '$0.31',
      inTok: '10k', cacheTok: '24k', thinkTok: '6k', outTok: '4k',
      cachePct: 71, savedUsd: '$0.12', calls: '3 Turns · autonom durch Team-Chef', medianDelta: 'Günstig · kein Human-Wait',
      models: [
        { name: 'opus-4.6',          tier: 'high',   role: 'Chief of staff + AGT-5008 Fit', tok: '26k', cost: '$0.21', pct: 59 },
        { name: 'claude-4.5-sonnet', tier: 'medium', role: 'Security Second-Opinion',      tok: '18k', cost: '$0.10', pct: 41 },
      ],
    },
    'dec:DEC-56': {
      title: 'Entscheidungs-Kosten DEC-56 (CLI vs. Produkt API)',
      totalTok: '62k', cost: '$0.44',
      inTok: '14k', cacheTok: '34k', thinkTok: '9k', outTok: '5k',
      cachePct: 70, savedUsd: '$0.16', calls: '4 Turns · ToS + TTFT Analyse', medianDelta: 'Spart ~78% TTFT lokal',
      models: [
        { name: 'opus-4.6',          tier: 'high',   role: 'Security Counsel ToS Matrix',  tok: '38k', cost: '$0.31', pct: 61 },
        { name: 'gpt-6.2-sol',       tier: 'medium', role: 'TTFT Benchmark (Claude/Codex/agy)', tok: '24k', cost: '$0.13', pct: 39 },
      ],
    },
    'quota:fleet': {
      title: 'Workspace Quota & Token-Mix (5 Hosts)',
      totalTok: '22.4m (24h)', cost: '$67.10',
      inTok: '4.1m', cacheTok: '14.2m', thinkTok: '2.6m', outTok: '1.5m',
      cachePct: 78, savedUsd: '$38.40', calls: '1,420 Agent-Turns · 5 Hosts', medianDelta: 'Codex 73% · Claude 23% Quota',
      models: [
        { name: 'gpt-6.2-sol',       tier: 'high',   role: 'Backend, Gates & Ops',         tok: '12.1m', cost: '$34.20', pct: 54 },
        { name: 'claude-4.5-sonnet', tier: 'medium', role: 'UI, Concept & Chat',           tok: '6.8m',  cost: '$19.80', pct: 30 },
        { name: 'opus-4.6',          tier: 'high',   role: 'Second Opinion & Security',    tok: '3.5m',  cost: '$13.10', pct: 16 },
      ],
    },
  };

  const DECISION_PROFILES = {
    'DEC-55': {
      id: 'DEC-55', status: '⚡ Autonom entschieden', statusTone: 'ok',
      decider: 'Chief of staff @ v3 (autonom)', secondOp: 'Second opinion @ v2: Zugestimmt',
      question: 'Wie vergibst oder entziehst du Team-Member-Rechte im Chat (gekoppelt mit AGT-5008)?',
      chosen: 'Inline Rechte-Karte + T1/T2 Bestätigung (sichtbare Rechte-Matrix an der Session)',
      rejected: 'Reines Slash-Kommando (/grant /revoke) ohne visuelles Panel',
      rationale: 'Volle Transparenz direkt im Chat-Header und automatisches Audit-Log vor jedem AGT-5008 Aktionsvorschlag.',
      tokens: '44k tok · $0.31', models: 'opus-4.6 (59%) + claude-4.5-sonnet (41%)',
      pins: ['Chief of staff @ v3', 'AGT-5017 @ v1', 'AGT-5008 @ draft'],
      impact: 'Entblockt AGT-5019 sofort; jederzeit per Veto überschreibbar.',
    },
    'DEC-56': {
      id: 'DEC-56', status: '⚡ Autonom entschieden', statusTone: 'ok',
      decider: 'Chief of staff @ v3 (autonom)', secondOp: 'Security Counsel: ToS-konform ✓',
      question: 'Sitzungsarchitektur für Team-Member-Chats: Eigene Installation vs. Studio als Produkt?',
      chosen: 'Hybrid: Eigene Installation nutzt warme CLI-Sessions (0.5–0.9 s TTFT); Produkt nutzt API Direct & agy',
      rejected: 'Überall nur API Direct (verschenkt vorhandene lokale Subscriptions & Speed)',
      rationale: 'Maximiert Antworttempo lokal (-78% TTFT) und vermeidet rechtliche ToS-Verstöße im gehosteten Multi-Tenant-Produkt.',
      tokens: '62k tok · $0.44', models: 'opus-4.6 (61%) + gpt-6.2-sol (39%)',
      pins: ['Security policy @ v2', 'Cost controller @ v2', '03-sessions-rules @ v1'],
      impact: 'Ermöglicht AGT-5018/5019 parallele Umsetzung ohne Compliance-Risiko.',
    },
    'DEC-51': {
      id: 'DEC-51', status: '⏳ Offen (Eskaliert)', statusTone: 'warn',
      decider: 'Wartet auf Owner (Empfehlung: Quality lead @ v3)', secondOp: 'Ops Lead: Bereit für 4 Shards',
      question: 'Release Gate e1aaf37af entblocken: 4 parallele Test-Shards vs. 900s Timeout erhöhen?',
      chosen: 'Empfohlen: 4 parallele Test-Shards + deterministic NpgsqlConnection.ClearPool',
      rejected: 'Timeout auf 1800s anheben (verdeckt Pool-Lock auf kori-gate)',
      rationale: 'Kürzt Verifikationslaufzeit auf kori-gate von 15.2m auf ~4.8m und hält RAM unter 22 GiB.',
      tokens: '482k tok · $3.12', models: 'gpt-6.2-sol (64%) + opus-4.6 (23%) + mini (13%)',
      pins: ['Quality lead @ v3', 'G2 @ v2', 'kori-gate (24c/48G)'],
      impact: 'Behebt Release Hold auf AGT-4966.',
    },
    'DEC-49': {
      id: 'DEC-49', status: '⏳ Offen (Security)', statusTone: 'warn',
      decider: 'Wartet auf Owner (Security SM-12)', secondOp: 'Second opinion @ v2: External KMS Pflicht',
      question: 'SM-12 Key Placement: Externes KMS Envelope vs. host-gebundener Keystore?',
      chosen: 'Empfohlen: Externes KMS Envelope (SM-1 compliant)',
      rejected: 'Host-lokaler Keystore (bricht Multi-Node Pod-Migration auf k3s)',
      rationale: 'Garantiert portables Secret Fencing über alle 5 Cluster-Hosts hinweg.',
      tokens: '615k tok · $3.74', models: 'opus-4.6 (59%) + gpt-6.2-sol (41%)',
      pins: ['Second opinion @ v2', 'SM-1 @ v2', 'AGT-W3473 @ v3 (stale)'],
      impact: 'Entblockt AGT-3383 auf k3s-node-01.',
    },
    'DEC-50': {
      id: 'DEC-50', status: '⏳ Offen (R3 Policy)', statusTone: 'warn',
      decider: 'Wartet auf Owner (Cost controller @ v2)', secondOp: 'Org Steward: R3 Honest Data ✓',
      question: '42m Quota-Telemetrie-Lücke während Runner-Neustart: Lücke zeigen vs. interpolieren?',
      chosen: 'Empfohlen: Lücke explizit als unknown ausweisen (R3 Regel)',
      rejected: 'Lineare Interpolation (verfälscht historische Budget-Audits)',
      rationale: 'R3 verbietet geschätzte Metriken als echte Messwerte darzustellen.',
      tokens: '84k tok · $0.49', models: 'gpt-6.2-sol (72%) + gpt-6.2-mini (28%)',
      pins: ['Cost controller @ v2', 'G4 @ v2', 'R3 Rule'],
      impact: 'Schließt SPA-86 Telemetry Audit.',
    },
    'DEC-48': {
      id: 'DEC-48', status: '✓ Approved (10 Dec)', statusTone: 'ok',
      decider: 'Owner (CHG-14 getrackt)', secondOp: 'Org & Change Steward v1: Trade-off beobachtet',
      question: 'Visual-Proof-Pflicht und Semantic Checklist vor Accept-Verdict durch Quality lead?',
      chosen: 'Visual Proof Gate + Eskalation bei >15% Layout-Delta aktiviert',
      rejected: 'Rein automatisches Accept nach grüner Unit-Suite',
      rationale: 'Senkte fehlerhafte Passes um -80% (10→2/Woche), erhöhte Human Review um +14 Karten.',
      tokens: '310k tok · $1.94', models: 'opus-4.6 (52%) + claude-4.5-sonnet (48%)',
      pins: ['Quality lead @ v3', 'G2 @ v2', 'AGT-W3473 @ v4'],
      impact: 'Gemessen via CHG-14 · Tuning-Vorschlag prompt-review v5 offen.',
    },
  };

  function synthesizeTokenProfile(key, labelText) {
    if (TOKEN_PROFILES[key]) return TOKEN_PROFILES[key];
    // Parse dynamic counts like "+16.4k tok", "194k", "$1.42", "5.8m"
    const mTok = String(labelText || key || '').match(/([+]?\d+(?:\.\d+)?)\s*([km])/i);
    const mUsd = String(labelText || '').match(/\$(\d+(?:\.\d+)?)/);
    const tokStr = mTok ? `${mTok[1].replace('+', '')}${mTok[2].toLowerCase()}` : (key.includes('$') ? '—' : '42k');
    const usdStr = mUsd ? `$${mUsd[1]}` : '$0.28';
    const isLarge = tokStr.endsWith('m');
    return {
      title: `Token & Modell-Aufschlüsselung (${tokStr !== '—' ? tokStr + ' tok' : usdStr})`,
      totalTok: tokStr,
      cost: usdStr,
      inTok: '22%', cacheTok: '54%', thinkTok: '15%', outTok: '9%',
      cachePct: 71,
      savedUsd: isLarge ? '$6.40' : '$0.14',
      calls: 'Kontext-gepinnt · Prompt-Cache aktiv',
      medianDelta: 'Plan-Budget eingehalten',
      models: [
        { name: 'gpt-6.2-sol',       tier: 'high',   role: 'Ausführung & Analyse', tok: '56%', cost: '~55%', pct: 56 },
        { name: 'claude-4.5-sonnet', tier: 'medium', role: 'Struktur & Review',    tok: '31%', cost: '~30%', pct: 31 },
        { name: 'opus-4.6',          tier: 'high',   role: 'Guardrail / Check',    tok: '13%', cost: '~15%', pct: 13 },
      ],
    };
  }

  function synthesizeDecisionProfile(decId, labelText) {
    const cleanId = String(decId || '').toUpperCase();
    if (DECISION_PROFILES[cleanId]) return DECISION_PROFILES[cleanId];
    return {
      id: cleanId || 'DEC',
      status: '✓ Dokumentierte Entscheidung',
      statusTone: 'info',
      decider: 'Team-Chef / Owner (Version-Pinned)',
      secondOp: 'Org & Change Steward v1: Gelesen',
      question: labelText || `Historischer Entscheid ${cleanId}`,
      chosen: 'Mit expliziten Artefakt-Versionen (vN) und Impact-Link festgeschrieben',
      rejected: 'Ungepinnte Ad-hoc-Änderung ohne Audit-Trail',
      rationale: 'Stellt sicher, dass frühere Entscheide auch nach Rollen- oder Doku-Updates nachvollziehbar bleiben.',
      tokens: '54k tok · $0.36',
      models: 'claude-4.5-sonnet + gpt-6.2-sol',
      pins: ['G2 @ v2', 'AGT-W3473 @ v4'],
      impact: 'Siehe Change Impact Monitor für gemessene Vorher/Nachher-Effekte.',
    };
  }

  function renderTokenPopover(key, labelText) {
    const p = synthesizeTokenProfile(key, labelText);
    return `
      <div style="display:flex;align-items:center;justify-content:space-between;gap:8px">
        <strong style="color:var(--fg-strong);font-size:12.5px;line-height:1.25">${esc(p.title)}</strong>
        <span class="badge ok mono" style="flex-shrink:0">${esc(p.totalTok)} · ${esc(p.cost)}</span>
      </div>
      <div>
        <div class="hv-seg-bar" aria-label="Token-Zusammensetzung">
          <span class="hv-s-in" style="width:20%" title="Input (Fresh)"></span>
          <span class="hv-s-cache" style="width:52%" title="Cached"></span>
          <span class="hv-s-think" style="width:18%" title="Thinking"></span>
          <span class="hv-s-out" style="width:10%" title="Output"></span>
        </div>
        <div style="display:flex;justify-content:space-between;gap:6px;flex-wrap:wrap;font-size:10.5px;margin-top:5px" class="mono">
          <span><i class="hv-dot in"></i>In ${esc(p.inTok)}</span>
          <span><i class="hv-dot cache"></i>Cache ${esc(p.cacheTok)}</span>
          <span><i class="hv-dot think"></i>Think ${esc(p.thinkTok)}</span>
          <span><i class="hv-dot out"></i>Out ${esc(p.outTok)}</span>
        </div>
      </div>
      <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;padding:4px 7px;border-radius:6px;background:var(--state-ok-bg);font-size:11px">
        <strong style="color:var(--state-ok)">⚡ ${p.cachePct}% Cache-Hit</strong>
        <span class="mono" style="color:var(--fg-strong)">spart ${esc(p.savedUsd)}</span>
      </div>
      <div style="display:flex;flex-direction:column;gap:4px">
        <div class="dim" style="font-size:10.5px;font-weight:700;text-transform:uppercase;letter-spacing:0.04em">Beteiligte Modelle &amp; Anteil</div>
        ${p.models.map(m => `
          <div class="hv-model-row">
            <span class="mono" style="font-weight:650;color:var(--fg-strong)">${esc(m.name)}</span>
            <span class="dim" style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(m.role)}</span>
            <span class="mono dim">${esc(m.tok)}</span>
            <span class="mono" style="font-weight:650;color:var(--fg-strong);text-align:right">${esc(m.cost)}</span>
          </div>
        `).join('')}
      </div>
      <div class="mono dim" style="display:flex;justify-content:space-between;gap:6px;border-top:1px solid var(--border-subtle);padding-top:5px;font-size:10.5px">
        <span>${esc(p.calls)}</span>
        <span>${esc(p.medianDelta)}</span>
      </div>
    `;
  }

  function renderDecisionPopover(decId, labelText) {
    const d = synthesizeDecisionProfile(decId, labelText);
    return `
      <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;flex-wrap:wrap">
        <span class="mono" style="font-weight:750;color:var(--accent-strong);font-size:12.5px">${esc(d.id)}</span>
        <span class="badge ${d.statusTone}">${esc(d.status)}</span>
      </div>
      <div style="font-weight:650;color:var(--fg-strong);font-size:12.5px;line-height:1.3">${esc(d.question)}</div>
      <div style="display:flex;flex-direction:column;gap:4px;font-size:11.5px">
        <div style="padding:5px 7px;border-radius:6px;background:var(--state-ok-bg);border:1px solid var(--state-ok-border)">
          <strong style="color:var(--state-ok)">✓ Gewählt:</strong> ${esc(d.chosen)}
        </div>
        <div style="padding:4px 7px;border-radius:6px;background:var(--bg-subtle);border:1px solid var(--border-subtle)" class="dim">
          <strong>✕ Verworfen:</strong> ${esc(d.rejected)}
        </div>
      </div>
      <div style="font-size:11.5px;color:var(--fg)"><strong>Begründung:</strong> ${esc(d.rationale)}</div>
      <div style="display:grid;gap:3px;padding:6px 8px;border-radius:6px;background:var(--bg-subtle);font-size:11px">
        <div><strong>Entscheider:</strong> ${esc(d.decider)}</div>
        <div class="dim">${esc(d.secondOp)}</div>
        <div class="mono"><strong>Kosten/Modelle:</strong> ${esc(d.tokens)} (${esc(d.models)})</div>
      </div>
      <div style="display:flex;flex-wrap:wrap;gap:4px">
        ${d.pins.map(p => `<span class="ver-chip current" style="font-size:10px">${esc(p)}</span>`).join('')}
      </div>
      <div class="dim" style="font-size:11px;border-top:1px solid var(--border-subtle);padding-top:4px">${esc(d.impact)}</div>
    `;
  }

  let popEl = null;
  let showTimer = null;
  let hideTimer = null;
  let activeAnchor = null;

  function ensurePopover() {
    if (!popEl) {
      popEl = document.createElement('div');
      popEl.id = 'studioHoverPopover';
      popEl.className = 'hv-popover';
      popEl.setAttribute('role', 'tooltip');
      popEl.hidden = true;
      popEl.addEventListener('mouseenter', () => clearTimeout(hideTimer));
      popEl.addEventListener('mouseleave', () => scheduleHide());
      document.body.appendChild(popEl);
    }
    return popEl;
  }

  function positionPopover(anchor) {
    if (!popEl || !anchor) return;
    const rect = anchor.getBoundingClientRect();
    const pad = 10;
    popEl.hidden = false;
    const popRect = popEl.getBoundingClientRect();
    let top = rect.bottom + 8;
    if (top + popRect.height > window.innerHeight - pad) {
      top = Math.max(pad, rect.top - popRect.height - 8);
    }
    let left = rect.left;
    if (left + popRect.width > window.innerWidth - pad) {
      left = Math.max(pad, window.innerWidth - popRect.width - pad);
    }
    if (left < pad) left = pad;
    popEl.style.top = Math.round(top) + 'px';
    popEl.style.left = Math.round(left) + 'px';
  }

  function showFor(anchor) {
    const el = ensurePopover();
    const tokKey = anchor.getAttribute('data-hover-tok');
    const decKey = anchor.getAttribute('data-hover-dec');
    const lbl = anchor.getAttribute('data-hover-label') || anchor.textContent.trim();
    if (!tokKey && !decKey) return;
    activeAnchor = anchor;
    el.innerHTML = tokKey ? renderTokenPopover(tokKey, lbl) : renderDecisionPopover(decKey, lbl);
    positionPopover(anchor);
  }

  function scheduleHide() {
    clearTimeout(showTimer);
    clearTimeout(hideTimer);
    hideTimer = setTimeout(() => {
      if (popEl) popEl.hidden = true;
      activeAnchor = null;
    }, 150);
  }

  function initEvents() {
    if (window.__STUDIO_HOVER_BOUND) return;
    window.__STUDIO_HOVER_BOUND = true;
    document.addEventListener('mouseover', e => {
      const target = e.target.closest?.('[data-hover-tok], [data-hover-dec]');
      if (!target) return;
      clearTimeout(hideTimer);
      clearTimeout(showTimer);
      if (activeAnchor === target && popEl && !popEl.hidden) return;
      showTimer = setTimeout(() => showFor(target), 95);
    });
    document.addEventListener('mouseout', e => {
      const target = e.target.closest?.('[data-hover-tok], [data-hover-dec]');
      if (!target) return;
      const to = e.relatedTarget;
      if (to && (target.contains(to) || (popEl && popEl.contains(to)))) return;
      scheduleHide();
    });
    document.addEventListener('focusin', e => {
      const target = e.target.closest?.('[data-hover-tok], [data-hover-dec]');
      if (target) showFor(target);
    });
    document.addEventListener('focusout', e => {
      const target = e.target.closest?.('[data-hover-tok], [data-hover-dec]');
      if (target) scheduleHide();
    });
  }

  // Universal post-render decorator across all views (Taskboard, Decisions, Chat, Progress, Ops, Team)
  function enrich(root) {
    initEvents();
    const scope = root || document;
    scope.querySelectorAll('[data-hover-tok], [data-hover-dec]').forEach(el => el.classList.add('hv-chip'));

    const candidates = scope.querySelectorAll('.sym, .td-meta-chip, .ac-turn-foot, .ac-dock-telemetry, .quota-pill, .ver-chip, .badge, strong.mono, a.mono, button.attention-chip, .hc-decision');
    candidates.forEach(el => {
      if (el.hasAttribute('data-hover-tok') || el.hasAttribute('data-hover-dec')) return;
      const txt = (el.textContent || '').trim();
      if (!txt || txt.length > 90) return;

      const decMatch = txt.match(/\b(DEC-\d+)\b/i);
      if (decMatch) {
        el.setAttribute('data-hover-dec', decMatch[1].toUpperCase());
        el.classList.add('hv-chip');
        return;
      }

      const isTokOrCost =
        /\b\d+(?:\.\d+)?[km]\s*tok\b/i.test(txt) ||
        /\$\d+(?:\.\d+)?/.test(txt) ||
        /\bQuota:\b/i.test(txt) ||
        (el.classList.contains('sym') && /Total card tokens/i.test(el.getAttribute('title') || ''));

      if (isTokOrCost) {
        const card = el.closest('[data-inspect-task]');
        const ses = el.closest('[data-ac-sel-ses], .ac-dock');
        let tokKey = 'inline:' + txt.slice(0, 28);
        if (card) tokKey = 'task:' + card.getAttribute('data-inspect-task');
        else if (/Quota:/i.test(txt)) tokKey = 'quota:fleet';
        else if (ses && txt.includes('tok')) tokKey = 'inline:' + txt.slice(0, 28);
        el.setAttribute('data-hover-tok', tokKey);
        el.setAttribute('data-hover-label', txt);
        el.classList.add('hv-chip');
      }
    });
  }

  window.STUDIO_HOVER_CARDS = {
    enrich,
    showFor,
    hide() { if (popEl) popEl.hidden = true; },
  };
})();
