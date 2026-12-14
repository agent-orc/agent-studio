# Studio design prototypes

Static click prototypes for the next Studio version. They have no build step and no dependencies. They are the visual and structural reference for the design adoption cards of 13 December 2026.

| Folder or file | What it is |
| --- | --- |
| `prototype-inc3/` | Increment 3. This is the reference for the new look and navigation: a sidebar with the groups Work, Context, Run and Administration, colour tokens for light and dark in `styles.css`, and the views in `inc3-core.js` and `inc3-pages.js`. `prototype-inc3/README.md` lists the files. |
| `prototype-inc2/` | Increment 2. It holds what Increment 3 did not take over: the concept card review with the team lead's autonomy mode, the owner's course correction and two embedded browser frames for preview comparison (`concept-workbench.js`, route `#tasks/AGT-5017`); the team member chat (`agent-chat.js`); the Progress & Story view with milestones, before and after, code change by area and the owner's seen and veto actions (`evolution-story.js`, route `#progress`); and the token, cost and decision hover inspector (`hover-telemetry.js`). |
| `reference/` | Increment 3 views rendered at 1440 px in light and dark, with `routes.json` mapping Studio routes to them. The visual review attaches them as references (AGT-5041); `reference/README.md` explains matching and regeneration. |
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

## Shell mapping

AGT-5019 replaced both Studio layouts with the Increment 3 shell: the sidebar (212 px, or a 56 px icon rail stored as a UI preference), the header and the weekly-quota footer. One view shows at a time. Until its area card (AGT-5020 to AGT-5023) replaces it, each sidebar item opens an existing view. An area with more than one view shows the others as view tabs in the view bar, so every view of the retired activity bar, Explorer tree, tab strip and header More menu stays reachable. The mapping lives in `frontend/src/app/features/studio-shell/studio-nav.model.ts`.

"Scoped project" is the project of the open view or the header project picker; without one, project views use the first project.

| Group | Item | Opens (first view tab) | Other view tabs | Hash route |
| --- | --- | --- | --- | --- |
| Work | Overview | Increment 3 Overview across all projects (AGT-5020); before any view is open the Studio shows the welcome page | Activity (orchestrator feed), Chat sessions, Magazine (installation) | `#/overview`, `#/feed`, `#/chats`, `#/magazine/installation` |
| Work | Taskboard | Board of the scoped project, else all projects, in the groups Plan, Run and Decide with group sums, then Done; Board and List switch | none | `#/board`, `#/projects/<id>/board` |
| Work | Projects | Projects list with open cards by lane and a total row (a row opens the project hub), above the project directory: every workspace with its projects; each project opens its hub, board, deploy, operations, URL previews, wiki, Dossiers and settings | none | `#/projects`, `#/projects/<id>` |
| Work | Decisions | Needs decision (the decision desk queue) | Log (answered decisions), Changes (change records), Activity | `#/decisions`, `#/decisions/log`, `#/decisions/changes`, `#/decisions/activity`; the old `#/decision-desk` (the full desk with its own view switch) and `#/decisions/<id>` |
| Work | Chat | Toggles the orchestrator side sheet beside the open view | none | none |
| Context | Documents | Dossier overview | none | `#/workbenches` |
| Context | Wiki | Project hub, Wiki section | none | `#/projects/<id>/wiki` |
| Context | Goals | Team page, Goals of the scoped project | none | `#/workspace/team/goals:<id>` |
| Context | Team | Team page | none | `#/workspace/team` |
| Context | Instructions | Workspace settings, Prompts section | none | `#/workspace/settings/prompts` |
| Run | Development | Project hub, Integration section | Git, Project URLs | `#/projects/<id>/integration` |
| Run | Delivery | Deployment dashboard | Project deploy, Releases | `#/workspace/deployments` |
| Run | Operations | Structure | Remote hosts (settings), Project operations, Environment (dialog) | `#/workspace/operations/structure` |
| Run | Insights | Project hub, Throughput and cycle time section | Token usage, Graph | `#/projects/<id>/cycle-time` |
| Administration | Users | Workspace settings, Access section | none | `#/workspace/settings/access` |
| Administration | Installation | Workspace settings, First run section | none | `#/workspace/settings/first-run` |
| Administration | Workspace settings | Workspace settings overview; the System tools menu (tag manager, update center, E2E cleanup) sits in its view bar | none | `#/workspace/settings` |
| Administration | Style system | Workspace settings, Appearance section (theme, token set, sidebar) | none | `#/workspace/settings/appearance` |

The per-project CLI permission modes of the retired Agents / CLI panel sit in the project hub's Settings section (`#/projects/<id>/settings`).

