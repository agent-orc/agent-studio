# Eingefrorene Design-Entscheidungen (`UI-D1` bis `UI-D17`)

**Stand:** 16. Dezember 2026  
**Quelle:** `decisions.js` / `decisions.html`  
**Status-Hinweis:** Für jede Entscheidung ist die Empfehlung vorausgewählt. In AGT bleibt das Prinzip **„Empfohlen ≠ Bestätigt“** aktiv — vor Start von abhängigen Karten können einzelne Punkte über `decisions.html` (Markdown/JSON-Export) oder direkt am Decision-Objekt überschrieben werden.

---

## `UI-D1` — Vereinheitlichung von Concept-Task und Dossier-Ansicht
- **Frage:** Wie soll das Zusammenspiel zwischen Task (z. B. `AGT-5114`) und Dossier (z. B. `AGT-W3502`) künftig funktionieren?
- **Empfohlene Option (`A`):** Concept-Task öffnet standardmäßig im vollflächigen Report-&-Decisions-Workspace (geteilte Komponente mit Documents).
  - *Begründung:* Beseitigt den schmalen 560px-iFrame, die 45% Leerraumfläche rechts und den Widerspruch zwischen `0/8` und `8/8`.
- **Verworfene Alternativen:**
  - `B`: Eigenständige Task-Maske beibehalten, nur iFrame auf volle Breite vergrößern.
  - `C`: Concept-Tasks im Taskboard automatisch direkt auf `#workbenches/...` weiterleiten.
- **Prototyp-Referenz:** `prototype.html#task/AGT-5114` · **Tasks:** `UI-1`

## `UI-D2` — Interaktion zwischen Report und Decision Rail
- **Frage:** Wie sollen Fragen im Report und die rechte Decision Rail synchronisiert werden?
- **Empfohlene Option (`B`):** Bidirektionale Synchronisation über eine gemeinsame Decision-State-API (Empfohlen ≠ Bestätigt).
  - *Begründung:* Klick im Report oder in der Rail aktualisiert denselben State; ein Vollbild-Lesemodus blendet die Rail bei Bedarf aus.
- **Verworfene Alternativen:**
  - `A`: Entscheidungen nur in der rechten Rail klickbar machen (Report bleibt reiner Lesetext).
- **Prototyp-Referenz:** `prototype.html#task/AGT-5114` · **Tasks:** `UI-1`

## `UI-D3` — Ersatz für das geflattete „Delivered document“
- **Frage:** Was soll mit dem 9.000 px langen Plain-Text-Extrakt („Delivered document“) unterhalb der Preview passieren?
- **Empfohlene Option (`A`):** Vollständig durch den Live-Reader ersetzen; Absatz-Kommentare optional als Overlay/Rail im Reader anbieten.
  - *Begründung:* Eliminiert fehlende Leerzeichen („95 %Claude...“) und spart über 9.000 px doppelten Scrollweg.
- **Verworfene Alternativen:**
  - `B`: In einen eingeklappten Tab im Bereich Execution & Logs verschieben.
- **Prototyp-Referenz:** `prototype.html#task/AGT-5114` · **Tasks:** `UI-1`

## `UI-D4` — Vier typisierte Task-Detail-Shells (Concept, Escalated, Engineering, Prototype)
- **Frage:** Wie fein soll die Task-Detail-Ansicht nach Typ und Status spezialisiert werden?
- **Empfohlene Option (`A`):** 4 definierte Primär-Shells + gemeinsamer Sekundär-Tab „Execution & Logs“ (weiterentwickelt zu den 5 Standard-Tabs in `UI-D13`/`UI-D15`).
  - *Begründung:* Deckt Concept-Reader, kompakte Escalated-Unblock-Card (`AGT-4930`), Engineering-Proof (`AGT-5127`) und Prototype-Canvas (`AGT-4937`) passgenau ab.
- **Verworfene Alternativen:**
  - `B`: Nur 2 Layouts (Standard-Task vs. Concept-Reader).
- **Prototyp-Referenz:** `prototype.html#task/AGT-4930` · **Tasks:** `UI-2`

