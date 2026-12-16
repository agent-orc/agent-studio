# Agent Studio UI-Verbesserungsrunde (`agt-ui-next`) — Entwicklungs-Handoff

**Stand:** 16. Dezember 2026  
**Bezug:** Live v0.9.5 (`AGT-5114` / `AGT-W3502`, `AGT-5127`, `AGT-4930`, `AGT-4937`, `AGT-4979`, `DEC-INST-159`, `AGT-4852`)  
**Repo-Zielpfad:** `docs/ui-next-blueprint/` (im Checkout `agent-taskboard-dev/`)  
**Umfang:** 17 Design-Entscheidungen (`UI-D1`–`UI-D17`) · 12 Umsetzungs-Tasks (`UI-1`–`UI-12`) · Gesamtkorridor **20.0M–34.0M tok · \$15.25–\$27.05** (P50–P80 kalibriert)

---

## 1. Anti-`AGT-4930`-Regel: Zuerst ins Repo committen

`AGT-4930` wurde blockiert, weil Remote-Runner keinen Zugriff auf lokale Session-/Scratch-Verzeichnisse hatten. Deshalb gilt verbindlich:

1. Alle Blueprint-Dateien werden zuerst auf einem Branch im Produkt-Repo (`agent-taskboard-dev/`) unter **`docs/ui-next-blueprint/`** eingecheckt.
2. Keine AGT-Karte darf auf lokale Host-Pfade verweisen — alle Task-Briefs referenzieren ausschließlich Repo-Pfade (`docs/ui-next-blueprint/...`) und den Commit-Hash.
3. `serve.js` ist nur ein optionaler lokaler Preview-Helfer (für statisches Hosting/Dev-Browser unter `127.0.0.1:4173`) und wird für AGT-Karten nicht als Laufzeit-Abhängigkeit benötigt.

---

## 2. Inhalt des Blueprint-Pakets (`docs/ui-next-blueprint/`)

| Datei | Zweck |
|---|---|
| `README.md` | Einstieg, Warum Inc 4 die kanonische Hauptversion ist, und das 5-Phasen-Vorgehen |
| `index.html` | Hub-Einstieg zwischen interaktivem Prototyp, Entscheidungsdossier und Design-Regeln |
| `tokens.css` | Gemeinsame Design-Tokens (Light & Dark Mode) fuer alle HTML-Seiten |
| `prototype.html`, `prototype.css`, `prototype.js` | Klickbarer Inc-4 UI-Prototyp (zero dependencies, `file://`- und HTTP-kompatibel, Light & Dark Mode) |
| `inc4-views.js` | Vollstaendige Ansichten fuer alle 12 weiteren Sidebar-Routen (0 Platzhalter auf allen 19 Routen) |
| `delivery-status.js` | Verifizierter Live-Abgleich 16.12.2026 (`AGT-5018..5132` vs. `UI-1..UI-12` Delta) |
| `decisions.html`, `decisions.css`, `decisions.js` | Interaktives Entscheidungsdossier (`UI-D1`-`UI-D17`, `UI-1`-`UI-12`, Export als Markdown/JSON) |
| `DECISIONS.md` | Eingefrorener Stand aller 17 Entscheidungen (`UI-D1`-`UI-D17`) |
| `HANDOFF.md` | Dieses Handoff-Dokument (Invariants, Datenvertrag, Live-Abgleich, Wellenplan, Runbook) |
| `cards/manifest.json` | Maschinenlesbares Manifest aller 12 Tasks (`UI-1`-`UI-12`) |
| `cards/UI-01.md` ... `cards/UI-12.md` | Fertige Karten-Briefs mit Scope, Abgrenzung, Datenvertrag & Abnahmekriterien |

---

## 3. Verbindliche Design- & Architektur-Invariants

1. **Regel `R3` (Counts reconcile):** Sidebar-Badges, Topbar (`Needs you 27`), Tab-Köpfe und Listen-Zähler lesen aus einem gemeinsamen Store-Selector:
   - **Decisions:** `12 Escalated + 15 Human review = 27`
   - **Documents:** `87` aktive Dokumente; `64` archivierte Einträge werden über den Header-Scope-Switch **`Aktiv (87) | Archiv (64)`** getrennt und zählen nicht in den Aktiv-Badge.
