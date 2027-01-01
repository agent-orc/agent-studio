// ============================================================================
// Agent Studio — Progress & Story (Curated by Evolution Chronicler @ v1)
// Purpose:
//   When teams evolve autonomously and Team-Chefs decide without blocking the
//   Operator, the Operator still needs a condensed, visual, auditable story:
//   - What decisions were taken autonomously & why (Team-Chef Pitch + Veto)
//   - UI Before/After screenshots & live After iframe comparison
//   - Quantitative Code Diff (+LOC / -LOC / files / tests) & Milestone Digest
// ============================================================================
(function () {
  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  const evState = {
    filter: 'all',          // all | auto | ui | ops | unread
    ack: {},                // milestoneId -> true
    vetos: {},              // milestoneId -> string[]
    vetoFormOpen: null,     // milestoneId | null
    liveAfterOpen: {},      // milestoneId -> true
  };

  const SYSTEM_DIFF_AREAS = [
    { area: 'UI, Konzept-Workflow & Iframes', add: 3680, del: 620, files: 11, tone: 'accent', note: 'Konzept-TODO ohne Escalated, AGT-5017 Workbench, 2-Iframe Vergleich' },
    { area: 'Team-Member-Chat & Routing',      add: 2140, del: 410, files: 8,  tone: 'info',   note: '@name/Kontext-Routing, ⇄ Übergabe, Gedächtnis R/W & Rechte-Panel' },
    { area: 'Governance, Versionen & Story',   add: 1490, del: 380, files: 12, tone: 'ok',     note: 'Org & Change Steward v1, Evolution Chronicler v1, Immutable Pins' },
    { area: 'Operations, k3s & Analytics',     add: 1110, del: 530, files: 11, tone: 'warn',   note: '5-Host Fleet Telemetry, k3s Canary Jobs, 1,240-Card Median Analytics' },
  ];

  const MILESTONES = [
    {
      id: 'M-04',
      dayId: 'DAY-1213',
      dayTitle: 'Heute · Sonntag, 13. Dez 2026',
      dayTokId: 'day:DAY-1213',
      dayTokLabel: '812k tok · $5.48 · 3 Modelle',
      tokId: 'milestone:M-04',
      tokLabel: '346k tok · $2.38',
      date: 'Heute · 21:20',
      category: 'ui',
      autonomy: 'team-chef',
      decidedBy: 'Chief of staff @ v3 (autonom)',
      secondOpinion: 'Second opinion @ v2 · Zugestimmt',
      title: 'Konzept-Workflow (ohne Escalated), AGT-5017 Team-Chat & HTML-Iframe-Vergleich',
      pitch: 'Konzeptkarten blockieren das Tagesgeschäft nicht mehr und eskalieren nie rot. Team-Chef hat DEC-55 (Inline Rechte) & DEC-56 (Hybrid warme CLIs lokal / API im Produkt) direkt freigegeben, damit AGT-5018 & AGT-5019 starten können.',
      decisions: [
        { key: 'DEC-55', choice: 'Inline Rechte-Karte (mit AGT-5008)', href: '#decisions' },
        { key: 'DEC-56', choice: 'Hybrid: lokal warm ~0.6 s · Produkt API/agy', href: '#decisions' },
        { key: 'AGT-5017', choice: 'Konzept & Iframe-Vergleich bereit', href: '#tasks/AGT-5017' },
      ],
      beforeShot: '../baseline-shots/taskboard.png',
      beforeLabel: 'Vorher · Taskboard Inc 0 (Konzepte gingen unter / wirkten wie Alarme)',
      afterRoute: 'index.html#tasks/AGT-5017',
      afterTitle: 'Nachher · AGT-5017 Konzept-Modus + 2-Iframe Vergleich',
      afterHighlights: [
        '3-Spalten Operator-Postfach trennt Konzept-TODOs sauber von Escalated',
        'Live Team-Chat (SES-108): @-Routing, ⇄ Übergabe, Gedächtnis & Rechte-Toggle',
        'Karten-abhängiger Iframe-Tab vergleicht Chat 0.6.0 vs >0.7.0 direkt Side-by-Side',
      ],
      uiDiff: { screensChanged: 4, newModules: 2, visualDelta: '+22.6% UI-Struktur', regressions: '0' },
      codeDiff: { add: 1940, del: 185, files: 5, tests: '100% (0 Console Errors)' },
      files: [
        { path: 'prototype-inc2/concept-workbench.js', add: 693, del: 0, note: 'Konzept-Review, TTFT & Iframe-Comparator' },
        { path: 'prototype-inc2/agent-chat.js',        add: 309, del: 22, note: 'Team-Routing, Gedächtnis, Übergabe & Rechte' },
        { path: 'prototype-inc2/index.html',           add: 189, del: 3,  note: 'Operator-Postfach & ruhige Konzept-Review Lane' },
        { path: 'prototype-inc2/data-inc2.js',         add: 42,  del: 2,  note: 'AGT-5017 + HTML-Previews + Chronicler' },
      ],
    },
    {
      id: 'M-03',
      dayId: 'DAY-1213',
      dayTitle: 'Heute · Sonntag, 13. Dez 2026',
      dayTokId: 'day:DAY-1213',
      dayTokLabel: '812k tok · $5.48 · 3 Modelle',
      tokId: 'milestone:M-03',
      tokLabel: '466k tok · $3.10',
      date: '13 Dec · 19:45',
      category: 'ui',
      autonomy: 'team-chef',
      decidedBy: 'Chief of staff @ v3 + Studio eng lead @ v4',
      secondOpinion: 'Design lead @ v4 · Abgenommen',
      title: 'Vollständiges Clarity Task-Detail, Projekt-Scope & globale Chat-Sessions',
      pitch: 'Chat-Sessions aus VS Code / Antigravity liegen jetzt zentral unter #chat und im rechten Dock (Ctrl+J) direkt neben Code-Diff, Pipeline-Phasen und Token-Metriken.',
      decisions: [
        { key: 'AGT-4778', choice: 'Clarity Flow v2 + Code-Diff Split', href: '#tasks/AGT-4778' },
        { key: 'SES-107',  choice: 'Global Dock + #chat Session-Hub', href: '#chat' },
      ],
      beforeShot: '../baseline-shots/overview.png',
      beforeLabel: 'Vorher · Overview ohne Chat-Dock & Projekt-Scope-Menü',
      afterRoute: 'index.html#tasks/AGT-4778',
      afterTitle: 'Nachher · Clarity Task-Detail + Live Token/Pipeline',
      afterHighlights: [
        'Dynamic Left Rail passt sich Installation → Workspace → Projekt (AGT/TE/AIP/MEMO) an',
        'Full Task Detail (#tasks/AGT-4778) mit Split Code-Diff, Timeline & Token-Breakdown',
        'Alle Chat-Sessions mit Cache-Hit, Kosten ($), Tool-Calls & Action-Approvals',
      ],
      uiDiff: { screensChanged: 5, newModules: 3, visualDelta: '+19.1% UI-Struktur', regressions: '0' },
      codeDiff: { add: 3120, del: 610, files: 14, tests: '100% (14 Requests HTTP 200)' },
      files: [
        { path: 'prototype-inc2/task-detail-pro.js',   add: 1580, del: 240, note: 'Clarity Flow v2 & Pipeline/Token-Ansicht' },
        { path: 'prototype-inc2/project-scope.js',     add: 1266, del: 180, note: '3-Ebenen Scope & dynamische Navigation' },
        { path: 'prototype-inc2/agent-chat.js',        add: 980,  del: 110, note: 'Dock + Session-Hub + Action Approvals' },
      ],
    },
    {
      id: 'M-02',
      dayId: 'DAY-1212',
      dayTitle: 'Gestern · Samstag, 12. Dez 2026',
      dayTokId: 'day:DAY-1212',
      dayTokLabel: '648k tok · $4.12 · 3 Modelle',
      tokId: 'milestone:M-02',
      tokLabel: '648k tok · $4.12',
      date: '12 Dec · 16:30',
      category: 'ops',
      autonomy: 'team-chef',
      decidedBy: 'Chief of staff @ v3 + Ops & Release Lead',
      secondOpinion: 'Quality lead @ v3 · Verifiziert',
      title: '5-Host Flotte, k3s Canary Zielbild & 1.240-Card Journey-Analytics',
      pitch: 'Statt nur einem Host zeigt das Monitoring jetzt alle 5 Compute-Hosts (inkl. kori-gate 94%-Peak-Korrelation) plus Zeitreihen für CPU/RAM, Storage & Coding-Slots.',
      decisions: [
        { key: 'DEC-51', choice: '4 Parallel-Shards auf kori-gate (15.2m → 4.8m)', href: '#operations' },
        { key: 'G2',     choice: '1.240-Card Median Analytics live', href: '#insights/journey' },
      ],
      beforeShot: '../baseline-shots/operations.png',
      beforeLabel: 'Vorher · Single-Host Snapshot ohne k3s & Zeitreihe',
      afterRoute: 'index.html#operations',
      afterTitle: 'Nachher · 5-Host Fleet, k3s Pods & Slot-Metriken',
      afterHighlights: [
        'Installation Cockpit (#installation) mit CPU/RAM/Disk-Zeitreihen & Coding-Slots',
        'k3s KubernetesJobExecutor Canary Pods & Isolation-Fencing sichtbar',
        'Cohort Journey Analytics über 1.240 abgeschlossene Karten mit Median-Verteilung',
      ],
      uiDiff: { screensChanged: 3, newModules: 2, visualDelta: '+16.8% UI-Struktur', regressions: '0' },
      codeDiff: { add: 2040, del: 690, files: 12, tests: '98.4% grün' },
      files: [
        { path: 'prototype-inc2/ops-telemetry.js',        add: 820, del: 210, note: '5-Host Cluster & Zeitreihen' },
        { path: 'prototype-inc2/installation-cockpit.js', add: 690, del: 180, note: 'CPU/Disk/Slot Auslastung' },
        { path: 'prototype-inc2/journeys-analytics.js',   add: 530, del: 300, note: 'Cohort & Median-Charting' },
      ],
    },
    {
      id: 'M-01',
      dayId: 'DAY-1210',
      dayTitle: 'Donnerstag, 10. Dez 2026',
      dayTokId: 'day:DAY-1210',
      dayTokLabel: '520k tok · $3.28 · 2 Modelle',
      tokId: 'milestone:M-01',
      tokLabel: '520k tok · $3.28',
      date: '10 Dec · 08:15',
      category: 'ops',
      autonomy: 'owner',
      decidedBy: 'Owner · bestätigt durch Org & Change Steward v1',
      secondOpinion: 'Org & Change Steward v1 · Trade-off dokumentiert (CHG-14)',
      title: 'Universelle Dokument-/Rollen-Versionierung & Org-Chart mit Impact Preview',
      pitch: 'Jede Änderung an Team-Rollen, Goals, Prompts oder Dokumenten erzeugt immutable vN-Pins, zeigt Blast Radius vorab und misst Vorher/Nachher-Effekte (z. B. CHG-14: -80% Fehler bei +44% Review-Queue).',
      decisions: [
        { key: 'CHG-14', choice: 'Visual Proof Gate aktiv (-80% Defekte)', href: '#monitoring/changes' },
        { key: 'CHG-12', choice: 'Org & Change Steward Rolle installiert', href: '#hierarchy' },
      ],
      beforeShot: '../baseline-shots/hierarchy.png',
      beforeLabel: 'Vorher · Statisches Org-Chart ohne Versionen & Impact-Analyse',
      afterRoute: 'index.html#monitoring/changes',
      afterTitle: 'Nachher · Versioned Org-Chart & Change Impact Monitor',
      afterHighlights: [
        'Org-Chart zeigt vN je Rolle, funktionierende Verbinderlinien & Blast-Radius-Vorschau',
        'Historische Entscheide (#decisions) bleiben an exakte Artefakt-Versionen gepinnt',
        'Dokument-Sidesheet zeigt Reader-Status, Drift & Verknüpfungsgraph',
      ],
      uiDiff: { screensChanged: 4, newModules: 1, visualDelta: '+15.2% UI-Struktur', regressions: '0' },
      codeDiff: { add: 1320, del: 455, files: 11, tests: '100% grün' },
      files: [
        { path: 'prototype-inc2/wiki-workspace.js', add: 540, del: 120, note: 'Wiki-Workspace & Seitenbaum' },
        { path: 'prototype-inc2/pages-complete.js', add: 480, del: 205, note: 'Vervollständigte Studio-Views' },
        { path: 'prototype-inc2/data-inc2.js',      add: 300, del: 130, note: 'CHG-11..14 & Version Pins' },
      ],
    },
  ];

  function render(D, state) {
    const filtered = MILESTONES.filter(m => {
      if (evState.filter === 'auto') return m.autonomy === 'team-chef';
      if (evState.filter === 'ui') return m.category === 'ui';
      if (evState.filter === 'ops') return m.category === 'ops';
      if (evState.filter === 'unread') return !evState.ack[m.id];
      return true;
    });
    const unreadCount = MILESTONES.filter(m => !evState.ack[m.id]).length;
    const autoCount = MILESTONES.filter(m => m.autonomy === 'team-chef').length;

    return `
      <div class="subnav">
        <button type="button" class="subnav-tab active">Progress &amp; Story (${MILESTONES.length} Meilensteine)</button>
        <button type="button" class="subnav-tab" data-jump-route="#decisions/activity">Decisions &amp; Team-Chef Entscheide →</button>
        <button type="button" class="subnav-tab" data-jump-route="#monitoring/changes">Change Impact Monitor →</button>
        <button type="button" class="subnav-tab" data-jump-route="#hierarchy">Org-Chart (Evolution Chronicler) →</button>
      </div>

      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">Progress &amp; Story</h1>
          <span class="page-meta">Verdichteter Entwicklungs-Digest von <strong>Evolution Chronicler @ v1</strong> · Autonome Entscheidungen, UI-Screenshots &amp; Code-Diff</span>
        </div>
        <div class="page-head-right">
          <a href="#hierarchy" class="pill-btn" style="text-decoration:none">Rolle: Evolution Chronicler @ v1</a>
          <button type="button" class="pill-btn primary" data-chat-launch="progress:digest">✦ Frag @chronicler</button>
        </div>
      </div>

      <section class="ev-autonomy-banner">
        <div style="display:flex;align-items:center;gap:10px;flex-wrap:wrap">
          <span class="badge ok">Autonome Adaptive Entwicklung</span>
          <span style="font-size:12.5px">Team-Chefs (<code>Chief of staff @ v3</code>) entscheiden auch auf Konzeptkarten selbstständig, damit Entwicklung nicht blockiert. <strong>Evolution Chronicler @ v1</strong> verdichtet hier jeden Meilenstein inkl. Vorher/Nachher-Screenshots, UI- &amp; Code-Diff für dein Audit ohne Blocker.</span>
        </div>
        <span class="mono dim" style="font-size:11.5px;white-space:nowrap">${unreadCount} ungelesen · jederzeit Veto möglich</span>
      </section>

      <section class="kpi-strip">
        <div class="kpi-card"><span class="kpi-label">Gelieferte Meilensteine (7d)</span><div class="kpi-value">${MILESTONES.length}</div><div class="kpi-sub">${autoCount}× Team-Chef autonom · 0 Blocker</div></div>
        <div class="kpi-card"><span class="kpi-label">UI-Veränderung (Visual Diff)</span><div class="kpi-value">11 Screens</div><div class="kpi-sub">+18.4% mittleres Layout-Delta · 0 Regressionen</div></div>
        <div class="kpi-card"><span class="kpi-label">Code-Delta (Verified)</span><div class="kpi-value" style="color:var(--state-ok)">+8,420 / −1,940</div><div class="kpi-sub">LOC über 42 Dateien · 98.4% Checks grün</div></div>
        <div class="kpi-card"><span class="kpi-label">Entscheidungs-Autonomie</span><div class="kpi-value">86%</div><div class="kpi-sub">Transparent gepitcht · 0 Veto aktiv</div></div>
      </section>

      <!-- System-wide Condensed Diff -->
      <section class="panel">
        <div class="panel-head">
          <div>
            <h2 class="panel-title">System-Diff nach Bereich (7-Tage-Verdichtung)</h2>
            <span class="panel-sub">Wie viel Code und UI sich je System-Schicht bewegt hat — kuratiert von Evolution Chronicler @ v1</span>
          </div>
          <span class="badge neutral">42 Dateien · Commit 6cd4125+</span>
        </div>
        <div class="panel-body" style="display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:10px">
          ${SYSTEM_DIFF_AREAS.map(a => {
            const pct = Math.min(100, Math.round((a.add / 3800) * 100));
            return `
              <div class="ev-code-bar">
                <div style="display:flex;justify-content:space-between;align-items:center;gap:6px">
                  <strong style="font-size:12.5px;color:var(--fg-strong)">${esc(a.area)}</strong>
                  <span class="mono" style="font-size:11.5px;color:var(--state-ok)">+${a.add.toLocaleString('en-US')} <span class="dim">/ −${a.del} (${a.files} Dateien)</span></span>
                </div>
                <div class="bar-track" style="height:6px"><div class="bar-fill ${a.tone === 'ok' ? 'ok' : a.tone === 'warn' ? 'warn' : ''}" style="width:${pct}%"></div></div>
                <div class="dim" style="font-size:11.5px">${esc(a.note)}</div>
              </div>
            `;
          }).join('')}
        </div>
      </section>

      <!-- Filter Strip -->
      <div class="tb-toolbar" style="margin-bottom:12px">
        <div class="toolbar-group">
          <div class="seg" role="group" aria-label="Meilenstein-Filter">
            <button type="button" class="${evState.filter === 'all' ? 'active' : ''}" data-ev-filter="all">Alle (${MILESTONES.length})</button>
            <button type="button" class="${evState.filter === 'auto' ? 'active' : ''}" data-ev-filter="auto">⚡ Team-Chef autonom (${autoCount})</button>
            <button type="button" class="${evState.filter === 'ui' ? 'active' : ''}" data-ev-filter="ui">UI &amp; Produkt</button>
            <button type="button" class="${evState.filter === 'ops' ? 'active' : ''}" data-ev-filter="ops">Ops &amp; Governance</button>
            <button type="button" class="${evState.filter === 'unread' ? 'active' : ''}" data-ev-filter="unread">Ungelesen (${unreadCount})</button>
          </div>
        </div>
        <span class="dim" style="font-size:12px">Klicke auf „Live-Nachher im Iframe laden“, um jeden historischen Screen direkt interaktiv zu prüfen.</span>
      </div>

      <!-- Milestones Grouped by Distinct Day Chapters -->
      <div>
        ${(() => {
          const dayMap = [];
          for (const m of filtered) {
            let grp = dayMap.find(g => g.dayId === m.dayId);
            if (!grp) {
              grp = { dayId: m.dayId, dayTitle: m.dayTitle, dayTokId: m.dayTokId, dayTokLabel: m.dayTokLabel, items: [], add: 0, del: 0, screens: 0 };
              dayMap.push(grp);
            }
            grp.items.push(m);
            grp.add += m.codeDiff.add;
            grp.del += m.codeDiff.del;
            grp.screens += m.uiDiff.screensChanged;
          }
          if (!dayMap.length) {
            return '<div class="panel" style="padding:18px;text-align:center" class="dim">Keine Meilensteine für diesen Filter.</div>';
          }
          return dayMap.map(day => `
            <section class="ev-day-group" aria-label="${esc(day.dayTitle)}">
              <div class="ev-day-head">
                <div style="display:flex;align-items:center;gap:10px;flex-wrap:wrap">
                  <span class="ev-day-badge">
                    <span class="dot ok"></span>
                    <span>${esc(day.dayTitle)}</span>
                  </span>
                  <span class="badge neutral">${day.items.length} ${day.items.length === 1 ? 'Meilenstein' : 'Meilensteine'}</span>
                  <span class="mono dim" style="font-size:11.5px">+${day.add.toLocaleString('en-US')} / −${day.del} LOC · ${day.screens} UI-Screens</span>
                </div>
                <span class="ver-chip current mono hv-chip" data-hover-tok="${esc(day.dayTokId)}" style="font-size:11px">⚡ ${esc(day.dayTokLabel)}</span>
              </div>
              <div class="ev-day-rail">
                ${day.items.map(m => {
                  const acked = !!evState.ack[m.id];
                  const vetos = evState.vetos[m.id] || [];
                  const showLive = !!evState.liveAfterOpen[m.id];
                  return `
                    <div class="ev-day-item">
                      <span class="ev-day-dot" aria-hidden="true"></span>
                      <article class="ev-milestone">
                        <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;flex-wrap:wrap">
                          <div style="display:flex;align-items:center;gap:7px;flex-wrap:wrap">
                            <span class="mono" style="font-weight:750;color:var(--accent-strong);font-size:13px">${esc(m.id)}</span>
                            <span class="mono dim" style="font-size:11.5px">${esc(m.date)}</span>
                            <span class="badge ${m.autonomy === 'team-chef' ? 'ok' : 'info'}">${m.autonomy === 'team-chef' ? '⚡ Team-Chef autonom' : '✓ Owner-Entscheid'}</span>
                            <span class="dim" style="font-size:11.5px">Entschieden: <strong style="color:var(--fg-strong)">${esc(m.decidedBy)}</strong></span>
                            <span class="badge neutral">${esc(m.secondOpinion)}</span>
                          </div>
                          <div style="display:flex;gap:6px;align-items:center">
                            <span class="ver-chip mono hv-chip" data-hover-tok="${esc(m.tokId)}" style="font-size:10.5px">${esc(m.tokLabel)}</span>
                            ${vetos.length ? `<span class="badge warn">${vetos.length} Nachjustierung</span>` : acked ? `<span class="badge ok">Gesehen ✓</span>` : `<span class="badge info">Neu im Digest</span>`}
                          </div>
                        </div>

                        <h2 style="margin:0;font-size:16px;color:var(--fg-strong)">${esc(m.title)}</h2>

                        <!-- Team-Chef Pitch & Transparent Decision Trail -->
                        <div class="ev-pitch">
                          <div style="font-size:12.5px">
                            <strong style="color:var(--fg-strong)">Team-Chef Pitch (Ergebnis &amp; Nutzen):</strong> ${esc(m.pitch)}
                          </div>
                          <div style="display:flex;gap:6px;flex-wrap:wrap;align-items:center">
                            ${m.decisions.map(d => `<a href="${esc(d.href)}" ${/^DEC-/i.test(d.key) ? `data-hover-dec="${esc(d.key)}"` : ''} class="ver-chip current" style="text-decoration:none"><strong>${esc(d.key)}</strong>: ${esc(d.choice)} →</a>`).join('')}
                          </div>
                        </div>

                        <!-- Visual Before / After UI Diff + Quantitative Code Diff -->
                        <div class="ev-diff-grid">
                          <div class="ev-shot-box">
                            <div class="ev-shot-head">
                              <span><strong>Vorher</strong> · Historischer Screenshot</span>
                              <span class="mono dim">${esc(m.uiDiff.visualDelta)} · ${m.uiDiff.regressions} Regressionen</span>
                            </div>
                            <img src="${esc(m.beforeShot)}" alt="${esc(m.beforeLabel)}" loading="lazy" style="width:100%;height:190px;object-fit:cover;object-position:top left;display:block;border-bottom:1px solid var(--border)">
                            <div class="dim" style="padding:7px 10px;font-size:11.5px">${esc(m.beforeLabel)}</div>
                          </div>

                          <div class="ev-shot-box">
                            <div class="ev-shot-head">
                              <span><strong>Nachher</strong> · Aktueller Stand (${m.uiDiff.screensChanged} Screens · +${m.uiDiff.newModules} Module)</span>
                              <button type="button" class="pill-btn ${showLive ? 'primary' : ''}" data-ev-live="${esc(m.id)}" style="height:22px;font-size:10.5px">${showLive ? '✕ Iframe schließen' : '▣ Live-Nachher im Iframe laden'}</button>
                            </div>
                            ${showLive ? `
                              <div class="cw-browser-chrome" role="toolbar" aria-label="Embedded Browser Bar">
                                <span class="cw-win-dots" aria-hidden="true"><i></i><i></i><i></i></span>
                                <div class="cw-url-pill" title="http://127.0.0.1:4044/prototype-inc2/${esc(m.afterRoute)}">
                                  <span aria-hidden="true">🌐</span>
                                  <span class="cw-url-txt">http://127.0.0.1:4044/prototype-inc2/${esc(m.afterRoute)}</span>
                                </div>
                                <a href="${esc(m.afterRoute)}" target="_blank" rel="noopener" class="cw-nav-btn" title="In neuem Tab öffnen">↗</a>
                              </div>
                              <iframe src="${esc(m.afterRoute)}" title="${esc(m.afterTitle)}" sandbox="allow-scripts allow-same-origin" style="width:100%;height:260px;border:0;display:block;background:var(--bg-surface)"></iframe>
                            ` : `
                              <div style="padding:10px 12px;display:flex;flex-direction:column;gap:6px">
                                <strong style="font-size:12.5px;color:var(--fg-strong)">${esc(m.afterTitle)}</strong>
                                ${m.afterHighlights.map(h => `<div style="font-size:12px;display:flex;gap:6px"><span style="color:var(--state-ok)">✓</span><span>${esc(h)}</span></div>`).join('')}
                                <div style="display:flex;gap:6px;flex-wrap:wrap;margin-top:4px">
                                  <a href="#${esc(m.afterRoute.split('#')[1] || 'overview')}" class="pill-btn" style="height:24px;font-size:11px;text-decoration:none">Direkt zur Ansicht →</a>
                                </div>
                              </div>
                            `}
                          </div>
                        </div>

                        <!-- Code Diff Box -->
                        <div style="padding:9px 11px;border-radius:var(--radius-sm);border:1px solid var(--border);background:var(--bg-subtle);display:flex;flex-direction:column;gap:6px">
                          <div style="display:flex;justify-content:space-between;align-items:center;flex-wrap:wrap;gap:6px;font-size:12px">
                            <span><strong style="color:var(--fg-strong)">Code-Diff:</strong> <span class="mono" style="color:var(--state-ok);font-weight:700">+${m.codeDiff.add.toLocaleString('en-US')}</span> <span class="mono dim">/ −${m.codeDiff.del} LOC</span> · ${m.codeDiff.files} Dateien</span>
                            <span class="badge ok">Verify: ${esc(m.codeDiff.tests)}</span>
                          </div>
                          <div style="display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:6px">
                            ${m.files.map(f => `
                              <div style="display:flex;justify-content:space-between;gap:8px;padding:5px 8px;border-radius:6px;background:var(--bg-surface);border:1px solid var(--border-subtle);font-size:11px">
                                <span class="mono" style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:var(--fg-strong)" title="${esc(f.note)}">${esc(f.path)}</span>
                                <span class="mono" style="white-space:nowrap"><span style="color:var(--state-ok)">+${f.add}</span> <span class="dim">−${f.del}</span></span>
                              </div>
                            `).join('')}
                          </div>
                        </div>

                        ${vetos.map(v => `<div class="doc-reader-row" style="font-size:12px"><span><strong>↺ Deine Nachjustierung:</strong> ${esc(v)}</span><span class="badge warn">Task-Follow-up vorgemerkt</span></div>`).join('')}

                        ${evState.vetoFormOpen === m.id ? `
                          <form data-ev-veto-form="${esc(m.id)}" style="display:flex;gap:6px">
                            <input id="evVetoInp-${esc(m.id)}" class="input-compact" style="flex:1" placeholder="Was soll Team-Chef bei ${esc(m.id)} anpassen oder rückgängig machen?">
                            <button type="submit" class="pill-btn primary" style="height:27px;font-size:11.5px">An Team-Chef senden</button>
                          </form>
                        ` : ''}

                        <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;flex-wrap:wrap;padding-top:2px;border-top:1px solid var(--border-subtle)">
                          <div style="display:flex;gap:6px;flex-wrap:wrap">
                            <button type="button" class="pill-btn ${acked ? 'primary' : ''}" data-ev-ack="${esc(m.id)}" style="height:26px;font-size:11.5px">${acked ? 'Gesehen &amp; passt ✓' : '✓ Gesehen &amp; passt'}</button>
                            <button type="button" class="pill-btn" data-ev-veto="${esc(m.id)}" style="height:26px;font-size:11.5px">↺ Nachjustieren / Veto</button>
                            <button type="button" class="pill-btn" data-chat-launch="progress:${esc(m.id)}" style="height:26px;font-size:11.5px">✦ Mit @chronicler vertiefen</button>
                          </div>
                          <span class="mono dim" style="font-size:11px">Kuratierte Story · kein Execution-Blocker</span>
                        </div>
                      </article>
                    </div>
                  `;
                }).join('')}
              </div>
            </section>
          `).join('');
        })()}
      </div>
    `;
  }

  function bind(viewRoot, D, state, render) {
    viewRoot.querySelectorAll('[data-ev-filter]').forEach(b => b.addEventListener('click', () => {
      evState.filter = b.dataset.evFilter;
      render();
    }));
    viewRoot.querySelectorAll('[data-ev-ack]').forEach(b => b.addEventListener('click', () => {
      const id = b.dataset.evAck;
      evState.ack[id] = !evState.ack[id];
      render();
    }));
    viewRoot.querySelectorAll('[data-ev-live]').forEach(b => b.addEventListener('click', () => {
      const id = b.dataset.evLive;
      evState.liveAfterOpen[id] = !evState.liveAfterOpen[id];
      render();
    }));
    viewRoot.querySelectorAll('[data-ev-veto]').forEach(b => b.addEventListener('click', () => {
      const id = b.dataset.evVeto;
      evState.vetoFormOpen = evState.vetoFormOpen === id ? null : id;
      render();
    }));
    viewRoot.querySelectorAll('[data-ev-veto-form]').forEach(f => f.addEventListener('submit', e => {
      e.preventDefault();
      const id = f.dataset.evVetoForm;
      const inp = document.getElementById('evVetoInp-' + id);
      const txt = inp?.value.trim();
      if (!txt) return;
      evState.vetos[id] = [...(evState.vetos[id] || []), txt];
      evState.vetoFormOpen = null;
      render();
    }));
  }

  window.STUDIO_EVOLUTION_STORY = { render, bind };
})();
