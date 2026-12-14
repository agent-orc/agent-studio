# Agent Studio – Prototyp Inkrement 3

Release-naher Klick-Prototyp und Vorlage für die nächste Produktversion. Statisches HTML/JS, keine Abhängigkeiten.

- Starten: `node serve.mjs` im Ordner `agt-studio-prototype-inc1`, dann <http://127.0.0.1:4044/prototype-inc3/index.html#overview>.
- Review und Vergleich mit Inc 0 bis Inc 2: <http://127.0.0.1:4044/index.html#inc3>.
- Schalter **Prototype notes** im Footer: zeigt je Ansicht die AGT-Karten, die sie abbildet, und markiert Tabs mit Beispieldaten. Die Einstellung bleibt im Browser gespeichert.

## Dateien

| Datei | Inhalt |
| --- | --- |
| `index.html` | Rahmen, Router, Navigation, Suche (Ctrl K), Footer; aus Inc 2 übernommen und angepasst |
| `inc3-core.js` | Overview, Taskboard, Team, Decisions (Needs decision, Log, Changes, Activity) |
| `inc3-pages.js` | Development, Delivery, Operations, Installation mit echtem Stand; übrige Tabs als Beispiel |
| `inc3-data.js` | Team AGT, Team members, Departments, Agent roles, Decision records, Change records, Prototyp-Hinweise |
| `capture-1213.js` | Board-Stand vom 13.12.2026, 20:07 UTC (generiert, nicht von Hand ändern) |
| `feature-cards.js` | Status der AGT-Karten, auf die sich die Ansichten beziehen |
| `inc3.css` | Komponenten von Inc 3 auf Basis von `styles.css` |
| übrige `.js` | Seiten aus Inc 2 (Documents, Wiki, Goals, Insights, Settings …), sprachlich bereinigt |

## Echter Stand und Beispieldaten

Echt (13.12.2026, 20:07 UTC): offene Karten und Lanes, Projekte, Eskalationen mit Grund, laufende Karten, zuletzt erledigte Karten, Quota, Deploy 82 und Deploy-Historie 78–82 (aus `deploy-durations.md`).

Beispiel: Team-Kennzahlen, Abteilungsberichte, die meisten Decision- und Change-Records, Documents, Wiki, Goals, Insights, Chat, Users, Settings, Instructions.

## Capture neu erzeugen

```sh
export MSYS_NO_PATHCONV=1           # nur Git Bash
studio-op get "/api/tasks" > tasks-all.json
node tools/gen-capture.js ./tasks-all.json ./capture-1213.js
```

Eskalationsgründe, Quota und Deploy-Daten stehen fest im Skript und müssen von Hand nachgezogen werden (`studio-op snap`, `deploy-durations.md`).

Achtung: `capture-1213.js` enthält echte Kartentitel aller Projekte. Das Devspace-Repo ist öffentlich; den Ordner nur nach Prüfung committen.