2. **Neue Regel `R6`:** *„One primary surface per task type, one source of truth per decision.“* (Schließt die Lücke zwischen `R5` und `R7` im Style System.)
3. **Empfohlen ≠ Bestätigt:** Vorausgewählte Agenten-Empfehlungen bleiben bis zur expliziten Owner-Bestätigung als `offen` markiert; Report-Reader und Decision-Rail bzw. `#decisions`-Cockpit teilen denselben State (`AGT-5114` / `AGT-W3502`).
4. **Kein `Open in VS Code`, kein 9.000 px Fließtext-Extrakt, kein leerer Kosten-Tab:**
   - Jeder Task hat **5 garantierte Standard-Tabs** (Primary-Tab je Typ + `Brief & Prompts`, `Review & Evidence`, `Pipeline & Gantt`, `Code (N)` / `Artefakte (N)`), auch wenn eine Karte `Escalated` ist (`AGT-4930`).
   - Kosten, `In / Out / Cache Ratio` und der 5-Schritte-Modell-Entscheidungsweg verteilen sich kontextgerecht auf Header-Badge, KPI-Tile, Gantt-Spalten und Live-Chart.
5. **6 Task-Typen mit eigenen Lifecycles & ruhigem 2-Zeilen-Header:**
   - `Concept / Report` (Nicht-Code), `Engineering / Bug` (Code), `Prototype / Visual UI` (Hybrid), `Research / Audit` (Eval), `General / Change` (Prompts, Docs & Policies mit expliziter Steward-Qualifizierung), `Ops / Intervention` (Infra).
6. **Einheitlicher Stepper-Stil + benannte Teammitglieder mit Icons (`TEAM_MEMBERS`):**
   - `#decisions` nutzt das Master-Detail `Split | Table` Decision-Cockpit mit dem 4-stufigen `.team-stepper` (`Qualifiziert → Autor → Prüfung → Jetzt dran`), grünem Check-Overlay auf erledigten Schritten, gestrichelter Markierung bei offenen Reviews (`AGT-4930`) und Klick-Rückfrage (`data-ask-member`) in den Companion.
   - Task-`.lifecycle-stepper` zeigt je Schritt kompakt Icon + Name des zuständigen Teammitglieds; `Pipeline & Gantt` zeigt `.gantt-role-chip` mit Mini-Icon + Name + Rolle je Phase.
7. **Quality-Gates:** Light- & Dark-Mode-Parität, Desktop `1440px` + Mobile `390px` ohne Clipping/Horizontal-Overflow, `0` Console-/Runtime-Errors, Tests auf dem Remote-Gate.

---

## 4. Backend-/Store-Datenvertrag (Mindest-APIs & Felder)

| Bereich | Benötigte Datenstruktur / Selector | Genutzt in |
|---|---|---|
| **Task Shell & Typ** | `task.type` (`concept \| code \| prototype \| research \| general \| ops`), `task.codeMode`, `task.lifecycleSteps[]` (`label`, `state: done\|current\|escalated\|pending`, `ownerId`) | `UI-1`, `UI-2`, `UI-10`, `UI-12` |
| **Team Members** | `TeamMember` (`id`, `name`, `role`, `shortRole`, `kind: agent\|human`, `tone`, `icon`); Handover `{ qualifiedBy, author, reviewer, reviewerPending?, waitingOn, handoffNext }` | `UI-4`, `UI-10`, `UI-12` |
| **R3 Count Selector** | Einheitlicher Selector für `taskboardActive`, `decisionsTotal` (`escalated + humanReview`), `documentsActive` (`87`) vs. `documentsArchived` (`64`) | `UI-3`, `UI-4`, `UI-12` |
| **Decisions & Standing Grants** | `DecisionItem` inkl. `team`, `category`, `waitHours`, `evidenceSummary`, `pipelineSummary`, `options[]`, `standingGrants[]`, Synchronisation mit Concept-Dossier (`UI-D*` / `QD-D*`) | `UI-1`, `UI-4`, `UI-12` |
| **Companion & Sessions** | `supplements[]` (`category`, `sectionAnchor`, `carryToNextRound`), `feedbackRounds[]`, `parallelSessions[]` (`mode: explain\|analyze\|review`, `pinnedContext`) | `UI-7` |
| **Estimates & Telemetry** | `complexity: S\|M\|L` + 5 Signale, `tokensBand` (`P50–P80`), `costBand`, `tokSplit` (`inTok`, `outTok`, `cacheTok`, `cachePct`), `modelTrace[5]`, 30-Tage-Kalibrierungs-Metriken (`Insights`) | `UI-8`, `UI-10`, `UI-12` |
| **In-Place Code & Evidence** | `tree[]` / `diff` / `fulltext`, `modules[]` (`loc`, `sizeKb`), `dependencies[]` (`callSites`), `aspects[]`, `visualCaptures[]` | `UI-1`, `UI-9`, `UI-10` |
| **Documents & Scope** | `scope: active\|archived`, `docType` (Badge/Icon-Mapping), Cross-Scope-Suchtreffer-Zähler | `UI-4`, `UI-6`, `UI-12` |
| **Operations Playbooks** | 6 Playbooks (`SC-1`..`SC-6`) mit `guardrails[]`, `options[]`, `dryRun()`, `execute()`, `rollback()`, `auditLog[]` | `UI-11` |

