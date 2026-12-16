/* Agent Studio — Increment 4 (UI-Next) Complete Coverage for all 12 Remaining Studio Views
 * Eliminates all SHELL_PLACEHOLDERS so all 19 sidebar routes are rich, interactive, and R1-R9 compliant.
 */
(function (global) {
  "use strict";

  var local = {
    progressFilter: "all", // all | unread | correction
    progressSeen: { "ms-2026-12-13": true },
    progressCorrections: {},
    chatTab: "active", // active | drafts | archived
    chatSelectedId: "thr-1",
    chatRecipient: "mira",
    chatThreads: [
      {
        id: "thr-1",
        status: "active",
        title: "UI-Next Consolidation & AGT-5131 Alignment",
        memberId: "mira",
        context: "docs/ui-next-blueprint/HANDOFF.md",
        updated: "Heute · 16:40",
        messages: [
          { from: "agent", memberId: "mira", time: "16:20", text: "Inc 3 Kernwelle (AGT-5018..5028) und Parity Pass (AGT-5077..5094) sind komplett 6-completed. UI-4/UI-12 muessen nur noch mit AGT-5131 abgeglichen werden." },
          { from: "human", name: "Robert", time: "16:38", text: "Bitte alle 19 Views in Inc 4 voll ausbauen, damit keine Platzhalter uebrig bleiben." }
        ],
        proposal: { id: "PROP-41", title: "Merge AGT-5131 Decisions concept into UI-4 / UI-12", target: "Decisions Cockpit" }
      },
      {
        id: "thr-2",
        status: "active",
        title: "Quota Rebalance before 19 Dec Codex Reset",
        memberId: "theo",
        context: "AGT-5114 / SC-1",
        updated: "Heute · 15:12",
        messages: [
          { from: "agent", memberId: "theo", time: "15:12", text: "Codex hat 86% freie Wochen-Kapazitaet. 6 Ready-Karten koennen innerhalb der Tier-Aequivalenz verschoben werden." }
        ]
      },
      {
        id: "thr-3",
        status: "drafts",
        title: "Draft: Shared Canvas Maximize Shortcut (AGT-4937)",
        memberId: "lina",
        context: "AGT-4937 / UI-2",
        updated: "Gestern · 19:05",
        messages: [
          { from: "human", name: "Robert", time: "19:05", text: "Entwurf: Vollbild-Reader und Prototype-Maximize teilen denselben Tastatur-Shortcut." }
        ]
      },
      {
        id: "thr-4",
        status: "archived",
        title: "Inc 3 Visual Review Sweep (AGT-5041)",
        memberId: "jonas",
        context: "AGT-5041",
        updated: "14 Dec · 11:30",
        messages: [
          { from: "agent", memberId: "jonas", time: "11:30", text: "Alle 87 Inc-3 Ansichten in Light/Dark/Mobile gegen R1-R9 abgenommen." }
        ]
      }
    ],
    wikiSearch: "",
    wikiSelectedId: "w-blueprint",
    goalsTab: "table", // table | board | canvas
    goalsSelectedId: "G1",
    teamTab: "chart", // chart | members | departments | roles | catalog
    teamSelectedId: "mira",
    teamModelEditOpen: false,
    instrKind: "all", // all | Prompt | Charter | Skill | AgentDoc
    instrSelectedId: "INS-01",
    settingsTab: "models", // general | models | routing | rules | skills
    billingMode: "subscription" // subscription | metered
  };

  var PROJECTS_DATA = [
    { key: "AGT", name: "Agent Studio", open: 28, ready: 5, esc: 2, rev: 6, tok7d: "14.2M", cost7d: "$11.40", ops: "Deploy 85 · Healthy", opsCls: "badge-success", focus: "UI-Next Blueprint & Quota Steward (AGT-5114)" },
    { key: "CAR", name: "Coding Agent Runner", open: 18, ready: 2, esc: 2, rev: 3, tok7d: "8.9M", cost7d: "$6.80", ops: "2 Hosts · 1 Stale Lease", opsCls: "badge-warning", focus: "agy ACP descriptor & lease recovery (AGT-4852)" },
    { key: "QS", name: "Quality Studio", open: 14, ready: 1, esc: 1, rev: 2, tok7d: "5.4M", cost7d: "$4.15", ops: "Batch Gate · Green", opsCls: "badge-success", focus: "Comparison runs & cost parity (AGT-4979)" },
    { key: "TE", name: "Token Economy", open: 11, ready: 1, esc: 0, rev: 2, tok7d: "4.1M", cost7d: "$3.05", ops: "Study Live · Deploy 85", opsCls: "badge-success", focus: "P50-P80 calibration & model ledger" },
    { key: "CAC", name: "Coding Agent Chat", open: 10, ready: 1, esc: 1, rev: 1, tok7d: "3.6M", cost7d: "$2.75", ops: "npm 0.14.2 pinned", opsCls: "badge-info", focus: "Recipient @ completion & member handovers" },
    { key: "WEB", name: "Agent Studio Website", open: 8, ready: 0, esc: 2, rev: 1, tok7d: "2.3M", cost7d: "$1.80", ops: "DEV Overlay Active", opsCls: "badge-info", focus: "Internal demo hosting & AGT-DEV rehearsal" },
    { key: "MKT", name: "Agent Studio Marketing", open: 6, ready: 0, esc: 1, rev: 0, tok7d: "1.4M", cost7d: "$1.05", ops: "Quiet", opsCls: "badge-neutral", focus: "Product positioning & pricing sheets" },
    { key: "LAB", name: "Platform UI Lab", open: 5, ready: 0, esc: 1, rev: 0, tok7d: "1.1M", cost7d: "$0.85", ops: "Prototype Inc 4", opsCls: "badge-accent", focus: "R1-R9 visual gates & component catalog" },
    { key: "RUN", name: "Runbook", open: 4, ready: 0, esc: 1, rev: 0, tok7d: "0.7M", cost7d: "$0.55", ops: "Healthy", opsCls: "badge-success", focus: "Operator drills & restart continuity" },
    { key: "PW", name: "Playwright Test", open: 3, ready: 0, esc: 1, rev: 0, tok7d: "0.5M", cost7d: "$0.40", ops: "677 Specs", opsCls: "badge-neutral", focus: "Visual regression fixtures" }
  ];

  var MILESTONES_DATA = [
    {
      id: "ms-2026-12-16",
      date: "16 Dec 2026",
      title: "Increment 4: UI-Next Blueprint & 19-View Consolidation",
      authorId: "lina",
      cards: ["UI-1..UI-12", "AGT-5131"],
      locDelta: "+3,180 / -420 LOC",
      screens: "19/19 Views · 0 Placeholders",
      cost: "$4.85 (Blueprint)",
      before: "12 Shell-Platzhalter, isoliertes Scratch-Paket ohne Live-Abgleich zu Inc-3-Lieferungen.",
      after: "Vollstaendiger Inc-4-Prototyp mit 6 Task-Typen, Split|Table Decision-Cockpit, Pipeline/Gantt und Live-Delivery-Matrix.",
      badge: "Aktuell · Inc 4"
    },
    {
      id: "ms-2026-12-15",
      date: "15 Dec 2026",
      title: "Workspace Scope, Wiki Reading View & Steady Banners",
      authorId: "lukas",
      cards: ["AGT-5115", "AGT-5116", "AGT-5117", "AGT-5118", "AGT-5127"],
      locDelta: "+1,240 / -690 LOC",
      screens: "6 Views updated",
      cost: "$6.42",
      before: "Resource-Banner flackerten beim Polling; Workspace-Filter wirkte nur auf den Project-Picker.",
      after: "Stabile Banner bei identischem Zustand; Wiki-Leseansicht mit Outline; Instructions als eine ruhige Tabelle.",
      badge: "Geliefert"
    },
    {
      id: "ms-2026-12-14",
      date: "14 Dec 2026",
      title: "Inc 3 Parity Pass across Work, Context, Run & Insights",
      authorId: "jonas",
      cards: ["AGT-5077..AGT-5094"],
      locDelta: "+5,810 / -2,940 LOC",
      screens: "18 Views verified",
      cost: "$14.90",
      before: "Mobile Topbar ueberlappte; Board fror bei grossen Done-Spalten 15s ein.",
      after: "Bounded Board Response (20 Done-Karten), mobile Drawer-Shell, einheitliche Sub-Navigation.",
      badge: "Geliefert"
    },
    {
      id: "ms-2026-12-13",
      date: "13 Dec 2026",
      title: "Increment 3 Core Shell, Concept Review & Chronicler",
      authorId: "mira",
      cards: ["AGT-5018..AGT-5028", "AGT-5040", "AGT-5041"],
      locDelta: "+6,420 / -3,110 LOC",
      screens: "87 Captures · Pass",
      cost: "$18.30",
      before: "VS-Code-Layout mit verteilten Menues und getrennten Dossier-Entscheidungen.",
      after: "4-Gruppen-Sidebar, Tokens fuer Light & Dark, Concept-Review direkt an der Karte, Progress & Story.",
      badge: "Geliefert"
    }
  ];

  var WIKI_DOCS = [
    {
      id: "w-blueprint",
      folder: "docs/ui-next-blueprint/",
      title: "UI-Next Blueprint & Handoff (Inc 4)",
      state: "On develop",
      stateCls: "badge-blue",
      ownerId: "lina",
      updated: "16 Dec 2026",
      headings: ["1. Anti-AGT-4930-Regel", "2. 17 Entscheidungen (UI-D1..UI-D17)", "3. 3-Wellen-Plan (UI-1..UI-12)", "4. Live-Abgleich 16.12."],
      body: "Verbindliches Blueprint-Paket fuer die UI-Verbesserungsrunde gegen Live v0.9.5. Fuehrt die 6 typisierten Task-Shells, das Split|Table Decision-Cockpit mit TEAM_MEMBERS-Stepper, den In-Place Code-Explorer (ohne VS Code), die Schätz-Kalibrierung (P50-P80) und die 6 interaktiven Operator-Playbooks zusammen. Alle 19 Sidebar-Ansichten sind in Increment 4 vollstaendig abgedeckt."
    },
    {
      id: "w-hard-rules",
      folder: "docs/quality/design/",
      title: "Style Guide Hard Rules (R1-R9)",
      state: "Live",
      stateCls: "badge-success",
      ownerId: "jonas",
      updated: "15 Dec 2026",
      headings: ["R1 Left accents reserved", "R3 Counts reconcile", "R6 One primary surface per type (Neu)", "R9 Lane presentation"],
      body: "R1 verbietet farbige linke Akzentlinien auf Karten, Panels und Tabellenzeilen (Status wird ueber Hintergrund-Tint, Badge oder Dot kodiert). R3 erzwingt identische Zaehler zwischen Sidebar, Topbar und Listen. R6 schliesst die Luecke zwischen R5 und R7: genau eine Primaer-Oberflaeche je Task-Typ und eine gemeinsame Source of Truth pro Entscheidung."
    },
    {
      id: "w-frontend",
      folder: "docs/system/domains/",
      title: "Frontend Domain Map & Barrel Contract",
      state: "Live",
      stateCls: "badge-success",
      ownerId: "lukas",
      updated: "14 Dec 2026",
      headings: ["Standalone Components", "Barrel Imports (ADR-0034)", "Component Size Budgets", "Playwright E2E Gate"],
      body: "Angular 21 Standalone Components mit Signals, strikte Feature-Barrels ohne tiefe Cross-Feature-Imports, Component-Size-Limits in lint:components und verpflichtende Playwright-Verifikation in Light & Dark Theme."
    },
    {
      id: "w-studio-op",
      folder: "docs/operations/setup/",
      title: "studio-op Operator CLI & Guardrails",
      state: "Live",
      stateCls: "badge-success",
      ownerId: "max",
      updated: "13 Dec 2026",
      headings: ["Setup & Auth Status", "10 Guardrails", "Watch Loop & Runbooks", "Scoped Routing Requests"],
      body: "Operator-Sitzungen nutzen ausschliesslich studio-op. Token-Dateien werden niemals gelesen oder ausgegeben; Git-Reparaturen laufen als Karten oder Owner-freigegebene Host-Operationen, nie ueber einen Root-Shell-Eingriff."
    },
    {
      id: "w-decisions",
      folder: "docs/operations/",
      title: "Decisions Workspace Concept (AGT-5131)",
      state: "Planned",
      stateCls: "badge-warning",
      ownerId: "mira",
      updated: "16 Dec 2026",
      headings: ["Split | Table Cockpit", "Team Handover Stepper", "Standing Grants", "Sync with Concept Dossiers"],
      body: "Laufendes Konzept in 1-preparation (AGT-5131) fuer das vereinheitlichte Decision-Cockpit. Wird in UI-4 und UI-12 direkt auf den gemeinsamen Blueprint abgestimmt, um Doppelarbeit zu vermeiden."
    }
  ];

  var GOALS_DATA = [
    { id: "G1", kind: "Guardrail", title: "Zero silent token/credential exposure across all agent paths", ownerId: "viktor", rank: 1, limit: "0 leaked literals · lint + server fence", status: "Pass", cls: "badge-success", cards: 4, cost: "$2.10" },
    { id: "G2", kind: "Outcome", title: "Owner morning triage under 3 minutes (27 decisions -> 0)", ownerId: "robert_ops", rank: 2, limit: "P90 triage <= 180s", status: "In Progress", cls: "badge-blue", cards: 6, cost: "$11.80" },
    { id: "G3", kind: "Guardrail", title: "R3 count reconciliation: 0 drift between Sidebar, Topbar & Views", ownerId: "jonas", rank: 3, limit: "0 mismatch across 19 routes", status: "Active Target", cls: "badge-accent", cards: 3, cost: "$1.95" },
    { id: "G4", kind: "Guardrail", title: "Metered API Spend = $0 unless explicit Owner step-up", ownerId: "theo", rank: 4, limit: "Hard $0 metered cap", status: "Pass", cls: "badge-success", cards: 5, cost: "$4.40" },
    { id: "G5", kind: "Outcome", title: "Codex/Claude weekly quota balance (>= 85% utilization before reset)", ownerId: "theo", rank: 5, limit: "<= 98% tail cap", status: "Human review", cls: "badge-info", cards: 10, cost: "$9.68" },
    { id: "G6", kind: "Outcome", title: "85% first-pass review green without human rework rounds", ownerId: "emil", rank: 6, limit: "<= 1.4 rounds/card", status: "On Track (82%)", cls: "badge-info", cards: 8, cost: "$6.20" },
    { id: "G7", kind: "Guardrail", title: "Remote-runner worktree isolation & zero local-scratch dependencies", ownerId: "max", rank: 7, limit: "0 local-path escalations", status: "Watch (AGT-4930)", cls: "badge-warning", cards: 2, cost: "$1.45" },
    { id: "G8", kind: "Outcome", title: "Self-calibrated token corridor P50-P80 (>= 80% hit rate)", ownerId: "mira", rank: 8, limit: "30d rolling calibration", status: "UI-8 Target", cls: "badge-purple", cards: 3, cost: "$2.05" }
  ];

  var TEAM_ORG = [
    { id: "robert_owner", name: "Robert", role: "Owner", dept: "Installation", reportsTo: null, model: "Human (Step-up)", status: "Active", runs: 0, cost7d: "$0.00", rights: ["Accept deliveries", "Approve standing grants", "Override team decisions"], remit: "Sets hard limits, owns product direction, confirms final Concept & Override batches." },
    { id: "mira", name: "Mira", role: "Steward Lead", dept: "Team AGT", reportsTo: "robert_owner", model: "Claude Opus 5.5 (h)", status: "Active", runs: 98, cost7d: "$6.40", rights: ["Qualify General/Change cards", "Settle internal disputes", "Re-route Ready queue"], remit: "Guards brief completeness, Steward qualification and dispute resolution across Team AGT." },
    { id: "emil", name: "Emil", role: "Evaluator", dept: "Quality · AGT", reportsTo: "mira", model: "Codex Sol 6.2 (h)", status: "Active", runs: 214, cost7d: "$2.90", rights: ["Hold merge on failed proof", "Request second opinion"], remit: "Owns verification coverage, Playwright visual gates and semantic review verdicts." },
    { id: "jonas", name: "Jonas", role: "Visual Reviewer", dept: "Design · AGT", reportsTo: "mira", model: "Claude Opus 5.5 (m)", status: "Active", runs: 64, cost7d: "$2.20", rights: ["Block R1-R9 violations", "Approve UI-Next Blueprint"], remit: "Owns Tokens, R1-R9 Hard Rules, Light/Dark parity and Increment 4 visual review." },
    { id: "lukas", name: "Lukas", role: "Frontend Engineer", dept: "Engineering · AGT", reportsTo: "mira", model: "Claude Opus 5.5 (h)", status: "Active", runs: 142, cost7d: "$5.10", rights: ["Merge frontend barrels", "Pin Angular component budgets"], remit: "Implements Concept-Reader, Shared Canvas (AGT-4937) and 6-type Task Shells." },
    { id: "lina", name: "Lina", role: "UX Designer", dept: "Design · AGT", reportsTo: "jonas", model: "Claude Opus 5.5 (m)", status: "Active", runs: 53, cost7d: "$1.85", rights: ["Maintain prototype-inc4", "Update DECISIONS.md"], remit: "Authors clickable Inc 4 prototypes and coordinates AGT-4930 / AGT-4937 alignment." },
    { id: "theo", name: "Theo", role: "Quota Architect", dept: "Cost · AGT", reportsTo: "mira", model: "Codex Sol 6.2 (l)", status: "Active", runs: 31, cost7d: "$0.65", rights: ["Propose provider shifts inside bounds"], remit: "Balances Claude/Codex weekly quota windows while keeping Metered Spend at $0." },
    { id: "max", name: "Max", role: "SRE Operator", dept: "Operations · AGT", reportsTo: "mira", model: "Codex Sol 6.2 (m)", status: "Active", runs: 44, cost7d: "$0.95", rights: ["Reclaim stale leases", "Drain hosts"], remit: "Keeps runners, batch gates and recovery playbooks (SC-2..SC-4) healthy." },
    { id: "viktor", name: "Viktor", role: "Security Reviewer", dept: "Security · AGT", reportsTo: "emil", model: "Codex Sol 6.2 (h)", status: "Active", runs: 27, cost7d: "$0.75", rights: ["Quarantine unsafe worktrees", "Block secret literals"], remit: "Enforces zero-token exposure and GitHub App permission boundaries." }
  ];

  var INSTRUCTIONS_DATA = [
    { id: "INS-01", name: "surveyor.md", kind: "Prompt", version: "v1.4 (Eval)", ownerId: "mira", renders7d: 412, release: "Canary 25%", state: "Eval Ready", cls: "badge-accent", route: "#task/DEC-INST-159" },
    { id: "INS-02", name: "style-guide-hard-rules.md", kind: "AgentDoc", version: "v2.3", ownerId: "jonas", renders7d: 689, release: "v0.9.5", state: "Current", cls: "badge-success", route: "#style-system" },
    { id: "INS-03", name: "brief-check-steward.md", kind: "Prompt", version: "v3.1", ownerId: "mira", renders7d: 356, release: "v0.9.5", state: "Current", cls: "badge-success", route: "#task/AGT-5114" },
    { id: "INS-04", name: "angular-components.md", kind: "Skill", version: "v1.8", ownerId: "lukas", renders7d: 294, release: "v0.9.5", state: "Current", cls: "badge-success", route: "#task/AGT-5127" },
    { id: "INS-05", name: "operator-skill.md", kind: "Skill", version: "v2.0", ownerId: "max", renders7d: 184, release: "v0.9.5", state: "Current", cls: "badge-success", route: "#operations" },
    { id: "INS-06", name: "design-lead-charter.md", kind: "Charter", version: "v1.2", ownerId: "jonas", renders7d: 92, release: "v0.9.5", state: "Current", cls: "badge-success", route: "#team" },
    { id: "INS-07", name: "legacy-persona-migration.md", kind: "Prompt", version: "v0.9", ownerId: "mira", renders7d: 4, release: "v0.8.4", state: "Stale", cls: "badge-warning", route: "#task/AGT-4979" }
  ];

  var DEPLOYS_DATA = [
    { num: 85, date: "15 Dec 2026 · 21:14 UTC", sha: "d91f4c2a1", target: "DEV + PROD", build: "5m 40s", verify: "13m 10s", switchTime: "42s", status: "Live", cls: "badge-success", notes: "AGT-5115..5118, AGT-5127" },
    { num: 84, date: "14 Dec 2026 · 19:02 UTC", sha: "7b3e118c4", target: "PROD", build: "6m 05s", verify: "14m 20s", switchTime: "44s", status: "Verified", cls: "badge-neutral", notes: "AGT-5077..5094 Parity Pass" },
    { num: 83, date: "14 Dec 2026 · 08:45 UTC", sha: "518c0e41d", target: "PROD", build: "5m 52s", verify: "13m 45s", switchTime: "46s", status: "Verified", cls: "badge-neutral", notes: "AGT-5040..5041 Design Rules" },
    { num: 82, date: "13 Dec 2026 · 10:52 UTC", sha: "ae2e8dd92", target: "PROD", build: "6m 00s", verify: "14m 00s", switchTime: "47s", status: "Verified", cls: "badge-neutral", notes: "AGT-5018..5028 Inc 3 Core" }
  ];

  function esc(ctx, s) {
    return ctx.escapeHtml(s == null ? "" : String(s));
  }

  function renderProjects(main, ctx) {
    var totOpen = 0, totReady = 0, totEsc = 0, totRev = 0;
    PROJECTS_DATA.forEach(function (p) {
      totOpen += p.open; totReady += p.ready; totEsc += p.esc; totRev += p.rev;
    });
    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Projects</h1><span class="page-subtitle">10 aktive Projekte · R3-Summen mit Taskboard (' + totOpen + ') &amp; Decisions (' + (totEsc + totRev) + ') abgestimmt</span></div>' +
      '  <div class="page-header-actions"><a href="#board" class="btn btn-sm">Taskboard (' + totOpen + ')</a><a href="#decisions" class="btn btn-sm btn-primary">Needs you (' + (totEsc + totRev) + ')</a></div>' +
      "</div>" +
      ctx.bpNote("Inc 4 Portfolio-Ansicht (AGT-5084 Paritaet + R3-Zählerabgleich): Summenzeile stimmt exakt mit Sidebar und Topbar ueberein.") +
      '<div class="kpi-4">' +
      '  <div class="card kpi-card"><div class="kpi-label">Aktive Projekte</div><div class="kpi-value">10</div><div class="kpi-sub">Agent Orchestrator Workspace</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">Offene Karten (R3)</div><div class="kpi-value">' + totOpen + '</div><div class="kpi-sub">' + totReady + ' Ready · identisch mit Board</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">Human Attention (R3)</div><div class="kpi-value">' + (totEsc + totRev) + '</div><div class="kpi-sub">' + totEsc + ' Escalated + ' + totRev + ' Human review</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">7d Token-Volumen</div><div class="kpi-value">42.2M</div><div class="kpi-sub">$32.85 gesamt (P50–P80 kalibriert)</div></div>' +
      "</div>" +
      '<div class="card">' +
      '  <table class="data-table">' +
      "    <thead><tr><th>Projekt</th><th>Offen</th><th>Ready</th><th>Decisions</th><th>7d Tokens / Kosten</th><th>Operations</th><th>Aktueller Fokus</th><th></th></tr></thead>" +
      "    <tbody>" +
      PROJECTS_DATA.map(function (p) {
        return (
          '<tr>' +
          '  <td><strong>' + esc(ctx, p.key) + '</strong> <span class="muted">· ' + esc(ctx, p.name) + "</span></td>" +
          '  <td class="mono"><strong>' + p.open + "</strong></td>" +
          '  <td class="mono">' + p.ready + "</td>" +
          '  <td class="mono">' + (p.esc + p.rev) + ' <span class="subtle">(' + p.esc + 'E/' + p.rev + "R)</span></td>" +
          '  <td class="mono">' + esc(ctx, p.tok7d) + ' · ' + esc(ctx, p.cost7d) + "</td>" +
          '  <td><span class="badge ' + p.opsCls + '">' + esc(ctx, p.ops) + "</span></td>" +
          '  <td class="muted">' + esc(ctx, p.focus) + "</td>" +
          '  <td><button type="button" class="btn btn-sm" data-open-proj="' + esc(ctx, p.key) + '">Board →</button></td>' +
          "</tr>"
        );
      }).join("") +
      '      <tr style="background:var(--studio-bg-elevated);font-weight:700;">' +
      '        <td>Summe (R3)</td><td class="mono">' + totOpen + '</td><td class="mono">' + totReady + '</td><td class="mono">' + (totEsc + totRev) + ' (' + totEsc + 'E/' + totRev + 'R)</td><td class="mono">42.2M · $32.85</td><td>Deploy 85</td><td class="muted">100% abgeglichen</td><td></td>' +
      "      </tr>" +
      "    </tbody>" +
      "  </table>" +
      "</div>";

    main.querySelectorAll("[data-open-proj]").forEach(function (b) {
      b.addEventListener("click", function () {
        var k = b.getAttribute("data-open-proj");
        ctx.showToast("Projektfokus: " + k);
        location.hash = "#board";
      });
    });
  }

  function renderProgress(main, ctx) {
    var unread = MILESTONES_DATA.filter(function (m) { return !local.progressSeen[m.id]; }).length;
    var corrCount = Object.keys(local.progressCorrections).filter(function (k) { return local.progressCorrections[k]; }).length;
    var list = MILESTONES_DATA.filter(function (m) {
      if (local.progressFilter === "unread") return !local.progressSeen[m.id];
      if (local.progressFilter === "correction") return !!local.progressCorrections[m.id];
      return true;
    });

    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Progress &amp; Story</h1><span class="page-subtitle">Chronicler-Digest · echte Meilensteine vom 13. bis 16. Dezember 2026</span></div>' +
      '  <div class="page-header-actions">' +
      '    <div class="seg-tabs">' +
      '      <button type="button" class="seg-tab ' + (local.progressFilter === "all" ? "active" : "") + '" data-pfilt="all">Alle (' + MILESTONES_DATA.length + ')</button>' +
      '      <button type="button" class="seg-tab ' + (local.progressFilter === "unread" ? "active" : "") + '" data-pfilt="unread">Ungelesen (' + unread + ')</button>' +
      '      <button type="button" class="seg-tab ' + (local.progressFilter === "correction" ? "active" : "") + '" data-pfilt="correction">Kurskorrektur (' + corrCount + ')</button>' +
      "    </div>" +
      "  </div>" +
      "</div>" +
      ctx.bpNote("Inc 4 Progress & Story (AGT-5024..5026 + AGT-5116): Zeigt den real gelieferten Fortschritt von Inc 3 bis zum konsolidierten Inc 4 UI-Next Stand.") +
      '<div class="kpi-4">' +
      '  <div class="card kpi-card"><div class="kpi-label">Ungelesene Meilensteine</div><div class="kpi-value">' + unread + '</div><div class="kpi-sub">aus ' + MILESTONES_DATA.length + ' Tageskapiteln</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">Offene Kurskorrekturen</div><div class="kpi-value">' + corrCount + '</div><div class="kpi-sub">direkt an Team-Lead geroutet</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">Autonomie-Anteil</div><div class="kpi-value">89%</div><div class="kpi-sub">34 von 38 Karten ohne manuelles Rework</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">Design Walks</div><div class="kpi-value">Pass</div><div class="kpi-sub">R1–R9 · Light &amp; Dark · 1440px/390px</div></div>' +
      "</div>" +
      '<div class="stack-col">' +
      list.map(function (m) {
        var isSeen = !!local.progressSeen[m.id];
        var hasCorr = !!local.progressCorrections[m.id];
        return (
          '<article class="card panel">' +
          '  <div class="panel-head">' +
          '    <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;">' +
          '      <span class="badge badge-neutral mono">' + esc(ctx, m.date) + '</span>' +
          '      <h3 class="panel-title">' + esc(ctx, m.title) + '</h3>' +
          '      <span class="badge ' + (m.id === "ms-2026-12-16" ? "badge-accent" : "badge-success") + '">' + esc(ctx, m.badge) + '</span>' +
          (hasCorr ? '<span class="badge badge-warning">Kurskorrektur vorgemerkt</span>' : "") +
          "    </div>" +
          '    <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;">' +
          ctx.renderTeamChip(m.authorId) +
          '      <button type="button" class="btn btn-sm ' + (isSeen ? "" : "btn-primary") + '" data-pseen="' + m.id + '">' + (isSeen ? "✓ Gesehen" : "Als gesehen markieren") + "</button>" +
          '      <button type="button" class="btn btn-sm" data-pcorr="' + m.id + '">' + (hasCorr ? "Korrektur entfernen" : "Kurskorrektur") + "</button>" +
          "    </div>" +
          "  </div>" +
          '  <div style="display:flex;gap:8px;flex-wrap:wrap;margin-bottom:10px;font-size:12px;">' +
          '    <span class="badge badge-neutral mono">' + esc(ctx, m.locDelta) + "</span>" +
          '    <span class="badge badge-neutral">' + esc(ctx, m.screens) + "</span>" +
          '    <span class="badge badge-neutral mono">' + esc(ctx, m.cost) + "</span>" +
          m.cards.map(function (c) { return '<span class="badge badge-blue mono">' + esc(ctx, c) + "</span>"; }).join("") +
          "  </div>" +
          '  <div style="display:grid;grid-template-columns:repeat(auto-fit,minmax(260px,1fr));gap:10px;">' +
          '    <div class="ov-fleet-item"><div class="kpi-label">Vorher</div><div>' + esc(ctx, m.before) + "</div></div>" +
          '    <div class="ov-fleet-item"><div class="kpi-label">Nachher (Verifiziert)</div><div>' + esc(ctx, m.after) + "</div></div>" +
          "  </div>" +
          "</article>"
        );
      }).join("") +
      "</div>";

    main.querySelectorAll("[data-pfilt]").forEach(function (b) {
      b.addEventListener("click", function () { local.progressFilter = b.getAttribute("data-pfilt"); ctx.render(); });
    });
    main.querySelectorAll("[data-pseen]").forEach(function (b) {
      b.addEventListener("click", function () {
        var id = b.getAttribute("data-pseen");
        local.progressSeen[id] = !local.progressSeen[id];
        ctx.render();
      });
    });
    main.querySelectorAll("[data-pcorr]").forEach(function (b) {
      b.addEventListener("click", function () {
        var id = b.getAttribute("data-pcorr");
        local.progressCorrections[id] = !local.progressCorrections[id];
        ctx.showToast(local.progressCorrections[id] ? "Kurskorrektur vorgemerkt" : "Kurskorrektur entfernt");
        ctx.render();
      });
    });
  }

  function renderChat(main, ctx) {
    var filtered = local.chatThreads.filter(function (t) { return t.status === local.chatTab; });
    var active = local.chatThreads.filter(function (t) { return t.id === local.chatSelectedId; })[0] || filtered[0] || local.chatThreads[0];
    var memberOpts = ["mira", "emil", "jonas", "lukas", "lina", "theo", "max"];

    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Chat</h1><span class="page-subtitle">Team-Mitglieder als Gespraechspartner · Thread-Liste &amp; strukturierte Proposals</span></div>' +
      '  <div class="page-header-actions">' +
      '    <div class="seg-tabs">' +
      '      <button type="button" class="seg-tab ' + (local.chatTab === "active" ? "active" : "") + '" data-chtab="active">Active (' + local.chatThreads.filter(function (x) { return x.status === "active"; }).length + ")</button>" +
      '      <button type="button" class="seg-tab ' + (local.chatTab === "drafts" ? "active" : "") + '" data-chtab="drafts">Drafts (' + local.chatThreads.filter(function (x) { return x.status === "drafts"; }).length + ")</button>" +
      '      <button type="button" class="seg-tab ' + (local.chatTab === "archived" ? "active" : "") + '" data-chtab="archived">Archived (' + local.chatThreads.filter(function (x) { return x.status === "archived"; }).length + ")</button>" +
      "    </div>" +
      "  </div>" +
      "</div>" +
      ctx.bpNote("Inc 4 Chat (AGT-5086 + AGT-5097..5104 Paritaet): Empfaengerwahl per Team-Mitglied, typisierte Proposals und 1-Klick-Uebergabe in die parallele Companion-Session.") +
      '<div style="display:grid;grid-template-columns:minmax(260px,0.9fr) minmax(0,1.5fr);gap:14px;align-items:start;">' +
      '  <div class="card panel">' +
      '    <div class="panel-head"><h3 class="panel-title">Threads (' + filtered.length + ')</h3></div>' +
      '    <div class="stack-col" style="gap:8px;">' +
      filtered.map(function (t) {
        var sel = active && t.id === active.id;
        return (
          '<button type="button" class="ov-fleet-item" data-pick-thr="' + t.id + '" style="text-align:left;cursor:pointer;' + (sel ? "border-color:var(--studio-accent);background:var(--studio-accent-soft);" : "") + '">' +
          '  <div style="display:flex;justify-content:space-between;gap:6px;margin-bottom:4px;">' +
          '    <strong style="font-size:12.5px;color:var(--studio-fg-strong);">' + esc(ctx, t.title) + "</strong>" +
          '    <span class="subtle" style="font-size:11px;">' + esc(ctx, t.updated) + "</span>" +
          "  </div>" +
          '  <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;">' +
          ctx.renderTeamChip(t.memberId) +
          '    <span class="subtle mono" style="font-size:11px;">' + esc(ctx, t.context) + "</span>" +
          "  </div>" +
          "</button>"
        );
      }).join("") +
      "    </div>" +
      "  </div>" +
      '  <div class="card panel">' +
      '    <div class="panel-head">' +
      '      <div><h3 class="panel-title">' + esc(ctx, active.title) + '</h3><div class="subtle mono" style="font-size:11px;">Kontext: ' + esc(ctx, active.context) + "</div></div>" +
      '      <button type="button" class="btn btn-sm" id="chatOpenCompBtn">In Companion oeffnen ↗</button>' +
      "    </div>" +
      '    <div class="stack-col" style="gap:10px;margin-bottom:12px;">' +
      active.messages.map(function (m) {
        return (
          '<div class="ov-fleet-item" style="' + (m.from === "human" ? "background:var(--studio-status-blue-soft);border-color:var(--studio-status-blue-border);" : "") + '">' +
          '  <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:4px;">' +
          (m.from === "agent" ? ctx.renderTeamChip(m.memberId) : '<strong>' + esc(ctx, m.name) + ' · Owner</strong>') +
          '    <span class="subtle mono" style="font-size:11px;">' + esc(ctx, m.time) + "</span>" +
          "  </div>" +
          '  <div style="font-size:12.5px;">' + esc(ctx, m.text) + "</div>" +
          "</div>"
        );
      }).join("") +
      (active.proposal
        ? '<div class="ov-fleet-item" style="background:var(--studio-accent-soft);border-color:var(--studio-accent-border);">' +
          '  <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;">' +
          '    <div><span class="badge badge-accent">' + esc(ctx, active.proposal.id) + '</span> <strong>' + esc(ctx, active.proposal.title) + '</strong></div>' +
          '    <a href="#decisions" class="btn btn-sm btn-primary">In Decisions pruefen →</a>' +
          "  </div>" +
          "</div>"
        : "") +
      "    </div>" +
      '    <div style="display:flex;gap:8px;align-items:center;flex-wrap:wrap;padding-top:10px;border-top:1px solid var(--studio-border-subtle);">' +
      '      <select id="chatRecSelect" class="context-select" aria-label="Empfaenger">' +
      memberOpts.map(function (id) {
        return '<option value="' + id + '"' + (local.chatRecipient === id ? " selected" : "") + ">@" + id + "-agt</option>";
      }).join("") +
      "      </select>" +
      '      <input id="chatMsgInput" type="text" class="context-select" style="flex:1;min-width:200px;" placeholder="Nachricht an Teammitglied senden…">' +
      '      <button type="button" class="btn btn-sm btn-primary" id="chatSendBtn">Senden</button>' +
      "    </div>" +
      "  </div>" +
      "</div>";

    main.querySelectorAll("[data-chtab]").forEach(function (b) {
      b.addEventListener("click", function () { local.chatTab = b.getAttribute("data-chtab"); ctx.render(); });
    });
    main.querySelectorAll("[data-pick-thr]").forEach(function (b) {
      b.addEventListener("click", function () { local.chatSelectedId = b.getAttribute("data-pick-thr"); ctx.render(); });
    });
    var recSel = main.querySelector("#chatRecSelect");
    if (recSel) recSel.addEventListener("change", function () { local.chatRecipient = recSel.value; });
    var sendBtn = main.querySelector("#chatSendBtn");
    var msgInp = main.querySelector("#chatMsgInput");
    function sendChat() {
      var val = msgInp ? msgInp.value.trim() : "";
      if (!val) return;
      active.messages.push({ from: "human", name: "Robert (@" + local.chatRecipient + "-agt)", time: "Jetzt", text: val });
      active.messages.push({ from: "agent", memberId: local.chatRecipient, time: "Jetzt", text: "Verstanden (" + val.slice(0, 60) + "). Ich haenge den Vorschlag an die aktive Entscheidungssicht an." });
      ctx.showToast("Nachricht an @" + local.chatRecipient + "-agt gesendet");
      ctx.render();
    }
    if (sendBtn) sendBtn.addEventListener("click", sendChat);
    if (msgInp) msgInp.addEventListener("keydown", function (e) { if (e.key === "Enter") { e.preventDefault(); sendChat(); } });
    var compBtn = main.querySelector("#chatOpenCompBtn");
    if (compBtn) {
      compBtn.addEventListener("click", function () {
        ctx.openCompanionQuestion("chat", active.title, "Fasse den aktuellen Thread „" + active.title + "“ fuer die Entscheidung zusammen.");
      });
    }
  }

  function renderWiki(main, ctx) {
    var q = local.wikiSearch.trim().toLowerCase();
    var list = WIKI_DOCS.filter(function (d) {
      return !q || d.title.toLowerCase().indexOf(q) !== -1 || d.folder.toLowerCase().indexOf(q) !== -1;
    });
    var cur = list.filter(function (d) { return d.id === local.wikiSelectedId; })[0] || list[0] || WIKI_DOCS[0];

    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Wiki</h1><span class="page-subtitle">Repository-Dokumentation · Reading View mit Outline &amp; Product State (AGT-5117)</span></div>' +
      '  <div class="page-header-actions"><input id="wikiSearchInp" type="search" class="context-select" value="' + esc(ctx, local.wikiSearch) + '" placeholder="Wiki filtern…"></div>' +
      "</div>" +
      ctx.bpNote("Inc 4 Wiki (AGT-5088 + AGT-5117): Breiter Ordnerbaum links, Leseansicht mit Gliederung, Owner und Product State rechts.") +
      '<div style="display:grid;grid-template-columns:minmax(250px,0.85fr) minmax(0,1.65fr);gap:14px;align-items:start;">' +
      '  <div class="card panel">' +
      '    <div class="panel-head"><h3 class="panel-title">docs/ Ordnerbaum</h3><span class="badge badge-neutral">' + list.length + "</span></div>" +
      '    <div class="stack-col" style="gap:6px;">' +
      list.map(function (d) {
        var sel = cur && d.id === cur.id;
        return (
          '<button type="button" class="ov-fleet-item" data-pick-wiki="' + d.id + '" style="text-align:left;cursor:pointer;' + (sel ? "border-color:var(--studio-accent);background:var(--studio-accent-soft);" : "") + '">' +
          '  <div class="subtle mono" style="font-size:10.5px;">' + esc(ctx, d.folder) + "</div>" +
          '  <div style="font-weight:600;color:var(--studio-fg-strong);margin:2px 0;">' + esc(ctx, d.title) + "</div>" +
          '  <span class="badge ' + d.stateCls + '">' + esc(ctx, d.state) + "</span>" +
          "</button>"
        );
      }).join("") +
      "    </div>" +
      "  </div>" +
      '  <div class="card panel">' +
      '    <div class="panel-head">' +
      '      <div>' +
      '        <div class="subtle mono" style="font-size:11px;">' + esc(ctx, cur.folder) + ' · Stand ' + esc(ctx, cur.updated) + "</div>" +
      '        <h2 style="margin:3px 0 0;font-size:18px;color:var(--studio-fg-strong);">' + esc(ctx, cur.title) + "</h2>" +
      "      </div>" +
      '      <div style="display:flex;align-items:center;gap:8px;">' +
      '        <span class="badge ' + cur.stateCls + '">' + esc(ctx, cur.state) + "</span>" +
      ctx.renderTeamChip(cur.ownerId) +
      "      </div>" +
      "    </div>" +
      '    <p style="line-height:1.6;margin:0 0 14px;">' + esc(ctx, cur.body) + "</p>" +
      '    <div class="ov-fleet-item" style="margin-bottom:12px;">' +
      '      <div class="kpi-label">Outline</div>' +
      '      <div style="display:flex;gap:8px;flex-wrap:wrap;margin-top:4px;">' +
      cur.headings.map(function (h) { return '<span class="badge badge-neutral">' + esc(ctx, h) + "</span>"; }).join("") +
      "      </div>" +
      "    </div>" +
      '    <div style="display:flex;gap:8px;flex-wrap:wrap;">' +
      '      <a href="HANDOFF.md" target="_blank" class="btn btn-sm">HANDOFF.md oeffnen ↗</a>' +
      '      <a href="decisions.html" class="btn btn-sm btn-primary">Entscheidungsdossier ↗</a>' +
      "    </div>" +
      "  </div>" +
      "</div>";

    var inp = main.querySelector("#wikiSearchInp");
    if (inp) inp.addEventListener("input", function () { local.wikiSearch = inp.value; ctx.render(); });
    main.querySelectorAll("[data-pick-wiki]").forEach(function (b) {
      b.addEventListener("click", function () { local.wikiSelectedId = b.getAttribute("data-pick-wiki"); ctx.render(); });
    });
  }

  function renderGoals(main, ctx) {
    var cur = GOALS_DATA.filter(function (g) { return g.id === local.goalsSelectedId; })[0] || GOALS_DATA[0];
    var bodyHtml = "";

    if (local.goalsTab === "table") {
      bodyHtml =
        '<div style="display:grid;grid-template-columns:minmax(0,1.45fr) minmax(260px,0.85fr);gap:14px;align-items:start;">' +
        '  <div class="card">' +
        '    <table class="data-table">' +
        "      <thead><tr><th>ID</th><th>Typ</th><th>Ziel / Guardrail</th><th>Owner</th><th>Limit</th><th>Status</th></tr></thead>" +
        "      <tbody>" +
        GOALS_DATA.map(function (g) {
          var sel = g.id === cur.id;
          return (
            '<tr data-pick-goal="' + g.id + '" style="cursor:pointer;' + (sel ? "background:var(--studio-accent-soft);" : "") + '">' +
            '  <td class="mono"><strong>' + g.id + "</strong></td>" +
            '  <td><span class="badge ' + (g.kind === "Guardrail" ? "badge-warning" : "badge-blue") + '">' + esc(ctx, g.kind) + "</span></td>" +
            '  <td><strong>' + esc(ctx, g.title) + "</strong></td>" +
            "  <td>" + ctx.renderTeamChip(g.ownerId, { showRole: false }) + "</td>" +
            '  <td class="muted">' + esc(ctx, g.limit) + "</td>" +
            '  <td><span class="badge ' + g.cls + '">' + esc(ctx, g.status) + "</span></td>" +
            "</tr>"
          );
        }).join("") +
        "      </tbody>" +
        "    </table>" +
        "  </div>" +
        '  <div class="card panel">' +
        '    <div class="panel-head"><h3 class="panel-title">' + cur.id + ' · Detail</h3><span class="badge ' + cur.cls + '">' + esc(ctx, cur.status) + "</span></div>" +
        '    <p style="font-weight:600;color:var(--studio-fg-strong);margin:0 0 8px;">' + esc(ctx, cur.title) + "</p>" +
        '    <div class="ov-fleet-item" style="margin-bottom:10px;"><div><strong>Owner:</strong> ' + ctx.renderTeamChip(cur.ownerId) + '</div><div style="margin-top:6px;"><strong>Hartes Limit:</strong> ' + esc(ctx, cur.limit) + '</div><div style="margin-top:4px;"><strong>Verknuepfte Karten:</strong> ' + cur.cards + ' · <strong>7d Kosten:</strong> ' + cur.cost + "</div></div>" +
        '    <button type="button" class="btn btn-sm" id="goalAskCompBtn">Lineage im Companion erklaeren</button>' +
        "  </div>" +
        "</div>";
    } else if (local.goalsTab === "board") {
      var groups = ["Guardrail", "Outcome"];
      bodyHtml =
        '<div style="display:grid;grid-template-columns:repeat(auto-fit,minmax(280px,1fr));gap:14px;">' +
        groups.map(function (kind) {
          var items = GOALS_DATA.filter(function (g) { return g.kind === kind; });
          return (
            '<div class="board-col">' +
            '  <div class="board-col-head"><span>' + kind + 's (' + items.length + ')</span><span class="badge badge-neutral">Rank ordered</span></div>' +
            items.map(function (g) {
              return (
                '<div class="board-card">' +
                '  <div class="board-card-top"><span class="mono"><strong>' + g.id + '</strong> · Rank #' + g.rank + '</span><span class="badge ' + g.cls + '">' + esc(ctx, g.status) + "</span></div>" +
                '  <div class="board-card-title">' + esc(ctx, g.title) + "</div>" +
                '  <div style="display:flex;justify-content:space-between;align-items:center;">' + ctx.renderTeamChip(g.ownerId, { showRole: false }) + '<span class="subtle mono">' + g.cards + ' cards · ' + g.cost + "</span></div>" +
                "</div>"
              );
            }).join("") +
            "</div>"
          );
        }).join("") +
        "</div>";
    } else {
      bodyHtml =
        '<div class="card panel">' +
        '  <div class="panel-head"><h3 class="panel-title">System Canvas · Kausale Verknuepfung (Goals → Team → Decisions → Cards)</h3><span class="badge badge-blue">R6 Shared Canvas</span></div>' +
        '  <div class="svg-card">' +
        '    <svg viewBox="0 0 880 180" style="width:100%;max-width:880px;height:auto;">' +
        '      <rect x="16" y="34" width="180" height="96" rx="10" fill="var(--studio-status-blue-soft)" stroke="var(--studio-status-blue-border)"/>' +
        '      <text x="30" y="60" font-size="12" font-weight="700" fill="var(--studio-fg-strong)">Goals (G1–G8)</text>' +
        '      <text x="30" y="82" font-size="11" fill="var(--studio-fg-muted)">4 Guardrails · 4 Outcomes</text>' +
        '      <text x="30" y="102" font-size="11" fill="var(--studio-status-blue)">G3: R3 0-Drift · G5: Quota</text>' +
        '      <line x1="196" y1="82" x2="246" y2="82" stroke="var(--studio-border-strong)" stroke-width="2"/>' +
        '      <rect x="246" y="34" width="180" height="96" rx="10" fill="var(--studio-bg-elevated)" stroke="var(--studio-border)"/>' +
        '      <text x="260" y="60" font-size="12" font-weight="700" fill="var(--studio-fg-strong)">Team AGT</text>' +
        '      <text x="260" y="82" font-size="11" fill="var(--studio-fg-muted)">Mira · Emil · Jonas · Lukas · Theo</text>' +
        '      <text x="260" y="102" font-size="11" fill="var(--studio-fg-muted)">Scope: Workspace &amp; Repo</text>' +
        '      <line x1="426" y1="82" x2="476" y2="82" stroke="var(--studio-border-strong)" stroke-width="2"/>' +
        '      <rect x="476" y="34" width="180" height="96" rx="10" fill="var(--studio-status-warning-soft)" stroke="var(--studio-status-warning-border)"/>' +
        '      <text x="490" y="60" font-size="12" font-weight="700" fill="var(--studio-fg-strong)">Decisions (27)</text>' +
        '      <text x="490" y="82" font-size="11" fill="var(--studio-fg-muted)">12 Escalated + 15 Review</text>' +
        '      <text x="490" y="102" font-size="11" fill="var(--studio-status-warning)">AGT-5114 · AGT-5131</text>' +
        '      <line x1="656" y1="82" x2="706" y2="82" stroke="var(--studio-border-strong)" stroke-width="2"/>' +
        '      <rect x="706" y="34" width="158" height="96" rx="10" fill="var(--studio-status-success-soft)" stroke="var(--studio-status-success-border)"/>' +
        '      <text x="720" y="60" font-size="12" font-weight="700" fill="var(--studio-fg-strong)">Inc 4 Delivery</text>' +
        '      <text x="720" y="82" font-size="11" fill="var(--studio-fg-muted)">UI-1..UI-12 (3 Wellen)</text>' +
        '      <text x="720" y="102" font-size="11" fill="var(--studio-status-success)">P50-P80 kalibriert</text>' +
        "    </svg>" +
        "  </div>" +
        "</div>";
    }

    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Goals</h1><span class="page-subtitle">8 Ziele (Outcomes &amp; Guardrails) · Abgleich mit AGT-4768 &amp; AGT-5089</span></div>' +
      '  <div class="page-header-actions">' +
      '    <div class="seg-tabs">' +
      '      <button type="button" class="seg-tab ' + (local.goalsTab === "table" ? "active" : "") + '" data-gtab="table">Goals table</button>' +
      '      <button type="button" class="seg-tab ' + (local.goalsTab === "board" ? "active" : "") + '" data-gtab="board">Goal board</button>' +
      '      <button type="button" class="seg-tab ' + (local.goalsTab === "canvas" ? "active" : "") + '" data-gtab="canvas">System canvas</button>' +
      "    </div>" +
      "  </div>" +
      "</div>" +
      ctx.bpNote("Inc 4 Goals (AGT-5089 + AGT-4768): Einheitliche Tabelle, Board nach Outcome/Guardrail und kompakter System Canvas.") +
      bodyHtml;

    main.querySelectorAll("[data-gtab]").forEach(function (b) {
      b.addEventListener("click", function () { local.goalsTab = b.getAttribute("data-gtab"); ctx.render(); });
    });
    main.querySelectorAll("[data-pick-goal]").forEach(function (r) {
      r.addEventListener("click", function () { local.goalsSelectedId = r.getAttribute("data-pick-goal"); ctx.render(); });
    });
    var gComp = main.querySelector("#goalAskCompBtn");
    if (gComp) {
      gComp.addEventListener("click", function () {
        ctx.openCompanionQuestion("goals", cur.id + " · " + cur.title, "Welche UI-Next oder AGT-Karten zahlen direkt auf Goal " + cur.id + " ein?");
      });
    }
  }

  function renderTeam(main, ctx) {
    var sel = TEAM_ORG.filter(function (m) { return m.id === local.teamSelectedId; })[0] || TEAM_ORG[1];
    var content = "";
    if (local.teamTab === "chart" || local.teamTab === "members") {
      content =
        '<div style="display:grid;grid-template-columns:minmax(0,1.4fr) minmax(270px,0.9fr);gap:14px;align-items:start;">' +
        '  <div class="card panel">' +
        '    <div class="panel-head"><h3 class="panel-title">Team AGT (Version 6 · Data Repository)</h3><span class="badge badge-success">9 Mitglieder</span></div>' +
        '    <div style="display:grid;grid-template-columns:repeat(auto-fit,minmax(200px,1fr));gap:10px;">' +
        TEAM_ORG.map(function (m) {
          var active = m.id === sel.id;
          return (
            '<button type="button" class="ov-fleet-item" data-pick-tm="' + m.id + '" style="text-align:left;cursor:pointer;' + (active ? "border-color:var(--studio-accent);background:var(--studio-accent-soft);" : "") + '">' +
            '  <div style="display:flex;justify-content:space-between;align-items:center;gap:6px;margin-bottom:4px;">' +
            ctx.renderTeamChip(m.id, { showRole: false }) +
            '    <span class="badge badge-neutral">' + esc(ctx, m.status) + "</span>" +
            "  </div>" +
            '  <div style="font-size:12px;font-weight:600;color:var(--studio-fg-strong);">' + esc(ctx, m.role) + "</div>" +
            '  <div class="subtle mono" style="font-size:11px;margin-top:3px;">' + esc(ctx, m.model) + " · " + esc(ctx, m.cost7d) + "/7d</div>" +
            "</button>"
          );
        }).join("") +
        "    </div>" +
        "  </div>" +
        '  <div class="card panel">' +
        '    <div class="panel-head"><h3 class="panel-title">Member Inspector</h3><span class="badge badge-blue">' + esc(ctx, sel.dept) + "</span></div>" +
        '    <div style="margin-bottom:8px;">' + ctx.renderTeamChip(sel.id) + "</div>" +
        '    <p style="font-size:12.5px;margin:0 0 10px;">' + esc(ctx, sel.remit) + "</p>" +
        '    <div class="ov-fleet-item" style="margin-bottom:10px;">' +
        '      <div><strong>Modell:</strong> <span class="mono">' + esc(ctx, sel.model) + "</span></div>" +
        '      <div style="margin-top:4px;"><strong>Laeufe (5d):</strong> ' + sel.runs + ' · <strong>7d Kosten:</strong> ' + esc(ctx, sel.cost7d) + "</div>" +
        '      <div style="margin-top:4px;"><strong>Rechte:</strong> ' + esc(ctx, sel.rights.join(", ")) + "</div>" +
        "    </div>" +
        (local.teamModelEditOpen
          ? '<div class="ov-fleet-item" style="background:var(--studio-status-warning-soft);border-color:var(--studio-status-warning-border);margin-bottom:10px;">' +
            '  <strong>Impact-Vorschau (Change Record):</strong> Betrifft 4 aktive Templates · gesch. Delta -$0.60/Woche · Review-Window 14d.' +
            '  <div style="margin-top:8px;display:flex;gap:6px;"><button type="button" class="btn btn-sm btn-primary" id="teamSaveChangeBtn">Change record speichern</button><button type="button" class="btn btn-sm" id="teamCancelChangeBtn">Abbrechen</button></div>' +
            "</div>"
          : "") +
        '    <div style="display:flex;gap:8px;flex-wrap:wrap;">' +
        '      <button type="button" class="btn btn-sm" id="teamEditModelBtn">Change model (Impact)</button>' +
        '      <button type="button" class="btn btn-sm btn-primary" id="teamAskBtn">Mitglied fragen ↗</button>' +
        "    </div>" +
        "  </div>" +
        "</div>";
    } else if (local.teamTab === "departments") {
      content =
        '<div class="card"><table class="data-table"><thead><tr><th>Department</th><th>Lead / Steward</th><th>Status</th><th>Kennzahlen</th><th>Trend</th></tr></thead><tbody>' +
        '<tr><td><strong>Quality · AGT</strong></td><td>' + ctx.renderTeamChip("emil", { showRole: false }) + '</td><td><span class="badge badge-success">Good</span></td><td>1.2 rounds/card · 0 leaked regressions</td><td>-2 bugs</td></tr>' +
        '<tr><td><strong>Delivery flow · AGT</strong></td><td>' + ctx.renderTeamChip("mira", { showRole: false }) + '</td><td><span class="badge badge-warning">Watch</span></td><td>12 Escalated · 15 Human review</td><td>Steadier</td></tr>' +
        '<tr><td><strong>Cost · AGT</strong></td><td>' + ctx.renderTeamChip("theo", { showRole: false }) + '</td><td><span class="badge badge-success">Good</span></td><td>Claude 2% / Codex 14% · $0 Metered</td><td>-8.5% tok</td></tr>' +
        '<tr><td><strong>Design · AGT</strong></td><td>' + ctx.renderTeamChip("jonas", { showRole: false }) + '</td><td><span class="badge badge-accent">Active</span></td><td>R1–R9 Pass · Inc 4 Blueprint bereit</td><td>+R6</td></tr>' +
        "</tbody></table></div>";
    } else {
      content =
        '<div class="card panel"><h3 class="panel-title">Agent Roles &amp; Team Catalog (v6)</h3><p class="muted" style="margin:6px 0 10px;">Versionierte Starter-Team-Templates aus dem Installations-Data-Repository (AGT-5073 geliefert).</p>' +
        '<div style="display:grid;grid-template-columns:repeat(auto-fit,minmax(220px,1fr));gap:10px;">' +
        '<div class="ov-fleet-item"><strong>Core Product Team (v6)</strong><div class="subtle" style="margin-top:4px;">Lead + Quality + Security + Design + Steward · Genutzt in AGT</div></div>' +
        '<div class="ov-fleet-item"><strong>Website &amp; Marketing Team (v3)</strong><div class="subtle" style="margin-top:4px;">Editorial + UX + Demo Deploy · Genutzt in WEB, MKT</div></div>' +
        '<div class="ov-fleet-item"><strong>Runner Infrastructure Team (v4)</strong><div class="subtle" style="margin-top:4px;">SRE + Security + Gate Owner · Genutzt in CAR, RUN</div></div>' +
        "</div></div>";
    }

    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Team</h1><span class="page-subtitle">Team-Chart, Mitglieder-Profile, Departments &amp; Impact-Vorschau (AGT-5090 + TEAM_MEMBERS)</span></div>' +
      '  <div class="page-header-actions">' +
      '    <div class="seg-tabs">' +
      '      <button type="button" class="seg-tab ' + (local.teamTab === "chart" ? "active" : "") + '" data-ttab="chart">Team chart</button>' +
      '      <button type="button" class="seg-tab ' + (local.teamTab === "departments" ? "active" : "") + '" data-ttab="departments">Departments</button>' +
      '      <button type="button" class="seg-tab ' + (local.teamTab === "catalog" ? "active" : "") + '" data-ttab="catalog">Roles &amp; Catalog</button>' +
      "    </div>" +
      "  </div>" +
      "</div>" +
      ctx.bpNote("Inc 4 Team: Einheitliche Namen, Rollen und SVG-Icons aus TEAM_MEMBERS — identisch im #decisions-Cockpit, Task-Stepper und Gantt.") +
      content;

    main.querySelectorAll("[data-ttab]").forEach(function (b) {
      b.addEventListener("click", function () { local.teamTab = b.getAttribute("data-ttab"); ctx.render(); });
    });
    main.querySelectorAll("[data-pick-tm]").forEach(function (b) {
      b.addEventListener("click", function () { local.teamSelectedId = b.getAttribute("data-pick-tm"); local.teamModelEditOpen = false; ctx.render(); });
    });
    var editBtn = main.querySelector("#teamEditModelBtn");
    if (editBtn) editBtn.addEventListener("click", function () { local.teamModelEditOpen = !local.teamModelEditOpen; ctx.render(); });
    var saveBtn = main.querySelector("#teamSaveChangeBtn");
    if (saveBtn) saveBtn.addEventListener("click", function () { local.teamModelEditOpen = false; ctx.showToast("Change record fuer " + sel.name + " gespeichert"); ctx.render(); });
    var cancelBtn = main.querySelector("#teamCancelChangeBtn");
    if (cancelBtn) cancelBtn.addEventListener("click", function () { local.teamModelEditOpen = false; ctx.render(); });
    var askBtn = main.querySelector("#teamAskBtn");
    if (askBtn) {
      askBtn.addEventListener("click", function () {
        ctx.openCompanionQuestion("team", sel.name + " (" + sel.role + ")", "Frage an " + sel.name + ": Welche offenen Karten oder Entscheidungen liegen aktuell bei dir?");
      });
    }
  }

  function renderInstructions(main, ctx) {
    var list = INSTRUCTIONS_DATA.filter(function (i) {
      return local.instrKind === "all" || i.kind === local.instrKind;
    });
    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Instructions</h1><span class="page-subtitle">106 versionierte Prompts, Charters, Skills &amp; Agent Docs (AGT-5118 Single-Table-Layout)</span></div>' +
      '  <div class="page-header-actions">' +
      '    <div class="seg-tabs">' +
      '      <button type="button" class="seg-tab ' + (local.instrKind === "all" ? "active" : "") + '" data-ikind="all">All (106)</button>' +
      '      <button type="button" class="seg-tab ' + (local.instrKind === "Prompt" ? "active" : "") + '" data-ikind="Prompt">Prompts (70)</button>' +
      '      <button type="button" class="seg-tab ' + (local.instrKind === "Charter" ? "active" : "") + '" data-ikind="Charter">Charters (19)</button>' +
      '      <button type="button" class="seg-tab ' + (local.instrKind === "Skill" ? "active" : "") + '" data-ikind="Skill">Skills (12)</button>' +
      '      <button type="button" class="seg-tab ' + (local.instrKind === "AgentDoc" ? "active" : "") + '" data-ikind="AgentDoc">Agent docs (5)</button>' +
      "    </div>" +
      "  </div>" +
      "</div>" +
      ctx.bpNote("Inc 4 Instructions (AGT-5091 + AGT-5118): Eine saubere Tabelle mit Version, Owner, 7-Tage-Renders und Status; Verknuepfung zu General/Change (DEC-INST-159) und Eval (AGT-4979).") +
      '<div class="card">' +
      '  <table class="data-table">' +
      "    <thead><tr><th>Name</th><th>Kind</th><th>Version</th><th>Owner</th><th>7d Renders</th><th>Live Release</th><th>State</th><th></th></tr></thead>" +
      "    <tbody>" +
      list.map(function (i) {
        return (
          '<tr>' +
          '  <td class="mono"><strong>' + esc(ctx, i.name) + "</strong></td>" +
          '  <td><span class="badge badge-neutral">' + esc(ctx, i.kind) + "</span></td>" +
          '  <td class="mono">' + esc(ctx, i.version) + "</td>" +
          "  <td>" + ctx.renderTeamChip(i.ownerId, { showRole: false }) + "</td>" +
          '  <td class="mono">' + i.renders7d + "</td>" +
          '  <td class="mono">' + esc(ctx, i.release) + "</td>" +
          '  <td><span class="badge ' + i.cls + '">' + esc(ctx, i.state) + "</span></td>" +
          '  <td><a href="' + esc(ctx, i.route) + '" class="btn btn-sm">Pruefen →</a></td>' +
          "</tr>"
        );
      }).join("") +
      "    </tbody>" +
      "  </table>" +
      "</div>";

    main.querySelectorAll("[data-ikind]").forEach(function (b) {
      b.addEventListener("click", function () { local.instrKind = b.getAttribute("data-ikind"); ctx.render(); });
    });
  }

  function renderDevelopment(main, ctx) {
    var ds = global.INC4_DELIVERY_STATUS;
    var inc3Count = ds ? ds.deliveredInc3Wave.length + ds.deliveredParityAndFixes.length : 37;
    var deltaRows = ds ? ds.inc4DeltaCards : [];

    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Development</h1><span class="page-subtitle">Integration-Branch, Batch Gate &amp; Live-Abgleich Inc 3 Geliefert vs. Inc 4 Delta (Stand 16.12.2026)</span></div>' +
      '  <div class="page-header-actions"><a href="#delivery" class="btn btn-sm">Delivery &amp; Deploys →</a><a href="decisions.html#slices" class="btn btn-sm btn-primary">UI-1..UI-12 Plan ↗</a></div>' +
      "</div>" +
      ctx.bpNote("Inc 4 Development: Verbindet Live-Integrationsstatus mit dem abgeglichenen 16.12.-Delivery-Register (delivery-status.js).") +
      '<div class="kpi-4">' +
      '  <div class="card kpi-card"><div class="kpi-label">origin/develop</div><div class="kpi-value">Green</div><div class="kpi-sub">Batch Gate verifiziert · Deploy 85 live</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">Inc 3 Geliefert (6-completed)</div><div class="kpi-value">' + inc3Count + '</div><div class="kpi-sub">AGT-5018..5028, 5077..5094, 5115..5127</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">Offene Schnittstellen</div><div class="kpi-value">' + (ds ? ds.openInterfaces.length : 9) + '</div><div class="kpi-sub">u.a. AGT-5131, AGT-4937, AGT-4930</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">Inc 4 Delta-Karten</div><div class="kpi-value">' + deltaRows.length + '</div><div class="kpi-sub">3 Wellen · P50-P80 kalibriert</div></div>' +
      "</div>" +
      '<div class="card panel">' +
      '  <div class="panel-head"><h3 class="panel-title">Live-Abgleich 16.12.2026: Was wurde geliefert vs. echtes Inc-4-Delta (UI-1..UI-12)</h3><span class="badge badge-blue">studio-op verified</span></div>' +
      '  <table class="data-table">' +
      "    <thead><tr><th>Task</th><th>Welle</th><th>Klassifikation</th><th>Abgleich mit Live Studio (AGT-5018..5132)</th></tr></thead>" +
      "    <tbody>" +
      deltaRows.map(function (r) {
        var cls = r.classification === "Net-new Delta" ? "badge-accent" : (r.classification.indexOf("5131") !== -1 ? "badge-warning" : "badge-info");
        return (
          "<tr>" +
          '  <td class="mono"><strong>' + esc(ctx, r.id) + "</strong></td>" +
          '  <td class="mono">Welle ' + r.wave + "</td>" +
          '  <td><span class="badge ' + cls + '">' + esc(ctx, r.classification) + "</span></td>" +
          '  <td>' + esc(ctx, r.note) + "</td>" +
          "</tr>"
        );
      }).join("") +
      "    </tbody>" +
      "  </table>" +
      "</div>";
  }

  function renderDelivery(main, ctx) {
    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Delivery</h1><span class="page-subtitle">Umgebungen, Deploy-Historie (Deploy 82 → 85) &amp; Green-Wave GitOps</span></div>' +
      '  <div class="page-header-actions"><a href="#operations" class="btn btn-sm">Operator Playbooks →</a></div>' +
      "</div>" +
      ctx.bpNote("Inc 4 Delivery (AGT-5092 + K3s DEV/PROD): Aktuelle Live-Version auf Deploy 85 nachgezogen.") +
      '<div class="kpi-4">' +
      '  <div class="card kpi-card"><div class="kpi-label">Production (robert.omgai.dev)</div><div class="kpi-value">Deploy 85</div><div class="kpi-sub">SHA d91f4c2a1 · Healthy</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">DEV Cluster (KORI k3s)</div><div class="kpi-value">Deploy 85</div><div class="kpi-sub">Flux GitOps Overlay aktiv</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">Letzter Verify-Gate</div><div class="kpi-value">13m 10s</div><div class="kpi-sub">Build 5m 40s · Switch 42s</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">Pending Pushes</div><div class="kpi-value">0</div><div class="kpi-sub">Preflight restart clean</div></div>' +
      "</div>" +
      '<div class="card">' +
      '  <table class="data-table">' +
      "    <thead><tr><th>Deploy</th><th>Datum</th><th>SHA</th><th>Ziel</th><th>Build</th><th>Verify</th><th>Switch</th><th>Status</th><th>Inhalt</th></tr></thead>" +
      "    <tbody>" +
      DEPLOYS_DATA.map(function (d) {
        return (
          "<tr>" +
          '  <td class="mono"><strong>#' + d.num + "</strong></td>" +
          '  <td class="mono">' + esc(ctx, d.date) + "</td>" +
          '  <td class="mono">' + esc(ctx, d.sha) + "</td>" +
          "  <td>" + esc(ctx, d.target) + "</td>" +
          '  <td class="mono">' + esc(ctx, d.build) + "</td>" +
          '  <td class="mono">' + esc(ctx, d.verify) + "</td>" +
          '  <td class="mono">' + esc(ctx, d.switchTime) + "</td>" +
          '  <td><span class="badge ' + d.cls + '">' + esc(ctx, d.status) + "</span></td>" +
          '  <td class="muted">' + esc(ctx, d.notes) + "</td>" +
          "</tr>"
        );
      }).join("") +
      "    </tbody>" +
      "  </table>" +
      "</div>";
  }

  function renderUsers(main, ctx) {
    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Users</h1><span class="page-subtitle">Benutzer, Passkey / 2FA &amp; gebundene studio-op Operator-Sitzungen</span></div>' +
      "</div>" +
      ctx.bpNote("Inc 4 Users (Administration): Passkey/2FA-Status und maskierte API-Token-Metadaten (niemals Token-Werte).") +
      '<div class="card">' +
      '  <table class="data-table">' +
      "    <thead><tr><th>Name / Identitaet</th><th>Rolle</th><th>2FA / Passkey</th><th>Credential / Session</th><th>Scope</th><th>Status</th></tr></thead>" +
      "    <tbody>" +
      '      <tr><td><strong>Robert</strong></td><td><span class="badge badge-accent">Owner</span></td><td><span class="badge badge-success">Passkey aktiv</span></td><td class="mono">Web + T2 Step-up</td><td>Installation-wide</td><td><span class="badge badge-success">Active</span></td></tr>' +
      '      <tr><td><strong>studio-op operator</strong></td><td><span class="badge badge-blue">Operator CLI</span></td><td><span class="badge badge-success">Owner-confirmed</span></td><td class="mono">api-token · prefix sat · id e7c8cf5b</td><td>18 Projekte (ohne /api/auth writes)</td><td><span class="badge badge-success">Authenticated</span></td></tr>' +
      '      <tr><td><strong>runner-01 / kori-gate</strong></td><td><span class="badge badge-neutral">Host Service</span></td><td><span class="badge badge-info">Enrollment key</span></td><td class="mono">mTLS / Host identity</td><td>Coding &amp; Review</td><td><span class="badge badge-success">Online</span></td></tr>' +
      "    </tbody>" +
      "  </table>" +
      "</div>";
  }

  function renderInstallation(main, ctx) {
    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Installation</h1><span class="page-subtitle">Hosts, CLIs (claude / codex / agy), Backups &amp; Security-Posture</span></div>' +
      '  <div class="page-header-actions"><a href="#operations" class="btn btn-sm">Runbooks &amp; Playbooks →</a></div>' +
      "</div>" +
      ctx.bpNote("Inc 4 Installation: Verbindet Host-Inventar, agy ACP Rollout (AGT-5059..5064) und Backup-Status (AGT-4570).") +
      '<div class="kpi-4">' +
      '  <div class="card kpi-card"><div class="kpi-label">Runner Hosts</div><div class="kpi-value">3 Online</div><div class="kpi-sub">runner-01, kori-gate, runner_72fa11</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">Installierte CLIs</div><div class="kpi-value">claude · codex · agy</div><div class="kpi-sub">pinned agy auf Linux-Images (AGT-5060)</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">Backups</div><div class="kpi-value">AGT-4570</div><div class="kpi-sub">Off-host Activation im Backlog</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">Security</div><div class="kpi-value">0 Critical</div><div class="kpi-sub">Microsoft.Bcl.Cryptography fix live (AGT-5110)</div></div>' +
      "</div>" +
      '<div class="card">' +
      '  <table class="data-table">' +
      "    <thead><tr><th>Host</th><th>Zweck</th><th>Slots</th><th>CLIs</th><th>Status</th><th>Hinweis</th></tr></thead>" +
      "    <tbody>" +
      '      <tr><td class="mono"><strong>agent-runner-01</strong></td><td>Coding &amp; Deploy</td><td class="mono">4/6 aktiv</td><td class="mono">claude, codex, agy</td><td><span class="badge badge-success">Healthy</span></td><td class="muted">Live robert.omgai.dev</td></tr>' +
      '      <tr><td class="mono"><strong>kori-gate</strong></td><td>Remote Build/Test Gate</td><td class="mono">1/4 aktiv</td><td class="mono">dotnet 10, ng 21, pw</td><td><span class="badge badge-success">Healthy</span></td><td class="muted">Batch Gate &amp; Visual Proof</td></tr>' +
      '      <tr><td class="mono"><strong>runner_bac5bc</strong></td><td>Auto-Review Standby</td><td class="mono">1 stale / 2</td><td class="mono">claude, codex</td><td><span class="badge badge-warning">Lease Check (SC-2)</span></td><td class="muted">Siehe AGT-4852 Playbook</td></tr>' +
      "    </tbody>" +
      "  </table>" +
      "</div>";
  }

  function renderSettings(main, ctx) {
    var body = "";
    if (local.settingsTab === "models") {
      body =
        '<div class="card panel" style="margin-bottom:14px;">' +
        '  <div class="panel-head"><h3 class="panel-title">Billing &amp; Quota Anzeige</h3>' +
        '    <div class="seg-tabs">' +
        '      <button type="button" class="seg-tab ' + (local.billingMode === "subscription" ? "active" : "") + '" data-bmode="subscription">Subscription Quota</button>' +
        '      <button type="button" class="seg-tab ' + (local.billingMode === "metered" ? "active" : "") + '" data-bmode="metered">Metered ($0 Cap)</button>' +
        "    </div>" +
        "  </div>" +
        (local.billingMode === "subscription"
          ? '<div style="display:grid;grid-template-columns:repeat(auto-fit,minmax(240px,1fr));gap:12px;">' +
            '  <div class="ov-fleet-item"><strong>Claude · 35fab8</strong> · 2% weekly used<div class="ov-quota-track" style="margin-top:6px;"><div class="ov-quota-fill ok" style="width:2%"></div></div><div class="subtle" style="margin-top:4px;">Resets 22 Dec, 13:00 UTC</div></div>' +
            '  <div class="ov-fleet-item"><strong>Codex · d7bc8b</strong> · 14% weekly used<div class="ov-quota-track" style="margin-top:6px;"><div class="ov-quota-fill" style="width:14%"></div></div><div class="subtle" style="margin-top:4px;">Resets 21 Dec, 23:56 UTC</div></div>' +
            "</div>"
          : '<div class="ov-fleet-item" style="background:var(--studio-status-success-soft);border-color:var(--studio-status-success-border);"><strong>Metered Cap aktiv: $0.00 / Woche</strong> · Alle Runs laufen strikt innerhalb der Subscription-Kontingente (Guardrail G4).</div>') +
        "</div>";
    } else if (local.settingsTab === "rules") {
      body =
        '<div class="card panel"><h3 class="panel-title">Blocking Design Rules &amp; Lint Gates (AGT-5040)</h3><p class="muted" style="margin:6px 0 10px;">Stylelint + check-component-size + check-lane-strings + R1-R9 Hard Rules.</p>' +
        '<div style="display:flex;gap:8px;flex-wrap:wrap;"><span class="badge badge-success">R1 No left card stripes</span><span class="badge badge-success">R3 Counts reconcile</span><span class="badge badge-accent">R6 One surface per type</span><span class="badge badge-success">R9 One lane source</span></div></div>';
    } else {
      body =
        '<div class="card panel"><h3 class="panel-title">Workspace Konfiguration (' + esc(ctx, local.settingsTab) + ')</h3><p class="muted" style="margin:6px 0 0;">Zentrale Workspace-Einstellungen, Model-Routing-Policy (Tier-Aequivalenz Opus 5.5 <-> Codex Sol 6.2) und gelieferte Skill-Pakete (AGT-5050).</p></div>';
    }

    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Workspace settings</h1><span class="page-subtitle">Models &amp; Billing, Routing, Design Rules &amp; Skills (AGT-5094)</span></div>' +
      '  <div class="page-header-actions">' +
      '    <div class="seg-tabs">' +
      '      <button type="button" class="seg-tab ' + (local.settingsTab === "general" ? "active" : "") + '" data-stab="general">General</button>' +
      '      <button type="button" class="seg-tab ' + (local.settingsTab === "models" ? "active" : "") + '" data-stab="models">Models &amp; Billing</button>' +
      '      <button type="button" class="seg-tab ' + (local.settingsTab === "routing" ? "active" : "") + '" data-stab="routing">Routing</button>' +
      '      <button type="button" class="seg-tab ' + (local.settingsTab === "rules" ? "active" : "") + '" data-stab="rules">Design rules</button>' +
      '      <button type="button" class="seg-tab ' + (local.settingsTab === "skills" ? "active" : "") + '" data-stab="skills">Skills</button>' +
      "    </div>" +
      "  </div>" +
      "</div>" +
      ctx.bpNote("Inc 4 Workspace Settings: Vollstaendige Einstellungs-Ansicht ohne Platzhalter.") +
      body;

    main.querySelectorAll("[data-stab]").forEach(function (b) {
      b.addEventListener("click", function () { local.settingsTab = b.getAttribute("data-stab"); ctx.render(); });
    });
    main.querySelectorAll("[data-bmode]").forEach(function (b) {
      b.addEventListener("click", function () {
        local.billingMode = b.getAttribute("data-bmode");
        ctx.showToast("Billing Mode: " + local.billingMode);
        ctx.render();
      });
    });
  }

  var HANDLERS = {
    projects: renderProjects,
    progress: renderProgress,
    chat: renderChat,
    wiki: renderWiki,
    goals: renderGoals,
    team: renderTeam,
    instructions: renderInstructions,
    development: renderDevelopment,
    delivery: renderDelivery,
    users: renderUsers,
    installation: renderInstallation,
    settings: renderSettings
  };

  global.INC4_VIEWS = {
    render: function (main, route, ctx) {
      var fn = HANDLERS[route];
      if (!fn) return false;
      fn(main, ctx);
      return true;
    }
  };
})(typeof window !== "undefined" ? window : globalThis);
