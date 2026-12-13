# Studio design prototypes

Static click prototypes for the next Studio version. They have no build step and no dependencies. They are the visual and structural reference for the design adoption cards of 13 December 2026.

| Folder or file | What it is |
| --- | --- |
| `prototype-inc3/` | Increment 3. This is the reference for the new look and navigation: a sidebar with the groups Work, Context, Run and Administration, colour tokens for light and dark in `styles.css`, and the views in `inc3-core.js` and `inc3-pages.js`. `prototype-inc3/README.md` lists the files. |
| `prototype-inc2/` | Increment 2. It holds what Increment 3 did not take over: the concept card review with the team lead's autonomy mode, the owner's course correction and two embedded browser frames for preview comparison (`concept-workbench.js`, route `#tasks/AGT-5017`); the team member chat (`agent-chat.js`); the Progress & Story view with milestones, before and after, code change by area and the owner's seen and veto actions (`evolution-story.js`, route `#progress`); and the token, cost and decision hover inspector (`hover-telemetry.js`). |
| `prototype-review.html` | The owner's review of Increments 0 to 3 in German: the hard rules R1 to R9 (R6 does not exist), the 30 improvements and the Increment 3 findings. Links to Increments 0 and 1 do not resolve here. |

## Open the prototypes

Serve this folder with any static server and open these pages:

- `prototype-inc3/index.html#overview`
- `prototype-inc2/index.html#tasks/AGT-5017`
- `prototype-inc2/index.html#progress`

For example, run `npx http-server docs/design -p 4044`.

## Data

- **Real data:** only Agent Studio (AGT) cards, from the board on 13 December 2026 at 20:07 UTC.
- **Sample data:** other projects appear as sample projects (keys `SPA-` to `SPK-`, titles "Sample card N"). Host names are replaced by `example.com` addresses.
- **Increment 2:** the content for AGT-5017 is invented, including DEC-55, DEC-56, AGT-5018, AGT-5019 and the measured times. The milestones, token counts, costs and model names in `evolution-story.js` and `hover-telemetry.js` are invented as well.
- **Updates:** the branch tip is the current state. The Increment 2 update of 13 December 2026, 21:01 UTC, added `evolution-story.js` and `hover-telemetry.js` and extended the concept card review.

## Owner decisions of 13 December 2026

| ID | Decision |
| --- | --- |
| E1 | The Increment 3 sidebar replaces both current layouts (the VS Code-like layout and the legacy header layout behind `vsCodeLayout`). |
| E2 | Frontend layering stops after F04 (AGT-5001). The design adoption comes first; layering continues afterwards on the new shell. |
| E3 | A finished concept card stays in Human review and appears as its own group "Concept review" under Decisions. It never becomes Escalated. |
| E4 | The team lead decides a concept card's decisions according to the team file. The owner sees every decision and can override it. |
| E5 | The Studio ships Inter and JetBrains Mono itself. |
| E6 | Only AGT cards are real in this folder; everything else is sample data. |
| E7 | The story of the development lives in its own menu item "Progress" in the Work group. |
| E8 | The role that tells it is called "Chronicler". |
| E9 | The Chronicler proposes milestones from a release, an approved concept or a reached goal; the team lead confirms them. |