## `UI-D5` — Einheitlicher R3-Count-Store & Definition von „Decisions“
- **Frage:** Wie stellen wir sicher, dass Sidebar, Topbar („Needs you“) und Seiten-Zähler nach Regel `R3` immer übereinstimmen?
- **Empfohlene Option (`A`):** Single R3 Count Selector im Frontend-Store + einheitliche Definition (`Decisions = Escalated + Human review`, `Documents = 87 aktiv`, Archiv getrennt).
  - *Begründung:* Behebt den Drift (`61 vs 62` und `158 vs 151`) und fokussiert den Documents-Zähler auf 87 aktive Dokumente.
- **Verworfene Alternativen:**
  - `B`: Separate API-Endpunkte beibehalten und nur Polling-Intervalle angleichen.
- **Prototyp-Referenz:** `prototype.html#decisions` · **Tasks:** `UI-3`, `UI-4`

## `UI-D6` — Taskboard-„Integrated“-Dichte & Insights-Standardansicht
- **Frage:** Wie sollen die überladenen Board-Spalten und die durch Ausreißer verzerrten Insights-Charts entschärft werden?
- **Empfohlene Option (`B`):** Integrated als kompakten Drawer einklappen; Insights startet ohne Human-review- & 15d-Ausreißer (beide optional per Checkbox).
  - *Begründung:* Hält das Board schlank und zeigt in Task journeys per Default die echte System-Pipeline (`1.9h`) statt durch menschliche Wartezeit (`4.7h`) verzerrt zu werden.
- **Verworfene Alternativen:**
  - `A`: Integrated-Spalte komplett aus dem Board in Delivery auslagern.
- **Prototyp-Referenz:** `prototype.html#insights` · **Tasks:** `UI-5`

## `UI-D7` — Neue Style-System-Regel `R6` & Kopplung an `AGT-4937`
- **Frage:** Soll die Lücke zwischen `R5` und `R7` als Regel `R6` geschlossen und direkt mit `AGT-4937` geteilt werden?
- **Empfohlene Option (`A`):** Ja: `R6` („One primary surface per task type, one source of truth per decision“) aufnehmen & gemeinsame Canvas-Shell mit `AGT-4937` bauen.
  - *Begründung:* Schließt die Lücke im Style System und verhindert Doppelarbeit zwischen Concept-Reader und Prototype-Maximize.
- **Verworfene Alternativen:**
  - `B`: Regelnummerierung unverändert lassen und UI-Runde getrennt von `AGT-4937` umsetzen.
- **Prototyp-Referenz:** `prototype.html#style-system` · **Tasks:** `UI-2`, `UI-6`

## `UI-D8` — Strukturierte, abschnittsgebundene Ergänzungen pro Task
- **Frage:** Wie soll der Owner laufende Ergänzungen und Präzisierungen an einzelnen Tasks festhalten können?
- **Empfohlene Option (`A`):** Eigener Companion-Tab „Ergänzungen“ mit Kategorie, `@Abschnitts-Anker` und Checkbox „In nächste Runde übernehmen“.
  - *Begründung:* Hält Ergänzungen strukturiert und trennt sie sauber von flüchtigen Chat-Rückfragen.
- **Verworfene Alternativen:**
  - `B`: Ergänzungen nur als freie Textkommentare im Task-Log sammeln.
- **Prototyp-Referenz:** `prototype.html#task/AGT-5114` · **Tasks:** `UI-7`

## `UI-D9` — Chat-Feedbackschleife („Mach das nochmal besser“) im Task
- **Frage:** Wie soll eine iterative Qualitätsverbesserung direkt aus der Task-Ansicht angestoßen werden?
- **Empfohlene Option (`A`):** Feedback-Schleife im Companion-Chat mit Schnell-Aktionen, Runden-Zähler (Runde N) und Einbinden aktiver Ergänzungen.
  - *Begründung:* Ermöglicht schnelle Nachschärfung ohne komplettes Re-Prompting oder Verlust des Lesekontexts.
- **Verworfene Alternativen:**
  - `B`: Nur grobes „Request rework“-Formular am Ende des Reviews.
- **Prototyp-Referenz:** `prototype.html#task/AGT-5114` · **Tasks:** `UI-7`

