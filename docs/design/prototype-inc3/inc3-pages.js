// Agent Studio prototype, increment 3: Development, Delivery, Operations and Installation
// rebuilt on the captured state of 13 Dec 2026 (Deploy 82). Tabs without captured data keep
// the increment-2 example content; with "Prototype notes" on they carry an "Example data" chip.
(function () {
  const P = window.STUDIO_PAGES_COMPLETE;
  const C = window.STUDIO_CAPTURE;
  const X = window.STUDIO_INC3_DATA;
  if (!P || !P.state || !C) return;
  const S = P.state;
  const CAP = Date.parse(C.capturedAt);
  const esc = s => String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  const fmt = n => Number(n).toLocaleString('en-US');
  const orig = { dev: P.renderDevelopment, del: P.renderDelivery, ops: P.renderOperations, inst: P.renderInstallation };

  const laneName = { '0-backlog': 'Backlog', '1-preparation': 'Preparation', '2-ready': 'Ready', '3-progress': 'In progress', '4-auto-review': 'Auto review', '5-human-review': 'Human review', '5e-escalated': 'Escalated' };
  function age(iso) {
    const m = Math.max(0, Math.round((CAP - Date.parse(iso)) / 60000));
    if (m < 60) return `${m}m`;
    const h = Math.round(m / 60);
    return h < 48 ? `${h}h` : `${Math.round(h / 24)}d`;
  }
  function when(iso) {
    const d = new Date(iso);
    return isNaN(d) ? esc(iso) : d.toLocaleString('en-GB', { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', timeZone: 'UTC' }) + ' UTC';
  }
  function model(m, level) {
    const map = { 'claude-opus-5-5': 'Opus 5.5', 'claude-sonnet-5-5': 'Sonnet 5.5', 'claude-fable-5-2': 'Fable 5.2', 'gpt-6.2-sol': 'GPT-6.2 Sol', 'gpt-6.1-sol': 'GPT-6.1 Sol', 'gpt-6-sol': 'GPT-6 Sol' };
    return esc(map[m] || m || '—') + (level ? ` <span class="faint">· ${esc(level)}</span>` : '');
  }
  const key = k => `<a class="mono i3-key" href="#tasks/${esc(k)}"><strong>${esc(k)}</strong></a>`;
  const cardsIn = lane => C.cards.filter(c => c.lane === lane);
  const D = C.deploy;
  const today = (C.completedPerDay || {})[C.capturedAt.slice(0, 10)] || 0;

  // Deploy history from deploy-durations.md (devspace), Deploys 78 to 82.
  const DEPLOYS = [
    { n: 82, sha: 'ae2e8dd92', at: '2026-12-13T10:52Z', commits: 29, verify: 'Red in 6 of 21,463 backend tests, none a product defect', tone: 'warn', repair: 'AGT-4981', downtime: '47 s', e2e: '20.5 min', total: '61 min', note: 'Team members, decisions and hiring (AGT-4955 to 4963, 4967 to 4971); API Git load (AGT-4972 to 4974)' },
    { n: 81, sha: '6645008f2', at: '2026-12-10T20:55Z', commits: 21, verify: 'Red in 3 of 21,354, guard and inventory checks', tone: 'warn', repair: null, downtime: '61 s', e2e: '28 min', total: '55 min', note: 'API CPU and memory (AGT-4941 to 4951); review admission (AGT-4939)' },
    { n: 80, sha: 'c003204c1', at: '2026-12-10T12:21Z', commits: 18, verify: 'Green in every step, 21,279 backend tests', tone: 'ok', repair: null, downtime: '2 × 60 s', e2e: '28 min', total: '73 min', note: 'Frontend shuffle order (AGT-4933), studio-op route marks (AGT-4934), bundle budget (AGT-4924)' },
    { n: 79, sha: 'f5173738d', at: '2026-12-09T22:40Z', commits: null, verify: 'Red in 1 of 21,246, architecture guard', tone: 'warn', repair: null, downtime: '62 s', e2e: '50 min', total: '77 min', note: 'Git card fact pass (AGT-4912), claim hold when slots exceed cores (AGT-4900)' },
    { n: 78, sha: 'e1aaf37af', at: '2026-12-09T11:08Z', commits: 40, verify: 'Red in 1 of 21,177, stall test', tone: 'warn', repair: null, downtime: '46 s', e2e: '30 min', total: '94 min', note: 'Build and test gate for merge-only rounds (AGT-4881), release image cleanup (AGT-4879)' },
  ];

  const chipReal = `<span class="i3-chip ok proto-only">Captured ${when(C.capturedAt)}</span>`;
  const chipExample = `<span class="i3-chip warn proto-only">Example data</span>`;

  function page(tabKey, tabs, cur, title, meta, right, body) {
    return `
      <div class="subnav" role="tablist">
        ${tabs.map(([id, lbl]) => `<button type="button" role="tab" aria-selected="${cur === id}" class="subnav-tab ${cur === id ? 'active' : ''}" data-p-set="${tabKey}:${id}">${lbl}</button>`).join('')}
      </div>
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">${title}</h1>
          <span class="page-meta">${meta}</span>
        </div>
        <div class="page-head-right">${right}</div>
      </div>
      ${body}`;
  }

  // Strings of the increment-2 example tabs that contradict the captured state.
  function patch(html) {
    return html
      .replaceAll('9b9c53b6', D.commit)
      .replaceAll('runner-01 / runner-02', 'agent-runner-01')
      .replaceAll('runner-02', 'kori-coding')
      .replaceAll('exec-eu-01', 'kori-gate')
      .replaceAll('review-executor-01', 'kori-review')
      .replace('<span class="badge warn">1 active hold</span>', `<span class="badge ok">Deploy ${D.number} live</span>`)
      .replace('Production (runner-01)', 'Production (agent-runner-01)')
      .replace("Backup unscheduled", 'Backups not active');
  }
  function asExample(html, tabKey, tabs, cur) {
    let out = patch(html).replace('<div class="page-head-right">', '<div class="page-head-right">' + chipExample);
    if (tabs) out = out.replace(/<div class="subnav" role="tablist">[\s\S]*?<\/div>/, `<div class="subnav" role="tablist">${tabs.map(([id, lbl]) => `<button type="button" role="tab" aria-selected="${cur === id}" class="subnav-tab ${cur === id ? 'active' : ''}" data-p-set="${tabKey}:${id}">${lbl}</button>`).join('')}</div>`);
    return out;
  }

  /* ---------------- Development ---------------- */
  const DEV_TABS = [['overview', 'Overview'], ['builds', 'Completed'], ['capacity', 'Hosts &amp; slots'], ['tokens', 'Usage'], ['security', 'Security']];
  function renderDevelopment() {
    const tab = S.devTab;
    const title = 'Development · ' + (DEV_TABS.find(t => t[0] === tab) || DEV_TABS[0])[1];
    if (tab === 'security') return asExample(orig.dev(), 'devTab', DEV_TABS, tab);
    const meta = 'Agent runs, integrations on develop and host capacity';
    const running = [...cardsIn('3-progress'), ...cardsIn('4-auto-review')];
    const ready = cardsIn('2-ready').slice().sort((a, b) => Date.parse(a.enteredLaneAt) - Date.parse(b.enteredLaneAt));
    let body = '';
    if (tab === 'overview') {
      body = `
        <section class="kpi-strip">
          <div class="kpi-card"><span class="kpi-label">On production</span><div class="kpi-value mono" style="font-size:18px">Deploy ${D.number}</div><div class="kpi-sub"><span class="mono">${esc(D.commit)}</span> since ${when(D.liveSince)}</div></div>
          <div class="kpi-card"><span class="kpi-label">In progress</span><div class="kpi-value">${cardsIn('3-progress').length}</div><div class="kpi-sub">${cardsIn('4-auto-review').length} more in auto review</div></div>
          <div class="kpi-card"><span class="kpi-label">Ready</span><div class="kpi-value">${cardsIn('2-ready').length}</div><div class="kpi-sub">Brief check passed, waiting for a slot</div></div>
          <div class="kpi-card"><span class="kpi-label">Completed today</span><div class="kpi-value">${today}</div><div class="kpi-sub">${fmt(C.completedTotal)} completed in total</div></div>
        </section>
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Develop after Deploy ${D.number}</h2><span class="panel-sub">Full verification on kori-gate before the switch</span></div>
          <div class="panel-body">
            <dl class="meta-grid">
              <dt>Verification</dt><dd><span class="badge warn">6 of 21,463 red</span> none a product defect: stale guards and tests from the team-member cards</dd>
              <dt>Decision</dt><dd>Switched with a documented reason after 2.5 min (10:47 to 10:50 UTC)</dd>
              <dt>Repair</dt><dd>${key('AGT-4981')} <span class="badge ok">Completed</span> 13 Dec 18:17 UTC</dd>
              <dt>Next deploy</dt><dd>Deploy ${D.number + 1}: not scheduled. Runs the same full verification first.</dd>
            </dl>
          </div>
        </section>
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Running now <span class="tab-count">${running.length}</span></h2><span class="panel-sub">Click a row to open the card</span></div>
          <table class="data-table i3-table">
            <thead><tr><th>Card</th><th>Title</th><th>Lane</th><th>Model</th><th>CLI</th><th class="r">Since</th></tr></thead>
            <tbody>${running.map(c => `<tr class="row-clickable" onclick="location.hash='#tasks/${esc(c.key)}'"><td>${key(c.key)}</td><td>${esc(c.title)}</td><td><span class="badge ${c.lane === '3-progress' ? 'info' : 'neutral'}">${laneName[c.lane]}</span></td><td>${model(c.model, c.level)}</td><td class="mono dim">${esc(c.cli || '—')}</td><td class="r mono dim">${age(c.enteredLaneAt)}</td></tr>`).join('')}</tbody>
          </table>
        </section>
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Next in Ready <span class="tab-count">${ready.length}</span></h2><span class="panel-sub">Oldest first</span></div>
          <table class="data-table i3-table">
            <thead><tr><th>Card</th><th>Title</th><th>Project</th><th>Model</th><th class="r">Waiting</th></tr></thead>
            <tbody>${ready.slice(0, 8).map(c => `<tr class="row-clickable" onclick="location.hash='#tasks/${esc(c.key)}'"><td>${key(c.key)}</td><td>${esc(c.title)}</td><td class="mono">${esc(c.project)}</td><td>${model(c.model, c.level)}</td><td class="r mono dim">${age(c.enteredLaneAt)}</td></tr>`).join('')}</tbody>
          </table>
          ${ready.length > 8 ? `<div class="panel-body" style="padding-top:6px"><a href="#tasks">All ${ready.length} on the taskboard</a></div>` : ''}
        </section>`;
    } else if (tab === 'builds') {
      const done = (C.recentDone || []).slice().sort((a, b) => Date.parse(b.at) - Date.parse(a.at));
      const since = done.filter(r => Date.parse(r.at) > Date.parse(D.liveSince)).length;
      body = `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Recently completed <span class="tab-count">${done.length}</span></h2><span class="panel-sub">${since} of them after Deploy ${D.number} went live · integrated on develop after the card gate</span></div>
          <table class="data-table i3-table">
            <thead><tr><th>Card</th><th>Title</th><th>Project</th><th>Model</th><th class="r">Completed</th></tr></thead>
            <tbody>${done.map(r => `<tr class="row-clickable" onclick="location.hash='#tasks/${esc(r.key)}'"><td>${key(r.key)}</td><td>${esc(r.title)}</td><td class="mono">${esc(r.project)}</td><td>${model(r.model)}</td><td class="r mono dim">${when(r.at)}</td></tr>`).join('')}</tbody>
          </table>
        </section>`;
    } else if (tab === 'capacity') {
      body = `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Hosts</h2><span class="panel-sub">Every host can take any kind of work; only the server has a special role</span></div>
          <table class="data-table i3-table">
            <thead><tr><th>Host</th><th>Role</th><th>Version</th><th>Slots</th><th>Now</th></tr></thead>
            <tbody>
              <tr><td class="mono"><strong>agent-runner-01</strong></td><td>Server (Task Server, API, web) and coding and review agents</td><td class="mono">0.9.5-${esc(D.commit)}</td><td class="mono">coding 9 · review 3</td><td>${cardsIn('3-progress').length} in progress</td></tr>
              <tr><td class="mono"><strong>kori-gate</strong></td><td>Gate worker: card gates and the full verification before a deploy</td><td class="mono">release ${esc(D.commit)}</td><td class="mono">1 lane</td><td class="dim">Idle</td></tr>
              <tr><td class="mono"><strong>kori-review</strong> · -2 · -3</td><td>Review containers on the KORI host</td><td class="mono">agent-review-host 0.9.56</td><td class="mono">3 containers</td><td>${cardsIn('4-auto-review').length} in auto review</td></tr>
              <tr><td class="mono"><strong>kori-coding</strong></td><td>Coding container on the KORI host</td><td class="mono">0.9.55 <span class="faint">· follows when idle</span></td><td class="mono">—</td><td class="dim">—</td></tr>
            </tbody>
          </table>
        </section>`;
    } else {
      body = `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Subscription windows</h2><span class="panel-sub">From the quota probe, ${when(C.capturedAt)}</span></div>
          <table class="data-table i3-table">
            <thead><tr><th>CLI</th><th>Window</th><th class="r">Used</th><th>Resets</th></tr></thead>
            <tbody>${C.quota.map(q => `<tr><td><strong>${esc(q.cli)}</strong></td><td>${esc(q.window || '—')}</td><td class="r mono">${q.used == null ? '<span class="dim">Not reported</span>' : q.used + ' %'}</td><td class="mono dim">${q.resets ? when(q.resets) : '—'}</td></tr>`).join('')}</tbody>
          </table>
        </section>
        ${asExample(orig.dev()).split('<section class="panel">').slice(1).map(s => '<section class="panel">' + s).join('').replace('<h2 class="panel-title">', `<h2 class="panel-title">${chipExample} `)}`;
    }
    return page('devTab', DEV_TABS, tab, title, meta, chipReal, body);
  }

  /* ---------------- Delivery ---------------- */
  const DEL_TABS = [['environments', 'Environments'], ['pipeline', 'Deploy flow'], ['history', `Deploy history (${DEPLOYS.length})`], ['rollouts', 'Rollout waves'], ['runbooks', 'Runbooks']];
  function renderDelivery() {
    const tab = S.delTab;
    if (tab === 'rollouts' || tab === 'runbooks') return asExample(orig.del(), 'delTab', DEL_TABS, tab);
    const title = 'Delivery · ' + DEL_TABS.find(t => t[0] === tab)[1].replace(/ \(\d+\)$/, '');
    const meta = 'From develop to production on agent-runner-01, one verified deploy at a time';
    let body = '';
    if (tab === 'environments') {
      body = `
        <section class="kpi-strip">
          <div class="kpi-card"><span class="kpi-label">Live</span><div class="kpi-value mono" style="font-size:18px">Deploy ${D.number}</div><div class="kpi-sub"><span class="mono">${esc(D.commit)}</span> · ${age(D.liveSince)} ago</div></div>
          <div class="kpi-card"><span class="kpi-label">Deploys since 9 Dec</span><div class="kpi-value">${DEPLOYS.length}</div><div class="kpi-sub">1 fully green, 4 switched with a documented reason</div></div>
          <div class="kpi-card"><span class="kpi-label">Switch downtime</span><div class="kpi-value">60 s</div><div class="kpi-sub">Median API downtime, last ${DEPLOYS.length}</div></div>
          <div class="kpi-card"><span class="kpi-label">Build to host installed</span><div class="kpi-value">28 min</div><div class="kpi-sub">Median; review hosts follow within the hour</div></div>
        </section>
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Environments</h2></div>
          <table class="data-table i3-table">
            <thead><tr><th>Environment</th><th>Where</th><th>Version</th><th>Since</th><th>State</th></tr></thead>
            <tbody>
              <tr><td><strong>Production</strong></td><td class="mono">agent-runner-01 · studio.example.com</td><td class="mono"><strong>${esc(D.commit)}</strong> <span class="faint">image ${esc(D.image)}</span></td><td class="mono dim">${when(D.liveSince)}</td><td><span class="badge ok">Live</span> <span class="dim">verify 6 red, none product (${key('AGT-4981')} completed)</span></td></tr>
              <tr><td><strong>Gate worker</strong></td><td class="mono">kori-gate</td><td class="mono">release ${esc(D.commit)}</td><td class="mono dim">${when(D.liveSince)}</td><td><span class="badge ok">Ready</span> <span class="dim">runs the next full verification</span></td></tr>
              <tr><td><strong>Review hosts</strong></td><td class="mono">KORI · kori-review, -2, -3</td><td class="mono">agent-review-host 0.9.56</td><td class="mono dim">13 Dec, 10:58 UTC</td><td><span class="badge ok">Live</span> <span class="dim">kori-coding still 0.9.55, follows when idle</span></td></tr>
              <tr><td><strong>develop</strong></td><td class="mono">GitHub · integration branch</td><td class="mono">head after the last card gate</td><td class="mono dim">continuous</td><td><span class="badge info">${today} cards completed today</span></td></tr>
            </tbody>
          </table>
        </section>`;
    } else if (tab === 'pipeline') {
      body = `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Deploy ${D.number}, step by step</h2><span class="panel-sub">13 Dec 2026 · all times UTC</span></div>
          <div class="panel-body">
            <div class="i3-deploy-flow">
              <div><div class="k">1 · Build</div><div class="v">6 min</div><div class="s">10:33 to 10:39 · agent-host, engine, API and web images, gate worker</div></div>
              <div><div class="k">2 · Full verification</div><div class="v">14 min</div><div class="s">kori-gate 10:33 to 10:47 · 6 of 21,463 red, none product</div></div>
              <div><div class="k">3 · Decision</div><div class="v">2.5 min</div><div class="s">Switch with a documented reason · repair card AGT-4981</div></div>
              <div><div class="k">4 · Switch</div><div class="v">47 s</div><div class="s">API downtime 10:51:43 to 10:52:30 · host installed 10:53</div></div>
              <div><div class="k">5 · Review hosts</div><div class="v">to 11:33</div><div class="s">KORI containers recreated when idle · catalog check</div></div>
            </div>
          </div>
        </section>
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Rules for every deploy</h2></div>
          <div class="panel-body">
            <dl class="meta-grid">
              <dt>Source</dt><dd>develop head; main is the release branch</dd>
              <dt>Gate</dt><dd>Full verification on kori-gate before the switch. A red result needs a decision with a written reason and a repair card.</dd>
              <dt>No lost work</dt><dd>The switch waits until the integration lane is idle.</dd>
              <dt>Record</dt><dd>Durations of every phase go into the deploy log after the deploy.</dd>
            </dl>
          </div>
        </section>`;
    } else {
      body = `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Deploys since 9 Dec</h2><span class="panel-sub">Newest first · from the deploy log</span></div>
          <table class="data-table i3-table">
            <thead><tr><th>Deploy</th><th>Commit</th><th>Live since</th><th class="r">Commits</th><th>Verification</th><th class="r">Downtime</th><th class="r">To host</th><th>Main content</th></tr></thead>
            <tbody>${DEPLOYS.map(d => `<tr><td><strong>${d.n}</strong>${d.n === D.number ? ' <span class="badge ok">Live</span>' : ''}</td><td class="mono">${d.sha}</td><td class="mono dim">${when(d.at)}</td><td class="r mono">${d.commits ?? '—'}</td><td><span class="badge ${d.tone}">${d.tone === 'ok' ? 'Green' : 'Red, switched'}</span> <span class="dim">${esc(d.verify)}</span>${d.repair ? ' · ' + key(d.repair) : ''}</td><td class="r mono">${d.downtime}</td><td class="r mono">${d.e2e}</td><td class="dim">${esc(d.note)}</td></tr>`).join('')}</tbody>
          </table>
        </section>`;
    }
    return page('delTab', DEL_TABS, tab, title, meta, chipReal, body);
  }

  /* ---------------- Operations ---------------- */
  function renderOperations() {
    if (S.opsTab !== 'overview') return asExample(orig.ops());
    const ops = Object.entries(C.escalations).filter(([, e]) => ['Review infrastructure', 'Integration', 'Host environment'].includes(e.kind));
    const html = patch(orig.ops());
    const start = html.indexOf('<section class="panel">');
    const head = html.slice(0, start).replace('<div class="page-head-right">', '<div class="page-head-right">' + chipReal);
    const tiles = `
      <section class="panel">
        <div class="ops-grid">
          <div class="ops-tile"><div class="ops-tile-head"><span>Production</span><span class="mono faint">${age(D.liveSince)}</span></div><div class="ops-metric">Deploy ${D.number}</div><div class="dim mono" style="font-size:11.5px">${esc(D.commit)}</div></div>
          <div class="ops-tile"><div class="ops-tile-head"><span>Infrastructure escalations</span><span class="mono faint">open</span></div><div class="ops-metric" style="color:var(--state-warn)">${ops.length}</div><div class="dim" style="font-size:11.5px">of ${Object.keys(C.escalations).length} escalated cards</div></div>
          <div class="ops-tile"><div class="ops-tile-head"><span>Backups</span><span class="mono faint">AGT-4570</span></div><div class="ops-metric" style="color:var(--state-warn)">Not active</div><div class="dim" style="font-size:11.5px">Card in Backlog: activate and verify the first external copy</div></div>
          <div class="ops-tile"><div class="ops-tile-head"><span>Coding</span><span class="mono faint">agent-runner-01</span></div><div class="ops-metric">${cardsIn('3-progress').length} / 9</div><div class="dim" style="font-size:11.5px">coding slots busy</div></div>
        </div>
      </section>
      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">Escalated for infrastructure reasons</h2><span class="panel-sub">Review hosts, integration and host environment · click to open</span></div>
        <table class="data-table i3-table">
          <thead><tr><th>Card</th><th>Kind</th><th>Reason</th><th class="r">Since</th></tr></thead>
          <tbody>${ops.map(([k, e]) => `<tr class="row-clickable" onclick="location.hash='#tasks/${esc(k)}'"><td>${key(k)}</td><td><span class="badge warn">${esc(e.kind)}</span></td><td>${esc(e.reason)}</td><td class="r mono dim">${age(e.since)}</td></tr>`).join('')}</tbody>
        </table>
      </section>`;
    return start > 0 ? head + tiles : html;
  }

  /* ---------------- Installation ---------------- */
  function renderInstallation() {
    const paused = !!S.t2KillSwitch;
    const T = X.TEAM || {};
    return `
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Installation</h1>
          <span class="page-meta">Agent Studio on agent-runner-01 · https://studio.example.com</span>
        </div>
        <div class="page-head-right">
          ${chipReal}
          <button type="button" class="pill-btn ${paused ? 'primary' : ''}" data-p-toggle="t2KillSwitch">${paused ? 'Paused: resume all agents' : 'Pause all agents'}</button>
        </div>
      </div>
      <section class="kpi-strip">
        <div class="kpi-card"><span class="kpi-label">Studio</span><div class="kpi-value" style="color:${paused ? 'var(--state-danger)' : 'var(--state-ok)'}">${paused ? 'Paused' : 'Running'}</div><div class="kpi-sub">Deploy ${D.number} · <span class="mono">${esc(D.commit)}</span></div></div>
        <div class="kpi-card"><span class="kpi-label">Projects with open cards</span><div class="kpi-value">${C.projects.length}</div><div class="kpi-sub">${C.openTotal} open cards in total</div></div>
        <div class="kpi-card"><span class="kpi-label">Team AGT</span><div class="kpi-value">v${esc(T.version || 6)}</div><div class="kpi-sub">Studio data repo <span class="mono">${esc(T.dataRepoCommit || '3f2a1c7')}</span></div></div>
        <div class="kpi-card"><span class="kpi-label">Operator CLI</span><div class="kpi-value mono" style="font-size:18px">studio-op</div><div class="kpi-sub">Same routes as the web app</div></div>
      </section>
      <div class="two-col">
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head"><h2 class="panel-title">Services and hosts</h2></div>
          <table class="data-table i3-table">
            <thead><tr><th>Part</th><th>Where</th><th>Version</th><th>State</th></tr></thead>
            <tbody>
              <tr><td><strong>Task Server, API, web</strong></td><td class="mono">agent-runner-01</td><td class="mono">${esc(D.commit)}</td><td><span class="badge ${paused ? 'warn' : 'ok'}">${paused ? 'Paused' : 'Healthy'}</span></td></tr>
              <tr><td><strong>Coding and review agents</strong></td><td class="mono">agent-runner-01</td><td class="mono">0.9.5</td><td><span class="badge ok">9 + 3 slots</span></td></tr>
              <tr><td><strong>Gate worker</strong></td><td class="mono">kori-gate</td><td class="mono">${esc(D.commit)}</td><td><span class="badge ok">Ready</span></td></tr>
              <tr><td><strong>Review host</strong></td><td class="mono">KORI</td><td class="mono">0.9.56</td><td><span class="badge ok">3 containers</span></td></tr>
              <tr><td><strong>Backups</strong></td><td class="mono">—</td><td class="mono">—</td><td><span class="badge warn">Not active</span> ${key('AGT-4570')}</td></tr>
              <tr><td><strong>Organisation department</strong></td><td class="mono">Team AGT</td><td class="mono">Ellis v1</td><td><span class="badge neutral">Not activated</span></td></tr>
            </tbody>
          </table>
        </section>
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head"><h2 class="panel-title">Operator access</h2></div>
          <div class="panel-body">
            <dl class="meta-grid">
              <dt>Origin</dt><dd class="mono">https://studio.example.com</dd>
              <dt>Operator CLI</dt><dd><span class="mono">studio-op</span>: watch decisions, continue rounds, accept cards, deploy runbooks</dd>
              <dt>Owner only</dt><dd>CLI logins, secrets, step-up actions, pausing all agents, rule changes that hit a fixed limit</dd>
              <dt>Studio data</dt><dd>Team, roles, prompts and decision records live in their own Git repository, versioned</dd>
              <dt>Pause</dt><dd>Stops new claims on every host; running agents finish their current step</dd>
            </dl>
          </div>
        </section>
      </div>`;
  }

  P.renderDevelopment = renderDevelopment;
  P.renderDelivery = renderDelivery;
  P.renderOperations = renderOperations;
  P.renderInstallation = renderInstallation;
})();
