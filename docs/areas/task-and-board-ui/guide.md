---
tags: [task-and-board-ui]
---

# Task and board UI

This area covers the surfaces an operator works in every day: the board with its lanes and cards, the task detail with Overview, Timeline and Result, the escalation views, and the Decision Desk. Today the board renders every project or one project in three lane groups plus an optional Delivery group, and a task opens progressively from a bounded core read before its detail resources load.

## At a glance

| Topic | Today |
|---|---|
| Board | Three lane groups (Backlog, Active, Done & Decide) plus a Delivery group, for all projects or one project |
| Lanes | Ten canonical lane keys in one presentation catalogue; Escalated and Code not complete only show when they hold cards |
| Task detail | A fixed head of two rows and ten tabs: Overview, Brief, Code, Tests, Delivery, Pictures, Team, Activity, Cost and Related; concept cards add Concept after Brief. Only the content below scrolls, and each tab has its own hash route |
| Task switch | Board record, then `GET /api/tasks/{id}/core`, then `/details/*` resources of the open tab |
| Escalations | Escalated lane grouped by cause burst; escalation summary panel in the task detail |
| Decisions | Decision Desk tab with Open and Answered views, opened from the header bell |
| Scripting | `studio-op` board working set and single-card commands; Task API skill for bulk work |
| Phone view | `#/m` shows the pages Today, Decide, Projects, Read and Team with a navigation bar at the bottom; it loads no board |
| Sub-apps | `#/apps/morning-round` opens the morning round, an experiment, in place of the Studio pages |

## What it does

### Board

| Element | Behaviour |
|---|---|
| Lane groups | Backlog group: Ready, Preparation (orchestrator intake, only while it holds cards), Preparation, Backlog. Active: In Progress, Code not complete (hide when empty), Post Processing. Done & Decide: Escalated (hide when empty, shown while dragging), Human review, Accepted, Archive ([board-lane-layout.util.ts](../../../frontend/src/app/features/board/components/board-lane-layout.util.ts)) |
| Lane names | One catalogue maps keys to names: `4-auto-review` reads "Post Processing", `6-completed` reads "Accepted" ([lane-presentation.ts](../../../frontend/src/app/models/lane-presentation.ts)) |
| Moves | Drag and drop, within-lane reorder, lane dropdown, bulk lane actions; optimistic paint with revert on error (`BoardMutationsService`) |
| Filters | Search plus owner, project, type and tag facets; the `#filters=` hash segment round-trips; active filters show as removable chips |
| Large lanes | Cards mount around the lane viewport; Archive pages its history through `GET /api/tasks/archive` |
| Delivery group | Per-environment delivery columns from `GET /api/projects/{p}/deploy/lanes`; collapses to a right-edge rail that keeps counts |
| Narrow widths | A group switcher shows one container at a time with the counts of the others |
| Create | Create-task dialog with card writing guide help and pre-filled follow-up entry points |

### Task detail

| Element | Behaviour |
|---|---|
| Progressive load | Paints the resident board record, then the 16 KiB core, then git, usage, review, documents and history resources; each section has its own loading, stale and retry state |
| Core cache | 48 cores or 512 KiB, ETag revalidation, two adjacent cores prefetched for the pager |
| Activity, pipeline | Pipeline with the run history for this card only, newest first, with CLI, model and thinking level per run; the conversation stands above it |
| Activity, timeline | The per-task event ledger (`logs/timeline.jsonl`) with the latest completion-loop verdict pinned on top |
| Overview, result | Metric head, problem to solution overview, then the `status.md` body; one derived run outcome drives banner, chip and pipeline verdict |
| Activity, conversation | Conversation transcript with one composer; sending to a running task stops it with reason `followup` and continues |
| Code | Diff grouped per file, path hints for colliding names, sandboxed Markdown and HTML preview |
| Triage | j/k and arrow keys walk lane peers; actions auto-advance; Back and Forward restore the task and its lane position |

### Escalation and decision views

