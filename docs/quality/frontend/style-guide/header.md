# Studio header zones

This contract covers the global Studio header of the Increment 3 shell
(AGT-5019) and every task view element from the Increment 3 task header
(AGT-5021) through the summary tiles and the phone pane tabs. It records the current slots rather than
redesigning the headers. The task template order is guarded by
`TASK_HEADER_SLOTS` in
`frontend/src/app/features/task-detail/task-header-slots.ts`. The view bar is
in the Studio shell and hosts the projected board actions; a task view has no
view bar, because its task header names the view. The global alert is
projected from `app.html` before `app-task-detail`. Navigation is the sidebar
(`docs/design/README.md`, "Shell mapping"), not a header slot.

## Fixed order and fact ownership

| Level and order | Slot | Owned fact or action | Render condition | Treatment and origin |
|---|---|---|---|---|
| App 1 | Menu | Opens the sidebar drawer | Below 820 px | Icon button; the sidebar is the navigation (AGT-5019). |
| App 2 | Workspace and project pickers | Project picker scope, active project, auto mode, open task count | Workspace list available on desktop; project access available | The workspace name opens the Workspaces page and the arrow beside it, its own button, opens the workspace menu, whose last entry opens the same page (AGT-5561). The project picker follows after a slash and is one menu button. The place takes at most a third of the row; neither name wraps. A long workspace name ellipsizes first, the project label keeps a nine-character stem, and the tooltips of the workspace name and of the project picker carry the full name (AGT-5402). |
| App 3 | Search | Global search action | Studio shell open | Bordered search field; from 1280 px it keeps its label and takes the free space up to 420 px, from 1440 px it adds the Ctrl K hint; `5962926653`, AGT-5019, AGT-5402. |
| App 4 | Live state (`app-live-state-control`) | Running Studio version and commit, time of the last switch, develop usability with its reason and the active quarantine count | Operator session; the running build has a commit or develop has a known state | One frameless button with the shared status indicator, for example "Live 0.9.5". It adds "Last full run failed" for a line stop or "Version differs" when the running version is not the Update Center's stable version (else the release tag). Its panel lists version, commit, last switch and develop with the reason the next full run waits, opens Delivery, and holds the Update Center badge when configured. Test, kind and end time belong in the Develop tooltip (RT-7). AGT-5402, AGT-5450. |
| App 5 | Needs you | The scoped Escalated plus Human review count | Operator; its count takes the warning tint only when nonzero | The button shows only Needs you and its count. Other decisions, notices, the review host drift and the incomplete-data note live in its Attention shortcuts panel. Incomplete data adds a warning icon whose tooltip names the missing source. AGT-3576, AGT-5402. |
| App 6 | Task defaults | New-task CLI and model defaults | Operator | Header shortcut to the default coding agent in Workspace settings. |
| App 7 | Account | Theme (light, dark, system), sub-apps, Sessions and sign-out | Always on desktop; Sessions and sign-out for a networked account | Text-only account menu. The trigger shows the initials and, from 1440 px, the name; without an account it is an icon button that keeps the theme. Theme `d6b11df5d`, account `7fb0177069`, AGT-3356 moved usage to footer, AGT-5402 moved theme and Sessions into the menu, AGT-5495 added a row per sub-app with the hint Experiment. |
| Board 0 | Taskboard view actions | Board totals, Board/List, free-text filter, grouping and New card | Taskboard view active | The view bar carries the summaries and controls. The Filters panel contains the area and tag selections. New card opens the shared create dialog with the selected project scope and respects the mutation guard. The global project picker owns project selection. |
| Board 1 | Coding capacity | Used and total coding slots, claimable cards, dependency width | Operator on a board tab, published capacity available | One quiet line below the view bar on the board, scoped to the selected project or fleet; wraps on phones, tabular numbers. `app-capacity-line` owns this fact; dependency width is the minimum chain cover, including forks and joins (AGT-4053). |
| Task 1 | View bar | Open view and the area's view tabs | Studio shell open on a view other than a task | One row with the view title and the view actions; AGT-5019 replaced the tab strip. A task view omits it (AGT-5021). The Decisions lane sum and the active Documents count live here. The Decisions and Documents bodies begin with their controls. |
| Task 1a | `app-task-move-refusal` | Why this card's last move was refused; for a content refusal the review's concern, Accept with a written reason and Review again | The open card's last move was refused | Acute notice above the task; its refusal toast docks below the task header and the phone's full-width refusal actions, never over them. AGT-3873. |
| Task 2 | Global alert banner | Cross-task integration alert | Alert threshold reached | Single alert banner in `app-workspace-banner`; `5d496e73e`. |
| Task 2a | Archived project notice | The open tab belongs to an archived project and can be restored in Workspace Settings | Archived project tab active | Muted Deck-Panel notice in the editor; AGT-3820. |
| Task 3 | Phone primary lane action (`app-mobile-lane-primary`) | Current lane decision, or the acceptance refusal that replaces it | Primary action or refusal available below 600 px | Full-width shared primary button above the task header; a content refusal renders as a stacked block (AGT-3830). |
| Task 4 | `app-task-resource-status` | Resource limitation affecting this task | Resource finding exists | Notice; `2b1436acc`. |
| Task 5 | `app-task-header` | Task identity (key, title with rename, project, mode), lane pager and paging lane, run activity, execution host, attention holder, acceptance refusal, primary lane action, Run or Stop, menu, and the telemetry chips (model and thinking level, pipeline attempt and duration, review round, tokens and cost, created) | Task detail open; health incident cards omit it | Increment 3 header band, two wrapping rows (AGT-5021, prototype `task-detail-pro.js`). It replaced the hidden legacy `app-detail-header` and the task part of the view bar's toolbar. |
| Task 6 | `app-archived-task-notice` | Archive state and restore | Archived task | Notice; `1bc7b5703`. |
| Task 7 | `app-task-live-status` including `app-pickup-hold` | Current, hold reason and Way out, Next | A meaningful live status exists; hold only for a real hold | Status narrative; AGT-2315 (`029616f74`), hold `e942088b0`, AGT-2378 (`63246e17f6`) board-fresh overlay correction. |
| Task 8 | `app-review-capability-blockers` | Review capability a card in Post Processing lacks | Card in Post Processing with a blocker | Notice. |
| Task 9 | `app-cause-breaker-recheck` | Re-check for an intervention card that holds other cards | Card holds others behind a cause | Action row; AGT-3617. |
| Task 10 | `app-card-environment-badges` | Task environment facts | The card belongs to a release or has verified integration evidence | Compact wrapping badges; `4be44bafd`, AGT-3900. |
| Task 11 | `app-task-preview` | Explicit task preview | Preview exists | Notice; `53d8fd867`. |
| Task 12 | `app-batch-detail` | Batch verification and panel action | Current task is a batch member in a relevant phase | Notice plus ghost button; `27424297a7`, restricted by AGT-3463. |
| Task 13 | `app-older-brief-offer` | Older brief action | Older brief can be used | Action row; `1e21a6843`. |
| Task 14 | `app-brief-check-panel` | Brief check verdict, findings, run anyway and skip | A brief check result exists | Action panel; AGT-4727. |
| Task 15 | `app-quick-change-panel` | State of the quick change in Beta or, for Agent Studio itself, in Master, with a link to the Beta, failed step and pictures of its short check | The card has the quick mark and a quick change record | Status narrative with a picture row; AGT-5566, AGT-5567, AGT-5570. |
| Task 16 | `app-parked-blocker` | Authoritative reason work is parked | Current-lane blocker has a recorded cause or decision | Status narrative; `3e0d1f838`, AGT-2816 placement. |
| Task 17 | `app-decision-card-panel` | Decision question and options | This is a decision card | Action panel; AGT-2795 (`f6ba50863`). |
| Task 18 | `app-decision-blocked-notice` | Pending decision blocking this task | Pending decision exists | Notice; AGT-2795 (`f6ba50863`). |
| Task 19 | `app-escalation-summary` | Escalation and recovery actions | Escalated or needs input | Status narrative and action row; `3abe490ad`. |
| Task 20 | `app-command-deck` | The deck: project, agent (CLI, model, thinking level), pin mode, worktree and branch; the full CLI log and Open in VS Code | Task detail open | Collapsible deck, closed by default, with its bar always visible (AGT-5021). The deck owns the agent choice; the Overview no longer repeats it. |
| Task 21 | `app-task-summary-tiles` | Now (run outcome), Pipeline progress, Proof and code, Cost and relations | Task detail open | Four flat tiles; each opens the section that holds its facts (AGT-5021). |
| Task 22 | `app-pane-tabs` (phone pane tabs) | Which pane shows: Brief, Concept (concept cards), Runs, Review, Changes (coding cards), Relations, Result | Task detail open below 600 px | Phone tab row; each pane has the hash route `#/tasks/<key>/<pane>`. The same paths focus a section on the desktop page (AGT-5083). |

