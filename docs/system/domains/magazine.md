# Magazine

The magazine holds the summaries that agents keep up to date inside the
Studio, such as the orchestrator's decision notes ("29 cards wait for you:
24 can be accepted, 4 need your decision, 1 gets rework"). There is one
magazine for the installation, one per workspace, and one per project
(MAG-1, AGT-3714). MAG-2 builds the views on this store and API. PT-8
(AGT-3601) composes immutable workspace issues from team member items and cites
workspace article revisions.

Installation and workspace daily and weekly issues open with **Team changes**
(titled "Changes and effects" since AGT-4976; each entry carries the measured
effect of its change, and a change whose effect window closed in the period
gets an entry of kind `effect`, see [change effects](../contracts/change-effects.md)).
The section gives each completed hire, retirement and team publication in the
edition's reporting window its own entry with the weekly USD change and a link
to the underlying decision. Installation issues cite these decisions with the
`decision` source kind. Workspace issue JSON exposes the entries as
`teamChanges`, and the workspace HTML export renders them above the lead.

PT-11 adds a monthly team review to the first weekly issue of each month.
Its immutable snapshot covers the previous calendar month per team member, with
importance-weighted accepted value per 100,000 tokens, cost per accepted
finding, noise, Owner rating counts, linked misses and rule-based suggestions.
The issue keeps team member and role separate, so several team members can share a
role. Suggestions require an Owner decision; publication never retires a team member.

