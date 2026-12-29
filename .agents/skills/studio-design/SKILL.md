---
name: studio-design
description: Apply Studio design rules and gather visual review evidence for Studio UI coding and concepts.
sentinel: TASKBOARD-SKILL-STUDIO-DESIGN
---

# Studio design

> Pickup probe sentinel `TASKBOARD-SKILL-STUDIO-DESIGN`. Echo it when the orchestrator asks whether this skill loaded.

The Design team member owns the [Studio design rules](../../../docs/quality/design/studio-design-rules.md).
Hard rules block through frontend lint. Cite soft rule IDs and visual evidence
when raising concerns in visual review.

<!-- BEGIN GENERATED DESIGN RULES -->

## Hard rules

- **DR-1** No coloured left accent line or bar on cards, panels, rows, banners, callouts or pill groups; only the nav active-item token may draw a left bar. (`lint:design`)
- **DR-2** Colours in stylesheets, inline styles and literal style bindings come from semantic tokens; no raw colour literal. (`lint:tokens`)
- **DR-3** Font sizes come from the type-scale tokens; no raw font-size literal. (`lint:tokens`)
- **DR-4** Every referenced --studio-* token is declared. (`lint:tokens`)
- **DR-5** State labels use app-status-indicator; no hand-built status pill, badge, chip or dot. (`lint:structure`)
- **DR-6** A lane's name and tone come only from lane-presentation.ts and the lane tone tokens. (`lint:structure`)
- **DR-7** Uppercase only through .studio-label, .studio-metric__label or the type-label mixin. (`lint:design`)
- **DR-8** Fonts are self-hosted; no remote font source or font CDN reference. (`lint:design`)
- **DR-9** Padding, margin and gap use spacing tokens; no raw length. (`lint:design`)
- **DR-10** A stylesheet that runs a keyframe animation carries a prefers-reduced-motion: reduce block. (`lint:design`)
- **DR-11** Single-choice button groups use app-segmented-control. (`lint:structure`)
- **DR-12** Every in-place disclosure carries the shared disclosure marker. (`lint:structure`)

## Soft rules

- **DR-13** Full-surface views fill the viewport without an artificial max-width cap.
- **DR-14** Aggregates equal the sum of their visible children.
- **DR-15** Acute signals only for acute states; history renders quietly and card badges show current truth.
- **DR-16** Every visual change works in light and dark; light is the daily driver.
- **DR-17** Action and loading feedback follows the optimistic, pending-button and loading-surface timing contract.
- **DR-18** Admin surfaces use the flat admin grammar.
- **DR-19** Scrolling panels contain their vertical scroll keys.
- **DR-20** At most one primary action per action group; variants follow intent.
- **DR-21** Non-interactive labels never imitate button chrome.
- **DR-22** Deck panels use the shared mixins and are never nested.
- **DR-23** Corners follow the six-step radius scale; no pill control shapes.
- **DR-24** Chrome stays dense and meta information is opt-in.
- **DR-25** Drag and drop animate only opacity, transform and hover shadow; never brightness.
- **DR-26** Mounting a panel runs no analysis; the empty state names the action.
- **DR-27** One accent for the active item and one tab pattern across pages.
- **DR-28** Product screens show no prototype notes.
- **DR-29** Tables, lists and charts sit on a panel. The canvas carries only the page head, tabs, filters and panels. Full-surface views such as the board, a map or a chat are exempt. A table reaches the panel edges. Panels on one page share their outer left and right edges. Pages in one area share a left edge. Controls and pictures stay inside their panel. A picture takes at most 40 percent of the panel area when the panel also holds text.

<!-- END GENERATED DESIGN RULES -->

## Studio visual review

1. Classify the surface and read the matching craft guide in
   [visual-design](../visual-design/SKILL.md#1-classify-the-surface-and-read-its-craft-guide),
   the [rubric](../visual-design/references/rubric.md) and the existing component
   and token guidance. Use the flat admin contract for admin screens.
2. Capture the existing screen before changing it. Name its audience and main
   job. For a new direction, gather two to four relevant references and describe
   what you take from each. Use the Studio token set in both themes.
3. Write one direction paragraph before building. Identify the main visual
   choice and map it to colour roles, type, desktop and phone layouts, and
   motion. For a technical view, define the content per card and zoom level
   first. Put real names, states, figures with units, warnings with next
   steps and connections on the canvas. Let zooming reveal new detail. Pair
   a navigable outline and legend with concrete use alongside structure.
4. Build with real content and shared primitives. Keep the existing layout
   and navigation where the brief calls for a local change. Animate changes
   that explain an action and verify the reduced-motion behavior.
5. For an Angular surface, use the repository wrapper's `frontend-e2e` command
   with the focused Playwright spec. Capture desktop and phone widths in
   light and dark, including relevant interaction states. For a standalone
   prototype use the [visual-design capture procedure](../visual-design/SKILL.md#5-capture).
   Check for clipped or overlapping content, horizontal overflow, console
   and page errors.
6. Open every capture. Score Content first for technical views, then
   Originality, Design, Feel and Technical execution on the 1–5 rubric. Cite
   screenshots, name the three highest-impact defects, and log any soft-rule
   concern with its rule ID. Overflow, console errors or page errors cap
   Technical execution at two.
7. Fix the highest-impact defects while preserving the technical detail.
   Capture and score again at least once. Aim for scores of four or higher
   with clean captures. After four rounds, report any open defects.
8. Keep `visual-review.md` and the screenshots in `JOB_RESULTS_DIR` on managed
   runs, or in `visual-review/` otherwise. Report the visual direction,
   first and final rubric scores, evidence paths and remaining concerns.
