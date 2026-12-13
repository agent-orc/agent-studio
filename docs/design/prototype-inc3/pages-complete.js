// ============================================================================
// Agent Studio — Inc 2 Complete Blueprint Pages
// Eliminates every thin stub or repeated tab across:
// - Workspace Settings (6 interactive tabs: Models & CLIs, Quota/G4, Review, Notifications, Security/T2, Appearance)
// - Development (5 distinct tabs: Overview, Builds, Security, Coding Capacity, Token Usage)
// - Delivery (5 distinct tabs: Environments, Pipeline, History, Rollouts, Runbooks)
// - Operations (7 distinct tabs: Overview, Topology SVG, Infrastructure, Monitoring, Security, Incidents, Recovery)
// - Projects (filterable + clickable project drawer + Register project)
// - Instructions (filterable + clickable prompt/diff inspector drawer)
// - Users (3 tabs: Principals, Tokens & Sessions, Audit Log)
// - Installation (Full service health, studio-op diagnostics, T2 Kill Switch)
// - Style System (Live R1–R9 audit + Light/Dark color token swatches + component specimens)
// - DOKU (Human Operator 3-Minute Daily Loop, Architecture, CLI cheat sheet, Keyboard shortcuts)
// ============================================================================
(function () {
  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  const pState = {
    settingsTab: 'models',   // models | guardrails | automation | notifications | security | appearance
    billingMode: 'subscription',
    fallbackPct: 85,
    earlyWarnPct: 70,
    visualGate: true,
    autoAcceptDocs: true,
    reviewBudget: 3,
    driftAutoFlag: true,
    quietHours: '22:00 – 07:00 CET',
    digestCadence: 'Daily 08:00 CET',
    t2KillSwitch: false,
    devTab: 'overview',      // overview | builds | security | capacity | tokens
    delTab: 'environments',  // environments | pipeline | history | rollouts | runbooks
    opsTab: 'overview',      // overview | topology | infrastructure | monitoring | security | incidents | recovery
    usersTab: 'principals',  // principals | tokens | audit
    backupScheduled: false,
    lastDrillResult: '2.724 s (05 Oct 2026)',
    projQuery: '',
    instrKind: 'all',
    instrQuery: '',
    revokedTokens: {},
    extraTokens: [],
    prodHoldReleased: false,
  };

  /* ==================== 1. COMPLETE WORKSPACE SETTINGS (#settings) ==================== */
  function renderSettingsComplete(D, state) {
    const tab = pState.settingsTab;
    const tabs = [
      ['models', 'Models & CLIs'],
      ['guardrails', 'Quota & Guardrails (G4)'],
      ['automation', 'Review & Automation'],
      ['notifications', 'Notifications'],
      ['security', 'Security & T2'],
      ['appearance', 'Appearance & Shortcuts'],
    ];

    return `
      <div class="subnav" role="tablist" aria-label="Workspace settings sections">
        ${tabs.map(([id, lbl]) => `<button type="button" role="tab" aria-selected="${tab === id}" class="subnav-tab ${tab === id ? 'active' : ''}" data-p-set="settingsTab:${id}">${lbl}</button>`).join('')}
      </div>

      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Workspace settings · ${esc(tabs.find(t => t[0] === tab)?.[1] || 'Models & CLIs')}</h1>
          <span class="page-meta">Studio Engineering (13 projects) · Policy changes are version-tracked by Ellis (Organisation)</span>
        </div>
        <div class="page-head-right">
          <button class="pill-btn" type="button" data-open-chg="CH-AGT-27">Inspect G4 @ v2 impact →</button>
        </div>
      </div>

      ${tab === 'models' ? `
        <section class="panel">
          <div class="panel-head">
            <div><h2 class="panel-title">Billing view &amp; installation quotas</h2><span class="panel-sub">Choose the usage measure shown in the footer · Checked 10 Dec 2026, 06:00 UTC</span></div>
            <div class="seg">
              <button type="button" class="${pState.billingMode === 'subscription' ? 'active' : ''}" data-p-set="billingMode:subscription">Subscription</button>
              <button type="button" class="${pState.billingMode === 'metered' ? 'active' : ''}" data-p-set="billingMode:metered">Metered (API equiv)</button>
            </div>
          </div>
          <div class="panel-body two-col">
            <div>
              <div style="display:flex;justify-content:space-between;margin-bottom:5px"><strong>Codex · Weekly</strong><strong class="mono">${pState.billingMode === 'subscription' ? '73%' : '$148.20 / $200'}</strong></div>
              <div class="bar-track" style="height:8px"><div class="bar-fill warn" style="width:73%"></div></div>
              <div class="dim" style="font-size:12px;margin-top:4px">Early warn at ${pState.earlyWarnPct}% · Auto-fallback to Claude at <strong>${pState.fallbackPct}%</strong> (G4 @ v2)</div>
            </div>
            <div>
              <div style="display:flex;justify-content:space-between;margin-bottom:5px"><strong>Claude · Weekly</strong><strong class="mono">${pState.billingMode === 'subscription' ? '23%' : '$46.80 / $200'}</strong></div>
              <div class="bar-track" style="height:8px"><div class="bar-fill ok" style="width:23%"></div></div>
              <div class="dim" style="font-size:12px;margin-top:4px">Healthy fallback &amp; review headroom (Sonnet 5.5 + Opus 5.5)</div>
            </div>
          </div>
        </section>

        <section class="panel">
          <div class="panel-head"><div><h2 class="panel-title">CLI management, completion contracts &amp; runner paths</h2><span class="panel-sub">All CLIs run inside isolated container-default worktrees (AGT-W6 @ v3)</span></div></div>
          <table class="data-table">
            <thead><tr><th>Setting</th><th>Value</th><th>Applies to</th><th>Status</th></tr></thead>
            <tbody>
              <tr><td><strong>Codex CLI completion contract</strong></td><td class="mono">Typed completion event (v2)</td><td>Installation</td><td><span class="badge ok">Active</span></td></tr>
              <tr><td><strong>Claude Code completion contract</strong></td><td class="mono">Typed completion event (v2)</td><td>Installation</td><td><span class="badge ok">Active</span></td></tr>
              <tr><td><strong>Gemini CLI completion contract</strong></td><td class="mono">Typed completion event (v1)</td><td>Installation</td><td><span class="badge ok">Active</span></td></tr>
              <tr><td><strong>Default coding model (Implementation)</strong></td><td class="mono">gpt-6.2-sol · thinking: high</td><td>Studio Engineering</td><td><span class="badge info">Primary</span></td></tr>
              <tr><td><strong>Default review &amp; advisory model</strong></td><td class="mono">claude-opus-5-5 / claude-sonnet-5-5 · high</td><td>Quality &amp; Organisation</td><td><span class="badge info">Primary</span></td></tr>
              <tr><td><strong>CLI paths &amp; project roots</strong></td><td class="mono">/srv/runners/worktrees/{project}/{key}</td><td>runner-01, runner-02</td><td><span class="badge ok">Verified</span></td></tr>
              <tr><td><strong>Session working directory isolation</strong></td><td class="mono">Ephemeral git worktree + SELinux container</td><td>All 13 projects</td><td><span class="badge ok">Enforced</span></td></tr>
              <tr><td><strong>Operator CLI endpoint</strong></td><td class="mono">studio-op → https://studio.example.com</td><td>Owner / Operator</td><td><span class="badge ok">Authenticated</span></td></tr>
            </tbody>
          </table>
        </section>
      ` : tab === 'guardrails' ? `
        <section class="panel">
          <div class="panel-head">
            <div><h2 class="panel-title">G4 · Cost &amp; Quota Fallback Policy (Currently v2)</h2><span class="panel-sub">Changing thresholds publishes G4 @ v3 and activates 7-day Organisation department monitoring</span></div>
            <span class="ver-chip current">G4 @ v2 · -68% quota waits</span>
          </div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:14px">
            <div style="display:grid;grid-template-columns:1fr 1fr;gap:14px">
              <div style="padding:12px;border-radius:var(--radius-sm);background:var(--bg-subtle);border:1px solid var(--border)">
                <div style="display:flex;justify-content:space-between;margin-bottom:6px"><strong>Codex → Claude Fallback Threshold</strong><strong class="mono" style="color:var(--accent-strong)">${pState.fallbackPct}%</strong></div>
                <input type="range" min="70" max="95" step="5" value="${pState.fallbackPct}" id="setFallbackSlider" style="width:100%">
                <div class="dim" style="font-size:11.5px;margin-top:4px">Lowered from 90% → 85% in CH-AGT-27; cut overnight quota deferrals from 38/d to 12/d.</div>
              </div>
              <div style="padding:12px;border-radius:var(--radius-sm);background:var(--bg-subtle);border:1px solid var(--border)">
                <div style="display:flex;justify-content:space-between;margin-bottom:6px"><strong>Early Utilization Warning</strong><strong class="mono">${pState.earlyWarnPct}%</strong></div>
                <input type="range" min="50" max="80" step="5" value="${pState.earlyWarnPct}" id="setWarnSlider" style="width:100%">
                <div class="dim" style="font-size:11.5px;margin-top:4px">Notifies Noa (Cost) to downgrade low-risk doc cards from high → medium reasoning.</div>
              </div>
            </div>
            <table class="data-table">
              <thead><tr><th>Task Tier</th><th>Primary Model</th><th>Fallback Model</th><th>Max Spend / Card</th></tr></thead>
              <tbody>
                <tr><td><strong>Architecture &amp; Core Backend</strong></td><td class="mono">gpt-6.2-sol (high)</td><td class="mono">claude-opus-5-5 (high)</td><td class="mono">$12.00</td></tr>
                <tr><td><strong>UI &amp; Component Implementation</strong></td><td class="mono">gpt-6.2-sol (med)</td><td class="mono">claude-sonnet-5-5 (med)</td><td class="mono">$6.00</td></tr>
                <tr><td><strong>Docs, Wiki &amp; Triage</strong></td><td class="mono">gpt-6.2-mini (low)</td><td class="mono">claude-sonnet-5-5 (low)</td><td class="mono">$1.50</td></tr>
              </tbody>
            </table>
          </div>
        </section>
      ` : tab === 'automation' ? `
        <section class="panel">
          <div class="panel-head"><div><h2 class="panel-title">Review Gates, Verification &amp; Drift watch</h2><span class="panel-sub">Controls Quinn @ v6 (CH-AGT-28) and Ellis @ v1</span></div></div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:10px">
            <div class="doc-reader-row">
              <div><strong style="color:var(--fg-strong)">Require visual proof receipt on UI cards (CH-AGT-28)</strong><div class="dim" style="font-size:11.5px">Playwright Light + Dark captures required before Accept verdict (-80% escaped regressions).</div></div>
              <button type="button" class="pill-btn ${pState.visualGate ? 'primary' : ''}" data-p-toggle="visualGate">${pState.visualGate ? 'Enabled ✓' : 'Disabled'}</button>
            </div>
            <div class="doc-reader-row">
              <div><strong style="color:var(--fg-strong)">Auto-flag version drift across open cards &amp; readers</strong><div class="dim" style="font-size:11.5px">Ellis (Organisation) highlights cards/readers pinned to superseded doc, prompt or goal revisions.</div></div>
              <button type="button" class="pill-btn ${pState.driftAutoFlag ? 'primary' : ''}" data-p-toggle="driftAutoFlag">${pState.driftAutoFlag ? 'Enabled ✓' : 'Disabled'}</button>
            </div>
            <div class="doc-reader-row">
              <div><strong style="color:var(--fg-strong)">Auto-accept low-risk documentation typos after green lint</strong><div class="dim" style="font-size:11.5px">Reduces Human Review queue load without weakening code or UI gates.</div></div>
              <button type="button" class="pill-btn ${pState.autoAcceptDocs ? 'primary' : ''}" data-p-toggle="autoAcceptDocs">${pState.autoAcceptDocs ? 'Enabled ✓' : 'Disabled'}</button>
            </div>
            <div class="doc-reader-row">
              <div><strong style="color:var(--fg-strong)">Max autonomous review rounds before Owner escalation</strong><div class="dim" style="font-size:11.5px">Prevents infinite agent rework loops and unbounded token burn (G7).</div></div>
              <div class="seg">${[2, 3, 5].map(n => `<button type="button" class="${pState.reviewBudget === n ? 'active' : ''}" data-p-num="reviewBudget:${n}">${n} rounds</button>`).join('')}</div>
            </div>
          </div>
        </section>
      ` : tab === 'notifications' ? `
        <section class="panel">
          <div class="panel-head"><div><h2 class="panel-title">Human Attention &amp; Escalation Routing</h2><span class="panel-sub">Designed to protect focus: only acute Owner decisions interrupt</span></div></div>
          <table class="data-table">
            <thead><tr><th>Signal</th><th>Channel</th><th>Cadence</th><th>State</th></tr></thead>
            <tbody>
              <tr><td><strong>Production Release Hold / Escalated Card</strong></td><td>Desktop + Push + Topbar Badge</td><td>Immediate</td><td><span class="badge ok">Active</span></td></tr>
              <tr><td><strong>Blocking Owner Decision (DEC-xx)</strong></td><td>Overview + Decisions Badge</td><td>Immediate</td><td><span class="badge ok">Active</span></td></tr>
              <tr><td><strong>Ellis (Organisation) Impact Digest</strong></td><td>Daily Briefing</td><td class="mono">${esc(pState.digestCadence)}</td><td><span class="badge ok">Active</span></td></tr>
              <tr><td><strong>Version Drift Warning (Stale pins)</strong></td><td>In-place Card &amp; Doc Badges</td><td>Passive (non-interrupting)</td><td><span class="badge info">Quiet</span></td></tr>
              <tr><td><strong>Quiet hours (non-emergency notifications)</strong></td><td class="mono">${esc(pState.quietHours)}</td><td>Queued for morning briefing</td><td><span class="badge ok">Active</span></td></tr>
            </tbody>
          </table>
        </section>
      ` : tab === 'security' ? `
        <section class="panel">
          <div class="panel-head"><div><h2 class="panel-title">Security, Credential Fencing (OA-D4) &amp; T2 Step-Up</h2><span class="panel-sub">Owner-only controls enforced at the control plane</span></div></div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:10px">
            <div class="doc-reader-row">
              <div><strong style="color:var(--fg-strong)">Hardware key T2 step-up for installation changes</strong><div class="dim" style="font-size:11.5px">Required for CLI logins, token issuance, kill switch, and secret rotation.</div></div>
              <span class="badge ok">Hardware Key Enrolled ✓</span>
            </div>
            <div class="doc-reader-row">
              <div><strong style="color:var(--fg-strong)">Refused routes for autonomous operator agents</strong><div class="dim mono" style="font-size:11.5px">/api/auth/* · /api/v1/* · /hubs/* · raw secret files</div></div>
              <span class="badge ok">Fenced (G5 @ v1)</span>
            </div>
            <div class="doc-reader-row">
              <div><strong style="color:var(--fg-strong)">Emergency Execution Kill Switch (Owner T2)</strong><div class="dim" style="font-size:11.5px">Immediately pauses all autonomous runner claims across all 13 projects.</div></div>
              <button type="button" class="pill-btn ${pState.t2KillSwitch ? 'primary' : ''}" data-p-toggle="t2KillSwitch">${pState.t2KillSwitch ? 'PAUSED — Resume Fleet' : 'Armed (Fleet Running)'}</button>
            </div>
          </div>
        </section>
      ` : `
        <section class="panel">
          <div class="panel-head"><div><h2 class="panel-title">Appearance &amp; Keyboard Shortcuts</h2><span class="panel-sub">R5 dual-theme parity &amp; fast keyboard navigation</span></div></div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:12px">
            <div class="doc-reader-row">
              <div><strong style="color:var(--fg-strong)">Interface Theme</strong><div class="dim" style="font-size:11.5px">Light &amp; Dark palettes share exact semantic contrast ratios (R5).</div></div>
              <button type="button" class="pill-btn" onclick="document.getElementById('themeToggleBtn').click()">Toggle Light / Dark (Current: ${esc(state.theme)})</button>
            </div>
            <table class="data-table">
              <thead><tr><th>Shortcut</th><th>Action</th><th>Scope</th></tr></thead>
              <tbody>
                <tr><td class="mono"><strong>G then T</strong></td><td>Jump to Taskboard (160 open)</td><td>Global</td></tr>
                <tr><td class="mono"><strong>G then D</strong></td><td>Jump to Documents (151)</td><td>Global</td></tr>
                <tr><td class="mono"><strong>G then W</strong></td><td>Jump to 3-Pane Wiki</td><td>Global</td></tr>
                <tr><td class="mono"><strong>[ / ]</strong></td><td>Previous / Next task in lane</td><td>Task Detail</td></tr>
                <tr><td class="mono"><strong>Esc</strong></td><td>Close active Sidesheet / Log Overlay</td><td>Global</td></tr>
              </tbody>
            </table>
          </div>
        </section>
      `}
    `;
  }

  /* ==================== 2. COMPLETE DEVELOPMENT (#development — 5 DISTINCT TABS) ==================== */
  function renderDevelopmentComplete() {
    const tab = pState.devTab;
    const tabs = [['overview', 'Overview'], ['builds', 'Builds & Gates'], ['security', 'Security'], ['capacity', 'Coding capacity'], ['tokens', 'Token usage']];
    return `
      <div class="subnav" role="tablist">
        ${tabs.map(([id, lbl]) => `<button type="button" class="subnav-tab ${tab === id ? 'active' : ''}" data-p-set="devTab:${id}">${lbl}</button>`).join('')}
      </div>
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Development · ${esc(tabs.find(t => t[0] === tab)?.[1])}</h1>
          <span class="page-meta">Remote builds, worktree verification gates, runner coding capacity &amp; token ledger (G3 @ v1)</span>
        </div>
        <div class="page-head-right"><span class="ver-chip current">G3 @ v1 · Remote-only builds</span></div>
      </div>

      ${tab === 'overview' ? `
        <section class="kpi-strip">
          <div class="kpi-card"><span class="kpi-label">Latest AGT build</span><div class="kpi-value mono" style="font-size:18px">e1aaf37af</div><div class="kpi-sub">Held at backend verification (<a href="#tasks/AGT-4966">AGT-4966</a>)</div></div>
          <div class="kpi-card"><span class="kpi-label">Active coding runs</span><div class="kpi-value" style="color:var(--state-ok)">2 live</div><div class="kpi-sub">4 / 6 runner slots busy across 2 Linux hosts</div></div>
          <div class="kpi-card"><span class="kpi-label">R1–R9 structure lint</span><div class="kpi-value">100%</div><div class="kpi-sub">0 hard-rule violations in last 42 merges</div></div>
          <div class="kpi-card"><span class="kpi-label">5-day tokens (AGT)</span><div class="kpi-value">4.3 bn</div><div class="kpi-sub">1,804 calls · Codex 73% / Claude 23%</div></div>
        </section>
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Active worktrees &amp; live execution branches</h2><span class="panel-sub">Click any card to open Task Detail</span></div>
          <table class="data-table">
            <thead><tr><th>Card</th><th>Branch</th><th>Runner Host</th><th>Live Step</th><th>Tokens</th></tr></thead>
            <tbody>
              <tr class="row-clickable" onclick="location.hash='#tasks/AGT-4778'"><td class="mono"><strong>AGT-4778</strong></td><td class="mono dim">feat/agt-4778-lineage-related-panel</td><td class="mono">runner-02</td><td><span class="badge info"><span class="live-beacon"></span>Running lint:structure · 4m 12s</span></td><td class="mono">218k</td></tr>
              <tr class="row-clickable" onclick="location.hash='#tasks/AGT-4141'"><td class="mono"><strong>AGT-4141</strong></td><td class="mono dim">feat/agt-4141-merge-gate-receipts</td><td class="mono">exec-eu-01</td><td><span class="badge info"><span class="live-beacon"></span>Running integration gate · 6m 40s</span></td><td class="mono">490k</td></tr>
              <tr class="row-clickable" onclick="location.hash='#tasks/AGT-4966'"><td class="mono"><strong>AGT-4966</strong></td><td class="mono dim">fix/agt-4966-backend-verification-timeout</td><td class="mono">runner-01</td><td><span class="badge danger">Timed out · Release hold</span></td><td class="mono">840k</td></tr>
            </tbody>
          </table>
        </section>
      ` : tab === 'builds' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Recent remote builds &amp; verification receipts</h2><span class="panel-sub">All builds execute remotely inside isolated containers</span></div>
          <table class="data-table">
            <thead><tr><th>Commit SHA</th><th>Card</th><th>Unit Tests</th><th>E2E / Visual</th><th>Duration</th><th>Gate Status</th></tr></thead>
            <tbody>
              <tr class="row-clickable" onclick="location.hash='#tasks/AGT-4966'"><td class="mono"><strong>e1aaf37af</strong></td><td class="mono">AGT-4966</td><td><span class="badge ok">412 / 412</span></td><td><span class="badge danger">Backend timeout 900s</span></td><td class="mono">15m 00s</td><td><span class="badge danger">Release Hold</span></td></tr>
              <tr class="row-clickable" onclick="location.hash='#tasks/AGT-4919'"><td class="mono"><strong>89405c5</strong></td><td class="mono">AGT-4919</td><td><span class="badge ok">412 / 412</span></td><td><span class="badge ok">38 / 38 Light+Dark</span></td><td class="mono">4m 28s</td><td><span class="badge ok">Accept Ready</span></td></tr>
              <tr class="row-clickable" onclick="location.hash='#tasks/AGT-4912'"><td class="mono"><strong>7b19e04</strong></td><td class="mono">AGT-4912</td><td><span class="badge ok">412 / 412</span></td><td><span class="badge ok">38 / 38 Passed</span></td><td class="mono">3m 54s</td><td><span class="badge info">In Integration</span></td></tr>
              <tr><td class="mono"><strong>9b9c53b6</strong></td><td class="mono">AGT-4847</td><td><span class="badge ok">409 / 409</span></td><td><span class="badge ok">38 / 38 Passed</span></td><td class="mono">4m 11s</td><td><span class="badge ok">Serving Prod</span></td></tr>
            </tbody>
          </table>
        </section>
      ` : tab === 'security' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Security, SAST &amp; Credential Fencing (SM-1 / G5)</h2><span class="panel-sub">Zero raw secrets or unapproved host mounts allowed</span></div>
          <table class="data-table">
            <thead><tr><th>Control</th><th>Scope</th><th>Last Check</th><th>Findings</th><th>Status</th></tr></thead>
            <tbody>
              <tr><td><strong>Secret &amp; Token Leak Scanner</strong></td><td>All commits + logs</td><td class="mono dim">18m ago</td><td class="mono">0 leaks</td><td><span class="badge ok">Passed</span></td></tr>
              <tr><td><strong>SELinux Container Mount Policy</strong></td><td>runner-01, runner-02</td><td class="mono dim">3h ago</td><td class="mono">1 blocked (AGT-4408)</td><td><span class="badge warn">Enforcing</span></td></tr>
              <tr><td><strong>NPM &amp; NuGet Dependency Audit</strong></td><td>Frontend + Backend</td><td class="mono dim">4h ago</td><td class="mono">0 critical · 2 low</td><td><span class="badge ok">Clean</span></td></tr>
              <tr><td><strong>Operator Route Fence (OA-D4)</strong></td><td>studio-op CLI</td><td class="mono dim">Today 08:00</td><td class="mono">0 bypasses</td><td><span class="badge ok">Verified</span></td></tr>
            </tbody>
          </table>
        </section>
      ` : tab === 'capacity' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Runner fleet coding capacity &amp; queue eligibility</h2><span class="panel-sub">4 of 6 execution slots busy · 2 review executor slots available</span></div>
          <table class="data-table">
            <thead><tr><th>Host</th><th>Role</th><th>Slots</th><th>Active Task(s)</th><th>CPU / RAM</th><th>State</th></tr></thead>
            <tbody>
              <tr><td class="mono"><strong>runner-01</strong></td><td>Coding + Control Plane</td><td class="mono">2 / 3</td><td class="mono">AGT-4966 (hold), AGT-4912</td><td class="mono">38% · 14.2/32 GB</td><td><span class="badge ok">Healthy</span></td></tr>
              <tr><td class="mono"><strong>runner-02</strong></td><td>Coding Executor</td><td class="mono">2 / 3</td><td class="mono">AGT-4778 (live), AGT-4141</td><td class="mono">54% · 18.6/32 GB</td><td><span class="badge ok">Active</span></td></tr>
              <tr><td class="mono"><strong>exec-eu-01</strong></td><td>Remote Verification</td><td class="mono">1 / 2</td><td class="mono">AGT-4141 integration gate</td><td class="mono">42% · 9.1/16 GB</td><td><span class="badge ok">Healthy</span></td></tr>
              <tr><td class="mono"><strong>review-executor-01</strong></td><td>Visual + Semantic Review</td><td class="mono">0 / 2</td><td class="dim">Idle · Ready for pickup</td><td class="mono">6% · 3.4/16 GB</td><td><span class="badge ok">Ready</span></td></tr>
            </tbody>
          </table>
        </section>
      ` : `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">5-Day Token Ledger &amp; Cost Attribution</h2><span class="panel-sub">20,454 priced model calls across 13 projects (O1 @ v1)</span></div>
          <table class="data-table">
            <thead><tr><th>Model Tier</th><th class="r">Calls (5d)</th><th class="r">Total Tokens</th><th class="r">Cache Hit</th><th class="r">API Equiv Cost</th><th>Primary Workload</th></tr></thead>
            <tbody>
              <tr><td class="mono"><strong>gpt-6.2-sol</strong></td><td class="r mono">1,240</td><td class="r mono">3.42 bn</td><td class="r mono">64%</td><td class="r mono"><strong>$118.40</strong></td><td>Core implementation &amp; refactors</td></tr>
              <tr><td class="mono"><strong>claude-sonnet-5-5</strong></td><td class="r mono">418</td><td class="r mono">0.91 bn</td><td class="r mono">71%</td><td class="r mono"><strong>$31.20</strong></td><td>Fallback &amp; UI review</td></tr>
              <tr><td class="mono"><strong>claude-opus-5-5</strong></td><td class="r mono">162</td><td class="r mono">0.48 bn</td><td class="r mono">58%</td><td class="r mono"><strong>$34.90</strong></td><td>Quinn (Quality lead), Ellis &amp; Second opinion</td></tr>
              <tr><td class="mono"><strong>gpt-6.2-mini</strong></td><td class="r mono">610</td><td class="r mono">0.34 bn</td><td class="r mono">82%</td><td class="r mono"><strong>$8.60</strong></td><td>Brief checks, triage &amp; doc sync</td></tr>
            </tbody>
          </table>
        </section>
      `}
    `;
  }

  /* ==================== 3. COMPLETE DELIVERY (#delivery — 5 DISTINCT TABS) ==================== */
  function renderDeliveryComplete() {
    const tab = pState.delTab;
    const tabs = [['environments', 'Environments'], ['pipeline', 'Promotion pipeline'], ['history', 'Revision history (11)'], ['rollouts', 'Rollout waves'], ['runbooks', 'Runbooks']];
    return `
      <div class="subnav" role="tablist">
        ${tabs.map(([id, lbl]) => `<button type="button" class="subnav-tab ${tab === id ? 'active' : ''}" data-p-set="delTab:${id}">${lbl}</button>`).join('')}
      </div>
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Delivery · ${esc(tabs.find(t => t[0] === tab)?.[1])}</h1>
          <span class="page-meta">Exact-commit artifact promotion across environments · Production stays protected during holds</span>
        </div>
        <div class="page-head-right"><span class="ver-chip current">G1 @ v2 · Zero orphan runs</span></div>
      </div>

      ${tab === 'environments' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Environment serving matrix</h2><span class="panel-sub">${pState.prodHoldReleased ? 'Hold manually cleared (demo)' : '1 active release hold on Staging commit e1aaf37af'}</span></div>
          <table class="data-table">
            <thead><tr><th>Environment</th><th>Topology</th><th>Serving Commit</th><th>Gate Receipt</th><th>State</th><th>Action</th></tr></thead>
            <tbody>
              <tr><td><strong>Production</strong></td><td class="mono">runner-01 (HTTPS)</td><td class="mono"><strong>9b9c53b6</strong></td><td><span class="badge ok">PROMOTION_FULL_GATE</span></td><td><span class="badge ok">Serving</span></td><td><a href="#operations" class="pill-btn" style="height:24px;font-size:11px;text-decoration:none">Monitor →</a></td></tr>
              <tr><td><strong>Staging (Release candidate)</strong></td><td class="mono">k3s-stage / exec-eu-02</td><td class="mono"><strong>e1aaf37af</strong></td><td><span class="badge ${pState.prodHoldReleased ? 'ok' : 'danger'}">${pState.prodHoldReleased ? 'Override cleared' : 'Backend timeout (AGT-4966)'}</span></td><td><span class="badge ${pState.prodHoldReleased ? 'info' : 'warn'}">${pState.prodHoldReleased ? 'Ready to promote' : 'Held'}</span></td><td><button type="button" class="pill-btn" data-p-toggle="prodHoldReleased" style="height:24px;font-size:11px">${pState.prodHoldReleased ? 'Re-apply hold' : 'Inspect hold'}</button></td></tr>
              <tr><td><strong>Integration</strong></td><td class="mono">exec-eu-01</td><td class="mono">89405c5</td><td><span class="badge ok">Playwright Light+Dark ✓</span></td><td><span class="badge info">2 cards queued</span></td><td><a href="#tasks/AGT-4919" class="pill-btn" style="height:24px;font-size:11px;text-decoration:none">AGT-4919 →</a></td></tr>
              <tr><td><strong>Local Stable</strong></td><td class="mono">127.0.0.1:5031</td><td class="mono">9b9c53b6</td><td><span class="badge ok">Prebuilt artifact</span></td><td><span class="badge neutral">Read-only ref</span></td><td><span class="dim">—</span></td></tr>
            </tbody>
          </table>
        </section>
      ` : tab === 'pipeline' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Commit-to-Production Promotion Pipeline</h2><span class="panel-sub">Shows where active delivery candidates currently sit</span></div>
          <div class="panel-body" style="display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:10px">
            <div class="td-ev-card"><div class="ja-filter-lbl">1 · Worktree Build</div><div style="font-size:18px;font-weight:750;margin:4px 0">2 cards</div><div class="mono dim" style="font-size:11px">AGT-4778 · AGT-4141</div></div>
            <div class="td-ev-card"><div class="ja-filter-lbl">2 · Integration Gate</div><div style="font-size:18px;font-weight:750;margin:4px 0">2 cards</div><div class="mono dim" style="font-size:11px">AGT-4912 · AGT-4919</div></div>
            <div class="td-ev-card" style="border-color:var(--state-warn-border)"><div class="ja-filter-lbl">3 · Staging Hold</div><div style="font-size:18px;font-weight:750;color:var(--state-warn);margin:4px 0">1 held</div><div class="mono dim" style="font-size:11px">e1aaf37af (AGT-4966)</div></div>
            <div class="td-ev-card" style="border-color:var(--state-ok-border)"><div class="ja-filter-lbl">4 · Production</div><div style="font-size:18px;font-weight:750;color:var(--state-ok);margin:4px 0">9b9c53b6</div><div class="mono dim" style="font-size:11px">99.98% uptime · 0 alerts</div></div>
          </div>
        </section>
      ` : tab === 'history' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Recorded Production Revisions (Last 6 of 11)</h2></div>
          <table class="data-table">
            <thead><tr><th>Revision</th><th>Promoted</th><th>Included Cards</th><th>Gate Proof</th><th>Outcome</th></tr></thead>
            <tbody>
              <tr><td class="mono"><strong>9b9c53b6</strong></td><td class="mono dim">09 Dec 19:42Z</td><td class="mono">AGT-4847, AGT-4862, SPA-79</td><td><span class="badge ok">Full gate + R9 lint</span></td><td><span class="badge ok">Serving live</span></td></tr>
              <tr><td class="mono"><strong>4f10e92c</strong></td><td class="mono dim">08 Dec 14:10Z</td><td class="mono">AGT-4881, AGT-4894</td><td><span class="badge ok">Full gate</span></td><td><span class="badge neutral">Superseded</span></td></tr>
              <tr><td class="mono"><strong>2a77c41d</strong></td><td class="mono dim">06 Dec 21:05Z</td><td class="mono">AGT-4771, SPB-114</td><td><span class="badge ok">Full gate</span></td><td><span class="badge neutral">Superseded</span></td></tr>
              <tr><td class="mono"><strong>8d31b02a</strong></td><td class="mono dim">04 Dec 16:30Z</td><td class="mono">AGT-4720, AGT-3381</td><td><span class="badge ok">Full gate</span></td><td><span class="badge neutral">Superseded</span></td></tr>
            </tbody>
          </table>
        </section>
      ` : tab === 'rollouts' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Delivery Rollout Waves &amp; Quality Metrics</h2></div>
          <table class="data-table">
            <thead><tr><th>Wave</th><th>Window</th><th>Cards Shipped</th><th>False-Pass Regressions</th><th>Median Lead Time</th></tr></thead>
            <tbody>
              <tr><td><strong>Wave #14 (Current)</strong></td><td class="mono dim">08–11 Dec</td><td class="mono">42</td><td><span class="badge ok">2 (-80% post CH-AGT-28)</span></td><td class="mono">36.1 h</td></tr>
              <tr><td><strong>Wave #13</strong></td><td class="mono dim">04–07 Dec</td><td class="mono">58</td><td><span class="badge warn">10 (triggered CH-AGT-28)</span></td><td class="mono">45.3 h</td></tr>
              <tr><td><strong>Wave #12</strong></td><td class="mono dim">01–03 Dec</td><td class="mono">49</td><td><span class="badge neutral">7</span></td><td class="mono">47.8 h</td></tr>
            </tbody>
          </table>
        </section>
      ` : `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Delivery &amp; Release Runbooks (Linked to Wiki)</h2></div>
          <div class="panel-body" style="display:grid;grid-template-columns:1fr 1fr;gap:10px">
            <a href="#wiki" class="doc-rel-item"><div><div class="mono" style="font-size:11px;color:var(--accent-strong);font-weight:700">docs/operations/incident-runbook.md</div><div style="font-weight:650;color:var(--fg-strong);margin:2px 0">Production Gate &amp; Runner Timeout Runbook</div><div class="dim" style="font-size:12px">Recovery steps for backend timeouts (AGT-4966) and SELinux mount errors.</div></div></a>
            <a href="#wiki" class="doc-rel-item"><div><div class="mono" style="font-size:11px;color:var(--accent-strong);font-weight:700">docs/operations/release-gate-checklist.md</div><div style="font-weight:650;color:var(--fg-strong);margin:2px 0">Release Gate Promotion &amp; Visual Proof Checklist</div><div class="dim" style="font-size:12px">Mandatory Quinn @ v6 checklist before promoting to production.</div></div></a>
          </div>
        </section>
      `}
    `;
  }

  /* ==================== 4. COMPLETE OPERATIONS (#operations — 7 DISTINCT TABS) ==================== */
  function renderOperationsComplete() {
    const tab = pState.opsTab;
    const tabs = [['overview', 'Overview'], ['topology', 'Topology'], ['infrastructure', 'Infrastructure'], ['monitoring', 'Monitoring'], ['security', 'Security'], ['incidents', 'Incidents'], ['recovery', 'Recovery']];
    return `
      <div class="subnav" role="tablist">
        ${tabs.map(([id, lbl]) => `<button type="button" class="subnav-tab ${tab === id ? 'active' : ''}" data-p-set="opsTab:${id}">${lbl}</button>`).join('')}
      </div>
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Operations · ${esc(tabs.find(t => t[0] === tab)?.[1])}</h1>
          <span class="page-meta">Agent Studio · Production (runner-01) · Live fleet &amp; runtime telemetry</span>
        </div>
        <div class="page-head-right">
          <span class="badge warn">1 active hold</span>
          <span class="badge ${pState.backupScheduled ? 'ok' : 'warn'}">${pState.backupScheduled ? 'Backups scheduled ✓' : 'Backup unscheduled'}</span>
        </div>
      </div>

      ${tab === 'overview' ? `
        <section class="panel">
          <div class="ops-grid">
            <div class="ops-tile"><div class="ops-tile-head"><span>Server load</span><span class="mono faint">Live</span></div><div class="ops-metric">0.84 <span style="font-size:13px;font-weight:500" class="dim">cores</span></div><div class="dim" style="font-size:12px">API container CPU (down from 3.6 peak)</div><div class="bar-track"><div class="bar-fill" style="width:28%"></div></div><div class="ops-kv"><span>Memory</span><strong>15.5 / 32 GiB</strong></div></div>
            <div class="ops-tile"><div class="ops-tile-head"><span>Web &amp; API traffic</span><span class="mono faint">1h</span></div><div class="ops-metric">1,280 <span style="font-size:13px;font-weight:500" class="dim">req/h</span></div><div class="dim" style="font-size:12px">Card switch p50: 84 ms (G6 target &lt; 120 ms)</div><div class="ops-kv"><span>Error rate</span><strong>0.2%</strong></div><div class="ops-kv"><span>Active sessions</span><strong>4 principals</strong></div></div>
            <div class="ops-tile"><div class="ops-tile-head"><span>Backup &amp; restore</span><span class="mono faint">RPO 30m</span></div><div class="ops-metric" style="color:${pState.backupScheduled ? 'var(--state-ok)' : 'var(--state-warn)'}">${pState.backupScheduled ? 'Daily 02:00Z' : 'Unscheduled'}</div><div class="dim" style="font-size:12px">Restore drill: ${esc(pState.lastDrillResult)}</div><div class="ops-kv"><span>Action</span><button type="button" class="pill-btn" data-p-set="opsTab:recovery" style="height:22px;font-size:10.5px">Configure →</button></div></div>
            <div class="ops-tile"><div class="ops-tile-head"><span>Coding capacity</span><span class="mono faint">Live</span></div><div class="ops-metric">4 / 6 <span style="font-size:13px;font-weight:500" class="dim">slots</span></div><div class="dim" style="font-size:12px">2 active runs · Codex 73% / Claude 23%</div><div class="ops-kv"><span>Quota deferrals</span><strong>12/d (-68%)</strong></div></div>
          </div>
        </section>
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Active operational interventions</h2><span class="panel-sub">Click to open task detail</span></div>
          <div class="panel-body">
            <div class="task-card" onclick="location.hash='#tasks/AGT-4966'">
              <div class="task-card-top"><span class="badge danger">Production release hold</span><span class="mono dim">e1aaf37af</span><span class="proj-tag" style="margin-left:auto">AGT-4966</span></div>
              <h3 class="task-title">Hold and reassess production release pending backend verification run</h3>
              <div class="dim" style="font-size:12px">Production continues on the preceding verified deploy without interruption.</div>
            </div>
          </div>
        </section>
      ` : tab === 'topology' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Control Plane &amp; Runner Fleet Topology</h2><span class="panel-sub">Outbound claim/lease channels · Zero inbound runner ports</span></div>
          <div class="panel-body">
            <svg viewBox="0 0 860 220" style="width:100%;height:auto;display:block" role="img" aria-label="Operations topology diagram">
              <line x1="150" y1="110" x2="230" y2="110" stroke="var(--border-strong)" stroke-width="2"/>
              <line x1="410" y1="110" x2="490" y2="110" stroke="var(--border-strong)" stroke-width="2"/>
              <line x1="650" y1="110" x2="700" y2="52" stroke="var(--accent)" stroke-width="1.8" stroke-dasharray="4 3"/>
              <line x1="650" y1="110" x2="700" y2="110" stroke="var(--accent)" stroke-width="1.8" stroke-dasharray="4 3"/>
              <line x1="650" y1="110" x2="700" y2="168" stroke="var(--accent)" stroke-width="1.8" stroke-dasharray="4 3"/>

              <rect x="16" y="76" width="134" height="68" rx="8" fill="var(--bg-subtle)" stroke="var(--border-strong)" stroke-width="1.4"/>
              <text x="83" y="102" text-anchor="middle" style="font-size:12px;font-weight:700;fill:var(--fg-strong)">HTTPS Ingress</text>
              <text x="83" y="122" text-anchor="middle" style="font-size:10px;fill:var(--fg-dim);font-family:var(--font-mono)">studio.example.com</text>

              <rect x="230" y="68" width="180" height="84" rx="8" fill="var(--accent-soft)" stroke="var(--accent)" stroke-width="1.8"/>
              <text x="320" y="96" text-anchor="middle" style="font-size:12.5px;font-weight:700;fill:var(--fg-strong)">Task Server + API</text>
              <text x="320" y="115" text-anchor="middle" style="font-size:10.5px;fill:var(--accent-strong);font-family:var(--font-mono)">Control Plane · 9b9c53b6</text>
              <text x="320" y="134" text-anchor="middle" style="font-size:10px;fill:var(--fg-dim)">Postgres 16 · Version Ledger</text>

              <rect x="490" y="76" width="160" height="68" rx="8" fill="var(--bg-subtle)" stroke="var(--border-strong)" stroke-width="1.4"/>
              <text x="570" y="102" text-anchor="middle" style="font-size:12px;font-weight:700;fill:var(--fg-strong)">Orchestrator</text>
              <text x="570" y="122" text-anchor="middle" style="font-size:10px;fill:var(--fg-dim);font-family:var(--font-mono)">Pure Transition Rules</text>

              <rect x="700" y="24" width="144" height="52" rx="7" fill="var(--bg-surface)" stroke="var(--state-ok)" stroke-width="1.5"/>
              <text x="772" y="46" text-anchor="middle" style="font-size:11.5px;font-weight:700;fill:var(--fg-strong)">runner-01 / 02</text>
              <text x="772" y="62" text-anchor="middle" style="font-size:10px;fill:var(--fg-dim);font-family:var(--font-mono)">4/6 slots · 2 live</text>

              <rect x="700" y="84" width="144" height="52" rx="7" fill="var(--bg-surface)" stroke="var(--state-warn)" stroke-width="1.5"/>
              <text x="772" y="106" text-anchor="middle" style="font-size:11.5px;font-weight:700;fill:var(--fg-strong)">exec-eu-01 / 02</text>
              <text x="772" y="122" text-anchor="middle" style="font-size:10px;fill:var(--fg-dim);font-family:var(--font-mono)">Remote Verify Gates</text>

              <rect x="700" y="144" width="144" height="52" rx="7" fill="var(--bg-surface)" stroke="var(--state-info)" stroke-width="1.5"/>
              <text x="772" y="166" text-anchor="middle" style="font-size:11.5px;font-weight:700;fill:var(--fg-strong)">review-executor-01</text>
              <text x="772" y="182" text-anchor="middle" style="font-size:10px;fill:var(--fg-dim);font-family:var(--font-mono)">Playwright + Rubric</text>
            </svg>
          </div>
        </section>
      ` : tab === 'infrastructure' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Host Infrastructure &amp; Container Runtime</h2></div>
          <table class="data-table">
            <thead><tr><th>Node</th><th>OS / Runtime</th><th>CPU</th><th>Memory</th><th>Disk</th><th>Uptime</th></tr></thead>
            <tbody>
              <tr><td class="mono"><strong>runner-01</strong></td><td>Ubuntu 24.04 · Podman rootless</td><td class="mono">38% (8c)</td><td class="mono">14.2 / 32 GiB</td><td class="mono">118 / 500 GB</td><td class="mono">24d 11h</td></tr>
              <tr><td class="mono"><strong>runner-02</strong></td><td>Ubuntu 24.04 · Podman rootless</td><td class="mono">54% (8c)</td><td class="mono">18.6 / 32 GiB</td><td class="mono">142 / 500 GB</td><td class="mono">24d 11h</td></tr>
              <tr><td class="mono"><strong>exec-eu-01</strong></td><td>Debian 12 · Isolated Gate</td><td class="mono">42% (4c)</td><td class="mono">9.1 / 16 GiB</td><td class="mono">64 / 250 GB</td><td class="mono">19d 04h</td></tr>
              <tr><td class="mono"><strong>review-executor-01</strong></td><td>Debian 12 · Chromium/Playwright</td><td class="mono">6% (4c)</td><td class="mono">3.4 / 16 GiB</td><td class="mono">41 / 250 GB</td><td class="mono">19d 04h</td></tr>
            </tbody>
          </table>
        </section>
      ` : tab === 'monitoring' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">SLOs, Alert Rules &amp; Runtime Metrics</h2></div>
          <table class="data-table">
            <thead><tr><th>SLO / Alert</th><th>Current</th><th>Target</th><th>State</th></tr></thead>
            <tbody>
              <tr><td><strong>Board card-switch latency (p50)</strong></td><td class="mono">84 ms</td><td class="mono">&lt; 120 ms (G6)</td><td><span class="badge ok">Green</span></td></tr>
              <tr><td><strong>API 5xx error budget (24h)</strong></td><td class="mono">0.08%</td><td class="mono">&lt; 0.50%</td><td><span class="badge ok">Green</span></td></tr>
              <tr><td><strong>Remote verification wall-clock cap</strong></td><td class="mono">900s hit (AGT-4966)</td><td class="mono">&lt; 600s</td><td><span class="badge danger">Alerting</span></td></tr>
              <tr><td><strong>Codex weekly quota ceiling</strong></td><td class="mono">73%</td><td class="mono">Fallback @ 85% (G4)</td><td><span class="badge warn">Watching</span></td></tr>
            </tbody>
          </table>
        </section>
      ` : tab === 'security' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Production Security Posture</h2></div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:8px">
            <div class="doc-reader-row"><span><strong>TLS Certificate (studio.example.com)</strong> — Auto-renewed Let's Encrypt</span><span class="badge ok">Valid · 74d left</span></div>
            <div class="doc-reader-row"><span><strong>Container SELinux enforcement</strong> — Blocked unauthorized mount on AGT-4408</span><span class="badge ok">Enforcing</span></div>
            <div class="doc-reader-row"><span><strong>T2 Hardware Key Audit</strong> — 2 Owner step-up events in last 7d</span><span class="badge ok">Verified</span></div>
          </div>
        </section>
      ` : tab === 'incidents' ? `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Incident Log &amp; Postmortems</h2></div>
          <table class="data-table">
            <thead><tr><th>ID</th><th>Started</th><th>Summary</th><th>Impact</th><th>State</th></tr></thead>
            <tbody>
              <tr class="row-clickable" onclick="location.hash='#tasks/AGT-4966'"><td class="mono"><strong>INC-42</strong></td><td class="mono dim">11 Dec 03:05Z</td><td>Backend verification suite hit 900s timeout on e1aaf37af</td><td>Release hold (Prod unaffected)</td><td><span class="badge danger">Active</span></td></tr>
              <tr><td class="mono"><strong>INC-41</strong></td><td class="mono dim">09 Dec 02:14Z</td><td>Overnight Codex quota saturation stalled 38 dispatches</td><td>Triggered CH-AGT-27 (G4@v2 85% fallback)</td><td><span class="badge ok">Resolved</span></td></tr>
              <tr><td class="mono"><strong>INC-40</strong></td><td class="mono dim">08 Dec 17:40Z</td><td>AGT-4776 passed unit tests with broken mobile nav spacing</td><td>Triggered CH-AGT-28 (Quinn (Quality lead)@v3)</td><td><span class="badge ok">Resolved</span></td></tr>
            </tbody>
          </table>
        </section>
      ` : `
        <section class="panel">
          <div class="panel-head">
            <div><h2 class="panel-title">Backup Schedule &amp; Disaster Recovery Drills</h2><span class="panel-sub">RPO target: 30 min · Last verified restore: ${esc(pState.lastDrillResult)}</span></div>
            <div style="display:flex;gap:6px">
              <button type="button" class="pill-btn ${pState.backupScheduled ? '' : 'primary'}" data-p-toggle="backupScheduled">${pState.backupScheduled ? 'Daily Backup Active ✓' : 'Enable Automated Daily Backup'}</button>
              <button type="button" class="pill-btn" data-p-drill="1">Run Restore Drill Now</button>
            </div>
          </div>
          <div class="panel-body">
            <dl class="meta-grid">
              <dt>Backup Policy</dt><dd>${pState.backupScheduled ? '<span class="badge ok">Automated daily 02:00 UTC + WAL archiving (30m RPO)</span>' : '<span class="badge warn">Manual only — click Enable Automated Daily Backup</span>'}</dd>
              <dt>Last Restore Drill</dt><dd class="mono">${esc(pState.lastDrillResult)}</dd>
              <dt>Retention</dt><dd class="mono">30 daily · 12 monthly encrypted snapshots</dd>
            </dl>
          </div>
        </section>
      `}
    `;
  }

  /* ==================== 5. COMPLETE PROJECTS (#projects) ==================== */
  function renderProjectsComplete(D) {
    const q = pState.projQuery.trim().toLowerCase();
    const list = D.projects.filter(p => !q || `${p.code} ${p.name} ${p.opsStatus}`.toLowerCase().includes(q));
    const totalOpen = D.projects.reduce((a, p) => a + p.open, 0);
    const totalComp = D.projects.reduce((a, p) => a + p.completed5d, 0);
    return `
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Projects</h1>
          <span class="page-meta">13 technical projects in Studio Engineering · ${totalOpen} open cards · ${totalComp} completed (5d)</span>
        </div>
        <div class="page-head-right">
          <input class="input-compact" id="pProjSearch" type="search" value="${esc(pState.projQuery)}" placeholder="Filter projects…" style="width:190px">
          <button class="pill-btn primary" type="button" onclick="location.hash='#tasks'">Open Taskboard (${totalOpen})</button>
        </div>
      </div>
      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">Project portfolio directory (${list.length} of ${D.projects.length})</h2><span class="panel-sub">Click any project row to inspect lead, goals &amp; active work</span></div>
        <div style="overflow-x:auto">
          <table class="data-table">
            <thead><tr><th>Project</th><th class="r">Completed (5d)</th><th class="r">Open</th><th class="r">Decisions</th><th class="r">Tokens</th><th>Operations</th><th>Human attention</th></tr></thead>
            <tbody>
              ${list.map(p => `
                <tr class="row-clickable" data-p-inspect-proj="${esc(p.id)}">
                  <td><span class="proj-tag"><span class="dot" style="background:${p.color}"></span>${esc(p.code)}</span> <strong style="margin-left:6px;color:var(--fg-strong)">${esc(p.name)}</strong></td>
                  <td class="r num"><strong>${p.completed5d}</strong></td>
                  <td class="r num">${p.open}</td>
                  <td class="r num">${p.decisions.toLocaleString('en-US')}</td>
                  <td class="r num"><strong>${esc(p.tokens)}</strong> <span class="dim">(${p.calls})</span></td>
                  <td>${p.opsInterventions > 0 ? `<span style="color:var(--state-warn);font-weight:600">${esc(p.opsStatus)}</span>` : `<span class="dim">${esc(p.opsStatus)}</span>`}</td>
                  <td>
                    ${p.escalated > 0 ? `<span class="badge danger">${p.escalated} escalated</span>` : ''}
                    ${p.humanReview > 0 ? `<span class="badge info">${p.humanReview} review</span>` : ''}
                    ${p.id === 'AGT' ? `<span class="ver-chip stale" style="margin-left:4px">2 drift</span>` : ''}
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

  /* ==================== 6. COMPLETE INSTRUCTIONS (#instructions — CLICKABLE PROMPT VIEWER) ==================== */
  const INSTRUCTIONS_INC2 = [
    { id: 'prompt-brief-check', ver: 'v7', kind: 'Prompt', state: 'Reviewed', owner: 'Mara (Architecture lead)', renders7d: 412, chg: 'CH-AGT-25', title: 'Brief check & dependency gate before Ready pickup', note: 'Updated v6→v7 (CH-AGT-25): -79% reverted picks.', body: '1. Verify every predecessor card in dependsOn is merged or archived before moving to Ready.\n2. Require explicit immutable version pins (e.g. AGT-W3473@v4, G4@v2) in prompt.md.\n3. Reject ambiguous briefs back to Backlog with actionable questions.' },
    { id: 'prompt-review', ver: 'v5', kind: 'Prompt', state: 'Drift (2)', owner: 'Quinn (Quality lead)', renders7d: 298, chg: 'CH-AGT-28', title: 'Semantic & visual product review rubric', note: '2 projects still bound to v4; tuning proposed under CH-AGT-28.', body: '1. Require signed unit + integration test receipt.\n2. For UI changes, inspect Light & Dark Playwright captures against R1–R9.\n3. Escalate to Human Review whenever visual layout delta > 15%.' },
    { id: 'prompt-coding-angular', ver: 'v4', kind: 'Prompt', state: 'Reviewed', owner: 'Avery (Design lead)', renders7d: 184, title: 'Angular UI coding guidance & style-guide hard rules R1–R9', note: 'Enforces no left accent bars & full-bleed views.', body: 'Follow standalone Angular signals, zero colored left accent stripes (R1), exact R3 sums, and semantic CSS tokens for Light & Dark parity (R5).' },
    { id: 'charter-quality-lead', ver: 'v3', kind: 'Role charter', state: 'Reviewed', owner: 'Owner', renders7d: 96, chg: 'CH-AGT-28', title: 'Quality lead role charter & release-hold authority', note: 'Tightened on 10 Dec after AGT-4776.', body: 'Authority: May hold any release commit on failed visual or runtime proof. Escalates red-test waivers exclusively to Human Owner.' },
    { id: 'charter-org-steward', ver: 'v1', kind: 'Role charter', state: 'Proposed', owner: 'Morgan (Lead)', renders7d: 28, chg: 'CH-AGT-24', title: 'Ellis (Organisation) monitoring charter', note: 'Watches team, goal, prompt & doc changes for before/after impact.', body: 'Advisory non-blocking steward: monitors every version bump across Team members, Goals, Prompts/Skills, and Documents. Measures 7-day before/after KPI shifts.' },
    { id: 'skill-operator', ver: 'v2', kind: 'Skill', state: 'Reviewed', owner: 'Morgan (Lead)', renders7d: 147, title: 'operator (studio-op runbooks & board triage)', note: 'Linked into ~/.claude/skills/operator and ~/.codex/skills/operator.', body: 'Use studio-op CLI exclusively for board, decision, and log queries. Never bypass credential fencing or probe /api/auth/*.' },
    { id: 'skill-task-api', ver: 'v3', kind: 'Skill', state: 'Reviewed', owner: 'Mara (Architecture lead)', renders7d: 205, title: 'task-api (task creation, reissue, archive & triage)', note: 'Enforces API-only workspace mutations.', body: 'All card creations, lane transitions, and archival operations go through Task Server API with full version-pin metadata.' },
    { id: 'doc-agents-root', ver: 'v5', kind: 'Agent doc', state: 'Reviewed', owner: 'Owner', renders7d: 530, title: 'AGENTS.md root navigation & non-negotiable guardrails', note: 'Loaded by Claude Code, Codex, Copilot & Gemini.', body: 'Never build locally from source on operator machine. Always inspect git status and preserve immutable stable branches.' },
  ];

  function renderInstructionsComplete() {
    const items = INSTRUCTIONS_INC2.filter(i => {
      if (pState.instrKind !== 'all' && i.kind !== pState.instrKind) return false;
      if (pState.instrQuery.trim() && !(`${i.id} ${i.title} ${i.owner} ${i.note}`.toLowerCase().includes(pState.instrQuery.toLowerCase()))) return false;
      return true;
    });
    return `
      <div class="subnav" role="tablist">
        <button type="button" class="subnav-tab ${pState.instrKind === 'all' ? 'active' : ''}" data-p-set="instrKind:all">All <span class="tab-count">103</span></button>
        <button type="button" class="subnav-tab ${pState.instrKind === 'Prompt' ? 'active' : ''}" data-p-set="instrKind:Prompt">Prompts <span class="tab-count">69</span></button>
        <button type="button" class="subnav-tab ${pState.instrKind === 'Role charter' ? 'active' : ''}" data-p-set="instrKind:Role charter">Role charters <span class="tab-count">19</span></button>
        <button type="button" class="subnav-tab ${pState.instrKind === 'Skill' ? 'active' : ''}" data-p-set="instrKind:Skill">Skills <span class="tab-count">10</span></button>
        <button type="button" class="subnav-tab ${pState.instrKind === 'Agent doc' ? 'active' : ''}" data-p-set="instrKind:Agent doc">Agent docs <span class="tab-count">5</span></button>
      </div>
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Instructions</h1>
          <span class="page-meta">103 versioned records · Click any row to inspect prompt text &amp; version impact</span>
        </div>
        <div class="page-head-right">
          <input class="input-compact" id="pInstrSearch" type="search" value="${esc(pState.instrQuery)}" placeholder="Filter instructions…">
        </div>
      </div>
      <section class="panel">
        <table class="data-table">
          <thead><tr><th>Identifier</th><th>Version</th><th>Kind</th><th>Owner</th><th class="r">7d renders</th><th>State</th><th>Notes</th></tr></thead>
          <tbody>
            ${items.map(i => `
              <tr class="row-clickable" data-p-inspect-instr="${esc(i.id)}">
                <td class="mono"><strong style="color:var(--accent-strong)">${esc(i.id)}</strong></td>
                <td><span class="ver-chip ${i.state.includes('Drift') ? 'stale' : 'current'}">${esc(i.ver)}</span></td>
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

  /* ==================== 7. COMPLETE USERS & TOKENS (#users — 3 TABS) ==================== */
  function renderUsersComplete() {
    const tab = pState.usersTab;
    const tokens = [
      { id: 'tok-1', prefix: 'sat…426e', owner: 'Robert Mischke', scope: 'Owner (T2 Hardware Key)', expires: '2027-03-01', lastUsed: '18m ago' },
      { id: 'tok-2', prefix: 'sat…91c0', owner: 'operator-agent (studio-op)', scope: '18 projects (fenced OA-D4)', expires: '2027-01-10', lastUsed: '42m ago' },
      { id: 'tok-3', prefix: 'run…7a12', owner: 'runner-01 / runner-02', scope: 'Claim/Lease/Results only', expires: 'Rotating (7d)', lastUsed: '2m ago' },
      ...pState.extraTokens,
    ];
    return `
      <div class="subnav" role="tablist">
        <button type="button" class="subnav-tab ${tab === 'principals' ? 'active' : ''}" data-p-set="usersTab:principals">Principals &amp; Roles <span class="tab-count">4</span></button>
        <button type="button" class="subnav-tab ${tab === 'tokens' ? 'active' : ''}" data-p-set="usersTab:tokens">API Tokens &amp; Sessions <span class="tab-count">${tokens.length}</span></button>
        <button type="button" class="subnav-tab ${tab === 'audit' ? 'active' : ''}" data-p-set="usersTab:audit">Security Audit Log</button>
      </div>
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left"><h1 class="page-title">Users &amp; access</h1><span class="page-meta">Human principals, fenced operator agents &amp; execution credentials (OA-D4 / SM-1)</span></div>
        <div class="page-head-right"><button type="button" class="pill-btn primary" data-p-issue-tok="1">+ Issue scoped token</button></div>
      </div>

      ${tab === 'principals' ? `
        <section class="panel">
          <table class="data-table">
            <thead><tr><th>Principal</th><th>Role</th><th>Scope</th><th>Auth method</th><th>Tokens</th><th>Last active</th></tr></thead>
            <tbody>
              <tr><td style="font-weight:650;color:var(--fg-strong)">Robert Mischke</td><td><span class="badge info">Owner</span></td><td class="dim">Installation (18 projects)</td><td class="mono dim">Hardware key + T2</td><td class="mono">2 active</td><td class="mono dim">18m ago</td></tr>
              <tr><td style="font-weight:650;color:var(--fg-strong)">operator-agent (studio-op)</td><td><span class="badge neutral">Operator agent</span></td><td class="dim">18 projects (fenced)</td><td class="mono dim">API token (OA-D4)</td><td class="mono">1 active</td><td class="mono dim">42m ago</td></tr>
              <tr><td style="font-weight:650;color:var(--fg-strong)">runner-01 / runner-02</td><td><span class="badge neutral">Runner host</span></td><td class="dim">Claim/Lease/Results</td><td class="mono dim">Volume credential</td><td class="mono">Rotating 7d</td><td class="mono dim">2m ago</td></tr>
              <tr><td style="font-weight:650;color:var(--fg-strong)">review-executor-01</td><td><span class="badge neutral">Remote reviewer</span></td><td class="dim">Read-only immutable refs</td><td class="mono dim">Fenced principal</td><td class="mono">Rotating 7d</td><td class="mono dim">25m ago</td></tr>
            </tbody>
          </table>
        </section>
      ` : tab === 'tokens' ? `
        <section class="panel">
          <table class="data-table">
            <thead><tr><th>Token</th><th>Principal</th><th>Scope</th><th>Expires</th><th>Last Used</th><th>Action</th></tr></thead>
            <tbody>
              ${tokens.map(tk => {
                const rev = !!pState.revokedTokens[tk.id];
                return `
                  <tr>
                    <td class="mono"><strong>${esc(tk.prefix)}</strong></td>
                    <td>${esc(tk.owner)}</td>
                    <td class="dim">${esc(tk.scope)}</td>
                    <td class="mono dim">${esc(tk.expires)}</td>
                    <td class="mono dim">${esc(tk.lastUsed)}</td>
                    <td>${rev ? '<span class="badge danger">Revoked</span>' : `<button type="button" class="pill-btn" data-p-revoke="${esc(tk.id)}" style="height:24px;font-size:11px">Revoke</button>`}</td>
                  </tr>`;
              }).join('')}
            </tbody>
          </table>
        </section>
      ` : `
        <section class="panel">
          <table class="data-table">
            <thead><tr><th>Timestamp</th><th>Principal</th><th>Event</th><th>Verification</th></tr></thead>
            <tbody>
              <tr><td class="mono dim">11 Dec 09:12Z</td><td>Robert Mischke</td><td>Approved DEC-AGT-098 (Quinn (Quality lead) v2 → v3)</td><td><span class="badge ok">T2 Hardware Key</span></td></tr>
              <tr><td class="mono dim">10 Dec 14:20Z</td><td>Noa (Cost)</td><td>Updated G4 fallback threshold (90% → 85%)</td><td><span class="badge info">Within Charter</span></td></tr>
              <tr><td class="mono dim">09 Dec 19:40Z</td><td>operator-agent</td><td>Queried board working-set via studio-op</td><td><span class="badge ok">OA-D4 Fenced</span></td></tr>
            </tbody>
          </table>
        </section>
      `}
    `;
  }

  /* ==================== 8. COMPLETE INSTALLATION (#installation) ==================== */
  function renderInstallationComplete() {
    return `
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Installation</h1>
          <span class="page-meta">Live Studio Control Plane on runner-01 (https://studio.example.com) · Shared infrastructure &amp; health</span>
        </div>
        <div class="page-head-right">
          <button type="button" class="pill-btn ${pState.t2KillSwitch ? 'primary' : ''}" data-p-toggle="t2KillSwitch">${pState.t2KillSwitch ? 'PAUSED (T2 Kill Switch) — Resume' : 'Owner T2 Kill Switch: Armed'}</button>
        </div>
      </div>
      <section class="kpi-strip">
        <div class="kpi-card"><span class="kpi-label">Control plane</span><div class="kpi-value" style="color:${pState.t2KillSwitch ? 'var(--state-danger)' : 'var(--state-ok)'}">${pState.t2KillSwitch ? 'Paused' : 'Healthy'}</div><div class="kpi-sub">Task Server + Orchestrator v2.4.1</div></div>
        <div class="kpi-card"><span class="kpi-label">Registered projects</span><div class="kpi-value">18</div><div class="kpi-sub">13 in Studio Engineering · 5 further</div></div>
        <div class="kpi-card"><span class="kpi-label">Database &amp; Ledger</span><div class="kpi-value">4.8 GB</div><div class="kpi-sub">Postgres 16 · 20,454 priced calls</div></div>
        <div class="kpi-card"><span class="kpi-label">Operator CLI</span><div class="kpi-value mono" style="font-size:18px">studio-op</div><div class="kpi-sub">v1.8.0 · OA-D4 fenced</div></div>
      </section>
      <div class="two-col">
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head"><h2 class="panel-title">Core Service Health (6/6 Online)</h2></div>
          <table class="data-table">
            <thead><tr><th>Service</th><th>Version</th><th>Latency</th><th>Status</th></tr></thead>
            <tbody>
              <tr><td><strong>Task Server API</strong></td><td class="mono">9b9c53b6</td><td class="mono">14 ms</td><td><span class="badge ok">Healthy</span></td></tr>
              <tr><td><strong>Orchestrator Engine</strong></td><td class="mono">9b9c53b6</td><td class="mono">6 ms</td><td><span class="badge ok">Evaluating</span></td></tr>
              <tr><td><strong>Ellis (Organisation)</strong></td><td class="mono">v1.0</td><td class="mono">12m sweep</td><td><span class="badge ok">Monitoring</span></td></tr>
              <tr><td><strong>runner-01 / runner-02</strong></td><td class="mono">agent-2.4</td><td class="mono">22 ms</td><td><span class="badge ok">4/6 slots</span></td></tr>
              <tr><td><strong>review-executor-01</strong></td><td class="mono">pw-1.52</td><td class="mono">19 ms</td><td><span class="badge ok">Ready</span></td></tr>
            </tbody>
          </table>
        </section>
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head"><h2 class="panel-title">Operator CLI &amp; Governance Boundaries</h2></div>
          <div class="panel-body">
            <dl class="meta-grid">
              <dt>Origin</dt><dd class="mono">https://studio.example.com</dd>
              <dt>Refused routes</dt><dd class="mono">/api/auth/* · /api/v1/* · /hubs/*</dd>
              <dt>Owner-only actions</dt><dd>CLI logins, secrets, T2 step-up, kill switch, decision acceptance</dd>
              <dt>Artifact versioning</dt><dd>Immutable vN pins across Team, Goals, Prompts &amp; Documents</dd>
            </dl>
          </div>
        </section>
      </div>
    `;
  }

  /* ==================== 9. COMPLETE STYLE SYSTEM (#style-system) ==================== */
  function renderStyleSystemComplete(state) {
    const rules = [
      ['R1', 'Zero colored left accent stripes', 'Cards, banners and panels use subtle full borders or top pills; only active sidebar nav uses a left marker.', 'Passed'],
      ['R2', 'Full-bleed operational views', 'Boards, Canvas, Analytics and Wiki expand to full viewport width without artificial narrow caps.', 'Passed'],
      ['R3', 'Exact sum reconciliation', 'Every parent total equals the exact sum of its children (160 tasks, 151 docs, 684 journeys, 103 instructions).', 'Passed'],
      ['R4', 'Acute signals vs calm history', 'Strong color reserved for active blockers/holds; settled records and archive stay neutral and calm.', 'Passed'],
      ['R5', 'Dual Light & Dark parity', 'Every chart, token, chip and card adapts automatically via CSS variables + prefers-reduced-motion.', 'Passed'],
      ['R7', 'Flat operational grammar', 'No repeated implied timestamps or "Not recorded" filler rows; symbol chips replace verbose text.', 'Passed'],
      ['R8', 'Scrollable panels & keyboard safety', 'Drawers and panes trap vertical scroll cleanly without clipping or page-jump side effects.', 'Passed'],
      ['R9', 'Single lane presentation source', 'One canonical lane name and semantic tone shared across Taskboard, Detail, Overview and Journeys.', 'Passed'],
    ];
    return `
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Style system</h1>
          <span class="page-meta">Living Studio design tokens, semantic grammar &amp; Hard Rules R1–R9 (Current theme: ${esc(state.theme)})</span>
        </div>
        <div class="page-head-right">
          <button type="button" class="pill-btn primary" onclick="document.getElementById('themeToggleBtn').click()">Preview ${state.theme === 'light' ? 'Dark' : 'Light'} Mode</button>
        </div>
      </div>

      <div class="two-col" style="margin-bottom:14px">
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head"><h2 class="panel-title">Live Surface &amp; Semantic Tokens</h2><span class="panel-sub">Automatically switch with theme</span></div>
          <div class="panel-body" style="display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:8px">
            ${[['--bg-canvas', 'Canvas'], ['--bg-surface', 'Surface'], ['--bg-subtle', 'Subtle'], ['--accent', 'Accent'], ['--state-ok', 'OK / Ready'], ['--state-warn', 'Warn / Drift'], ['--state-danger', 'Danger / Hold'], ['--state-info', 'Info / Review'], ['--fg-strong', 'Text Strong']].map(([tok, lbl]) => `
              <div style="display:flex;align-items:center;gap:8px;padding:7px;border-radius:6px;border:1px solid var(--border);background:var(--bg-subtle)">
                <span style="width:22px;height:22px;border-radius:5px;background:var(${tok});border:1px solid var(--border-strong);flex-shrink:0"></span>
                <div style="min-width:0"><div style="font-size:11.5px;font-weight:650;color:var(--fg-strong)">${lbl}</div><div class="mono dim" style="font-size:10px">${tok}</div></div>
              </div>
            `).join('')}
          </div>
        </section>

        <section class="panel" style="margin-bottom:0">
          <div class="panel-head"><h2 class="panel-title">Semantic Badges, Document Types &amp; Version Pins</h2></div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:10px">
            <div style="display:flex;gap:6px;flex-wrap:wrap">
              <span class="badge ok"><span class="dot ok"></span>Ready / Verified</span>
              <span class="badge warn"><span class="dot warn"></span>Active / Attention</span>
              <span class="badge info"><span class="dot info"></span>Human Review</span>
              <span class="badge danger"><span class="dot danger"></span>Escalated / Hold</span>
              <span class="badge neutral"><span class="dot neutral"></span>Settled / Archive</span>
            </div>
            <div style="display:flex;gap:6px;flex-wrap:wrap">
              <span class="doc-kind-chip plan">Plan</span>
              <span class="doc-kind-chip decision">Decision</span>
              <span class="doc-kind-chip research">Research</span>
              <span class="doc-kind-chip guide">Guide</span>
              <span class="doc-kind-chip story">Story</span>
              <span class="ver-chip current">v4 · synced</span>
              <span class="ver-chip stale">v3 · 2 drift</span>
              <span class="live-pill"><span class="live-beacon"></span>LIVE running</span>
            </div>
          </div>
        </section>
      </div>

      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">Hard Rules Compliance Audit (R1–R9)</h2><span class="badge ok">8/8 Verified</span></div>
        <table class="data-table">
          <thead><tr><th>Rule</th><th>Standard</th><th>Implementation</th><th>Audit</th></tr></thead>
          <tbody>
            ${rules.map(([id, name, desc, st]) => `<tr><td class="mono"><strong>${id}</strong></td><td style="font-weight:600;color:var(--fg-strong)">${esc(name)}</td><td class="dim">${esc(desc)}</td><td><span class="badge ok">${st}</span></td></tr>`).join('')}
          </tbody>
        </table>
      </section>
    `;
  }

  /* ==================== 10. COMPLETE DOKU (#doku — HUMAN OPERATOR HANDBOOK) ==================== */
  function renderDokuComplete() {
    const pages = [
      ['#overview', 'Overview', 'Morning briefing: pending decisions, live runs, Organisation alerts'],
      ['#tasks', 'Taskboard (160) + Archive', 'Flat Handoff cards, live pulsing Active runs, List & Archive (2,411)'],
      ['#tasks/AGT-4966', 'Task Detail (3 Layouts)', 'Switchable Clarity Flow / 2-Col Focus / 3-Pane Split with zero lost data'],
      ['#decisions', 'Decisions', 'Owner decision queue + historical immutable version-pinned records'],
      ['#documents', 'Documents (151)', 'Compact 2-row header, type filters, live search, readership & SVG graph'],
      ['#wiki', '3-Pane Wiki', 'Collapsible docs/ tree, Markdown editor (Save vN+1), TOC & Backlinks'],
      ['#goals', 'Goals & System Canvas', 'Goals lineage + Konzeptionell (Org) & Im Flow (Evolution) Canvas'],
      ['#hierarchy', 'Team Members (Org)', 'Draggable Org Chart, Team Activity (Gesamt/Einzel + $ cost), Roles'],
      ['#insights', 'Task Journeys Analytics', '684-card population Box-Whisker, KDE, Sankey, IQR Trend & Scatter'],
      ['#monitoring/changes', 'Change & Impact Monitor', 'Ellis (Organisation) watching Team/Goal/Prompt/Doc Before→After'],
      ['#settings/models', 'Workspace Settings', '6-tab complete hub: Models/CLIs, G4 Guardrails, Automation, Security'],
    ];
    return `
      <div class="page-head" style="margin-bottom:10px">
        <div class="page-head-left">
          <h1 class="page-title">Handbook</h1>
          <span class="page-meta">Guide — built to help a human Owner steer an autonomous engineering org in minutes</span>
        </div>
      </div>

      <div class="two-col" style="margin-bottom:14px">
        <section class="panel" style="margin-bottom:0">
          <div class="panel-head"><h2 class="panel-title">Your 3-Minute Daily Loop as Human Owner</h2></div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:8px;font-size:13px">
            <div class="doc-reader-row"><span><strong>1. Triage Acute Decisions (60s)</strong> — Clear Escalated holds &amp; pending Decisions on Overview / Taskboard.</span><a href="#decisions" class="doc-detail-link">Decisions →</a></div>
            <div class="doc-reader-row"><span><strong>2. Check Change &amp; Drift watch (60s)</strong> — Review CH-AGT-28 trade-offs and re-bind drifting cards/readers.</span><a href="#monitoring/changes" class="doc-detail-link">Monitor →</a></div>
            <div class="doc-reader-row"><span><strong>3. Spot Bottlenecks at Scale (60s)</strong> — Inspect Median Journey &amp; Wait share in Insights + Team spend.</span><a href="#insights" class="doc-detail-link">Insights →</a></div>
          </div>
        </section>

        <section class="panel" style="margin-bottom:0">
          <div class="panel-head"><h2 class="panel-title">Operator CLI (studio-op) Quick Reference</h2></div>
          <div class="panel-body">
            <pre class="wk-code" style="margin:0">studio-op board list --lane escalated --json
studio-op task inspect AGT-4966 --receipts
studio-op decisions pending
studio-op changes impact CH-AGT-28</pre>
          </div>
        </section>
      </div>

      <section class="panel">
        <div class="panel-head"><h2 class="panel-title">Complete Blueprint Sitemap (Click to Jump)</h2><span class="badge ok">All 19 routes complete</span></div>
        <table class="data-table">
          <thead><tr><th>Page</th><th>Purpose &amp; Key Capabilities</th><th>Jump</th></tr></thead>
          <tbody>
            ${pages.map(([href, name, desc]) => `<tr class="row-clickable" onclick="location.hash='${href}'"><td style="font-weight:650;color:var(--fg-strong)">${esc(name)}</td><td class="dim">${esc(desc)}</td><td><a href="${href}" class="doc-detail-link">Open →</a></td></tr>`).join('')}
          </tbody>
        </table>
      </section>
    `;
  }

  /* ==================== BINDINGS ==================== */
  function bindPagesComplete(viewRoot, D, render, openDrawer) {
    viewRoot.querySelectorAll('[data-p-set]').forEach(b => b.addEventListener('click', () => {
      const [k, v] = b.dataset.pSet.split(':');
      pState[k] = v;
      render();
    }));
    viewRoot.querySelectorAll('[data-p-toggle]').forEach(b => b.addEventListener('click', () => {
      const k = b.dataset.pToggle;
      pState[k] = !pState[k];
      render();
    }));
    viewRoot.querySelectorAll('[data-p-num]').forEach(b => b.addEventListener('click', () => {
      const [k, v] = b.dataset.pNum.split(':');
      pState[k] = parseInt(v, 10);
      render();
    }));
    const fb = viewRoot.querySelector('#setFallbackSlider');
    if (fb) fb.addEventListener('input', e => { pState.fallbackPct = parseInt(e.target.value, 10); render(); });
    const wn = viewRoot.querySelector('#setWarnSlider');
    if (wn) wn.addEventListener('input', e => { pState.earlyWarnPct = parseInt(e.target.value, 10); render(); });

    viewRoot.querySelectorAll('[data-p-drill]').forEach(b => b.addEventListener('click', () => {
      pState.lastDrillResult = '2.418 s (Just now — Verified ✓)';
      render();
    }));
    viewRoot.querySelectorAll('[data-p-revoke]').forEach(b => b.addEventListener('click', () => {
      pState.revokedTokens[b.dataset.pRevoke] = true;
      render();
    }));
    viewRoot.querySelectorAll('[data-p-issue-tok]').forEach(b => b.addEventListener('click', () => {
      const n = pState.extraTokens.length + 1;
      pState.extraTokens.push({ id: 'tok-x-' + n, prefix: `sat…new${n}`, owner: 'Scoped operator session', scope: 'Read + Triage (7d)', expires: '2026-12-20', lastUsed: 'Just issued' });
      pState.usersTab = 'tokens';
      render();
    }));

    const ps = viewRoot.querySelector('#pProjSearch');
    if (ps) ps.addEventListener('input', e => { const pos = e.target.selectionStart; pState.projQuery = e.target.value; render(); const n = document.getElementById('pProjSearch'); if (n) { n.focus(); n.setSelectionRange(pos, pos); } });
    const is = viewRoot.querySelector('#pInstrSearch');
    if (is) is.addEventListener('input', e => { const pos = e.target.selectionStart; pState.instrQuery = e.target.value; render(); const n = document.getElementById('pInstrSearch'); if (n) { n.focus(); n.setSelectionRange(pos, pos); } });

    viewRoot.querySelectorAll('[data-p-inspect-proj]').forEach(tr => tr.addEventListener('click', () => {
      const p = D.projects.find(x => x.id === tr.dataset.pInspectProj);
      if (!p) return;
      openDrawer(`${p.code} · Project Portfolio`, p.name, `
        <div style="display:flex;gap:6px;flex-wrap:wrap">
          <a class="pill-btn primary" href="#tasks" style="text-decoration:none">Open Taskboard →</a>
          <a class="pill-btn" href="#goals" style="text-decoration:none">View Goals &amp; Canvas</a>
        </div>
        <dl class="meta-grid">
          <dt>Open cards</dt><dd class="mono"><strong>${p.open}</strong> (${p.escalated} escalated · ${p.humanReview} review)</dd>
          <dt>Completed (5d)</dt><dd class="mono">${p.completed5d}</dd>
          <dt>Decisions</dt><dd class="mono">${p.decisions.toLocaleString('en-US')}</dd>
          <dt>Token spend</dt><dd class="mono">${esc(p.tokens)} (${p.calls} calls)</dd>
          <dt>Ops status</dt><dd>${esc(p.opsStatus)}</dd>
        </dl>
      `);
    }));

    viewRoot.querySelectorAll('[data-p-inspect-instr]').forEach(tr => tr.addEventListener('click', () => {
      const ins = INSTRUCTIONS_INC2.find(x => x.id === tr.dataset.pInspectInstr);
      if (!ins) return;
      openDrawer(`${ins.id} · ${ins.kind} · ${ins.ver}`, ins.title, `
        <div style="display:flex;gap:6px;flex-wrap:wrap">
          <span class="ver-chip ${ins.state.includes('Drift') ? 'stale' : 'current'}">${esc(ins.ver)}</span>
          <span class="badge neutral">${esc(ins.kind)}</span>
          <span class="badge ${ins.state.includes('Drift') ? 'warn' : 'ok'}">${esc(ins.state)}</span>
        </div>
        <p class="dim" style="margin:0;font-size:12.5px">${esc(ins.note)}</p>
        <div>
          <h3 class="drawer-section-title">Immutable Instruction Content (${esc(ins.ver)})</h3>
          <pre class="td-cli-pre" style="background:var(--bg-subtle);color:var(--fg-strong);border:1px solid var(--border)">${esc(ins.body)}</pre>
        </div>
        <dl class="meta-grid">
          <dt>Owner</dt><dd>${esc(ins.owner)}</dd>
          <dt>7d renders</dt><dd class="mono">${ins.renders7d}</dd>
        </dl>
      `);
    }));
  }

  window.STUDIO_PAGES_COMPLETE = {
    renderSettings: renderSettingsComplete,
    renderDevelopment: renderDevelopmentComplete,
    renderDelivery: renderDeliveryComplete,
    renderOperations: renderOperationsComplete,
    renderProjects: renderProjectsComplete,
    renderInstructions: renderInstructionsComplete,
    renderUsers: renderUsersComplete,
    renderInstallation: renderInstallationComplete,
    renderStyleSystem: renderStyleSystemComplete,
    renderDoku: renderDokuComplete,
    bind: bindPagesComplete,
    state: pState,
  };
})();