## `UI-D10` — Parallele Sessions zum aktuell sichtbaren Fokus („Erkläre mir“)
- **Frage:** Wie sollen Rückfragen zum aktuellen Bildschirminhalt neben der offiziellen Feedback-Schleife funktionieren?
- **Empfohlene Option (`A`):** Parallele Fokus-Sessions („Erkläre mir“, „Analyse“) getrennt von der „Feedback-Schleife“, mit 1-Klick-Übernahme in Ergänzungen.
  - *Begründung:* Verhindert, dass Verständnisfragen den offiziellen Task-Verlauf verschmutzen, und erlaubt paralleles Weiterdenken.
- **Verworfene Alternativen:**
  - `B`: Ein einziger linearer Chat je Task.
- **Prototyp-Referenz:** `prototype.html#task/AGT-5114` · **Tasks:** `UI-7`

## `UI-D11` — Datenbasierte Komplexitäts- & Token-Schätzung + verpflichtende Kalibrierung
- **Frage:** Womit ersetzen wir willkürliche menschliche Stunden-Schätzungen (z. B. 26h) in Dossiers und Karten?
- **Empfohlene Option (`A`):** Komplexitätsklasse (`S/M/L` aus 5 Code-Signalen) + `P50–P80` Token-/Kosten-Korridor + Estimate-vs-Actual-Kalibrierung in Insights.
  - *Begründung:* Misst reale Agenten-Währung (Tokens & Risiko) und lernt automatisch aus den letzten 30 Tagen abgeschlossener Karten.
- **Verworfene Alternativen:**
  - `B`: Nur historische Durchschnitts-Tokens ohne Komplexitäts-Signale anzeigen.
- **Prototyp-Referenz:** `prototype.html#insights` · **Tasks:** `UI-8`

## `UI-D12` — Nachvollziehbarer 5-Schritte-Modell-Entscheidungsweg an jedem Slice & Task
- **Frage:** Wie transparent soll die Modell-Empfehlung (z. B. Codex medium vs. Opus high) dargestellt werden?
- **Empfohlene Option (`A`):** Klickbares „Warum? ▾“ direkt am Modell-Badge mit 5 Schritten (Komplexität, Provider-Fit, Quota, Tier, Datenbasis).
  - *Begründung:* Macht jede Routing-Entscheidung sofort prüfbar und nachvollziehbar ohne Log-Suche.
- **Verworfene Alternativen:**
  - `B`: Nur Modell-Kürzel ohne Begründung anzeigen.
- **Prototyp-Referenz:** `prototype.html#task/AGT-5114` · **Tasks:** `UI-8`

## `UI-D13` — In-Place Code-Explorer & 5 Standard-Tabs an jedem Task (inkl. Escalated)
- **Frage:** Wie ersetzen wir „Open in VS Code“ und beheben den Informationsmangel auf Escalated-Karten (`AGT-4930`)?
- **Empfohlene Option (`A`):** „Open in VS Code“ entfernen; jeder Task erhält 5 Standard-Tabs inkl. Brief & Prompts, adaptive Review & Evidence, Pipeline/Gantt/Live-Chart (inkl. Kosten & Trace) und In-Place Code-Explorer.
  - *Begründung:* Alles bleibt im Browser inspizierbar; Kosten & Modellwahl verteilen sich kontextgerecht auf Header, KPI, Gantt & Live-Chart ohne leeren Extra-Tab.
- **Verworfene Alternativen:**
  - `B`: Nur einen rohen Git-Diff unter die Karte hängen.
- **Prototyp-Referenz:** `prototype.html#task/AGT-4930` · **Tasks:** `UI-9`

## `UI-D14` — Needs decision mit konsistenter In-Place-Ansicht & Decision-Chat
- **Frage:** Wie verbessern wir `#decisions` unter Beibehaltung des bestehenden Filter-Modells?
- **Empfohlene Option (`A`):** Filter beibehalten + In-Place-Aufklapper („Was der Operator sagt“, Fakten, Inline-Antwort) + „Chat zur Decision“ + „Zur Karte →“.
  - *Begründung:* Ermöglicht schnelle Entblockung und Rückfragen direkt aus der Liste, ohne Kontext zu verlieren. *(Hinweis: In `UI-D17` weiterentwickelt zum Master-Detail `Split | Table` Decision-Cockpit.)*
