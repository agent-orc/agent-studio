// ============================================================================
// Agent Studio — Inc 2 Concept-Card Human TODO Mode & AGT-5017 Workbench
// Solves: Why concept cards got lost & why Concept TODOs MUST NEVER become Escalated!
// Features:
//   - 5-stage Concept Lifecycle (Eingangsprüfung ✓ -> Entwurf -> Ruhiges Konzept-TODO -> Doku-Publish -> Folge-Karten)
//   - Interactive 5-Block Concept Review for AGT-5017 (Routing, Memory/Rights + DEC-55,
//     TTFT Interactive Session Benchmark, Provider Rules Matrix + DEC-56, Chat Library >0.6.0)
//   - Live docs/team-member-chat/ Reader & Inline Paragraph Feedback
//   - Live Follow-up Card Spawner (AGT-5018, AGT-5019) + Direct AGT-5017 Team Chat launcher
// ============================================================================
(function () {
  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  const cwState = {
    stage: 'in-progress', // in-progress | concept-todo | approved
    tab: 'review',        // review | docs | preview | chat-sim | pipeline
    autonomyMode: 'team-chef', // 'team-chef' | 'owner-gate'
    ownerAck: false,
    vetoOpen: false,
    vetoNotes: [],
    blockStatus: { b1: 'open', b2: 'open', b3: 'open', b4: 'open', b5: 'open' },
    dec55: 'confirm-card',                    // 'confirm-card' | 'slash-grant'
    dec55By: 'Chief of staff @ v3 (autonom)',
    dec56: 'hybrid',                          // 'hybrid' | 'api-only'
    dec56By: 'Chief of staff @ v3 (autonom)',
    selectedDocIdx: 0,
    docComments: {},      // file -> string[]
    spawnedCards: false,
    previewIdx: 0,
    compareMode: false,
    compareRightIdx: 1,
    viewport: '100%',     // '100%' | '1280px' | '768px' | '390px'
    iframeHeight: 540,    // 540 | 720
    showSource: false,
    customFormOpen: false,
    customPreviews: [],
    maximized: false,
    reloadNonce: 0,
  };

  if (!window.__CW_ESC_BOUND) {
    window.__CW_ESC_BOUND = true;
    window.addEventListener('keydown', e => {
      if (e.key === 'Escape' && cwState.maximized) {
        cwState.maximized = false;
        window.__STUDIO_RENDER?.();
      }
    });
  }

  function buildPreviewHtml(generatorKey, theme, customHtml) {
    const isDark = theme === 'dark';
    const vars = isDark
      ? '--bg:#0f141d;--surface:#161d29;--subtle:#1c2535;--border:#2b3648;--fg:#e6edf7;--muted:#93a1b8;--accent:#f59e0b;--accentBg:rgba(245,158,11,0.14);--info:#60a5fa;--infoBg:rgba(96,165,250,0.14);--ok:#34d399;--okBg:rgba(52,211,153,0.14);--warn:#fbbf24;--warnBg:rgba(251,191,36,0.14);'
      : '--bg:#f6f8fb;--surface:#ffffff;--subtle:#f1f5f9;--border:#d8e0eb;--fg:#0f172a;--muted:#5b677d;--accent:#b45309;--accentBg:#fef3c7;--info:#1d4ed8;--infoBg:#eff6ff;--ok:#047857;--okBg:#ecfdf5;--warn:#b45309;--warnBg:#fffbeb;';
    if (generatorKey === 'custom' && customHtml) {
      if (/<html[\s>]|<!doctype/i.test(customHtml)) return customHtml;
      return `<!doctype html><html><head><meta charset="utf-8"><style>:root{${vars}}body{margin:0;padding:14px;font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif;background:var(--bg);color:var(--fg);font-size:13px;}</style></head><body>${customHtml}</body></html>`;
    }
    const baseCss = `*{box-sizing:border-box}body{margin:0;padding:14px;font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif;background:var(--bg);color:var(--fg);font-size:13px;line-height:1.45}.shell{max-width:740px;margin:0 auto;display:flex;flex-direction:column;gap:10px}.head{display:flex;align-items:center;justify-content:space-between;gap:8px;padding:9px 12px;border-radius:10px;border:1px solid var(--border);background:var(--surface);flex-wrap:wrap}.badge{display:inline-flex;align-items:center;gap:4px;padding:2px 7px;border-radius:999px;font-size:11px;font-weight:600;border:1px solid var(--border);background:var(--subtle);color:var(--muted)}.badge.accent{color:var(--accent);background:var(--accentBg);border-color:transparent}.badge.info{color:var(--info);background:var(--infoBg);border-color:transparent}.badge.ok{color:var(--ok);background:var(--okBg);border-color:transparent}.badge.warn{color:var(--warn);background:var(--warnBg);border-color:transparent}.turn{padding:10px 12px;border-radius:10px;border:1px solid var(--border);background:var(--surface);display:flex;flex-direction:column;gap:6px}.turn.user{background:var(--subtle)}.turn-head{display:flex;align-items:center;justify-content:space-between;gap:6px;flex-wrap:wrap;font-size:12px}.handoff{display:flex;align-items:center;gap:8px;font-size:11px;color:var(--info);padding:4px 8px;border-radius:999px;background:var(--infoBg);align-self:center;font-weight:600}.composer{padding:10px 12px;border-radius:10px;border:1px solid var(--border);background:var(--surface);display:flex;flex-direction:column;gap:8px;position:relative}.popup{border:1px solid var(--border);border-radius:8px;background:var(--surface);padding:4px;display:flex;flex-wrap:wrap;gap:4px}.m-btn{border:1px solid var(--border);background:var(--subtle);color:var(--fg);border-radius:6px;padding:3px 8px;font-size:11.5px;cursor:pointer;font-family:monospace}.m-btn:hover{border-color:var(--accent);color:var(--accent)}.row{display:flex;gap:6px}.inp{flex:1;padding:7px 9px;border-radius:7px;border:1px solid var(--border);background:var(--bg);color:var(--fg);font:inherit}.send{padding:7px 12px;border-radius:7px;border:0;background:var(--accent);color:#fff;font-weight:600;cursor:pointer}`;

    if (generatorKey === 'chat-v06-baseline') {
      return `<!doctype html><html><head><meta charset="utf-8"><style>:root{${vars}}${baseCss}</style></head><body><div class="shell">
        <div class="head"><strong>Chat-Bibliothek 0.6.0 (IST-Stand Heute)</strong><span class="badge warn">Vor Release 0.7.0 · Cold CLI</span></div>
        <div class="turn user"><div class="turn-head"><strong>You</strong><span class="badge">20:14</span></div><div>@security Prüfe bitte die Anbieterregeln für persistente Sitzungen!</div></div>
        <div class="turn"><div class="turn-head"><span><strong>Assistant</strong> <span class="badge warn">Keine Rolle angezeigt</span></span><span class="badge">TTFT 4.2 s · Cold CLI</span></div><div>Antwort über allgemeinen One-shot CLI-Aufruf. Kein sichtbarer Sprecherwechsel, keine Übergabe-Marke und kein Rollen-Header an der Nachricht.</div></div>
        <div class="composer">
          <div style="display:flex;justify-content:space-between;font-size:11.5px;color:var(--muted)"><span>Kein @-Autocomplete · Kein Zweitmeinungs-Trigger</span><span class="badge warn">Cold Start ~4.2 s</span></div>
          <div class="row"><input class="inp" readonly value="@security wird heute nur als Klartext gesendet…"><button class="send" type="button" style="opacity:.55;cursor:not-allowed">Send</button></div>
        </div>
      </div></body></html>`;
    }

    return `<!doctype html><html><head><meta charset="utf-8"><style>:root{${vars}}${baseCss}</style></head><body><div class="shell" id="chatRoot">
      <div class="head"><strong>Chat-Bibliothek &gt;0.6.0 (Zielbild AGT-5017)</strong><span class="badge ok">Interaktiv · Name+Rolle · @-Complete · Übergabe</span></div>
      <div id="turns" style="display:flex;flex-direction:column;gap:8px">
        <div class="turn"><div class="turn-head"><span><strong>Product manager</strong> <span class="badge info">Concept &amp; Scope Lead</span></span><span class="badge ok">Kontext-Routing · 0.6 s TTFT</span></div><div>Spezifiziert <code>docs/team-member-chat/</code>. Schreibe unten <code>@</code> oder klicke ein Mitglied für den Live-Test im Iframe.</div></div>
        <div class="handoff">⇄ Übergabe · Product manager → Security &amp; Provider Counsel (via @security)</div>
        <div class="turn"><div class="turn-head"><span><strong>Security &amp; Provider Counsel</strong> <span class="badge info">ToS &amp; Sandbox Compliance</span> <span class="badge accent">⚖ Zweitmeinung (09.12.)</span></span><span class="badge">20:16</span></div><div>Eigene Installation: warme CLI erlaubt ✓ · Studio als Produkt: nur API/Service-Keys ✓.</div></div>
      </div>
      <div class="composer">
        <div class="popup" id="mentionBar">
          <span style="font-size:11px;color:var(--muted);padding:3px 4px">@-Vervollständigung:</span>
          <button type="button" class="m-btn" data-m="@product">@product · Product manager</button>
          <button type="button" class="m-btn" data-m="@security">@security · Security Counsel</button>
          <button type="button" class="m-btn" data-m="@cost">@cost · TTFT &amp; Cost</button>
          <button type="button" class="m-btn" data-m="@design">@design · Chat-Lib &gt;0.6.0</button>
        </div>
        <div class="row"><input class="inp" id="msgInp" placeholder="Tippe @name oder Nachricht eingeben…"><button class="send" id="sendBtn" type="button">Senden</button></div>
      </div>
    </div><script>
      (function(){
        var members={
          '@product':{name:'Product manager',role:'Concept & Scope Lead'},
          '@security':{name:'Security & Provider Counsel',role:'ToS & Sandbox Compliance'},
          '@cost':{name:'Cost & Performance Steward',role:'Warm CLI & TTFT Lead'},
          '@design':{name:'Chat Library Maintainer',role:'UI & Release >0.6.0'}
        };
        var lastActor='Security & Provider Counsel';
        var inp=document.getElementById('msgInp'),turns=document.getElementById('turns');
        document.querySelectorAll('[data-m]').forEach(function(b){
          b.addEventListener('click',function(){
            var m=b.getAttribute('data-m')+' ';
            inp.value=inp.value.indexOf('@')===0?inp.value.replace(/^@\\S*\\s*/,m):m+inp.value;
            inp.focus();
          });
        });
        document.getElementById('sendBtn').addEventListener('click',function(){
          var txt=(inp.value||'').trim(); if(!txt)return;
          var key=Object.keys(members).find(function(k){return txt.toLowerCase().indexOf(k)>=0;});
          var target=key?members[key]:{name:'Allgemeiner Studio-Chat',role:'Fallback ohne @name'};
          var u=document.createElement('div'); u.className='turn user';
          u.innerHTML='<div class="turn-head"><strong>You</strong><span class="badge">Live</span></div>';
          var ut=document.createElement('div'); ut.textContent=txt; u.appendChild(ut); turns.appendChild(u);
          if(target.name!==lastActor){
            var hd=document.createElement('div'); hd.className='handoff';
            hd.textContent='⇄ Übergabe · '+lastActor+' → '+target.name+(key?' ('+key+')':' (Fallback)');
            turns.appendChild(hd);
          }
          var a=document.createElement('div'); a.className='turn';
          a.innerHTML='<div class="turn-head"><span><strong>'+target.name+'</strong> <span class="badge info">'+target.role+'</span></span><span class="badge ok">0.5 s TTFT</span></div><div>Live im Iframe über '+(key?'<code>'+key+'</code>':'Fallback-Regel')+' geroutet.</div>';
          turns.appendChild(a); lastActor=target.name; inp.value='';
        });
      })();
    <\/script></body></html>`;
  }

  const DOC_CHAPTERS = [
    {
      file: 'docs/team-member-chat/01-routing-and-handoff.md',
      title: '1. Wer antwortet, Übergabe & Zweitmeinung',
      ver: 'v1-draft',
      sections: [
        { h: 'Antwort-Auflösung (3-Stufen-Priorität)', p: '1) Explizite Ansprache mit @name im Text → dieses Teammitglied antwortet. 2) Kein @name → das Teammitglied, dessen Rolle zum Kontext gehört (Karte, Dokument, Ziel oder Bereich). 3) Kein eindeutiger Rollen-Owner → allgemeiner Studio-Chat.' },
        { h: 'Übergabe & Zweitmeinung (Entscheidung 09.12.)', p: 'Wechselt im Thread das antwortende Mitglied, setzt die Chat-UI automatisch eine sichtbare Übergabe-Marke ("⇄ Übergabe: A → B") mit übergebenem Kontext. Auf Knopfdruck ("⚖ Zweitmeinung") antwortet Second opinion unabhängig im selben Thread.' },
      ],
    },
    {
      file: 'docs/team-member-chat/02-memory-and-rights.md',
      title: '2. Kompetenz, Gedächtnis & Rechte (AGT-5008)',
      ver: 'v1-draft',
      sections: [
        { h: 'Gedächtnis-Vertrag (Read / Write)', p: 'Vor jeder Antwort liest das Teammitglied: (a) eigene Charter@vN, (b) projekt- bzw. bereichsspezifisches Gedächtnis, (c) im Thread gepinnte Dokumente. Nach der Antwort schreibt es ausschließlich getroffene Entscheide, neue Constraints und explizite Nutzer-Präferenzen zurück.' },
        { h: 'Rechte & Action-Vorschläge (Verweis auf AGT-5008)', p: 'Rollenrechte definieren, welche Aktionen (z. B. Task anlegen, Doku schreiben, Config ändern) ein Mitglied im Chat überhaupt vorschlagen darf; die UI-Darstellung der Vorschläge liefert AGT-5008. Rechtevergabe/-Entzug erfolgt über eine T1/T2-Bestätigungskarte oder /grant bzw. /revoke.' },
      ],
    },
    {
      file: 'docs/team-member-chat/03-sessions-and-provider-rules.md',
      title: '3. Interaktive Sitzungen, TTFT & Anbieterregeln',
      ver: 'v1-draft',
      sections: [
        { h: 'Cold CLI vs. Offene Sitzung (je Mitglied & Kontext)', p: 'Heute startet jede Chat-Antwort einen neuen CLI-Prozess (TTFT 2.6 s bis 4.8 s). Bleibt eine interaktive Sitzung je (Mitglied × Kontext) warm offen, sinkt die Zeit bis zur ersten Reaktion auf 0.5 s – 0.9 s — vorausgesetzt die CLI ist am Host installiert & eingeloggt.' },
        { h: 'Trennung: Eigene Installation vs. Studio als Produkt', p: 'Eigene Installation nutzt lokale User-Credentials & erlaubte persistente Sitzungen (Claude Code, Codex, agy). Im Produkt-Betrieb (Multi-Tenant / SaaS) sind lokale CLI-Subscription-Sitzungen von Fremdanbietern rechtlich verboten — dort greifen ausschließlich API Direct & agy.' },
      ],
    },
    {
      file: 'docs/team-member-chat/04-chat-library-post-0.6.md',
      title: '4. Chat-Bibliothek Release > 0.6.0',
      ver: 'v1-draft',
      sections: [
        { h: 'Geplante Pakete nach 0.6.0 (Ziel 0.7.0)', p: 'Folgende UI-Bausteine wandern nach Abnahme in ein eigenes Release der Workspace-Chat-Bibliothek nach Version 0.6.0: (1) Name- und Rollen-Header an jeder Nachricht, (2) @-Vervollständigung mit Rollenfilter, (3) Übergabe-Marke & Zweitmeinungs-Badge.' },
      ],
    },
  ];

  function moveConceptStage(nextStage, D) {
    cwState.stage = nextStage;
    const card = D.tasks.find(x => x.key === 'AGT-5017');
    const tel = D.taskTelemetry['AGT-5017'];
    if (card && tel) {
      if (nextStage === 'in-progress') {
        card.column = 'active';
        card.lane = 'progress';
        card.laneLabel = 'In Progress';
        card.step = 'Eingangsprüfung ✓ · Konzept-Entwurf (4/5 Blöcke)';
        tel.running = true;
        tel.pipeDots = ['done', 'done', 'active', 'pending', 'pending'];
        tel.pipeLabel = 'Konzept · 4/5 Blöcke';
      } else if (nextStage === 'concept-todo') {
        card.column = 'decide';
        card.lane = 'concept-review';
        card.laneLabel = 'Konzept-Review';
        card.step = 'Konzept-TODO (ruhige Lane · kein Escalated)';
        tel.running = false;
        tel.pipeDots = ['done', 'done', 'done', 'warn', 'pending'];
        tel.pipeLabel = 'In deinem Konzept-TODO';
      } else if (nextStage === 'approved') {
        card.column = 'decide';
        card.lane = 'concept-review';
        card.laneLabel = 'Konzept-Review';
        card.step = 'Freigegeben ✓ · docs/team-member-chat/';
        tel.running = false;
        tel.pipeDots = ['done', 'done', 'done', 'done', 'done'];
        tel.pipeLabel = 'Konzept freigegeben ✓';
        tel.reviewVerdict = 'Accept';
      }
    }
  }

  function spawnFollowUpCards(D) {
    if (cwState.spawnedCards) return;
    cwState.spawnedCards = true;
    const toAdd = [
      {
        key: 'AGT-5018', project: 'AGT', column: 'backlog', lane: 'ready', laneLabel: 'Ready',
        title: 'Chat-Bibliothek (>0.6.0): Name/Rolle an jeder Nachricht, @-Vervollständigung & Übergabe-Marke',
        cli: 'claude', model: 'claude-4.5-sonnet', level: 'medium', attempt: 1,
        owner: 'Design lead', step: 'Brief check ✓ (aus AGT-5017)', depText: 'Abhängig von AGT-5017 ✓', depCount: 0,
        summary: 'Release 0.7.0 der Chat-Bibliothek basierend auf docs/team-member-chat/04-chat-library-post-0.6.md.',
        evidence: 'Spawned automatisch aus abgenommenem Konzept AGT-5017.',
      },
      {
        key: 'AGT-5019', project: 'AGT', column: 'backlog', lane: 'ready', laneLabel: 'Ready',
        title: 'Team-Member Gedächtnis Read/Write, hybride Sitzungs-Engine & Rechte-Vergabe im Chat',
        cli: 'codex', model: 'gpt-6.2-sol', level: 'high', attempt: 1,
        owner: 'Platform lead', step: 'Brief check ✓ (aus AGT-5017)', depText: 'Verdrahtet mit AGT-5008', depCount: 0,
        summary: 'Implementiert Memory-Vertrag, TTFT Session-Pool (Eigene Inst. vs. Produkt-Regeln) und Rechte-API.',
        evidence: 'Spawned automatisch aus abgenommenem Konzept AGT-5017.',
      },
    ];
    toAdd.forEach(item => {
      if (!D.tasks.some(t => t.key === item.key)) {
        D.tasks.unshift(item);
        D.taskTelemetry[item.key] = {
          ownerInitials: item.key === 'AGT-5018' ? 'DL' : 'PL',
          ownerFull: item.owner,
          dossier: 'docs/team-member-chat/',
          tests: 'unreported', grade: null, commits: 0, rev: null,
          depsTotal: 1, depsOpen: 0, depsList: ['AGT-5017 (Konzept freigegeben ✓)', 'AGT-5008 (Chat Action Proposals)'],
          tokens: '18k', updated: 'Just now', canPickNext: true,
          pipeDots: ['done', 'done', 'pending', 'pending', 'pending'], pipeLabel: 'Ready aus AGT-5017',
          delivery: null, reviewVerdict: null,
        };
        D.taskVersionPins[item.key] = ['Product manager @ v2', 'AGT-5017 Konzept @ v1', 'AGT-W3473 @ v4'];
      }
    });
    moveConceptStage('approved', D);
  }

  function getStageMeta() {
    return { stage: cwState.stage, spawnedCards: cwState.spawnedCards, dec55: cwState.dec55, dec56: cwState.dec56 };
  }

  function render(t, D, state) {
    const approvedBlocks = Object.values(cwState.blockStatus).filter(v => v === 'approved').length;
    const decCount = (cwState.dec55 ? 1 : 0) + (cwState.dec56 ? 1 : 0);
    const ch = DOC_CHAPTERS[cwState.selectedDocIdx] || DOC_CHAPTERS[0];
    const chComments = cwState.docComments[ch.file] || [];
    const previews = [...(Array.isArray(t.htmlPreviews) ? t.htmlPreviews : []), ...cwState.customPreviews];
    if (previews.length === 0 && cwState.tab === 'preview') cwState.tab = 'review';
    const safeLeftIdx = Math.min(cwState.previewIdx, Math.max(0, previews.length - 1));
    const safeRightIdx = Math.min(cwState.compareRightIdx, Math.max(0, previews.length - 1));
    const chatOpen = !!(window.STUDIO_AGENT_CHAT && window.STUDIO_AGENT_CHAT.isDockOpen());
    const buildSrcUrl = (u) => {
      const raw = String(u || '');
      if (!cwState.reloadNonce) return raw;
      const hashIdx = raw.indexOf('#');
      const base = hashIdx >= 0 ? raw.slice(0, hashIdx) : raw;
      const hash = hashIdx >= 0 ? raw.slice(hashIdx) : '';
      const sep = base.includes('?') ? '&' : '?';
      return `${base}${sep}_r=${cwState.reloadNonce}${hash}`;
    };
    const displayBrowserUrl = (item) => {
      if (item.mode === 'url') {
        const clean = String(item.url || '').replace(/^\.\.\//, '');
        return `${location.origin}/${clean}`;
      }
      return `sandbox://${item.file || item.title || 'preview.html'}`;
    };
    const renderIframePane = (item, labelPrefix, itemIdx) => {
      if (!item) return '';
      const rawHtml = item.mode === 'srcdoc'
        ? `${buildPreviewHtml(item.generator, state?.theme || 'light', item.customHtml)}<!-- r:${cwState.reloadNonce} -->`
        : '';
      const addr = displayBrowserUrl(item);
      return `
        <div class="cw-iframe-pane">
          <div class="cw-browser-chrome" role="toolbar" aria-label="Embedded Browser Bar">
            <span class="cw-win-dots" aria-hidden="true"><i></i><i></i><i></i></span>
            <button type="button" class="cw-nav-btn" disabled title="Zurück">←</button>
            <button type="button" class="cw-nav-btn" disabled title="Vorwärts">→</button>
            <button type="button" class="cw-nav-btn" data-cw-reload title="Seite neu laden">↻</button>
            <div class="cw-url-pill" title="${esc(addr)}">
              <span aria-hidden="true">${item.mode === 'url' ? '🌐' : '🔒'}</span>
              <span class="cw-url-txt">${esc(addr)}</span>
              <span class="badge neutral" style="height:16px;font-size:9.5px;padding:0 5px">${cwState.viewport === '100%' ? 'Fluid' : esc(cwState.viewport)}</span>
            </div>
            ${item.mode === 'srcdoc' ? `<button type="button" class="cw-nav-btn" data-cw-src-toggle title="HTML-Quellcode umschalten" style="width:auto;padding:0 6px;font-family:var(--font-mono);font-size:10.5px">&lt;/&gt;</button>` : ''}
            <button type="button" class="cw-nav-btn" data-cw-open-tab="${itemIdx}" title="In eigenem Browser-Tab öffnen">↗</button>
            <button type="button" class="cw-nav-btn" data-cw-pane-max="${itemIdx}" title="${cwState.maximized ? 'Browser verkleinern (Esc)' : 'Diesen Browser maximieren'}">${cwState.maximized ? '⤡' : '⤢'}</button>
          </div>
          <div class="cw-ctx-strip">
            <span style="display:inline-flex;align-items:center;gap:6px;flex-wrap:wrap">
              ${labelPrefix ? `<span class="badge neutral">${esc(labelPrefix)}</span>` : ''}
              <strong style="color:var(--fg-strong)">${esc(item.title)}</strong>
              <span class="badge info">${esc(item.kind || 'HTML')}</span>
            </span>
            <span class="mono dim" style="font-size:10px">${item.mode === 'url' ? 'Browser · Live-URL' : 'Browser · Sandboxed HTML'}</span>
          </div>
          ${cwState.showSource && item.mode === 'srcdoc'
            ? `<pre style="margin:0;padding:12px;max-height:${cwState.maximized ? '100%' : cwState.iframeHeight + 'px'};flex:1;overflow:auto;font-size:11px;background:var(--bg-subtle);color:var(--fg)">${esc(rawHtml)}</pre>`
            : item.mode === 'srcdoc'
              ? `<iframe class="cw-iframe-el" data-reload="${cwState.reloadNonce}" title="${esc(item.title)}" sandbox="allow-scripts" srcdoc="${esc(rawHtml)}" style="width:${cwState.viewport};max-width:100%;height:${cwState.iframeHeight}px"></iframe>`
              : `<iframe class="cw-iframe-el" data-reload="${cwState.reloadNonce}" title="${esc(item.title)}" sandbox="allow-scripts allow-same-origin" src="${esc(buildSrcUrl(item.url))}" style="width:${cwState.viewport};max-width:100%;height:${cwState.iframeHeight}px"></iframe>`}
        </div>
      `;
    };

    const ttftRows = [
      { cli: 'Claude Code', avail: 'runner-01 · lokal', cold: 4.8, warm: 0.9 },
      { cli: 'Codex CLI',   avail: 'runner-01 / 02',    cold: 3.9, warm: 0.8 },
      { cli: 'agy CLI',     avail: 'Alle Hosts + API',  cold: 2.6, warm: 0.5 },
    ];

    const providerRules = [
      { cli: 'Claude Code', mode: 'One-shot CLI (heute)', own: 'Erlaubt ✓', ownTone: 'ok', prod: 'Unklar ?', prodTone: 'warn', note: 'Eigene Subscription erlaubt; Produkt-Weitergabe an Endkunden unklar.' },
      { cli: 'Claude Code', mode: 'Persistente Sitzung',  own: 'Erlaubt ✓', ownTone: 'ok', prod: 'Verboten ✕', prodTone: 'danger', note: 'Anthropic Consumer/Pro CLI ToS untersagt Hosted-SaaS-Muxing.' },
      { cli: 'Codex CLI',   mode: 'One-shot CLI (heute)', own: 'Erlaubt ✓', ownTone: 'ok', prod: 'Unklar ?', prodTone: 'warn', note: 'Solo-Operator lokal ok; Multi-Tenant-Pooling ohne API-Key Grauzone.' },
      { cli: 'Codex CLI',   mode: 'Persistente Sitzung',  own: 'Erlaubt ✓', ownTone: 'ok', prod: 'Verboten ✕', prodTone: 'danger', note: 'Produkt-Betrieb erfordert OpenAI Platform API statt ChatGPT-Login.' },
      { cli: 'agy CLI',     mode: 'Persistente Sitzung',  own: 'Erlaubt ✓', ownTone: 'ok', prod: 'Erlaubt ✓', prodTone: 'ok', note: 'Volle SDK-/Workspace-Kontrolle in Eigene Installation & Studio Produkt.' },
      { cli: 'Provider API', mode: 'Stateful API Direct', own: 'Erlaubt ✓', ownTone: 'ok', prod: 'Erlaubt ✓', prodTone: 'ok', note: 'Standard-Backbone für kommerzielles Studio Produkt.' },
    ];

    function blockBtns(id, mention) {
      const st = cwState.blockStatus[id];
      return `
        <div style="display:flex;gap:6px;flex-wrap:wrap;align-items:center">
          <button type="button" class="pill-btn ${st === 'approved' ? 'primary' : ''}" data-cw-blk="${id}:approved" style="height:24px;font-size:11px">${st === 'approved' ? 'Abgenommen ✓' : '✓ Passt'}</button>
          <button type="button" class="pill-btn ${st === 'revise' ? 'primary' : ''}" data-cw-blk="${id}:revise" style="height:24px;font-size:11px">${st === 'revise' ? 'Nachschärfung angefragt' : '✎ Nachschärfen'}</button>
          <button type="button" class="pill-btn" data-chat-launch="concept:AGT-5017:${esc(mention)}" style="height:24px;font-size:11px">✦ Mit ${esc(mention)} klären</button>
        </div>`;
    }

    return `
      <header class="td-header" style="margin-bottom:10px">
        <div class="td-header-top">
          <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap">
            <a href="#tasks" class="pill-btn" style="height:26px;font-size:12px;text-decoration:none">← Taskboard</a>
            <span class="mono" style="font-size:13px;font-weight:750;color:var(--accent-strong)">${esc(t.key)}</span>
            <span class="concept-chip">✦ Konzept-Arbeitsmodus</span>
            <span class="badge ${cwState.stage === 'approved' ? 'ok' : cwState.stage === 'concept-todo' ? 'info' : 'warn'}">${cwState.stage === 'approved' ? 'Konzept freigegeben ✓' : cwState.stage === 'concept-todo' ? 'Dein Konzept-TODO (kein Escalated!)' : 'Eingangsprüfung ✓ · In Arbeit'}</span>
            <span class="hc-dossier">Ergebnis: docs/team-member-chat/</span>
          </div>
          <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap">
            ${cwState.stage === 'in-progress'
              ? `<button type="button" class="pill-btn primary" data-cw-stage="concept-todo" style="height:27px;font-size:11.5px">▶ Entwurf fertig → In mein Konzept-TODO legen</button>`
              : cwState.stage === 'concept-todo'
              ? `<button type="button" class="pill-btn" data-cw-stage="in-progress" style="height:27px;font-size:11.5px">← Zurück in Arbeit</button>`
              : `<span class="badge ok">Publiziert &amp; Folge-Karten bereit ✓</span>`}
            <button type="button" class="pill-btn" data-chat-launch="concept:AGT-5017" style="height:27px;font-size:11.5px">✦ Chat-Modus (AGT-5017)</button>
          </div>
        </div>
        <div class="td-title-row">
          <h1 class="td-title">${esc(t.title)}</h1>
          <div class="td-telemetry-strip">
            <span class="td-meta-chip">Owner: <strong>Product manager @ v2</strong></span>
            <span class="td-meta-chip">Blöcke: <strong>${approvedBlocks}/5 geprüft</strong></span>
            <span class="td-meta-chip">Entscheidungen: <strong>${decCount}/2 entschieden</strong></span>
            <span class="td-meta-chip mono hv-chip" data-hover-tok="task:AGT-5017">194k tok · \$1.42</span>
          </div>
        </div>
      </header>

      <!-- Team-Chef Autonomous Decision & Transparent Pitch Card -->
      <section class="ev-pitch" aria-label="Team-Chef Entscheidungsmodus">
        <div style="display:flex;align-items:center;justify-content:space-between;gap:10px;flex-wrap:wrap">
          <div style="display:flex;align-items:center;gap:7px;flex-wrap:wrap">
            <span class="badge ${cwState.autonomyMode === 'team-chef' ? 'ok' : 'warn'}">${cwState.autonomyMode === 'team-chef' ? '⚡ Team-Chef autonom (kein Operator-Blocker)' : '✋ Operator-Gate (wartet auf Freigabe)'}</span>
            <strong style="color:var(--fg-strong);font-size:13px">${cwState.autonomyMode === 'team-chef' ? 'Chief of staff @ v3 hat vorab entschieden — Ergebnis läuft weiter' : 'Konzept wartet auf deine Entscheidung als Owner'}</strong>
            <span class="badge neutral">Second opinion @ v2: Zugestimmt</span>
          </div>
          <div class="seg" role="group" aria-label="Autonomie-Modus">
            <button type="button" class="${cwState.autonomyMode === 'team-chef' ? 'active' : ''}" data-cw-autonomy="team-chef">⚡ Team-Chef entscheidet</button>
            <button type="button" class="${cwState.autonomyMode === 'owner-gate' ? 'active' : ''}" data-cw-autonomy="owner-gate">✋ Operator-Gate</button>
          </div>
        </div>
        ${cwState.autonomyMode === 'team-chef' ? `
          <div style="font-size:12.5px;color:var(--fg)">
            <strong style="color:var(--fg-strong)">Pitch an dich („Warum &amp; was du davon hast“):</strong> Um <code>AGT-5018</code> (Chat-Lib &gt;0.6.0) und <code>AGT-5019</code> (Memory/TTFT) nicht zu blockieren, habe ich <strong>DEC-55</strong> (<em>Inline Rechte-Karte</em>) und <strong>DEC-56</strong> (<em>Hybrid: lokale CLIs warm ~0.5–0.9 s · Studio-Produkt nur API/agy</em>) freigegeben. Du behältst volle Transparenz &amp; jederzeitiges Veto-Recht, ohne dass der Flow steht.
          </div>
          ${cwState.vetoNotes.map(v => `<div class="doc-reader-row" style="font-size:12px"><span><strong>↺ Dein Veto / Hinweis:</strong> ${esc(v)}</span><span class="badge warn">An Team-Chef übermittelt</span></div>`).join('')}
          <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;flex-wrap:wrap">
            <div style="display:flex;gap:6px;flex-wrap:wrap;align-items:center">
              <button type="button" class="pill-btn ${cwState.ownerAck ? 'primary' : ''}" data-cw-ack style="height:25px;font-size:11.5px">${cwState.ownerAck ? 'Verstanden &amp; passt ✓' : '✓ Verstanden &amp; passt'}</button>
              <button type="button" class="pill-btn" data-cw-veto-toggle style="height:25px;font-size:11.5px">↺ Veto / Nachjustieren</button>
              <a href="#progress" class="pill-btn" style="height:25px;font-size:11.5px;text-decoration:none">✦ Im Progress &amp; Story Briefing ansehen →</a>
            </div>
            <span class="mono dim" style="font-size:11px">DEC-55: ${esc(cwState.dec55By)} · DEC-56: ${esc(cwState.dec56By)}</span>
          </div>
          ${cwState.vetoOpen ? `
            <form id="cwVetoForm" style="display:flex;gap:6px;margin-top:2px">
              <input id="cwVetoInput" class="input-compact" style="flex:1" placeholder="Kurskorrektur für Team-Chef eingeben (z. B. ‚Codex im Produkt doch sperren‘)…">
              <button type="submit" class="pill-btn primary" style="height:27px;font-size:11.5px">Korrektur senden</button>
            </form>
          ` : ''}
        ` : `
          <div class="dim" style="font-size:12px">Konzept-Karten warten im Modus <strong>Operator-Gate</strong> explizit auf deine Wahl bei <code>DEC-55</code> und <code>DEC-56</code>, bevor Folge-Karten gestartet werden.</div>
        `}
      </section>

      <!-- Transparent Explanation: Why Concept Cards NEVER land in Escalated -->
      <section class="cw-lifecycle" aria-label="Konzept Workflow-Stufen">
        <div class="cw-stage-step done">
          <strong style="color:var(--state-ok)">1. Eingangsprüfung ✓</strong>
          <span class="dim">Ziel, Scope &amp; Ordner <code>docs/team-member-chat/</code> geprüft</span>
        </div>
        <div class="cw-stage-step ${cwState.stage === 'in-progress' ? 'active' : 'done'}">
          <strong>2. Konzept-Entwurf</strong>
          <span class="dim">${cwState.stage === 'in-progress' ? '● Agent erstellt 5 Blöcke' : '✓ Entwurf abgeschlossen'}</span>
        </div>
        <div class="cw-stage-step ${cwState.stage === 'concept-todo' ? 'calm' : cwState.stage === 'approved' ? 'done' : ''}">
          <strong style="color:var(--state-info)">3. Dein Konzept-TODO</strong>
          <span class="dim">Ruhige Lane <code>Konzept-Review</code> — <strong>KEIN Escalated</strong>!</span>
        </div>
        <div class="cw-stage-step ${cwState.stage === 'approved' ? 'done' : ''}">
          <strong>4. Doku-Publish</strong>
          <span class="dim">4 Markdown-Specs in <code>docs/team-member-chat/</code></span>
        </div>
        <div class="cw-stage-step ${cwState.spawnedCards ? 'done' : ''}">
          <strong>5. Umsetzung spawnen</strong>
          <span class="dim"><code>AGT-5008</code>, <code>AGT-5018</code> (>0.6.0), <code>AGT-5019</code></span>
        </div>
      </section>

      <div class="subnav" role="tablist" aria-label="Konzept-Arbeitsbereiche">
        <button type="button" class="subnav-tab ${cwState.tab === 'review' ? 'active' : ''}" data-cw-tab="review">✦ Konzept-Review &amp; Entscheidungen (5 Blöcke)</button>
        <button type="button" class="subnav-tab ${cwState.tab === 'docs' ? 'active' : ''}" data-cw-tab="docs">▤ Doku-Entwurf (docs/team-member-chat/)</button>
        ${previews.length > 0 ? `<button type="button" class="subnav-tab ${cwState.tab === 'preview' ? 'active' : ''}" data-cw-tab="preview">▣ HTML-Vorschau &amp; Vergleich (${previews.length})</button>` : ''}
        <button type="button" class="subnav-tab ${cwState.tab === 'chat-sim' ? 'active' : ''}" data-cw-tab="chat-sim">⇄ Live Team-Chat testen</button>
        <button type="button" class="subnav-tab ${cwState.tab === 'pipeline' ? 'active' : ''}" data-cw-tab="pipeline">⚙ Pipeline &amp; Tokens</button>
      </div>

      ${cwState.tab === 'review' ? `
        <div style="display:flex;flex-direction:column;gap:12px">
          <!-- Block 1 -->
          <section class="cw-block-card">
            <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap">
              <div><span class="badge info">Block 1/5</span> <strong style="font-size:13.5px;color:var(--fg-strong);margin-left:4px">Wer antwortet, Übergabe &amp; Zweitmeinung (09.12.)</strong></div>
              ${blockBtns('b1', '@product')}
            </div>
            <div class="cw-route-chain">
              <div class="cw-route-box"><strong>1. Direkte Ansprache (<code>@name</code>)</strong><div class="dim">Du schreibst <code>@security</code> oder <code>@cost</code> → genau dieses Mitglied antwortet.</div></div>
              <div class="cw-route-box"><strong>2. Kontext-Rolle (Fallback 1)</strong><div class="dim">Ohne <code>@name</code> antwortet der Rollen-Owner von Karte, Dokument oder Bereich (z. B. <code>Product manager</code>).</div></div>
              <div class="cw-route-box"><strong>3. Allgemeiner Studio-Chat</strong><div class="dim">Kein spezifischer Kontext-Owner → neutraler General-Assistant übernimmt.</div></div>
            </div>
            <div class="dim" style="font-size:12px"><strong>Übergabe &amp; Zweitmeinung:</strong> Sprecherwechsel setzt explizite <code>⇄ Übergabe</code>-Marke; über <code>⚖ Zweitmeinung</code> im Chat liefert <em>Second opinion</em> seine unabhängige Sicht direkt im Thread.</div>
          </section>

          <!-- Block 2 + DEC-55 -->
          <section class="cw-block-card">
            <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap">
              <div><span class="badge info">Block 2/5</span> <strong style="font-size:13.5px;color:var(--fg-strong);margin-left:4px">Kompetenz, Gedächtnis (Read/Write) &amp; Rechte (mit AGT-5008)</strong></div>
              ${blockBtns('b2', '@security')}
            </div>
            <div class="two-col" style="gap:8px">
              <div class="cw-route-box"><strong>Liest je Antwort:</strong> Charter @ vN + Scope-Gedächtnis (Projekt/Bereich) + gepinnte Doku-Revisionen.</div>
              <div class="cw-route-box"><strong>Schreibt danach:</strong> Getroffene Entscheide, neue Guardrail-Constraints &amp; explizite Operator-Präferenzen.</div>
            </div>
            <div style="padding:9px 11px;border-radius:var(--radius-sm);border:1px solid var(--border);background:var(--bg-subtle)">
              <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:6px;flex-wrap:wrap;gap:6px">
                <strong class="hv-chip" data-hover-dec="DEC-55" style="color:var(--fg-strong);font-size:12.5px">Konzept-Entscheidung DEC-55: Wie vergibst oder entziehst du ein Recht im Chat? <span class="dim">(Action-Vorschläge selbst baut AGT-5008)</span></strong>
                <span class="badge ${cwState.dec55By.startsWith('Owner') ? 'ok' : 'info'}">${cwState.dec55 ? esc(cwState.dec55By) : 'Deine Wahl'}</span>
              </div>
              <div style="display:grid;grid-template-columns:1fr 1fr;gap:8px">
                <button type="button" class="td-dec-opt ${cwState.dec55 === 'confirm-card' ? 'selected' : ''}" data-cw-dec55="confirm-card">
                  <strong>${cwState.dec55 === 'confirm-card' ? '✓ ' : ''}Inline Rechte-Karte + T1/T2 Bestätigung (Empfohlen)</strong>
                  <div class="dim" style="font-size:11px">Klickbares Rechte-Panel an der Chat-Session + Audit-Log je Entzug/Vergabe.</div>
                </button>
                <button type="button" class="td-dec-opt ${cwState.dec55 === 'slash-grant' ? 'selected' : ''}" data-cw-dec55="slash-grant">
                  <strong>${cwState.dec55 === 'slash-grant' ? '✓ ' : ''}Nur Slash-Befehl (<code>/grant</code> &amp; <code>/revoke</code>)</strong>
                  <div class="dim" style="font-size:11px">Schnell per Tastatur, aber weniger sichtbar im Session-Header.</div>
                </button>
              </div>
            </div>
          </section>

          <!-- Block 3: Interactive Sessions & TTFT -->
          <section class="cw-block-card">
            <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap">
              <div><span class="badge info">Block 3/5</span> <strong style="font-size:13.5px;color:var(--fg-strong);margin-left:4px">Interaktive Sitzungen vs. Cold CLI-Aufruf (gemessene Zeit bis 1. Reaktion)</strong></div>
              ${blockBtns('b3', '@cost')}
            </div>
            <div style="display:flex;flex-direction:column;gap:4px">
              ${ttftRows.map(r => `
                <div class="cw-ttft-row">
                  <div><strong style="color:var(--fg-strong)">${esc(r.cli)}</strong><div class="mono dim" style="font-size:10px">${esc(r.avail)}</div></div>
                  <div class="cw-ttft-bars">
                    <div style="display:flex;align-items:center;gap:6px"><div class="cw-ttft-bar" style="width:${(r.cold / 5.2) * 100}%;background:var(--fg-faint)"></div><span class="mono dim" style="font-size:10.5px">Heute (neuer CLI-Call): ${r.cold} s</span></div>
                    <div style="display:flex;align-items:center;gap:6px"><div class="cw-ttft-bar" style="width:${(r.warm / 5.2) * 100}%;background:var(--state-ok)"></div><span class="mono" style="font-size:10.5px;color:var(--state-ok);font-weight:700">Offene Sitzung: ${r.warm} s (-${Math.round((1 - r.warm / r.cold) * 100)}%)</span></div>
                  </div>
                  <span class="badge ok" style="justify-content:center">${r.warm} s TTFT</span>
                </div>
              `).join('')}
            </div>
          </section>

          <!-- Block 4: Provider Rules Matrix + DEC-56 -->
          <section class="cw-block-card">
            <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap">
              <div><span class="badge info">Block 4/5</span> <strong style="font-size:13.5px;color:var(--fg-strong);margin-left:4px">Anbieterregeln: Eigene Installation vs. Studio als Produkt</strong></div>
              ${blockBtns('b4', '@security')}
            </div>
            <table class="data-table">
              <thead><tr><th>CLI / Transport</th><th>Sitzungsart</th><th>Eigene Installation</th><th>Studio als Produkt</th><th>Begründung</th></tr></thead>
              <tbody>
                ${providerRules.map(pr => `
                  <tr>
                    <td><strong style="color:var(--fg-strong)">${esc(pr.cli)}</strong></td>
                    <td class="mono">${esc(pr.mode)}</td>
                    <td><span class="badge ${pr.ownTone}">${esc(pr.own)}</span></td>
                    <td><span class="badge ${pr.prodTone}">${esc(pr.prod)}</span></td>
                    <td class="dim" style="font-size:11.5px">${esc(pr.note)}</td>
                  </tr>
                `).join('')}
              </tbody>
            </table>
            <div style="padding:9px 11px;border-radius:var(--radius-sm);border:1px solid var(--border);background:var(--bg-subtle)">
              <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:6px;flex-wrap:wrap;gap:6px">
                <strong class="hv-chip" data-hover-dec="DEC-56" style="color:var(--fg-strong);font-size:12.5px">Konzept-Entscheidung DEC-56: Ziel-Sitzungsarchitektur festlegen</strong>
                <span class="badge ${cwState.dec56By.startsWith('Owner') ? 'ok' : 'info'}">${cwState.dec56 ? esc(cwState.dec56By) : 'Deine Wahl'}</span>
              </div>
              <div style="display:grid;grid-template-columns:1fr 1fr;gap:8px">
                <button type="button" class="td-dec-opt ${cwState.dec56 === 'hybrid' ? 'selected' : ''}" data-cw-dec56="hybrid">
                  <strong>${cwState.dec56 === 'hybrid' ? '✓ ' : ''}Hybrid: Eigene Instanz warm (Claude/Codex/agy) · Produkt nur API &amp; agy (Empfohlen)</strong>
                  <div class="dim" style="font-size:11px">Maximaler Speed lokal (0.5–0.9 s), 100% ToS-konform als Produkt.</div>
                </button>
                <button type="button" class="td-dec-opt ${cwState.dec56 === 'api-only' ? 'selected' : ''}" data-cw-dec56="api-only">
                  <strong>${cwState.dec56 === 'api-only' ? '✓ ' : ''}Einheitlich überall nur agy + API Direct</strong>
                  <div class="dim" style="font-size:11px">Einfacherer Codepfad, verzichtet aber lokal auf bestehende CLI-Subscriptions.</div>
                </button>
              </div>
            </div>
          </section>

          <!-- Block 5: Chat Library Post 0.6.0 -->
          <section class="cw-block-card">
            <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap">
              <div><span class="badge info">Block 5/5</span> <strong style="font-size:13.5px;color:var(--fg-strong);margin-left:4px">Chat-Bibliothek Release nach 0.6.0 (Ziel 0.7.0)</strong></div>
              ${blockBtns('b5', '@design')}
            </div>
            <div style="display:flex;gap:6px;flex-wrap:wrap;align-items:center">
              <span class="ver-chip current">Name + Rolle an jeder Nachricht</span>
              <span class="ver-chip current">@-Vervollständigung</span>
              <span class="ver-chip current">⇄ Übergabe-Marke</span>
              <span class="ver-chip current">⚖ Zweitmeinung-Badge</span>
              <span class="badge neutral">Release-Train: nach 0.6.0</span>
              ${previews.length > 0 ? `<button type="button" class="pill-btn primary" data-cw-open-preview="compare" style="height:24px;font-size:11px;margin-left:auto">▣ Prototyp im Iframe vergleichen →</button>` : ''}
            </div>
          </section>

          <!-- Final Approval & Follow-up Spawn Bar -->
          <section class="panel" style="margin-bottom:0">
            <div class="panel-body" style="display:flex;align-items:center;justify-content:space-between;gap:12px;flex-wrap:wrap">
              <div>
                <strong style="color:var(--fg-strong)">Konzept-Abnahme &amp; Folge-Karten</strong>
                <div class="dim" style="font-size:12px">Status: ${approvedBlocks}/5 Blöcke abgenommen · ${decCount}/2 Entscheide (${cwState.dec55 ? 'DEC-55 ✓' : 'DEC-55 offen'}, ${cwState.dec56 ? 'DEC-56 ✓' : 'DEC-56 offen'})</div>
              </div>
              <div style="display:flex;gap:8px;flex-wrap:wrap">
                ${cwState.spawnedCards ? `
                  <span class="badge ok">Freigegeben ✓</span>
                  <a href="#tasks/AGT-5018" class="pill-btn" style="text-decoration:none">AGT-5018 (Chat-Lib >0.6.0) →</a>
                  <a href="#tasks/AGT-5019" class="pill-btn" style="text-decoration:none">AGT-5019 (Memory &amp; Rechte) →</a>
                ` : `
                  <button type="button" class="pill-btn primary" id="cwApproveSpawnBtn">✓ Konzept freigeben &amp; Folge-Karten spawnen (AGT-5018, AGT-5019)</button>
                `}
              </div>
            </div>
          </section>
        </div>
      ` : cwState.tab === 'docs' ? `
        <div class="two-col" style="grid-template-columns:280px minmax(0,1fr);gap:12px">
          <section class="panel" style="margin-bottom:0">
            <div class="panel-head"><h2 class="panel-title">docs/team-member-chat/</h2></div>
            <div class="panel-body" style="display:flex;flex-direction:column;gap:6px">
              ${DOC_CHAPTERS.map((d, i) => `
                <button type="button" class="td-file-item ${i === cwState.selectedDocIdx ? 'active' : ''}" data-cw-doc="${i}">
                  <strong style="font-size:12px;color:var(--fg-strong)">${esc(d.title)}</strong>
                  <span class="mono dim" style="font-size:10.5px">${esc(d.file.split('/').pop())} · ${esc(d.ver)}</span>
                </button>
              `).join('')}
            </div>
          </section>
          <section class="panel" style="margin-bottom:0">
            <div class="panel-head">
              <div><h2 class="panel-title">${esc(ch.title)}</h2><span class="panel-sub mono">${esc(ch.file)}</span></div>
              <span class="ver-chip current">${esc(ch.ver)}</span>
            </div>
            <div class="panel-body" style="display:flex;flex-direction:column;gap:10px">
              ${ch.sections.map(s => `
                <div class="card" style="padding:10px 12px">
                  <strong style="color:var(--fg-strong);display:block;margin-bottom:4px">${esc(s.h)}</strong>
                  <div style="font-size:12.5px">${esc(s.p)}</div>
                </div>
              `).join('')}
              ${chComments.map(c => `<div class="doc-reader-row"><span><strong>Kommentar:</strong> ${esc(c)}</span><span class="mono dim">Owner</span></div>`).join('')}
              <form id="cwDocCommentForm" style="display:flex;gap:6px">
                <input id="cwDocCommentInput" class="input-compact" style="flex:1" placeholder="Anmerkung zu ${esc(ch.file.split('/').pop())} hinterlassen…">
                <button type="submit" class="pill-btn">Kommentar speichern</button>
              </form>
            </div>
          </section>
        </div>
      ` : cwState.tab === 'preview' && previews.length > 0 ? `
        <div class="cw-wb ${cwState.maximized ? 'is-maximized' : ''}">
          ${!cwState.maximized ? `
            <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;flex-wrap:wrap;padding:8px 11px;border:1px solid var(--border);border-radius:var(--radius-md);background:var(--state-info-bg)">
              <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;font-size:12px">
                <span class="badge info">Karten-abhängiges Browser-Modul</span>
                <span>Eingebetteter Browser für Prototypen &amp; Live-Vergleiche (<code>${esc(t.key)}</code>: ${previews.length} Artefakte) — direkt maximierbar inkl. Chat &amp; Mini-Controls.</span>
              </div>
              <button type="button" class="pill-btn" data-cw-add-toggle style="height:25px;font-size:11px">+ HTML / URL einhängen</button>
            </div>
          ` : ''}

          ${cwState.customFormOpen ? `
            <form id="cwCustomPreviewForm" class="cw-iframe-bar" style="background:var(--bg-surface)">
              <input id="cwCustomTitle" class="input-compact" style="min-width:170px" placeholder="Titel (z. B. Entwurf v2)">
              <input id="cwCustomInput" class="input-compact" style="flex:1;min-width:240px" placeholder="Relative/Lokale URL (../index.html) oder <html>…</html> Snippet">
              <button type="submit" class="pill-btn primary" style="height:27px;font-size:11.5px">Im Browser laden</button>
            </form>
          ` : ''}

          <div class="cw-iframe-bar">
            <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap">
              ${cwState.maximized ? `<span class="concept-chip">🌐 ${esc(t.key)} · Browser</span>` : ''}
              <div class="seg" role="group" aria-label="Browser Modus">
                <button type="button" class="${!cwState.compareMode ? 'active' : ''}" data-cw-compare="0">Einzel-Browser</button>
                <button type="button" class="${cwState.compareMode ? 'active' : ''}" data-cw-compare="1">⇄ 2-Browser Vergleich</button>
              </div>
              ${!cwState.compareMode ? previews.map((p, i) => `
                <button type="button" class="pill-btn ${i === safeLeftIdx ? 'primary' : ''}" data-cw-prev-idx="${i}" style="height:26px;font-size:11px">${esc(p.kind)}: ${esc(p.title)}</button>
              `).join('') : `
                <span class="dim" style="font-size:11px">Links:</span>
                <select class="select-compact" data-cw-left-sel aria-label="Linker Browser">
                  ${previews.map((p, i) => `<option value="${i}" ${i === safeLeftIdx ? 'selected' : ''}>${esc(p.title)}</option>`).join('')}
                </select>
                <span class="dim" style="font-size:11px">Rechts:</span>
                <select class="select-compact" data-cw-right-sel aria-label="Rechter Browser">
                  ${previews.map((p, i) => `<option value="${i}" ${i === safeRightIdx ? 'selected' : ''}>${esc(p.title)}</option>`).join('')}
                </select>
              `}
            </div>
            <div style="display:flex;align-items:center;gap:5px;flex-wrap:wrap">
              <div class="seg" role="group" aria-label="Viewport Breite" style="height:26px">
                ${['100%', '1280px', '768px', '390px'].map(vp => `
                  <button type="button" class="${cwState.viewport === vp ? 'active' : ''}" data-cw-vp="${vp}" style="font-size:11px;padding:0 7px">${vp === '100%' ? 'Full' : vp.replace('px', '')}</button>
                `).join('')}
              </div>
              <button type="button" class="pill-btn" data-cw-reload style="height:26px;font-size:11px;padding:0 8px" title="Alle Browser-Panes neu laden">↻</button>
              ${!cwState.maximized ? `<button type="button" class="pill-btn" data-cw-height style="height:26px;font-size:11px;padding:0 8px">H: ${cwState.iframeHeight}</button>` : ''}
              <button type="button" class="pill-btn ${cwState.showSource ? 'primary' : ''}" data-cw-src-toggle style="height:26px;font-size:11px;padding:0 8px" title="HTML-Quellcode">&lt;/&gt;</button>
              <button type="button" class="pill-btn ${cwState.customFormOpen ? 'primary' : ''}" data-cw-add-toggle style="height:26px;font-size:11px;padding:0 8px" title="HTML oder URL einhängen">+ URL/HTML</button>
              <button type="button" class="pill-btn ${chatOpen ? 'primary' : ''}" data-cw-toggle-chat style="height:26px;font-size:11px;padding:0 9px" title="Team-Chat (${esc(t.key)}) direkt neben dem Browser ein-/ausblenden">✦ Chat</button>
              <button type="button" class="pill-btn ${cwState.maximized ? '' : 'primary'}" data-cw-maximize style="height:26px;font-size:11px;padding:0 9px">${cwState.maximized ? '✕ Verkleinern (Esc)' : '⤢ Maximize'}</button>
            </div>
          </div>

          <div class="cw-iframe-stage">
            <div class="cw-iframe-grid ${cwState.compareMode ? 'split' : ''}">
              ${cwState.compareMode
                ? renderIframePane(previews[safeLeftIdx], 'Links · Soll / Vergleich', safeLeftIdx) + renderIframePane(previews[safeRightIdx], 'Rechts · Referenz', safeRightIdx)
                : renderIframePane(previews[safeLeftIdx], '', safeLeftIdx)}
            </div>
          </div>
        </div>
      ` : cwState.tab === 'chat-sim' ? `
        <section class="panel">
          <div class="panel-head">
            <div><h2 class="panel-title">Interaktiven AGT-5017 Team-Member Chat testen</h2><span class="panel-sub">Öffnet Session SES-108 direkt im Agent Chat Dock rechts neben dieser Konzeptkarte</span></div>
            <button type="button" class="pill-btn primary" data-chat-launch="concept:AGT-5017">✦ AGT-5017 Team-Chat im Dock öffnen</button>
          </div>
          <div class="panel-body" style="display:flex;flex-direction:column;gap:8px">
            <div class="doc-reader-row"><span><strong>1. @name Routing:</strong> Tippe oder klicke <code>@security</code>, <code>@cost</code>, <code>@quality</code>, <code>@design</code> → Antwort wechselt inkl. <code>⇄ Übergabe</code>-Marke.</span><span class="badge ok">Live im Dock</span></div>
            <div class="doc-reader-row"><span><strong>2. Zweitmeinung (09.12.):</strong> Klicke <code>⚖ Zweitmeinung</code> → <em>Second opinion</em> antwortet unabhängig im selben Thread.</span><span class="badge ok">Live im Dock</span></div>
            <div class="doc-reader-row"><span><strong>3. Gedächtnis &amp; Rechte:</strong> Jeder Turn zeigt gelesenes/geschriebenes Gedächtnis; über <code>🔐 Rechte</code> vergibst oder entziehst du Rechte sofort.</span><span class="badge ok">Live im Dock</span></div>
          </div>
        </section>
      ` : `
        <section class="panel">
          <div class="panel-head"><h2 class="panel-title">Konzept-Pipeline &amp; Token-Verbrauch (AGT-5017)</h2><span class="panel-sub">Eingangsprüfung ✓ → Konzept-Ausarbeitung → TTFT-Messung → Ruhiges Konzept-TODO</span></div>
          <div class="panel-body">
            <table class="data-table">
              <thead><tr><th>Phase / Schritt</th><th>Typ</th><th>Modell / Basis</th><th>Dauer</th><th class="r">Tokens</th><th class="r">Kosten</th></tr></thead>
              <tbody>
                <tr><td><strong>1. Eingangsprüfung &amp; Scope-Check</strong></td><td><span class="badge ok">Passed</span></td><td class="mono">deterministic</td><td class="mono">4s</td><td class="r mono">0</td><td class="r mono">\$0.00</td></tr>
                <tr><td><strong>2. Konzept-Synthese (docs/team-member-chat/)</strong></td><td><span class="badge info">Active 4/5</span></td><td class="mono">opus-4.6 (high)</td><td class="mono">3m 48s</td><td class="r mono">162k</td><td class="r mono">\$1.24</td></tr>
                <tr><td><strong>3. TTFT Session-Benchmark (Claude/Codex/agy)</strong></td><td><span class="badge ok">Measured</span></td><td class="mono">claude-4.5-sonnet</td><td class="mono">42s</td><td class="r mono">32k</td><td class="r mono">\$0.18</td></tr>
                <tr><td><strong>4. Dein Konzept-TODO (Konzept-Review Lane)</strong></td><td><span class="badge neutral">Ruhig · kein Alarm</span></td><td class="mono">Owner</td><td class="mono">—</td><td class="r mono">—</td><td class="r mono">—</td></tr>
              </tbody>
            </table>
          </div>
        </section>
      `}
    `;
  }

  function bind(viewRoot, t, D, render) {
    viewRoot.querySelectorAll('[data-cw-tab]').forEach(b => b.addEventListener('click', () => { cwState.tab = b.dataset.cwTab; render(); }));
    viewRoot.querySelectorAll('[data-cw-stage]').forEach(b => b.addEventListener('click', () => {
      moveConceptStage(b.dataset.cwStage, D);
      render();
    }));
    viewRoot.querySelectorAll('[data-cw-blk]').forEach(b => b.addEventListener('click', () => {
      const [id, st] = b.dataset.cwBlk.split(':');
      cwState.blockStatus[id] = cwState.blockStatus[id] === st ? 'open' : st;
      render();
    }));
    viewRoot.querySelectorAll('[data-cw-dec55]').forEach(b => b.addEventListener('click', () => {
      cwState.dec55 = b.dataset.cwDec55;
      cwState.dec55By = 'Owner (überschrieben ✓)';
      render();
    }));
    viewRoot.querySelectorAll('[data-cw-dec56]').forEach(b => b.addEventListener('click', () => {
      cwState.dec56 = b.dataset.cwDec56;
      cwState.dec56By = 'Owner (überschrieben ✓)';
      render();
    }));
    viewRoot.querySelectorAll('[data-cw-autonomy]').forEach(b => b.addEventListener('click', () => {
      cwState.autonomyMode = b.dataset.cwAutonomy;
      if (cwState.autonomyMode === 'team-chef') {
        if (!cwState.dec55) { cwState.dec55 = 'confirm-card'; cwState.dec55By = 'Chief of staff @ v3 (autonom)'; }
        if (!cwState.dec56) { cwState.dec56 = 'hybrid'; cwState.dec56By = 'Chief of staff @ v3 (autonom)'; }
      }
      render();
    }));
    viewRoot.querySelector('[data-cw-ack]')?.addEventListener('click', () => {
      cwState.ownerAck = !cwState.ownerAck;
      render();
    });
    viewRoot.querySelector('[data-cw-veto-toggle]')?.addEventListener('click', () => {
      cwState.vetoOpen = !cwState.vetoOpen;
      render();
    });
    const vetoForm = viewRoot.querySelector('#cwVetoForm');
    if (vetoForm) vetoForm.addEventListener('submit', e => {
      e.preventDefault();
      const inp = document.getElementById('cwVetoInput');
      const txt = inp?.value.trim();
      if (!txt) return;
      cwState.vetoNotes.push(txt);
      cwState.vetoOpen = false;
      render();
    });
    viewRoot.querySelectorAll('[data-cw-doc]').forEach(b => b.addEventListener('click', () => { cwState.selectedDocIdx = parseInt(b.dataset.cwDoc, 10) || 0; render(); }));
    const f = viewRoot.querySelector('#cwDocCommentForm');
    if (f) f.addEventListener('submit', e => {
      e.preventDefault();
      const inp = document.getElementById('cwDocCommentInput');
      const txt = inp?.value.trim();
      if (!txt) return;
      const ch = DOC_CHAPTERS[cwState.selectedDocIdx] || DOC_CHAPTERS[0];
      cwState.docComments[ch.file] = [...(cwState.docComments[ch.file] || []), txt];
      render();
    });
    const appBtn = viewRoot.querySelector('#cwApproveSpawnBtn');
    if (appBtn) appBtn.addEventListener('click', () => {
      spawnFollowUpCards(D);
      render();
    });
    viewRoot.querySelectorAll('[data-cw-open-preview]').forEach(b => b.addEventListener('click', () => {
      cwState.tab = 'preview';
      cwState.compareMode = b.dataset.cwOpenPreview === 'compare';
      cwState.previewIdx = 0;
      cwState.compareRightIdx = 1;
      render();
    }));
    viewRoot.querySelectorAll('[data-cw-prev-idx]').forEach(b => b.addEventListener('click', () => {
      cwState.previewIdx = parseInt(b.dataset.cwPrevIdx, 10) || 0;
      render();
    }));
    viewRoot.querySelectorAll('[data-cw-compare]').forEach(b => b.addEventListener('click', () => {
      cwState.compareMode = b.dataset.cwCompare === '1';
      render();
    }));
    viewRoot.querySelector('[data-cw-left-sel]')?.addEventListener('change', e => {
      cwState.previewIdx = parseInt(e.target.value, 10) || 0;
      render();
    });
    viewRoot.querySelector('[data-cw-right-sel]')?.addEventListener('change', e => {
      cwState.compareRightIdx = parseInt(e.target.value, 10) || 0;
      render();
    });
    viewRoot.querySelectorAll('[data-cw-vp]').forEach(b => b.addEventListener('click', () => {
      cwState.viewport = b.dataset.cwVp;
      render();
    }));
    viewRoot.querySelector('[data-cw-height]')?.addEventListener('click', () => {
      cwState.iframeHeight = cwState.iframeHeight === 540 ? 720 : 540;
      render();
    });
    viewRoot.querySelectorAll('[data-cw-src-toggle]').forEach(b => b.addEventListener('click', () => {
      cwState.showSource = !cwState.showSource;
      render();
    }));
    viewRoot.querySelectorAll('[data-cw-add-toggle]').forEach(b => b.addEventListener('click', () => {
      cwState.customFormOpen = !cwState.customFormOpen;
      render();
    }));
    viewRoot.querySelectorAll('[data-cw-reload]').forEach(b => b.addEventListener('click', () => {
      cwState.reloadNonce += 1;
      render();
    }));
    viewRoot.querySelectorAll('[data-cw-maximize]').forEach(b => b.addEventListener('click', () => {
      cwState.maximized = !cwState.maximized;
      render();
    }));
    viewRoot.querySelectorAll('[data-cw-pane-max]').forEach(b => b.addEventListener('click', () => {
      const idx = parseInt(b.dataset.cwPaneMax, 10) || 0;
      if (cwState.maximized) {
        cwState.maximized = false;
      } else {
        cwState.maximized = true;
        cwState.compareMode = false;
        cwState.previewIdx = idx;
      }
      render();
    }));
    viewRoot.querySelectorAll('[data-cw-toggle-chat]').forEach(b => b.addEventListener('click', () => {
      const ac = window.STUDIO_AGENT_CHAT;
      if (!ac) return;
      if (ac.isDockOpen()) ac.toggleDock(render);
      else ac.openForContext(`concept:${t.key}`, D, window.__STUDIO_STATE_REF || {}, render);
    }));
    viewRoot.querySelectorAll('[data-cw-open-tab]').forEach(b => b.addEventListener('click', () => {
      const idx = parseInt(b.dataset.cwOpenTab, 10) || 0;
      const list = [...(Array.isArray(t.htmlPreviews) ? t.htmlPreviews : []), ...cwState.customPreviews];
      const item = list[idx];
      if (!item) return;
      if (item.mode === 'url' && item.url) {
        window.open(item.url, '_blank', 'noopener');
      } else {
        const html = buildPreviewHtml(item.generator, document.documentElement.getAttribute('data-theme') || 'light', item.customHtml);
        const blob = new Blob([html], { type: 'text/html' });
        const blobUrl = URL.createObjectURL(blob);
        window.open(blobUrl, '_blank', 'noopener');
      }
    }));
    const customForm = viewRoot.querySelector('#cwCustomPreviewForm');
    if (customForm) customForm.addEventListener('submit', e => {
      e.preventDefault();
      const title = (document.getElementById('cwCustomTitle')?.value || '').trim() || 'Eigenes HTML / URL Artefakt';
      const val = (document.getElementById('cwCustomInput')?.value || '').trim();
      if (!val) return;
      const isHtml = val.includes('<');
      cwState.customPreviews.push(isHtml
        ? { id: 'custom-' + Date.now(), title, file: 'inline-snippet.html', kind: 'Snippet', mode: 'srcdoc', generator: 'custom', customHtml: val }
        : { id: 'custom-' + Date.now(), title, file: val, kind: 'Live-URL', mode: 'url', url: val });
      const total = (Array.isArray(t.htmlPreviews) ? t.htmlPreviews.length : 0) + cwState.customPreviews.length;
      cwState.previewIdx = Math.max(0, total - 1);
      cwState.customFormOpen = false;
      render();
    });
  }

  window.STUDIO_CONCEPT_WORKBENCH = {
    render,
    bind,
    getStageMeta,
  };
})();
