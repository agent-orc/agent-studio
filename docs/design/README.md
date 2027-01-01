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

"Scoped project" is the project of the open view or the header project picker; without one, project views use the first project. Journal, Progress & Story, Wiki, Goals and Insights instead open their workspace-wide form with All projects: they read every active project of the header workspace and carry a Project filter (AGT-5116).

| Group | Item | Opens (first view tab) | Other view tabs | Hash route |
| --- | --- | --- | --- | --- |
| Work | Overview | Increment 3 Overview across all projects (AGT-5020); before any view is open the Studio shows the welcome page | Activity (orchestrator feed), Chat sessions, Magazine (installation) | `#/overview`, `#/feed`, `#/chats`, `#/magazine/installation` |
| Work | Journal | What changed, what the team learned and what waits, with the opened entry beside the list and a Project filter (AGT-5599); see [the journal](../operations/journal.md) | none | `#/journal` (the header workspace), `#/journal/<project>` |
| Work | Taskboard | Board of the scoped project, else all projects, in the groups Plan, Run and Decide with group sums, then Done; Board and List switch | none | `#/board`, `#/projects/<id>/board` |
| Work | Projects | Workspace-grouped portfolio with completed and open work, pending decision cards, seven-day token usage, environment health and human-attention counts. Project names open the hub, which reaches the project's board, documents, wiki, deploy, operations, URL previews and settings. Workspaces and projects are managed in Workspace settings > Workspaces (AGT-5388 removed the lane counts and the workspace directory) | none | `#/projects`, `#/projects/<id>` |
| Work | Workspaces (AGT-5561; listed only below 768 px, where the header has no workspace name) | Every registry workspace as a tile with running, review, decision, escalated and recently completed cards, open goals and projects, independent of the header's workspace. From 768 px the workspace name in the header opens it | none | `#/workspaces` |
| Work | Goals | Moved from Context by AGT-5288 (U9). Team page, Goals of the scoped project; with All projects every goal of the header workspace in one table with a Project filter and the chosen goal in an inspector that opens its project's Goals page (AGT-5116). Both lists have the tabs Open and Archive (achieved, closed and dropped goals; AGT-5558). Each goal opens its own page with the header (U1), milestone timeline (U2), cards by milestone (U3) and problems and decisions (U4, hard-limit escalations first; AGT-5289); the selection panel shows the selected goal's open hard-limit escalations. The badge counts the goals the view lists | none | `#/workspace/team/goals:<id>`, `#/workspace/team/goals`, `#/goals/<id>/<goal-key>` |
| Work | Decisions | Needs decision (the queue grouped by waiting cause) | Decision log, Changes, Activity | `#/decisions`, `#/decisions/log`, `#/decisions/changes`, `#/decisions/activity`; legacy `#/decision-desk` opens Needs decision and `#/decisions/<id>` opens one record |
| Work | Progress & Story | Milestone digest of the scoped project (AGT-5026); with All projects the merged digest of the header workspace's projects, each milestone naming its project, and a Project filter (AGT-5116). The item's badge is the unread milestones of what the view shows | none | `#/progress` (the header workspace), `#/progress/<project>` |
| Work | Chat | Increment 3 Chat with a thread list and conversation pane. Active threads, Drafts and Archived rooms use the existing orchestrator session inventory. | The status bar opens a contextual dock for the current view. Navigation closes it. | `#/chat` |
| Context | Documents | Workspace-wide board by document state | List, Wiki | `#/workbenches`, `#/projects/<id>/workbenches`; use `?view=list` or `?view=wiki` for the other views |
| Context | Wiki | Wiki page of the scoped project, without the project hub rail (AGT-5022); with All projects the recently changed pages of the header workspace's projects with a Project filter, each page opening in its project's reading view (AGT-5116) | none | `#/projects/<id>/wiki`, `#/wiki` |
| Context | Team | Team page, tab Work (AGT-5418) | People, Manage | `#/workspace/team`, `#/workspace/team?tab=people`, `#/workspace/team?tab=manage` |
| Context | Instructions | Instructions page of the project the header picker chooses, or the whole workspace with All projects (AGT-5022) | none | `#/instructions`, `#/instructions?project=<slug>`; the old `#/workspace/settings/prompts` forwards |
| Run | Development | Increment 3 Development Overview across the installation (AGT-5023) | Completed, Hosts & slots, Usage; then Integration, Git, Project URLs of the scoped project | `#/development`, `#/development/completed`, `#/development/hosts`, `#/development/usage`; `#/projects/<id>/integration` |
| Run | Delivery | Increment 3 Delivery Environments (AGT-5023) | Studio version (first tab, AGT-5538), Deploy flow, Deploy history; then Releases, Deployment matrix, Project deploy | `#/delivery`, `#/delivery/studio-version`, `#/delivery/flow`, `#/delivery/history`; `#/workspace/deployments` |
| Run | Operations | Increment 3 Operations Overview (AGT-5023) | Topology (the Structure view), Monitoring, Backups; then Remote hosts (settings), Project operations, Environment (dialog) | `#/operations`, `#/operations/monitoring`, `#/operations/backups`; `#/workspace/operations/structure` |
| Run | Insights | Project hub, Throughput and cycle time section; with All projects the task journeys of the header workspace's projects in one cohort and a project table that opens each project's section (AGT-5116). The journeys filter by Project, Model, Metric, Path and Change date | Improvements (first tab, AGT-5423), Token usage, Graph | `#/projects/<id>/cycle-time`, `#/insights`; `#/projects/<id>/improvements` |
| Administration | Users | Users page (AGT-5022) | none | `#/users`; the old `#/workspace/settings/access` forwards |
| Administration | Installation | Installation page with the first-run checklist (AGT-5022) | none | `#/installation`; the old `#/workspace/settings/first-run` forwards |
| Administration | Workspace settings | Workspace settings page: Overview and a tab per remaining section (AGT-5022); the System tools menu (tag manager, update center, E2E cleanup) sits in its view bar | none | `#/workspace/settings`, `#/workspace/settings/<section>`; `#/settings` forwards |
| Administration | Style system | In-shell token, badge and hard rule reference with a theme preview | Component catalogue | `#/style-system` |