Product and approver sessions see Overview, Taskboard, Projects, Chat, Documents, Wiki, Goals and Team; the other items were operator surfaces before.

Deviation: the card maps Style system to the component catalogue. The catalogue is a separate build (`ng build studio-ui-catalogue`) that the Studio does not serve, so Style system opens the Appearance settings until the catalogue is served by the app (follow-up card "Serve the component catalogue from the Studio").

The header carries, in order: the phone menu button, the workspace name and project picker (with the auto-pickup toggle), the elevation control, global search (Ctrl K), the deploy state (the Studio deploy identity chip and the develop state), the new-task defaults, the theme switch, Needs you and the account control. The footer is the subscription usage of `<app-status-bar>` with the weekly quota.

## Work area

AGT-5020 built the Increment 3 Work views from existing APIs only: the board feed (`/api/v1/studio/board`), the registry, change records (`/api/decision-records/changes`), the decision desk (`/api/operator/attention` and its journal), capacity (`/api/usage/cockpit`, `/api/operator/capacity`) and the department reports (`/api/workspaces/<id>/team-members/departments`). The lane sums live in `frontend/src/app/models/work-lanes.ts`; every total is the sum of the parts it names (R3).

- Open work is Plan (Backlog, Preparation, Ready), Run (In Progress, Post Processing, and Code not complete while it holds cards) and Decide (Escalated, Human review). Accepted and Archive sit in the Taskboard's Done group and stay out of every open total.
- Left out for lack of a data source: the Overview tile "Changes in their effect window" and the effect window and verdict of a change record. Change records carry no effect window yet.
- The Taskboard keeps Backlog expanded and Ready first in Plan. Existing drag and reorder specs start from an expanded board, so the prototype's collapsed Backlog stays a per-browser choice, one click on the lane head.
- Focusing Decide on the wide board still shows Done beside it, so focus and card-menu move targets are as before the split.

## Task detail

AGT-5021 moved the task detail to the single Increment 3 layout of `prototype-inc3/task-detail-pro.js` (its "Clarity Flow"). Structure and look come from the prototype; data and actions are the existing feature's. A task view has no view bar; its own header names it.

- **Header** (`app-task-header`): the way back to the Taskboard, the lane pager and the paging lane, then the run state, the host, the acceptance refusal, the lane's primary action (Accept, Run now, Stop run, …), Run or Stop when the primary is not already that action, and the menu; below them the key, the title (click to rename), the project, the mode and the telemetry chips (model and thinking level, review round, tokens and cost, created).
- **Notices** keep their order between the header and the deck: archive, live status, parked blocker, decision card, escalation and the other banners of the header guide.
- **Deck** (`app-command-deck`, closed by default): project, agent (CLI, model, thinking level), pin mode, worktree and branch; its bar keeps the full CLI log and Open in VS Code one click away.
- **Summary tiles**: Now (run outcome), Pipeline progress, Proof and code, Cost and relations. Each tile opens the pane that holds its facts.
- **Panes**, one at a time, each on its own hash route:

| Pane | Route | Holds | Old tab or inspector |
| --- | --- | --- | --- |
| Brief | `#/tasks/<key>/brief` | Overview (title block, summary, status, delivery and review panels), Prompt (the prompt, enrichment report, refinements), Docs (all documents, prompt.md editing, attachments, title history, extensions) | Overview, Docs, Task inspector |
| Concept | `#/tasks/<key>/concept` | The concept review of a concept card (AGT-5018) | Concept |
| Runs | `#/tasks/<key>/runs` | Pipeline (steps, run switcher, token usage, agent work, runs, regression radar) and Timeline, with Activity (transcript, steer and continue) beside them | Overview pipeline, Timeline, Activity inspector |
| Review | `#/tasks/<key>/review` | Evidence (quality, screenshots, test evidence, review findings with acknowledge and follow-up) and Code Review | Evidence, Code Review |
| Changes | `#/tasks/<key>/changes` | Commits, diffs, file tree, previews, commit actions | Git pane |
| Relations | `#/tasks/<key>/relations` | Dependencies, references, follow-ups, blocking cards, release gate, wiki pages | Overview References |
| Result | `#/tasks/<key>/result` | The run's result, its outcome and previous results | Result inspector |

`#/tasks/<key>` without a pane opens the pane the lane calls for: Concept for a concept card waiting for its review, Runs while it runs, Brief for a coding card in Human review (its Overview holds the acceptance grounds and next steps), Result for an escalated card or one with a result, else Brief. A concept card has no Changes pane. An old `#/tasks/<key>?view=<tab>:<inspector>` address opens the pane of its tab (Overview by its inspector) and is rewritten to the pane path; `frontend/src/app/core/navigation/task-detail-pane.ts` holds the mapping.