---

## 5. Abgrenzung zu laufenden / bestehenden AGT-Karten

| Bestand / Key | Status | Rolle / Abgrenzung zur UI-Runde |
|---|---|---|
| `AGT-5127` | `6-completed` | Bereits geliefert (Resource-Banner bleiben beim Reload stabil); `UI-3`/`UI-10` bauen auf stabilem Banner auf. |
| `AGT-5018..5028` | `6-completed` | Komplette Inc-3-Kernwelle geliefert (Concept Review an Karte, Shell/Tokens, Work/Context/Run, Chronicler, Concept Preview, Hover-Kosten). |
| `AGT-5077..5094`, `5115..5118` | `6-completed` | Inc-3-Parity-Pass & Workspace-Scoping geliefert; `UI-3`/`UI-4`/`UI-5`/`UI-6` setzen gezielt das verbleibende UI-Next-Delta auf. |
| `AGT-5131` | `1-preparation` | **Direkte Schnittstelle zu `UI-4` / `UI-12`:** Decisions Workspace Concept & Interactive Review Example; vor Anlage von `UI-4`/`UI-12` abstimmen bzw. vereinen. |
| `AGT-4930` | `5e-escalated` | Adressiert vNext-Kartenvereinfachung; `UI-2`/`UI-9`/`UI-12` definieren die einheitliche Escalated-Task-Shell + Team-Handover. |
| `AGT-4937` | `1-preparation` | **Direkte Schnittstelle (`UI-D7`):** Shared Canvas + Context-Panel wird gemeinsam mit `UI-1`/`UI-2` als eine Reader-Komponente umgesetzt. |
| `AGT-5007..5012`, `AGT-5097..5108` | `6-completed` / `0-backlog` | Basis-Chat-Turns (`5097..5105`) geliefert; Side-Sheet/Handover (`5099`, `5102`, `5103`) offen -> `UI-7` integriert Companion/Parallel-Sessions entlang dieses Vertrags. |
| `AGT-4768` | `5-human-review` | Goals-Weiterentwicklung im Human Review (nur Shell/Header-Alignment durch `UI-3`). |
| `AGT-W60`, `AGT-W3490`, `AGT-W3500` | Dossiers | Bilden das bestehende Regelwerk `R1-R9`; diese Runde ergaenzt `R6` und erzwingt `R3`. |

---

## 6. 3-Wellen-Umsetzungsplan (`UI-1`–`UI-12`)

| Welle | Tasks | Fokus | Korridor |
|---|---|---|---|
| **Welle 1 · Fundament** | `UI-3`, `UI-1`, `UI-2` | `R3`-Count-Store & Chrome-Diät, Concept-Report-Reader + Decision-Rail, 4 typisierte Task-Detail-Shells (`AGT-4937`-Alignment) | 5.2M–8.9M tok · \$4.20–\$7.20 |
| **Welle 2 · Kern-Views (parallel)** | `UI-4`, `UI-5`, `UI-9`, `UI-10`, `UI-12` | In-Place Code-Explorer & 5 Standard-Tabs, 6-Typen-Lifecycles & Pipeline/Gantt, Taskboard/Insights-Fixes, `Split\|Table` Decision-Cockpit mit `TEAM_MEMBERS`-Stepper/Icons, `General / Change` Qualifizierung & Documents `Aktiv \| Archiv` | 8.7M–14.7M tok · \$6.85–\$11.65 |
| **Welle 3 · Companion, Ops & Kalibrierung** | `UI-6`, `UI-7`, `UI-8`, `UI-11` | Style-System (`R6`), Task-Companion (Ergänzungen, Feedback-Loop, Parallel-Sessions), Schätz-Kalibrierung & Model-Trace, 6 Operator-Szenarien (Dry-Run & Rollback) + Control-Room Overview | 6.4M–10.9M tok · \$5.05–\$8.70 |
| **Gesamt (12 Tasks)** | **`UI-1`–`UI-12`** | **Vollständige Umsetzung gemäß `UI-D1`–`UI-D17`** | **20.0M–34.0M tok · \$15.25–\$27.05** |

