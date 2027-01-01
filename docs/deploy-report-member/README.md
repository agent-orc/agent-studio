# Deploy report written by a frugal team member (AGT-5158)

Concept Dossier. Start at `index.html`; decisions and implementation slices are in `workbench.json`.

| Path | Content |
|---|---|
| `index.html` | Decision page: request, alternatives, recommendation, frugal property, report, timing, cost and measurement plan, example, evidence, open decisions |
| `workbench.json` | Nine open decisions (D1 to D9) and eight implementation slices (DRM-1 to DRM-8) |
| `schema/spend-profiles.v1.json` | Proposed central spend table: profiles frugal and standard, envelopes, cost models with TokenEconomy 0.3.9 prices |
| `schema/deploy-report-profile.v1.json` | The deploy.report profile of the AGT-5157 view format and the eleven fact queries with their APIs |
| `skill/SKILL.md` | Draft of the skill studio/deploy-report the reporter would use |
| `example/` | Report for an invented candidate (harbor 2026.12.19-2), its facts, layout, notes, record, prompt, cost estimate, descriptor draft and both rendered pages |
| `assets/` | Captures of the example in light, dark and phone width, `example-checks.json` (axe, requests, page errors), `fault-checks.json` |

From the repository root:

```sh
node docs/deploy-report-member/example/build.mjs           # validate, exit 1 on a finding
node docs/deploy-report-member/example/build.mjs --write   # figures, digest, prompt.txt, report.json, cost.json, both pages
node docs/deploy-report-member/example/faults.mjs          # 8 injected faults; exit 1 if one is accepted
node docs/deploy-report-member/example/capture.mjs         # assets/*.png and assets/example-checks.json
```

The validator reads the AGT-5157 schemas from `docs/agent-maintained-views/schema/`. Playwright and axe-core come from `frontend/node_modules`. The sample data is invented and contains no host names, users or secrets.
