/* Agent Studio Inc 4 (UI-Next) — Verified Live Delivery Reconciliation (2026-12-16) */
(function (global) {
  "use strict";

  global.INC4_DELIVERY_STATUS = {
    capturedAt: "2026-12-16",
    source: "studio-op get /api/tasks (robert.omgai.dev)",
    summary: {
      inc3CoreCompleted: 11,
      inc3ParityCompleted: 23,
      recentQualityCompleted: 6,
      openInterfaces: 12,
      inc4DeltaCards: 12
    },
    deliveredInc3Wave: [
      { key: "AGT-5018", lane: "6-completed", area: "Concept Review", title: "Concept cards: review and decide on the card, team lead decides" },
      { key: "AGT-5019", lane: "6-completed", area: "Shell & Tokens", title: "New Studio shell from prototype Increment 3: colour tokens, self-hosted fonts, sidebar" },
      { key: "AGT-5020", lane: "6-completed", area: "Work Area", title: "Work area from prototype Increment 3: Overview, Taskboard in three groups, Decisions" },
      { key: "AGT-5021", lane: "6-completed", area: "Task Detail", title: "Task detail in the Increment 3 layout" },
      { key: "AGT-5022", lane: "6-completed", area: "Context & Admin", title: "Context and Administration areas from prototype Increment 3" },
      { key: "AGT-5023", lane: "6-completed", area: "Run Area", title: "Run area from prototype Increment 3: Development, Delivery and Operations" },
      { key: "AGT-5024", lane: "6-completed", area: "Progress", title: "Milestones with code and UI comparison between two points of development" },
      { key: "AGT-5025", lane: "6-completed", area: "Team / Chronicler", title: "Chronicler role proposes milestones and tells the development" },
      { key: "AGT-5026", lane: "6-completed", area: "Progress & Story", title: "Progress & Story view in Work group: milestone digest, before/after, seen" },
      { key: "AGT-5027", lane: "6-completed", area: "Concept Preview", title: "Concept card previews: delivered HTML and URLs in embedded browser frames" },
      { key: "AGT-5028", lane: "6-completed", area: "Telemetry", title: "Token and cost details on hover for cards, runs, decisions and chat turns" }
    ],
    deliveredParityAndFixes: [
      { key: "AGT-5040", lane: "6-completed", area: "Style Gate", title: "Studio design rules file with blocking lint for hard rules" },
      { key: "AGT-5041", lane: "6-completed", area: "Visual Review", title: "Visual review against design rules and Inc 3 reference" },
      { key: "AGT-5077", lane: "6-completed", area: "Mobile Shell", title: "New shell at phone width: top bar, status bar, banner layout fixes" },
      { key: "AGT-5078", lane: "6-completed", area: "Taskboard Perf", title: "Board freezes for 15s: render newest 20 done cards, bound response" },
      { key: "AGT-5079", lane: "6-completed", area: "Header", title: "Workspace select scopes project picker, unclipped crumb, Needs you link" },
      { key: "AGT-5080", lane: "6-completed", area: "Shell", title: "Sidebar count badges, docked chat width, Style system inside shell" },
      { key: "AGT-5081", lane: "6-completed", area: "Overview", title: "Missing tiles and department report table from prototype" },
      { key: "AGT-5082", lane: "6-completed", area: "Taskboard", title: "Free-text filter, New card in header, compact cards" },
      { key: "AGT-5083", lane: "6-completed", area: "Task Detail", title: "One page with Live protocol, Steer feed and Version pins" },
      { key: "AGT-5084", lane: "6-completed", area: "Projects", title: "Decisions, Tokens, Operations and Human attention columns" },
      { key: "AGT-5085", lane: "6-completed", area: "Decisions", title: "One page grouped by waiting cause with inline actions" },
      { key: "AGT-5086", lane: "6-completed", area: "Chat", title: "Chat view with thread list, Drafts and Archived tabs" },
      { key: "AGT-5087", lane: "6-completed", area: "Documents", title: "Board by state, version, progress, drift and owner, workspace-wide scope" },
      { key: "AGT-5088", lane: "6-completed", area: "Wiki", title: "Prototype layout and English labels" },
      { key: "AGT-5089", lane: "6-completed", area: "Goals", title: "Goals table with detail panel, System canvas and Goal board tabs" },
      { key: "AGT-5090", lane: "6-completed", area: "Team", title: "Team chart, member list and member detail panel" },
      { key: "AGT-5091", lane: "6-completed", area: "Instructions", title: "Kind tabs and Version, Owner, 7-day renders and State columns" },
      { key: "AGT-5092", lane: "6-completed", area: "Run Area", title: "Development, Delivery and Operations as in prototype" },
      { key: "AGT-5093", lane: "6-completed", area: "Insights", title: "Journey analytics and no second navigation inside the view" },
      { key: "AGT-5094", lane: "6-completed", area: "Admin", title: "Installation and Workspace settings tabs as in prototype" },
      { key: "AGT-5115", lane: "6-completed", area: "Scope", title: "Header workspace select scopes view content, not only project picker" },
      { key: "AGT-5116", lane: "6-completed", area: "Scope", title: "Progress, Goals, Insights and Wiki follow All projects and workspace" },
      { key: "AGT-5117", lane: "6-completed", area: "Wiki", title: "Page reading view with outline, wider tree and English labels" },
      { key: "AGT-5118", lane: "6-completed", area: "Instructions", title: "One table with version, owner and state without second tree" },
      { key: "AGT-5127", lane: "6-completed", area: "Task Detail", title: "Card resource banners stay steady while resource reloads with same state" },
      { key: "AGT-5132", lane: "6-completed", area: "Git Hygiene", title: "Branch sweep checks against project integration branch" }
    ],
    openInterfaces: [
      { key: "AGT-5131", lane: "1-preparation", relation: "Direct overlap with UI-4 / UI-12", title: "Decisions workspace concept and interactive review example for the UI Blueprint" },
      { key: "AGT-5114", lane: "5-human-review", relation: "Concept Reader flagship (UI-1)", title: "Concept: quota-aware card distribution across providers" },
      { key: "AGT-4937", lane: "1-preparation", relation: "Shared Canvas shell (UI-2 / UI-D7)", title: "Private prototype: maximize every shared canvas with its context panel" },
      { key: "AGT-4930", lane: "5e-escalated", relation: "Escalated Task Shell (UI-2 / UI-9)", title: "Evaluate GitHub design skills and simplify expanded cards in local vNext prototype" },
      { key: "AGT-4979", lane: "5-human-review", relation: "Research / Audit example (UI-10)", title: "Comparison run for prompts and skills: old and new version on recent cases" },
      { key: "AGT-4768", lane: "5-human-review", relation: "Goals domain (UI-3 alignment)", title: "Goals as objects: Outcome and Guardrail, Goals page and studio-op goal" },
      { key: "AGT-5099", lane: "0-backlog", relation: "Chat Side-Sheet (UI-7)", title: "Side sheet shows recipient, @ completion and member on each message" },
      { key: "AGT-5102", lane: "0-backlog", relation: "Chat Handover (UI-7 / UI-12)", title: "Handover between team members in one conversation" },
      { key: "AGT-5103", lane: "0-backlog", relation: "Chat Second Opinion (UI-7)", title: "Second opinion from another member in chat through decision coordinator" }
    ],
    inc4DeltaCards: [
      { id: "UI-3", wave: 1, classification: "Scope-adjusted", note: "AGT-5079/5080 lieferten Basis-Badges; UI-3 erzwingt R3 0-Drift ueber Decisions (27) vs. aktive Documents (87) & spart Taskboard-Chrome." },
      { id: "UI-1", wave: 1, classification: "Net-new Delta", note: "Vollflaechiger Concept-Reader + bidirektional synchronisierte Decision-Rail (UI-D1..UI-D3) jenseits von AGT-5018/5027." },
      { id: "UI-2", wave: 1, classification: "Net-new Delta", note: "Typisierte Primär-Shells & gemeinsamer Shared Canvas mit AGT-4937 (Regel R6) + kompakte Escalated-Unblock-Card." },
      { id: "UI-4", wave: 2, classification: "Align with AGT-5131", note: "Baut auf AGT-5085/5087 auf; Decisions-Cockpit & In-Place-Aktionen direkt mit laufender Blueprint-Karte AGT-5131 abstimmen." },
      { id: "UI-5", wave: 2, classification: "Scope-adjusted", note: "AGT-5082/5093/5116 lieferten Board/Insights-Basis; UI-5 ergaenzt Integrated-Drawer & Ausreisser-/Human-Review-Filter (UI-D6)." },
      { id: "UI-9", wave: 2, classification: "Net-new Delta", note: "Entfernt 'Open in VS Code' durch In-Place Code-Explorer + 5 garantierte Standard-Tabs fuer alle Tasks inkl. Escalated." },
      { id: "UI-10", wave: 2, classification: "Net-new Delta", note: "6 Task-Typen-Zustandsmodelle, ruhiger 2-Zeilen-Header und vereinigtes Pipeline & Gantt mit Subschritten & In/Out/Cache." },
      { id: "UI-12", wave: 2, classification: "Align with AGT-5131", note: "Split|Table Cockpit, TEAM_MEMBERS-Stepper/Icons in Decisions & Gantt, General/Change Qualifizierung & Documents Aktiv|Archiv." },
      { id: "UI-6", wave: 3, classification: "Scope-adjusted", note: "AGT-5080 integrierte Style System in die Shell; UI-6 ergaenzt Regel R6, Doc-Type-Chips, 4 Ops-Gruppen & persistenten Quota-Footer." },
      { id: "UI-7", wave: 3, classification: "Net-new Delta", note: "Task-Companion: strukturierte Ergaenzungen (@Anker), Feedback-Loop (Runde N) & parallele Erklaer-/Analyse-Sessions." },
      { id: "UI-8", wave: 3, classification: "Net-new Delta", note: "Komplexitaets- & P50-P80 Token-Korridor + 5-Schritte 'Warum?'-Trace + 30-Tage-Kalibrierung in Insights." },
      { id: "UI-11", wave: 3, classification: "Net-new Delta", note: "6 interaktive Operator-Playbooks (SC-1..SC-6) mit Dry-Run, Guardrails & 1-Klick-Rollback + Control-Room Overview." }
    ]
  };
})(typeof window !== "undefined" ? window : globalThis);
