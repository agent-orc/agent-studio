/* Agent Studio — UI Blueprint Prototype Logic (file:// compatible, zero dependencies) */
(function () {
  "use strict";

  var THEME_KEY = "agt_ui_next_theme";
  var ANNOT_KEY = "agt_ui_next_annotations_v2";
  var CONCEPT_KEY = "agt_ui_next_concept_decisions_v1";
  var COMPANION_KEY = "agt_ui_next_companion_v2";

  var COUNTS = {
    taskboard: 107,
    plan: 79,
    ready: 10,
    prep: 5,
    backlog: 64,
    run: 1,
    inProgress: 0,
    autoReview: 1,
    decide: 27,
    escalated: 12,
    humanReview: 15,
    documents: 87,
    documentsArchived: 64,
    docDraft: 3,
    docProposed: 36,
    docDelivery: 22,
    docCurrent: 26,
    docArchived: 64
  };

  var CONCEPT_QUESTIONS = [
    {
      id: "QD-D1",
      title: "Who decides a distribution round",
      recommended: "C",
      options: [
        { key: "A", label: "Fixed rules only", reason: "Deterministic, but misses semantic fit across 30+ waiting cards." },
        { key: "B", label: "A team member with LLM judgment only", reason: "Flexible, but cannot guarantee exact headroom and reset math." },
        { key: "C", label: "Both: rules as guard rails and default plan, a team member chooses within them", reason: "Rules compute exact bounds; Quota steward selects best-fit cards inside rule limits; rules execute if silent." }
      ]
    },
    {
      id: "QD-D2",
      title: "Which actions the team may take",
      recommended: "B",
      options: [
        { key: "A", label: "Card provider moves only", reason: "Misses review step bottlenecks and Ready queue ordering." },
        { key: "B", label: "Card moves, review step moves, Ready order and holds, all time-boxed to the reset", reason: "Covers full waiting backlog cleanly and expires automatically at window reset." },
        { key: "C", label: "Unbounded route edits stored permanently on the card", reason: "Risks sticky overrides outliving the quota imbalance." }
      ]
    },
    {
      id: "QD-D3",
      title: "Which model tiers the team may switch to",
      recommended: "A",
      options: [
        { key: "A", label: "Same tier and thinking level only, through published Token Economy equivalents", reason: "Preserves quality guarantees while balancing provider windows." },
        { key: "B", label: "Downgrade to smaller tiers automatically when above 80%", reason: "Changes task quality without explicit Owner consent." }
      ]
    },
    {
      id: "QD-D4",
      title: "Margins, reset tail and cost cap",
      recommended: "B",
      options: [
        { key: "A", label: "Keep today's caps (95%, coding at 85%); no tail use", reason: "Leaves the last 15% of expiring Claude budget unused before reset." },
        { key: "B", label: "Tail allowance: last 6 h of weekly window cap 98%, restored at reset; stop moving >= 90%; metered cap 0", reason: "Safely burns expiring budget in the last 6 h while protecting metered accounts." },
        { key: "C", label: "Owner sets a points budget per window freely", reason: "Requires manual tuning every window." }
      ]
    },
    {
      id: "QD-D5",
      title: "Card fit and where it lives",
      recommended: "B",
      options: [
        { key: "A", label: "Hard-coded rules in policy code", reason: "Cannot evolve from measured outcomes without code changes." },
        { key: "B", label: "Versioned fit table in backend/Policies, seeded with today's practice, changed via Owner decisions", reason: "Explicit, reviewable on day one, and learns only via Owner-approved records." },
        { key: "C", label: "Learned from outcomes only, no seed table", reason: "Cold-start problem with zero initial data." }
      ]
    },
    {
      id: "QD-D6",
      title: "Visibility, audit and undo",
      recommended: "B",
      options: [
        { key: "A", label: "Log lines in runner trace only", reason: "Hard to inspect or revert individual moves." },
        { key: "B", label: "One decision record per round, card timeline event, Operations view with per-move & round undo", reason: "Full auditability and one-click undo alongside automatic reset expiry." }
      ]
    },
    {
      id: "QD-D7",
      title: "Which team member role carries it",
      recommended: "A",
      options: [
        { key: "A", label: "New Quota steward in Operations aspect with scoped distribution grants", reason: "Keeps quota stewardship cleanly separated from coding agents." },
        { key: "B", label: "Reuse existing Orchestrator role", reason: "Overloads orchestrator prompt and permissions." }
      ]
    },
    {
      id: "QD-D8",
      title: "Rollout",
      recommended: "B",
      options: [
        { key: "A", label: "Live in team mode at once", reason: "No baseline comparison before autonomous moves." },
        { key: "B", label: "Shadow for one full weekly window, then rules mode, then team mode after Owner comparison", reason: "Shadow rounds cost zero quota and produce empirical proof before activation." },
        { key: "C", label: "Rules mode only, no team member", reason: "Leaves card fit frozen in the seed table." }
      ]
    }
  ];

  var CONCEPT_SLICES = [
    {
      id: "QD-1", title: "Quota outlook per provider window", complexity: "S",
      signals: "1 Schicht · 2 Dateien", tokensBand: "0.7–1.2M tok", costBand: "$0.50–$0.95",
      model: "Codex · gpt-6.2-sol (m)", deps: "—", open: "No open decision",
      trace: [
        ["1. Komplexität", "S — reines Read-Modell über bestehende Quota-Readings (2 Dateien)."],
        ["2. Provider-Fit", "Codex-Standard für deterministische C#-Domain-Services."],
        ["3. Quota-Lage", "Codex Weekly bei 14% (viel Headroom, Reset in 6d)."],
        ["4. Tier-Wahl", "Medium (m) reicht — kein mehrstufiges Architektur-Reasoning nötig."],
        ["5. Datenbasis", "n = 68 ähnliche S-Karten: P50 0.85M tok · 94% 1st-Pass auf Codex (m)."]
      ]
    },
    {
      id: "QD-2", title: "Provider fit classifier and seed fit table", complexity: "S",
      signals: "1 Schicht · 3 Dateien", tokensBand: "0.9–1.5M tok", costBand: "$0.65–$1.15",
      model: "Codex · gpt-6.2-sol (m)", deps: "QD-1", open: "QD-D5",
      trace: [
        ["1. Komplexität", "S — Policy-Tabelle + Classifier-Funktion in backend/Policies."],
        ["2. Provider-Fit", "Codex liefert bei isolierten Tabellen/Tests konstante Token-Effizienz."],
        ["3. Quota-Lage", "Codex Weekly 14% vs. Claude 2% (beide frei, Codex günstig pro 1M tok)."],
        ["4. Tier-Wahl", "Medium (m), da Seed-Werte aus dem Dossier vorgegeben sind."],
        ["5. Datenbasis", "n = 42 Policy-Karten: P50 1.1M tok · P80 1.5M tok."]
      ]
    },
    {
      id: "QD-3", title: "Distribution rules in the decision library", complexity: "M",
      signals: "2 Schichten · Guard-Rails", tokensBand: "1.4–2.4M tok", costBand: "$1.10–$1.90",
      model: "Claude · opus-5.5 (m)", deps: "QD-1, QD-2", open: "QD-D1, QD-D3",
      trace: [
        ["1. Komplexität", "M — reine Entscheidungslogik mit Grenzfall-Tests (85%/90%/98%)."],
        ["2. Provider-Fit", "Claude Opus (m) erzielt bei Policy-Edge-Cases +9% höhere 1st-Pass-Quote."],
        ["3. Quota-Lage", "Claude Weekly bei 2% — viel Spielraum nach Reset."],
        ["4. Tier-Wahl", "Medium (m) balanciert Gründlichkeit und Token-Budget."],
        ["5. Datenbasis", "n = 54 Decision-Library-Karten: P50 1.7M tok · 91% 1st-Pass."]
      ]
    },
    {
      id: "QD-4", title: "Run-scoped card moves with expiry and undo", complexity: "L",
      signals: "3 Schichten · 13 Call-Sites", tokensBand: "2.4–4.1M tok", costBand: "$2.00–$3.50",
      model: "Claude · opus-5.5 (h)", deps: "QD-3", open: "QD-D2, QD-D6",
      trace: [
        ["1. Komplexität", "L — berührt Admission, Pin-Schutz, Continuations und Expiry across 13 Call-Sites."],
        ["2. Provider-Fit", "Hohe Fehlerkosten bei Nebenwirkungen → Claude Opus High empfohlen."],
        ["3. Quota-Lage", "Claude Weekly 2% trägt den L-Lauf sicher ohne Cap-Konflikt."],
        ["4. Tier-Wahl", "High (h) wegen Race-Condition- und Pin-Invarianz-Prüfung."],
        ["5. Datenbasis", "n = 31 L-Karten über Admission: P50 2.9M tok · P80 4.0M tok."]
      ]
    },
    {
      id: "QD-5", title: "Review step moves and reset-tail allowance", complexity: "M",
      signals: "2 Schichten · Auto-Restore", tokensBand: "1.5–2.5M tok", costBand: "$1.15–$1.95",
      model: "Claude · opus-5.5 (m)", deps: "QD-4", open: "QD-D4",
      trace: [
        ["1. Komplexität", "M — Step-Route-Writer + zeitlich begrenztes Tail-Allowance-Fenster."],
        ["2. Provider-Fit", "Baut direkt auf QD-4-Mustern auf → Claude Opus (m) konsistent."],
        ["3. Quota-Lage", "Claude Weekly 2% (ausreichend)."],
        ["4. Tier-Wahl", "Medium (m), da Invarianten bereits in QD-4 abgesichert sind."],
        ["5. Datenbasis", "n = 27 Review-Routing-Karten: P50 1.8M tok."]
      ]
    },
    {
      id: "QD-6", title: "Quota terms in dispatch plan: order and holds", complexity: "S",
      signals: "1 Schicht · Dispatch-Plan", tokensBand: "0.8–1.4M tok", costBand: "$0.60–$1.05",
      model: "Codex · gpt-6.2-sol (m)", deps: "QD-4", open: "QD-D2",
      trace: [
        ["1. Komplexität", "S — Erweiterung der bestehenden Dispatch-Plan-Facts."],
        ["2. Provider-Fit", "Codex (m) sehr schnell und kostengünstig bei klar umrissenen Backend-Slices."],
        ["3. Quota-Lage", "Codex Weekly 14%."],
        ["4. Tier-Wahl", "Medium (m) ausreichend."],
        ["5. Datenbasis", "n = 68 S-Karten: P50 0.95M tok."]
      ]
    },
    {
      id: "QD-7", title: "Distribution rounds, decision records and mode switch", complexity: "M",
      signals: "2 Schichten · Audit + Switch", tokensBand: "1.6–2.7M tok", costBand: "$1.25–$2.10",
      model: "Codex · gpt-6.2-sol (h)", deps: "QD-3..6", open: "QD-D6, QD-D8",
      trace: [
        ["1. Komplexität", "M — Scheduler-Runde + Shadow/Rules/Team-Switch + Decision Record."],
        ["2. Provider-Fit", "Backend-Orchestrierung & Integrationstests: Codex High stark bei C#-Tests."],
        ["3. Quota-Lage", "Verteilt Last auf Codex (14%), um Claude-Budget für QD-4/8 zu schonen."],
        ["4. Tier-Wahl", "High (h) wegen Shadow-vs-Rules-Vergleichslogik."],
        ["5. Datenbasis", "n = 39 Orchestrator-Karten: P50 1.9M tok."]
      ]
    },
    {
      id: "QD-8", title: "Quota steward team member chooses within allowed moves", complexity: "M",
      signals: "Prompt + Aspect + Guard", tokensBand: "1.6–2.8M tok", costBand: "$1.30–$2.20",
      model: "Claude · opus-5.5 (m)", deps: "QD-7", open: "QD-D7",
      trace: [
        ["1. Komplexität", "M — Neue Persona/Role-Skill + strukturierte Tool-Grants."],
        ["2. Provider-Fit", "Claude Opus (m) bevorzugt für Prompt-/Skill- & Persona-Design."],
        ["3. Quota-Lage", "Claude Weekly 2%."],
        ["4. Tier-Wahl", "Medium (m) genügt durch feste Rule-Bounds aus QD-3."],
        ["5. Datenbasis", "n = 19 Role-Skill-Karten: P50 1.85M tok."]
      ]
    },
    {
      id: "QD-9", title: "Distribution view in Operations with undo", complexity: "M",
      signals: "Frontend + API-Endpunkt", tokensBand: "1.5–2.6M tok", costBand: "$1.15–$2.00",
      model: "Claude · opus-5.5 (m)", deps: "QD-7", open: "QD-D6",
      trace: [
        ["1. Komplexität", "M — UI-Tabelle in Operations + Undo-Endpoint + Vorschau."],
        ["2. Provider-Fit", "In AGT zeigen UI-Karten auf Claude Opus (m) niedrigere Nacharbeitsquote."],
        ["3. Quota-Lage", "Claude Weekly 2%."],
        ["4. Tier-Wahl", "Medium (m) + verpflichtender Visual-Check."],
        ["5. Datenbasis", "n = 46 UI-Karten: P50 1.75M tok."]
      ]
    },
    {
      id: "QD-10", title: "Fit outcomes and table change proposals", complexity: "S",
      signals: "Aggregation + Threshold", tokensBand: "0.9–1.5M tok", costBand: "$0.65–$1.10",
      model: "Codex · gpt-6.2-sol (m)", deps: "QD-8, QD-9", open: "QD-D5",
      trace: [
        ["1. Komplexität", "S — Monats-/20-Karten-Aggregation mit Decision-Record-Vorschlag."],
        ["2. Provider-Fit", "Klare Metrik-Query + Unit-Tests → Codex (m) optimal."],
        ["3. Quota-Lage", "Codex Weekly 14%."],
        ["4. Tier-Wahl", "Medium (m)."],
        ["5. Datenbasis", "n = 68 S-Karten: P50 1.0M tok."]
      ]
    }
  ];

  var TASK_ESTIMATES = {
    "AGT-5114": {
      complexity: "L",
      tokensEst: "12.0–18.0M tok",
      costEst: "$6.50–$10.50",
      actual: "19.92M tok ($9.68)",
      calibClass: "badge-warning",
      calibLabel: "▲ +11% über P80 (7 Visual Captures)",
      model: "Claude · opus-5.5 (h)",
      tokSplit: { inTok: "620k", outTok: "160k", cacheTok: "19.14M", cachePct: 96, inPct: 3, outPct: 1 },
      trace: [
        ["1. Komplexität", "L — Konzept-Dossier mit Code-Inventur über 13 Call-Sites & 7 Visual-Captures."],
        ["2. Provider-Fit", "Concept + Dossier-Design: Claude Opus liefert höchste Dossier-Qualität."],
        ["3. Quota-Lage", "Start bei ausreichendem Claude-Kontingent."],
        ["4. Tier-Wahl", "High (h) wegen mehrstufiger Analyse + SVG + 8 Entscheidungsblöcken."],
        ["5. Verifikation", "Ist 19.92M tok ($9.68) vs. P50–P80 12–18M tok → Faktor +10% für Concept+Visual empfohlen."]
      ]
    },
    "AGT-4930": {
      complexity: "M",
      tokensEst: "1.6–2.8M tok",
      costEst: "$1.20–$2.10",
      actual: "388.4k tok ($0.16) · geparkt",
      calibClass: "badge-neutral",
      calibLabel: "⏸ Vor Abschluss geparkt",
      model: "Codex · gpt-6.2-sol (m)",
      tokSplit: { inTok: "52k", outTok: "8.4k", cacheTok: "328k", cachePct: 84, inPct: 14, outPct: 2 },
      trace: [
        ["1. Komplexität", "M — Design-Skill-Audit + Prototyp-Karten vereinfachen."],
        ["2. Provider-Fit", "Default-Route auf Codex (m) wegen lokalem Prototype-Kontext."],
        ["3. Quota-Lage", "Codex Weekly 14%."],
        ["4. Tier-Wahl", "Medium (m) — Abbruch nach 388k tok wegen fehlender Baseline 0ca83329."],
        ["5. Verifikation", "Pre-Flight-Check für fehlende lokale Handoffs verhindert künftige Fehlstarts."]
      ]
    },
    "AGT-5127": {
      complexity: "S",
      tokensEst: "0.8–1.4M tok",
      costEst: "$0.55–$1.05",
      actual: "1.06M tok ($0.74)",
      calibClass: "badge-success",
      calibLabel: "✓ Im P50–P80 Korridor",
      model: "Claude · opus-5.5 (m)",
      tokSplit: { inTok: "42k", outTok: "13.3k", cacheTok: "1.00M", cachePct: 95, inPct: 4, outPct: 1 },
      trace: [
        ["1. Komplexität", "S — 2 Frontend-Dateien (task-resource-status + Store-Test)."],
        ["2. Provider-Fit", "UI-State-Bugfix: Claude Opus (m) auf AGT-Frontend mit 91% 1st-Pass-Quote."],
        ["3. Quota-Lage", "Claude Weekly 2%."],
        ["4. Tier-Wahl", "Medium (m) ausreichend — gezielter Fix mit klarem Repro."],
        ["5. Verifikation", "Ist 1.06M tok ($0.74) liegt punktgenau in der geschätzten Mitte (0.8–1.4M)."]
      ]
    },
    "AGT-4937": {
      complexity: "L",
      tokensEst: "2.2–3.8M tok",
      costEst: "$1.80–$3.10",
      actual: "Noch nicht gestartet",
      calibClass: "badge-blue",
      calibLabel: "Vorab-Schätzung · kalibriert",
      model: "Claude · opus-5.5 (m)",
      tokSplit: { inTok: "~180k", outTok: "~45k", cacheTok: "~2.78M", cachePct: 92, inPct: 6, outPct: 2, isEst: true },
      trace: [
        ["1. Komplexität", "L — Shared Canvas Shell + Context-Panel + Responsive Breakpoints."],
        ["2. Provider-Fit", "UI-Architektur & Visual-Parity: Claude Opus (m) empfohlen."],
        ["3. Quota-Lage", "Claude Weekly 2% (ausreichend)."],
        ["4. Tier-Wahl", "Medium (m) — High nur nötig, falls Live-State-Sync mit AGT-5114 in derselben Karte läuft."],
        ["5. Datenbasis", "n = 24 Prototype-Canvas-Karten: P50 2.7M tok · P80 3.7M tok."]
      ]
    },
    "AGT-4979": {
      complexity: "M",
      tokensEst: "1.8–3.2M tok",
      costEst: "$1.40–$2.60",
      actual: "2.15M tok ($1.72)",
      calibClass: "badge-success",
      calibLabel: "✓ Im P50–P80 Korridor",
      model: "Codex · gpt-6.2-sol (m)",
      tokSplit: { inTok: "240k", outTok: "38k", cacheTok: "1.87M", cachePct: 87, inPct: 11, outPct: 2 },
      trace: [
        ["1. Komplexität", "M — 12 Benchmark-Fälle × 2 Prompt-Versionen (24 Vergleichsläufe)."],
        ["2. Provider-Fit", "Reproduzierbare Batch-Evaluierung mit geringem Token-Overhead auf Codex (m)."],
        ["3. Quota-Lage", "Codex Weekly 14% (ausreichend)."],
        ["4. Tier-Wahl", "Medium (m) — Kostengünstig, da Testfälle vorgegeben sind."],
        ["5. Verifikation", "Ist 2.15M tok ($1.72) liegt im mittleren Korridor."]
      ]
    },
    "DEC-INST-159": {
      complexity: "S",
      tokensEst: "0.5–0.9M tok",
      costEst: "$0.35–$0.70",
      actual: "0.62M tok ($0.44)",
      calibClass: "badge-success",
      calibLabel: "✓ Im P50–P80 Korridor",
      model: "Claude · opus-5.5 (m)",
      tokSplit: { inTok: "48k", outTok: "12k", cacheTok: "560k", cachePct: 90, inPct: 8, outPct: 2 },
      trace: [
        ["1. Komplexität", "S — 1 Role-Skill-Datei (surveyor.md) + 12 Eval-Fälle."],
        ["2. Provider-Fit", "Prompt-/Role-Skill-Formulierung bevorzugt Claude Opus (m)."],
        ["3. Quota-Lage", "Claude Weekly 2%."],
        ["4. Tier-Wahl", "Medium (m) ausreichend."],
        ["5. Verifikation", "Ist 0.62M tok ($0.44) exakt im S-Korridor."]
      ]
    },
    "AGT-4852": {
      complexity: "S",
      tokensEst: "0.4–0.8M tok",
      costEst: "$0.25–$0.55",
      actual: "0.51M tok ($0.34)",
      calibClass: "badge-success",
      calibLabel: "✓ Im P50–P80 Korridor",
      model: "Codex · gpt-6.2-sol (m)",
      tokSplit: { inTok: "46k", outTok: "9k", cacheTok: "455k", cachePct: 89, inPct: 9, outPct: 2 },
      trace: [
        ["1. Komplexität", "S — Infra-Runbook & Auto-Review-Owner-Wiederherstellung."],
        ["2. Provider-Fit", "Codex (m) stark bei CLI-/Host-Healthchecks."],
        ["3. Quota-Lage", "Codex Weekly 14%."],
        ["4. Tier-Wahl", "Medium (m)."],
        ["5. Verifikation", "Ist 0.51M tok ($0.34) im S-Korridor."]
      ]
    }
  };

  var TEAM_MEMBERS = {
    mira: { id: "mira", name: "Mira", role: "Steward", shortRole: "Steward", kind: "agent", tone: "slate", icon: "compass" },
    theo: { id: "theo", name: "Theo", role: "Quota Architect", shortRole: "Quota Architect", kind: "agent", tone: "indigo", icon: "layers" },
    nina: { id: "nina", name: "Nina", role: "Platform Architect", shortRole: "Platform Architect", kind: "agent", tone: "indigo", icon: "server" },
    clara: { id: "clara", name: "Clara", role: "Concept-Fit Reviewer", shortRole: "Concept-Fit", kind: "agent", tone: "emerald", icon: "check-circle" },
    viktor: { id: "viktor", name: "Viktor", role: "Security Reviewer", shortRole: "Security", kind: "agent", tone: "emerald", icon: "shield" },
    paula: { id: "paula", name: "Paula", role: "Prompt Steward", shortRole: "Prompt Steward", kind: "agent", tone: "violet", icon: "sparkles" },
    emil: { id: "emil", name: "Emil", role: "Evaluator", shortRole: "Evaluator", kind: "agent", tone: "emerald", icon: "gauge" },
    lina: { id: "lina", name: "Lina", role: "UX Designer", shortRole: "UX Designer", kind: "agent", tone: "cyan", icon: "pen" },
    jonas: { id: "jonas", name: "Jonas", role: "Visual Reviewer", shortRole: "Visual Review", kind: "agent", tone: "teal", icon: "eye" },
    max: { id: "max", name: "Max", role: "SRE Operator", shortRole: "SRE Operator", kind: "agent", tone: "amber", icon: "terminal" },
    pulse: { id: "pulse", name: "Pulse", role: "Watchdog", shortRole: "Watchdog", kind: "agent", tone: "slate", icon: "activity" },
    felix: { id: "felix", name: "Felix", role: "Delivery Engineer", shortRole: "Delivery Eng.", kind: "agent", tone: "blue", icon: "git-branch" },
    lukas: { id: "lukas", name: "Lukas", role: "Frontend Engineer", shortRole: "Frontend Eng.", kind: "agent", tone: "blue", icon: "code" },
    hana: { id: "hana", name: "Hana", role: "Code Reviewer", shortRole: "Code Review", kind: "agent", tone: "emerald", icon: "git-pr" },
    sara: { id: "sara", name: "Sara", role: "Researcher", shortRole: "Researcher", kind: "agent", tone: "violet", icon: "search" },
    runner: { id: "runner", name: "CI Runner", role: "Build & Test", shortRole: "Build & Test", kind: "agent", tone: "slate", icon: "cpu" },
    robert_owner: { id: "robert_owner", name: "Robert", role: "Owner", shortRole: "Owner", kind: "human", tone: "accent", icon: "user-check" },
    robert_ops: { id: "robert_ops", name: "Robert", role: "Operator", shortRole: "Operator", kind: "human", tone: "accent", icon: "user-cog" }
  };

  function teamIconSvg(iconName) {
    var paths = {
      compass: '<circle cx="8" cy="8" r="6"/><polygon points="10.2 5.8 9 9 5.8 10.2 7 7 10.2 5.8"/>',
      layers: '<polygon points="8 2 14 5 8 8 2 5 8 2"/><polyline points="2 8 8 11 14 8"/><polyline points="2 11 8 14 14 11"/>',
      server: '<rect x="2" y="2.5" width="12" height="4.5" rx="1.2"/><rect x="2" y="9" width="12" height="4.5" rx="1.2"/><line x1="4.5" y1="4.75" x2="4.6" y2="4.75"/><line x1="4.5" y1="11.25" x2="4.6" y2="11.25"/>',
      "check-circle": '<circle cx="8" cy="8" r="6"/><polyline points="5.4 8.2 7.2 10 10.8 6.2"/>',
      shield: '<path d="M8 2L13 4.2V7.8C13 11 10.8 13.4 8 14.3C5.2 13.4 3 11 3 7.8V4.2L8 2Z"/><polyline points="6 8 7.5 9.5 10.3 6.6"/>',
      sparkles: '<path d="M8 2L9.2 5.8L13 7L9.2 8.2L8 12L6.8 8.2L3 7L6.8 5.8L8 2Z"/><line x1="12.5" y1="2.5" x2="12.5" y2="4.5"/><line x1="11.5" y1="3.5" x2="13.5" y2="3.5"/>',
      gauge: '<path d="M3 11.5A5.5 5.5 0 1 1 13 11.5"/><line x1="8" y1="9" x2="10.8" y2="6.2"/><circle cx="8" cy="9.2" r="1"/>',
      pen: '<path d="M11.2 2.5L13.5 4.8L5.6 12.7L2.5 13.5L3.3 10.4L11.2 2.5Z"/>',
      eye: '<path d="M1.8 8C3.1 5.3 5.3 4 8 4C10.7 4 12.9 5.3 14.2 8C12.9 10.7 10.7 12 8 12C5.3 12 3.1 10.7 1.8 8Z"/><circle cx="8" cy="8" r="2"/>',
      terminal: '<polyline points="3 5.2 6.2 8 3 10.8"/><line x1="7.5" y1="11" x2="13" y2="11"/>',
      activity: '<polyline points="1.8 8 4.2 8 5.8 3.8 8.2 12.2 10.2 6.5 11.6 8 14.2 8"/>',
      "git-branch": '<circle cx="4.5" cy="3.8" r="1.5"/><circle cx="4.5" cy="12.2" r="1.5"/><circle cx="11.5" cy="5.5" r="1.5"/><line x1="4.5" y1="5.3" x2="4.5" y2="10.7"/><path d="M4.5 10.7C4.5 8.5 11.5 9 11.5 7"/>',
      code: '<polyline points="5.5 4.5 2.2 8 5.5 11.5"/><polyline points="10.5 4.5 13.8 8 10.5 11.5"/><line x1="9" y1="3.5" x2="7" y2="12.5"/>',
      "git-pr": '<circle cx="4.5" cy="3.8" r="1.5"/><circle cx="4.5" cy="12.2" r="1.5"/><circle cx="11.5" cy="12.2" r="1.5"/><line x1="4.5" y1="5.3" x2="4.5" y2="10.7"/><path d="M8.5 3.8H10.5A1 1 0 0 1 11.5 4.8V10.7"/>',
      search: '<circle cx="7" cy="7" r="4.5"/><line x1="10.3" y1="10.3" x2="13.8" y2="13.8"/>',
      cpu: '<rect x="4" y="4" width="8" height="8" rx="1.2"/><line x1="6.5" y1="1.8" x2="6.5" y2="4"/><line x1="9.5" y1="1.8" x2="9.5" y2="4"/><line x1="6.5" y1="12" x2="6.5" y2="14.2"/><line x1="9.5" y1="12" x2="9.5" y2="14.2"/><line x1="1.8" y1="6.5" x2="4" y2="6.5"/><line x1="1.8" y1="9.5" x2="4" y2="9.5"/><line x1="12" y1="6.5" x2="14.2" y2="6.5"/><line x1="12" y1="9.5" x2="14.2" y2="9.5"/>',
      "user-check": '<circle cx="6.2" cy="5.2" r="2.6"/><path d="M2.2 13.5C2.5 11.1 4.2 9.8 6.2 9.8C8.2 9.8 9.9 11.1 10.2 13.5"/><polyline points="10.5 7.5 12 9 14.5 6.2"/>',
      "user-cog": '<circle cx="6.5" cy="5.2" r="2.6"/><path d="M2.4 13.5C2.7 11.1 4.4 9.8 6.5 9.8C8.1 9.8 9.5 10.6 10.2 12"/><circle cx="12.2" cy="11.2" r="1.8"/><line x1="12.2" y1="8.4" x2="12.2" y2="9.4"/>'
    };
    return '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.65" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' + (paths[iconName] || paths.compass) + "</svg>";
  }

  function getTeamMember(id) {
    return TEAM_MEMBERS[id] || TEAM_MEMBERS.mira;
  }

  function formatTeamLabel(id) {
    var m = getTeamMember(id);
    return m.name + " (" + m.role + ")";
  }

  function renderTeamChip(id, opts) {
    opts = opts || {};
    var m = getTeamMember(id);
    var cls = opts.gantt ? "gantt-role-chip" : "team-chip";
    if (m.kind === "human") cls += " human";
    var roleText = opts.showRole === false ? "" : '<span class="tm-chip-role">· ' + escapeHtml(m.shortRole || m.role) + "</span>";
    var prefixText = opts.prefix ? '<span class="tm-chip-role" style="margin-right:2px;">' + escapeHtml(opts.prefix) + ":</span>" : "";
    return (
      '<span class="' + cls + '" title="' + escapeHtml(m.name + " · " + m.role) + '">' +
      '  <span class="tm-mini-ico tm-tone-' + m.tone + '">' + teamIconSvg(m.icon) + "</span>" +
      prefixText +
      '  <span class="tm-chip-name">' + escapeHtml(m.name) + "</span>" +
      roleText +
      "</span>"
    );
  }

  function renderTeamHandoverStepper(team) {
    var stages = [
      { stage: "Qualifiziert", id: team.qualifiedBy, state: "done" },
      { stage: "Autor", id: team.author, state: "done" },
      { stage: "Prüfung", id: team.reviewer, state: team.reviewerPending ? "pending" : "done" },
      { stage: "Jetzt dran", id: team.waitingOn, state: "active" }
    ];
    return (
      '<div class="team-stepper" role="region" aria-label="Beteiligte Teammitglieder &amp; Übergabe">' +
      stages.map(function (st, idx) {
        var m = getTeamMember(st.id);
        var isCur = st.state === "active";
        var isPend = st.state === "pending";
        var connHtml = "";
        if (idx > 0) {
          var connCls = isCur ? "active" : (isPend ? "pending" : "done");
          connHtml = '<span class="team-stepper-conn ' + connCls + '" aria-hidden="true"></span>';
        }
        var cls = "team-stepper-step" + (isCur ? " is-current" : (isPend ? " is-pending" : " is-done"));
        var askAttr = isCur ? "" : ' data-ask-member="' + escapeHtml(m.id) + '"';
        var tip = isCur
          ? (st.stage + ": " + m.name + " (" + m.role + ")")
          : ("Klick: Rückfrage an " + m.name + " (" + m.role + ") starten");
        return (
          connHtml +
          '<button type="button" class="' + cls + '"' + askAttr + ' title="' + escapeHtml(tip) + '">' +
          '  <span class="tm-step-avatar tm-tone-' + m.tone + '">' +
          teamIconSvg(m.icon) +
          (st.state === "done" ? '<span class="tm-step-check" aria-hidden="true">✓</span>' : "") +
          "  </span>" +
          '  <span class="tm-step-text">' +
          '    <span class="tm-step-eyebrow">' + escapeHtml(st.stage) + (isPend ? " · offen" : "") + "</span>" +
          '    <span class="tm-step-who"><span class="tm-step-name">' + escapeHtml(m.name) + '</span><span class="tm-step-role">' + escapeHtml(m.shortRole || m.role) + "</span></span>" +
          "  </span>" +
          "</button>"
        );
      }).join("") +
      "</div>"
    );
  }

  var TASK_LIFECYCLES = {
    "AGT-5114": {
      type: "Concept / Report",
      codeMode: "Nicht-Code",
      escalated: false,
      completionLabel: "Approved & 10 Tasks erstellt",
      steps: [
        { label: "Brief", ownerId: "mira", state: "done" },
        { label: "Code-Inventur", ownerId: "theo", state: "done" },
        { label: "Dossier-Entwurf", ownerId: "theo", state: "done" },
        { label: "Visual & Concept-Fit", ownerId: "clara", state: "done" },
        { label: "Owner Sight Review (0/8)", ownerId: "robert_owner", state: "current" },
        { label: "Freigegeben", ownerId: "robert_owner", state: "pending" }
      ]
    },
    "AGT-5127": {
      type: "Code (Bug)",
      codeMode: "Code",
      escalated: false,
      completionLabel: "Integrated → DEV → PROD",
      steps: [
        { label: "Ready", ownerId: "mira", state: "done" },
        { label: "Coding run", ownerId: "lukas", state: "done" },
        { label: "Build & Test Gate", ownerId: "runner", state: "done" },
        { label: "Code-Review (Auto)", ownerId: "hana", state: "current" },
        { label: "Human review", ownerId: "robert_owner", state: "pending" },
        { label: "Integration", ownerId: "felix", state: "pending" }
      ]
    },
    "AGT-4930": {
      type: "Prototype / UI",
      codeMode: "Hybrid (UI-Code + Visual)",
      escalated: true,
      completionLabel: "Adopted as Blueprint",
      steps: [
        { label: "Brief", ownerId: "mira", state: "done" },
        { label: "Baseline-Check (0ca83329)", ownerId: "lina", state: "escalated" },
        { label: "Canvas Build", ownerId: "lina", state: "pending" },
        { label: "Visual Parity", ownerId: "jonas", state: "pending" },
        { label: "Owner Design Walk", ownerId: "robert_owner", state: "pending" },
        { label: "Adopted", ownerId: "robert_owner", state: "pending" }
      ]
    },
    "AGT-4937": {
      type: "Prototype / UI",
      codeMode: "Hybrid (UI-Code + Visual)",
      escalated: false,
      completionLabel: "Adopted as Blueprint",
      steps: [
        { label: "Brief", ownerId: "mira", state: "current" },
        { label: "Canvas Build", ownerId: "lina", state: "pending" },
        { label: "Visual Parity", ownerId: "jonas", state: "pending" },
        { label: "Owner Design Walk", ownerId: "robert_owner", state: "pending" },
        { label: "Adopted", ownerId: "robert_owner", state: "pending" }
      ]
    },
    "AGT-4979": {
      type: "Research / Audit",
      codeMode: "Nicht-Code (Read-only)",
      escalated: false,
      completionLabel: "Concluded (Decision Record)",
      steps: [
        { label: "Scoped", ownerId: "mira", state: "done" },
        { label: "Benchmark-Run (12 Fälle)", ownerId: "sara", state: "done" },
        { label: "Evidenz-Prüfung", ownerId: "emil", state: "done" },
        { label: "Findings bereit", ownerId: "robert_owner", state: "current" },
        { label: "Ausgewertet", ownerId: "robert_owner", state: "pending" }
      ]
    },
    "DEC-INST-159": {
      type: "General / Change",
      codeMode: "Nicht-Code · Generisch",
      escalated: false,
      completionLabel: "Approved & Aktiviert (v1.4)",
      steps: [
        { label: "Qualify", ownerId: "mira", state: "done" },
        { label: "Draft / Update", ownerId: "paula", state: "done" },
        { label: "Eval Pass (12/12)", ownerId: "emil", state: "done" },
        { label: "Owner Approve & Pin", ownerId: "robert_owner", state: "current" }
      ]
    },
    "AGT-4852": {
      type: "Ops / Intervention",
      codeMode: "Betrieb / Infra",
      escalated: true,
      completionLabel: "Verified / Resolved",
      steps: [
        { label: "Detected", ownerId: "pulse", state: "done" },
        { label: "Pre-Check", ownerId: "max", state: "done" },
        { label: "Owner-Recovery", ownerId: "robert_ops", state: "escalated" },
        { label: "Health-Check", ownerId: "max", state: "pending" },
        { label: "Gelöst", ownerId: "robert_ops", state: "pending" }
      ]
    }
  };

  var TASK_EVIDENCE_DATA = {
    "AGT-5114": {
      codeReview: { required: false, reason: "Nicht-Code-Task (Concept-Dossier) — kein Build-/Code-Review-Gate; stattdessen Visual & Concept-Fit." },
      aspects: [
        ["concept-fit", "Pass", "badge-success", "Alle Pflichtabschnitte, F2-Diagramm und QD-1..QD-10 Tasks vorhanden."],
        ["sight-review", "Awaiting", "badge-blue", "Wartet auf Owner-Entscheidung über 8 offene Blöcke."]
      ],
      disagreements: "2 Signalpaare weichen ab (worktree uncommitted docs vs. pipeline.completed:false), als ausgeliefert gewertet.",
      captures: [
        { id: "c1", file: "top-1280-dark.png", mode: "dark", label: "Hero + 5 KPIs (1280px Dark)", note: "Hoher Kontrast, alle 5 KPIs ohne Clipping" },
        { id: "c2", file: "top-1280-light.png", mode: "light", label: "Hero + 5 KPIs (1280px Light)", note: "Saubere Pill-Nav ohne Overflow" },
        { id: "c3", file: "case-1280-light.png", mode: "light", label: "Case & F1 Stacked Bar", note: "Legende & Reset-Zeiten klar" },
        { id: "c4", file: "loop-1280-dark.png", mode: "dark", label: "F2 Decision Loop SVG (Dark)", note: "Top-Padding für „outside grant“ korrigiert" },
        { id: "c5", file: "open-decisions-390-light.png", mode: "light", label: "Open Decisions (390px Mobile)", note: "Kein horizontaler Umbruch auf Mobile" }
      ]
    },
    "AGT-5127": {
      codeReview: {
        required: true,
        verdict: "Auto review läuft · 0 kritische Blocker",
        gate: "Build & Unit-Specs: 42 / 42 passed (52s)",
        coverage: "Line Coverage: 94% (+3% auf task-resource-prefetch.service.ts)",
        findings: [
          { id: "F-1", severity: "Minor", file: "task-resource-prefetch.service.ts:L61", text: "Prüfen, ob `reason === undefined` bei zwei aufeinanderfolgenden Fehlern stabil als identisch gewertet wird." },
          { id: "F-2", severity: "Info", file: "task-resource-status.component.spec.ts:L14", text: "Test deckt `/details/review` ab; Analog-Test für `/details/git` ergänzt." }
        ]
      },
      aspects: [
        ["code-review", "Running", "badge-blue", "Prüft Idempotenz der Revalidierung bei Poll-Timeouts."],
        ["build-test-gate", "Pass", "badge-success", "42/42 Unit-Specs grün."]
      ],
      disagreements: "Keine Signal-Konflikte.",
      captures: [
        { id: "c6", file: "banner-steady-1280.png", mode: "light", label: "Resource Banner nach Fix (1280px)", note: "Kein Flackern bei 10× identischem stale-Poll" }
      ]
    },
    "AGT-4930": {
      codeReview: {
        required: true,
        verdict: "Ausstehend (geparkt vor Code-Änderungen)",
        gate: "git diff --check: clean (0 Konflikte)",
        coverage: "Noch keine Produktcode-Änderung",
        findings: [
          { id: "F-3", severity: "Info", file: "results/needs-input.md", text: "Baseline `0ca83329` fehlt im Worktree — nach Entblockung erfolgt UI-Review gegen R1–R9." }
        ]
      },
      aspects: [
        ["baseline-precheck", "Blocked", "badge-danger", "Fehlende lokale Baseline 0ca83329."],
        ["style-R1-R9", "Pending", "badge-neutral", "Läuft nach Canvas-Build."]
      ],
      disagreements: "Keine — klarer Missing-Input-Park.",
      captures: [
        { id: "c7", file: "expanded-card-before.png", mode: "light", label: "Ist-Zustand Expanded Card", note: "Zu hohe Badge-Dichte vor Vereinfachung" }
      ]
    },
    "AGT-4937": {
      codeReview: {
        required: true,
        verdict: "Geplant (Shared Canvas Shell)",
        gate: "Preparation check: ready",
        coverage: "Style-Rules R1–R9 Zielprüfung",
        findings: []
      },
      aspects: [
        ["style-R1-R9", "Pending", "badge-neutral", "Prüft Maximize-Mode & Fit-Skalierung."]
      ],
      disagreements: "Keine.",
      captures: [
        { id: "c8", file: "canvas-fit-1280.png", mode: "light", label: "Shared Canvas Fit (1280px)", note: "Kein horizontaler Scrollbar" }
      ]
    },
    "AGT-4979": {
      codeReview: { required: false, reason: "Nicht-Code-Task (Research & Comparison Run) — Evidenz besteht aus reproduzierbaren Vergleichsläufen." },
      aspects: [
        ["reproducibility", "Pass", "badge-success", "12 identische historische Fälle unter v1.2 & v1.3 gelaufen."],
        ["cost-audit", "Pass", "badge-success", "Kosten zuerst ausgewiesen ($1.72 total, -8% pro Run unter v1.3)."]
      ],
      disagreements: "Keine Signal-Konflikte.",
      captures: []
    },
    "DEC-INST-159": {
      codeReview: { required: false, reason: "Text-/Prompt-Änderung — verifiziert über Prompt-Diff & 12 Eval-Cases statt Build-Gate." },
      aspects: [
        ["prompt-eval", "Pass", "badge-success", "12/12 Cases bestanden · Ø 8% weniger Output-Tokens."]
      ],
      disagreements: "Keine.",
      captures: []
    },
    "AGT-4852": {
      codeReview: { required: false, reason: "Ops / Infra-Intervention — Pre-/Post-Healthcheck statt Code-Review." },
      aspects: [
        ["infra-health", "Escalated", "badge-danger", "Auto Review hatte 30 min keinen aktiven Owner."]
      ],
      disagreements: "Last run timestamp 2026-12-10 08:14 UTC bestätigt.",
      captures: []
    }
  };

  var CALIBRATION_TIERS = [
    { tier: "S", desc: "1 Schicht · 1–3 Dateien · klares Repro", estTok: "0.7–1.4M", actualMed: "1.02M", estCost: "$0.50–$1.05", actualMedCost: "$0.72", hitRate: "84%", drift: "+2%", status: "✓ Kalibriert", statusCls: "badge-success" },
    { tier: "M", desc: "2 Schichten · UI+API oder Policy", estTok: "1.4–2.7M", actualMed: "2.10M", estCost: "$1.10–$2.10", actualMedCost: "$1.62", hitRate: "79%", drift: "+7%", status: "✓ Kalibriert", statusCls: "badge-success" },
    { tier: "L", desc: "3+ Schichten · >6 Dateien · Visual/State", estTok: "2.3–4.1M", actualMed: "3.45M", estCost: "$1.90–$3.40", actualMedCost: "$2.75", hitRate: "71%", drift: "+14%", status: "↻ Faktor +12% prüfen", statusCls: "badge-warning" },
    { tier: "Concept", desc: "Inventur + SVG + Visual Captures + Dossier", estTok: "12.0–18.0M", actualMed: "18.40M", estCost: "$6.50–$10.50", actualMedCost: "$9.35", hitRate: "64%", drift: "+18%", status: "↻ P80 auf 20M heben", statusCls: "badge-warning" }
  ];

  var CALIBRATION_CARDS = [
    { id: "AGT-5127", type: "Bug · S", est: "0.8–1.4M tok ($0.55–$1.05)", actual: "1.06M ($0.74) · In 42k / Out 13k / 95%C", model: "Claude · opus-5.5 (m)", verdict: "✓ Im Korridor · 1st-Pass", cls: "badge-success" },
    { id: "AGT-5114", type: "Concept · L", est: "12.0–18.0M tok ($6.50–$10.50)", actual: "19.92M ($9.68) · In 620k / Out 160k / 96%C", model: "Claude · opus-5.5 (h)", verdict: "▲ +11% über P80 (Visual Captures)", cls: "badge-warning" },
    { id: "AGT-5125", type: "Feature · M", est: "1.4–2.6M tok ($1.10–$2.00)", actual: "2.15M ($1.68) · In 130k / Out 28k / 93%C", model: "Codex · gpt-6.2-sol (m)", verdict: "✓ Im Korridor · 1st-Pass", cls: "badge-success" },
    { id: "AGT-4930", type: "Prototype · M", est: "1.6–2.8M tok ($1.20–$2.10)", actual: "388k ($0.16) · In 52k / Out 8k / 84%C", model: "Codex · gpt-6.2-sol (m)", verdict: "⏸ Geparkt (Missing input)", cls: "badge-neutral" }
  ];

  var BOARD_CARDS = [
    { id: "AGT-5114", title: "Concept: the team distributes cards across providers by quota", lane: "Human review", col: "decide", type: "Concept", tags: ["Dossiers and documentation", "Quota"], complexity: "L", tokensBand: "12–18M tok", model: "Opus 5.5 (h)", project: "AGT" },
    { id: "AGT-5048", title: "Concept: lightweight demo websites with internal URLs", lane: "Human review", col: "decide", type: "Concept", tags: ["Websites", "Dossiers and documentation"], complexity: "L", tokensBand: "10–16M tok", model: "Opus 5.5 (h)", project: "AGT" },
    { id: "AGT-4930", title: "Evaluate GitHub design skills and simplify expanded cards in vNext prototype", lane: "Escalated", col: "decide", type: "Prototype", tags: ["UI / UX", "Dossiers and documentation"], complexity: "M", tokensBand: "1.6–2.8M tok", model: "Codex (m)", project: "AGT" },
    { id: "AGT-5007", title: "Messages during a running turn: queued follow-ups and Send now (CH-6)", lane: "Escalated", col: "decide", type: "Feature", tags: ["Chat UI"], complexity: "M", tokensBand: "1.5–2.6M tok", model: "Opus 5.5 (m)", project: "AGT" },
    { id: "AGT-5052", title: "Delivered skills in the run's version set", lane: "Escalated", col: "decide", type: "Bug", tags: ["Delivery chain"], complexity: "S", tokensBand: "0.8–1.4M tok", model: "Codex (m)", project: "AGT" },
    { id: "AGT-5127", title: "Card resource banners stay steady while a resource reloads with the same state", lane: "Auto review", col: "run", type: "Bug", tags: ["Task and board UI"], complexity: "S", tokensBand: "0.8–1.4M tok", model: "Opus 5.5 (m)", project: "AGT" },
    { id: "AGT-4937", title: "Private prototype: maximize every shared canvas with its context panel", lane: "Preparation", col: "plan", type: "Prototype", tags: ["UI / UX", "Task and board UI"], complexity: "L", tokensBand: "2.2–3.8M tok", model: "Opus 5.5 (m)", project: "AGT" },
    { id: "AGT-5076", title: "Skill library view: installed skills, versions and cards that used them", lane: "Ready", col: "plan", type: "Feature", tags: ["UI / UX"], complexity: "M", tokensBand: "1.4–2.4M tok", model: "Opus 5.5 (m)", project: "AGT" },
    { id: "AGT-5010", title: "Structured questions with option buttons (chat parity CH-9)", lane: "Ready", col: "plan", type: "Feature", tags: ["Chat UI"], complexity: "M", tokensBand: "1.5–2.5M tok", model: "Opus 5.5 (m)", project: "AGT" },
    { id: "AGT-4899", title: "AGT prototype: scale across workspaces, taskboard and linked knowledge", lane: "Backlog", col: "plan", type: "Prototype", tags: ["UI / UX", "Task and board UI"], complexity: "L", tokensBand: "2.5–4.2M tok", model: "Opus 5.5 (h)", project: "AGT" },
    { id: "AGT-4979", title: "Comparison run for prompts and skills: old vs new on recent cases, cost shown first", lane: "Human review", col: "decide", type: "Research", tags: ["Evaluation", "Cost"], complexity: "M", tokensBand: "1.8–3.2M tok", model: "Codex (m)", project: "AGT" },
    { id: "DEC-INST-159", title: "Change agent role surveyor: tightened discovery scope & output schema", lane: "Human review", col: "decide", type: "Prompt", tags: ["Instructions", "Skills"], complexity: "S", tokensBand: "0.5–0.9M tok", model: "Opus 5.5 (m)", project: "AGT" },
    { id: "AGT-4852", title: "Auto Review had no active owner for 30 minutes — recover review runner", lane: "Escalated", col: "decide", type: "Ops", tags: ["Operations", "Reliability"], complexity: "S", tokensBand: "0.4–0.8M tok", model: "Codex (m)", project: "AGT" },
    { id: "AGT-5125", title: "Studio publishes its Dossier commits through the integration lane", lane: "Integrated", col: "delivery", type: "Feature", tags: ["Delivery chain", "Dossiers and documentation"], complexity: "M", tokensBand: "1.4–2.6M tok", model: "Codex (m)", project: "AGT" },
    { id: "AGT-5123", title: "Git state index of Agent Studio runs after an API restart", lane: "Integrated", col: "delivery", type: "Bug", tags: ["Reliability"], complexity: "S", tokensBand: "0.7–1.2M tok", model: "Codex (m)", project: "AGT" }
  ];

  var DECISIONS_ITEMS = [
    {
      id: "AGT-5114",
      group: "Human review",
      category: "Concept review",
      age: "14m waiting",
      waitHours: 0.25,
      type: "Concept",
      complexity: "L",
      tokensBand: "12–18M tok (Ist 19.92M)",
      costNum: 9.68,
      model: "Opus 5.5 · high",
      pipelineSummary: "7/9 passed · integrated draft",
      evidenceSummary: "1 commit · 7 captures · concept-fit PASS",
      plannedCount: 10,
      dossierId: "AGT-W3502",
      team: {
        qualifiedBy: "mira",
        author: "theo",
        reviewer: "clara",
        waitingOn: "robert_owner",
        handoffNext: "Erzeugt 10 Tasks (QD-1..QD-10) für Engineering"
      },
      title: "Concept: the team distributes cards across providers by quota",
      operatorNote: "Empfehlung von Theo (Quota Architect) · geprüft von Clara (Concept-Fit Reviewer): „Dossier AGT-W3502 geliefert (7 Visual Captures, F2 Loop, 10 Tasks QD-1..QD-10). 8 Empfehlungen vorausgewählt — bitte prüfen, bestätigen oder im Reader nachschärfen.“",
      summaryMd: "Dossier `AGT-W3502` ready for reading (`8` decisions, `10` planned tasks `QD-1`..`QD-10`).",
      longDetail: "All 8 decisions have pre-selected recommendations; none confirmed by Owner yet.",
      inlinePlaceholder: "Entscheidung begründen oder Constraint ergänzen…",
      targetRoute: "#task/AGT-5114",
      relatedWork: [
        { id: "QD-1..QD-5", label: "Admission & Fit-Policy Rules (5 Tasks)", status: "Planned" },
        { id: "QD-6..QD-10", label: "Quota Steward & Dashboard Integration (5 Tasks)", status: "Planned" }
      ]
    },
    {
      id: "AGT-5048",
      group: "Human review",
      category: "Concept review",
      age: "1d waiting",
      waitHours: 24,
      type: "Concept",
      complexity: "L",
      tokensBand: "10–16M tok",
      costNum: 8.15,
      model: "Opus 5.5 · high",
      pipelineSummary: "8/9 passed · 7 open decisions",
      evidenceSummary: "2 commits · 5 captures · preview live",
      plannedCount: 7,
      dossierId: "AGT-W3501",
      team: {
        qualifiedBy: "mira",
        author: "nina",
        reviewer: "viktor",
        waitingOn: "robert_owner",
        handoffNext: "Startet AGT-DEV Demo Hosting Rollout"
      },
      title: "Concept: lightweight demo websites with internal URLs, and trying team types",
      operatorNote: "Empfehlung von Nina (Platform Architect) · geprüft von Viktor (Security Reviewer): „Demo-Hosting-Konzept AGT-W3501 mit internem URL-Routing und Test-Instanz-Rehearsals bereit. 7 offene Owner-Entscheidungen.“",
      summaryMd: "Dossier `AGT-W3501` ready with `7` open decisions and internal preview routing proposal.",
      longDetail: "Includes demo hosting architecture and isolated rehearsal lanes.",
      inlinePlaceholder: "Hinweis für AGT-5048 eingeben…",
      targetRoute: "#task/AGT-5114",
      options: [
        { key: "A", label: "Interne *.omgai.dev Demo-URLs mit Auth-Session-Bypass freigeben", reason: "Schneller Review-Einstieg ohne separate Deploy-Tokens.", recommended: true },
        { key: "B", label: "Nur explizit getaggte PR-Vorschauen lokal unter 127.0.0.1 hosten", reason: "Minimaler Surface, aber kein Team-Link-Sharing.", recommended: false }
      ],
      relatedWork: [
        { id: "AGT-W3501", label: "Internal Demo Hosting Specification", status: "Proposed" }
      ]
    },
    {
      id: "DEC-INST-159",
      group: "Human review",
      category: "General / Change",
      age: "2h waiting",
      waitHours: 2,
      type: "General",
      complexity: "S",
      tokensBand: "0.5–0.9M tok (Ist 0.62M)",
      costNum: 0.44,
      model: "Opus 5.5 · medium",
      pipelineSummary: "3/4 passed · 12/12 eval pass",
      evidenceSummary: "12/12 evals PASS · -8.2% tokens",
      plannedCount: 1,
      dossierId: "AGT-4979",
      team: {
        qualifiedBy: "mira",
        author: "paula",
        reviewer: "emil",
        waitingOn: "robert_owner",
        handoffNext: "Aktiviert surveyor.md v1.4 (Canary / Pin)"
      },
      title: "General / Change: tighten surveyor.md (v1.4) for R3 counts & In-Place code",
      operatorNote: "Qualifiziert durch Mira (Steward) · Empfehlung von Paula (Prompt Steward) · geprüft von Emil (Evaluator): „Alle 12 Eval-Fälle grün bei -8.5 % Kosten ($1.72 statt $1.88). Bereit für Canary oder 100 % Pin.“",
      summaryMd: "Qualified as General / Change by **Mira (Steward)**. `surveyor.md v1.4` passed `12/12` regression cases.",
      longDetail: "Prompt diff validated against R3 count guard & In-Place Code Explorer rules. Audited via AGT-4979.",
      inlinePlaceholder: "Rollout-Hinweis (z. B. 25% Canary oder 100% Pin)…",
      targetRoute: "#task/DEC-INST-159",
      options: [
        { key: "A", label: "v1.4 als Standard pinnen (100 % aktive Discovery-Runs)", reason: "Sofort -8.2 % Token-Bedarf bei 12/12 Pass.", recommended: true },
        { key: "B", label: "Canary Rollout (25 % Traffic) für 48h beobachten", reason: "Maximale Sicherheit vor komplettem Rollout.", recommended: false }
      ],
      relatedWork: [
        { id: "AGT-4979", label: "Benchmark Cost-Parity Audit (12 Cases)", status: "Verified" }
      ]
    },
    {
      id: "AGT-4930",
      group: "Escalated",
      category: "Missing input",
      age: "5d waiting",
      waitHours: 120,
      type: "Prototype",
      complexity: "M",
      tokensBand: "1.6–2.8M tok (Ist 388k)",
      costNum: 0.16,
      model: "Sol 6.2 · medium",
      pipelineSummary: "2/26 passed · parked on baseline check",
      evidenceSummary: "0 commits · git diff clean · parked",
      plannedCount: 2,
      team: {
        qualifiedBy: "mira",
        author: "lina",
        reviewer: "jonas",
        reviewerPending: true,
        waitingOn: "robert_ops",
        handoffNext: "Zurück an Lina (UX Designer · Canvas Build Attempt 2)"
      },
      title: "Evaluate GitHub design skills and simplify expanded cards in the local vNext prototype",
      operatorNote: "Qualifiziert durch Mira (Steward) · Hinweis von Lina (UX Designer): „Worktree fehlt Baseline 0ca83329 & AGT-4899-Log. Entblockung nötig: entweder exportierten Snapshot-Pfad angeben oder ohne lokalen Baseline-Diff auf aktuellen develop + vNext umschalten.“",
      summaryMd: "Needs access to **Robert's local prototype sessions** (`0ca83329`). `git diff --check` passed on clean worktree.",
      longDetail: "Full runner context: assigned worktree lacked baseline `0ca83329`, and operator CLI could not reach Studio to retrieve `AGT-4899` or the operator log.",
      inlinePlaceholder: "Baseline-Pfad oder Anweisung für Lina (UX Designer) eingeben…",
      targetRoute: "#task/AGT-4930",
      options: [
        { key: "A", label: "Ohne lokalen Snapshot auf aktuellem develop + vNext fortsetzen", reason: "Entblockt UX Designer sofort; nutzt aktuelle Design-Rules R1–R9.", recommended: true },
        { key: "B", label: "Manuellen Handoff-Pfad aus lokalem Export übergeben", reason: "Reproduziert exakten Ausgangszustand von 0ca83329.", recommended: false },
        { key: "C", label: "Mit AGT-4937 zusammenlegen (eine Shared-Canvas-Karte)", reason: "Vermeidet Doppelarbeit zwischen beiden Prototype-Karten.", recommended: false }
      ],
      relatedWork: [
        { id: "AGT-4937", label: "Shared Canvas & Context Panel", status: "Preparation" },
        { id: "AGT-4899", label: "vNext Workspace Scale Prototype", status: "Backlog" }
      ]
    },
    {
      id: "AGT-4852",
      group: "Escalated",
      category: "Review infrastructure",
      age: "14m stale",
      waitHours: 0.25,
      type: "Ops",
      complexity: "S",
      tokensBand: "0.4–0.8M tok (Ist 0.51M)",
      costNum: 0.34,
      model: "Sol 6.2 · medium",
      pipelineSummary: "2/3 passed · lease stale on slot-2",
      evidenceSummary: "3/3 pre-checks OK · 0 git locks",
      plannedCount: 1,
      team: {
        qualifiedBy: "pulse",
        author: "max",
        reviewer: "emil",
        waitingOn: "robert_ops",
        handoffNext: "Gibt slot-2 frei & routet Review an runner_72fa11"
      },
      title: "Reclaim orphaned Auto-Review Lease on runner_bac5bc & harden watchdog heartbeat",
      operatorNote: "Alert von Pulse (Watchdog) · Vorprüfung durch Max (SRE Operator): „PID 48120 auf slot-2 reagiert seit 14 Min nicht (0 % CPU, 0 dirty Git-Locks). Lease-Force-Reclaim & Standby-Failover vorbereitet.“",
      summaryMd: "Stale worker lease (`PID 48120`) blocks `runner_bac5bc / slot-2`. Standby `runner_72fa11` healthy.",
      longDetail: "Last heartbeat 14m ago. Automated pre-check verified zero dirty worktree locks.",
      inlinePlaceholder: "Runbook-Freigabe oder Drain-Kommentar eingeben…",
      targetRoute: "#task/AGT-4852",
      options: [
        { key: "A", label: "Lease jetzt freigeben (Reclaim) & auf Standby runner_72fa11 fortsetzen", reason: "Minimale Ausfallzeit (~18s), kein Commit-Verlust.", recommended: true },
        { key: "B", label: "runner_bac5bc komplett drainen & offline prüfen", reason: "Maximale Isolation bei wiederholten Host-Ausfällen.", recommended: false }
      ],
      relatedWork: [
        { id: "SC-2", label: "Operations Playbook: Lease Reclaim", status: "Ready" }
      ]
    },
    {
      id: "AGT-5052",
      group: "Escalated",
      category: "Host environment",
      age: "12h waiting",
      waitHours: 12,
      type: "Bug",
      complexity: "S",
      tokensBand: "0.8–1.4M tok (Ist 0.92M)",
      costNum: 0.68,
      model: "Sol 6.2 · medium",
      pipelineSummary: "6/8 passed · push rejected on salvage",
      evidenceSummary: "Salvage commit 309e3022e gesichert",
      plannedCount: 2,
      team: {
        qualifiedBy: "mira",
        author: "felix",
        reviewer: "viktor",
        waitingOn: "robert_ops",
        handoffNext: "Bereinigt Worktree & stößt Retry an (SC-4)"
      },
      title: "Delivered skills in the run's version set (workflow push blocked)",
      operatorNote: "Empfehlung von Felix (Delivery Engineer) · Viktor (Security Reviewer): „GitHub App hat kein workflows-Recht für .github/workflows/installation-nightly.yml. Empfehlung: Workflow-Datei aus Patch entfernen, Code behalten & Remote-Worktree bereinigen.“",
      summaryMd: "Remote runner retained an **unsecured worktree** at `/home/agent/runner-work/PROJ-002/worktrees/AGT-5052` after rejected workflow push.",
      longDetail: "Push failure: GitHub App cannot update `.github/workflows/installation-nightly.yml` without `workflows` permission.",
      inlinePlaceholder: "Anweisung zu Workflow-Revert oder manuellem Push…",
      targetRoute: "#operations",
      options: [
        { key: "A", label: "Workflow-Änderung aus Branch entfernen, Code-Fix behalten & Retry", reason: "Sauber integrierbar ohne erweiterte GitHub-App-Rechte (SC-4).", recommended: true },
        { key: "B", label: "Patch exportieren & Remote-Worktree sofort löschen", reason: "Schließt Security-Finding ohne Merge.", recommended: false }
      ],
      relatedWork: [
        { id: "SC-4", label: "Worktree Security Quarantine Playbook", status: "Ready" }
      ]
    }
  ];

  var DOC_TYPE_META = {
    Plan: {
      badgeCls: "badge-blue",
      chipCls: "dt-plan",
      label: "Plan",
      desc: "Umsetzungsplan mit verknüpften Tasks & offenen Entscheidungen",
      icon: '<svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="2.5" y="2.5" width="11" height="11" rx="2"/><path d="M5.5 6h5M5.5 9h5M5.5 12h3"/></svg>'
    },
    Decision: {
      badgeCls: "badge-warning",
      chipCls: "dt-decision",
      label: "Decision",
      desc: "Verbindliche Architekturentscheidung & Guardrails (ohne Task-Split)",
      icon: '<svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="4" cy="4" r="1.8"/><circle cx="12" cy="4" r="1.8"/><circle cx="8" cy="12" r="1.8"/><path d="M4 5.8v2.2l4 2.2M12 5.8v2.2l-4 2.2"/></svg>'
    },
    Research: {
      badgeCls: "badge-purple",
      chipCls: "dt-research",
      label: "Research",
      desc: "Empirische Analyse, Benchmark & Thesen-Synthese",
      icon: '<svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="7" cy="7" r="4.2"/><path d="M10.2 10.2L14 14"/></svg>'
    },
    Guide: {
      badgeCls: "badge-info",
      chipCls: "dt-guide",
      label: "Guide",
      desc: "Referenz-Handbuch, Telemetrie- & Stilrichtlinie",
      icon: '<svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M2.5 3.5A2 2 0 0 1 4.5 2H8v11H4.5a2 2 0 0 0-2 1V3.5zM13.5 3.5A2 2 0 0 0 11.5 2H8v11h3.5a2 2 0 0 1 2 1V3.5z"/></svg>'
    },
    Story: {
      badgeCls: "badge-success",
      chipCls: "dt-story",
      label: "Story",
      desc: "End-to-End Nutzer- & Operator-Reise über Screens",
      icon: '<svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M3 2.5v11M3 3h8.5l-1.5 3 1.5 3H3"/></svg>'
    }
  };

  function renderDocTypeBadge(kind) {
    var m = DOC_TYPE_META[kind] || { badgeCls: "badge-neutral", icon: "", label: kind };
    return '<span class="doc-type-badge ' + m.badgeCls + '">' + m.icon + "<span>" + escapeHtml(m.label) + "</span></span>";
  }

  var DOCUMENTS_ITEMS = [
    {
      id: "AGT-W3502", kind: "Plan", col: "proposed",
      title: "Quota-aware distribution of cards across providers",
      tasksDone: 11, tasksTotal: 15, open: 8, confirmed: 0, age: "Heute", area: "Agent Studio",
      route: "#task/AGT-5114",
      summary: "Regelwerk + Quota-Steward entscheiden vor Window-Reset, welche bereiten Karten auf Codex/Claude verschoben werden.",
      linkedTasks: [
        { id: "AGT-5114", label: "Concept · Human review", route: "#task/AGT-5114" },
        { id: "AGT-5127", label: "Banner Auto Review", route: "#task/AGT-5127" },
        { id: "AGT-4979", label: "Eval Cost-Parity", route: "#task/AGT-4979" }
      ]
    },
    {
      id: "AGT-W3498", kind: "Plan", col: "draft",
      title: "Shared Canvas & Concept-Reader Shell (UI vNext)",
      tasksDone: 4, tasksTotal: 11, open: 4, confirmed: 2, age: "1d", area: "Task and board UI",
      route: "#task/AGT-4937",
      summary: "Führt Concept-Reader und Prototype-Canvas auf eine gemeinsame vollflächige Shell + Task-Companion zusammen.",
      linkedTasks: [
        { id: "AGT-4937", label: "Shared Canvas", route: "#task/AGT-4937" },
        { id: "AGT-4930", label: "Escalated vNext", route: "#task/AGT-4930" }
      ]
    },
    {
      id: "AGT-W3499", kind: "Plan", col: "proposed",
      title: "Team members as chat partners in the Studio chat",
      tasksDone: 27, tasksTotal: 40, open: 10, confirmed: 0, age: "1d", area: "Chat UI",
      route: "#decisions",
      summary: "Parallele Queue-Nachrichten, Option-Buttons und Inline-Attachments im Studio-Chat.",
      linkedTasks: [
        { id: "AGT-5007", label: "Queued Follow-ups", route: "#board" },
        { id: "AGT-5010", label: "Option Buttons", route: "#board" }
      ]
    },
    {
      id: "AGT-W3501", kind: "Plan", col: "proposed",
      title: "Internal demo hosting and AGT-DEV team rehearsals",
      tasksDone: 8, tasksTotal: 10, open: 7, confirmed: 0, age: "Heute", area: "Websites",
      route: "#decisions",
      summary: "Leichtgewichtige interne Vorschau-URLs mit isolierten Team-Rehearsal-Lanes.",
      linkedTasks: [
        { id: "AGT-5048", label: "Concept · 7 open", route: "#decisions" }
      ]
    },
    {
      id: "AGT-W3466", kind: "Plan", col: "delivery",
      title: "Elevated operator session from the terminal",
      tasksDone: 12, tasksTotal: 12, open: 0, confirmed: 0, age: "8d", area: "Security",
      route: "#operations",
      summary: "Abgesicherte CLI-/Watchdog-Eskalation mit Guardrails und Audit-Log.",
      linkedTasks: [
        { id: "AGT-4852", label: "Ops Lease Recovery", route: "#task/AGT-4852" },
        { id: "AGT-5052", label: "Worktree Security", route: "#operations" }
      ]
    },
    {
      id: "AGT-W3477", kind: "Plan", col: "delivery",
      title: "Codex-only installation & runner bootstrap",
      tasksDone: 4, tasksTotal: 4, open: 0, confirmed: 0, age: "8d", area: "Execution and runner",
      route: "#operations",
      summary: "Minimal-Setup für Umgebungen ohne Claude-API-Zugang.",
      linkedTasks: [
        { id: "AGT-5125", label: "Integration Lane", route: "#board" }
      ]
    },
    {
      id: "AGT-W3471", kind: "Plan", col: "current",
      title: "Deployment dashboard charts & calibration metrics",
      tasksDone: 10, tasksTotal: 10, open: 0, confirmed: 0, age: "8d", area: "Observation",
      route: "#insights",
      summary: "Cycle-Time-Verteilung ohne Ausreißer-Verzerrung + P50–P80 Schätz-Kalibrierung.",
      linkedTasks: [
        { id: "AGT-5123", label: "Git State Index", route: "#board" }
      ]
    },
    {
      id: "AGT-W78", kind: "Plan", col: "current",
      title: "Git facts off the request path",
      tasksDone: 12, tasksTotal: 12, open: 0, confirmed: 0, age: "9d", area: "Task and board UI",
      route: "#board",
      summary: "Asynchrone Git-Metadaten statt blockierender UI-Requests im Taskboard.",
      linkedTasks: [
        { id: "AGT-5127", label: "Steady Banners", route: "#task/AGT-5127" }
      ]
    },
    {
      id: "AGT-W60", kind: "Decision", col: "current",
      title: "Task and board UI decisions (R1–R9)",
      decisionStatus: "6/6 verbindlich", appliesTo: "Taskboard, Header, Sidebar (R1/R3/R6)", open: 0, confirmed: 6, age: "9d", area: "Task and board UI",
      route: "#style-system",
      summary: "Legt R1 (Links-Akzent nur Navigation), R3 (Zählerabgleich) und R6 (One primary surface per task type) verbindlich fest."
    },
    {
      id: "AGT-W3488", kind: "Decision", col: "proposed",
      title: "Provider Tier Equivalence & Metered Cap Policy",
      decisionStatus: "1 offen · Review", appliesTo: "Quota-Routing & Admission (SC-1)", open: 3, confirmed: 2, age: "2d", area: "Agent Studio",
      route: "#operations",
      summary: "Definiert gleichwertige Modell-Tiers zwischen Opus 5.5 und Codex 6.2 sowie $0-Schutz auf Metered Accounts."
    },
    {
      id: "AGT-W3460", kind: "Research", col: "draft",
      title: "Agent Studio read through Niklas Luhmann",
      evidenceSummary: "21 Quellen · Systemtheorie", outcomeTag: "3 Thesen zu Autopoiesis & Observation", open: 0, confirmed: 0, age: "36d", area: "Agent Studio",
      route: "#task/AGT-5114",
      summary: "Untersucht Feedback-Schleifen, Entscheidungsabsorption und blinde Flecken im Multi-Agenten-Betrieb."
    },
    {
      id: "AGT-W3495", kind: "Research", col: "delivery",
      title: "Benchmark: surveyor.md v1.2 vs. v1.3 Cost-Parity",
      evidenceSummary: "24 Läufe · 12 Studio Cases", outcomeTag: "-8.5 % Kosten · 12/12 Pass → DEC-INST-159", open: 0, confirmed: 0, age: "1d", area: "Observation",
      route: "#task/AGT-4979",
      summary: "Empirischer Nachweis, dass fokussiertes Module-Scoping 8.5 % Tokens spart ohne Call-Sites zu verlieren."
    },
    {
      id: "AGT-W58", kind: "Guide", col: "draft",
      title: "Observation: watcher, telemetry, project feed",
      scopeVersion: "v0.9.5 · 9 Abschnitte", verifiedAge: "Review offen", audience: "Operator & Telemetry", open: 0, confirmed: 0, age: "9d", area: "Observation",
      route: "#operations",
      summary: "Referenz-Leitfaden für Watchdog-Ticks, Stale-Lease-Erkennung (15m) und Event-Deduplizierung."
    },
    {
      id: "AGT-W44", kind: "Guide", col: "current",
      title: "Token-Economy & In-Place Code-Inspection Guide",
      scopeVersion: "v1.2 · Verifiziert", verifiedAge: "Geprüft vor 2d", audience: "Frontend & Review", open: 0, confirmed: 0, age: "4d", area: "Task and board UI",
      route: "#task/AGT-5127",
      summary: "Regelt In-Place Code-Explorer (Tree, Modulgrößen, Dependencies) statt externer Editor-Absprünge."
    },
    {
      id: "AGT-W3503", kind: "Story", col: "proposed",
      title: "Owner Morning Triage: 27 Entscheidungen in 3 Minuten",
      persona: "Owner", flowSummary: "Overview → Needs you → Reader (4 Screens)", validationState: "Prototyp live", open: 0, confirmed: 0, age: "Heute", area: "Agent Studio",
      route: "#overview",
      summary: "Zeigt den täglichen Einstieg vom ruhigen Control-Room Overview direkt in Concept-Dossiers und Unblock-Karten."
    },
    {
      id: "AGT-W3491", kind: "Story", col: "current",
      title: "Operator Incident Recovery ohne SSH (Lease & Worktree)",
      persona: "Operator", flowSummary: "Overview → Operations SC-2/SC-4 → Rollback", validationState: "Playbook aktiv", open: 0, confirmed: 0, age: "3d", area: "Execution and runner",
      route: "#operations",
      summary: "Schrittfolge vom Watchdog-Alarm bis zum verifizierten Dry-Run und 1-Klick-Rollback im Browser."
    },
    {
      id: "AGT-W3", kind: "Decision", col: "archived",
      title: "Board-Statusmodell v1: IST-Karte und historische Lanes",
      archivedReason: "Ersetzt durch AGT-W60 (R1–R9)", supersededBy: "AGT-W60", age: "29d", area: "Task and board UI"
    },
    {
      id: "AGT-W21", kind: "Plan", col: "archived",
      title: "Initiale VS-Code-Deep-Link Integration",
      archivedReason: "Verworfen — ersetzt durch In-Place Code-Explorer (UI-D13)", supersededBy: "AGT-W44", age: "22d", area: "Task and board UI"
    },
    {
      id: "AGT-W41", kind: "Research", col: "archived",
      title: "Stunden-Schätzung je Slice (Legacy Effort Model)",
      archivedReason: "Ersetzt durch datenbasierten P50–P80 Token-Korridor (UI-D11)", supersededBy: "AGT-W3471", age: "18d", area: "Observation"
    }
  ];

  var INSIGHTS_STAGES = [
    { name: "Preparation", cards: "340 cards", median: "4m", iqr: "44s–8.7m", p90: "1.1h", wait: "—", medMin: 4, p10Min: 0.7, p25Min: 1.5, p75Min: 8.7, p90Min: 66 },
    { name: "Queue wait", cards: "344 cards", median: "17.5m", iqr: "47s–8h", p90: "1.2d", wait: "100%", medMin: 17.5, p10Min: 0.8, p25Min: 4, p75Min: 480, p90Min: 1728 },
    { name: "Coding run", cards: "344 cards", median: "36.9m", iqr: "19.8m–1.2h", p90: "2h", wait: "—", medMin: 36.9, p10Min: 10, p25Min: 19.8, p75Min: 72, p90Min: 120 },
    { name: "Post-processing wait", cards: "344 cards", median: "34.9m", iqr: "11.8m–1.3h", p90: "2.4h", wait: "100%", medMin: 34.9, p10Min: 6, p25Min: 11.8, p75Min: 78, p90Min: 144 },
    { name: "Build/test gate", cards: "298 cards", median: "6.5m", iqr: "23s–9.2m", p90: "18.2m", wait: "0%", medMin: 6.5, p10Min: 0.4, p25Min: 2, p75Min: 9.2, p90Min: 18.2 },
    { name: "Review aspects", cards: "115 cards", median: "9.3m", iqr: "25s–47.8m", p90: "2.1h", wait: "—", medMin: 9.3, p10Min: 0.4, p25Min: 3, p75Min: 47.8, p90Min: 126 },
    { name: "Integration", cards: "151 cards", median: "3.4m", iqr: "34s–8.7m", p90: "12.6m", wait: "0%", medMin: 3.4, p10Min: 0.6, p25Min: 1.5, p75Min: 8.7, p90Min: 12.6 },
    { name: "Human review", cards: "344 cards", median: "4.7h", iqr: "32.6m–20.1h", p90: "4.1d", wait: "100%", medMin: 282, p10Min: 18, p25Min: 32.6, p75Min: 1206, p90Min: 5904, humanWait: true },
    { name: "Completed before reopen", cards: "1 card · outlier", median: "15d", iqr: "15d–15d", p90: "15d", wait: "—", medMin: 21600, p10Min: 21600, p25Min: 21600, p75Min: 21600, p90Min: 21600, outlier: true }
  ];

  var TASK_QUESTIONS = {
    "AGT-4930": [
      { id: "Q1", prompt: "Welcher lokale Prototyp-Commit ist die Baseline für den Run?", placeholder: "z. B. 0ca83329 oder <local-snapshot-ref>", answer: "", answered: false },
      { id: "Q2", prompt: "Soll der Operator-CLI-Fallback bei fehlendem Studio-Zugriff aktiviert werden?", placeholder: "Ja / Nein + Bedingung…", answer: "", answered: false }
    ],
    "AGT-5127": [
      { id: "Q1", prompt: "Sollen transiente Network-Timeouts ebenfalls das Banner stabil halten?", placeholder: "Ja, gleiche State-Regel anwenden…", answer: "", answered: false }
    ],
    "AGT-4937": [
      { id: "Q1", prompt: "Soll das Context-Panel im Maximize-Modus standardmäßig offen oder eingeklappt starten?", placeholder: "Offen bei >=1280px, sonst eingeklappt…", answer: "", answered: false },
      { id: "Q2", prompt: "Gemeinsame Shell für Concept-Reader & Prototype-Canvas verwenden?", placeholder: "Ja, siehe Entscheidung UI-D7…", answer: "", answered: false }
    ],
    "AGT-4979": [
      { id: "Q1", prompt: "Soll der Comparison Run bei jeder Prompt-Änderung optional oder ab +10% Token-Delta Pflicht sein?", placeholder: "Optional mit Default an bei Role-Skills…", answer: "", answered: false }
    ],
    "DEC-INST-159": [
      { id: "Q1", prompt: "Prompt-Änderung als Version v1.4 pinnen und für neue Runs freigeben?", placeholder: "Ja, mit 12/12 Eval-Nachweis…", answer: "", answered: false }
    ],
    "AGT-4852": [
      { id: "Q1", prompt: "Soll Auto-Review nach 15 min ohne Owner automatisch auf den Standby-Host failovern?", placeholder: "Ja, max 1 automatischer Failover…", answer: "", answered: false }
    ]
  };

  var DEFAULT_CONTEXT_BY_SCOPE = {
    "AGT-5114": "AGT-5114 · Gesamter Report",
    "AGT-4930": "AGT-4930 · Unblock Card",
    "AGT-5127": "AGT-5127 · Proof & Diff",
    "AGT-4937": "AGT-4937 · Shared Canvas",
    "AGT-4979": "AGT-4979 · Comparison Run",
    "DEC-INST-159": "DEC-INST-159 · Prompt Diff",
    "AGT-4852": "AGT-4852 · Ops Runbook",
    "overview": "Overview · Control Room (107 open / 27 needs you)",
    "board": "Taskboard · 107 open",
    "decisions": "Decisions · 27 needs you",
    "documents": "Documents · 87 aktiv (+64 Archiv)",
    "insights": "Insights · Cycle time",
    "operations": "Operations · Operator-Szenarien & Fleet",
    "style-system": "Style system · Rules R1–R9"
  };

  var OPERATOR_SCENARIOS = [
    {
      id: "SC-1",
      cat: "quota",
      catLabel: "Quota & Admission",
      severity: "Achtung",
      sevCls: "badge-warning",
      title: "Quota-Umverteilung vor Window-Reset (Claude 9a2c11 → Codex d7bc8b)",
      trigger: "Claude Account 9a2c11 steht bei 74 % (Reset in 11h), während Codex d7bc8b bei 14 % freie Kapazität hat. Ohne Eingriff greift das 85 %-Admission-Limit.",
      guardrails: ["✓ Metered Cap = $0 geschützt", "✓ Tier-Äquivalenz (Token Economy R9) gewahrt", "✓ Automatisches Ablaufen bei Window-Reset"],
      targetTask: "AGT-5114",
      targetRoute: "#task/AGT-5114",
      options: [
        { key: "A", label: "6 Ready-Karten auf Codex d7bc8b umrouten + 98 % Tail-Cap", impact: "+2.4h Durchsatz · $0 Mehrkosten", recommended: true },
        { key: "B", label: "Claude 9a2c11 ab 85 % hart pausieren (kein Tail-Use)", impact: "-6 Karten heute · max. Quota-Sicherheit", recommended: false },
        { key: "C", label: "Nur High-Tier auf Medium (m) stufen bis Reset", impact: "+14 % Kapazität · leichte Review-Tiefe ↓", recommended: false }
      ],
      dryRunNotes: "Dry-Run: 6 Code/Bug-Karten aus PLAN → Ready werden mit Provider=codex (d7bc8b, 14 % → ~29 %) markiert; AGT-5114 Concept bleibt auf Opus 5.5."
    },
    {
      id: "SC-2",
      cat: "runner",
      catLabel: "Runner & Leases",
      severity: "Escalated",
      sevCls: "badge-danger",
      title: "Orphaned Auto-Review Lease freigeben (AGT-4852 / runner_bac5bc)",
      trigger: "slot-2 auf runner_bac5bc meldet seit 14 Min keinen Heartbeat (PID 48120 idle). Blockiert Auto-Review-Durchsatz für AGT-4852.",
      guardrails: ["✓ 0 Dirty-Worktree-Locks verifiziert", "✓ PID 48120 CPU 0 % seit 14m", "✓ Standby runner_72fa11 healthy"],
      targetTask: "AGT-4852",
      targetRoute: "#task/AGT-4852",
      options: [
        { key: "A", label: "Pre-Check bestätigen, Lease force-reclaimen & auf Standby requeuen", impact: "Sofort frei · ~18s Recovery · 0 Commit-Verlust", recommended: true },
        { key: "B", label: "Host runner_bac5bc komplett drainen & Slot offline nehmen", impact: "-1 Slot Kapazität · maximale Isolation", recommended: false },
        { key: "C", label: "Nur Watchdog-Timeout um 15m verlängern", impact: "Keine sofortige Entblockung", recommended: false }
      ],
      dryRunNotes: "Dry-Run: Sendet SIGTERM an PID 48120, entfernt stale Lease-Lock `review/slot-2.lock`, startet AGT-4852 Auto-Review auf runner_72fa11/slot-1."
    },
    {
      id: "SC-3",
      cat: "budget",
      catLabel: "Budget & Loops",
      severity: "Live-Steer",
      sevCls: "badge-info",
      title: "Runaway-Loop & P80-Korridor-Schutz (>130 % Budget-Trigger)",
      trigger: "Eingreif-Playbook wenn ein laufender Bugfix im Attempt 3/3 mehr als 130 % seines kalibrierten P80-Korridors verbraucht.",
      guardrails: ["✓ P50–P80 Baseline aus 344 Karten aktiv", "✓ Salvage-Branch schützt Zwischencommits"],
      targetTask: "AGT-5127",
      targetRoute: "#task/AGT-5127",
      options: [
        { key: "A", label: "Soft-Pause & gezielten Live-Steer mit Test-Fokus senden", impact: "Stoppt Token-Burn · erhält Kontext im Runner", recommended: true },
        { key: "B", label: "Modell-Eskalation (m → h) mit hartem +$1.20 Cap freigeben", impact: "+$1.20 max · löst komplexe Test-Loops", recommended: false },
        { key: "C", label: "Run abbrechen & bisherigen Diff als Escalated sichern", impact: "0 weitere Kosten · Handarbeit im Nachgang", recommended: false }
      ],
      dryRunNotes: "Dry-Run: Sendet Pause-Signal an aktiven Runner, injiziert Steer „Focus only on failing test spec“, setzt Token-Hard-Cap auf +250k."
    },
    {
      id: "SC-4",
      cat: "security",
      catLabel: "Security & Git",
      severity: "Escalated",
      sevCls: "badge-danger",
      title: "Worktree-Sicherheits-Quarantäne nach Workflow-Push-Block (AGT-5052)",
      trigger: "Remote runner_1f023d42 hält einen unbereinigten Worktree, weil GitHub App ohne `workflows`-Scope `.github/workflows/installation-nightly.yml` anfassen wollte.",
      guardrails: ["✓ Salvage-Commit 309e3022e lokal gesichert", "✓ Keine Secret-Leaks im Diff erkannt"],
      targetTask: "AGT-5052",
      targetRoute: "#decisions",
      options: [
        { key: "A", label: "Workflow-File aus Patch ausklammern, Code-Diff behalten & Retry", impact: "Sauber integrierbar ohne erweiterte GitHub-App-Rechte", recommended: true },
        { key: "B", label: "Nur Patch exportieren & Remote-Worktree sofort löschen", impact: "Schließt Security-Finding · manuelle Übernahme nötig", recommended: false },
        { key: "C", label: "Einmalige Operator-Push-Freigabe über CLI erteilen", impact: "Ändert Workflow-YAML · erfordert Admin-Signoff", recommended: false }
      ],
      dryRunNotes: "Dry-Run: Erstellt bereinigten Branch ohne `.github/workflows/*`, löscht `/home/agent/runner-work/PROJ-002/worktrees/AGT-5052` nach Verifikation."
    },
    {
      id: "SC-5",
      cat: "runner",
      catLabel: "Runner & Handoffs",
      severity: "Escalated",
      sevCls: "badge-warning",
      title: "Fehlende lokale Baseline / Handoff-Recovery (AGT-4930)",
      trigger: "Runner findet lokalen Prototyp-Commit 0ca83329 & AGT-4899-Log nicht; Karte wartet seit 5 Tagen geparkt.",
      guardrails: ["✓ git diff --check sauber", "✓ 388k tok Teilergebnis auf Salvage-Branch"],
      targetTask: "AGT-4930",
      targetRoute: "#task/AGT-4930",
      options: [
        { key: "A", label: "Ohne lokalen Snapshot auf aktuellem develop + vNext neu aufsetzen", impact: "Sofort fortsetzbar · nutzt aktuelle Design-Rules R1–R9", recommended: true },
        { key: "B", label: "Exportiertes Handoff-Paket aus lokalem Snapshot manuell anhängen", impact: "Bewahrt exakten 0ca83329-Stand", recommended: false },
        { key: "C", label: "Geparkt lassen bis AGT-4937 Shared Canvas fertig ist", impact: "Vermeidet Doppelarbeit · +2d Wartezeit", recommended: false }
      ],
      dryRunNotes: "Dry-Run: Rebased task/vnext-prototype auf HEAD, schreibt Override `allow_missing_local_handoff=true` ins Brief, startet Attempt 2."
    },
    {
      id: "SC-6",
      cat: "policy",
      catLabel: "Prompts & Rollout",
      severity: "Bereit",
      sevCls: "badge-success",
      title: "Prompt-Policy Rollout & Pinning (DEC-INST-159 / AGT-4979)",
      trigger: "Vergleichsaudit AGT-4979 bestätigt für surveyor.md v1.4 12/12 Eval Pass bei -8.5 % Token-Kosten ($1.72 statt $1.88).",
      guardrails: ["✓ 12/12 Regression Cases grün", "✓ 98 % Determinismus verifiziert", "✓ 1-Klick Rollback auf v1.3"],
      targetTask: "DEC-INST-159",
      targetRoute: "#task/DEC-INST-159",
      options: [
        { key: "A", label: "Canary Rollout (25 % aller neuen Discovery-Runs auf v1.4)", impact: "Minimales Risiko · Live-Telemetrie vor Voll-Pin", recommended: true },
        { key: "B", label: "Sofort 100 % Publish & Pin als Standard v1.4", impact: "Sofort -8.5 % Kosten auf allen Runs", recommended: false },
        { key: "C", label: "Auf v1.3 bleiben & weiteres Benchmark-Sample sammeln", impact: "Keine Änderung · konservativ", recommended: false }
      ],
      dryRunNotes: "Dry-Run: Setzt Weight `surveyor:v1.4 = 25%` / `v1.3 = 75%` in der Prompt-Registry mit Auto-Rollback bei Schema-Error."
    }
  ];

  var OVERVIEW_TRIAGE = [
    { id: "AGT-4852", type: "Ops", lane: "Escalated", badgeCls: "badge-danger", reason: "Stale Auto-Review Lease (14m) auf runner_bac5bc — Pre-Checks 3/3 OK, Runbook bereit", corridor: "0.4–0.8M · $0.35–$0.65", age: "14m", route: "#task/AGT-4852", scenarioId: "SC-2", cta: "Runbook" },
    { id: "AGT-4930", type: "Prototype", lane: "Escalated", badgeCls: "badge-danger", reason: "Fehlende lokale Baseline 0ca83329 — Fallback auf develop+vNext vorgeschlagen", corridor: "1.6–2.8M · $1.20–$2.10", age: "5d", route: "#task/AGT-4930", scenarioId: "SC-5", cta: "Entblocken" },
    { id: "AGT-5114", type: "Concept", lane: "Human review", badgeCls: "badge-blue", reason: "Dossier AGT-W3502 lesebereit: 8 Quota-Entscheidungen vorausgewählt, 10 Tasks (QD-1..10)", corridor: "19.9M tok · $9.68", age: "14m", route: "#task/AGT-5114", scenarioId: "SC-1", cta: "Report lesen" },
    { id: "DEC-INST-159", type: "General", lane: "Eval Ready", badgeCls: "badge-accent", reason: "Steward-qualifiziert → Prompt Steward: surveyor.md v1.4 (12/12 Pass, -8.2% tok)", corridor: "0.5–0.9M · $0.35–$0.65", age: "2h", route: "#task/DEC-INST-159", scenarioId: "SC-6", cta: "Freigeben" },
    { id: "AGT-4979", type: "Research", lane: "Comparison Done", badgeCls: "badge-info", reason: "24 Vergleichsläufe fertig: $1.72 (-8.5 %) bei 12/12 Pass — als Baseline pinnen?", corridor: "2.15M tok · $1.72", age: "3h", route: "#task/AGT-4979", scenarioId: "SC-6", cta: "Audit prüfen" },
    { id: "AGT-5127", type: "Bug", lane: "Auto review", badgeCls: "badge-info", reason: "Läuft aktiv auf runner_bac5bc/slot-1 · Build 14/14 Pass · Punktgenau im P50–P80 Korridor", corridor: "1.06M tok · $0.74", age: "live", route: "#task/AGT-5127", scenarioId: "SC-3", cta: "Live ansehen" }
  ];

  var OVERVIEW_TASK_TYPES = [
    { type: "Code / Bug", mode: "Code", open: 54, needs: 9, badge: "badge-neutral", route: "#task/AGT-5127", ex: "AGT-5127" },
    { type: "Concept", mode: "Nicht-Code", open: 14, needs: 6, badge: "badge-blue", route: "#task/AGT-5114", ex: "AGT-5114" },
    { type: "Prototype", mode: "Hybrid UI", open: 12, needs: 4, badge: "badge-purple", route: "#task/AGT-4930", ex: "AGT-4930" },
    { type: "Research", mode: "Nicht-Code", open: 11, needs: 3, badge: "badge-info", route: "#task/AGT-4979", ex: "AGT-4979" },
    { type: "General / Change", mode: "Generisch · Qualify", open: 9, needs: 3, badge: "badge-accent", route: "#task/DEC-INST-159", ex: "DEC-INST-159" },
    { type: "Ops / Infra", mode: "Infra", open: 7, needs: 2, badge: "badge-warning", route: "#task/AGT-4852", ex: "AGT-4852" }
  ];

  var OVERVIEW_PROJECTS = [
    { name: "AGT · Agent Studio Core", open: 28, needs: 8, health: "2 Escalated", hCls: "badge-warning", spend: "$142", focus: "Quota-Steuerung (AGT-5114) & UI vNext" },
    { name: "AGT-UI · Board & Task Detail", open: 19, needs: 6, health: "1 Auto Review", hCls: "badge-info", spend: "$88", focus: "AGT-5127 Banner + AGT-4937 Canvas" },
    { name: "PROJ-002 · Delivery & Runners", open: 14, needs: 5, health: "1 Lease Stale", hCls: "badge-danger", spend: "$64", focus: "AGT-4852 Lease + AGT-5052 Worktree" },
    { name: "CHAT-UI · Conversation Parity", open: 12, needs: 3, health: "1 Escalated", hCls: "badge-warning", spend: "$51", focus: "CH-6 Queue + CH-9 Structured Questions" },
    { name: "EVAL · Benchmarks & Prompts", open: 10, needs: 2, health: "12/12 Pass", hCls: "badge-success", spend: "$28", focus: "AGT-4979 Cost-Parity + DEC-INST-159" },
    { name: "WEB · Demo Websites", open: 7, needs: 1, health: "Healthy", hCls: "badge-success", spend: "$16", focus: "AGT-W3501 Internal Demo Hosting" },
    { name: "OBS · Telemetry & Watchdog", open: 6, needs: 1, health: "Healthy", hCls: "badge-success", spend: "$11", focus: "Watcher Feed & Cost Calibration" },
    { name: "SEC · Sandboxes & Auth", open: 5, needs: 1, health: "Healthy", hCls: "badge-success", spend: "$6", focus: "Elevated Terminal & Scopes" },
    { name: "DOCS · Style & Guidelines", open: 4, needs: 0, health: "R1–R9 Pass", hCls: "badge-success", spend: "$4", focus: "Rule R6 & Token Hygiene" },
    { name: "INFRA · Scheduler & Cache", open: 2, needs: 0, health: "96% Cache", hCls: "badge-success", spend: "$2", focus: "Prompt-Cache & Admission Locks" }
  ];

  var OVERVIEW_QUOTAS = [
    { acc: "Claude · 35fab8", win: "Weekly", pct: 2, reset: "22 Dec, 13:00", warn: false, note: "Primär für Concept & UI-Architektur" },
    { acc: "Claude · 9a2c11", win: "Weekly", pct: 74, reset: "16 Dec, 13:00", warn: true, note: "Nahe 85 % Coding-Cap → SC-1 Umverteilung" },
    { acc: "Codex · 441e0b", win: "Weekly", pct: 38, reset: "18 Dec, 08:20", warn: false, note: "Standard-Pool für Code & Refactoring" },
    { acc: "Codex · d7bc8b", win: "Weekly", pct: 14, reset: "21 Dec, 23:56", warn: false, note: "Freies Aufnahmeziel für Tail-Overflow" }
  ];

  var OVERVIEW_ACTIVITY = [
    { time: "vor 14m", text: "AGT-4852 Watchdog meldet stale Lease (runner_bac5bc / slot-2)", route: "#operations" },
    { time: "vor 18m", text: "AGT-5114 Concept Dossier AGT-W3502 geliefert (7 Captures · 8 Entscheidungen)", route: "#task/AGT-5114" },
    { time: "vor 42m", text: "AGT-5127 tritt in Auto Review ein (1.06M tok · punktgenau im Korridor)", route: "#task/AGT-5127" },
    { time: "09:13 UTC", text: "DEC-INST-159 Prompt v1.4 besteht 12/12 Eval-Suite (-8.2 % Tokens)", route: "#task/DEC-INST-159" }
  ];

  // Runtime UI state
  var state = {
    conceptTab: "report", // report | execution
    readingFull: false,
    companionOpen: true,
    companionTab: "questions", // questions | addenda | sessions
    globalDrawerOpen: false,
    highlightedQ: null,
    usagePopoverOpen: false,
    protoTab: "canvas", // canvas | execution
    protoWidth: "fit", // fit | 1440 | 768 | 390
    protoCompare: false,
    protoRailOpen: true,
    boardMode: "board", // board | list
    boardTypeFilter: "All",
    integratedExpanded: false,
    decisionFilter: "All",
    expandedDecisions: {},
    insightsScale: "log", // log | linear
    insightsHideOutlier: true,
    insightsIncludeHumanReview: false,
    insightsTab: "cycle", // cycle | tokens | graph | calibration
    insightsWindow: "7d",
    insightsModel: "all",
    insightsMetric: "lead",
    insightsPath: "all",
    openTraceIds: {},
    taskTraceOpen: false,
    taskViewTab: "primary", // primary | brief | evidence | pipeline | code | cost
    briefSubTab: "docs", // docs | overview | prompt
    pipelineSubTab: "pipeline", // pipeline | timeline | chart | live
    editingPrompt: false,
    customPrompts: {},
    resolvedFindings: {},
    zoomCapture: null,
    steerMessagesByTask: {},
    codeSubView: "tree", // tree | modules | deps
    codeDiffMode: "diff", // diff | full
    selectedFileByTask: {},
    overviewFilter: "all", // all | needs_you | active | code | non_code
    overviewShowAllProjects: false,
    docTypeFilter: "All", // All | Plan | Decision | Research | Guide | Story
    docAreaFilter: "All",
    docSearch: "",
    docViewMode: "board", // board | list
    docScope: "active", // active | archive
    selectedDocId: null,
    decisionViewMode: "split", // split | table
    decisionSelectedId: "AGT-5114",
    decisionDetailTab: "decision", // decision | evidence | work | cost
    decisionConceptQIdx: 0,
    decisionOrder: "cause", // cause | team | age | cost
    decisionSearch: "",
    decisionTeamFilter: "All",
    decisionModal: null, // null | groups | grants
    decisionChoiceById: {},
    decisionNoteById: {},
    decisionResolvedById: {},
    ganttExpandAll: true,
    ganttCollapsedPhases: {},
    ganttShowCost: true,
    ganttHideWait: false,
    opsGroup: "scenarios", // scenarios | hosts | recovery | config
    opsScenarioCat: "all",
    opsActiveScenario: null,
    opsSelectedOption: { "SC-1": "A", "SC-2": "A", "SC-3": "A", "SC-4": "A", "SC-5": "A", "SC-6": "A" },
    opsDryRunId: null,
    opsExecuted: {},
    opsAuditLog: [
      {
        time: "15 Dec 16:40 UTC",
        scId: "SC-1",
        title: "Vorherige manuelle Quota-Runde (Baseline)",
        action: "Dokumentiert",
        optionLabel: "9 UI-/Chat-Karten manuell auf Codex verschoben — Auslöser für AGT-5114",
        reversible: false
      }
    ],
    conceptDecisions: loadConceptDecisions(),
    companion: loadCompanionState()
  };

  function loadCompanionState() {
    var fresh = {
      pinnedContext: {},
      rounds: { "AGT-5114": 1, "AGT-4930": 1, "AGT-5127": 1, "AGT-4937": 1 },
      addenda: {
        "AGT-5114": [
          {
            id: "add-1",
            category: "Hinweis",
            context: "F2 Decision loop",
            text: "Im Tooltip von Quota outlook auch das 5-Stunden-Fenster einblenden, damit kurzfristige Caps sichtbar bleiben.",
            includeInNextRound: true,
            createdAt: "Gerade eben"
          },
          {
            id: "add-2",
            category: "Anforderung",
            context: "Implementation (QD-9)",
            text: "Undo-Button in Operations braucht vor Ausführung eine kompakte Vorschau, welche Karten zurückspringen.",
            includeInNextRound: true,
            createdAt: "Vor 4 Min"
          }
        ],
        "AGT-4930": [
          {
            id: "add-3",
            category: "Scope",
            context: "Unblock Card",
            text: "Fehlende Handoff-Metadaten als Checkliste dokumentieren, bevor der nächste Runner startet.",
            includeInNextRound: true,
            createdAt: "Vor 10 Min"
          }
        ]
      },
      sessions: {},
      activeSession: {},
      taskQuestions: {}
    };

    try {
      var raw = localStorage.getItem(COMPANION_KEY);
      if (raw) {
        var parsed = JSON.parse(raw);
        if (parsed && typeof parsed === "object") {
          fresh.pinnedContext = parsed.pinnedContext || {};
          fresh.rounds = parsed.rounds || fresh.rounds;
          fresh.addenda = parsed.addenda || fresh.addenda;
          fresh.sessions = parsed.sessions || {};
          fresh.activeSession = parsed.activeSession || {};
          fresh.taskQuestions = parsed.taskQuestions || {};
        }
      }
    } catch (e) {}
    return fresh;
  }

  function saveCompanionState() {
    try {
      localStorage.setItem(COMPANION_KEY, JSON.stringify(state.companion));
    } catch (e) {}
  }

  function getPinnedContext(scope) {
    return state.companion.pinnedContext[scope] || DEFAULT_CONTEXT_BY_SCOPE[scope] || scope;
  }

  function getScopeRound(scope) {
    return state.companion.rounds[scope] || 1;
  }

  function getScopeAddenda(scope) {
    if (!state.companion.addenda[scope]) state.companion.addenda[scope] = [];
    return state.companion.addenda[scope];
  }

  function getScopeQuestions(scope) {
    var base = TASK_QUESTIONS[scope] || [];
    if (!state.companion.taskQuestions[scope]) {
      state.companion.taskQuestions[scope] = base.map(function (q) {
        return { id: q.id, prompt: q.prompt, placeholder: q.placeholder, answer: q.answer, answered: q.answered };
      });
    }
    return state.companion.taskQuestions[scope];
  }

  function ensureScopeSessions(scope) {
    if (!state.companion.sessions[scope] || !state.companion.sessions[scope].length) {
      var ctx = getPinnedContext(scope);
      var r = getScopeRound(scope);
      state.companion.sessions[scope] = [
        {
          id: scope + "-fb-1",
          kind: "feedback",
          title: "Feedback-Schleife (Runde " + r + ")",
          model: "Opus 5.5",
          context: scope,
          messages: [
            {
              id: "m-init-1",
              role: "agent",
              author: "Studio Companion · Feedback-Loop",
              time: "Runde " + r,
              text: "Hier verbesserst du **" + scope + "** iterativ. Aktive **Ergänzungen** fließen auf Klick direkt in die nächste Überarbeitungsrunde ein — ganz ohne den Dossier-Lesefluss zu verlassen."
            }
          ]
        },
        {
          id: scope + "-exp-1",
          kind: "explain",
          title: "Erkläre mir · Fokus",
          model: "Sonnet 4.5",
          context: ctx,
          messages: [
            {
              id: "m-init-2",
              role: "agent",
              author: "Erklär-Session (parallel)",
              time: "Kontext: " + ctx,
              text: "Diese parallele Session ist an **" + ctx + "** angeheftet. Stell mir Rückfragen zu dem, was du gerade siehst — die offizielle Feedback-Schleife bleibt davon sauber getrennt."
            }
          ]
        }
      ];
      state.companion.activeSession[scope] = state.companion.sessions[scope][0].id;
    }
    if (!state.companion.activeSession[scope]) {
      state.companion.activeSession[scope] = state.companion.sessions[scope][0].id;
    }
    return state.companion.sessions[scope];
  }

  function loadConceptDecisions() {
    var base = {};
    CONCEPT_QUESTIONS.forEach(function (q) {
      base[q.id] = { choice: q.recommended, confirmed: false };
    });
    try {
      var raw = localStorage.getItem(CONCEPT_KEY);
      if (raw) {
        var parsed = JSON.parse(raw);
        CONCEPT_QUESTIONS.forEach(function (q) {
          if (parsed[q.id] && parsed[q.id].choice) {
            base[q.id] = {
              choice: parsed[q.id].choice,
              confirmed: !!parsed[q.id].confirmed
            };
          }
        });
      }
    } catch (e) {}
    return base;
  }

  function saveConceptDecisions() {
    try {
      localStorage.setItem(CONCEPT_KEY, JSON.stringify(state.conceptDecisions));
    } catch (e) {}
  }

  function escapeHtml(str) {
    return String(str)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function renderSimpleMarkdown(md) {
    var html = escapeHtml(md);
    html = html.replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>");
    html = html.replace(/`([^`]+)`/g, "<code>$1</code>");
    html = html.replace(/\[([^\]]+)\]\(([^)]+)\)/g, '<a href="$2">$1</a>');
    return html;
  }

  function bpNote(text) {
    return '<div class="bp-note"><span class="bp-tag">Vorgabe</span><span>' + escapeHtml(text) + "</span></div>";
  }

  function showToast(msg) {
    var el = document.getElementById("toast");
    if (!el) return;
    el.textContent = msg;
    el.classList.add("show");
    clearTimeout(showToast._t);
    showToast._t = setTimeout(function () {
      el.classList.remove("show");
    }, 2400);
  }

  function typeBadge(type) {
    var map = {
      Concept: "badge-blue",
      Prototype: "badge-purple",
      Bug: "badge-danger",
      Code: "badge-info",
      Feature: "badge-info",
      Research: "badge-purple",
      Prompt: "badge-warning",
      General: "badge-warning",
      Ops: "badge-neutral"
    };
    return '<span class="badge ' + (map[type] || "badge-neutral") + '">' + escapeHtml(type) + "</span>";
  }

  function laneBadge(lane) {
    var map = {
      "Human review": "badge-blue",
      "Escalated": "badge-danger",
      "Auto review": "badge-info",
      "Ready": "badge-success",
      "Preparation": "badge-neutral",
      "Backlog": "badge-neutral",
      "Integrated": "badge-neutral"
    };
    return '<span class="badge ' + (map[lane] || "badge-neutral") + '">' + escapeHtml(lane) + "</span>";
  }

  function confirmedCount() {
    var n = 0;
    CONCEPT_QUESTIONS.forEach(function (q) {
      if (state.conceptDecisions[q.id].confirmed) n++;
    });
    return n;
  }

  // Theme & Annotation toggles
  function initShellControls() {
    var savedTheme = "light";
    try { savedTheme = localStorage.getItem(THEME_KEY) || "light"; } catch (e) {}
    applyTheme(savedTheme);

    var showAnn = false;
    try {
      var savedAnn = localStorage.getItem(ANNOT_KEY);
      if (savedAnn !== null) showAnn = savedAnn === "true";
    } catch (e) {}
    applyAnnotations(showAnn);

    document.getElementById("toggleThemeBtn").addEventListener("click", function () {
      var cur = document.documentElement.getAttribute("data-theme") === "dark" ? "dark" : "light";
      var next = cur === "dark" ? "light" : "dark";
      applyTheme(next);
      try { localStorage.setItem(THEME_KEY, next); } catch (e) {}
    });

    document.getElementById("toggleAnnotationsBtn").addEventListener("click", function () {
      var next = !document.body.classList.contains("show-annotations");
      applyAnnotations(next);
      try { localStorage.setItem(ANNOT_KEY, String(next)); } catch (e) {}
    });

    document.getElementById("globalProjectSelect").addEventListener("change", function (e) {
      showToast("Projektfilter gesetzt: " + e.target.options[e.target.selectedIndex].text);
    });

    document.getElementById("globalSearchInput").addEventListener("keydown", function (e) {
      if (e.key === "Enter") {
        var q = e.target.value.trim().toUpperCase();
        if (TASK_LIFECYCLES[q]) {
          location.hash = "#task/" + q;
        } else if (q) {
          location.hash = "#board";
          showToast("Suche nach „" + e.target.value.trim() + "“ im Taskboard");
        }
      }
    });

    document.getElementById("toggleSessionsBtn").addEventListener("click", function () {
      var route = getRoute();
      var isTask = route.indexOf("task/") === 0;
      if (isTask) {
        if (!state.companionOpen || state.readingFull || state.companionTab !== "sessions") {
          state.companionOpen = true;
          state.readingFull = false;
          state.companionTab = "sessions";
        } else {
          state.companionOpen = false;
        }
      } else {
        state.globalDrawerOpen = !state.globalDrawerOpen;
        if (state.globalDrawerOpen && state.companionTab === "questions") {
          state.companionTab = "sessions";
        }
      }
      render();
    });
  }

  function applyTheme(theme) {
    if (theme === "dark") {
      document.documentElement.setAttribute("data-theme", "dark");
      document.getElementById("themeLabel").textContent = "Light";
    } else {
      document.documentElement.removeAttribute("data-theme");
      document.getElementById("themeLabel").textContent = "Dark";
    }
  }

  function applyAnnotations(show) {
    var btn = document.getElementById("toggleAnnotationsBtn");
    if (show) {
      document.body.classList.add("show-annotations");
      btn.setAttribute("aria-pressed", "true");
    } else {
      document.body.classList.remove("show-annotations");
      btn.setAttribute("aria-pressed", "false");
    }
  }

  // Router
  function getRoute() {
    var h = (location.hash || "#task/AGT-5114").replace(/^#/, "");
    return h || "task/AGT-5114";
  }

  function updateActiveNav(route) {
    var navItems = document.querySelectorAll(".nav-item[data-route]");
    var activeSection = route.indexOf("task/") === 0 ? "board" : route;
    navItems.forEach(function (el) {
      el.classList.toggle("active", el.getAttribute("data-route") === activeSection);
    });

    var quickLinks = document.querySelectorAll(".quick-task-link[data-task-route]");
    quickLinks.forEach(function (el) {
      el.classList.toggle("active", route === "task/" + el.getAttribute("data-task-route"));
    });
  }

  function getScopeFromRoute(route) {
    if (route.indexOf("task/") === 0) {
      var id = route.slice(5);
      if (TASK_LIFECYCLES[id]) return id;
      return "AGT-5114";
    }
    return route || "overview";
  }

  function updateTopbarSessionsControl(scope, isTaskView) {
    var sessions = ensureScopeSessions(scope);
    var countEl = document.getElementById("topbarSessionsCount");
    var btnEl = document.getElementById("toggleSessionsBtn");
    if (countEl) countEl.textContent = String(sessions.length);
    if (btnEl) {
      var pressed = isTaskView ? (state.companionOpen && !state.readingFull && state.companionTab === "sessions") : state.globalDrawerOpen;
      btnEl.setAttribute("aria-pressed", pressed ? "true" : "false");
    }
  }

  function render() {
    var route = getRoute();
    updateActiveNav(route);
    var main = document.getElementById("appMain");
    var drawer = document.getElementById("globalSessionDrawer");
    var isTaskView = route.indexOf("task/") === 0;
    var scope = getScopeFromRoute(route);
    main.classList.toggle("flush", isTaskView);
    updateTopbarSessionsControl(scope, isTaskView);

    if (route === "task/AGT-5114") {
      renderConceptTask(main);
    } else if (route === "task/AGT-4930") {
      renderEscalatedTask(main);
    } else if (route === "task/AGT-5127") {
      renderEngineeringTask(main);
    } else if (route === "task/AGT-4937") {
      renderPrototypeTask(main);
    } else if (route === "task/AGT-4979") {
      renderResearchTask(main);
    } else if (route === "task/DEC-INST-159") {
      renderPromptTask(main);
    } else if (route === "task/AGT-4852") {
      renderOpsTask(main);
    } else if (route === "overview") {
      renderOverview(main);
    } else if (route === "board") {
      renderBoard(main);
    } else if (route === "decisions") {
      renderDecisionsPage(main);
    } else if (route === "documents") {
      renderDocumentsPage(main);
    } else if (route === "insights") {
      renderInsightsPage(main);
    } else if (route === "operations") {
      renderOperationsPage(main);
    } else if (route === "style-system") {
      renderStyleSystemPage(main);
    } else if (SHELL_PLACEHOLDERS[route]) {
      renderShellPlaceholderPage(main, route);
    } else {
      renderConceptTask(main);
    }

    if (drawer) {
      if (!isTaskView && state.globalDrawerOpen) {
        drawer.classList.add("open");
        drawer.innerHTML = renderCompanionRailInner(scope, false);
        bindCompanionRail(drawer, scope, false);
      } else {
        drawer.classList.remove("open");
        drawer.innerHTML = "";
      }
    }
  }

  function renderTaskTypeBar(activeId) {
    var items = [
      { id: "AGT-5114", label: "Concept (Nicht-Code)" },
      { id: "AGT-5127", label: "Code (Bug/Feature)" },
      { id: "AGT-4930", label: "Prototype · Escalated" },
      { id: "AGT-4979", label: "Research / Audit" },
      { id: "DEC-INST-159", label: "General / Change" },
      { id: "AGT-4852", label: "Ops / Infra" }
    ];
    return (
      '<div class="task-type-bar">' +
      '<div class="task-type-pills">' +
      '<span class="subtle" style="font-size:11px;font-weight:600;margin-right:4px;">Demo-Typ:</span>' +
      items.map(function (it) {
        return '<a href="#task/' + it.id + '" class="task-type-pill ' + (it.id === activeId ? "active" : "") + '">' +
          '<span class="mono">' + it.id + "</span> · " + escapeHtml(it.label) + "</a>";
      }).join("") +
      "</div>" +
      '<span class="subtle" style="font-size:11px;">Typ-eigene States + 5 Tabs</span>' +
      "</div>"
    );
  }

  function renderLifecycleStepper(taskId) {
    var lc = TASK_LIFECYCLES[taskId];
    if (!lc) return "";
    var activeIdx = -1;
    var doneCount = 0;
    lc.steps.forEach(function (st, idx) {
      if (st.state === "done") doneCount += 1;
      if (activeIdx === -1 && (st.state === "current" || st.state === "escalated")) {
        activeIdx = idx;
      }
    });
    var stepNum = activeIdx >= 0 ? activeIdx + 1 : Math.max(1, doneCount);
    var totalSteps = lc.steps.length;
    var cleanGoal = lc.completionLabel.replace(/\s*→\s*/g, " · ");

    return (
      '<div class="lifecycle-stepper" role="region" aria-label="Task Lifecycle">' +
      '  <span class="lc-mode-pill">' +
      '    <span>' + escapeHtml(lc.codeMode) + "</span>" +
      '    <span class="lc-mode-count">' + stepNum + "/" + totalSteps + "</span>" +
      "  </span>" +
      '  <div class="lc-steps-track">' +
      lc.steps.map(function (st, idx) {
        var nodeHtml = "";
        var statusTitle = "Ausstehend";
        if (st.state === "done") {
          nodeHtml = '<svg width="11" height="11" viewBox="0 0 12 12" fill="none" stroke="currentColor" stroke-width="2.1" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><polyline points="2.5 6.3 5 8.8 9.8 3.4"/></svg>';
          statusTitle = "Abgeschlossen";
        } else if (st.state === "current") {
          nodeHtml = '<span style="width:7px;height:7px;border-radius:50%;background:#fff;display:inline-block;"></span>';
          statusTitle = "Aktueller Schritt";
        } else if (st.state === "escalated") {
          nodeHtml = "!";
          statusTitle = "Eskaliert / Blockiert";
        } else {
          nodeHtml = String(idx + 1);
        }

        var connHtml = "";
        if (idx > 0) {
          var prev = lc.steps[idx - 1];
          var connCls = "pending";
          if (st.state === "escalated") {
            connCls = "escalated";
          } else if (st.state === "current") {
            connCls = "active";
          } else if (prev.state === "done" && st.state === "done") {
            connCls = "done";
          }
          connHtml = '<span class="lc-connector ' + connCls + '" aria-hidden="true"></span>';
        }

        var mOwner = st.ownerId ? getTeamMember(st.ownerId) : null;
        var ownerHtml = mOwner
          ? '<span class="lc-owner"><span class="lc-owner-ico tm-tone-' + mOwner.tone + '">' + teamIconSvg(mOwner.icon) + "</span><span>" + escapeHtml(mOwner.name) + "</span></span>"
          : "";

        return (
          connHtml +
          '<span class="lc-step ' + st.state + '" title="' + statusTitle + (mOwner ? " · " + escapeHtml(mOwner.name + " (" + mOwner.role + ")") : "") + '">' +
          '  <span class="lc-node">' + nodeHtml + "</span>" +
          '  <span class="lc-step-text"><span class="lc-label">' + escapeHtml(st.label) + "</span>" + ownerHtml + "</span>" +
          "</span>"
        );
      }).join("") +
      "  </div>" +
      '  <div class="lc-target">' +
      (lc.escalated ? '<span class="badge badge-danger">⚠ Escalated</span>' : "") +
      '    <span class="lc-target-chip"><span style="font-weight:700;letter-spacing:0.04em;font-size:10px;opacity:0.75;">ZIEL</span><strong>' + escapeHtml(cleanGoal) + "</strong></span>" +
      "  </div>" +
      "</div>"
    );
  }

  var TASK_CODE_DATA = {
    "AGT-5114": {
      branch: "task/concept-quota-aware-distribution",
      files: [
        {
          path: "docs/quota-aware-distribution/index.html",
          dir: "docs/quota-aware-distribution/",
          name: "index.html",
          loc: 684,
          size: "31.4 KB",
          add: 684,
          del: 0,
          diffLines: [
            ["+", "<!DOCTYPE html><html lang=\"en\">"],
            ["+", "<section class=\"hero\"><h1>The Studio can move a card to another provider...</h1></section>"],
            ["+", "<svg viewBox=\"0 0 820 265\" id=\"decision-loop\">...</svg>"],
            ["+", "<section id=\"open-decisions\"><!-- QD-D1..QD-D8 interactive blocks --></section>"]
          ],
          fullLines: [
            "<!DOCTYPE html>",
            "<html lang=\"en\">",
            "<head><title>Quota-aware distribution · AGT-W3502</title></head>",
            "<body>",
            "  <header class=\"hero\">...5 KPI cards &amp; anchor nav...</header>",
            "  <section id=\"case\">...F1 stacked quota bar...</section>",
            "  <section id=\"loop\">...F2 Decision loop SVG...</section>",
            "  <section id=\"decisions\">...QD-D1..QD-D8...</section>",
            "</body>"
          ]
        },
        {
          path: "docs/quota-aware-distribution/workbench.json",
          dir: "docs/quota-aware-distribution/",
          name: "workbench.json",
          loc: 112,
          size: "4.1 KB",
          add: 112,
          del: 0,
          diffLines: [
            ["+", "{ \"id\": \"AGT-W3502\", \"status\": \"Proposed\", \"slices\": 10,"],
            ["+", "  \"decisions\": [\"QD-D1\",\"QD-D2\",\"QD-D3\",\"QD-D4\",\"QD-D5\",\"QD-D6\",\"QD-D7\",\"QD-D8\"] }"]
          ],
          fullLines: [
            "{",
            "  \"id\": \"AGT-W3502\",",
            "  \"sourceTask\": \"AGT-5114\",",
            "  \"status\": \"Proposed\",",
            "  \"slices\": [\"QD-1\", \"QD-2\", \"...\", \"QD-10\"]",
            "}"
          ]
        }
      ],
      modules: [
        { name: "docs/quota-aware-distribution/", files: 2, loc: 796, sizeKb: 35.5, touchedPct: 100, note: "Concept Dossier & Workbench Metadata (keine Produktcode-Änderungen)" },
        { name: "backend/Policies/ (referenziert)", files: 4, loc: 640, sizeKb: 24.2, touchedPct: 0, note: "Inventarisiert für QD-2..QD-5 (read-only Analyse)" },
        { name: "backend/Admission/ (referenziert)", files: 13, loc: 1420, sizeKb: 52.0, touchedPct: 0, note: "13 Admission-Call-Sites gemessen auf develop 647a46f1b8" }
      ],
      deps: {
        summary: "Dossier referenziert 13 Admission-Call-Sites in backend/Admission & backend/Policies (read-only Inventur).",
        callSites: [
          ["backend/Features/Tasks/TaskMutationService.cs", "L2642–2651", "Default provider selection (Codex fallback)"],
          ["backend/Policies/QuotaAdmissionPolicy.cs", "L88–140", "85% coding cap (95 minus 10 reserve)"],
          ["backend/Dispatch/DispatchPlanBuilder.cs", "L210–255", "Ready order & hold facts"]
        ]
      }
    },
    "AGT-4930": {
      branch: "agent-studio/salvage/runner_1f023d42/.../AGT-4930",
      files: [
        {
          path: "results/needs-input.md",
          dir: "results/",
          name: "needs-input.md",
          loc: 28,
          size: "1.4 KB",
          add: 28,
          del: 0,
          diffLines: [
            ["+", "# Missing baseline 0ca83329"],
            ["+", "Worktree lacks Robert's local prototype handoff for AGT-4899."],
            ["+", "`git diff --check` clean; awaiting input path."]
          ],
          fullLines: [
            "# Blocker Report · AGT-4930",
            "Baseline commit requested: 0ca83329",
            "Referenced task: AGT-4899",
            "Worktree check: git diff --check passed (0 conflicts)"
          ]
        },
        {
          path: "frontend/vnext-prototype/cards/expanded-card.html",
          dir: "frontend/vnext-prototype/cards/",
          name: "expanded-card.html",
          loc: 184,
          size: "7.8 KB",
          add: 0,
          del: 0,
          diffLines: [
            [" ", "<!-- Zielmodul für Vereinfachung nach Entblockung (aktuell unverändert) -->"],
            [" ", "<article class=\"expanded-task-card\" data-card-id=\"...\">...</article>"]
          ],
          fullLines: [
            "<!-- Target prototype file (untouched until baseline handoff arrives) -->",
            "<article class=\"expanded-task-card\">",
            "  <header class=\"card-head\">...</header>",
            "  <section class=\"card-meta\">...</section>",
            "</article>"
          ]
        }
      ],
      modules: [
        { name: "frontend/vnext-prototype/cards/", files: 5, loc: 890, sizeKb: 34.0, touchedPct: 0, note: "Ziel-Modul für Vereinfachung (wartet auf Baseline 0ca83329)" },
        { name: "results/", files: 2, loc: 64, sizeKb: 2.9, touchedPct: 100, note: "Handoff & Needs-Input Statusprotokoll" }
      ],
      deps: {
        summary: "Abhängig von lokalem Baseline-Export AGT-4899 (0ca83329) & Design-Skill-Audit.",
        callSites: [
          ["frontend/vnext-prototype/cards/expanded-card.html", "L1–184", "Zu vereinfachende Karten-Komponente"],
          ["docs/prototype-lifecycle/", "AGT-W3498", "Konvention für vNext-Prototypen"]
        ]
      }
    },
    "AGT-5127": {
      branch: "task/card-resource-banners-stay-steady",
      files: [
        {
          path: "frontend/src/app/features/task-detail/state/task-resource-prefetch.service.ts",
          dir: "frontend/.../task-detail/state/",
          name: "task-resource-prefetch.service.ts",
          loc: 142,
          size: "5.2 KB",
          add: 24,
          del: 10,
          diffLines: [
            [" ", "revalidateResource(prev: ResourceEntry, next: ResourceEntry) {"],
            ["-", "  return next; // triggered flicker on identical stale reason"],
            ["+", "  if (next.state === prev.state && next.reason === prev.reason) {"],
            ["+", "    return prev; // keep steady banner during poll"],
            ["+", "  }"],
            ["+", "  return next;"],
            [" ", "}"]
          ],
          fullLines: [
            "import { Injectable } from '@angular/core';",
            "export class TaskResourcePrefetchService {",
            "  revalidateResource(prev: ResourceEntry, next: ResourceEntry) {",
            "    if (next.state === prev.state && next.reason === prev.reason) {",
            "      return prev; // keep steady banner during poll",
            "    }",
            "    return next;",
            "  }",
            "}"
          ]
        },
        {
          path: "frontend/src/app/features/task-detail/components/task-resource-status.component.spec.ts",
          dir: "frontend/.../components/",
          name: "task-resource-status.component.spec.ts",
          loc: 96,
          size: "3.4 KB",
          add: 14,
          del: 4,
          diffLines: [
            ["+", "it('keeps banner steady when /details/review returns identical stale reason', () => {"],
            ["+", "  expect(component.bannerVisible()).toBe(true);"],
            ["+", "});"]
          ],
          fullLines: [
            "describe('TaskResourceStatusComponent', () => {",
            "  it('keeps banner steady when /details/review returns identical stale reason', () => {",
            "    expect(component.bannerVisible()).toBe(true);",
            "  });",
            "});"
          ]
        }
      ],
      modules: [
        { name: "task-detail/state/", files: 3, loc: 410, sizeKb: 15.1, touchedPct: 18, note: "Prefetch & State-Guards (+24/-10 LOC)" },
        { name: "task-detail/components/", files: 4, loc: 620, sizeKb: 22.8, touchedPct: 6, note: "Banner-Component + Unit-Spec (+14/-4 LOC)" }
      ],
      deps: {
        summary: "Isolierter Frontend-State-Fix: task-resource-status.component.ts ← task-resource-prefetch.service.ts ← /api/tasks/:id/details/{review,git}.",
        callSites: [
          ["task-detail.html", "L7", "Rendert <app-task-resource-status>"],
          ["task-resource-prefetch.service.ts", "L58–74", "Poll-Revalidierung alle 2s"],
          ["task-resource-states.ts", "L12–40", "Definitionen für stale / ready"]
        ]
      }
    },
    "AGT-4937": {
      branch: "task/private-prototype-maximize-canvas",
      files: [
        {
          path: "vnext-prototype/shared/canvas-shell.css",
          dir: "vnext-prototype/shared/",
          name: "canvas-shell.css",
          loc: 118,
          size: "4.3 KB",
          add: 46,
          del: 12,
          diffLines: [
            ["+", ".shared-canvas.maximized { grid-template-columns: minmax(0, 1fr) 360px; }"],
            ["+", ".shared-canvas.maximized.rail-hidden { grid-template-columns: minmax(0, 1fr); }"]
          ],
          fullLines: [
            ".shared-canvas { display: grid; flex: 1; min-height: 0; }",
            ".shared-canvas.maximized { grid-template-columns: minmax(0, 1fr) 360px; }"
          ]
        }
      ],
      modules: [
        { name: "vnext-prototype/shared/", files: 3, loc: 340, sizeKb: 12.6, touchedPct: 45, note: "Shared Canvas + Context Panel Shell" },
        { name: "frontend/.../concept-reader/", files: 2, loc: 290, sizeKb: 10.4, touchedPct: 20, note: "Geplante gemeinsame Basis mit UI-D7" }
      ],
      deps: {
        summary: "Gemeinsame Shell-Komponente für Prototype Canvas und Concept Dossier Reader (vgl. UI-D7).",
        callSites: [
          ["vnext-prototype/shared/canvas-shell.ts", "L1–95", "Resize/Maximize-State & Context-Rail-Toggle"],
          ["frontend/.../concept-reader.ts", "Geplant", "Nutzt dieselbe Maximize-Container-Logik"]
        ]
      }
    },
    "AGT-4979": {
      branch: "research/comparison-run-prompts-skills",
      files: [
        {
          path: "results/comparison-run-12-cases.json",
          dir: "results/",
          name: "comparison-run-12-cases.json",
          loc: 186,
          size: "8.9 KB",
          add: 186,
          del: 0,
          diffLines: [
            ["+", "{ \"cases\": 12, \"oldVersion\": \"v1.2\", \"newVersion\": \"v1.3\","],
            ["+", "  \"costOld\": \"$1.88\", \"costNew\": \"$1.72\", \"passOld\": 10, \"passNew\": 12 }"]
          ],
          fullLines: [
            "{ \"cases\": 12, \"oldVersion\": \"v1.2\", \"newVersion\": \"v1.3\",",
            "  \"costOld\": \"$1.88\", \"costNew\": \"$1.72\", \"passOld\": 10, \"passNew\": 12 }"
          ]
        }
      ],
      modules: [
        { name: "results/", files: 2, loc: 240, sizeKb: 11.2, touchedPct: 100, note: "Benchmark-Rohdaten & Vergleichstabellen (Read-only)" }
      ],
      deps: {
        summary: "Reproduzierbarer Vergleichslauf über 12 historische Aufgaben ohne Produktcode-Änderung.",
        callSites: [
          ["runner/eval/PromptComparisonRunner.cs", "L40–118", "Führt alte & neue Prompt-Version auf identischem Seed aus"]
        ]
      }
    },
    "DEC-INST-159": {
      branch: "instructions/surveyor-v1.4",
      files: [
        {
          path: "instructions/roles/surveyor.md",
          dir: "instructions/roles/",
          name: "surveyor.md",
          loc: 94,
          size: "3.8 KB",
          add: 18,
          del: 24,
          diffLines: [
            ["-", "- List all files in repository before answering."],
            ["+", "- Restrict discovery to touched modules + direct call-sites (saves ~8% tokens)."],
            ["+", "- Emit structured JSON summary for downstream Code-Review."]
          ],
          fullLines: [
            "# Role Skill: surveyor (v1.4)",
            "- Restrict discovery to touched modules + direct call-sites (saves ~8% tokens).",
            "- Emit structured JSON summary for downstream Code-Review."
          ]
        }
      ],
      modules: [
        { name: "instructions/roles/", files: 1, loc: 94, sizeKb: 3.8, touchedPct: 44, note: "Role Skill Markdown (+18/-24 LOC)" }
      ],
      deps: {
        summary: "Wird von Discovery- & Code-Inventur-Runs geladen (gepinnt via Version-Pin).",
        callSites: [
          ["backend/Policies/RoleSkillRegistry.cs", "L22–60", "Lädt surveyor.md per Version-Pin"]
        ]
      }
    },
    "AGT-4852": {
      branch: "ops/recover-auto-review-owner",
      files: [
        {
          path: "ops/runbooks/auto-review-owner-recovery.sh",
          dir: "ops/runbooks/",
          name: "auto-review-owner-recovery.sh",
          loc: 48,
          size: "1.9 KB",
          add: 12,
          del: 4,
          diffLines: [
            ["+", "# Reclaim orphaned Auto Review lease after 15m heartbeat miss"],
            ["+", "agt-ops review-lease reclaim --timeout=15m --failover=standby"]
          ],
          fullLines: [
            "#!/usr/bin/env bash",
            "agt-ops review-lease reclaim --timeout=15m --failover=standby"
          ]
        }
      ],
      modules: [
        { name: "ops/runbooks/", files: 2, loc: 112, sizeKb: 4.5, touchedPct: 33, note: "Infra-Recovery-Skripte" }
      ],
      deps: {
        summary: "Behebt verwaiste Auto-Review-Leases zwischen Review-Runner & Scheduler.",
        callSites: [
          ["backend/Runners/AutoReviewLeaseMonitor.cs", "L75–130", "30-Minuten-Owner-Timeout"]
        ]
      }
    }
  };

  var TASK_RUNTIME_DATA = {
    "AGT-5114": {
      runner: "remote-runner · cli #1",
      runtime: "23m 3s (CLI 15m 1s)",
      worktree: "/home/agent/runner-work/PROJ-002/worktrees/AGT-5114",
      pins: ["wait-for-builds 1.0.0", "card-writing-guide 1.0.0"],
      steps: [
        ["Pre-steps & Quota Check", "Pass", "badge-success", "12s"],
        ["Core Agent Work (Opus 5.5 h)", "Pass", "badge-success", "15m 1s"],
        ["Visual Review (7 Captures)", "Pass", "badge-success", "4m 18s"],
        ["Concept Fit Aspect", "Pass", "badge-success", "1m 40s"],
        ["Sight Review (Human)", "Awaiting", "badge-blue", "aktiv"]
      ],
      logs: [
        ["Orchestrator · DECISION", "[quota-admission] launch: quota ok"],
        ["Visual Review", "7 captures saved (top/case/loop/open-decisions, light & dark)"],
        ["Orchestrator · DELIVERED", "Concept delivered: docs/quota-aware-distribution/index.html"]
      ]
    },
    "AGT-4930": {
      runner: "runner_1f023d42 (remote)",
      runtime: "2m 14s (parked 5d ago)",
      worktree: "/home/agent/runner-work/PROJ-002/worktrees/AGT-4930",
      pins: ["wait-for-builds 1.0.0", "card-writing-guide 1.0.0"],
      steps: [
        ["Pre-check & Worktree Mount", "Pass", "badge-success", "9s"],
        ["Baseline Verification (0ca83329)", "Blocked", "badge-danger", "1m 12s"],
        ["Core Design Skill Audit", "Parked", "badge-warning", "—"],
        ["Visual Verification", "Pending", "badge-neutral", "—"]
      ],
      logs: [
        ["Git Pre-check", "git diff --check passed on clean worktree"],
        ["Runner · BLOCKER", "Missing baseline 0ca83329 & unreachable local sessions for AGT-4899"],
        ["Salvage", "Worktree preserved at agent-studio/salvage/runner_1f023d42/.../AGT-4930"]
      ]
    },
    "AGT-5127": {
      runner: "runner_bac5bc1c",
      runtime: "4m 48s (Auto review aktiv)",
      worktree: "/home/agent/runner-work/PROJ-002/worktrees/AGT-5127",
      pins: ["wait-for-builds 1.0.0", "card-writing-guide 1.0.0"],
      steps: [
        ["Brief Check", "Pass", "badge-success", "8s"],
        ["Core Agent Work (Opus 5.5 m)", "Pass", "badge-success", "3m 12s"],
        ["Unit Spec (vitest/karma)", "Pass", "badge-success", "52s"],
        ["Auto Review Aspect", "Running", "badge-blue", "36s"]
      ],
      logs: [
        ["TASK COMPLETE", "13k output tokens · deduplicated trace event"],
        ["RUNNER", "3 progress updates collapsed; zero test regressions"]
      ]
    },
    "AGT-4937": {
      runner: "Noch nicht zugewiesen (Preparation)",
      runtime: "0m 0s",
      worktree: "develop (planned branch)",
      pins: ["wait-for-builds 1.0.0", "card-writing-guide 1.0.0"],
      steps: [
        ["Preparation & Dependency Check", "Ready", "badge-success", "—"],
        ["Core Agent Work", "Pending", "badge-neutral", "—"],
        ["Visual Parity Check (Light/Dark)", "Pending", "badge-neutral", "—"]
      ],
      logs: [
        ["Planner", "Waiting on UI-D7 decision alignment with Concept Reader."]
      ]
    },
    "AGT-4979": {
      runner: "remote-eval-2 · batch #4",
      runtime: "9m 18s",
      worktree: "/home/agent/runner-work/PROJ-002/worktrees/AGT-4979",
      pins: ["wait-for-builds 1.0.0", "eval-harness 2.1.0"],
      steps: [
        ["Case Selection (12 recent tasks)", "Pass", "badge-success", "24s"],
        ["Baseline Run (v1.2)", "Pass", "badge-success", "4m 10s"],
        ["Candidate Run (v1.3)", "Pass", "badge-success", "3m 52s"],
        ["Cost & Pass Aggregation", "Pass", "badge-success", "52s"]
      ],
      logs: [
        ["Eval Harness", "v1.3 passed 12/12 vs v1.2 10/12; total cost $1.72 (-8.5%)"]
      ]
    },
    "DEC-INST-159": {
      runner: "remote-runner · cli #2",
      runtime: "3m 42s",
      worktree: "/home/agent/runner-work/PROJ-002/worktrees/DEC-INST-159",
      pins: ["card-writing-guide 1.0.0"],
      steps: [
        ["Prompt Lint & Schema Check", "Pass", "badge-success", "14s"],
        ["12-Case Eval Replay", "Pass", "badge-success", "3m 12s"],
        ["Owner Approval", "Awaiting", "badge-blue", "aktiv"]
      ],
      logs: [
        ["Instruction Guard", "No regression detected across 12 surveyor runs."]
      ]
    },
    "AGT-4852": {
      runner: "review-host-01 (orphaned lease)",
      runtime: "31m stalled · 5d waiting",
      worktree: "/home/agent/runner-work/PROJ-002/worktrees/AGT-4852",
      pins: ["ops-warden 1.2.0"],
      steps: [
        ["Lease Heartbeat Monitor", "Detected", "badge-warning", "30m"],
        ["Worktree Health Pre-Check", "Pass", "badge-success", "18s"],
        ["Owner Recovery Decision", "Escalated", "badge-danger", "wartet"]
      ],
      logs: [
        ["Ops Monitor", "Last run completed at 2026-12-10 08:14 UTC; owner lease expired."]
      ]
    }
  };

  function getPipelineGanttData(taskId) {
    if (taskId === "AGT-5114") {
      return [
        {
          name: "Pre-Steps & Quota Baseline",
          ownerId: "mira",
          status: "Passed",
          cls: "badge-success",
          color: "#64748b",
          left: 0,
          width: 7,
          dur: "45s",
          activeMin: 0.75,
          tok: "0.02M",
          tokNum: 0.02,
          cost: "$0.01",
          costNum: 0.01,
          isWait: false,
          substeps: [
            { tag: "Queue", label: "Scheduler & Quota Snapshot", left: 0, width: 2.5, dur: "12s", tok: "—", cost: "$0.00" },
            { tag: "Git", label: "Worktree & Baseline 647a46f1b8", left: 2.5, width: 4.5, dur: "33s", tok: "0.02M", cost: "$0.01" }
          ]
        },
        {
          name: "Core Agent Work (Opus 5.5 h)",
          ownerId: "theo",
          status: "Passed",
          cls: "badge-success",
          color: "#2563eb",
          left: 7,
          width: 55,
          dur: "15m 01s",
          activeMin: 15.0,
          tok: "17.40M",
          tokNum: 17.40,
          cost: "$8.42",
          costNum: 8.42,
          isWait: false,
          substeps: [
            { tag: "Read", label: "Inventur: 13 Admission Call-Sites", left: 7, width: 15, dur: "4m 05s", tok: "4.60M", cost: "$2.18" },
            { tag: "Design", label: "F1/F2 Diagramme & QD-D1..QD-D8", left: 22, width: 21, dur: "5m 48s", tok: "6.90M", cost: "$3.36" },
            { tag: "HTML", label: "Dossier index.html + workbench.json", left: 43, width: 19, dur: "5m 08s", tok: "5.90M", cost: "$2.88" }
          ]
        },
        {
          name: "Tool & Visual Captures",
          ownerId: "jonas",
          status: "Passed",
          cls: "badge-success",
          color: "#0f766e",
          left: 62,
          width: 17,
          dur: "4m 18s",
          activeMin: 4.3,
          tok: "1.40M",
          tokNum: 1.40,
          cost: "$0.70",
          costNum: 0.70,
          isWait: false,
          substeps: [
            { tag: "Browser", label: "Desktop 1440px (Light & Dark)", left: 62, width: 8, dur: "2m 02s", tok: "0.65M", cost: "$0.32" },
            { tag: "Browser", label: "Mobile 390px & Overflow-Check", left: 70, width: 9, dur: "2m 16s", tok: "0.75M", cost: "$0.38" }
          ]
        },
        {
          name: "Concept-Fit Review Aspect",
          ownerId: "clara",
          status: "Passed",
          cls: "badge-success",
          color: "#157347",
          left: 79,
          width: 8,
          dur: "1m 40s",
          activeMin: 1.7,
          tok: "1.10M",
          tokNum: 1.10,
          cost: "$0.55",
          costNum: 0.55,
          isWait: false,
          substeps: [
            { tag: "Aspect", label: "R3/R6 & Admission-Abgleich", left: 79, width: 4.5, dur: "58s", tok: "0.60M", cost: "$0.30" },
            { tag: "Signoff", label: "Schema & Task-Budget Check", left: 83.5, width: 3.5, dur: "42s", tok: "0.50M", cost: "$0.25" }
          ]
        },
        {
          name: "Decision Gate · Sight Review",
          ownerId: "robert_owner",
          status: "Awaiting 0/8",
          cls: "badge-blue",
          color: "#d97706",
          left: 87,
          width: 13,
          dur: "14m…",
          activeMin: 0,
          waitLabel: "14m (aktiv)",
          tok: "—",
          tokNum: 0,
          cost: "$0.00",
          costNum: 0,
          isWait: true,
          substeps: [
            { tag: "Gate", label: "Robert liest Report & prüft QD-D1..D8", left: 87, width: 13, dur: "14m…", tok: "—", cost: "$0.00" }
          ]
        }
      ];
    }
    if (taskId === "AGT-4930") {
      return [
        {
          name: "Pre-Steps & Qualifizierung",
          ownerId: "mira",
          status: "Passed",
          cls: "badge-success",
          color: "#64748b",
          left: 0,
          width: 9,
          dur: "9s",
          activeMin: 0.15,
          tok: "0.01M",
          tokNum: 0.01,
          cost: "$0.01",
          costNum: 0.01,
          isWait: false,
          substeps: [
            { tag: "Mount", label: "Worktree & Branch task/vnext-prototype", left: 0, width: 4.5, dur: "4s", tok: "—", cost: "$0.00" },
            { tag: "Lint", label: "Clean diff pre-flight check", left: 4.5, width: 4.5, dur: "5s", tok: "0.01M", cost: "$0.01" }
          ]
        },
        {
          name: "Baseline Check (0ca83329)",
          ownerId: "lina",
          status: "Blocked",
          cls: "badge-danger",
          color: "#b91c1c",
          left: 9,
          width: 21,
          dur: "1m 12s",
          activeMin: 1.2,
          tok: "0.38M",
          tokNum: 0.38,
          cost: "$0.15",
          costNum: 0.15,
          isWait: false,
          substeps: [
            { tag: "Search", label: "Suche AGT-4899 Handoff & Commit", left: 9, width: 11, dur: "38s", tok: "0.21M", cost: "$0.08" },
            { tag: "Halt", label: "Schreibe results/needs-input.md", left: 20, width: 10, dur: "34s", tok: "0.17M", cost: "$0.07" }
          ]
        },
        {
          name: "Decision Gate · Escalated",
          ownerId: "robert_ops",
          status: "5d waiting",
          cls: "badge-warning",
          color: "#b45309",
          left: 30,
          width: 70,
          dur: "5d waiting",
          activeMin: 0,
          waitLabel: "5d parked",
          tok: "—",
          tokNum: 0,
          cost: "$0.00",
          costNum: 0,
          isWait: true,
          substeps: [
            { tag: "Gate", label: "Wartet auf Operator-Baseline oder vNext-Fallback", left: 30, width: 70, dur: "5d", tok: "—", cost: "$0.00" }
          ]
        }
      ];
    }
    if (taskId === "AGT-4979") {
      return [
        {
          name: "Qualify & Seed Freeze",
          ownerId: "mira",
          status: "Passed",
          cls: "badge-success",
          color: "#64748b",
          left: 0,
          width: 10,
          dur: "28s",
          activeMin: 0.45,
          tok: "0.04M",
          tokNum: 0.04,
          cost: "$0.03",
          costNum: 0.03,
          isWait: false,
          substeps: [
            { tag: "Setup", label: "12 Studio-Cases + Seed 42 einfrieren", left: 0, width: 10, dur: "28s", tok: "0.04M", cost: "$0.03" }
          ]
        },
        {
          name: "Comparison Run (24 Isolierte Läufe)",
          ownerId: "sara",
          status: "Passed",
          cls: "badge-success",
          color: "#2563eb",
          left: 10,
          width: 62,
          dur: "6m 40s",
          activeMin: 6.7,
          tok: "1.82M",
          tokNum: 1.82,
          cost: "$1.45",
          costNum: 1.45,
          isWait: false,
          substeps: [
            { tag: "v1.2", label: "12 Baseline Runs ($1.88 · 10/12 Pass)", left: 10, width: 32, dur: "3m 28s", tok: "0.95M", cost: "$0.76" },
            { tag: "v1.3", label: "12 Kandidat Runs ($1.72 · 12/12 Pass)", left: 42, width: 30, dur: "3m 12s", tok: "0.87M", cost: "$0.69" }
          ]
        },
        {
          name: "Synthesis & Eval Verify",
          ownerId: "emil",
          status: "Passed",
          cls: "badge-success",
          color: "#157347",
          left: 72,
          width: 28,
          dur: "1m 18s",
          activeMin: 1.3,
          tok: "0.29M",
          tokNum: 0.29,
          cost: "$0.24",
          costNum: 0.24,
          isWait: false,
          substeps: [
            { tag: "Diff", label: "Cost-Delta -8.5% & Repro 98% berechnen", left: 72, width: 14, dur: "40s", tok: "0.15M", cost: "$0.12" },
            { tag: "Pin", label: "Empfehlung an DEC-INST-159 senden", left: 86, width: 14, dur: "38s", tok: "0.14M", cost: "$0.12" }
          ]
        }
      ];
    }
    if (taskId === "DEC-INST-159") {
      return [
        {
          name: "Qualify (General / Change)",
          ownerId: "mira",
          status: "Passed",
          cls: "badge-success",
          color: "#64748b",
          left: 0,
          width: 14,
          dur: "22s",
          activeMin: 0.35,
          tok: "0.03M",
          tokNum: 0.03,
          cost: "$0.02",
          costNum: 0.02,
          isWait: false,
          substeps: [
            { tag: "Qualify", label: "Rollenzuweisung Paula (Prompt Steward) + Eval-Gate", left: 0, width: 14, dur: "22s", tok: "0.03M", cost: "$0.02" }
          ]
        },
        {
          name: "Draft & Update surveyor.md",
          ownerId: "paula",
          status: "Passed",
          cls: "badge-success",
          color: "#2563eb",
          left: 14,
          width: 24,
          dur: "1m 05s",
          activeMin: 1.1,
          tok: "0.09M",
          tokNum: 0.09,
          cost: "$0.06",
          costNum: 0.06,
          isWait: false,
          substeps: [
            { tag: "Edit", label: "surveyor.md R3 & In-Place-Regel ergänzen", left: 14, width: 24, dur: "1m 05s", tok: "0.09M", cost: "$0.06" }
          ]
        },
        {
          name: "Eval Suite (12/12 Pass)",
          ownerId: "emil",
          status: "Passed",
          cls: "badge-success",
          color: "#157347",
          left: 38,
          width: 44,
          dur: "2m 10s",
          activeMin: 2.2,
          tok: "0.33M",
          tokNum: 0.33,
          cost: "$0.22",
          costNum: 0.22,
          isWait: false,
          substeps: [
            { tag: "Schema", label: "Frontmatter & JSON v2 Validierung", left: 38, width: 16, dur: "42s", tok: "0.08M", cost: "$0.05" },
            { tag: "Replay", label: "12 Regression-Cases (-8.2% tok)", left: 54, width: 28, dur: "1m 28s", tok: "0.25M", cost: "$0.17" }
          ]
        },
        {
          name: "Decision Gate · Publish & Pin",
          ownerId: "robert_owner",
          status: "Ready",
          cls: "badge-blue",
          color: "#d97706",
          left: 82,
          width: 18,
          dur: "bereit",
          activeMin: 0,
          waitLabel: "Pin ausstehend",
          tok: "—",
          tokNum: 0,
          cost: "$0.00",
          costNum: 0,
          isWait: true,
          substeps: [
            { tag: "Gate", label: "Wartet auf 1-Klick Canary / Pin v1.4", left: 82, width: 18, dur: "offen", tok: "—", cost: "$0.00" }
          ]
        }
      ];
    }
    if (taskId === "AGT-4852") {
      return [
        {
          name: "Alert & Lease Telemetry",
          ownerId: "pulse",
          status: "Passed",
          cls: "badge-success",
          color: "#64748b",
          left: 0,
          width: 14,
          dur: "18s",
          activeMin: 0.3,
          tok: "0.03M",
          tokNum: 0.03,
          cost: "$0.02",
          costNum: 0.02,
          isWait: false,
          substeps: [
            { tag: "Watchdog", label: "Heartbeat Timeout (>15m) auf slot-2", left: 0, width: 14, dur: "18s", tok: "0.03M", cost: "$0.02" }
          ]
        },
        {
          name: "Automated Pre-Checks",
          ownerId: "max",
          status: "Passed",
          cls: "badge-success",
          color: "#2563eb",
          left: 14,
          width: 24,
          dur: "1m 04s",
          activeMin: 1.1,
          tok: "0.28M",
          tokNum: 0.28,
          cost: "$0.21",
          costNum: 0.21,
          isWait: false,
          substeps: [
            { tag: "PID", label: "Prüfe PID 48120 Aktivität (0% CPU)", left: 14, width: 12, dur: "30s", tok: "0.14M", cost: "$0.10" },
            { tag: "Git", label: "Verify 0 dirty worktree locks", left: 26, width: 12, dur: "34s", tok: "0.14M", cost: "$0.11" }
          ]
        },
        {
          name: "Decision Gate · Runbook",
          ownerId: "robert_ops",
          status: "Escalated",
          cls: "badge-danger",
          color: "#b91c1c",
          left: 38,
          width: 62,
          dur: "14m stale",
          activeMin: 0,
          waitLabel: "14m stale wait",
          tok: "—",
          tokNum: 0,
          cost: "$0.00",
          costNum: 0,
          isWait: true,
          substeps: [
            { tag: "Gate", label: "Wartet auf Lease-Reclaim (Szenario SC-2)", left: 38, width: 62, dur: "14m…", tok: "—", cost: "$0.00" }
          ]
        }
      ];
    }
    return [
      {
        name: "Qualify & Repo Brief",
        ownerId: "mira",
        status: "Passed",
        cls: "badge-success",
        color: "#64748b",
        left: 0,
        width: 8,
        dur: "14s",
        activeMin: 0.2,
        tok: "0.02M",
        tokNum: 0.02,
        cost: "$0.01",
        costNum: 0.01,
        isWait: false,
        substeps: [
          { tag: "Mount", label: "Worktree & Baseline Check", left: 0, width: 4, dur: "6s", tok: "—", cost: "$0.00" },
          { tag: "Brief", label: "Brief-Constraints validieren", left: 4, width: 4, dur: "8s", tok: "0.02M", cost: "$0.01" }
        ]
      },
      {
        name: "Core Implementation",
        ownerId: "lukas",
        status: "Passed",
        cls: "badge-success",
        color: "#2563eb",
        left: 8,
        width: 60,
        dur: "3m 52s",
        activeMin: 3.9,
        tok: "0.84M",
        tokNum: 0.84,
        cost: "$0.56",
        costNum: 0.56,
        isWait: false,
        substeps: [
          { tag: "Read", label: "Resource-Banner Store analysieren", left: 8, width: 16, dur: "58s", tok: "0.22M", cost: "$0.14" },
          { tag: "Edit", label: "State-Reconciliation Patch (2 files)", left: 24, width: 26, dur: "1m 44s", tok: "0.41M", cost: "$0.28" },
          { tag: "Spec", label: "Regression-Test banner reload ergänzen", left: 50, width: 18, dur: "1m 10s", tok: "0.21M", cost: "$0.14" }
        ]
      },
      {
        name: "Build & Test Gate",
        ownerId: "runner",
        status: "Passed",
        cls: "badge-success",
        color: "#157347",
        left: 68,
        width: 18,
        dur: "52s",
        activeMin: 0.9,
        tok: "0.08M",
        tokNum: 0.08,
        cost: "$0.06",
        costNum: 0.06,
        isWait: false,
        substeps: [
          { tag: "Test", label: "ng test task-resource-status (14/14)", left: 68, width: 11, dur: "32s", tok: "0.05M", cost: "$0.04" },
          { tag: "Build", label: "Production bundle typecheck", left: 79, width: 7, dur: "20s", tok: "0.03M", cost: "$0.02" }
        ]
      },
      {
        name: "Auto Review & Aspects",
        ownerId: "hana",
        status: "Running",
        cls: "badge-blue",
        color: "#0f766e",
        left: 86,
        width: 14,
        dur: "42s…",
        activeMin: 0.7,
        tok: "0.12M",
        tokNum: 0.12,
        cost: "$0.11",
        costNum: 0.11,
        isWait: false,
        substeps: [
          { tag: "Review", label: "Code-Diff & R1-R9 Aspect Prüfer", left: 86, width: 14, dur: "42s…", tok: "0.12M", cost: "$0.11" }
        ]
      }
    ];
  }

  var TASK_BRIEF_DATA = {
    "AGT-5114": {
      goal: "Deliver a Dossier at docs/quota-aware-distribution/index.html answering how the team distributes waiting cards across providers by quota windows.",
      why: "15 Dec 2026: Claude weekly window at 95% with 2h to reset while Codex sat at 12%; operator had to move 9 cards by hand.",
      criteria: [
        "Measure current admission mechanics at develop 647a46f1b8",
        "Propose owner decisions with explicit options, recommendations & reasons",
        "Design F2 decision-loop diagram & card-sized implementation slices"
      ],
      lineage: ["Parent Dossier: AGT-W3502 (Proposed)", "Related: AGT-5068 (Gemini agy quota)", "UI Concept: AGT-UI-NEXT"]
    },
    "AGT-4930": {
      goal: "Evaluate GitHub design skills and simplify expanded cards in the local vNext prototype without losing status clarity.",
      why: "Expanded prototype cards had excessive visual density and duplicated status badges; GitHub design skills should inform the vNext standard.",
      criteria: [
        "Audit 3–5 relevant GitHub design skills against Agent Studio constraints (R1–R9)",
        "Deliver simplified expanded card layout in local vNext prototype",
        "Document handoff status cleanly in results/status.md"
      ],
      lineage: ["Parent Dossier: AGT-W3500", "Depends on: AGT-4899 (local baseline 0ca83329)", "Related: AGT-4937"]
    },
    "AGT-5127": {
      goal: "Keep card resource banners steady while the server keeps returning stale with the identical reason during polling.",
      why: "Opening AGT-5114 caused 'Review information unavailable' to flicker every 2 seconds across 10 identical polls.",
      criteria: [
        "Reproduce flicker in unit spec with repeated stale reason responses",
        "Keep previous banner state during identical-state revalidation",
        "Banner changes only when state or reason actually changes"
      ],
      lineage: ["Triggered by: AGT-5114 live observation", "Area: Task and board UI"]
    },
    "AGT-4937": {
      goal: "Maximize every shared canvas with its collapsible context panel across prototype and dossier views.",
      why: "Narrow embedded frames clip KPI rows and force horizontal scrolling even in Fit mode.",
      overviewText: "Aligns vNext canvas maximize behavior with the Concept Dossier Reader (UI-D7).",
      promptMd: "# Task AGT-4937\nImplement shared `.shared-canvas.maximized` shell with Fit/1440/768/390 width switcher and collapsible Context Panel.",
      criteria: [
        "Full-width canvas with Fit / 1440 / 768 / 390 responsive switch",
        "Collapsible Context Panel sharing state cleanly with Concept Reader (UI-D7)"
      ],
      lineage: ["Parent Dossier: AGT-W3498", "Aligned with: AGT-UI-NEXT (UI-D7)"]
    },
    "AGT-4979": {
      goal: "Run old vs new prompt/skill versions side-by-side on the same recent 12 cases with cost shown first.",
      why: "Prompt changes previously landed without empirical token-cost and pass-rate comparison.",
      overviewText: "Research & Evaluation task producing cost-first comparison tables before pinning new role skills.",
      promptMd: "# Task AGT-4979\nReplay 12 recent surveyor cases on v1.2 vs v1.3. Report cost delta first, then pass-rate & latency.",
      criteria: [
        "Identical 12 historical case seeds for v1.2 and v1.3",
        "Cost and token delta displayed in the primary table header"
      ],
      lineage: ["Type: Research / Audit", "Feeds: DEC-INST-159"]
    },
    "DEC-INST-159": {
      goal: "Tighten surveyor role discovery scope to touched modules & call-sites and emit structured JSON.",
      why: "Full-repo scans inflated discovery token cost by ~18% on small S/M tasks.",
      overviewText: "Prompt & Role-Skill update verified via AGT-4979 comparison run.",
      promptMd: "# Role Skill: surveyor v1.4\n- Restrict discovery to touched modules + direct call-sites.\n- Emit structured JSON summary for downstream Code-Review.",
      criteria: [
        "12/12 eval cases pass in AGT-4979",
        "Token reduction >= 5% without missed call-sites"
      ],
      lineage: ["Type: Docs / Prompt", "Verified by: AGT-4979"]
    },
    "AGT-4852": {
      goal: "Recover orphaned Auto Review lease and prevent 30-minute silent stalls.",
      why: "Auto Review had no active owner for 30 minutes after host disconnect on 2026-12-10 08:14 UTC.",
      overviewText: "Operational intervention with Pre-Check, Lease-Reclaim, and Health verification.",
      promptMd: "# Ops Runbook AGT-4852\n1. Verify worktree lock state.\n2. Reclaim orphaned review lease.\n3. Confirm standby review host heartbeat.",
      criteria: [
        "Orphaned lease reclaimed cleanly without losing worktree commits",
        "Auto Review resumes and passes health probe"
      ],
      lineage: ["Type: Ops / Intervention", "Surfaced on: Operations & Needs decision"]
    }
  };

  function renderTaskTabs(taskId, primaryLabel) {
    var code = TASK_CODE_DATA[taskId] || { files: [] };
    var lc = TASK_LIFECYCLES[taskId] || { codeMode: "Code" };
    var isNonCode = lc.codeMode.indexOf("Nicht-Code") === 0;
    var tabs = [
      { id: "primary", label: primaryLabel },
      { id: "brief", label: "Brief & Prompts" },
      { id: "evidence", label: "Review & Evidence" },
      { id: "pipeline", label: "Pipeline & Gantt" },
      { id: "code", label: (isNonCode ? "Artefakte" : "Code") + " (" + code.files.length + ")" }
    ];
    return (
      '<nav class="task-tabs-bar" role="tablist" aria-label="Task Ansichten">' +
      tabs.map(function (t) {
        return '<button type="button" class="task-underline-tab ' + (state.taskViewTab === t.id ? "active" : "") + '" data-task-tab="' + t.id + '">' + escapeHtml(t.label) + "</button>";
      }).join("") +
      "</nav>"
    );
  }

  function renderTaskShellHeader(opts) {
    var est = TASK_ESTIMATES[opts.taskId] || {};
    var metric = opts.traceMetric || (est.actual || est.tokensEst || "");
    return (
      renderTaskTypeBar(opts.taskId) +
      '<div class="task-header">' +
      '  <div class="task-header-top">' +
      '    <div class="task-header-main">' +
      '      <div class="task-header-meta">' +
      '        <a href="#board" class="btn btn-sm">← Board</a>' +
      '        <span class="mono" style="font-weight:700;">' + escapeHtml(opts.taskId) + "</span>" +
      typeBadge(opts.typeLabel) +
      laneBadge(opts.laneLabel) +
      (opts.extraMetaHtml || "") +
      "      </div>" +
      '      <h1 class="task-title-line">' + opts.titleHtml + "</h1>" +
      "    </div>" +
      '    <div class="task-header-right">' +
      '      <button type="button" class="model-trace-toggle" data-toggle-task-trace="1" aria-expanded="' + (state.taskTraceOpen ? "true" : "false") + '">' +
      (metric ? '<span class="mono" style="margin-right:4px;">' + escapeHtml(metric) + "</span> · " : "") +
      escapeHtml(est.model || "") + " ▾</button>" +
      (opts.extraActionsHtml || "") +
      "    </div>" +
      "  </div>" +
      renderLifecycleStepper(opts.taskId) +
      renderTaskTabs(opts.taskId, opts.primaryLabel) +
      "</div>" +
      (state.taskTraceOpen ? '<div style="padding:10px 18px;border-bottom:1px solid var(--studio-border);background:var(--studio-bg-surface);">' + renderTraceStepsBox(est.trace || [], "Modell-Entscheidungsweg für " + opts.taskId + " (" + (est.model || "") + ")") + "</div>" : "")
    );
  }

  function renderCodeExplorerTab(taskId) {
    var code = TASK_CODE_DATA[taskId] || { branch: "main", files: [], modules: [], deps: { summary: "", callSites: [] } };
    var selectedPath = state.selectedFileByTask[taskId] || (code.files[0] ? code.files[0].path : "");
    var activeFile = code.files.filter(function (f) { return f.path === selectedPath; })[0] || code.files[0];

    return (
      '<div class="task-scroll-body">' +
      bpNote("In-Place Code-Repräsentation (kein „Open in VS Code“ nötig): Wechsle frei zwischen Ordnerstruktur & Diff/Volltext, proportionalen Modulgrößen und dem Dependencies/Call-Site-Graphen.") +
      '  <div class="board-toolbar" style="margin-bottom:10px;">' +
      '    <div class="seg-tabs">' +
      '      <button type="button" class="seg-tab ' + (state.codeSubView === "tree" ? "active" : "") + '" data-csub="tree">Ordnerstruktur &amp; Diff</button>' +
      '      <button type="button" class="seg-tab ' + (state.codeSubView === "modules" ? "active" : "") + '" data-csub="modules">Modulgrößen (LOC / KB)</button>' +
      '      <button type="button" class="seg-tab ' + (state.codeSubView === "deps" ? "active" : "") + '" data-csub="deps">Dependencies &amp; Call-Sites</button>' +
      "    </div>" +
      '    <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;">' +
      '      <span class="badge badge-neutral mono">' + escapeHtml(code.branch) + "</span>" +
      sectionCtxActions(taskId, "Code & Struktur") +
      "    </div>" +
      "  </div>" +
      (state.codeSubView === "tree"
        ? '<div class="code-explorer-grid">' +
          '  <div class="file-tree">' +
          '    <div class="tree-folder">Worktree Files (' + code.files.length + ")</div>" +
          code.files.map(function (f) {
            return (
              '<button type="button" class="tree-file ' + (activeFile && activeFile.path === f.path ? "active" : "") + '" data-pick-file="' + escapeHtml(f.path) + '">' +
              '  <span class="tree-file-name" title="' + escapeHtml(f.path) + '">' + escapeHtml(f.dir + f.name) + "</span>" +
              '  <span>' + (f.add ? '<span class="loc-add">+' + f.add + "</span> " : "") + (f.del ? '<span class="loc-del">-' + f.del + "</span>" : "") + "</span>" +
              "</button>"
            );
          }).join("") +
          "  </div>" +
          '  <div class="code-viewer">' +
          (activeFile
            ? '  <div class="code-viewer-head">' +
              '    <div><strong class="mono" style="font-size:12px;">' + escapeHtml(activeFile.path) + '</strong> <span class="subtle" style="font-size:11.5px;">' + activeFile.loc + " LOC · " + activeFile.size + "</span></div>" +
              '    <div class="seg-tabs">' +
              '      <button type="button" class="seg-tab ' + (state.codeDiffMode === "diff" ? "active" : "") + '" data-cdiff="diff">Diff</button>' +
              '      <button type="button" class="seg-tab ' + (state.codeDiffMode === "full" ? "active" : "") + '" data-cdiff="full">Volltext</button>' +
              "    </div>" +
              "  </div>" +
              '  <div class="code-pre">' +
              (state.codeDiffMode === "diff"
                ? activeFile.diffLines.map(function (ln, idx) {
                    var cls = ln[0] === "+" ? "diff-add-line" : (ln[0] === "-" ? "diff-del-line" : "");
                    return '<div class="code-line ' + cls + '"><span class="code-ln">' + (idx + 1) + "</span><span>" + escapeHtml(ln[0] + " " + ln[1]) + "</span></div>";
                  }).join("")
                : activeFile.fullLines.map(function (line, idx) {
                    return '<div class="code-line"><span class="code-ln">' + (idx + 1) + "</span><span>" + escapeHtml(line) + "</span></div>";
                  }).join("")) +
              "  </div>"
            : '<div class="muted" style="padding:16px;">Keine Datei gewählt.</div>') +
          "  </div>" +
          "</div>"
        : state.codeSubView === "modules"
          ? '<div class="card">' +
            code.modules.map(function (m) {
              var maxLoc = Math.max.apply(null, code.modules.map(function (x) { return x.loc; }).concat([100]));
              var pct = Math.round((m.loc / maxLoc) * 100);
              return (
                '<div class="module-bar-row">' +
                '  <div><strong class="mono" style="font-size:12px;">' + escapeHtml(m.name) + '</strong><div class="subtle" style="font-size:11px;">' + escapeHtml(m.note) + "</div></div>" +
                '  <div class="module-bar-track"><div class="module-bar-fill" style="width:' + pct + '%;"></div></div>' +
                '  <div><strong>' + m.loc + ' LOC</strong> <span class="muted">(' + m.sizeKb + " KB)</span></div>" +
                '  <div><span class="badge ' + (m.touchedPct > 0 ? "badge-accent" : "badge-neutral") + '">' + m.touchedPct + "% berührt</span></div>" +
                "</div>"
              );
            }).join("") +
            "</div>"
          : '<div class="card panel">' +
            '  <div class="panel-head"><h3 class="panel-title">Dependencies &amp; Call-Sites</h3><span class="badge badge-info">Architektur-Kontext</span></div>' +
            '  <p style="margin-top:0;">' + escapeHtml(code.deps.summary) + "</p>" +
            '  <table class="data-table">' +
            "    <thead><tr><th>Datei / Modul</th><th>Stelle</th><th>Rolle / Abhängigkeit</th></tr></thead>" +
            "    <tbody>" +
            code.deps.callSites.map(function (cs) {
              return "<tr><td class='mono'><strong>" + escapeHtml(cs[0]) + "</strong></td><td class='mono muted'>" + escapeHtml(cs[1]) + "</td><td>" + escapeHtml(cs[2]) + "</td></tr>";
            }).join("") +
            "    </tbody>" +
            "  </table>" +
            "</div>") +
      "</div>"
    );
  }

  function formatPhaseTokSplit(tokNum, baseCachePct) {
    if (!tokNum || tokNum <= 0) return null;
    var totalK = Math.round(tokNum * 1000);
    var cPct = baseCachePct || 90;
    var inK = Math.max(1, Math.round(totalK * (100 - cPct) * 0.72 / 100));
    var outK = Math.max(1, Math.round(totalK * (100 - cPct) * 0.28 / 100));
    var fmtK = function (k) { return k >= 1000 ? (k / 1000).toFixed(2) + "M" : k + "k"; };
    return {
      inStr: fmtK(inK),
      outStr: fmtK(outK),
      cachePct: cPct,
      shortLine: "In " + fmtK(inK) + " · Out " + fmtK(outK) + " · " + cPct + "%C"
    };
  }

  function renderPipelineTimelineLiveTab(taskId) {
    var rt = TASK_RUNTIME_DATA[taskId] || { runner: "—", runtime: "—", worktree: "—", pins: [], steps: [], logs: [] };
    var est = TASK_ESTIMATES[taskId] || {};
    var split = est.tokSplit || { inTok: "—", outTok: "—", cacheTok: "—", cachePct: 90, inPct: 8, outPct: 2 };
    var allPhases = getPipelineGanttData(taskId);
    var hasWaitPhase = allPhases.some(function (p) { return p.isWait; });
    var visiblePhases = state.ganttHideWait ? allPhases.filter(function (p) { return !p.isWait; }) : allPhases;
    var maxSpan = 100;
    if (state.ganttHideWait && visiblePhases.length) {
      maxSpan = visiblePhases.reduce(function (m, p) { return Math.max(m, p.left + p.width); }, 1);
    }
    var steerMsgs = state.steerMessagesByTask[taskId] || [];
    var totalActiveMin = 0;
    var totalTok = 0;
    var totalCost = 0;
    allPhases.forEach(function (p) {
      totalActiveMin += p.activeMin || 0;
      totalTok += p.tokNum || 0;
      totalCost += p.costNum || 0;
    });
    var waitPhases = allPhases.filter(function (p) { return p.isWait; });
    var waitSummary = waitPhases.length ? waitPhases.map(function (w) { return w.waitLabel || w.dur; }).join(" + ") : "keine";

    return (
      '<div class="task-scroll-body">' +
      '  <div class="kpi-4">' +
      '    <div class="card kpi-card"><div class="kpi-label">Runner</div><div class="kpi-value" style="font-size:14px;">' + escapeHtml(rt.runner) + "</div></div>" +
      '    <div class="card kpi-card"><div class="kpi-label">Runtime</div><div class="kpi-value" style="font-size:14px;">' + escapeHtml(rt.runtime) + "</div></div>" +
      '    <div class="card kpi-card"><div class="kpi-label">Worktree</div><div class="kpi-sub mono" style="word-break:break-all;">' + escapeHtml(rt.worktree) + "</div></div>" +
      '    <div class="card kpi-card"><div class="kpi-label">Version Pins</div><div style="display:flex;gap:4px;flex-wrap:wrap;">' + rt.pins.map(function (p) { return '<span class="badge badge-success">' + escapeHtml(p) + "</span>"; }).join("") + "</div></div>" +
      "  </div>" +
      '  <div class="board-toolbar" style="margin-bottom:10px;">' +
      '    <div class="seg-tabs">' +
      '      <button type="button" class="seg-tab ' + (state.pipelineSubTab === "pipeline" || state.pipelineSubTab === "timeline" ? "active" : "") + '" data-psub="pipeline">Pipeline &amp; Gantt</button>' +
      '      <button type="button" class="seg-tab ' + (state.pipelineSubTab === "chart" ? "active" : "") + '" data-psub="chart">Live-Chart &amp; Kosten</button>' +
      '      <button type="button" class="seg-tab ' + (state.pipelineSubTab === "live" ? "active" : "") + '" data-psub="live">Live protocol &amp; steer</button>' +
      "    </div>" +
      sectionCtxActions(taskId, "Pipeline & Gantt") +
      "  </div>" +
      (state.pipelineSubTab === "pipeline" || state.pipelineSubTab === "timeline"
        ? '<div class="gantt-toolbar">' +
          '  <div style="display:flex;gap:6px;flex-wrap:wrap;">' +
          '    <button type="button" class="gantt-toggle-chip ' + (state.ganttExpandAll ? "active" : "") + '" id="ganttExpandAllBtn">' + (state.ganttExpandAll ? "▾ Subschritte einklappen" : "▸ Alle Subschritte aufklappen") + "</button>" +
          '    <button type="button" class="gantt-toggle-chip ' + (state.ganttShowCost ? "active" : "") + '" id="ganttToggleCostBtn">' + (state.ganttShowCost ? "✓ Tokens &amp; Kosten" : "+ Tokens &amp; Kosten") + "</button>" +
          (hasWaitPhase
            ? '<button type="button" class="gantt-toggle-chip ' + (state.ganttHideWait ? "active" : "") + '" id="ganttToggleWaitBtn">' + (state.ganttHideWait ? "✓ Wartezeit ausgeblendet" : "Wartezeit ausblenden") + "</button>"
            : "") +
          "  </div>" +
          '  <span class="subtle" style="font-size:11.5px;">Klick auf eine Phase für Subschritte · Korridor: ' + escapeHtml(est.tokensEst || "—") + "</span>" +
          "</div>" +
          '<div class="card gantt-card ' + (state.ganttShowCost ? "show-cost" : "") + '">' +
          '  <div class="gantt-row gantt-header-row">' +
          '    <span>Phase / Subschritte</span>' +
          '    <div class="gantt-ruler"><span style="left:0%">Start</span><span style="left:25%">25%</span><span style="left:50%">50%</span><span style="left:75%">75%</span><span style="left:100%">100%</span></div>' +
          '    <span class="gantt-dur-cell">Dauer</span>' +
          (state.ganttShowCost ? '<div class="gantt-cost-cell"><span>In</span><span>Out</span><span>Cache</span><span>Kosten</span></div>' : "") +
          "  </div>" +
          visiblePhases.map(function (p, idx) {
            var pKey = taskId + ":" + idx;
            var isOpen = state.ganttExpandAll ? !state.ganttCollapsedPhases[pKey] : !!state.ganttCollapsedPhases[pKey];
            var scaleLeft = (p.left / maxSpan) * 100;
            var scaleWidth = Math.max(4, (p.width / maxSpan) * 100);
            var subCount = p.substeps ? p.substeps.length : 0;
            var stepWord = subCount === 1 ? " Schritt" : " Schritte";
            var pTok = p.tok === "—" ? "·" : p.tok;
            var pSplit = formatPhaseTokSplit(p.tokNum, split.cachePct);
            var pCost = (p.cost === "$0.00" || p.cost === "—") ? "·" : p.cost;
            var barStateCls = p.isWait ? "st-wait" : (p.cls === "badge-danger" ? "st-blocked" : (p.cls === "badge-blue" ? "st-run" : "st-pass"));
            var phaseHtml =
              '<div class="gantt-row gantt-phase-row">' +
              '  <button type="button" class="gantt-phase-btn" data-gantt-toggle-phase="' + idx + '" aria-expanded="' + (isOpen ? "true" : "false") + '">' +
              '    <span style="width:12px;display:inline-block;color:var(--studio-fg-subtle);">' + (isOpen ? "▾" : "▸") + "</span>" +
              '    <div style="min-width:0;flex:1;">' +
              '      <div><strong>' + escapeHtml(p.name) + "</strong></div>" +
              '      <div style="display:flex;align-items:center;gap:5px;margin-top:3px;flex-wrap:wrap;"><span class="badge ' + p.cls + '">' + escapeHtml(p.status) + "</span>" + (p.ownerId ? renderTeamChip(p.ownerId, { gantt: true }) : "") + '<span class="subtle" style="font-size:11px;">' + subCount + stepWord + "</span></div>" +
              "    </div>" +
              "  </button>" +
              '  <div class="gantt-track" title="' + escapeHtml(p.name + " · " + p.dur + (pSplit ? " · " + pTok + " (" + pSplit.shortLine + ") · " + p.cost : "")) + '">' +
              '    <div class="gantt-gridlines"></div>' +
              '    <div class="gantt-bar ' + barStateCls + '" style="left:' + scaleLeft.toFixed(1) + "%;width:" + scaleWidth.toFixed(1) + '%;"></div>' +
              "  </div>" +
              '  <span class="gantt-dur-cell">' + escapeHtml(p.dur) + "</span>" +
              (state.ganttShowCost
                ? '<div class="gantt-cost-cell" title="' + (pSplit ? escapeHtml(pTok + " gesamt (" + pSplit.shortLine + ")") : "Keine Token-Kosten") + '">' +
                  (pSplit
                    ? '<span class="gantt-metric-muted">' + escapeHtml(pSplit.inStr) + '</span><span class="gantt-metric-muted">' + escapeHtml(pSplit.outStr) + '</span><span class="gantt-metric-muted">' + pSplit.cachePct + '%</span>'
                    : '<span class="gantt-dot-empty">·</span><span class="gantt-dot-empty">·</span><span class="gantt-dot-empty">·</span>') +
                  '<span class="' + (pCost === "·" ? "gantt-dot-empty" : "gantt-usd-val") + '">' + escapeHtml(pCost) + "</span></div>"
                : "") +
              "</div>";

            var subsHtml = isOpen && p.substeps
              ? p.substeps.map(function (s, sIdx) {
                  var sLeft = (s.left / maxSpan) * 100;
                  var sWidth = Math.max(2.5, (s.width / maxSpan) * 100);
                  var sTok = (!s.tok || s.tok === "—") ? "·" : s.tok;
                  var sCost = (!s.cost || s.cost === "$0.00" || s.cost === "—") ? "·" : s.cost;
                  var sNum = sTok.indexOf("M") !== -1 ? parseFloat(sTok) : (sTok.indexOf("k") !== -1 ? parseFloat(sTok) / 1000 : 0);
                  var sSplit = formatPhaseTokSplit(sNum, split.cachePct);
                  var subTip = s.tag + ": " + s.label + " (" + s.dur + (sSplit ? " · " + sTok + " [" + sSplit.shortLine + "] · " + sCost : "") + ")";
                  var isLastSub = sIdx === p.substeps.length - 1;
                  return (
                    '<div class="gantt-row gantt-sub-row ' + (isLastSub ? "last-sub" : "") + '">' +
                    '  <div class="gantt-sub-label"><span class="badge badge-neutral">' + escapeHtml(s.tag) + '</span><span title="' + escapeHtml(s.label) + '" style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap;">' + escapeHtml(s.label) + "</span></div>" +
                    '  <div class="gantt-track" title="' + escapeHtml(subTip) + '"><div class="gantt-gridlines"></div><div class="gantt-bar sub ' + barStateCls + '" style="left:' + sLeft.toFixed(1) + "%;width:" + sWidth.toFixed(1) + '%;"></div></div>' +
                    '  <span class="gantt-dur-cell">' + escapeHtml(s.dur) + "</span>" +
                    (state.ganttShowCost
                      ? '<div class="gantt-cost-cell" title="' + escapeHtml(subTip) + '">' +
                        (sSplit
                          ? '<span class="gantt-metric-muted">' + escapeHtml(sSplit.inStr) + '</span><span class="gantt-metric-muted">' + escapeHtml(sSplit.outStr) + '</span><span class="gantt-metric-muted">' + sSplit.cachePct + '%</span>'
                          : '<span class="gantt-dot-empty">·</span><span class="gantt-dot-empty">·</span><span class="gantt-dot-empty">·</span>') +
                        '<span class="' + (sCost === "·" ? "gantt-dot-empty" : "gantt-usd-val") + '">' + escapeHtml(sCost) + "</span></div>"
                      : "") +
                    "</div>"
                  );
                }).join("")
              : "";
            return phaseHtml + subsHtml;
          }).join("") +
          '  <div class="gantt-row gantt-summary-row">' +
          '    <span>Summe (' + visiblePhases.length + " Phasen)</span>" +
          '    <span class="muted" style="font-weight:500;">Aktive Zeit: ' + totalActiveMin.toFixed(1) + "m · Gesamt: " + totalTok.toFixed(2) + "M tok · Wartezeit: " + escapeHtml(waitSummary) + "</span>" +
          '    <span class="gantt-dur-cell">' + totalActiveMin.toFixed(1) + "m</span>" +
          (state.ganttShowCost
            ? '<div class="gantt-cost-cell"><span class="gantt-metric-muted" style="color:var(--studio-fg-strong);font-weight:700;">' + escapeHtml(split.inTok) + '</span><span class="gantt-metric-muted" style="color:var(--studio-fg-strong);font-weight:700;">' + escapeHtml(split.outTok) + '</span><span class="gantt-metric-muted" style="color:var(--studio-fg-strong);font-weight:700;">' + split.cachePct + '%</span><span class="gantt-usd-val">$' + totalCost.toFixed(2) + "</span></div>"
            : "") +
          "  </div>" +
          "</div>"
        : state.pipelineSubTab === "chart"
          ? '<div class="card panel" style="margin-bottom:14px;">' +
            '  <div class="panel-head"><h3 class="panel-title">Live-Chart: Kumulierte Tokens &amp; Kosten vs. P50–P80 Korridor</h3><span class="badge badge-info">Live-Verlauf</span></div>' +
            '  <svg viewBox="0 0 640 185" width="100%" role="img" aria-label="Live token and cost curve">' +
            '    <rect x="48" y="28" width="560" height="58" fill="#eef3fe" opacity="0.65"/>' +
            '    <line x1="48" y1="28" x2="608" y2="28" stroke="#3b82f6" stroke-dasharray="4 4"/>' +
            '    <line x1="48" y1="86" x2="608" y2="86" stroke="#3b82f6" stroke-dasharray="4 4"/>' +
            '    <text x="54" y="23" font-size="10.5" fill="#1d4ed8">P80 Oberkante (Korridor)</text>' +
            '    <text x="54" y="100" font-size="10.5" fill="#1d4ed8">P50 Unterkante</text>' +
            '    <line x1="48" y1="150" x2="608" y2="150" stroke="#94a3b8"/>' +
            '    <polyline fill="none" stroke="#b85c38" stroke-width="3" points="48,148 160,136 290,98 430,66 580,46"/>' +
            '    <circle cx="48" cy="148" r="4" fill="#b85c38"/><circle cx="160" cy="136" r="4" fill="#b85c38"/>' +
            '    <circle cx="290" cy="98" r="4" fill="#b85c38"/><circle cx="430" cy="66" r="4" fill="#b85c38"/><circle cx="580" cy="46" r="5" fill="#157347"/>' +
            '    <text x="48" y="168" font-size="10.5" fill="#64748b">Start</text><text x="155" y="168" font-size="10.5" fill="#64748b">Pre</text>' +
            '    <text x="275" y="168" font-size="10.5" fill="#64748b">Core 50%</text><text x="415" y="168" font-size="10.5" fill="#64748b">Core Done</text><text x="558" y="168" font-size="10.5" fill="#64748b">Review</text>' +
            "  </svg>" +
            '  <p class="muted" style="margin:6px 0 0;font-size:12px;">Gestrichelter Bereich = vorab kalibrierter P50–P80 Token-Korridor; Kurve = tatsächlicher Live-Verbrauch je Pipeline-Phase.</p>' +
            "</div>" +
            '<div class="card panel" style="margin-bottom:14px;">' +
            '  <div class="panel-head"><h3 class="panel-title">Token-Aufschlüsselung · In / Out / Cache Ratio</h3><span class="badge badge-success">Cache Ratio: ' + split.cachePct + "%</span></div>" +
            '  <div class="tok-split-bar"><div class="tok-seg-cache" style="width:' + split.cachePct + '%;" title="Cache Read ' + split.cachePct + '%"></div><div class="tok-seg-in" style="width:' + split.inPct + '%;" title="Fresh Input ' + split.inPct + '%"></div><div class="tok-seg-out" style="width:' + split.outPct + '%;" title="Output ' + split.outPct + '%"></div></div>' +
            '  <div class="tok-split-legend">' +
            '    <span><strong class="mono">' + escapeHtml(split.inTok) + "</strong> Input (" + split.inPct + "%)</span>" +
            '    <span><strong class="mono">' + escapeHtml(split.outTok) + "</strong> Output (" + split.outPct + "%)</span>" +
            '    <span><strong class="mono">' + escapeHtml(split.cacheTok) + "</strong> Cache Read (<strong>" + split.cachePct + "% Ratio</strong>)</span>" +
            "  </div>" +
            "</div>" +
            '<div class="kpi-4">' +
            '  <div class="card kpi-card"><div class="kpi-label">Komplexität</div><div class="kpi-value">' + escapeHtml(est.complexity || "M") + '</div><div class="kpi-sub">Datenbasierte Klasse</div></div>' +
            '  <div class="card kpi-card"><div class="kpi-label">Vorab-Korridor (P50–P80)</div><div class="kpi-value" style="font-size:14.5px;">' + escapeHtml(est.tokensEst || "—") + '</div><div class="kpi-sub">' + escapeHtml(est.costEst || "") + "</div></div>" +
            '  <div class="card kpi-card"><div class="kpi-label">Gemessener Ist-Verbrauch</div><div class="kpi-value" style="font-size:14.5px;">' + escapeHtml(est.actual || "—") + '</div><div class="kpi-sub"><span class="badge ' + (est.calibClass || "badge-neutral") + '">' + escapeHtml(est.calibLabel || "") + "</span></div></div>" +
            '  <div class="card kpi-card"><div class="kpi-label">Empfohlenes Modell</div><div class="kpi-value" style="font-size:14px;">' + escapeHtml(est.model || "—") + '</div><div class="kpi-sub">1st-Pass-optimiert</div></div>' +
            "</div>" +
            '<div class="card panel">' +
            '  <div class="section-ctx-head"><h3 class="panel-title">Vollständiger Modell-Entscheidungsweg (5 Schritte)</h3>' + sectionCtxActions(taskId, "Kosten & Modellwahl") + "</div>" +
            renderTraceStepsBox(est.trace || [], "Warum " + (est.model || "") + " für " + taskId + " gewählt wurde") +
            "</div>"
          : '<div class="card panel">' +
            '  <div class="panel-head"><h3 class="panel-title">Live protocol &amp; steer</h3><span class="badge badge-info">' + escapeHtml(rt.runner) + "</span></div>" +
            '  <div style="display:flex;flex-direction:column;gap:8px;font-size:12.5px;">' +
            rt.logs.map(function (l) {
              return '<div style="padding:8px 10px;border-radius:6px;background:var(--studio-bg-elevated);"><strong>' + escapeHtml(l[0]) + "</strong> — " + escapeHtml(l[1]) + "</div>";
            }).join("") +
            steerMsgs.map(function (m) {
              return '<div style="padding:8px 10px;border-radius:6px;background:var(--studio-accent-soft);border:1px solid var(--studio-accent-border);"><strong>' + escapeHtml(m.who) + "</strong> — " + escapeHtml(m.text) + "</div>";
            }).join("") +
            "  </div>" +
            '  <div class="steer-box">' +
            '    <div class="steer-chips">' +
            '      <span class="subtle" style="font-size:11px;">Suggested next actions:</span>' +
            '      <button type="button" class="loop-chip" data-quick-steer="Looks good — proceed to next gate.">Looks good</button>' +
            '      <button type="button" class="loop-chip" data-quick-steer="Ask for changes: tighten edge-case checks.">Ask for changes</button>' +
            '      <button type="button" class="loop-chip" data-quick-steer="Run the tests and report coverage.">Run the tests</button>' +
            "    </div>" +
            '    <div style="display:flex;gap:8px;">' +
            '      <input type="text" id="liveSteerInput" class="context-select" style="flex:1;padding:7px 10px;" placeholder="Message this task (Steer senden)…">' +
            '      <button type="button" class="btn btn-sm btn-primary" id="sendLiveSteerBtn">Send Steer</button>' +
            "    </div>" +
            "  </div>" +
            "</div>") +
      "</div>"
    );
  }

  function renderReviewEvidenceTab(taskId) {
    var ev = TASK_EVIDENCE_DATA[taskId] || { codeReview: { required: false, reason: "Keine Code-Prüfung." }, aspects: [], disagreements: "", captures: [] };
    var cr = ev.codeReview;

    return (
      '<div class="task-scroll-body">' +
      bpNote("Adaptives Review & Evidence (Code vs. Nicht-Code): Code-/Hybrid-Tasks zeigen echtes Code-Review mit Findings & Build-Gate; Concept-/Research-Tasks zeigen stattdessen Concept-Fit & Visual Captures — nie mehr „Repository not registered“.") +
      '  <div class="two-col-grid" style="margin-bottom:14px;">' +
      '    <div class="card panel">' +
      '      <div class="section-ctx-head"><h3 class="panel-title">Code-Review &amp; Quality Gate</h3>' + sectionCtxActions(taskId, "Code-Review & Gate") + "</div>" +
      (!cr.required
        ? '<div class="badge badge-neutral" style="margin-bottom:8px;">Nicht-Code-Task · kein Code-Review erforderlich</div><p class="muted" style="margin:0;">' + escapeHtml(cr.reason) + "</p>"
        : '<div style="display:flex;gap:6px;flex-wrap:wrap;margin-bottom:10px;"><span class="badge badge-info">' + escapeHtml(cr.verdict) + '</span><span class="badge badge-success">' + escapeHtml(cr.gate) + "</span></div>" +
          '<p class="muted" style="font-size:12px;margin:0 0 10px;">' + escapeHtml(cr.coverage) + "</p>" +
          (cr.findings && cr.findings.length
            ? '<div style="display:flex;flex-direction:column;gap:8px;">' +
              cr.findings.map(function (f) {
                var res = !!state.resolvedFindings[f.id];
                return (
                  '<div class="review-finding ' + (res ? "resolved" : "") + '">' +
                  '  <div><span class="badge ' + (f.severity === "Minor" ? "badge-warning" : "badge-neutral") + '">' + escapeHtml(f.severity) + '</span> <code style="margin-left:4px;">' + escapeHtml(f.file) + '</code><div style="margin-top:4px;font-size:12.5px;">' + escapeHtml(f.text) + "</div></div>" +
                  '  <button type="button" class="btn btn-sm" data-resolve-finding="' + f.id + '">' + (res ? "✓ Behoben" : "Abhaken") + "</button>" +
                  "</div>"
                );
              }).join("") +
              "</div>"
            : '<div class="badge badge-success">0 offene Code-Review-Findings</div>')) +
      "    </div>" +
      '    <div class="card panel">' +
      '      <div class="section-ctx-head"><h3 class="panel-title">Aspect Reviews &amp; Signal-Check</h3>' + sectionCtxActions(taskId, "Aspect Reviews") + "</div>" +
      '      <div style="display:flex;flex-direction:column;gap:8px;">' +
      ev.aspects.map(function (a) {
        return '<div style="padding:8px 10px;border-radius:6px;background:var(--studio-bg-elevated);"><div style="display:flex;justify-content:space-between;margin-bottom:3px;"><strong>' + escapeHtml(a[0]) + '</strong><span class="badge ' + a[2] + '">' + escapeHtml(a[1]) + '</span></div><div class="muted" style="font-size:12px;">' + escapeHtml(a[3]) + "</div></div>";
      }).join("") +
      '      <div class="muted" style="font-size:12px;margin-top:4px;"><strong>Signal-Check:</strong> ' + escapeHtml(ev.disagreements) + "</div>" +
      "      </div>" +
      "    </div>" +
      "  </div>" +
      (ev.captures && ev.captures.length
        ? '<div class="card panel">' +
          '  <div class="section-ctx-head"><h3 class="panel-title">Visual Evidence Gallery (' + ev.captures.length + ' Captures)</h3>' + sectionCtxActions(taskId, "Visual Evidence") + "</div>" +
          '  <div class="evidence-grid">' +
          ev.captures.map(function (cap) {
            return (
              '<button type="button" class="capture-card" data-zoom-cap="' + cap.id + '">' +
              '  <div class="capture-thumb ' + cap.mode + '">' +
              '    <span class="mono" style="font-weight:700;">' + escapeHtml(cap.file) + "</span>" +
              '    <span style="opacity:0.8;">' + escapeHtml(cap.note) + "</span>" +
              "  </div>" +
              '  <div class="capture-meta"><strong>' + escapeHtml(cap.label) + "</strong></div>" +
              "</button>"
            );
          }).join("") +
          "  </div>" +
          (state.zoomCapture
            ? '<div style="margin-top:12px;padding:12px;border-radius:8px;border:1px solid var(--studio-accent);background:var(--studio-bg-elevated);display:flex;justify-content:space-between;align-items:center;gap:10px;"><div><strong>Vorschau: ' + escapeHtml(state.zoomCapture.file) + '</strong> — ' + escapeHtml(state.zoomCapture.label) + " (" + escapeHtml(state.zoomCapture.note) + ')</div><button type="button" class="btn btn-sm" id="closeZoomCapBtn">Schließen</button></div>'
            : "") +
          "</div>"
        : "") +
      "</div>"
    );
  }

  function renderBriefPromptsTab(taskId) {
    var br = TASK_BRIEF_DATA[taskId] || { goal: "", why: "", overviewText: "", promptMd: "", criteria: [], lineage: [] };
    var promptText = state.customPrompts[taskId] || br.promptMd || ("# Prompt for " + taskId + "\n" + br.goal);

    return (
      '<div class="task-scroll-body">' +
      '  <div class="board-toolbar" style="margin-bottom:10px;">' +
      '    <div class="seg-tabs">' +
      '      <button type="button" class="seg-tab ' + (state.briefSubTab === "docs" ? "active" : "") + '" data-bsub="docs">Docs / Goal</button>' +
      '      <button type="button" class="seg-tab ' + (state.briefSubTab === "overview" ? "active" : "") + '" data-bsub="overview">Overview</button>' +
      '      <button type="button" class="seg-tab ' + (state.briefSubTab === "prompt" ? "active" : "") + '" data-bsub="prompt">Prompt (prompt.md)</button>' +
      "    </div>" +
      sectionCtxActions(taskId, "Brief & Prompts") +
      "  </div>" +
      (state.briefSubTab === "prompt"
        ? '<div class="card panel">' +
          '  <div class="panel-head"><h3 class="panel-title">Task Prompt &amp; System Instructions (<code>prompt.md</code>)</h3>' +
          '    <div style="display:flex;gap:6px;">' +
          (state.editingPrompt
            ? '<button type="button" class="btn btn-sm" id="cancelPromptBtn">Abbrechen</button><button type="button" class="btn btn-sm btn-primary" id="savePromptBtn">Prompt speichern</button>'
            : '<button type="button" class="btn btn-sm" id="editPromptBtn">Edit prompt.md</button>') +
          "    </div>" +
          "  </div>" +
          (state.editingPrompt
            ? '<textarea id="promptEditorArea" class="prompt-editor-box">' + escapeHtml(promptText) + "</textarea>"
            : '<pre style="margin:0;padding:12px;border-radius:6px;background:var(--studio-bg-elevated);font-size:12px;line-height:1.5;overflow-x:auto;">' + escapeHtml(promptText) + "</pre>") +
          "</div>"
        : state.briefSubTab === "overview"
          ? '<div class="card panel"><h3 class="panel-title">Overview &amp; Lineage</h3><p>' + escapeHtml(br.overviewText || br.goal) + '</p><div style="display:flex;gap:6px;flex-wrap:wrap;">' + br.lineage.map(function (ln) { return '<span class="badge badge-neutral">' + escapeHtml(ln) + "</span>"; }).join("") + "</div></div>"
          : '<div class="two-col-grid">' +
            '  <div class="card panel">' +
            '    <div class="panel-head"><h3 class="panel-title">Goal &amp; Why</h3></div>' +
            "    <p><strong>Goal:</strong> " + escapeHtml(br.goal) + "</p>" +
            "    <p class='muted'><strong>Why:</strong> " + escapeHtml(br.why) + "</p>" +
            "    <h4 style='margin:12px 0 6px;'>Acceptance Criteria</h4>" +
            "    <ul style='margin:0;padding-left:18px;'>" + br.criteria.map(function (c) { return "<li>" + escapeHtml(c) + "</li>"; }).join("") + "</ul>" +
            "  </div>" +
            '  <div class="card panel">' +
            '    <div class="panel-head"><h3 class="panel-title">Lineage &amp; verknüpfte Entscheidungen</h3></div>' +
            '    <div style="display:flex;flex-direction:column;gap:6px;">' +
            br.lineage.map(function (ln) { return '<div class="badge badge-neutral" style="justify-content:flex-start;padding:6px 10px;">' + escapeHtml(ln) + "</div>"; }).join("") +
            "    </div>" +
            "  </div>" +
            "</div>") +
      "</div>"
    );
  }

  function bindSharedTaskTabHandlers(main, taskId) {
    main.querySelectorAll("[data-task-tab]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        state.taskViewTab = btn.getAttribute("data-task-tab");
        render();
      });
    });

    main.querySelectorAll("[data-bsub]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        state.briefSubTab = btn.getAttribute("data-bsub");
        state.editingPrompt = false;
        render();
      });
    });

    main.querySelectorAll("[data-psub]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        state.pipelineSubTab = btn.getAttribute("data-psub");
        render();
      });
    });

    var editP = main.querySelector("#editPromptBtn");
    if (editP) editP.addEventListener("click", function () { state.editingPrompt = true; render(); });
    var cancelP = main.querySelector("#cancelPromptBtn");
    if (cancelP) cancelP.addEventListener("click", function () { state.editingPrompt = false; render(); });
    var saveP = main.querySelector("#savePromptBtn");
    if (saveP) {
      saveP.addEventListener("click", function () {
        var ta = main.querySelector("#promptEditorArea");
        if (ta) state.customPrompts[taskId] = ta.value;
        state.editingPrompt = false;
        render();
        showToast("prompt.md für " + taskId + " gespeichert");
      });
    }

    main.querySelectorAll("[data-resolve-finding]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var fid = btn.getAttribute("data-resolve-finding");
        state.resolvedFindings[fid] = !state.resolvedFindings[fid];
        render();
      });
    });

    main.querySelectorAll("[data-zoom-cap]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var cid = btn.getAttribute("data-zoom-cap");
        var ev = TASK_EVIDENCE_DATA[taskId];
        if (ev && ev.captures) {
          state.zoomCapture = ev.captures.filter(function (c) { return c.id === cid; })[0] || null;
          render();
        }
      });
    });

    var closeCap = main.querySelector("#closeZoomCapBtn");
    if (closeCap) closeCap.addEventListener("click", function () { state.zoomCapture = null; render(); });

    function pushSteer(txt) {
      if (!txt) return;
      if (!state.steerMessagesByTask[taskId]) state.steerMessagesByTask[taskId] = [];
      state.steerMessagesByTask[taskId].push({ who: "Robert (Steer)", text: txt });
      state.steerMessagesByTask[taskId].push({ who: "Runner", text: "Steer empfangen für " + taskId + " — wird im laufenden Protokoll berücksichtigt." });
      render();
      showToast("Steer gesendet");
    }
    main.querySelectorAll("[data-quick-steer]").forEach(function (btn) {
      btn.addEventListener("click", function () { pushSteer(btn.getAttribute("data-quick-steer")); });
    });
    var sendSteer = main.querySelector("#sendLiveSteerBtn");
    var steerInp = main.querySelector("#liveSteerInput");
    if (sendSteer && steerInp) {
      sendSteer.addEventListener("click", function () { pushSteer(steerInp.value.trim()); });
      steerInp.addEventListener("keydown", function (e) {
        if (e.key === "Enter") { e.preventDefault(); pushSteer(steerInp.value.trim()); }
      });
    }

    var compToggle = main.querySelector("[data-toggle-companion-btn]");
    if (compToggle) {
      compToggle.addEventListener("click", function () {
        state.companionOpen = !state.companionOpen;
        if (state.companionOpen) state.readingFull = false;
        render();
      });
    }

    main.querySelectorAll("[data-csub]").forEach(function (btn) {
      btn.addEventListener("click", function () { state.codeSubView = btn.getAttribute("data-csub"); render(); });
    });

    main.querySelectorAll("[data-cdiff]").forEach(function (btn) {
      btn.addEventListener("click", function () { state.codeDiffMode = btn.getAttribute("data-cdiff"); render(); });
    });

      main.querySelectorAll("[data-pick-file]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        state.selectedFileByTask[taskId] = btn.getAttribute("data-pick-file");
        render();
      });
    });

    var gExp = main.querySelector("#ganttExpandAllBtn");
    if (gExp) {
      gExp.addEventListener("click", function () {
        state.ganttExpandAll = !state.ganttExpandAll;
        state.ganttCollapsedPhases = {};
        render();
      });
    }
    var gCost = main.querySelector("#ganttToggleCostBtn");
    if (gCost) {
      gCost.addEventListener("click", function () {
        state.ganttShowCost = !state.ganttShowCost;
        render();
      });
    }
    var gWait = main.querySelector("#ganttToggleWaitBtn");
    if (gWait) {
      gWait.addEventListener("click", function () {
        state.ganttHideWait = !state.ganttHideWait;
        render();
      });
    }
    main.querySelectorAll("[data-gantt-toggle-phase]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var idx = btn.getAttribute("data-gantt-toggle-phase");
        var key = taskId + ":" + idx;
        state.ganttCollapsedPhases[key] = !state.ganttCollapsedPhases[key];
        render();
      });
    });
  }

  function sectionCtxActions(scope, sectionLabel) {
    return (
      '<span class="section-ctx-actions">' +
      '  <button type="button" class="ctx-micro-btn" data-ctx-action="explain" data-ctx-scope="' + escapeHtml(scope) + '" data-ctx-label="' + escapeHtml(sectionLabel) + '" title="Parallele Erklär-Session zu diesem Bereich starten">? Erklären</button>' +
      '  <button type="button" class="ctx-micro-btn" data-ctx-action="add" data-ctx-scope="' + escapeHtml(scope) + '" data-ctx-label="' + escapeHtml(sectionLabel) + '" title="Ergänzung an diesen Abschnitt anheften">+ Ergänzen</button>' +
      '  <button type="button" class="ctx-micro-btn" data-ctx-action="improve" data-ctx-scope="' + escapeHtml(scope) + '" data-ctx-label="' + escapeHtml(sectionLabel) + '" title="Feedback-Schleife für diesen Abschnitt anstoßen">↻ Besser machen</button>' +
      "</span>"
    );
  }

  function renderTraceStepsBox(trace, title) {
    return (
      '<div class="model-trace-box">' +
      '  <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;">' +
      '    <strong>' + escapeHtml(title) + "</strong>" +
      '    <span class="badge badge-accent">Nachvollziehbarer Entscheidungsweg</span>' +
      "  </div>" +
      '  <div class="model-trace-steps">' +
      trace.map(function (step) {
        return '<div class="trace-step"><div class="trace-step-label">' + escapeHtml(step[0]) + '</div><div class="trace-step-val">' + escapeHtml(step[1]) + "</div></div>";
      }).join("") +
      "  </div>" +
      "</div>"
    );
  }

  function renderTaskEstimateTile(taskId) {
    var est = TASK_ESTIMATES[taskId];
    if (!est) return "";
    var s = est.tokSplit || { inTok: "—", outTok: "—", cachePct: 90 };
    return (
      '<div class="card kpi-card">' +
      '  <div class="kpi-label">4 · ESTIMATE &amp; VERIFICATION</div>' +
      '  <div class="kpi-value">' + escapeHtml(est.actual) + "</div>" +
      '  <div class="kpi-sub">Komplexität <strong>' + est.complexity + "</strong> · Korridor " + escapeHtml(est.tokensEst) + " (" + escapeHtml(est.costEst) + ")</div>" +
      '  <div class="subtle mono" style="font-size:11px;margin-top:3px;">In ' + escapeHtml(s.inTok) + " · Out " + escapeHtml(s.outTok) + " · Cache " + s.cachePct + "%</div>" +
      '  <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;margin-top:6px;">' +
      '    <span class="badge ' + est.calibClass + '">' + escapeHtml(est.calibLabel) + "</span>" +
      '    <button type="button" class="model-trace-toggle" data-toggle-task-trace="1" aria-expanded="' + (state.taskTraceOpen ? "true" : "false") + '">' +
      escapeHtml(est.model) + " · Warum? ▾</button>" +
      "  </div>" +
      "</div>"
    );
  }

  function generateAssistantReply(scope, session, promptText) {
    var ctx = getPinnedContext(scope);
    var addenda = getScopeAddenda(scope).filter(function (a) { return a.includeInNextRound; });
    var round = getScopeRound(scope);

    if (session.kind === "explain") {
      if (ctx.indexOf("F2") !== -1) {
        return "Zur **F2 Decision Loop** (" + escapeHtml(ctx) + "): Graue Knoten sind Bestand, mintgrüne Knoten neu. Wichtig: *Distribution rules* berechnet die harten Grenzen; der *Quota steward* darf nur innerhalb dieser Bounds auswählen. Fehlende Details kannst du direkt per **„+ Als Ergänzung übernehmen“** für die nächste Runde festhalten.";
      }
      if (ctx.indexOf("Implementation") !== -1 || ctx.indexOf("Slice") !== -1) {
        return "Zu **Implementation & Modellwahl** (" + escapeHtml(ctx) + "): Statt willkürlicher Stunden-Schätzungen nutzt jeder Slice einen P50–P80 Token-Korridor (z. B. `S`: 0.7–1.5M tok, `L`: 2.4–4.1M tok) auf Basis historischer AGT-Karten. Klicke in der Tabelle auf **„Warum? ▾“**, um den 5-Schritte-Entscheidungsweg je Modell zu prüfen.";
      }
      return "Zu **" + escapeHtml(ctx) + "** (" + scope + "): Diese parallele Erklär-Session liest exakt den aktuell sichtbaren Ausschnitt. Wenn sich aus unserer Klärung eine Änderung für den Task ergibt, übernimm diese Antwort mit einem Klick als **Ergänzung** in die nächste Runde.";
    }

    if (promptText.indexOf("Ergänzungen einarbeiten") !== -1 || promptText.indexOf("Neue Runde") !== -1) {
      if (!addenda.length) {
        return "**Feedback-Runde " + round + "** für **" + scope + "** aktualisiert. Aktuell liegen noch keine offenen Ergänzungen vor — du kannst im Tab **Ergänzungen** oder direkt hier über die Antwort-Buttons neue Punkte anheften.";
      }
      var listStr = addenda.map(function (a) { return "• [" + a.category + " @ " + a.context + "] " + a.text; }).join("<br>");
      return "**Runde " + round + " (" + scope + ")** hat **" + addenda.length + " aktive Ergänzung(en)** eingearbeitet:<br>" + listStr + "<br><br>Token-Schätzkorridor wurde auf den verfeinerten Scope abgeglichen.";
    }

    return "**Überarbeitungsvorschlag (Runde " + round + " · Fokus: " + escapeHtml(ctx) + ")**: Ich habe deinen Hinweis aufgenommen (" + escapeHtml(promptText.slice(0, 72)) + (promptText.length > 72 ? "…" : "") + "). Soll ich diese Anpassung als verbindliche **Ergänzung** am Task speichern?";
  }

  function renderCompanionRailInner(scope, isTask) {
    var pinned = getPinnedContext(scope);
    var addenda = getScopeAddenda(scope);
    var activeAddendaCount = addenda.filter(function (a) { return a.includeInNextRound; }).length;
    var sessions = ensureScopeSessions(scope);
    var activeSessId = state.companion.activeSession[scope];
    var activeSess = sessions.filter(function (s) { return s.id === activeSessId; })[0] || sessions[0];
    var round = getScopeRound(scope);

    var openQuestionsCount = 0;
    if (scope === "AGT-5114") {
      openQuestionsCount = CONCEPT_QUESTIONS.length - confirmedCount();
    } else if (isTask) {
      openQuestionsCount = getScopeQuestions(scope).filter(function (q) { return !q.answered; }).length;
    }

    var activeTab = (!isTask && state.companionTab === "questions") ? "sessions" : state.companionTab;

    var headHtml =
      '<div class="companion-head">' +
      '  <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;">' +
      '    <strong style="font-size:13px;color:var(--studio-fg-strong);">Task Companion · ' + escapeHtml(scope) + "</strong>" +
      '    <div style="display:flex;align-items:center;gap:6px;">' +
      '      <span class="badge badge-neutral">Runde ' + round + "</span>" +
      '      <button type="button" class="btn btn-sm btn-ghost" data-close-companion="1" title="Rail schließen">✕</button>' +
      "    </div>" +
      "  </div>" +
      '  <div class="companion-tabs" role="tablist">' +
      (isTask
        ? '<button type="button" class="companion-tab ' + (activeTab === "questions" ? "active" : "") + '" data-ctab="questions">Fragen <span class="tab-count">' + openQuestionsCount + "</span></button>"
        : '<button type="button" class="companion-tab ' + (activeTab === "questions" ? "active" : "") + '" data-ctab="questions">Fokus <span class="tab-count">1</span></button>') +
      '    <button type="button" class="companion-tab ' + (activeTab === "addenda" ? "active" : "") + '" data-ctab="addenda">Ergänzungen <span class="tab-count">' + activeAddendaCount + "</span></button>" +
      '    <button type="button" class="companion-tab ' + (activeTab === "sessions" ? "active" : "") + '" data-ctab="sessions">Sessions <span class="tab-count">' + sessions.length + "</span></button>" +
      "  </div>" +
      '  <div class="context-anchor">' +
      '    <span class="context-anchor-label" title="' + escapeHtml(pinned) + '"><span>◎</span><strong>Fokus:</strong> ' + escapeHtml(pinned) + "</span>" +
      '    <button type="button" class="btn btn-sm btn-ghost" style="padding:2px 6px;font-size:11px;" data-reset-ctx="1">Reset</button>' +
      "  </div>" +
      "</div>";

    var bodyHtml = "";

    if (activeTab === "questions") {
      if (scope === "AGT-5114") {
        var conf = confirmedCount();
        var allConfirmed = conf === CONCEPT_QUESTIONS.length;
        bodyHtml =
          '<div class="rail-top" style="border-bottom:1px solid var(--studio-border);">' +
          '  <div class="rail-title-row">' +
          '    <span style="font-weight:700;font-size:12.5px;">Decision Rail (1 Quelle)</span>' +
          '    <span class="badge ' + (allConfirmed ? "badge-success" : "badge-warning") + '">' + conf + " / 8 bestätigt</span>" +
          "  </div>" +
          '  <div class="progress-track"><div class="progress-fill" style="width:' + Math.round((conf / 8) * 100) + '%"></div></div>' +
          '  <div class="rail-legend">' +
          "    <span>Klick scrollt zum Abschnitt</span>" +
          '    <button type="button" class="btn btn-sm" id="confirmAllRecsBtn">Alle Empfehlungen bestätigen</button>' +
          "  </div>" +
          "</div>" +
          '<div class="rail-list">' +
          CONCEPT_QUESTIONS.map(function (q) {
            var st = state.conceptDecisions[q.id];
            var activeOpt = q.options.filter(function (o) { return o.key === st.choice; })[0];
            return (
              '<div class="rail-item ' + (st.confirmed ? "confirmed" : "") + '">' +
              '  <div class="rail-item-top">' +
              '    <button type="button" class="rail-q-btn" data-jump-q="' + q.id + '">' + q.id + " · " + escapeHtml(q.title) + "</button>" +
              '    <span class="badge ' + (st.confirmed ? "badge-success" : "badge-warning") + '">' + (st.confirmed ? "✓ " + st.choice : "Offen · " + st.choice) + "</span>" +
              "  </div>" +
              '  <div class="rail-choice-text">' + escapeHtml(activeOpt ? activeOpt.label : "") + "</div>" +
              '  <div class="rail-item-actions">' +
              '    <span class="subtle" style="font-size:11px;">' + (st.choice === q.recommended ? "Empfehlung" : "Eigene Wahl") + "</span>" +
              '    <button type="button" class="btn btn-sm ' + (st.confirmed ? "" : "btn-primary") + '" data-toggle-confirm="' + q.id + '">' +
              (st.confirmed ? "Öffnen" : "Bestätigen") +
              "    </button>" +
              "  </div>" +
              "</div>"
            );
          }).join("") +
          "</div>" +
          '<div class="rail-bottom">' +
          '  <button type="button" class="btn btn-sm" id="requestReworkBtn">Request rework</button>' +
          '  <button type="button" class="btn btn-sm btn-primary" id="approveCardsBtn" ' + (allConfirmed ? "" : "disabled") + '>Approve &amp; create 10 cards</button>' +
          "</div>";
      } else if (isTask) {
        var qs = getScopeQuestions(scope);
        bodyHtml =
          '<div class="rail-list">' +
          '<p class="muted" style="margin:0 0 4px;font-size:12px;">Offene Klärungsfragen zum aktuell sichtbaren Task (<code>' + escapeHtml(scope) + "</code>):</p>" +
          qs.map(function (q) {
            return (
              '<div class="ctx-q-card ' + (q.answered ? "answered" : "") + '">' +
              '  <div style="display:flex;justify-content:space-between;gap:6px;align-items:flex-start;">' +
              '    <strong style="font-size:12.5px;">' + q.id + " · " + escapeHtml(q.prompt) + "</strong>" +
              '    <span class="badge ' + (q.answered ? "badge-success" : "badge-warning") + '">' + (q.answered ? "✓ Beantwortet" : "Offen") + "</span>" +
              "  </div>" +
              '  <textarea class="studio-textarea" style="min-height:48px;" data-taskq-input="' + q.id + '" placeholder="' + escapeHtml(q.placeholder) + '">' + escapeHtml(q.answer) + "</textarea>" +
              '  <div style="display:flex;justify-content:space-between;align-items:center;gap:6px;">' +
              '    <button type="button" class="btn btn-sm btn-ghost" data-ask-q-session="' + q.id + '">? Im Chat klären</button>' +
              '    <button type="button" class="btn btn-sm btn-primary" data-save-taskq="' + q.id + '">' + (q.answered ? "Aktualisieren" : "Antwort speichern") + "</button>" +
              "  </div>" +
              "</div>"
            );
          }).join("") +
          "</div>";
      } else {
        bodyHtml =
          '<div class="rail-list">' +
          '  <div class="ctx-q-card"><strong style="font-size:12.5px;">Kontext-Anker: ' + escapeHtml(pinned) + '</strong><p class="muted" style="margin:0;font-size:12px;">Wechsle auf <strong>Sessions</strong>, um parallele Rückfragen zu dieser Ansicht zu stellen, oder auf <strong>Ergänzungen</strong> für Hinweise.</p></div>' +
          "</div>";
      }
    } else if (activeTab === "addenda") {
      bodyHtml =
        '<div class="companion-body">' +
        '  <div class="addendum-list">' +
        (addenda.length === 0
          ? '<div class="muted" style="font-size:12.5px;">Noch keine Ergänzungen für <strong>' + escapeHtml(scope) + "</strong>. Unten kannst du jederzeit Hinweise oder Scope-Präzisierungen anheften.</div>"
          : addenda.map(function (a) {
              return (
                '<div class="addendum-item ' + (a.includeInNextRound ? "" : "inactive") + '">' +
                '  <div class="addendum-meta">' +
                '    <div style="display:flex;align-items:center;gap:5px;flex-wrap:wrap;">' +
                '      <span class="badge badge-accent">' + escapeHtml(a.category) + "</span>" +
                '      <span class="badge badge-blue">@' + escapeHtml(a.context) + "</span>" +
                "    </div>" +
                '    <span class="subtle" style="font-size:11px;">' + escapeHtml(a.createdAt) + "</span>" +
                "  </div>" +
                '  <div style="font-size:12.5px;line-height:1.45;">' + escapeHtml(a.text) + "</div>" +
                '  <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;">' +
                '    <label style="display:inline-flex;align-items:center;gap:5px;font-size:11.5px;cursor:pointer;">' +
                '      <input type="checkbox" data-toggle-add="' + a.id + '" ' + (a.includeInNextRound ? "checked" : "") + "> In nächste Runde übernehmen" +
                "    </label>" +
                '    <button type="button" class="btn btn-sm btn-ghost" style="padding:2px 6px;" data-del-add="' + a.id + '">Entfernen</button>' +
                "  </div>" +
                "</div>"
              );
            }).join("")) +
        "  </div>" +
        '  <div class="addendum-composer">' +
        '    <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;">' +
        '      <select id="addendumCategory" class="context-select" style="font-size:11.5px;padding:3px 6px;">' +
        '        <option value="Hinweis">Hinweis</option>' +
        '        <option value="Anforderung">Anforderung</option>' +
        '        <option value="Scope">Scope</option>' +
        '        <option value="Nächste Runde">Nächste Runde</option>' +
        "      </select>" +
        '      <span class="badge badge-blue" style="max-width:190px;overflow:hidden;text-overflow:ellipsis;">@' + escapeHtml(pinned) + "</span>" +
        "    </div>" +
        '    <textarea id="addendumTextInput" class="studio-textarea" style="min-height:54px;" placeholder="Ergänzung zu „' + escapeHtml(pinned) + '“ eingeben…"></textarea>' +
        '    <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;">' +
        '      <button type="button" class="btn btn-sm" id="addAndRunLoopBtn">Speichern &amp; in Chat-Loop ↗</button>' +
        '      <button type="button" class="btn btn-sm btn-primary" id="saveAddendumBtn">Ergänzung speichern</button>' +
        "    </div>" +
        "  </div>" +
        "</div>";
    } else {
      // Sessions (Parallel Sessions + Feedback Loop)
      var kindClass = activeSess.kind === "feedback" ? "kind-feedback" : (activeSess.kind === "explain" ? "kind-explain" : "kind-analysis");
      bodyHtml =
        '<div class="sessions-bar">' +
        '  <div class="session-tabs">' +
        sessions.map(function (s) {
          var kCls = s.kind === "feedback" ? "kind-feedback" : (s.kind === "explain" ? "kind-explain" : "kind-analysis");
          return (
            '<div class="session-tab ' + (s.id === activeSess.id ? "active" : "") + '" data-select-sess="' + s.id + '">' +
            '  <span class="session-kind-dot ' + kCls + '"></span>' +
            '  <span class="session-tab-label">' + escapeHtml(s.title) + "</span>" +
            (sessions.length > 1
              ? '<button type="button" class="session-tab-close" data-close-sess="' + s.id + '" title="Session schließen">×</button>'
              : "") +
            "</div>"
          );
        }).join("") +
        "  </div>" +
        '  <div class="session-meta-strip">' +
        '    <span><span class="session-kind-dot ' + kindClass + '" style="display:inline-block;margin-right:4px;"></span><strong>' + escapeHtml(activeSess.model) + "</strong> · Fokus: " + escapeHtml(activeSess.context) + "</span>" +
        "  </div>" +
        '  <div class="session-new-row">' +
        '    <span class="subtle" style="font-size:11px;">+ Parallel:</span>' +
        '    <button type="button" class="loop-chip" data-new-sess="explain">+ Erkläre mir</button>' +
        '    <button type="button" class="loop-chip" data-new-sess="feedback">+ Feedback-Schleife</button>' +
        '    <button type="button" class="loop-chip" data-new-sess="analysis">+ Analyse</button>' +
        "  </div>" +
        "</div>" +
        '<div class="chat-feed" id="companionChatFeed">' +
        activeSess.messages.map(function (m) {
          return (
            '<div class="chat-msg ' + m.role + '">' +
            '  <div class="chat-msg-head"><strong>' + escapeHtml(m.author) + "</strong><span>" + escapeHtml(m.time) + "</span></div>" +
            "  <div>" + (m.role === "agent" ? m.text.replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>").replace(/`([^`]+)`/g, "<code>$1</code>") : escapeHtml(m.text)) + "</div>" +
            (m.role === "agent"
              ? '<div class="chat-msg-actions">' +
                '    <button type="button" class="loop-chip" data-promote-msg="' + m.id + '">+ Als Ergänzung übernehmen</button>' +
                '    <button type="button" class="loop-chip" data-refine-msg="' + m.id + '">↻ Nachschärfen</button>' +
                "  </div>"
              : "") +
            "</div>"
          );
        }).join("") +
        "</div>" +
        '<div class="feedback-loop-bar">' +
        '  <div class="feedback-loop-chips">' +
        '    <button type="button" class="loop-chip loop-chip-accent" data-loop-prompt="Mach das nochmal besser: schärfe Begründung und Edge-Cases für ' + escapeHtml(pinned) + '.">↻ Mach das nochmal besser</button>' +
        '    <button type="button" class="loop-chip" data-loop-prompt="Kürzer &amp; prägnanter formulieren für ' + escapeHtml(pinned) + '.">✂ Kürzer &amp; klarer</button>' +
        '    <button type="button" class="loop-chip" data-loop-prompt="Alle aktiven Ergänzungen (' + activeAddendaCount + ') in den Entwurf einarbeiten.">＋ Ergänzungen einarbeiten (' + activeAddendaCount + ")</button>" +
        '    <button type="button" class="loop-chip" id="startNextRoundBtn">▶ Neue Runde starten (R' + (round + 1) + ")</button>" +
        "  </div>" +
        '  <div class="chat-input-row">' +
        '    <textarea id="companionChatInput" placeholder="Nachricht an „' + escapeHtml(activeSess.title) + '“ (Enter zum Senden)…"></textarea>' +
        '    <button type="button" class="btn btn-sm btn-primary" id="sendCompanionChatBtn">Senden</button>' +
        "  </div>" +
        "</div>";
    }

    return headHtml + bodyHtml;
  }

  function appendChatExchange(scope, sessId, userText) {
    var sessions = ensureScopeSessions(scope);
    var sess = sessions.filter(function (s) { return s.id === sessId; })[0] || sessions[0];
    var replyText = generateAssistantReply(scope, sess, userText);
    var stamp = new Date().toLocaleTimeString("de-DE", { hour: "2-digit", minute: "2-digit" });

    sess.messages.push({
      id: "u-" + Date.now(),
      role: "user",
      author: "Robert",
      time: stamp,
      text: userText
    });
    sess.messages.push({
      id: "a-" + (Date.now() + 1),
      role: "agent",
      author: sess.kind === "feedback" ? "Studio Companion · Feedback-Loop" : "Erklär-Session · " + sess.model,
      time: stamp,
      text: replyText
    });
    saveCompanionState();
  }

  function spawnParallelSession(scope, kind, customContext) {
    var sessions = ensureScopeSessions(scope);
    var ctx = customContext || getPinnedContext(scope);
    var r = getScopeRound(scope);
    var idx = sessions.length + 1;
    var title = kind === "feedback"
      ? "Feedback-Loop #" + idx + " (R" + r + ")"
      : (kind === "explain" ? "Erkläre · " + ctx.split("·").pop().trim().slice(0, 18) : "Analyse #" + idx);
    var newSess = {
      id: scope + "-" + kind + "-" + Date.now(),
      kind: kind,
      title: title,
      model: kind === "explain" ? "Sonnet 4.5" : "Opus 5.5",
      context: ctx,
      messages: [
        {
          id: "m-" + Date.now(),
          role: "agent",
          author: kind === "explain" ? "Neue Parallel-Session (Erkläre mir)" : "Neue Parallel-Session (" + kind + ")",
          time: "Jetzt",
          text: "Parallele Session gestartet für **" + ctx + "**. Deine anderen Sessions laufen unverändert weiter."
        }
      ]
    };
    sessions.push(newSess);
    state.companion.activeSession[scope] = newSess.id;
    saveCompanionState();
    return newSess;
  }

  function bindCompanionRail(container, scope, isTask) {
    container.querySelectorAll("[data-ctab]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        state.companionTab = btn.getAttribute("data-ctab");
        render();
      });
    });

    var closeBtn = container.querySelector("[data-close-companion]");
    if (closeBtn) {
      closeBtn.addEventListener("click", function () {
        if (isTask) {
          state.companionOpen = false;
        } else {
          state.globalDrawerOpen = false;
        }
        render();
      });
    }

    var resetCtx = container.querySelector("[data-reset-ctx]");
    if (resetCtx) {
      resetCtx.addEventListener("click", function () {
        delete state.companion.pinnedContext[scope];
        saveCompanionState();
        render();
        showToast("Fokus auf Standardansicht zurückgesetzt");
      });
    }

    // Non-concept task question handlers
    container.querySelectorAll("[data-save-taskq]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var qid = btn.getAttribute("data-save-taskq");
        var ta = container.querySelector('[data-taskq-input="' + qid + '"]');
        var qs = getScopeQuestions(scope);
        var q = qs.filter(function (x) { return x.id === qid; })[0];
        if (q && ta) {
          q.answer = ta.value.trim();
          q.answered = q.answer.length > 0;
          saveCompanionState();
          render();
          showToast(q.answered ? qid + " gespeichert" : qid + " wieder geöffnet");
        }
      });
    });

    container.querySelectorAll("[data-ask-q-session]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var qid = btn.getAttribute("data-ask-q-session");
        var qs = getScopeQuestions(scope);
        var q = qs.filter(function (x) { return x.id === qid; })[0];
        if (q) {
          state.companion.pinnedContext[scope] = scope + " · " + qid;
          var sess = spawnParallelSession(scope, "explain", scope + " · " + qid);
          appendChatExchange(scope, sess.id, "Bitte erkläre mir die Hintergründe zu " + qid + ": " + q.prompt);
          state.companionTab = "sessions";
          render();
        }
      });
    });

    // Addenda handlers
    var saveAddBtn = container.querySelector("#saveAddendumBtn");
    var addAndLoopBtn = container.querySelector("#addAndRunLoopBtn");
    function createAddendum(alsoRunLoop) {
      var ta = container.querySelector("#addendumTextInput");
      var cat = container.querySelector("#addendumCategory");
      var text = ta ? ta.value.trim() : "";
      if (!text) {
        showToast("Bitte zuerst einen Text für die Ergänzung eingeben");
        return;
      }
      var list = getScopeAddenda(scope);
      list.unshift({
        id: "add-" + Date.now(),
        category: cat ? cat.value : "Hinweis",
        context: getPinnedContext(scope),
        text: text,
        includeInNextRound: true,
        createdAt: "Gerade eben"
      });
      saveCompanionState();
      if (alsoRunLoop) {
        var sessions = ensureScopeSessions(scope);
        var fb = sessions.filter(function (s) { return s.kind === "feedback"; })[0] || sessions[0];
        state.companion.activeSession[scope] = fb.id;
        appendChatExchange(scope, fb.id, "Neue Ergänzung einarbeiten (@" + getPinnedContext(scope) + "): " + text);
        state.companionTab = "sessions";
      }
      render();
      showToast("Ergänzung am Task gespeichert");
    }
    if (saveAddBtn) saveAddBtn.addEventListener("click", function () { createAddendum(false); });
    if (addAndLoopBtn) addAndLoopBtn.addEventListener("click", function () { createAddendum(true); });

    container.querySelectorAll("[data-toggle-add]").forEach(function (chk) {
      chk.addEventListener("change", function () {
        var id = chk.getAttribute("data-toggle-add");
        var list = getScopeAddenda(scope);
        list.forEach(function (a) { if (a.id === id) a.includeInNextRound = chk.checked; });
        saveCompanionState();
        render();
      });
    });

    container.querySelectorAll("[data-del-add]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var id = btn.getAttribute("data-del-add");
        state.companion.addenda[scope] = getScopeAddenda(scope).filter(function (a) { return a.id !== id; });
        saveCompanionState();
        render();
      });
    });

    // Parallel session handlers
    container.querySelectorAll("[data-select-sess]").forEach(function (tab) {
      tab.addEventListener("click", function (e) {
        if (e.target.hasAttribute("data-close-sess")) return;
        state.companion.activeSession[scope] = tab.getAttribute("data-select-sess");
        saveCompanionState();
        render();
      });
    });

    container.querySelectorAll("[data-close-sess]").forEach(function (btn) {
      btn.addEventListener("click", function (e) {
        e.stopPropagation();
        var id = btn.getAttribute("data-close-sess");
        var list = ensureScopeSessions(scope).filter(function (s) { return s.id !== id; });
        state.companion.sessions[scope] = list;
        if (state.companion.activeSession[scope] === id && list.length) {
          state.companion.activeSession[scope] = list[0].id;
        }
        saveCompanionState();
        render();
      });
    });

    container.querySelectorAll("[data-new-sess]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        spawnParallelSession(scope, btn.getAttribute("data-new-sess"));
        render();
        showToast("Neue parallele Session gestartet");
      });
    });

    container.querySelectorAll("[data-loop-prompt]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var prompt = btn.getAttribute("data-loop-prompt");
        appendChatExchange(scope, state.companion.activeSession[scope], prompt);
        render();
      });
    });

    var nextRoundBtn = container.querySelector("#startNextRoundBtn");
    if (nextRoundBtn) {
      nextRoundBtn.addEventListener("click", function () {
        var nextR = getScopeRound(scope) + 1;
        state.companion.rounds[scope] = nextR;
        var sessions = ensureScopeSessions(scope);
        var active = sessions.filter(function (s) { return s.id === state.companion.activeSession[scope]; })[0] || sessions[0];
        if (active.kind === "feedback") active.title = "Feedback-Schleife (Runde " + nextR + ")";
        appendChatExchange(scope, active.id, "Neue Runde " + nextR + " starten und alle aktiven Ergänzungen einarbeiten.");
        render();
        showToast("Feedback-Runde " + nextR + " gestartet");
      });
    }

    container.querySelectorAll("[data-promote-msg]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var mid = btn.getAttribute("data-promote-msg");
        var sessions = ensureScopeSessions(scope);
        var active = sessions.filter(function (s) { return s.id === state.companion.activeSession[scope]; })[0] || sessions[0];
        var msg = active.messages.filter(function (m) { return m.id === mid; })[0];
        if (msg) {
          var clean = msg.text.replace(/<[^>]+>/g, " ").replace(/\*\*/g, "").slice(0, 180);
          getScopeAddenda(scope).unshift({
            id: "add-" + Date.now(),
            category: "Nächste Runde",
            context: active.context || getPinnedContext(scope),
            text: clean,
            includeInNextRound: true,
            createdAt: "Aus Chat"
          });
          saveCompanionState();
          render();
          showToast("Antwort als Ergänzung übernommen");
        }
      });
    });

    container.querySelectorAll("[data-refine-msg]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var inp = container.querySelector("#companionChatInput");
        if (inp) {
          inp.value = "Mach diesen Punkt noch konkreter und mit klarem Akzeptanzkriterium: ";
          inp.focus();
        }
      });
    });

    var sendBtn = container.querySelector("#sendCompanionChatBtn");
    var chatInp = container.querySelector("#companionChatInput");
    function sendChat() {
      var val = chatInp ? chatInp.value.trim() : "";
      if (!val) return;
      appendChatExchange(scope, state.companion.activeSession[scope], val);
      render();
    }
    if (sendBtn) sendBtn.addEventListener("click", sendChat);
    if (chatInp) {
      chatInp.addEventListener("keydown", function (e) {
        if (e.key === "Enter" && !e.shiftKey) {
          e.preventDefault();
          sendChat();
        }
      });
    }

    var feed = container.querySelector("#companionChatFeed");
    if (feed) feed.scrollTop = feed.scrollHeight;
  }

  function bindSectionCtxTriggers(container, defaultScope) {
    container.querySelectorAll("[data-ctx-action]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var action = btn.getAttribute("data-ctx-action");
        var scope = btn.getAttribute("data-ctx-scope") || defaultScope;
        var label = btn.getAttribute("data-ctx-label") || scope;
        var isTask = scope.indexOf("AGT-") === 0;

        state.companion.pinnedContext[scope] = label;
        if (isTask) {
          state.companionOpen = true;
          state.readingFull = false;
        } else {
          state.globalDrawerOpen = true;
        }

        if (action === "add") {
          state.companionTab = "addenda";
        } else if (action === "explain") {
          state.companionTab = "sessions";
          var expSess = spawnParallelSession(scope, "explain", label);
          appendChatExchange(scope, expSess.id, "Erkläre mir kurz, was wir hier bei „" + label + "“ sehen und worauf ich achten sollte.");
        } else if (action === "improve") {
          state.companionTab = "sessions";
          var sessions = ensureScopeSessions(scope);
          var fb = sessions.filter(function (s) { return s.kind === "feedback"; })[0] || sessions[0];
          state.companion.activeSession[scope] = fb.id;
          appendChatExchange(scope, fb.id, "Mach das nochmal besser im Bereich „" + label + "“.");
        }
        saveCompanionState();
        render();
      });
    });

    container.querySelectorAll("[data-toggle-task-trace]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        state.taskTraceOpen = !state.taskTraceOpen;
        render();
      });
    });
  }

  // 1. Flagship Concept Task (AGT-5114)
  function renderConceptTask(main) {
    var conf = confirmedCount();
    var allConfirmed = conf === CONCEPT_QUESTIONS.length;
    var est = TASK_ESTIMATES["AGT-5114"];

    var headerHtml = renderTaskShellHeader({
      taskId: "AGT-5114",
      typeLabel: "Concept",
      laneLabel: "Human review",
      primaryLabel: "Report",
      titleHtml: "Concept: the team distributes cards across providers by quota",
      extraMetaHtml: '<span class="badge badge-neutral">Dossier AGT-W3502 · 11/15</span><span class="badge ' + est.calibClass + '">' + escapeHtml(est.calibLabel) + "</span>",
      traceMetric: est.actual,
      extraActionsHtml: '<button type="button" class="btn btn-sm" id="toggleReadingFullBtn">' + (!state.companionOpen || state.readingFull ? "Companion zeigen" : "Vollbild-Lesemodus") + "</button>"
    });

    var leftPaneHtml = "";
    if (state.taskViewTab === "code") {
      leftPaneHtml = renderCodeExplorerTab("AGT-5114");
    } else if (state.taskViewTab === "pipeline") {
      leftPaneHtml = renderPipelineTimelineLiveTab("AGT-5114");
    } else if (state.taskViewTab === "brief") {
      leftPaneHtml = renderBriefPromptsTab("AGT-5114");
    } else if (state.taskViewTab === "evidence") {
      leftPaneHtml = renderReviewEvidenceTab("AGT-5114");
    } else {
      leftPaneHtml =
        '<div class="report-pane" id="reportScrollPane">' +
        '  <div class="report-inner">' +
        bpNote("Vollflächiger Report + rechter Task-Companion (Fragen, Ergänzungen, Feedback-Schleife & parallele Sessions). In der Implementation-Tabelle ersetzt der P50–P80 Token-/Kosten-Korridor + Modell-Entscheidungsweg die willkürlichen Stunden.") +
        '    <section class="dossier-hero">' +
        '      <h2>The Studio can move a card to another provider, but no one decides which waiting cards should move before a window resets, so on 15 December an operator did it by hand</h2>' +
        '      <p class="dossier-hero-lead">Proposal: pure rules in the decision library turn quota readings into window states and a set of allowed moves. A new Quota steward team member picks from those moves using card fit, and the rules apply their own plan when the member is silent. Every move is time-boxed to the window reset, recorded with its reason in one decision record per round, and can be undone.</p>' +
        '      <div class="dossier-meta-line">' +
        "        <span><strong>Updated:</strong> 15 Dec 2026</span>" +
        "        <span><strong>Sources:</strong> develop 647a46f1b8 · AGT-5114</span>" +
        "        <span><strong>Status:</strong> " + (allConfirmed ? "ready-to-approve" : "decision-pending") + "</span>" +
        "      </div>" +
        '      <div class="dossier-kpi-grid">' +
        '        <div><div class="dossier-kpi-val">95 %</div><div class="dossier-kpi-desc">Claude weekly window used at 10:00Z, reset 12:00Z</div></div>' +
        '        <div><div class="dossier-kpi-val">12 %</div><div class="dossier-kpi-desc">Codex weekly window used at same time, reset 21 Dec</div></div>' +
        '        <div><div class="dossier-kpi-val">9</div><div class="dossier-kpi-desc">UI &amp; chat cards moved to Claude by hand</div></div>' +
        '        <div><div class="dossier-kpi-val">85 %</div><div class="dossier-kpi-desc">Default coding admission cap (95 minus reserve 10)</div></div>' +
        '        <div><div class="dossier-kpi-val">13</div><div class="dossier-kpi-desc">Admission call sites; none checks expiring budget</div></div>' +
        "      </div>" +
        "    </section>" +
        '    <nav class="dossier-anchor-bar" aria-label="Report sections">' +
        '      <button type="button" class="anchor-pill" data-scroll-target="secCase">Case &amp; F1</button>' +
        '      <button type="button" class="anchor-pill" data-scroll-target="secLoop">F2 Decision loop</button>' +
        '      <button type="button" class="anchor-pill" data-scroll-target="secDecisions">Open decisions (8)</button>' +
        '      <button type="button" class="anchor-pill" data-scroll-target="secSlices">Implementation (10 Tasks)</button>' +
        "    </nav>" +
        '    <section class="dossier-section" id="secCase">' +
        '      <div class="section-ctx-head"><h3>Case · 15 December 2026</h3>' + sectionCtxActions("AGT-5114", "Case & F1 Quota") + "</div>" +
        '      <p>At 10:00Z the Claude weekly window stood at 95% with two hours left until reset, while Codex sat at 12%. Because default coding admission stops at 85% (95% cap minus 10-point short-step reserve), 15% of expiring Claude capacity could not be used without manual operator moves.</p>' +
        '      <div class="quota-bars">' +
        '        <div class="qbar-row"><strong>Claude weekly (2h)</strong><div class="qbar-track"><div class="qbar-seg qbar-claude" style="width:95%">95%</div><div class="qbar-seg qbar-cap" style="width:5%">5%</div></div><span class="subtle">Reset 2h</span></div>' +
        '        <div class="qbar-row"><strong>Codex weekly (6d)</strong><div class="qbar-track"><div class="qbar-seg qbar-codex" style="width:12%">12%</div><div class="qbar-seg qbar-free" style="width:73%">73% free</div><div class="qbar-seg qbar-reserve" style="width:10%">10</div><div class="qbar-seg qbar-cap" style="width:5%">5</div></div><span class="subtle">Reset 6d</span></div>' +
        '        <div class="qbar-legend">' +
        '          <span class="qbar-leg-item"><span class="qbar-swatch qbar-claude"></span>Claude used</span>' +
        '          <span class="qbar-leg-item"><span class="qbar-swatch qbar-codex"></span>Codex used</span>' +
        '          <span class="qbar-leg-item"><span class="qbar-swatch qbar-free"></span>Free for coding</span>' +
        '          <span class="qbar-leg-item"><span class="qbar-swatch qbar-reserve"></span>Short-step reserve</span>' +
        '          <span class="qbar-leg-item"><span class="qbar-swatch qbar-cap"></span>Above cap</span>' +
        "        </div>" +
        "      </div>" +
        "    </section>" +
        '    <section class="dossier-section" id="secLoop">' +
        '      <div class="section-ctx-head"><h3>F2 · Decision loop: signals, rules, team member judgment, actions, audit</h3>' + sectionCtxActions("AGT-5114", "F2 Decision loop") + "</div>" +
        '      <div class="svg-card">' + renderDecisionLoopSvg() + "</div>" +
        "    </section>" +
        '    <section class="dossier-section" id="secDecisions">' +
        '      <div class="section-ctx-head"><h3>Open decisions · Synchronized with Companion Rail</h3>' + sectionCtxActions("AGT-5114", "Open decisions (8)") + "</div>" +
        '      <p class="muted" style="font-size:12.5px;">Auswahl oder Klick auf „Bestätigen“ aktualisiert direkt den Fortschritt rechts — keine doppelte Datenhaltung zwischen Dossier und Task.</p>' +
        CONCEPT_QUESTIONS.map(function (q) {
          var st = state.conceptDecisions[q.id];
          return (
            '<div class="report-decision-card ' + (state.highlightedQ === q.id ? "highlighted" : "") + '" id="report-' + q.id + '">' +
            '  <div class="rdc-head">' +
            '    <span class="rdc-title">' + q.id + " · " + escapeHtml(q.title) + "</span>" +
            '    <span class="badge ' + (st.confirmed ? "badge-success" : "badge-warning") + '">' + (st.confirmed ? "✓ Bestätigt (" + st.choice + ")" : "Empfohlen (" + st.choice + ") · Offen") + "</span>" +
            "  </div>" +
            '  <div class="rdc-options">' +
            q.options.map(function (opt) {
              var isSel = st.choice === opt.key;
              var isRec = q.recommended === opt.key;
              return (
                '<label class="rdc-opt ' + (isSel ? "selected" : "") + '">' +
                '  <input type="radio" name="rep-' + q.id + '" value="' + opt.key + '" ' + (isSel ? "checked" : "") + ' data-q="' + q.id + '" data-opt="' + opt.key + '">' +
                '  <div style="flex:1;">' +
                '    <div class="rdc-opt-label">' + opt.key + " · " + escapeHtml(opt.label) + (isRec ? ' <span class="badge badge-blue" style="margin-left:4px;">Recommended</span>' : "") + "</div>" +
                '    <div class="rdc-opt-reason">' + escapeHtml(opt.reason) + "</div>" +
                "  </div>" +
                "</label>"
              );
            }).join("") +
            "  </div>" +
            "</div>"
          );
        }).join("") +
        "    </section>" +
        '    <section class="dossier-section" id="secSlices">' +
        '      <div class="section-ctx-head"><h3>Implementation · 10 geplante Tasks (QD-1..QD-10) · Est. 14M–23M tok · $10.50–$18.50 (P50–P80 · kalibriert)</h3>' + sectionCtxActions("AGT-5114", "Implementation Tasks") + "</div>" +
        bpNote("Keine willkürlichen Stunden mehr: Jeder Task zeigt Komplexität (S/M/L aus messbaren Code-Signalen), P50–P80 Token-/Kosten-Korridor und das empfohlene Modell inkl. aufklappbarem Entscheidungsweg („Warum? ▾“).") +
        '      <div style="overflow-x:auto;">' +
        '      <table class="data-table">' +
        "        <thead><tr><th>Task</th><th>Scope</th><th>Komplexität</th><th>Token &amp; Kosten (P50–P80)</th><th>Empfohlenes Modell &amp; Begründung</th><th>Deps</th></tr></thead>" +
        "        <tbody>" +
        CONCEPT_SLICES.map(function (s) {
          var isOpen = !!state.openTraceIds[s.id];
          var compBadge = s.complexity === "L" ? "badge-warning" : (s.complexity === "M" ? "badge-blue" : "badge-neutral");
          return (
            "<tr>" +
            "  <td class='mono'><strong>" + s.id + "</strong></td>" +
            "  <td>" + escapeHtml(s.title) + "<div style='margin-top:3px;'><span class='badge badge-neutral'>" + escapeHtml(s.open) + "</span></div></td>" +
            "  <td><span class='badge " + compBadge + "'>" + s.complexity + "</span><div class='subtle' style='font-size:11px;margin-top:2px;'>" + escapeHtml(s.signals) + "</div></td>" +
            "  <td><strong>" + escapeHtml(s.tokensBand) + "</strong><div class='muted' style='font-size:11px;'>" + escapeHtml(s.costBand) + "</div></td>" +
            "  <td><button type='button' class='model-trace-toggle' data-slice-trace='" + s.id + "' aria-expanded='" + (isOpen ? "true" : "false") + "'>" + escapeHtml(s.model) + " · Warum? ▾</button></td>" +
            "  <td class='muted'>" + s.deps + "</td>" +
            "</tr>" +
            (isOpen ? "<tr><td colspan='6' style='background:var(--studio-bg-elevated);'>" + renderTraceStepsBox(s.trace, "Modell-Entscheidungsweg · " + s.id + " (" + s.model + ")") + "</td></tr>" : "")
          );
        }).join("") +
        "        </tbody>" +
        "      </table></div>" +
        "    </section>" +
        "  </div>" +
        "</div>";
    }

    var companionVisible = state.companionOpen && !state.readingFull;
    main.innerHTML =
      headerHtml +
      '<div class="task-workspace ' + (companionVisible ? "" : "companion-hidden") + '">' +
      leftPaneHtml +
      '<aside class="companion-rail" id="taskCompanionRail" aria-label="Task Companion">' +
      renderCompanionRailInner("AGT-5114", true) +
      "</aside>" +
      "</div>";

    bindConceptHandlers(main);
    bindSharedTaskTabHandlers(main, "AGT-5114");
    bindSectionCtxTriggers(main, "AGT-5114");
    var railEl = document.getElementById("taskCompanionRail");
    if (railEl) bindCompanionRail(railEl, "AGT-5114", true);
  }

  function renderDecisionLoopSvg() {
    return (
      '<svg viewBox="0 0 820 265" width="100%" role="img" aria-label="Quota distribution decision loop diagram">' +
      '  <defs><marker id="arr" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse"><path d="M 0 1 L 10 5 L 0 9 z" fill="#475569"/></marker></defs>' +
      '  <rect x="20" y="34" width="128" height="54" rx="8" fill="#f1f5f9" stroke="#94a3b8"/>' +
      '  <text x="84" y="57" text-anchor="middle" font-size="12" font-weight="700" fill="#0f172a">Quota readings</text>' +
      '  <text x="84" y="74" text-anchor="middle" font-size="10.5" fill="#475569">C9, hosts C10, prices</text>' +
      '  <rect x="20" y="132" width="128" height="54" rx="8" fill="#f1f5f9" stroke="#94a3b8"/>' +
      '  <text x="84" y="155" text-anchor="middle" font-size="12" font-weight="700" fill="#0f172a">Waiting cards</text>' +
      '  <text x="84" y="172" text-anchor="middle" font-size="10.5" fill="#475569">route, pin, claim, scope</text>' +
      '  <rect x="184" y="34" width="130" height="54" rx="8" fill="#ecfdf5" stroke="#10b981"/>' +
      '  <text x="249" y="57" text-anchor="middle" font-size="12" font-weight="700" fill="#065f46">Quota outlook</text>' +
      '  <text x="249" y="74" text-anchor="middle" font-size="10.5" fill="#047857">QD-1</text>' +
      '  <rect x="184" y="132" width="130" height="54" rx="8" fill="#ecfdf5" stroke="#10b981"/>' +
      '  <text x="249" y="155" text-anchor="middle" font-size="12" font-weight="700" fill="#065f46">Provider fit</text>' +
      '  <text x="249" y="172" text-anchor="middle" font-size="10.5" fill="#047857">QD-2, fit table</text>' +
      '  <rect x="364" y="84" width="136" height="56" rx="8" fill="#ecfdf5" stroke="#10b981"/>' +
      '  <text x="432" y="108" text-anchor="middle" font-size="12" font-weight="700" fill="#065f46">Distribution rules</text>' +
      '  <text x="432" y="125" text-anchor="middle" font-size="10.5" fill="#047857">QD-3, guard rails</text>' +
      '  <rect x="546" y="34" width="128" height="54" rx="8" fill="#ecfdf5" stroke="#10b981"/>' +
      '  <text x="610" y="57" text-anchor="middle" font-size="12" font-weight="700" fill="#065f46">Quota steward</text>' +
      '  <text x="610" y="74" text-anchor="middle" font-size="10.5" fill="#047857">QD-8, LLM, A1</text>' +
      '  <rect x="706" y="34" width="96" height="54" rx="8" fill="#f1f5f9" stroke="#94a3b8"/>' +
      '  <text x="754" y="57" text-anchor="middle" font-size="12" font-weight="700" fill="#0f172a">Owner</text>' +
      '  <text x="754" y="74" text-anchor="middle" font-size="10.5" fill="#475569">decision records</text>' +
      '  <rect x="546" y="132" width="128" height="54" rx="8" fill="#ecfdf5" stroke="#10b981"/>' +
      '  <text x="610" y="155" text-anchor="middle" font-size="12" font-weight="700" fill="#065f46">Time-boxed actions</text>' +
      '  <text x="610" y="172" text-anchor="middle" font-size="10.5" fill="#047857">QD-4..6</text>' +
      '  <rect x="546" y="204" width="128" height="46" rx="8" fill="#ecfdf5" stroke="#10b981"/>' +
      '  <text x="610" y="224" text-anchor="middle" font-size="12" font-weight="700" fill="#065f46">Audit &amp; undo</text>' +
      '  <text x="610" y="240" text-anchor="middle" font-size="10.5" fill="#047857">QD-7, QD-9</text>' +
      '  <line x1="148" y1="61" x2="178" y2="61" stroke="#475569" stroke-width="1.5" marker-end="url(#arr)"/>' +
      '  <line x1="148" y1="159" x2="178" y2="159" stroke="#475569" stroke-width="1.5" marker-end="url(#arr)"/>' +
      '  <path d="M 314 61 C 340 61, 340 100, 358 100" fill="none" stroke="#475569" stroke-width="1.5" marker-end="url(#arr)"/>' +
      '  <path d="M 314 159 C 340 159, 340 124, 358 124" fill="none" stroke="#475569" stroke-width="1.5" marker-end="url(#arr)"/>' +
      '  <path d="M 500 100 C 522 100, 522 61, 540 61" fill="none" stroke="#475569" stroke-width="1.5" marker-end="url(#arr)"/>' +
      '  <path d="M 500 124 C 522 124, 522 159, 540 159" fill="none" stroke="#475569" stroke-width="1.5" marker-end="url(#arr)"/>' +
      '  <line x1="674" y1="61" x2="700" y2="61" stroke="#475569" stroke-width="1.5" marker-end="url(#arr)"/>' +
      '  <line x1="610" y1="88" x2="610" y2="126" stroke="#475569" stroke-width="1.5" marker-end="url(#arr)"/>' +
      '  <line x1="610" y1="186" x2="610" y2="198" stroke="#475569" stroke-width="1.5" marker-end="url(#arr)"/>' +
      '  <path d="M 754 88 C 754 190, 725 227, 680 227" fill="none" stroke="#475569" stroke-width="1.5" marker-end="url(#arr)"/>' +
      '  <path d="M 546 227 C 400 227, 290 227, 252 192" fill="none" stroke="#475569" stroke-width="1.5" marker-end="url(#arr)"/>' +
      '  <text x="690" y="20" text-anchor="middle" font-size="10.5" font-weight="600" fill="#475569">outside grant</text>' +
      '  <text x="472" y="56" font-size="10.5" fill="#475569">allowed moves</text>' +
      '  <text x="454" y="156" font-size="10.5" fill="#475569">default if silent</text>' +
      '  <text x="618" y="112" font-size="10.5" fill="#475569">chosen</text>' +
      '  <text x="735" y="176" font-size="10.5" fill="#475569">undo</text>' +
      '  <text x="390" y="246" text-anchor="middle" font-size="10.5" fill="#475569">outcomes per fit rule</text>' +
      "</svg>"
    );
  }

  function renderConceptExecutionTab() {
    return (
      '<div class="task-scroll-body">' +
      bpNote("Tab 2 („Execution & Logs“) bündelt alle technischen Fakten ausgewogen in 2 Spalten — ohne die 45 % leere Grauwüste rechts und ohne den kaputt formatierten Plain-Text-Dump „Delivered document“.") +
      '  <div class="kpi-4">' +
      '    <div class="card kpi-card"><div class="kpi-label">1 · NOW</div><div class="kpi-value">Human review</div><div class="kpi-sub">Waiting for owner decision · Round 1 of 4</div></div>' +
      '    <div class="card kpi-card"><div class="kpi-label">2 · PIPELINE</div><div class="kpi-value">7/9 passed · 23m 3s</div><div class="kpi-sub">Concept review complete · Awaiting sight review</div></div>' +
      '    <div class="card kpi-card"><div class="kpi-label">3 · PROOF &amp; CODE</div><div class="kpi-value">1 commit · 7 captures</div><div class="kpi-sub mono">docs/quota-aware-distribution/</div></div>' +
      '    <div class="card kpi-card"><div class="kpi-label">4 · COST &amp; RELATIONS</div><div class="kpi-value">$9.68 · 19.92M tok</div><div class="kpi-sub">Dossier AGT-W3502 · 10 planned slices</div></div>' +
      "  </div>" +
      '  <div class="two-col-grid">' +
      '    <div class="stack-col">' +
      '      <div class="card panel">' +
      '        <div class="panel-head"><h3 class="panel-title">Brief &amp; acceptance criteria</h3><span class="badge badge-neutral">develop 647a46f1b8</span></div>' +
      '        <p>Deliver a Dossier at <code>docs/quota-aware-distribution/index.html</code> + <code>workbench.json</code> answering how the team distributes waiting cards across Claude, Codex, and agy before quota resets.</p>' +
      '        <ul style="margin:6px 0 0;padding-left:18px;">' +
      "          <li>Measure current admission mechanics &amp; signal inventory</li>" +
      "          <li>Propose owner decisions with explicit recommendations &amp; reasons</li>" +
      "          <li>Design decision-loop diagram &amp; 10 card-sized implementation slices</li>" +
      "        </ul>" +
      "      </div>" +
      '      <div class="card panel">' +
      '        <div class="panel-head"><h3 class="panel-title">Review evidence &amp; visual proof</h3><span class="badge badge-success">concept-fit: pass</span></div>' +
      '        <p class="muted" style="margin:0;">7 visual-review captures verified (1280 dark/light, 390 mobile). Aspect check confirms all required sections, QD-1..QD-10 slices, and F2 diagram.</p>' +
      "      </div>" +
      "    </div>" +
      '    <div class="stack-col">' +
      '      <div class="card panel">' +
      '        <div class="panel-head"><h3 class="panel-title">Live protocol &amp; steer</h3><span class="badge badge-info">CLI run #1 · 15m 1s</span></div>' +
      '        <div style="display:flex;flex-direction:column;gap:8px;font-size:12.5px;">' +
      '          <div style="padding:8px 10px;border-radius:6px;background:var(--studio-bg-elevated);"><strong>Orchestrator · DECISION</strong> — <code>[quota-admission] launch: quota ok</code></div>' +
      '          <div style="padding:8px 10px;border-radius:6px;background:var(--studio-status-info-soft);"><strong>Orchestrator · DELIVERED</strong> — <code>Concept delivered: docs/quota-aware-distribution/index.html</code></div>' +
      "        </div>" +
      "      </div>" +
      '      <div class="card panel">' +
      '        <div class="panel-head"><h3 class="panel-title">Version pins</h3></div>' +
      '        <div style="display:flex;gap:6px;flex-wrap:wrap;"><span class="badge badge-success">wait-for-builds 1.0.0</span><span class="badge badge-success">card-writing-guide 1.0.0</span></div>' +
      "      </div>" +
      "    </div>" +
      "  </div>" +
      "</div>"
    );
  }

  function bindConceptHandlers(main) {
    var fullBtn = document.getElementById("toggleReadingFullBtn");
    if (fullBtn) {
      fullBtn.addEventListener("click", function () {
        if (!state.companionOpen || state.readingFull) {
          state.companionOpen = true;
          state.readingFull = false;
        } else {
          state.readingFull = true;
        }
        render();
      });
    }

    main.querySelectorAll("[data-slice-trace]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var sid = btn.getAttribute("data-slice-trace");
        state.openTraceIds[sid] = !state.openTraceIds[sid];
        render();
      });
    });

    main.querySelectorAll("[data-scroll-target]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var target = document.getElementById(btn.getAttribute("data-scroll-target"));
        if (target) target.scrollIntoView({ behavior: "smooth", block: "start" });
      });
    });

    main.querySelectorAll('input[type="radio"][data-q]').forEach(function (radio) {
      radio.addEventListener("change", function () {
        var qid = radio.getAttribute("data-q");
        var opt = radio.getAttribute("data-opt");
        state.conceptDecisions[qid] = { choice: opt, confirmed: true };
        state.highlightedQ = qid;
        saveConceptDecisions();
        render();
        showToast(qid + " auf Option " + opt + " bestätigt");
      });
    });

    main.querySelectorAll("[data-jump-q]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var qid = btn.getAttribute("data-jump-q");
        state.highlightedQ = qid;
        render();
        var el = document.getElementById("report-" + qid);
        if (el) el.scrollIntoView({ behavior: "smooth", block: "center" });
      });
    });

    main.querySelectorAll("[data-toggle-confirm]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var qid = btn.getAttribute("data-toggle-confirm");
        state.conceptDecisions[qid].confirmed = !state.conceptDecisions[qid].confirmed;
        saveConceptDecisions();
        render();
      });
    });

    var confAll = document.getElementById("confirmAllRecsBtn");
    if (confAll) {
      confAll.addEventListener("click", function () {
        CONCEPT_QUESTIONS.forEach(function (q) {
          state.conceptDecisions[q.id] = { choice: q.recommended, confirmed: true };
        });
        saveConceptDecisions();
        render();
        showToast("Alle 8 Empfehlungen bestätigt");
      });
    }

    var approveBtn = document.getElementById("approveCardsBtn");
    if (approveBtn) {
      approveBtn.addEventListener("click", function () {
        showToast("Demo: 10 Implementierungskarten (QD-1..QD-10) würden erstellt.");
      });
    }

    var reworkBtn = document.getElementById("requestReworkBtn");
    if (reworkBtn) {
      reworkBtn.addEventListener("click", function () {
        showToast("Demo: Rework-Runde für AGT-W3502 angefordert.");
      });
    }
  }

  // 2. Escalated Task (AGT-4930)
  function renderEscalatedTask(main) {
    var est = TASK_ESTIMATES["AGT-4930"];
    var rt = TASK_RUNTIME_DATA["AGT-4930"];
    var code = TASK_CODE_DATA["AGT-4930"];

    var headerHtml = renderTaskShellHeader({
      taskId: "AGT-4930",
      typeLabel: "Prototype",
      laneLabel: "Escalated",
      primaryLabel: "Unblock & Überblick",
      titleHtml: "Evaluate GitHub design skills and simplify expanded cards in the local vNext prototype",
      extraMetaHtml: '<span class="badge ' + est.calibClass + '">' + escapeHtml(est.actual) + "</span>",
      traceMetric: est.tokensEst,
      extraActionsHtml: '<button type="button" class="btn btn-sm" data-toggle-companion-btn="1">' + (state.companionOpen ? "Companion ausblenden" : "Companion zeigen") + "</button>"
    });

    var leftPane = "";
    if (state.taskViewTab === "code") {
      leftPane = renderCodeExplorerTab("AGT-4930");
    } else if (state.taskViewTab === "pipeline") {
      leftPane = renderPipelineTimelineLiveTab("AGT-4930");
    } else if (state.taskViewTab === "brief") {
      leftPane = renderBriefPromptsTab("AGT-4930");
    } else if (state.taskViewTab === "evidence") {
      leftPane = renderReviewEvidenceTab("AGT-4930");
    } else {
      leftPane =
        '<div class="task-scroll-body">' +
        bpNote("Escalated-Vorgabe: Kein „Open in VS Code“, stattdessen alle 5 Standard-Tabs (Code & Struktur, Pipeline & Runtime, Kosten & Schätzung, Brief) direkt erreichbar + vollständiges 4er-KPI-Raster unter der kompakten Unblock-Karte.") +
        '  <div class="unblock-card">' +
        '    <div class="unblock-head">' +
        '      <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;">' +
        '        <span class="badge badge-danger">Missing input</span>' +
        '        <strong>Parked 5 days ago · 2026-12-10 07:53 UTC</strong>' +
        "      </div>" +
        sectionCtxActions("AGT-4930", "Unblock Card") +
        "    </div>" +
        '    <div style="padding:8px 10px;border-radius:6px;background:var(--studio-status-warning-soft);border:1px solid var(--studio-status-warning-border);font-size:12.5px;margin-bottom:10px;">' +
        '      <strong>Operator-Hinweis:</strong> Worktree fehlt Baseline <code>0ca83329</code> &amp; <code>AGT-4899</code>-Log. Export-Pfad angeben oder ohne lokalen Baseline-Diff auf aktuellen vNext-Stand schalten.' +
        "    </div>" +
        '    <div class="unblock-body">' +
        renderSimpleMarkdown("This run needs access to **Robert's local prototype sessions** or their exported handoff. Clean worktree verified via `git diff --check`. See `results/needs-input.md`.") +
        "    </div>" +
        '    <div class="unblock-form">' +
        '      <textarea class="studio-textarea" id="unblockReplyInput" placeholder="Antwort, Handoff-Pfad oder Anweisung für den nächsten Lauf eingeben…"></textarea>' +
        '      <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;flex-wrap:wrap;">' +
        '        <span class="subtle" style="font-size:11.5px;">Salvage branch: <code>' + escapeHtml(code.branch) + "</code></span>" +
        '        <div style="display:flex;gap:8px;">' +
        '          <button type="button" class="btn btn-sm btn-danger-soft" id="abortRunBtn">Abort</button>' +
        '          <button type="button" class="btn btn-sm" id="acceptReasonBtn">Accept with reason</button>' +
        '          <button type="button" class="btn btn-sm btn-primary" id="continueReissueBtn">Continue (reissue)</button>' +
        "        </div>" +
        "      </div>" +
        "    </div>" +
        "  </div>" +
        '  <div class="kpi-4">' +
        '    <div class="card kpi-card"><div class="kpi-label">1 · NOW</div><div class="kpi-value">Escalated</div><div class="kpi-sub">Operator decision needed · Attempt 1</div></div>' +
        '    <div class="card kpi-card"><div class="kpi-label">2 · PIPELINE &amp; RUNTIME</div><div class="kpi-value">2/26 passed</div><div class="kpi-sub">' + escapeHtml(rt.runtime) + "</div></div>" +
        '    <div class="card kpi-card"><div class="kpi-label">3 · CODE &amp; WORKTREE</div><div class="kpi-value">' + code.files.length + ' Dateien</div><div class="kpi-sub"><button type="button" class="btn btn-sm" style="margin-top:4px;" data-jump-tab="code">In-Place Code öffnen →</button></div></div>' +
        renderTaskEstimateTile("AGT-4930") +
        "  </div>" +
        '  <div class="two-col-grid">' +
        '    <div class="card panel">' +
        '      <div class="section-ctx-head"><h3 class="panel-title">Brief &amp; acceptance criteria</h3>' + sectionCtxActions("AGT-4930", "Brief & Acceptance") + "</div>" +
        '      <p>Review available GitHub design skills, document findings in the local prototype, and simplify expanded task cards without losing status clarity.</p>' +
        "    </div>" +
        '    <div class="card panel">' +
        '      <div class="section-ctx-head"><h3 class="panel-title">Runtime &amp; Live protocol</h3><span class="badge badge-neutral">' + escapeHtml(rt.runner) + "</span></div>" +
        '      <p class="muted" style="margin:0;">Pre-check passed · Core run parked on missing handoff artifact <code>results/needs-input.md</code>. Alle Pipeline-Schritte im Tab <strong>Pipeline &amp; Runtime</strong>.</p>' +
        "    </div>" +
        "  </div>" +
        "</div>";
    }

    main.innerHTML =
      headerHtml +
      '<div class="task-workspace ' + (state.companionOpen ? "" : "companion-hidden") + '">' +
      leftPane +
      '<aside class="companion-rail" id="taskCompanionRail" aria-label="Task Companion">' +
      renderCompanionRailInner("AGT-4930", true) +
      "</aside>" +
      "</div>";

    var contBtn = document.getElementById("continueReissueBtn");
    if (contBtn) contBtn.addEventListener("click", function () { showToast("Demo: Continue (reissue) mit Antwort ausgelöst"); });
    var accBtn = document.getElementById("acceptReasonBtn");
    if (accBtn) accBtn.addEventListener("click", function () { showToast("Demo: Accept with reason geöffnet"); });
    var abBtn = document.getElementById("abortRunBtn");
    if (abBtn) abBtn.addEventListener("click", function () { showToast("Demo: Run abgebrochen"); });
    main.querySelectorAll("[data-jump-tab]").forEach(function (b) {
      b.addEventListener("click", function () { state.taskViewTab = b.getAttribute("data-jump-tab"); render(); });
    });

    bindSharedTaskTabHandlers(main, "AGT-4930");
    bindSectionCtxTriggers(main, "AGT-4930");
    var railEl = document.getElementById("taskCompanionRail");
    if (railEl) bindCompanionRail(railEl, "AGT-4930", true);
  }

  // 3. Engineering / Bug Task (AGT-5127)
  function renderEngineeringTask(main) {
    var est = TASK_ESTIMATES["AGT-5127"];
    var code = TASK_CODE_DATA["AGT-5127"];

    var headerHtml = renderTaskShellHeader({
      taskId: "AGT-5127",
      typeLabel: "Bug",
      laneLabel: "Auto review",
      primaryLabel: "Überblick & Diff",
      titleHtml: "Card resource banners stay steady while a resource reloads with the same state",
      extraMetaHtml: '<span class="badge badge-success">✓ Brief check passed</span>',
      traceMetric: est.actual,
      extraActionsHtml:
        '<button type="button" class="btn btn-sm" id="usageBtn">1.06M tok · $0.74 ▾</button>' +
        '<button type="button" class="btn btn-sm" data-toggle-companion-btn="1">' + (state.companionOpen ? "Companion ausblenden" : "Companion zeigen") + "</button>" +
        '<div class="usage-popover ' + (state.usagePopoverOpen ? "open" : "") + '" id="usagePopover">' +
        '  <div style="display:flex;justify-content:space-between;margin-bottom:6px;"><strong>AGT-5127 · Usage</strong><span class="mono">$0.74</span></div>' +
        '  <div class="muted" style="font-size:12px;">Input: 40 · Cache read: 990.5k (96%) · Output: 13.3k<br>Model: Claude Opus 5.5 (medium)</div>' +
        "</div>"
    });

    var leftPane = "";
    if (state.taskViewTab === "code") {
      leftPane = renderCodeExplorerTab("AGT-5127");
    } else if (state.taskViewTab === "pipeline") {
      leftPane = renderPipelineTimelineLiveTab("AGT-5127");
    } else if (state.taskViewTab === "brief") {
      leftPane = renderBriefPromptsTab("AGT-5127");
    } else if (state.taskViewTab === "evidence") {
      leftPane = renderReviewEvidenceTab("AGT-5127");
    } else {
      leftPane =
        '<div class="task-scroll-body">' +
        bpNote("Engineering-Vorgabe: Kein „Open in VS Code“ — Code, Modulgrößen und Dependencies liegen direkt im In-Place-Tab „Code & Struktur“. Usage-Popover überlappt nichts mehr; „TASK COMPLETE“ ist dedupliziert.") +
        '  <div class="kpi-4">' +
        '    <div class="card kpi-card"><div class="kpi-label">1 · NOW</div><div class="kpi-value">Auto review</div><div class="kpi-sub">Reviewing on runner_bac5bc since 19:01</div></div>' +
        '    <div class="card kpi-card"><div class="kpi-label">2 · PIPELINE</div><div class="kpi-value">3/8 passed</div><div class="kpi-sub">Attempt 1 · Core work passed</div></div>' +
        '    <div class="card kpi-card"><div class="kpi-label">3 · PROOF &amp; DIFF</div><div class="kpi-value">' + code.files.length + ' files · +38 / -14</div><div class="kpi-sub"><button type="button" class="btn btn-sm" style="margin-top:4px;" data-jump-tab="code">Im Code-Explorer öffnen →</button></div></div>' +
        renderTaskEstimateTile("AGT-5127") +
        "  </div>" +
        '  <div class="two-col-grid">' +
        '    <div class="card panel">' +
        '      <div class="section-ctx-head"><h3 class="panel-title">Brief &amp; Proof / Diff</h3>' + sectionCtxActions("AGT-5127", "Proof & Diff") + "</div>" +
        '      <p>Keep the visible banner state steady while <code>GET /api/tasks/&lt;id&gt;/details/review</code> revalidates with the same <code>stale</code> reason.</p>' +
        '      <pre style="margin:10px 0 0;padding:10px;border-radius:6px;background:var(--studio-bg-elevated);font-size:11.5px;overflow-x:auto;">+ if (next.state === prev.state &amp;&amp; next.reason === prev.reason) {\n+   return prev; // keep steady banner during poll\n+ }</pre>' +
        "    </div>" +
        '    <div class="card panel">' +
        '      <div class="section-ctx-head"><h3 class="panel-title">Live protocol &amp; steer (deduplicated)</h3><span class="badge badge-success">TASK COMPLETE ×1</span></div>' +
        '      <div style="display:flex;flex-direction:column;gap:8px;font-size:12.5px;">' +
        '        <div style="padding:8px 10px;border-radius:6px;background:var(--studio-status-success-soft);"><strong>TASK COMPLETE</strong> · 13k tok · deduplicated trace event</div>' +
        '        <div style="padding:8px 10px;border-radius:6px;background:var(--studio-bg-elevated);"><strong>RUNNER</strong> · 3 updates collapsed</div>' +
        "      </div>" +
        "    </div>" +
        "  </div>" +
        "</div>";
    }

    main.innerHTML =
      headerHtml +
      '<div class="task-workspace ' + (state.companionOpen ? "" : "companion-hidden") + '">' +
      leftPane +
      '<aside class="companion-rail" id="taskCompanionRail" aria-label="Task Companion">' +
      renderCompanionRailInner("AGT-5127", true) +
      "</aside>" +
      "</div>";

    var uBtn = document.getElementById("usageBtn");
    if (uBtn) uBtn.addEventListener("click", function () { state.usagePopoverOpen = !state.usagePopoverOpen; render(); });
    main.querySelectorAll("[data-jump-tab]").forEach(function (b) {
      b.addEventListener("click", function () { state.taskViewTab = b.getAttribute("data-jump-tab"); render(); });
    });

    bindSharedTaskTabHandlers(main, "AGT-5127");
    bindSectionCtxTriggers(main, "AGT-5127");
    var railEl = document.getElementById("taskCompanionRail");
    if (railEl) bindCompanionRail(railEl, "AGT-5127", true);
  }

  // 4. Prototype / Visual UI Task (AGT-4937)
  function renderPrototypeTask(main) {
    var widthPx = state.protoWidth === "fit" ? "100%" : state.protoWidth + "px";
    var est = TASK_ESTIMATES["AGT-4937"];

    var headerHtml = renderTaskShellHeader({
      taskId: "AGT-4937",
      typeLabel: "Prototype",
      laneLabel: "Preparation",
      primaryLabel: "Canvas & Compare",
      titleHtml: "Private prototype: maximize every shared canvas with its context panel",
      extraMetaHtml: '<span class="badge ' + est.calibClass + '">' + escapeHtml(est.calibLabel) + "</span>",
      traceMetric: est.tokensEst + " · " + est.costEst,
      extraActionsHtml: '<button type="button" class="btn btn-sm" data-toggle-companion-btn="1">' + (state.companionOpen ? "Vollbild (Companion aus)" : "Maximize with Companion") + "</button>"
    });

    var leftPane = "";
    if (state.taskViewTab === "code") {
      leftPane = renderCodeExplorerTab("AGT-4937");
    } else if (state.taskViewTab === "pipeline") {
      leftPane = renderPipelineTimelineLiveTab("AGT-4937");
    } else if (state.taskViewTab === "brief") {
      leftPane = renderBriefPromptsTab("AGT-4937");
    } else if (state.taskViewTab === "evidence") {
      leftPane = renderReviewEvidenceTab("AGT-4937");
    } else {
      leftPane =
        '<div class="canvas-shell">' +
        '  <div class="canvas-toolbar">' +
        '    <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;">' +
        '      <span class="mono" style="font-size:12px;">vnext-prototype/task-canvas.html</span>' +
        '      <div class="seg-tabs">' +
        ["fit", "1440", "768", "390"].map(function (w) {
          return '<button type="button" class="seg-tab ' + (state.protoWidth === w ? "active" : "") + '" data-pwidth="' + w + '">' + (w === "fit" ? "Fit" : w) + "</button>";
        }).join("") +
        "      </div>" +
        "    </div>" +
        '    <div style="display:flex;align-items:center;gap:8px;">' +
        sectionCtxActions("AGT-4937", "Canvas Preview") +
        '      <button type="button" class="btn btn-sm ' + (state.protoCompare ? "btn-primary" : "") + '" id="toggleCompareBtn">Before / After Compare</button>' +
        "    </div>" +
        "  </div>" +
        '  <div class="canvas-stage" style="flex:1;">' +
        '    <div class="preview-frame" style="width:' + widthPx + ';padding:18px;">' +
        bpNote("Volle Canvas-Breite ohne horizontales Scrollen im Fit-Modus; Responsive-Schalter (1440 / 768 / 390), Before/After-Vergleich und derselbe interaktive Task-Companion rechts wie bei Concept-Tasks.") +
        (state.protoCompare
          ? '<div class="two-col-grid"><div class="card panel" style="border-color:var(--studio-status-danger-border);"><strong class="badge badge-danger">Before (Ist)</strong><p class="muted" style="margin-top:8px;">Schmale linke Spalte (730px), horizontaler Scrollbar im Fit-Modus, 45% Leerraum rechts unterhalb 1600px.</p></div><div class="card panel" style="border-color:var(--studio-status-success-border);"><strong class="badge badge-success">After (Vorgabe)</strong><p class="muted" style="margin-top:8px;">Volle Canvas-Fläche + ein-/ausblendbarer Task-Companion ohne Überlauf.</p></div></div>'
          : '<div style="padding:18px;border-radius:8px;background:var(--dossier-hero-bg);color:#fff;"><strong>Shared Canvas Preview (' + state.protoWidth.toUpperCase() + ')</strong><p style="margin:6px 0 0;opacity:0.88;">Proportionale Skalierung ohne Clipping — bereit für AGT-4937 &amp; Concept-Reader-Komponente.</p></div>') +
        "    </div>" +
        "  </div>" +
        "</div>";
    }

    main.innerHTML =
      headerHtml +
      '<div class="task-workspace ' + (state.companionOpen ? "" : "companion-hidden") + '">' +
      leftPane +
      '<aside class="companion-rail" id="taskCompanionRail" aria-label="Task Companion">' +
      renderCompanionRailInner("AGT-4937", true) +
      "</aside>" +
      "</div>";

    main.querySelectorAll("[data-pwidth]").forEach(function (b) {
      b.addEventListener("click", function () { state.protoWidth = b.getAttribute("data-pwidth"); render(); });
    });
    var cmp = document.getElementById("toggleCompareBtn");
    if (cmp) cmp.addEventListener("click", function () { state.protoCompare = !state.protoCompare; render(); });

    bindSharedTaskTabHandlers(main, "AGT-4937");
    bindSectionCtxTriggers(main, "AGT-4937");
    var railEl = document.getElementById("taskCompanionRail");
    if (railEl) bindCompanionRail(railEl, "AGT-4937", true);
  }

  // 4b. Research / Audit Task (AGT-4979)
  function renderResearchTask(main) {
    var est = TASK_ESTIMATES["AGT-4979"];
    var runData = [
      ["Layout & Header-Konsolidierung", "v1.2 · $0.48 · 4/4", "v1.3 · $0.42 · 4/4", "-12.5% · schneller"],
      ["Concept-Decision-Sync (R6)", "v1.2 · $0.52 · 2/3", "v1.3 · $0.46 · 3/3", "+1 Pass · -11.5%"],
      ["Schätz-Korridor-Kalibrierung", "v1.2 · $0.44 · 2/2", "v1.3 · $0.43 · 2/2", "stabil (-2.3%)"],
      ["Live-Chart & Protocol-Events", "v1.2 · $0.44 · 2/3", "v1.3 · $0.41 · 3/3", "+1 Pass · -6.8%"]
    ];

    var headerHtml = renderTaskShellHeader({
      taskId: "AGT-4979",
      typeLabel: "Research",
      laneLabel: "Comparison Done",
      primaryLabel: "Vergleich & Audit",
      titleHtml: "Benchmark &amp; Cost-Parity Audit: Prompt v1.2 vs. v1.3 across 12 Studio cases",
      extraMetaHtml: '<span class="badge ' + est.calibClass + '">' + escapeHtml(est.calibLabel) + "</span>",
      traceMetric: est.actual,
      extraActionsHtml: '<button type="button" class="btn btn-sm" data-toggle-companion-btn="1">' + (state.companionOpen ? "Companion ausblenden" : "Companion zeigen") + "</button>"
    });

    var leftPane = "";
    if (state.taskViewTab === "code") {
      leftPane = renderCodeExplorerTab("AGT-4979");
    } else if (state.taskViewTab === "pipeline") {
      leftPane = renderPipelineTimelineLiveTab("AGT-4979");
    } else if (state.taskViewTab === "brief") {
      leftPane = renderBriefPromptsTab("AGT-4979");
    } else if (state.taskViewTab === "evidence") {
      leftPane = renderReviewEvidenceTab("AGT-4979");
    } else {
      leftPane =
        '<div class="task-scroll-body">' +
        bpNote("Research-/Audit-Vorgabe: Kosten & Delta stehen ganz vorne ($1.72 statt $1.88, -8.5%); eigene Zustandsmaschine („Hypothesis → Comparison Run → Synthesis → Eval Verify“) ohne Code-Build-Zwang, mit vollem Zugang zu Prompts, Evidence & Live-Chart.") +
        '  <div class="kpi-4">' +
        '    <div class="card kpi-card"><div class="kpi-label">COSTS FIRST · DELTA</div><div class="kpi-value" style="color:var(--studio-status-success);">$1.72 (-8.5%)</div><div class="kpi-sub">vs. Baseline v1.2 ($1.88) · 2.15M tok</div></div>' +
        '    <div class="card kpi-card"><div class="kpi-label">EVAL PASS RATE</div><div class="kpi-value">12 / 12 PASS</div><div class="kpi-sub">Baseline v1.2 lag bei 10 / 12</div></div>' +
        '    <div class="card kpi-card"><div class="kpi-label">REPRODUCIBILITY</div><div class="kpi-value">98% Determinism</div><div class="kpi-sub">Fixierter Seed · 24 isolierte Runs</div></div>' +
        renderTaskEstimateTile("AGT-4979") +
        "  </div>" +
        '  <div class="card panel" style="margin-bottom:14px;">' +
        '    <div class="section-ctx-head"><h3 class="panel-title">Comparison Run Matrix (v1.2 vs. v1.3 · 12 Cases)</h3>' + sectionCtxActions("AGT-4979", "Comparison Matrix") + "</div>" +
        '    <table class="data-table"><thead><tr><th>Case-Gruppe</th><th>Baseline (v1.2)</th><th>Kandidat (v1.3)</th><th>Bewertung</th></tr></thead><tbody>' +
        runData.map(function (r) {
          return "<tr><td><strong>" + r[0] + "</strong></td><td class='mono muted'>" + r[1] + "</td><td class='mono'><strong>" + r[2] + "</strong></td><td><span class='badge badge-success'>" + r[3] + "</span></td></tr>";
        }).join("") +
        "    </tbody></table>" +
        "  </div>" +
        '  <div class="card panel">' +
        '    <div class="section-ctx-head"><h3 class="panel-title">Audit-Schlussfolgerung &amp; Freigabe</h3><button type="button" class="btn btn-sm btn-primary" id="promoteResearchBtn">v1.3 als Baseline pinnen</button></div>' +
        '    <p class="muted" style="margin:0;">Alle 12 Benchmark-Fälle bestanden bei 8.5 % geringeren Token-Kosten. Empfehlung: Übernahme in <code>DEC-INST-159</code> (Prompt v1.4) ohne weiteren Re-Run.</p>' +
        '    <div id="promoteResearchNote" class="subtle" style="margin-top:8px;font-size:12px;"></div>' +
        "  </div>" +
        "</div>";
    }

    main.innerHTML =
      headerHtml +
      '<div class="task-workspace ' + (state.companionOpen ? "" : "companion-hidden") + '">' +
      leftPane +
      '<aside class="companion-rail" id="taskCompanionRail" aria-label="Task Companion">' +
      renderCompanionRailInner("AGT-4979", true) +
      "</aside>" +
      "</div>";

    var promBtn = document.getElementById("promoteResearchBtn");
    if (promBtn) {
      promBtn.addEventListener("click", function () {
        var note = document.getElementById("promoteResearchNote");
        if (note) note.innerHTML = '<span class="badge badge-success">✓ v1.3 als Referenz-Baseline für DEC-INST-159 markiert (Demo)</span>';
      });
    }
    bindSharedTaskTabHandlers(main, "AGT-4979");
    bindSectionCtxTriggers(main, "AGT-4979");
    var railEl = document.getElementById("taskCompanionRail");
    if (railEl) bindCompanionRail(railEl, "AGT-4979", true);
  }

  // 4c. General / Change Task (Prompt, Docs & Policy — qualified by Steward -> Prompt Steward)
  function renderPromptTask(main) {
    var est = TASK_ESTIMATES["DEC-INST-159"];
    var headerHtml = renderTaskShellHeader({
      taskId: "DEC-INST-159",
      typeLabel: "General",
      laneLabel: "Eval Ready",
      primaryLabel: "Change & Eval",
      titleHtml: "General / Change: tighten surveyor.md (v1.4) for R3 counts &amp; In-Place code",
      extraMetaHtml: '<span class="badge ' + est.calibClass + '">' + escapeHtml(est.calibLabel) + "</span>",
      traceMetric: est.actual,
      extraActionsHtml: '<button type="button" class="btn btn-sm" data-toggle-companion-btn="1">' + (state.companionOpen ? "Companion ausblenden" : "Companion zeigen") + "</button>"
    });

    var leftPane = "";
    if (state.taskViewTab === "code") {
      leftPane = renderCodeExplorerTab("DEC-INST-159");
    } else if (state.taskViewTab === "pipeline") {
      leftPane = renderPipelineTimelineLiveTab("DEC-INST-159");
    } else if (state.taskViewTab === "brief") {
      leftPane = renderBriefPromptsTab("DEC-INST-159");
    } else if (state.taskViewTab === "evidence") {
      leftPane = renderReviewEvidenceTab("DEC-INST-159");
    } else {
      leftPane =
        '<div class="task-scroll-body">' +
        bpNote("General / Change statt separatem Prompt-Typ: Prompt-, Doku- und Policy-Änderungen laufen als generische Aufgaben mit expliziter Qualifizierung durch Mira (Steward) → Paula (Prompt Steward) → Emil (Evaluator) und eigenem State „Qualify → Draft → Eval Pass → Owner Approve“.") +
        '  <div class="kpi-4">' +
        '    <div class="card kpi-card"><div class="kpi-label">REVISION · QUALIFIZIERT</div><div class="kpi-value">v1.3 → v1.4</div><div class="kpi-sub">Mira (Steward) → Paula (Prompt Steward)</div></div>' +
        '    <div class="card kpi-card"><div class="kpi-label">EVAL SUITE (EVALUATOR)</div><div class="kpi-value" style="color:var(--studio-status-success);">12 / 12 PASS</div><div class="kpi-sub">0 Schema-Verletzungen</div></div>' +
        '    <div class="card kpi-card"><div class="kpi-label">TOKEN SAVING</div><div class="kpi-value">-8.2%</div><div class="kpi-sub">~210 tok / Lauf eingespart</div></div>' +
        renderTaskEstimateTile("DEC-INST-159") +
        "  </div>" +
        '  <div class="two-col-grid">' +
        '    <div class="card panel">' +
        '      <div class="section-ctx-head"><h3 class="panel-title">Prompt-Diff (surveyor.md)</h3>' + sectionCtxActions("DEC-INST-159", "Prompt-Diff") + "</div>" +
        '      <pre style="margin:0;padding:10px;border-radius:6px;background:var(--studio-bg-elevated);font-size:11.5px;overflow-x:auto;">- Emit free-form counts in summary prose.\n+ Read board/decision/document counts strictly from Store (R3).\n+ Never suggest external IDE jumps ("Open in VS Code"); point to In-Place Code tab.</pre>' +
        '      <div style="margin-top:10px;display:flex;gap:8px;flex-wrap:wrap;">' +
        '        <button type="button" class="btn btn-sm" data-open-prompt-editor="1">Volltext in Brief &amp; Prompts bearbeiten →</button>' +
        '        <button type="button" class="btn btn-sm btn-primary" id="publishPromptBtn">Publish &amp; Pin v1.4</button>' +
        "      </div>" +
        '      <div id="publishPromptNote" class="subtle" style="margin-top:8px;font-size:12px;"></div>' +
        "    </div>" +
        '    <div class="card panel">' +
        '      <div class="section-ctx-head"><h3 class="panel-title">Eval-Rubric Checks</h3><span class="badge badge-success">Alle grün</span></div>' +
        '      <ul style="margin:0;padding-left:18px;font-size:12.5px;display:flex;flex-direction:column;gap:6px;">' +
        '        <li><strong>R3 Count Guard:</strong> 27 Decisions / 151 Docs exakt aus State — <span class="badge badge-success">Pass</span></li>' +
        '        <li><strong>In-Place Code Policy:</strong> Keine externen IDE-Empfehlungen — <span class="badge badge-success">Pass</span></li>' +
        '        <li><strong>Frontmatter &amp; Schema:</strong> Strict JSON Schema v2 validiert — <span class="badge badge-success">Pass</span></li>' +
        '        <li><strong>Verifikation ohne Halluzination:</strong> Nur beobachtete IDs zitiert — <span class="badge badge-success">Pass</span></li>' +
        "      </ul>" +
        "    </div>" +
        "  </div>" +
        "</div>";
    }

    main.innerHTML =
      headerHtml +
      '<div class="task-workspace ' + (state.companionOpen ? "" : "companion-hidden") + '">' +
      leftPane +
      '<aside class="companion-rail" id="taskCompanionRail" aria-label="Task Companion">' +
      renderCompanionRailInner("DEC-INST-159", true) +
      "</aside>" +
      "</div>";

    var edBtn = main.querySelector("[data-open-prompt-editor]");
    if (edBtn) {
      edBtn.addEventListener("click", function () {
        state.taskViewTab = "brief";
        state.briefSubTab = "prompt";
        state.editingPrompt = true;
        render();
      });
    }
    var pubBtn = document.getElementById("publishPromptBtn");
    if (pubBtn) {
      pubBtn.addEventListener("click", function () {
        var note = document.getElementById("publishPromptNote");
        if (note) note.innerHTML = '<span class="badge badge-success">✓ surveyor.md v1.4 gepinnt &amp; für neue Runs aktiviert (Demo)</span>';
      });
    }
    bindSharedTaskTabHandlers(main, "DEC-INST-159");
    bindSectionCtxTriggers(main, "DEC-INST-159");
    var railEl = document.getElementById("taskCompanionRail");
    if (railEl) bindCompanionRail(railEl, "DEC-INST-159", true);
  }

  // 4d. Ops / Infrastructure / Intervention Task (AGT-4852)
  function renderOpsTask(main) {
    var est = TASK_ESTIMATES["AGT-4852"];
    var hosts = [
      ["runner_bac5bc", "slot-2", "14m stale · PID 48120", "18% / 2.1 GB", "badge-danger"],
      ["runner_72fa11", "slot-1", "healthy · idle", "6% / 0.9 GB", "badge-success"],
      ["scheduler-watchdog", "daemon", "listening · 15s tick", "2% / 0.3 GB", "badge-info"]
    ];

    var headerHtml = renderTaskShellHeader({
      taskId: "AGT-4852",
      typeLabel: "Ops",
      laneLabel: "Escalated",
      primaryLabel: "Unblock & Runbook",
      titleHtml: "Reclaim orphaned Auto-Review Lease on runner_bac5bc &amp; harden watchdog heartbeat",
      extraMetaHtml: '<span class="badge ' + est.calibClass + '">' + escapeHtml(est.calibLabel) + "</span>",
      traceMetric: est.tokensEst,
      extraActionsHtml: '<button type="button" class="btn btn-sm" data-toggle-companion-btn="1">' + (state.companionOpen ? "Companion ausblenden" : "Companion zeigen") + "</button>"
    });

    var leftPane = "";
    if (state.taskViewTab === "code") {
      leftPane = renderCodeExplorerTab("AGT-4852");
    } else if (state.taskViewTab === "pipeline") {
      leftPane = renderPipelineTimelineLiveTab("AGT-4852");
    } else if (state.taskViewTab === "brief") {
      leftPane = renderBriefPromptsTab("AGT-4852");
    } else if (state.taskViewTab === "evidence") {
      leftPane = renderReviewEvidenceTab("AGT-4852");
    } else {
      leftPane =
        '<div class="task-scroll-body">' +
        bpNote("Ops/Infra-Vorgabe: Eigene Zustandsmaschine („Alert → Pre-Check → Runbook / Fix → Health Verify“) plus Querschnitts-Overlay „Escalated“. Zeigt Lease-Diagnose, Pre-Checks & Runner-Slots direkt im Primary-View sowie volle Tabs für Timeline, Logs & Scripts.") +
        '  <div class="escalation-hero" style="margin-bottom:14px;">' +
        '    <div class="esc-hero-main">' +
        '      <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;"><span class="badge badge-danger">OPS ESCALATION</span><strong>Stale Worker-Lease blockiert 1 Auto-Review-Slot</strong></div>' +
        '      <p style="margin:6px 0 0;font-size:12.5px;"><strong>Operator-Hinweis:</strong> Lease für <code>runner_bac5bc / slot-2</code> (PID 48120) hat seit 14 Min keinen Heartbeat geliefert. Vor Force-Reclaim bitte sicherstellen, dass kein Schreibvorgang im Worktree aktiv ist.</p>' +
        "    </div>" +
        '    <div class="esc-hero-actions">' +
        '      <button type="button" class="btn btn-sm btn-primary" id="runOpsRunbookBtn">Pre-Check &amp; Lease freigeben</button>' +
        '      <button type="button" class="btn btn-sm" id="opsAskCompanionBtn">Watchdog im Companion klären</button>' +
        "    </div>" +
        "  </div>" +
        '  <div id="opsRunbookStatus" style="margin-bottom:12px;"></div>' +
        '  <div class="kpi-4">' +
        '    <div class="card kpi-card"><div class="kpi-label">STALE LEASE AGE</div><div class="kpi-value" style="color:var(--studio-status-danger);">14m stale</div><div class="kpi-sub">PID 48120 · letzter Ping 19:01</div></div>' +
        '    <div class="card kpi-card"><div class="kpi-label">PRE-CHECKS</div><div class="kpi-value">3 / 3 OK</div><div class="kpi-sub">Keine offenen Git-Locks</div></div>' +
        '    <div class="card kpi-card"><div class="kpi-label">FREE SLOTS</div><div class="kpi-value">1 / 2 aktiv</div><div class="kpi-sub">runner_72fa11 frei</div></div>' +
        renderTaskEstimateTile("AGT-4852") +
        "  </div>" +
        '  <div class="card panel">' +
        '    <div class="section-ctx-head"><h3 class="panel-title">Host &amp; Runner Slot Health</h3>' + sectionCtxActions("AGT-4852", "Runner Health") + "</div>" +
        '    <table class="data-table"><thead><tr><th>Runner / Host</th><th>Slot</th><th>Lease Status</th><th>CPU / RAM</th></tr></thead><tbody>' +
        hosts.map(function (h) {
          return '<tr><td class="mono"><strong>' + h[0] + '</strong></td><td class="mono">' + h[1] + '</td><td><span class="badge ' + h[4] + '">' + h[2] + '</span></td><td class="mono muted">' + h[3] + "</td></tr>";
        }).join("") +
        "    </tbody></table>" +
        "  </div>" +
        "</div>";
    }

    main.innerHTML =
      headerHtml +
      '<div class="task-workspace ' + (state.companionOpen ? "" : "companion-hidden") + '">' +
      leftPane +
      '<aside class="companion-rail" id="taskCompanionRail" aria-label="Task Companion">' +
      renderCompanionRailInner("AGT-4852", true) +
      "</aside>" +
      "</div>";

    var rbBtn = document.getElementById("runOpsRunbookBtn");
    if (rbBtn) {
      rbBtn.addEventListener("click", function () {
        var st = document.getElementById("opsRunbookStatus");
        if (st) st.innerHTML = '<div class="card" style="padding:10px 12px;border-color:var(--studio-status-success-border);background:var(--studio-status-success-soft);font-size:12.5px;"><strong>✓ Runbook ausgeführt (Demo):</strong> PID 48120 sauber beendet, Worktree-Lock geprüft (0 Dirty Files), <code>slot-2</code> auf <code>runner_bac5bc</code> wieder freigegeben.</div>';
      });
    }
    var askBtn = document.getElementById("opsAskCompanionBtn");
    if (askBtn) {
      askBtn.addEventListener("click", function () {
        state.companionOpen = true;
        state.companionTab = "sessions";
        render();
      });
    }
    bindSharedTaskTabHandlers(main, "AGT-4852");
    bindSectionCtxTriggers(main, "AGT-4852");
    var railEl = document.getElementById("taskCompanionRail");
    if (railEl) bindCompanionRail(railEl, "AGT-4852", true);
  }

  // 5. Overview (Calm Studio Control Room)
  function renderOverview(main) {
    var filterDefs = [
      { id: "all", label: "Alle (6 Fokus)" },
      { id: "needs_you", label: "Needs you (27)" },
      { id: "active", label: "Aktiv / Live" },
      { id: "code", label: "Code & Ops" },
      { id: "non_code", label: "Nicht-Code (Concept/Research/Prompt)" }
    ];

    var triage = OVERVIEW_TRIAGE.filter(function (item) {
      if (state.overviewFilter === "all") return true;
      if (state.overviewFilter === "needs_you") return item.lane !== "Auto review";
      if (state.overviewFilter === "active") return item.lane === "Auto review" || item.id === "AGT-4852";
      if (state.overviewFilter === "code") return item.type === "Bug" || item.type === "Prototype" || item.type === "Ops";
      if (state.overviewFilter === "non_code") return item.type === "Concept" || item.type === "Research" || item.type === "Prompt";
      return true;
    });

    var visibleProjects = state.overviewShowAllProjects ? OVERVIEW_PROJECTS : OVERVIEW_PROJECTS.slice(0, 5);

    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Overview</h1><span class="page-subtitle">10 Projekte · 107 offene Karten · 27 Needs you (R3)</span></div>' +
      '  <div class="page-header-actions">' +
      '    <div class="seg-tabs">' +
      filterDefs.map(function (f) {
        return '<button type="button" class="seg-tab ' + (state.overviewFilter === f.id ? "active" : "") + '" data-ov-filter="' + f.id + '">' + escapeHtml(f.label) + "</button>";
      }).join("") +
      "    </div>" +
      '    <a href="#operations" class="btn btn-sm">Operator-Szenarien (6)</a>' +
      '    <a href="#decisions" class="btn btn-sm btn-primary">Decide 27 →</a>' +
      "  </div>" +
      "</div>" +
      bpNote("Ruhiger Control-Room statt leerer 2-Karten-Ansicht: 4 überschneidungsfreie KPIs, priorisierte Triage über alle 6 Task-Typen, Pipeline + Portfolio auf links sowie Live-Fleet, Operator-Interventionen und Quota-Bars auf rechts.") +
      '<div class="kpi-4">' +
      '  <a href="#decisions" class="card kpi-card" style="color:inherit;"><div class="kpi-label">1 · NEEDS YOU TOTAL (R3)</div><div class="kpi-value" style="color:var(--studio-status-warning);">27</div><div class="kpi-sub">12 Escalated · 15 Human review</div></a>' +
      '  <a href="#operations" class="card kpi-card" style="color:inherit;"><div class="kpi-label">2 · ACTIVE FLEET &amp; HEALTH</div><div class="kpi-value">1 / 28 Slots</div><div class="kpi-sub">AGT-5127 aktiv · <span style="color:var(--studio-status-danger);">1 Stale Lease (AGT-4852)</span></div></a>' +
      '  <a href="#insights" class="card kpi-card" style="color:inherit;"><div class="kpi-label">3 · 7D SPEND &amp; KALIBRIERUNG</div><div class="kpi-value" style="color:var(--studio-status-success);">$412 · 81%</div><div class="kpi-sub">280 / 344 Karten im P50–P80 Korridor</div></a>' +
      '  <a href="#board" class="card kpi-card" style="color:inherit;"><div class="kpi-label">4 · OPEN PIPELINE</div><div class="kpi-value">107 Cards</div><div class="kpi-sub">Plan 79 · Run 1 · Decide 27 · 6 Task-Typen</div></a>' +
      "</div>" +
      '<div class="overview-grid">' +
      '  <div class="ov-stack">' +
      '    <div class="card">' +
      '      <div class="panel-head" style="padding:12px 14px 10px;margin:0;"><div><h3 class="panel-title">Needs you right now · Triage nach Dringlichkeit</h3><div class="subtle" style="font-size:11.5px;">Zeigt konkrete Entscheidungen, Kosten-Korridore &amp; direkten Eingriff statt abstrakter Zähler</div></div><a href="#decisions" class="btn btn-sm">Alle 27 öffnen →</a></div>' +
      '      <div class="ov-triage-list">' +
      triage.map(function (t) {
        return (
          '<div class="ov-triage-row">' +
          '  <div style="min-width:0;flex:1;">' +
          '    <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;margin-bottom:3px;">' +
          '      <a href="' + t.route + '" class="mono"><strong>' + t.id + "</strong></a>" +
          typeBadge(t.type) +
          '<span class="badge ' + t.badgeCls + '">' + escapeHtml(t.lane) + "</span>" +
          '      <span class="subtle mono" style="font-size:11px;">' + escapeHtml(t.corridor) + " · " + escapeHtml(t.age) + "</span>" +
          "    </div>" +
          '    <div style="font-size:12.5px;color:var(--studio-fg-default);">' + escapeHtml(t.reason) + "</div>" +
          "  </div>" +
          '  <div style="display:flex;gap:6px;flex-shrink:0;">' +
          '    <button type="button" class="btn btn-sm" data-open-scenario="' + t.scenarioId + '">' + escapeHtml(t.scenarioId) + "</button>" +
          '    <a href="' + t.route + '" class="btn btn-sm btn-primary">' + escapeHtml(t.cta) + " →</a>" +
          "  </div>" +
          "</div>"
        );
      }).join("") +
      "      </div>" +
      "    </div>" +
      '    <div class="card panel">' +
      '      <div class="panel-head"><h3 class="panel-title">Pipeline (107 offen) &amp; Verteilung über 6 Task-Typen</h3><a href="#board" class="btn btn-sm">Zum Taskboard →</a></div>' +
      '      <div class="open-bar-track">' +
      '        <div class="bar-backlog" style="width:60%" title="Backlog 64"></div>' +
      '        <div class="bar-prep" style="width:5%" title="Preparation 5"></div>' +
      '        <div class="bar-ready" style="width:9%" title="Ready 10"></div>' +
      '        <div class="bar-run" style="width:1%" title="Auto review 1"></div>' +
      '        <div class="bar-escalated" style="width:11%" title="Escalated 12"></div>' +
      '        <div class="bar-review" style="width:14%" title="Human review 15"></div>' +
      "      </div>" +
      '      <div class="muted" style="font-size:12px;">Backlog 64 · Preparation 5 · Ready 10 · Auto review 1 · Escalated 12 · Human review 15</div>' +
      '      <div class="ov-type-grid">' +
      OVERVIEW_TASK_TYPES.map(function (tt) {
        return (
          '<a href="' + tt.route + '" class="ov-type-tile">' +
          '  <span class="badge ' + tt.badge + '" style="align-self:flex-start;">' + escapeHtml(tt.type) + "</span>" +
          '  <strong style="font-size:17px;margin-top:2px;">' + tt.open + ' <span class="subtle" style="font-size:11px;font-weight:500;">offen</span></strong>' +
          '  <span class="subtle" style="font-size:11px;">' + tt.needs + " Needs you · " + escapeHtml(tt.mode) + "</span>" +
          '  <span class="mono" style="font-size:10.5px;color:var(--studio-accent);">' + tt.ex + " ↗</span>" +
          "</a>"
        );
      }).join("") +
      "      </div>" +
      "    </div>" +
      '    <div class="card panel">' +
      '      <div class="panel-head"><h3 class="panel-title">Projekte-Portfolio (10 Projekte · Summe 107 / 27)</h3><button type="button" class="btn btn-sm" id="toggleAllProjectsBtn">' + (state.overviewShowAllProjects ? "Top 5 zeigen" : "Alle 10 Projekte") + "</button></div>" +
      '      <table class="data-table"><thead><tr><th>Projekt</th><th>Offen</th><th>Needs you</th><th>Health</th><th>7d Spend</th><th>Aktueller Schwerpunkt</th></tr></thead><tbody>' +
      visibleProjects.map(function (p) {
        return '<tr><td><strong>' + escapeHtml(p.name) + '</strong></td><td class="mono">' + p.open + '</td><td class="mono"><strong>' + p.needs + '</strong></td><td><span class="badge ' + p.hCls + '">' + escapeHtml(p.health) + '</span></td><td class="mono muted">' + escapeHtml(p.spend) + '</td><td class="muted" style="font-size:12px;">' + escapeHtml(p.focus) + "</td></tr>";
      }).join("") +
      "      </tbody></table>" +
      "    </div>" +
      "  </div>" +
      '  <div class="ov-stack">' +
      '    <div class="card panel">' +
      '      <div class="panel-head"><h3 class="panel-title">Live Fleet &amp; Runner Health</h3><a href="#operations" class="btn btn-sm">Fleet öffnen →</a></div>' +
      '      <div style="display:flex;flex-direction:column;gap:8px;">' +
      '        <div class="ov-fleet-item" style="border-color:var(--studio-status-blue-border);">' +
      '          <div style="display:flex;justify-content:space-between;align-items:center;"><strong>AGT-5127 · Auto review</strong><span class="badge badge-info">Live · 42s</span></div>' +
      '          <div class="muted" style="font-size:11.5px;margin-top:3px;">runner_bac5bc/slot-1 · Build 14/14 Pass · 1.06M tok ($0.74)</div>' +
      '          <div style="margin-top:6px;"><a href="#task/AGT-5127" class="btn btn-sm">Steer &amp; Gantt öffnen →</a></div>' +
      "        </div>" +
      '        <div class="ov-fleet-item" style="border-color:var(--studio-status-danger-border);background:var(--studio-status-danger-soft);">' +
      '          <div style="display:flex;justify-content:space-between;align-items:center;"><strong>AGT-4852 · Stale Worker-Lease</strong><span class="badge badge-danger">14m stale</span></div>' +
      '          <div style="font-size:11.5px;margin-top:3px;">runner_bac5bc/slot-2 (PID 48120) · 0 dirty git locks · Standby bereit</div>' +
      '          <div style="margin-top:6px;display:flex;gap:6px;"><button type="button" class="btn btn-sm btn-primary" data-open-scenario="SC-2">Runbook SC-2 prüfen →</button><a href="#task/AGT-4852" class="btn btn-sm">Karte</a></div>' +
      "        </div>" +
      '        <div class="ov-fleet-item">' +
      '          <div style="display:flex;justify-content:space-between;align-items:center;"><strong>Standby &amp; Watchdog</strong><span class="badge badge-success">17 Slots frei</span></div>' +
      '          <div class="muted" style="font-size:11.5px;margin-top:3px;">runner_72fa11 (idle) · scheduler-watchdog 15s tick</div>' +
      "        </div>" +
      "      </div>" +
      "    </div>" +
      '    <div class="card panel">' +
      '      <div class="panel-head"><h3 class="panel-title">Operator-Interventionen bereit</h3><a href="#operations" class="btn btn-sm">Alle 6 Szenarien →</a></div>' +
      '      <div style="display:flex;flex-direction:column;gap:8px;font-size:12px;">' +
      '        <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;"><div><strong>SC-1 · Quota-Umverteilung</strong><div class="subtle">Claude 9a2c11 (74%) → Codex d7bc8b (14%)</div></div><button type="button" class="btn btn-sm" data-open-scenario="SC-1">Szenario →</button></div>' +
      '        <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;"><div><strong>SC-2 · Lease-Reclaim (AGT-4852)</strong><div class="subtle">slot-2 freigeben &amp; auf Standby fortsetzen</div></div><button type="button" class="btn btn-sm" data-open-scenario="SC-2">Szenario →</button></div>' +
      '        <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;"><div><strong>SC-6 · Prompt Rollout (v1.4)</strong><div class="subtle">12/12 Eval Pass · -8.5 % Token-Bedarf</div></div><button type="button" class="btn btn-sm" data-open-scenario="SC-6">Szenario →</button></div>' +
      "      </div>" +
      "    </div>" +
      '    <div class="card panel">' +
      '      <div class="panel-head"><h3 class="panel-title">Provider Capacity · Quota Windows</h3><a href="#task/AGT-5114" class="btn btn-sm">Konzept AGT-5114</a></div>' +
      '      <div style="display:flex;flex-direction:column;gap:10px;font-size:12px;">' +
      OVERVIEW_QUOTAS.map(function (q) {
        return (
          '<div class="ov-quota-row">' +
          '  <div style="display:flex;justify-content:space-between;align-items:center;"><span><strong>' + escapeHtml(q.acc) + '</strong> (' + escapeHtml(q.win) + ')</span><span class="mono ' + (q.warn ? "" : "muted") + '">' + q.pct + '% · Reset ' + escapeHtml(q.reset) + "</span></div>" +
          '  <div class="ov-quota-track"><div class="ov-quota-fill ' + (q.warn ? "warn" : (q.pct < 20 ? "ok" : "")) + '" style="width:' + q.pct + '%;"></div></div>' +
          '  <div class="subtle" style="font-size:11px;">' + escapeHtml(q.note) + "</div>" +
          "</div>"
        );
      }).join("") +
      "      </div>" +
      "    </div>" +
      '    <div class="card panel">' +
      '      <div class="panel-head"><h3 class="panel-title">Letzte Aktivität</h3><span class="badge badge-neutral">Live Feed</span></div>' +
      OVERVIEW_ACTIVITY.map(function (a) {
        return '<div class="ov-activity-item"><a href="' + a.route + '" style="color:inherit;flex:1;">' + escapeHtml(a.text) + '</a><span class="subtle mono" style="flex-shrink:0;">' + escapeHtml(a.time) + "</span></div>";
      }).join("") +
      "    </div>" +
      "  </div>" +
      "</div>";

    main.querySelectorAll("[data-ov-filter]").forEach(function (b) {
      b.addEventListener("click", function () {
        state.overviewFilter = b.getAttribute("data-ov-filter");
        render();
      });
    });
    var pBtn = document.getElementById("toggleAllProjectsBtn");
    if (pBtn) {
      pBtn.addEventListener("click", function () {
        state.overviewShowAllProjects = !state.overviewShowAllProjects;
        render();
      });
    }
    main.querySelectorAll("[data-open-scenario]").forEach(function (b) {
      b.addEventListener("click", function () {
        state.opsGroup = "scenarios";
        state.opsActiveScenario = b.getAttribute("data-open-scenario");
        location.hash = "#operations";
      });
    });
  }

  // 6. Taskboard (Board <-> List + Type filter + Collapsible Integrated)
  function renderBoard(main) {
    var types = ["All", "Concept", "Feature", "Bug", "Prototype"];
    var filtered = BOARD_CARDS.filter(function (c) {
      return state.boardTypeFilter === "All" || c.type === state.boardTypeFilter;
    });

    var toolbar =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Taskboard</h1><span class="badge badge-neutral">107 open = Plan 79 + Run 1 + Decide 27</span></div>' +
      '  <div class="page-header-actions">' +
      '    <div class="seg-tabs">' +
      '      <button type="button" class="seg-tab ' + (state.boardMode === "board" ? "active" : "") + '" data-bmode="board">Board</button>' +
      '      <button type="button" class="seg-tab ' + (state.boardMode === "list" ? "active" : "") + '" data-bmode="list">List</button>' +
      "    </div>" +
      "  </div>" +
      "</div>" +
      '<div class="board-toolbar">' +
      '  <div style="display:flex;gap:6px;flex-wrap:wrap;">' +
      types.map(function (t) {
        return '<button type="button" class="btn btn-sm ' + (state.boardTypeFilter === t ? "btn-primary" : "") + '" data-btype="' + t + '">' + t + "</button>";
      }).join("") +
      "  </div>" +
      '  <span class="subtle" style="font-size:12px;">Kompakter 2-Zeilen-Header (~72px statt 170px) · List-View zeigt Typ-Badges &amp; Tags</span>' +
      "</div>" +
      bpNote("Taskboard-Vorgabe: Funktionierender Board ↔ List-Switch, Typ-Filter, einklappbare „Integrated“-Spalte ohne doppelte Karten und Typ-Badges + Tags auch in der Tabellenansicht.");

    if (state.boardMode === "list") {
      main.innerHTML =
        toolbar +
        '<div class="card" style="overflow-x:auto;">' +
        '<table class="data-table">' +
        "<thead><tr><th>Key</th><th>Type</th><th>Title</th><th>Lane</th><th>Tags</th><th>Komplexität &amp; Modell</th></tr></thead>" +
        "<tbody>" +
        filtered.map(function (c) {
          var href = TASK_LIFECYCLES[c.id] ? "#task/" + c.id : "#task/AGT-5114";
          return (
            '<tr><td><a href="' + href + '" class="mono"><strong>' + c.id + "</strong></a></td>" +
            "<td>" + typeBadge(c.type) + "</td>" +
            '<td><a href="' + href + '" style="color:var(--studio-fg-strong);font-weight:500;">' + escapeHtml(c.title) + "</a></td>" +
            "<td>" + laneBadge(c.lane) + "</td>" +
            '<td>' + c.tags.map(function (tg) { return '<span class="badge badge-neutral" style="margin-right:4px;">' + escapeHtml(tg) + "</span>"; }).join("") + "</td>" +
            '<td><span class="badge badge-blue">' + c.complexity + "</span> " + escapeHtml(c.tokensBand) + ' <div class="subtle" style="font-size:11px;">' + escapeHtml(c.model) + "</div></td></tr>"
          );
        }).join("") +
        "</tbody></table></div>";
    } else {
      var cols = [
        { key: "plan", title: "PLAN · 79", cards: filtered.filter(function (c) { return c.col === "plan"; }) },
        { key: "run", title: "RUN · 1", cards: filtered.filter(function (c) { return c.col === "run"; }) },
        { key: "decide", title: "DECIDE · 27", cards: filtered.filter(function (c) { return c.col === "decide"; }) },
        { key: "delivery", title: "DELIVERY · Integrated (1171)", cards: filtered.filter(function (c) { return c.col === "delivery"; }) }
      ];

      main.innerHTML =
        toolbar +
        '<div class="board-columns">' +
        cols.map(function (col) {
          var isDelivery = col.key === "delivery";
          return (
            '<div class="board-col">' +
            '  <div class="board-col-head"><span>' + col.title + "</span>" +
            (isDelivery
              ? '<button type="button" class="btn btn-sm" id="toggleIntegratedBtn">' + (state.integratedExpanded ? "Einklappen" : "Aufklappen") + "</button>"
              : "") +
            "</div>" +
            (isDelivery && !state.integratedExpanded
              ? '<div class="muted" style="font-size:12px;padding:6px 4px;">Kompakt eingeklappt (2 aktuelle Releases, ohne doppelte Accepted-Karten). Klick zum Aufklappen.</div>'
              : col.cards.map(function (c) {
                  var href = TASK_LIFECYCLES[c.id] ? "#task/" + c.id : "#task/AGT-5114";
                  return (
                    '<a href="' + href + '" class="board-card">' +
                    '  <div class="board-card-top"><span class="mono" style="font-size:11.5px;font-weight:700;">' + c.id + "</span>" + typeBadge(c.type) + "</div>" +
                    '  <div class="board-card-title">' + escapeHtml(c.title) + "</div>" +
                    '  <div style="display:flex;align-items:center;justify-content:space-between;gap:4px;flex-wrap:wrap;">' + laneBadge(c.lane) + '<span class="subtle" style="font-size:11px;"><strong>' + c.complexity + "</strong> · " + escapeHtml(c.tokensBand) + " · " + escapeHtml(c.model) + "</span></div>" +
                    "</a>"
                  );
                }).join("")) +
            "</div>"
          );
        }).join("") +
        "</div>";
    }

    main.querySelectorAll("[data-bmode]").forEach(function (b) {
      b.addEventListener("click", function () { state.boardMode = b.getAttribute("data-bmode"); render(); });
    });
    main.querySelectorAll("[data-btype]").forEach(function (b) {
      b.addEventListener("click", function () { state.boardTypeFilter = b.getAttribute("data-btype"); render(); });
    });
    var intBtn = document.getElementById("toggleIntegratedBtn");
    if (intBtn) intBtn.addEventListener("click", function () { state.integratedExpanded = !state.integratedExpanded; render(); });
  }

  // 7. Decisions (4174-Grade Master-Detail Split | Table Cockpit + Team Attribution)
  function renderDecisionsPage(main) {
    var filters = [
      { id: "All", label: "All (27)" },
      { id: "Escalated", label: "Escalated (12)" },
      { id: "Human review", label: "Human review (15)" },
      { id: "Concept review", label: "Concept review" },
      { id: "Missing input", label: "Missing input" },
      { id: "Host environment", label: "Host environment" },
      { id: "General / Change", label: "General / Change" }
    ];

    var teamRoles = ["All"];
    DECISIONS_ITEMS.forEach(function (d) {
      if (d.team && d.team.author && teamRoles.indexOf(d.team.author) === -1) teamRoles.push(d.team.author);
    });

    var qSearch = (state.decisionSearch || "").trim().toLowerCase();
    var filtered = DECISIONS_ITEMS.filter(function (d) {
      if (state.decisionFilter !== "All" && d.group !== state.decisionFilter && d.category !== state.decisionFilter) return false;
      if (state.decisionTeamFilter !== "All" && (!d.team || d.team.author !== state.decisionTeamFilter)) return false;
      if (qSearch) {
        var teamTxt = d.team ? [d.team.qualifiedBy, d.team.author, d.team.reviewer, d.team.waitingOn].map(function (mid) {
          var mm = getTeamMember(mid);
          return mm.name + " " + mm.role;
        }).join(" ") : "";
        var hay = (d.id + " " + d.title + " " + d.category + " " + d.model + " " + teamTxt).toLowerCase();
        if (hay.indexOf(qSearch) === -1) return false;
      }
      return true;
    });

    var sorted = filtered.slice().sort(function (a, b) {
      if (state.decisionOrder === "age") return (b.waitHours || 0) - (a.waitHours || 0);
      if (state.decisionOrder === "cost") return (b.costNum || 0) - (a.costNum || 0);
      if (state.decisionOrder === "team") {
        var na = a.team && a.team.author ? getTeamMember(a.team.author).name : "";
        var nb = b.team && b.team.author ? getTeamMember(b.team.author).name : "";
        return na.localeCompare(nb);
      }
      return 0;
    });

    var selected = sorted.filter(function (d) { return d.id === state.decisionSelectedId; })[0] || sorted[0] || DECISIONS_ITEMS[0];
    if (selected) state.decisionSelectedId = selected.id;

    var est = selected ? (TASK_ESTIMATES[selected.id] || TASK_ESTIMATES["AGT-5127"]) : null;
    var tokSplit = est && est.tokSplit ? est.tokSplit : { inTok: "48k", outTok: "12k", cacheTok: "840k", cachePct: 92, inPct: 6, outPct: 2 };
    var confCount = confirmedCount();
    var isConcept = selected && selected.id === "AGT-5114";
    var curQ = CONCEPT_QUESTIONS[state.decisionConceptQIdx] || CONCEPT_QUESTIONS[0];

    var groupKey = state.decisionOrder === "team" ? "team" : "cause";
    var groupsMap = {};
    var groupOrder = [];
    sorted.forEach(function (d) {
      var gName = groupKey === "team"
        ? ("Team · " + (d.team && d.team.author ? formatTeamLabel(d.team.author) : "Unassigned"))
        : d.category;
      if (!groupsMap[gName]) {
        groupsMap[gName] = [];
        groupOrder.push(gName);
      }
      groupsMap[gName].push(d);
    });

    function renderSelectedDetailHtml(sel) {
      if (!sel) return '<div class="card panel">Keine Entscheidung passt zum aktuellen Filter.</div>';
      var t = sel.team || { qualifiedBy: "mira", author: "theo", reviewer: "clara", waitingOn: "robert_owner", handoffNext: "Nächster Lauf" };
      var mAuthor = getTeamMember(t.author);
      var authorLabel = formatTeamLabel(t.author);
      var isRes = !!state.decisionResolvedById[sel.id];
      var curChoice = isConcept
        ? state.conceptDecisions[curQ.id].choice
        : (state.decisionChoiceById[sel.id] || (sel.options && sel.options[0] ? sel.options[0].key : "A"));
      var curNote = state.decisionNoteById[sel.id] || "";

      var tabBody = "";
      if (state.decisionDetailTab === "evidence") {
        tabBody =
          '<div class="dec-detail-body">' +
          '  <div class="two-col-grid">' +
          '    <div class="card panel" style="box-shadow:none;">' +
          '      <div class="dec-eyebrow" style="margin-bottom:6px;">Evidenz &amp; Quality Gates</div>' +
          '      <div style="font-weight:600;margin-bottom:4px;">' + escapeHtml(sel.evidenceSummary) + "</div>" +
          '      <div class="muted" style="font-size:12px;">Pipeline-Stand: <strong>' + escapeHtml(sel.pipelineSummary) + "</strong></div>" +
          "    </div>" +
          '    <div class="card panel" style="box-shadow:none;">' +
          '      <div class="dec-eyebrow" style="margin-bottom:6px;">Technischer Runner-Kontext</div>' +
          '      <code class="dec-tech-code" style="margin-top:0;">' + escapeHtml(sel.longDetail) + "</code>" +
          "    </div>" +
          "  </div>" +
          "</div>";
      } else if (state.decisionDetailTab === "work") {
        tabBody =
          '<div class="dec-detail-body">' +
          '  <div class="dec-eyebrow">' + (isConcept ? "Geplante Umsetzung · 10 Tasks (QD-1..QD-10)" : "Abhängige & verknüpfte Arbeit") + "</div>" +
          (isConcept
            ? '<table class="data-table"><thead><tr><th>Task</th><th>Scope</th><th>Komplexität</th><th>Token &amp; Kosten</th><th>Team-Rolle / Modell</th></tr></thead><tbody>' +
              CONCEPT_SLICES.map(function (s) {
                return '<tr><td class="mono"><strong>' + s.id + "</strong></td><td>" + escapeHtml(s.title) + '</td><td><span class="badge badge-neutral">' + s.complexity + '</span></td><td class="mono">' + escapeHtml(s.tokensBand) + ' · ' + escapeHtml(s.costBand) + '</td><td class="muted">' + escapeHtml(s.model) + "</td></tr>";
              }).join("") +
              "</tbody></table>"
            : '<div style="display:flex;flex-direction:column;gap:8px;">' +
              (sel.relatedWork || []).map(function (rw) {
                return '<div style="display:flex;justify-content:space-between;align-items:center;padding:8px 10px;border-radius:6px;background:var(--studio-bg-elevated);border:1px solid var(--studio-border-subtle);"><span class="mono"><strong>' + escapeHtml(rw.id) + "</strong> · " + escapeHtml(rw.label) + '</span><span class="badge badge-neutral">' + escapeHtml(rw.status) + "</span></div>";
              }).join("") +
              "</div>") +
          "</div>";
      } else if (state.decisionDetailTab === "cost") {
        tabBody =
          '<div class="dec-detail-body">' +
          '  <div class="card panel" style="box-shadow:none;">' +
          '    <div class="panel-head"><h4 class="panel-title">Token-Split · In / Out / Cache Ratio</h4><span class="badge badge-success">Cache Ratio: ' + tokSplit.cachePct + "%</span></div>" +
          '    <div class="tok-split-bar"><div class="tok-seg-cache" style="width:' + tokSplit.cachePct + '%;"></div><div class="tok-seg-in" style="width:' + tokSplit.inPct + '%;"></div><div class="tok-seg-out" style="width:' + tokSplit.outPct + '%;"></div></div>' +
          '    <div class="tok-split-legend"><span><strong class="mono">' + escapeHtml(tokSplit.inTok) + "</strong> Input (" + tokSplit.inPct + '%)</span><span><strong class="mono">' + escapeHtml(tokSplit.outTok) + "</strong> Output (" + tokSplit.outPct + '%)</span><span><strong class="mono">' + escapeHtml(tokSplit.cacheTok) + "</strong> Cache Read (<strong>" + tokSplit.cachePct + "%</strong>)</span></div>" +
          "  </div>" +
          (est && est.trace ? renderTraceStepsBox(est.trace, "Modell-Entscheidungsweg · " + sel.id + " (" + sel.model + ")") : "") +
          "</div>";
      } else if (isConcept) {
        var qState = state.conceptDecisions[curQ.id];
        tabBody =
          '<div class="dec-detail-body">' +
          '  <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;flex-wrap:wrap;">' +
          '    <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;"><strong>Dossier-Fragen</strong><button type="button" class="btn btn-sm" id="decCompareAllBtn">Compare all (Tabelle)</button></div>' +
          '    <span class="subtle" style="font-size:11.5px;">' + (CONCEPT_QUESTIONS.length - confCount) + " offen · " + sel.plannedCount + " geplante Tasks</span>" +
          "  </div>" +
          '  <div class="dec-q-stepper">' +
          CONCEPT_QUESTIONS.map(function (cq, i) {
            var cSt = state.conceptDecisions[cq.id];
            return '<button type="button" class="dec-q-step ' + (i === state.decisionConceptQIdx ? "active" : (cSt.confirmed ? "done" : "")) + '" data-dec-qstep="' + i + '">D' + (i + 1) + (cSt.confirmed ? " ✓" : "") + "</button>";
          }).join("") +
          "  </div>" +
          '  <div>' +
          '    <div style="font-weight:700;font-size:14px;color:var(--studio-fg-strong);margin-bottom:4px;">' + escapeHtml(curQ.id + " · " + curQ.title) + "</div>" +
          '    <div class="subtle" style="font-size:11.5px;">Synchronisiert mit Concept-Reader <code>AGT-W3502</code> · <a href="#task/AGT-5114">Vollständigen Report lesen →</a></div>' +
          "  </div>" +
          '  <div>' +
          curQ.options.map(function (opt) {
            var isSel = qState.choice === opt.key;
            var isRec = curQ.recommended === opt.key;
            return (
              '<label class="dec-radio-row ' + (isSel ? "selected" : "") + '">' +
              '  <input type="radio" name="dec-q-radio" value="' + opt.key + '" ' + (isSel ? "checked" : "") + ' data-dec-qopt="' + opt.key + '">' +
              '  <div style="flex:1;">' +
              '    <div style="font-weight:600;font-size:12.5px;">' + opt.key + " · " + escapeHtml(opt.label) + (isRec ? ' <span class="badge badge-success" style="margin-left:5px;">Empfohlen</span>' : "") + "</div>" +
              '    <div class="muted" style="font-size:12px;margin-top:2px;">' + escapeHtml(opt.reason) + "</div>" +
              "  </div>" +
              "</label>"
            );
          }).join("") +
          "  </div>" +
          '  <div>' +
          '    <div class="dec-eyebrow" style="margin-bottom:5px;">Begründung / Randbedingung (optional)</div>' +
          '    <textarea class="studio-textarea" id="decReasonInput" style="min-height:56px;" placeholder="' + escapeHtml(sel.inlinePlaceholder) + '">' + escapeHtml(curNote) + "</textarea>" +
          "  </div>" +
          "</div>";
      } else {
        tabBody =
          '<div class="dec-detail-body">' +
          '  <div class="dec-eyebrow">Anweisung an Teammitglied (' + escapeHtml(authorLabel) + ")</div>" +
          '  <div>' +
          (sel.options || []).map(function (opt) {
            var isSel = curChoice === opt.key;
            return (
              '<label class="dec-radio-row ' + (isSel ? "selected" : "") + '">' +
              '  <input type="radio" name="dec-card-radio" value="' + opt.key + '" ' + (isSel ? "checked" : "") + ' data-dec-copt="' + opt.key + '">' +
              '  <div style="flex:1;">' +
              '    <div style="font-weight:600;font-size:12.5px;">' + opt.key + " · " + escapeHtml(opt.label) + (opt.recommended ? ' <span class="badge badge-success" style="margin-left:5px;">Empfohlen</span>' : "") + "</div>" +
              '    <div class="muted" style="font-size:12px;margin-top:2px;">' + escapeHtml(opt.reason) + "</div>" +
              "  </div>" +
              "</label>"
            );
          }).join("") +
          "  </div>" +
          '  <div>' +
          '    <div class="dec-eyebrow" style="margin-bottom:5px;">Direkte Anweisung / Parameter für ' + escapeHtml(authorLabel) + "</div>" +
          '    <textarea class="studio-textarea" id="decReasonInput" style="min-height:64px;" placeholder="' + escapeHtml(sel.inlinePlaceholder) + '">' + escapeHtml(curNote) + "</textarea>" +
          "  </div>" +
          "</div>";
      }

      return (
        '<div class="dec-detail-pane">' +
        '  <div class="dec-detail-head">' +
        '    <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;flex-wrap:wrap;">' +
        '      <div style="display:flex;align-items:center;gap:7px;flex-wrap:wrap;">' +
        '        <a href="' + sel.targetRoute + '" class="mono" style="font-weight:700;">' + escapeHtml(sel.id) + "</a>" +
        laneBadge(sel.group) +
        typeBadge(sel.type) +
        '        <span class="subtle" style="font-size:12px;">' + escapeHtml(sel.category) + "</span>" +
        (sel.dossierId ? '<a href="' + sel.targetRoute + '" class="mono" style="font-size:12px;color:var(--studio-status-warning);">' + escapeHtml(sel.dossierId) + " ↗</a>" : "") +
        (isRes ? '<span class="badge badge-success">✓ Entscheidung vorgemerkt</span>' : "") +
        "      </div>" +
        '      <div style="display:flex;align-items:center;gap:6px;">' +
        '        <span class="badge badge-neutral">' + escapeHtml(sel.model) + "</span>" +
        '        <a href="' + sel.targetRoute + '" class="btn btn-sm">Zur Karte ↗</a>' +
        "      </div>" +
        "    </div>" +
        '    <h2 style="margin:0;font-size:15.5px;line-height:1.35;">' + escapeHtml(sel.title) + "</h2>" +
        renderTeamHandoverStepper(t) +
        "  </div>" +
        '  <div class="dec-kpi-4">' +
        '    <button type="button" class="dec-kpi-tile" data-dec-tab="decision"><div class="kpi-label">1 · NOW</div><div class="kpi-value" style="font-size:14.5px;">' + (isConcept ? CONCEPT_QUESTIONS.length + " Fragen" : escapeHtml(sel.group)) + '</div><div class="kpi-sub">' + escapeHtml(sel.age) + " · Gr. " + sel.complexity + "</div></button>" +
        '    <button type="button" class="dec-kpi-tile" data-dec-tab="evidence"><div class="kpi-label">2 · PIPELINE</div><div class="kpi-value" style="font-size:14.5px;">' + escapeHtml(sel.pipelineSummary.split("·")[0].trim()) + '</div><div class="kpi-sub">' + escapeHtml(sel.pipelineSummary) + '</div><div class="dec-kpi-bar"><div class="dec-kpi-bar-fill" style="width:74%;"></div></div></button>' +
        '    <button type="button" class="dec-kpi-tile" data-dec-tab="evidence"><div class="kpi-label">3 · PROOF &amp; CODE</div><div class="kpi-value" style="font-size:14.5px;">' + escapeHtml(sel.evidenceSummary.split("·")[0].trim()) + '</div><div class="kpi-sub">' + escapeHtml(sel.evidenceSummary) + "</div></button>" +
        '    <button type="button" class="dec-kpi-tile" data-dec-tab="cost"><div class="kpi-label">4 · COST &amp; RATIO</div><div class="kpi-value" style="font-size:14.5px;">$' + sel.costNum.toFixed(2) + " · " + tokSplit.cachePct + '%C</div><div class="kpi-sub">In ' + escapeHtml(tokSplit.inTok) + " / Out " + escapeHtml(tokSplit.outTok) + '</div><div class="dec-kpi-bar"><div class="dec-kpi-bar-fill warn" style="width:68%;"></div></div></button>' +
        "  </div>" +
        '  <div class="dec-rec-banner">' + escapeHtml(sel.operatorNote) + "</div>" +
        '  <div class="dec-detail-tabs" role="tablist">' +
        '    <button type="button" class="task-underline-tab ' + (state.decisionDetailTab === "decision" ? "active" : "") + '" data-dec-tab="decision">Decision</button>' +
        '    <button type="button" class="task-underline-tab ' + (state.decisionDetailTab === "evidence" ? "active" : "") + '" data-dec-tab="evidence">Evidence</button>' +
        '    <button type="button" class="task-underline-tab ' + (state.decisionDetailTab === "work" ? "active" : "") + '" data-dec-tab="work">' + (isConcept ? "Planned work · 10" : "Related work · " + ((sel.relatedWork && sel.relatedWork.length) || 0)) + "</button>" +
        '    <button type="button" class="task-underline-tab ' + (state.decisionDetailTab === "cost" ? "active" : "") + '" data-dec-tab="cost">Model &amp; cost</button>' +
        "  </div>" +
        tabBody +
        '  <div class="dec-detail-footer">' +
        '    <button type="button" class="btn btn-sm" id="decAskTeamBtn">💬 ' + escapeHtml(mAuthor.name) + ' fragen (' + escapeHtml(mAuthor.shortRole || mAuthor.role) + ")</button>" +
        '    <div style="display:flex;align-items:center;gap:10px;flex-wrap:wrap;">' +
        '      <span class="subtle" style="font-size:11.5px;">' + (isConcept ? confCount + " / " + CONCEPT_QUESTIONS.length + " bestätigt · " : "") + "Danach: <strong>" + escapeHtml(t.handoffNext) + "</strong></span>" +
        '      <button type="button" class="btn btn-sm btn-primary" id="decSaveDecisionBtn">' + (isConcept ? "Frage " + curQ.id + " bestätigen →" : "Option " + curChoice + " übernehmen →") + "</button>" +
        "    </div>" +
        "  </div>" +
        "</div>"
      );
    }

    var modalHtml = "";
    if (state.decisionModal === "grants") {
      modalHtml =
        '<div class="dec-inline-modal-backdrop" id="decModalBackdrop">' +
        '  <div class="card dec-inline-modal">' +
        '    <div class="panel-head"><h3 class="panel-title">Standing grants (Aktive Team-Freigaben)</h3><button type="button" class="btn btn-sm" id="closeDecModalBtn">Schließen</button></div>' +
        '    <p class="muted" style="font-size:12.5px;">Wiederkehrende Guardrail-Freigaben, damit Routine-Fälle nicht als Eskalation pausieren:</p>' +
        '    <table class="data-table"><thead><tr><th>Grant</th><th>Regel / Scope</th><th>Teammitglied</th><th>Status</th></tr></thead><tbody>' +
        '      <tr><td><strong>Tail-Budget 98%</strong></td><td>Letzte 6h vor Window-Reset auf freie Ready-Karten</td><td>' + renderTeamChip("theo") + '</td><td><span class="badge badge-success">Aktiv (SC-1)</span></td></tr>' +
        '      <tr><td><strong>Metered Cap $0</strong></td><td>Kein Überlauf auf Pay-as-you-go API-Keys</td><td>' + renderTeamChip("mira", { prefix: "Scope" }) + '</td><td><span class="badge badge-success">Hart gesperrt</span></td></tr>' +
        '      <tr><td><strong>Pre-Check Reclaim</strong></td><td>Stale Lease &gt;15m bei 0 Git-Locks melden</td><td>' + renderTeamChip("max") + '</td><td><span class="badge badge-info">Bestätigung nötig</span></td></tr>' +
        "    </tbody></table>" +
        "  </div>" +
        "</div>";
    } else if (state.decisionModal === "groups") {
      modalHtml =
        '<div class="dec-inline-modal-backdrop" id="decModalBackdrop">' +
        '  <div class="card dec-inline-modal">' +
        '    <div class="panel-head"><h3 class="panel-title">Preview groups · Gruppierte Entscheidungen</h3><button type="button" class="btn btn-sm" id="closeDecModalBtn">Schließen</button></div>' +
        '    <table class="data-table"><thead><tr><th>Gruppe / Teamrolle</th><th>Anzahl</th><th>Führende Ursache</th></tr></thead><tbody>' +
        groupOrder.map(function (g) {
          var first = groupsMap[g][0];
          return '<tr><td><strong>' + escapeHtml(g) + '</strong></td><td class="mono">' + groupsMap[g].length + '</td><td class="muted">' + (first.team ? renderTeamChip(first.team.author) : "") + " · " + escapeHtml(first.age) + "</td></tr>";
        }).join("") +
        "    </tbody></table>" +
        "  </div>" +
        "</div>";
    }

    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Needs decision</h1><span class="badge badge-warning">12 Escalated + 15 Human review = 27 (R3)</span></div>' +
      '  <div class="page-header-actions">' +
      '    <div class="seg-tabs">' +
      '      <button type="button" class="seg-tab ' + (state.decisionViewMode === "split" ? "active" : "") + '" data-dviewmode="split">Split</button>' +
      '      <button type="button" class="seg-tab ' + (state.decisionViewMode === "table" ? "active" : "") + '" data-dviewmode="table">Table</button>' +
      "    </div>" +
      '    <button type="button" class="btn btn-sm" id="decOpenGroupsBtn">Preview groups</button>' +
      '    <button type="button" class="btn btn-sm" id="decOpenGrantsBtn">Standing grants</button>' +
      '    <a href="#operations" class="btn btn-sm">Operator-Szenarien →</a>' +
      "  </div>" +
      "</div>" +
      '<div class="board-toolbar" style="margin-bottom:10px;">' +
      '  <div style="display:flex;gap:6px;flex-wrap:wrap;">' +
      filters.map(function (f) {
        return '<button type="button" class="gantt-toggle-chip ' + (state.decisionFilter === f.id ? "active" : "") + '" data-dfilter="' + f.id + '">' + escapeHtml(f.label) + "</button>";
      }).join("") +
      "  </div>" +
      '  <div style="display:flex;gap:8px;align-items:center;flex-wrap:wrap;">' +
      '    <select id="decTeamFilterSel" class="context-select" aria-label="Teammitglied filtern">' +
      teamRoles.map(function (r) {
        if (r === "All") return '<option value="All" ' + (state.decisionTeamFilter === "All" ? "selected" : "") + ">Alle Teammitglieder</option>";
        var rm = getTeamMember(r);
        return '<option value="' + escapeHtml(r) + '" ' + (state.decisionTeamFilter === r ? "selected" : "") + ">Team: " + escapeHtml(rm.name + " · " + (rm.shortRole || rm.role)) + "</option>";
      }).join("") +
      "    </select>" +
      "  </div>" +
      "</div>" +
      bpNote("4174 Split/Table Decision Cockpit + voller Team-Bezug: Links die ruhige Queue, rechts der einheitliche Handover-Stepper mit Namen & Icons (Qualifiziert → Autor → Prüfung → Jetzt), 4 klickbare KPI-Tiles inkl. In/Out/Cache%, D1–D8-Stepper mit Compare-all-Sprung und Klick auf jedes Teammitglied für Rückfragen.") +
      (state.decisionViewMode === "table"
        ? '<div class="card" style="overflow-x:auto;">' +
          '  <table class="data-table">' +
          "    <thead><tr><th></th><th>Card</th><th>Teammitglied (Autor → Jetzt)</th><th>Ursache / Entscheidung</th><th>Wait</th><th>Modell &amp; Cache</th><th>Kosten</th><th>Aktion</th></tr></thead>" +
          "    <tbody>" +
          sorted.map(function (d) {
            var expanded = !!state.expandedDecisions[d.id];
            var dEst = TASK_ESTIMATES[d.id] || TASK_ESTIMATES["AGT-5127"];
            var dSplit = dEst && dEst.tokSplit ? dEst.tokSplit : { inTok: "—", outTok: "—", cachePct: 90 };
            var t = d.team || { author: "theo", waitingOn: "robert_owner" };
            var rowHtml =
              "<tr>" +
              '  <td><button type="button" class="btn btn-sm" data-exp-dec="' + d.id + '">' + (expanded ? "▾" : "▸") + "</button></td>" +
              '  <td class="mono"><button type="button" class="btn btn-sm" data-pick-dec-split="' + d.id + '"><strong>' + d.id + "</strong></button></td>" +
              '  <td><div style="display:flex;align-items:center;gap:5px;flex-wrap:wrap;">' + renderTeamChip(t.author) + '<span class="subtle">→</span>' + renderTeamChip(t.waitingOn, { showRole: false }) + "</div></td>" +
              "  <td><strong>" + escapeHtml(d.title) + '</strong><div class="subtle" style="font-size:11.5px;">' + escapeHtml(d.category) + "</div></td>" +
              '  <td class="mono muted">' + escapeHtml(d.age) + "</td>" +
              '  <td class="muted" style="font-size:11.5px;">' + escapeHtml(d.model) + ' <div class="mono subtle">In ' + escapeHtml(dSplit.inTok) + " / Out " + escapeHtml(dSplit.outTok) + " · " + dSplit.cachePct + "%C</div></td>" +
              '  <td class="mono"><strong>$' + d.costNum.toFixed(2) + "</strong></td>" +
              '  <td><button type="button" class="btn btn-sm btn-primary" data-pick-dec-split="' + d.id + '">Im Split öffnen →</button></td>' +
              "</tr>";
            var expHtml = "";
            if (expanded) {
              expHtml =
                '<tr><td colspan="8" style="background:var(--studio-bg-elevated);padding:12px 16px;">' +
                '  <div style="margin-bottom:8px;"><strong>' + escapeHtml(d.operatorNote) + "</strong></div>" +
                (d.id === "AGT-5114"
                  ? '<table class="data-table"><thead><tr><th>Frage</th><th>Titel</th><th>Empfehlung</th><th>Status</th><th>Im Split bearbeiten</th></tr></thead><tbody>' +
                    CONCEPT_QUESTIONS.map(function (cq, idx) {
                      var qSt = state.conceptDecisions[cq.id];
                      return '<tr><td class="mono"><strong>' + cq.id + "</strong></td><td>" + escapeHtml(cq.title) + '</td><td><span class="badge badge-success">Option ' + cq.recommended + '</span></td><td>' + (qSt.confirmed ? '<span class="badge badge-success">✓ ' + qSt.choice + " bestätigt</span>" : '<span class="badge badge-warning">Draft · ' + qSt.choice + "</span>") + '</td><td><button type="button" class="btn btn-sm" data-jump-split-q="' + idx + '">D' + (idx + 1) + " öffnen →</button></td></tr>";
                    }).join("") +
                    "</tbody></table>"
                  : '<div class="muted" style="font-size:12px;">Nächster Schritt: ' + escapeHtml(t.handoffNext) + ' · <button type="button" class="btn btn-sm" data-pick-dec-split="' + d.id + '">Detail-Cockpit öffnen →</button></div>') +
                "</td></tr>";
            }
            return rowHtml + expHtml;
          }).join("") +
          "    </tbody>" +
          "  </table>" +
          "</div>"
        : '<div class="dec-split-shell">' +
          '  <aside class="dec-queue-pane" aria-label="Decision queue">' +
          '    <div class="dec-queue-controls">' +
          '      <div style="display:flex;align-items:center;justify-content:space-between;gap:8px;">' +
          '        <strong style="font-size:12.5px;">Decision queue (' + sorted.length + ")</strong>" +
          '        <select id="decOrderSel" class="context-select" style="font-size:11.5px;padding:3px 6px;">' +
          '          <option value="cause" ' + (state.decisionOrder === "cause" ? "selected" : "") + ">By cause</option>" +
          '          <option value="team" ' + (state.decisionOrder === "team" ? "selected" : "") + ">By team member</option>" +
          '          <option value="age" ' + (state.decisionOrder === "age" ? "selected" : "") + ">Oldest first</option>" +
          '          <option value="cost" ' + (state.decisionOrder === "cost" ? "selected" : "") + ">Token cost</option>" +
          "        </select>" +
          "      </div>" +
          '      <input type="search" id="decSearchInput" class="search-input" style="width:100%;padding:5px 8px;font-size:12px;" placeholder="Card, Name, Rolle oder Ursache…" value="' + escapeHtml(state.decisionSearch) + '">' +
          "    </div>" +
          '    <div class="dec-queue-list">' +
          groupOrder.map(function (gName) {
            return (
              '<div class="dec-queue-group-head">' + escapeHtml(gName) + " · " + groupsMap[gName].length + "</div>" +
              groupsMap[gName].map(function (item) {
                var isAct = selected && selected.id === item.id;
                var qm = item.team && item.team.author ? getTeamMember(item.team.author) : getTeamMember("mira");
                return (
                  '<button type="button" class="dec-queue-item ' + (isAct ? "active" : "") + '" data-select-dec="' + item.id + '">' +
                  '  <div style="display:flex;justify-content:space-between;align-items:center;gap:6px;">' +
                  '    <span class="mono" style="font-weight:700;font-size:11.5px;color:' + (item.group === "Escalated" ? "var(--studio-status-danger)" : "var(--studio-status-blue)") + ';">' + item.id + "</span>" +
                  '    <span class="subtle" style="font-size:11px;">' + escapeHtml(item.age) + "</span>" +
                  "  </div>" +
                  '  <div style="font-weight:600;font-size:12.5px;color:var(--studio-fg-strong);line-height:1.3;">' + escapeHtml(item.title) + "</div>" +
                  '  <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;margin-top:3px;">' +
                  '    <span style="display:inline-flex;align-items:center;gap:5px;min-width:0;font-size:11px;color:var(--studio-fg-muted);"><span class="tm-mini-ico tm-tone-' + qm.tone + '">' + teamIconSvg(qm.icon) + '</span><strong style="color:var(--studio-fg-strong);">' + escapeHtml(qm.name) + '</strong><span>· ' + escapeHtml(qm.shortRole || qm.role) + "</span></span>" +
                  (state.decisionResolvedById[item.id] ? '<span class="badge badge-success">✓</span>' : "") +
                  "  </div>" +
                  "</button>"
                );
              }).join("")
            );
          }).join("") +
          "    </div>" +
          "  </aside>" +
          renderSelectedDetailHtml(selected) +
          "</div>") +
      modalHtml;

    main.querySelectorAll("[data-dviewmode]").forEach(function (b) {
      b.addEventListener("click", function () { state.decisionViewMode = b.getAttribute("data-dviewmode"); render(); });
    });
    main.querySelectorAll("[data-dfilter]").forEach(function (b) {
      b.addEventListener("click", function () { state.decisionFilter = b.getAttribute("data-dfilter"); render(); });
    });
    var tSel = document.getElementById("decTeamFilterSel");
    if (tSel) tSel.addEventListener("change", function (e) { state.decisionTeamFilter = e.target.value; render(); });
    var oSel = document.getElementById("decOrderSel");
    if (oSel) oSel.addEventListener("change", function (e) { state.decisionOrder = e.target.value; render(); });
    var sInp = document.getElementById("decSearchInput");
    if (sInp) {
      sInp.addEventListener("input", function (e) {
        state.decisionSearch = e.target.value;
        render();
        var nextInp = document.getElementById("decSearchInput");
        if (nextInp) { nextInp.focus(); nextInp.selectionStart = nextInp.selectionEnd = nextInp.value.length; }
      });
    }
    main.querySelectorAll("[data-select-dec]").forEach(function (b) {
      b.addEventListener("click", function () {
        state.decisionSelectedId = b.getAttribute("data-select-dec");
        state.decisionDetailTab = "decision";
        render();
      });
    });
    main.querySelectorAll("[data-dec-tab]").forEach(function (b) {
      b.addEventListener("click", function () { state.decisionDetailTab = b.getAttribute("data-dec-tab"); render(); });
    });
    main.querySelectorAll("[data-dec-qstep]").forEach(function (b) {
      b.addEventListener("click", function () { state.decisionConceptQIdx = parseInt(b.getAttribute("data-dec-qstep"), 10) || 0; render(); });
    });
    main.querySelectorAll("[data-dec-qopt]").forEach(function (r) {
      r.addEventListener("change", function () {
        state.conceptDecisions[curQ.id].choice = r.value;
        saveConceptDecisions();
        render();
      });
    });
    main.querySelectorAll("[data-dec-copt]").forEach(function (r) {
      r.addEventListener("change", function () {
        if (selected) state.decisionChoiceById[selected.id] = r.value;
        render();
      });
    });
    var rTa = document.getElementById("decReasonInput");
    if (rTa && selected) {
      rTa.addEventListener("input", function () { state.decisionNoteById[selected.id] = rTa.value; });
    }
    var cmpBtn = document.getElementById("decCompareAllBtn");
    if (cmpBtn) {
      cmpBtn.addEventListener("click", function () {
        state.decisionViewMode = "table";
        state.expandedDecisions["AGT-5114"] = true;
        render();
      });
    }
    main.querySelectorAll("[data-exp-dec]").forEach(function (b) {
      b.addEventListener("click", function () {
        var id = b.getAttribute("data-exp-dec");
        state.expandedDecisions[id] = !state.expandedDecisions[id];
        render();
      });
    });
    main.querySelectorAll("[data-pick-dec-split]").forEach(function (b) {
      b.addEventListener("click", function () {
        state.decisionSelectedId = b.getAttribute("data-pick-dec-split");
        state.decisionViewMode = "split";
        state.decisionDetailTab = "decision";
        render();
      });
    });
    main.querySelectorAll("[data-jump-split-q]").forEach(function (b) {
      b.addEventListener("click", function () {
        state.decisionSelectedId = "AGT-5114";
        state.decisionViewMode = "split";
        state.decisionDetailTab = "decision";
        state.decisionConceptQIdx = parseInt(b.getAttribute("data-jump-split-q"), 10) || 0;
        render();
      });
    });
    var saveBtn = document.getElementById("decSaveDecisionBtn");
    if (saveBtn && selected) {
      saveBtn.addEventListener("click", function () {
        if (isConcept) {
          state.conceptDecisions[curQ.id].confirmed = true;
          saveConceptDecisions();
          showToast(curQ.id + " mit Option " + state.conceptDecisions[curQ.id].choice + " bestätigt");
        } else {
          state.decisionResolvedById[selected.id] = true;
          showToast(selected.id + " · Übergabe an " + (selected.team ? formatTeamLabel(selected.team.author) : "Team") + " gespeichert (Demo)");
        }
        render();
      });
    }
    function openMemberCompanion(memberId) {
      var m = getTeamMember(memberId);
      var label = selected.id + " · " + m.name + " (" + m.role + ")";
      state.companion.pinnedContext["decisions"] = label;
      state.globalDrawerOpen = true;
      state.companionTab = "sessions";
      var sess = spawnParallelSession("decisions", "explain", label);
      appendChatExchange("decisions", sess.id, "Rückfrage an **" + m.name + " (" + m.role + ")** zu " + selected.id + ": " + selected.operatorNote);
      saveCompanionState();
      render();
    }
    var askTeamBtn = document.getElementById("decAskTeamBtn");
    if (askTeamBtn && selected) {
      askTeamBtn.addEventListener("click", function () {
        openMemberCompanion(selected.team ? selected.team.author : "mira");
      });
    }
    main.querySelectorAll("[data-ask-member]").forEach(function (b) {
      b.addEventListener("click", function () {
        if (!selected) return;
        openMemberCompanion(b.getAttribute("data-ask-member"));
      });
    });
    var grpBtn = document.getElementById("decOpenGroupsBtn");
    if (grpBtn) grpBtn.addEventListener("click", function () { state.decisionModal = "groups"; render(); });
    var grntBtn = document.getElementById("decOpenGrantsBtn");
    if (grntBtn) grntBtn.addEventListener("click", function () { state.decisionModal = "grants"; render(); });
    var closeMod = document.getElementById("closeDecModalBtn");
    if (closeMod) closeMod.addEventListener("click", function () { state.decisionModal = null; render(); });
    var modBack = document.getElementById("decModalBackdrop");
    if (modBack) {
      modBack.addEventListener("click", function (e) {
        if (e.target === modBack) { state.decisionModal = null; render(); }
      });
    }
  }

  // 8. Documents (87 aktiv, typ-adaptiv mit Icons/Farben, echte Tasks statt Slices, Archiv ausblendbar)
  function renderDocumentsPage(main) {
    var activeDocs = DOCUMENTS_ITEMS.filter(function (d) { return d.col !== "archived"; });
    var archivedDocs = DOCUMENTS_ITEMS.filter(function (d) { return d.col === "archived"; });

    var areas = ["All"];
    activeDocs.forEach(function (d) {
      if (d.area && areas.indexOf(d.area) === -1) areas.push(d.area);
    });

    var q = (state.docSearch || "").trim().toLowerCase();
    var filtered = activeDocs.filter(function (d) {
      if (state.docTypeFilter !== "All" && d.kind !== state.docTypeFilter) return false;
      if (state.docAreaFilter !== "All" && d.area !== state.docAreaFilter) return false;
      if (q) {
        var taskMatch = (d.linkedTasks || []).some(function (t) { return t.id.toLowerCase().indexOf(q) !== -1; });
        var hay = (d.id + " " + d.title + " " + d.area + " " + (d.summary || "")).toLowerCase();
        if (hay.indexOf(q) === -1 && !taskMatch) return false;
      }
      return true;
    });

    var typeList = ["All", "Plan", "Decision", "Research", "Guide", "Story"];
    var typeCounts = { All: activeDocs.length };
    typeList.slice(1).forEach(function (tp) {
      typeCounts[tp] = activeDocs.filter(function (d) { return d.kind === tp; }).length;
    });

    var cols = [
      { key: "draft", label: "Draft · 3" },
      { key: "proposed", label: "Proposed · 36" },
      { key: "delivery", label: "In delivery · 22" },
      { key: "current", label: "Current · 26" }
    ];

    var selDoc = state.selectedDocId ? DOCUMENTS_ITEMS.filter(function (x) { return x.id === state.selectedDocId; })[0] : null;

    function renderDocTypeSpecificBody(d) {
      if (d.kind === "Plan") {
        var pct = d.tasksTotal ? Math.round((d.tasksDone / d.tasksTotal) * 100) : 0;
        var dots = "";
        for (var i = 0; i < Math.min(d.open || 0, 8); i++) {
          dots += '<span class="doc-dot ' + (i < (d.confirmed || 0) ? "done" : "") + '"></span>';
        }
        return (
          '<div class="doc-meta-box">' +
          '  <div style="display:flex;justify-content:space-between;align-items:center;"><span>Umsetzung</span><strong class="mono">' + d.tasksDone + "/" + d.tasksTotal + " Tasks (" + pct + "%)</strong></div>" +
          '  <div class="doc-prog-track"><div class="doc-prog-fill" style="width:' + pct + '%;"></div></div>' +
          (d.linkedTasks && d.linkedTasks.length
            ? '<div class="doc-task-pills">' +
              d.linkedTasks.map(function (t) {
                return '<a href="' + t.route + '" class="doc-task-pill" title="' + escapeHtml(t.label) + '" data-stop-doc-card="1">' + escapeHtml(t.id) + "</a>";
              }).join("") +
              "</div>"
            : "") +
          (d.open > 0
            ? '<div class="doc-dots-row" style="margin-top:2px;"><span class="doc-dots">' + dots + '</span><span class="badge badge-warning">' + (d.confirmed || 0) + "/" + d.open + " Entscheidungen offen</span></div>"
            : '<div style="margin-top:2px;"><span class="badge badge-success">Alle Entscheidungen geklärt</span></div>') +
          "</div>"
        );
      }
      if (d.kind === "Decision") {
        var dDots = "";
        for (var j = 0; j < Math.min(d.open || 0, 6); j++) dDots += '<span class="doc-dot"></span>';
        return (
          '<div class="doc-meta-box">' +
          '  <div style="display:flex;justify-content:space-between;align-items:center;"><span>Status</span><span class="badge ' + (d.open > 0 ? "badge-warning" : "badge-success") + '">' + escapeHtml(d.decisionStatus) + "</span></div>" +
          '  <div class="muted" style="font-size:11px;"><strong>Gilt für:</strong> ' + escapeHtml(d.appliesTo) + "</div>" +
          (d.open > 0 ? '<div class="doc-dots-row"><span class="doc-dots">' + dDots + '</span><span class="subtle">' + d.open + " Punkte offen</span></div>" : "") +
          "</div>"
        );
      }
      if (d.kind === "Research") {
        return (
          '<div class="doc-meta-box">' +
          '  <div style="display:flex;justify-content:space-between;align-items:center;"><span>Datenbasis</span><span class="badge badge-purple">' + escapeHtml(d.evidenceSummary) + "</span></div>" +
          '  <div class="muted" style="font-size:11px;"><strong>Ergebnis:</strong> ' + escapeHtml(d.outcomeTag) + "</div>" +
          "</div>"
        );
      }
      if (d.kind === "Guide") {
        return (
          '<div class="doc-meta-box">' +
          '  <div style="display:flex;justify-content:space-between;align-items:center;"><span>Umfang</span><span class="mono">' + escapeHtml(d.scopeVersion) + "</span></div>" +
          '  <div style="display:flex;justify-content:space-between;align-items:center;"><span class="subtle">' + escapeHtml(d.audience) + '</span><span class="badge badge-info">' + escapeHtml(d.verifiedAge) + "</span></div>" +
          "</div>"
        );
      }
      return (
        '<div class="doc-meta-box">' +
        '  <div style="display:flex;justify-content:space-between;align-items:center;"><span>Persona: <strong>' + escapeHtml(d.persona || "User") + '</strong></span><span class="badge badge-success">' + escapeHtml(d.validationState || "Aktiv") + "</span></div>" +
        '  <div class="muted" style="font-size:11px;">' + escapeHtml(d.flowSummary || "") + "</div>" +
        "</div>"
      );
    }

    var inspectorHtml = selDoc
      ? '<div class="card doc-inspector">' +
        '  <div class="panel-head" style="margin-bottom:8px;">' +
        '    <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;">' +
        '      <span class="mono" style="font-weight:700;font-size:13px;">' + escapeHtml(selDoc.id) + "</span>" +
        renderDocTypeBadge(selDoc.kind) +
        '      <span class="badge badge-neutral">' + escapeHtml(selDoc.area) + "</span>" +
        '      <span class="subtle" style="font-size:12px;">Stand: ' + escapeHtml(selDoc.age) + "</span>" +
        "    </div>" +
        '    <div style="display:flex;gap:6px;flex-wrap:wrap;">' +
        (selDoc.route ? '<a href="' + selDoc.route + '" class="btn btn-sm btn-primary">Direkt im Kontext öffnen →</a>' : "") +
        '      <button type="button" class="btn btn-sm" id="docAskCompanionBtn">Im Companion besprechen</button>' +
        '      <button type="button" class="btn btn-sm" id="closeDocInspectorBtn">Schließen</button>' +
        "    </div>" +
        "  </div>" +
        '  <h3 style="margin:0 0 6px;font-size:15px;">' + escapeHtml(selDoc.title) + "</h3>" +
        '  <p class="muted" style="margin:0 0 10px;font-size:12.5px;">' + escapeHtml(selDoc.summary || selDoc.archivedReason || "") + "</p>" +
        (selDoc.kind === "Plan" && selDoc.linkedTasks && selDoc.linkedTasks.length
          ? '<div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;padding-top:8px;border-top:1px solid var(--studio-border-subtle);"><strong style="font-size:12px;">Verknüpfte echte Tasks:</strong>' +
            selDoc.linkedTasks.map(function (t) {
              return '<a href="' + t.route + '" class="doc-task-pill" style="padding:3px 8px;font-size:11.5px;">' + escapeHtml(t.id) + " · " + escapeHtml(t.label) + " →</a>";
            }).join("") +
            "</div>"
          : "") +
        "</div>"
      : "";

    var filteredArchive = archivedDocs.filter(function (d) {
      if (state.docTypeFilter !== "All" && d.kind !== state.docTypeFilter) return false;
      if (state.docAreaFilter !== "All" && d.area !== state.docAreaFilter) return false;
      if (q) {
        var hay = (d.id + " " + d.title + " " + d.area + " " + (d.archivedReason || "") + " " + (d.supersededBy || "")).toLowerCase();
        if (hay.indexOf(q) === -1) return false;
      }
      return true;
    });

    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Documents</h1><span class="badge badge-neutral">' + (state.docScope === "archive" ? "Archiv · 64 veraltet" : "87 aktiv (3 + 36 + 22 + 26) · R3") + "</span></div>" +
      '  <div class="page-header-actions">' +
      '    <div class="seg-tabs" role="tablist" aria-label="Dokumenten-Scope">' +
      '      <button type="button" class="seg-tab ' + (state.docScope === "active" ? "active" : "") + '" data-dscope="active">Aktiv (87)</button>' +
      '      <button type="button" class="seg-tab ' + (state.docScope === "archive" ? "active" : "") + '" data-dscope="archive">Archiv (64)</button>' +
      "    </div>" +
      (state.docScope === "active"
        ? '<div class="seg-tabs">' +
          '  <button type="button" class="seg-tab ' + (state.docViewMode === "board" ? "active" : "") + '" data-dview="board">Board</button>' +
          '  <button type="button" class="seg-tab ' + (state.docViewMode === "list" ? "active" : "") + '" data-dview="list">Liste</button>' +
          "</div>"
        : "") +
      "  </div>" +
      "</div>" +
      '<div class="board-toolbar">' +
      '  <div style="display:flex;gap:6px;flex-wrap:wrap;align-items:center;">' +
      typeList.map(function (tp) {
        var meta = tp === "All" ? { chipCls: "dt-all", icon: "", label: "Alle Typen" } : DOC_TYPE_META[tp];
        return (
          '<button type="button" class="doc-type-chip ' + meta.chipCls + " " + (state.docTypeFilter === tp ? "active" : "") + '" data-dtype-filter="' + tp + '">' +
          (meta.icon || "") + "<span>" + escapeHtml(meta.label) + '</span><span class="subtle mono" style="font-size:11px;">(' + typeCounts[tp] + ")</span></button>"
        );
      }).join("") +
      "  </div>" +
      '  <div style="display:flex;gap:8px;align-items:center;flex-wrap:wrap;">' +
      '    <select id="docAreaSelect" class="context-select" aria-label="Bereich filtern">' +
      areas.map(function (ar) {
        return '<option value="' + escapeHtml(ar) + '" ' + (state.docAreaFilter === ar ? "selected" : "") + ">" + (ar === "All" ? "Alle Bereiche" : escapeHtml(ar)) + "</option>";
      }).join("") +
      "    </select>" +
      '    <input type="search" id="docSearchInput" class="search-input" style="width:190px;padding:4px 9px;" placeholder="Doku / Task suchen…" value="' + escapeHtml(state.docSearch) + '">' +
      "  </div>" +
      "</div>" +
      bpNote("Documents Option A: Sauberer Scope-Switch „Aktiv (87) | Archiv (64)“ oben im Header statt Fußleisten-Balken. Archiv öffnet direkt als durchsuchbare Tabelle mit „Ersetzt durch“.") +
      inspectorHtml +
      (state.docScope === "archive"
        ? '<div class="card" style="overflow-x:auto;"><table class="data-table"><thead><tr><th>ID</th><th>Typ</th><th>Titel</th><th>Ersetzt durch</th><th>Archiv-Grund</th><th>Stand</th></tr></thead><tbody>' +
          (filteredArchive.length === 0
            ? '<tr><td colspan="6" class="muted">Keine passenden Archiv-Einträge für diesen Filter.</td></tr>'
            : filteredArchive.map(function (a) {
                return '<tr><td class="mono muted"><strong>' + a.id + "</strong></td><td>" + renderDocTypeBadge(a.kind) + '</td><td>' + escapeHtml(a.title) + '</td><td class="mono"><span class="badge badge-neutral">' + escapeHtml(a.supersededBy || "—") + '</span></td><td class="muted" style="font-size:12px;">' + escapeHtml(a.archivedReason || "") + '</td><td class="mono muted">' + escapeHtml(a.age) + "</td></tr>";
              }).join("")) +
          "</tbody></table></div>"
        : (q && filteredArchive.length > 0
            ? '<div style="margin-bottom:10px;padding:7px 12px;border-radius:6px;background:var(--studio-bg-elevated);border:1px solid var(--studio-border-subtle);display:flex;align-items:center;justify-content:space-between;font-size:12px;"><span>+<strong>' + filteredArchive.length + '</strong> weitere ältere Treffer im Archiv für „' + escapeHtml(state.docSearch) + '“</span><button type="button" class="btn btn-sm" data-dscope="archive">Im Archiv anzeigen →</button></div>'
            : "") +
          (state.docViewMode === "list"
            ? '<div class="card" style="overflow-x:auto;"><table class="data-table"><thead><tr><th>ID</th><th>Typ</th><th>Titel</th><th>Status</th><th>Bereich</th><th>Typ-Metrik / Echte Tasks</th><th>Alter</th></tr></thead><tbody>' +
              filtered.map(function (d) {
                var metaTxt = d.kind === "Plan"
                  ? (d.tasksDone + "/" + d.tasksTotal + " Tasks" + (d.linkedTasks && d.linkedTasks.length ? " (" + d.linkedTasks.map(function (t) { return t.id; }).join(", ") + ")" : ""))
                  : (d.kind === "Decision" ? d.decisionStatus : (d.kind === "Research" ? d.evidenceSummary : (d.kind === "Guide" ? d.scopeVersion : d.flowSummary)));
                return (
                  '<tr><td><button type="button" class="btn btn-sm mono" data-pick-doc="' + d.id + '"><strong>' + d.id + "</strong></button></td>" +
                  "<td>" + renderDocTypeBadge(d.kind) + "</td>" +
                  '<td><strong>' + escapeHtml(d.title) + '</strong><div class="subtle" style="font-size:11.5px;">' + escapeHtml(d.summary || "") + "</div></td>" +
                  '<td><span class="badge badge-neutral">' + escapeHtml(d.col) + "</span></td>" +
                  '<td class="muted">' + escapeHtml(d.area) + "</td>" +
                  '<td class="muted" style="font-size:11.5px;">' + escapeHtml(metaTxt || "") + "</td>" +
                  '<td class="mono muted">' + escapeHtml(d.age) + "</td></tr>"
                );
              }).join("") +
              "</tbody></table></div>"
            : '<div class="doc-columns">' +
              cols.map(function (col) {
                var list = filtered.filter(function (d) { return d.col === col.key; });
                return (
                  '<div class="board-col">' +
                  '  <div class="board-col-head"><span>' + col.label + '</span><span class="subtle mono" style="font-size:11px;">' + list.length + "</span></div>" +
                  (list.length === 0
                    ? '<div class="muted" style="font-size:12px;padding:8px 4px;">Keine Treffer für aktuellen Typ-/Bereichsfilter.</div>'
                    : list.map(function (d) {
                        var isSel = state.selectedDocId === d.id;
                        return (
                          '<div class="doc-card ' + (isSel ? "selected" : "") + '" data-pick-doc="' + d.id + '" role="button" tabindex="0">' +
                          '  <div class="board-card-top"><span class="mono" style="font-size:11.5px;font-weight:700;">' + d.id + "</span>" + renderDocTypeBadge(d.kind) + "</div>" +
                          '  <div class="board-card-title">' + escapeHtml(d.title) + "</div>" +
                          renderDocTypeSpecificBody(d) +
                          '  <div style="display:flex;align-items:center;justify-content:space-between;font-size:11px;margin-top:2px;" class="muted">' +
                          '    <span>' + escapeHtml(d.area) + '</span><span>' + escapeHtml(d.age) + "</span>" +
                          "  </div>" +
                          "</div>"
                        );
                      }).join("")) +
                  "</div>"
                );
              }).join("") +
              "</div>"));

    main.querySelectorAll("[data-dtype-filter]").forEach(function (b) {
      b.addEventListener("click", function () {
        state.docTypeFilter = b.getAttribute("data-dtype-filter");
        render();
      });
    });
    var areaSel = document.getElementById("docAreaSelect");
    if (areaSel) {
      areaSel.addEventListener("change", function (e) {
        state.docAreaFilter = e.target.value;
        render();
      });
    }
    var searchInp = document.getElementById("docSearchInput");
    if (searchInp) {
      searchInp.addEventListener("input", function (e) {
        state.docSearch = e.target.value;
        render();
        var nextInp = document.getElementById("docSearchInput");
        if (nextInp) { nextInp.focus(); nextInp.selectionStart = nextInp.selectionEnd = nextInp.value.length; }
      });
    }
    main.querySelectorAll("[data-dview]").forEach(function (b) {
      b.addEventListener("click", function () {
        state.docViewMode = b.getAttribute("data-dview");
        render();
      });
    });
    main.querySelectorAll("[data-dscope]").forEach(function (b) {
      b.addEventListener("click", function () {
        state.docScope = b.getAttribute("data-dscope");
        render();
      });
    });

    main.querySelectorAll("[data-stop-doc-card]").forEach(function (a) {
      a.addEventListener("click", function (e) { e.stopPropagation(); });
    });
    main.querySelectorAll("[data-pick-doc]").forEach(function (el) {
      el.addEventListener("click", function () {
        var id = el.getAttribute("data-pick-doc");
        state.selectedDocId = state.selectedDocId === id ? null : id;
        render();
      });
    });
    var closeInsp = document.getElementById("closeDocInspectorBtn");
    if (closeInsp) {
      closeInsp.addEventListener("click", function () {
        state.selectedDocId = null;
        render();
      });
    }
    var askComp = document.getElementById("docAskCompanionBtn");
    if (askComp && selDoc) {
      askComp.addEventListener("click", function () {
        var label = selDoc.id + " (" + selDoc.kind + ")";
        state.companion.pinnedContext["documents"] = label;
        state.globalDrawerOpen = true;
        state.companionTab = "sessions";
        var sess = spawnParallelSession("documents", "explain", label);
        appendChatExchange("documents", sess.id, "Dokument " + selDoc.id + " („" + selDoc.title + "“): " + (selDoc.summary || "") + " Welche nächsten Schritte oder Entscheidungen stehen an?");
        saveCompanionState();
        render();
      });
    }
  }

  var SHELL_PLACEHOLDERS = {
    projects: { title: "Projects", group: "WORK", note: "10 aktive Projekte im Agent Orchestrator. Keine UI-Änderungen in dieser Runde geplant." },
    progress: { title: "Progress & Story", group: "WORK", note: "Aktuell 0 Meilensteine — erhält in dieser UI-Runde lediglich den bereinigten 1-Zeilen-Header." },
    chat: { title: "Chat", group: "WORK", note: "Chat-UI-Parität läuft über die separaten Karten AGT-5007..5012 & AGT-5095..5103 (inkl. abgestimmtem Side-Sheet)." },
    wiki: { title: "Wiki", group: "CONTEXT", note: "Unveränderter Kontext-Bereich des Live-Systems." },
    goals: { title: "Goals (8)", group: "CONTEXT", note: "Ziel-Objekte werden separat über AGT-4768 weiterentwickelt." },
    team: { title: "Team", group: "CONTEXT", note: "Team-Rollen & Grants (u. a. Quota steward aus AGT-5114)." },
    instructions: { title: "Instructions (106)", group: "CONTEXT", note: "Rollen-Skills & Anweisungen im Bestand." },
    development: { title: "Development", group: "RUN", note: "Laufende Runner & Branches." },
    delivery: { title: "Delivery", group: "RUN", note: "Deploy-Lanes & Green Waves." },
    users: { title: "Users", group: "ADMINISTRATION", note: "Benutzerverwaltung im Bestand." },
    installation: { title: "Installation", group: "ADMINISTRATION", note: "Host- & Runner-Installation." },
    settings: { title: "Workspace settings", group: "ADMINISTRATION", note: "Workspace-Einstellungen im Bestand." }
  };

  function openCompanionQuestion(scope, label, promptText) {
    if (label) state.companion.pinnedContext[scope] = label;
    state.globalDrawerOpen = true;
    state.companionTab = "sessions";
    var sess = spawnParallelSession(scope, "explain", label);
    if (promptText) {
      appendChatExchange(scope, sess.id, promptText);
    }
    saveCompanionState();
    render();
  }

  function renderShellPlaceholderPage(main, route) {
    if (window.INC4_VIEWS && typeof window.INC4_VIEWS.render === "function") {
      var handled = window.INC4_VIEWS.render(main, route, {
        state: state,
        escapeHtml: escapeHtml,
        bpNote: bpNote,
        renderTeamChip: renderTeamChip,
        showToast: showToast,
        render: render,
        openCompanionQuestion: openCompanionQuestion
      });
      if (handled) return;
    }
    var info = SHELL_PLACEHOLDERS[route];
    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">' + escapeHtml(info.title) + '</h1><span class="badge badge-neutral">' + escapeHtml(info.group) + "</span></div>" +
      '  <div class="page-header-actions"><a href="#overview" class="btn btn-sm">Zur Overview</a><a href="#task/AGT-5114" class="btn btn-sm btn-primary">Zum Concept-Reader AGT-5114 →</a></div>' +
      "</div>" +
      '<div class="card panel">' +
      '  <h3 class="panel-title">Bestandteil der vollständigen Agent-Studio-Navigation</h3>' +
      '  <p class="muted" style="margin-top:8px;">' + escapeHtml(info.note) + "</p>" +
      '  <div style="display:flex;gap:8px;flex-wrap:wrap;margin-top:10px;">' +
      '    <a href="#task/AGT-5114" class="btn btn-sm">AGT-5114 Concept</a>' +
      '    <a href="#task/AGT-4930" class="btn btn-sm">AGT-4930 Escalated</a>' +
      '    <a href="#decisions" class="btn btn-sm">Needs decision (27)</a>' +
      '    <a href="#insights" class="btn btn-sm">Insights · Task journeys</a>' +
      "  </div>" +
      "</div>";
  }

  // 9. Insights (Full Live Task Journeys + Token Usage + Graph + Schätz-Kalibrierung)
  function renderInsightsPage(main) {
    var subTabs = [
      { id: "cycle", label: "Cycle time" },
      { id: "tokens", label: "Token usage" },
      { id: "graph", label: "Graph" },
      { id: "calibration", label: "Schätz-Kalibrierung (Neu)" }
    ];

    var header =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Insights</h1>' +
      '    <div class="seg-tabs">' +
      subTabs.map(function (t) {
        return '<button type="button" class="seg-tab ' + (state.insightsTab === t.id ? "active" : "") + '" data-itab="' + t.id + '">' + escapeHtml(t.label) + "</button>";
      }).join("") +
      "    </div>" +
      "  </div>" +
      '  <div class="page-header-actions">' +
      sectionCtxActions("insights", "Insights · " + state.insightsTab) +
      '    <div class="seg-tabs">' +
      [["24h", "Last 24 hours"], ["7d", "Last 7 days"], ["30d", "Last 30 days"], ["all", "All time"]].map(function (w) {
        return '<button type="button" class="seg-tab ' + (state.insightsWindow === w[0] ? "active" : "") + '" data-iwin="' + w[0] + '">' + w[1] + "</button>";
      }).join("") +
      "    </div>" +
      '    <button type="button" class="btn btn-sm" id="insightsReloadBtn">Reload</button>' +
      "  </div>" +
      "</div>";

    if (state.insightsTab === "calibration") {
      main.innerHTML =
        header +
        bpNote("Schätz-Kalibrierung: Vergleicht Vorab-Korridore (P50–P80 aus Komplexitäts-Signalen) gegen echte Token- & Kosten-Verbräuche und meldet systematischen Drift automatisch zurück.") +
        '<div class="kpi-4">' +
        '  <div class="card kpi-card"><div class="kpi-label">P50–P80 Trefferquote</div><div class="kpi-value" style="color:var(--studio-status-success);">78 %</div><div class="kpi-sub">Zielkorridor >= 75 %</div></div>' +
        '  <div class="card kpi-card"><div class="kpi-label">Systematischer Drift</div><div class="kpi-value" style="color:var(--studio-status-warning);">+9 %</div><div class="kpi-sub">Getrieben durch Visual-Captures</div></div>' +
        '  <div class="card kpi-card"><div class="kpi-label">Modell-1st-Pass-Quote</div><div class="kpi-value">88 %</div><div class="kpi-sub">Codex (m) 94% · Opus (m) 91%</div></div>' +
        '  <div class="card kpi-card"><div class="kpi-label">Kalibrierte Karten</div><div class="kpi-value">344</div><div class="kpi-sub">Letzte 30 Tage · Auto-Feedback aktiv</div></div>' +
        "</div>" +
        '<div class="card panel" style="margin-bottom:14px;">' +
        '  <div class="panel-head"><h3 class="panel-title">Komplexitäts-Klassen: Vorab-Schätzung vs. Ist-Median (30 Tage)</h3></div>' +
        '  <table class="data-table">' +
        "    <thead><tr><th>Klasse</th><th>Messbare Signale</th><th>Est. Token (P50–P80)</th><th>Ist-Median</th><th>Est. Kosten</th><th>Trefferquote</th><th>Kalibrierung</th></tr></thead>" +
        "    <tbody>" +
        CALIBRATION_TIERS.map(function (t) {
          return "<tr><td><strong>" + escapeHtml(t.tier) + "</strong></td><td class='muted'>" + escapeHtml(t.desc) + "</td><td>" + escapeHtml(t.estTok) + "</td><td><strong>" + escapeHtml(t.actualMed) + "</strong></td><td class='muted'>" + escapeHtml(t.estCost) + " (Ist " + escapeHtml(t.actualMedCost) + ")</td><td><strong>" + t.hitRate + "</strong> <span class='subtle'>(" + t.drift + ")</span></td><td><span class='badge " + t.statusCls + "'>" + escapeHtml(t.status) + "</span></td></tr>";
        }).join("") +
        "    </tbody>" +
        "  </table>" +
        "</div>" +
        '<div class="card panel">' +
        '  <div class="panel-head"><h3 class="panel-title">Verifikation einzelner Karten (Estimate vs. Actual &amp; Modell-Routing)</h3></div>' +
        '  <table class="data-table">' +
        "    <thead><tr><th>Card</th><th>Typ · Klasse</th><th>Vorab-Korridor</th><th>Ist-Verbrauch</th><th>Gewähltes Modell</th><th>Verifikation</th></tr></thead>" +
        "    <tbody>" +
        CALIBRATION_CARDS.map(function (c) {
          return "<tr><td class='mono'><a href='#task/" + c.id + "'><strong>" + c.id + "</strong></a></td><td>" + escapeHtml(c.type) + "</td><td class='muted'>" + escapeHtml(c.est) + "</td><td><strong>" + escapeHtml(c.actual) + "</strong></td><td>" + escapeHtml(c.model) + "</td><td><span class='badge " + c.cls + "'>" + escapeHtml(c.verdict) + "</span></td></tr>";
        }).join("") +
        "    </tbody>" +
        "  </table>" +
        "</div>";
    } else if (state.insightsTab === "tokens") {
      main.innerHTML =
        header +
        '<div class="kpi-4">' +
        '  <div class="card kpi-card"><div class="kpi-label">7d Token Total</div><div class="kpi-value">412.8M tok</div><div class="kpi-sub">91% Cache-Read-Anteil</div></div>' +
        '  <div class="card kpi-card"><div class="kpi-label">7d Spend</div><div class="kpi-value">$214.60</div><div class="kpi-sub">Ø $0.62 pro Journey</div></div>' +
        '  <div class="card kpi-card"><div class="kpi-label">Claude Share</div><div class="kpi-value">58 %</div><div class="kpi-sub">Concept, UI &amp; Policy</div></div>' +
        '  <div class="card kpi-card"><div class="kpi-label">Codex Share</div><div class="kpi-value">42 %</div><div class="kpi-sub">Backend &amp; Reliability</div></div>' +
        "</div>" +
        '<div class="card panel"><h3 class="panel-title">Token usage by model</h3>' +
        '  <table class="data-table"><thead><tr><th>Model</th><th>Journeys</th><th>Median tok / card</th><th>Cache Hit</th><th>1st-Pass</th></tr></thead><tbody>' +
        '  <tr><td><strong>Claude · opus-5.5 (m)</strong></td><td>128</td><td>1.75M tok</td><td>94%</td><td><span class="badge badge-success">91%</span></td></tr>' +
        '  <tr><td><strong>Claude · opus-5.5 (h)</strong></td><td>44</td><td>6.40M tok</td><td>92%</td><td><span class="badge badge-success">89%</span></td></tr>' +
        '  <tr><td><strong>Codex · gpt-6.2-sol (m)</strong></td><td>142</td><td>1.05M tok</td><td>89%</td><td><span class="badge badge-success">94%</span></td></tr>' +
        '  <tr><td><strong>Codex · gpt-6.2-sol (h)</strong></td><td>30</td><td>2.20M tok</td><td>88%</td><td><span class="badge badge-info">85%</span></td></tr>' +
        "  </tbody></table></div>";
    } else if (state.insightsTab === "graph") {
      main.innerHTML =
        header +
        '<div class="card panel"><h3 class="panel-title">Stage Flow &amp; Reopen Loops (239 Loops · 63 Escalations)</h3>' +
        '<p class="muted">Die meisten Rücksprünge entstehen zwischen <code>Build/test gate</code> → <code>In Progress</code> (148×) sowie bei fehlenden lokalen Baselines vor Start (<code>Preparation</code> → <code>Escalated</code>).</p>' +
        '<div style="display:flex;gap:8px;flex-wrap:wrap;"><span class="badge badge-success">1-Pass: 105 (30.5%)</span><span class="badge badge-warning">Loops: 239 (69.5%)</span><span class="badge badge-danger">Escalations: 63</span></div>' +
        "</div>";
    } else {
      var showOutlier = !state.insightsHideOutlier;
      var showHuman = !!state.insightsIncludeHumanReview;
      var visibleStages = INSIGHTS_STAGES.filter(function (s) {
        if (s.outlier && !showOutlier) return false;
        if (s.humanWait && !showHuman) return false;
        return true;
      });
      var maxMin = showOutlier ? 21600 : (showHuman ? 5904 : 1728);
      var sumLabel = showOutlier ? "15.3d" : (showHuman ? "6.6h" : "1.9h (nur System-Pipeline)");
      var leadMed = showHuman ? "12.8h" : "2.4h";
      var leadSub = showHuman ? "Mean 2.9d · End-to-End inkl. Human review" : "Mean 5.8h · System-Cycle-Time ohne Human review";
      var flowEff = showHuman ? "6.3%" : "38.4%";
      var flowSub = showHuman ? "Active ÷ End-to-End-Dauer" : "Active ÷ System-Dauer (ohne Human Wait)";

      function posPct(minutes) {
        if (state.insightsScale === "log") {
          var maxLog = Math.log10(maxMin + 1);
          return Math.min(98, Math.max(1, (Math.log10(minutes + 1) / maxLog) * 96));
        }
        return Math.min(98, Math.max(0.5, (minutes / maxMin) * 96));
      }

      var projects = [
        ["Agent Studio", "303", "12.8h"],
        ["Coding Agent Runner", "6", "1.1h"],
        ["Agent Studio Website", "0", "—"],
        ["Agent Studio Marketing", "0", "—"]
      ];

      main.innerHTML =
        header +
        bpNote("Vollständige Task-Journeys-Ansicht: Sowohl „Human review“ als auch der 15d-Ausreißer sind optional und per Default AUS — so siehst du sofort die echte System-Pipeline ohne menschliche Wartezeit-Verzerrung.") +
        '<div style="margin-bottom:10px;"><strong style="font-size:15px;color:var(--studio-fg-strong);">Task journeys</strong> <span class="muted" style="font-size:12.5px;">Stage durations and wait times for completed cards across 12 projects in Agent Orchestrator.</span></div>' +
        '<div class="card insights-filter-bar">' +
        '  <div class="ifb-group"><span class="ifb-label">Model</span><select class="context-select" id="insightsModelSel"><option value="all">All models</option><option value="opus">Claude Opus 5.5</option><option value="codex">Codex gpt-6.2-sol</option></select></div>' +
        '  <div class="ifb-group"><span class="ifb-label">Metric</span><div class="seg-tabs">' +
        [["lead", "Lead time"], ["active", "Active"], ["wait", "Wait"], ["flow", "Flow efficiency"]].map(function (m) {
          return '<button type="button" class="seg-tab ' + (state.insightsMetric === m[0] ? "active" : "") + '" data-imetric="' + m[0] + '">' + m[1] + "</button>";
        }).join("") +
        "  </div></div>" +
        '  <div class="ifb-group"><span class="ifb-label">Path</span><div class="seg-tabs">' +
        [["all", "All"], ["1pass", "1-pass"], ["loops", "Loops"], ["esc", "Escalated"]].map(function (p) {
          return '<button type="button" class="seg-tab ' + (state.insightsPath === p[0] ? "active" : "") + '" data-ipath="' + p[0] + '">' + p[1] + "</button>";
        }).join("") +
        "  </div></div>" +
        '  <div class="ifb-group"><span class="ifb-label">Change date (UTC)</span><input type="text" class="context-select" style="width:118px;" placeholder="mm/dd/yyyy" aria-label="Change date"></div>' +
        '  <button type="button" class="btn btn-sm" id="compareBeforeAfterBtn">&gt; Compare before vs after</button>' +
        "</div>" +
        '<div class="kpi-5">' +
        '  <div class="card kpi-card"><div class="kpi-label">Completed journeys</div><div class="kpi-value">344</div><div class="kpi-sub">344 in the window</div></div>' +
        '  <div class="card kpi-card"><div class="kpi-label">Lead time median</div><div class="kpi-value">' + leadMed + '</div><div class="kpi-sub">' + leadSub + '</div></div>' +
        '  <div class="card kpi-card"><div class="kpi-label">Middle 50%</div><div class="kpi-value">' + (showHuman ? "4.5h–2.5d" : "1.1h–6.4h") + '</div><div class="kpi-sub">' + (showHuman ? "P90 7.8d · P95 11.7d" : "P90 1.4d · P95 2.1d") + '</div></div>' +
        '  <div class="card kpi-card"><div class="kpi-label">Median flow efficiency</div><div class="kpi-value">' + flowEff + '</div><div class="kpi-sub">' + flowSub + '</div></div>' +
        '  <div class="card kpi-card"><div class="kpi-label">Loops and escalations</div><div class="kpi-value">239 / 63</div><div class="kpi-sub">344 with lane history</div></div>' +
        "</div>" +
        '<div class="card panel" style="margin-bottom:14px;">' +
        '  <div class="panel-head">' +
        '    <div><h3 class="panel-title">Typical journey profile</h3><div class="subtle" style="font-size:11.5px;">Whiskers mark P10 and P90, the box spans P25 to P75, and the line inside marks the median. Sum of stage medians: <strong>' + sumLabel + "</strong></div></div>" +
        '    <div style="display:flex;align-items:center;gap:10px;flex-wrap:wrap;">' +
        '      <label style="display:inline-flex;align-items:center;gap:5px;font-size:12px;cursor:pointer;"><input type="checkbox" id="humanReviewToggle" ' + (showHuman ? "checked" : "") + "> Human review einblenden</label>" +
        '      <label style="display:inline-flex;align-items:center;gap:5px;font-size:12px;cursor:pointer;"><input type="checkbox" id="outlierToggle" ' + (showOutlier ? "checked" : "") + "> Completed before reopen (15d) einblenden</label>" +
        '      <div class="seg-tabs"><button type="button" class="seg-tab ' + (state.insightsScale === "linear" ? "active" : "") + '" data-iscale="linear">Linear</button><button type="button" class="seg-tab ' + (state.insightsScale === "log" ? "active" : "") + '" data-iscale="log">Log</button></div>' +
        "    </div>" +
        "  </div>" +
        '  <div class="journey-ribbon">' +
        (showOutlier
          ? '<div class="ribbon-seg" style="width:2%;background:var(--studio-status-blue-soft);"></div>' +
            '<div class="ribbon-seg" style="width:98%;background:var(--studio-bg-subtle);">Completed before reopen · 15d (98.2% of ribbon)</div>'
          : (showHuman
              ? '<div class="ribbon-seg" style="width:10%;background:var(--studio-bg-subtle);">Queue 17m</div>' +
                '<div class="ribbon-seg" style="width:16%;background:var(--studio-status-info-soft);">Coding 37m</div>' +
                '<div class="ribbon-seg" style="width:14%;background:var(--studio-bg-subtle);">Post 35m</div>' +
                '<div class="ribbon-seg" style="width:60%;background:var(--studio-status-blue-soft);">Human review 4.7h</div>'
              : '<div class="ribbon-seg" style="width:4%;background:var(--studio-bg-subtle);">4m</div>' +
                '<div class="ribbon-seg" style="width:16%;background:var(--studio-bg-subtle);">Queue 17.5m</div>' +
                '<div class="ribbon-seg" style="width:33%;background:var(--studio-status-info-soft);">Coding 36.9m</div>' +
                '<div class="ribbon-seg" style="width:31%;background:var(--studio-bg-subtle);">Post-proc 34.9m</div>' +
                '<div class="ribbon-seg" style="width:6%;background:var(--studio-status-success-soft);">6.5m</div>' +
                '<div class="ribbon-seg" style="width:8%;background:var(--studio-status-blue-soft);">9.3m</div>' +
                '<div class="ribbon-seg" style="width:2%;background:var(--studio-bg-subtle);"></div>')) +
        "  </div>" +
        '  <div class="stage-row-full" style="font-weight:700;background:var(--studio-bg-elevated);"><span>Stage</span><span>Duration distribution (' + state.insightsScale + ")</span><span>Median</span><span>IQR</span><span>P90</span><span>Wait %</span></div>" +
        visibleStages.map(function (s) {
          var p10 = posPct(s.p10Min);
          var p25 = posPct(s.p25Min);
          var med = posPct(s.medMin);
          var p75 = posPct(s.p75Min);
          var p90 = posPct(s.p90Min);
          return (
            '<div class="stage-row-full">' +
            '  <div><strong>' + escapeHtml(s.name) + '</strong><div class="subtle" style="font-size:11px;">' + s.cards + "</div></div>" +
            '  <div class="stage-track">' +
            '    <div class="whisker-line" style="left:' + p10 + '%;width:' + Math.max(1, p90 - p10) + '%;"></div>' +
            '    <div class="box-iqr" style="left:' + p25 + '%;width:' + Math.max(1.5, p75 - p25) + '%;"></div>' +
            '    <div class="median-tick" style="left:' + med + '%;"></div>' +
            "  </div>" +
            "  <strong>" + s.median + "</strong>" +
            '  <span class="muted">' + s.iqr + "</span>" +
            '  <span class="muted">' + s.p90 + "</span>" +
            '  <span class="muted">' + s.wait + "</span>" +
            "</div>"
          );
        }).join("") +
        "</div>" +
        '<div class="card panel">' +
        '  <div class="panel-head"><h3 class="panel-title">Projects</h3></div>' +
        '  <table class="data-table">' +
        "    <thead><tr><th>Project</th><th>Completed journeys</th><th>Lead time median</th><th></th></tr></thead>" +
        "    <tbody>" +
        projects.map(function (pr) {
          return "<tr><td><strong>" + pr[0] + "</strong></td><td>" + pr[1] + "</td><td class='muted'>" + pr[2] + "</td><td style='text-align:right;'><button type='button' class='btn btn-sm' data-open-proj-ins='" + pr[0] + "'>Open insights</button></td></tr>";
        }).join("") +
        "    </tbody>" +
        "  </table>" +
        "</div>";
    }

    main.querySelectorAll("[data-itab]").forEach(function (b) {
      b.addEventListener("click", function () { state.insightsTab = b.getAttribute("data-itab"); render(); });
    });
    main.querySelectorAll("[data-iwin]").forEach(function (b) {
      b.addEventListener("click", function () { state.insightsWindow = b.getAttribute("data-iwin"); render(); });
    });
    main.querySelectorAll("[data-imetric]").forEach(function (b) {
      b.addEventListener("click", function () { state.insightsMetric = b.getAttribute("data-imetric"); render(); });
    });
    main.querySelectorAll("[data-ipath]").forEach(function (b) {
      b.addEventListener("click", function () { state.insightsPath = b.getAttribute("data-ipath"); render(); });
    });
    main.querySelectorAll("[data-iscale]").forEach(function (b) {
      b.addEventListener("click", function () { state.insightsScale = b.getAttribute("data-iscale"); render(); });
    });
    var hrt = document.getElementById("humanReviewToggle");
    if (hrt) hrt.addEventListener("change", function (e) { state.insightsIncludeHumanReview = e.target.checked; render(); });
    var ot = document.getElementById("outlierToggle");
    if (ot) ot.addEventListener("change", function (e) { state.insightsHideOutlier = !e.target.checked; render(); });
    var relBtn = document.getElementById("insightsReloadBtn");
    if (relBtn) relBtn.addEventListener("click", function () { showToast("Insights aktualisiert"); });
    var cmpBA = document.getElementById("compareBeforeAfterBtn");
    if (cmpBA) cmpBA.addEventListener("click", function () { showToast("Compare before vs after: Change Date eingeben"); });
    main.querySelectorAll("[data-open-proj-ins]").forEach(function (b) {
      b.addEventListener("click", function () { showToast("Projekt-Filter: " + b.getAttribute("data-open-proj-ins")); });
    });
    bindSectionCtxTriggers(main, "insights");
  }

  // 10. Operations & Operator Decision/Intervention Scenarios
  function renderOperationsPage(main) {
    var groups = [
      { id: "scenarios", label: "Operator-Szenarien (6)" },
      { id: "hosts", label: "Hosts & Runners (3)" },
      { id: "recovery", label: "Recovery & Incidents (2)" },
      { id: "config", label: "Guardrails & Policies" }
    ];
    var cats = [
      { id: "all", label: "Alle (6)" },
      { id: "quota", label: "Quota" },
      { id: "runner", label: "Runner & Leases" },
      { id: "budget", label: "Budget & Loops" },
      { id: "security", label: "Security" },
      { id: "policy", label: "Prompts & Policy" }
    ];

    var filteredSc = OPERATOR_SCENARIOS.filter(function (s) {
      return state.opsScenarioCat === "all" || s.cat === state.opsScenarioCat;
    });

    var execCount = Object.keys(state.opsExecuted).length;

    var tabContent = "";
    if (state.opsGroup === "hosts") {
      tabContent =
        '<div class="card panel">' +
        '  <div class="panel-head"><h3 class="panel-title">Runner Fleet &amp; Slots (1 / 28 Remote aktiv · 1 Stale)</h3><button type="button" class="btn btn-sm btn-primary" data-jump-sc="SC-2">Zu Lease-Szenario SC-2 →</button></div>' +
        '  <table class="data-table"><thead><tr><th>Host / Runner</th><th>Slots</th><th>Aktive Karte</th><th>Status</th><th>CPU / RAM</th></tr></thead><tbody>' +
        '    <tr><td class="mono"><strong>runner_bac5bc</strong></td><td class="mono">slot-1 (aktiv) · slot-2 (stale)</td><td class="mono"><a href="#task/AGT-5127">AGT-5127</a> / <a href="#task/AGT-4852">AGT-4852</a></td><td><span class="badge badge-danger">1 Stale Lease (14m)</span></td><td class="mono muted">24% / 3.4 GB</td></tr>' +
        '    <tr><td class="mono"><strong>runner_72fa11</strong></td><td class="mono">0 / 12 belegt</td><td>— (Standby bereit)</td><td><span class="badge badge-success">Healthy · Idle</span></td><td class="mono muted">6% / 0.9 GB</td></tr>' +
        '    <tr><td class="mono"><strong>scheduler-watchdog</strong></td><td class="mono">Daemon</td><td>Lease &amp; Quota Telemetry</td><td><span class="badge badge-info">15s Tick aktiv</span></td><td class="mono muted">2% / 0.3 GB</td></tr>' +
        "  </tbody></table>" +
        "</div>";
    } else if (state.opsGroup === "recovery") {
      tabContent =
        '<div class="card">' +
        '  <table class="data-table">' +
        "    <thead><tr><th>Card</th><th>Kind</th><th>Reason (complete, no mid-timestamp cutoff)</th><th>Since</th><th>Intervention</th></tr></thead>" +
        "    <tbody>" +
        '      <tr><td class="mono"><strong>AGT-4852</strong></td><td><span class="badge badge-warning">Review infrastructure</span></td><td>[environmental] Auto Review had no active owner for 30 minutes. Last run completed at 2026-12-10 08:14 UTC.</td><td>5d</td><td><button type="button" class="btn btn-sm btn-primary" data-jump-sc="SC-2">SC-2 öffnen →</button></td></tr>' +
        '      <tr><td class="mono"><strong>AGT-5052</strong></td><td><span class="badge badge-warning">Integration</span></td><td>Remote runner retained unsecured worktree at <code>/home/agent/runner-work/PROJ-002/worktrees/AGT-5052</code> after workflow-permission rejection.</td><td>12h</td><td><button type="button" class="btn btn-sm btn-primary" data-jump-sc="SC-4">SC-4 öffnen →</button></td></tr>' +
        "    </tbody>" +
        "  </table>" +
        "</div>";
    } else if (state.opsGroup === "config") {
      tabContent =
        '<div class="card panel">' +
        '  <div class="panel-head"><h3 class="panel-title">Aktive Operator-Guardrails &amp; Schwellwerte</h3><span class="badge badge-success">Durchgesetzt</span></div>' +
        '  <table class="data-table"><thead><tr><th>Policy</th><th>Schwellwert / Regel</th><th>Verhalten bei Überschreitung</th><th>Referenz</th></tr></thead><tbody>' +
        '    <tr><td><strong>Coding Admission &amp; Tail Cap</strong></td><td class="mono">85 % Default · 98 % letzte 6h vor Reset</td><td>Leitet neue Runs auf Provider mit freiem Weekly-Budget (z. B. Codex d7bc8b)</td><td class="mono"><a href="#task/AGT-5114">AGT-5114</a></td></tr>' +
        '    <tr><td><strong>Metered Account Schutz</strong></td><td class="mono">Hard Cap $0 auf Pay-as-you-go</td><td>Kein automatischer Überlauf auf kostenpflichtige API-Keys ohne Owner-Bestätigung</td><td class="mono">SC-1 / QD-D4</td></tr>' +
        '    <tr><td><strong>Orphaned Lease Watchdog</strong></td><td class="mono">15m Heartbeat-Timeout</td><td>Markiert Slot als stale + bereitet SC-2 Pre-Checks (Git-Lock &amp; PID-Probe) vor</td><td class="mono"><a href="#task/AGT-4852">AGT-4852</a></td></tr>' +
        '    <tr><td><strong>Runaway Budget Brake</strong></td><td class="mono">&gt;130 % über kalibriertem P80-Korridor</td><td>Soft-Pause + Live-Steer-Prompt statt blindem Token-Verbrauch</td><td class="mono">SC-3 / UI-D11</td></tr>' +
        "  </tbody></table>" +
        "</div>";
    } else {
      tabContent =
        '<div class="board-toolbar" style="margin-bottom:10px;">' +
        '  <div style="display:flex;gap:6px;flex-wrap:wrap;">' +
        cats.map(function (c) {
          return '<button type="button" class="btn btn-sm ' + (state.opsScenarioCat === c.id ? "btn-primary" : "") + '" data-sc-cat="' + c.id + '">' + escapeHtml(c.label) + "</button>";
        }).join("") +
        "  </div>" +
        '  <span class="subtle" style="font-size:12px;">' + execCount + " aktive Intervention(en) ausgeführt · Alle Aktionen per Dry-Run &amp; Rollback abgesichert</span>" +
        "</div>" +
        '<div class="scenario-grid">' +
        filteredSc.map(function (sc) {
          var selKey = state.opsSelectedOption[sc.id] || "A";
          var execState = state.opsExecuted[sc.id];
          var isDry = state.opsDryRunId === sc.id;
          var isHi = state.opsActiveScenario === sc.id;
          return (
            '<article class="card scenario-card ' + (isHi ? "highlighted" : "") + '" id="scenario-' + sc.id + '">' +
            '  <div class="scenario-head">' +
            '    <div>' +
            '      <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;margin-bottom:4px;">' +
            '        <span class="mono" style="font-weight:700;">' + sc.id + "</span>" +
            '        <span class="badge ' + sc.sevCls + '">' + escapeHtml(sc.severity) + "</span>" +
            '        <span class="badge badge-neutral">' + escapeHtml(sc.catLabel) + "</span>" +
            '        <a href="' + sc.targetRoute + '" class="badge badge-blue mono">' + escapeHtml(sc.targetTask) + " ↗</a>" +
            (execState ? '<span class="badge badge-success">✓ Ausgeführt (Option ' + escapeHtml(execState.option) + ")</span>" : "") +
            "      </div>" +
            '      <h3 style="margin:0;font-size:15px;">' + escapeHtml(sc.title) + "</h3>" +
            "    </div>" +
            "  </div>" +
            '  <p class="muted" style="margin:6px 0 0;font-size:12.5px;"><strong>Auslöser:</strong> ' + escapeHtml(sc.trigger) + "</p>" +
            '  <div class="scenario-guardrails">' +
            sc.guardrails.map(function (g) {
              return '<span class="badge badge-success" style="font-weight:500;">' + escapeHtml(g) + "</span>";
            }).join("") +
            "  </div>" +
            '  <div class="scenario-options">' +
            sc.options.map(function (o) {
              var isSel = selKey === o.key;
              return (
                '<button type="button" class="scenario-opt ' + (isSel ? "selected" : "") + '" data-sc-opt="' + sc.id + '" data-opt-key="' + o.key + '">' +
                '  <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;"><strong>Option ' + o.key + '</strong>' + (o.recommended ? '<span class="badge badge-blue">Empfohlen</span>' : "") + "</div>" +
                '  <div style="font-size:12px;font-weight:600;color:var(--studio-fg-strong);">' + escapeHtml(o.label) + "</div>" +
                '  <div class="subtle" style="font-size:11px;">Wirkung: ' + escapeHtml(o.impact) + "</div>" +
                "</button>"
              );
            }).join("") +
            "  </div>" +
            (isDry
              ? '<div class="scenario-dryrun-box"><strong>Dry-Run Simulation (Option ' + escapeHtml(selKey) + '):</strong> ' + escapeHtml(sc.dryRunNotes) + "</div>"
              : "") +
            '  <div class="scenario-footer">' +
            '    <div style="display:flex;gap:8px;flex-wrap:wrap;">' +
            '      <button type="button" class="btn btn-sm" data-sc-dryrun="' + sc.id + '">' + (isDry ? "Dry-Run schließen" : "Dry-Run prüfen") + "</button>" +
            (execState
              ? '<button type="button" class="btn btn-sm btn-danger-soft" data-sc-undo="' + sc.id + '">↺ Rollback / Rückgängig</button>'
              : '<button type="button" class="btn btn-sm btn-primary" data-sc-exec="' + sc.id + '">Intervention ausführen (Option ' + escapeHtml(selKey) + ")</button>") +
            '      <button type="button" class="btn btn-sm" data-sc-chat="' + sc.id + '">Im Companion besprechen</button>' +
            "    </div>" +
            '    <a href="' + sc.targetRoute + '" class="subtle" style="font-size:12px;">Zur Karte ' + escapeHtml(sc.targetTask) + " →</a>" +
            "  </div>" +
            "</article>"
          );
        }).join("") +
        '  <div class="card panel">' +
        '    <div class="panel-head"><h3 class="panel-title">Operator Audit-Log (' + state.opsAuditLog.length + ' Einträge)</h3><span class="badge badge-neutral">Reversible Actions</span></div>' +
        state.opsAuditLog.map(function (entry) {
          return (
            '<div class="ov-activity-item">' +
            '  <div><span class="mono"><strong>' + escapeHtml(entry.scId) + '</strong></span> · <span class="badge badge-neutral">' + escapeHtml(entry.action) + "</span> <strong>" + escapeHtml(entry.title) + '</strong> — <span class="muted">' + escapeHtml(entry.optionLabel) + "</span></div>" +
            '  <span class="subtle mono" style="flex-shrink:0;">' + escapeHtml(entry.time) + "</span>" +
            "</div>"
          );
        }).join("") +
        "  </div>" +
        "</div>";
    }

    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Operations &amp; Operator-Szenarien</h1><span class="page-subtitle">Production 0.9.5 · 6 Playbooks für Entscheidungen &amp; Interventionen</span></div>' +
      '  <div class="page-header-actions">' +
      '    <div class="seg-tabs">' +
      groups.map(function (g) {
        return '<button type="button" class="seg-tab ' + (state.opsGroup === g.id ? "active" : "") + '" data-og="' + g.id + '">' + g.label + "</button>";
      }).join("") +
      "    </div>" +
      "  </div>" +
      "</div>" +
      bpNote("Operations-Vorgabe: 10 flache Sub-Tabs in 4 logische Gruppen konsolidiert + eigenständige Operator-Szenarien (Quota-Shift, Lease-Reclaim, Budget-Brake, Worktree-Security, Baseline-Recovery, Prompt-Rollout) mit Guardrails, Dry-Run-Simulation, Ausführung & 1-Klick-Rollback.") +
      '<div class="kpi-4">' +
      '  <div class="card kpi-card"><div class="kpi-label">SZENARIO-PLAYBOOKS</div><div class="kpi-value">6 bereit</div><div class="kpi-sub">' + execCount + " aktuell ausgeführt · Rollback-fähig</div></div>" +
      '  <div class="card kpi-card"><div class="kpi-label">INFRA ESCALATIONS</div><div class="kpi-value" style="color:var(--studio-status-warning);">2</div><div class="kpi-sub">AGT-4852 (SC-2) · AGT-5052 (SC-4)</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">RUNNER SLOTS</div><div class="kpi-value">17 free</div><div class="kpi-sub">remote 1/28 active · Standby ok</div></div>' +
      '  <div class="card kpi-card"><div class="kpi-label">QUOTA &amp; GUARDRAILS</div><div class="kpi-value" style="color:var(--studio-status-success);">Aktiv</div><div class="kpi-sub">Claude 9a2c11 bei 74 % · Codex 14 %</div></div>' +
      "</div>" +
      tabContent;

    main.querySelectorAll("[data-og]").forEach(function (b) {
      b.addEventListener("click", function () { state.opsGroup = b.getAttribute("data-og"); render(); });
    });
    main.querySelectorAll("[data-sc-cat]").forEach(function (b) {
      b.addEventListener("click", function () { state.opsScenarioCat = b.getAttribute("data-sc-cat"); render(); });
    });
    main.querySelectorAll("[data-jump-sc]").forEach(function (b) {
      b.addEventListener("click", function () {
        state.opsGroup = "scenarios";
        state.opsActiveScenario = b.getAttribute("data-jump-sc");
        render();
      });
    });
    main.querySelectorAll("[data-sc-opt]").forEach(function (b) {
      b.addEventListener("click", function () {
        var scId = b.getAttribute("data-sc-opt");
        var key = b.getAttribute("data-opt-key");
        state.opsSelectedOption[scId] = key;
        state.opsActiveScenario = scId;
        render();
      });
    });
    main.querySelectorAll("[data-sc-dryrun]").forEach(function (b) {
      b.addEventListener("click", function () {
        var scId = b.getAttribute("data-sc-dryrun");
        state.opsDryRunId = state.opsDryRunId === scId ? null : scId;
        state.opsActiveScenario = scId;
        render();
      });
    });
    main.querySelectorAll("[data-sc-exec]").forEach(function (b) {
      b.addEventListener("click", function () {
        var scId = b.getAttribute("data-sc-exec");
        var sc = OPERATOR_SCENARIOS.filter(function (x) { return x.id === scId; })[0];
        var selKey = state.opsSelectedOption[scId] || "A";
        var optObj = sc ? sc.options.filter(function (o) { return o.key === selKey; })[0] : null;
        var nowLabel = "Jetzt · UTC";
        state.opsExecuted[scId] = { option: selKey, time: nowLabel, label: optObj ? optObj.label : "" };
        state.opsAuditLog.unshift({
          time: nowLabel,
          scId: scId,
          title: sc ? sc.title : scId,
          action: "Ausgeführt (Opt " + selKey + ")",
          optionLabel: optObj ? optObj.label : "",
          reversible: true
        });
        state.opsActiveScenario = scId;
        render();
        showToast(scId + " · Option " + selKey + " ausgeführt (Demo)");
      });
    });
    main.querySelectorAll("[data-sc-undo]").forEach(function (b) {
      b.addEventListener("click", function () {
        var scId = b.getAttribute("data-sc-undo");
        var sc = OPERATOR_SCENARIOS.filter(function (x) { return x.id === scId; })[0];
        delete state.opsExecuted[scId];
        state.opsAuditLog.unshift({
          time: "Jetzt · UTC",
          scId: scId,
          title: sc ? sc.title : scId,
          action: "Rollback",
          optionLabel: "Zustand vor Intervention wiederhergestellt",
          reversible: false
        });
        render();
        showToast(scId + " · Rollback ausgeführt (Demo)");
      });
    });
    main.querySelectorAll("[data-sc-chat]").forEach(function (b) {
      b.addEventListener("click", function () {
        var scId = b.getAttribute("data-sc-chat");
        var sc = OPERATOR_SCENARIOS.filter(function (x) { return x.id === scId; })[0];
        var label = scId + " · " + (sc ? sc.catLabel : "Intervention");
        state.companion.pinnedContext["operations"] = label;
        state.globalDrawerOpen = true;
        state.companionTab = "sessions";
        var sess = spawnParallelSession("operations", "explain", label);
        appendChatExchange("operations", sess.id, "Prüfe Operator-Szenario " + scId + ": " + (sc ? sc.trigger : "") + " Was wären Nebenwirkungen von Option " + (state.opsSelectedOption[scId] || "A") + "?");
        saveCompanionState();
        render();
      });
    });
  }

  // 11. Style System (Complete R1-R9 incl. R6 + Doc Type chips)
  function renderStyleSystemPage(main) {
    var swatches = [
      { name: "Canvas", token: "--studio-bg-editor", bg: "var(--studio-bg-editor)" },
      { name: "Surface", token: "--studio-bg-surface", bg: "var(--studio-bg-surface)" },
      { name: "Accent", token: "--studio-accent", bg: "var(--studio-accent)" },
      { name: "Success", token: "--studio-status-success", bg: "var(--studio-status-success)" },
      { name: "Attention", token: "--studio-status-warning", bg: "var(--studio-status-warning)" }
    ];
    var rules = [
      ["R1", "Left accents reserved for navigation", "Only active sidebar item uses colored left marker.", "Pass"],
      ["R2", "Full-width operational views", "Operational views use available width.", "Pass"],
      ["R3", "Counts reconcile", "Parent count equals sum of visible children (Decisions 27 = 12+15, Documents 87 aktiv = 3+36+22+26; Archiv 64 optional).", "Pass"],
      ["R4", "Current attention & settled history", "Active holds use acute tone; settled history neutral.", "Pass"],
      ["R5", "Light and dark parity", "Shared CSS tokens govern both appearances.", "Pass"],
      ["R6 (NEU)", "One primary surface per task type", "Task Detail adapts to task type; one source of truth per decision.", "Proposed"],
      ["R7", "Flat administration", "Rows use available width and show each fact once.", "Pass"],
      ["R8", "Keyboard-safe scrolling", "Scrollable panels retain clear focus rings & keyboard navigation.", "Pass"],
      ["R9", "Shared lane presentation", "One source defines lane names and semantic tones.", "Pass"]
    ];

    main.innerHTML =
      '<div class="page-header">' +
      '  <div class="page-header-left"><h1 class="page-title">Style system</h1><span class="page-subtitle">Tokens, badge grammar &amp; hard rules R1–R9</span></div>' +
      '  <div class="page-header-actions"><span class="badge badge-success">R3 Audit: All counts reconciled</span></div>' +
      "</div>" +
      bpNote("Style-System-Vorgabe: Fehlende Regel R6 ergänzt, R3-Zählerabgleich erfüllt und „Document types“ als echte Chips statt ungestyltem Fließtext dargestellt.") +
      '<div class="card panel" style="margin-bottom:14px;">' +
      '  <div class="panel-head"><h3 class="panel-title">Semantic tokens &amp; Document type chips</h3></div>' +
      '  <div class="swatch-grid" style="margin-bottom:12px;">' +
      swatches.map(function (s) {
        return '<div class="swatch-card"><div class="swatch-chip" style="background:' + s.bg + ';"></div><div><div style="font-weight:600;font-size:12px;">' + s.name + '</div><div class="subtle mono" style="font-size:10.5px;">' + s.token + "</div></div></div>";
      }).join("") +
      "  </div>" +
      '  <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;">' +
      '    <strong style="font-size:12px;margin-right:4px;">Document types:</strong>' +
      renderDocTypeBadge("Plan") + renderDocTypeBadge("Decision") + renderDocTypeBadge("Research") + renderDocTypeBadge("Guide") + renderDocTypeBadge("Story") +
      "  </div>" +
      "</div>" +
      '<div class="card">' +
      '  <table class="data-table">' +
      "    <thead><tr><th>Rule</th><th>Standard</th><th>Implementation</th><th>Audit</th></tr></thead>" +
      "    <tbody>" +
      rules.map(function (r) {
        return "<tr><td class='mono'><strong>" + r[0] + "</strong></td><td><strong>" + r[1] + "</strong></td><td class='muted'>" + r[2] + "</td><td><span class='badge " + (r[3] === "Pass" ? "badge-success" : "badge-accent") + "'>" + r[3] + "</span></td></tr>";
      }).join("") +
      "    </tbody>" +
      "  </table>" +
      "</div>";
  }

  initShellControls();
  window.addEventListener("hashchange", function () {
    state.taskViewTab = "primary";
    state.taskTraceOpen = false;
    state.briefSubTab = "docs";
    state.pipelineSubTab = "pipeline";
    state.editingPrompt = false;
    state.zoomCapture = null;
    render();
  });
  render();
})();
