/* Entscheidungsdokument Logic — UI-D1 bis UI-D14 (file:// compatible, zero dependencies) */
(function () {
  "use strict";

  var THEME_KEY = "agt_ui_next_theme";
  var DECISIONS_KEY = "agt_ui_next_dossier_decisions_v2";
  var LEGACY_DECISIONS_KEY = "agt_ui_next_dossier_decisions_v1";

  var UI_DECISIONS = [
    {
      id: "UI-D1",
      title: "Vereinheitlichung von Concept-Task und Dossier-Ansicht",
      question: "Wie soll das Zusammenspiel zwischen Task (z. B. AGT-5114) und Dossier (z. B. AGT-W3502) künftig funktionieren?",
      recommended: "A",
      deepLink: "prototype.html#task/AGT-5114",
      options: [
        {
          key: "A",
          label: "Concept-Task öffnet standardmäßig im vollflächigen Report-&-Decisions-Workspace (geteilte Komponente mit Documents)",
          reason: "Beseitigt den schmalen 560px-iFrame, die 45% Leerraumfläche rechts und den Widerspruch zwischen 0/8 und 8/8."
        },
        {
          key: "B",
          label: "Eigenständige Task-Maske beibehalten, nur iFrame auf volle Breite vergrößern",
          reason: "Löst das Scrollbar-Problem, behält aber doppelte Entscheidungslayer und redundante Header bei."
        },
        {
          key: "C",
          label: "Concept-Tasks im Taskboard automatisch direkt auf #workbenches/... weiterleiten",
          reason: "Trennt den Nutzer vom Task-Kontext (Pipeline, Execution, Live-Protokoll bleiben schwerer auffindbar)."
        }
      ]
    },
    {
      id: "UI-D2",
      title: "Interaktion zwischen Report und Decision Rail",
      question: "Wie sollen Fragen im Report und die rechte Decision Rail synchronisiert werden?",
      recommended: "B",
      deepLink: "prototype.html#task/AGT-5114",
      options: [
        {
          key: "A",
          label: "Entscheidungen nur in der rechten Rail klickbar machen (Report bleibt reiner Lesetext)",
          reason: "Klares Modell, aber man verliert beim Lesen des Kontexts die direkte Klickmöglichkeit im Text."
        },
        {
          key: "B",
          label: "Bidirektionale Synchronisation über eine gemeinsame Decision-State-API (Empfohlen ≠ Bestätigt)",
          reason: "Klick im Report oder in der Rail aktualisiert denselben State; ein Vollbild-Lesemodus blendet die Rail bei Bedarf aus."
        }
      ]
    },
    {
      id: "UI-D3",
      title: "Ersatz für das geflattenete „Delivered document“",
      question: "Was soll mit dem 9.000 px langen Plain-Text-Extrakt („Delivered document“) unterhalb der Preview passieren?",
      recommended: "A",
      deepLink: "prototype.html#task/AGT-5114",
      options: [
        {
          key: "A",
          label: "Vollständig durch den Live-Reader ersetzen; Absatz-Kommentare optional als Overlay/Rail im Reader anbieten",
          reason: "Eliminiert fehlende Leerzeichen („95 %Claude...“) und spart über 9.000 px doppelten Scrollweg."
        },
        {
          key: "B",
          label: "In einen eingeklappten Tab im Bereich Execution & Logs verschieben",
          reason: "Behält Legacy-Absatzkommentare als Fallback, muss aber Formatierungsfehler separat bereinigen."
        }
      ]
    },
    {
      id: "UI-D4",
      title: "Vier typisierte Task-Detail-Shells (Concept, Escalated, Engineering, Prototype)",
      question: "Wie fein soll die Task-Detail-Ansicht nach Typ und Status spezialisiert werden?",
      recommended: "A",
      deepLink: "prototype.html#task/AGT-4930",
      options: [
        {
          key: "A",
          label: "4 definierte Primär-Shells + gemeinsamer Sekundär-Tab „Execution & Logs“",
          reason: "Deckt Concept-Reader, kompakte Escalated-Unblock-Card (AGT-4930), Engineering-Proof (AGT-5127) und Prototype-Canvas (AGT-4937) passgenau ab."
        },
        {
          key: "B",
          label: "Nur 2 Layouts (Standard-Task vs. Concept-Reader)",
          reason: "Lässt doppelte Eskalations-Banner und Canvas-Toolbar-Probleme ungelöst."
        }
      ]
    },
    {
      id: "UI-D5",
      title: "Einheitlicher R3-Count-Store & Definition von „Decisions“",
      question: "Wie stellen wir sicher, dass Sidebar, Topbar („Needs you“) und Seiten-Zähler nach Regel R3 immer übereinstimmen?",
      recommended: "A",
      deepLink: "prototype.html#decisions",
      options: [
        {
          key: "A",
          label: "Single R3 Count Selector im Frontend-Store + einheitliche Definition (Decisions = Escalated + Human review, Documents = 87 aktiv, Archiv ausgeblendet)",
          reason: "Behebt den Drift (61 vs 62 und 158 vs 151) und fokussiert den Documents-Zähler auf 87 aktive Dokumente."
        },
        {
          key: "B",
          label: "Separate API-Endpunkte beibehalten und nur Polling-Intervalle angleichen",
          reason: "Vermeidet kurzzeitigen Drift nicht bei laufenden Statuswechseln."
        }
      ]
    },
    {
      id: "UI-D6",
      title: "Taskboard-„Integrated“-Dichte & Insights-Standardansicht",
      question: "Wie sollen die überladenen Board-Spalten und die durch Ausreißer verzerrten Insights-Charts entschärft werden?",
      recommended: "B",
      deepLink: "prototype.html#insights",
      options: [
        {
          key: "A",
          label: "Integrated-Spalte komplett aus dem Board in Delivery auslagern",
          reason: "Entlastet das Board maximal, versteckt aber gerade erst integrierte Karten."
        },
        {
          key: "B",
          label: "Integrated als kompakten Drawer einklappen; Insights startet ohne Human-review- & 15d-Ausreißer (beide optional per Checkbox)",
          reason: "Hält das Board schlank und zeigt in Task journeys per Default die echte System-Pipeline (1.9h) statt durch menschliche Wartezeit (4.7h) verzerrt zu werden."
        }
      ]
    },
    {
      id: "UI-D7",
      title: "Neue Style-System-Regel R6 & Kopplung an AGT-4937",
      question: "Soll die Lücke zwischen R5 und R7 als Regel R6 geschlossen und direkt mit AGT-4937 geteilt werden?",
      recommended: "A",
      deepLink: "prototype.html#style-system",
      options: [
        {
          key: "A",
          label: "Ja: R6 („One primary surface per task type, one source of truth per decision“) aufnehmen & gemeinsame Canvas-Shell mit AGT-4937 bauen",
          reason: "Schließt die Lücke im Style System und verhindert Doppelarbeit zwischen Concept-Reader und Prototype-Maximize."
        },
        {
          key: "B",
          label: "Regelnummerierung unverändert lassen und UI-Runde getrennt von AGT-4937 umsetzen",
          reason: "Risiko zweier konkurrierender Vollbild-/Context-Panel-Implementierungen."
        }
      ]
    },
    {
      id: "UI-D8",
      title: "Strukturierte, abschnittsgebundene Ergänzungen pro Task",
      question: "Wie soll der Owner laufende Ergänzungen und Präzisierungen an einzelnen Tasks festhalten können?",
      recommended: "A",
      deepLink: "prototype.html#task/AGT-5114",
      options: [
        {
          key: "A",
          label: "Eigener Companion-Tab „Ergänzungen“ mit Kategorie, @Abschnitts-Anker und Checkbox „In nächste Runde übernehmen“",
          reason: "Hält Ergänzungen strukturiert und trennt sie sauber von flüchtigen Chat-Rückfragen."
        },
        {
          key: "B",
          label: "Ergänzungen nur als freie Textkommentare im Task-Log sammeln",
          reason: "Gehen zwischen Runner-Logs unter und lassen sich schwer gezielt in die nächste Runde übernehmen."
        }
      ]
    },
    {
      id: "UI-D9",
      title: "Chat-Feedbackschleife („Mach das nochmal besser“) im Task",
      question: "Wie soll eine iterative Qualitätsverbesserung direkt aus der Task-Ansicht angestoßen werden?",
      recommended: "A",
      deepLink: "prototype.html#task/AGT-5114",
      options: [
        {
          key: "A",
          label: "Feedback-Schleife im Companion-Chat mit Schnell-Aktionen, Runden-Zähler (Runde N) und Einbinden aktiver Ergänzungen",
          reason: "Ermöglicht schnelle Nachschärfung ohne komplettes Re-Prompting oder Verlust des Lesekontexts."
        },
        {
          key: "B",
          label: "Nur grobes „Request rework“-Formular am Ende des Reviews",
          reason: "Zu schwerfällig für kleine gezielte Nachbesserungen einzelner Abschnitte."
        }
      ]
    },
    {
      id: "UI-D10",
      title: "Parallele Sessions zum aktuell sichtbaren Fokus („Erkläre mir“)",
      question: "Wie sollen Rückfragen zum aktuellen Bildschirminhalt neben der offiziellen Feedback-Schleife funktionieren?",
      recommended: "A",
      deepLink: "prototype.html#task/AGT-5114",
      options: [
        {
          key: "A",
          label: "Parallele Fokus-Sessions („Erkläre mir“, „Analyse“) getrennt von der „Feedback-Schleife“, mit 1-Klick-Übernahme in Ergänzungen",
          reason: "Verhindert, dass Verständnisfragen den offiziellen Task-Verlauf verschmutzen, und erlaubt paralleles Weiterdenken."
        },
        {
          key: "B",
          label: "Ein einziger linearer Chat je Task",
          reason: "Vermischt Erklärungen, Nebengedanken und verbindliche Review-Steers."
        }
      ]
    },
    {
      id: "UI-D11",
      title: "Datenbasierte Komplexitäts- & Token-Schätzung + verpflichtende Kalibrierung",
      question: "Womit ersetzen wir willkürliche menschliche Stunden-Schätzungen (z. B. 26h) in Dossiers und Karten?",
      recommended: "A",
      deepLink: "prototype.html#insights",
      options: [
        {
          key: "A",
          label: "Komplexitätsklasse (S/M/L aus 5 Code-Signalen) + P50–P80 Token-/Kosten-Korridor + Estimate-vs-Actual-Kalibrierung in Insights",
          reason: "Misst reale Agenten-Währung (Tokens & Risiko) und lernt automatisch aus den letzten 30 Tagen abgeschlossener Karten."
        },
        {
          key: "B",
          label: "Nur historische Durchschnitts-Tokens ohne Komplexitäts-Signale anzeigen",
          reason: "Erklärt nicht, warum zwei Karten sich im Budget stark unterscheiden."
        }
      ]
    },
    {
      id: "UI-D12",
      title: "Nachvollziehbarer 5-Schritte-Modell-Entscheidungsweg an jedem Slice & Task",
      question: "Wie transparent soll die Modell-Empfehlung (z. B. Codex medium vs. Opus high) dargestellt werden?",
      recommended: "A",
      deepLink: "prototype.html#task/AGT-5114",
      options: [
        {
          key: "A",
          label: "Klickbares „Warum? ▾“ direkt am Modell-Badge mit 5 Schritten (Komplexität, Provider-Fit, Quota, Tier, Datenbasis)",
          reason: "Macht jede Routing-Entscheidung sofort prüfbar und nachvollziehbar ohne Log-Suche."
        },
        {
          key: "B",
          label: "Nur Modell-Kürzel ohne Begründung anzeigen",
          reason: "Lässt offen, warum teurere High-Tiers oder bestimmte Provider gewählt wurden."
        }
      ]
    },
    {
      id: "UI-D13",
      title: "In-Place Code-Explorer & 5 Standard-Tabs an jedem Task (inkl. Escalated)",
      question: "Wie ersetzen wir „Open in VS Code“ und beheben den Informationsmangel auf Escalated-Karten (AGT-4930)?",
      recommended: "A",
      deepLink: "prototype.html#task/AGT-4930",
      options: [
        {
          key: "A",
          label: "„Open in VS Code“ entfernen; jeder Task erhält 5 Standard-Tabs inkl. Brief & Prompts, adaptive Review & Evidence, Pipeline/Gantt/Live-Chart (inkl. Kosten & Trace) und In-Place Code-Explorer",
          reason: "Alles bleibt im Browser inspizierbar; Kosten & Modellwahl verteilen sich kontextgerecht auf Header, KPI, Gantt & Live-Chart ohne leeren Extra-Tab."
        },
        {
          key: "B",
          label: "Nur einen rohen Git-Diff unter die Karte hängen",
          reason: "Zeigt weder Modulgrößen noch Abhängigkeiten/Call-Sites."
        }
      ]
    },
    {
      id: "UI-D14",
      title: "Needs decision mit konsistenter In-Place-Ansicht & Decision-Chat",
      question: "Wie verbessern wir #decisions unter Beibehaltung des bestehenden Filter-Modells?",
      recommended: "A",
      deepLink: "prototype.html#decisions",
      options: [
        {
          key: "A",
          label: "Filter beibehalten + In-Place-Aufklapper („Was der Operator sagt“, Fakten, Inline-Antwort) + „Chat zur Decision“ + „Zur Karte →“",
          reason: "Ermöglicht schnelle Entblockung und Rückfragen direkt aus der Liste, ohne Kontext zu verlieren."
        },
        {
          key: "B",
          label: "Nur Links auf die jeweilige Task-Detailseite anzeigen",
          reason: "Erzwingt für jede kleine Rückfrage einen kompletten Seitenwechsel."
        }
      ]
    },
    {
      id: "UI-D15",
      title: "6 Task-Typen mit typ-eigenen Zustandsmodellen, ruhigem 2-Zeilen-Header & vereinigtem Pipeline/Gantt",
      question: "Wie trennen wir Code-, Concept-, Prototype-, Research-, Docs/Prompt- und Ops-Aufgaben im Lifecycle und führen Pipeline-Balken + Gantt ohne Doppelung mit optionalen Subschritten & Kosten zusammen?",
      recommended: "A",
      deepLink: "prototype.html#task/AGT-5114",
      options: [
        {
          key: "A",
          label: "6 Task-Typen mit typ-eigenen Steppern + 2-Zeilen-Task-Header + konsolidiertes Pipeline & Gantt (Subschritte aufklappbar, Tokens/Kosten & Wartezeit optional ein-/ausblendbar)",
          reason: "Verhindert falsche Repo-/Build-Gates bei Dossiers/Prompts, löst überladene Header auf und macht Gantt statt doppelter Balken interaktiv."
        },
        {
          key: "B",
          label: "Getrennte Pipeline-Balken und Gantt im einheitlichen Plan-Run-Code-Review-Modell belassen",
          reason: "Doppelt Informationen zwischen zwei Sub-Tabs und quetscht aktive Arbeit hinter lange Wartezeiten."
        }
      ]
    },
    {
      id: "UI-D16",
      title: "Strukturierte Operator-Entscheidungs- & Interventions-Szenarien (Dry-Run, Guardrails, Rollback) + Control-Room Overview",
      question: "Wie unterstützen wir Operatoren bei wiederkehrenden Eingriffen (Quota-Shift, Stale Leases, Budget-Brake, Worktree-Quarantäne, Prompt-Rollout) und lösen den unruhigen Overview auf?",
      recommended: "A",
      deepLink: "prototype.html#operations",
      options: [
        {
          key: "A",
          label: "6 interaktive Operator-Playbooks in Operations (Guardrails, Option A/B/C, Dry-Run, Execute + 1-Klick-Rollback, Audit-Log) verknüpft mit einem ruhigen 2-Spalten-Overview & Quick-Optionen in Decisions",
          reason: "Macht Risiko-Eingriffe vorab simulierbar sowie rückgängig machbar und liefert auf #overview sofortige Triage statt leerer Boxen."
        },
        {
          key: "B",
          label: "Operatoren nur über reine Escalation-Textfelder und statische Runner-Tabellen arbeiten lassen",
          reason: "Ohne Dry-Run, Guardrails und Rollback bleiben Quotas, Leases und Budgets manuell und fehleranfällig."
        }
      ]
    },
    {
      id: "UI-D17",
      title: "Team-Bezug in Decisions & Pipeline, Split|Table Decision-Cockpit, General / Change Qualifizierung & Documents Scope-Switch",
      question: "Wie verbinden wir das 4174-ähnliche Split|Table Decision-Cockpit mit klarem Team-Bezug in Decisions & Pipeline, ersetzen den unklaren Task-Typ 'Prompt' durch ein qualifiziertes 'General / Change' und lösen die störende Archiv-Fußzeile in Documents auf?",
      recommended: "A",
      deepLink: "prototype.html#decisions",
      options: [
        {
          key: "A",
          label: "Split|Table Decision-Cockpit mit Team-Handover-Kette (Qualifiziert → Autor → Prüfung → Jetzt → Danach an), Team-Chips in Pipeline & Gantt, General / Change mit Steward-Qualifizierung sowie Header Scope-Switch 'Aktiv (87) | Archiv (64)'",
          reason: "Macht Team-Verantwortung durchgängig sichtbar, qualifiziert generische Aufgaben sauber vorab und hält sowohl #decisions als auch #documents ruhig."
        },
        {
          key: "B",
          label: "Rein tabellarische Needs-decision-Liste ohne Team-Zuordnung, generischen 'Prompt'-Typ und separates Archiv-Banner unten beibehalten",
          reason: "Erschwert Triage nach Zuständigkeit, lässt unqualifizierte Tasks durchrutschen und überlädt das Listenende in Documents."
        }
      ]
    }
  ];

  var exportFormat = "markdown";
  var state = loadState();

  function loadState() {
    var base = {};
    UI_DECISIONS.forEach(function (d) {
      base[d.id] = { choice: d.recommended, confirmed: false, note: "" };
    });
    try {
      var raw = localStorage.getItem(DECISIONS_KEY) || localStorage.getItem(LEGACY_DECISIONS_KEY);
      if (raw) {
        var parsed = JSON.parse(raw);
        UI_DECISIONS.forEach(function (d) {
          if (parsed[d.id]) {
            base[d.id] = {
              choice: parsed[d.id].choice || d.recommended,
              confirmed: !!parsed[d.id].confirmed,
              note: parsed[d.id].note || ""
            };
          }
        });
      }
    } catch (e) {}
    return base;
  }

  function saveState() {
    try {
      localStorage.setItem(DECISIONS_KEY, JSON.stringify(state));
    } catch (e) {}
  }

  function escapeHtml(str) {
    return String(str)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function showToast(msg) {
    var el = document.getElementById("docToast");
    if (!el) return;
    el.textContent = msg;
    el.classList.add("show");
    clearTimeout(showToast._t);
    showToast._t = setTimeout(function () {
      el.classList.remove("show");
    }, 2400);
  }

  function initTheme() {
    var saved = "light";
    try { saved = localStorage.getItem(THEME_KEY) || "light"; } catch (e) {}
    applyTheme(saved);

    document.getElementById("docThemeToggle").addEventListener("click", function () {
      var cur = document.documentElement.getAttribute("data-theme") === "dark" ? "dark" : "light";
      var next = cur === "dark" ? "light" : "dark";
      applyTheme(next);
      try { localStorage.setItem(THEME_KEY, next); } catch (e) {}
    });
  }

  function applyTheme(theme) {
    if (theme === "dark") {
      document.documentElement.setAttribute("data-theme", "dark");
      document.getElementById("docThemeLabel").textContent = "Light";
    } else {
      document.documentElement.removeAttribute("data-theme");
      document.getElementById("docThemeLabel").textContent = "Dark";
    }
  }

  function confirmedTotal() {
    var n = 0;
    UI_DECISIONS.forEach(function (d) {
      if (state[d.id].confirmed) n++;
    });
    return n;
  }

  function renderDecisions() {
    var container = document.getElementById("decisionBlocksContainer");
    var total = confirmedTotal();
    var count = UI_DECISIONS.length;

    document.getElementById("topDecisionBadge").textContent = total + " von " + count + " entschieden";
    document.getElementById("topDecisionBadge").className = "badge " + (total === count ? "badge-success" : "badge-warning");

    document.getElementById("inlineDecisionCounter").textContent = total + " von " + count + " bestätigt";
    document.getElementById("inlineDecisionCounter").className = "badge " + (total === count ? "badge-success" : "badge-warning");

    document.getElementById("sdbProgressText").textContent = total + " von " + count + " entschieden";
    document.getElementById("sdbSubText").textContent = total === count
      ? "Alle " + count + " Entscheidungen bestätigt — bereit für Export & AGT-Kartenanlage"
      : "Empfehlungen vorausgewählt — Klick auf Option oder „Bestätigen“ übernimmt verbindlich";

    container.innerHTML = UI_DECISIONS.map(function (d) {
      var st = state[d.id];
      return (
        '<div class="dec-card ' + (st.confirmed ? "confirmed" : "") + '" id="card-' + d.id + '">' +
        '  <div class="dec-head">' +
        '    <div>' +
        '      <div class="dec-title"><span class="mono">' + d.id + "</span> · " + escapeHtml(d.title) + "</div>" +
        '      <p class="dec-question">' + escapeHtml(d.question) + "</p>" +
        "    </div>" +
        '    <div style="display:flex;align-items:center;gap:6px;flex-shrink:0;">' +
        '      <a href="' + d.deepLink + '" class="btn btn-sm">Im Prototyp ↗</a>' +
        '      <span class="badge ' + (st.confirmed ? "badge-success" : "badge-warning") + '">' +
        (st.confirmed ? "✓ Bestätigt (" + st.choice + ")" : "Vorschlag (" + st.choice + ") · Offen") +
        "      </span>" +
        "    </div>" +
        "  </div>" +
        '  <div class="dec-options">' +
        d.options.map(function (opt) {
          var isSel = st.choice === opt.key;
          var isRec = d.recommended === opt.key;
          return (
            '<label class="dec-opt ' + (isSel ? "selected" : "") + '">' +
            '  <input type="radio" name="' + d.id + '" value="' + opt.key + '" ' + (isSel ? "checked" : "") + ' data-dec="' + d.id + '" data-opt="' + opt.key + '">' +
            '  <div style="flex:1;">' +
            '    <div class="dec-opt-head">' + opt.key + " · " + escapeHtml(opt.label) + (isRec ? ' <span class="badge badge-blue" style="margin-left:5px;">Empfohlen</span>' : "") + "</div>" +
            '    <div class="dec-opt-reason">' + escapeHtml(opt.reason) + "</div>" +
            "  </div>" +
            "</label>"
          );
        }).join("") +
        "  </div>" +
        '  <div class="dec-footer">' +
        '    <textarea class="dec-note" placeholder="Notiz (optional) für ' + d.id + '…" data-note="' + d.id + '">' + escapeHtml(st.note) + "</textarea>" +
        '    <button type="button" class="btn btn-sm ' + (st.confirmed ? "" : "btn-primary") + '" data-confirm="' + d.id + '">' +
        (st.confirmed ? "Als offen markieren" : "Auswahl " + st.choice + " bestätigen") +
        "    </button>" +
        "  </div>" +
        "</div>"
      );
    }).join("");

    container.querySelectorAll('input[type="radio"][data-dec]').forEach(function (radio) {
      radio.addEventListener("change", function () {
        var id = radio.getAttribute("data-dec");
        var opt = radio.getAttribute("data-opt");
        state[id].choice = opt;
        state[id].confirmed = true;
        saveState();
        renderDecisions();
        showToast(id + " mit Option " + opt + " bestätigt");
      });
    });

    container.querySelectorAll("textarea[data-note]").forEach(function (ta) {
      ta.addEventListener("input", function () {
        var id = ta.getAttribute("data-note");
        state[id].note = ta.value;
        saveState();
      });
    });

    container.querySelectorAll("button[data-confirm]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var id = btn.getAttribute("data-confirm");
        state[id].confirmed = !state[id].confirmed;
        saveState();
        renderDecisions();
      });
    });
  }

  function buildExportText(fmt) {
    if (fmt === "json") {
      var payload = UI_DECISIONS.map(function (d) {
        var st = state[d.id];
        var opt = d.options.filter(function (o) { return o.key === st.choice; })[0];
        return {
          id: d.id,
          title: d.title,
          selectedOption: st.choice,
          selectedLabel: opt ? opt.label : "",
          confirmed: st.confirmed,
          recommendedOption: d.recommended,
          note: st.note || null
        };
      });
      return JSON.stringify({ dossier: "AGT-UI-NEXT", confirmedCount: confirmedTotal(), total: UI_DECISIONS.length, decisions: payload }, null, 2);
    }

    var lines = [
      "# Agent Studio UI-Verbesserungsrunde — Entscheidungsstand",
      "",
      "- **Stand:** " + confirmedTotal() + " von " + UI_DECISIONS.length + " bestätigt",
      ""
    ];
    UI_DECISIONS.forEach(function (d) {
      var st = state[d.id];
      var opt = d.options.filter(function (o) { return o.key === st.choice; })[0];
      lines.push("## " + d.id + " · " + d.title);
      lines.push("- **Status:** " + (st.confirmed ? "Bestätigt" : "Offen (Empfehlung vorausgewählt)"));
      lines.push("- **Gewählte Option:** " + st.choice + " — " + (opt ? opt.label : ""));
      if (st.note && st.note.trim()) {
        lines.push("- **Notiz:** " + st.note.trim());
      }
      lines.push("");
    });
    return lines.join("\n");
  }

  function bindGlobalActions() {
    document.getElementById("acceptAllRecsBtn").addEventListener("click", function () {
      UI_DECISIONS.forEach(function (d) {
        state[d.id].choice = d.recommended;
        state[d.id].confirmed = true;
      });
      saveState();
      renderDecisions();
      showToast("Alle " + UI_DECISIONS.length + " Empfehlungen bestätigt");
    });

    document.getElementById("resetDecisionsBtn").addEventListener("click", function () {
      UI_DECISIONS.forEach(function (d) {
        state[d.id] = { choice: d.recommended, confirmed: false, note: "" };
      });
      saveState();
      renderDecisions();
      showToast("Entscheidungen zurückgesetzt");
    });

    var modal = document.getElementById("exportModal");
    var ta = document.getElementById("exportTextarea");

    document.getElementById("openExportBtn").addEventListener("click", function () {
      ta.value = buildExportText(exportFormat);
      modal.classList.add("open");
    });

    document.getElementById("closeExportBtn").addEventListener("click", function () {
      modal.classList.remove("open");
    });

    modal.addEventListener("click", function (e) {
      if (e.target === modal) modal.classList.remove("open");
    });

    document.querySelectorAll("[data-exp-fmt]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        exportFormat = btn.getAttribute("data-exp-fmt");
        document.querySelectorAll("[data-exp-fmt]").forEach(function (b) {
          b.classList.toggle("active", b === btn);
        });
        ta.value = buildExportText(exportFormat);
      });
    });

    document.getElementById("copyExportBtn").addEventListener("click", function () {
      ta.select();
      if (navigator.clipboard && navigator.clipboard.writeText) {
        navigator.clipboard.writeText(ta.value).then(function () {
          showToast("Export in die Zwischenablage kopiert");
        }, function () {
          document.execCommand("copy");
          showToast("Export kopiert");
        });
      } else {
        document.execCommand("copy");
        showToast("Export kopiert");
      }
    });
  }

  initTheme();
  renderDecisions();
  bindGlobalActions();
})();
