# Frontend Domain Map

Version: 2026-11-17
Status: System-of-record map for frontend changes.

Card delivery badges are shown for cards named by a release or with verified
integration evidence. An unreleased integrated card can show pending delivery;
an unintegrated or incident card has no badges. A failed
deployment remains visible on the card after an environment rollback, with the
failed release version and attempt date, until a later deployment of a release
containing that card succeeds. A successful rollback after a failed attempt
reads "Failed, rolled back"; a rollback that withdraws a previously successful
card reads "Rolled back". State labels use product wording, and the badge text
wraps so release versions and dates remain readable on narrow board cards.

Needs you shows a review-host row when a differing release claims review work.
The status-bar trigger shows a compact Review host cue while the row is open;
the row opens the affected Execution Hosts detail and its Update review host
panel.

Concept cards and detail views show the dossier and review state without code
delivery indicators. They omit build and test evidence, delivery integration,
and checkout context. Concept acceptance remains available when a stale
integration status says pending. A pending review held by its host shows the
current load or slot-capacity reason in the live status line instead of a queue
position.

A concept card with a Dossier has a Concept tab (AGT-5018) and opens on it
while it waits for its concept review. Since UI-1 the tab spans the page width
above the reading and operations columns and holds the shared Report and
Decisions workspace from `features/dossier-reader`: the delivered report in a
sandboxed reader beside a hideable decision rail (reading mode), one decision
state per Dossier shared by the report's inline controls, the rail and
Documents (`DossierDecisionStateStore`; recommended is not confirmed) and used
by the goal page through `dossierDecisionSession` (AGT-5555), section
comments for one follow-up round, and the approval that creates the
implementation cards. Decisions lists such a card in the Concept review group under Human review. The rules and routes are in
[tasks.md](tasks.md); `e2e/task-detail/concept-review-on-card.spec.ts` covers
them on the demo stack.

The Concept tab also frames the HTML previews of the delivery (AGT-5027):
every `.html` file below the Dossier folder except the entry the report shows,
and every `https:` link of the document, in one frame or two side by side, with viewport width, reload,
source view, open in a new tab, maximize (Esc returns) and adjustable height;
a fixed viewport wider than the frame is scaled down, never scrolled sideways.
An HTML file or URL added through its form lives in the browser session only.
Every preview frame has `sandbox="allow-scripts"` and never
`allow-same-origin`; a URL frame takes only `https:` URLs or Studio-relative
paths. `e2e/task-detail/concept-previews-on-card.spec.ts` covers it on the
demo stack.

Use this when a change touches Angular code, visual design, task-detail,
kanban, project pages, frontend polling, model selectors, menus, or Playwright
coverage.

## Decisions

`#/decisions` opens Needs decision. The same page owns Decision log
(`#/decisions/log`), Changes (`#/decisions/changes`), and Activity
(`#/decisions/activity`). Existing `#/decision-desk` links open Needs decision.
A link carrying both the decision project and receipt identifier opens the
Decision log, including links that still use the old desk path. Decision record
links under `#/decisions/<id>` still open their individual trail.

Needs decision groups Escalated by the recorded blocker cause, then shows
Human review and other open decisions. It joins lane cards and attention
occurrences by project and card. Older parks with an unrecognised cause appear
under Other escalations. The Needs decision count covers the visible queue.
Log and Changes badges count records returned by their respective reads.

Open card follows the task reference. Continue round and Retry open a
confirmation. Continue round uses the existing steer follow-up of the same
card. Retry uses the recorded recovery route where available. Host and agent
blocker retries requeue the card with Escalated as the expected source lane.
Decision choices and acceptance still use the decision evidence, preview, and
receipt flow.

## Studio UI library and Components catalogue

Generic shared primitives and overlay services live in
[`frontend/projects/studio-ui`](../../../frontend/projects/studio-ui/README.md).
The app imports their source through `@studio/ui`; old component paths are
export-only compatibility shims. New templates use `sui-` selectors, while
existing `app-` aliases keep the same implementation and appearance. Domain
components remain in the app. Help Markdown and legacy tooltip rendering enter
through host providers so the library imports no app or chat code.

The token entry is `projects/studio-ui/src/styles/_tokens-semantic.scss`.
The historical `src/styles` imports forward to that source. Theme semantics,
the primitive palette and exact-value compatibility scales are owned together;
compatibility scales preserve legacy values and do not imply a new design.

`npm run ui:catalogue:build` builds the separate Components app. `npm run build`
also builds it with base href `/catalogue/` into `dist/frontend/browser/catalogue`
(the container image does the same), so the Studio serves it at
`/catalogue/index.html`. The in-shell Style system page at `#/style-system` offers the catalogue in a new browser tab and previews both themes. Each component
has a README and adjacent `*.catalogue.ts` state data. `npm run ui:test`,
`npm run ui:lint` and `npm run ui:catalogue:check` run without a backend.
Catalogue screenshots cover recorded states at 1440 and 390 px in both themes.
`npm run ui:inventory -- /absolute/report.json` reports raw values, per-file
counts, control recipe implementations and pages ranked by one-off selectors.
`npm run lint:tokens` rejects new raw colours, font sizes and unknown token
references, including literal inline style bindings. Existing debt lives in
`scripts/style-token-baseline.json`; `--shrink` only removes debt, and the guard
rejects growth against the checked-in baseline.

## Studio shell (Increment 3)

AGT-5019 replaced the VS Code-like layout and the legacy header layout (and
their `vsCodeLayout` flag) with the shell of prototype Increment 3
(`docs/design/prototype-inc3/`). `StudioShellComponent` renders:

- a sidebar with the groups Work, Context, Run and Administration
  (`components/studio-sidebar`, items and their views in `studio-nav.model.ts`).
  It is 212 px wide or a 56 px icon rail; `UiPreferencesService.sidebarCollapsed`
  stores the choice and the Appearance settings offer it too. Below 820 px the
  sidebar is a drawer opened from the header menu button. Product and approver
  sessions see only their Work and Context items. Taskboard counts open cards
  in scope. Documents counts the workspace Dossier inventory, Goals counts
  the destination project's goal inventory, and Instructions counts the
  catalogue in scope. The footer links to the Handbook;
- the header: project picker, elevation, global search (Ctrl K), deploy state
  (Studio deploy identity and develop state), new-task defaults, theme, Needs
  you and account;
- a view bar that names the open view, shows the view tabs of the active area
  and hosts the board and task toolbars (`studio-tab-actions`);
- one view at a time, and from 768 px the `<app-status-bar>` footer with compact
  weekly quota readings. Below 768 px the footer is hidden and its grid row is
  zero, so the view reaches the screen edge (AGT-5489). The phone page Now shows
  running work, review, recoveries and quota instead, and the header's More menu
  holds the project chat button.

`StudioTabStateService` keeps the 20 most recently used views for Back-on-close;
there is no tab strip. The retired sidebar panels became pages or panels: the
Explorer tree became the Projects page (`#/projects`), which AGT-5388 reduced
to the header and the project portfolio table; a project's destinations open
from its hub, and Workspace settings > Workspaces creates, renames, orders and
deletes workspaces and adds, renames, moves, archives and deletes projects.
The removed tree's stored preferences are cleared on boot. Chat opens the workspace at
`#/chat`. Overview's Chat sessions page (`#/chats`) remains the destination
for older `#/chat-history` links. The board's Filters toolbar button and
the `/` shortcut open the Filters panel. The former Agents / CLI panel is
CLI management in Workspace Settings. Per-project CLI permission modes
are in the project hub's Settings section.
The legacy header's Dev tools menu is the System tools menu in the Workspace
settings view bar. `docs/design/README.md` ("Shell mapping") lists what each
sidebar item opens.