Code: `backend/Features/Magazine/`. CLI: `studio-op magazine publish`
([studio-op](../../operations/setup/studio-op.md#magazine)).

## Model

An article belongs to exactly one scope: `installation`, `workspace:<id>`
(a `WorkspaceRegistry` id) or `project:<id>` (a project id; a short code
resolves to the id). Its slug, 1 to 80 characters of `a-z`, `0-9` and inner
hyphens, is unique within the scope. A publisher refreshes the same slug
instead of creating a new article.

| Field | Meaning |
|---|---|
| `title` | One line, at most 200 characters. |
| `summary` | One short paragraph, at most 600 characters, no blank line. |
| `body` | Markdown text, at most 256 KiB in UTF-8 (`magazine-body-too-large`, 413). |
| `kind` | `digest`, `decision-brief`, `report` or `note`. |
| `author`, `authors` | The principal of a revision, set by Studio from the authenticated caller, an optional team member name, team member id and role id. `authors` lists every distinct author. Old articles without ids remain readable. The orchestrator may publish with a team member name and no role id until team member records exist. |
| `sources` | Up to 100 `{ kind, ref }` entries with kind `card`, `dossier`, `batch` or `decision`. |
| `items` | Up to eight scored editorial findings, stored with each revision. |
| `dailyContributions` | Optional workspace-public evidence for the daily lead, stored with the revision. |
| `leadImportance` | The highest item importance in the revision shown, or `null` if the revision has no items. The list shows the current revision's score. |
| `createdAt`, `updatedAt`, `revision` | `updatedAt` and `revision` change with every content update. |
| `pinned`, `archivedAt` | Flags. Changing them appends no revision and leaves `updatedAt` alone. |

A `decision` source uses the [installation decision ID](../contracts/decision-records.md)
as its `ref`. The Studio CLI accepts `decision:DEC-AGT-17` in source frontmatter.
Article reads preserve the citation and the viewer resolves it with the
reader's decision-record permissions. When visible, the source displays the
short form with a link to the decision.

Every upsert appends a revision, and every earlier revision stays readable.
A title, summary, or body holding a credential-shaped value is refused
(`magazine-credential-in-content`) rather than masked.

Each editorial finding has `id`, `headline`, `importance`, `howDerived`,
`evidence`, `proposal` and `needsOwner`. The article keeps the editor's
integer importance (0 to 100), rationale and boolean Owner flag. PT-4
continues to compute importance for scheduled team member items.

- IDs are unique within an article, case-sensitive, and at most 80 characters
  with no whitespace or control characters. Findings are stored in descending
  importance, with IDs compared ordinally to break ties.
- An optional `origin` (same limits as an ID) names a shared source of the
  finding, such as a team member item id; a weekly issue counts one origin once.
- Headlines hold up to 200 characters. The rationale and proposal each hold
  up to 2,000 characters. Text fields contain nonblank text without NUL
  characters. Limits count UTF-16 code units.
- Evidence is an array of up to 16 text entries of at most 1,000 characters
  each. Studio renders them as text and can resolve a standalone citation to a
  Studio source. Evidence entries never open files or fetch URLs.
- `MagazineEditorialItems.ValidateAndOrder` validates the typed array for
  Magazine writes and report delivery readers. The item model requires an
  integer JSON token for `importance` and a JSON boolean for `needsOwner`.

## Store

Articles live in the server data store, not in workspace commits:

```text
<TaskRepository>/.magazine/<scope folder>/<slug>/article.json          head: current revision, flags
<TaskRepository>/.magazine/<scope folder>/<slug>/revisions/000003.json  one immutable revision
```

The scope folder is `installation`, `workspace-<id>` or `project-<id>`.
Each upsert first writes the next revision file and then swaps the head,
both through `IAtomicJsonFileWriter`, under one store lock that also checks
the expected revision. A crash between the two writes leaves an
unreferenced revision file, and the next upsert overwrites it. A revision
the head has referenced is never rewritten. That makes
`scope/slug@revision` a stable citation for an issue.

`.magazine/` is server state, handled like `.security/`
(`MagazineStorePathPolicy`):

- It is in the workspace `.gitignore` and `info/exclude`.
- The tracked sweep skips it.
- Runtime retention, which prunes `.runtime/`, leaves it alone.
- Backups include it with the rest of the workspace.

The store is not proxied to a standalone Task Server.

## API

| Route | Permission | Answer |
|---|---|---|
| `GET /api/magazine?scope=<scope>[&includeArchived=true]` | `magazine.read` | `{ scope, articles }`, with `leadImportance` and without bodies or items, pinned first, then newest `updatedAt`. Archived articles only with `includeArchived`. |
| `GET /api/magazine/{scope}/{slug}[?revision=n]` | `magazine.read` | The article with `body`, `bodyFormat: "markdown"`, `items`, `leadImportance`, `revision` (the one shown) and `currentRevision`. `ETag` is the current revision. |
| `GET /api/magazine/{scope}/{slug}/history` | `magazine.read` | `{ scope, slug, currentRevision, revisions }`, newest first, without bodies. |
| `GET /api/magazine/installation/{slug}/issue-evidence[?revision=n]` | Installation `magazine.read` and an authenticated human Owner with a full session | Structured snapshot for a committed [installation issue revision](#installation-issue-evidence-gp-6). |
| `PUT /api/magazine/{scope}/{slug}` | `magazine.write` | Upsert. The body is `{ title, summary, body, kind, teamMember?, teamMemberId?, roleId?, sources?, items?, dailyContributions? }`. 201 on create, 200 on update. |
| `POST /api/magazine/owner-notifications` | `magazine.read` and an authenticated Owner | Synchronize a browser with a batch of up to five in-app notices. The body is `{ clientId, displayed?, dismissed? }`. The response is `{ notices: [{ eventId, scope, slug, revision, title }] }`. |
| `POST /api/magazine/{scope}/{slug}/pin` | `magazine.write` | `{ pinned }`, default `true`. |
| `POST /api/magazine/{scope}/{slug}/archive` | `magazine.write` | `{ archived }`, default `true`. `false` restores the article. |

How `PUT` treats `If-Match`:

- An existing article needs `If-Match` with its current revision (`"3"`, `3` or `W/"3"`).
- Without the header, Studio answers 428 `if-match-required`.
- With a stale revision, Studio answers 409 `revision-conflict`.
- Both refusals carry `currentRevision`.
- A create sends no `If-Match`. A positive revision on an absent article is a 409.
- A request above 2 MiB is refused before it is read (`magazine-body-too-large`).

Omitted, null or empty `items` creates an unscored revision with an empty
item array. Historical detail reads serve the items, score and author from
the requested revision.

Errors are `{ error, message }` with stable codes: `magazine-scope-invalid`,
`magazine-scope-not-found`, `magazine-scope-denied`,
`magazine-article-not-found`, `magazine-revision-not-found`,
`magazine-slug-invalid`, `magazine-title-invalid`,
`magazine-summary-too-long`, `magazine-summary-paragraphs`,
`magazine-kind-invalid`, `magazine-source-invalid`,
`magazine-sources-too-many`, `magazine-team-member-invalid`,
`magazine-body-invalid`, `magazine-request-invalid`.

Item validation returns 400 with `magazine-item-invalid` for invalid values,
`magazine-items-too-many` for excess items, and
`magazine-credential-in-content` for credential-shaped text in any item
field. Invalid JSON types, including fractional or quoted importance values,
return 400 `magazine-request-invalid`. Validation happens before any revision
is written.

The body is text in a JSON string. Studio never renders it as HTML or
executes it. The MAG-2 views must render the Markdown through the
frontend's sanitizing renderer.

## Accepted research articles

A Studio research card can declare a canonical Magazine scope, slug, catalogue
team member and role, and an inclusive reporting window. The Human Review entry
binds the three fixed deliverables to that review generation. Studio checks
the same UTF-8 Markdown and JSON bytes at acceptance. It validates the full
bundle with Magazine rules and adds the originating card to the sources. The
declaration controls the destination and byline. The server records new
revisions under `service-account:accepted-research-publisher` and checks
that the declaring principal still has Magazine write authority.

The Human Review accept button, the shared lane move and automatic acceptance
use the same completion handoff. Invalid or changed bundles leave the card in
Human Review with a card-specific error. A valid bundle is staged before the
lane change. The card's committed acceptance authorizes publication. The card
detail and core APIs expose `magazineDeliverable.publication` with status
`pending`, `published` or `failed`, plus the delivery ID, accepted result
version, reporting window, destination and revision when available. A
temporary storage error keeps the card Completed and shows a retryable receipt.
The recovery worker processes the pending index under `.magazine/.accepted-research/`
in batches of up to 16, with up to six publication attempts. The Magazine head
stores the receipt for each committed delivery, including when there is a
newer revision. New revisions also store the provenance in the revision body.

Corrections use a fresh reviewed result and an explicit `expectedRevision` in
the declaration. An authorized operator can revise the expected revision on
the same commission before acceptance. A slug linked to another research card
cannot be claimed. For an existing manually published article, the authorized
operator can specify `matchRevision`. Studio verifies the reviewed content,
byline, sources and any existing scores at that revision. A complete match
records the existing revision. Missing scores or a missing originating card
source require one enrichment revision with the matched revision as If-Match.
A stale enrichment fails with a revision conflict.

For an already accepted workspace card, preview the attachment with
`POST /api/tasks/{id}/magazine-deliverable/preview` and send its confirmation
to `PUT /api/tasks/{id}/magazine-deliverable`. Both calls name the accepted
`git-<commit SHA>` and the declaration. Studio verifies that the first parent
held the Human Review card and that the acceptance commit held the same
regular blobs in Completed. Publication reads those Git objects and provides
the same card receipt. The standalone Task Server keeps its own declaration
and artifact history. This Studio publication handoff uses the workspace card
acceptance authority.

## Views (MAG-2)

The header Magazine action opens the installation scope. Workspace rows in
the Explorer open their scope, and the project hub Magazine rail opens the
project scope. Installation and workspace views list the visible scopes below
them. Lists put pinned articles first, then order by update time. Studio
shows **New** when the reader has no saved revision and **Updated** when the
head is newer than the highest revision the reader opened. Opening an older
pinned version records only that version, so a newer head can remain
**Updated**. The list and article heading show lead importance on a
0 to 100 scale, or `Unscored` for an article with no score. Findings follow
the displayed revision in descending importance and include the rationale,
evidence, proposal and Owner flag. An article also shows its sources and
read-only revision history. Studio renders its Markdown without raw HTML and
resolves references against the viewer's available cards, Dossiers and
projects. Unresolved references remain text.

### Reader state

`GET /api/magazine?scope=<scope>&includeReadState=true` returns the usual list
and a `readState` map from visible article slugs to the highest opened
revision. After the reader displays an article, Studio sends its displayed
revision to `POST /api/magazine/{scope}/{slug}/read-state` as
`{"revision": 2}`. The response returns the saved revision. Repeated and
out-of-order acknowledgements preserve the highest value. A revision must
exist in the article's committed history. If the acknowledgement fails,
reopening the article tries again. List and article GETs have no effect on
the cursor, and acknowledgements have no effect on article history or owner
actions.

Both routes enforce `magazine.read` for the canonical scope. The browser
acknowledgement uses normal session CSRF protection. Reader responses send
`Cache-Control: no-store`. Studio keys the state by stable session
user ID, canonical scope and slug under
`<TaskRepository>/.magazine/.read-state/users/`. The principal-free local
profile uses `.read-state/local/`. Other callers without a human session
receive an empty map and cannot acknowledge. Legacy browser storage is
ignored.

### Studio article links

Studio opens a scope list at `#/magazine/{scope}`, the current article at
`#/magazine/{scope}/{slug}`, and a pinned revision at
`#/magazine/{scope}/{slug}/{revision}`. Encode each scope and slug as its own
path segment, for example `#/magazine/workspace%3Aws-demo/security-report/1`.
The reader's **Copy revision link** action pins the revision currently on
screen. Missing and denied articles show the same scoped unavailable state.
Articles opened from the Project Hub carry `?from=project-hub` so the reader's
Back link returns to the project's Magazine rail through reloads and revision
changes. Copied revision links contain only the article address.

Issue stories, Feed notices and decision receipts can pass their
`{ scope, slug, revision }` reference to `magazineHref`. Omit the revision
for a link that always opens the latest version. The reader checks access
through the existing Magazine API on every open, including reloads and browser
history traversal. [Studio route formatter](../../../frontend/src/app/core/navigation/studio-route.ts)

## Owner notifications

The Studio shell polls for notices after an Owner signs in and after the
browser reconnects. A notice uses the same event ID and revision as the
owner-attention Feed row. **Open article** opens that revision. Opening or
dismissing the toast leaves the published request open in the Feed and the
decision in its protected workflow.

Receipts are private to the account and stored under
`.magazine/.owner-notifications/`. A browser leases up to five events at a
time, then acknowledges the events it displayed. An unacknowledged lease can
be recovered after one minute. Delivery and dismissal survive browser changes,
and archived, cleared or superseded requests leave the active batch. A
notification storage failure affects only synchronization. The next poll can
retry from the existing event.

## Access

`magazine.read` and `magazine.write` are project-level permissions:

- Owner holds both.
- Admin and Developer hold both, as the legacy operator.
- Operator agent holds both. This is how the orchestrator agent's API token
  publishes.
- Viewer, Product (`contributor`) and Approver hold `magazine.read`. The
  Product route allowlist (`ContributorAccessPolicy`) admits the magazine reads
  and reader acknowledgements.
- An API token with the `viewer` role cannot publish: 403 `permission-denied`.

The middleware addresses `project:<id>` routes to that project, so a
member without the project gets 403. Installation and workspace routes and
the list are deferred to `MagazineAccess`, which applies these rules:

- `project:<id>`: the permission in that project.
- `workspace:<id>`: reads need a workspace binding or the read permission in
  one of the workspace's projects. Writes need a workspace binding.
- `installation`: a workspace binding.

The local profile has no principal, and the local operator reads and writes
every scope.

Operator sessions (`oas.*`) can read the magazine as a T0 observe operation.
They cannot publish until the operation catalogue gains a magazine
operation, which is a T2 change by the Owner. API tokens publish today.

## Audit

API-token calls are audited by the access middleware like every bearer
call. In addition, every successful article write appends an `operator` stream
entry to the control plane audit:

- operation `magazine.article.upsert`, outcome `created` or `updated`, target `scope/slug@revision`;
- `magazine.article.pin` and `magazine.article.unpin`;
- `magazine.article.archive` and `magazine.article.restore`.

## Issues (PT-8)

Issues live separately at `<TaskRepository>/.metadata/weekly-issues/<workspace>/<issue>.json`.
The Watcher sweep composes one `weekly-YYYY-MM-DD` issue after Monday 07:00
in the workspace time zone. The Owner may compose a front-page-only daily
brief after 07:00. A second composition returns the existing file. The issue
stores sorted item snapshots, fifteen operations watch rows from the latest
warden fact snapshot, eight trend weeks, corrections, colophon entries and
`{ scope, slug, revision }` article references. Each article reference keeps
its team member and role byline, title and summary. Article revisions remain in
the MAG-1 store and can be read at `GET /api/magazine/{scope}/{slug}?revision=n`.
Trend pool-use percentages use the current workspace pool as their denominator;
the issue records that snapshot and does not change after publication.

### Report articles in a weekly issue (AGT-4318)

A weekly issue carries the accepted workspace report revisions of its interval
in `articles`, even when no team member is activated. A revision is eligible when
it was written with a `published` research receipt, or a `published` receipt
on its head names it (a matched manual revision). The interval runs from the
previous Monday 07:00 workspace cutoff, exclusive, to the current one,
inclusive, and is applied to the revision time, so a later correction or a
late acceptance lands in the next edition. Per slug the highest eligible
revision in the interval is chosen, even if a newer revision followed after
the cutoff. Other scopes, unaccepted revisions and articles archived at
composition time are left out.

Articles are ordered by their highest finding score, then earliest revision
time, then `scope/slug@revision`; unscored articles come last. `articleLead`
names the first. Each article keeps its `reference`, `reportingWindow`
(separate from the edition dates), `late` (the window ended before the
previous edition), revision author byline and `storyIds`. Every finding joins
the role section of its revision author as a story with id
`art:<scope>/<slug>#<item id>`, its frozen importance, `evidence`, `reason`,
`proposal`, `needsOwner` and `articleRef`, so the masthead count and the
presenter deck include it. An item `origin` already used by a team member item or
an earlier article is counted once; items without an origin never merge.
Findings stay snapshots: they create no activation, grant, schedule or
decision records, and they do not take the front-page lead or side stories.
Other workspace articles appear in `citedArticles` at the revision current at
publication. Issues written before this change keep their `articles` list and
still load.

The item count in the masthead equals the sum of visible role section counts.
The highest open item leads. Side stories follow importance order with at
most two per team member, while every open Critical item reaches the front page.
The Operations watch follows Decisions needed and includes passing, failing
and unknown rows. A missing or stale fact is unknown at importance 70 or more.

One editor CLI call may write the lead paragraph and item teasers when the
presenter allowance and pool have room. Every editor sentence must cite a
known item id; rejected or unavailable output leaves titles only. The issue
routes are `GET /api/workspaces/{id}/team-members/issues`,
`GET /api/workspaces/{id}/team-members/issues/{issueId}` and
`GET /api/workspaces/{id}/team-members/issues/{issueId}/export`. The Owner-only
`POST /api/workspaces/{id}/team-members/issues/compose?daily=true` creates a due
brief. The Studio viewer uses `#/workspace/team/magazine?workspace=<id>&issue=<issueId>`.
Team and the workspace Magazine link the newest three weekly editions using
the issue's report and finding counts. Team shows the list even when the
workspace has no active team members. The archive also includes daily editions.

For a report-led weekly snapshot, the backend supplies the lead and article
order. The cover shows up to three reports, followed by ordered contents,
owner requests, Critical overflow, and team member sections. The article reader
opens the cited revision and can return to the same edition. Earlier item-led
issues keep their original layout. Export is standalone article HTML with
light, dark and print styles for browser PDF output. Sending is disabled; the summary
renderer contains only the masthead, coverage, front-page titles, importance
numbers and an HTTPS sign-in link.

## Installation issue evidence (GP-6)

The Chief of staff publishes `installation-daily-YYYY-MM-DD` at 09:30
Europe/Berlin and `installation-weekly-YYYY-MM-DD` on Mondays at 11:00
Europe/Berlin. The date in the slug is the local publication date. The daily
window runs from 09:00 the previous day to 09:00 on the publication date.
The weekly window covers the previous local week, from Monday midnight to
Monday midnight. Studio converts each local boundary to UTC, including
across daylight-saving changes.

`GET /api/magazine/installation/{slug}/issue-evidence` selects the latest
committed revision. Pass `?revision=1` for the original snapshot or another
positive integer from Magazine history for a correction. For example, the
body of revision 1 of `installation-daily-2026-11-10` links to
`/api/magazine/installation/installation-daily-2026-11-10/issue-evidence?revision=1`.
The 200 response is the camel-case JSON snapshot itself. It sends
`Cache-Control: no-store`. Use the revision in the article link or Magazine
history when citing the snapshot.

| Field | Contents |
|---|---|
| `edition` | `{ weekly, date }`, with the local edition date as `YYYY-MM-DD`. |
| `goals` | Rows with `role`, `goal`, `firstMissUtc`, `missedCutoffs` and `previousValue`. Each `goal` carries `id`, `title`, `duty`, the versioned `rule` with its target and coverage requirements, a nullable `measurement`, a nullable `receiptKey` and `gaps`. The measurement carries the observation period, value, sample and population counts, coverage as a fraction, status, trend and evidence. `previousValue` is null when the prior period has no comparable measurement. |
| `recorded` | Journal rows with `cursor`, `atUtc`, `project`, `receiptId`, `occurrenceId`, `choice`, `effect` and an optional pinned `article` reference. Legacy entries can lack receipt attribution or a recorded effect. |
| `open`, `deskReceipt` | Actionable decisions captured in the desk receipt used for publication. Rows carry `id`, `type`, `project`, `card`, `openedAtUtc`, `dueAtUtc`, `severity`, `action` and `recommendation`. Dossier occurrence IDs are scoped by project. `deskReceipt` is null when no suitable watch receipt was available. Use the Decision Desk for current state and actions. |
| `journalComplete`, `gaps` | Journal-read coverage flag and recorded coverage gaps. An empty evidence array can reflect missing observations. |
| `costs` | Per-duty rows with `role`, `duty`, `receipts`, `tokens`, `pricedUsd` and `missingPrice`. `pricedUsd` sums known charges and `missingPrice` counts token-bearing receipts without prices. Issue composition uses zero editor tokens. |
| `routes`, `articles` | Model-watch observations `{ receipt, disposition, atUtc }` and pinned Magazine references `{ scope, slug, revision }`. |

Fields ending in `Utc` use ISO 8601 UTC timestamps. Follow a goal's
`receiptKey` through `GET /api/team-members/installation/team/{role}/receipt?key=<receipt>`
using the row's role. The desk receipt belongs to `chief-of-staff`. Resolve
pinned articles through the Magazine article route using their own scope,
slug and revision. Source readers apply their own authorization checks.

The evidence route requires workspace-wide `magazine.read` and an
authenticated human Owner whose session has cleared second-factor
enrollment. The Magazine permission check can return 403
`magazine-scope-denied`. For a reserved issue slug, callers who pass that
check but lack the required Owner session receive 403
`installation-issue-owner-required`. The regular Magazine list filters these
issues out for readers without that access. With no revision parameter,
unavailable evidence returns 404 `magazine-article-not-found`. With a
numeric revision parameter, unavailable evidence returns 404
`magazine-revision-not-found`, including for an out-of-range revision.
A non-integer revision is rejected as a bad request.

The Watcher composes each snapshot from retained team member receipts, decision
journal evidence and pinned article revisions. It stores the snapshot with
the Markdown in the same Magazine revision. Repeating the same snapshot
keeps the existing head. Late evidence appends a dated correction and
preserves the prior snapshots at their revision URLs. Only the scheduled
publisher can write issue content for the reserved installation slugs.

## Decision Desk citations

The Answered view reads `GET /api/operator/log?kind=decided`. Confirmed
card commands enter the scoped journal once per receipt. Their journal rows
show the applied effect and the authenticated actor. Delegated rows carry the
delegating owner and the grant or approval recorded by the decision receipt.
Legacy journal prose remains available with unknown attribution.

After publishing an account, send the returned `scope`, `slug` and
`revision` to `POST /api/operator/log/article` with the journal `project`
and a `receiptIds` array. To attach legacy entries, pass their `cursor`
values in the request's `cursors` array. A request can attach one revision
to up to 50 entries in that project. Repeat the request to retry the same attachment. It returns a
conflict if an entry already cites a different revision. The caller needs
journal write access and Magazine read access. An account can cite the same
project, its workspace, or the installation Magazine.

A confirmed receipt can appear while its publication is pending. A legacy
row without a citation shows publication as unknown. Readers need Magazine
access to see and open a citation, and later edits preserve the cited revision.
When Studio uses a standalone Task Server, journal entries and citations go to
that authority. The article reader stays on Studio's Magazine store.

## Presenter decks (PT-9)

After a weekly issue is published, the Watcher sweep writes an immutable
`<TaskRepository>/.metadata/presenter-decks/<workspace>/<deck-id>/deck.json`.
Each issue gets a seven-slide weekly deck. Every fourth consecutive issue also
produces a monthly review covering those four issues, with ten to twelve
slides. Layout is deterministic: items at importance 40 or above, Critical
first, no more than three blocks per slide, a decisions slide even when empty,
and a role slide only when that role has an item at 70 or above. A trend slide
requires four published weekly issues; the issue's padded trend rows alone do
not count as observed history.

Each slide block records its issue id and either an item id plus the sourced
importance field, a watch row stats field, or an exact issue
trend field and value. Validation rejects an unknown item, a changed claim, a
number without a source field, or a value that differs from the immutable
issue. One optional presenter model call supplies slide titles and cited
speaker notes. Invalid or unavailable output leaves the deterministic titles.
The role remains a catalogue entry; the deck records the selected active
presenter team member id separately from the presenter role id. When several
presenter team members are active, the lowest stable team member id supplies the call.
The deck records editor tokens; admission includes prior issue and deck editor
tokens in the current budget week. Historical backfills use deterministic
titles without a model call.

The Studio magazine view opens the deck at 16:9 in both themes. Read routes are
`GET /api/workspaces/{id}/team-members/decks` and `GET .../decks/{deckId}`.
`GET .../decks/{deckId}/export?format=html|pdf&audience=owner|stakeholder`
returns standalone slide HTML with arrow-key navigation and print styling, or
a 16:9 PDF with one page per slide. The stakeholder export uses generic item
labels and omits notes, bodies, host names and monetary costs. PPTX is outside
this slice.

## Workspace daily lead (ED-09)

The existing issue sweep and `POST /api/workspaces/{id}/team-members/issues/compose?daily=true`
use the workspace usage timezone. The `daily-yyyy-MM-dd` issue becomes due at
07:00 local time. Each cutoff is converted separately to UTC, so the daily
interval can span 23 or 25 hours. The interval excludes the previous cutoff
and includes the current cutoff. Team member activation is optional.

Composition creates `workspace:<id>/daily-lead-yyyy-MM-dd@1` as a
`decision-brief` and stores that exact citation on the daily issue. The dated
slug is reserved for automatic creation. A retry after the article head has
been committed reuses revision 1. Already-published issues retain their
original contents and citations, including issues published before this
feature. The issue displays the lead inline before other stories and links
to the same revision in the Magazine reader. Both article reads enforce
Magazine read access. The HTML export includes the brief for an authorized
reader.

Workspace publishers can add up to 20 `dailyContributions` to a
`decision-brief` or `report` revision. Each contribution has `kind`,
`title` and `detail`. The workspace write grant clears only the supplied
public copy for the workspace audience. Installation and project articles
are outside this selection.

- A `decision` supplies a `receipt` (DD-07 receipt or audit ID) or a
  journal `cursor`. Optional fields are `actor`, `reason`, `effect`
  and `reverses`. A scoped `decided` entry must match both the reference
  and choice. Use `recordedChoice` when the public detail expands on the
  journal’s exact choice. Private record text stays in the Decision Desk.
  Fields without public evidence are reported as unknown. DD-07
  attachments also let an older free-text revision serve as a citation.
- A `handoff` supplies the exact DD-08 coding host occurrence in
  `handoff`, such as `host-onboarding.requested|coding-west`, with its
  published `subject` and exact instruction in `detail`. The desk
  confirms the host is configured for a project in the workspace and
  currently requires an Owner enrollment step. The brief links to the
  owning flow and shows what completion looks like.
- A `recommendation` stays pending. A scored finding with `needsOwner`
  is also a recommendation. An `update` belongs in the chronology.
  OP-16 briefs supply decision and recommendation copy. A matching journal
  reference is still required for the daily lead to list a decision as taken.

Opening an issue or a Magazine revision performs read operations. Enrollment
and other protected actions remain in their owning workflows.

## Model usage issues

Studio publishes model usage reports after 08:00 in the configured workspace
usage time zone. The daily issue covers the previous local calendar day.
The Monday issue covers the previous ISO week even when the usage cockpit
uses a different week start. Both cutoffs are local midnight converted to
UTC. The structured response records the zone, inclusive start, exclusive
end and scheduled publication time.

- `GET /api/workspace/model-calls/reports?period=day|week&date=YYYY-MM-DD`
  returns the latest published snapshot in the default workspace. Use
  `workspaceId` to select a workspace, `project` for one project's issue and
  `revision` for an earlier issue revision. Any date in an ISO week addresses
  that week's Monday slug.
- `GET /api/magazine/{scope}/model-usage-{day|week}-{date}?revision=N`
  serves the same revision as a Magazine article. The stable slug names the
  reporting period. Both routes require Magazine and project read grants
  covering the issue's recorded source projects. Workspace-level unattributed
  usage is restricted to Owners. A scoped reader uses the project filter.
- Studio uses the existing Task Server model-call connection for scheduled
  reads. The Task Server project route
  `GET /api/v1/projects/{project}/model-calls/report-query?fromMs=&untilMs=&snapshot=`
  uses the Explorer's canonical response totals, pricing coverage and
  snapshot semantics. A changed Explorer revision returns 409. The
  structured issue route retains the original query results and their
  per-project revisions.
- `GET /api/v1/projects/{project}/model-calls/report-policy` reads the
  current policy for a project name or ID. It takes no query parameters
  and returns HTTP 200 with `workspace` (the workspace ID),
  `erasedBeforeMs` (the project's exclusive erasure cutoff in Unix
  milliseconds, or zero when no erasure is recorded), and
  `detailRetentionDays` (configured detail retention, 180 by default).
  It requires a Studio credential with `tasks:read`. Browser requests
  also require a Studio session. A session must belong to an Owner or carry
  a grant for the resolved project. Studio uses the current policy to
  withhold or prune published snapshots affected by erasure or retention.
- A source with a gap, a lagging stream or unknown capture coverage produces
  a preliminary issue. Counts are observed requests. Unsplit usage is
  coverage evidence and provider points are separate by native unit.
  Project breakdowns have an additive Other subtotal. The waiting hotspot
  uses ten observed waiting or status responses and links to the filters
  used for its evidence.
- The scheduler checkpoints publication below `.magazine/.model-usage-schedule/`.
  It catches up periods missed since scheduling began within retained
  history, then rechecks older issues in a bounded rotation. New evidence,
  including late usage or corrected prices, appends a revision. The same
  evidence leaves the issue unchanged. If a reader's source policy cannot
  be checked, the body and structured snapshot are temporarily unavailable.
  Detailed issue payloads age out with the configured ledger retention and
  are pruned when a project erasure invalidates them. Apply the same erasure
  policy to backups of `.magazine/`.

### Task Server workspace report sources

Studio reads these service routes to add usage without project attribution to
the workspace issue. `{workspace}` is the registered workspace ID. Each route
reads the ledger scope with an empty project ID. The workspace issue combines
that scope with separate reads for each member project.

| Route | Request and response |
|---|---|
| `GET /api/v1/workspaces/{workspace}/model-calls/report-query` | Supply `fromMs` and `untilMs` as UTC Unix milliseconds. The start is inclusive and the end is exclusive. The window must be positive and at most 31 days. HTTP 200 returns `ModelCallReportQuery` with `project` set to `""`, `policy`, `window` and `evidence`. `window` carries totals and coverage, including the current Explorer revision. `evidence` carries breakdowns, top cards, source lag and gaps, and repeat and one-shot counts. The route reads the current ledger state. Use the Studio report route with `revision` to retrieve a published snapshot. |
| `GET /api/v1/workspaces/{workspace}/model-calls/report-policy` | Takes no query parameters. HTTP 200 returns `ModelCallReportPolicy` with `workspace`, `erasedBeforeMs` and `detailRetentionDays`, using the same fields as the project policy route. The cutoff applies to the empty-project ledger scope. Studio checks the policies for member projects separately. |

Both routes require a Studio service credential with `tasks:read`. A Studio
session header or cookie, `X-Studio-Browser-Request`, or
`X-Studio-Acting-Role` is rejected. Requests that reach the route with an
ineligible principal or one of these markers receive HTTP 403
(`studio-required`). An unknown workspace returns HTTP 404. Missing or
invalid window parameters return HTTP 400.