*(Hinweis: Summe der Einzelbänder in der Wellen-Tabelle weicht durch gerundete P50–P80-Bandaddition um \$0.50 vom aggregierten Gesamtkorridor ab; autoritative Einzelwerte stehen in `cards/manifest.json`.)*

---

## 7. Übergabe-Runbook im Projekt-Workspace (`agent-taskboard-devspace`)

1. **Regeln lesen:** `AGENTS.md` (Root), `agent-taskboard-dev/AGENTS.md` und `agent-taskboard-dev/frontend/AGENTS.md` beachten (Arbeit ausschließlich in `agent-taskboard-dev/`, niemals in `agent-taskboard-stable/`).
2. **Entscheidungen verifizieren:** `DECISIONS.md` (bzw. Export aus `decisions.html`) kurz gegen Owner-Wünsche prüfen.
3. **Blueprint ins Repo committen:**
   - Neuen Branch in `agent-taskboard-dev/` ab aktuellem `origin/develop` anlegen (z. B. `docs/ui-next-blueprint`, sauber ueber ein temporaeres `git worktree`).
   - Dateien aus `agt-studio-prototype-inc1/prototype-inc4/` nach `agent-taskboard-dev/docs/ui-next-blueprint/` spiegeln (`README.md`, `HANDOFF.md`, `DECISIONS.md`, `index.html`, `tokens.css`, `decisions.css`, `prototype.*`, `inc4-views.js`, `delivery-status.js`, `decisions.*`, `cards/*`).
   - Sicherstellen, dass nirgends absolute Scratch-Pfade verbleiben und eine Zeile in `docs/start/README.md` (ohne Em-Dashes) ergaenzt wird; sauber committen und pushen.
4. **Karten in AGT anlegen (`studio-op`):**
   - Zuerst `studio-op auth status` prüfen (Guardrails aus `.agents/skills/operator/SKILL.md` einhalten - Tokens niemals lesen/ausgeben, kein Git über `studio-op`).
   - **Option A:** Abgeglichene Delta-Karten `UI-1`-`UI-12` aus `cards/UI-01.md`-`UI-12.md` (ggf. zuerst Welle 1: `UI-3`, `UI-1`, `UI-2`) über `studio-op create` anlegen und `UI-4`/`UI-12` mit `AGT-5131` abstimmen.
   - **Option B:** Eine Qualify-/Epic-Karte mit Verweis auf `docs/ui-next-blueprint/HANDOFF.md` anlegen, die Welle 1-3 durch den Planner im Repo schneiden lässt.

---

## 8. Live-Abgleich (16.12.2026)

Per `studio-op get "/api/tasks"` und `studio-op card AGT-5131` gegen `https://robert.omgai.dev` geprueft (auch maschinenlesbar in `delivery-status.js`):

- **Bereits geliefert (`6-completed`), daher nicht erneut beauftragen:** `AGT-5018..5028` (Inc-3-Kernwelle), `AGT-5040..5041` (Design Rules + Visual Review), `AGT-5077..5094` (Inc-3-Parity-Pass), `AGT-5115..5118` (Workspace-Scoping, Wiki Reading View, Instructions Single Table), `AGT-5127` (Steady Resource Banners), `AGT-5132` (Branch Sweep).
- **Direkte Ueberschneidung / Abstimmung noetig:** `AGT-5131` (`1-preparation`, *Decisions workspace concept and interactive review example for the UI Blueprint*) ueberlappt mit `UI-4` / `UI-12`.
- **Net-new Inc-4-Kern-Delta:** `UI-1`, `UI-2`, `UI-7`, `UI-8`, `UI-9`, `UI-10`, `UI-11` plus die praezisierten Erweiterungen aus `UI-3` (R3 0-Drift & Chrome-Diaet), `UI-5` (Integrated-Drawer & Ausreisser-Filter) und `UI-6` (Regel `R6`, Doc-Type-Chips, 4 Ops-Gruppen, Quota-Footer).
