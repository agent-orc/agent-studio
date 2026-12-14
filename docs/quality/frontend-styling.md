---
styleGuideId: frontend-styling
title: Frontend styling context
version: 1
summary: Compact button, label, type, panel, spacing, and color rules for styling cards.
promptSummary: Apply docs/quality/frontend/style-guide/living-rules.md. Use one primary action per group; secondary for safe alternatives, danger only for destructive actions, ghost for tertiary actions. Labels never imitate button chrome. Use sentence case; uppercase only via .studio-label, .studio-metric__label, or m.type-label. Use spacing and semantic color tokens, Deck-Panel mixins, both themes, and no colored left status edge. Extend the guide/Open cases instead of inventing a local exception.
appliesTo: {"projects":["*"],"technologies":["angular"],"taskAreas":["frontend"]}
---

# Frontend styling context

Attach this block to every styling card and styling prompt.

1. Follow the [Studio design rules](design/studio-design-rules.md). Hard rules
   block through `npm run lint`; soft rules are review concerns.
2. Use the recipes in the
   [living styling rules](frontend/style-guide/living-rules.md) and
   [buttons.md](frontend/style-guide/buttons.md).
3. Extend the living guide or its Open cases when a reusable case is missing.