- **Verworfene Alternativen:**
  - `B`: Nur Links auf die jeweilige Task-Detailseite anzeigen.
- **Prototyp-Referenz:** `prototype.html#decisions` · **Tasks:** `UI-4`

## `UI-D15` — 6 Task-Typen mit typ-eigenen Zustandsmodellen, ruhigem 2-Zeilen-Header & vereinigtem Pipeline/Gantt
- **Frage:** Wie trennen wir Code-, Concept-, Prototype-, Research-, General/Change- und Ops-Aufgaben im Lifecycle und führen Pipeline-Balken + Gantt ohne Doppelung mit optionalen Subschritten & Kosten zusammen?
- **Empfohlene Option (`A`):** 6 Task-Typen mit typ-eigenen Steppern + 2-Zeilen-Task-Header + konsolidiertes Pipeline & Gantt (Subschritte aufklappbar, Tokens/Kosten inkl. `In/Out/Cache` & Wartezeit optional ein-/ausblendbar).
  - *Begründung:* Verhindert falsche Repo-/Build-Gates bei Dossiers/Prompts, löst überladene Header auf und macht Gantt statt doppelter Balken interaktiv.
- **Verworfene Alternativen:**
  - `B`: Getrennte Pipeline-Balken und Gantt im einheitlichen Plan-Run-Code-Review-Modell belassen.
- **Prototyp-Referenz:** `prototype.html#task/AGT-5114` · **Tasks:** `UI-10`

## `UI-D16` — Strukturierte Operator-Entscheidungs- & Interventions-Szenarien + Control-Room Overview
- **Frage:** Wie unterstützen wir Operatoren bei wiederkehrenden Eingriffen (Quota-Shift, Stale Leases, Budget-Brake, Worktree-Quarantäne, Prompt-Rollout) und lösen den unruhigen Overview auf?
- **Empfohlene Option (`A`):** 6 interaktive Operator-Playbooks in Operations (Guardrails, Option A/B/C, Dry-Run, Execute + 1-Klick-Rollback, Audit-Log) verknüpft mit einem ruhigen 2-Spalten-Overview & Quick-Optionen in Decisions.
  - *Begründung:* Macht Risiko-Eingriffe vorab simulierbar sowie rückgängig machbar und liefert auf `#overview` sofortige Triage statt leerer Boxen.
- **Verworfene Alternativen:**
  - `B`: Operatoren nur über reine Escalation-Textfelder und statische Runner-Tabellen arbeiten lassen.
- **Prototyp-Referenz:** `prototype.html#operations` · **Tasks:** `UI-11`

## `UI-D17` — Team-Bezug in Decisions & Pipeline, `Split|Table` Decision-Cockpit, `General / Change` Qualifizierung & Documents Scope-Switch
- **Frage:** Wie verbinden wir das `Split|Table` Decision-Cockpit mit klarem Team-Bezug in Decisions & Pipeline, ersetzen den unklaren Task-Typ `Prompt` durch ein qualifiziertes `General / Change` und lösen die störende Archiv-Fußzeile in Documents auf?
- **Empfohlene Option (`A`):** `Split|Table` Decision-Cockpit mit einheitlichem Team-Handover-Stepper (Namen, Rollen & SVG-Icons: `Qualifiziert → Autor → Prüfung → Jetzt dran`), durchgängigen Team-Chips in Task-Lifecycle & `Pipeline & Gantt`, `General / Change` mit Steward-Qualifizierung (`Qualify → Draft → Eval Pass → Owner Approve & Pin`) sowie Header Scope-Switch **`Aktiv (87) | Archiv (64)`** in Documents.
  - *Begründung:* Macht Team-Verantwortung durchgängig sichtbar, qualifiziert generische Aufgaben sauber vorab und hält sowohl `#decisions` als auch `#documents` ruhig.
- **Verworfene Alternativen:**
  - `B`: Rein tabellarische Needs-decision-Liste ohne Team-Zuordnung, generischen `Prompt`-Typ und separates Archiv-Banner unten beibehalten.
- **Prototyp-Referenz:** `prototype.html#decisions`, `prototype.html#documents`, `prototype.html#task/DEC-INST-159` · **Tasks:** `UI-12`
