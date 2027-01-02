# Studio design rules

Owner: Design team member

Version: 2 (2026-12-29, AGT-5669)

This file is the one place where the Studio design rules live (owner decision
of 13 December 2026, E7 and E8). Every rule has an id, a kind, a statement, an
example and a check.

- A `hard` rule blocks a delivery. Its check names the frontend lint script
  that enforces it. All of these scripts are part of `npm run lint`, which is
  the frontend lint run of `commands.lint` in `.agent-studio/project.yml`.
- A `soft` rule is a review concern. Its check is `visual-review`. The visual
  review against these rules is AGT-5041.

The [design-rules block](#machine-readable-rules) at the end lists every rule
for tools. `frontend/scripts/check-design-rules.test.mjs` fails when the block
and the entries disagree, or when a hard rule names a lint script that does not
exist or is not part of the blocking lint run.

Existing debt for a hard rule is pinned in a shrink-only baseline
(`frontend/scripts/style-token-baseline.json` and
`frontend/scripts/design-rule-baseline.json`). A new file has no exception.

## How to change a rule

The Design team member owns this file. Add or change the entry and the
`design-rules` block in the same change, and raise the version line. A new hard
rule needs a lint script in the same change; a rule that cannot be checked
statically is `soft` and says why. Rationale and the wider vocabulary stay in
the linked documents: [design system](../frontend/design-system.md),
[design principles](../design-principles.md),
[living styling rules](../frontend/style-guide/living-rules.md),
[Admin Surface Design Guideline](../../operations/admin-design-guideline/index.html)
and the [Increment 3 prototype review](../../design/prototype-review.html).

Earlier documents numbered the hard rules R1 to R9. They map to DR-1 (R1),
DR-13 (R2), DR-14 (R3), DR-15 (R4), DR-2, DR-10 and DR-16 (R5), DR-17 (R6),
DR-18 (R7), DR-19 (R8) and DR-6 (R9).

## Hard rules

### DR-1: No coloured left accent bars

- Kind: hard
- Statement: Cards, panels, list rows, banners, callouts and pill groups carry
  no coloured left accent line or bar: no `border-left` or
  `border-inline-start` wider than a 1px neutral hairline and no left-edge
  `box-shadow: inset Npx 0 0 <colour>` stripe. Encode status with a background
  tint, a badge or a dot. The one sanctioned left bar is the navigation
  active-item indicator `--studio-nav-active-bar` (AGT-2010,
  [ADR-0061](../../system/architecture/decisions/proposed/adr-0061-unified-nav-active-item-token-contract.md)).
- Example: `.card--failed { background: var(--studio-state-danger-bg); }` instead of
  `.card--failed { border-left: 3px solid var(--studio-state-danger); }`. A 1px
  `border-left: 1px solid var(--studio-border)` column divider is allowed.
- Check: `lint:design` (`frontend/scripts/check-design-rules.mjs`)
- Source: R1, living styling rules (Spacing and panels).

### DR-2: Colours come from semantic tokens

- Kind: hard
- Statement: Stylesheets, inline component styles, template `style`
  attributes and literal style bindings use semantic `--studio-*` or
  `--severity-*` tokens. They never add a hex, RGB, HSL or named colour. A new
  semantic colour is defined centrally for the light and the dark theme before
  use; `color-mix()` inputs are tokens too.
- Example: `color: var(--studio-fg-muted);` instead of `color: #6b7280;`;
  `<b style="color: var(--studio-state-danger)">` instead of
  `<b style="color: red">`.
- Check: `lint:tokens` (`frontend/scripts/check-style-tokens.mjs`)
- Source: R5, living styling rules (Color tokens), design system (How to
  extend).

### DR-3: Font sizes come from the type scale

- Kind: hard
- Statement: Font sizes use the type-scale tokens of the design system. A
  component does not add a raw `font-size` or `font` size literal.
- Example: `font-size: var(--studio-font-size-sm);` instead of
  `font-size: 12px;`.
- Check: `lint:tokens` (`frontend/scripts/check-style-tokens.mjs`)
- Source: design system (Type scale, How to extend).

### DR-4: Every referenced token is declared

- Kind: hard
- Statement: Every `var(--studio-*)` reference names a token that is declared,
  so both themes resolve it.
- Example: a new `var(--studio-panel-tint)` ships together with its
  declaration in the light and dark token files.
- Check: `lint:tokens` (`frontend/scripts/check-style-tokens.mjs`)
- Source: R5, design system (Theme switching).

### DR-5: State labels use the shared status indicator

- Kind: hard
- Statement: A state label uses `<app-status-indicator>`: a tone icon before
  visible text, never colour alone. No hand-built status pill, badge, chip or
  dot whose look follows a state.
- Example: `<app-status-indicator tone="danger" label="Failed" />` instead of
  `<span class="pill" [class.pill--red]="failed">Failed</span>`.
- Check: `lint:structure` (`frontend/scripts/check-status-chips.mjs`)
- Source: R1, [status-indicator.md](status-indicator.md), living styling rules
  (Open cases).

### DR-6: One name and one tone per lane, from one source

- Kind: hard
- Statement: A workflow lane's display name, role sentence, icon, tone and
  help topic live only in `frontend/src/app/models/lane-presentation.ts` and
  the `--studio-lane-*` tokens. Surfaces call `laneName()`, `laneSentence()`,
  `laneIcon()` and `laneTone()`, bind `[attr.data-lane-tone]` and include the
  `lane-tone.vars` mixin instead of writing a per-lane label or colour rule.
- Example: `{{ laneName(state) }}` instead of the literal `Human review`.
- Check: `lint:structure` (`frontend/scripts/check-lane-strings.mjs`)
- Source: R9,
  [lane presentation contract](../../system/domains/frontend.md#lane-presentation-one-name-one-tone-one-source).

### DR-7: Uppercase only for micro-labels

- Kind: hard
- Statement: UI copy uses sentence case. `text-transform: uppercase` appears
  only in `.studio-label`, `.studio-metric__label` or the shared
  `m.type-label` mixin; real acronyms keep their capitals in the source text.
- Example: `.panel__eyebrow { @include m.type-label; }` instead of
  `.panel__eyebrow { text-transform: uppercase; }`.
- Check: `lint:design` (`frontend/scripts/check-design-rules.mjs`)
- Source: living styling rules (Typography and uppercase).

### DR-8: Fonts are self-hosted

- Kind: hard
- Statement: Inter and JetBrains Mono ship from `src/assets/fonts` through
  `src/styles/_fonts.scss`. No stylesheet, template or manifest loads a font
  from a remote host or font CDN.
- Example: `src: url('../assets/fonts/inter/inter-latin-wght-normal.woff2')`
  instead of `@import url('https://fonts.googleapis.com/css2?family=Inter')`.
- Check: `lint:design` (`frontend/scripts/check-design-rules.mjs`)
- Source: Increment 3 shell (AGT-5019), Admin Surface Design Guideline
  (self-hosted fonts).

### DR-9: Spacing uses spacing tokens

- Kind: hard
- Statement: `padding`, `margin` and `gap` use `--studio-spacing-1` to
  `--studio-spacing-7` or a semantic spacing alias. A component does not add a
  raw length; `0` and `auto` are allowed.
- Example: `gap: var(--studio-spacing-2);` instead of `gap: 8px;`.
- Check: `lint:design` (`frontend/scripts/check-design-rules.mjs`)
- Source: living styling rules (Spacing and panels).

### DR-10: Animations stop under reduced motion

- Kind: hard
- Statement: A stylesheet that runs a keyframe animation also carries a
  `@media (prefers-reduced-motion: reduce)` block that collapses it to zero
  duration. The lint checks this per stylesheet; whether every transition in
  that block collapses is part of DR-16.
- Example: `.spinner { animation: spin 1s linear infinite; }` together with
  `@media (prefers-reduced-motion: reduce) { .spinner { animation: none; } }`.
- Check: `lint:design` (`frontend/scripts/check-design-rules.mjs`)
- Source: R5, design principles (Motion).

### DR-11: Single-choice button groups use the segmented control

- Kind: hard
- Statement: A group of buttons where exactly one is selected uses
  `app-segmented-control`. Documented exceptions are pinned in
  `frontend/scripts/segmented-baseline.json`.
- Example: `<app-segmented-control [options]="modes" [value]="mode" (valueChange)="mode = $event" />`
  instead of three `<button [class.active]="mode === 'x'">` elements.
- Check: `lint:structure` (`frontend/scripts/check-segmented-controls.mjs`)
- Source: [tabs audit](../frontend/style-guide/audit-tabs.md),
  Increment 3 review (one tab language, I-13).

### DR-12: One disclosure grammar

- Kind: hard
- Statement: Every element that expands content in place (`aria-expanded`)
  carries the shared disclosure marker. No second control does the same
  thing.
- Example: a result header line whose first child is `<app-disclosure-marker [open]="open">`
  instead of a caret glyph plus a separate "Why this status?" button.
- Check: `lint:structure` (`frontend/scripts/check-disclosure-markers.mjs`)
- Source: [Admin Surface Design Guideline](../../operations/admin-design-guideline/index.html#disclosure-affordance) (ADM-17), AGT-2813.

## Soft rules

Each soft rule says why it cannot be checked statically.

### DR-13: Full-bleed views use the viewport

- Kind: soft
- Statement: Full-surface views (board, deck, task detail, settings home) fill
  the viewport with no artificial `max-width` cap and are not centred inside a
  narrow column.
- Example: the board grid spans the editor cell; a reading-width text column
  inside a view is fine.
- Check: `visual-review`
- Why soft: whether a container is a top-level view is a routing fact, and a
  reading-width `max-width` inside a view is legitimate, so a lint cannot tell
  the two apart.
- Source: R2, Increment 3 review (I-03, I-08, I-10, I-14, I-15).

### DR-14: Aggregates equal the sum of their visible children

- Kind: soft
- Statement: Any total, count or roll-up equals the sum of the children the
  user can see under it; chips, table footers, charts and headers reconcile to
  the same number (AGT-2017).
- Example: `130 open = 41 Plan + 52 Run + 37 Decide`, identical on Overview and
  the board.
- Check: `visual-review`
- Why soft: the numbers come from runtime data. Unit specs pin individual
  sums; a stylesheet or template lint cannot see them.
- Source: R3, Increment 3 review (I-02, I-12, I-24).

### DR-15: Acute signals only for acute states

- Kind: soft
- Statement: Pulsing dots, warning colours and urgent badges are reserved for
  states that are acute now; history and settled outcomes render quietly. Card
  badges project current truth only (current lane, current integration status,
  latest run outcome), and contradictory pairs such as `integrated` with
  `Integration error` cannot appear (AGT-2049, AGT-2410).
- Example: a run that failed yesterday and passed today shows no failure
  badge; the failure stays in the timeline.
- Check: `visual-review`
- Why soft: acuteness is a property of the state at runtime, not of the
  markup.
- Source: R4, Increment 3 review (I-01).

### DR-16: Both themes, always

- Kind: soft
- Statement: Every visual change works in the light theme, which is the daily
  driver, and in the dark theme without regression. A theme switch changes
  tokens, not layout or hierarchy, and reduced motion leaves no transition
  running.
- Example: a new panel is reviewed in light first, then in dark, at 1280 px
  and 390 px.
- Check: `visual-review`
- Why soft: token use is DR-2 to DR-4; whether the result is legible and calm
  in each theme needs screenshots.
- Source: R5, design system (Light theme is the daily driver), design
  principles (Dossier design system).

### DR-17: Action and loading feedback follows one timing contract

- Kind: soft
- Statement: Reversible lane mutations paint optimistically, confirm with a
  quiet toast and offer Undo; a failed write rolls back and explains. Actions
  that cannot paint ahead use `appPendingButton`. Main surfaces use
  `app-loading-surface`: hidden for 200 ms, a structural skeleton after that,
  contextual copy after one second, never blocking unrelated controls.
- Example: Accept moves the card at once and shows "Accepted. Undo".
- Check: `visual-review`
- Why soft: this is runtime behaviour and timing; Playwright specs cover it,
  not a static lint.
- Source: R6.

### DR-18: Admin surfaces use the flat admin grammar

- Kind: soft
- Statement: New or touched admin surfaces follow the
  [Admin Surface Design Guideline](../../operations/admin-design-guideline/index.html):
  full-bleed and flat, one grid for comparable entries, one-line headers with
  detail on demand, no repeated implied facts, sober copy. Adoption is
  incremental.
- Example: the capture time appears once in the header, not on each of 160
  cards.
- Check: `visual-review`
- Why soft: "implied fact", "comparable entries" and "sober copy" are
  judgements about content.
- Source: R7, Increment 3 review (I-04, I-06, I-09).

### DR-19: Panels contain their vertical scroll keys

- Kind: soft
- Statement: A panel that owns scrolling handles `ArrowUp`, `ArrowDown`,
  `PageUp`, `PageDown`, `Home` and `End` on its focusable content surface and
  stops them from reaching parent navigation. Focus moves into the panel when
  it opens; `Tab` and `Escape` are not contained.
- Example: the slide-over inspector scrolls with PageDown while the board
  behind it stays put.
- Check: `visual-review`
- Why soft: key handling is behaviour; Playwright specs prove it.
- Source: R8,
  [panel keyboard containment](../../operations/admin-design-guideline/index.html#panel-keyboard-containment).

### DR-20: One primary action per group

- Kind: soft
- Statement: An action group has at most one primary button. Secondary is a
  safe alternative, destructive only for destructive impact, ghost for
  tertiary actions. Sibling text buttons share one geometry and type contract.
- Example: "Accept" primary, "Requeue" secondary, "Cancel" ghost.
- Check: `visual-review`
- Why soft: which buttons form one group and which action is preferred is a
  layout and intent judgement.
- Source: living styling rules (Buttons), [buttons.md](../frontend/style-guide/buttons.md).

### DR-21: Labels are not buttons

- Kind: soft
- Statement: A non-interactive label has no button height, raised surface,
  action border, hover, pointer cursor, focus ring or pressed state.
  Interactive behaviour uses a native `<button>` or link.
- Example: a status word with a semantic dot instead of a bordered pill beside
  real buttons.
- Check: `visual-review`
- Why soft: whether a styled element reads as a button depends on its rendered
  neighbours.
- Source: living styling rules (Labels are not buttons).

### DR-22: Deck panels use the shared mixins, never nested

- Kind: soft
- Statement: Deck panels use `m.deck-panel`, `m.deck-panel-muted` for settled
  context and `m.deck-panel-attention` only for acute context. A panel is never
  wrapped in a second panel shell.
- Example: migrate the outer shell instead of adding a bordered wrapper.
- Check: `visual-review`
- Why soft: nesting appears only in the rendered component tree.
- Source: living styling rules (Spacing and panels),
  [Deck-Panel v1](../../concepts/visual-style-guide/deck-panel-v1.md).

### DR-23: Shapes follow the radius scale

- Kind: soft
- Statement: Corners use the six-step shape scale (3, 4, 6, 8, 10, 12 px). No
  pill or fully rounded control shapes.
- Example: a chip uses the `sm` step, not `border-radius: 999px`.
- Check: `visual-review`
- Why soft: a round dot, avatar or progress end legitimately uses `50%`;
  telling a pill control from them needs the rendered size.
- Source: design system (Shape scale).

### DR-24: Chrome stays dense

- Kind: soft
- Statement: Chrome reads in tens of pixels: title bar and tab bar about
  30 px, pane header 28 px, padding 6 px / 12 px, 1px hairline borders.
  Persistent navigation lives at the edges, meta information is opt-in behind
  an "i" affordance, tabs replace breadcrumbs once two tasks are open, and pane
  widths and the active tab survive a reload.
- Example: session ids and token totals stay collapsed in the task header.
- Check: `visual-review`
- Why soft: density is the sum of many components in a rendered screen.
- Source: design principles (Density and chrome), Increment 3 review (I-05,
  I-07).

### DR-25: Motion never flashes

- Kind: soft
- Statement: Drag and drop animate only `opacity`, `transform` and hover
  `box-shadow`; never `background`, `background-color` or `filter`. Drop is
  optimistic and sibling reflow uses `transform`.
- Example: `transition: transform 180ms cubic-bezier(0, 0, 0.2, 1);` on cards.
- Check: `visual-review`
- Why soft: the rule is about motion on a live board; `frontend/e2e/board/dnd-no-flash.spec.ts`
  pins it at runtime.
- Source: design principles (Motion, Kanban board).

### DR-26: Panels are action-driven

- Kind: soft
- Statement: Mounting a panel runs no analysis. An empty state names the
  action ("Run drift scan") and the user triggers the work.
- Example: the Drift panel opens with a "Run drift scan" button, not a
  spinner.
- Check: `visual-review`
- Why soft: whether a mount starts work is service behaviour, not markup.
- Source: design system (Pattern: action-driven panel), design principles.

### DR-27: One accent, one tab language

- Kind: soft
- Statement: Navigation rails use one muted foreground for icons and labels
  with `--studio-accent` only for the active item. Every sub-navigation uses
  the same tab pattern, and the brand accent is not reused as a second accent
  for data; chart colours stay with charts.
- Example: one underline tab strip on every page instead of an underline on
  one page and a pill box on the next.
- Check: `visual-review`
- Why soft: a consistent pattern across pages is visible only across rendered
  screens.
- Source: design system (Pattern: monochrome rail with one accent), Increment 3
  review (I-13).

### DR-28: The product shows no prototype notes

- Kind: soft
- Statement: Product screens carry no increment badges, sample-data markers,
  layout switchers or card references from the prototype.
- Example: no "Inc 2" badge or "R3 exact" hint in the product header.
- Check: `visual-review`
- Why soft: the wording of such notes is free text.
- Source: Increment 3 review (I-30).

### DR-29: Content sits on panels

- Kind: soft
- Statement: Tables, lists and charts sit on a panel. The canvas carries only the page head, tabs, filters and panels. Full-surface views such as the board, a map or a chat are exempt. A table reaches the panel edges. Panels on one page share their outer left and right edges. Pages in one area share a left edge. Controls and pictures stay inside their panel. A picture takes at most 40 percent of the panel area when the panel also holds text.
- Example: a results table runs from border to border inside its panel.
  The chart panel below it follows the same edges at both viewport widths.
- Check: `visual-review`
- Why soft: the rendered backgrounds, panel bounds and image sizes depend on
  layout and data. Visual review also judges the table edges and exceptions.
- Browser check: `npm --prefix frontend run e2e:mocked -- e2e/system/panel-layout.spec.ts`
  measures the main pages at 1280 and 390 CSS pixels. It compares controls
  and pictures with their panel bounds, picture area with panel area and
  page offsets within each navigation area. It lists existing findings in
  `frontend/e2e/system/panel-layout-baseline.json` by page, width and element.
  Remove resolved entries when the layout improves. New findings fail the spec.
- Source: Owner design review, 28 December 2026.

## Machine-readable rules

```design-rules
[
  { "id": "DR-1", "kind": "hard", "statement": "No coloured left accent line or bar on cards, panels, rows, banners, callouts or pill groups; only the nav active-item token may draw a left bar.", "check": "lint:design" },
  { "id": "DR-2", "kind": "hard", "statement": "Colours in stylesheets, inline styles and literal style bindings come from semantic tokens; no raw colour literal.", "check": "lint:tokens" },
  { "id": "DR-3", "kind": "hard", "statement": "Font sizes come from the type-scale tokens; no raw font-size literal.", "check": "lint:tokens" },
  { "id": "DR-4", "kind": "hard", "statement": "Every referenced --studio-* token is declared.", "check": "lint:tokens" },
  { "id": "DR-5", "kind": "hard", "statement": "State labels use app-status-indicator; no hand-built status pill, badge, chip or dot.", "check": "lint:structure" },
  { "id": "DR-6", "kind": "hard", "statement": "A lane's name and tone come only from lane-presentation.ts and the lane tone tokens.", "check": "lint:structure" },
  { "id": "DR-7", "kind": "hard", "statement": "Uppercase only through .studio-label, .studio-metric__label or the type-label mixin.", "check": "lint:design" },
  { "id": "DR-8", "kind": "hard", "statement": "Fonts are self-hosted; no remote font source or font CDN reference.", "check": "lint:design" },
  { "id": "DR-9", "kind": "hard", "statement": "Padding, margin and gap use spacing tokens; no raw length.", "check": "lint:design" },
  { "id": "DR-10", "kind": "hard", "statement": "A stylesheet that runs a keyframe animation carries a prefers-reduced-motion: reduce block.", "check": "lint:design" },
  { "id": "DR-11", "kind": "hard", "statement": "Single-choice button groups use app-segmented-control.", "check": "lint:structure" },
  { "id": "DR-12", "kind": "hard", "statement": "Every in-place disclosure carries the shared disclosure marker.", "check": "lint:structure" },
  { "id": "DR-13", "kind": "soft", "statement": "Full-surface views fill the viewport without an artificial max-width cap.", "check": "visual-review" },
  { "id": "DR-14", "kind": "soft", "statement": "Aggregates equal the sum of their visible children.", "check": "visual-review" },
  { "id": "DR-15", "kind": "soft", "statement": "Acute signals only for acute states; history renders quietly and card badges show current truth.", "check": "visual-review" },
  { "id": "DR-16", "kind": "soft", "statement": "Every visual change works in light and dark; light is the daily driver.", "check": "visual-review" },
  { "id": "DR-17", "kind": "soft", "statement": "Action and loading feedback follows the optimistic, pending-button and loading-surface timing contract.", "check": "visual-review" },
  { "id": "DR-18", "kind": "soft", "statement": "Admin surfaces use the flat admin grammar.", "check": "visual-review" },
  { "id": "DR-19", "kind": "soft", "statement": "Scrolling panels contain their vertical scroll keys.", "check": "visual-review" },
  { "id": "DR-20", "kind": "soft", "statement": "At most one primary action per action group; variants follow intent.", "check": "visual-review" },
  { "id": "DR-21", "kind": "soft", "statement": "Non-interactive labels never imitate button chrome.", "check": "visual-review" },
  { "id": "DR-22", "kind": "soft", "statement": "Deck panels use the shared mixins and are never nested.", "check": "visual-review" },
  { "id": "DR-23", "kind": "soft", "statement": "Corners follow the six-step radius scale; no pill control shapes.", "check": "visual-review" },
  { "id": "DR-24", "kind": "soft", "statement": "Chrome stays dense and meta information is opt-in.", "check": "visual-review" },
  { "id": "DR-25", "kind": "soft", "statement": "Drag and drop animate only opacity, transform and hover shadow; never brightness.", "check": "visual-review" },
  { "id": "DR-26", "kind": "soft", "statement": "Mounting a panel runs no analysis; the empty state names the action.", "check": "visual-review" },
  { "id": "DR-27", "kind": "soft", "statement": "One accent for the active item and one tab pattern across pages.", "check": "visual-review" },
  { "id": "DR-28", "kind": "soft", "statement": "Product screens show no prototype notes.", "check": "visual-review" },
  { "id": "DR-29", "kind": "soft", "statement": "Tables, lists and charts sit on a panel. The canvas carries only the page head, tabs, filters and panels. Full-surface views such as the board, a map or a chat are exempt. A table reaches the panel edges. Panels on one page share their outer left and right edges. Pages in one area share a left edge. Controls and pictures stay inside their panel. A picture takes at most 40 percent of the panel area when the panel also holds text.", "check": "visual-review" }
]
```
