---
name: studio-angular
description: Implement and verify Angular changes in Studio using signal-backed standalone components, feature boundaries, and the shared Studio UI library.
sentinel: TASKBOARD-SKILL-STUDIO-ANGULAR
---

# Studio Angular

> Pickup probe sentinel `TASKBOARD-SKILL-STUDIO-ANGULAR`. Echo it when the orchestrator asks whether this skill loaded.

Read [frontend/AGENTS.md](../../../frontend/AGENTS.md) for the contracts of the
surface you touch and the [Angular component guide](../../../docs/quality/angular-components.md)
for rendering rules.

## Component and feature boundaries

- Use standalone components and `ChangeDetectionStrategy.OnPush`. Keep mutable
  view state in signals and derive view data with computed signals. Track
  repeated rows with durable identity, such as `@for (item of items(); track item.id)`.
  For a legacy `*ngFor`, supply a `trackBy` using the same stable identity.
  Keep a row's identity across refreshed snapshots and reordering.
- Put each component in its own folder with matching controller, template,
  SCSS and spec basenames. Use external templates and styles. Split a growing
  component by responsibility within the existing component-size budgets.
- Keep feature code under `frontend/src/app/features/<name>/`. Use relative
  imports within a feature. Across features use the public `index.ts`,
  `runtime.ts` or `lazy.ts` entrypoint matching the load phase. Keep
  navigation-only components out of startup entrypoints. Keep core independent
  of domain and feature code, and domain and shared code independent of
  features. Keep dynamic import targets literal and avoid feature cycles.
- Reuse primitives from `@studio/ui`. Consult the component README and
  adjacent catalogue state fixtures before creating a control. Use `sui-`
  selectors for new library components and preserve existing `app-` aliases.
  Keep application services and chat implementation out of the library.

## Styling

- Follow the [Studio design rules](../../../docs/quality/design/studio-design-rules.md),
  the [living styling rules](../../../docs/quality/frontend/style-guide/living-rules.md)
  and the [button guide](../../../docs/quality/frontend/style-guide/buttons.md).
  Use semantic colour, type and spacing tokens and the shared Deck-Panel
  mixins. Read both themes and respect reduced motion. Show state with a
  shared indicator or semantic surface tint. The navigation token owns the
  active-item left accent.
- Use one primary action per group, secondary for safe alternatives, danger
  for destructive actions and ghost for tertiary actions. Keep passive labels
  visually distinct from buttons. Use sentence case. Reserve the uppercase
  treatment for `.studio-label`, `.studio-metric__label` and the `type-label` mixin.
- Use `font-variant-numeric: tabular-nums` for comparable or live metrics such
  as counts, percentages, durations and token totals. Use the flat admin
  contract for new or touched admin surfaces. Add reusable missing styling
  cases to the living guide or its Open cases.

## Verification

- Use focused Angular specs for state transitions, identity and the rendered
  interaction. Seed required inputs through `fixture.componentRef.setInput`.
  Use the shared storage test helper and restore any DOM property a spec
  replaces, since worker state is shared.
- Run the relevant frontend unit specs with the repository wrapper, plus
  frontend lint. Lint covers TypeScript, templates, SCSS, component size,
  layers and the hard design rules. Keep any existing lint debt shrinking.
- For layout, spacing, template, styling or interaction changes, exercise a
  focused Playwright spec with the wrapper's `frontend-e2e` command and review
  light and dark screenshots. Use a stable test id, accessible role and name,
  or stable visible copy for selectors, in that order. Store review evidence
  under `JOB_RESULTS_DIR` on managed runs.
