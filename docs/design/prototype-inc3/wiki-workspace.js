// ============================================================================
// Agent Studio — Inc 2 Production-Near 3-Pane Interactive Wiki Workspace
// Features: Collapsible docs/ folder tree, full-text search & class filter,
// rich multi-section Markdown articles (headings, tables, code blocks, callouts,
// checklists, clickable [[Wiki-Links]]), live Edit + Save as vN+1 versioning,
// + New Page creation, Folder Index view, right-hand "On this page" TOC,
// Readership tracking, and Backlinks.
// ============================================================================
(function () {
  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  // Rich Markdown articles for key Wiki pages (supplementing docs from documentsInc2 + handbook pages)
  const RICH_ARTICLES = {
    'WIKI-START': {
      key: 'WIKI-START', kind: 'Guide', folder: 'docs', path: 'docs/START-HERE.md',
      title: 'Agent Studio Engineering Handbook — Start Here',
      ver: 'v5', owner: 'Morgan (Lead)', updated: 'Today 09:00',
      summary: 'Entry point for operators and team members: architecture, governance, CLI workflows, and quality gates.',
      markdown: `## Welcome to Agent Studio Wiki
This Wiki is the canonical, versioned knowledge base for **Studio Engineering** across all **13 active projects** (\`141\` repository docs + \`1\` unfiled + \`9\` external = \`151\` total).

> **Version-Pinning Principle:** Every Wiki page carries an immutable revision (\`vN\`). Decisions, autonomous role charters, and executing Task Cards pin the exact revision they read.

## Essential Reading Paths
| Topic | Canonical Page | Owner | Revision |
| :--- | :--- | :--- | :--- |
| Team hierarchy & Organisation remit | [[AGT-W3473]] | Morgan (Lead) | \`v4\` |
| Operator CLI & terminal sessions | [[AGT-W3466]] | Mara (Architecture lead) | \`v3\` |
| Container-default execution & worktrees | [[AGT-W6]] | Owner | \`v3\` |
| Style-Guide Hard Rules (R1–R9) | [[AGT-W21]] | Avery (Design lead) | \`v4\` |
| Population journey bottlenecks (N=684) | [[AGT-W3480]] | Ellis (Organisation) | \`v2\` |

## Daily Operator Checklist
- [x] Inspect **Change Monitor** for version drift or trade-off alerts (\`CH-AGT-28\`)
- [x] Triage **Escalated** cards on Taskboard and unblock pending Decisions
- [ ] Re-brief stale team member readers when a canonical Guide or Plan increments version

## Quick CLI Reference
\`\`\`bash
# Query active working set and escalated cards
studio-op board list --lane escalated --json

# Inspect release gate hold and attached receipts
studio-op task inspect AGT-4966 --receipts
\`\`\``,
    },
    'WIKI-OPS-RUNBOOK': {
      key: 'WIKI-OPS-RUNBOOK', kind: 'Guide', folder: 'docs/operations', path: 'docs/operations/incident-runbook.md',
      title: 'Production Gate & Runner Timeout Incident Runbook',
      ver: 'v3', owner: 'Quinn (Quality lead)', updated: '3h ago',
      summary: 'Step-by-step recovery guide when remote verification runners hit wall-clock limits or container mount errors.',
      markdown: `## When to Trigger This Runbook
Use this runbook whenever a card enters **Escalated** with a \`Timed out\` or \`SELinux mount error\` receipt (see active example: \`AGT-4966\` and \`AGT-4408\`).

## Step 1 — Inspect the Runner & Lock Trace
1. Open the card's **Task Detail → Protocol & Runs → CLI Log** pane.
2. Confirm whether the failure occurred during **unit tests**, **PostgreSQL fixture teardown**, or **container worktree mount**.
3. Check [[AGT-W3476]] for the canonical remote executor timeout budgets.

\`\`\`bash
studio-op runner logs runner-01 --task AGT-4966 --tail 120
\`\`\`

## Step 2 — Apply Safe Mitigation
| Failure Pattern | Immediate Action | Follow-up Owner |
| :--- | :--- | :--- |
| Postgres schema teardown lock | Clear Npgsql pool & split verification shards | Mara (Architecture lead) |
| Codex weekly quota >= 85% | Verify automatic Claude fallback ([[AGT-W3477]]) | Noa (Cost) |
| SELinux volume mount rejection | Switch host profile to \`container-default\` ([[AGT-W6]]) | Mara (Architecture lead) |

## Post-Incident Verification
- [x] Attach clean verification receipt from \`review-executor-01\`
- [ ] Record causal note in **Change Monitor** if a prompt or guardrail changed`,
    },
    'WIKI-OPS-RELEASE': {
      key: 'WIKI-OPS-RELEASE', kind: 'Guide', folder: 'docs/operations', path: 'docs/operations/release-gate-checklist.md',
      title: 'Release Gate Promotion & Visual Proof Checklist',
      ver: 'v2', owner: 'Quinn (Quality lead)', updated: 'Yesterday',
      summary: 'Mandatory checks enforced by Quinn @ v6 (CH-AGT-28) before promoting integration commits to production.',
      markdown: `## Release Gate Policy (Quinn @ v6)
Following **CH-AGT-28**, automated unit-test passes alone no longer auto-approve UI-facing cards. Every promotion requires verifiable runtime & visual proof.

> **Trade-off Monitored by Ellis (Organisation):** Escaped regressions fell **-80%** (10 → 2/wk), while Human Review queue wait rose **+47%**. See empirical breakdown in [[AGT-W3480]].

## Mandatory Promotion Gates
- [x] Remote build succeeds in \`Release\` configuration with 0 warnings
- [x] Unit & integration suite green with signed execution receipt
- [x] Playwright Light + Dark theme screenshots verified against [[AGT-W21]] (R1–R9)
- [x] Zero unresolved stale document/prompt version pins on the card`,
    },
    'WIKI-ARCH-VERSION': {
      key: 'WIKI-ARCH-VERSION', kind: 'Plan', folder: 'docs/architecture', path: 'docs/architecture/version-pinning-spec.md',
      title: 'Universal Artifact Versioning & Immutable Pin Specification',
      ver: 'v2', owner: 'Ellis (Organisation)', updated: 'Yesterday',
      summary: 'Defines immutable vN identifiers across Team members, Goals, Prompts/Skills, and Documents.',
      markdown: `## Why Universal Versioning Exists
Autonomous teams continuously refine their own charters, goals, prompts, and technical specs. Without immutable version pins, historical decisions become impossible to audit and side effects cannot be attributed.

## Versioned Artifact Classes
| Artifact Class | Identifier Format | Drift Detection |
| :--- | :--- | :--- |
| Team member | \`Quinn @ v6\` | Flags open cards & downstream leads |
| Goal | \`G4 @ v2\` | Correlates KPI deltas before/after |
| Prompt / Skill | \`prompt-brief-check @ v7\` | Flags runner dispatches on older prompts |
| Document / Wiki Page | \`AGT-W3473 @ v4\` | Tracks stale cards AND stale team readers |

## Related Architecture
- Board transitions & R9 invariants: [[AGT-W14]]
- Team member authority boundaries: [[AGT-W3473]]
- Model call ledger & per-decision cost attribution: [[AGT-W3474]]`,
    },
    'AGT-W3473': {
      markdown: `## 1. Purpose & Authority Boundaries
Defines the canonical team roster, hard security limits reserved for the **Human Owner**, and delegated decision authority for autonomous operations across all **13 Studio projects**.

> **Published in v4 (CH-AGT-24):** Separated **Second opinion** advisory dissent from line approval and created the dedicated **Ellis (Organisation)** role.

## 2. Team roster & remit matrix
| Team member | Version | Scope | Core authority |
| :--- | :--- | :--- | :--- |
| **Owner** | \`v2\` | Installation | Hard limits, T2 step-up, kill switch, dossier acceptance |
| **Morgan (Lead)** | \`v3\` | Installation | Cross-project priority routing & escalation triage |
| **Ellis (Organisation)** | \`v1\` | Installation | Monitors version drift & before/after impact (non-blocking) |
| **Second opinion** | \`v2\` | Installation | Independent architectural dissent without blocking hotfixes |
| **Mara (Architecture lead)** | \`v4\` | AGT | Control plane, runner boundaries & merge gates |
| **Quinn (Quality lead)** | \`v3\` | Installation | Verification coverage, visual proof & release holds |
| **Noa (Cost)** | \`v2\` | Token Economy | Quota routing guardrails & model tier efficiency |

## 3. Ellis (Organisation) Mandate
Watches every version bump across Team members, Goals, Prompts/Skills, and Documents (see [[WIKI-ARCH-VERSION]]). Publishes measured Before → After verdicts inside **Change Monitor**.

## 4. Linked Specifications
- Board lane transition rules: [[AGT-W14]]
- Container-default runner isolation: [[AGT-W6]]
- Elevated operator CLI scopes: [[AGT-W3466]]
- Token & per-decision cost ledger: [[AGT-W3474]]`,
    },
    'AGT-W21': {
      markdown: `## Hard Visual & Operational Rules (R1–R9)
These rules are mandatory for every Agent Studio interface surface and are checked automatically in \`lint:structure\` and during visual review.

| Rule | Principle | Enforcement |
| :--- | :--- | :--- |
| **R1** | Zero colored left accent stripes on cards, panels, or banners (sole exception: active sidebar nav item) | Automated CSS lint |
| **R2** | Full-bleed operational workspaces (no narrow max-width cap on boards or charts) | Layout audit |
| **R3** | Exact sum invariants across all totals, lanes, and child counts | Data reconciliation |
| **R4** | Acute signals only for acute states; settled history remains visually calm | Visual review |
| **R5** | Full Light & Dark theme parity + \`prefers-reduced-motion\` support | Playwright dual-theme |
| **R7** | Flat operational grammar; never repeat implied metadata or filler rows | Handoff card spec |
| **R8** | Keyboard-scrollable drawers & panels contain vertical scroll keys | A11y audit |
| **R9** | One canonical name and tone per lane from one single source of truth | [[AGT-W14]] |

## Verification Workflow
Every PR touching UI templates must pass Light + Dark checks under [[WIKI-OPS-RELEASE]] before Human Review acceptance.`,
    },
  };

  // Persistent Wiki Workspace State
  const wState = {
    selectedPath: 'docs/START-HERE.md', // file path or 'folder:<dir>'
    expandedFolders: {
      'docs': true,
      'docs/plans': true,
      'docs/decisions': true,
      'docs/guides': true,
      'docs/operations': true,
      'docs/architecture': true,
      'docs/research': false,
      'docs/stories': false,
      'docs/archive': false,
      'docs/web': false,
    },
    search: '',
    kindFilter: 'all',
    editing: false,
    creatingNew: false,
    showToc: true,
    customPages: [],
    editedMarkdown: {},
    bumpedVersions: {},
  };

  function buildAllWikiPages(D) {
    const docs = D.documentsInc2 || D.documents;
    const pages = [];

    // 1. Add Wiki-native handbook & operational pages
    Object.values(RICH_ARTICLES).forEach(a => {
      if (!a.path) return;
      pages.push({
        key: a.key,
        kind: a.kind,
        folder: a.folder,
        path: a.path,
        fileName: a.path.split('/').pop(),
        title: a.title,
        ver: wState.bumpedVersions[a.key] || a.ver,
        owner: a.owner,
        updated: a.updated,
        summary: a.summary,
        drift: 0,
        isDocRecord: false,
        markdown: wState.editedMarkdown[a.key] ?? a.markdown,
      });
    });

    // 2. Add all 16 repository-backed Document records into their real docs/ folders
    docs.lanes.forEach(lane => {
      lane.cards.forEach(c => {
        const p = c.path || `docs/unfiled/${c.key.toLowerCase()}.md`;
        const parts = p.split('/');
        const fileName = parts.pop();
        const folder = parts.join('/') || 'docs';
        const richOverride = RICH_ARTICLES[c.key];
        const det = D.docDetails && D.docDetails[c.key];
        const fallbackMd = det && det.sections
          ? det.sections.map(s => `## ${s.h.replace(/^\d+\.\s*/, '')}\n${s.p}`).join('\n\n') +
            `\n\n## Linked Documents & Traceability\n` +
            (det.docLinks || []).map(l => `- **${l.rel}:** [[${l.target}]] — ${l.note}`).join('\n')
          : `## Overview\n${c.summary || c.title}\n\n## Status & Ownership\n- **Document Key:** \`${c.key}\`\n- **Class:** ${c.kind}\n- **Owner:** ${c.owner || 'Owner'}\n- **Progress:** ${c.done}/${c.total} linked task cards completed\n\n## Related Entry Points\n- Handbook overview: [[WIKI-START]]\n- Team member boundaries: [[AGT-W3473]]`;

        pages.push({
          key: c.key,
          kind: c.kind,
          folder,
          path: p,
          fileName,
          title: c.title,
          ver: wState.bumpedVersions[c.key] || c.ver || 'v1',
          owner: c.owner || 'Owner',
          updated: c.updated || 'Recently',
          summary: c.summary || c.title,
          drift: c.drift || 0,
          laneTitle: lane.title,
          done: c.done,
          total: c.total,
          isDocRecord: true,
          docRef: { ...c, laneTitle: lane.title },
          markdown: wState.editedMarkdown[c.key] ?? (richOverride ? richOverride.markdown : fallbackMd),
        });
      });
    });

    // 3. Add any user-created Wiki pages
    wState.customPages.forEach(cp => {
      pages.push({
        ...cp,
        ver: wState.bumpedVersions[cp.key] || cp.ver,
        markdown: wState.editedMarkdown[cp.key] ?? cp.markdown,
      });
    });

    return pages;
  }

  // Rich Markdown parser with headings (for TOC), tables, code blocks, callouts, checklists & clickable [[Wiki-Links]]
  function parseWikiMarkdown(md, pageMap) {
    const lines = String(md || '').split('\n');
    const headings = [];
    let html = '';
    let i = 0;

    function fmtInline(str) {
      let s = esc(str);
      // Clickable [[KEY]] wiki links!
      s = s.replace(/\[\[([^\]]+)\]\]/g, (_, ref) => {
        const target = pageMap[ref.trim()];
        if (target) {
          return `<a href="#wiki" class="wk-link" data-wk-open="${esc(target.path)}" title="${esc(target.title)} (${esc(target.ver)})">${esc(target.key)} · ${esc(target.title.length > 34 ? target.title.slice(0, 33) + '…' : target.title)}</a>`;
        }
        return `<span class="wk-link broken">[[${esc(ref)}]]</span>`;
      });
      s = s.replace(/`([^`]+)`/g, '<code class="td-code">$1</code>');
      s = s.replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
      s = s.replace(/\*([^*]+)\*/g, '<em>$1</em>');
      return s;
    }

    while (i < lines.length) {
      const line = lines[i];
      const tr = line.trim();
      if (!tr) { i++; continue; }

      // Fenced code block
      if (tr.startsWith('```')) {
        const codeLines = [];
        i++;
        while (i < lines.length && !lines[i].trim().startsWith('```')) {
          codeLines.push(lines[i]);
          i++;
        }
        i++;
        html += `<pre class="wk-code">${esc(codeLines.join('\n'))}</pre>`;
        continue;
      }

      // Headings
      if (tr.startsWith('## ')) {
        const text = tr.slice(3).trim();
        const id = 'wk-sec-' + headings.length;
        headings.push({ id, text, level: 2 });
        html += `<h2 id="${id}" class="wk-h2">${fmtInline(text)}</h2>`;
        i++; continue;
      }
      if (tr.startsWith('### ')) {
        const text = tr.slice(4).trim();
        const id = 'wk-sec-' + headings.length;
        headings.push({ id, text, level: 3 });
        html += `<h3 id="${id}" class="wk-h3">${fmtInline(text)}</h3>`;
        i++; continue;
      }

      // Blockquote / Callout
      if (tr.startsWith('> ')) {
        const qLines = [];
        while (i < lines.length && lines[i].trim().startsWith('> ')) {
          qLines.push(lines[i].trim().slice(2));
          i++;
        }
        html += `<div class="wk-callout">${qLines.map(fmtInline).join('<br>')}</div>`;
        continue;
      }

      // Markdown Table
      if (tr.startsWith('|') && i + 1 < lines.length && lines[i + 1].trim().startsWith('|') && lines[i + 1].includes('---')) {
        const headers = tr.split('|').slice(1, -1).map(c => c.trim());
        i += 2;
        const rows = [];
        while (i < lines.length && lines[i].trim().startsWith('|')) {
          rows.push(lines[i].trim().split('|').slice(1, -1).map(c => c.trim()));
          i++;
        }
        html += `
          <div class="wk-table-wrap">
            <table class="data-table">
              <thead><tr>${headers.map(h => `<th>${fmtInline(h)}</th>`).join('')}</tr></thead>
              <tbody>${rows.map(r => `<tr>${r.map(c => `<td>${fmtInline(c)}</td>`).join('')}</tr>`).join('')}</tbody>
            </table>
          </div>`;
        continue;
      }

      // Checklist / Bullet / Numbered list
      if (tr.startsWith('- ') || /^\d+\.\s/.test(tr)) {
        const items = [];
        while (i < lines.length && (lines[i].trim().startsWith('- ') || /^\d+\.\s/.test(lines[i].trim()))) {
          const lt = lines[i].trim();
          if (lt.startsWith('- [x] ') || lt.startsWith('- [ ] ')) {
            const done = lt.startsWith('- [x] ');
            items.push(`<li class="td-chk ${done ? 'done' : ''}"><span>${done ? '☑' : '☐'}</span><span>${fmtInline(lt.slice(6))}</span></li>`);
          } else {
            items.push(`<li>${fmtInline(lt.replace(/^(-\s|\d+\.\s)/, ''))}</li>`);
          }
          i++;
        }
        html += `<ul class="wk-list">${items.join('')}</ul>`;
        continue;
      }

      // Regular paragraph
      html += `<p class="wk-p">${fmtInline(tr)}</p>`;
      i++;
    }

    return { html, headings };
  }

  function renderWikiWorkspace(D, state, getDocDetail) {
    const allPages = buildAllWikiPages(D);
    const pageMap = Object.fromEntries(allPages.map(p => [p.key, p]));
    const pathMap = Object.fromEntries(allPages.map(p => [p.path, p]));
    const q = (wState.search || '').trim().toLowerCase();

    const matched = allPages.filter(p => {
      if (wState.kindFilter !== 'all' && p.kind !== wState.kindFilter) return false;
      if (q) {
        const hay = `${p.key} ${p.title} ${p.path} ${p.owner} ${p.summary} ${p.markdown}`.toLowerCase();
        if (!hay.includes(q)) return false;
      }
      return true;
    });

    // Group matched pages by folder
    const folderOrder = ['docs', 'docs/plans', 'docs/decisions', 'docs/guides', 'docs/operations', 'docs/architecture', 'docs/research', 'docs/stories', 'docs/web', 'docs/archive'];
    const folders = {};
    folderOrder.forEach(f => { folders[f] = []; });
    matched.forEach(p => {
      if (!folders[p.folder]) folders[p.folder] = [];
      folders[p.folder].push(p);
    });

    const isFolderView = wState.selectedPath.startsWith('folder:');
    const activeFolder = isFolderView ? wState.selectedPath.slice(7) : null;
    const activePage = !isFolderView ? (pathMap[wState.selectedPath] || matched[0] || allPages[0]) : null;

    // Backlinks: other pages that link [[activePage.key]] or share docDetail links
    const backlinks = activePage ? allPages.filter(p => p.key !== activePage.key && p.markdown.includes(`[[${activePage.key}]]`)) : [];
    const docDetail = activePage && activePage.docRef ? getDocDetail(activePage.docRef) : null;
    const parsed = activePage ? parseWikiMarkdown(activePage.markdown, pageMap) : { html: '', headings: [] };

    const kindDot = k => ({ Plan: '#3b63d6', Decision: '#b05c0d', Research: '#7c3aed', Guide: '#0d9488', Story: '#1d7a46', Unclassified: '#94a3b8' }[k] || '#64748b');

    // Breadcrumb segments
    const crumbs = isFolderView
      ? activeFolder.split('/')
      : (activePage ? activePage.path.split('/') : ['docs']);

    return `
      <!-- Compact 1-Row Wiki Top Bar -->
      <header class="wk-topbar">
        <nav class="wk-crumbs" aria-label="Wiki breadcrumb">
          ${crumbs.map((seg, idx) => {
            const isLast = idx === crumbs.length - 1;
            const folderPath = crumbs.slice(0, idx + 1).join('/');
            return `${idx > 0 ? '<span class="dim">/</span>' : ''}${isLast
              ? `<strong style="color:var(--fg-strong)">${esc(seg)}</strong>`
              : `<button type="button" class="wk-crumb-btn" data-wk-folder="${esc(folderPath)}">${esc(seg)}</button>`}`;
          }).join('')}
        </nav>

        <div class="wk-topbar-actions">
          <div class="doc-search-wrap" style="width:230px">
            <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/></svg>
            <input type="search" id="wkSearchInput" class="doc-search-input" value="${esc(wState.search)}" placeholder="Search wiki pages &amp; text…" aria-label="Search wiki">
            ${wState.search ? `<button type="button" class="doc-search-clear" id="wkSearchClear">×</button>` : ''}
          </div>
          <select class="ja-select" id="wkKindSelect" aria-label="Filter wiki class" style="height:27px">
            <option value="all" ${wState.kindFilter === 'all' ? 'selected' : ''}>All classes (${allPages.length})</option>
            ${['Plan', 'Decision', 'Guide', 'Research', 'Story', 'Unclassified'].map(k => `<option value="${k}" ${wState.kindFilter === k ? 'selected' : ''}>${k}</option>`).join('')}
          </select>
          <button type="button" class="pill-btn" data-wk-new="1" style="height:27px;font-size:11.5px">+ New page</button>
          ${activePage ? `
            <button type="button" class="pill-btn ${wState.editing ? 'primary' : ''}" data-wk-edit="1" style="height:27px;font-size:11.5px">${wState.editing ? 'Preview' : 'Edit page'}</button>
            ${activePage.isDocRecord ? `<a href="#documents/${esc(activePage.key)}" class="pill-btn" style="height:27px;font-size:11.5px;text-decoration:none">Doc record →</a>` : ''}
          ` : ''}
        </div>
      </header>

      <!-- 3-Pane Wiki Workspace (Left Tree | Center Reader/Editor | Right TOC & Governance) -->
      <div class="wk-shell ${wState.showToc && activePage && !wState.creatingNew ? 'with-toc' : ''}">
        <!-- Left Pane: Hierarchical docs/ Folder Tree -->
        <aside class="wk-tree-pane" aria-label="Wiki folder tree">
          <div class="wk-tree-head">
            <span>docs/ Tree</span>
            <span class="mono dim">${matched.length} pages</span>
          </div>
          <div class="wk-tree-scroll">
            ${Object.entries(folders).filter(([, list]) => list.length > 0).map(([dir, list]) => {
              const isRoot = dir === 'docs';
              const isOpen = isRoot || !!q || wState.expandedFolders[dir] !== false;
              const shortDir = isRoot ? 'docs (Root)' : dir.replace(/^docs\//, '');
              const isFolderSel = isFolderView && activeFolder === dir;
              return `
                <div class="wk-folder-group">
                  <div class="wk-folder-row ${isFolderSel ? 'active' : ''}">
                    <button type="button" class="wk-caret" data-wk-toggle-dir="${esc(dir)}" aria-label="Toggle folder">${isOpen ? '▾' : '▸'}</button>
                    <button type="button" class="wk-folder-btn" data-wk-folder="${esc(dir)}">
                      <span class="wk-folder-name">${esc(shortDir)}</span>
                      <span class="mono dim" style="font-size:10.5px">${list.length}</span>
                    </button>
                  </div>
                  ${isOpen ? `
                    <div class="wk-folder-files">
                      ${list.map(p => `
                        <button type="button" class="wk-file-btn ${activePage && activePage.path === p.path ? 'active' : ''}" data-wk-open="${esc(p.path)}" title="${esc(p.title)}">
                          <span class="doc-type-dot" style="background:${kindDot(p.kind)}"></span>
                          <span class="wk-file-label">${esc(p.title)}</span>
                          <span class="mono dim" style="font-size:9.5px;flex-shrink:0">${esc(p.ver)}</span>
                        </button>
                      `).join('')}
                    </div>
                  ` : ''}
                </div>`;
            }).join('')}
          </div>
          <div class="wk-tree-foot mono dim">
            141 in docs/ · 1 unfiled · 9 external = 151
          </div>
        </aside>

        <!-- Center Pane: Article Reader, Live Markdown Editor, Folder Index, or New Page Creator -->
        <article class="wk-article-pane">
          ${wState.creatingNew ? `
            <div class="wk-new-form">
              <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:12px">
                <h1 class="page-title" style="font-size:18px;margin:0">Create new Wiki page</h1>
                <button type="button" class="pill-btn" data-wk-cancel-new="1">Cancel</button>
              </div>
              <form id="wkNewPageForm" style="display:flex;flex-direction:column;gap:10px">
                <div style="display:grid;grid-template-columns:1fr 1fr;gap:10px">
                  <label style="font-size:12px;display:flex;flex-direction:column;gap:4px">
                    <span class="ja-filter-lbl">Folder</span>
                    <select class="ja-select" id="wkNewFolder" style="height:32px">
                      ${['docs/plans', 'docs/decisions', 'docs/guides', 'docs/operations', 'docs/architecture', 'docs/research', 'docs/stories'].map(f => `<option value="${f}">${f}/</option>`).join('')}
                    </select>
                  </label>
                  <label style="font-size:12px;display:flex;flex-direction:column;gap:4px">
                    <span class="ja-filter-lbl">Document Class</span>
                    <select class="ja-select" id="wkNewKind" style="height:32px">
                      ${['Guide', 'Plan', 'Decision', 'Research', 'Story'].map(k => `<option value="${k}">${k}</option>`).join('')}
                    </select>
                  </label>
                </div>
                <label style="font-size:12px;display:flex;flex-direction:column;gap:4px">
                  <span class="ja-filter-lbl">Page Title</span>
                  <input id="wkNewTitle" class="doc-search-input" style="padding-left:10px;height:32px" placeholder="e.g. Multi-Agent Escalation Playbook" required>
                </label>
                <label style="font-size:12px;display:flex;flex-direction:column;gap:4px">
                  <span class="ja-filter-lbl">Markdown Content (supports [[AGT-W3473]] wiki-links, tables &amp; code blocks)</span>
                  <textarea id="wkNewBody" class="td-md-editor" rows="12">## Purpose\nDescribe the operational rule or specification here.\n\n## Related Pages\n- [[WIKI-START]]\n- [[AGT-W3473]]</textarea>
                </label>
                <div style="display:flex;justify-content:flex-end;gap:8px">
                  <button type="button" class="pill-btn" data-wk-cancel-new="1">Cancel</button>
                  <button type="submit" class="pill-btn primary">Publish as v1</button>
                </div>
              </form>
            </div>
          ` : isFolderView ? `
            <div style="margin-bottom:14px">
              <div class="mono dim" style="font-size:11.5px;margin-bottom:4px">FOLDER INDEX</div>
              <h1 class="page-title" style="font-size:21px;margin:0 0 4px">${esc(activeFolder)}/</h1>
              <span class="dim" style="font-size:12.5px">${(folders[activeFolder] || []).length} versioned page(s) in this directory</span>
            </div>
            <div style="display:grid;grid-template-columns:repeat(auto-fill, minmax(260px, 1fr));gap:10px">
              ${(folders[activeFolder] || []).map(p => `
                <article class="doc-card" data-wk-open="${esc(p.path)}" style="cursor:pointer">
                  <div class="doc-card-head">
                    <span style="display:inline-flex;align-items:center;gap:5px">
                      <span class="mono" style="font-size:11px;font-weight:700;color:var(--accent-strong)">${esc(p.key)}</span>
                      <span class="doc-kind-chip ${p.kind.toLowerCase()}">${esc(p.kind)}</span>
                    </span>
                    <span class="ver-chip current">${esc(p.ver)}</span>
                  </div>
                  <h3 class="doc-title" style="margin:4px 0">${esc(p.title)}</h3>
                  <p class="dim" style="font-size:12px;margin:0 0 6px;line-height:1.4">${esc(p.summary)}</p>
                  <div class="doc-card-meta"><span>${esc(p.owner)}</span><span class="mono">${esc(p.fileName)}</span></div>
                </article>
              `).join('')}
            </div>
          ` : activePage ? `
            <div class="wk-article-head">
              <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;margin-bottom:6px">
                <span class="mono" style="font-size:12px;font-weight:700;color:var(--accent-strong)">${esc(activePage.key)}</span>
                <span class="doc-kind-chip ${activePage.kind.toLowerCase()}">${esc(activePage.kind)}</span>
                <span class="ver-chip ${activePage.drift > 0 ? 'stale' : 'current'}">${esc(activePage.ver)}${activePage.drift > 0 ? ' · ' + activePage.drift + ' card drift' : ''}</span>
                ${activePage.laneTitle ? `<span class="badge neutral">${esc(activePage.laneTitle)}</span>` : ''}
                <span class="dim" style="font-size:11.5px;margin-left:auto">Owner: <strong style="color:var(--fg-strong)">${esc(activePage.owner)}</strong> · Updated ${esc(activePage.updated)}</span>
              </div>
              <h1 class="wk-title">${esc(activePage.title)}</h1>
              <p class="wk-lead">${esc(activePage.summary)}</p>
            </div>

            ${wState.editing ? `
              <div style="display:flex;flex-direction:column;gap:8px">
                <div style="display:flex;justify-content:space-between;align-items:center;font-size:12px">
                  <span class="dim">Editing <code class="td-code">${esc(activePage.path)}</code> · Saving publishes immutable next version</span>
                  <div style="display:flex;gap:6px">
                    <button type="button" class="pill-btn" data-wk-edit="1">Cancel</button>
                    <button type="button" class="pill-btn primary" data-wk-save="${esc(activePage.key)}">Save as v${parseInt(String(activePage.ver).replace(/\D/g, ''), 10) + 1}</button>
                  </div>
                </div>
                <textarea id="wkEditorTextarea" class="td-md-editor" rows="20">${esc(activePage.markdown)}</textarea>
              </div>
            ` : `
              <div class="wk-prose">${parsed.html}</div>

              ${backlinks.length || (docDetail && docDetail.docLinks.length) ? `
                <section class="wk-backlinks">
                  <h3 class="drawer-section-title" style="margin-bottom:8px">Backlinks &amp; Connected Wiki Pages</h3>
                  <div style="display:grid;grid-template-columns:repeat(auto-fill, minmax(220px, 1fr));gap:8px">
                    ${backlinks.map(bp => `
                      <a href="#wiki" class="doc-rel-item" data-wk-open="${esc(bp.path)}">
                        <div style="min-width:0">
                          <div style="font-size:10.5px"><span class="badge neutral" style="height:16px;font-size:9.5px">← Backlink</span> <span class="mono" style="color:var(--accent-strong);font-weight:700">${esc(bp.key)}</span></div>
                          <div style="font-size:12px;font-weight:600;color:var(--fg-strong);margin-top:2px">${esc(bp.title)}</div>
                        </div>
                      </a>
                    `).join('')}
                    ${(docDetail ? docDetail.docLinks : []).filter(l => !backlinks.some(b => b.key === l.target)).map(l => {
                      const tp = pageMap[l.target];
                      if (!tp) return '';
                      return `
                        <a href="#wiki" class="doc-rel-item" data-wk-open="${esc(tp.path)}">
                          <div style="min-width:0">
                            <div style="font-size:10.5px"><span class="badge info" style="height:16px;font-size:9.5px">${l.dir === 'in' ? '←' : '→'} ${esc(l.rel)}</span> <span class="mono" style="color:var(--accent-strong);font-weight:700">${esc(tp.key)}</span></div>
                            <div style="font-size:12px;font-weight:600;color:var(--fg-strong);margin-top:2px">${esc(tp.title)}</div>
                          </div>
                        </a>`;
                    }).join('')}
                  </div>
                </section>
              ` : ''}
            `}
          ` : `<div class="dim" style="padding:28px;text-align:center">No matching Wiki page. Clear search or select a page from the tree.</div>`}
        </article>

        <!-- Right Pane: On This Page TOC, Readership & Quick Lineage -->
        ${wState.showToc && activePage && !wState.creatingNew ? `
          <aside class="wk-toc-pane" aria-label="On this page and readership">
            <div>
              <h3 class="drawer-section-title">On this page</h3>
              <nav class="wk-toc-list">
                ${parsed.headings.length ? parsed.headings.map(h => `
                  <button type="button" class="wk-toc-item lv-${h.level}" data-wk-scroll="${esc(h.id)}">${esc(h.text)}</button>
                `).join('') : '<span class="dim" style="font-size:11.5px">No section headings</span>'}
              </nav>
            </div>

            ${docDetail ? `
              <div>
                <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:6px">
                  <h3 class="drawer-section-title" style="margin:0">Readership</h3>
                  <a href="#documents/${esc(activePage.key)}/readers" class="doc-detail-link">All ${docDetail.readers.length} →</a>
                </div>
                <div style="display:flex;flex-direction:column;gap:4px">
                  ${docDetail.readers.slice(0, 4).map(r => `
                    <div style="display:flex;justify-content:space-between;align-items:center;font-size:11.5px;gap:4px">
                      <span style="white-space:nowrap;overflow:hidden;text-overflow:ellipsis">${esc(r.actor)}</span>
                      <span class="badge ${r.current ? 'ok' : 'warn'}" style="height:17px;font-size:10px">${esc(r.readVer)}${r.current ? ' ✓' : '!'}</span>
                    </div>
                  `).join('')}
                </div>
                ${docDetail.ownerNeedsRead ? `<button type="button" class="pill-btn primary" data-ack-doc="${esc(activePage.key)}" style="width:100%;margin-top:7px;height:25px;font-size:11px">Mark ${esc(activePage.ver)} read</button>` : ''}
              </div>
            ` : `
              <div>
                <h3 class="drawer-section-title">Page Metadata</h3>
                <div class="dim" style="font-size:11.5px;display:flex;flex-direction:column;gap:4px">
                  <div><strong>Revision:</strong> <span class="mono">${esc(activePage.ver)}</span></div>
                  <div><strong>Owner:</strong> ${esc(activePage.owner)}</div>
                  <div><strong>File:</strong> <span class="mono">${esc(activePage.fileName)}</span></div>
                </div>
              </div>
            `}

            ${activePage.isDocRecord ? `
              <div style="display:flex;flex-direction:column;gap:5px">
                <a href="#documents/${esc(activePage.key)}/relations" class="pill-btn" style="height:26px;font-size:11.5px;text-decoration:none;justify-content:center">Relationship Graph →</a>
                <a href="#documents/${esc(activePage.key)}/history" class="pill-btn" style="height:26px;font-size:11.5px;text-decoration:none;justify-content:center">Version History →</a>
              </div>
            ` : ''}
          </aside>
        ` : ''}
      </div>
    `;
  }

  function bindWikiWorkspace(viewRoot, D, render) {
    const inp = viewRoot.querySelector('#wkSearchInput');
    if (inp) {
      inp.addEventListener('input', e => {
        const pos = e.target.selectionStart;
        wState.search = e.target.value;
        render();
        const next = document.getElementById('wkSearchInput');
        if (next) { next.focus(); if (pos != null) next.setSelectionRange(pos, pos); }
      });
    }
    viewRoot.querySelector('#wkSearchClear')?.addEventListener('click', () => { wState.search = ''; render(); });
    viewRoot.querySelector('#wkKindSelect')?.addEventListener('change', e => { wState.kindFilter = e.target.value; render(); });

    viewRoot.querySelectorAll('[data-wk-toggle-dir]').forEach(b => b.addEventListener('click', () => {
      const d = b.dataset.wkToggleDir;
      wState.expandedFolders[d] = wState.expandedFolders[d] === false ? true : false;
      render();
    }));
    viewRoot.querySelectorAll('[data-wk-folder]').forEach(b => b.addEventListener('click', () => {
      const d = b.dataset.wkFolder;
      wState.expandedFolders[d] = true;
      wState.selectedPath = 'folder:' + d;
      wState.editing = false;
      wState.creatingNew = false;
      render();
    }));
    viewRoot.querySelectorAll('[data-wk-open]').forEach(el => el.addEventListener('click', e => {
      e.preventDefault();
      wState.selectedPath = el.dataset.wkOpen;
      wState.editing = false;
      wState.creatingNew = false;
      render();
    }));
    viewRoot.querySelectorAll('[data-wk-edit]').forEach(b => b.addEventListener('click', () => {
      wState.editing = !wState.editing;
      render();
    }));
    viewRoot.querySelectorAll('[data-wk-save]').forEach(b => b.addEventListener('click', () => {
      const key = b.dataset.wkSave;
      const ta = document.getElementById('wkEditorTextarea');
      if (ta) {
        wState.editedMarkdown[key] = ta.value;
        const pages = buildAllWikiPages(D);
        const cur = pages.find(p => p.key === key);
        const curNum = parseInt(String(cur?.ver || 'v1').replace(/\D/g, ''), 10) || 1;
        wState.bumpedVersions[key] = 'v' + (curNum + 1);
      }
      wState.editing = false;
      render();
    }));
    viewRoot.querySelectorAll('[data-wk-new]').forEach(b => b.addEventListener('click', () => {
      wState.creatingNew = true;
      wState.editing = false;
      render();
    }));
    viewRoot.querySelectorAll('[data-wk-cancel-new]').forEach(b => b.addEventListener('click', () => {
      wState.creatingNew = false;
      render();
    }));
    const newForm = viewRoot.querySelector('#wkNewPageForm');
    if (newForm) {
      newForm.addEventListener('submit', e => {
        e.preventDefault();
        const folder = document.getElementById('wkNewFolder').value;
        const kind = document.getElementById('wkNewKind').value;
        const title = document.getElementById('wkNewTitle').value.trim();
        const body = document.getElementById('wkNewBody').value;
        if (!title) return;
        const slug = title.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '') || 'new-page';
        const key = 'WIKI-' + (100 + wState.customPages.length + 1);
        const path = `${folder}/${slug}.md`;
        wState.customPages.push({
          key, kind, folder, path, fileName: `${slug}.md`, title,
          ver: 'v1', owner: 'Owner', updated: 'Just now',
          summary: body.split('\n').find(l => l.trim() && !l.trim().startsWith('#')) || title,
          drift: 0, isDocRecord: false, markdown: body,
        });
        wState.expandedFolders[folder] = true;
        wState.selectedPath = path;
        wState.creatingNew = false;
        render();
      });
    }
    viewRoot.querySelectorAll('[data-wk-scroll]').forEach(b => b.addEventListener('click', () => {
      document.getElementById(b.dataset.wkScroll)?.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }));
  }

  window.STUDIO_WIKI_WORKSPACE = {
    render: renderWikiWorkspace,
    bind: bindWikiWorkspace,
  };
})();
