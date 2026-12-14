// ============================================================================
// Agent Studio prototype, increment 3: Overview, Taskboard, Team, Decisions.
// Board figures come from capture-1213.js (studio-op, 13 Dec 2026 20:07 UTC);
// team, decision and change records from inc3-data.js.
// ============================================================================
window.STUDIO_INC3 = (function () {
  const C = window.STUDIO_CAPTURE;
  const X = window.STUDIO_INC3_DATA;
  const F = window.STUDIO_FEATURE_CARDS || {};
  const CAP = Date.parse(C.capturedAt);

  const esc = s => String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  const fmt = n => Number(n).toLocaleString('en-US');
  const usd = n => '$' + Number(n).toFixed(2);

  const LANES = [
    { id: '0-backlog', name: 'Backlog', group: 'plan', tone: 'backlog', color: 'var(--lane-backlog-dot)' },
    { id: '1-preparation', name: 'Preparation', group: 'plan', tone: 'backlog', color: '#94a3b8' },
    { id: '2-ready', name: 'Ready', group: 'plan', tone: 'ready', color: 'var(--lane-ready-dot)' },
    { id: '3-progress', name: 'In progress', group: 'run', tone: 'progress', color: 'var(--lane-progress-dot)' },
    { id: '4-auto-review', name: 'Auto review', group: 'run', tone: 'review', color: '#7c9ae8' },
    { id: '5e-escalated', name: 'Escalated', group: 'decide', tone: 'escalated', color: 'var(--lane-escalated-dot)' },
    { id: '5-human-review', name: 'Human review', group: 'decide', tone: 'review', color: 'var(--lane-review-dot)' },
  ];
  const GROUPS = [
    { id: 'plan', name: 'Plan' }, { id: 'run', name: 'Run' }, { id: 'decide', name: 'Decide' },
  ];
  const laneById = Object.fromEntries(LANES.map(l => [l.id, l]));
  const groupCount = g => LANES.filter(l => l.group === g).reduce((s, l) => s + (C.lanes[l.id] || 0), 0);

  function age(iso) {
    if (!iso) return '';
    const m = Math.max(0, Math.round((CAP - Date.parse(iso)) / 60000));
    if (m < 60) return `${m}m`;
    const h = Math.round(m / 60);
    if (h < 48) return `${h}h`;
    return `${Math.round(h / 24)}d`;
  }
  function when(iso) {
    const d = new Date(iso);
    if (isNaN(d)) return esc(iso);
    return d.toLocaleString('en-GB', { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', timeZone: 'UTC' }) + ' UTC';
  }
  function modelLabel(m) {
    if (!m) return '—';
    const map = { 'claude-opus-5-5': 'Opus 5.5', 'claude-sonnet-5-5': 'Sonnet 5.5', 'claude-haiku-5-5': 'Haiku 5.5', 'claude-fable-5-2': 'Fable 5.2', 'gpt-6.2-sol': 'GPT-6.2 Sol', 'gpt-6-sol': 'GPT-6 Sol', 'gpt-6.1-sol': 'GPT-6.1 Sol' };
    return map[m] || m;
  }
  function levelBars(level) {
    const n = { low: 1, medium: 2, high: 3, max: 3 }[level] || 0;
    return `<span class="think-bars" title="Thinking: ${esc(level || 'default')}"><i class="${n >= 1 ? 'on' : ''}"></i><i class="${n >= 2 ? 'on' : ''}"></i><i class="${n >= 3 ? 'on' : ''}"></i></span>`;
  }
  const memberById = Object.fromEntries(X.MEMBERS.map(m => [m.id, m]));
  function initials(name) { return (name || '?').slice(0, 2).toUpperCase(); }
  function avatar(m, lg) {
    if (!m) return '';
    return `<span class="i3-avatar${lg ? ' lg' : ''}" style="--tone:${m.tone || '#64748b'}" aria-hidden="true">${esc(initials(m.name))}</span>`;
  }
  function who(id, withRole = true) {
    const m = memberById[id];
    if (!m) return esc(id || '—');
    return `<span class="i3-who">${avatar(m)}<span class="i3-who-name">${esc(m.name)}</span>${withRole ? `<span class="i3-who-role">${esc(m.role)}</span>` : ''}</span>`;
  }
  function statusChip(status) {
    const t = { Active: 'ok', Shadow: 'info', 'Not activated': '' }[status] ?? '';
    return `<span class="i3-chip ${t}">${esc(status)}</span>`;
  }
  function deptStatus(s) {
    const map = { good: ['ok', 'Good'], watch: ['warn', 'Watch'], bad: ['danger', 'Bad'], off: ['', 'Not active'] };
    const [t, l] = map[s] || ['', s];
    return `<span class="i3-chip ${t}">${l}</span>`;
  }
  function cardChip(key) {
    const f = F[key];
    const lane = f ? f.lane : null;
    const name = lane ? (lane === '6-completed' ? 'On develop' : (laneById[lane]?.name || lane)) : 'unknown';
    const tone = lane === '6-completed' ? 'ok' : lane === '5e-escalated' ? 'danger' : lane && lane.startsWith('5') ? 'info' : '';
    return `<a class="i3-chip mono ${tone}" href="#tasks/${esc(key)}" title="${esc(f ? f.title : key)}">${esc(key)} · ${esc(name)}</a>`;
  }
  function protoNote(route) {
    const n = X.VIEW_NOTES[route];
    if (!n) return '';
    return `<div class="proto-note"><strong>Prototype note.</strong> ${esc(n.note)}<div class="cards">${n.cards.map(cardChip).join('')}</div></div>`;
  }

  // Replace the sample tasks with the captured board, so card pages open for every card.
  (function adoptCapture() {
    const D = window.STUDIO_DATA_INC2;
    if (!D) return;
    const laneId = { '0-backlog': 'backlog', '1-preparation': 'preparation', '2-ready': 'ready', '3-progress': 'progress', '4-auto-review': 'autoreview', '5-human-review': 'review', '5e-escalated': 'escalated' };
    const steps = { '0-backlog': 'Backlog', '1-preparation': 'Brief check', '2-ready': 'Brief check · passed', '3-progress': 'Agent run', '4-auto-review': 'Auto review', '5-human-review': 'Waiting for acceptance', '5e-escalated': 'Escalated' };
    D.tasks = C.cards.map(c => {
      const escInfo = C.escalations[c.key];
      return {
        key: c.key, project: c.project, column: laneById[c.lane].group, lane: laneId[c.lane], laneLabel: laneById[c.lane].name,
        title: c.title, cli: c.cli || (String(c.model).startsWith('gpt') ? 'codex' : 'claude'), model: c.model, level: c.level, attempt: 1,
        owner: null, step: steps[c.lane], depText: null, depCount: 0,
        summary: escInfo ? escInfo.reason : `${c.type} card in ${c.projectName}, ${laneById[c.lane].name} for ${age(c.enteredLaneAt)}.`,
        evidence: escInfo ? `${escInfo.kind} since ${when(escInfo.since)}` : (C.autoReview[c.key] || `In ${laneById[c.lane].name} since ${when(c.enteredLaneAt)}`),
      };
    });
    D.taskVersionPins = D.taskVersionPins || {};
    for (const c of C.cards) if (!D.taskVersionPins[c.key]) D.taskVersionPins[c.key] = ['Team AGT @ v6', 'card-steward.md @ v14', 'prompt-review @ v5', 'Deploy 82'];
  })();

  const local = {
    boardSearch: '', boardProject: 'all', boardView: 'board', openLanes: { '0-backlog': false }, showAll: {},
    teamTab: 'chart', teamSel: 'quinn', deptSel: 'quality',
    decTab: 'needs', decSel: null, changeSel: 'CH-AGT-31', changeKind: 'all', accepted: {}, changeActions: {}, extraChanges: [],
  };

  // ---------------------------------------------------------------- Overview
  function renderOverview() {
    const esc10 = C.cards.filter(c => c.lane === '5e-escalated');
    const oldestEsc = esc10.reduce((a, c) => (!a || c.enteredLaneAt < a.enteredLaneAt ? c : a), null);
    const hr = C.cards.filter(c => c.lane === '5-human-review');
    const oldestHr = hr.reduce((a, c) => (!a || c.enteredLaneAt < a.enteredLaneAt ? c : a), null);
    const inWindow = allChanges().filter(c => c.verdict === 'In window').length;
    const toJudge = allChanges().filter(c => c.action === 'Propose tuning').length;
    const running = C.cards.filter(c => c.lane === '3-progress' || c.lane === '4-auto-review');
    const totalDone5 = C.projects.reduce((s, p) => s + p.completed5d, 0);
    const days = Array.from({ length: 7 }, (_, i) => { const d = new Date(CAP - (6 - i) * 864e5).toISOString().slice(0, 10); return [d, C.completedPerDay[d] || 0]; });
    const maxDay = Math.max(...days.map(d => d[1]), 1);
    const claude = C.quota.find(q => q.cli === 'Claude'), codex = C.quota.find(q => q.cli === 'Codex');

    return `
      ${protoNote('overview')}
      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">Overview</h1>
          <span class="page-meta">Studio Engineering · ${C.projects.length} projects with cards · captured ${when(C.capturedAt)}</span>
        </div>
        <div class="page-head-right">
          <a class="pill-btn" href="#tasks">Open taskboard</a>
          <a class="pill-btn primary" href="#decisions">Decide ${C.lanes['5e-escalated']} escalations</a>
        </div>
      </div>

      <div class="i3-needs">
        <a class="i3-action acute" href="#decisions">
          <div class="i3-action-top"><span class="i3-action-label">Escalated</span><span class="i3-chip danger">needs you</span></div>
          <div class="i3-action-value">${C.lanes['5e-escalated']}</div>
          <div class="i3-action-sub">Oldest ${esc(oldestEsc?.key)} · ${age(oldestEsc?.enteredLaneAt)} · ${esc(C.escalations[oldestEsc?.key]?.kind || '')}</div>
        </a>
        <a class="i3-action attention" href="#decisions">
          <div class="i3-action-top"><span class="i3-action-label">Human review</span><span class="i3-chip warn">accept</span></div>
          <div class="i3-action-value">${C.lanes['5-human-review']}</div>
          <div class="i3-action-sub">Oldest ${esc(oldestHr?.key)} · waiting ${age(oldestHr?.enteredLaneAt)}</div>
        </a>
        <a class="i3-action" href="#decisions/changes">
          <div class="i3-action-top"><span class="i3-action-label">Changes in their window</span><span class="i3-chip info">watch</span></div>
          <div class="i3-action-value">${inWindow}</div>
          <div class="i3-action-sub">${toJudge} closed change proposes tuning (CH-AGT-28)</div>
        </a>
        <a class="i3-action" href="#hierarchy/departments">
          <div class="i3-action-top"><span class="i3-action-label">Departments</span>${deptStatus(X.DEPARTMENTS.some(d => d.status === 'bad') ? 'bad' : 'good')}</div>
          <div class="i3-action-value">${X.DEPARTMENTS.filter(d => d.status === 'good').length}<span class="i3-faint" style="font-size:15px"> / ${X.DEPARTMENTS.length} good</span></div>
          <div class="i3-action-sub">Quality · AGT bad · Delivery flow watch</div>
        </a>
      </div>

      <section class="panel" style="margin-bottom:14px">
        <div class="panel-head">
          <div><h2 class="panel-title">${C.openTotal} open cards</h2><div class="panel-sub">Plan ${groupCount('plan')} + Run ${groupCount('run')} + Decide ${groupCount('decide')} = ${C.openTotal} · completed in 5 days ${totalDone5} · completed in total ${fmt(C.completedTotal)}</div></div>
          <div class="i3-row">
            <span class="live-chip"><span class="dot ok"></span>Live <b>Deploy ${C.deploy.number} · ${C.deploy.commit}</b> since ${when(C.deploy.liveSince)}</span>
          </div>
        </div>
        <div class="panel-body">
          <div class="i3-sumbar" role="img" aria-label="Open cards by lane">
            ${LANES.map(l => `<span style="flex:${C.lanes[l.id] || 0};background:${l.color}" title="${l.name}: ${C.lanes[l.id]}"></span>`).join('')}
          </div>
          <div class="i3-legend">${LANES.map(l => `<span><i style="background:${l.color}"></i>${l.name} <b>${C.lanes[l.id]}</b></span>`).join('')}</div>
        </div>
      </section>

      <div class="i3-grid-2" style="margin-bottom:14px">
        <section class="panel">
          <div class="panel-head"><div><h2 class="panel-title">Is everything all right?</h2><div class="panel-sub">Department reports of project AGT and the installation</div></div><a class="i3-link" href="#hierarchy/departments">All reports →</a></div>
          <table class="data-table">
            <thead><tr><th>Department</th><th>Status</th><th>Key figures</th><th class="i3-num">Next run</th></tr></thead>
            <tbody>
              ${X.DEPARTMENTS.map(d => `
                <tr data-dept-open="${d.id}" style="cursor:pointer">
                  <td><span class="i3-row" style="gap:7px;flex-wrap:nowrap">${d.member ? avatar(memberById[d.member]) : `<span class="i3-avatar">${esc(d.code)}</span>`}<strong style="white-space:nowrap">${esc(d.name)}</strong></span></td>
                  <td>${deptStatus(d.status)}</td>
                  <td class="i3-small">${esc(d.figures)} <span class="mono i3-faint">${d.trend !== '—' ? esc(d.trend) : ''}</span></td>
                  <td class="i3-num i3-small">${esc(d.next.replace(/ \(.*\)$/, ''))}</td>
                </tr>`).join('')}
            </tbody>
          </table>
        </section>
        <div class="i3-stack">
          <section class="panel">
            <div class="panel-head"><div><h2 class="panel-title">Running now</h2><div class="panel-sub">In progress ${C.lanes['3-progress']} + Auto review ${C.lanes['4-auto-review']}</div></div></div>
            <table class="data-table">
              <tbody>
                ${running.map(c => `
                  <tr data-open-card="${esc(c.key)}" style="cursor:pointer">
                    <td class="mono" style="white-space:nowrap">${esc(c.key)}</td>
                    <td><div style="font-weight:600;color:var(--fg-strong);display:-webkit-box;-webkit-line-clamp:1;-webkit-box-orient:vertical;overflow:hidden">${esc(c.title)}</div>
                      <div class="i3-small i3-muted">${esc(laneById[c.lane].name)} · ${esc(modelLabel(c.model))} ${esc(c.level || '')}${C.autoReview[c.key] ? ' · ' + esc(C.autoReview[c.key]) : ''}</div></td>
                    <td class="i3-num i3-small">${C.running.includes(c.key) ? '<span class="i3-chip warn"><span class="dot warn"></span>live</span>' : age(c.enteredLaneAt)}</td>
                  </tr>`).join('')}
              </tbody>
            </table>
          </section>
          <section class="panel">
            <div class="panel-head"><div><h2 class="panel-title">Completed per day</h2><div class="panel-sub">Cards now in Completed by day, ${days[0][0].slice(8)}.–${days[6][0].slice(8)}. Dec; sum ${days.reduce((s, d) => s + d[1], 0)}. Archived cards are not counted.</div></div></div>
            <div class="panel-body">
              <div style="display:flex;align-items:flex-end;gap:8px;height:84px">
                ${days.map(([d, n]) => `<div style="flex:1;display:flex;flex-direction:column;align-items:center;gap:4px"><span class="mono i3-small">${n}</span><span style="display:block;width:100%;height:${Math.max(3, Math.round(n / maxDay * 56))}px;border-radius:4px 4px 0 0;background:var(--chart-primary);opacity:.75"></span><span class="mono i3-faint" style="font-size:10.5px">${d.slice(8)}.${d.slice(5, 7)}</span></div>`).join('')}
              </div>
            </div>
          </section>
        </div>
      </div>

      <div class="i3-grid-2 even" style="margin-bottom:14px">
        <section class="panel">
          <div class="panel-head"><div><h2 class="panel-title">Recent changes</h2><div class="panel-sub">Change records with their effect window</div></div><a class="i3-link" href="#decisions/changes">All changes →</a></div>
          <div class="panel-body i3-list">
            ${allChanges().slice(0, 4).map(ch => `
              <a class="i3-item" href="#decisions/changes/${esc(ch.id)}">
                <div class="i3-row"><span class="mono i3-small">${esc(ch.id)}</span><span class="i3-chip">${esc(ch.kind)}</span><span class="i3-spacer"></span><span class="i3-chip ${ch.tone}">${esc(ch.verdict)}</span></div>
                <div class="i3-item-title">${esc(ch.object)}</div>
                <div class="i3-fromto">${esc(ch.from)} → ${esc(ch.to)}</div>
              </a>`).join('')}
          </div>
        </section>
        <section class="panel">
          <div class="panel-head"><div><h2 class="panel-title">Capacity</h2><div class="panel-sub">Subscription quota per provider, captured ${when(C.capturedAt)}</div></div><a class="i3-link" href="#settings/models">Models →</a></div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:12px">
            ${[claude, codex].map(q => `
              <div>
                <div class="i3-row"><strong>${esc(q.cli)}</strong><span class="i3-muted i3-small">${esc(q.window)}</span><span class="i3-spacer"></span><span class="mono">${q.used} %</span></div>
                <div class="i3-meter" style="margin-top:5px"><span class="${q.used >= 70 ? 'warn' : ''}" style="width:${q.used}%"></span></div>
                <div class="i3-small i3-muted" style="margin-top:3px">Resets ${when(q.resets)}</div>
              </div>`).join('')}
            <div class="i3-small i3-muted">All ${C.lanes['2-ready']} Ready cards route to Opus 5.5 while Codex has ${100 - codex.used} % of its week left. Noa (Cost) proposes moving the extract cards to GPT-6.2 Sol.</div>
          </div>
        </section>
      </div>

      <section class="panel">
        <div class="panel-head"><div><h2 class="panel-title">Projects</h2><div class="panel-sub">Open cards per project; the sum of the Open column is ${C.openTotal}</div></div><a class="i3-link" href="#projects">Projects →</a></div>
        <table class="data-table">
          <thead><tr><th>Project</th><th class="i3-num">Plan</th><th class="i3-num">Run</th><th class="i3-num">Decide</th><th class="i3-num">Open</th><th class="i3-num">Completed (5 days)</th><th>Needs attention</th></tr></thead>
          <tbody>
            ${C.projects.map(p => {
              const g = id => LANES.filter(l => l.group === id).reduce((s, l) => s + (p.lanes[l.id] || 0), 0);
              const e = p.lanes['5e-escalated'] || 0, h = p.lanes['5-human-review'] || 0;
              return `<tr>
                <td><span class="proj-tag">${esc(p.key)}</span> <strong>${esc(p.name)}</strong></td>
                <td class="i3-num">${g('plan')}</td><td class="i3-num">${g('run')}</td><td class="i3-num">${g('decide')}</td>
                <td class="i3-num"><strong>${p.open}</strong></td><td class="i3-num">${p.completed5d}</td>
                <td>${e ? `<span class="i3-chip danger">${e} escalated</span> ` : ''}${h ? `<span class="i3-chip info">${h} review</span>` : ''}${!e && !h ? '<span class="i3-faint">—</span>' : ''}</td>
              </tr>`;
            }).join('')}
          </tbody>
          <tfoot><tr><td><strong>Total</strong></td><td class="i3-num">${groupCount('plan')}</td><td class="i3-num">${groupCount('run')}</td><td class="i3-num">${groupCount('decide')}</td><td class="i3-num"><strong>${C.openTotal}</strong></td><td class="i3-num">${totalDone5}</td><td></td></tr></tfoot>
        </table>
      </section>
    `;
  }

  // ---------------------------------------------------------------- Taskboard
  function boardCards() {
    const q = local.boardSearch.trim().toLowerCase();
    return C.cards.filter(c => (local.boardProject === 'all' || c.project === local.boardProject)
      && (!q || c.key.toLowerCase().includes(q) || c.title.toLowerCase().includes(q) || String(c.model).includes(q)));
  }
  function renderBoardCard(c) {
    const escInfo = C.escalations[c.key];
    const live = C.running.includes(c.key);
    let line = '';
    if (escInfo) line = `<div class="i3-reason"><span class="sym danger" style="margin-right:4px">${esc(escInfo.kind)}</span>${esc(escInfo.reason)}</div>`;
    else if (C.autoReview[c.key]) line = `<div class="i3-reason"><span class="sym warn" style="margin-right:4px">ProductFailure</span>${esc(C.autoReview[c.key])}</div>`;
    else if (live) line = `<div class="i3-row" style="gap:6px"><span class="sym warn"><span class="dot warn"></span>Running</span><span class="i3-small i3-muted">since ${age(c.enteredLaneAt)}</span></div>`;
    const done = local.accepted[c.key];
    return `
      <article class="hc ${escInfo ? 'is-acute' : live ? 'is-running' : ''}" data-open-card="${esc(c.key)}" tabindex="0" ${done ? 'style="opacity:.55"' : ''}>
        <div class="hc-head">
          <div class="hc-head-l"><span class="hc-key">${esc(c.key)}</span>${c.project !== 'AGT' ? `<span class="hc-dossier">${esc(c.projectName)}</span>` : ''}${c.type !== 'feature' ? `<span class="sym quiet">${esc(c.type)}</span>` : ''}</div>
          <div class="hc-head-r"><span class="hc-age" title="Time in ${esc(laneById[c.lane].name)}">${age(c.enteredLaneAt)}</span></div>
        </div>
        <h3 class="hc-title">${esc(c.title)}</h3>
        ${line}
        <div class="i3-card-foot"><span class="i3-row" style="gap:4px;flex-wrap:nowrap">${esc(modelLabel(c.model))} ${levelBars(c.level)}</span>${done ? '<span class="i3-chip ok">accepted (local)</span>' : ''}</div>
      </article>`;
  }
  function renderTaskboard() {
    const cards = boardCards();
    const projects = C.projects.map(p => p.key);
    const filtered = cards.length !== C.cards.length;
    const head = `
      ${protoNote('tasks')}
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Taskboard</h1>
          <span class="page-meta">${C.openTotal} open = Plan ${groupCount('plan')} + Run ${groupCount('run')} + Decide ${groupCount('decide')} · ${fmt(C.completedTotal)} completed · ${fmt(C.archivedTotal)} archived</span>
        </div>
        <div class="page-head-right">
          <span class="capture-stamp mono i3-small i3-muted">Captured ${when(C.capturedAt)}</span>
          <div class="seg" role="group" aria-label="Board view">
            <button type="button" class="${local.boardView === 'board' ? 'active' : ''}" data-board-view="board">Board</button>
            <button type="button" class="${local.boardView === 'list' ? 'active' : ''}" data-board-view="list">List</button>
          </div>
        </div>
      </div>
      <div class="tb-toolbar">
        <div class="i3-row">
          <input class="input-compact" id="i3BoardSearch" type="search" placeholder="Filter key, title or model" value="${esc(local.boardSearch)}" style="width:240px">
          <select class="select-compact" id="i3BoardProject" aria-label="Project">
            <option value="all">All projects</option>
            ${projects.map(p => `<option value="${p}" ${local.boardProject === p ? 'selected' : ''}>${p}</option>`).join('')}
          </select>
          ${filtered ? `<span class="i3-small i3-muted">${cards.length} of ${C.openTotal} shown</span> <button class="i3-link i3-small" data-board-clear>Clear</button>` : ''}
        </div>
        <a class="pill-btn" href="#tasks/new" onclick="return false" title="Prototype: creation flow not modelled">+ New card</a>
      </div>`;

    if (local.boardView === 'list') {
      const order = Object.fromEntries(LANES.map((l, i) => [l.id, i]));
      const rows = [...cards].sort((a, b) => order[b.lane] - order[a.lane] || a.enteredLaneAt.localeCompare(b.enteredLaneAt));
      return head + `
        <section class="panel"><table class="data-table">
          <thead><tr><th>Card</th><th>Title</th><th>Lane</th><th>Project</th><th>Model</th><th class="i3-num">In lane</th></tr></thead>
          <tbody>${rows.map(c => `<tr data-open-card="${esc(c.key)}" style="cursor:pointer"><td class="mono">${esc(c.key)}</td><td>${esc(c.title)}</td><td><span class="dot" style="background:${laneById[c.lane].color}"></span> ${esc(laneById[c.lane].name)}</td><td>${esc(c.project)}</td><td class="i3-small">${esc(modelLabel(c.model))} ${esc(c.level || '')}</td><td class="i3-num">${age(c.enteredLaneAt)}</td></tr>`).join('')}</tbody>
        </table></section>`;
    }

    return head + `
      <div class="i3-board">
        ${GROUPS.map(g => {
          const lanes = LANES.filter(l => l.group === g.id);
          const sum = lanes.reduce((s, l) => s + cards.filter(c => c.lane === l.id).length, 0);
          return `
            <div class="i3-group">
              <div class="i3-group-head"><span class="i3-group-name">${g.name}</span><span class="i3-group-sum">${lanes.map(l => cards.filter(c => c.lane === l.id).length).join(' + ')} = ${sum}</span></div>
              ${lanes.map(l => {
                const list = cards.filter(c => c.lane === l.id).sort((a, b) => a.enteredLaneAt.localeCompare(b.enteredLaneAt));
                const open = local.openLanes[l.id] !== false;
                const limit = local.showAll[l.id] ? list.length : 6;
                return `
                  <div class="tb-lane">
                    <button type="button" class="i3-lane-head ${open ? 'open' : ''}" data-tone="${l.tone}" data-i3-lane="${l.id}" aria-expanded="${open}">
                      <span class="i3-row" style="gap:6px"><span class="chev">›</span><span class="dot" style="background:${l.color}"></span>${l.name}</span><span class="mono">${list.length}</span>
                    </button>
                    ${open ? `<div class="i3-lane-cards">
                      ${list.slice(0, limit).map(renderBoardCard).join('') || '<div class="i3-small i3-faint" style="padding:4px 8px">No cards</div>'}
                      ${list.length > limit ? `<button type="button" class="i3-more" data-show-all="${l.id}">Show all ${list.length}</button>` : ''}
                    </div>` : ''}
                  </div>`;
              }).join('')}
            </div>`;
        }).join('')}
      </div>`;
  }

  // ---------------------------------------------------------------- Team
  function teamTabs() {
    const tabs = [['chart', 'Team chart'], ['members', 'Members', X.MEMBERS.length], ['departments', 'Departments', X.DEPARTMENTS.length], ['roles', 'Agent roles', X.ROLES.length], ['catalog', 'Team catalog', X.CATALOG.length]];
    return `<div class="subnav" role="tablist" aria-label="Team views">${tabs.map(([id, l, n]) => `<a class="subnav-tab ${local.teamTab === id ? 'active' : ''}" href="#hierarchy${id === 'chart' ? '' : '/' + id}">${l}${n ? ` <span class="tab-count">${n}</span>` : ''}</a>`).join('')}</div>`;
  }
  function renderNode(m) {
    const inactive = m.status === 'Not activated';
    return `
      <button type="button" class="i3-node ${m.department ? 'dept' : ''} ${inactive ? 'inactive' : ''} ${local.teamSel === m.id ? 'selected' : ''}" data-node="${m.id}" data-sel-member="${m.id}">
        <span class="i3-node-top">${avatar(m)}<span style="min-width:0"><span class="i3-node-name">${esc(m.name)}</span><br><span class="i3-node-role">${esc(m.role)}${m.place === 'Installation' ? ' · Installation' : ''}</span></span></span>
        <span class="i3-node-meta"><span>${m.kind === 'human' ? 'human' : esc(modelLabel(m.model))}</span><span>${m.version ? esc(m.version) : ''}</span></span>
        ${m.kind === 'human' ? '' : `<span class="i3-row" style="justify-content:space-between">${statusChip(m.status)}<span class="mono i3-small i3-muted">${m.costWeek ? usd(m.costWeek) + '/wk' : ''}</span></span>`}
      </button>`;
  }
  function renderProfile(m) {
    if (!m) return '';
    if (m.kind === 'human') {
      return `<section class="panel i3-profile"><div class="panel-body" style="display:flex;flex-direction:column;gap:10px">
        <div class="i3-row">${avatar(m, true)}<div><div style="font-size:16px;font-weight:700;color:var(--fg-strong)">${esc(m.name)}</div><div class="i3-muted">${esc(m.role)} · human</div></div></div>
        <p style="margin:0">${esc(m.remit)}</p>
        <div class="i3-small i3-muted">Decision rights flow from the owner. The owner may grant the team's lead the right to hire and edit the team (E52); such changes appear prominently in the magazine and the decision log.</div>
      </div></section>`;
    }
    const rate = m.decisions ? Math.round(m.accepted / m.decisions * 100) : 0;
    const relations = X.RELATIONS.filter(r => r.from === m.id || r.to === m.id);
    const ctxColors = ['#257de0', '#f47230', '#00b894', '#f2a600', '#ee7fac', '#008a17'];
    return `
      <section class="panel i3-profile">
        <div class="panel-head" style="align-items:flex-start">
          <div class="i3-row" style="flex-wrap:nowrap">${avatar(m, true)}<div style="min-width:0"><div style="font-size:16px;font-weight:700;color:var(--fg-strong)">${esc(m.name)} · ${esc(m.role)}</div><div class="mono i3-small i3-muted">${esc(m.handle)} · ${esc(m.version)} · role ${esc(m.roleVersion)}</div></div></div>
          ${statusChip(m.status)}
        </div>
        <div class="panel-body" style="display:flex;flex-direction:column;gap:12px">
          <p style="margin:0">${esc(m.remit)}</p>
          <div class="i3-row">
            <button class="pill-btn primary" type="button" data-edit-member="${m.id}">Change model</button>
            <a class="pill-btn" href="#decisions/log">Decision records</a>
            ${m.status === 'Not activated' ? '<button class="pill-btn" type="button" data-activate>Activate…</button>' : ''}
          </div>
          <dl class="i3-kv">
            <dt>Member since</dt><dd>${esc(m.since)} · ${fmt(m.runs)} runs · ${m.activeDays} active days</dd>
            <dt>Experience</dt><dd>${m.notes} notes, ${m.lessons} of them lessons</dd>
            <dt>Decisions</dt><dd>${m.decisions} · ${m.accepted} accepted · ${m.overridden} overridden${m.decisions ? ` · <strong>${rate} %</strong>` : ''}</dd>
            <dt>Model</dt><dd>${esc(modelLabel(m.model))} · ${esc(m.level)}${m.modelHistory ? `<div class="i3-small i3-muted">${m.modelHistory.map(([d, mo]) => `${esc(d)}: ${esc(modelLabel(mo))}`).join(' → ')}</div>` : ''}</dd>
            <dt>Cost</dt><dd>${usd(m.costSession)} last session · ${usd(m.costWeek)} of ${usd(m.budgetWeek)} this week
              <div class="i3-meter" style="margin-top:4px"><span class="${m.costWeek / m.budgetWeek > 0.8 ? 'warn' : ''}" style="width:${Math.min(100, Math.round(m.costWeek / m.budgetWeek * 100))}%"></span></div></dd>
            <dt>Reports to</dt><dd>${m.reportsTo ? who(m.reportsTo) : '—'}</dd>
          </dl>
          <div>
            <h3 class="i3-section-title">Read per session · ${m.context.total}k tokens</h3>
            ${m.context.total ? `<div class="i3-ctxbar">${m.context.parts.map(([l, v], i) => `<span style="flex:${v};background:${ctxColors[i % 6]}" title="${esc(l)}: ${v}k"></span>`).join('')}</div>
            <div class="i3-legend">${m.context.parts.map(([l, v], i) => `<span><i style="background:${ctxColors[i % 6]}"></i>${esc(l)} <b>${v}k</b></span>`).join('')}</div>` : '<div class="i3-small i3-faint">No session yet.</div>'}
          </div>
          <div>
            <h3 class="i3-section-title">Decision rights</h3>
            <ul style="margin:0;padding-left:18px">${m.rights.map(r => `<li>${esc(r)}</li>`).join('')}</ul>
          </div>
          ${relations.length ? `<div><h3 class="i3-section-title">Relations</h3><div class="i3-list">${relations.map(r => `<div class="i3-row i3-small">${who(r.from, false)}<span class="i3-muted">${esc(r.kind)}</span>${who(r.to, false)}</div>`).join('')}</div></div>` : ''}
        </div>
      </section>`;
  }
  function renderTeam() {
    const T = X.TEAM;
    const head = `
      ${protoNote('hierarchy')}
      ${teamTabs()}
      <div class="page-head">
        <div class="page-head-left">
          <h1 class="page-title">${esc(T.name)}</h1>
          <span class="page-meta">${esc(T.project)} · version ${T.version} · saved ${when(T.savedAt)} by ${esc(T.savedBy)} · data repository ${esc(T.dataRepoCommit)}</span>
        </div>
        <div class="page-head-right">
          <a class="pill-btn" href="#decisions/changes/CH-AGT-30">Changes since v5 (${T.changesSinceV5.length})</a>
          <button class="pill-btn primary" type="button" data-hire>+ Hire team member</button>
        </div>
      </div>`;

    if (local.teamTab === 'members') {
      return head + `<section class="panel"><table class="data-table">
        <thead><tr><th>Team member</th><th>Place</th><th>Model</th><th>Version</th><th class="i3-num">Decisions</th><th class="i3-num">Accepted</th><th class="i3-num">Cost / week</th><th>Status</th></tr></thead>
        <tbody>${X.MEMBERS.map(m => `<tr data-member-row="${m.id}" style="cursor:pointer">
          <td>${who(m.id)}</td><td>${esc(m.place)}</td><td class="i3-small">${m.kind === 'human' ? 'human' : esc(modelLabel(m.model)) + ' · ' + esc(m.level)}</td>
          <td class="mono">${esc(m.version || '—')}</td><td class="i3-num">${m.decisions ?? '—'}</td><td class="i3-num">${m.decisions ? Math.round(m.accepted / m.decisions * 100) + ' %' : '—'}</td>
          <td class="i3-num">${m.costWeek != null ? usd(m.costWeek) : '—'}</td><td>${m.kind === 'human' ? '' : statusChip(m.status)}</td></tr>`).join('')}</tbody>
      </table></section>`;
    }
    if (local.teamTab === 'departments') {
      const d = X.DEPARTMENTS.find(x => x.id === local.deptSel) || X.DEPARTMENTS[0];
      return head + `<div class="i3-grid-2">
        <section class="panel">
          <div class="panel-head"><div><h2 class="panel-title">Is everything all right?</h2><div class="panel-sub">${X.DEPARTMENTS.filter(x => x.status === 'good').length} good · ${X.DEPARTMENTS.filter(x => x.status === 'watch').length} watch · ${X.DEPARTMENTS.filter(x => x.status === 'bad').length} bad · ${X.DEPARTMENTS.filter(x => x.status === 'off').length} not active</div></div></div>
          <table class="data-table"><thead><tr><th>Department</th><th>Status</th><th>Key figures</th><th>Trend</th><th class="i3-num">Last</th><th class="i3-num">Next</th></tr></thead>
          <tbody>${X.DEPARTMENTS.map(x => `<tr data-dept-sel="${x.id}" style="cursor:pointer;${x.id === d.id ? 'background:var(--bg-selected)' : ''}"><td><strong style="white-space:nowrap">${esc(x.name)}</strong><div class="i3-small i3-muted">${x.member ? esc(memberById[x.member].name) : 'no member'}</div></td><td>${deptStatus(x.status)}</td><td class="i3-small">${esc(x.figures)}</td><td class="mono i3-small">${esc(x.trend)}</td><td class="i3-num i3-small">${esc(x.last)}</td><td class="i3-num i3-small">${esc(x.next)}</td></tr>`).join('')}</tbody></table>
        </section>
        <section class="panel">
          <div class="panel-head"><div><h2 class="panel-title">${esc(d.name)} · report</h2><div class="panel-sub">Last run ${esc(d.last)} · next run ${esc(d.next)}</div></div>${deptStatus(d.status)}</div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:10px">
            ${d.member ? `<div>${who(d.member)}</div>` : ''}
            <p style="margin:0">${esc(d.report)}</p>
            <div class="i3-row"><button class="pill-btn" type="button" disabled title="Prototype">History 90 days</button><button class="pill-btn" type="button" disabled title="Prototype">Sources</button>${d.status === 'off' ? '<button class="pill-btn primary" type="button" data-activate>Activate…</button>' : '<button class="pill-btn primary" type="button" disabled title="Prototype">Open proposal</button>'}</div>
          </div>
        </section>
      </div>`;
    }
    if (local.teamTab === 'roles') {
      return head + `<section class="panel"><div class="panel-head"><div><h2 class="panel-title">Agent roles</h2><div class="panel-sub">Templates for team members. A role sets the charter, the allowed places and the capability tier; the newest, then cheapest model of the tier is used unless a member pins one.</div></div></div>
        <table class="data-table"><thead><tr><th>Agent role</th><th>Version</th><th>Allowed places</th><th>Capability tier</th><th>Charter</th><th class="i3-num">Members</th></tr></thead>
        <tbody>${X.ROLES.map(r => `<tr><td><strong>${esc(r.name)}</strong>${r.department ? ' <span class="i3-chip">department</span>' : ''}</td><td class="mono">${esc(r.version)}</td><td>${esc(r.places)}</td><td>${esc(r.tier)}</td><td class="mono i3-small">${esc(r.charter)}</td><td class="i3-num">${r.members}</td></tr>`).join('')}</tbody></table></section>`;
    }
    if (local.teamTab === 'catalog') {
      return head + `<section class="panel"><div class="panel-head"><div><h2 class="panel-title">Team catalog</h2><div class="panel-sub">Saved teams as versioned templates. A template carries roles, settings and owner preferences, never project notes.</div></div><button class="pill-btn" type="button" disabled title="Prototype">Save Team AGT v6 as template</button></div>
        <table class="data-table"><thead><tr><th>Template</th><th>Version</th><th class="i3-num">Members</th><th class="i3-num">Departments</th><th>Used by</th><th>Saved</th><th>Content</th></tr></thead>
        <tbody>${X.CATALOG.map(t => `<tr><td><strong>${esc(t.name)}</strong></td><td class="mono">v${t.version}</td><td class="i3-num">${t.members}</td><td class="i3-num">${t.departments}</td><td>${t.usedBy.map(u => `<span class="proj-tag">${esc(u)}</span>`).join(' ')}</td><td>${esc(t.saved)}</td><td class="i3-small">${esc(t.note)}</td></tr>`).join('')}</tbody></table></section>`;
    }

    // Team chart
    const tiers = [
      ['Owner', X.MEMBERS.filter(m => m.kind === 'human' || m.id === 'robin')],
      ['Lead', X.MEMBERS.filter(m => m.id === 'morgan')],
      ['Members', X.MEMBERS.filter(m => m.reportsTo === 'morgan' && !m.department)],
      ['Departments', X.MEMBERS.filter(m => m.department)],
    ];
    return head + `
      <div class="i3-team-layout">
        <div>
          <div class="i3-chart-legend">
            <span><svg width="22" height="8"><path d="M0 4h22" stroke="var(--border-strong)" stroke-width="1.5"/></svg>Reports to</span>
            <span><svg width="22" height="8"><path d="M0 4h22" stroke="var(--state-info)" stroke-width="1.5" stroke-dasharray="4 3"/></svg>Relations of the selected member</span>
            <span><span class="i3-chip info">Shadow</span> decides without effect</span>
            <span><span class="i3-chip">Not activated</span> needs a human with owner rights</span>
          </div>
          <div class="i3-chart" id="i3Chart">
            <svg class="i3-chart-svg" id="i3ChartSvg" aria-hidden="true"></svg>
            ${tiers.map(([label, ms]) => `<div class="i3-tier"><span class="i3-tier-label">${label}</span>${ms.map(renderNode).join('')}</div>`).join('')}
          </div>
        </div>
        ${renderProfile(memberById[local.teamSel])}
      </div>`;
  }
  function drawChart(root) {
    const chart = root.querySelector('#i3Chart');
    const svg = root.querySelector('#i3ChartSvg');
    if (!chart || !svg) return;
    const box = chart.getBoundingClientRect();
    svg.setAttribute('width', chart.scrollWidth);
    svg.setAttribute('height', chart.scrollHeight);
    const pos = id => {
      const el = chart.querySelector(`[data-node="${id}"]`);
      if (!el) return null;
      const r = el.getBoundingClientRect();
      return { x: r.left - box.left + chart.scrollLeft + r.width / 2, top: r.top - box.top + chart.scrollTop, bottom: r.bottom - box.top + chart.scrollTop, left: r.left - box.left + chart.scrollLeft, right: r.right - box.left + chart.scrollLeft, y: r.top - box.top + chart.scrollTop + r.height / 2 };
    };
    let paths = '';
    for (const m of X.MEMBERS) {
      if (!m.reportsTo) continue;
      const a = pos(m.reportsTo), b = pos(m.id);
      if (!a || !b) continue;
      if (Math.abs(a.y - b.y) < 20) { paths += `<path d="M${a.right} ${a.y} H${b.left}" stroke="var(--border-strong)" stroke-width="1.5" fill="none"/>`; continue; }
      const midY = a.bottom + (b.top - a.bottom) / 2;
      paths += `<path d="M${a.x} ${a.bottom} V${midY} H${b.x} V${b.top}" stroke="var(--border-strong)" stroke-width="1.5" fill="none"/>`;
    }
    for (const r of X.RELATIONS) {
      if (r.kind === 'Reports changes to') continue;
      if (r.from !== local.teamSel && r.to !== local.teamSel) continue;
      const a = pos(r.from), b = pos(r.to);
      if (!a || !b) continue;
      const sameRow = Math.abs(a.y - b.y) < 20;
      const d = sameRow
        ? `M${a.x} ${a.bottom} C${a.x} ${a.bottom + 30}, ${b.x} ${b.bottom + 30}, ${b.x} ${b.bottom}`
        : `M${a.x} ${a.bottom} C${a.x} ${a.bottom + 24}, ${b.x} ${b.top - 24}, ${b.x} ${b.top}`;
      paths += `<path d="${d}" stroke="var(--state-info)" stroke-width="1.3" stroke-dasharray="4 3" fill="none" opacity=".8"><title>${esc(memberById[r.from].name)}: ${esc(r.kind)} ${esc(memberById[r.to].name)}</title></path>`;
    }
    svg.innerHTML = paths;
  }
  function impactDrawer(m, ctx) {
    const next = m.model === 'gpt-6.2-sol' ? 'claude-opus-5-5' : 'gpt-6.2-sol';
    const nextCost = m.model === 'gpt-6.2-sol' ? (m.costWeek * 1.41) : (m.costWeek * 0.71);
    const rels = X.RELATIONS.filter(r => r.from === m.id || r.to === m.id);
    const nVer = 'v' + (parseInt(String(m.version).slice(1), 10) + 1);
    ctx.openDrawer(`${m.handle} · ${m.version} → ${nVer}`, `Change model of ${m.name}`, `
      <div class="i3-small i3-muted">Impact before saving (AGT-4977). Fixed limits block; everything else is shown and saved.</div>
      <div class="i3-flow"><div class="i3-flow-step"><b>Now</b>${esc(modelLabel(m.model))} · ${esc(m.level)}</div><div class="i3-flow-step"><b>New</b>${esc(modelLabel(next))} · ${esc(m.level)}</div></div>
      <div><h3 class="drawer-section-title">Affects</h3>
        <table class="data-table"><tbody>
          <tr><td>Relations</td><td>${rels.length ? rels.map(r => `${esc(memberById[r.from].name)} ${esc(r.kind.toLowerCase())} ${esc(memberById[r.to].name)}`).join('; ') : 'none'}</td></tr>
          <tr><td>Running decisions</td><td>${m.id === 'quinn' ? '2, they finish on ' + esc(m.version) : '0'}</td></tr>
          <tr><td>Open cards</td><td>0 assigned · reviews of ${C.lanes['5-human-review']} cards in Human review continue on the new version</td></tr>
          <tr><td>Cost per week</td><td>${usd(m.costWeek)} → <strong>${usd(nextCost)}</strong></td></tr>
          <tr><td>Second opinion</td><td>${rels.some(r => r.kind === 'Second opinion for' && r.to === m.id) ? 'Sam stays on Opus 5.5, perspectives still differ' : 'none required'}</td></tr>
          <tr><td>Fixed limits</td><td><span class="i3-chip ok">none violated</span></td></tr>
        </tbody></table></div>
      <div class="i3-window"><strong>Expected effect</strong><span>Ellis (Organisation) writes the expected effect after saving. Ellis is not activated yet, so the owner's expectation is recorded.</span><span class="i3-muted">Window: 14 days or 20 runs, whichever comes later.</span></div>
      <div class="i3-row"><button class="pill-btn primary" type="button" id="i3SaveChange">Save as ${nVer}</button><button class="pill-btn" type="button" id="i3CancelChange">Cancel</button></div>
    `);
    const save = document.getElementById('i3SaveChange');
    if (save) save.addEventListener('click', () => {
      const id = 'CH-AGT-' + (32 + local.extraChanges.length);
      local.extraChanges.unshift({ id, kind: 'Model', object: `${m.name} · ${m.role}`, objectRef: m.id, from: `${m.version} · ${m.model}`, to: `${nVer} · ${next}`, by: 'Owner', at: new Date(CAP).toISOString(), why: 'Saved in the prototype', decision: '—',
        affects: [['Cost per week', `${usd(m.costWeek)} → ${usd(nextCost)}`], ['Fixed limits', 'none violated']], expected: { by: 'Owner', lines: [['Cost per run', next === 'gpt-6.2-sol' ? '−29 %' : '+41 %']] },
        window: { kind: '14 days or 20 runs', elapsed: '0 of 14 days · 0 of 20 runs' }, after: null, overlap: null, verdict: 'In window', tone: 'info', action: 'Watch' });
      m.model = next; m.version = nVer; m.costWeek = Math.round(nextCost * 100) / 100;
      ctx.closeDrawer();
      local.changeSel = id;
      location.hash = '#decisions/changes/' + id;
    });
    const cancel = document.getElementById('i3CancelChange');
    if (cancel) cancel.addEventListener('click', ctx.closeDrawer);
  }

  // ---------------------------------------------------------------- Decisions
  function allChanges() { return [...local.extraChanges, ...X.CHANGES]; }
  function decTabs() {
    const needs = C.lanes['5e-escalated'] + C.lanes['5-human-review'];
    const tabs = [['needs', 'Needs decision', needs], ['log', 'Decision log', X.DECISIONS.length], ['changes', 'Changes', allChanges().length], ['activity', 'Activity']];
    return `<div class="subnav" role="tablist" aria-label="Decision views">${tabs.map(([id, l, n]) => `<a class="subnav-tab ${local.decTab === id ? 'active' : ''}" href="#decisions${id === 'needs' ? '' : '/' + id}">${l}${n != null ? ` <span class="tab-count">${n}</span>` : ''}</a>`).join('')}</div>`;
  }
  function renderNeeds() {
    const escCards = C.cards.filter(c => c.lane === '5e-escalated');
    const kinds = [...new Set(escCards.map(c => C.escalations[c.key]?.kind || 'Other'))];
    const order = ['Owner decision', 'Missing input', 'Integration', 'Review infrastructure', 'Host environment', 'Agent blocker'];
    kinds.sort((a, b) => order.indexOf(a) - order.indexOf(b));
    const hr = C.cards.filter(c => c.lane === '5-human-review').sort((a, b) => a.enteredLaneAt.localeCompare(b.enteredLaneAt));
    const limit = local.showAll.hr ? hr.length : 12;
    return `
      <div class="page-head"><div class="page-head-left"><h1 class="page-title">Needs decision</h1><span class="page-meta">Escalated ${escCards.length} + Human review ${hr.length} = ${escCards.length + hr.length}</span></div></div>
      <section class="panel" style="margin-bottom:14px">
        <div class="panel-head"><div><h2 class="panel-title">Escalated · ${escCards.length}</h2><div class="panel-sub">Grouped by what the card waits for. Only owner decisions and missing input need you; the rest needs an operator or a host fix.</div></div></div>
        ${kinds.map(k => {
          const list = escCards.filter(c => (C.escalations[c.key]?.kind || 'Other') === k);
          return `<div style="padding:8px 14px 0"><h3 class="i3-section-title" style="margin:6px 0 2px">${esc(k)} · ${list.length}</h3></div>
            ${list.map(c => `<div class="i3-esc">
              <div><div class="mono" style="font-weight:650">${esc(c.key)}</div><div class="i3-small i3-muted">${age(C.escalations[c.key]?.since?.replace('Z', ':00Z') || c.enteredLaneAt)} waiting</div></div>
              <div><div class="i3-esc-title">${esc(c.title)}</div><div class="i3-esc-reason">${esc(C.escalations[c.key]?.reason || '')}</div></div>
              <div class="i3-esc-actions">
                <a class="pill-btn" href="#tasks/${esc(c.key)}">Open card</a>
                ${k === 'Owner decision' || k === 'Missing input' ? `<button class="pill-btn primary" type="button" data-continue="${esc(c.key)}">Continue round…</button>` : `<button class="pill-btn" type="button" data-continue="${esc(c.key)}">Retry…</button>`}
              </div>
            </div>`).join('')}`;
        }).join('')}
      </section>
      <section class="panel">
        <div class="panel-head"><div><h2 class="panel-title">Human review · ${hr.length}</h2><div class="panel-sub">Delivered and reviewed; waiting for acceptance. Oldest first.</div></div><span class="i3-small i3-muted">${Object.keys(local.accepted).length} accepted in this session (local)</span></div>
        <table class="data-table">
          <thead><tr><th>Card</th><th>Title</th><th>Project</th><th>Model</th><th class="i3-num">Waiting</th><th></th></tr></thead>
          <tbody>${hr.slice(0, limit).map(c => `<tr>
            <td class="mono"><a href="#tasks/${esc(c.key)}">${esc(c.key)}</a></td><td>${esc(c.title)}</td><td>${esc(c.project)}</td><td class="i3-small">${esc(modelLabel(c.model))} ${esc(c.level || '')}</td><td class="i3-num">${age(c.enteredLaneAt)}</td>
            <td class="i3-num">${local.accepted[c.key] ? '<span class="i3-chip ok">Accepted</span>' : `<button class="pill-btn" type="button" data-accept="${esc(c.key)}">Accept</button>`}</td></tr>`).join('')}</tbody>
        </table>
        ${hr.length > limit ? `<div class="panel-body" style="padding-top:8px"><button type="button" class="i3-more" style="width:100%" data-show-all="hr">Show all ${hr.length}</button></div>` : ''}
      </section>`;
  }
  function renderLog() {
    return `
      <div class="page-head"><div class="page-head-left"><h1 class="page-title">Decision log</h1><span class="page-meta">One record per decision: who decided, why, with which sources, at what cost, and the versions in force at the time</span></div></div>
      <section class="panel"><table class="data-table">
        <thead><tr><th>Record</th><th>Decision</th><th>Kind</th><th>Decided by</th><th>When</th><th>Outcome</th><th>Second opinion</th><th class="i3-num">Cost</th><th class="i3-num">Changed since</th></tr></thead>
        <tbody>${X.DECISIONS.map(d => {
          const changed = d.versions.filter(v => v[3]).length;
          return `<tr data-open-dec="${d.id}" style="cursor:pointer">
            <td class="mono" style="white-space:nowrap">${esc(d.id)}</td><td><strong>${esc(d.title)}</strong>${d.card ? `<div class="i3-small i3-muted mono">${esc(d.card)}</div>` : ''}</td>
            <td><span class="i3-chip">${esc(d.kind)}</span></td><td>${who(d.by, false)}</td><td class="i3-small" style="white-space:nowrap">${when(d.at)}</td><td class="i3-small">${esc(d.outcome)}</td>
            <td>${d.second ? `<span class="i3-chip ${d.second.verdict === 'Agree' ? 'ok' : 'warn'}">${esc(d.second.verdict)}</span>` : '<span class="i3-faint">—</span>'}</td>
            <td class="i3-num">${usd(d.cost.production)}</td><td class="i3-num">${changed ? `<strong>${changed}</strong> of ${d.versions.length}` : `0 of ${d.versions.length}`}</td></tr>`;
        }).join('')}</tbody>
      </table></section>`;
  }
  function decisionDrawer(d, ctx) {
    ctx.openDrawer(`${d.id} · ${d.kind}`, d.title, `
      <div class="i3-row">${who(d.by)}<span class="i3-small i3-muted">${when(d.at)}</span><span class="i3-chip">${esc(d.state)}</span><span class="i3-chip ok">${esc(d.outcome)}</span></div>
      <div><h3 class="drawer-section-title">Reason</h3><p style="margin:0">${esc(d.reason)}</p></div>
      <div><h3 class="drawer-section-title">Flow</h3><div class="i3-flow">
        <div class="i3-flow-step"><b>Decision</b>${esc(memberById[d.by]?.name || d.by)}${d.sensitive ? ' · rated sensitive' : ' · not sensitive'}</div>
        <div class="i3-flow-step"><b>Second opinion</b>${d.second ? `${esc(memberById[d.second.by].name)} · ${esc(d.second.verdict)}${d.second.blind ? ' · blind' : ''}` : 'not required'}</div>
        <div class="i3-flow-step"><b>Dispute</b>${d.dispute ? esc(memberById[d.dispute.by].name) + ' decided' : 'none'}</div>
        <div class="i3-flow-step"><b>Owner</b>no override</div>
      </div>
      ${d.second ? `<div class="i3-small" style="margin-top:6px"><strong>${esc(memberById[d.second.by].name)}:</strong> ${esc(d.second.note)}</div>` : ''}
      ${d.dispute ? `<div class="i3-small" style="margin-top:4px">${esc(d.dispute.verdict)}</div>` : ''}</div>
      <div><h3 class="drawer-section-title">Sources and influence</h3><table class="data-table"><tbody>${d.sources.map(([s, w]) => `<tr><td>${esc(s)}</td><td class="i3-num"><span class="i3-chip ${w === 'high' ? 'info' : ''}">${esc(w)}</span></td></tr>`).join('')}</tbody></table></div>
      <div><h3 class="drawer-section-title">Cost</h3><dl class="i3-kv"><dt>Production</dt><dd>${usd(d.cost.production)} in model calls</dd><dt>Waiting</dt><dd>${d.cost.waitHours} h of card waiting time</dd><dt>Follow-up</dt><dd>${esc(d.cost.followUp)}</dd></dl></div>
      <div><h3 class="drawer-section-title">Versions then and today</h3><table class="data-table i3-vtable"><thead><tr><th>Object</th><th>Then</th><th>Today</th></tr></thead><tbody>${d.versions.map(([o, t, n, ch]) => `<tr><td>${esc(o)}</td><td class="mono i3-small">${esc(t)}</td><td class="mono i3-small ${ch ? 'changed' : ''}">${esc(n)}</td></tr>`).join('')}</tbody></table>
        <div class="i3-small i3-muted" style="margin-top:4px">Bold: changed since the decision. Each version opens the text of that time.</div></div>
      ${d.change ? `<div><a class="pill-btn" href="#decisions/changes/${esc(d.change)}">Open change record ${esc(d.change)} →</a></div>` : ''}
    `);
  }
  function renderChanges() {
    const kinds = ['all', ...new Set(allChanges().map(c => c.kind))];
    const list = allChanges().filter(c => local.changeKind === 'all' || c.kind === local.changeKind);
    const sel = allChanges().find(c => c.id === local.changeSel) || list[0];
    const action = local.changeActions[sel?.id];
    return `
      <div class="page-head">
        <div class="page-head-left"><h1 class="page-title">Changes</h1><span class="page-meta">Every deliberate new version of a team, member, role, goal, instruction, document, model or platform writes a change record</span></div>
        <div class="page-head-right"><div class="seg" role="group" aria-label="Kind">${kinds.map(k => `<button type="button" class="${local.changeKind === k ? 'active' : ''}" data-change-kind="${esc(k)}">${k === 'all' ? `All (${allChanges().length})` : esc(k)}</button>`).join('')}</div></div>
      </div>
      <div class="i3-grid-2 even">
        <div class="i3-list">
          ${list.map(c => `<button type="button" class="i3-item ${sel && c.id === sel.id ? 'selected' : ''}" data-i3-change="${c.id}">
            <div class="i3-row"><span class="mono i3-small">${esc(c.id)}</span><span class="i3-chip">${esc(c.kind)}</span><span class="i3-spacer"></span><span class="i3-chip ${c.tone}">${esc(local.changeActions[c.id] || c.verdict)}</span></div>
            <div class="i3-item-title">${esc(c.object)}</div>
            <div class="i3-fromto">${esc(c.from)} → ${esc(c.to)}</div>
            <div class="i3-small i3-muted">${esc(c.by)} · ${when(c.at)}</div>
          </button>`).join('')}
        </div>
        ${sel ? `<section class="panel">
          <div class="panel-head" style="align-items:flex-start">
            <div><div class="i3-row"><span class="mono i3-small">${esc(sel.id)}</span><span class="i3-chip">${esc(sel.kind)} change</span></div><h2 class="panel-title" style="margin-top:4px">${esc(sel.object)}</h2><div class="i3-fromto">${esc(sel.from)} → ${esc(sel.to)}</div></div>
            <span class="i3-chip ${sel.tone}">${esc(action || sel.verdict)}</span>
          </div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:12px">
            <dl class="i3-kv"><dt>By</dt><dd>${esc(sel.by)} · ${when(sel.at)}</dd><dt>Why</dt><dd>${esc(sel.why)}${sel.decision && sel.decision !== '—' ? ` · <button class="i3-link" data-open-dec="${esc(sel.decision)}">${esc(sel.decision)}</button>` : ''}</dd></dl>
            <div><h3 class="i3-section-title">Shown before saving</h3><table class="data-table"><tbody>${sel.affects.map(([k, v]) => `<tr><td style="width:150px" class="i3-muted">${esc(k)}</td><td>${esc(v)}</td></tr>`).join('')}</tbody></table></div>
            <div><h3 class="i3-section-title">Expected · ${esc(sel.expected.by)}</h3><div class="i3-ba">${sel.expected.lines.map(([k, v]) => `<span>${esc(k)}</span><span></span><span class="v">${esc(v)}</span>`).join('')}</div></div>
            <div class="i3-window"><strong>Window · ${esc(sel.window.kind)}</strong><span class="i3-muted">${esc(sel.window.elapsed)}</span>${sel.overlap && sel.overlap !== 'none' ? `<span><span class="i3-chip warn">Overlap</span> ${esc(sel.overlap)}: effects may not be separable.</span>` : ''}${sel.note ? `<span>${esc(sel.note)}</span>` : ''}</div>
            ${sel.after ? `<div><h3 class="i3-section-title">After the window</h3><div class="i3-ba">${sel.after.map(([k, v, t]) => `<span>${esc(k)}</span><span class="v">${esc(v)}</span><span>${t ? `<span class="i3-chip ${t === 'better' ? 'ok' : t === 'worse' ? 'warn' : ''}">${esc(t)}</span>` : ''}</span>`).join('')}</div></div>` : ''}
            <div class="i3-verdict ${sel.tone}"><strong>Verdict:</strong> ${esc(sel.verdict)}${sel.verdict === 'In window' ? ' — the verdict follows when the window closes (AGT-4978).' : sel.verdict === 'Mixed' ? ' — fewer false passes as expected, but the review queue grew by 14 cards. Proposal: a visual-diff threshold in prompt-review v6 so small spacing changes do not escalate.' : ' — keep.'}</div>
            <div class="i3-row">
              ${sel.verdict === 'In window' ? `<button class="pill-btn" type="button" data-change-act="Watch 14 more days">Watch 14 more days</button>` : ''}
              <button class="pill-btn" type="button" data-change-act="Kept">Keep</button>
              <button class="pill-btn" type="button" data-change-act="Revert proposed">Propose revert</button>
              <button class="pill-btn" type="button" disabled title="AGT-4979: optional, cost shown first">Comparison run · ~$1.80</button>
            </div>
          </div>
        </section>` : '<div class="i3-muted">No change of this kind.</div>'}
      </div>`;
  }
  function renderActivity() {
    const byKind = {};
    for (const d of X.DECISIONS) byKind[d.kind] = (byKind[d.kind] || 0) + 1;
    return `
      <div class="page-head"><div class="page-head-left"><h1 class="page-title">Decision activity</h1><span class="page-meta">Who decides what, and what it costs</span></div></div>
      <div class="kpi-strip" style="margin-bottom:14px">
        <div class="kpi-card"><div class="kpi-label">Decision records (sample)</div><div class="kpi-value">${X.DECISIONS.length}</div><div class="kpi-sub">${Object.entries(byKind).map(([k, v]) => `${v} ${k.toLowerCase()}`).join(' · ')}</div></div>
        <div class="kpi-card"><div class="kpi-label">Decided by team members</div><div class="kpi-value">${X.DECISIONS.filter(d => d.by !== 'owner').length}</div><div class="kpi-sub">of ${X.DECISIONS.length}; the rest by the owner</div></div>
        <div class="kpi-card"><div class="kpi-label">Second opinions</div><div class="kpi-value">${X.DECISIONS.filter(d => d.second).length}</div><div class="kpi-sub">${X.DECISIONS.filter(d => d.second && d.second.verdict !== 'Agree').length} disagreement settled by the dispute decider</div></div>
        <div class="kpi-card"><div class="kpi-label">Model cost of decisions</div><div class="kpi-value">${usd(X.DECISIONS.reduce((s, d) => s + d.cost.production, 0))}</div><div class="kpi-sub">+ ${X.DECISIONS.reduce((s, d) => s + d.cost.waitHours, 0).toFixed(1)} h card waiting time</div></div>
      </div>
      <section class="panel"><div class="panel-head"><div><h2 class="panel-title">Decisions by member</h2><div class="panel-sub">Team AGT, 30 days, from the member profiles</div></div></div>
        <table class="data-table"><thead><tr><th>Team member</th><th class="i3-num">Decisions</th><th class="i3-num">Accepted</th><th class="i3-num">Overridden</th><th style="width:40%">Acceptance</th></tr></thead>
        <tbody>${X.MEMBERS.filter(m => m.decisions).map(m => `<tr><td>${who(m.id)}</td><td class="i3-num">${m.decisions}</td><td class="i3-num">${m.accepted}</td><td class="i3-num">${m.overridden}</td><td><div class="i3-meter"><span style="width:${Math.round(m.accepted / m.decisions * 100)}%"></span></div></td></tr>`).join('')}</tbody></table>
      </section>`;
  }
  function renderDecisions() {
    let body = '';
    if (local.decTab === 'log') body = renderLog();
    else if (local.decTab === 'changes') body = renderChanges();
    else if (local.decTab === 'activity') body = renderActivity();
    else body = renderNeeds();
    return protoNote('decisions') + decTabs() + body;
  }

  // ---------------------------------------------------------------- Routing
  function route(raw) {
    // raw: hash without '#', original case.
    const parts = raw.split('/');
    if (parts[0] === 'decisions') {
      const t = (parts[1] || '').toLowerCase();
      if (t === 'log' || t === 'changes' || t === 'activity') local.decTab = t;
      else if (/^dec-/i.test(parts[1] || '')) { local.decTab = 'log'; local.decSel = parts[1].toUpperCase(); }
      else if (/^ch-/i.test(parts[1] || '')) { local.decTab = 'changes'; local.changeSel = parts[1].toUpperCase(); }
      else local.decTab = 'needs';
      if (t === 'changes' && parts[2]) local.changeSel = parts[2].toUpperCase();
      if (t === 'log' && parts[2]) local.decSel = parts[2].toUpperCase();
    }
    if (parts[0] === 'hierarchy' || parts[0] === 'team') {
      const t = (parts[1] || 'chart').toLowerCase();
      local.teamTab = ['members', 'departments', 'roles', 'catalog'].includes(t) ? t : 'chart';
    }
  }

  function bind(routeName, root, ctx) {
    root.querySelectorAll('[data-open-card]').forEach(el => {
      el.addEventListener('click', e => { if (e.target.closest('a,button[data-accept]')) return; location.hash = '#tasks/' + el.dataset.openCard; });
      el.addEventListener('keydown', e => { if (e.key === 'Enter') location.hash = '#tasks/' + el.dataset.openCard; });
    });
    root.querySelectorAll('[data-dept-open]').forEach(el => el.addEventListener('click', () => { local.deptSel = el.dataset.deptOpen; location.hash = '#hierarchy/departments'; }));
    // Board
    const s = root.querySelector('#i3BoardSearch');
    if (s) s.addEventListener('input', () => { local.boardSearch = s.value; const pos = s.selectionStart; ctx.render(); const n = document.getElementById('i3BoardSearch'); if (n) { n.focus(); n.setSelectionRange(pos, pos); } });
    const p = root.querySelector('#i3BoardProject');
    if (p) p.addEventListener('change', () => { local.boardProject = p.value; ctx.render(); });
    root.querySelectorAll('[data-board-clear]').forEach(b => b.addEventListener('click', () => { local.boardSearch = ''; local.boardProject = 'all'; ctx.render(); }));
    root.querySelectorAll('[data-board-view]').forEach(b => b.addEventListener('click', () => { local.boardView = b.dataset.boardView; ctx.render(); }));
    root.querySelectorAll('[data-i3-lane]').forEach(b => b.addEventListener('click', () => { const id = b.dataset.i3Lane; local.openLanes[id] = local.openLanes[id] === false; ctx.render(); }));
    root.querySelectorAll('[data-show-all]').forEach(b => b.addEventListener('click', () => { local.showAll[b.dataset.showAll] = true; ctx.render(); }));
    // Team
    root.querySelectorAll('[data-sel-member]').forEach(b => b.addEventListener('click', () => { local.teamSel = b.dataset.selMember; ctx.render(); }));
    root.querySelectorAll('[data-member-row]').forEach(b => b.addEventListener('click', () => { local.teamSel = b.dataset.memberRow; location.hash = '#hierarchy'; }));
    root.querySelectorAll('[data-dept-sel]').forEach(b => b.addEventListener('click', () => { local.deptSel = b.dataset.deptSel; ctx.render(); }));
    root.querySelectorAll('[data-edit-member]').forEach(b => b.addEventListener('click', () => impactDrawer(memberById[b.dataset.editMember], ctx)));
    root.querySelectorAll('[data-hire]').forEach(b => b.addEventListener('click', () => ctx.openDrawer('People partner · Robin', 'Hire a team member', `
      <p style="margin:0">Robin (People partner) asks six questions about the gap, proposes three candidates with a role, a model tier and a weekly budget, and offers an optional trial task with its cost shown first. A new member starts in Shadow. A human with owner rights hires (E48).</p>
      <ol style="margin:0;padding-left:18px"><li>What work is missing or done badly today?</li><li>Which decisions should the new member take alone?</li><li>Who gives the second opinion?</li><li>Which sources must it read every session?</li><li>Weekly budget?</li><li>Project or workspace?</li></ol>
      <div class="i3-small i3-muted">Robin is not activated yet. Prototype: the flow is not modelled further.</div>`)));
    root.querySelectorAll('[data-activate]').forEach(b => b.addEventListener('click', () => ctx.openDrawer('Owner confirmation', 'Activate a team member', `<p style="margin:0">Activation needs a human with owner rights and a second factor in the Studio. studio-op (service account) cannot activate team members.</p>`)));
    if (routeName === 'hierarchy' && local.teamTab === 'chart') { requestAnimationFrame(() => drawChart(root)); }
    // Decisions
    root.querySelectorAll('[data-open-dec]').forEach(el => el.addEventListener('click', e => { e.stopPropagation(); const d = X.DECISIONS.find(x => x.id === el.dataset.openDec); if (d) decisionDrawer(d, ctx); }));
    root.querySelectorAll('[data-i3-change]').forEach(b => b.addEventListener('click', () => { local.changeSel = b.dataset.i3Change; history.replaceState(null, '', '#decisions/changes/' + b.dataset.i3Change); ctx.render(); }));
    root.querySelectorAll('[data-change-kind]').forEach(b => b.addEventListener('click', () => { local.changeKind = b.dataset.changeKind; ctx.render(); }));
    root.querySelectorAll('[data-change-act]').forEach(b => b.addEventListener('click', () => { local.changeActions[local.changeSel] = b.dataset.changeAct; ctx.render(); }));
    root.querySelectorAll('[data-accept]').forEach(b => b.addEventListener('click', e => { e.stopPropagation(); local.accepted[b.dataset.accept] = true; ctx.render(); }));
    root.querySelectorAll('[data-continue]').forEach(b => b.addEventListener('click', () => {
      const key = b.dataset.continue; const info = C.escalations[key] || {};
      ctx.openDrawer(`${key} · ${info.kind || ''}`, 'Continue round', `
        <div class="i3-small i3-muted">Studio starts the round from the card's latest result ref (studio-op continue).</div>
        <div class="i3-window"><strong>Parked reason</strong><span>${esc(info.reason || '')}</span></div>
        <label class="i3-small" for="i3Steer">Instruction for the round</label>
        <textarea id="i3Steer" rows="5" style="width:100%;padding:8px;border:1px solid var(--border);border-radius:var(--radius-sm);background:var(--bg-surface)">${esc(info.kind === 'Owner decision' ? 'Proceed with option H3. Keep the rollback path from the migration guide.' : 'Continue from the latest result. Do not rebase onto develop.')}</textarea>
        <div class="i3-row"><button class="pill-btn primary" type="button" onclick="document.getElementById('drawerCloseBtn').click()">Send continue round</button><span class="i3-small i3-muted">Model and level stay as routed.</span></div>`);
    }));
    if (routeName === 'decisions' && local.decSel) {
      const d = X.DECISIONS.find(x => x.id === local.decSel);
      local.decSel = null;
      if (d) decisionDrawer(d, ctx);
    }
  }

  return { renderOverview, renderTaskboard, renderTeam, renderDecisions, route, bind, drawChart, protoNote, cardChip, when, modelLabel, LANES, local };
})();