Environment health incident cards replace the normal task detail with an
incident record and operator links. The task toolbar and phone lane primary are
omitted for those cards because coding and lane actions do not apply. This is a
conditional rendering of the existing task header slots, not a new slot.

The global top row's child order is menu (phone), workspace name, workspace menu arrow, project
picker, elevation, search, live state, Needs you, defaults, and account. From
1280 px these six groups stay on one 48 px row and never overlap (AGT-5402). Workspace Settings, Team, Magazine and Environment moved to the
sidebar and its area view tabs (AGT-5019). The sidebar Chat item opens the full
Chat workspace (AGT-5086). The project chat panel toggle sits in the status bar
outside Chat. Navigating away closes the project chat dock. The Chat view
places its thread tabs above the page title. Style system places its theme
preview action beside the page title and uses the same theme preference.
The workspace picker uses the registry's workspace IDs and membership. A
project URL selects its workspace. The current workspace filters the project
choices and stays selected across unscoped views. The All workspaces option
exposes legacy projects and projects without a registry workspace. Below 768 px
the sidebar drawer lists Workspaces instead of the workspace name. The project
picker is available across Studio views when the user has project access. All
projects opens the installation-wide board. Search and the account control are
buttons. On the phone More panel theme is an icon button.
The live state reads the running build's version, commit, tag and
`deployedAt` from `GET /api/system/version`, as defined by the
[Stable release contract](../../../operations/stable-release-contract.md#release-identity),
and develop from `GET /api/develop-states`. While `interfaceCommit` names a quick
change, the panel and the phone More panel show "Interface <short commit>, server
<short commit>" instead of the one commit; on a narrow phone the button takes a
second line (AGT-5570). A line stop reads "Last
full run failed" (danger). The panel names the first failed command, the run
and its commit from `lastRed`, and says that the stop blocks new releases; the
text of `lineStop` stays in the tooltip (AGT-5562).
A running check reads "Develop running" (running).
Only `green` reads "Develop green" (success, warning with quarantined tests).
Without a line stop, `inconclusive` (neutral) and `red` (warning) read "Develop
not verified". The green and not verified labels add the quarantined count.
While develop is not green, the panel shows "Next full run:" with
`pendingWindow.admissionReason` below the last green commit. "Develop not
verified" leaves the button of a live build unchanged with the success tone.
Without a live commit the button names develop in the develop tone. Without a
selected project the most acute row counts: line stop, running, not verified,
then green (AGT-5450).
Needs you (`app-attention-control`) counts open decisions, including Dossier
gates. A quiet Notices count includes operational signals, backup warnings and
credential warnings. Both counts equal the rows in their respective sections
(R3). Each count stays blank, in its own reserved room, until its sources have
answered, so a loading header states no zero and nothing beside it moves. The button opens the Needs decision view at `#/decisions`, the same
destination as the sidebar Decisions item. Its queue is ordered
by known blocked cards, then occurrence age and identity. The selected decision
reads its evidence separately from queue membership. Notices open on demand.
Attention shortcuts retains the grouped list and its guarded actions. Below
768 px the Agent Studio mark opens the sidebar drawer, and the project picker and Needs you remain in the header. More exposes auto-pickup for a
selected project, session elevation when active, search, deploy identity and
develop state, task defaults, theme, the phone view, sub-apps (AGT-5495), Sessions and account controls under the
same access conditions as desktop; the compact header keeps its separate Live,
Develop, theme and Sessions buttons. From 768 to 1280 px the search button
uses its icon and accessible name. Search retains its keyboard shortcut at
every width.
The connection warning sits in flow immediately below the top bar in the
main column, followed by the workspace quota banner when the cap has an
actionable finding (`a98537a193`).

Usage totals belong in the footer (AGT-3356, AGT-5404). On desktop each
provider link shows only the provider name and its weekly percentage
("Claude 9%"). Two current accounts of one provider are numbered ("Claude 1",
"Claude 2") by account identity, so a refresh keeps the numbers. The account
code, plan and reset times are in the usage panel; the link's tooltip names
the account behind the number. When a host loses its provider sign-in, a
message after the link names that host. Today's cost shows the amount alone. When costs
are incomplete or old, or an account only has an old reading, one warning icon
follows it. Its tooltip is one sentence and its click opens the details.
Below 768 px, a single line shows pending recoveries, review state, the lowest
remaining quota and the number of stale accounts, and opens the full status
details. An account is stale when its reading is older than seven days and all
its known reset times have passed; it needs at least one known reset time to
qualify. The details retain each stale account's identity, readings and probe
state.

The document viewer header owns the separate Open and Assumed decision
counts. The Decisions view switch sits below the header so the counts keep
their existing place alongside document state and card progress. Both counts
come from the document descriptor when it declares decision entries.

Within the task header (slot 5) the first row is the way back to the
Taskboard, the lane pager (previous task, position, next task) and the paging
lane select on the left, and on the right the run activity (active or relevant
run only), the execution host (a concrete execution location), the attention
holder, the acceptance refusal, the primary lane action (only when available),
Run or Stop, and the text-only overflow menu. The second row is the task's key
and title (click the title to rename), its project and mode, and its telemetry
chips. The Studio shell derives the pager, lane options, run activity and
triage cluster (`TaskToolbar`, AGT-2819 decisions) and the header renders them.
The acceptance refusal (`app-acceptance-refusal`, AGT-3704) renders for a
Human Review Accept held by its integration verdict, refused by the server,
or refused by the card's acceptance readiness. It shows the reason beside its
next action: Retry integration for a failed integration, Send a round… when no
override can admit the card (AGT-3867, AGT-3934), otherwise Accept with override,
which asks for a written reason. A hold is omitted during the bounded Git wait (the
primary's skeleton is that progress); the attempt-gap notice owns its own refusal.
The reason truncates first at narrow widths; its tooltip keeps the full
sentence. AGT-3830: a content refusal (acceptance readiness
`review-concerns` or `no-content-verdict`, or a server `completion-content-gap`)
replaces Accept instead of preceding it: Review again is the primary, Accept
with a reason… sits beside it (Send a round… where the completion policy lets
no override admit the card, AGT-3867), and the reason reads the same words as the board
and Needs you. The open card checks its own readiness through
`POST /api/tasks/acceptance-readiness`. After a refused click the card stays
open: an overridable refusal opens its written-reason form in place (AGT-3873),
whose focused field is described by the reason, and otherwise the reason takes
focus. Its actionable status toast docks below the task header and the phone's
full-width refusal actions, stays above the status bar, and closes with Escape.
The refusal is rendered once: in the task header, or below 600 px in the phone's
full-width block, never as a hidden twin. The primary action can be Run now,
Stop run or the current lane's decision; its label comes from triage policy.
Run or Stop renders only when the primary is not already that action: Stop
while a run is live, Run for a Ready or In Progress card without one. The host
chip is a factual badge, the pager is a compact action group, and the lane
select is a navigation control. The menu owns secondary task actions. Show in
graph is a read action in the task header menu when a card has a project.
In Human Review, the primary action uses the fresh task-detail integration
verdict. An integrated or not-applicable delivery offers Accept without waiting
for optional Git provenance; a held action names its delivery reason on hover.
Below 600 px, the same primary action renders full width above the task header,
or the acceptance refusal in full above its full-width actions; the header keeps
its secondary menu and pane tabs. On desktop the four tiles jump to sections
of the scrolling detail page. The task header shows the attempt and duration
when the pipeline or current run provides them.

The task lane itself has one canonical name and tone from
`lane-presentation.ts`. The header's lane select names the **paging lane**;
the Overview sub-line names the **task's actual lane** when these differ. Do not
copy a host, task state, lane, or action into another slot just to make it more
visible. If the paging lane differs, label the difference explicitly.

## Visibility and treatment

Each block needs an affirmative relevance condition for the current task lane
and phase. A block with no fact or available action renders nothing. Do not
show “does not apply”, “not in a batch”, or a loading placeholder for a block
that may stay empty. A genuine in-progress operation can show its own progress.
The global alert describes cross-task health; it is not repeated as a task
notice. A parked blocker precedes the derived escalation summary.
For an Escalated card, the Current/Next strip names the operator decision even
when an earlier Auto Review integration queue or phase remains in its live status.

Use one treatment per class: status narratives use `m.deck-panel-muted`,
notices use `m.deck-panel`, acute alerts use `m.deck-panel-attention`, and
action rows use the shared button vocabulary in [buttons.md](buttons.md).
Use one primary action per group; safe alternatives use secondary, tertiary
actions use ghost, destructive actions use danger. Never wrap an existing panel
in another panel shell. Never add a colored left accent edge. Status indicators
follow [the AGT-3402 indicator contract](../../design/status-indicator.md);
this guide does not define new status tones.

## Size and themes

The header is one row of `--studio-topbar-h` (48 px). The view bar keeps the
`--studio-tabbar-h` 36 px minimum row height; controls fit within it and keep a
common baseline. A long view title truncates. Below 820 px the view bar wraps
its actions to a second row. The task header's two rows wrap: its actions stay
right-aligned and reachable at 1024 px, the title wraps instead of truncating,
and excess actions stay in the existing menu. Never let the toolbar clip its primary action or force page-level
horizontal overflow. Check light and dark theme states, including focus and
hover treatments, with semantic tokens.

## Adding a block

Add the child in the slot order above, register it once in `TASK_HEADER_SLOTS`,
state its precise lane and phase relevance condition here, and extend the
focused component and Playwright coverage. If it carries a fact already owned
by a slot, extend that owner instead of adding a duplicate block.

`app-elevation-control` owns live session classes in the global navigation row
(AGT-4017). It renders only while a live session carries a class, uses the
shared neutral status indicator, and discloses agent, session end and remaining
direct arming time. The compact session end uses hours or days; ∞ means until revoked.
The Elevated label and direct-action timer stay readable under compression.
On phone the compact Elevated label and timer open the same
responsive session controls. While elevated, the phone header places authority
and More navigation above the existing action row, allowing that row to wrap
without overlapping the chip. Its dialog reuses Access's Re-arm with step-up,
End elevation and End session actions, links to and focuses Elevated sessions
after its data renders, and shows
a quiet last-hour arming notice. It is a global navigation child, so it does
not belong in `TASK_HEADER_SLOTS`. No task header repeats this fact.

## Team member page

The team member header places the identity and actions first, the owner-only
profile figures and session details next, and name history immediately below
them. The section switcher comes after the header. The profile uses one flat
Deck-Panel surface with tabular figures and wraps its sections as the header
narrows. Workspace and installation views share `app-team-member-profile`.

## Team page

The header of the team page (`app-team-overview`) holds the title, one quiet
line on the team rights beside it, and the page switcher with the workspace
picker. The line says until when the rights last, that they last until the Owner
ends them, or which members paused. Only the paused line carries a button,
**Continue**, and only for the Owner on People; on Manage the permission row
owns that action. The line is absent while the team loads
and after dated rights ended; Manage names that state. The line wraps below the
title on a narrow screen.