On a phone (below 600 px) the pane tabs replace the old three-button pane switcher with 44 px touch targets; the open pane's tab stays in the row and the panes that do not fit sit in its More menu. The pane grows with its content and the detail scrolls as one page. The Runs pane puts Activity beside the Pipeline only when the detail is wider than 820 px, so the Pipeline keeps its token columns.

Deviations from the prototype: the prototype shows Brief, Review, Git, Protocol, Pipeline and Pins side by side on one page with invented content. The real content of each is a full view, so the Studio shows one pane at a time under tabs, with Activity beside the Pipeline in Runs as the prototype's right rail does. The prototype's evidence acknowledge, version pin sync and decision options map to the existing review evidence actions, the pin mode in the deck and the decision card panel; nothing new was added.

## Token mapping

AGT-5019 set the existing semantic tokens in `frontend/projects/studio-ui/src/styles/_tokens-semantic.scss` from `prototype-inc3/styles.css` (lines 14 to 150). Token names did not change, so components follow without edits. All names carry the `--studio-` prefix except the `--lane-*` rows.

| Token | Increment 3 source | Light | Dark |
| --- | --- | --- | --- |
| `bg-editor` | `--bg-canvas` | #f8f8f9 | #0f0f1a |
| `bg-surface`, `bg-titlebar`, `bg-sidebar`, `bg-activitybar`, `bg-tab-active` | `--bg-surface` | #ffffff | #181825 |
| `bg-elevated`, `bg-tab-inactive` | `--bg-subtle` | #f3f4f6 | #1e1e2e |
| `bg-muted` (new) | `--bg-muted` | #eceef2 | #252537 |
| `bg-hover` | `--bg-hover` | rgba(15,23,42,.045) | rgba(205,214,244,.055) |
| `bg-selected`, `nav-active-bg` | `--bg-selected` | rgba(182,95,68,.11) | rgba(217,119,87,.16) |
| `border`, `border-strong`, `border-muted` | `--border`, `--border-strong`, `--border-subtle` | #e4e6ec, #d1d5df, #edf0f5 | #2a2b3d, #3b3d54, #212233 |
| `fg-strong`, `fg`, `fg-dim` | same names | #111827, #2c3444, #5e687a | #f1f5f9, #cdd6f4, #9aa3bd |
| `fg-muted` | `--fg-dim` (kept readable as text) | #5e687a | #9aa3bd |
| `fg-faint` (new) | `--fg-faint` | #848e9f | #6f7791 |
| `accent`, `accent-strong`, `on-accent` | `--accent`, `--accent-strong`, `--accent-fg` | #b65f44, #9b4b33, #ffffff | #e08263, #ed9b7f, #11111b |
| `accent-soft`, `accent-border` (new) | same names | rgba(182,95,68,.10), .30 | rgba(224,130,99,.15), .34 |
| `chart-primary`, `chart-soft` (new) | same names | #3b63d6, rgba(59,99,214,.14) | #7ca7ff, rgba(124,167,255,.18) |
| `accent-6`, `severity-high`, `state-danger` (+ `-bg`, `-border`) | `--state-danger` | #c6362b | #f38ba8 |
| `accent-warn`, `severity-warn`, `state-warn` (+ `-bg`, `-border`) | `--state-warn` | #b05c0d | #fab387 |
| `accent-success`, `severity-pass`, `state-ok` (+ `-bg`, `-border`) | `--state-ok` | #1d7a46 | #a6e3a1 |
| `accent-3`, `severity-info`, `state-info` (+ `-bg`, `-border`) | `--state-info` | #2e59c7 | #89b4fa |
| `--lane-backlog`, `-ready`, `-progress`, `-human-review`, `-escalated` | `--lane-*-dot` and `--lane-*-bg` | Increment 3 values | Increment 3 values |
| `--lane-prep` | `inc3-core.js` line 18, backlog tone | #94a3b8, backlog tint | #94a3b8, backlog tint |
| `--lane-auto-review` | `inc3-core.js` line 21, review tone | #7c9ae8, review tint | #89b4fa, review tint |

Completed, Archive and Failed keep their values; Increment 3 defines no token for them. `fg-muted` keeps the readable `--fg-dim` value because `--fg-faint` does not reach 4.5:1 for text on either surface; the fainter tone is the new `fg-faint`, used for the sidebar group labels. Inter (100 to 900) and JetBrains Mono (100 to 800) ship as woff2 files under `frontend/src/assets/fonts/` with their SIL Open Font License files; the Studio requests no font from another host.
