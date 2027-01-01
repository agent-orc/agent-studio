# Agent-maintained views (AGT-5157)

Concept Dossier. Start at `index.html`; decisions and implementation slices are in `workbench.json`.

| Path | Content |
|---|---|
| `index.html` | Decision page: alternatives, recommendation, authoring, safety, switch, pilots and measurement, example, evidence, open decisions |
| `workbench.json` | Eight open decisions and eleven implementation slices (AMV-1 to AMV-11) |
| `schema/studio-view.v1.schema.json` | Layout a team member writes: sections of catalogue blocks bound to fact queries |
| `schema/studio-view-assessment.v1.schema.json` | Assessment notes on one layout revision; numbers only as `{f:id}` placeholders |
| `example/` | Pilot P1 "Next deploy" as a static view from a frozen, invented sample |
| `assets/` | Captures of the example in light and dark, and `example-checks.json` (axe, requests, page errors) |

From the repository root:

```sh
node docs/agent-maintained-views/example/build.mjs          # checks layout, assessment and facts; exit 1 on a finding
node docs/agent-maintained-views/example/build.mjs --write  # also inlines the three JSON files into example/index.html
node docs/agent-maintained-views/example/capture.mjs        # assets/*.png and assets/example-checks.json
```

Playwright and axe-core come from `frontend/node_modules`. The example's sample data is invented and contains no host names, users or secrets.
