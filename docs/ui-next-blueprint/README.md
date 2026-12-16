# Agent Studio Prototyp - Increment 4 (UI-Next · Aktuelle Hauptversion)

> **Status: Kanonische, vollstaendige & aktuelle Hauptversion (Stand 16.12.2026)**
>
> **Increment 4 (`prototype-inc4/` bzw. im Produkt-Repo `docs/ui-next-blueprint/`) ist das aktuelle, vollstaendigste Sollbild fuer Agent Studio.** Es vereint alle 19 Sidebar-Ansichten ohne Platzhalter (inkl. der operativen Bereiche aus Inc 3) mit den 17 UI-Next-Design-Entscheidungen (`UI-D1`-`UI-D17`), den 6 typisierten Task-Shells und dem verifizierten Live-Abgleich vom 16.12.2026.

---

## Schnellstart (Lokal & Direkt)

- **Mit Dev-Server (`agt-studio-prototype-inc1`):**
  ```sh
  cd <devspace-root>/agt-studio-prototype-inc1
  node serve.mjs
  ```
  - Hub (Prototyp + Dossier): <http://127.0.0.1:4044/prototype-inc4/index.html>
  - Klick-Prototyp (19/19 Views): <http://127.0.0.1:4044/prototype-inc4/prototype.html>
  - Entscheidungsdossier (`UI-D1`..`UI-D17`): <http://127.0.0.1:4044/prototype-inc4/decisions.html>
  - Multi-Inkrement-Vergleich (`Inc 0`-`Inc 4`): <http://127.0.0.1:4044/>
- **Ohne Server (`file://`):** `index.html`, `prototype.html` und `decisions.html` funktionieren vollstaendig ohne Build-Schritt und ohne externe Abhaengigkeiten.

---

## Paket-Inhalt

| Datei | Zweck |
|---|---|
| `README.md` | Einstieg, Architektur-Ueberblick, Live-Abgleich und gedachter End-to-End-Workflow |
| `index.html` | Landing-Hub mit Direkt-Einstiegen in alle 6 Task-Typen, Kernseiten und Dossier-Abschnitte |
| `tokens.css` | Gemeinsame Design-Tokens (Light Mode `:root` & Dark Mode `[data-theme="dark"]`, R1-R9) |
| `prototype.html`, `prototype.css`, `prototype.js` | Interaktiver Inc-4 UI-Prototyp (Overview, Board, Decisions Cockpit, Documents, Insights, Operations, Style System, 6 Task-Shells, Companion) |
| `inc4-views.js` | Vollstaendige Implementierung aller 12 weiteren Sidebar-Routen (`Projects`, `Progress & Story`, `Chat`, `Wiki`, `Goals`, `Team`, `Instructions`, `Development`, `Delivery`, `Users`, `Installation`, `Settings`) -> **0 Platzhalter** |
| `delivery-status.js` | Maschinenlesbarer Live-Abgleich 16.12.2026 (`AGT-5018..5132` vs. `UI-1..UI-12`) |
| `decisions.html`, `decisions.css`, `decisions.js` | Interaktives Entscheidungsdossier (`UI-D1`-`UI-D17`, `UI-1`-`UI-12`, Export als Markdown/JSON) |
| `DECISIONS.md` | Eingefrorener Stand aller 17 Design-Entscheidungen (`UI-D1`-`UI-D17`) |
| `HANDOFF.md` | Verbindliches Entwicklungs-Handoff (Invariants, Datenvertrag, Abgrenzung, 3-Wellen-Plan, Live-Abgleich) |
| `cards/manifest.json`, `cards/UI-01.md`-`UI-12.md` | Schnitt, Scope, Abgrenzung, Datenanforderungen & Visual-Gates fuer alle 12 Umsetzungs-Tasks |

---

## Das gedachte Vorgehen (Workflow fuer Entwicklung & AGT-Uebergabe)

1. **Ein einziger Arbeitsort fuer Design-Iterationen:** Neue Ideen und Review-Feedback fliessen direkt in `agt-studio-prototype-inc1/prototype-inc4/` ein (oder spaeter als kopiertes `prototype-inc5/`). Fluechtige Scratch-Verzeichnisse werden nicht mehr als Quelle genutzt.
2. **Vor jeder Uebergabe Live-Abgleich via `studio-op`:** Mit `studio-op get "/api/tasks"` pruefen, welche Karten bereits `6-completed` sind und welche offenen Blueprint-/Konzept-Karten (z. B. `AGT-5131`, `AGT-4937`, `AGT-4930`, `AGT-5114`) sich ueberschneiden. `delivery-status.js` und `HANDOFF.md` entsprechend nachziehen.
3. **Anti-`AGT-4930`-Regel (Produkt-Repo-Spiegelung):** Remote-Runner haben keinen Zugriff auf lokale Devspace- oder Scratch-Ordner. Daher den konsolidierten Stand ueber ein sauberes `git worktree` ab `origin/develop` nach `agent-taskboard-dev/docs/ui-next-blueprint/` spiegeln, `node --check` pruefen, `docs/start/README.md` (ohne Em-Dashes) aktualisieren, auf einen Docs-Branch (z. B. `docs/ui-next-blueprint`) committen und nach `origin` pushen.
4. **Wellenweise Beauftragung in AGT:** Karten erst nach Commit & Push und nur mit Repo-Pfaden (`docs/ui-next-blueprint/...`) ueber `studio-op create` anlegen (Welle 1 Fundament: `UI-3`, `UI-1`, `UI-2` -> Welle 2 Kern-Views parallel -> Welle 3 Companion, Ops & Kalibrierung). Dabei `UI-4`/`UI-12` eng mit `AGT-5131` abstimmen.

---

## Live-Abgleich 16.12.2026 (Kurzfassung)

- **Inc-3-Kern & Parity bereits `6-completed`:** `AGT-5018..5028`, `AGT-5040..5041`, `AGT-5077..5094`, `AGT-5115..5118`, `AGT-5127` (stabile Banner), `AGT-5132`.
- **Offene Schnittstellen:** `AGT-5131` (`1-preparation`, Decisions Workspace Concept -> abstimmen mit `UI-4`/`UI-12`), `AGT-4937` (`1-preparation`, Shared Canvas -> `UI-2`), `AGT-4930` (`5e-escalated`, Escalated Task Shell -> `UI-2`/`UI-9`), `AGT-5114` (`5-human-review`, Quota Concept Reader -> `UI-1`).
- **Details & Klassifikation je Karte (`UI-1`-`UI-12`):** Siehe [`HANDOFF.md`](HANDOFF.md#8-live-abgleich-16122026) und [`delivery-status.js`](delivery-status.js).