The per-project CLI permission modes of the retired Agents / CLI panel sit in the project hub's Settings section (`#/projects/<id>/settings`).

Product and approver sessions see Overview, Taskboard, Projects, Chat, Documents, Wiki, Goals and Team; the other items were operator surfaces before. Journal and Progress & Story are owner and operator items like Decisions.

AGT-5022 serves the component catalogue from the Studio: `npm run build` and the container image build it with base href `/catalogue/` next to the app, and the Style system page links to it. The sidebar footer links to the Handbook. Appearance (theme, token set, sidebar) is a tab of Workspace settings.

The header carries, in order: the phone menu button, the workspace name and project picker (with the auto-pickup toggle), the elevation control, global search (Ctrl K), the deploy state (the Studio deploy identity chip and the develop state), the new-task defaults, the theme switch, Needs you and the account control. The connection warning follows the top bar in the main column. Below 768 px the top bar keeps the brand mark, project picker and Needs you visible and groups the secondary controls under More. The footer shows subscription usage on desktop and a tappable one-line summary on phones. Expired subscriptions with readings older than seven days appear under the stale count. See [Studio header zones](../quality/frontend/style-guide/header.md) for the disclosure and reset rules.

## Work area

AGT-5020 built the Increment 3 Work views from existing APIs only: the board feed (`/api/v1/studio/board`), the registry, change records (`/api/decision-records/changes`), the decision desk (`/api/operator/attention` and its journal), capacity (`/api/usage/cockpit`, `/api/operator/capacity`) and the department reports (`/api/workspaces/<id>/team-members/departments`). The lane sums live in `frontend/src/app/models/work-lanes.ts`; every total is the sum of the parts it names (R3).

