# Article document authoring

This page defines the reusable article presentation for decision and evidence
documents. It deliberately does not choose a product label for the document
family. The existing descriptor filename and code types remain compatibility
contracts while naming changes are handled separately.

## Canonical source

The copyable source is
[`docs/app/templates/article-document-v3.html`](../app/templates/article-document-v3.html),
the Dossier document style v3 (AGT-4770, owner decision E9 of 7 December
2026). It is embedded into the backend and used by
`ConceptWorkbenchContract.CreateScaffold`, so newly scaffolded documents and
the author-facing template have one source. Every component is shown on one
complete example page,
[`article-document-v3-example.html`](../app/templates/article-document-v3-example.html);
copy markup from there.

The template is self-contained. Its CSS is the `<style
data-article-template="v3">` block and its behaviour the `<script
data-article-template="v3">` block, both inline in the HTML file. Copy both
verbatim and keep them inline: the isolated viewer denies external styles,
scripts, fonts, and network access. Add document-specific CSS in a separate
`<style>` block after the canonical block. A backend test keeps the example
page's two blocks identical to the template's; change both files together.

The scaffold fills `{{title}}`, `{{summary}}`, `{{pattern}}`, `{{status}}`,
`{{phase}}`, `{{updatedAt}}` (descriptor date, `YYYY-MM-DD`), and
`{{sources}}` (the descriptor's `sourceTaskKeys`). The author then rewrites
the header, replaces the placeholder key figures, and fills the sections.

The earlier
[`article-document-v2.html`](../app/templates/article-document-v2.html)
stays in place for the pages and build scripts that already embed it
(`docs/deployment-dashboard-charts/build.mjs` and its siblings) and as the
fallback in repositories without v3. New documents use v3.

## Dossier document style v3

The owner prefers colourful diagrams and many tables over long prose. A v3
page has these parts, in this order:

1. **Header band** (`header.doc-band`): solid royal blue `#2c50d0` with white
   text in both themes. The `h1` states the finding as a full sentence, not a
   topic. Then one `.lede` paragraph with the proposal or summary, one
   `.meta` line with date and sources (status and phase may follow), a
   `ul.figures` row of three to five key figures (`<li class="figure"><b>65</b><span>caption</span></li>`:
   large number, short caption, thin white top rule), and a `nav.jump` bar of
   section links. Every key figure is measured; remove a figure rather than
   invent one.
2. **Sections** as direct children of `main`, each with an `id` for the jump
   bar. They run full width and alternate white and light blue (`#e8edfb`;
   dark `#16214a` on `#0b1430`). Prose keeps a bounded reading width of about
   `72ch`; tables, charts, and figures use the wide column of `1120px`.
3. The four required sections (`data-document-section` `alternatives`,
   `recommendation`, `evidence`, `open-decisions`) and the bounded
   Implementation section. Findings or flow sections may precede them.

Colours, type, and language:

- Theme tokens are `--article-*` custom properties written as
  `light-dark(<light>, <dark>)`, with `color-scheme: light dark` on the root.
  The Studio viewer sets the frame's colour scheme to the Studio theme; a
  direct browser read follows the system setting.
- Categorical colours, checked for contrast and colour-blind separation:
  `.c1` `#257de0`, `.c2` `#f47230`, `.c3` `#00b894`, `.c4` `#f2a600`,
  `.c5` `#ee7fac`, `.c6` `#008a17`, and the extras `.c7` violet `#7b5cd6` and
  `.c8` grey `#8a93a5`. Each class sets `--c` and a paired text ink `--c-ink`
  for counts printed inside a fill. A colour carries one meaning per page,
  and the legend or caption names it.
- System fonts only (`system-ui` stack and a monospace stack); no web fonts.
- Sober language, plain-noun headings, no slogans.
- Surface tints, badges, and dots carry status; never a coloured left edge.

Components (markup in the example page):

| Component | Markup | Behaviour |
|---|---|---|
| Stacked bar | `figure.chart` with `ul.legend > li.cN`, then `.stack-rows > .stack-row` holding `.stack-label`, `.stack` of `span.seg.cN` with `style="--n:18"` and the count as text, and `.stack-total` | Segment width follows `--n`. Hovering a segment or legend entry dims the other categories. Give `.stack` `role="img"` and an `aria-label` with the values. |
| Matrix table | `table.matrix` with `td.num.heat` cells carrying `style="--v:69%"` (0% to 100% of the largest value); optional `style="--matrix-hue: var(--cat-7)"` | Cell background is `color-mix()` of the hue and the paper, capped at 50% so text stays readable in both themes. Add a `.ramp` key. |
| Diagram | `.diagram-wrap > svg.diagram` with `g.node[data-node][tabindex="0"]` (a `rect`, a `text`, an optional `text.sub`) and `g.edge[data-edge="from to"]` (a `path` with an arrow marker and an optional `text` label) | Hover or focus on a node lights it, its edges, and its neighbours and dims the rest. An uncoloured node is neutral; `.cN` gives it a meaning. The figure scrolls horizontally on phones. |
| Data table | `table` with `thead`, `td.id` first, `th scope="row"` for the row name, `.num` on figures, optional `tfoot` totals | Numbers are right-aligned with tabular figures. Below 640 px each row becomes a block and cells show their header as a label; add `.keep-grid` to keep a table as a scrolling grid. |
| Decision | `div.decision[data-decision-id][data-decision-kind="single"][data-decision-label]` with `label[data-option-id][data-option-label]` options, a `.badge.accent` on the recommended one, and a `[data-comment]` textarea | The Studio viewer turns it into a decision control; the template has an inert copy in `<template data-article-example="decision">`. |
| Reference (optional) | `data-ref="F1 Short label"` on any block; `data-ref-prefix` on `body` changes the default `Regarding` | Each block gets a toggle; a bar at the bottom copies one line such as `Regarding <document>: F1 Short label; R1 Recommendation`. German pages set `data-ref-prefix="Bezug auf"`. |
| Callout, badge | `.callout[data-tone]` or `.box` with `.accent`, `.good`, `.warn`, or `.bad`; `.badge` with the same tones | Tinted surface and border. |

The inline script fills table labels for phones, runs diagram highlighting,
and builds the reference bar. It loads nothing and does nothing on a page
without those elements. Copying in the Studio frame may fall back to showing
the reference line for manual selection when the sandbox denies clipboard
access.

Check a new page at 1280 px and 390 px in both themes, for example with
`node .agents/skills/visual-design/scripts/capture.mjs --target <page> --viewports 1280x900,390x844`.

## Descriptor pattern

Add the optional `pattern` field to `workbench.json` when a document adopts the
v2 or v3 template:

```json
{
  "pattern": "concept"
}
```

Supported values are:

| Value | List icon | Article emphasis |
|---|---|---|
| `ui` | comparison grid | side-by-side variants, wide mockups, and large images |
| `concept` | evidence document | source links and evidence classes |

Missing values resolve to `concept`. Unknown values also resolve to `concept`
without invalidating the descriptor. This tolerant fallback keeps older files
readable and permits a future reader to understand a newer descriptor safely.
Inside the Studio viewer, the descriptor value is authoritative and is applied
as `data-document-pattern` on the isolated HTML root. For direct browser reads,
keep the same fallback value on the template's `<html>` element.

## Pattern-specific authoring

For a `ui` document:

1. Put comparable alternatives in `.variant-grid` and wrap each option in
   `.variant`.
2. Use `.mockup`, `.breakout`, or `.media-breakout` for the actual visual proof.
   In v3 the section column is already wide, so these classes only mark the
   figure.
3. Give every image useful alternative text and every comparison a caption.

For a `concept` document:

1. Put durable sources in `.evidence-list`.
2. Use `.evidence` for each link and classify it with `.evidence-class`.
3. Use `data-evidence-class="observed"`, `"inferred"`, or `"proposed"` so facts,
   interpretations, and suggested changes remain distinguishable.

Both patterns may use full-bleed figures. A large concept diagram is a valid
breakout, just as a UI mockup is.

## Screenshot evidence figures

Use screenshots as evidence whenever a Dossier makes a claim about a visible
product surface. Prose may explain the finding, but it does not replace the
capture. Every screenshot-backed finding follows this contract:

1. Wrap the capture in `.evidence-figure.media-breakout` so the evidence uses
   the full article media width rather than the prose column.
2. Write a required `.figure-claim` caption that states the exact visible fact
   the image proves. Do not use captions such as "Screenshot" or "See above."
3. Add a `.figure-as-of` line for every image. Include a machine-readable
   `<time datetime="YYYY-MM-DD">` capture date and name the provenance as
   `real`, `mocked`, `composite`, or `pinned`.
4. Use at most one accented `.figure-annotation` for each finding in a capture.
   If one image needs several accents to make several claims, split it into
   separate figures. Prefer annotations rendered by the capture scenario over
   manual image editing.
5. Include light and dark captures when theme tokens, contrast, status, or
   visual hierarchy are part of the claim. A single theme is sufficient when
   the finding is demonstrably theme-independent.
6. Give every image useful alternative text. The alt text identifies the
   surface and finding; the caption carries the evidentiary claim.

The copyable template contains an inert
`<template data-article-example="evidence-figure">` block with the canonical
two-theme structure. It does not load placeholder images in a newly scaffolded
Dossier. The parallel `AOW-W1` Dossier extension is the first worked reference
for this standard. Refer to its integrated figure as the example once
available; do not duplicate its screenshots or Dossier-specific CSS here.

### Capture and storage

Keep captures local to the Dossier. The publication convention is
`docs/operations/<slug>/assets/`. A concept delivery that still lives at
`docs/<slug>/` uses `docs/<slug>/assets/`; preserve that adjacent `assets/`
directory if the Dossier is later published under `docs/operations/`.

Use descriptive kebab-case filenames in this shape:

```text
<surface>-<finding>-<theme>--<provenance>.png
```

For example, use
`activity-stream-watcher-finding-light--pinned.png` and its `dark` counterpart,
not `screenshot-1.png`. Keep the capture date in the figure as-of line, where a
reader can see it, rather than relying on file metadata.

Use the [presentation capture runbook](setup/presentation-capture.md) and its
[`presentation-capture.spec.ts`](../../frontend/e2e/visual-evidence/presentation-capture.spec.ts)
for deterministic pinned documentation captures. For surfaces outside that
catalogue, follow the browser readiness and page-error checks in
[`scripts/stable-frontend-boot-probe.mjs`](../../scripts/stable-frontend-boot-probe.mjs)
before taking a capture. A task worktree may start the dev backend only from a
Playwright spec through
[`frontend/e2e/fixtures/dev-backend.ts`](../../frontend/e2e/fixtures/dev-backend.ts).
The boot probe establishes that the page is ready; it is not itself a capture
output.

Copy and replace this structure after the capture files exist:

```html
<figure class="evidence-figure media-breakout">
  <div class="evidence-captures">
    <div class="evidence-capture">
      <span class="capture-theme">Light</span>
      <img src="assets/surface-name-visible-finding-light--pinned.png"
           alt="Name the visible surface and the finding shown in the light theme.">
      <span class="figure-annotation">One finding</span>
    </div>
    <div class="evidence-capture">
      <span class="capture-theme">Dark</span>
      <img src="assets/surface-name-visible-finding-dark--pinned.png"
           alt="Name the same visible surface and finding in the dark theme.">
    </div>
  </div>
  <figcaption>
    <span class="figure-claim"><b>Evidence.</b> State the exact visible fact this figure proves.</span>
    <span class="figure-as-of">
      <span><b>Light:</b> captured <time datetime="2026-08-11">11 August 2026</time> from the named provenance.</span>
      <span><b>Dark:</b> captured <time datetime="2026-08-11">11 August 2026</time> from the named provenance.</span>
    </span>
  </figcaption>
</figure>
```

## Migration policy and references

Do not rewrite active documents in bulk. An existing page moves to the v3
style when an agent next revises its content, for example a concept card that
reworks the Dossier; add `pattern` at the same time. An implementation-log
update from a delivery card is byte-stable outside the log (see
`DossierImplementationContract`) and never restyles the page. The v3
reference is the [example page](../app/templates/article-document-v3-example.html).
Earlier v2 references are:

- [`deck-icon-exploration`](deck-icon-exploration/index.html), `pattern: ui`;
- [`workbench-konzept`](workbench-konzept/index.html), `pattern: concept`;
- the parallel `AOW-W1` Dossier extension, the first screenshot-evidence
  reference once its owning card is integrated.

When adapting an older document, preserve its evidence and local visual proof,
replace the common page frame with the canonical v3 style and script blocks,
rebuild the header as a v3 header band (finding headline, summary, date and
sources, key figures, jump bar), turn number-heavy paragraphs into tables or
charts, and keep only the CSS that is genuinely specific to that document.
Keep the decision blocks' `data-decision-*` attributes and the implementation
section markers unchanged.

## Website follow-up

The article presentation is also intended to become a central element of the
Agent Studio website. Create a separate WEB card after the naming decision.
That follow-up owns website composition and copy; this slice documents the
intent and does not build the website surface.