The Run items Development, Delivery and Operations open the Increment 3 Run
pages of `features/run-area` (AGT-5023): one view per area with a tab per hash
route, `#/development[/completed|/hosts|/usage|/security]`,
`#/delivery[/flow|/history|/runbooks|/studio-version]` and
`#/operations[/infrastructure|/monitoring|/security|/incidents|/recovery]`.
`#/operations/backups` still opens Recovery and selects its tab. The
views these items opened before (project Integration, Git and URLs, Releases,
the Deployment dashboard, project Deploy and Operations, Structure as
Topology, Remote hosts and Environment) follow as further view tabs and keep
their routes. Both Security tabs open the installation posture under the
existing security read permission. The Runbooks tab reads definitions for the
selected project and links to the existing project Deploy Runbooks view.
Studio version (AGT-5538) is the first Delivery tab, while `#/delivery` and the
sidebar item still open Environments. It shows the next version of Studio, its
cards, eight steps, the hold and the earlier versions. Only the installation
Owner sees the controls; see [the page](../../operations/studio-versions.md#the-page-studio-version).
See [Run area data sources](../../design/README.md#run-area).

The header's workspace select scopes the views (AGT-5115).
`WorkspaceScopeService` (`services/workspace-scope.service.ts`) holds the
choice, keeps it per browser and defaults to the workspace with the most
running cards, then the most open cards, then the registry default. Overview,
Taskboard (All projects), Projects, Decisions, Development, Delivery,
Operations and the sidebar Taskboard and Decisions counts read cards and
projects through it; All workspaces, or a workspace that holds every active
project, applies no filter. Opening a project makes its workspace the scope.
Facts without a project (installation, hosts, quota, change records) stay in
every scope. A new view with workspace-wide data reads through the same service.

The Workspaces page (`#/workspaces`, `features/work-area/work-workspaces`,
AGT-5561) is the one view that ignores the scope: it shows every workspace of
`ProjectLookupService.workspaceList()` as a tile and labels the chosen one
"Current". The workspace name in the header opens it, the arrow beside the name
opens the workspace menu, and below 768 px the navigation lists it. Card
figures come from `TaskService.grouped()` through `projectWorkTable`; running
is the In Progress and Auto review lanes. `withUnloadedCards` (`models/work-lanes.ts`)
adds the cards the board feed names only in `laneReferences`, because the feed
carries just the newest 20 completed cards. Open decisions count the decision
cards the feed carries. Goals are read per project, and one failed project
read shows "Goals not available" in that tile. An open goal is any goal that is
not draft, rejected, achieved, closed or dropped; `problemCount` of the goal
list tells which have a problem. A tile's name opens the Overview and its
decisions number opens Needs decision, each after choosing the workspace.

With All projects, Progress & Story (`#/progress`), Wiki (`#/wiki`), Goals
(`#/workspace/team/goals`) and Insights (`#/insights`) open their
workspace-wide form instead of the first project (AGT-5116). They read the
per-project endpoints (`.../milestones` and `.../design-walks`, `.../wiki/recent`, `.../goals`,
`.../cycle-time?detail=transitions`) for every project in
`WorkspaceScopeService.projects()` through `readEachProject`
(`core/workspace/per-project-reads.ts`, four reads at a time; a project that
fails is named and the others still show), and each carries a Project filter
(`components/filter-select`). The header project picker keeps these views and
switches between a project and the workspace form. The Goals sidebar badge
counts the goals of what the view lists.

## Runtime token sets and foreground roles

`ThemeService` owns two independent choices. `atp.studio.theme` remains the
`light` / `dark` / `system` preference. The typed registry in
`frontend/src/app/features/studio-shell/services/theme-token-sets.ts` supplies
palette families with both light and dark variants. The default family is
`studio-default`: its two empty override maps use the existing library CSS
unchanged. Appearance offers four opt-in families. AGT-4070, AGT-4071 and
AGT-4072 provide `preview-1` (calm and dense), `preview-2` (editorial) and
`preview-3` (workbench). The AGT-4148 synthesis, `preview-4`, applies
hairline surfaces, rounded controls and monospace record keys to the shell,
board, card detail and Operations. Each family supports both themes.
This checkout has no hosted font assets, so previews use the supplied system
fallbacks rather than fetching fonts. Contrast corrections live in the preview
maps and their text/surface matrix is covered by unit and browser tests.

A normal URL query, for example `/?tokenSet=preview-3#/board`, overrides the
family for that visit without changing the saved browser choice. Unknown query
ids leave the saved choice active. An explicit selection in Appearance saves
the choice and removes the query override, preserving other query parameters
and the hash route. Theme and System changes preserve the visit override.

`atp.studio.tokenSet` stores `{ "version": 1, "id": "studio-default" }`.
Only a registered id at the supported version restores. Missing, malformed,
unknown and future-version values resolve to `studio-default` and are repaired
on the next persistence effect. Blocked storage uses the same in-memory default.
The root carries `data-studio-theme="light|dark"` for the existing library
selectors and `data-studio-token-set="<family-id>.<resolved-mode>"` for the
runtime set. System changes update the resolved mode without replacing either
saved choice; the media-query listener is removed on service destruction.

`registerTokenSet(set)` snapshots a trusted typed descriptor with a stable
lowercase id, label, and both mode maps. `setTokenSet(id)` selects it without a
build; `tokenSets`, `tokenSetId` and `tokenSet` expose the registry, selected
family and resolved variant as signals. Prototype maps override central
`--studio-*`, `--font-*`, `--elevation-*`, `--model-family-*` and `--lane-*`
aliases on the document root. Switching family or mode restores
previous inline values and removes overrides absent from the next variant.
Primitives and the library bridge keep their names and definitions. This is an
application configuration API, not an arbitrary CSS import facility. It validates
descriptor shape and identity; palette authors remain responsible for CSS values,
alias cycles and contrast. No prototype palette or new picker ships here.

For restoration of a prototype after reload, supply it through `THEME_TOKEN_SETS`
before `ThemeService` initializes. A runtime-only registration must be repeated
by its owner on the next boot; CSS values are never restored from localStorage.
Retired prototype ids intentionally fall back to the default family.

Foreground/background contracts:

| Role | Foreground | Background and rule |
|---|---|---|
| Body and secondary text | `--studio-fg`, `--studio-fg-strong`, `--studio-fg-dim`, `--studio-fg-muted` and their `--studio-text-*` aliases | Pair with the actual `--studio-bg-surface`, `--studio-bg-editor` or `--studio-bg-elevated`. Normal text needs 4.5:1. |
| Accent text | The matching `--studio-accent-*-strong` or `--studio-accent-strong` | Check the actual opaque or tinted background. The suffix alone does not guarantee contrast. Base accents are brand pigments, not universal text colours. |
| Primary action | `--studio-on-accent` | Pair with `--studio-accent`; do not reuse on arbitrary severity or info fills. |
| Status chip | `--studio-status-<tone>` | Pair with `--studio-status-chip-surface`. Compact labels use `--studio-status-compact-<tone>` on the actual underlying surface. |
| Selected navigation | `--studio-nav-active-fg` | Pair with `--studio-nav-active-bg` or `--studio-nav-active-bg-hover`. |
| Wiki | `--studio-wiki-fg`, `--studio-wiki-muted`, `--studio-wiki-link` | Pair with `--studio-wiki-bg`; the link debt below remains explicit. |
| Tints and overlays | The role's named foreground | Composite translucent layers onto the actual opaque canvas before computing contrast. Large text and necessary nontext indicators need 3:1; decorative borders are not body-text pairs. |

AGT-4127 computed 114 default-set role/theme pairs from source at
`688b7fb6d71af74df168674baf61d7dcdfb5581e` on 27 November 2026. The result
report publishes the executable inventory, JSON and CSV, including sRGB
`color-mix` resolution and unrounded-channel relative luminance. These are
source-derived role contracts, not a browser audit of component cascade,
opacity or overlays. Ten sampled pairs fall below 4.5:1, all in light mode:

| Foreground | Surface ratio | Elevated ratio | Existing limitation |
|---|---:|---:|---|
| `--studio-accent` | 3.1219 | 2.6426 | Base brand pigment is weak for normal text. |
| `--studio-accent-2` | 2.0377 | 1.7249 | Legacy teal is weak for text and necessary nontext marks. |
| `--studio-accent-3` | 2.9486 | 2.4959 | Base info pigment falls below 3:1 too. |
| `--studio-accent-4` | 2.7832 | 2.3559 | Base purple pigment falls below 3:1 too. |
| `--studio-accent-success-strong` | 5.0156 | 4.2456 | Strong success clears white, not the elevated grey surface. |
| `--studio-wiki-link` on `--studio-wiki-bg` | 3.6779 | n/a | Existing Wiki link is weak for normal text. |

The audited light `--studio-accent-strong` on white still measures 5.7340:1.
No values were recoloured. The original headline counts were not reproducible
with an explicit source scope: the old named primitive/semantic files contain
460 names and 663 definitions; the current library equivalents contain 461 and
664. Including the library's compatibility vocabulary gives 913 names and
1,116 definitions. Theme overrides and exact-value compatibility aliases are
intentional and must not be treated as duplicate-palette bugs.

Focused coverage is in `theme.service.spec.ts` and
`frontend/e2e/restyle-base/runtime-token-sets.spec.ts`. The latter exercises
selection, reload, fallback and System changes at 1280 and 390 px, and captures
default appearance in both themes. Its appearance-evidence test also works on
the pre-change build for baseline capture. The audit instruction prohibited
builds and test execution, so browser verification and before/after screenshot
comparison remain pending; source checks do not substitute for those checks.

## Surface density

After the F01 token-set foundation, `UiPreferencesService.surfaceDensity` owns
an independent browser-local `compact | default | cozy` preference.
Appearance > Layout > Surface density writes `atp.studio.surfaceDensity.v1`;
reload restores it, and sibling-tab storage writes, removal and clear update
both the signal and `<html data-studio-density>`. Missing or invalid values
select compact. The retired `compactCards` key is still removed on boot and
never participates in this preference. Density changes spacing, not row data.

The app token entry `frontend/src/styles/_tokens-semantic.scss` maps six active
aliases onto the library's existing scales, independently of light/dark theme:

| Active alias suffix (`--studio-`) | Compact (initial) | Default | Cozy |
|---|---:|---:|---:|
| `row-pad-block` | 3 px | 6 px | 10 px |
| `row-pad-inline` | 6 px | 10 px | 14 px |
| `row-gap` | 3 px | 6 px | 10 px |
| `section-gap` | 10 px | 16 px | 24 px |
| `row-min-h` | 20 px | 24 px | 32 px |
| `row-min-h-interactive` | 32 px | 36 px | 40 px |

Precedence is CSS inheritance: the root supplies aliases; a surface may override
aliases locally; a shared row with an explicit `variant="compact|default|cozy"`
remaps them on its own host and wins over inherited values. Omitting `variant`
(or binding `undefined`) inherits the containing surface/root. Direct declarations
on a descendant still take precedence over inherited aliases. Current Diff rows
explicitly select compact and Access detail rows explicitly select default;
these choices are retained. Unrelated surface-specific geometry remains local.

The shared row keeps flush inline padding and its existing compact gap floors
(8 px between slots, 6 px within values, 4 px within trailing content), using
existing tokens. Gaps expand when the selected row-gap exceeds those floors.
Thus the initial compact geometry is unchanged. `interactive` continues to
select the separate 32/36/40 px minimum-height floor; projected native controls
retain their keyboard behavior and static rows add no Tab stop.

The historical app row path re-exports the current implementation under
`frontend/projects/studio-ui/src/components/row/`. Focused coverage lives in
`ui-preferences.service.spec.ts`, `appearance-settings.component.spec.ts`, both
row test paths and `frontend/e2e/restyle-base/surface-density.spec.ts`. Browser
checks cover exact compact aliases, both themes, 1280/390 px, keyboard choice,
reload, real sibling-tab preference events, local overrides and unchanged row
content. The row CSS test changes host attributes on a fixture-backed Access
row; Angular input reflection is verified separately by the unit tests.

## Phone navigation and theme

At 390 px the Studio board shows one lane at a time. The Board lane picker
selects a workflow lane or delivery column; the chosen group supplies the
single visible board track. Workspace settings replace their section tabs with
a picker below 760 px, keeping the section content at the top of the page.
Below 768 px a project page has one menu button with the name of the current
page; it opens the list of project pages as a bottom sheet. There is no status
bar at this width.
The root app initializes `ThemeService` before authentication so the auth gate
uses the same saved or system-resolved light and dark tokens as Studio.

Lane card titles are buttons. Enter or Space opens the focused task. In windowed
lanes, arrow and paging keys move focus between titles. Tab reaches the card's
other controls, and Shift+F10 opens its task actions menu.

### Phone view (AGT-5394)

`#/m/<page>` is a separate phone view with the pages Today, Decide, Projects, Read and
Team, Operations at `#/m/now`, the journal at `#/m/journal` and a conversation at `#/m/talk` below Today, one project at `#/m/project/<id>` below Projects, and the page of one card without a tab; the design is the [phone Dossier](../../mobile-app/index.html). The code
lives in `features/mobile/`:

- `MobileRouteService` (`index.ts`) reads the hash: `active`, `page` and
  `subPath`. `#/m` and an unknown page rewrite to `#/m/today`; `open()` pushes
  a history entry and notes the page it came from. `up()` goes back to that
  page, or to `parentRoute()` when the browser opened the address directly:
  one segment up, Today for Operations, the journal, a conversation and a card, and Projects for one project. A plain
  `#/m/...` link inside the phone view goes through `open()`. The service is created before the app
  root, after `SubAppRouteService`, so what the Studio opens is decided before
  any desktop service reads the hash or sends a request.
- What the Studio opens (AGT-5586) is in `models/mobile-entry.ts`. The path `/m`
  or `/m/<page>` becomes `/#/m/<page>` on every device with `replaceState`; the
  query stays. `isPhone()` asks for `(pointer: coarse)` and a shorter side of the
  screen below 600 px. On a phone `phoneEntryRoute()` follows the table
  `PHONE_ENTRY` over the kinds of `parseStudioRoute`: `phone-start`, `phone-page`
  or `keep`. A new kind of `StudioRoute` fails the type check until it has an entry.
  A saved address opened over the phone view changes only the hash and follows
  the same rule.
- "Open the full Studio" sets `atp.studio.mobile.full-studio` in the
  `sessionStorage`, so it holds for one browser tab; "Phone view" in the compact
  header's More menu clears it. A link of the phone view to a desktop page counts
  as the same choice when a reload would leave that page; code that opens one calls
  `MobileRouteService.openStudio()`. An e2e spec for the desktop at phone size
  with touch calls `chooseFullStudio(page)`.
- While the phone view is active, `app.html` renders the deferred
  `<app-mobile-root>` instead of `.app-shell`, `initializeStudio()` does not
  run (an initialized desktop is torn down), and the active-tab, selection and
  settings effects do not write the hash. The phone view therefore requests no
  board, no `/api/tasks` and no live board connection;
  `frontend/e2e/mobile/mobile-shell.spec.ts` fails if it does.
- `mobile-pages.ts` lists the pages with label, icon and lazy component, and
  `tab: false` for a page without a tab; the bar takes four or five tabs. Each
  page owns `pages/<page>/`. The kit (`kit/`) holds `_mobile-kit.scss` (the
  mockup's `m-*` classes on `--studio-*` tokens and the `--studio-mobile-*`
  text sizes, loaded by the root without encapsulation under `.m-app`),
  `app-mobile-page`, `app-mobile-state`, `app-mobile-undo`, `app-mobile-face`
  (the portrait of a role from `assets/portraits/`, which holds the six round
  roles and `performance-engineer`, or the first letter of the
  name) and `app-mobile-header-actions`, the end of every page header with the
  usage rings and "More". The bottom sheet `app-mobile-sheet` lives in
  `src/app/components/mobile-sheet/`, because the project navigation of the
  Studio uses it too; its `swipe` input adds closing by a pull down. A page sets
  its tab count through `MobileBadgesService`.
  The menu sets the theme through the `MOBILE_THEME` token the app root provides,
  which keeps the desktop shell's modules out of the phone chunk.
  `app-mobile-page` takes its lead line as the `lead` input, or as projected
  `[mobileLead]` content when the line carries a status indicator.
- The start page Today (`pages/today/`, AGT-5588) reads no route of its own: it
  joins `DecideListService`, `TeamBriefService`, `MobileNowService` and
  `ReadingListStore`, so every block loads and fails by itself. The pure
  `today-text.ts` holds its wording and the rule what needs the person: a question
  with `heldCards`, or a permission this person can renew that has ended or ends within
  24 hours. `TodayVisitService` keeps what the last visit saw in `DeviceCopyStore`
  and compares with it; a visit after more than 30 minutes counts as a new one.
- The podcast (`pages/listen/`, AGT-5594) lists the episodes of the
  [daily update](../contracts/filesystem.md#daily-update-agt-5594) at `#/m/listen` and shows
  one with its chapters and text at `#/m/listen/<id>`. Today shows the update of the
  last 24 hours in `today-listen`. `ListenService` reads the routes. The phone root provides
  `ListenPlayerService`, so the sound goes on while the person changes pages and
  ends with the phone view. It starts only on a tap, and the Media Session of the
  browser puts play, pause, 15 seconds back and next chapter on the lock screen.
  `mobile-player` is the bar above the navigation bar. After a chapter with a
  question it shows `listen-question`: the choices that one tap answers completely,
  sent through `DecideOutboxService` after the usual five seconds of "Undo".
  Permissions, several choices and answers in own words lead to Decide.
- Projects (`pages/projects/`) and one project (`pages/project/`), AGT-5590, read
  [`GET /api/operator/projects/brief`](../../operations/operator-api.md#read-how-every-project-is-doing)
  through `ProjectBriefService`, which Today shares for "Your studio in numbers".
  The addresses are `#/m/projects`, `#/m/projects/<stage>`, `#/m/project/<id>` and
  `#/m/project/<id>/<stage>` with the stages of `models/brief-stage.ts`;
  `parseMobileRoute()` leaves out an unknown stage. The stages of one project
  replace each other in the history. The service reads again after five minutes
  while a page is open. 403 and 404 mean that this person or this server has no
  numbers: the copy goes, and Today leaves the block out. `models/project-brief.ts`
  holds all wording. The server decides states and verdicts, the page only shows them.
  `app-mobile-loop` is the ring and carries the text for screen readers;
  `app-mobile-loop-track` is the line with names, which `LoopViewService` keeps
  under `atp.studio.mobile.stages`. `app-mobile-line-chart` draws one number per
  week; `lineShape()` holds its scale. The choice of the measure of success shows
  only with `canSetMeasure`. The goals come from `GET /api/projects/{p}/goals`;
  `TeamBriefService.goal()` asks the project's own workspace when the team's
  workspace does not know the goal.
- Servers (`pages/projects/servers-list/`) and one server (`pages/server/`), AGT-5591, read
  [`GET /api/operator/servers/brief`](../../operations/operator-api.md#read-how-every-server-is-doing)
  through `ServerBriefService`; Today shows its number and Operations its row. The addresses are
  `#/m/projects/servers`, the second segment of the Projects page with the navigation bar, and
  `#/m/server/<id>`. The server chooses the states, the sentences and the forecast;
  `models/server-brief.ts` holds the wording of the pages. `step="day"` makes
  `app-mobile-line-chart` name days. A person who may not see the servers gets no tile and no links.
  `ServerBriefService` and `ProjectBriefService` share `BriefSource`: one answer, its copy, its age and its refresh.
- `app-mobile-usage` (`kit/mobile-usage/`) shows the subscriptions of
  `MobileNowService`, which reads again for it after five minutes. `models/usage.ts`
  computes the part of the week that is over from the seven days before
  `resetsAt`, and the end at this pace; there is no forecast before five percent of
  the week.
- Operations (`pages/now/`, AGT-5398, AGT-5588) reads
  [`GET /api/operator/now`](../../operations/operator-api.md#now), and
  `DecideListService` for the number of cards that wait for a decision. `MobileNowService` reads it every 20 seconds while the page is open and
  visible, and at once on return; `services/live-answer.ts` holds that cycle for
  the card page, too. A failed read keeps the last answer on
  screen and says the time it is from. The server writes the problem sentences; `now-text.ts` holds
  the other wording of the page. The rows Review and Recovery stand in for the
  status bar that phones do not show; the section Quick changes (AGT-5585) shows how
  sure each live version is, and is absent without such a target; a person without installation access sees
  no Recovery row. Recoveries are decided in the full Studio from 768 px.
- The card page (`pages/card/`, AGT-5587) is `#/m/card/<KEY>`; `PHONE_ENTRY` sends
  a `#/tasks/<KEY>` link there, with or without a pane. It reads
  [`GET /api/operator/cards/{key}/brief`](../../operations/operator-api.md#card-brief)
  and takes what waits for the person from `DecideListService`; such an item
  turns the state into "Waits for you", except on a stuck or finished card.
  `card-text.ts` holds the wording. `app-mobile-steps`, `models/card-steps.ts`
  and `app-mobile-pictures` are shared with the sheet of Operations and with Decide. A
  step nobody recorded reads "Not measured" once the work is past it.
  `app-mobile-decide-card-link` leads there from a waiting item of Decide.
- The Decide page (AGT-5395, AGT-5592) lives in `pages/decide/`; its two services and their
  models are in `features/decide/`, shared with the morning round. What a list keeps
  on the phone and the count on the tab go through `DECIDE_LIST_HOST`
  (`MobileDecideListHost`); without a host nothing is kept. `DecideListService`
  reads `GET /api/operator/attention/brief` once for the whole phone view, sets
  the tab count (questions and stuck cards) and holds the walk and the round.
  `decide-order.ts` sorts the list: "Due today" (a date within 24 hours), "Work
  waits for it" (most held cards first) and "When you have time" (longest wait
  first). More than ten finished results move to `#/m/decide/results`. The round
  walks the first five; it can stop and continue. The address of a question is
  `#/m/decide/<occurrence>`, and `MobileRouteService.replace()` moves to the next
  one, so Back returns to where the first one was opened: Today, the list, a
  document or a goal. `DecideQuestionService`
  reads the detail with `view: "brief"` and sends the answer through the
  desktop's calls: `decideCard`, `WorkbenchDecisionStore`,
  `DecisionActionService`, the operator approval and decision record routes,
  and `continueJob` for a stuck card. A question of a team member (kind
  `team-member-item`) is read from its item and answered with `chosenOption` on the
  decision route of the item. That route takes no revision, so the service reads the
  item again first and sends nothing when the question changed; a comment is
  sent as `reason`. A repeat after a lost connection reuses
  the idempotency key. A question that the detail marks with `acceptsOwnAnswer`
  also takes the person's own words, and every answer can carry a comment. It is
  written in `app-comment-field` (`components/comment-field/`, four rows that grow
  to twelve), which the decision rail uses, too; a question of a document or a
  card shows the field at once, the others after "Add a comment". After
  a sent answer `decide-done` repeats it and shows what `DecideQuestionService.effect()`
  reads: `progress` of the document decision when the server sends it, else the
  started or waiting cards. "Change the answer" reopens a decision card, or
  confirms the document decision again; a new comment on an option is then added
  below the recorded one. `DecideOutboxService` keeps unsent
  answers and, until the app closes, what the person entered. Below the list stand the
  answers of the last seven days with the step of their cards (AGT-5557); the
  step names come from `models/decision-progress.model.ts`, shared with
  `decide-done` and with `dossier-decision-progress` in the decision rail.
- The Team page (AGT-5397, AGT-5593) lives in `pages/team/`: `team.ts` chooses between
  `team-list` with its tabs People (`#/m/team`, `team-people`) and Goals
  (`#/m/team/goals`, `team-goals`), `#/m/team/archive` (the ended goals, AGT-5558,
  linked from Goals), `#/m/team/goal/<project>/<key>` and `#/m/team/member/<instance>`.
  The notice about the permission stands above both tabs. `isSubPath()` in `mobile-route.ts` says that the address of a tab is no
  sub-page, so the navigation bar stays; a tab replaces the history entry of the
  other one. `team-goal-question` finds the question a goal waits for in
  `DecideListService` by `waitsForKeys` and opens it under `#/m/decide`.
  `TeamBriefService` reads `GET /api/workspaces/{id}/team-members/brief` and its
  three details for the workspace selected on this device, else the first one with
  members, and sends `POST .../renew-grants` after `app-owner-step-up`. The words
  for every state are in `models/team-brief.ts` and `models/goal-text.ts`,
  and those of the renewal follow `team.permissionDuration`. A goal names the decisions of
  its document that wait for the person; `DecideListService.startDocumentWalk()` opens
  Decide with these only (AGT-5555). "Write to" hands `@handle` to
  `ChatComposerHandoffService.address()` and opens the member's project in the
  full Studio; `OrchestratorPanelStateService.closeOnNavigation()` keeps the chat
  dock open until its composer took the text.
- Talk to a member (AGT-5595): `app-mobile-talk-button` (`kit/`) takes a `TalkTopic`, whom to talk to
  and what the page shows. The pure builders are `models/talk-topic.ts` and `today-topic.ts`. The
  button reads `GET /api/projects/{p}/voice-conversation` through `MobileTalkService` and says
  "Talk to" or "Write to". `MobileTalkService.start()` runs inside the tap, because Safari grants
  the wake lock only there, closes the podcast player, and then opens `#/m/talk` (`pages/talk/`). It ends the
  conversation when another page opens, after five seconds on a hidden page and when a call
  keeps the microphone for two seconds. A hidden page pauses it at once (`VoiceConversation.pause()`: no
  speech is sent, microphone and sound stop); after a shorter time away only the tap on "Continue"
  calls `resume()`. The conversation has no copy on the device: after a
  reload the page says that none is open. `frontend/e2e/mobile/mobile-talk.spec.ts` covers it with a fake provider and a
  fake `navigator.wakeLock`.
- `a[appMobileLink]` links to another phone page. `.m-open`, which Decide and Team
  share, lets the link of a card or row cover all of it.
- Cards that only the Owner may accept (AGT-5490) carry `ownerReason` in the
  phone list and `ownerAcceptance` in the attention list. On Decisions,
  `decisionWaitingGroups` puts them in their own group of `decision-waiting-list`;
  `decision-owner-reason` shows the sentence and opens `decision-owner-detail`
  in place, and `decision-owner-confirm` is the one confirmation. It shares
  `decision-member-list` with `decision-batch`, and `OwnerAcceptanceService`
  sends each card through `DecisionActionService`.
- `ConnectionStatusService` reports an outage only for a live connection that
  was started and then lost. The phone view starts none, so the offline guard
  lets its writes through; `MobileConnectionService` (next section) reports an
  outage there.

#### Copy on the device, connection and updates (AGT-5399)

- `DeviceCopyStore` keeps the last answers of `attention/brief`,
  `workbenches?view=brief`, `operator/now`, `team-members/brief`, `operator/projects/brief`, `operator/servers/brief` and
  `operator/daily-update/episodes` with the opened episodes, the
  titles of the goals per opened project, the last ten
  opened documents, the last ten opened cards, the last visit of Today and the answers that were not sent, in the IndexedDB database
  `atp.studio.mobile.copy`. A page asks the server and reads its copy at the
  same time, shows the copy first and replaces it when the server answers.
  `MobileScrollService.keep()` holds the first visible card in its place
  meanwhile. It is one instance for the whole app, because the stores of the
  Operations, Projects, Read and Team pages outlive the phone view that attaches the scroll area.
  The Team copy also names the workspace choice of this device it was read for
  and is shown only while that choice stays (AGT-5529). The details of one goal
  or member have no copy, and renewing the permission needs a connection.
- `MobileDeviceService` ties the copy to the signed-in person and starts the
  phone view with the remembered session, so the pages do not wait for
  `/api/auth/status`. The rules, and why the service worker does not cache
  these answers, are in the
  [security overview](../../operations/security/overview.md#identity-and-authorization).
- `serverConnectionInterceptor` notes a request that no server answered: status 0,
  or 504 from the service worker. `MobileConnectionService` then asks for the
  access status, after 1 second and at most every 30 seconds, until the server
  answers. The open page then reads its data again. Its `line` is the text of
  `app-mobile-state-line`, for example "Offline. State from 14:20.". A page
  passes its state to `describe()`. Buttons that send are disabled while
  `offline` is true and show the reason.
- `DecideOutboxService` stores an answer before it sends it and removes it when
  the server confirmed it. Otherwise it stays as "Not sent" with "Try again",
  also after a restart. Nothing is sent again without the person; the repeat
  uses the same idempotency key.
- `MobileUpdateService` offers "New version. Reload" when the service worker has
  a new version ready. It hides the offer while a question or a draft is open
  or an answer is on its way, and never reloads by itself.
- `MobileInstallService` offers "Add to home screen" in the menu on the first
  five visits in the browser: the browser's own prompt where there is one, else
  the steps for iPhone or Android.
- `MobileMessagesService` (AGT-5447) drives the sheet "Messages" in the menu over
  [`/api/operator/push`](../../operations/operator-push-messages.md). The pure
  `messageState()` names its state: `unavailable`, `needs-install`, `blocked`,
  `off` or `on`. The server never returns an endpoint, so this device keeps the
  endpoint, mode, quiet time and person of its registration in
  `atp.studio.mobile.messages`. At the start of the phone view `messageRepair()`
  compares: a lost phone or a renewed endpoint is registered again once with the
  kept settings, a phone without a browser subscription is deleted, and a
  subscription that this person did not switch on is ended.
  `PushSubscriptionService` holds the browser side; `AuthService.logout()` ends
  the subscription there first, for at most three seconds, also on the desktop.
- A tap on a message navigates through the Angular service worker.
  `MobileRouteService.openedOutside` marks an address the browser opened; when its
  question no longer waits, Decide shows the list with "This question is already
  answered." `MobileBadgesService` puts the Decide count on the app icon where
  the browser has `navigator.setAppBadge`.
  `frontend/e2e/mobile/mobile-messages.spec.ts` covers the sheet with a stubbed
  `PushManager`.
- `frontend/e2e/mobile/mobile-offline.spec.ts` runs all of this with a real
  service worker and measures the first load on a simulated Fast 3G connection.
  With a service worker, Chromium sometimes leaves a stored module unfinished
  and the page stays blank before any code of the app runs; the base of AGT-5399
  did the same. The spec's `open()` repeats such a start and counts it in
  `first-load-today.json` and `first-load-decide.json`.

#### Read page (AGT-5396)

`pages/read/` shows the list and, at `#/m/read/<project>/<document>`, one
document. Release pages open at `#/m/read/releases/<project>/<version>`, reports
of team members at `#/m/read/reports/<workspace>/<report>`.

- `ReadingListStore` reads `GET /api/workbenches?view=brief`, then the release
  pages of each project and the published reports of the last seven days
  through their existing routes. A source the person may not read adds nothing.
- The reader shows the full text in `DossierReportFrameComponent` with its
  `reading` input: the same sandbox and policy, plus one text size, a 16 px
  margin, and boxes in which wide tables and pictures scroll
  (`services/sandboxed-html-reading.ts`). Frame and page exchange messages only:
  text size and start place in, progress out. Markdown uses `cac-markdown`.
- Answers go through `DossierDecisionStateStore`, as on the desktop: a draft in
  the browser, then prepare and confirm with `record-only`. After a conflict the
  document is read again and the answer stays chosen.
- `ReadingMemoryStore` keeps segment, place, text size and read mark per document
  under `atp.studio.mobile.reading.v1`, at most 300 documents.
  Signing out and a change of the person delete the key; an expired session
  does not.
- `frontend/e2e/mobile/mobile-read.spec.ts` covers the page at 390x844 and 360x740.

### Sub-apps (AGT-5495)

`#/apps/<id>` is a sub-app: another way to look at the same work, with the
session and the routes of Studio. The design is the
[sub-apps Dossier](../../studio-sub-apps/index.html). The code lives in
`features/sub-apps/`:

- `sub-apps.json` holds the shared `id`, `name`, `owner`, `state` (`experiment`
  or `adopted`), `since` and first `reviewOn` (an ISO day for an experiment,
  null for an adopted page). The backend embeds that file. `sub-app.registry.ts`
  adds the icon, `reads`, `actions`, `phone` and lazy `load` for each id.
  Update the route lists with every request the sub-app starts or stops making.
  `sub-app.registry.spec.ts` checks the manifest against the shared entries.
- Decide shows the Owner the experiment when its review day arrives.
  `SubAppRootComponent` reads the [installation review dates](../../operations/operator-api.md#sub-app-experiments)
  on entry. The Experiment label and the Studio menu show the server's date,
  with the initial date as a fallback while offline. After a final choice
  the page remains until the Backlog card changes its registration.
- `SubAppRouteService` reads `#/apps/<id>/<sub-path>`, writes the canonical
  address and keeps other hash segments such as `filters=`. An `#/apps` address
  without a registered id opens the normal Studio. `enter()` notes the page it was
  opened from in the history entry (`subAppFrom`), and a followed link does the
  same; `leave()` returns there. Without such a page it opens
  `STUDIO_HOME_ROUTE`: the phone view on a phone, else the desktop.
- When Studio opens, the order is: an address, the start choice
  `atp.studio.sub-app.start` (a sub-app id), the phone rule, the desktop. An
  address is any hash, any query (older `?task=` links, invitations) or a path of
  its own such as the return from GitHub. A stored id that no longer exists is ignored.
- `app.html` renders `<app-sub-app-root>` in place of `.app-shell`, with the
  sign-in notice, the public demo banner and the confirm dialog. As for the
  phone view, the desktop does not run meanwhile (`App.shellReplaced`).
- `app-sub-app-root` is the frame of every sub-app: name, Experiment label and
  the "Studio" control, whose menu holds "Open at start on this device".
- `SubAppLeaveGuard` asks before a sub-app is left while its page would lose
  something: at "Studio", a link, browser Back, a typed address and a closing tab.
  The page sets `loss` to the title and text of the question, else null.
- The account menu, the More menu below 768 px and the phone menu list the
  registry; the phone menu only entries with `phone: true`. The two desktop menus
  get it through the port `SUB_APP_MENU` (`core/navigation/`), so the shell does not
  import `features/sub-apps`, whose pages use features of the shell.
- A sub-app page may add to that bar through `SubAppBar`: `subject` stands under
  the name, `navigation` beside it. It takes link addresses from
  `SubAppRouteService.href(subPath)`; `open(subPath, replace)` changes the page in
  code. The frame scrolls to the top and focuses the page when the sub-path changes.
- `frontend/e2e/sub-apps/sub-apps.spec.ts` covers the frame.

The morning round (`features/sub-apps/morning-round/`) is the first sub-app. Its
round pages write no decision before "Send" on the last one. Two things start earlier:
a question typed to a member goes to the project chat at once, and the Owner's voice
conversation (below) starts lookups. "Schedule and skills" saves at once.

- Addresses: `#/apps/morning-round/<project>/all`, `/<role>` and `/minutes`. An incomplete
  address is completed with the project shown last on this device
  (`atp.studio.morning-round.project`), else the first one. A page without a project,
  such as `#/apps/morning-round/quality-lead`, is completed the same way.
- `app-round-board` (AGT-5609) shows the six tiles on the start page and at the top of
  `project-overview-dashboard`. The overview loads it through the port `ROUND_OVERVIEW`
  (`core/navigation/`), for the Owner only, when `GET .../morning-round` has a date or
  `.../settings` is enabled. `roundTile` in `models/round-tile.ts` decides what a tile shows.
- `RoundBoardService` reads the round, `/board`, `/settings` and `/runs`. A route that answers
  404 or 403 leaves its part out: without a board the tiles show the live figures, without
  `/runs` there is no "Run again". An unfinished run is read again every five seconds.
- The board places the players (AGT-5629): `<app-round-player>` in its head and one
  `<app-member-player>` in each tile, both restyled through `::ng-deep` because the player has one
  layout. Who speaks stands below the tiles for the round, and in the tile for one member. The
  tile takes its progress and "Heard" from `RoundPlayerService`; "Heard" lasts while the page is
  open, and a member passed with "Next" counts as heard. Only the head shows the notice of the
  player. During a run the players leave the page. They come back as soon as every member has finished
  (`finishedMembers` in the run), and read the new sound once. Below 600 px the speaker of the
  round stands directly below the controls. The board gives both players the `portrait` of the tile.
- `domain/morning-round/round-roles.ts` holds the six roles with their order, title
  and portrait (`src/assets/portraits/<role>.svg`, served as
  `assets/portraits/`, only through `<img>`). `models/round-role.ts` adds the line
  under the name and the figure. A member whose team file sets a
  [line or picture](../contracts/team-definition.md#look-and-voice) shows those
  instead (`lineOf` and `portraitOf` in `models/round-seat.ts`); the tiles and "Schedule
  and skills" show the picture. The player knows only names, so it shows the drawing of the role.
- `MorningRoundService` reads every part on its own, so one failed read shows
  "Not available" and the others stay. The member of a role is the working instance
  placed in the project, else the one in the workspace. The sentence is
  `statusReason` of its newest completed report, else the first open item.
- The page of a member (`components/round-member/`) shows the stored text of the round
  (`GET /api/projects/{p}/morning-round`) with the live figures, charts and comparison
  of `.../morning-round/board`, and who made the report from `.../morning-round/runs`
  (hidden while that route answers 404). The service reads these three only after
  `openReports()`, and the text again every 30 seconds while a member writes. A member
  without a text today keeps the last one of the seven days before; without any, the
  page shows the sentence of the team report. While the board cannot be read, the page
  shows the one figure of the first page with the entries behind it.
- `components/round-objections/` (AGT-5547) shows on that page what colleagues object to in the
  text of today, each with its sources. `objectionNote` in `models/round-day.ts` writes the
  line under the title of the tiles when nobody objected or nobody was asked.
- Below the text stands the card "Listen to <name>" with `<app-member-player>` (AGT-5619),
  only for a text of today. "Listen" in the head starts the same player and brings the card
  into view; it is shown only while the player has something to play.
- `models/round-page.ts` holds the rules of that page as pure functions: the state of
  the run, filled placeholders, marks, source links and a stored value that differs
  from the live one. The prepared questions open in place, without a request.
- The figures are pure functions in `models/round-figures.ts`. "Wait for review" is
  the median of the cycle-time stage `reviewWait`.
- The server computes the same six figures for the
  [board of the round](../contracts/filesystem.md#morning-round-board-agt-5603).
  `testdata/morning-round/figures.json` holds both sides to the same words:
  `round-figures.parity.spec.ts` and `MorningRoundBoardParityTests` read it.
- The decisions (AGT-5497) are the group `questions` of `DecideListService`, for the
  project and for the whole workspace (operator approvals name no project).
  `roleOfQuestion` in `models/round-question.ts` picks the page: release and deploy
  for the release manager, `environment.incident-open` for deployment and hosting,
  all else for the chief of staff. A question of a team member stands on the page of
  that member, whatever its title says; one of a member without a page in this round
  goes to the chief of staff.
- `RoundAnswersService` keeps the chosen answers in memory, for as long as the round
  is open, and sends them one after the other through `DecideQuestionService`, so the
  requests are those of the Decide page. An answer the server refuses with `step-up-required`
  waits until the others are sent; each confirmation covers one answer. A changed
  question loses its answer and is read again; a failed answer stays and can be
  sent again. An answer in a document gives the document a new revision, so the next question
  of the same document is read again, and sent only when it still says the same.
- `components/round-ask/` takes a question to the member (AGT-5546). `RoundAskService`
  sends it through `TaskService` as a turn of the project chat, or into the chat's queue
  while another answer runs, and follows it in the chat's own
  `OrchestratorChatTurnStreamStore`, so the side sheet goes on with the same turn. It
  keeps the list of asked questions for the visit only; the chat keeps the questions
  and answers. `models/round-ask.ts` holds the page context, the refusal and the search for
  a queued question as pure functions. The mark comes from the stored reply, see
  [Marked answers](../../concepts/orchestrator-chat.md#marked-answers-in-the-morning-round-agt-5546).
- The start page uses the same component as "Ask the team" (AGT-5551). `teamAsked` addresses the chief
  of staff, or the Studio chat (`recipient: { instanceId: null }`) when the recipient preview does not list
  that member as able to answer. `teamExcerpt` sends the sentences, marks and sources of today's round, and
  nothing is sent while the round loads. "Ask <name>" confirms the stored handover offer; `mayAskColleague`
  ends the offers after two colleagues for each typed question. Every page keeps its own list of questions. See
  [A question to the whole team](../../concepts/orchestrator-chat.md#a-question-to-the-whole-team-agt-5551).
- `data-reference-chips="off"` on an element keeps `RenderedReferenceHydrator` from turning card
  keys in it into chips. The answers of the round use it, because a chip opens its card
  on the board, which a sub-app does not load.
- While no Google Gemini key is stored, the first page shows the Owner one line with a
  link to Settings > Google Gemini (AGT-5605). Every page with speech uses the same
  `GeminiKeyLinkComponent` from `features/secrets`.
- `reads` and `actions` in `sub-app.registry.ts` list every route the page requests;
  `POST /api/operator/attention/detail`, `POST /api/tasks/reference-status`,
  `POST .../morning-round/runs/plan` and
  `POST /api/runner/{chat}/orchestrator-chat/recipient` only read.
  `frontend/e2e/sub-apps/morning-round.spec.ts`, `morning-round-report.spec.ts`,
  `morning-round-board.spec.ts`, `morning-round-objections.spec.ts`, `morning-round-decisions.spec.ts`,
  `morning-round-ask.spec.ts`, `morning-round-team.spec.ts` and `morning-round-voice.spec.ts` fail for a
  request that is not listed.
- Voice conversation (AGT-5520, `components/round-talk/`): the client lives in
  `features/voice-conversation/` and is shared with the phone view. `VoiceConversation` holds one
  conversation with its limits, `VoiceAudio` microphone and playback, `VoiceLookups` the
  lookups; `models/voice-wire.ts` and `models/voice-pcm.ts` are the pure message and sample
  formats. `ScreenLock` keeps the screen on from the tap to every end (AGT-5595). The page connects to Google only after the click on Talk, with a token that
  works once. Its start stops the player, and a player that starts ends it, so only one of them
  plays sound or listens. `VoiceLookups` polls the events, because a sub-app opens no hub. The
  microphone's worklet is the static file `public/voice/microphone-worklet.js`, because the
  shell's CSP allows no blob script. Setup, data flow and routes:
  [voice conversation](../../operations/setup/voice-conversation.md).
- "Schedule and skills" (AGT-5610, `round-setup/`) has the address
  `#/apps/morning-round/setup`, or `/setup/<role>` with the skill of that role open.
  `/<project>/setup[/<role>]` chooses the project first and is then shortened.
  `models/round-address.ts` reads and builds all addresses. A project whose name is the
  word of a page wins over that page; one called "Setup" keeps the long form. The general settings of
  a project link to it from the card "Team" (`team-settings-card`).
- That page is for the Owner (`AuthSessionState.owner`). Anybody else gets a sentence, and
  `MorningRoundService.open` stays false, so no round route is requested. The server decides as well.
- Schedule shows weekly balances from `memberBudgets`. Run again uses the selected
  members' individual `estimatedTokens` and balances to show each shortfall,
  including the quality lead's possible second look. It shows the total when
  estimates differ and uses `requiresConfirmation` from the plan. A conflict updates that
  choice before the Owner can allow it once. Confirmation uses `members` with
  the returned instance ids. See [Weekly balances and confirmation](../contracts/filesystem.md#weekly-balances-and-confirmation-agt-5774).
- `RoundSetupService` reads `settings`, `runs`, `skills` and `board` below
  `/api/projects/{project}/morning-round/` on their own; a 404 shows "Not available in
  this version" in that card only. While members write it reads runs and settings
  again every ten seconds.
- `SaveQueue` sends the schedule and the widget choices one request at a time, only the
  newest waiting value, and goes back to the stored value when the server refuses.
- A suggestion becomes a card through `POST /api/tasks`, in the backlog of the project.
  `frontend/e2e/sub-apps/morning-round-setup.spec.ts` covers the page.

#### Look and voice (AGT-5550)

`features/sub-apps/look-and-voice/` is the second sub-app, for the Owner only:
`#/apps/look-and-voice/<project or workspace id>/<member id>`. It edits the
[look and voice](../contracts/team-definition.md#look-and-voice) of one team file.
The last row in the panel of a member on the Team page and the card "Team" in the
general settings of a project link to it (`domain/team/team-presentation.ts`).

- `LookService` holds the draft in memory. Only `save` writes: first the pictures the
  team file does not name yet, then `POST .../team/publish` once. It keeps every field
  the page does not show.
- `models/` holds the rules as pure functions: `look-draft.ts` (start, change of set,
  earlier version, published file), `member-picture-choice.ts` (suggestions, colours,
  pictures that are hard to tell apart), `role-suggestions.ts` and `style-text.ts`.
- A member keeps its picture of every set until the page closes. A stored picture whose
  recipe this version cannot draw is shown and kept.
- "Try it" (`components/look-samples/`, AGT-5579) shows three answers as today and in
  the tone of the draft next to each other, with what one of them leaves out and the
  tokens of the try. It saves nothing and never blocks a save. The answers stay until
  the member or its saved style text changes; leaving the page ends the try.
- After a change by somebody else the draft stays and the page offers to load the new
  version. While the installation does not write look and voice, only Save is off.
- The card "Voice and length" (`components/look-speech/`) sets the voice, the speed and the
  length per place in the same draft. "Play" speaks the text of today with the player below, in
  the stored voice; for another voice, or without a text of today, it plays a sample
  (`services/look-sound.ts`). Lengths show the time of the parts of today. Without a key, with the
  setting off or at the limit everything can be chosen, and the card says why nothing sounds.
- `models/voices.ts` holds the 30 voices in five groups and three suggestions per member.
  `testdata/speech-voices.json` holds both sides to the same names.
- `frontend/e2e/sub-apps/look-and-voice.spec.ts` covers the page, `look-and-voice-speech.spec.ts` the card.

#### Menu of a member (AGT-5611)

`features/member-menu/` opens a menu from the picture or the name of a member: "Listen" (the text
of today in a window), "Report", "Team" and, for the Owner, "Look and voice". "Listen" is disabled
for everybody else, because only the Owner reads the spoken round.

- `<app-member-button>` makes a name or a picture in a text the trigger. The tab Work and the panel
  of a member on the Team page, decision records and the phone page Decide use it, and so do the
  chart and the list of the tab People. There the click also selects the member; the rest of a
  card in the chart only selects it.
- The conversation library has no event for its authors. `chat-member-menu` in
  `features/orchestrator/` follows the clicks in the conversation and makes the names of members buttons.
- `MemberPlaceService` finds role and project when the menu opens. "Report" leads the Owner to the
  page of the morning round when this member speaks there (`seatHolder` in `domain/morning-round/`),
  and to the member on the Team page in every other case, also when another member with the same
  role speaks in the round.
- `frontend/e2e/member-menu/member-menu.spec.ts` covers the chat and the Team page.

### Round player (AGT-5607)

`features/round-player/` speaks the texts of the morning round. A page places
`<app-round-player [project] [names]>` for the whole round or
`<app-member-player [project] [instanceId] [name]>` for one member; `project` is the
project name, `names` maps an instance id to a name and `portraits` (`portrait` for one member) to
a picture; without one, or when it does not load, the role drawing shows. The board of the morning
round places both (AGT-5629). The report page of a member in the morning round places the member
player (AGT-5619).

- `RoundSpeechService` reads `GET /api/projects/{project}/morning-round/speech` once
  per project, however many players show it, and again every ten seconds while its
  state is `preparing`. The contract is `models/round-speech.ts`; the server
  route is AGT-5606. An answer of another shape counts as a failed read, with "Try again".
- `RoundPlayerService` holds the one audio element of Studio, so a second player
  replaces the first. Sound starts only from a click and stops when its player leaves the
  page. `progress` maps an instance id to 0 to 1, for tiles that show it.
- `models/round-fit.ts` fits the round to the time: one part each, then the second to
  fourth parts in the order of the members while the round stays within the time
  plus 0.5 s. `fixedParts` is kept. The time is remembered per device in
  `atp.studio.round-player.seconds` (75 at first). A member played alone is as
  long as in that round. Moving the slider while the round plays changes only what is
  still to come.
- `models/spoken-words.ts` spreads the words over a part by their characters. The
  server sends no word times, so the mark is an estimate.
- `frontend/e2e/round-player/round-player.spec.ts` covers both players on the empty page of
  the `round-player-mockup` app, which it builds itself.

## Manual task creation

The create dialog resolves the selected project's `cliDefault` and
`modelDefault` from the registry before enabling Create. Changing the project
replaces those defaults; changing the agent or model afterward is an explicit
choice. The model displayed at submission is sent as an explicit model so the
new card shows the same selection. The registry lookup has a five-second
timeout. If it fails, the dialog shows the HTTP status or timeout reason and
offers Retry while retaining the draft; Create stays disabled until the lookup
succeeds. A restricted session can complete the optional model-routing read
without a result; the dialog then uses the project or saved model instead of
waiting for a suggestion. The Create button uses `appPendingButton`
until the request settles. On success the dialog closes and a short, quiet
toast opens the new card; on failure the draft remains available.

## Modal keyboard contract

`ModalStackService` owns Escape ordering and the focus scope of registered true
modals. A modal that uses its focus scope registers its dialog element and the
subtree that contains its backdrop. While it is open, Tab and Shift+Tab wrap
within the dialog, outside focus is redirected inside, and the rest of the page
is inert. A higher nonmodal entry handles Escape first but does not release the
modal focus scope.
A portaled child can register its interactive root with the stack so it stays
focusable while the page remains inert. Tab traverses that root's controls and
returns to the first dialog control at its edge; Shift+Tab returns to the last.
This also contains menus whose rows use `tabindex="-1"`. Custom modal owners
move initial focus into the dialog after render and return focus to its opener
after closing. The batch gate panel, global search palette, and modal workspace
settings view (including CLI Management) use this contract. Menus and popovers
remain stack entries for Escape ordering without a modal focus scope; portaled
menus also register their interactive root.

The shared `app-dialog` registers its own Escape entry while mounted and uses
`ModalFocusDirective` for focus containment. Its `closeRequest` lets the owner
close it, then the directive returns focus to the opener. Owners with an
existing entry set `stackManagedExternally` so one dialog has one Escape entry.

## Initial bundle budget

The production `initial` budget in `frontend/angular.json` guards the start
bundle: every synchronously imported JavaScript chunk plus the global
stylesheet. Angular counts 1 kB as 1,000 bytes.

| Measured | Revision | Initial total | `maximumWarning` | `maximumError` |
|---|---|---:|---:|---:|
| 11 November 2026 (AGT-3745), before | `develop` at `3c3f72609` | 2,100,405 B | 2,050 kB | 2,102 kB |
| 11 November 2026 (AGT-3745), after | AGT-3745 delivery | 1,922,039 B | 1,980 kB | 2,114 kB |
| 28 November 2026 (AGT-4272) | Direction 4 synthesis | 1,998,675 B | 2,060 kB | 2,114 kB |
| 15 December 2026 (AGT-5115) | Projects page Work area deferred | 2,041,394 B | 2,060 kB | 2,116 kB |
| 2 January 2027 (AGT-5859) | Progress & Story view deferred | 2,057,760 B | 2,060 kB | 2,116 kB |

The rule: `maximumWarning` sits about 3 % and `maximumError` about 10 %
above the last measured initial total. Ordinary growth from several
deliveries in one batch then warns instead of failing the gate. A change that
would cross `maximumError` must first move code out of the start bundle; it
must not raise the number to pass review. The card that moves code out
re-measures, records the new total in the table above, and resets both limits
with the same rule. Only the release operator may approve a temporary increase
to unblock a deployment; that needs the measured old and new totals, the
reason, and a follow-up card that moves code out again. Preserve the
`anyComponentStyle` budgets and component-size baselines.

Measure with `npm --prefix frontend run build -- --stats-json` and inspect
`frontend/dist/frontend/stats.json` (an esbuild metafile). Walk the
`import-statement` edges from `main` to list the initial chunks and the input
modules inside them before changing startup imports. Prefer a deferred block
or dynamic import at the feature entry point. Feature barrels are the usual
leak: Angular component definitions keep their module alive, so importing one
helper from an `index.ts` that also re-exports a component puts that component
in the start bundle. Keep components that are not on the first screen in the
feature's `lazy.ts`, and keep services and model helpers that eager code needs
in `runtime.ts` or `index.ts`. Verify the view loads in Playwright after
splitting it.

The board shell, columns, and cards stay eager. Tab actions, the filter panel,
the dossier board and the welcome view load at their use sites. Workspace settings and the
orchestrator sheet mount through small hosts when opened. Their view components
and the execution-host dialogs use feature `lazy.ts` entry points; keep those
components out of feature runtime barrels so a board service import cannot
bring their chunks back into the initial graph. The browser bundle check in
`frontend/e2e/perf/board-bundle-lazy.spec.ts` covers cold board paint, first
detail open, route reuse, and first-use settings and chat rendering.
Create-task, workspace, developer, and usage-detail dialogs use the same
first-open boundary; the board's visible header and cards stay eager.
The batch panel and shared media lightbox mount on first open as well.
The detail Activity conversation renderer loads when that view has activity;
an empty first detail pane does not fetch chat composer or conversation code.
Markdown-capable view roots provide the library's task-reference token locally,
so Markdown rendering code loads with those views. The app-level media token
uses the library's shared entry point, leaving composer and conversation
renderers outside the board startup graph.
The sign-in gate and its forms code, the Update Center, the crash-recovery
prompt, and the header chrome of the legacy (non VS Code) layout also load on
first render or first open. diff2html's stylesheet is a non-injected style
bundle (`diff2html.css`); `loadDiff2Html()` links it directly after the app
stylesheet, keeping the cascade order, and waits for it before a diff renders.

## Page load data budget

A page asks at the start only for data that it shows (AGT-5641). Four large
answers have a small form, and a page takes the large one only when it shows it.

- **Board.** `pageShowsCards` (`core/navigation/board-need.ts`) names the pages
  without card faces. They read `view=brief`, which carries the sidebar, footer
  and Decisions counts. `BoardFeedService` makes the first read: the brief board,
  the paged board, or every card (`full=true`) for the board of one project, a
  goal page and a board a workspace limits. The all-projects board waits for the
  project registry, because only that tells which of the two it needs. The first
  page with cards after a brief board reads the cards once; the feed then keeps
  them for the session. The first hub connect does not repeat a board read of
  the last ten seconds. Later connects do, and the 30 s heartbeat reconciles.
- **Dossiers.** Counts, references, search and decision rows use the list of
  `view=index`. Only the Documents page reads the full overview.
- **Project settings.** Cards of one project read `ProjectSettingsReads`, which
  shares one `?project=` answer for ten seconds and drops it on every write to a
  project. The board reads `?view=board`.
- **Git inventory.** The Git page reads it when it opens. Project settings read
  only the branch names, when General opens.

`e2e/perf/page-load-api-budget.spec.ts` counts the API answers and their bytes on
a board of 1,000 cards and fails above a fixed limit for each page. Add a page
there when it gets its own data.

## Environment flow

Environment > Installation shows one one shot claim route status line only
while a live host reports `telemetry.oneShotClaimRoute`: the oldest reporting
host, since when, the retry interval and the operator action. Without a report
nothing extra is shown, also on a local monolith.

DP-S6 renders canary attempt rows beneath their physical host using
`GET /api/v1/management/attempt-visibility`. Active occupancy follows the
Task Server lease and host executor receipt; a verified cleanup releases
occupancy while the attempt remains in the bounded history. Stale leases and
failed cleanup stay visible. The credential inventory consumes the same attempt
identity through metadata-only issuance rows. The view labels placement shadow
grants and unreported executor facts as such.

The Studio header opens a full-width Environment view. It refreshes every 15
seconds while visible. The view joins the archive-inclusive
`GET /api/environment/flow` projection with execution-host heartbeat telemetry,
open Watcher cases, and AI Operator decision receipts. Host, queue, and lane
markers resolve a case's affected card IDs against the current board. A missing
host metric or unlinked receipt reads as unavailable, never as a healthy zero.
Each host card also shows the zone network policy the host enforces, from its
`zone-policy` capability (AGT-3231). It reads as zone and policy version with the
verification time, as `Verification failed` with the first failed check, as
`Not verified` with the reason for a record that no longer counts (an earlier
boot, a stopped timer, a removal), or as `Not reported` for a host without an
applied policy; see
[Zone network policy on Docker hosts](../../operations/setup/zone-network-policy.md).

The flow endpoint counts distinct cards entering delivery, human review, and
completion during the current UTC day; integration uses `integration_succeeded`
ledger events. Lane flow uses the rolling last 24 hours and median completed
stays. Queue throughput divides rolling lane exits by 24 hours; the gate uses
distinct cards with a completed build/test step and the batch gate uses members
in verified publications. Gate waiting comes from the active auto-review gate
queue, and batch gate waiting from its pending store. Deployment card counts
have no global attribution source yet, so that value remains unavailable.
Ready-card waiting reasons use the pickup hold policy before aggregation, so
execution placement and other holds count under their actual mechanism. Lane
labels in Environment and Activity use `laneName()`; Activity alert summaries
show affected card keys and titles when available, and a linked next step opens
the affected card. The Activity message column remains readable at 1280 px and
wraps on narrow screens.

The view also lists application health for every declared environment from
`GET /api/environment/health`: status, uptime over 24 hours, 7 days and
30 days, p50 and p95 latency, and the start of an open incident. The project
Deploy area's Operations tab shows the same data per environment and check,
including certificate expiry
([environment health checks](../../operations/environment-health-checks.md)).
The same tab reads `GET /api/projects/{project}/deploy/operations` for 30-day
monitoring, usage, load, deploy and rollback markers, and project DORA. Each
marker opens its release and exposes the release's card keys. The project API
also feeds the project's Operations rail, which the overview dashboard opens.
A rail marker passes a release target for its own project to that project's
Deploy view. The view then reads only the bounded page containing the release
and keeps its other sources loaded. Marker card keys resolve by exact key
through `GET /api/tasks/{key}/core`, so archived cards open too. A later card
click or leaving the view cancels a pending lookup. Log search accepts any
release ID, including releases whose marker predates the 30-day trend.
The API derives DORA from production deploy runs, completed production environment
incidents, and archive-inclusive card creation
times: successful change runs per week, median card-to-production time, failed
or rolled-back changes and changes followed by a production incident divided by
terminal change runs, and median time from a failed production run to the next
successful run or from a production incident opening to its recovery. Overlapping
run and incident recoveries count once. Missing samples remain
unavailable. `GET /api/projects/{project}/deploy/operations/logs` accepts
environment, bounded time range, level, release, and text filters and returns
100 lines per page with a cursor for later pages. `IOperationsTelemetryReader`
projects the per-environment OTLP store into metrics and masked logs. The
explicit empty state is reserved for a disabled store; read failures return a
named error. Deploy markers and DORA remain live. Host restart counts and the
last bounded crash output appear separately in Operations even without
application telemetry. An active host crash incident takes precedence over an
older healthy deploy status on the environment card. The reader contract allows
only aggregate usage without personal identifiers and requires secret masking
before stored log lines are returned. The metric mapping and histogram
quantile fallback are documented in
[app telemetry intake](../../operations/setup/app-telemetry-intake.md).
The Deploy area's Telemetry tab
(`ProjectTelemetryTokensComponent`, `?view=telemetry`) lists the ingest tokens of
one environment with signals, last use, expiry and state, creates a token whose
endpoint, protocol and headers it shows once, labels the deploy-managed token,
and revokes a token after a confirming click.

## Execution monitor

Open **Settings → Operations** for the installation Execution monitor. It shows
review claim gaps, queue age and reasons, refusal coverage, repairs with their
observed follow-up claims, and delivered rounds for waiting and recently
claimed cards. Queue rows show work from projects the caller can read. A
workspace-wide watchdog count requires workspace-wide project read access.

The monitor reads the sampled Structure execution history and the queue
evidence projection every 30 seconds while visible. CPU is displayed as
whole-host percent or container cores, with separate timestamps. Advertised
limits, occupied slots and visible work use their own samples. The queue
projection reads the canonical review round budget for up to 20 cards, with
legacy review evidence fallback. Weekly quota forecasts come from recorded
provider history every five minutes. A quota sample older than ten minutes
or past its recorded reset is labelled stale. The monitor renders its last
successful sample if a refresh fails.

## Workspace deployment dashboard

The Structure view opens at `#/workspace/operations/structure` from
the Explorer's workspace Operations entries and at `#/projects/{slug}/operations/structure`
for a project. The project Operations area embeds it before environment cards;
Settings › Environment Map embeds the same installation host view. The standalone workspace and project tab component is
loaded with a dynamic import and `@defer`. Its hash query restores view, level,
overlay, environment and selected node; Settings List keeps host controls. It reads
`GET /api/v1/operations/structure?scope=workspace` and projects the same
declared nodes as a placement-focused host view or a function-grouped container
view. Detail levels 1 to 3 and node overrides control collapse; the outline
mirrors visible boxes. Observed health, version, drift and load join by host id,
runner id, project and environment id. The view refreshes every 15 seconds
while visible and labels missing values as not observed. Host capability
reports may include an optional container summary. This exposes undeclared
containers without requiring older hosts to upgrade. Health uses host
heartbeats (90 seconds), each check's own
interval, and gate heartbeats (two minutes). The role-named manifest example is in
`deploy/connectivity/one-box.json`.

Hosts that report without a declaration show as observed nodes with facts,
and the open view follows `structureDelta` pushes on the Studio hub with an
entity-tag read as fallback (AGT-3954). Response shape, ids, facts and the
placement file: [structure-placement.md](../../operations/setup/structure-placement.md).

The workspace Structure tab opens on the live canvas (AGT-4024), with the
drawing above as "Classic" one switch away in the header. An address with
`mode=classic`, or with the classic `view`, `level` or `overlay`, opens the
classic drawing; the project tab and the embedded uses stay classic by
default. The canvas lives in `features/structure/live/`: `buildLiveScene`
turns the structure read into role-named nodes (machine, virtual machine,
container, service, storage, external, backup target), `layoutLiveScene`
places them for the pane and routes links through the free gutters, and
`LiveRenderer` draws them on a Canvas 2D element with colours and fonts read
from the Studio tokens. It is a semantic zoom: a node shows the facts of the
level its size on screen gives it (1 overview, 2 machine, 3 container,
4 closest; `live-structure.facts.ts` holds the catalogue), text is never
shrunk or cut, and a fact without a fitting wording is left out. From the
container level on no node is a bare box: every node has a state fact, and
values nobody reports are said on the node as "Not observed: ..." with the
reason (`canvasGaps`); the card details give the reason per value. One action
brings a node into view at the container level (double click, Enter, an
outline row, a breadcrumb, or the jump field, which `/` opens); the same
action again goes to the closest level. `live-structure.navigation.ts` holds
these rules, the way back (the Back control and Escape, which the view
registers with `ModalStackService` because the shell hands Escape to the last
registration and a plain key handler never sees it), and the anchor that keeps
the view on the node it rests on when a layer is switched or new data
rearranges the plan. The camera moves like a map: drag with a short glide,
wheel and pinch about the pointer, arrow keys in eased steps, plus and minus.
Five layers
(performance, network, storage, backup, warnings) each have a labelled switch,
their own sign and drawing on the canvas, and their own section in the card
details; `layers` and `focus` in the address restore them. Besides the
structure read the canvas reads `GET /api/operator/backups`,
`GET /api/v1/management/remote-hosts` and
`GET /api/v1/management/environment`; a read that fails, and every value no
source reports, shows as "not observed". The owner's reference prototype is
kept under `docs/live-structure-canvas/reference/owner-choice-2026-11-24/`.
Coverage: `live-structure.model.spec.ts`, `live-structure.navigation.spec.ts`,
`live-structure.renderer.spec.ts`, the component specs beside them, and
`e2e/workspace/structure-live.spec.ts`.

The same view lists library registries declared in schema 2
`structure.registries` (artifact, provider, package, optional repository and
private registry `secretRef`). `GET /api/v1/operations/structure/library` returns
cached channel versions, publish times, lookup state and workspace consumers
from npm and NuGet lock files. The on-demand refresh endpoint is
`POST /api/v1/operations/structure/library/refresh`; a control-plane timer also
refreshes every six hours. Lookup failures preserve the last known channel
data and show unavailable or stale state. Endpoints expose only whether a
registry is private, never its credential value.

Layout and link routing are a pure module, `features/structure/structure-layout.ts`
(AGT-3349 S5, Dossier D2 option A). It computes a deterministic nested flow
layout for the measured canvas width: boxes are absolutely positioned and
externals sit in an "Outside the boundary" column, or a row on narrow
canvases. Links attach to the nearest visible placement (host view) or function
group (container view). They are routed through 10 px gutters, preferring
gutter, around and approach-from-above candidates, with a gutter-grid
Dijkstra search as the fallback. Merged links carry one number in the
connection key. Level 1 closes placements and function groups. In the
container view the same unit in one environment merges across placements
("2 placements", replicas summed). Regions and managed runtimes come from the
project.yml `structure` section. Managed services render dashed, labelled
"declared · probed via TLS" or "declared · not observed". `linkCrossings()` is
the geometry check: `structure-layout.spec.ts` and
`e2e/workspace/structure-scale.spec.ts` require zero links across an
instance or collapsed box at levels 1 and 2 for the complex (60 services,
two regions, staging, development), AGT and workspace fixtures in
`structure.fixtures.ts`. The same specs hold the complex level-1 layout under
50 ms and inside one 1440 px screen. The ELK.js fallback router was not needed.

The workspace shell opens a Deployment dashboard at `#/workspace/deployments`.
It lists projects against Staging and Production, with release version, deploy
age and state, health, pending approval, and newer release. Project group and
environment filters apply to the matrix; selecting a cell opens that project's
Deployment rail. The workspace dashboard currently reads a typed fixture service
and labels its values as sample data. The `Environment`, `Release`, `Deployment`, and
`EnvironmentStatus` contracts live under `frontend/src/app/features/deployments/`.

The project Deploy area reads `/api/projects/{projectName}/deploy/status`,
`/releases`, and `/deployments` when configured. Its Pipeline view reads the
parsed project.yml diagram from `/api/projects/{projectName}/pipeline-definition`.
For a registered URL project without a server checkout, Deploy shows one checkout
state across its views and skips repository-backed reads. The explorer also
skips its Dossier catalogue refresh until the checkout is available. Both
resume when the shared checkout state reports a usable checkout. Project
Settings also skips the developer checkout lag request until a checkout exists.
The release view loads
`/releases/{releaseId}/notes` from the included cards.
The release response also projects current Quality verdicts from the included
cards' stored Review Plane artifacts. The visible card rows reconcile with the
pass, concerns, block, and not reviewed counts; the worst card verdict labels
the rollup. Studio labels the release range Not reviewed; the Quality Studio
change view resolves a stored verdict when opened. For releases after
the first, its Quality Studio jump uses the merge-base of the previous and
current release commits as base and the current commit as head. The first
release has no range jump until an operator confirms the repository root range.
The board shows
environment badges from `/api/deploy/cards` and can filter cards
that are in Staging only, in Production, not yet in Production, or rolled back.
Projects without deployment declarations show an empty environment state.

The board's Delivery lanes mode and workspace dashboard show read-only delivery lanes per project.
`GET /api/projects/{projectName}/deploy/delivery-lanes` accumulates card keys in
release snapshots and assigns each integrated card to the furthest environment
whose current successful release contains it. The current release follows the
latest successful deploy run, including rollback. Cards absent from every current
release appear under Waiting for release. The projection is cached by release,
deploy-run and integration-verification changes; board reads do not walk git.
Lane headers open the project's Deploy area, and board search and filters narrow
the delivery cards.

The project execution assignment card warns when execution is placed at
`local` and the settings projection reports `localCodingAdmitted: false`.
Ready cards show the corresponding `execution-placement` pickup hold and a
button that opens Project Settings at Execution location. The onboarding dialog
reads `GET /api/projects/execution-capability` before a first project exists;
when local coding is disabled, it requires a runner for a source-backed project
and labels Local as board and orchestration only.

A Ready card a host refuses with `host-capability-missing` (or
`host-model-unavailable`) carries a `host-capability-missing` pickup hold. The
card's live status line and hold headline name the model from the
`model-acceptance:<cli>:<model>` key, say when a fresh host is still verifying
it, and show the refusal sentence once (AGT-3709). The Add task agent chip shows
the model and thinking level the create request sends; Create stays disabled
until project defaults and the policy suggestion have settled, unless the
operator picked a model. A slice card's Dossier chip takes its own line above
the title and truncates, so it never overlaps the title at 390 px.

## Global Search

The title-bar search opens a Ctrl+K command palette. It covers tasks (key,
title, prompt, and status text), Dossiers (discovery key, id, title, summary,
status, phase, and source or related task keys, across every registered project's Wiki catalogue, history
included), Wiki pages (title and heading text), commit messages and SHA prefixes, and file names or paths on each
project's working branch. Task matches are ranked immediately from the
in-memory board snapshot, with an exact task key first; the indexed task
domain has a warm response target below 100 ms. Dossier matches rank an exact
discovery-key match first, including input without the key hyphen, then a title match, then a summary match, and are
read through the same `WorkbenchCatalogueService` that serves the Dossier list,
so newly catalogued repository entries appear without a backend restart and no
second discovery implementation exists.

The palette streams from
`GET /api/search/stream?q=<query>&domains=tasks,dossiers,wiki,commits,files&limit=<count>`
as server-sent events. Frames arrive in this order: `tasks`, `dossiers`, and `wiki`
(the memory-only domains, so neither is blocked by git), `progress` announcing
how many repositories will be visited, one `repository` frame per checkout as
it finishes, and a terminal `done` carrying the durations. The palette
debounces 250 ms, aborts the request in flight on every keystroke, and appends
each repository's matches without reordering the groups already on screen.
Disconnecting cancels the fan-out server-side.

`GET /api/search?q=...&domains=...&limit=...` remains the single-response route
with an unchanged wire contract: the normalized `query`, an array per requested
domain, per-domain `errors`, and `durationMs`. It is what the orchestrator's
context-source picker reads. Both routes accept the same comma-separated
`domains` subset of `tasks`, `dossiers`, `wiki`, `commits`, and `files`, both default to
every domain when `domains` is omitted, and both bound `limit` in the backend.

Neither route derives its git corpus per query. Task text (prompt and status
documents) is an in-memory blob per card, re-read only when the card's
last-activity stamp moves. Each repository's file list and a bounded window of
its commit log are cached per HEAD, so a second query with a new term against
an unchanged repository spawns no git process. Repositories are searched in
parallel with a bounded degree. `Search:CommitWindow` (default 2000, clamped to
100-20000) sets how deep the commit index goes.

Results are grouped by domain, can be filtered with domain chips, and carry project identity. An exact task or Dossier key moves its group to the first row. Commit results open
the diff surface, documentation files open the Wiki, Dossier results open the
Dossier viewer at its immutable-project Project Hub URL (never a raw file path, even though the descriptor lives under
`docs/`), and other files open the project Git view. Queries shorter than two
characters return empty result groups, and a failed repository reports against
the domains it broke without hiding the domains that succeeded.

## Entry Points

### Session-aware board shell

The shell reads the authenticated session's projected role before it starts
background loaders. Product and other read-only sessions load the board and
their project collections, but skip runner status, CLI catalogs, usage, host
health, operator attention, quotas, and their polling loops. The shared
`ShellAccessService` also stops late-mounted background reads that the role
cannot use before they reach the network. A refused background runner read
does not open the generic error dialog. The limited status bar identifies the
board without showing a fabricated local runner state. The server remains the
authority for every request.

For restricted sessions, the Projects portfolio lists only the projects returned
by the authorized `/api/projects` list. The public demo
banner skips its environment flag read for restricted signed-in roles. The DEV
favicon check waits for operator access before reading that endpoint.

Operator-only header controls mount immediately after the first shell paint.
Their code stays outside the initial bundle, and restricted sessions never
construct those controls.

### Product preview and feedback

The Project URL tab keeps its live iframe and places the project chat beside it through the existing Orchestrator side sheet. Its product controls collect a change request in plain language: desired result, page location, optional example, quota estimate, then an explicit Create this change action. The resulting card asks for before and after screenshots of each changed page. Delivery screenshots come from the task screenshot API. A person marks a rectangle or point on a screenshot, writes feedback, and sends its crop, optional element selector, and current preview address to the same card's next round. Acceptance uses the existing Human Review move; production release remains a separate approval.

Cross-origin iframes do not expose their pixels or DOM to Studio. Screenshot markup therefore uses the task's captured image, and a selector is optional unless the person knows it. The Project URL registry supplies its local-checkout address; a card preview has a separate delivery-specific address.

Card previews now appear on the board card, in task detail, and next to the
card chat composer. The card shows status, delivery SHA, address, and the PNG
reported after deployment. This address belongs to the card's delivery rather
than the Project URL's local checkout. The preview disappears after its removal
job succeeds; a pending removal remains visible as `removing` until then. The
card retains an `expired` or `removed` status so the same delivery cannot
recreate the environment on the next sweep.

Product calls to `toLocaleString`, `toLocaleDateString`, `toLocaleTimeString`,
and `Intl` formatters pass an explicit locale. The current product formatting
locale is `en-US`; `frontend/scripts/check-explicit-locales.mjs` enforces this
contract in `lint:structure`. The unit-test setup in `frontend/src/test-locale.ts`
pins calls without a locale to `en-US`, including calls from dependencies, so
the suite is independent of the workstation's operating-system locale.

- [frontend/AGENTS.md](../../../frontend/AGENTS.md) contains frontend-scoped agent
  rules and wins for files under `frontend/`.
- [Stable view URLs](../contracts/stable-view-urls.md) defines the canonical,
  agent-constructible URL grammar and compatibility policy.
- [frontend/e2e/README.md](../../../frontend/e2e/README.md) covers Playwright setup,
  fixtures, screenshots, and conventions.
- [docs/quality/frontend/design-system.md](../../quality/frontend/design-system.md) defines the visual contract.
- [docs/quality/frontend/style-guide/](../../quality/frontend/style-guide/README.md) is the UI vocabulary and component
  style source.
- [docs/quality/design-principles.md](../../quality/design-principles.md) is the UX contract.
- [docs/quality/frontend/performance.md](../../quality/frontend/performance.md) is the frontend performance
  playbook.
- [docs/quality/frontend/audits/architecture-review-2026-05-09.md](../../quality/frontend/audits/architecture-review-2026-05-09.md)
  is the maintainability map for large components and service extraction.

### Batch verification

Project settings expose the batch gate's scope, planner, bounds, risk policy,
calibration, stacking, review test level, timeout, and advisor mode. Enabling
the gate while the scope is Documentation switches the scope to Code and says
so; the operator can switch it back before saving. The settings are on the
Review and integration topic, `#/projects/<id>/settings/review`.

### Project settings topics

The Project Hub settings overview is at `#/projects/<id>/settings`. It links
to missing setup fields and the individual topics. From 768 px the topics are
tabs in the tool window bar next to the page title; a strip that does not fit
scrolls inside itself. Below 768 px the **Topic** select replaces the tabs.
The topic route suffixes are `general`, `repository`, `agents`, `execution`, `review`, and `deploy`.
The Project Hub URL service resolves the immutable project id and accepts
legacy name slugs. The former `settings-defaults` and `settings-overrides`
routes resolve to Agents and models and Review and integration respectively.
A topic may carry a `?field=<setting-key>` query. The setting-focus directive
waits for the matching `data-setting-key` element, scrolls it into view, and
focuses it. `remedy-navigation.service.ts` maps every setup and readiness key
to its topic and field. Its unit test table lists each key with the expected
topic, so a new key needs an entry there.

Topics share one layout from `@studio/ui`: `sui-setting-group` is a heading
with one card below it, and `sui-setting-row` is a row with label and sentence
on the left and the control on the right. Do not nest a group in a group or put
a card inside a row. The overview shows **Finish project setup** only while
something is missing, then one row per topic with its most important value.

Project basics uses the existing registry form on General, Repository and
Agents and models, with only the corresponding form section visible.
Repository contains the URL, the checkout state with its read-only path,
visibility, integration branch and human co-author, and the subfolder under
**More options**. The overview lists the basics directly below **Finish project
setup**. That group stays at the top of every topic while a step is missing, is
the only notice for it on the page, and gives saved messages their next step. Its save bar stages the registry fields and
repository metadata and applies their existing writes in sequence. The success
message appears after the last write. A failed write names the field that was
not saved and remains in the draft for retry or discard. Workspace default agent and usage caps are
summarised under Agents and models and Execution and quota. Workspace
orchestrator model and autonomy are read-only on the project and editable
under Workspace settings / Workspaces, using the existing workspace settings
API. The Models and CLIs section offers the existing default-task-agent
selector, with the header Task defaults shortcut opening that section. Existing project-specific save endpoints and defaults retain
their semantics.

Code scope includes code and documentation follow-ups from concept work;
Documentation scope includes only documentation follow-ups. A save that enables
batch verification requires the remote SSH gate host and worker path, and an
infrastructure park offers Retry gate and Disable batch verification.
Review lane headers summarize
waiting and running batches; card badges and task detail read membership from
`GET /api/projects/{project}/batch-gate/state?history=10`, not from board cards.
The project batch panel shows the planner, look ahead, advisor verdict, pending
members, batch phases, test runs, candidate and publication evidence. It also
offers confirmed close and eject actions. `BatchGateService` owns all calls and
shares one 15-second state poll per visible project. Unsupported or malformed
responses hide the feature and back off to a five-minute retry while visible.
On a pending member of an active red isolation, the task detail round and move
surfaces show the flight before submission, link to the batch panel's Eject
action, and hold continue, steer and requeue. The current flight claim supplies
its stage deadline when available; the next stage has no scheduled time until
the current stage finishes. The shared state poll clears the preview when the
flight ends or the member leaves. The batch panel shows the member's Eject
control disabled until isolation ends, matching the server's eject guard.
Mutation endpoints still return 409 if
isolation begins after the last poll.

The task card's CURRENT and NEXT rows use the same lane, hold, review queue,
and batch member facts. A Ready card names runner pickup before its pipeline
preview. Post Processing names review, a batch verdict, or delivery integration
from the active wait; a stalled review names the operator decision. Human Review
names the owner decision or delivery integration even when it has no pipeline
record. Pipeline previews describe a running step, not a completed attempt.

## Studio route restoration

The active Studio surface is described by one canonical hash path. Board and
project scope, Hub rail, Wiki page or folder, Dossier id, public task key and
active detail tabs, Deploy and Operations, and Settings section restore from that route.
The top-level query string is no longer an application routing surface. Legacy
`task`, `job`, and `watchPath` query parameters remain read-only migration
inputs and canonicalize after resolution.

Route hydration wins over the locally persisted tab collection. State-to-route
mirroring is enabled only after public project slugs or task keys have resolved,
preventing a stale local tab from erasing a copied route during cold boot.
Surface and subview synchronization uses `replaceState`; board filters remain an
orthogonal sibling hash segment. Active board expressions render as removable
chips, and a board route without that sibling segment restores the unfiltered
view. Workspace Settings sections use the same
`#/workspace/settings[/<section>]` path convention; older loose token and
screenshot routes remain migration inputs. Orchestrator Chat visibility and
width are browser state that normal navigation never overrides. The default-on
project-entry preference applies only when an explicit Board or Project
Overview entry replaces an empty editor; task and other deep routes are
excluded. When the sheet is open, its next-message context follows the active
surface while in-flight turns retain their captured context key. The full
schema, transient-state boundary,
route map, and visual ownership diagram are in
[Studio Route Restoration](../../concepts/studio-route-restoration.md).

The status-bar Feed control and the Overview area's Activity view tab focus the
same workspace feed view at `#/feed`. Its active state follows the selected tab, and opening it
marks workspace alerts seen. Project Hub feed entries and
`#/project/<slug>/feed` retain their project-scoped overlay behavior.

### Editor tab reuse policy

`StudioTabStateService.open` accepts an explicit reuse policy. `new` opens or
focuses the requested editor target. `replace-current` retargets the active tab
when both targets belong to the Wiki/Dossier document family or are task tabs;
if the active tab is another kind, the target opens as a new tab. Ordinary task
opens from the board, search, or links continue to use `new`. Only in-place task
navigation, including triage advance and Back/Forward restoration, requests
`replace-current`. If that task is already open elsewhere, its existing tab is
focused instead of creating a duplicate.
Diffs, boards, and other non-document destinations keep their established tab
kinds when a Wiki page links to them.

| Caller | Target kind | Reuse policy |
|---|---|---|
| Global search | Task, Dossier, Wiki, Git, or diff | `new` |
| Task triage advance or browser Back/Forward within task history | Task | `replace-current` |
| Project Hub URL hydration | Wiki page or Dossier | `new` on cold entry; browser back/forward traverses the active document tab |
| Wiki tree, folder view, linked elements, rendered Markdown, and rendered HTML | Wiki page or folder | `replace-current` |
| Dossier viewer HTML link to a Wiki page | Wiki page | `replace-current` |
| Middle click, Ctrl/Cmd+click, or `Open in new tab` | Wiki page, folder, or Dossier-family target | `new` |

User-triggered task advances push the next stable task route into browser
history. Each entry carries its lane-pager snapshot, so Back and Forward
restore both the task and its captured lane position even when the task has
since moved to a terminal lane. Pipeline-driven changes replace the current
route instead and do not add review-history entries.

A refused optimistic triage move restores the original task, lane-pager
snapshot, route, and active task tab together. The detail shows the refusal
beside the action with the next step. If an error dialog opens, closing it
returns focus to the failed action.
When a move empties the captured lane, the detail stays on the moved task and
refreshes its new lane state. A first move to Ready is labelled "Queued";
"Requeued" requires a recorded execution. Preparation's empty Activity view
names Promote to Ready and Run now as the controls for starting work.

Each Wiki/Dossier tab owns a history stack containing its current target and up
to 49 earlier or forward targets. Normal link navigation truncates that tab's
forward entries and appends the destination. The tab toolbar and Alt+Left or
Alt+Right walk the stack while focus is inside the Studio shell. Navigation
also writes the stable view URL through browser history, so browser Back and
Forward resolve the same per-tab entry. The persisted tab collection stores
the bounded stack with the current target; transient viewer modes remain local
component state. On hydration, an explicit stable route still wins over the
persisted active target and reconciles the matching document history entry.

The view bar keeps project or task identity in a compact prefix chip and the
title on the same line. Wiki targets carry the catalogue title derived from
front matter or the first H1, with a humanized path only as a loading fallback.
Long visible titles are shortened at a word boundary.

The workspace Activity Feed is the embedded `#/feed` main view and is opened
from the Activity view tab of the sidebar Overview area. Its capped backend snapshots are rendered through a
bounded, variable-height history window based on the Activity scroll fix, so
live prepends preserve the operator's reading position without FixedSize
virtual-scroll assumptions. The entry default is all projects and all event
types, newest first. Day separators may segment the chronology, but projects
never form sections: every event carries the shared project-identity dot and
registry short code, and its project chip writes the existing
`filters=projects:...` URL contract. Explicit shared URL filters remain active.
Only fresh `alert` events contribute to the icon badge. The global orchestrator
occupies a flat, one-line status header with scope, model, boot time, and a
copyable resume command; cumulative session details disclose below it. The
Activity canvas and its filter, stream, and detail columns are separated as a
flat data structure, not rendered as Deck-Panel cards, including at narrow
widths. The older project-scoped modal remains a quick-access compatibility
surface and shares the same live feed store. Alert treatment follows the
AGT-2410 acute-only status contract, and every event kind uses the same
row-width grid so Watcher Problem and Decision projections can join the stream
without a parallel surface.

The feed is requested only while the Activity view or the project feed overlay
is open. The store sends the last `ETag` and keeps its entries after a 304. The
list carries shortened texts; opening an entry loads the full text in the
detail pane. The shortened text stays until then, and also after a failed
request, with the line "The full text could not be loaded."

Owner actions join the workspace chronology from the task timeline and Dossier
decision descriptor. The Owner actions class includes accepted and reissued
lane moves, refused moves with their reason, decision cards, created cards, and
confirmed Dossier decisions. Card rows open the task and Dossier rows link to
the Dossier. Card summaries use the display key (`key`, falling back to `id`)
beside the project short-code chip; the task link keeps its project watch path
so repeated task IDs still open the right card. The Day picker limits the stream
and its class counts to a chosen local calendar day; clearing it restores the
full history. Refused owner moves are appended to the card timeline at the move
boundary.

D10 steering feedback uses the same task timeline poll as the Overview status
row and the Timeline tab. Overview shows only a fact marked current by the
server's attempt generation; Timeline retains quiet historical receipts with
command, attempt and incident IDs. The workspace feed renders historical
receipts as observations. Only a current unresolved or quarantined incident is an acute alert
and contributes to the Activity badge. The UI never writes a receipt state or
derives a review verdict from one.

## Task core cache and board reuse (AGT-2956)

Task navigation reads the board it already holds. `TaskService` stays the
single owner of the grouped board store; `TaskDetailPrefetchService` owns the
bounded task core cache for `GET /api/tasks/{id}/core` (see
[Bounded task core read](tasks.md#bounded-task-core-read-agt-2953)). The
core-first selection of AGT-2955 reads every core through this cache. Human
Review selection also reads `GET /api/tasks/{id}` for a fresh integration verdict;
the board and Git resource carry cache-only integration projections and cannot
decide whether Accept is available. There is no full-detail lookahead.

- **Selection never reads the grouped board.** Board click, Explorer, pager,
  triage advance, deep link, Back/Forward and editor-tab switches do not call
  `TaskService.refresh`. Only mutation replies, SignalR events, the reconnect
  resync and the 30 s conditional heartbeat do. The one exception is the first
  page with cards after a [brief board](#page-load-data-budget), which reads
  the cards once. The board component is
  re-created from the resident store when its tab returns; filters, lane sort,
  lane focus and collapse live in services, and `ScrollMemoryDirective`
  restores the board and lane-group scroll offsets.
- **Board record first, then core, then resources.** The task route shell
  (`TaskDetailLoadSectionsComponent`) paints the resident board record
  (`detailPreview`) at once, then the complete bounded core as escaped text
  with explicit empty states, then the `/details/*` resources (see
  the task-detail entry under [Key Code](#key-code) and the
  [task-detail README](../../../frontend/src/app/features/task-detail/README.md)).
  A visited or
  lookahead core paints synchronously; a stale one paints and revalidates.
  The board payload is not widened with prompt, status or timeline heads.
- **Key and bounds.** A core is keyed by registry project handle plus task id,
  so identical slugs in two projects never share an entry. The cache holds at
  most 48 cores and 512 KiB of estimated body bytes, evicting least recently
  used first. Full-detail TTL expiry and `clear()` never touch cores.
- **One request per task.** Concurrent reads of one core share a request. A
  foreground read joins an in-flight lookahead. A foreground read whose last
  reader left (the operator switched away) is aborted, so a superseded
  selection never keeps a request open; a reply that still lands never
  replaces the selected task.
- **Lookahead.** Only the next two pager cores are requested, addressed with
  the same project handle the pager step uses. Moving the window or leaving
  the task aborts lookahead that left it. Pager steps and the accept -> next
  advance paint a warmed core synchronously; enrichment is never prefetched.
- **Invalidation is per task and per resource.** Core, runtime and content
  versions travel in the core ETag; Git and usage versions do not. A pushed
  row, a move or a successful own mutation marks only that task's core stale
  and patches its lane facts in place; the next read revalidates with
  `If-None-Match`, so an unchanged core costs a 304. A mutation reply that
  names only the id revalidates every same-slug core but patches no lane,
  because the slug may belong to another project. A reply that raced a
  change of its task is kept for paint but not trusted as current.
  `gitStateChanged`, sidecar generations and an unchanged grouped snapshot
  leave every core current. A grouped snapshot that changes a task's lane,
  runtime or persisted pins marks only that core stale, even when title and
  order are unchanged. In-flight core reads capture those board facts at
  request start; a changed grouped snapshot supersedes the reply even when no
  core was cached yet. Reconnect and bulk changes mark all cores stale without
  discarding them.
- **Eviction for correctness.** A delete (push or own reply), a `404` and a
  project leaving the visible registry evict immediately, including a reply
  still in flight. A `403` evicts every cached and in-flight core of that
  project, so a late response cannot restore access-revoked content. Registry
  retention matches a core's project ID when present; a duplicate display name
  never preserves a revoked project's core. Store events
  name the task by board `taskKey`, and every in-flight read carries its
  `taskKey`, so a delete never evicts the same slug in another project. A
  delete reply that names only an id held by two projects revalidates both
  instead of evicting either (the deleted one then answers `404`).
- **The painted core follows the cache.** When a store event marks the
  selected core stale or evicts it, the selection revalidates it: a `304`
  keeps the view, a new generation reloads its resources, `403`/`404` revoke
  the selection. Registry retention runs only once the registry has loaded,
  so an empty not-yet-loaded list never evicts a painted core.

Coverage: `task-core-cache.spec.ts` (cache invariants),
`task-detail-prefetch.service.spec.ts` (superseded-read abort, conditional
revalidation) and `task-selection-core.spec.ts` (board -> A -> B -> board,
pager reuse, A -> D -> A abort, identical slugs, reconnect, push, delete,
denial, registry removal, fresh Human Review integration) assert zero grouped
requests on selection and zero duplicate core requests;
`task-detail-load-sections.component.spec.ts` covers the core rendering.
The Human Review queue regression is in `e2e/studio-shell/operator-attention-list.spec.ts`:
three Accept actions through Needs you and auto-advance with a stale board
integration projection. The core navigation browser proof is
`e2e/task-detail/task-core-board-reuse.spec.ts` (fully mocked
API; `PW_BASE_URL` may point at a served production bundle). It times each
selection from the click event to the first animation frame after the
selected task's core facts are in the DOM, and asserts resident p95 <= 50 ms
and uncached p95 <= 100 ms by default. A wall-clock verdict is not decidable
on an oversubscribed host (1-minute load above the CPU count); such a run
keeps every sample, records the load in its summary and annotates the
skipped verdict, while the request invariants stay asserted. The mocked core
latency makes this a client budget; the workstation gate with real reads is
Dossier card 6. In-app
diagnostic spans under `?perf=1`: `task-core-select-to-ready` (core available)
and `task-core-select-to-painted` (heads rendered). The saving is
conditional: it avoids a grouped handler of p50 350 ms / p95 956 ms and its
roughly 2.56 MB body only where such a navigation refetch would otherwise
occur. It is not a claim about tunnel transfer time.

## Key Code

- `frontend/src/app/features/board/`: kanban lanes, task cards, project tabs,
  filters, and task creation. The Taskboard view bar filters by card key,
  title or model using the existing board query and opens the create dialog
  through New card. Lane cards show the key, project, age, title, model and a
  current reason when available. Auto review uses a current-step or
  elapsed-wait indicator. The lane header reconciles active and waiting cards,
  with machine-lock gate queueing remaining a distinct waiting state.
  The status bar counts only queued or stalled review attempts as review
  attention; passed reviews waiting for delivery integration have a separate
  count. The create dialog treats a model as pinned only after a user choice
  or a project model default; other prefilled values remain routing suggestions.
  The extra status state adds under 1 kB to the initial bundle, so the
  production error budget is 2101 kB.
- Project Explorer entries follow Board, Dossiers, Deploy, Operations, Wiki,
  Deck (NV-D1 option A). Deploy hosts the BD-3 Deploy area (Overview,
  Releases, Pipeline, History, the existing deployment tools) plus a Run steps view with
  the run pipeline panel; old `pipeline` routes open Run steps. Operations reads
  `GET /api/projects/<project>/environments` and shows the recorded health of
  each declared environment, plus the existing Product Runtime observability
  panel. Product Runtime also shows a rolling five-minute p50 and p95 for
  completed card detail responses from the current backend process; without
  environments it invites setup in Deploy. The Deck rail
  excludes Deploy, Deployment, Pipeline, and Observability. Agent-work panels
  stay in the Deck as the Insight rail Agent activity: the message bus panel,
  token summary, supervisor and meta-cycle sections, and analysis reports.
  Legacy `observability` sections open Operations. The board groups cards by
  Dossier. Task detail and board surfaces no longer expose parent-card rollups
  or assignment controls. Legacy `#/epics` and `#/projects/<project>/epics`
  routes and restored Epics tabs open the Dossiers overview tab and rewrite to
  its URL; parent-card data and assignment routes are retired. Incoming
  `epicId` is ignored with a deprecation warning for one API version.
- The Deploy overview reads declared environments from AGT-3176 and status,
  releases, deploy runs, and step logs from `/api/projects/<project>/deploy`.
  Release and run lists request `/releases/page` and `/deployments/page` with
  `offset` and `limit`; responses contain `items`, `offset`, `limit`, and the
  filtered `total`. The server caps each page at 50 items, and the UI requests
  25. Marker navigation requests `/releases/{releaseId}/page` to return only
  the page containing that release, including its offset and total. Run pages
  accept `environmentId`, `state`, and `sinceUtc`, so history filters apply
  before paging. Release pages also accept `artifact` (digest
  match, registry prefix ignored) and `notAfterUtc`; a card whose host artifact
  is not the status `currentRelease` resolves its release with one `limit=1`
  read. Runs named by `/status` open without being on a loaded page; any other
  run is read from `/deployments/<id>`. The unpaged routes remain for existing clients.
  The Deploy card, Operations overview, and deployment tools resolve the
  environment release through the same running-release projection. A failed
  deploy or rollback makes the running release uncertain until a later
  successful host report confirms an artifact. The last successful release
  remains the lifecycle baseline for promotion and rollback decisions; it is
  not presented as the running release while host state is uncertain.
  Each source has its own loading or error state, so a failed deploy route
  leaves declared environment cards visible. A route 404 without an error body
  means the route is unavailable; a 404 with `{ error }` is shown as a server
  error. Card health reads `/api/projects/<project>/environments/health`, and
  Pipeline reuses the parsed diagram from `/pipeline-definition`, including
  validation issues when the file is invalid. Production approvals and running
  aborts require confirmation; the server remains the authority for refusals.
  At phone widths the shell closes its sidebar drawer so the Deploy cards use
  the full view width.
- The Operations environment cards and the Deploy Runbooks tab show repository-defined
  runbooks for each environment. The tab stays deferred until opened and marks
  itself current for assistive technology. They read
  `/api/projects/{projectName}/deploy/runbooks` and the
  environment-filtered `/runbooks/runs` history; start, approve and reject
  return a run id whose per-step log is available under `/runs/{runId}/log`.
  Production approvals use the same signed-in Owner or Maintainer authority as
  deployments. Runbook history does not alter the current release projection.
- `frontend/src/app/features/task-detail/`: task detail shell, protocol pane,
  prompt pane, git pane, timeline, pipeline overview, and command surfaces.
  Ordinary task selection reads the bounded `/core` projection first and paints
  identity, lane, pins, execution, status, prompt, and recent events before
  independent detail resources begin. Two documents load after core paint;
  usage waits for Cost, Git waits for Code or Delivery (except the provenance
  read a Human Review card's Accept needs, which Accept awaits for at most
  8 s, AGT-3621; Accept waits only for a request in flight, never for a
  deferred one, AGT-3625), and Activity loads its
  plan, output and history on selection. Review evidence waits for Team or
  Tests. Neighbor core lookahead starts after the first 1.6 seconds. The event
  ledger starts when Timeline in Activity first
  opens, the screenshot list when Pictures opens, and the document manifest
  when Brief opens. Docs reads expanded documents on its first selection and
  collapsed artifacts when opened, then keeps their bodies through tab switches.
  Quality and Code Review panels stay mounted
  for the current task after their first visit. Ready resource replies are
  reused within the same core generation, including the evidence-bearing review
  reply. Failed reads in Timeline, Evidence, Pictures, Tests, Code Review, and Docs
  files show a retry control in the tab. The selection service keeps the pager and
  public URL identity guards while resource replies carry their own freshness,
  retry state, and task, attempt, and core generation checks. A reference the
  project registry cannot place (a keyless task, a key prefix no project
  short code owns in a multi-project workspace, a pager entry outside every
  registered storage location, or a registry still loading after 3 s) is
  resolved server-side through the legacy detail route instead of failing.
  A 202 warming reply from that route has a JSON body. TaskService retries it
  before delivering a TaskDetail to any legacy caller, so no consumer receives
  a null detail while the index hydrates.
  A revalidated core generation refreshes an already painted rich pane in
  place, and the expanded history or review tab reloads with it. If core
  revalidation finds the index warming, only the read retries: the selected
  core and rich pane, including local editing state, stay painted. The feature
  README records the client flow and compatibility boundary; the backend contract
  of `/details/*` lives in the
  [Tasks domain](tasks.md#task-detail-resources-agt-2955).
  Pending crash recovery remains visible through a persistent review control;
  its dialog opens only on operator request, and closing it leaves the durable
  recovery record untouched so task navigation remains available.
  The middle inspector uses the fixed `Task | Activity | Result` order. Task
  renders `prompt.md` and the read-only refinement projection from run/log and
  steering-history evidence. When `enrichment-report.json` exists, Task keeps
  the authored prompt independently readable at the pane's full available width
  up to an 84ch reading limit. A quiet, single-line enrichment summary sits
  above it with status, token balance, decision and appended-block counts, and
  any message count. The summary truncates with an ellipsis on narrow panes and
  expands to the full-width report with detected areas, every append/reject
  decision, selector-ledger attribution, nullable input-cost estimate, exact
  blocks, audit details, and warnings/errors. The disclosure defaults closed
  and remembers its state for the browser session. Activity and Result retain
  their existing live and settled-run defaults. Activity groups each
  contiguous run of task-result artifacts in an agent message into one mixed
  block. Multiple PNG, JPEG, WebP, or GIF results use lazy browser-scaled original images from
  `GET /api/tasks/{jobId}/screenshot`; the screenshot listing provides dimensions and file size
  from bounded header inspection. Images over 2 MB show a placeholder until opened in the shared
  keyboard-navigable lightbox; a single image keeps the established inline
  treatment. Diff, patch, Markdown, JSON, and log results have typed on-demand
  previews, while HTML delegates to the shared task artifact viewer route and
  unknown extensions keep the canonical chat row.
  Escalated tasks render a lightly tinted, collapsible decision section that
  keeps one bounded essence line visible: typed review-round count, latest
  grade, open-finding count, and escalation-reason class. Markdown bodies never
  feed that line. The expanded section renders structured council findings,
  complete council reactions and `orchestrator-follow-up.md`, every
  `code-review-grade-*.md` artifact with file history, reissue history, and
  delivery context. Known follow-up gate items become labelled fields with
  shortened refs, copyable SHAs, a concise cause, and collapsed raw tool output;
  the source and file history remain available. The follow-up can fill the
  viewport for reading. Standalone task keys become microcards, while paths,
  refs, URLs, and code stay literal. The council reaction and follow-up does
  not scroll in a container of its own: it shows up to 12 lines, and
  "Show all" opens the rest in place (AGT-5867). The findings, each grade
  document and the reissue history keep a bounded scroll area. The park block
  has a per-task persisted disclosure and keeps
  its badge, age, and one-line reason visible when closed. Continue (reissue)
  opens a confirmation with selectable findings, an optional owner note, and
  the next agent's instructions before the move to Ready. The saved selection
  survives review-artifact rotation. Reissue keeps the card in Escalated and
  shows persistent pending feedback until the move request settles, even if
  the operator switches tabs. After a successful response, the board and open
  detail change to Ready together and the Undo action becomes available. A
  refused reissue leaves the current tab in place and reports the refusal.
  Accept with reason records an operator
  override for the completion gate; abort is the destructive alternative.
  When findings, review artifacts,
  and delivery context are absent, the section renders one compact empty line.
  The Runs modal also shows the current operator-owned review-attempt epoch and
  the closed cycle history, including requeue reason, lane crossing, and rotated
  artifact count.
  The Delivery tab treats commits without `supersededByAttempt` or `supersededBySha`
  as the current delivery. A separate history disclosure keeps replaced rounds
  selectable and labels their relationship, for example `Round 1, replaced by round 2`.
  The Code tab shows the [change of the card](tasks.md#the-change-of-a-card-agt-5861)
  against its base and reads coverage, changes and users of a file from the
  last code quality measurement.
  Timeline and steering text is ANSI-sanitised before rendering. Timeline rows
  project each fact once across title, summary, and badges, omit permanent
  defaults and zero counts, and disclose the exact members behind source counts.
  Execution-context rows keep model and thinking level visible without repeating
  the implied CLI. Code Review keeps the last available grade visible with its
  date when it belongs to an older delivery. The task-detail Docs tab presents
  rendered result documents before prompt and raw artifacts, with per-document
  anchors and technical file metadata disclosed from the document details menu.
  Each review row also shows its council reaction, including
  per-finding rulings and the linked follow-up round. Reviews without a reaction
  sidecar expose that audit gap explicitly.
- `frontend/src/app/features/project-cycle-time/`: the Cycle Time rail (Insight
  group). It reads `GET /api/projects/{projectName}/cycle-time?window=7d|30d|all`
  and renders the per-stage aggregates (tasks, median, p90, max), a median
  composition bar, round counts, the integration outcome distribution, the lane
  transition section (backward moves by cause with rework, from x to matrix,
  dwell per lane, tasks with the most backward moves), and a sortable per-task
  drill-down that opens the task and expands its lane change history from
  `GET .../cycle-time/tasks/{taskKey}`. The Activity tab of the card page reads
  the `phases` of the same route (AGT-5866). The task journeys filter by Project,
  Model (each row's `model`, the card's model or null, AGT-5116), Metric, Path
  and Change date. Its Run time section reads
  `GET .../cycle-time/run-time?window=` (share bars for coding runs and
  reviews, hours per day, the check table by host, check duration by host
  load, check time at a load of two per thread or more, groups by host, CLI
  and model, each chart with a table under it) and
  `GET .../cycle-time/run-time/cards?window=` (builds per card by stage, run
  time and waits per completion day, the cycle-time waits, and a per-card
  table whose key opens the card) and
  `GET .../cycle-time/run-time/docs-only?window=&limit=20` (AGT-4771: claim to
  integrated against the 15-minute target, time sinks with the two largest
  tinted, and the accepted documentation-only cards); the
  drill-down rows and the card detail Timeline tab (collapsed "Run time
  breakdown") read `GET .../cycle-time/run-time/tasks/{taskKey}`. The stage
  model, the run-time classifier, the transition taxonomy, and their data
  sources are documented in
  [concepts/cycle-time-stage-model.md](../../concepts/cycle-time-stage-model.md).
- `frontend/src/app/features/improvements/`: the view Improvements of Insights
  (AGT-5423), `#/projects/<project>/improvements`. It reads
  `GET /api/projects/{projectName}/improvements/losses`,
  `GET /api/projects/{projectName}/improvements` and
  `GET /api/projects/{projectName}/improvements/missed-faults` (AGT-5584) once
  when it opens, without polling, and shows where the time goes, the cards in
  work, what helped, and the faults that the tests of a card did not find.
  `app-improvement-way` shows each card in six steps from fault to standard
  (AGT-5598).
  Each request fails and retries on its own. The sidebar item Insights still
  opens Cycle time (`startView` in `studio-nav.model.ts`). See
  [improvements](../../operations/improvements.md#page).
- `frontend/src/app/features/journal/`: the page Journal of the Work group
  (AGT-5599), `#/journal` and `#/journal/<project>`. `JournalStore` reads
  `GET /api/journal` page by page and records the visit; the page and the phone
  page `pages/journal/` each provide their own instance and share
  `app-journal-steps`, `app-journal-thumb` and `app-journal-entry`. The pure
  `journal-text.ts` holds the wording, the addresses of the sources and the split
  at the last visit. An opened check uses `app-result-bars` of
  `features/improvements`. See [the journal](../../operations/journal.md).
- `frontend/src/app/features/flow-health/`: the Flow health view of the project
  Deploy area (tab next to Pipeline, also linked from Pipeline health on Run
  steps). It joins existing read models only: `GET /api/gate-economics` (7 and
  30 days, including the all-projects row), `GET .../cycle-time` (7 and 30
  days), `GET .../pipeline-health`, `GET .../batch-gate/report` and settings,
  `GET /api/system/execution-infrastructure`, and the host registry signal for
  review and coding slots. None of these reads starts a Git process; the
  Git-backed `GET .../batch-gate/state` is deliberately not read. The pure
  derivation in `state/flow-health.derive.ts` produces the grouping, gate and
  review figures, the waits per stage, and the main-brake sentence. Every target
  is named once in `models/flow-health-targets.ts` and printed beside its figure.
- The Environment host list uses Task Server capability snapshots in the networked
  profile. Legacy client identities and the local execution seed belong only to
  the local profile, so an old client name cannot create a second machine row.
- `frontend/src/app/features/project-detail/`: project shell and project-level
  quality, settings, architecture, runtime, drift, and supervisor panels. The
  left rail (`project-shell`) is a collapsible-segment tree
  (Insight / Quality / Context / Config). Its inventory and grouping are
  defined once in `project-shell/project-shell.config.ts`; edit that file, not
  the template, to add or move a rail entry. Below 768 px `project-phone-nav`
  replaces the rail and its splitter (AGT-5489): one button names the current
  page and opens `app-mobile-sheet` with the same groups and pages, always
  expanded, plus the activity feed. A page opens after the sheet has removed its
  history entry (`closeThen`), so one step back returns to the page before.
  Context contains Architecture,
  Project Graph, Wiki, Agent Docs (the AGENTS.md-style instructions agents read
  on their own, key `steering`), and Prompts. Project Graph (`project-graph`)
  consumes the read-only
  `GET /api/projects/{projectName}/graph` catalog and offers a bounded component
  graph plus a complete component list. The catalog retains unavailable managed
  projects instead of omitting them, resolves internal manifest references only,
  and reports independent repository revision / dirty state with snapshot schema,
  generator version, and capture time. It deliberately does not infer a code-call
  graph, runtime behavior, or architecture grade. The prompt-readable companion
  and regeneration command live in
  [architecture/project-map.md](../architecture/project-map.md); each regeneration
  also writes a dated JSON envelope under `architecture/project-map-history/`.
  The Git rail is a read-only, three-pane browser. The refs and stale-branch
  sweep share a resizable left column, the commit graph owns the central scroll
  viewport, and commit selection opens a resizable right inspector before a
  file selection reuses the existing diff view. Both split widths are local
  browser preferences. A `?commit=<sha>` suffix on the Git rail route restores
  the selected commit and scrolls its graph row into view. Graph commits include
  body, committer identity/time, and an attributed run id when task metadata
  carries one; no details action mutates the repository.
  The former Runtime Prompts placeholder rail is intentionally removed. The Wiki / Docs rail
  (`project-detail/components/project-wiki-section/`) renders the physical
  `docs/` folder tree from the project's checkout or configured
  `wikiSourceBranch`. The Wiki header shows the effective branch and commit;
  non-checkout sources are read-only. Checkout sources support real create / move / rename / delete
  operations, and shows a per-doc History panel (model / when / why + git log);
  its endpoints and tree contract are documented in
  [docs/system/contracts/wiki-tree.md](../contracts/wiki-tree.md).
- `frontend/src/app/features/project-detail/components/project-url-preview-tab/`
  owns each online and offline Project URL preview. Its shared context header
  reads repository name, current branch, HEAD, and ahead/behind distance from
  `GET /api/projects/{projectId}/urls/{urlId}/context`. The backend resolves Git
  at the preview command's effective working directory, prefers the branch
  upstream as comparison line, and falls back to the project's integration
  line. The header derives its open-task count and expandable task links from
  the existing Task Server-backed grouped task snapshot, excluding completed
  and archived cards. Readiness and last-start diagnosis remain independent, so
  a failed preview keeps both the source context and its compact failure detail.
  In the networked profile, the registered URL is fetched through Studio's
  preview proxy. Documents receive a CSP sandbox with an opaque origin. The
  rewritten asset paths contain a short lived capability scoped to the project
  URL, so module scripts, root imports, and relative dynamic imports can load
  without a Studio session cookie. Only those capability-bearing asset
  responses allow CORS for `Origin: null`; they never allow credentials. Other
  opaque-origin requests to Studio APIs are rejected before session authentication.
  Preview and readiness HTTP clients share a connection-time destination policy
  in `ProjectUrlProbePolicy.cs`. Each connection resolves DNS once and connects
  only to an IP checked by the shared health address policy. Private networks,
  link-local and metadata endpoints are refused; registering a URL does not
  grant access to them. This transport rule applies in both security profiles.
  Loopback is allowed only for the matching project URL's active process started
  by Studio, with the same start command and a declared loopback origin at the
  configured port (or the registered port when no port is configured). The
  declared health URL can supply that origin for readiness. A manually started
  localhost service therefore fails closed: use the URL's Start action with its
  start rule to let Studio own the process, or open the URL directly on the
  machine serving it. Stopping the process removes its local permission on the
  next request. An unapproved preview returns HTTP 502; networked readiness can
  report `local-only` before making a request, or `offline` when the transport
  refuses a resolved address.
  Automatic upstream redirects, proxies, cookies and connection reuse are
  disabled. Preview redirects within the registered origin and path are
  rewritten through the preview route, where destination checks run again;
  off-origin redirects return HTTP 502. Readiness does not follow redirects.
  The preview forwards only the caller's `Accept` header, never Studio
  authorization, cookies or arbitrary request headers. Normal authenticated
  preview and readiness GETs remain `ProjectRead` and operator T0 `Observe`;
  URL writes remain operator T2 `ExposureChange`. Capability-bearing asset GETs
  still require HTTPS in the networked profile and bypass principal
  authentication for their project URL scope and 30 minute lifetime. The
  operator kill switch does not revoke those capabilities; the destination
  policy and local process permission still apply to each asset request.
- `frontend/src/app/features/project-detail/components/workbench-viewer/` is the
  isolated Dossier host. The List view of the workspace `#/workbenches` and
  project `#/projects/<project>/workbenches` routes uses one ordered projection: decision-pending items sort by open gate count, active items sort
  by latest movement, and discarded and completed history remain separate.
  The compact toolbar keeps search, Created, Review, Area, searchable Tag,
  sort, direction and Reset together. Search filters the visible key, title,
  project, status, and relevance verdict values. Created presets cover the last
  24 hours, 7 days, 30 days, and all dates. The catalogue exposes nullable
  `createdAtUtc` from the first commit adding `workbench.json` through a cached
  repository index, pinned to the published Wiki commit for snapshot sources;
  optional descriptor `createdAt` takes precedence. Missing
  history stays unknown and sorts last in either direction. A review filter
  selects never-reviewed items, reviews older than 30 days, or any verdict.
  Sort orders each lifecycle group by Created, status, last movement, review
  age, project, key, or open decision count. Created defaults to newest first;
  the direction button reverses the selected sort. Duplicate Tag labels show
  a numbered count and id so the compact control selects the intended tag.
  The decision-first projection remains the reset default.
  Filter and sort state use one encoded route-local `dossier` query value and
  separate session entries for the global and each project scope; explicit URL
  state wins when a link is opened.
  Review here on a pending overview card opens the full isolated viewer. The
  decision panel is docked below the document with its own bounded scroll area,
  so confirmation errors and restored drafts remain reachable without clipping.
  Every overview card reads top-down through title, a copyable Dossier-key-first
  metadata row, a labelled linked-card row, a wide summary preview, and a
  right-aligned footer action row. Summary previews use the shared wide prose
  measure, clamp at eight lines, and expand per card without persistence.
  Linked-card dots use the canonical lane tone; their immediate application
  tooltip names the key, title, lane, state, and project, while missing cards
  remain neutral and explicitly identify the deleted-or-unknown reason.
  Explorer project children stay available as quick links. Created, updated,
  decision-recorded, and status-changed events travel over the existing jobs
  hub and converge the Explorer catalogue, both overview scopes, and an open
  viewer without a page reload. The viewer header has no permanent refresh
  control. Its details menu reports the live connection state, connection age,
  and the last successful Dossier read. A disconnected viewer adds a quiet
  as-of line to the header and exposes a manual read fallback only inside that
  menu. Task-reference chips and lane dots share the viewport-positioned
  application tooltip so long titles and merge-status lines wrap without
  clipping in the viewer, lists, and Wiki surfaces. Pulse reuses the same
  catalogue as a thinking inbox. The Explorer projects that catalogue into a first-class Dossiers
  branch rather than exposing the descriptor's physical `operations/` path.
  Current entries are grouped as `Needs a decision` and `Draft and in delivery`;
  documents in the Current and Archived columns stay under a `Current and
  archived` branch. Since AGT-4766 the branch, the list page, its filters and
  the tab are named Documents, and every label of a stored state comes from the
  backend's document lifecycle map (`stateLabel`, `column`): the list groups
  Proposed, In delivery, Draft and Current and archived by `column`, shows the
  kind label, the owner and a `check` badge with `derivedReason` as tooltip
  where `stateCheck` is set, and filters by kind. The viewer header's
  `app-document-state-menu` shows the kind, the state button whose dialog lists
  the kind's `states`, asks for a reason, calls
  `POST /api/projects/{projectName}/workbenches/{id}/state` and shows the last
  three `lifecycleHistory` entries; it replaces the client-side
  `In implementation` chip. `documentColumn()` in `dossier-presentation.ts`
  places a payload without `column` (an older server or a recorded fixture) by
  its system status, the way the server reads a record without a kind. Every
  lifecycle header and leaf uses one compact 32 px tree row: its pattern icon
  aligns with every sibling at that depth, its title receives the flexible
  width, and only a quiet status dot or compact open-decision count trails it.
  Tags stay in the leaf tooltip so they cannot wrap the narrow tree row.
  Catalogue key, complete title, lifecycle state, phase, and freshness stay in
  the viewport-safe shared tooltip instead of a second tree line. The Dossiers
  count is the number of Dossier leaves under the branch, excluding the
  separately promoted Style Guide. Open-decision counts remain on pending
  leaves and reconcile with the list and viewer header after acceptance. A
  decision-pending status or decision-ready phase opens that count; unsaved
  browser selections do not close it. An active Dossier with open decisions
  stays under `Needs a decision` until the recorded decision closes them.
  A rework receipt remains visible after its source card's agent run finishes.
  The viewer projects the run as updated, unchanged, or failed, links the card,
  and restores decision actions even when the agent retained the receipt and
  left the Dossier content unchanged.
  Dossier overview and Explorer lifecycle headers are keyboard-accessible disclosures whose per-project collapsed state persists locally; a newly populated section opens once with its quiet count visible.
  Lifecycle-group counts equal
  their visible leaves and zero counts stay hidden. The catalogue's
  `docs/operations/admin-design-guideline/index.html` entry is promoted once as
  the permanent `Style Guide` project destination and is omitted from the
  nested Dossiers list. This applies the AGT-2607 navigation-citizenship
  direction without introducing a second lifecycle or taxonomy source.
  The lifecycle branch uses one 12 px nesting step for both a group chevron and
  its leaf icons instead of stacking a second full tree indent. At the
  Explorer's narrow width, project and URL names own the remaining row width
  before optional decoration: project activity overlays the avatar, zero totals
  stay absent, hover-only jump actions collapse, gaps and gutters tighten, and
  the project count disappears only at the resize floor. Ellipsis remains the
  last fallback, and the complete name plus current status stays in the shared
  title tooltip.
  An active Dossier is
  the selected leaf in the Explorer rather than making its Dossiers disclosure
  parent current. Opening one expands the owning workspace, project, and
  owning lifecycle group, persists those disclosure choices,
  and scrolls the selected leaf into view. It does not open or close unrelated
  branches. The Explorer-head Collapse all action closes workspace, project,
  Dossiers, lifecycle, and History branches. Settled Dossiers keep the same
  selection semantics but are revealed under History. Repository
  HTML runs only
  in an opaque-origin `srcdoc` iframe with the Dossier CSP. A source-checked
  message boundary maps docs-relative links to the in-app Wiki and opens absolute
  HTTP(S) links in a new tab without exposing host APIs or credentials. An inert
  DOM parse moves artifact nodes into a fixed policy-first wrapper. Studio's
  theme selects the article's inline light and dark CSS rules when the sandboxed
  document loads; switching themes reloads the frame. Dossier
  pages expose a Maximize action, and dirty working-tree
  content is labelled as uncommitted instead of receiving the current HEAD
  revision. Canonical entries expose their stable project reference key as a
  compact copyable mono chip in the viewer header and lifecycle lists; Explorer
  leaf tooltips include the same key. A task's `references.workbenches` entries
  render as linked key chips that open the existing viewer tab. Decision
  mutations use the two-phase decision gate. Unfinished feature preparation
  retains its title, goal, actor, option responses, comments, and operation id
  for the browser session. The details panel shows that retained state and an
  explicit discard action. Request rework opens a form with a free-text
  request field and names the source concept card that runs the revision
  (`revisionCard` on the Dossier document). The form preselects that card's
  current CLI, model and thinking level (`revisionCard.cliType`, `model`,
  `thinkingLevel`), not the browser-wide default; a combined task still starts
  on the browser default (AGT-3838). Choosing another route shows the change
  from and to before confirmation, because the round and every later round on
  the card run on the confirmed route. Confirm records the pending receipt
  (with `request`, `revisionTaskKey`, and `routeChangedFrom` when the route
  changed) and starts or queues an ordinary follow-up round on that card
  through the task continue admission; the receipt shows the route change and
  whether the round started or why it queued. Without a source card the action stays
  disabled with the reason, and confirm writes nothing. After the revision
  lands, the Dossier opens on the owner's recorded selections wherever the
  revised markup still offers them, not on the authored defaults (AGT-3703).
  A decided item
  remains current while its referenced cards are still moving. References are
  derived from the Slice-1 `references.workbenches` index, with descriptor
  `sourceTaskKeys`, `relatedTaskKeys`, and decision receipts retained as
  compatibility bridges. The compact viewer head shows every resolved card as
  a live lane dot. While a decision-pending or decided Workbench has at least
  one implementation card beyond Ready and not every implementation card is
  terminal, it also shows the derived `In implementation` summary marker, and
  the header status reads `In implementation`; otherwise a decided Dossier
  reads `Decided`. Implementation cards are the resolved references plus the
  Dossier's own member cards (`cards`), without the concept card that wrote it
  (`sourceTaskKeys` and `revisionCard`), so a concept card in Human Review
  does not mark the Dossier as in implementation (AGT-3649-D13). This is a
  live read-model marker and does not add a descriptor lifecycle state. The
  review tag and `Record relevance review` action name the operator's
  relevance review; concept-fit reviews of the concept card are a separate
  gate and do not set it. The promotion bar loads the slice plan when it
  renders and states `n of m slices have cards`; a decision label never
  repeats `(recommended)` that the authored option label already carries.
  Once every referenced card is in `6-completed` or `7-archive`, the catalogue
  projects a quiet `Ready to document` suggestion in the viewer header and list
  surfaces. `POST /api/projects/{projectName}/workbenches/{id}/document`
  revalidates that policy and atomically writes the canonical descriptor.
  Schema v1 stores `status=documented`; schema v2 stores
  `lifecycleState=documented` and appends lifecycle history. Documented results
  and discarded `archived` results remain readable in separate history groups.
  The archive decision and documented transition both follow the AGT-2375 rule:
  lifecycle truth lives in `workbench.json`, never in a Wiki classification
  sidecar. Chat pinning is intentionally not mounted.
  An optional descriptor `review` block records the relevance verdict,
  successor keys, server-assigned UTC review time, reviewer, and bounded note;
  missing metadata means never reviewed. The catalogue and detail read models
  expose this block plus a derived `reviewDue` flag. The shared tag appears next
  to lifecycle status in the list and viewer header, opens its application
  tooltip immediately, and keeps successor keys as navigable Dossier-list
  filters. The viewer's `Record review` form writes through
  `PUT /api/projects/{projectName}/workbenches/{id}/review`. That mutation
  preserves lifecycle fields, replaces the current review, appends the review
  to `reviewHistory`, and commits `workbench.json`. Review age becomes due at
  the configurable `Workbenches:ReviewDueDays` threshold (90 by default), or
  when all related cards entered Completed after the recorded review.

  Documents opens Board by default on both overview routes and reads the
  workspace catalogue from `GET /api/workbenches` without `project`. The
  Documents sidebar item opens the workspace route even from a selected project.
  `?view=list` opens List, which passes `project` only on a project route.
  Existing `?dossier=…` links still open List when no explicit view or
  `board` parameter is set. Existing `?board=…` filters still open Board.
  `?view=wiki` lists folders from the accessible projects' Wiki trees and
  links to their existing project Wiki routes. View and filter query values
  can coexist. This uses the existing catalogue and Wiki endpoints.

  Only the Documents page reads the full answer. Counts, reference chips,
  search and decision rows use `?view=index` (`DossierCatalogueService.list`).

  `GET /api/workbenches` returns ordered
  `columns` entries with `id` and `label`, ordered `kinds` with `id`,
  `label`, and `states`, and `unsetKindStates` for documents without a kind.
  Both state lists use the detail route's `state`, `label`, `column`, and
  `columnLabel` fields. Existing overview clients can ignore these fields.
  Decision documents use both `decided` and `assumed` in Current, with
  `decided` still the default for older descriptors. Board cards use the
  catalogue's stored column and count existing card references
  (`documentation.totalCount - documentation.missingCount`), with
  `documentation.terminalCount` as completed. Archived opens expanded and can
  be collapsed. Rows by kind mark unused cells, and a single kind filter uses
  that kind's state labels on column headers. Type chip counts apply search,
  Decisions, Only check and the other chip groups. Choices within a group are
  alternatives. The board saves the Decisions filter as `decisions=1`
  inside the packed `board` query.

  Drops and the card's state button use the viewer's reason form and existing
  `POST /api/projects/{projectName}/workbenches/{id}/state`. The form sends the
  selected state id from the catalogue, a trimmed reason of 1 to 500 characters,
  and `actor: "Operator"`. A group without a state for that kind shows a local
  hint, and a group with several states requires a choice. The route validates
  the descriptor and kind against the current source, rejects stale writes and
  unsupported descriptors, and appends the reason to `lifecycleHistory` on
  change. After a successful response, the board reloads the overview, and a
  refusal keeps the reason available for retry. The shareable view is described
  in [stable view URLs](../contracts/stable-view-urls.md#documents-board).

- `frontend/src/app/features/project-detail/components/project-overview-dashboard/`:
  the operator-first Project Overview composition. It presents project outcomes,
  important runtime entry points, deployment readiness, and work requiring
  attention. It delegates URL status and start-in-place behavior to
  `project-overview-urls/`, and delegates publishing actions to the existing
  `project-publish-panel/` instead of introducing competing state or commands.
- `frontend/src/app/features/project-detail/components/project-deployment-panel/`:
  the first-class Deployment destination. It consumes the same
  `GET /api/projects/{projectName}/deployment/summary` contract as Overview,
  renders repository-derived targets, launches runnable targets as visible CLI
  tasks, and keeps the bounded `deploy-stable` audit trail separate from the
  guided definition editor. The editor collects a repository script and typed,
  operator-labelled parameters, validates them through the deployment compiler,
  and previews the generated operator form before any definition is saved or run.
- `frontend/src/app/features/project-detail/components/code-quality/`:
  **Run > Code quality** reads the latest project measurement at
  `#/projects/<id>/code-quality`. The `view` query selects `metrics` (default),
  `dependencies`, `rules` or `trend`. Metrics keeps the expanded `metric`, filter
  `group` and `topic`. Dependencies selects a `part`. Rules remembers the finding
  `state` and `page`. The viewer's minutes per rule stay in browser storage.
  These comparisons report only. The page reads the [code quality endpoints](../contracts/filesystem.md#code-quality-reads).
- `frontend/src/app/features/project-detail/components/project-test-runs-panel/`:
  The Run sidebar opens **Builds & tests** directly at `#/projects/<id>/builds-tests`. The retired
  `test-quality` and `test-runs` sections open this page. The `view` query
  selects `overview` (default), `tests`, `red`, `impacted-tests` or `coverage`.
  Coverage reads `GET /api/projects/{projectName}/code-quality/coverage` on
  entry. It compares the measured commit with the latest full check, names
  missing suites and shows the server's changed lines only when the comparison
  is available. The footer lists the measured run's `scheduledSuites` in
  execution order. It explains when an older run lacks suite names.
  A `run` opens check detail.
  A `test` id and optional display `name` open the test history. The overview reads summaries first,
  then loads stage times, suites and findings independently. A completed or
  archived repair card with a recorded delivery between the last failure and
  a later pass establishes a real fault. A failure and a pass on the same
  recorded commit establish a flaky test. Other failures remain undecided.
  The recorded cause is independent of this judgment. The existing card
  evidence projection still uses commit-bound test runs. Board cards render the
  same project-run projection as perfect, diff included, diff not included,
  pending, or no assigned run. A missing-evidence block stays absent in Backlog,
  Preparation, Ready, and an active run until an attributed delivery exists; it
  becomes relevant in Post Processing, Human Review, Completed, and Archive.
  Recorded evidence remains visible regardless of lane. The card evidence block
  also renders SHA-linked task-owned Remote Review build-tests grades and
  build/test gate logs supplied by the backend. It names their source and tested
  SHA instead of showing the project-run default when task-owned evidence exists.
- Project Settings owns the project-dedicated execution assignment. The
  execution card selects `local` or a healthy runner identity and persists it
  through the runtime-owned
  `PUT /api/projects/{projectName}/execution-runner` contract. A null runner is
  the local default; a remote identity makes the remote daemon the sole
  auto-pickup owner for that project. Local-profile installations show the
  intrinsic local machine and only remote runners discovered through client or
  capability reports. The assignment and onboarding pickers disable local when
  local coding admission is off, and disable remote identities without a
  confirmed coding role or with an unavailable status. Their option labels
  explain why. Onboarding reads local admission from
  `GET /api/projects/execution-capability`. The guided check calls
  `POST /api/projects/{projectName}/execution-readiness-probe`. The server
  checks the assigned host's delivery preflight for repository access and the
  configured integration branch, then compares the detected `project.yml`
  stack with fresh runner toolchain and coding CLI capabilities. Host readiness
  reflects the coding executor advertisement; the check does not start a task.
  Board cards deliberately show the actual live runner from the fenced run
  lease, not merely this configured target, so assignment and attribution
  cannot be confused. A fresh connected remote lease also drives the card's
  CURRENT running copy. The status bar reads live occupied slots and role-local
  ceilings from the Execution Hosts heartbeat projection, rendering compact
  `remote N/M` and `review N/M` plane utilization with per-host detail in the
  tooltip; a zero plane renders as `remote idle` or `review idle`;
  a disconnected, expired, or recovering location remains an acute orphan
  candidate. These consumers reuse the grouped-board and execution-location
  snapshots and do not add another polling path. The historical target is the
  ordered, immutable route
  defined by [Runner provenance and host handoff](../../concepts/completion-review-and-remote-runner-stability.html#provenance):
  task Overview and run/pipeline detail show actual placement per agent run and
  executed step, preserve A → B → A returns, and label missing legacy data as
  unknown rather than inferring local execution.
- Project Settings starts with an editable **Project basics** section. It owns
  the workspace, display name, short code, project colour, repository URL,
  subfolder in the repository, and default coding CLI/model. The checkout path
  is read-only text and is never sent (AGT-5514). It
  deliberately does not own runtime assignment state. These are the same basic
  groups shown during onboarding. Saving uses one
  `PUT /api/projects/{PROJ-NNN}` request, and clearing an optional value uses
  its explicit `clear*` field rather than an empty value. The adjacent
  execution-assignment card remains the UI owner for the runner and uses its
  dedicated `execution-runner` endpoint. Save feedback must not imply
  local-runner hot reload: changing the display name, repository checkout, or
  working directory requires a backend restart before the already-instantiated
  local runner may pick up work.
- Project basics also shows the observed checkout's lag behind origin. Its
  status request fetches the published branch; a clean, unlocked checkout that
  is behind offers **Sync checkout**, which calls the explicit project checkout
  sync endpoint and reports the resulting state. When no checkout holds the
  integration branch, a clean, unlocked registered checkout offers **Switch
  checkout to {branch}**. The Execution definition reads the local integration
  branch tip, including referenced files, and labels that branch in Settings.
- `frontend/src/app/services/task.service.ts`: task API integration, optimistic
  lane moves, reorder, and rollback.
- Board card context menus offer neighbouring visible manual lanes (container
  focus via `focusVisibleLaneStates` in `board-lane-layout.util`) plus
  Delivered and Archive shortcuts. The target list comes from
  `MANUAL_MOVE_LANES`, ordered by `LANE_PRESENTATIONS`; moves use
  `BoardMutationsService.changeStateFromDetail` for optimistic paint, Undo,
  and refusal rollback. Runner and exception lanes are never menu targets.
- [`frontend/src/app/features/cli/services/cli-catalog.store.ts`](../../../frontend/src/app/features/cli/services/cli-catalog.store.ts): boot-hydrated CLI model
  catalog cache.
- `frontend/src/app/features/orchestrator/state/orchestrator-composer-model.service.ts`:
  model and effort of the canonical coding-agent-chat footer (AGT-5166). It
  shows the open conversation's switch, else the chat model of the member the
  next message goes to, else the allow-list default, and stores a switch with
  its conversation through `POST /api/orchestrator/sessions/chat-model`.
- `frontend/src/app/features/orchestrator/components/orchestrator-artifact-workspace/`:
  the chat's artifacts next to the conversation (AGT-5168). Without artifacts
  the side sheet's chat column renders unchanged; once the project has one,
  the projected conversation and composer move into `<cac-artifact-workspace>`
  beside `<cac-artifact-panel>` (coding-agent-chat 0.10.0; tabs below 700 px)
  without being re-created. The list comes from
  `GET /api/projects/{project}/artifacts` and each artifact's versions, and
  refreshes on every `artifact.version` turn event, from the hub or replayed
  for a turn of this browser. `orchestrator-artifact-frame/` renders a version
  through `buildIsolatedHtmlSrcdoc(html, { elementReferences: true })` in an
  `allow-scripts` frame without same-origin or network; an Alt+click posts
  `agent-studio:isolated-html-element-ref` (`data-ref`, a CSS path of at most
  four steps, a label), and the panel's `insertComment` puts
  `Comment on <label> [<data-ref>] in <name>/v<N>: ` into the composer. The
  turn metadata adapter maps `firstEventAt` and `firstTextAt`, measured from
  `startedAt`, to `firstOutputMs` and `firstTextMs`.
- `frontend/src/app/components/menu/`: text-only menu component.
- `frontend/src/app/components/cli-model-selector/`: shared CLI/model picker.
- `frontend/src/app/components/task-reference-microcard/`: compact, accessible
  task reference control shared by Wiki and coding-agent-chat markdown. The
  host hydrator batches bare registry-key candidates and owns task-tab
  navigation; code blocks and unknown shortcodes remain plain text.
- `frontend/src/app/components/dossier-reference-chip/`: the Dossier sibling of
  that control (AGT-2812). `services/dossier-reference.util.ts` is the single
  resolver for the three ways a Dossier is named - the reference key
  (`AGT-W54`), the Dossier folder or its HTML entry point, and the folder's
  `workbench.json` - against the catalogue cached by
  `services/dossier-catalogue.service.ts`. `services/dossier-reference-hydrator.service.ts`
  applies it to every rendered document surface (Result view, review documents,
  task prompt, activity, Wiki page bodies); the chip opens the Dossier view, not
  the raw file, and keeps the entry point as a secondary "open source" action.
  A surface outside `<cac-markdown>` opts in with
  `data-dossier-reference-scope="<project name>"`, which also hints which
  project a repo-relative path belongs to. Unresolved paths stay plain text.
- `frontend/src/app/features/polling/`: bounded polling services for detail
  panes and runtime data.
- `frontend/src/app/features/shell/components/workspace-overlays/` owns
  Workspace settings and the page routes for Users, Installation and
  Instructions. `#/workspace/settings` opens Models and CLIs. The Quota and
  Guardrails tab at `#/workspace/settings/guardrails` shows provider windows,
  usage caps and pacing. `#/workspace/settings/notifications` links to the
  Operator feed. The remaining groups are Review and Automation, Security and
  T2, and Appearance and Shortcuts. Existing
  section URLs, including `#/workspace/settings/caps` for the full CLI
  Management panel, continue to open their original content.
  `#/installation` opens the installation overview. Its First-run checklist
  opens at `#/installation/setup`, where
  `WorkspaceOverlaysService` forwards `#/workspace/settings/first-run`.
  The former Access and Prompts routes still forward to `#/users` and
  `#/instructions?project=<slug>` with their query state preserved.
- The Access destination, the Users page at `#/users` (formerly `#/workspace/settings/access`, which forwards)
  (`frontend/src/app/features/access/`) is the one Access area. It shows users
  with their role bindings, groups, service accounts (API tokens included, as
  service accounts with one `api.` token), role bindings per scope, runner
  enrollments, and enrolled runners from `GET /api/auth/iam`,
  `/api/auth/runner-enrollments`, and `/api/auth/runners`. It invites through
  the existing `POST /api/auth/invitations` with one initial binding, clears
  the previous one-use link as soon as another invite is submitted, and names
  the pending invitee and role until that request settles. It resets
  passwords, disables users with a `{ disabled }` PUT that leaves bindings
  alone, shows a service-account token or enrollment code once, and reloads
  after every change. Expiry math reads the injectable `ACCESS_CLOCK`. Its
  Standing grants panel reads `GET /api/auth/iam/operator-catalogue` and
  `GET /api/auth/iam/standing-grants`, and issues, renews, and revokes through
  `POST /api/auth/iam/standing-grants`, `.../{id}/renew`, and
  `.../{id}/revoke` (security model SM-4), stepping up before an issue or
  renewal. Its Confirmation levels section (AGT-4748) reads
  `GET /api/auth/iam/operator-confirmation-levels`, keeps changed switches as
  a draft, and saves them with one second factor through one bulk
  `PUT /api/auth/iam/operator-confirmation-levels`; `?section=confirmation-levels`
  opens the page there. Its Waiting requests panel reads
  `GET /api/auth/iam/operator-approvals` and decides through
  `.../{id}/approve` and `.../{id}/reject` (security model SM-5), or several
  selected requests through `.../decide`; a request at `second-factor` asks
  for the factor when the Owner confirms or denies it, and one verification
  covers the whole selection. `ApprovalExplanationComponent` shows the
  server's plain texts first and the request below "Show the request";
  `ApprovalDecisionComponent` adds the decision and is what the Decision Desk
  and its receipts mount, so an Owner decides there in place. The phone page
  shows the same texts with its own kit (AGT-5467). A `?approval=<id>` query, the target of the push
  link, puts that request in focus. The API tokens section creates a token
  through `POST /api/auth/api-tokens`, explains each role in one line, and
  shows the secret once with a studio-op setup line that reads the token from
  standard input. The rights model is described in
  [docs/operations/security/overview.md](../../operations/security/overview.md).
  Since AGT-4029 the page is the pilot of the UI standard: an outline with
  counts, one section per kind of principal (People, Groups, Service accounts,
  API tokens, Runners, Role bindings by scope), each a `<app-data-grid>` with
  the same column roles, and one detail panel (`<app-detail-layout>`) for the
  selected row or the form that creates an entry. `AccessSelectionService`,
  provided by the page, holds that one selection and the destructive action
  whose in-place confirmation is open. Bindings and tokens are shown in the
  detail, a new secret in `<app-secret-reveal>`, and every destructive action
  through `<app-inline-confirm>`. The patterns and the shared components are
  recorded in
  [docs/system/ui-standard/access-page-pilot.md](../ui-standard/access-page-pilot.md).
- The Retention destination at `#/workspace/settings/retention` owns the
  versioned workspace rule table, dry-run and explicit apply reports, run
  history, and a pointer to the Task Server backup controls. Project Settings mounts the same rule
  table for sparse overrides. Archived task detail remains navigable from the
  board, global search, and dossier history, then renders the cold manifest and
  hot Markdown excerpts in Docs with one restore action. All retention traffic
  uses `/api/v1/management/retention`. Installation backup commands live under
  Settings > Task Server, with backup state on each project's Operations page.
- The Environment destination at `#/workspace/settings/environment` (old
  `execution-hosts` and `remote-hosts` routes redirect here) persists a per-user
  Hosts, Topology, Installation, or History view. Hosts opens with a grouped
  attention row when current issues exist. Its cause count equals the visible
  cause rows; repeated role failures group by capability and error code. The
  machine list keeps one fixed-height row per machine with nested role and gate
  worker rows, sorted with attention first. Selecting a machine or role opens a
  flat detail pane with facts, local and relative contact time, and independent
  identity, connection, capabilities, capacity, project access, work, and load
  disclosures. The same pane carries setup, link, capacity, provider sign-in,
  drain, and lifecycle controls. Fresh runner telemetry places claim load gate
  status beside slot counts. The detail pane's Slots, Capacity, and Host work
  read one slot count, the role daemons' telemetry; board leases are only the
  comparison source. A closed gate is one attention cause, tags its machine
  row "Not claiming", and the footer runner entry names how many hosts are not
  claiming and opens the longest-closed one (`?host=`). The Environment flow
  shows the same status, and a Ready card routed to that runner shows a pickup
  hold while its gate is closed. The summary buckets (reporting, degraded,
  draining, offline, retired) follow the status label each machine row shows;
  "not enrolled" counts the rows tagged "Not enrolled".
  Retired roles remain behind the Show retired
  filter. The cards graded by a build that is not Stable stand below the hosts
  as one folded line with their count; opened, it lists only cards that are not
  accepted or archived, 20 at a time. A `?host=` link with
  `section=credentials`, `view=telemetry`, `link` or `capability` unfolds that
  section of the host and scrolls it into view.
  At narrow widths selection replaces the list and a Back control returns
  to it. The Topology view keeps Task Server as the hub, labels connection health
  in text as well as line style, and opens a selected machine in Hosts. The
  Installation view owns checkpoints and infrastructure facts; the Task Server
  observation is labelled as seen from the browser. History shows settled AI
  Operator interventions, claim stops and resumes with load and duration
  (`GET /api/v1/management/claim-gate-events`, the Task Server's
  `runner.claim-load-gate.*` audit), and provider refusals without
  current-warning tint.
  Runner roles and the read-only management environment snapshot remain the
  underlying data sources. Unreported health, repository access, and placement
  display as unknown. Review roles require read access and provider
  authentication; coding roles require task-branch push capability. Release
  drift stays paired with the release reported for the same runner generation.
- The System prompts destination is the prompt registry and observability
  surface. Its overview groups runtime-step, orchestrator, drift, and framing
  templates, explains application and project pipeline override precedence, and
  provides a sortable activity table. `RuntimePromptService.Render` appends one
  row per use to `<TaskRepository>/logs/prompt-calls.jsonl` with the effective
  content hash, estimated rendered-input tokens, timestamp, and any available
  project, step, and model context. The API aggregates total and seven-day
  calls, last call, a 14-day series, current and historical versions, and
  historical theoretical input cost through `TokenPricing`. Unknown models
  remain explicitly unpriced. Review actions check the static usage catalogue,
  repository references, and project pipeline overrides, then persist
  `prompts/runtime/<name>.md.meta.json`.
  The durable source, precedence, companion, telemetry, and cost rules are
  defined by the
  [runtime prompt registry contract](../contracts/runtime-prompts.md).
  Result-quality benchmarking by prompt version is deliberately vNext. The
  versioned call ledger is its data foundation, but this surface does not claim
  that call volume or cost measures outcome quality.
- `frontend/src/app/features/shell/components/onboard-project-dialog/`: the
  project onboarding workflow (AGT-5514). It asks for name, short code,
  workspace and repository, and keeps every other field in the shared closed
  section `components/more-options`, whose closed line shows the current values.
  The section opens by itself, with the focus on the field, only when one of its
  values is missing or wrong. `onboard-repository-input` offers the repositories
  the GitHub App reaches, a typed URL, a new repository and, on the local
  profile only, a folder on this computer. After `POST /api/projects` the same
  dialog shows the steps from `OnboardProjectRunService`: project created,
  repository copied (read from `ServerCheckoutStore`), runner ready. It opens
  from a workspace's "Add project" action in Workspace settings > Workspaces (or
  the first-run checklist) with that workspace preselected, and the new project
  appears immediately in the portfolio and the Workspaces list. Errors stay
  visible without discarding the values already entered.

## Project Overview Contract

The default `#/projects/<project-id>` rail is an operator dashboard. It answers what
was delivered, what changed, what is reachable, and what deserves attention.
Machine configuration does not belong in this view. Watch path, working
directory, repository path, CLI readiness and status, clean-context settings,
and project sessions remain in Project Settings.
Builds & tests owns the project history of full checks and failed tests.

The dashboard is a projection over existing domain truths:

| Dashboard block | Read model or capability | Detail owner |
|---|---|---|
| Delivered work | `GET /api/projects/{projectName}/throughput`, including archived task history and exact rolling 24-hour and 7-day windows | Board and task history |
| Token use | `GET /api/projects/{projectName}/token-usage/summary`, including rolling 24-hour and 7-day totals | Token Usage rail |
| Project URLs | Embedded project URLs from `GET /api/workspaces`; command-working-directory Git identity from `GET .../context`; Task Server-backed open-card links; host-side readiness probes; per-embed URL/start settings; and owned process start, snapshot, output, and stop through `POST .../start` plus `GET/DELETE .../process` | Project URL embed, Project URLs rail, registry, and grouped task snapshot |
| Deployment readiness | `GET /api/projects/{projectName}/deployment/summary`, the shared DEP-1 read model for the last stable deployment and current pending commit delta | Deployment domain |
| Wiki activity | Initial `GET /api/projects/{projectName}/wiki/pulse?feedLimit=6`, then a visible-only conditional poll of `GET /api/projects/{projectName}/wiki/recent?limit=6` | Wiki rail |
| Planning work | Active planning-mode tasks from the current board snapshot | Task detail and Board |
| Visual evidence | `GET /api/projects/{projectName}/visual-evidence`, with append-only review receipts shared with task detail | Existing Visual Evidence detail surface |
| Publishing | Publish targets from `GET /api/projects/{projectName}/snapshot`, rendered by the existing publish panel | Publishing panel |

The Overview limits URL, Wiki, planning-task, and commit lists to compact
previews and links to the owning detail surface. Each data request fails
independently so one unavailable source does not blank the dashboard. Numeric
metrics use tabular figures.

Overview and Deployment both use the DEP-1 summary contract; neither parses
deployment history in the frontend. Runnable targets default to the latest
successful test run and carry its id, exact commit, and Head distance into the
durable visible deployment task. Selecting Head is an explicit exception that
requires an operator reason. Publishing controls remain owned by the existing
publishing surface.

The Overview owns a compact Visual Evidence review queue over delivered task
screenshots. Acknowledgements reuse the append-only review-evidence log, so the
Overview and task detail share one durable unseen/reviewed truth. The queue
preserves task and artifact provenance, keeps reviewed receipts from becoming
unseen again, and renders missing reviewed artifacts as no longer actionable.

## Lane presentation: one name, one tone, one source

A lane is *named* and *tinted* in exactly one place:
[`frontend/src/app/models/lane-presentation.ts`](../../../frontend/src/app/models/lane-presentation.ts).
It maps every `TaskState` (plus the virtual `2-ready-intake` sub-lane and the
legacy `4-review` / `1b-needs-human-review` keys) to:

| Field | Purpose | Example (`5-human-review`) |
|---|---|---|
| `name` | The one display name, on every surface | `Human review` |
| `sentence` | Prose form for role copy, help text, verdict detail | `Waiting for a human decision.` |
| `tone` | Tone key resolving to `--studio-lane-<tone>-{fg,bg,border}` | `human-review` |
| `icon` | Name of the line icon that `app-icon` draws in board headers and settings lists | `eye` |
| `docTopic` | Lane-guide concept doc behind the info button | `lane-5-human-review` |

Rules:

- **No component, template, or utility keeps its own lane string.** Import
  `laneName()` / `laneSentence()` / `laneIcon()` / `laneTone()`. The board
  headers, detail header chip, Overview and Description lane pills, Result tab
  header, verdict signals, decision badge, task-status card, Explorer lane
  counters, cycle-time matrix, project workflow section, and lane pickers all
  read from this module.
- **A lane has exactly one tone.** Bind `[attr.data-lane-tone]="laneTone(state)"`
  and `@include lane-tone.vars;` from
  [`frontend/src/styles/_lane-tone.scss`](../../../frontend/src/styles/_lane-tone.scss);
  never hand-roll a per-lane colour rule. The hue is still declared once per
  theme in the `--lane-*` palette in `_tokens-semantic.scss`; the
  `--studio-lane-*` triplets derive the soft fill and border from it, so the
  themes cannot drift apart in mix strength. R1 still applies: encode the lane
  via text, dot, or background tint, never a left accent bar.
- **There is deliberately no second "short name" field.** A short name is what
  caused the reported defect (AGT-2715): the header chip said "Review" while
  the Result tab said "Human review lane", a badge normaliser rewrote that to
  "Human review", and the workflow section said "Awaiting human review." One
  lane, one word.
- **Unknown lane keys degrade readably.** A backend-first lane renders as words
  derived from its slug (`9-something-new` → "Something new") with the neutral
  `unknown` tone, rather than leaking a raw key into the UI.

Enforced by `npm run lint:structure` →
[`frontend/scripts/check-lane-strings.mjs`](../../../frontend/scripts/check-lane-strings.mjs),
which fails on a string literal equal to a canonical lane name or role
sentence, and on any retired wording ("Human review lane", "Awaiting human
review", "Human Review", "Human Ready", "Auto Review"). Genuine non-lane uses
of the same word (a CLI readiness flag reading "Ready", an "Archive" button
verb) live in `scripts/lane-string-allowlist.json` with a stated reason.

Regression coverage: `src/app/models/lane-presentation.spec.ts` (catalogue
completeness, name and tone uniqueness, alias and unknown-key behaviour),
`.../overview-pane/lane-wording-agrees.spec.ts` (lane signal → verdict → badge
→ tooltip all read one word), and
`e2e/task-detail/lane-presentation-one-source.spec.ts` (board column, detail
header chip, and Result header agree on word and resolved colour, both themes).

> Naming history: an earlier task dropped the "Human Ready" / "Auto Review"
> naming *scheme*, which left `5-human-review` reading "Review" on the board
> only. AGT-2715 supersedes that for this lane — every surface now reads
> "Human review". `e2e/board/lane-rename-no-human-prefix.spec.ts` still guards
> the retired scheme.

## Invariants

- Angular components are standalone. Do not introduce NgModules.
- A lane's name and tone come from `models/lane-presentation.ts` only; see the
  Lane presentation section above.
- State should use Angular signals and existing stores before new state
  mechanisms.
- Durable user-owned frontend mutations are optimistic by default: snapshot,
  local signal update, fire request, rollback plus toast on error.
- Destructive operations and runner side effects stay spinner-backed rather than
  optimistic.
- Menus are text-only. Do not add leading icons to menu rows.
- A burst of automatic escalations is grouped by cause, not shown as one row
  per card (AGT-3585). The Escalated lane and Activity across projects both
  group through `models/cause-burst.ts`: items with one cause whose times lie
  at most 15 minutes apart form one burst, and every item lands in exactly one
  group, so group counts add up (R3). Bulk actions come only from
  `features/board/state/bulk-lane-actions.ts`. They are plain moves that are
  valid for every member (today: Continue (reissue) and Resolve manually from
  Escalated), always confirm with the card list, and run as one server-side
  batch move.
- Before adding visual variants, check the style guide and update it if a new
  pattern is truly needed.
- Use stable `data-testid` hooks for Playwright selectors.
- Workspace-level CLI administration is not a separate sheet. Model and
  environment management, completion contracts, sessions, usage caps, and
  token spend belong to Workspace Settings under CLI Management.
- The Orchestrator uses the standard `<cac-chat>` footer model control. It
  reads the backend chat model allow-list
  (`GET /api/runner/orchestrator-chat/model-allow-list`, CH-10) and offers the
  listed models of each CLI with the listed efforts, using the live CLI
  catalogue for labels and reasoning ladders. It starts each conversation on
  the addressed member's chat model (the recipient preview's `chatModel`), or
  the list default for the Studio chat. A choice in the picker switches the
  open conversation only and is stored with it; the line under the composer
  (`orch-chat-model-source`) names the model, effort and source ("Quinn's chat
  model", "default chat model" or "switched for this conversation") and offers
  "Use Quinn's model" to clear the switch. A message carries `cliType`,
  `model` and `thinkingLevel` only while its conversation is switched; without
  them the backend resolves the member's model (AGT-5166). Its CLI row still lists the complete
  Studio CLI vocabulary; a CLI that is not on the list is disabled with the
  reason "Not on the chat model allow-list" so it is not mistaken for a quota
  or installation detection failure. A turn whose executed model differs from
  its configured model shows both in its model label. Do not replace it with a
  routing-only badge, reduced host list, or Orchestrator-only picker.
- The Orchestrator composer is at most three rows - context chips when present,
  the textarea, and the footer - with no toolbar row, no breadcrumb, no image
  upload, and no host-owned context picker row above `<cac-chat>`; context
  chips and the add affordance belong to the library (`contextAttachments`,
  coding-agent-chat 0.4.1) and the source picker is popover-only.
- The sidebar Chat item opens `#/chat`. The workspace shows the active and
  archived groups from `OrchestratorChatSessionsStore` and embeds the existing
  orchestrator conversation for the selected context. It lists project, card,
  and Dossier sessions and excludes unused onboarding seeds. The Drafts tab
  has an empty state while saved chat drafts have no session API. Explicit
  contextual chat controls can dock a conversation for the current view.
  Navigating away or reloading closes the dock. Its preferred width is saved.
  The card page is the exception: from 1000 px the chat is open by default
  beside the tabs, with a saved width of its own. Once the person closes it
  there, it stays closed on other tabs, other cards and after a reload of this
  browser until they open it again. See
  [The chat beside a card](../../concepts/orchestrator-chat.md#the-chat-beside-a-card-agt-5860).
- Overview's Chat sessions page (`#/chats`) retains the Active, Recent, and
  collapsed Archived groups, archive and restore actions, and the ability
  to open a session in the project chat dock. `#/chat-history` redirects to
  `#/chats`. Both surfaces use the Task Server session inventory and refresh
  from TaskHub hints and a bounded poll.
- Project Overview remains operator-first. Do not add watch paths, repository
  paths, working directories, CLI health, clean-context controls, or session
  administration back to the Overview; those facts belong to Project Settings.
- Backlog Triage is not a project navigation surface. Do not add a project
  Backlog tab, Explorer entry, activity-bar entry, or project-scoped board
  filter coupling. Persisted legacy `backlog` studio tabs are discarded during
  tab-state restoration. This does not affect the Board's `0-backlog` lane,
  which remains the lifecycle landing lane for new tasks.

## Appearance

Appearance offers Light, Dark and System. System resolves the current operating
system colour scheme and updates when that preference changes; the titlebar
quick toggle selects an explicit Light or Dark preference.

## Credential inventory (AGT-3170)

Settings → Credentials reads the Task Server's metadata-only
`GET /api/v1/management/credential-inventory` projection. It combines host
credential observations with service principals, pending enrolment codes and
human accounts. Filters cover host, kind and state. The board and Activity feed
show current expiry and missing-access alerts from the same projection; an
Execution Host row shows its own alert count. The per-host Credentials section
still owns provider login renewal. No secret value or verifier is returned.
The local and public demo profiles have no Task Server inventory route, so the
client skips that request and labels the inventory as requiring a Task Server.

The requirement policy uses registered project integration and release refs for
control-host write access, and active private review subjects for per-host
repository read access. A fresh `review:repository-read` capability is the
proof for the latter. Gate hosts require no repository credential. Review and
gate hosts holding an observed write grant are flagged. Dossier D1 and D4 use
the recorded option A: host custody with central metadata and 14/7/1-day
warnings.

## Verification

- Vitest workers share a module cache (`isolate: false`). Shared test data
  belongs in helpers under the feature's `testing/` directory, never in an
  imported `.spec.ts` file. Importing a spec can register its tests in another
  suite and leave its own collection empty. The access account, detail and
  bindings specs share `access-account-fixtures.ts` without importing a suite.
- Visual or behavioral changes require relevant Playwright specs. Add or extend
  a spec when none covers the changed behavior.
- Capture screenshots for review-relevant states and persist them in the task
  `results/` folder when they must survive test cleanup.
- UI performance regressions are measured in the browser using the helpers in
  `frontend/e2e/helpers/timing.ts`.
- Pure frontend refactors still need component or unit tests when they move
  state, inputs, outputs, or service contracts.
- The focused component contract for Project Overview is
  `frontend/src/app/features/project-detail/components/project-overview-dashboard/project-overview-dashboard.spec.ts`.
  Compact URL status, start gating, and project-switch safety are covered by
  `frontend/src/app/features/project-detail/components/project-overview-urls/project-overview-urls.spec.ts`.
  Its production dashboard navigation, URL start reuse, partial read models,
  both themes, overflow guard, and review screenshots are covered by
  `frontend/e2e/project/project-overview-dashboard.spec.ts`. The interactive
  design contract is covered separately by
  `frontend/e2e/mockups/project-overview-dashboard-mockup.spec.ts`.

## Develop isolation visibility (RT-7)

The global develop indicator reads `/api/develop-states` and uses the shared
status indicator. A line-stop reason is the only error state. Running uses the
running tone; green with quarantines uses the quiet warning tone and count.
Its keyboard-accessible tooltip lists each test, kind and UTC end time.
Project Operations owns the Isolated tests panel, reading
`/api/projects/{name}/test-quarantines` independently of application telemetry.
It refreshes every 30 seconds, excludes expired or lifted entries, and shows
held areas, report-only entries, owning card links and time remaining. Empty,
loading and retryable error states remain local to the panel.
Needs you renders policy-provided `ownerOptions` with the recommendation marked;
the existing repair-card action owns the next step. There are no client triage rules.
An Owner sees **End hold** on held rows (AGT-5708). Its form names the test, the
repair card with its lane and the cards that wait for the hold, and requires a
reason of up to 280 characters for the existing `lift` route. That route asks for
no second factor. A refusal stays in the form. Other members see no action.

## Team page (AGT-5417)

The Team page (`#/workspace/team`) has three tabs. **Work** is the
start (AGT-5418, next section). **People** (`?tab=people`) shows the
chart, the member list, the departments, the team changes and the hiring flow.
**Manage** (`?tab=manage`, `app-team-manage`) lists the settings in four groups:
permission, members and roles, regular reviews, and budget. A row names the
setting, says in one sentence what it does, and opens a page or runs an action.
The rows for the installation team, assignments and monthly reviews and the
Edit and Evaluate buttons are for the Owner. The pages for Agent roles,
templates and skills lead back to Manage, all others to People. When the
server asks for a second factor on Renew or Stop, the code field opens in that
row and the action runs after the verification.

When members stand still, **People** shows the sentences of the Needs you item
above the chart, with the same button or link (`app-team-standstill`, AGT-5391).
A tile and a list row then say "Permission ended" or "Sessions fail" instead of
"Active" or "Shadow"; an ended permission wins when both apply. The rules are in
[Team stands still](tasks.md#team-stands-still-agt-5391). In the session list of
a member, waiting sessions in a row with the same reason are one line: "No
session since 23 December: The permission of this member has ended.".

A member is overdue when its latest report is older than its report period;
before the first report the period starts with `activatedAt`. Paused, inactive
and retired members are never overdue. A member that never ran shows
`plannedModel` from its profile with the word "planned".

The **chart** (`app-team-roster`, AGT-5458) orders its rows by the distance to
the Owner along `reports-to`. A row is named "Reports to <name>", or "Level 3"
when its members have different managers. Members whose reporting line does not
end at the Owner stand in the row "Not linked to the Owner", members without a
`reports-to` relation in the last row "No reporting line". A reader who cannot
load the team definition sees one row "Members". A row that does not fit into
one line stands in a frame, and one line leads to the frame; it names each
manager above their reports when there are several. Lines are drawn only in the
space between two rows (`team-roster.lines.ts`). A relation of the selected
member that would cross a card is not drawn; it stands in the member panel. On
a phone there are no lines and the cards take the full width. All cards have
one size. The project stands on a card only when the members work for
different projects; model and version stand in the member panel and the list.
The round frame of a member (`member-picture/`, also on the tab Work) shows the
[picture of the team file](../contracts/team-definition.md#look-and-voice), and
the monogram without one or when it does not load.

### Tab Work (AGT-5418)

`app-team-work` reads `GET /api/workspaces/{id}/team-members/brief?view=work`
([fields](../../operations/operator-api.md#read-how-the-team-works)) and shows
four blocks, each its own component below `team-work/`: the state, the goals,
what the team did, and what runs now and next. It only reads and shows; links
lead to the pages that change something. `work-sentence.ts` builds the state
sentence and the notice as pure functions. When the team stands still, or its
permission ends within 24 hours, the state becomes a notice. Its renewal is the
action of Manage with the same second factor; a person who may not renew sees
the notice without the button. **Partly working** counts the members that can
work.

The tab reads again when the hub announces changed work, when the connection
comes back, after an action on the page and every 60 seconds while the page is
visible, because no hub event names a member session. A failed refresh keeps
the last answer and says from when it is. The wire types of the brief live in
`domain/team/team-brief.ts` and are shared with the phone.

## Line guardian weekly review (RT-9)

**Limits** in the Manage tab opens the project-scoped Line guardian team member section. It shows the six
Dossier criteria in table order, applied and guardian values, normalized scores,
editable Owner weights, targets, half-open UTC windows and provenance. The
latest completed UTC week is the default; a Monday date selects another week.
Shadow disagreements retain pending outcomes and later evidence. The Owner can
switch the project live beside the shadow-week numbers after one week, or return
to shadow. The weekly JSON download uses `guardian-v1`. Missing measurements
remain unavailable and prevent a weighted value when their weight is positive.
The focused `guardian review` cases in `e2e/persona-team/team-page.spec.ts` cover
weights, authority, download and screenshots at 1280 and 390 px in both themes.