- Open work is Plan (Backlog, Preparation, Ready), Run (In Progress, Post Processing, and Code not complete while it holds cards) and Decide (Escalated, Human review). Accepted and Archive sit in the Taskboard's Done group and stay out of every open total.
- The Overview counts measured changes whose windows are still open in the change-record list. The Departments tile and report table use the same department rows from readable workspaces. **All reports** opens the [Departments overview](../system/domains/tasks.md#departments-overview). The open-cards panel shows the observed installation release from the deploy matrix when available.
- The Taskboard keeps Backlog expanded and Ready first in Plan. Existing drag and reorder specs start from an expanded board, so the prototype's collapsed Backlog stays a per-browser choice, one click on the lane head.
- Focusing Decide on the wide board still shows Done beside it, so focus and card-menu move targets are as before the split.

## Task detail

AGT-5083 implements the desktop Clarity Flow in `prototype-inc3/task-detail-pro.js`. The task header names the view.

- **Header** (`app-task-header`): the way back to the Taskboard, the lane pager and the paging lane, then the run state, the host, the acceptance refusal, the lane's primary action (Accept, Run now, Stop run, …), Run or Stop when the primary is not already that action, and the menu; below them the key, the title (click to rename), the project, the mode and the telemetry chips (model and thinking level, attempt and duration, review round, tokens and cost, created).
- **Notices** keep their order between the header and the deck: archive, live status, parked blocker, decision card, escalation and the other banners of the header guide.
- **Deck** (`app-command-deck`, closed by default): project, agent (CLI, model, thinking level), pin mode, worktree and branch; its bar keeps the full CLI log and Open in VS Code one click away.
- **Summary tiles**: Now (run outcome), Pipeline progress, Proof and code, Cost and relations. Each tile jumps to the section that holds its facts. The pipeline tile previews the first five numbered steps and reports the recorded total and elapsed time.
- **Desktop sections** share one scroll. Brief, Review, Changes and Result form the reading column. Live protocol and steer, Pipeline and cost, and Version pins and dependencies form the operations column. Sections stack as the available editor width narrows. The feed scrolls inside its section, with the composer below the transcript.

| Section | Route | Holds | Previous tab or inspector |
| --- | --- | --- | --- |
| Brief | `#/tasks/<key>/brief` | Overview (title block, summary, status, delivery and review panels), Prompt (the prompt, enrichment report, refinements), Docs (all documents, prompt.md editing, attachments, title history, extensions) | Overview, Docs, Task inspector |
| Concept | `#/tasks/<key>/concept` | The concept review of a concept card (AGT-5018) | Concept |
| Runs | `#/tasks/<key>/runs` | Pipeline (steps, run switcher, token usage, agent work, runs, regression radar) and Timeline, with Activity (transcript, steer and continue) beside them | Overview pipeline, Timeline, Activity inspector |
| Review | `#/tasks/<key>/review` | Evidence (quality, screenshots, test evidence, review findings with acknowledge and follow-up) and Code Review | Evidence, Code Review |
| Changes | `#/tasks/<key>/changes` | Commits, diffs, file tree, previews, commit actions | Git pane |
| Relations | `#/tasks/<key>/relations` | Recorded instruction versions, dependencies, references, follow-ups, blocking cards, release gate, wiki pages | Overview References |
| Result | `#/tasks/<key>/result` | The run's result, its outcome and previous results | Result inspector |

`#/tasks/<key>` opens the desktop page at the header. The existing section paths focus the matching region as the page renders. A concept card includes Concept review and omits the Git section. The navigation parser maps old `?view=<tab>:<inspector>` links onto the corresponding section and local tab and rewrites them to the section path.

Below 600 px, the lane selects the initial pane. The existing phone tab row offers the other panes through its inline controls and More menu. Each pane grows with its content so the detail can scroll as a page.

The pins panel reads the included, versioned rules in the recorded prompt-enrichment report. The catalogue tracks instruction revisions separately. The task page has no sync action until a task-scoped drift and update API exists.

## Context and Administration

AGT-5022 turned the Context and Administration items into Increment 3 pages. The existing components do the work; no API changed.

- Documents opens the workspace board by state with search, type chips and an open-decision filter. Draft, Proposed, In delivery, Current and Archived use the stored state, and an empty Draft lane collapses to a rail. Cards show kind, owner, age and linked-card progress. Detail opens the owning project's document page. Dragging or the state button changes state with a reason. List keeps the project scope when opened from a project Documents route. The Wiki tab lists repository folders across projects and opens the corresponding project Wiki.
- Wiki is a page of its own without the project hub rail; the hub's Wiki rail item opens the same page. The header project picker switches the project and keeps the page.
- Instructions is the prompt catalogue (`app-prompt-admin-panel`) for the project the header picker chooses (`#/instructions?project=<slug>`), or the whole workspace with All projects. The catalogue has kind tabs, text search, ownership, revision, review state and available seven-day prompt render totals. Its prompt navigation shows override origins and links to the editor. The project hub has its own Prompts rail.
- Users (`app-access-area`) and Installation (`app-first-run-checklist`) are pages. Workspace settings is a page whose Overview links to every former section, including Users, Installation and Instructions, and whose tab row reaches the other sections (Environment also stays an Operations view). Below 760 px a section picker replaces the tabs. The retired modal overlay is gone; its routes forward to the pages with their query, so links such as `#/workspace/settings/access?approval=<id>` keep working.
- Left out: the prototype's Wiki, Users and Installation tiles and tables that have no data source (owner names, render counts, per-service versions) are not shown; the pages show what the existing components read.

## Progress & Story

AGT-5026 built the Increment 2 update view (`prototype-inc2/evolution-story.js`, route `#progress`) on the milestone API of AGT-5024 ([docs/system/contracts/milestones.md](../system/contracts/milestones.md)). The view lives in `frontend/src/app/features/progress-story/`.

- One project at a time, because the API summary is per project: the project of the header picker, else the first project. Choosing another project in the picker keeps the view open.
- The header shows the summary's unread count, open course corrections and autonomy share, and one bar per area of `codeChangeByArea` with lines added, lines removed and files. The filters All, Autonomous, UI, Ops and Unread are the API `filter`; the header counts cover the whole project under every filter.
- Day chapters follow the API `days` (UTC days), newest first; each head shows the count, lines, views changed, tokens, cost and models of the day. A card shows the milestone's tokens and cost.
- Each view of `uiChange` shows its before screenshot. "Load live after" opens the view's Studio route in a frame of the Studio itself; only a `#/...` route is loaded. A view without a route shows its after screenshot.
- "Mark as seen" and "Course correction" call the seen and course-correction requests and read the digest again; neither changes the milestone state. The API names the caller by actor id, so whether the caller has seen a milestone comes from the `unread` filter, not from `seenBy`.
- A proposed milestone has a dashed frame and says who proposed it and that it waits for the team lead.
- Left out: the prototype's banner and its "Ask @chronicler" buttons (the Chronicler is AGT-5025), the per-milestone highlight list and visual delta percentage (the API has no such fields), and the hover details on the cost chips (card to be created "Hover details in Decisions, chat, Run pages and Progress & Story").

## Hover inspector

AGT-5028 built the token, cost and decision hover inspector of the Increment 2 update (`prototype-inc2/hover-telemetry.js`) as one shared popover in `frontend/src/app/features/hover-inspector/`. `appHoverInspector` attaches it to any chip; pointing at the chip or focusing it opens the popover, leaving it, Escape (focus returns to the chip), an outside click or scrolling the chip away closes it. It is portaled into the body overlay root and placed by `OverlayPortalService`, which keeps it inside the viewport; one is open at a time. Its data loads on first open and stays cached for the page.

- Where: the token chip of a Taskboard card, the usage chip in the task detail header, the usage of each run in the Runs pane, and the decision record keys (`DEC-<scope>-<number>`) named in a card's summary or brief, listed under the title block of the Brief pane.
- Card content, from `GET /api/projects/{project}/token-usage/analysis/cards/{jobId}`: total tokens and cost, tokens by kind (input, cache read, cache write, output, and thinking when the provider reports it as part of output), cache share (cache reads over all prompt tokens), calls and the summed duration of timed calls, one row per model with the usage kinds it ran, its tokens, cost and share, and the difference to the median of finished cards of the same project and type with usage in the last 30 days (`GET /api/workspace/tokens/analysis`, at least three cards). A card the analysis has no record of falls back to its own call rollup.
- Run content, from the run's own `tokenSummary` on the runs route: tokens by kind, cache share, calls, run duration and one row per model with the run's trigger as its role.
- Decision content, from `GET /api/decision-records/{id}` and `/cost`: question, status, chosen and rejected options, reason, decider and mode (the team decision right, else the decider kind), second opinion, cost of making the decision, decider models, version pins and impact (cards held and for how long, follow-up runs, review outcomes and linked bugs after the decision).
- Left out because no API provides them: the saved amount of the cache hit (the analysis has no uncached price per call), thinking tokens of a run and of a card whose provider reports none, the median difference of a run and of a decision, the median of comparable cards when fewer than three compare, a model's tier, the decision status icon, a decision's per-step model share (the cost route groups by decider, not by model), and decision keys on Taskboard cards (a board card names no decision record key).
- Not here yet: the Decisions log, chat turns, Run pages and Progress & Story (card to be created "Hover details in Decisions, chat, Run pages and Progress & Story").

## Run area

AGT-5023 turned Development, Delivery and Operations into the Increment 3 Run pages (`frontend/src/app/features/run-area/`). Each tab has its own hash route; the area route names its first tab, except `#/delivery`, which opens Environments. The views the items opened before follow as further view tabs and keep their routes, so `#/workspace/deployments`, `#/workspace/operations/structure`, `#/projects/<id>/deploy` and `#/projects/<id>/operations` open as before. No API changed. The deployments, usage and remote-hosts features sit in the shell's import cycle, so the Run area reads their routes inline with its own wire shapes (`models/run-sources.ts`) and takes the usage snapshot the shell's footer already reads.

| Page and tab | Shows | Source |
| --- | --- | --- |
| Development, Overview | Current production release, any recorded deploy verification and decision, develop tip, running cards with CLI and lane age, Ready, and develop state by project | Board feed (`/api/v1/studio/board`), `/api/deploy/matrix`, `/api/develop-states`, `/api/operations/deploy-records` |
| Development, Completed | Cards in Completed, newest first, and how many after production went live | Board feed, `/api/deploy/matrix` |
| Development, Hosts & slots | Slot pools, hosts, executors, leases and host CPU | `/api/usage/cockpit`, `/api/v1/operations/structure/execution` |
| Development, Usage | Subscription windows, runs of the usage week with provisional cost, capacity queue | `/api/usage/cockpit`, `/api/operator/capacity` |
| Development and Operations, Security | Installation security posture and ranked findings | `GET /api/security/posture`, subject to `security.posture.read` |
| Delivery, Studio version | The next version of Studio with its cards, eight steps, hold, refusal and start, and the earlier versions | `/api/operations/studio-version`, `/api/operations/deploy-records`, `/api/projects/{projectName}/deploy/instance`; see [the page](../operations/studio-versions.md#the-page-studio-version) |
| Delivery, Environments | Production, gate workers, review hosts and the integration branch when reported. Project environments and installed parts remain available below. | `/api/deploy/matrix` |
| Delivery, Deploy flow and Deploy history | The newest 25 records, including observed steps, outcomes, cards, outage and duration | `/api/operations/deploy-records` |
| Delivery, Runbooks | Definitions for the selected project, with a link to its existing Deploy Runbooks view | `GET /api/projects/{projectName}/deploy/runbooks` returns the declared names, steps and environment kinds. A watched project with a checkout and no runbook definitions returns an empty list. A missing project or checkout returns 404. |
| Operations, Overview | Production, infrastructure escalations grouped by kind, backups and coding slots | `/api/deploy/matrix`, `/api/operations/deploy-records`, board feed, `/api/operator/backups`, `/api/usage/cockpit` |
| Operations, Infrastructure | Registered hosts, runtime metrics and host details | Existing remote hosts panel |
| Operations, Monitoring | Server readiness and environment health | Existing server readiness and environment health panels |
| Operations, Incidents | Current or most recent health incident per environment with an incident card link when reported | `GET /api/environment/health` |
| Operations, Recovery | Backup status, verification and the last restore receipt when reported. The previous Backups URL remains an alias. | Existing backup status panel |

The production figure uses a number when the recent successful record for the
running commit has a numbered ID. Other installations show their observed
version or commit. Development shows named verification and decision steps
when the reporter supplies them. A develop tip receipt describes the current
integration branch independently of that deploy.

Delivery counts recorded attempts starting at 00:00 UTC on 9 December 2026.
It follows [the deploy-record paging contract](../operations/deploy-records.md#read-the-history)
until it reaches a record before that date. Switch downtime uses the median
of measured outages in the newest 25 records. Build to host installed uses
the build start and the last successful coding-host installation in each
measured deploy over that same recent set.

Rollout wave grouping, repair-card associations, future deploy schedules,
and a cross-installation incident and postmortem history need additional
sources. The deploy flow shows step names supplied by the reporter.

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
| `chart-data`, `chart-quiet`, `chart-track` | report widgets (AGT-5604) | #1d4ed8, #aab4c3, #e6eaf0 | #5c86f5, #56647a, #2a3444 |
| `chart-watch`, `chart-bad`, `chart-on-bad` | report widgets (AGT-5604) | `status-warning`, `status-danger`, #ffffff | #e0a03c, #c8443f, #ffffff |
| `accent-6`, `severity-high`, `state-danger` (+ `-bg`, `-border`) | `--state-danger` | #c6362b | #f38ba8 |
| `accent-warn`, `severity-warn`, `state-warn` (+ `-bg`, `-border`) | `--state-warn` | #b05c0d | #fab387 |
| `accent-success`, `severity-pass`, `state-ok` (+ `-bg`, `-border`) | `--state-ok` | #1d7a46 | #a6e3a1 |
| `accent-3`, `severity-info`, `state-info` (+ `-bg`, `-border`) | `--state-info` | #2e59c7 | #89b4fa |
| `--lane-backlog`, `-ready`, `-progress`, `-human-review`, `-escalated` | `--lane-*-dot` and `--lane-*-bg` | Increment 3 values | Increment 3 values |
| `--lane-prep` | `inc3-core.js` line 18, backlog tone | #94a3b8, backlog tint | #94a3b8, backlog tint |
| `--lane-auto-review` | `inc3-core.js` line 21, review tone | #7c9ae8, review tint | #89b4fa, review tint |

Completed, Archive and Failed keep their values; Increment 3 defines no token for them. `fg-muted` keeps the readable `--fg-dim` value because `--fg-faint` does not reach 4.5:1 for text on either surface; the fainter tone is the new `fg-faint`, used for the sidebar group labels. Inter (100 to 900) and JetBrains Mono (100 to 800) ship as woff2 files under `frontend/src/assets/fonts/` with their SIL Open Font License files; the Studio requests no font from another host.