| Element | Behaviour |
|---|---|
| Escalated lane | Splits into bursts of cards with the same recorded blocker type close in time, then one group for the rest |
| Escalation summary | Escalation reason, review verdict, delivery context and the gate's recommendation, aggregated from existing artifacts |
| Decision Desk | Open and Answered queues from `GET /api/operator/attention`, detail via `POST /api/operator/attention/detail`, dismiss and run-anyway actions |

### Phone view

On a phone the Studio opens as an app. It starts with Today, which says whether anything needs you; Decide, Projects, Read and Team are the other tabs. The pages Operations and Journal lie below Today. The design is in the [phone Dossier](../../mobile-app/index.html).

| Element | Behaviour |
|---|---|
| Short address | `https://<studio>/m` opens the phone view on every device, also on a computer, and `/m/decide`, `/m/projects`, `/m/read`, `/m/team` or `/m/now` opens that page. The address becomes `/#/m/<page>`; an unknown page opens the start page |
| Address | `#/m/today`, `#/m/decide`, `#/m/projects`, `#/m/read`, `#/m/team`, `#/m/now` for Operations, `#/m/journal` for the [journal](../../operations/journal.md), `#/m/listen` for the podcast, `#/m/project/<id>` for one project, and paths below them such as `#/m/read/<project>/<document>`; one card is `#/m/card/<KEY>` and has no tab; `#/m` opens Today. Browser Back moves between pages and sub-pages |
| Opening on a phone | The normal address of the Studio opens the phone view by itself. A phone is a touch device whose shorter screen side is below 600 px, upright or turned; a tablet and a narrow window on a computer open the desktop. A goal, a Dossier, a card and the journal open their phone page. A link to one decision, one Magazine article, a sub-app, or a sign-in or approval step opens that. Every other address, such as a saved board or settings page, opens the start page |
| On the home screen | The installed app starts in the phone view on a phone and in the desktop on a computer |
| Navigation | A bar at the bottom with icon and label for each page and a count on Decide; a sub-page, a card and Operations hide it and show a back button, which leads to the page you came from. Each page keeps its scroll position |
| Today | One sentence says whether something needs you or what is broken. "You are needed" shows at most two questions: those that cards wait for, and the permission of the team when it ends within 24 hours or has ended; "Decide now" goes through all of them. Below it: the update to listen to, when the team wrote one in the last 24 hours; what has changed since your last visit on this device, at most three lines; your goals with their state; "Your studio in numbers" with four numbers and the project that misses its target; and one line about Operations. A visit counts as new after 30 minutes away. A part that cannot be loaded says so and the others stay |
| Tokens of the week | The rings at the top right of every main page show how much of the week's tokens each AI provider has used. An exclamation mark means that the week ends above 100 percent at this pace. A tap opens the percent used, the part of the week that is over, the expected end at this pace and the reset time |
| Listen | `#/m/listen` shows the updates of the last seven days: "Your update for Sunday" and "Five decisions to listen to". An update has at most four chapters, each spoken by a member of the team, with the text below. The bar above the navigation keeps playing while you change pages; it has play, 15 seconds back, next chapter and speed, and the lock screen controls it, too. After a chapter with a question you choose with a tap, open the question or answer later. The Owner switches the sound on per project under General, "Daily update to listen to", and sets the time there. Without it, without a Google key or above the monthly limit the update is text and says why |
| Menu | "More" in the page header opens a panel from the bottom edge: "Messages" with its state, "Morning round", for the Owner the cost of the sound this month and its limit, "Open the full Studio", the theme (Light, Dark, System), how the stages of a project look (a ring or a line with names) and "Sign out". Back, Escape or a tap outside closes it |
| Messages | Off until you switch them on for this phone. Then choose "Show the question" or "Only the number" and a quiet time (22:00 to 07:00 at first), or send a test message. On the iPhone the app has to be on the home screen first. A tap on a message opens the question, or the list when it is already answered. Signing out ends the messages on this phone |
| Talk to a member | "Talk to" on Today, on a question with a recommendation, and on Team starts a spoken conversation about what the page shows. A member can propose an answer; only your tap on the question answers it. Without a Google key, or with the project setting off, the button says "Write to" and opens the chat. See [voice conversation](../../operations/setup/voice-conversation.md#on-the-phone) |
| App icon | Shows the count of the Decide tab where the phone supports it, while the app runs |
| Decide, list | Everything that waits for the person, longest wait first, in the segments Questions, Accept and Stuck. The count on the tab is questions plus stuck cards. "Start" goes through the open segment one by one |
| Decide, one question | The question, its short text, how long it waits and what it holds, and the choices with the recommended one first and selected. A question of a team member names who asks. "More details" and "Proof" open as panels. "Later" goes to the next item |
| Answering | The answer waits five seconds behind "Undo", is then sent, and the next question follows. Leaving the page sends it at once; if the server refuses it, the list says so. A changed question loads again and is not answered. An answer that needs the second factor asks for it in a panel |
| Accepting on the phone | Cards that only the Owner may accept come first, under their own heading and with their reason; "Start" goes through them one after the other. Finished work shows review, tests and result pictures. "Accept" is active only when the server permits it; otherwise one sentence says what is missing. "Send back" and a stuck card ask for one instruction |
| Projects, list | One sentence says how many projects do well. A project that misses its target stands on top as a card. Then the five stages over all projects, and the projects by workspace with one sign each. The ring shows Build, Release, Run, Use and Learn clockwise from the top: thin is fine, thick needs a look, dashed is not measured. Inside is a check, an exclamation mark or, without a measure or a value, a question mark. "What the signs mean" explains it. A tap on a stage lists the projects with those that need a look first |
| Projects, one project | "Is it successful?" shows the chosen number with its line and target. Below it the five stages and the open goals. Without a measure, a person who may change the project settings chooses a number and types a target; the same person can choose another number later |
| Projects, one stage | One card per number with its line, target and sentences. A tap on the line shows the value of a week, and "How it is measured" explains the number. The last row leads to the next stage. A number that nobody measures says "Not measured"; Use and Learn have no numbers yet |
| Read, list | Search over titles and first sentences, "Continue reading" with the progress, documents with questions for you, new documents of the last seven days with release pages and reports of team members, then the rest by kind. Older documents appear only in the search |
| Read, document | "Short" shows the summary and the open questions, "Full" the whole document in one column, "Contents" the headings. Text size in three steps, a progress line and the minutes left. Wide tables and pictures scroll inside themselves |
| Read, questions | Choose an option and tap "Send 1 answer"; the answer is recorded in the document like on the desktop. A recommendation is only sent when you choose it. A question without options is answered in the full Studio |
| Read, memory | Place, text size and read marks stay on this device per document; signing out deletes them. An answer that is not sent yet stays on the device too |
| Team, People and Goals | Two tabs with their own addresses, `#/m/team` and `#/m/team/goals`. Above both stands when the team stands still, since when and why, or that its permission ends within 24 hours. "Renew for 7 days" asks for the second factor in a panel; a person without the right sees the notice without the button. People shows each member with its face, its role and what it does now or did last, and says when one is stopped; below it the state of the permission and the last results. Goals shows each open goal with its state, what it waits for or its next step, its steps and who is responsible, then the link "Archive" to the goals that ended, and the limits |
| Team, one goal or member | A goal shows its state, the next step and who takes it, the question it waits for with "Decide", who is responsible, all steps with dates, the latest entries and its documents. A member shows what it does now, its next run, weekly budget, last five results and the goals it is responsible for; "Write to" opens the chat in the full Studio with the message addressed to it. Roles, budgets and new goals stay on the desktop |
| Card | One card with its project, title and state, the short version, the four steps with their times, what it waits for, the result with its pictures, and the version it went live with. When something of the card waits for you, "This needs you" comes first and opens the question. Rows of Operations, Team and Decide that name a card link to it. Back returns to where it was opened, else to the start page. The page only shows; "Open in the full Studio" opens the card for every change |
| Full Studio | "Open the full Studio" starts the desktop in this browser tab. Opening the Studio again shows the phone view. A link of the phone view to a page of the full Studio opens it in the same way. On the desktop below 768 px, the header's More menu offers "Phone view" to return |
| Journal | "Open the journal" on Today shows what changed, what the team learned and what waits for you, newest first, with a line above the entries that are new since your last visit. A tap opens one entry on its own screen; a question leads on to Decide |
| Operations | Says first whether the technology works, with at most three problems that each open the page that helps, and one row each for the websites, the Studio with its version, the test server and the connection to the AI providers. A row that nobody measures yet says "Not measured". Then the work: cards in work, in line and finished today, how many of the line wait for a decision from you, and the running work. Last the finished cards of the last seven days, with the number on a tap. A tap on running work opens its short version, its steps with times and links to the page of the card and to the full Studio; the arrow of the row opens the page of the card at once. The page refreshes every 20 seconds while visible and says how old the data is when that fails |
| Loading | The phone view requests no board, no task list and no live board connection; signing in at 390 px returns to the phone address |

### Sub-apps

A sub-app is another way to look at the same work, next to the normal Studio pages. The first one is the morning round. It is an experiment. The design is in the [sub-apps Dossier](../../studio-sub-apps/index.html).

| Element | Behaviour |
|---|---|
| Open | "Morning round" in the account menu, in the header's More menu below 768 px, and in the menu of the phone view; or the address `#/apps/morning-round` |
| Return | "Studio" at the top right returns to the page before it. Browser Back works too |
| Open at start | The arrow beside "Studio" holds "Open at start on this device". Studio then opens the sub-app when the link has no address. Leaving through "Studio" keeps the choice; the same menu entry clears it |
| Unknown address | An address without a known sub-app opens the normal Studio |

The morning round shows where one project stands, through the six people who answer for it, and collects your answers to their open decisions. In the round, no decision is sent before "Send" on the last page. A question you type to a member is sent at once.

| Element | Behaviour |
|---|---|
| Project | Stands under the name in the bar. With several projects it is a picker; the last one opens again on this device |
| All | The round of the day as six tiles, each with one sentence, one number and a small chart. "Full report" opens the page of the member. "Start the round" goes through all six and ends at the minutes. The number at a portrait counts the questions without an answer |
| Overview of a project | The same six tiles stand at the top, for the Owner only, when the project has a round or its round is switched on |
| State of a tile | "<Name> is writing" or "Waits" during a run, "No report today" with the reason, "Not staffed", or "Report of <weekday>" for an older text. A date to answer by stands at the bottom. The figure stays in all states except while the member writes |
| Listen | "Play the round" reads the texts aloud, as long as "Time I have" allows. Picture, name and the text with the spoken word marked stand below the tiles; "Next" goes on, "Shorter" ends after the current part, "Tell me more" adds one, "Stop" ends. "Play <Name>" on a tile plays only that member and shows the text in the tile. The tile of who speaks has an accent border and fills with the progress; "Heard" marks those before. The sound stops when you leave the page or a run begins. When nothing can be played, one line in the head says why |
| Run again | "Only new figures" names the members whose figures changed; "All six" writes every report again. Each choice shows what each writer needs and has left this week. If a member has too few tokens, click to confirm the extra spend for this run. The button is missing while the server cannot start a run |
| One person | The report of one member: all six people at the top, the headline with a button to the matching Studio page, three key figures, the charts the member chose, the text in four parts ("What happened", "Why", "What I do next", "What I do not know"), the comparison, and "How this report was made". "Previous" and "Next" lead through all six |
| Listen | "Listen" in the head, with the length of the report, or "Play" in the card "Listen to" below the text reads the report of today aloud and marks the spoken word. "Shorter" ends after the current part, "Tell me more" adds one. The sound stops when you open another member or leave the page. When nothing can be played, the card says why. A member without a text today has neither |
| Marks and sources | The text and each prepared answer say "Proven", "Derived" or "Unknown" and link their sources. A card shows the lane it is in now |
| Objection | After the texts, each member may object once to a colleague: something is missing, not proven, or has a cost nobody named. The objection stands with its sources on the page of the member it is about. Without any, the start page says "Nobody objected today", or why nobody was asked |
| Prepared questions | A tap opens the answer the member wrote with the report. It asks no model and saves nothing |
| Ask a member | Type a question on the page of a member. The question and the answer are messages in the chat of the project, so "Open in the chat" shows them there later. The steps and the text appear as they arrive, "Stop" ends the answer. While another answer runs in that chat, the question "waits for the answer before it" and can be taken back. The answer says "Proven", "Derived" or "Unknown" with its sources, or "Not marked" when the member gave no valid mark. A member can propose a colleague with "Continue with". The page lists the questions of this visit only. When the member cannot answer, for example because it is paused, the page gives the reason instead of the input |
| Ask the team | Type your question below the tiles on the start page. The chief of staff answers first and chooses who else can help. The Studio chat takes that role when the chief is unavailable. The others answer one at a time, even if you close the page. Return to see the answers, marks and sources. The list shows who is next, who could not answer and why someone was left out. Choose "Ask &lt;name&gt; too" to add that person once. If the choice is missing or invalid, you can ask each colleague yourself. "Stop" ends the current answer and cancels the waiting ones |
| Older figure | Figures and decisions are always live. When a figure changed after the text was written, the page says "The text is older than the figure" with both values and times |
| New report | While a member writes, the last report stays. When a report failed, the picture is grey and the page gives the reason, the time and the last text with its date. On a day without a round the title names the last one, for example "Round of Friday" |
| Decisions | The open questions of the project and of the whole workspace stand on the page of a member: releases and deploys with the release manager, an incident of an environment with deployment and hosting, a question a member asks on its own page, all else with the chief of staff. Each shows its options, what an option leads to and the recommended one; none is chosen for you. A question Studio answers elsewhere has a link. Proposals and objections of a member are on the Team page |
| Minutes | Every decision with your answer, what it leads to and "Change". A question without an answer says "No answer yet" and stays open. "Send" sends the answers one after the other and shows for each: "Sent", "Waits for you", "Changed since you read it" or the reason it failed |
| Second factor | Answers that need it wait until the others are sent. Each one has its own confirmation |
| Read aloud | Off by default. The Owner switches on "Read the morning round aloud" in the project settings under General. The texts then go to Google, which turns them into sound; in the free tier Google may use them. The same place shows the monthly limit of the workspace, 5 US dollars by default, and the amount used, calculated from the list price |
| Leaving | Chosen answers live in the open page only. Studio asks before you leave while some are not sent |
| Old report | On the page of a member, a report older than one day is shown as "Last report" with its date and age, not as the text of today |
| Not staffed | Nobody holds this role in the project or its workspace. The figures stay, without a text |
| Not available | Studio could not read this part. The other parts stay; "Load missing parts again" repeats only what failed |
| Talk | Only for the Owner, and only when the project setting "Voice conversation in the morning round" is on: speak or type with the member of the page, with transcript, looked-up answers and notes. It decides nothing. See [voice conversation](../../operations/setup/voice-conversation.md) |
| Schedule and skills | For the Owner, at `#/apps/morning-round/setup` or through project settings, General, Team, "Morning round". Everybody else reads "Only the Owner can open this page" |
| Schedule | Switches the automatic start on or off, for working days or every day, at 06:00, 07:00 or 08:00. A change is saved at once. The schedule shows the weekly tokens left for each member. Scheduled runs skip a member with too few tokens and show “Weekly budget used up” |
| Run of today | Who wrote when, with which skills and tokens, and why a report is missing. "Write again" lets one member write again; Studio asks for confirmation if the member has too few tokens left this week. "Earlier runs" lists every run with its cost |
| Skills and widgets | The text of each skill, and below the skill of a role its widgets with today's figures: one stands on the overview, one to four in the report. Skills are not edited here: "Suggest a change" and "Ask for a new widget" put a card into the backlog. A trial report comes before the change counts |
| Weekly quota used | Belongs to the subscriptions of the installation, not to one project. The figure is the most used subscription; the page of the cost controller lists all |

## How it fits together

```text
+-----------------+   GET /api/tasks/grouped   +---------------------+
| Task index      | -------------------------> | Board (TaskService) |
| (backend)       |   SignalR /hubs/v1/studio  | lanes, filters      |
+-----------------+ -------------------------> +---------------------+
        |                                                |
        | GET /api/tasks/{id}/core                       | click, pager, URL
        v                                                v
+-----------------+                            +---------------------+
| Core cache      | -------------------------> | Task detail shell   |
| 48 / 512 KiB    |   paint core first         | Overview, Result    |
+-----------------+                            +---------------------+
                                                         |
                       GET /api/tasks/{id}/details/*     v
                     +--------------------------------------------+
                     | git, usage, review, documents, history     |
                     +--------------------------------------------+
```

The board is the single owner of the grouped store and refreshes on mutations, hub events and a 30 s conditional heartbeat; selecting a task never re-reads the board. Lane state comes from the backend task index, and the frontend only presents it.

## Where it is in the Studio

| View | Where | What you see |
|---|---|---|
| Workspace board | `#/board`, "All projects" row in the Explorer project picker | Every project's cards in the lane groups |
| Project board | `#/projects/<project>/board`, project row in the Explorer | One project's lanes; filters as `#filters=...` |
| Task detail | `#/tasks/<KEY>` or `#/tasks/<KEY>/<pane>` with the tabs `overview`, `brief`, `concept` (concept cards), `code`, `tests`, `delivery`, `pictures`, `team`, `activity`, `cost`, `related`; the old names `runs`, `review`, `changes`, `relations`, `result` and an old `?view=<tab>:<inspector>` open the tab that took over | Head, tab row and one tab at a time; a card opened from a board starts on Overview |
| Decision Desk | `#/decision-desk`, bell control in the header | Open and Answered decisions with detail |
| Journal | `#/journal`, `#/journal/<project>`, item of the group Work | Changes, results of improvements and open decisions with the opened entry; see [the journal](../../operations/journal.md) |
| Activity Feed | `#/feed`, Activity icon in the left rail | Owner actions and task events across projects |
| Phone view | `/m`, `#/m/<page>`, the normal address on a phone, "Phone view" in the narrow header's More menu | Today, Decide, Projects, Read and Team behind a bottom navigation bar |

Routes are parsed in [studio-route.ts](../../../frontend/src/app/core/navigation/studio-route.ts).

## Commands

| Command | What it does |
|---|---|
| `studio-op snap` | Lane counts, Progress with CLI, escalations, Human Review verdicts, gates, open batches |
| `studio-op card KEY...` | Lane, route, parked reason, review verdict and integration state |
| `studio-op ready`, `queue`, `why [KEY]` | Ready in claim order, with the reason each card is not claimed |
| `studio-op move LANE KEY...` | Move cards; use `accept` for completion; Archive needs `--reason` |
| `studio-op top KEY...` | Put cards first in their project's Ready queue and read it back |
| `studio-op accept KEY...` | Accept with the green-evidence check; refuses with `accept-refused` |
| `studio-op park` / `unpark` / `attempts` / `brief` / `summary` / `title` | Single-card operations |
| `studio-op watch` | Poll for lane changes, new escalations and red gates |
| `GET /api/tasks/grouped` | Board read with ETag; `?completedSummary=true` for a small Accepted lane |
| `GET /api/tasks/{id}/core` | Bounded task core for the first detail paint |
| `GET /api/tasks/{id}/details/{overview,git,usage,review,documents,history}` | Per-section detail resources |
| `GET /api/tasks/{id}/timeline` | Task timeline events |
| `POST /api/tasks/{id}/move`, `POST /api/tasks/reorder`, `POST /api/tasks/{id}/move-to-top`, `POST /api/tasks/batch-move` | Lane moves and ordering |
| `GET /api/tasks/ready-queue` | Ready in dispatch order |
| `GET /api/journal` | What changed, what the team learned and what waits, for the page Journal |
| `GET /api/operator/projects/brief` | How every project is doing, for the phone's Projects page and Today |
| `GET /api/operator/servers/brief` | How busy every server is, for the phone's Servers page, Today and Operations |
| `GET /api/workbenches?view=brief` | The small document list of the phone's Read page |
| `GET /api/v1/studio/board?view=brief` | The small board of a page without cards: sidebar and footer counts, Decisions rows |
| `GET /api/workbenches?view=index` | Names, columns and open decision counts of all documents, read by every desktop page |
| `GET /api/projects/settings?project=X`, `?view=board` | The settings of one project; pickup mode and lane sorting of every project for the board |

No `scripts/*.sh` targets this area directly; frontend checks run through `scripts/agent-check.sh`.

## Limits and known gaps

- The lane key `3a-failed-pickup` exists in the catalogue and the board filters count it, but no board lane group renders it.
- Four presentation topics stay open in the consolidated Dossier: the narrative reading view, the Timeline presentation contract, the escalation information architecture, and the project scope control.
- The escalation view still carries the duplicate outcome surfaces that the escalation IA Dossier proposed to remove (unverified).
- Decision requests as first-class cards are only partly reflected here: the Decision Desk exists, but the board has no dedicated decision lane; open decisions appear as counts in the Explorer project rows.
- `docs/system/ui-standard/rules.md`, which the look and feel Dossier names as the home of the U-rules, does not exist yet; the standard holds only the Access page pilot.
- Git hunk-context expansion in the diff view is not implemented.
- Doc drift: the task-detail README still titles itself `job-detail` and cites `job-detail.ts`; the board README names `JobColumnComponent` and `JobCardComponent` (now `TaskColumnComponent`, `TaskCardComponent`).
- Doc drift: the route map in Studio Route Restoration lists neither `#/decision-desk` nor the `task` inspector tab, and it still lists an Epic detail route `#/epics/<task>` that the route parser does not accept.

## Plans and further reading

| Document | What it covers |
|---|---|
| [Task and board UI decisions](../../operations/task-and-board-ui/index.html) | Consolidated Dossier: three recorded decisions, four open topics |
| [Task switch performance](../../task-switch-performance/index.html) | Bounded core, progressive resources, measurements |
| [Studio look and feel](../../look-and-feel-overhaul/index.html) | Component library and page-by-page UI standard |
| [Task Timeline redesign](../../operations/timeline-redesign/index.html) | Timeline categories, rows and delivery slices |
| [Escalation view information architecture](../../operations/escalation-view-information-architecture/index.html) | Blocker placement in escalated task details |
| [Decision cards](../../operations/decision-cards/index.html) | Decision requests with their own lifecycle |
| [Admin design guideline](../../operations/admin-design-guideline/index.html) | Flat-surface contract for admin UI |
| [studio-op](../../operations/setup/studio-op.md) | Board working set and single-card operations |
| [Operator API](../../operations/operator-api.md) | Ready queue and claim decision routes |
| [Task API skill](../../../.agents/skills/task-api/SKILL.md) | Scripted create, move, reorder and triage |
| [Frontend domain](../../system/domains/frontend.md) | Route restoration, task core cache, board reuse |
| [Tasks domain](../../system/domains/tasks.md) | Board read contract, conditional reads, bounded core |
| [Studio Route Restoration](../../concepts/studio-route-restoration.md) | Hash route schema and route map |
| [Card writing guide](../../system/contracts/card-writing-guide.md) | How a card brief is written |
| [Protocol style](../../system/contracts/protocol-style.md) | Result view contract |
| [Style guide hard rules](../../quality/design/style-guide-hard-rules.md) | Binding UI rules |
| [UI standard](../../system/ui-standard/README.md) | Pilot pages and patterns |
| [Board README](../../../frontend/src/app/features/board/README.md), [Task detail README](../../../frontend/src/app/features/task-detail/README.md) | Code-level notes |
